import { api } from '../api.js';
import { confirmButton, el, holdFocus, message } from '../dom.js';
import { draftOpen, dropDrafts, dropIfGone, keepDraft, settleDrafts, tellNote, waitingDraft } from '../drafts.js';
import { allRight, areaField, checkedField, noInput, refusedAt, textField } from '../fields.js';
import { errorText, plural, t } from '../i18n.js';
import { putInPlace, titled } from '../page-title.js';
import { isHostsSetup, isUnsaved, setupUrl, whenFull } from '../settings-draft.js';
import { builderUrl } from './joining.js';

/** Attribute values with a real minus sign, e.g. +2, 0, −1. */
export const signed = (n) => (n > 0 ? `+${n}` : String(n).replace('-', '−'));

const sheetUrl = (adventureId, id) => `#/adventures/${adventureId}/characters/${id}`;
/** The page the characters are listed on: a host in Setup has them in a step of its own. */
const listUrl = (adventure) => (isHostsSetup(adventure) ? setupUrl(adventure.id, 'players') : `#/adventures/${adventure.id}`);
// Unsaved changes (drafts.js): the builder's, and those of a sheet's forms, `…/details` and `…/attributes`.
const newDraft = (adventureId) => `${adventureId}/characters/new`;
const sheetDrafts = (adventureId, id) => `${adventureId}/characters/${id}/`;

/** Drops the drafts the user can no longer save: of characters that are not (or no longer) theirs, and of a new one while they have one. */
export function settleCharacterDrafts(adventureId, characters, me) {
  for (const c of characters) {
    if (c.player?.id !== me.id) dropDrafts(sheetDrafts(adventureId, c.id));
    else if (!c.dead) dropDrafts(newDraft(adventureId));
  }
}

/** Who plays the character: "Yours", "Played by …", or who played it before it lost its player (#14), if that user still exists. */
export function playerLabel(character, me) {
  if (character.player?.id === me.id) return el('span', { class: 'badge badge-active' }, t('characters.yours'));
  if (character.player) return el('span', {}, t('characters.playedBy', { name: character.player.username }));
  return el('span', {}, character.formerPlayer ? t('characters.formerlyPlayedBy', { name: character.formerPlayer.username }) : t('characters.noPlayer'));
}

/** A character that lost its player (#14) is written out of the story or an NPC the DM voices; one still played has no status badge. */
function statusBadge(character) {
  if (character.status === 'npc') return el('span', { class: 'badge badge-state' }, t('characters.npc'));
  if (character.status === 'written_out') return el('span', { class: 'badge' }, t('characters.writtenOut'));
  return null;
}

/**
 * The host's choice for a character whose player left or was kicked (#14): written out or kept as an NPC, until the DM's next turn starts
 * (departureOpen). Null once it is settled.
 */
export function departureToggle(adventureId, character, run) {
  if (!character.departureOpen) return null;
  const next = character.status === 'npc' ? 'written_out' : 'npc';
  return el('button', { type: 'button', class: 'btn btn-small', name: `departure-${character.id}`, onclick: () => run(
    () => api('PUT', `/api/adventures/${adventureId}/characters/${character.id}/status`, { status: next }),
    t(next === 'npc' ? 'characters.madeNpc' : 'characters.madeWrittenOut', { name: character.name })) },
  t(next === 'npc' ? 'characters.makeNpc' : 'characters.writeOut'));
}

/** The character's name, which leads to its sheet, and its concept. */
export const characterLine = (adventureId, character) => el('span', { class: 'character-line' },
  el('a', { class: 'character-name', href: sheetUrl(adventureId, character.id) }, character.name),
  character.concept ? el('span', { class: 'muted' }, character.concept) : null);

