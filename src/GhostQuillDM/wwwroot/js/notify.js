// Browser notifications while a tab of the app is open (#28, docs/spec.md §8); Web Push comes later. The user opts in per browser; the
// browser is never asked for permission on page load. What to tell is worked out from two snapshots of the user's adventure list: the
// list says, per adventure, whether it is the user's turn, what needs the host, and the newest DM turn the DM wrote. A light poll of the
// list notices changes in any adventure; an open adventure feed asks for the list at once when a DM turn starts, is written or fails.
import { api } from './api.js';
import { language, t } from './i18n.js';

/** localStorage key of the opt-in: 'on' or 'off', per browser. */
export const STORAGE_KEY = 'gq.notifications';
/** How often the list is asked for while notifications are on. */
export const POLL_MS = 60000;
// An open feed's events come in bursts (a replay, a turn's events): one list request for each burst.
const SOON_MS = 500;

let previous = null;
let pollTimer = null;
let soonTimer = null;

function stored() {
  try { return localStorage.getItem(STORAGE_KEY); } catch { return null; }
}

function store(value) {
  try { localStorage.setItem(STORAGE_KEY, value); } catch { /* storage unavailable: on for this page only */ }
}

/** 'unsupported' (no Notification API), 'denied' (blocked in the browser's settings), 'on' or 'off'. */
export function notificationState() {
  if (typeof Notification === 'undefined') return 'unsupported';
  if (Notification.permission === 'denied') return 'denied';
  return Notification.permission === 'granted' && stored() === 'on' ? 'on' : 'off';
}

/**
 * The user's toggle. Turning on asks the browser's permission if it has not been given (only from this click, never on load) and remembers
 * the choice in this browser; turning off stops the poll. Returns the new {@link notificationState}.
 */
export async function setNotifications(on) {
  if (!on) {
    store('off');
    stopPolling();
    return notificationState();
  }
  if (typeof Notification === 'undefined') return 'unsupported';
  if (Notification.permission === 'default') await Notification.requestPermission();
  if (Notification.permission !== 'granted') return notificationState();
  store('on');
  startNotifications();
  return 'on';
}

const sameTurn = (a, b) => (a.turn?.round ?? -1) === (b.turn?.round ?? -1) && (a.turn?.attempt ?? 0) === (b.turn?.attempt ?? 0);
const newerTurn = (a, b) => a.turn != null
  && (b.turn == null || a.turn.round > b.turn.round || (a.turn.round === b.turn.round && a.turn.attempt > b.turn.attempt));
const needsRetry = (item) => (item.needs ?? []).includes('retry');

/**
 * What is worth telling between two snapshots of the adventure list (arrays of its items), at most one notice per adventure: the host's
 * DM turn failed (`failed`), the DM wrote a turn and it is now the user's turn (`your_turn`), or the DM wrote a turn (`dm_turn`). An
 * adventure new in the list is only remembered.
 */
export function notificationsFor(before, after) {
  const known = new Map(before.map((item) => [item.id, item]));
  const notices = [];
  for (const item of after) {
    const old = known.get(item.id);
    if (!old || item.state !== 'active') continue;
    let kind = null;
    if (needsRetry(item) && !(needsRetry(old) && sameTurn(item, old))) kind = 'failed';
    else if (newerTurn(item, old)) kind = item.yourTurn ? 'your_turn' : 'dm_turn';
    if (kind) notices.push({ id: item.id, title: item.title, kind, turn: item.turn });
  }
  return notices;
}

/** The adventure the address shows (its page, feed, characters), or null. */
function shownAdventure() {
  const match = /^#\/adventures\/(\d+)(\/|$)/.exec(location.hash);
  return match ? Number(match[1]) : null;
}

/** A tab that is focused and shows the adventure already says so itself. */
function suppressed(id) {
  return document.visibilityState === 'visible' && document.hasFocus() && shownAdventure() === id;
}

function show(notice) {
  const turn = notice.turn ? `${notice.turn.round}.${notice.turn.attempt}` : '-';
  // The same tag in two tabs of the app replaces the notification instead of showing it twice.
  const notification = new Notification(t(`notify.${notice.kind}.title`, { title: notice.title }), {
    body: t(`notify.${notice.kind}.body`),
    tag: `gq:${notice.id}:${notice.kind}:${turn}`,
    lang: language(),
  });
  notification.onclick = () => {
    window.focus();
    location.hash = `#/adventures/${notice.id}/feed`;
    notification.close();
  };
}

/** A fresh copy of the user's adventure list: tells what changed since the last one (if notifications are on), then remembers it. */
export function observe(list) {
  const notices = previous ? notificationsFor(previous, list) : [];
  previous = list;
  if (notificationState() !== 'on') return;
  for (const notice of notices) {
    if (!suppressed(notice.id)) show(notice);
  }
}

async function poll() {
  try {
    observe(await api('GET', '/api/adventures'));
  } catch (error) {
    // Signed out meanwhile: the app shows the sign-in; anything else is tried again at the next poll.
    if (error.status === 401) stopNotifications();
  }
}

function stopPolling() {
  clearInterval(pollTimer);
  clearTimeout(soonTimer);
  pollTimer = null;
  soonTimer = null;
}

/** For a signed-in user: polls the list while notifications are on. Never asks for permission. */
export function startNotifications() {
  if (pollTimer || notificationState() !== 'on') return;
  pollTimer = setInterval(poll, POLL_MS);
  if (!previous) poll();
}

/** At sign-out: stops polling and forgets the list, so the next user starts from their own. */
export function stopNotifications() {
  stopPolling();
  previous = null;
}

/** An open adventure feed saw a DM turn start, be written or fail: asks for the list shortly, once for a burst of events. */
export function checkSoon() {
  if (soonTimer || notificationState() !== 'on') return;
  soonTimer = setTimeout(() => {
    soonTimer = null;
    poll();
  }, SOON_MS);
}
