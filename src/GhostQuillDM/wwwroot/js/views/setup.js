// The host's setup of an adventure in six steps with a checklist at the end (#99, ADR-0034, docs/spec.md §8). The steps only show the adventure's
// Setup state in parts; any of them can be opened at any time. What is unsaved, and how it is saved, is in ../settings-draft.js.
import { api } from '../api.js';
import { deadlineChoice, formatDuration } from '../deadline.js';
import { announce, el, message } from '../dom.js';
import { hasDraft, whileShown } from '../drafts.js';
import { errorText, t } from '../i18n.js';
import { isHostsSetup, isUnsaved, keepFailure, keepSettings, saveSteps, setupUrl, STEPS, takeFailure, unsavedSteps } from '../settings-draft.js';
import {
  adventureView, biblePanel, contextWarning, deletePanel, exportPanel, invitePanel, loadAdventure, playersPanel, requestsPanel, usagePanel,
} from './adventures.js';
import { charactersPanel, signed } from './characters.js';
import { storyIdeas, storySending, suggestions } from './ideas.js';

const stepName = (step) => t(`setup.name.${step}`);
const stepLabel = (step) => t('setup.step', { number: STEPS.indexOf(step) + 1, all: STEPS.length, name: stepName(step) });

/** The adventure and the step an address of the setup leads to, or null; one without a known step is the checklist's. */
function stepAt(hash) {
  const [, id, name] = /^#\/adventures\/(\d+)(?:\/setup(?:\/(.*))?)?$/.exec(hash) ?? [];
  return id === undefined ? null : { id: Number(id), step: STEPS.find((step) => step === name) ?? 'start' };
}

/** The words above the form for a new adventure, which is the first step without an adventure yet. */
export const firstStepHead = () => [el('p', { class: 'muted' }, stepLabel('basics')), el('h1', {}, t('setup.basicsTitle')),
  el('p', { class: 'muted' }, t('setup.basicsIntro'))];

const names = (list) => list.map((c) => c.name).join(', ');
const played = (characters) => characters.filter((c) => c.player);
const outdated = (characters) => played(characters).filter((c) => c.attributesNeedUpdating);
/** The settings of the Rules step are in two parts: the attributes are applied on their own. */
const hasUnsaved = (id, step) => isUnsaved(id, step) || (step === 'rules' && isUnsaved(id, 'attributes'));
const bibleKept = (adventure) => adventure.startFailure?.stage === 'opening';
const bibleUnsaved = (adventure) => bibleKept(adventure) && hasDraft(`${adventure.id}/bible`);

/**
 * What there is to say before the start, as `{ kind, text, hint, step }`: `miss` keeps the adventure from starting (what the server would refuse, and
 * unsaved changes), `note` is only worth knowing, `ok` is done.
 */
function checks({ id, adventure, characters, providers }) {
  const list = [];
  const add = (kind, step, text, hint = null) => list.push({ kind, step, text, hint });
  const unsaved = unsavedSteps(id);
  const cast = played(characters);
  const old = outdated(characters);
  for (const step of unsaved) add('miss', step, t('setup.unsaved', { names: stepName(step) }), t('setup.check.unsavedHint'));
  if (isUnsaved(id, 'attributes')) add('miss', 'rules', t('setup.check.attributesDraft'), t('setup.check.attributesDraftHint'));
  if (bibleUnsaved(adventure)) add('miss', 'story', t('setup.check.bibleDraft'), t('setup.check.bibleDraftHint'));
  if (adventure.premise) add('ok', 'story', t('setup.check.story'), adventure.premise.length > 90 ? `${adventure.premise.slice(0, 90)}…` : adventure.premise);
  else add('note', 'story', t('setup.check.noStory'), t('setup.check.noStoryHint'));
  if (adventure.lines || adventure.veils) add('ok', 'boundaries', t('setup.check.boundaries'));
  else add('note', 'boundaries', t('setup.check.noBoundaries'), t('setup.check.noBoundariesHint'));
  add('ok', 'rules', t('setup.check.rules', { mode: t(`adventures.death.${adventure.deathMode}`), hp: adventure.maxHp }), adventure.attributes.join(', '));
  const provider = providers.find((p) => p.id === adventure.providerId);
  if (provider) add('ok', 'rules', t('setup.check.provider', { name: provider.name }));
  else add('miss', 'rules', t('setup.check.noProvider'), t(providers.length === 0 ? 'setup.check.noProviderYet' : 'setup.check.noProviderHint'));
  if (cast.length > 0) add('ok', 'players', t('setup.check.characters', { names: names(cast) }));
  else add('miss', 'players', t('setup.check.noCharacter'), t('setup.check.noCharacterHint'));
  if (old.length > 0) add('miss', 'players', t('setup.check.outdated', { names: names(old) }), t('setup.check.outdatedHint'));
  const requests = adventure.joinRequests ?? [];
  if (requests.length > 0) add('note', 'players', t('setup.check.requests', { names: requests.map((r) => r.username).join(', ') }), t('setup.check.requestsHint'));
  const building = adventure.players.filter((p) => !cast.some((c) => c.player.id === p.id));
  if (building.length > 0) add('note', 'players', t('setup.check.building', { names: building.map((p) => p.username).join(', ') }), t('setup.check.buildingHint'));
  return list;
}