/** What there is to know about the character at a glance. */
export const characterBadges = (character) => [
  character.attributesNeedUpdating ? el('span', { class: 'badge badge-warning' }, t('characters.needsUpdatingBadge')) : null,
  character.dead ? el('span', { class: 'badge badge-warning' }, t('characters.dead')) : null,
  character.down ? el('span', { class: 'badge badge-warning' }, t('characters.down')) : null,
  statusBadge(character),
];

/**
 * The setup's list of characters, with the host's way into the character builder; once the adventure has started, group.js shows them with their
 * players. <run> lets the host decide whether a departed player's character is written out or an NPC (#14).
 * Gives the card as `node`, and `update(adventure)`, which changes only whether there is a place for the host.
 */
export function charactersPanel(adventure, characters, me, run) {
  const mine = characters.some((c) => c.player?.id === me.id);
  // The host takes a place with their character.
  const build = mine ? null : el('div', { class: 'actions' }, el('a', { class: 'btn btn-primary', href: builderUrl(adventure.id) }, t('characters.build')));
  const place = mine ? null : el('small', { class: 'hint' });
  const heading = el('h2', {}, t('characters.title'));
  function update(now) {
    if (mine) return;
    const { players, maxPlayers, maxPlayersLimit } = now;
    const full = players.length >= maxPlayers;
    holdFocus(build, heading, () => { build.hidden = full; });
    place.textContent = full ? {
      raise: t('characters.hostFullHint'),
      ceiling: plural('characters.hostFullAtCeiling', maxPlayersLimit, { max: maxPlayersLimit }),
      running: t('characters.hostFullLaterHint'),
    }[whenFull(now)] : t('characters.hostBuildHint');
  }
  update(adventure);
  const node = el('section', { class: 'card' },
    heading,
    characters.length === 0
      ? el('p', { class: 'muted' }, t('characters.none'))
      : el('ul', { class: 'people character-list' }, characters.map((c) => el('li', {},
        characterLine(adventure.id, c),
        el('span', { class: 'adventure-meta' }, ...characterBadges(c), playerLabel(c, me), departureToggle(adventure.id, c, run))))),
    characters.some((c) => c.departureOpen) ? el('small', { class: 'hint' }, t('characters.departureHint')) : null,
    build, place);
  return { node, update };
}

const detailsOf = ({ name, concept, appearance, background }) => ({ name, concept, appearance, background });
const NO_DETAILS = { name: '', concept: '', appearance: '', background: '' };

