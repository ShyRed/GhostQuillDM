// The unsaved settings of an adventure in Setup, step by step (#99, ADR-0034, docs/spec.md §3 and §8). Each part of the settings is a draft of its
// own (drafts.js), and is saved setting by setting against the value it replaces (ADR-0033): what somebody else changed is taken over, and only
// a setting both changed is asked about. No page here: views/setup.js shows the fields and the questions.
import { api } from './api.js';
import { draftNote, draftOf, dropDrafts, fitted, hasDraft, setDraft } from './drafts.js';

export const STEPS = ['basics', 'story', 'boundaries', 'rules', 'players', 'start'];

// The turn deadline is saved by a request of its own.
const DEADLINE = 'turnDeadlineSeconds';
/** What each part holds: a step, or the attributes, which the Rules step changes only when the host applies them. */
const PARTS = {
  basics: ['title'],
  story: ['premise', 'genre', 'tone'],
  boundaries: ['lines', 'veils'],
  rules: ['deathMode', 'maxPlayers', 'maxHp', DEADLINE, 'providerId'],
  attributes: ['attributes', 'attributeMin', 'attributeMax'],
};
const NUMBERS = new Set(['maxPlayers', 'maxHp', 'providerId', 'attributeMin', 'attributeMax', DEADLINE]);

/** Whether the user prepares this adventure: then its page is the setup, which starts it. */
export const isHostsSetup = (adventure) => adventure.role === 'host' && adventure.state === 'setup';

export const setupUrl = (id, step) => `#/adventures/${id}/setup/${step}`;

const url = (id) => `/api/adventures/${id}`;
const draftKey = (id, part) => `${id}/settings/${part}`;

/** Whether `part` of the settings has unsaved changes. */
export const isUnsaved = (id, part) => hasDraft(draftKey(id, part));

/** The steps with unsaved changes; the attributes are not among them. */
export const unsavedSteps = (id) => STEPS.filter((step) => isUnsaved(id, step));

/** The part's settings as the adventure has them, in the form its fields hold them: as text, a value that is not set as the empty one. */
const settingsOf = (adventure, part) => Object.fromEntries(PARTS[part].map((name) => {
  const value = adventure[name];
  return [name, Array.isArray(value) ? value : String(value ?? '')];
}));

/** What the server is sent for a field's text. A null has to be there, as responses leave it out; a number that is none is one the server refuses. */
function sent(name, value) {
  if (!NUMBERS.has(name)) return value;
  const number = Number(value);
  return value === '' || !Number.isInteger(number) || Math.abs(number) > 1e9 ? null : number;
}

/** Whether two values are the same to the server, which trims texts; a browser may write a line break differently. */
export function same(a, b) {
  const plain = (value) => (Array.isArray(value) ? value.map(plain) : String(value).trim().replace(/\r\n?/g, '\n'));
  return JSON.stringify(plain(a)) === JSON.stringify(plain(b));
}

const sameAll = (a, b) => Object.keys(b).every((name) => same(a[name], b[name]));

/**
 * Brings unsaved `values`, which began from `base`, together with the version `now` on the server. A setting not changed here is taken over; one
 * changed here stays. `asked` are those somebody else changed to something different: they keep their old base, so they cannot be saved before
 * the host decides. `refused` are the ones the server named itself.
 */
function merge(base, values, now, refused = []) {
  const merged = { base: {}, values: {}, asked: [] };
  for (const name of Object.keys(now)) {
    const untouched = same(values[name], base[name]);
    const open = !untouched && !same(values[name], now[name]) && (refused.includes(name) || !same(base[name], now[name]));
    merged.values[name] = untouched ? now[name] : values[name];
    merged.base[name] = open ? base[name] : now[name];
    if (open) merged.asked.push(name);
  }
  return merged;
}

/** The draft of `part` beside the version on the server, or null without one. One that another version of the app kept may not fit. */
function merged(id, part, now) {
  const draft = draftOf(draftKey(id, part));
  return draft && merge(fitted(draft.base, now), fitted(draft.values, now), now);
}

