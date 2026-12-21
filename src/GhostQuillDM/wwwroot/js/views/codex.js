// The Codex (#22, spec §6 Codex and §8, ADR-0030): the adventure's public memory for the host and the players (the synopsis, the chapters, the
// characters, the entity cards with their notes), searchable and filtered by kind; the host may also show everything DM-only (hidden until asked
// for, so a host who plays can stay surprised) and edit any entry, each edit pinned. Every text here is written by a model, the host or a player,
// so it is set as text, never as Markdown or HTML.
import { api } from '../api.js';
import { el, field, message } from '../dom.js';
import { errorText, t } from '../i18n.js';

const KINDS = ['npc', 'place', 'item', 'faction', 'quest'];
const NAME_MAX = 60;
const DESCRIPTION_MAX = 600;
const NOTE_MAX = 400;
const SUMMARY_MAX = 3000;
const SYNOPSIS_MAX = 6000;

/** The filters, in the order the select offers them; threads and facts only in the host's view of secrets. */
export function filters(secrets) {
  return ['all', 'story', 'characters', ...KINDS, ...(secrets ? ['threads', 'facts'] : [])];
}

/** Whether any of the texts holds the search query (ignoring case); an empty query matches everything. */
function matches(query, ...texts) {
  const q = (query ?? '').trim().toLocaleLowerCase();
  return q === '' || texts.flat().some((text) => (text ?? '').toLocaleLowerCase().includes(q));
}

function badge(className, text, title) {
  return el('span', { class: `badge ${className}`, title }, text);
}

const secretBadge = () => badge('badge-secret', t('codex.dmOnly'));
const pinnedBadge = () => badge('badge-pinned', t('codex.pinned'), t('codex.pinnedHint'));

/**
 * What the host can do here: `edit(kind, item)` opens an editor, `unpin(kind, item, button)` gives the entry back to the Archivist, `note(card)`
 * opens the note form. Null for players and once the adventure is finished. A chapter is named by its first round (a rebuild shifts the numbers).
 */
function hostTools(codex, handlers, kind, item) {
  if (!codex.canEdit || !handlers) return null;
  return el('div', { class: 'actions codex-tools' },
    el('button', { type: 'button', class: 'btn btn-small', onclick: () => handlers.edit(kind, item) }, t('common.edit')),
    kind === 'card' ? el('button', { type: 'button', class: 'btn btn-small', onclick: () => handlers.note(item) }, t('codex.note.add')) : null,
    item.pinned === true || item.pinned?.length > 0
      ? el('button', {
        type: 'button', class: 'btn btn-small', 'aria-description': t('codex.unpinHint'), onclick: (event) => handlers.unpin(kind, item, event.currentTarget),
      }, t('codex.unpin'))
      : null);
}

function synopsisSection(codex, query, handlers) {
  const synopsis = codex.synopsis;
  if (synopsis ? !matches(query, synopsis.text) : query !== '' || codex.chapters.length === 0) return null;
  return el('section', { class: 'card codex-section' },
    el('h2', {}, t('codex.section.synopsis')),
    synopsis
      ? [el('div', { class: 'memory-head' },
        el('span', { class: 'muted' }, t('codex.synopsisCovers', { chapters: synopsis.chapters, round: synopsis.throughRound })),
        codex.host && synopsis.pinned ? pinnedBadge() : null),
      el('p', { class: 'codex-text' }, synopsis.text), hostTools(codex, handlers, 'synopsis', synopsis)]
      : el('p', { class: 'muted' }, t('codex.noSynopsis')));
}

