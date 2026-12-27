// Browser notifications while a tab of the app is open (#28, docs/spec.md §8, ADR-0024); Web Push comes later. The user opts in per
// browser and user; the browser is never asked for permission on page load. What to tell is worked out from two copies of the user's
// adventure list: the list says, per adventure, whether it is the user's turn, what needs the host, and the newest DM turn the DM wrote.
// This module also keeps the list fresh for the list screen and for the pages that wait for somebody else (#116), so each copy serves them
// all, however often it is asked for. Tabs of the app share, through localStorage, what the user is looking at and which notices were
// already told, so a second tab neither tells what the first one shows nor tells it again.
import { api } from './api.js';
import { language, t } from './i18n.js';
import { keepChecking } from './keep-checking.js';

/** localStorage key prefix of the opt-in, per user: `gq.notifications.{userId}` is 'on' or 'off'. */
export const STORAGE_KEY = 'gq.notifications';
// Set once this browser refused to make a notification (Android Chrome only shows them from a service worker): not supported here.
const UNSUPPORTED_KEY = 'gq.notifications.unsupported';
// What the focused tab shows ('list' or an adventure id), with the tab and when it last said so.
const WATCHING_KEY = 'gq.notifications.watching';
// The newest notices told (or found already on screen), by adventure, turn and kind, in any tab.
const TOLD_KEY = 'gq.notifications.told';
const TOLD_CAP = 100;
/** How often the list is asked for while notifications are on or the list screen is shown. */
export const POLL_MS = 60000;
/** How often a focused tab says what it shows, and how long other tabs believe it. */
export const HEARTBEAT_MS = 3000;
export const HEARTBEAT_FRESH_MS = 10000;
// An open feed's events come in bursts (a replay, a turn's events): one list request for each burst.
const SOON_MS = 500;

const tab = Math.random().toString(36).slice(2);
const listeners = new Set();
// Those of them that want the list asked for every minute.
const everyMinute = new Set();
// Notices that only another tab's screen holds back, by key: told once that tab no longer shows them, while the turn they are about stands.
const heldBack = new Map();
let user = null;
let previous = null;
let requested = 0;
let applied = 0;
let failed = false;
let listening = false;
let pollTimer = null;
let beatTimer = null;
let soonTimer = null;

function read(key) {
  try { return localStorage.getItem(key); } catch { return null; }
}

function write(key, value) {
  try { localStorage.setItem(key, value); return true; } catch { return false; }
}

function forget(key) {
  try { localStorage.removeItem(key); } catch { /* storage unavailable */ }
}

function readJson(key) {
  try { return JSON.parse(read(key)); } catch { return null; }
}

const optInKey = () => `${STORAGE_KEY}.${user}`;

/** 'unsupported' (no Notification API, or this browser cannot make one), 'denied' (blocked in the browser's settings), 'on' or 'off'. */
export function notificationState() {
  if (typeof Notification === 'undefined' || failed || read(UNSUPPORTED_KEY) === '1') return 'unsupported';
  if (Notification.permission === 'denied') return 'denied';
  return user !== null && Notification.permission === 'granted' && read(optInKey()) === 'on' ? 'on' : 'off';
}

/**
 * The user's toggle. Turning on asks the browser's permission if it has not been given (only from this click, never on load) and remembers
 * the choice in this browser for this user. Returns the new {@link notificationState}, or 'unsaved' when the browser keeps no site data, so
 * the choice cannot be remembered (notifications stay off).
 */
export async function setNotifications(on) {
  if (!on) {
    write(optInKey(), 'off');
    schedule();
    return notificationState();
  }
  if (notificationState() === 'unsupported') return 'unsupported';
  if (Notification.permission === 'default') await Notification.requestPermission();
  if (Notification.permission !== 'granted') return notificationState();
  if (user === null || !write(optInKey(), 'on') || read(optInKey()) !== 'on') return 'unsaved';
  schedule();
  if (!previous) poll();
  return 'on';
}

const plays = (item) => item.role === 'host' || item.role === 'player';
const sameTurn = (a, b) => (a.turn?.round ?? -1) === (b.turn?.round ?? -1) && (a.turn?.attempt ?? 0) === (b.turn?.attempt ?? 0);
const newerTurn = (a, b) => a.turn != null
  && (b.turn == null || a.turn.round > b.turn.round || (a.turn.round === b.turn.round && a.turn.attempt > b.turn.attempt));
const needsRetry = (item) => (item.needs ?? []).includes('retry');

/**
 * What is worth telling between two copies of the adventure list (arrays of its items), at most one notice per adventure: the host's DM
 * turn failed (`failed`), the DM wrote a turn and it is now the user's turn (`your_turn`), or the DM wrote a turn (`dm_turn`). Only for
 * Active adventures the user hosts or plays in; an adventure new in the list is only remembered.
 */
