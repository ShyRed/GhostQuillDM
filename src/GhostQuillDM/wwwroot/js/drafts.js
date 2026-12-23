// Drafts (#91, docs/spec.md §8): what a user typed into a form but has not saved is kept in this tab until they save or discard it, so it
// survives leaving the page, a rebuild of it and a reload. Nothing of it goes to the server. The drafts live in memory with a copy in
// sessionStorage (per tab; without site data only the memory is left), under keys that start with the adventure's id, e.g. `12/settings` or
// `12/characters/3/details`. They belong to one signed-in session of the browser: `gq.session` in localStorage changes whenever someone
// signs out or another user signs in, and drafts of an older session are dropped, in every tab.
import { confirmButton, el } from './dom.js';
import { t } from './i18n.js';

const DRAFTS_KEY = 'gq.drafts';
const SESSION_KEY = 'gq.session';
// Attribute values and settings can be changed only until the adventure starts.
const SETUP_ONLY = /\/(settings|attributes)$/;

// Per key: `base`, the saved version the draft started from; `values`, what the form holds; `newer`, whether another version was saved since;
// `closed`, whether the user closed the form without saving.
let drafts = {};
let session = null;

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
}

const newSession = (user) => `${user}:${Math.random().toString(36).slice(2)}`;

/** For signed-in user `userId`: brings back the drafts this tab kept for them, and drops everyone else's. */
export function startDrafts(userId) {
  const known = read('localStorage', SESSION_KEY) ?? session;
  const current = known?.startsWith(`${userId}:`) ? known : newSession(userId);
  if (current !== known) write('localStorage', SESSION_KEY, current);
  if (current === session) return;
  session = current;
  let kept = null;
  try { kept = JSON.parse(read('sessionStorage', DRAFTS_KEY)); } catch { /* unreadable: nothing kept */ }
  drafts = kept?.session === session ? kept.drafts : {};
  persist();
}

/** At sign-out: drops every draft, in the browser's other tabs too. */
export function endDrafts() {
  session = newSession('');
  drafts = {};
  persist();
  write('localStorage', SESSION_KEY, session);
}

/** Someone signed out, or another user signed in, in another tab: drops this tab's drafts and calls `then`. */
export function onSessionChange(then) {
  window.addEventListener('storage', (event) => {
    if (event.key !== SESSION_KEY || event.newValue === session) return;
    session = null;
    drafts = {};
    persist();
    then();
  });
}

export const hasDraft = (key) => key in drafts;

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

/** Drops the drafts the adventure's state no longer lets anyone save. */
export function settleDrafts({ id, state }) {
  if (state === 'finished') dropDrafts(`${id}/`);
  else if (state !== 'setup') dropWhere((key) => key.startsWith(`${id}/`) && SETUP_ONLY.test(key));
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

/**
 * Keeps what is typed into `form` as the draft `key`, and brings back what was kept. `saved` is the saved version as the form's values;
 * `read()` gives the values the form holds and `write(values)` puts such values into it; `latest()` asks the server for the saved version (left
 * out for something new). Returns the form's `note`, to be placed where the user saves: hidden without changes, else it says that there are
 * unsaved changes and offers to discard them.
 *
 * `save(send)` saves: `send(values)` sends them and returns the version saved (nothing when the form is done with). It resolves to whether
 * they were saved: if another version was saved since the draft began, it only says so, and the next save replaces that one.
 * `close()` remembers that the user closed the form without saving.
 */
export function keepDraft(form, key, { saved, read: readForm, write: writeForm, latest }) {
  const text = el('p');
  const discard = confirmButton(t('draft.discard'), t('draft.discardConfirm'), () => {
    setSaved(base);
    dropDrafts(key);
    show('discarded');
    // The button that had the focus is gone.
    form.querySelector('button[type="submit"]')?.focus();
  });
  const note = el('div', { class: 'msg msg-info draft-note', hidden: true }, text, discard);
  let base;
  let clean;
  let state = '';
  let saving = false;

  /** Shows the saved version in the form, and remembers how the form reads it. */
  function setSaved(version) {
    base = version;
    writeForm(version);
    clean = readForm();
  }

  /** The page changes only with the state, never with each key press: it is a live region, which screen readers read out. */
  function show(next) {
    if (next === state) return;
    state = next;
    note.hidden = next === '';
    text.textContent = next === '' ? '' : t(`draft.${next}`);
    discard.hidden = next === 'discarded';
  }

  function keep(values) {
    drafts[key] = { base, values, newer: state === 'newer' };
    persist();
  }

  function update() {
    const values = readForm();
    if (same(values, clean)) {
      dropDrafts(key);
      if (state !== 'discarded') show('');
    } else if (!same(values, drafts[key]?.values)) {
      if (state === '' || state === 'discarded') show('unsaved');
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
          show('newer');
          keep(readForm());
          return false;
        }
      }
      const version = await send(values);
      const typed = drafts[key]?.values;
      if (!version || !typed || same(typed, values)) {
        dropDrafts(key);
        show('');
      } else {
        // Typed on while the request was under way: that is a draft of the version just saved.
        show('unsaved');
        base = version;
        keep(typed);
      }
      base = version ?? base;
      clean = values;
      return true;
    } finally {
      saving = false;
    }
  }

  setSaved(saved);
  const draft = drafts[key];
  if (draft) {
    writeForm(draft.values);
    if (same(readForm(), clean)) {
      dropDrafts(key);
    } else {
      show(draft.newer || !same(draft.base, saved) ? 'newer' : 'restored');
      keep(readForm());
    }
  }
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
  const update = () => { node.hidden = !hasDraft(key); };
  update();
  return { node, update };
}