function chaptersSection(codex, query, handlers) {
  const chapters = codex.chapters.filter((c) => matches(query, c.summary, t('codex.chapter', { number: c.number })));
  if (chapters.length === 0 && (query !== '' || !codex.synopsis)) return null;
  return el('section', { class: 'card codex-section' },
    el('h2', {}, t('codex.section.chapters')),
    chapters.length === 0 ? el('p', { class: 'muted' }, t('codex.noChapters')) : el('ol', { class: 'codex-list' }, chapters.map((c) => el('li', { class: 'codex-entry' },
      el('div', { class: 'memory-head' },
        el('h3', {}, t('codex.chapter', { number: c.number })),
        el('span', { class: 'muted' }, t('codex.chapterRounds', { first: c.firstRound, last: c.lastRound })),
        codex.host && c.pinned ? pinnedBadge() : null),
      c.summary ? el('p', { class: 'codex-text' }, c.summary) : el('p', { class: 'muted' }, t('codex.chapterNoSummary')),
      hostTools(codex, handlers, 'chapter', c)))));
}

function characterStatus(c) {
  if (c.dead) return badge('badge-locked', t('characters.dead'));
  if (c.status === 'written_out') return badge('badge-state', t('characters.writtenOut'));
  if (c.status === 'npc') return badge('badge-state', t('characters.npc'));
  return c.down ? badge('badge-locked', t('characters.down')) : null;
}

function charactersSection(codex, query) {
  const characters = codex.characters.filter((c) => matches(query, c.name, c.concept, c.appearance));
  if (characters.length === 0) return null;
  return el('section', { class: 'card codex-section' },
    el('h2', {}, t('codex.filter.characters')),
    el('ul', { class: 'codex-list' }, characters.map((c) => el('li', { class: 'codex-entry' },
      el('div', { class: 'memory-head' },
        el('a', { class: 'codex-name', href: `#/adventures/${codex.adventureId}/characters/${c.id}` }, c.name),
        characterStatus(c),
        el('span', { class: 'muted' }, c.player ? t('codex.playedBy', { name: c.player }) : t('codex.noPlayer'))),
      c.concept ? el('p', {}, c.concept) : null,
      c.appearance ? el('p', { class: 'muted' }, c.appearance) : null))));
}

function cardEntry(codex, card, handlers) {
  const retired = card.status === 'retired';
  return el('li', { class: `codex-entry${retired ? ' memory-retired' : ''}` },
    el('div', { class: 'memory-head' },
      el('h3', { class: 'codex-name' }, card.name),
      retired ? badge('badge-locked', t('codex.retired')) : null,
      card.visibility === 'dm_only' ? secretBadge() : null,
      codex.host && card.pinned.length > 0 ? pinnedBadge() : null),
    card.aliases.length > 0 ? el('p', { class: 'muted' }, t('codex.aliases', { names: card.aliases.join(', ') })) : null,
    card.description ? el('p', { class: 'codex-text' }, card.description) : null,
    card.characterId != null
      ? el('p', {}, el('a', { href: `#/adventures/${codex.adventureId}/characters/${card.characterId}` }, t('codex.characterSheet')))
      : null,
    card.notes.length === 0 ? null : el('ul', { class: 'codex-notes' }, card.notes.map((note) => el('li', {},
      el('span', { class: 'codex-text' }, note.text), note.visibility === 'dm_only' ? [' ', secretBadge()] : null))),
    hostTools(codex, handlers, 'card', card));
}

function cardsSection(codex, kind, query, handlers) {
  const cards = codex.cards.filter((c) => c.kind === kind && matches(query, c.name, c.aliases, c.description, c.notes.map((n) => n.text)))
    .sort((a, b) => (a.status === 'retired') - (b.status === 'retired') || a.name.localeCompare(b.name));
  if (cards.length === 0) return null;
  return el('section', { class: 'card codex-section' },
    el('h2', {}, t(`codex.filter.${kind}`)),
    el('ul', { class: 'codex-list' }, cards.map((card) => cardEntry(codex, card, handlers))));
}

function threadsSection(codex, query) {
  const threads = (codex.threads ?? []).filter((th) => matches(query, th.title, th.note));
  if (threads.length === 0) return null;
  return el('section', { class: 'card codex-section codex-secret' },
    el('div', { class: 'memory-head' }, el('h2', {}, t('codex.section.threads')), secretBadge()),
    el('ul', { class: 'codex-list' }, threads.map((th) => el('li', { class: 'codex-entry' },
      el('div', { class: 'memory-head' },
        el('h3', {}, th.title),
        badge(th.status === 'open' ? 'badge-pending' : 'badge-active', t(`codex.thread.${th.status}`))),
      el('p', { class: 'codex-text' }, th.note)))));
}

