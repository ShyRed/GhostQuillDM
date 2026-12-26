// Drafts (#91, #98, docs/spec.md §8): what a user typed into a form but has not saved is kept in this tab until they save or discard it, so it
// survives leaving the page, a rebuild of it and a reload. Nothing of it goes to the server. The drafts live in memory with a copy in
// sessionStorage (per tab; without site data only the memory is left). Keys of an adventure's drafts start with its id, e.g. `12/settings/story` or
// `12/characters/3/details`; others start with a word: `new-adventure`, and `admin/` for what only admins can save. Passwords and API keys
// never go into a draft. They belong to one signed-in session of the browser: `gq.session` in localStorage changes whenever someone
// signs out or another user signs in, and drafts of an older session are dropped, in every tab. A session that only expired leaves them; that its
// user is back is told to the other tabs by `gq.signed-in`.
import { announce, confirmButton, el } from './dom.js';
import { errorText, t } from './i18n.js';

const DRAFTS_KEY = 'gq.drafts';
const SESSION_KEY = 'gq.session';
// Changes whenever a tab lets somebody in: a sign-in, also of the same user after a session that only expired, a registration, a new password in
// place of a temporary one, or an unlocked account.
const SIGN_IN_KEY = 'gq.signed-in';
// Attribute values and settings can be changed only until the adventure has started.
const SETUP_ONLY = /^\d+\/(?:settings\/\w+|characters\/\d+\/attributes)$/;
const OF_ADVENTURE = /^\d+\//;
// What was typed on the playing page stays to be read and copied when the adventure is finished.
const STORY = /^\d+\/(?:action|ooc|(?:condensed|turn)\/\d+)$/;
const ADMIN = 'admin/';
// What a story idea replaced (#112): kept for "Undo" like a draft, but nothing that is still to be saved.
const REPLACED = /^\d+\/settings\/idea$/;
// The settings had one draft before the setup had steps (#99); no form shows it any more.
const OLD_SETTINGS = /^\d+\/settings$/;

// Per key: `base`, the saved version the draft started from; `values`, what the form holds; `newer`, whether another version was saved since;
// `closed`, whether the user closed the form without saving; `refused`, why a save failed that ended when its form was gone.
let drafts = {};
// Null while nobody is signed in in this tab, or while it is not known who: nothing is kept then.
let session = null;
// The newest form of each key: a save that ends after its page was rebuilt is told to the form shown now.
const forms = new Map();
// The keys being saved: a second save of one, also from the form of a rebuilt page, would send the same text twice.
const saving = new Set();

// The notes about drafts that screen readers were told, by what they are about, each with the node that shows it.
const told = new Map();

/**
 * Has screen readers told what the note `node` says (`text`, null when it says nothing), once: not again while it stays, nor when a rebuild of
 * the page puts the same note there again. A note made for a page still being built is told when it is on the page, if it gets there.
 */
export function tellNote(about, node, text) {
  const before = told.get(about);
  if (text === null) {
    told.delete(about);
    return;
  }
  told.set(about, { node, text });
  if (before?.text === text && before.node.isConnected) return;
  if (node.isConnected) announce(text);
  else setTimeout(() => { if (node.isConnected && told.get(about)?.node === node && told.get(about).text === text) announce(text); });
}

function read(area, key) {
  try { return globalThis[area].getItem(key); } catch { return null; }
}

function write(area, key, value) {
  try {
    if (value === null) globalThis[area].removeItem(key);
    else globalThis[area].setItem(key, value);
  } catch {
    // No site data, or no room for it: an outdated copy must not come back later.
    try { globalThis[area].removeItem(key); } catch { /* storage unavailable */ }
  }
}

/** The browser's own warning when the tab is closed (or reloaded: the browser does not say which). */
function warn(event) {
  event.preventDefault();
  event.returnValue = true; // older browsers
}