export function notificationsFor(before, after) {
  const known = new Map(before.map((item) => [item.id, item]));
  const notices = [];
  for (const item of after) {
    const old = known.get(item.id);
    if (!old || item.state !== 'active' || !plays(item)) continue;
    let kind = null;
    if (needsRetry(item) && !(needsRetry(old) && sameTurn(item, old))) kind = 'failed';
    else if (newerTurn(item, old)) kind = item.yourTurn ? 'your_turn' : 'dm_turn';
    if (kind) notices.push({ id: item.id, title: item.title, kind, turn: item.turn ?? null });
  }
  return notices;
}

/**
 * The copy to compare the next one with. While Paused, a DM turn under way may still be written: a paused adventure keeps the turn it had,
 * so resuming tells it.
 */
function remembered(before, list) {
  const known = new Map((before ?? []).map((item) => [item.id, item]));
  return list.map((item) => (item.state === 'paused' && known.has(item.id) ? { ...item, turn: known.get(item.id).turn } : item));
}

/**
 * What this tab shows while it is focused and visible: 'list', an adventure id (its page, feed or a character), or null. A reading page shows none: whoever
 * reads an old chapter does not see a new DM turn.
 */
function showing() {
  if (document.visibilityState !== 'visible' || !document.hasFocus()) return null;
  if (/^#?\/?$/.test(location.hash)) return 'list';
  const match = /^#\/adventures\/(\d+)(?!\/story\/)(\/|$)/.exec(location.hash);
  return match ? Number(match[1]) : null;
}

/** Tells the other tabs what this one shows, or takes back what it said once it is no longer in front. */
function beat() {
  const now = showing();
  if (now !== null) write(WATCHING_KEY, JSON.stringify({ tab, showing: now, at: Date.now() }));
  else if (readJson(WATCHING_KEY)?.tab === tab) forget(WATCHING_KEY);
}

/** What another tab says it shows, if it said so within the last seconds (a time ahead of this tab's clock counts as stale). */
function shownElsewhere() {
  const there = readJson(WATCHING_KEY);
  if (!there || there.tab === tab) return null;
  const age = Date.now() - there.at;
  return age >= 0 && age < HEARTBEAT_FRESH_MS ? there.showing : null;
}

/** The list screen shows every badge; an adventure's screens show its own news. */
const covers = (seen, id) => seen === 'list' || seen === id;

function noticeKey(notice) {
  return `${notice.id}:${notice.turn ? `${notice.turn.round}.${notice.turn.attempt}` : '-'}:${notice.kind}`;
}

function toldKeys() {
  const told = readJson(TOLD_KEY);
  return Array.isArray(told) ? told : [];
}

/** Records a notice as told (or found on screen) for every tab, keeping the newest. */
function recordTold(key) {
  write(TOLD_KEY, JSON.stringify([...toldKeys().filter((k) => k !== key), key].slice(-TOLD_CAP)));
}

function show(notice, key) {
  let notification;
  try {
    // The same tag in two tabs that tell at the same moment replaces the notification instead of showing it twice.
    notification = new Notification(t(`notify.${notice.kind}.title`, { title: notice.title }), {
      body: t(`notify.${notice.kind}.body`),
      tag: `gq:${key}`,
      lang: language(),
    });
  } catch (error) {
    // Android Chrome has the API but makes notifications only from a service worker ("Illegal constructor"): not supported here. Any
    // other failure costs this notice only.
    if (error instanceof TypeError && /illegal constructor/i.test(error.message)) {
      failed = true;
      write(UNSUPPORTED_KEY, '1');
      schedule();
    }
    return;
  }
  notification.onclick = () => {
    window.focus();
    location.hash = `#/adventures/${notice.id}/feed`;
    notification.close();
  };
}

/**
 * Tells a notice unless a tab told it already or this tab shows it (both recorded as told). One that only another tab shows is held back,
 * not recorded: if that tab goes away first, this one tells it after all.
 */
function tell(notice) {
  const key = noticeKey(notice);
  heldBack.delete(key);
  if (toldKeys().includes(key)) return;
  if (!covers(showing(), notice.id) && covers(shownElsewhere(), notice.id)) {
    heldBack.set(key, notice);
    return;
  }
  recordTold(key);
  if (!covers(showing(), notice.id)) show(notice, key);
}

/** Tries the held-back notices again whose adventure still stands at the turn they are about. */
function tellHeldBack(list) {
  for (const [key, notice] of heldBack) {
    const item = list.find((i) => i.id === notice.id);
    if (item && sameTurn(item, notice)) tell(notice);
    else heldBack.delete(key);
  }
}

/** Whether the list was answered for the signed-in user of this tab; if another user signed in meanwhile, starts from their list. */
async function sameUser(list) {
  try {
    const me = await api('GET', '/api/auth/me');
    if (me.id === user) return true;
    user = me.id;
    previous = list;
    heldBack.clear();
    schedule();
    return false;
  } catch (error) {
    if (error.status === 401) stopNotifications();
    return error.status !== 401;
  }
}

/** Takes copy number `seq` of the list, unless a newer one was taken already. Never throws. */
function apply(list, seq) {
  if (seq < applied) return;
  applied = seq;
  try {
    const notices = previous ? notificationsFor(previous, list) : [];
    previous = remembered(previous, list);
    if (notificationState() === 'on') {
      tellHeldBack(list);
      // Telling news costs one check that the answer was for this tab's user (another may have signed in, in another tab).
      if (notices.length > 0) {
        sameUser(list).then((same) => { if (same && notificationState() === 'on') notices.forEach(tell); }, () => {});
      }
    }
  } catch {
    // A notification must never break a screen.
  }
  for (const listener of listeners) {
    try { listener(list); } catch { /* one screen's trouble is not another's */ }
  }
}

/** A copy of the user's adventure list that did not come from {@link fetchList} (tests). */
export function observe(list) {
  apply(list, ++requested);
}

/** Asks for the list and takes it, unless a later request was answered first; returns the list as the server sent it. */
export async function fetchList() {
  const seq = ++requested;
  const list = await api('GET', '/api/adventures');
  apply(list, seq);
  return list;
}

async function poll() {
  try {
    await fetchList();
  } catch (error) {
    // Signed out meanwhile: stop asking. The app shows the sign-in at the user's next request or navigation.
    if (error.status === 401) stopNotifications();
  }
}

/** Polls while notifications are on or a screen watches the list; says what this tab shows while notifications are on. */
function schedule() {
  const on = notificationState() === 'on';
  if ((on || everyMinute.size > 0) && pollTimer === null) pollTimer = setInterval(poll, POLL_MS);
  if (!on && everyMinute.size === 0 && pollTimer !== null) {
    clearInterval(pollTimer);
    pollTimer = null;
  }
  if (on && beatTimer === null) {
    beatTimer = setInterval(beat, HEARTBEAT_MS);
    beat();
  }
  if (!on && beatTimer !== null) {
    clearInterval(beatTimer);
    beatTimer = null;
  }
}

/** Calls `listener` with every newer copy of the list until the returned function is called. The list is polled meanwhile. */
export function watchList(listener) {
  listeners.add(listener);
  everyMinute.add(listener);
  schedule();
  return () => {
    listeners.delete(listener);
    everyMinute.delete(listener);
    schedule();
  };
}

/**
 * The same for a page that waits for somebody else (#116): the list is asked for every few seconds, but only while the tab can be seen; `failed`
 * is told when that fails. `atOnce`: the first time now. The copies are the same ones, so nothing else has to ask meanwhile.
 */
export function watchClosely(listener, failed, { atOnce = false } = {}) {
  listeners.add(listener);
  const { check, stop } = keepChecking(fetchList, failed);
  if (atOnce) check();
  return () => {
    listeners.delete(listener);
    stop();
  };
}

/** For signed-in user `userId`: polls the list while their notifications are on in this browser. Never asks for permission. */
export function startNotifications(userId) {
  if (user !== userId) previous = null;
  user = userId;
  if (!listening && typeof window.addEventListener === 'function') {
    listening = true;
    // Notifications turned on (or off) in another tab reach this one: when it comes to the front, and at once through storage events.
    const wake = () => {
      schedule();
      if (beatTimer !== null) beat();
    };
    for (const type of ['focus', 'blur', 'hashchange']) window.addEventListener(type, wake);
    document.addEventListener('visibilitychange', wake);
    window.addEventListener('storage', (event) => {
      if (event.key !== optInKey()) return;
      wake();
      if (notificationState() === 'on' && !previous) poll();
    });
    // A closed tab no longer shows anything.
    window.addEventListener('pagehide', () => {
      if (readJson(WATCHING_KEY)?.tab === tab) forget(WATCHING_KEY);
    });
  }
  schedule();
  if (notificationState() === 'on' && !previous) poll();
}

/** At sign-out: stops polling and forgets the list, so the next user starts from their own. */
export function stopNotifications() {
  clearInterval(beatTimer);
  clearTimeout(soonTimer);
  beatTimer = null;
  soonTimer = null;
  if (readJson(WATCHING_KEY)?.tab === tab) forget(WATCHING_KEY);
  user = null;
  previous = null;
  heldBack.clear();
  schedule();
}

/**
 * The open feed of adventure `id` shows DM turn `turn` ({ round, attempt }), which has just arrived. Who looked at it need not be told, also when they have
 * gone on by the time the list has it.
 */
export function turnShown(id, turn) {
  if (notificationState() !== 'on' || !covers(showing(), id)) return;
  for (const kind of ['your_turn', 'dm_turn']) recordTold(noticeKey({ id, turn, kind }));
}

/** An open adventure feed saw a DM turn start, be written or fail: asks for the list shortly, once for a burst of events. */
export function checkSoon() {
  if (soonTimer !== null || notificationState() !== 'on') return;
  soonTimer = setTimeout(() => {
    soonTimer = null;
    poll();
  }, SOON_MS);
}