/**
 * The host's page of an adventure in Setup, at `step`; for everyone else, and once it has started, the adventure's page. `loaded` is what
 * {@link loadAdventure} gave, if it was asked already.
 */
export async function setupView(app, id, step, loaded = null) {
  const page = { app, id, step, ...(loaded ?? await loadAdventure(app, id)) };
  if (!isHostsSetup(page.adventure)) return adventureView(app, id, { loaded: page });
  const status = el('div');
  const content = el('div', { class: 'stack' });
  const list = stepList(page);
  const title = el('p', { class: 'setup-title' });
  const saveState = el('p', { class: 'setup-saved' });
  const view = el('div', { class: 'setup' },
    list.node,
    el('div', { class: 'setup-main stack' },
      el('div', { class: 'setup-head' }, title, saveState,
        el('a', { href: `#/adventures/${id}/feed` }, t('setup.chat'))),
      status, content));
  let form = null;
  let saves = 0;
  let left = false;

  page.status = status;
  /** Whether the host is still on this page. While the next one loads this one stands, but what an answer brings is no longer for here. */
  page.isHere = () => {
    const at = stepAt(location.hash);
    return !left && at?.id === id && at.step === step;
  };
  /** What changes with each draft and each answer of the server, around the step itself. */
  page.changed = () => {
    list.update();
    const unsaved = STEPS.filter((s) => hasUnsaved(id, s)).map(stepName);
    if (bibleUnsaved(page.adventure)) unsaved.push(t('bible.title'));
    const text = saves > 0 ? t('setup.saving') : unsaved.length === 0 ? t('setup.allSaved') : t('setup.unsaved', { names: unsaved.join(', ') });
    if (saveState.textContent !== text) saveState.textContent = text;
  };
  /** Says that something is being saved until `save` is done, and returns it. */
  page.saving = async (save) => {
    saves++;
    page.changed();
    try {
      return await save;
    } finally {
      saves--;
      page.changed();
    }
  };
  /** The server sent a newer version while a step was saved. */
  page.fresh = (adventure) => { page.adventure = adventure; };
  /** Asks the server again; false when the host has left, or this is no longer their setup and the adventure's page stands here instead. */
  page.load = async () => {
    const fresh = await loadAdventure(app, id);
    if (!page.isHere()) return false;
    Object.assign(page, fresh);
    if (isHostsSetup(fresh.adventure)) return true;
    form = null;
    document.title = 'GhostQuillDM';
    view.replaceWith(await adventureView(app, id, { loaded: fresh }));
    return false;
  };
  page.show = () => {
    title.textContent = t('setup.of', { title: page.adventure.title });
    const shown = VIEWS.get(step)(page);
    form = shown.form ?? null;
    content.replaceChildren(...shown.nodes);
    page.changed();
  };
  /**
   * Shows the step again as it is now, and says what was done; false as `page.load`. The button that did it may be gone, so the focus goes to the
   * heading.
   */
  page.reload = async (note = null) => {
    if (!(await page.load())) return false;
    page.show();
    if (note) status.replaceChildren(note);
    focusHeading(content);
    return true;
  };
  /** Runs a host action of the panels shared with the adventure's page. */
  page.run = async (action, note) => {
    status.replaceChildren();
    try {
      await action();
      await page.reload(message('success', note));
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  };

  page.show();
  whileShown(view, page.changed);
  // Only for a page that gets on the screen: the host may have gone on while it was loading.
  let onScreen = false;
  view.shown = () => {
    onScreen = true;
    const failed = takeFailure();
    if (failed?.id === id) status.append(notSaved(failed));
    document.title = `${stepLabel(step)} · ${page.adventure.title} · GhostQuillDM`;
  };
  view.cleanup = () => {
    left = true;
    if (!onScreen) return;
    document.title = 'GhostQuillDM';
    // Going to another step saves this one, however the host went there; leaving the setup does not.
    const to = stepAt(location.hash);
    if (form && to?.id === id && to.step !== step) page.saving(form.leave());
  };
  return view;
}

function focusHeading(node) {
  const heading = node.querySelector('h1');
  if (!heading) return;
  heading.tabIndex = -1;
  heading.focus({ preventScroll: true });
}

/** Why a step was not saved; `code` is null when somebody else changed the same. */
const notSaved = ({ step, code }) =>
  message('error', t('setup.saveFailed', { name: stepName(step), reason: code === null ? t('setup.changedElsewhere') : errorText(code) }));

/** The way to every step, with what is open or unsaved in it; on a phone it folds behind the current step's name. */
function stepList(page) {
  const { id, step } = page;
  const marks = STEPS.map(() => el('small', { class: 'step-mark' }));
  const node = el('nav', { class: 'setup-steps', 'aria-label': t('setup.steps') });
  const toggle = el('button', { type: 'button', class: 'steps-toggle', 'aria-expanded': 'false', onclick: () => {
    const open = toggle.getAttribute('aria-expanded') !== 'true';
    toggle.setAttribute('aria-expanded', String(open));
    node.classList.toggle('open', open);
  } }, stepLabel(step));
  node.append(toggle, el('ol', { class: 'steps' }, STEPS.map((s, i) => el('li', {},
    el('a', { href: setupUrl(id, s), 'aria-current': s === step ? 'step' : null },
      el('span', { class: 'step-number', 'aria-hidden': 'true' }, String(i + 1)), el('span', {}, stepName(s)), ' ', marks[i])))));
  return {
    node,
    update() {
      const missing = checks(page).filter((c) => c.kind === 'miss');
      STEPS.forEach((s, i) => {
        const open = missing.filter((c) => c.step === s).length;
        const text = hasUnsaved(id, s) ? t('setup.notSaved')
          : open > 0 ? t('setup.open', { count: open })
            : s === 'players' && (page.adventure.joinRequests ?? []).length > 0 ? t('setup.waiting') : '';
        if (marks[i].textContent !== text) marks[i].textContent = text;
      });
    },
  };
}

/** The way back and on; `next` is the main button. */
function stepNav({ id, step }, next = null) {
  const before = STEPS[STEPS.indexOf(step) - 1];
  const later = el('a', { class: 'btn', href: '#/' }, t('setup.later'));
  return el('div', { class: 'step-nav' },
    before ? el('a', { class: 'btn', href: setupUrl(id, before) }, t('setup.back', { name: stepName(before) })) : later,
    next ?? (before ? later : null));
}

const nextStep = (step) => STEPS[STEPS.indexOf(step) + 1];

// ---- Fields

/**
 * One setting's field: a label, the `control` (an input, or `{ node, input }` around one), what is wrong with it, a hint, and above it the question
 * when somebody else changed the same setting. `value()` and `set(value)` speak of its text, `display` words a value for people; `wrong(value)` gives
 * an error code for what the browser can tell itself. `point()` leads the host to what is wrong. `max` is the longest text allowed.
 */
function settingField(name, label, control, hint, { value, set, display = (v) => v, wrong = () => null, group = false, max } = {}) {
  const input = control.input ?? control;
  const id = `setting-${name}`;
  const error = el('span', { class: 'field-error', id: `${id}-error` });
  const question = el('div');
  const hints = el('small', { class: 'hint', id: `${id}-hint` }, hint ?? '');
  const parts = [question, control.node ?? control, error, hints];
  const node = group
    ? el('fieldset', { class: 'fieldset', 'aria-describedby': `${id}-error ${id}-hint` }, el('legend', { class: 'field-label' }, label), parts)
    : el('div', { class: 'field' }, el('label', { class: 'field-label', for: id }, label), parts);
  if (!group) {
    input.setAttribute('id', id);
    input.setAttribute('aria-describedby', `${id}-error ${id}-hint`);
  }
  // Once for one press: Enter in a field is a change first and then sends the form.
  let told = false;
  // What the server refused: only it can tell whether that is right by now.
  let refusedValue = null;
  const tell = () => {
    if (told) return;
    told = true;
    setTimeout(() => { told = false; });
    announce(error.textContent);
  };
  const say = (code) => {
    refusedValue = null;
    error.textContent = code ? errorText(code) : '';
    if (code) input.setAttribute('aria-invalid', 'true');
    else input.removeAttribute('aria-invalid');
  };
  const own = {
    name,
    label,
    max,
    node,
    value: value ?? (() => input.value),
    set(next) {
      if (set) set(next);
      else input.value = next;
      if (error.textContent) own.check();
    },
    focus: () => input.focus(),
    say,
    /** Says what the server found wrong, until the value is another one. */
    refuse(code) {
      say(code);
      refusedValue = JSON.stringify(own.value());
    },
    /** Puts the focus on the field, whose message is read out with it; if it is there already, nothing would be, so the message is told. */
    point() {
      if (node.contains(document.activeElement)) tell();
      else own.focus();
    },
    /** Says what is wrong, if anything is; whether it is right. */
    check() {
      const code = wrong(own.value());
      say(code);
      return code === null;
    },
    ask(other, answer) {
      if (other === null) {
        question.replaceChildren();
        return;
      }
      const choose = (mine) => () => {
        answer(mine);
        own.focus();
      };
      question.replaceChildren(el('div', { class: 'msg msg-error conflict', role: 'alert' },
        el('p', {}, el('strong', {}, t('setup.conflict', { field: label }))),
        el('p', {}, t('setup.other'), ' ', el('span', { class: 'conflict-other' }, display(other) || t('setup.empty'))),
        el('div', { class: 'actions' },
          el('button', { type: 'button', class: 'btn btn-small', onclick: choose(true) }, t('setup.mine')),
          el('button', { type: 'button', class: 'btn btn-small', onclick: choose(false) }, t('setup.theirs')))));
    },
  };
  // Wrong only once the host is done with the field, right again at once.
  node.addEventListener('change', () => {
    // Enter that sends a value need not be a change; leaving the field afterwards is one.
    if (refusedValue === JSON.stringify(own.value())) return;
    if (!own.check()) tell();
  });
  node.addEventListener('input', () => { if (error.textContent) own.check(); });
  return own;
}

const textField = (name, label, max, hint, options) =>
  settingField(name, label, el('input', { name, maxlength: max, autocomplete: 'off' }), hint, { max, ...options });
const areaField = (name, label, max, rows, hint) => settingField(name, label, el('textarea', { name, rows, maxlength: max }), hint, { max });

/** A whole number from `min` to `max`. */
function numberField(name, label, min, max, hint, code) {
  const wrong = (value) => (value.trim() !== '' && Number.isInteger(Number(value)) && Number(value) >= min && Number(value) <= max ? null : code);
  return settingField(name, label, el('input', { name, type: 'number', inputmode: 'numeric', min, max, class: 'input-short' }), hint, { wrong });
}

const readAll = (fields) => () => Object.fromEntries(fields.map((f) => [f.name, f.value()]));
const writeAll = (fields) => (values) => { for (const f of fields) if (f.name in values) f.set(values[f.name]); };
const askAbout = (fields) => (name, other, answer) => fields.find((f) => f.name === name).ask(other, answer);
/** Says what the server refused at the field it is about; false when it is about none of them. */
function refused(fields, { code }) {
  const at = fields.find((f) => f.name === ERROR_AT[code]);
  at?.refuse(code);
  at?.point();
  return at !== undefined;
}

const focusQuestion = (node) => node.querySelector('.conflict')?.querySelector('button')?.focus();

// Where the server's refusals belong; the others stand above the buttons.
const ERROR_AT = {
  invalid_title: 'title', premise_too_long: 'premise', genre_too_long: 'genre', tone_too_long: 'tone', lines_too_long: 'lines', veils_too_long: 'veils',
  invalid_death_mode: 'deathMode', invalid_max_players: 'maxPlayers', max_players_below_players: 'maxPlayers', invalid_max_hp: 'maxHp',
  invalid_turn_deadline: 'turnDeadlineSeconds', unknown_provider: 'providerId', invalid_attributes: 'attributes', attribute_name_reserved: 'attributes',
  invalid_attribute_range: 'attributeMin',
};

/**
 * A step with settings: its heading, its `fields` within `body`, and "Save and continue", which stays when something is wrong, could not be saved or
 * has to be decided first. `hold()` may keep the host here too: it says why and returns true. `helpers` fill fields by a tap (ideas.js): their
 * `update(event)` is called after each change of the fields, and their `sending()`, if they have one, as keepSettings says.
 */
function stepForm(page, title, intro, fields, body, { hold = () => false, helpers = [] } = {}) {
  const { id, step } = page;
  const next = nextStep(step);
  const goOn = t('setup.saveNext', { name: stepName(next) });
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, goOn);
  const formStatus = el('div');
  const form = el('form', { class: 'card setup-step', novalidate: true }, el('h1', {}, title), el('p', { class: 'muted' }, intro), body);
  // Not while the fields are still being filled for the first time.
  let ready = false;
  const tellHelpers = (event) => { if (ready) helpers.forEach((h) => h.update(event)); };
  const draft = keepSettings(form, id, step, page.adventure, {
    read: readAll(fields), ask: askAbout(fields), fresh: page.fresh, refocus: () => submit.focus(),
    write(values, event) {
      writeAll(fields)(values);
      tellHelpers(event);
    },
    sending() {
      const saved = helpers.map((h) => h.sending?.());
      return () => saved.forEach((done) => done?.());
    },
  });
  ready = true;
  tellHelpers('start');
  // After the draft's own listeners. Clicks too: a tap on a suggestion, or on an answer about somebody else's change.
  for (const type of ['input', 'click']) form.addEventListener(type, () => tellHelpers());
  form.append(draft.note, formStatus, stepNav(page, submit));
  // A wrong value that came back is still wrong.
  if (isUnsaved(id, step)) fields.forEach((f) => f.check());

  let sending = false;
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    if (sending) return;
    formStatus.replaceChildren();
    const wrong = fields.filter((f) => !f.check());
    if (wrong.length > 0) {
      wrong[0].point();
      return;
    }
    if (hold()) return;
    sending = true;
    submit.textContent = t('setup.saving');
    try {
      const saved = await page.saving(draft.save());
      if (!page.isHere()) return;
      if (saved) location.hash = setupUrl(id, next);
      else focusQuestion(form);
    } catch (error) {
      if (!page.isHere() || refused(fields, error)) return;
      formStatus.replaceChildren(message('error', errorText(error.code)),
        error.code === 'not_in_setup' ? el('p', {}, el('a', { class: 'btn', href: `#/adventures/${id}/feed` }, t('feed.open'))) : '');
    } finally {
      sending = false;
      submit.textContent = goOn;
    }
  });
  return { form: draft, nodes: [form] };
}