function factsSection(codex, query) {
  const facts = (codex.facts ?? []).filter((f) => matches(query, f.text));
  if (facts.length === 0) return null;
  return el('section', { class: 'card codex-section codex-secret' },
    el('div', { class: 'memory-head' }, el('h2', {}, t('codex.section.facts')), secretBadge()),
    el('ul', { class: 'codex-list' }, facts.map((f) => el('li', {},
      el('span', { class: 'muted' }, `${t('codex.round', { round: f.round })}: `), el('span', { class: 'codex-text' }, f.text)))));
}

/**
 * The Codex's sections for a filter (`all`, `story`, `characters`, a card kind, and in the host's view of secrets `threads` and `facts`) and a
 * search query; `handlers` are the host's edit tools (null: none). Without anything to show it says why.
 */
export function codexSections(codex, filter, search, handlers = null) {
  const query = (search ?? '').trim();
  const show = (name) => filter === 'all' || filter === name;
  const sections = [
    show('story') ? synopsisSection(codex, query, handlers) : null,
    show('story') ? chaptersSection(codex, query, handlers) : null,
    show('characters') ? charactersSection(codex, query) : null,
    ...KINDS.map((kind) => (show(kind) ? cardsSection(codex, kind, query, handlers) : null)),
    codex.secrets && show('threads') ? threadsSection(codex, query) : null,
    codex.secrets && show('facts') ? factsSection(codex, query) : null,
  ].filter((s) => s !== null);
  // Nothing remembered yet: say how the Codex fills (the characters are there from the start).
  const empty = codex.cards.length === 0 && codex.chapters.length === 0 && !codex.synopsis && query === '';
  if (empty) return [el('p', { class: 'muted codex-empty' }, t('codex.empty')), ...sections];
  return sections.length > 0 ? sections : [el('p', { class: 'muted codex-empty' }, t('codex.nothingMatches'))];
}

function select(name, values, current, label) {
  return el('select', { name }, values.map((value) => el('option', { value, selected: value === current }, label(value))));
}

/**
 * The host's card form: every field, the whole card is saved and pinned, with the version it was loaded at (the server refuses the edit if the card
 * changed since). `card` is null for a new card.
 */
export function cardForm(card, onSave, onCancel) {
  const name = el('input', { name: 'name', maxlength: NAME_MAX, required: true, value: card?.name ?? '' });
  const kind = select('kind', KINDS, card?.kind ?? 'npc', (k) => t(`codex.kind.${k}`));
  const aliases = el('textarea', { name: 'aliases', rows: 3 }, (card?.aliases ?? []).join('\n'));
  const description = el('textarea', { name: 'description', rows: 4, maxlength: DESCRIPTION_MAX }, card?.description ?? '');
  const visibility = select('visibility', ['public', 'dm_only'], card?.visibility ?? 'public', (v) => t(`codex.visibility.${v}`));
  const status = select('status', ['active', 'retired'], card?.status ?? 'active', (s) => t(`codex.status.${s}`));
  const save = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
  const form = el('form', { class: 'codex-form', novalidate: true },
    field(t('codex.card.name'), name),
    el('div', { class: 'grid-2' }, field(t('codex.card.kind'), kind), field(t('codex.card.visibility'), visibility, t('codex.card.visibilityHint'))),
    card ? field(t('codex.card.status'), status) : null,
    field(t('codex.card.aliases'), aliases, t('codex.card.aliasesHint')),
    field(t('codex.card.description'), description),
    el('small', { class: 'hint' }, t('codex.editHint')),
    el('div', { class: 'actions' }, save, el('button', { type: 'button', class: 'btn', onclick: onCancel }, t('common.cancel'))));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    onSave({
      name: name.value,
      kind: kind.value,
      aliases: aliases.value.split('\n').map((a) => a.trim()).filter((a) => a !== ''),
      description: description.value,
      visibility: visibility.value,
      status: card ? status.value : 'active',
      ...(card ? { version: card.version } : {}),
    }, save);
  });
  return form;
}