function persist() {
  const keys = Object.keys(drafts);
  write('sessionStorage', DRAFTS_KEY, keys.length > 0 ? JSON.stringify({ session, drafts }) : null);
  const unsaved = keys.some((key) => !REPLACED.test(key));
  // Only while there is something to lose: the listener keeps some browsers from caching the page.
  globalThis.window?.[unsaved ? 'addEventListener' : 'removeEventListener']?.('beforeunload', warn);
  for (const node of document.body?.querySelectorAll?.('[draft-watch]') ?? []) node.draftsChanged();
}

/** Calls `update` whenever the drafts change while `node` is on the page. The node itself carries it, so nothing is left of a page that has gone. */
export function whileShown(node, update) {
  node.setAttribute('draft-watch', '');
  node.draftsChanged = update;
}

function forget() {
  drafts = {};
  forms.clear();
  persist();
}

const isObject = (value) => typeof value === 'object' && value !== null && !Array.isArray(value);

/** The copy this tab kept, or null when there is none that can be read. */
function keptCopy() {
  try {
    const kept = JSON.parse(read('sessionStorage', DRAFTS_KEY));
    return isObject(kept) ? kept : null;
  } catch {
    return null;
  }
}

const newSession = (user) => `${user}:${Math.random().toString(36).slice(2)}`;

/** For the signed-in user: brings back the drafts this tab kept for them, and drops everyone else's, and an admin's once they no longer are one. */
export function startDrafts({ id, isAdmin }) {
  startSession(id);
  if (!isAdmin) dropDrafts(ADMIN);
}

function startSession(userId) {
  const known = read('localStorage', SESSION_KEY) ?? session;
  const current = known?.startsWith(`${userId}:`) ? known : newSession(userId);
  if (current !== known) write('localStorage', SESSION_KEY, current);
  if (current === session) return;
  session = current;
  const kept = keptCopy();
  drafts = kept?.session === session && isObject(kept.drafts)
    ? Object.fromEntries(Object.entries(kept.drafts).filter(([key, d]) => isObject(d) && !OLD_SETTINGS.test(key))) : {};
  persist();
}

/**
 * Nobody is signed in: drops the copy this tab kept if its session was ended by a sign-out (the tab was closed before it and opened again
 * after it). After a session that only expired it stays, for the same user's next sign-in.
 */
export function dropEndedDrafts() {
  if (keptCopy()?.session !== read('localStorage', SESSION_KEY)) write('sessionStorage', DRAFTS_KEY, null);
}

/** This tab's user is no longer the one who is signed in: drops their drafts, and keeps nothing until {@link startDrafts}. */
export function leaveDrafts() {
  session = null;
  forget();
}

/** At sign-out: drops every draft, in the browser's other tabs too. */
export function endDrafts() {
  leaveDrafts();
  write('localStorage', SESSION_KEY, newSession(''));
}

/** Someone signed out, or another user signed in, in another tab: drops this tab's drafts and calls `then`. */
export function onSessionChange(then) {
  window.addEventListener('storage', (event) => {
    if (event.key !== SESSION_KEY || event.newValue === session) return;
    leaveDrafts();
    then();
  });
}

/** Tells the browser's other tabs that somebody has been let in here. */
export const tellSignIn = () => write('localStorage', SIGN_IN_KEY, String(Date.now()));

/** Calls `then` when somebody has been let in in another tab. */
export function onSignIn(then) {
  window.addEventListener('storage', (event) => { if (event.key === SIGN_IN_KEY) then(); });
}

export const hasDraft = (key) => key in drafts;

/** The draft `key`, `{ base, values }`, or null. */
export const draftOf = (key) => (hasDraft(key) ? drafts[key] : null);

/** Keeps `entry` as the draft `key`, if this tab's user is still signed in. */
export function setDraft(key, entry) {
  // Signed out, here or (as localStorage already says) in another tab, while the page still stands.
  if (session === null || (read('localStorage', SESSION_KEY) ?? session) !== session) return;
  drafts[key] = entry;
  persist();
}