// ---- The steps

/** The title's field, also for the form of a new adventure. */
export const titleField = () =>
  textField('title', t('adventures.field.title'), 80, t('setup.titleHint'), { wrong: (value) => (value.trim() ? null : 'invalid_title') });

function basicsStep(page) {
  const title = titleField();
  return stepForm(page, t('setup.basicsTitle'), t('setup.basicsIntro'), [title], [
    title.node,
    el('p', {}, el('strong', {}, `${t('adventures.field.language')}: `), t(`adventures.language.${page.adventure.language}`),
      el('small', { class: 'hint' }, t('adventures.languageFixed')))]);
}

function storyStep(page) {
  const premise = areaField('premise', t('adventures.field.premise'), 4000, 6, t('setup.premiseHint'));
  const genre = textField('genre', t('adventures.field.genre'), 100, t('setup.suggestionHint'));
  const tone = textField('tone', t('adventures.field.tone'), 100, t('setup.suggestionHint'));
  const kept = bibleKept(page.adventure);
  const ideas = storyIdeas(page.adventure, [premise, genre, tone]);
  const genres = suggestions(page.adventure, genre);
  const tones = suggestions(page.adventure, tone);
  const shown = stepForm(page, t('setup.storyTitle'), t('setup.storyIntro'), [premise, genre, tone], [
    kept ? message('info', t('setup.bibleKept')) : null,
    ideas.node,
    premise.node,
    el('div', { class: 'grid-2' }, el('div', {}, genre.node, genres.node), el('div', {}, tone.node, tones.node))], { helpers: [ideas, genres, tones] });
  // After a failed opening the next start uses the bible there is, so the host can read and edit it here.
  return { ...shown, nodes: kept ? [...shown.nodes, biblePanel(page.adventure)] : shown.nodes };
}