/** The host's form for a chapter summary or the synopsis: plain text, saved and pinned. */
function textForm(label, text, max, onSave, onCancel) {
  const area = el('textarea', { name: 'text', rows: 8, maxlength: max, 'aria-label': label }, text);
  const save = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
  const form = el('form', { class: 'codex-form', novalidate: true },
    field(label, area),
    el('small', { class: 'hint' }, t('codex.editHint')),
    el('div', { class: 'actions' }, save, el('button', { type: 'button', class: 'btn', onclick: onCancel }, t('common.cancel'))));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    onSave({ text: area.value }, save);
  });
  return form;
}

/** The host's note form: a line of text and its visibility. */
function noteForm(onSave, onCancel) {
  const text = el('input', { name: 'note', maxlength: NOTE_MAX, required: true });
  const visibility = select('visibility', ['public', 'dm_only'], 'public', (v) => t(`codex.visibility.${v}`));
  const save = el('button', { type: 'submit', class: 'btn btn-primary' }, t('codex.note.add'));
  const form = el('form', { class: 'codex-form', novalidate: true },
    field(t('codex.note.text'), text),
    field(t('codex.card.visibility'), visibility),
    el('div', { class: 'actions' }, save, el('button', { type: 'button', class: 'btn', onclick: onCancel }, t('common.cancel'))));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    onSave({ text: text.value, visibility: visibility.value }, save);
  });
  return form;
}