/** The keys of the drafts under `prefix`. */
export const draftKeys = (prefix = '') => Object.keys(drafts).filter((key) => key.startsWith(prefix));

/** What the draft's form holds, or null without one. */
export const draftValues = (key) => drafts[key]?.values ?? null;

/** Whether a newer version was saved since the draft began. */
export const draftNewer = (key) => hasDraft(key) && drafts[key].newer === true;

/** Whether some draft can be saved only until its adventure has started. */
export const hasSetupDraft = () => Object.keys(drafts).some((key) => SETUP_ONLY.test(key));

/** Whether there is a draft whose form was still open when its page went away. */
export const draftOpen = (key) => hasDraft(key) && !drafts[key].closed;

function dropWhere(test) {
  const gone = draftKeys().filter(test);
  if (gone.length === 0) return;
  for (const key of gone) delete drafts[key];
  persist();
}

/** Drops the draft `prefix`, or every draft under it when it ends in a slash. */
export const dropDrafts = (prefix) => dropWhere((key) => key === prefix || (prefix.endsWith('/') && key.startsWith(prefix)));

/**
 * Drops the drafts the adventure no longer lets anyone save, except what was typed on its playing page, which that page still shows. `turn` is its newest written DM turn, if there is one: until the opening is written
 * the start can still fail and bring the adventure back to Setup (ADR-0014), so what can be saved only there is kept until then.
 */
export function settleDrafts({ id, state, turn }) {
  if (state === 'finished') dropWhere((key) => key.startsWith(`${id}/`) && !STORY.test(key));
  else if (state !== 'setup' && turn != null) dropWhere((key) => key.startsWith(`${id}/`) && SETUP_ONLY.test(key));
}

/** The same for the user's whole adventure list: an adventure not in it was deleted, or is no longer theirs. */
export function settleDraftsByList(adventures) {
  const open = new Set(adventures.filter((a) => a.role !== 'requested').map((a) => String(a.id)));
  dropWhere((key) => OF_ADVENTURE.test(key) && !open.has(key.split('/')[0]));
  adventures.forEach(settleDrafts);
}

/** For a page's failed load: drops the drafts under `prefix` when what they belong to is gone, and passes the error on. */
export const dropIfGone = (prefix) => (error) => {
  if (error.status === 404) dropDrafts(prefix);
  throw error;
};

/** Whether two versions of a form's values are the same; a browser may write a line break differently than the server. */
function same(a, b) {
  const text = (values) => JSON.stringify(values, (_, value) => (typeof value === 'string' ? value.replace(/\r\n?/g, '\n') : value));
  return text(a) === text(b);
}

const kind = (value) => (Array.isArray(value) ? 'list' : value === null ? 'null' : typeof value);

/** Whether `value` is made like `like`: a list's entries like its first one, an object with at least the fields of the other. */
function fits(value, like) {
  if (kind(value) !== kind(like)) return false;
  if (Array.isArray(like)) return like.length === 0 || value.every((entry) => fits(entry, like[0]));
  return !isObject(like) || Object.keys(like).every((field) => fits(value[field], like[field]));
}

/** A form's kept values as today's form has them: what is missing or does not fit comes from `like`, unknown fields are left out. */
export function fitted(values, like) {
  if (!isObject(like)) return fits(values, like) ? values : like;
  return Object.fromEntries(Object.keys(like).map((field) => [field, fits(values?.[field], like[field]) ? values[field] : like[field]]));
}

/**
 * A form's note about its draft `key`: hidden without changes, else it says that there are unsaved changes and offers to discard them (a second
 * click confirms), which calls `discard`; if that resolves to false, nothing was discarded and `discard` has said why. `show(state)` changes it (a
 * `draft.*` text, or '' for none), `state()` is the one it shows. The note changes only with the state, never with each key press, and each state is
 * announced. `newer(state)` makes the node that shows a newer version below it, or null; `words(state)` names the text, if it is another one than the
 * state's, alone or as `[name, values]`; null shows no note.
 */