function boundariesStep(page) {
  const lines = areaField('lines', t('setup.lines'), 2000, 4, t('setup.linesHint'));
  const veils = areaField('veils', t('setup.veils'), 2000, 4, t('setup.veilsHint'));
  const helpers = [lines, veils].map((field) => suggestions(page.adventure, field, { lines: true }));
  return stepForm(page, t('setup.boundariesTitle'), t('setup.boundariesIntro'), [lines, veils],
    [lines.node, helpers[0].node, veils.node, helpers[1].node], { helpers });
}

/** Heroic or deadly, each with what it means. */
function deathModeField() {
  const radios = ['heroic', 'deadly'].map((mode) => el('input', { type: 'radio', name: 'deathMode', value: mode }));
  const node = el('div', {}, radios.map((radio) => {
    const mode = radio.getAttribute('value');
    return el('label', { class: 'choice' }, radio,
      el('span', {}, el('strong', {}, t(`adventures.death.${mode}`)), el('small', {}, t(`setup.${mode}Hint`))));
  }));
  const chosen = () => radios.find((radio) => radio.checked) ?? radios[0];
  return settingField('deathMode', t('setup.death'), { node, input: { ...noInput, focus: () => chosen().focus() } }, null, {
    group: true,
    value: () => chosen().getAttribute('value'),
    set: (mode) => { for (const radio of radios) radio.checked = radio.getAttribute('value') === mode; },
    display: (mode) => t(`adventures.death.${mode}`),
  });
}

