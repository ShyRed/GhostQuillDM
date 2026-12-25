// Ready-made story ideas and suggestions to tap, for the setup's Story and Boundaries steps (#112, ADR-0034, docs/spec.md §8). A tap only changes the
// step's fields; from there on it is like typed text (../settings-draft.js). The texts are in ../story-ideas.js.
import { announce, confirmButton, el } from '../dom.js';
import { draftOf, dropDrafts, fitted, setDraft } from '../drafts.js';
import { language, t } from '../i18n.js';
import { isUnsaved, same } from '../settings-draft.js';
import { STORY_IDEAS } from '../story-ideas.js';

const EMPTY = { premise: '', genre: '', tone: '' };
const sameStory = (a, b) => Object.keys(EMPTY).every((name) => same(a[name], b[name]));

/** The language of texts that become part of the adventure, for an element of a page that may be in another one. */
const langOf = (adventure) => (adventure.language === language() ? null : adventure.language);

const keyOf = (id) => `${id}/settings/idea`;

/** What the taps of an adventure replaced, as this tab kept it: `{ taps, saved }` as {@link storyIdeas} says. */
function keptTaps(id) {
  // Each tap is `{ title, before, filled }`, the last one at the end.
  const known = [{ title: '', before: EMPTY, filled: EMPTY }];
  const { taps, saved } = fitted(draftOf(keyOf(id)) ?? {}, { taps: known, saved: known });
  // What another version of the app kept may not fit.
  const real = (list) => list.filter((tap) => tap.title !== '');
  return { taps: real(taps), saved: real(saved) };
}

function keepTaps(id, taps, saved) {
  if (taps.length + saved.length > 0) setDraft(keyOf(id), { taps, saved });
  else dropDrafts(keyOf(id));
}

/**
 * The way back behind the saved version once `taps` are sent: until the answer is there, and if it gets lost, either version may be the saved one, so
 * it stays behind both. By content: after a reload the same tap is another object in each list.
 */
function behindBoth(taps, saved) {
  const inTaps = new Set(taps.map((tap) => JSON.stringify(tap)));
  return [...saved.filter((tap) => !inTaps.has(JSON.stringify(tap))), ...taps];
}

/** The Story step is being saved without its page, from the checklist. */
export function storySending(id) {
  const { taps, saved } = keptTaps(id);
  keepTaps(id, taps, behindBoth(taps, saved));
}

/**
 * The ideas as cards, over the `fields` premise, genre and tone. A tap replaces what they hold; the note below the cards says so and offers "Undo".
 *
 * What the taps replaced is kept in the tab, so none of them costs the host their own text. It is kept twice, as the step's draft keeps its values:
 * `taps` belongs to what the fields hold, `saved` to the version on the server. Saving makes `taps` the saved ones, discarding brings the saved ones
 * back, so neither can take away the way back behind an idea that was saved.
 *
 * Returns the `node`; `sending()`, called when the fields are sent, which returns what to call once they are saved; and `update(event)`, called after
 * each change of the fields: `event` is 'start' once a new page has its values, 'discard' when the host has discarded the changes, and else left out.
 */