export function draftNote(key, discard, { newer = () => null, words = (state) => state } = {}) {
  const text = el('p');
  const button = confirmButton(t('draft.discard'), t('draft.discardConfirm'), async () => {
    if (await discard() === false) return;
    dropDrafts(key);
    show('discarded');
  });
  const version = el('div', { class: 'draft-newer', hidden: true });
  const node = el('div', { class: 'msg msg-info draft-note', hidden: true }, text, button, version);
  let state = '';
  function show(next) {
    if (next === state) return;
    state = next;
    const says = next === '' ? null : words(next);
    node.hidden = says === null;
    text.textContent = says === null ? '' : t(`draft.${[says].flat()[0]}`, [says].flat()[1]);
    button.hidden = next === 'discarded' || next === 'saving';
    const below = newer(next);
    version.hidden = below === null;
    version.replaceChildren(...(below === null ? [] : [below]));
    tellNote(key, node, says === null ? null : text.textContent);
  }
  return { node, show, state: () => state };
}

/**
 * Keeps what is typed into `form` as the draft `key`, and brings back what was kept. `saved` is the saved version as the form's values;
 * `read()` gives the values the form holds and `write(values)` puts such values into it; `latest()` asks the server for the saved version (left
 * out for something new). Returns the form's `note`, to be placed where the user saves: hidden without changes, else it says that there are
 * unsaved changes and offers to discard them.
 *
 * `save(send)` saves: `send(values, now)` sends them, over the version `now`, and returns the version saved (nothing when the form is done with). It resolves to whether
 * they were saved: if another version was saved since the draft began, it only says so, and the next save replaces that one. A draft kept by
 * another version of the app may not fit the form: see {@link fitted}. While the draft is being saved, `save` sends nothing and says so in the
 * note. What was typed on meanwhile stays as unsaved changes, and a save refused after its form was gone says why in the form that comes next.
 * `separate`: the form's fields are saved one by one, so what was saved since in fields the user left alone just moves into the form.
 * `beside(version, values)` makes the node that shows a newer version next to the user's text. `savedAway()` is called when something new was
 * saved from the form of a page that was rebuilt since, and to the other one `save` resolves as not saved: this form had its text and is empty
 * now, unless the user has typed on (then there is a draft).
 * `close()` remembers that the user closed the form without saving. For a form whose saved version the page keeps up with by itself: `read(base)`
 * gives `base`, the version the form stands on, when the form holds the same as that; `follow(version)` tells it of the version now, and typed
 * text stays as it is; `clear()` drops the draft because its text was saved after all. `words` is {@link draftNote}'s, if the usual ones do not fit.
 */