/**
 * Saves what differs between `base` and `values`. Resolves to the adventure as it is now and whether they were saved: not when somebody else
 * changed one of the settings (`refused`: which ones). `stored(adventure)` is told when the settings are saved but the deadline is still to come.
 */
async function send(id, part, base, values, stored = () => {}) {
  const changed = PARTS[part].filter((name) => !same(values[name], base[name]));
  const changes = changed.filter((name) => name !== DEADLINE).map((name) => [name, { from: sent(name, base[name]), to: sent(name, values[name]) }]);
  let adventure;
  try {
    adventure = await api('PATCH', url(id), Object.fromEntries(changes));
  } catch (error) {
    if (error.code !== 'settings_changed') throw error;
    return { adventure: await api('GET', url(id)), saved: false, refused: error.fields };
  }
  if (!changed.includes(DEADLINE)) return { adventure, saved: true };
  stored(adventure);
  // Its request knows no replaced value, so it is compared here, with the answer just received.
  const now = settingsOf(adventure, part)[DEADLINE];
  if (same(now, values[DEADLINE])) return { adventure, saved: true };
  if (!same(now, base[DEADLINE])) return { adventure, saved: false, refused: [DEADLINE] };
  return { adventure: await api('PUT', `${url(id)}/turn-deadline`, { seconds: sent(DEADLINE, values[DEADLINE]) }), saved: true };
}

// The saves under way. A page of the setup waits for them, so it never shows the version before.
const running = new Set();

function track(save) {
  running.add(save);
  const done = () => { running.delete(save); };
  save.then(done, done);
  return save;
}

export const savesDone = () => Promise.allSettled([...running]);

// Why a step was not saved, for the page the host went to meanwhile.
let failure = null;

/** Keeps for the next page of the setup why `step` could not be saved; `code` as in {@link takeFailure}. */
export function keepFailure(id, step, code) {
  failure = { id, step, code };
}

/** The step left last that could not be saved, `{ id, step, code }` (`code` is null when somebody else changed the same), once. */
export function takeFailure() {
  const taken = failure;
  failure = null;
  return taken;
}

/**
 * Saves the unsaved steps one after the other, without their forms (from the checklist). Resolves to null, or to the first one that could not be
 * saved, which is also kept for {@link takeFailure}: the host may be on another page by then.
 */
export const saveSteps = (id) => track((async () => {
  failure = null;
  const failed = (step, code) => {
    keepFailure(id, step, code);
    return failure;
  };
  for (const step of unsavedSteps(id)) {
    try {
      const now = merged(id, step, settingsOf(await api('GET', url(id)), step));
      if (now.asked.length > 0 || !(await send(id, step, now.base, now.values)).saved) return failed(step, null);
    } catch (error) {
      return failed(step, error.code);
    }
    dropDrafts(draftKey(id, step));
  }
  return null;
})());

/**
 * Keeps what is typed into the fields of `part` as its draft, and brings back what was kept. `root` holds the fields; `read()` gives their values and
 * `write(values, event)` sets some of them, `event` being 'discard' when the host discards the changes; `ask(name, other, answer)` shows the question about
 * a setting somebody else changed to `other` (null: no question), which calls `answer(mine)`. `fresh(adventure)` is told of each newer version the
 * server sent, `refocus()` puts the focus somewhere when "Discard changes" goes away with it, and `words` is {@link draftNote}'s. `sending()` is
 * called when the values are sent, and returns what to call once they are saved.
 *
 * Returns the `note` about unsaved changes; `save()`, which resolves to the saved adventure, or to null when a question is open or something was
 * typed meanwhile, and rejects when the server refuses; `leave()`, which saves for a host who goes on to another step; and `drop()`.
 */
