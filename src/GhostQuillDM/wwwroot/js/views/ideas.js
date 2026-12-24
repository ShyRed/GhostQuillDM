// Ready-made story ideas and suggestions to tap, for the setup's Story and Boundaries steps (#112, ADR-0034, docs/spec.md §8). A tap only changes the
// step's fields; from there on it is like typed text (../settings-draft.js). The texts are in ../story-ideas.js.
import { announce, confirmButton, el } from '../dom.js';
import { draftOf, dropDrafts, fitted, setDraft } from '../drafts.js';
import { errorText, language, t } from '../i18n.js';
import { same } from '../settings-draft.js';
import { STORY_IDEAS } from '../story-ideas.js';

const EMPTY = { premise: '', genre: '', tone: '' };
const sameStory = (a, b) => Object.keys(EMPTY).every((name) => same(a[name], b[name]));

/** The language of texts that become part of the adventure, for an element of a page that may be in another one. */
const langOf = (adventure) => (adventure.language === language() ? null : adventure.language);

/**
 * The ideas as cards, over the `fields` premise, genre and tone. A tap replaces what they hold; the note below the cards says so and offers "Undo".
 * What was replaced is kept in the tab beside the step's draft, also after the step was saved, so a tap never costs the host their own text.
 *
 * Returns the `node`; `update(byHost)`, to be called after each change of the fields, by the host or by the page; and `discarded()`, for when the host
 * has discarded the step's changes.
 */
export function storyIdeas(adventure, fields) {
  const key = `${adventure.id}/settings/idea`;
  const { ideas } = STORY_IDEAS[adventure.language];
  const read = () => Object.fromEntries(fields.map((f) => [f.name, f.value()]));
  const write = (values) => { for (const f of fields) f.set(values[f.name]); };

  // What each tap replaced, `{ title, before, filled }`, the last one at the end. What another version of the app kept may not fit.
  let taps = fitted(draftOf(key) ?? {}, { taps: [{ title: '', before: EMPTY, filled: EMPTY }] }).taps.filter((tap) => tap.title !== '');

  function keep(next) {
    taps = next;
    if (taps.length > 0) setDraft(key, { taps });
    else dropDrafts(key);
  }

  const text = el('p');
  const undo = confirmButton(t('setup.undo'), t('setup.undoConfirm'), () => {
    const { title, before } = taps.at(-1);
    keep(taps.slice(0, -1));
    write(before);
    announce(t('setup.undone'));
    // The button goes away, or stands for the tap before.
    cards[ideas.findIndex((idea) => idea.title === title)]?.focus();
  }, 'btn btn-small', () => !sameStory(read(), taps.at(-1).filled));
  const note = el('div', { class: 'msg msg-info draft-note', hidden: true }, text, undo);

  function use(idea) {
    const values = read();
    const filled = Object.fromEntries(Object.keys(EMPTY).map((name) => [name, idea[name]]));
    if (!sameStory(values, filled)) {
      // Another idea in the place of an untouched one: what was there before the first is what counts.
      const last = taps.at(-1);
      const untouched = last && sameStory(values, last.filled);
      keep([...(untouched ? taps.slice(0, -1) : taps), { title: idea.title, before: untouched ? last.before : values, filled }]);
      write(filled);
    }
    announce(t('setup.ideaFilled', { name: idea.title }));
  }

  const cards = ideas.map((idea) => el('button', { type: 'button', class: 'idea', lang: langOf(adventure), onclick: () => use(idea) },
    el('strong', {}, idea.title), ' ', el('small', {}, idea.line)));

  function update(byHost) {
    const values = read();
    // Nothing to bring back any more. Not while the page is still putting its values into the fields.
    if (byHost && taps.length > 0 && sameStory(values, taps.at(-1).before)) keep(taps.slice(0, -1));
    const last = taps.at(-1);
    note.hidden = !last || sameStory(values, last.before);
    if (last) {
      const says = t('setup.ideaFilled', { name: last.title });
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
    discarded() {
      // The way back stays for an idea that was saved and is on the page again.
      const last = taps.findLastIndex((tap) => sameStory(read(), tap.filled));
      if (last < taps.length - 1) keep(taps.slice(0, last + 1));
      update(true);
    },
  };
}

/** The words of a text in small letters, with a space around each: whether one text holds another is then a question of whole words. */
const words = (text) => ` ${text.toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(Boolean).join(' ')} `;

/**
 * Suggestions to tap for one `field`, none of which can be added again while it is in the text. In a text of `lines` each becomes a line of its own.
 * Otherwise it takes the place of another suggestion, and stands beside the host's own words. Nothing the host has typed goes away.
 */
export function suggestions(adventure, field, { lines = false } = {}) {
  const texts = STORY_IDEAS[adventure.language][field.name];
  const isIn = (text) => words(field.value()).includes(words(text));

  function withText(text) {
    const value = field.value();
    if (value.trim() === '') return text;
    if (lines) return value.endsWith('\n') ? value + text : `${value}\n${text}`;
    return texts.some((other) => words(other) === words(value)) ? text : `${value.replace(/[\s,]+$/, '')}, ${text}`;
  }

  function add(text) {
    if (isIn(text)) return;
    const next = withText(text);
    if (next.length > field.max) {
      const code = `${field.name}_too_long`;
      field.refuse(code);
      announce(errorText(code));
      return;
    }
    field.set(next);
    announce(t('setup.suggestionAdded', { text, field: field.label }));
  }

  // Not really disabled: the button that was pressed would lose the focus.
  const buttons = texts.map((text) => el('button', { type: 'button', class: 'suggestion', lang: langOf(adventure), onclick: () => add(text) }, text));
  return {
    node: el('div', { class: 'suggestions', role: 'group', 'aria-label': t('setup.suggestions', { field: field.label }) },
      lines ? el('small', { class: 'hint' }, t('setup.tapToAdd')) : null, buttons),
    update() {
      texts.forEach((text, i) => {
        if (isIn(text)) buttons[i].setAttribute('aria-disabled', 'true');
        else buttons[i].removeAttribute('aria-disabled');
      });
    },
  };
}