export function keepDraft(form, key, { saved, read: readValues, write: writeForm, latest, separate = false, beside = null, savedAway = null, words = null }) {
  const isNewer = (state) => state === 'newer' || state === 'newerAgain';
  /** What the note said before "still being saved", which it says again if that save changes nothing here. */
  let before = '';
  const standing = () => (state() === 'saving' ? before : state());
  const readForm = () => readValues(base);
  let refusal = null;
  const { node: note, show, state } = draftNote(key, () => {
    setSaved(base);
    // The button that had the focus goes away.
    form.querySelector('button[type="submit"]')?.focus();
  }, {
    newer: (next) => (beside && isNewer(next) ? beside(base, readForm()) : null),
    words: (next) => {
      const says = words ? words(next) : beside && isNewer(next) && !separate ? `${next}Beside` : next;
      return next === 'refused' ? [says, { reason: refusal.text ?? errorText(refusal.code) }] : says;
    },
  });
  let base;
  let clean;
  let closed = false;

  /** Shows the saved version in the form, and remembers how the form reads it. */
  function setSaved(version) {
    base = version;
    writeForm(version);
    clean = readForm();
  }

  /** Typed `values`, begun from version `from`, on top of version `now`: a separate field the user left alone follows the new version. */
  const onto = (values, from, now) => (separate
    ? Object.fromEntries(Object.entries(values).map(([field, value]) => [field, same(value, from[field]) ? now[field] : value]))
    : values);

  /** Whether saving `values`, begun from version `from`, would replace something in version `now` that the user has not seen. */
  const replaces = (values, from, now) => (separate
    ? Object.keys(values).some((field) => !same(values[field], from[field]) && !same(now[field], from[field]) && !same(values[field], now[field]))
    : !same(now, from));

  const keep = (values) => setDraft(key, {
    base, values, newer: isNewer(standing()), ...(closed ? { closed } : {}), ...(standing() === 'refused' ? { refused: refusal } : {}),
  });

  /** Whether this is the form of its draft that was made last. */
  const isShown = () => forms.get(key) === me;

  /** Another version was saved meanwhile: it moves in under what the user typed. Whether saving that would replace something they have not seen. */
  function moveOnto(now) {
    const values = readForm();
    const stop = replaces(values, base, now);
    const mine = onto(values, base, now);
    setSaved(now);
    writeForm(mine);
    if (!stop || same(readForm(), clean)) return false;
    // A form that is gone must not say it, nor keep its older text, when another one is there.
    if (!isShown()) return true;
    // Each newer version changes the words, so the user sees that there is yet another one.
    show(standing() === 'newer' ? 'newerAgain' : 'newer');
    keep(readForm());
    return true;
  }

  function update() {
    const values = readForm();
    if (same(values, clean)) {
      dropDrafts(key);
      if (state() !== 'discarded') show('');
    } else if (!same(values, drafts[key]?.values)) {
      if (isNewer(standing())) show(standing());
      else if (state() !== 'restored') show('unsaved');
      keep(values);
    }
  }

  async function save(send) {
    if (saving.has(key)) {
      before = standing();
      show('saving');
      return false;
    }
    saving.add(key);
    try {
      const now = latest ? await latest() : base;
      if (!same(now, base)) {
        const stopped = moveOnto(now);
        if (!isShown()) forms.get(key)?.moveOnto(now);
        if (stopped) return false;
      }
      const values = readForm();
      const version = await send(values, now);
      const shown = forms.get(key);
      shown?.saveEnded(version, values);
      if (version || !shown || shown === me) return true;
      shown.savedAway?.();
      return false;
    } catch (error) {
      // Who called says why, if their page is still there.
      if (!isShown() || !form.isConnected) forms.get(key)?.saveRefused(error);
      throw error;
    } finally {
      saving.delete(key);
      forms.get(key)?.saveOver();
    }
  }

  function follow(version) {
    // What a save under way finds or brings is told at its end.
    if (saving.has(key) || same(version, base)) return;
    if (same(readForm(), clean)) {
      setSaved(version);
      if (state() === 'discarded') show('');
      return;
    }
    base = version;
    clean = version;
    const values = readForm();
    if (same(values, clean)) {
      dropDrafts(key);
      show('');
    } else {
      show(state() === 'newer' ? 'newerAgain' : 'newer');
      keep(values);
    }
  }

  function clear() {
    setSaved(base);
    dropDrafts(key);
    show('');
  }

  /** `values` were saved, as `version` (none for something new): by this form, or by the one before the page was rebuilt. */
  function saveEnded(version, values) {
    const typed = drafts[key]?.values;
    if (!typed || same(typed, values)) {
      setSaved(version ?? saved);
      dropDrafts(key);
      show('');
      return;
    }
    // Typed on while the request was under way: that is a draft of the version just saved, or of something else that is new.
    if (version) {
      base = version;
      clean = values;
    }
    show('unsaved');
    keep(typed);
  }

  /** A save failed whose form is gone: this one says why, or, if it is gone too, the one that comes next. */
  function saveRefused({ code, text }) {
    if (!hasDraft(key)) return;
    refusal = { code, text };
    show('refused');
    keep(readForm());
  }

  /** No save is under way any more. */
  function saveOver() {
    if (state() === 'saving') show(before);
  }

  const me = { saveEnded, saveRefused, saveOver, moveOnto, savedAway };

  function bringBack(draft) {
    const from = fitted(draft.base, saved);
    const values = fitted(draft.values, clean);
    try {
      writeForm(onto(values, from, saved));
    } catch {
      // Whatever is wrong with it, the page must work.
      setSaved(saved);
    }
    if (same(readForm(), clean)) {
      dropDrafts(key);
      return;
    }
    // Something new has no saved version, only what its form starts with.
    const newer = draft.newer || (latest && replaces(values, from, saved));
    refusal = isObject(draft.refused) ? draft.refused : null;
    show(newer ? 'newer' : refusal ? 'refused' : 'restored');
    keep(readForm());
  }

  setSaved(saved);
  if (hasDraft(key)) bringBack(drafts[key]);
  forms.set(key, me);
  // Clicks too: some values change with buttons (attribute values, rows of a list).
  for (const type of ['input', 'change', 'click']) form.addEventListener(type, update);

  return {
    note,
    save,
    follow,
    clear,
    close() {
      closed = true;
      if (!hasDraft(key)) return;
      drafts[key].closed = true;
      persist();
    },
  };
}