/** Stands in for the input of a group, which has several and none to mark as wrong. */
const noInput = { setAttribute() {}, removeAttribute() {} };

function providerField({ adventure, providers }) {
  const select = el('select', { name: 'providerId' },
    el('option', { value: '' }, t('adventures.noProvider')),
    providers.map((p) => el('option', { value: String(p.id) }, p.name)));
  const only = providers.length === 1 && adventure.providerId === providers[0].id;
  const hint = providers.length === 0 ? t('adventures.noProvidersHint') : only ? `${t('setup.providerHint')} ${t('setup.providerOnly')}` : t('setup.providerHint');
  return settingField('providerId', t('adventures.field.provider'), select, hint, {
    set(value) {
      select.value = value;
      // One that is no longer offered.
      if (select.selectedIndex < 0) select.value = '';
    },
    display: (value) => providers.find((p) => String(p.id) === value)?.name ?? t('adventures.noProvider'),
  });
}

function turnDeadlineField() {
  const choice = deadlineChoice('setting-turnDeadlineSeconds');
  return settingField('turnDeadlineSeconds', t('deadline.field'), choice, t('setup.deadlineHint'), {
    value: () => String(choice.value() ?? ''),
    set: (value) => choice.set(value === '' ? null : Number(value)),
    display: (value) => (value === '' ? t('deadline.none') : formatDuration(Number(value))),
    // The server's own limits: 5 minutes to 14 days.
    wrong: (value) => (value === '' || (Number(value) >= 300 && Number(value) <= 1_209_600) ? null : 'invalid_turn_deadline'),
  });
}