/** #/adventures/{id}/codex */
export async function codexView(app, id) {
  let secrets = false;
  let codex = await api('GET', `/api/adventures/${id}/codex`);
  let filter = 'all';
  const status = el('div');
  const editor = el('div');
  const body = el('div', { class: 'stack' });
  const heading = el('h1', {});
  const search = el('input', { type: 'search', name: 'search', placeholder: t('codex.searchPlaceholder'), 'aria-label': t('codex.search') });
  const filterSelect = el('select', { name: 'filter', 'aria-label': t('codex.filter') });
  const tools = el('div', { class: 'actions' });

  function fillFilters() {
    if (!filters(codex.secrets).includes(filter)) filter = 'all';
    filterSelect.replaceChildren(...filters(codex.secrets).map((f) => el('option', { value: f, selected: f === filter }, t(`codex.filter.${f}`))));
  }

  /** Loads the Codex again, in the host's view of secrets when `withSecrets`; the view switches only once that load succeeded. */
  async function load(note, withSecrets = secrets) {
    codex = await api('GET', `/api/adventures/${id}/codex${withSecrets ? '?secrets=true' : ''}`);
    secrets = withSecrets;
    render();
    if (note) status.replaceChildren(message('success', note));
  }

  /** Runs a host edit: its errors show in the status line; done, the Codex loads again. */
  async function run(request, note, button) {
    status.replaceChildren();
    if (button) button.disabled = true;
    try {
      await request();
      editor.replaceChildren();
      await load(note);
    } catch (error) {
      // Changed since it was loaded (by the Archivist, or a rebuild): the form is stale, so it closes and the Codex loads again.
      if (error.code === 'card_changed' || error.code === 'chapter_changed') {
        editor.replaceChildren();
        await load().catch(() => {});
      } else if (button) {
        button.disabled = false;
      }
      status.replaceChildren(message('error', errorText(error.code)));
      status.scrollIntoView?.({ block: 'nearest' });
    }
  }

  const base = `/api/adventures/${id}/codex`;
  // A card edit answers with the card as this view shows it: no DM-only note while the host stays surprised.
  const view = () => (secrets ? '?secrets=true' : '');
  const handlers = {
    edit(kind, item) {
      const close = () => editor.replaceChildren();
      const save = (path, method = 'PUT') => (data, button) => run(() => api(method, `${base}${path}`, data), t('codex.saved'), button);
      if (kind === 'card') editor.replaceChildren(el('section', { class: 'card' }, el('h2', {}, t('codex.editCard', { name: item.name })),
        cardForm(item, save(`/cards/${item.id}${view()}`), close)));
      else if (kind === 'chapter') editor.replaceChildren(el('section', { class: 'card' }, el('h2', {}, t('codex.chapter', { number: item.number })),
        textForm(t('codex.summary'), item.summary, SUMMARY_MAX,
          (data, button) => save(`/chapters/${item.firstRound}`)({ ...data, lastRound: item.lastRound }, button), close)));
      else editor.replaceChildren(el('section', { class: 'card' }, el('h2', {}, t('codex.section.synopsis')),
        textForm(t('codex.section.synopsis'), item.text, SYNOPSIS_MAX, save('/synopsis'), close)));
      editor.querySelector?.('input, textarea')?.focus();
      editor.scrollIntoView?.({ block: 'nearest' });
    },
    note(card) {
      editor.replaceChildren(el('section', { class: 'card' }, el('h2', {}, t('codex.noteFor', { name: card.name })),
        noteForm((data, button) => run(() => api('POST', `${base}/cards/${card.id}/notes${view()}`, data), t('codex.noteAdded'), button),
          () => editor.replaceChildren())));
      editor.querySelector?.('input')?.focus();
      editor.scrollIntoView?.({ block: 'nearest' });
    },
    unpin(kind, item, button) {
      const path = kind === 'card' ? `/cards/${item.id}/unpin${view()}` : kind === 'chapter' ? `/chapters/${item.firstRound}/unpin` : '/synopsis/unpin';
      run(() => api('POST', `${base}${path}`), t('codex.unpinned'), button);
    },
  };

  function render() {
    heading.replaceChildren(t('codex.heading', { title: codex.title }));
    fillFilters();
    tools.replaceChildren();
    if (codex.canEdit) {
      tools.append(el('button', { type: 'button', class: 'btn', onclick: () => {
        editor.replaceChildren(el('section', { class: 'card' }, el('h2', {}, t('codex.newCard')),
          cardForm(null, (data, button) => run(() => api('POST', `${base}/cards${view()}`, data), t('codex.saved'), button), () => editor.replaceChildren())));
        editor.querySelector?.('input')?.focus();
      } }, t('codex.newCard')));
    }
    if (codex.host) {
      tools.append(el('button', { type: 'button', class: 'btn', onclick: () => {
        status.replaceChildren();
        // An open editor belongs to the view it was opened in (it may hold a DM-only card).
        editor.replaceChildren();
        load(null, !secrets).catch((error) => status.replaceChildren(message('error', errorText(error.code))));
      } }, t(secrets ? 'codex.secrets.hide' : 'codex.secrets.show')));
    }
    // replaceChildren would print null as text, so only what is shown is passed.
    body.replaceChildren(...[
      codex.secrets ? message('info', t('codex.secrets.shown')) : null,
      codex.state === 'finished' ? el('p', { class: 'muted' }, t('codex.finished')) : null,
      ...codexSections(codex, filter, search.value, codex.canEdit ? handlers : null),
    ].filter((node) => node !== null));
  }

  search.addEventListener('input', render);
  filterSelect.addEventListener('change', () => {
    filter = filterSelect.value;
    render();
  });
  render();
  return el('div', { class: 'stack codex' },
    el('div', { class: 'page-head' },
      heading,
      el('div', { class: 'actions' },
        el('a', { class: 'btn', href: `#/adventures/${id}/feed` }, t('feed.open')),
        el('a', { class: 'btn', href: `#/adventures/${id}` }, t('feed.details')))),
    el('p', { class: 'muted' }, t('codex.intro')),
    el('div', { class: 'card codex-controls' },
      el('div', { class: 'codex-search' }, field(t('codex.search'), search), field(t('codex.filter'), filterSelect)),
      codex.host ? el('small', { class: 'hint' }, t('codex.secrets.hint')) : null,
      tools),
    status,
    editor,
    body);
}
