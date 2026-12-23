// Drafts (#91, docs/spec.md §8): what a user typed into a form but has not saved is kept in this tab until they save or discard it, so it
// survives leaving the page, a rebuild of it and a reload. Nothing of it goes to the server. The drafts live in memory with a copy in
// sessionStorage (per tab; without site data only the memory is left), under keys that start with the adventure's id, e.g.
// `12/settings/story` or `12/characters/3/details`. They belong to one signed-in session of the browser: `gq.session` in localStorage changes whenever someone
// signs out or another user signs in, and drafts of an older session are dropped, in every tab. A session that only expired leaves them.
import { announce, confirmButton, el } from './dom.js';
import { t } from './i18n.js';

const DRAFTS_KEY = 'gq.drafts';
const SESSION_KEY = 'gq.session';
// Attribute values and settings can be changed only until the adventure has started.
const SETUP_ONLY = /\/settings\/|\/attributes$/;

// Per key: `base`, the saved version the draft started from; `values`, what the form holds; `newer`, whether another version was saved since;
// `closed`, whether the user closed the form without saving.
let drafts = {};
// Null while nobody is signed in in this tab, or while it is not known who: nothing is kept then.
let session = null;
// The newest form of each key: a save that ends after its page was rebuilt is told to the form shown now.
const forms = new Map();
// What to call when the drafts change, by the node it is for (see whileShown).
const shown = new Map();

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
  const any = Object.keys(drafts).length > 0;
  write('sessionStorage', DRAFTS_KEY, any ? JSON.stringify({ session, drafts }) : null);
  // Only while there is something to lose: the listener keeps some browsers from caching the page.
  globalThis.window?.[any ? 'addEventListener' : 'removeEventListener']?.('beforeunload', warn);
  for (const [node, entry] of shown) {
    if (node.isConnected) entry.attached = true;
    else if (entry.attached) {
      shown.delete(node);
      continue;
    }
    entry.update();
  }
}