function rulesStep(page) {
  const { adventure } = page;
  const fields = [
    deathModeField(),
    numberField('maxPlayers', t('setup.maxPlayers'), 1, adventure.maxPlayersLimit, t('setup.maxPlayersHint', { max: adventure.maxPlayersLimit }), 'invalid_max_players'),
    numberField('maxHp', t('setup.maxHp'), 1, 100, t('setup.maxHpHint'), 'invalid_max_hp'),
    turnDeadlineField(),
    providerField(page),
  ];
  const [deathMode, maxPlayers, maxHp, deadline, provider] = fields.map((f) => f.node);
  const attributes = attributesBlock(page);
  return stepForm(page, t('setup.rulesTitle'), t('setup.rulesIntro'), fields, [
    deathMode, el('div', { class: 'grid-2' }, maxPlayers, maxHp), deadline, provider, attributes.node], { hold: attributes.hold });
}

/**
 * The attributes in the Rules step, with an editor of their own: changing them can make the values of existing characters invalid, so it is a
 * decision ("Apply") and never a side effect of going on. No form of its own, as it stands within the step's.
 */
function attributesBlock(page) {
  const { id, step } = page;
  const box = el('div');
  const node = el('fieldset', { class: 'fieldset' }, el('legend', { class: 'field-label' }, t('adventures.field.attributes')), box);
  let holdHere = () => false;

  function show(note = null) {
    holdHere = () => false;
    const { attributes, attributeMin, attributeMax } = page.adventure;
    const change = el('button', { type: 'button', class: 'btn', onclick: () => edit().focus() }, t('setup.attributesChange'));
    box.replaceChildren(
      el('p', {}, el('strong', {}, attributes.join(', ')),
        el('small', { class: 'hint' }, t('setup.attributesHint', { min: signed(attributeMin), max: signed(attributeMax) }))),
      note ?? '', el('div', { class: 'actions attributes-actions' }, change));
    return change;
  }

  /** Opens the editor; returns its first field. */
  function edit() {
    const rows = el('div', { class: 'attribute-list' });
    const addRow = (name = '') => {
      const input = el('input', { name: 'attribute', maxlength: 32, 'aria-label': t('adventures.attributeName') });
      input.value = name;
      const row = el('div', { class: 'attribute-row' }, input,
        el('button', { type: 'button', class: 'btn btn-small', 'aria-label': t('adventures.removeAttribute'), title: t('adventures.removeAttribute'),
          onclick: () => { row.remove(); add.focus(); } }, '✕'));
      rows.append(row);
      return input;
    };
    const add = el('button', { type: 'button', class: 'btn btn-small', onclick: () => addRow().focus() }, t('adventures.addAttribute'));
    const inputs = () => [...rows.querySelectorAll('input')];
    const fields = [
      settingField('attributes', t('adventures.field.attributes'), { node: rows, input: { ...noInput, focus: () => (inputs()[0] ?? add).focus() } }, null, {
        group: true,
        value: () => inputs().map((i) => i.value).filter((v) => v.trim() !== ''),
        set(values) {
          rows.replaceChildren();
          values.forEach((name) => addRow(name));
        },
        display: (values) => values.join(', '),
      }),
      settingField('attributeMin', t('adventures.field.attributeMin'), el('input', { name: 'attributeMin', type: 'number', min: -10, max: 10 })),
      settingField('attributeMax', t('adventures.field.attributeMax'), el('input', { name: 'attributeMax', type: 'number', min: -10, max: 10 })),
    ];
    const status = el('div');
    const apply = el('button', { type: 'button', class: 'btn btn-primary', onclick: () => save() }, t('setup.attributesApply'));
    const cast = played(page.characters);
    const editor = el('div', { class: 'attributes-editor' },
      cast.length > 0 ? message('info', t('setup.attributesWarn', { names: names(cast) })) : null,
      fields[0].node, add, el('div', { class: 'range-row' }, fields[1].node, fields[2].node));
    const draft = keepSettings(editor, id, 'attributes', page.adventure, {
      read: readAll(fields), write: writeAll(fields), ask: askAbout(fields), fresh: page.fresh, refocus: () => apply.focus(),
      // The step has a note of its own a few lines below.
      words: (state) => (state === 'unsaved' || state === 'restored' ? `${state}Attributes` : state),
    });
    editor.append(draft.note, status, el('div', { class: 'actions attributes-actions' }, apply,
      el('button', { type: 'button', class: 'btn', onclick: cancel }, t('common.cancel'))));

    async function cancel() {
      if (!(await draft.drop())) return;
      show().focus();
      page.changed();
    }

    // Enter would otherwise press the step's own button.
    editor.addEventListener('keydown', (event) => {
      if (event.key !== 'Enter' || event.target.type === 'button') return;
      event.preventDefault();
      save();
    });

    /** Whether the host has left the editor; one who went to another page is told there why the attributes are not saved. */
    function isLeft(notSaved, code) {
      if (page.isHere()) return !editor.isConnected;
      if (notSaved && isUnsaved(id, 'attributes')) keepFailure(id, step, code);
      return true;
    }

    async function save() {
      status.replaceChildren();
      fields.forEach((f) => f.say(null));
      try {
        const saved = await page.saving(draft.save());
        if (isLeft(!saved && editor.querySelector('.conflict') !== null, null)) return;
        if (!saved) {
          focusQuestion(editor);
          return;
        }
        page.characters = await api('GET', `/api/adventures/${id}/characters`);
        if (isLeft(false)) return;
        const old = outdated(page.characters);
        show(message('success', old.length > 0 ? t('setup.attributesOutdated', { names: names(old) }) : t('setup.attributesApplied'))).focus();
        page.changed();
      } catch (error) {
        if (isLeft(true, error.code) || refused(fields, error)) return;
        status.replaceChildren(message('error', errorText(error.code)));
      }
    }

    holdHere = () => {
      if (!isUnsaved(id, 'attributes')) return false;
      status.replaceChildren(message('error', t('setup.attributesFirst')));
      apply.focus();
      return true;
    };
    box.replaceChildren(editor);
    return inputs()[0] ?? add;
  }

  if (isUnsaved(id, 'attributes')) edit();
  else show();
  return { node, hold: () => holdHere() };
}