// What the server refuses, as the browser can tell it before (CharacterRules); the server has the last word.
const wrongName = (value) => (value.trim() === '' || value.trim().length > 60 || /\p{Cc}/u.test(value) ? 'invalid_character_name'
  : /[[\]|<>"]/.test(value) ? 'character_name_reserved' : null);
const wrongText = (max, tooLong, control) => (value) => (value.trim().length > max ? tooLong : control.test(value) ? 'invalid_characters' : null);
const LINE = /\p{Cc}/u;
const LINES = /(?![\n\r\t])\p{Cc}/u;

// Where the server's refusals belong; the others stand above the buttons.
const ERROR_AT = {
  invalid_character_name: 'name', character_name_reserved: 'name', character_name_taken: 'name', concept_too_long: 'concept',
  appearance_too_long: 'appearance', background_too_long: 'background', invalid_attribute_values: 'attributes',
};

/** The four fields that are the player's to write; shared by the builder and the edit form. */
function detailFields() {
  const prefix = 'character';
  const fields = [
    textField('name', t('characters.field.name'), 60, null, { prefix, wrong: wrongName, required: true }),
    textField('concept', t('characters.field.concept'), 120, t('characters.conceptHint'), { prefix, wrong: wrongText(120, 'concept_too_long', LINE) }),
    areaField('appearance', t('characters.field.appearance'), 1000, 3, t('characters.appearanceHint'),
      { prefix, wrong: wrongText(1000, 'appearance_too_long', LINES) }),
    areaField('background', t('characters.field.background'), 4000, 5, t('characters.backgroundHint'),
      { prefix, wrong: wrongText(4000, 'background_too_long', LINES) }),
  ];
  return {
    fields,
    nodes: fields.map((f) => f.node),
    focus: () => fields[0].focus(),
    read: () => Object.fromEntries(fields.map((f) => [f.name, f.value()])),
    write: (values) => { for (const f of fields) f.set(values[f.name]); },
  };
}

/** One attribute with − and + buttons, kept within the adventure's range; starts at 0, or the value in the range nearest to it. */
function attributeStepper(name, min, max) {
  let value = Math.min(Math.max(0, min), max);
  const output = el('output', { class: 'stepper-value', 'aria-live': 'polite' }, signed(value));
  const down = el('button', { type: 'button', class: 'icon-btn', 'aria-label': t('characters.decrease', { name }), title: t('characters.decrease', { name }) }, '−');
  const up = el('button', { type: 'button', class: 'icon-btn', 'aria-label': t('characters.increase', { name }), title: t('characters.increase', { name }) }, '+');
  const update = (next) => {
    value = Math.min(Math.max(next, min), max);
    output.textContent = signed(value);
    down.disabled = value <= min;
    up.disabled = value >= max;
  };
  down.addEventListener('click', () => update(value - 1));
  up.addEventListener('click', () => update(value + 1));
  update(value);
  return {
    node: el('div', { class: 'stepper', role: 'group', 'aria-label': name },
      el('span', { class: 'stepper-name' }, name), el('span', { class: 'stepper-controls' }, down, output, up)),
    value: () => ({ name, value }),
    set: update,
  };
}

/** One stepper per attribute of the adventure; `write` sets them to the given values where a name still matches (in any case), else to 0. */
function attributeSteppers(adventure) {
  const sameName = (a, b) => a.toLowerCase() === b.toLowerCase();
  const steppers = adventure.attributes.map((name) => attributeStepper(name, adventure.attributeMin, adventure.attributeMax));
  const read = () => steppers.map((s) => s.value());
  const write = (values) => { for (const s of steppers) s.set(values.find((v) => sameName(v.name, s.value().name))?.value ?? 0); };
  const list = el('div', { class: 'stepper-list' }, steppers.map((s) => s.node));
  const own = checkedField('attributes', t('characters.attributes'),
    { node: list, input: { ...noInput, focus: () => [...list.querySelectorAll('button')].find((b) => !b.disabled)?.focus() } },
    t('characters.attributesHint', { min: signed(adventure.attributeMin), max: signed(adventure.attributeMax) }),
    { group: true, prefix: 'character', value: read, set: write });
  return { field: own, node: own.node, read, write };
}

/** In the builder: the attributes and rules have unsaved changes, which the new character does not use. */
function savedSettingsNote(adventureId) {
  const node = el('div', { class: 'msg msg-info draft-note' },
    el('p', {}, t('characters.savedSettings')),
    el('a', { class: 'btn btn-small', href: setupUrl(adventureId, 'rules') }, t('draft.toSettings')));
  tellNote(`${adventureId}/settings builder`, node, t('characters.savedSettings'));
  return node;
}

/** The character builder: the player-owned fields and one value per attribute of the adventure. */
export async function characterBuilderView(app, adventureId) {
  const [adventure, characters] = await Promise.all([
    api('GET', `/api/adventures/${adventureId}`),
    api('GET', `/api/adventures/${adventureId}/characters`),
  ]).catch(dropIfGone(`${adventureId}/`));
  settleDrafts(adventure);
  settleCharacterDrafts(adventureId, characters, app.me);
  const status = el('div');
  const details = detailFields();
  const steppers = attributeSteppers(adventure);
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('characters.create'));
  const form = el('form', { class: 'card builder', novalidate: true },
    el('h1', {}, t('characters.builderTitle')),
    // Attribute values can be re-set only in Setup; a character built later keeps them as built.
    el('p', { class: 'muted' }, t(adventure.state === 'setup' ? 'characters.builderIntro' : 'characters.builderIntroLater', { title: adventure.title })),
    // The attributes and HP come from the settings as they are saved.
    adventure.state === 'setup' && ['rules', 'attributes'].some((part) => isUnsaved(adventureId, part)) ? savedSettingsNote(adventureId) : null,
    ...details.nodes,
    steppers.node,
    el('p', { class: 'muted' }, t('characters.startingHp', { hp: adventure.maxHp })),
    adventure.role === 'host' ? el('small', { class: 'hint' }, t('characters.hostBuildHint')) : null,
    status);
  const draft = keepDraft(form, newDraft(adventureId), {
    saved: { ...NO_DETAILS, attributes: [] },
    read: () => ({ ...details.read(), attributes: steppers.read() }),
    write: (values) => {
      details.write(values);
      steppers.write(values.attributes);
    },
  });
  form.append(draft.note, el('div', { class: 'actions' }, submit, el('a', { class: 'btn', href: listUrl(adventure) }, t('common.back'))));
  const fields = [...details.fields, steppers.field];
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    if (submit.disabled) return;
    status.replaceChildren();
    if (!allRight(fields)) return;
    // A disabled button loses the focus.
    const focused = document.activeElement;
    submit.disabled = true;
    try {
      const saved = await draft.save(async (values) => {
        const sheet = await api('POST', `/api/adventures/${adventureId}/characters`, values);
        location.hash = isHostsSetup(adventure) ? listUrl(adventure) : sheetUrl(adventureId, sheet.id);
      });
      // Still being built, from this page before it was rebuilt; if that fails, the user can try again.
      if (!saved) submit.disabled = false;
    } catch (error) {
      submit.disabled = false;
      if (form.contains(focused)) focused.focus();
      if (!refusedAt(fields, error, ERROR_AT)) status.replaceChildren(message('error', errorText(error.code)));
    }
  });
  form.firstField = details;
  return titled(form, t('characters.builderTitle'), adventure.title);
}