/** Calls `update` whenever the drafts change, until `node` has left the page. */
export function whileShown(node, update) {
  shown.set(node, { update, attached: node.isConnected });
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

/** For signed-in user `userId`: brings back the drafts this tab kept for them, and drops everyone else's. */
export function startDrafts(userId) {
  const known = read('localStorage', SESSION_KEY) ?? session;
  const current = known?.startsWith(`${userId}:`) ? known : newSession(userId);
  if (current !== known) write('localStorage', SESSION_KEY, current);
  if (current === session) return;
  session = current;
  const kept = keptCopy();
  drafts = kept?.session === session && isObject(kept.drafts) ? Object.fromEntries(Object.entries(kept.drafts).filter(([, d]) => isObject(d))) : {};
  persist();
}

/**
 * Nobody is signed in: drops the copy this tab kept if its session was ended by a sign-out (the tab was closed before it and opened again
 * after it). After a session that only expired it stays, for the same user's next sign-in.
 */
export function dropEndedDrafts() {
  if (keptCopy()?.session !== read('localStorage', SESSION_KEY)) write('sessionStorage', DRAFTS_KEY, null);
}

/** At sign-out: drops every draft, in the browser's other tabs too. */
export function endDrafts() {
  session = null;
  forget();
  write('localStorage', SESSION_KEY, newSession(''));
}

/** Someone signed out, or another user signed in, in another tab: drops this tab's drafts and calls `then`. */
export function onSessionChange(then) {
  window.addEventListener('storage', (event) => {
    if (event.key !== SESSION_KEY || event.newValue === session) return;
    session = null;
    forget();
    then();
  });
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

/** Whether a newer version was saved since the draft began. */
export const draftNewer = (key) => hasDraft(key) && drafts[key].newer === true;

/** Whether some draft can be saved only until its adventure has started. */
export const hasSetupDraft = () => Object.keys(drafts).some((key) => SETUP_ONLY.test(key));

/** Whether there is a draft whose form was still open when its page went away. */
export const draftOpen = (key) => hasDraft(key) && !drafts[key].closed;

function dropWhere(test) {
  const gone = Object.keys(drafts).filter(test);
  if (gone.length === 0) return;
  for (const key of gone) delete drafts[key];
  persist();
}

/** Drops the draft `prefix`, or every draft under it when it ends in a slash. */
export const dropDrafts = (prefix) => dropWhere((key) => key === prefix || (prefix.endsWith('/') && key.startsWith(prefix)));

/**
 * Drops the drafts the adventure no longer lets anyone save. `turn` is its newest written DM turn, if there is one: until the opening is written
 * the start can still fail and bring the adventure back to Setup (ADR-0014), so what can be saved only there is kept until then.
 */
export function settleDrafts({ id, state, turn }) {
  if (state === 'finished') dropDrafts(`${id}/`);
  else if (state !== 'setup' && turn != null) dropWhere((key) => key.startsWith(`${id}/`) && SETUP_ONLY.test(key));
}

/** The same for the user's whole adventure list: an adventure not in it was deleted, or is no longer theirs. */
export function settleDraftsByList(adventures) {
  const open = new Set(adventures.filter((a) => a.role !== 'requested').map((a) => String(a.id)));
  dropWhere((key) => !open.has(key.split('/')[0]));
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
 * click confirms), which calls `discard`. `show(state)` changes it (a `draft.*` text, or '' for none), `state()` is the one it shows. The note
 * changes only with the state, never with each key press, and each state is announced.
 */
export function draftNote(key, discard) {
  const text = el('p');
  const button = confirmButton(t('draft.discard'), t('draft.discardConfirm'), () => {
    discard();
    dropDrafts(key);
    show('discarded');
  });
  const node = el('div', { class: 'msg msg-info draft-note', hidden: true }, text, button);
  let state = '';
  function show(next) {
    if (next === state) return;
    state = next;
    node.hidden = next === '';
    text.textContent = next === '' ? '' : t(`draft.${next}`);
    button.hidden = next === 'discarded';
    tellNote(key, node, next === '' ? null : text.textContent);
  }
  return { node, show, state: () => state };
}

/**
 * Keeps what is typed into `form` as the draft `key`, and brings back what was kept. `saved` is the saved version as the form's values;
 * `read()` gives the values the form holds and `write(values)` puts such values into it; `latest()` asks the server for the saved version (left
 * out for something new). Returns the form's `note`, to be placed where the user saves: hidden without changes, else it says that there are
 * unsaved changes and offers to discard them.
 *
 * `save(send)` saves: `send(values)` sends them and returns the version saved (nothing when the form is done with). It resolves to whether
 * they were saved: if another version was saved since the draft began, it only says so, and the next save replaces that one. A draft kept by
 * another version of the app may not fit the form: see {@link fitted}.
 * `close()` remembers that the user closed the form without saving.
 */
export function keepDraft(form, key, { saved, read: readForm, write: writeForm, latest }) {
  const { node: note, show, state } = draftNote(key, () => {
    setSaved(base);
    // The button that had the focus goes away.
    form.querySelector('button[type="submit"]')?.focus();
  });
  let base;
  let clean;
  let saving = false;

  /** Shows the saved version in the form, and remembers how the form reads it. */
  function setSaved(version) {
    base = version;
    writeForm(version);
    clean = readForm();
  }

  const keep = (values) => setDraft(key, { base, values, newer: state() === 'newer' || state() === 'newerAgain' });

  function update() {
    const values = readForm();
    if (same(values, clean)) {
      dropDrafts(key);
      if (state() !== 'discarded') show('');
    } else if (!same(values, drafts[key]?.values)) {
      if (state() === '' || state() === 'discarded') show('unsaved');
      keep(values);
    }
  }

  async function save(send) {
    if (saving) return false;
    saving = true;
    try {
      const now = latest ? await latest() : base;
      const values = readForm();
      if (!same(now, base)) {
        setSaved(now);
        writeForm(values);
        if (!same(readForm(), clean)) {
          // Each newer version changes the words, so the user sees that there is yet another one.
          show(state() === 'newer' ? 'newerAgain' : 'newer');
          keep(readForm());
          return false;
        }
      }
      const version = await send(values);
      (forms.get(key) ?? saveEnded)(version, values);
      return true;
    } finally {
      saving = false;
    }
  }

  /** `values` were saved, as `version`: by this form, or by the one before the page was rebuilt. */
  function saveEnded(version, values) {
    base = version ?? base;
    clean = values;
    const typed = drafts[key]?.values;
    if (!version || !typed || same(typed, values)) {
      dropDrafts(key);
      show('');
    } else {
      // Typed on while the request was under way: that is a draft of the version just saved.
      show('unsaved');
      keep(typed);
    }
  }

  function bringBack(draft) {
    try {
      writeForm(fitted(draft.values, clean));
    } catch {
      // Whatever is wrong with it, the page must work.
      setSaved(saved);
    }
    if (same(readForm(), clean)) {
      dropDrafts(key);
      return;
    }
    show(draft.newer || !same(fitted(draft.base, saved), saved) ? 'newer' : 'restored');
    keep(readForm());
  }

  setSaved(saved);
  if (hasDraft(key)) bringBack(drafts[key]);
  forms.set(key, saveEnded);
  // Clicks too: some values change with buttons (attribute values, rows of a list).
  for (const type of ['input', 'change', 'click']) form.addEventListener(type, update);

  return {
    note,
    save,
    close() {
      if (!hasDraft(key)) return;
      drafts[key].closed = true;
      persist();
    },
  };
}

/** Stands in for a form that is not open: says that it has unsaved changes and opens it. `update()` looks again. */
export function waitingDraft(key, open) {
  const node = el('div', { class: 'msg msg-info draft-note' },
    el('p', {}, t('draft.waiting')),
    el('button', { type: 'button', class: 'btn btn-small', onclick: open }, t('draft.continue')));
  const update = () => {
    node.hidden = !hasDraft(key);
    tellNote(`${key} waiting`, node, node.hidden ? null : t('draft.waiting'));
  };
  update();
  return { node, update };
}