export function storyIdeas(adventure, fields) {
  const { ideas } = STORY_IDEAS[adventure.language];
  const read = () => Object.fromEntries(fields.map((f) => [f.name, f.value()]));
  const write = (values) => { for (const f of fields) f.set(values[f.name]); };

  let { taps, saved } = keptTaps(adventure.id);
  const store = () => keepTaps(adventure.id, taps, saved);

  const text = el('p');
  const undo = confirmButton(t('setup.undo'), t('setup.undoConfirm'), () => {
    const { title, before } = taps.at(-1);
    taps = taps.slice(0, -1);
    write(before);
    announce(t('setup.undone', { name: title }));
    // The button goes away, or stands for the tap before.
    cards[ideas.findIndex((idea) => idea.title === title)]?.focus();
  }, 'btn btn-small', () => !sameStory(read(), taps.at(-1).filled));
  const note = el('div', { class: 'msg msg-info draft-note', hidden: true }, text, undo);

  function use(idea) {
    const values = read();
    if (!sameStory(values, idea)) {
      // Another idea in the place of an untouched one: what was there before the first is what counts.
      const last = taps.at(-1);
      const untouched = last && sameStory(values, last.filled);
      const filled = Object.fromEntries(Object.keys(EMPTY).map((name) => [name, idea[name]]));
      taps = [...(untouched ? taps.slice(0, -1) : taps), { title: idea.title, before: untouched ? last.before : values, filled }];
      write(filled);
    }
    announce(t('setup.ideaFilled', { name: idea.title }));
  }

  const cards = ideas.map((idea) => el('button', { type: 'button', class: 'idea', lang: langOf(adventure), onclick: () => use(idea) },
    el('strong', {}, idea.title), ' ', el('small', {}, idea.line)));

  function update(event) {
    const values = read();
    if (event === 'discard') taps = saved;
    // Nothing to bring back any more.
    while (taps.length > 0 && sameStory(values, taps.at(-1).before)) taps = taps.slice(0, -1);
    // Without a draft everything was saved, whichever way that was done.
    if (event === 'start' && !isUnsaved(adventure.id, 'story')) saved = taps;
    store();

    const last = taps.at(-1);
    note.hidden = !last;
    if (last) {
      const says = t(sameStory(values, last.filled) ? 'setup.ideaFilled' : 'setup.ideaChanged', { name: last.title });
      if (text.textContent !== says) text.textContent = says;
    }
    ideas.forEach((idea, i) => {
      if (sameStory(values, idea)) cards[i].setAttribute('aria-current', 'true');
      else cards[i].removeAttribute('aria-current');
    });
  }

  const heading = el('h2', { id: 'story-ideas' }, t('setup.ideas'));
  return {
    node: el('div', {}, heading, el('div', { class: 'ideas', role: 'group', 'aria-labelledby': 'story-ideas' }, cards), note),
    update,
    sending() {
      const sent = taps;
      saved = behindBoth(taps, saved);
      store();
      return () => {
        saved = sent;
        store();
      };
    },
  };
}

/** The words of a text in small letters, with a space around each: whether one text holds another is then a question of whole words. */
const words = (text) => ` ${text.normalize('NFC').toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(Boolean).join(' ')} `;

const withoutEnd = (text) => text.replace(/[\s,.;]+$/, '');

/**
 * Suggestions to tap for one `field`, none of which can be added again while it is in the text. In a text of `lines` each becomes a line of its own.
 * Otherwise it comes after the host's own words, and takes the place of a suggestion that stands there already, alone or after a comma.
 */
export function suggestions(adventure, field, { lines = false } = {}) {
  const texts = STORY_IDEAS[adventure.language][field.name];
  const isIn = (text) => words(field.value()).includes(words(text));

  function withText(text) {
    const value = field.value();
    if (lines) return value.trim() === '' ? text : value.endsWith('\n') ? value + text : `${value}\n${text}`;
    const own = withoutEnd(value);
    const comma = own.lastIndexOf(',');
    const isSuggestion = texts.some((other) => words(other) === words(own.slice(comma + 1)));
    const kept = isSuggestion ? withoutEnd(own.slice(0, Math.max(comma, 0))) : own;
    return kept === '' ? text : `${kept}, ${text}`;
  }

  const note = el('small', { class: 'hint suggestion-note' });
  // The text beside which the note is true.
  let full = null;

  function add(text) {
    if (isIn(text)) return;
    const next = withText(text);
    if (next.length > field.max) {
      full = field.value();
      note.textContent = t('setup.suggestionTooLong', { text, max: field.max });
      announce(note.textContent);
      return;
    }
    field.set(next);
    announce(t('setup.suggestionAdded', { text, field: field.label }));
  }

  // Not really disabled: the button that was pressed would lose the focus.
  const buttons = texts.map((text) => el('button', { type: 'button', class: 'suggestion', lang: langOf(adventure), onclick: () => add(text) }, text));
  return {
    node: el('div', { class: 'suggestions', role: 'group', 'aria-label': t('setup.suggestions', { field: field.label }) },
      lines ? el('small', { class: 'hint' }, t('setup.tapToAdd')) : null, buttons, note),
    update() {
      if (field.value() !== full) note.textContent = '';
      texts.forEach((text, i) => {
        if (isIn(text)) buttons[i].setAttribute('aria-disabled', 'true');
        else buttons[i].removeAttribute('aria-disabled');
      });
    },
  };
}