/** A character sheet. The host and every player see it; only the character's player edits their fields. */
export async function characterSheetView(app, adventureId, characterId) {
  const url = `/api/adventures/${adventureId}/characters/${characterId}`;
  const drafts = sheetDrafts(adventureId, characterId);
  const [adventure, sheet] = await Promise.all([api('GET', `/api/adventures/${adventureId}`), api('GET', url)]).catch(dropIfGone(drafts));
  const isMine = sheet.player?.id === app.me.id;
  settleDrafts(adventure);
  settleCharacterDrafts(adventureId, [sheet], app.me);
  const root = el('div', { class: 'stack' });
  const status = el('div');

  const text = (value, empty) => (value ? el('p', { class: 'sheet-text' }, value) : el('p', { class: 'muted' }, empty ?? '—'));
  const chips = (items, empty) => (items.length === 0
    ? el('p', { class: 'muted' }, empty)
    : el('ul', { class: 'chips' }, items.map((item) => el('li', { class: 'badge' }, item))));
  // The CSP forbids style attributes, so the bar's width is set through the CSSOM.
  const hpFill = el('span');
  hpFill.style.width = `${sheet.maxHp > 0 ? Math.round((100 * Math.min(Math.max(sheet.hp, 0), sheet.maxHp)) / sheet.maxHp) : 0}%`;

  const canChangeAttributes = isMine && adventure.state === 'setup';
  const changeAttributes = canChangeAttributes
    ? el('button', { type: 'button', class: `btn btn-small${sheet.attributesNeedUpdating ? ' btn-primary' : ''}`,
      onclick: () => open(attributesForm) },
    t(sheet.attributesNeedUpdating ? 'characters.updateAttributes' : 'characters.changeAttributes'))
    : null;
  const edit = isMine && adventure.state !== 'finished'
    ? el('button', { type: 'button', class: 'btn', onclick: () => open(editForm) }, t('characters.edit'))
    : null;
  // While a start is under way, unsaved attribute values are kept but cannot be saved: nothing is said of them.
  const waiting = [
    waitingDraft(`${drafts}details`, () => open(editForm)),
    ...(canChangeAttributes ? [waitingDraft(`${drafts}attributes`, () => open(attributesForm))] : []),
  ];

  // Heroic death mode (#14, spec §4): a Down character dies only with its player's consent, which they give here, confirmed.
  const letDie = isMine && sheet.down && adventure.state !== 'finished'
    ? confirmButton(t('characters.letDie'), t('characters.letDieConfirm', { name: sheet.name }), async () => {
      status.replaceChildren();
      try {
        await api('POST', `/api/adventures/${adventureId}/characters/${characterId}/die`, { confirm: true });
        await showSaved(root, t('characters.letDieDone', { name: sheet.name }));
      } catch (error) {
        status.replaceChildren(message('error', errorText(error.code)));
      }
    })
    : null;
  const buildNew = isMine && sheet.dead && adventure.state !== 'finished'
    ? el('a', { class: 'btn btn-primary', href: builderUrl(adventureId) }, t('characters.buildNew'))
    : null;
  const departed = sheet.status === 'npc' ? 'characters.npcHint' : sheet.status === 'written_out' ? 'characters.writtenOutHint' : null;

  root.append(
    el('div', { class: 'page-head' },
      el('div', {},
        el('h1', { class: 'sheet-name' }, sheet.name),
        el('div', { class: 'adventure-meta' },
          sheet.concept ? el('span', { class: 'sheet-concept' }, sheet.concept) : null,
          statusBadge(sheet),
          playerLabel(sheet, app.me),
          el('span', {}, adventure.title))),
      el('div', { class: 'actions' }, edit, el('a', { class: 'btn', href: listUrl(adventure) }, t('characters.backToAdventure')))),
    status,
    waiting[0].node,
    // The DOM's own append() writes null as text, so what is not there is an empty list.
    ...(departed ? [message('info', t(departed, { name: sheet.name }))] : []),
    ...(letDie || buildNew ? [el('div', { class: 'out-actions' },
      letDie ? el('small', { class: 'hint' }, t('characters.letDieHint')) : null, letDie, buildNew)] : []),
    el('div', { class: 'sheet-grid' },
      el('section', { class: 'card' },
        el('div', { class: 'hp-row' },
          el('h2', {}, t('characters.hp')),
          el('span', { class: 'hp-value' }, `${sheet.hp} / ${sheet.maxHp}`)),
        // Heroic: Down at 0 HP, never dead without the player's consent; deadly: dead at 0 HP (#13).
        sheet.dead ? message('error', t('characters.deadHint')) : null,
        sheet.down ? message('info', t('characters.downHint')) : null,
        el('div', { class: sheet.down || sheet.dead ? 'hp-bar hp-bar-low' : 'hp-bar', role: 'meter', 'aria-label': t('characters.hp'), 'aria-valuemin': 0, 'aria-valuemax': sheet.maxHp,
          'aria-valuenow': sheet.hp }, hpFill),
        el('h2', { class: 'sheet-subhead' }, t('characters.attributes')),
        sheet.attributesNeedUpdating ? message('info', t('characters.attributesNeedUpdating')) : null,
        el('dl', { class: 'attribute-grid' }, sheet.attributes.map((a) => el('div', {},
          el('dt', {}, a.name), el('dd', {}, signed(a.value))))),
        waiting[1]?.node,
        changeAttributes ? el('div', { class: 'actions' }, changeAttributes) : null,
        el('h2', { class: 'sheet-subhead' }, t('characters.conditions')),
        chips(sheet.conditions, t('characters.conditionsNone')),
        el('h2', { class: 'sheet-subhead' }, t('characters.inventory')),
        chips(sheet.inventory, t('characters.inventoryNone')),
        el('small', { class: 'hint sheet-dm-hint' }, t('characters.dmHint'))),
      el('section', { class: 'card' },
        el('h2', {}, t('characters.field.appearance')),
        text(sheet.appearance),
        el('h2', { class: 'sheet-subhead' }, t('characters.field.background')),
        text(sheet.background),
        el('h2', { class: 'sheet-subhead' }, t('characters.notes')),
        text(sheet.notes, t('characters.notesNone')))));

  /** Shows a fresh sheet in place of <form>, with a success note. */
  async function showSaved(form, note) {
    const fresh = await characterSheetView(app, adventureId, characterId);
    // The user may have gone on meanwhile.
    if (!putInPlace(form, fresh)) return;
    fresh.firstField?.focus();
    fresh.querySelector('[data-status]')?.replaceChildren(message('success', note));
  }

  function open(make) {
    const form = make();
    root.replaceWith(form);
    form.firstField?.focus();
  }

  /** Back to the sheet: unsaved changes stay, and the sheet says so. */
  function backLink(form, draft) {
    return el('a', { class: 'btn', href: sheetUrl(adventureId, characterId), onclick: (event) => {
      event.preventDefault();
      draft.close();
      waiting.forEach((w) => w.update());
      form.replaceWith(root);
      edit?.focus();
    } }, t('common.back'));
  }

  function attributesForm() {
    const formStatus = el('div');
    const steppers = attributeSteppers(adventure);
    const save = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
    const form = el('form', { class: 'card builder', novalidate: true },
      el('h1', {}, t('characters.attributesTitle')),
      el('p', { class: 'muted' }, t('characters.attributesIntro')),
      steppers.node,
      formStatus);
    const draft = keepDraft(form, `${drafts}attributes`, {
      saved: sheet.attributes,
      read: steppers.read,
      write: steppers.write,
      latest: async () => (await api('GET', url)).attributes,
    });
    form.append(draft.note, el('div', { class: 'actions' }, save, backLink(form, draft)));
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      save.disabled = true;
      formStatus.replaceChildren();
      try {
        if (await draft.save(async (attributes) => (await api('PUT', `${url}/attributes`, { attributes })).attributes)) {
          await showSaved(form, t('characters.attributesSaved'));
        }
      } catch (error) {
        formStatus.replaceChildren(message('error', errorText(error.code)));
      }
      save.disabled = false;
    });
    return form;
  }

  function editForm() {
    const formStatus = el('div');
    const details = detailFields();
    const save = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
    const form = el('form', { class: 'card builder', novalidate: true },
      el('h1', {}, t('characters.editTitle')),
      ...details.nodes,
      formStatus);
    const draft = keepDraft(form, `${drafts}details`, {
      saved: detailsOf(sheet),
      read: details.read,
      write: details.write,
      latest: async () => detailsOf(await api('GET', url)),
    });
    form.append(draft.note, el('div', { class: 'actions' }, save, backLink(form, draft)));
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      if (save.disabled) return;
      formStatus.replaceChildren();
      if (!allRight(details.fields)) return;
      const focused = document.activeElement;
      save.disabled = true;
      let failure = null;
      try {
        if (await draft.save(async (values) => detailsOf(await api('PUT', url, values)))) await showSaved(form, t('characters.saved'));
      } catch (error) {
        failure = error;
      }
      save.disabled = false;
      if (!failure) return;
      if (form.contains(focused)) focused.focus();
      if (!refusedAt(details.fields, failure, ERROR_AT)) formStatus.replaceChildren(message('error', errorText(failure.code)));
    });
    form.firstField = details;
    return form;
  }

  status.dataset.status = '';
  // A form that was open with unsaved changes when its page went away is open again.
  const shown = draftOpen(`${drafts}details`) ? editForm() : canChangeAttributes && draftOpen(`${drafts}attributes`) ? attributesForm() : root;
  return titled(shown, t('page.character', { name: sheet.name }), adventure.title);
}