/**
 * Stands in for a form that is not open: says (`text`) that it has unsaved changes and opens it (`open`, null while it cannot be), or drops them
 * and calls `discarded`, if given.
 * `update()` looks again, `hide()` is for when the form is open. `opening`: the page opens the form by itself, so screen readers are not told of
 * a note that is gone at once.
 */
export function waitingDraft(key, open, { text = t('draft.waiting'), discarded = null, opening = false } = {}) {
  const discard = discarded && confirmButton(t('draft.discard'), t('draft.discardConfirm'), () => {
    dropDrafts(key);
    announce(t('draft.discarded'));
    discarded();
  });
  discard?.setAttribute('aria-description', text);
  const node = el('div', { class: 'msg msg-info draft-note' },
    el('p', {}, text),
    open && el('button', { type: 'button', class: 'btn btn-small', 'aria-description': text, onclick: open }, t('draft.continue')),
    discard);
  const show = (shown, told) => {
    node.hidden = !shown;
    tellNote(`${key} waiting`, node, told ? text : null);
  };
  const update = () => show(hasDraft(key), hasDraft(key));
  show(hasDraft(key), hasDraft(key) && !opening);
  return { node, update, hide: () => show(false, false) };
}

/**
 * The list of a page's forms under `prefix` that have unsaved changes and are not open: `text(key)` says which one it is, `open(key)` opens it
 * unless `canOpen(key)` says that it cannot be for now, and `discarded(key)` is called once its changes were dropped. `show(openKey)` looks
 * again; a note that says the same stays the same node, so it is announced once however often the page looks.
 */
export function waitingDrafts(prefix, { text, open, canOpen = () => true, discarded }) {
  const node = el('div', { class: 'draft-list' });
  let notes = new Map();
  function show(openKey) {
    const before = notes;
    notes = new Map(draftKeys(prefix).filter((key) => key !== openKey).map((key) => {
      const says = text(key);
      const known = before.get(key);
      if (known?.says === says && !known.node.hidden) return [key, known];
      return [key, { says, ...waitingDraft(key, canOpen(key) ? () => open(key) : null, { text: says, discarded: () => discarded(key) }) }];
    }));
    node.replaceChildren(...[...notes.values()].map((note) => note.node));
  }
  // Saved after all, by a save that was still under way: nothing waits any more.
  whileShown(node, () => notes.forEach((note, key) => { if (!hasDraft(key)) note.hide(); }));
  return { node, show };
}