export function keepSettings(root, id, part, adventure, { read, write, ask, fresh, refocus, words, sending = () => () => {} }) {
  const key = draftKey(id, part);
  // The version on the server, and the one each unsaved value began from: the same but for the settings that are asked about.
  let now = settingsOf(adventure, part);
  let base = now;
  let asked = [];
  // The other version each question shows.
  let others = {};
  // The save under way, if there is one.
  let saving = null;

  const { node, show, state } = draftNote(key, () => {
    reset();
    refocus();
  }, { words });

  function reset() {
    base = now;
    write(now, 'discard');
    question([]);
  }

  /** Asks about the settings `names`, and no longer about others. A question that stands is asked anew only when the other version changed. */
  function question(names) {
    for (const name of asked.filter((n) => !names.includes(n))) ask(name, null);
    const standing = names.filter((name) => asked.includes(name) && same(others[name], now[name]));
    asked = names;
    others = Object.fromEntries(names.map((name) => [name, now[name]]));
    for (const name of names) {
      if (standing.includes(name)) continue;
      ask(name, now[name], (mine) => {
        base = { ...base, [name]: now[name] };
        if (!mine) write({ [name]: now[name] });
        question(asked.filter((n) => n !== name));
        update();
      });
    }
  }

  /** After each change of the fields. */
  function update(note = 'unsaved') {
    const values = read();
    if (sameAll(values, now)) {
      base = now;
      if (asked.length > 0) question([]);
      dropDrafts(key);
      if (state() !== 'discarded') show('');
      return;
    }
    const settled = asked.filter((name) => same(values[name], now[name]));
    if (settled.length > 0) {
      for (const name of settled) base = { ...base, [name]: now[name] };
      question(asked.filter((name) => !settled.includes(name)));
    }
    if (state() === '' || state() === 'discarded') show(note);
    const kept = draftOf(key);
    if (!kept || JSON.stringify([kept.base, kept.values]) !== JSON.stringify([base, values])) setDraft(key, { base, values });
  }

  /** Another version is on the server: `from` is what the fields' values began from. */
  function take(version, from, refused) {
    adventure = version;
    fresh(version);
    now = settingsOf(version, part);
    const values = read();
    const next = merge(from, values, now, refused);
    base = next.base;
    // Only what changes: writing into a field moves its cursor.
    write(Object.fromEntries(Object.entries(next.values).filter(([name, value]) => !same(value, values[name]))));
    question(next.asked);
    update();
  }

  function save() {
    if (saving || asked.length > 0) return Promise.resolve(null);
    saving = sendAll().finally(() => { saving = null; });
    return saving;
  }

  async function sendAll() {
    if (!isUnsaved(id, part)) return adventure;
    // A refused request saves nothing. Nothing may be left to ask, as when somebody else typed the same: then the rest is sent again.
    for (let tries = 0; tries < 3; tries++) {
      const values = read();
      const saved = sending();
      const answer = await send(id, part, base, values, (version) => take(version, { ...values, [DEADLINE]: base[DEADLINE] }));
      if (answer.saved) saved();
      take(answer.adventure, answer.saved ? values : base, answer.refused);
      if (answer.saved) return isUnsaved(id, part) ? null : adventure;
      if (asked.length > 0) return null;
    }
    return null;
  }

  write(now);
  const kept = merged(id, part, now);
  if (kept) {
    base = kept.base;
    write(kept.values);
    question(kept.asked);
    update('restored');
  }
  // Clicks too: some values change with buttons.
  for (const type of ['input', 'change', 'click']) root.addEventListener(type, () => update());

  return {
    note: node,
    save: () => track(save()),
    leave: () => track((async () => {
      // "Save and continue" may be saving already. If that fails, so does this, and it is said then.
      await saving?.catch(() => {});
      try {
        // What is typed while a save is under way is sent after it; until the next step is there, the fields of this one are.
        for (let tries = 0; tries < 5 && isUnsaved(id, part) && asked.length === 0; tries++) await save();
        if (asked.length > 0) keepFailure(id, part, null);
      } catch (error) {
        keepFailure(id, part, error.code);
      }
    })()),
    drop() {
      dropDrafts(key);
      reset();
    },
  };
}