function playersStep(page) {
  const { app, adventure, characters, run, status } = page;
  return { nodes: [
    el('section', { class: 'card' }, el('h1', {}, t('setup.playersTitle')), el('p', { class: 'muted' }, t('setup.playersIntro'))),
    charactersPanel(adventure, characters, app.me, run),
    invitePanel(adventure, run),
    requestsPanel(adventure, run),
    playersPanel(adventure, characters, run, status),
    stepNav(page, el('a', { class: 'btn btn-primary', href: setupUrl(page.id, 'start') }, t('setup.next', { name: stepName('start') }))),
  ] };
}

const MARKS = { ok: '✓', miss: '!', note: 'i' };

function checklist(page) {
  return el('ul', { class: 'checklist' }, checks(page).map(({ kind, step, text, hint }) => el('li', { class: `check-${kind}` },
    el('span', { class: 'check-mark', role: 'img', 'aria-label': t(`setup.mark.${kind}`) }, MARKS[kind]),
    el('span', { class: 'check-text' }, el('strong', {}, text), hint ? el('small', {}, hint) : null),
    el('a', { href: setupUrl(page.id, step), 'aria-label': t('setup.goTo', { name: stepName(step) }) }, stepName(step)))));
}

function startStep(page) {
  const { id, adventure } = page;
  const list = el('div');
  const warning = el('div');
  const start = el('button', { type: 'button', class: 'btn btn-primary btn-start', onclick: begin }, t(adventure.startFailure ? 'lifecycle.startAgain' : 'lifecycle.start'));
  const save = el('button', { type: 'button', class: 'btn', onclick: saveAll }, t('setup.saveNow'));
  const showList = () => {
    list.replaceChildren(checklist(page));
    save.hidden = unsavedSteps(id).length === 0;
  };

  async function saveAll() {
    save.disabled = true;
    page.status.replaceChildren();
    const failed = await page.saving(saveSteps(id, (saved) => { if (saved === 'story') storySending(id); }));
    try {
      // Said here, so not on the next page.
      if (await page.reload(failed ? notSaved(failed) : message('success', t('setup.allSaved')))) takeFailure();
    } catch (error) {
      save.disabled = false;
      page.status.replaceChildren(message('error', errorText(error.code)));
    }
  }

  /** Looks again first, as a player may have built a character since. */
  async function begin() {
    if (start.disabled) return;
    start.disabled = true;
    warning.replaceChildren();
    try {
      if (!(await page.load())) return;
      showList();
      page.changed();
      const missing = checks(page).filter((c) => c.kind === 'miss');
      if (missing.length === 0) {
        await api('POST', `/api/adventures/${id}/start`);
        // Its setup is over, so whoever is still in it goes on to the story.
        if (stepAt(location.hash)?.id === id) location.hash = `#/adventures/${id}/feed`;
        return;
      }
      warning.replaceChildren(el('div', { class: 'msg msg-error missing', role: 'alert' }, el('p', {}, t('setup.missing')),
        el('ul', {}, missing.map((c) => el('li', {}, el('a', { href: setupUrl(id, c.step) }, c.text))))));
    } catch (error) {
      warning.replaceChildren(message('error', errorText(error.code)));
      // The list may show by now what the server missed.
      if (!(await page.load().catch(page.isHere))) return;
      showList();
      page.changed();
    }
    start.disabled = false;
    start.focus();
  }

  showList();
  return { nodes: [
    el('section', { class: 'card' },
      el('h1', {}, t('setup.startTitle')),
      el('p', { class: 'muted' }, t('setup.startIntro')),
      adventure.startFailure ? message('error', t('setup.startFailed', { reason: errorText(adventure.startFailure.error) })) : null,
      list,
      el('div', { class: 'actions' }, save),
      contextWarning(id),
      el('p', { class: 'muted' }, t('setup.fixed')),
      warning,
      el('div', { class: 'actions' }, start)),
    stepNav(page),
    el('details', { class: 'setup-more' }, el('summary', {}, t('setup.more')),
      el('div', { class: 'stack' }, usagePanel(id), exportPanel(adventure), deletePanel(id, page.status))),
  ] };
}

const VIEWS = new Map([
  ['basics', basicsStep], ['story', storyStep], ['boundaries', boundariesStep], ['rules', rulesStep], ['players', playersStep], ['start', startStep],
]);
