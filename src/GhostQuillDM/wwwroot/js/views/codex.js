// The Codex (#22, spec §6 Codex and §8, ADR-0030): the adventure's public memory for the host and the players (the synopsis, the chapters, the
// characters, the entity cards with their notes), searchable and filtered by kind; the host may also show everything DM-only (hidden until asked
// for, so a host who plays can stay surprised) and edit any entry, each edit pinned. Every text here is written by a model, the host or a player,
// so it is set as text, never as Markdown or HTML.
import { api } from '../api.js';
import { el, field, focusLost, message } from '../dom.js';
import { draftKeys, draftNewer, draftOpen, draftValues, dropDrafts, dropIfGone, hasDraft, keepDraft, settleDrafts, waitingDrafts } from '../drafts.js';
import { chapterRounds, errorText, t } from '../i18n.js';
import { titled } from '../page-title.js';
import { storyUrl } from '../story-rounds.js';

const KINDS = ['npc', 'place', 'item', 'faction', 'quest'];
const NAME_MAX = 60;
const DESCRIPTION_MAX = 600;
const NOTE_MAX = 400;
const SUMMARY_MAX = 3000;
const SYNOPSIS_MAX = 6000;

/** What names an entry among those of its kind: a chapter's first round (a rebuild shifts the numbers), a card's id; a card yet to be made is `new`. */
const refOf = (kind, item) => (kind === 'synopsis' ? 'current' : kind === 'chapter' ? item.firstRound : item?.id ?? 'new');

/** The entry an editor of `kind` belongs to, as the Codex has it now: null for a new card, undefined when it is not there. */
function entryOf(codex, kind, ref) {
  if (kind === 'synopsis') return codex.synopsis ?? undefined;
  if (kind === 'chapter') return codex.chapters.find((c) => String(c.firstRound) === String(ref));
  return ref === 'new' ? null : codex.cards.find((c) => String(c.id) === String(ref));
}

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
 * opens the note form. Null for players and once the adventure is finished.
 */
function hostTools(codex, handlers, kind, item) {
  if (!codex.canEdit || !handlers) return null;
  return el('div', { class: 'actions codex-tools' },
    el('button', { type: 'button', class: 'btn btn-small', id: `codex-${kind}-${refOf(kind, item)}`, onclick: () => handlers.edit(kind, item) }, t('common.edit')),
    kind === 'card' ? el('button', { type: 'button', class: 'btn btn-small', id: `codex-note-${item.id}`, onclick: () => handlers.note(item) }, t('codex.note.add')) : null,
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
        el('span', { class: 'muted' }, chapterRounds(c.firstRound, c.lastRound)),
        codex.host && c.pinned ? pinnedBadge() : null),
      c.summary ? el('p', { class: 'codex-text' }, c.summary) : el('p', { class: 'muted' }, t('codex.chapterNoSummary')),
      el('p', {}, el('a', { href: storyUrl(codex.adventureId, c.firstRound) }, t('codex.readChapter', { number: c.number }))),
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

/** A card as {@link cardForm} holds it; `status` is active for a new one. */
const cardValues = (card) => ({
  name: card?.name ?? '', kind: card?.kind ?? 'npc', aliases: (card?.aliases ?? []).join('\n'), description: card?.description ?? '',
  visibility: card?.visibility ?? 'public', status: card?.status ?? 'active',
});

/** The fields of an editor as a form, with `read()` and `write(values)` for its draft (drafts.js). */
function editorForm(inputs, ...nodes) {
  return {
    form: el('form', { class: 'codex-form', novalidate: true }, ...nodes),
    read: () => Object.fromEntries(Object.entries(inputs).map(([name, node]) => [name, node.value])),
    write: (values) => { for (const [name, node] of Object.entries(inputs)) node.value = values[name]; },
  };
}

/** The host's card form: every field, as the whole card is saved and pinned. `card` is null for a new card, which has no status to pick. */
export function cardForm(card) {
  const values = cardValues(card);
  const name = el('input', { name: 'name', maxlength: NAME_MAX, required: true, value: values.name });
  const kind = select('kind', KINDS, values.kind, (k) => t(`codex.kind.${k}`));
  const aliases = el('textarea', { name: 'aliases', rows: 3 }, values.aliases);
  const description = el('textarea', { name: 'description', rows: 4, maxlength: DESCRIPTION_MAX }, values.description);
  const visibility = select('visibility', ['public', 'dm_only'], values.visibility, (v) => t(`codex.visibility.${v}`));
  const status = select('status', ['active', 'retired'], values.status, (s) => t(`codex.status.${s}`));
  return editorForm({ name, kind, aliases, description, visibility, status },
    field(t('codex.card.name'), name),
    el('div', { class: 'grid-2' }, field(t('codex.card.kind'), kind), field(t('codex.card.visibility'), visibility, t('codex.card.visibilityHint'))),
    card ? field(t('codex.card.status'), status) : null,
    field(t('codex.card.aliases'), aliases, t('codex.card.aliasesHint')),
    field(t('codex.card.description'), description),
    el('small', { class: 'hint' }, t('codex.editHint')));
}

/** The host's form for a chapter summary or the synopsis: plain text, saved and pinned. */
function textForm(label, max) {
  const text = el('textarea', { name: 'text', rows: 8, maxlength: max, 'aria-label': label });
  return editorForm({ text }, field(label, text), el('small', { class: 'hint' }, t('codex.editHint')));
}

/** The host's note form: a line of text and its visibility. */
function noteForm() {
  const text = el('input', { name: 'note', maxlength: NOTE_MAX, required: true });
  const visibility = select('visibility', ['public', 'dm_only'], 'public', (v) => t(`codex.visibility.${v}`));
  return editorForm({ text, visibility }, field(t('codex.note.text'), text), field(t('codex.card.visibility'), visibility));
}

/** The new version of an entry, shown with the host's text when someone else (the Archivist, a rebuild, another tab) changed it meanwhile. */
function newVersion(...nodes) {
  return el('section', { 'aria-label': t('codex.newVersion') }, el('h3', {}, t('codex.newVersion')), ...nodes);
}

function cardVersion(card) {
  const row = (label, value) => [el('dt', {}, label), el('dd', { class: 'codex-text' }, value || '—')];
  return newVersion(el('dl', { class: 'facts' },
    row(t('codex.card.name'), card.name),
    row(t('codex.card.kind'), t(`codex.kind.${card.kind}`)),
    row(t('codex.card.visibility'), t(`codex.visibility.${card.visibility}`)),
    row(t('codex.card.status'), t(`codex.status.${card.status}`)),
    row(t('codex.card.aliases'), card.aliases),
    row(t('codex.card.description'), card.description)));
}

/** #/adventures/{id}/codex */
export async function codexView(app, id) {
  let secrets = false;
  // The view the host asked for last, which is not shown before it is loaded.
  let wanted = false;
  let codex = await api('GET', `/api/adventures/${id}/codex`).catch(dropIfGone(`${id}/`));
  let filter = 'all';
  // The open editor: what it edits (its kind, and its entry's name among them, see refOf), its draft's key and its draft.
  let open = null;
  const status = el('div');
  const editor = el('div');
  const body = el('div', { class: 'stack' });
  const heading = el('h1', {});
  const root = el('div', { class: 'stack codex' });
  const search = el('input', { type: 'search', name: 'search', placeholder: t('codex.searchPlaceholder'), 'aria-label': t('codex.search') });
  const filterSelect = el('select', { name: 'filter', 'aria-label': t('codex.filter') });
  const newCard = el('button', { type: 'button', class: 'btn', onclick: () => edit('card', null) }, t('codex.newCard'));
  const showSecrets = el('button', { type: 'button', class: 'btn', onclick: () => {
    status.replaceChildren();
    load(null, !secrets).catch(showError);
  } });

  function fillFilters() {
    if (!filters(codex.secrets).includes(filter)) filter = 'all';
    filterSelect.replaceChildren(...filters(codex.secrets).map((f) => el('option', { value: f, selected: f === filter }, t(`codex.filter.${f}`))));
  }

  function showError(error) {
    status.replaceChildren(message('error', error.text ?? errorText(error.code)));
    status.scrollIntoView?.({ block: 'nearest' });
  }

  /** Loads the Codex again, in the host's view of secrets when `withSecrets`; the view switches only once that load succeeded. */
  async function load(note, withSecrets = wanted) {
    wanted = withSecrets;
    try {
      let loaded;
      do {
        withSecrets = wanted;
        loaded = await api('GET', `/api/adventures/${id}/codex${withSecrets ? '?secrets=true' : ''}`);
        // Asked for the other view while this one was loading: what was hidden meanwhile must not come back with it.
      } while (withSecrets !== wanted);
      codex = loaded;
    } catch (error) {
      wanted = secrets;
      throw error.status === 404 ? Object.assign(error, { text: t('ooc.gone') }) : error;
    }
    const hiding = secrets && !withSecrets;
    // Hiding the DM-only entries hides an editor with one too, also one whose card has left the view with them.
    if (hiding && open) {
      const item = entryOf(codex, open.kind, open.ref);
      if (item === undefined || isSecret(open.key, item)) closeEditor();
    }
    secrets = withSecrets;
    settle();
    render();
    if (note) status.replaceChildren(message('success', note));
  }

  // ---- Unsaved changes (#98, drafts.js): one draft per entry, `{adventure}/codex/{kind}/{ref}`; at most one of them is in the open editor.

  const drafts = `${id}/codex/`;
  const keyOf = (kind, ref) => `${drafts}${kind}/${ref}`;
  const partsOf = (key) => key.slice(drafts.length).split('/');

  /** Whether the draft holds text of a DM-only entry: it is as secret as the entry. */
  const isSecret = (key, item) => item?.visibility === 'dm_only' || draftValues(key)?.visibility === 'dm_only';

  /** Whether the entry is one a rebuild of the memory drops and writes again: its draft waits for it. Such an entry is never a DM-only one. */
  const comesBack = (kind) => kind === 'chapter' || kind === 'synopsis';

  /** Drops the drafts nobody can save any more. A card that is not in the players' view may be a DM-only one, so its draft stays until that is known. */
  function settle() {
    settleDrafts({ id, state: codex.state });
    for (const key of draftKeys(drafts)) {
      const [kind, ref] = partsOf(key);
      if (key !== open?.key && secrets && !comesBack(kind) && entryOf(codex, kind, ref) === undefined) dropDrafts(key);
    }
  }

  /** What an editor is called, by the entry it is for. */
  function titleOf(kind, item) {
    if (kind === 'synopsis') return t('codex.section.synopsis');
    if (kind === 'chapter') return t('codex.chapter', { number: item.number });
    if (kind === 'note') return t('codex.noteFor', { name: item.name });
    return item ? t('codex.editCard', { name: item.name }) : t('codex.newCard');
  }

  const isAway = (key) => {
    const [kind, ref] = partsOf(key);
    return comesBack(kind) && entryOf(codex, kind, ref) === undefined;
  };

  /** What to call a draft's entry outside its editor: null for one that is not shown, or a DM-only one in the players' view. */
  function nameOf(key) {
    const [kind, ref] = partsOf(key);
    const item = entryOf(codex, kind, ref);
    if (isAway(key)) return kind === 'chapter' ? t('codex.chapterFrom', { first: ref }) : titleOf(kind);
    if (item === undefined || (!secrets && isSecret(key, item))) return null;
    return kind === 'card' && item ? item.name : titleOf(kind, item);
  }

  /** The editors with unsaved changes that are not open. In the players' view a DM-only entry is not named, and nothing of its text is shown. */
  const waiting = waitingDrafts(drafts, {
    text: (key) => {
      const name = nameOf(key);
      if (isAway(key)) return t('codex.waitingAway', { name });
      if (name !== null) return t('draft.waitingFor', { name });
      return t(entryOf(codex, ...partsOf(key)) === undefined ? 'codex.waitingNotShown' : 'codex.waitingSecret');
    },
    canOpen: (key) => !isAway(key),
    open: (key) => {
      const [kind, ref] = partsOf(key);
      const item = entryOf(codex, kind, ref);
      if (item === undefined) showThenEdit(kind, ref);
      else edit(kind, item);
    },
    discarded: (key) => {
      showWaiting();
      focusOpener(...partsOf(key));
    },
  });

  function showWaiting() {
    if (codex.canEdit) waiting.show(open?.key);
    else waiting.node.replaceChildren();
  }

  /** The host asks for the text of an entry that is not in the players' view: shows the DM-only entries, and the editor if it is one of them. */
  async function showThenEdit(kind, ref) {
    status.replaceChildren();
    try {
      await load(null, true);
      const item = entryOf(codex, kind, ref);
      if (item !== undefined) return edit(kind, item);
      showError({ text: t('codex.entryGone') });
      newCard.focus?.();
    } catch (error) {
      showError(error);
    }
  }

  // ---- Editing

  const base = `/api/adventures/${id}/codex`;
  // A card edit answers with the card as this view shows it: no DM-only note while the host stays surprised.
  const view = () => (secrets ? '?secrets=true' : '');

  /**
   * Per kind of editor: its `form` for an entry; `values`, the entry as the form holds it (null: always something new, so no version to compare);
   * `beside`, how a newer version is shown; `send`, which saves the values over the entry `now` and returns the entry saved (nothing for something
   * new); and what to say then.
   */
  const EDITORS = {
    card: {
      form: cardForm,
      values: cardValues,
      beside: cardVersion,
      send: async (values, now) => {
        const card = { ...values, aliases: values.aliases.split('\n').map((a) => a.trim()).filter((a) => a !== '') };
        if (now) return api('PUT', `${base}/cards/${now.id}${view()}`, { ...card, version: now.version });
        await api('POST', `${base}/cards${view()}`, card);
        return null;
      },
      done: 'codex.saved',
    },
    note: {
      form: noteForm,
      values: null,
      send: async (values, card) => { await api('POST', `${base}/cards/${card.id}/notes${view()}`, values); },
      done: 'codex.noteAdded',
    },
    chapter: {
      form: () => textForm(t('codex.summary'), SUMMARY_MAX),
      // The rounds too: a chapter that was closed again with other rounds is another one, whatever its summary says.
      values: (chapter) => ({ text: chapter.summary, firstRound: chapter.firstRound, lastRound: chapter.lastRound }),
      beside: (chapter) => newVersion(
        el('p', { class: 'muted' }, chapterRounds(chapter.firstRound, chapter.lastRound)),
        el('p', { class: 'codex-text' }, chapter.text || t('codex.chapterNoSummary'))),
      send: (values, now) => api('PUT', `${base}/chapters/${now.firstRound}`, { ...values, lastRound: now.lastRound }),
      done: 'codex.saved',
    },
    synopsis: {
      form: () => textForm(t('codex.section.synopsis'), SYNOPSIS_MAX),
      values: (synopsis) => ({ text: synopsis.text }),
      beside: (synopsis) => newVersion(el('p', { class: 'codex-text' }, synopsis.text)),
      send: (values) => api('PUT', `${base}/synopsis`, values),
      done: 'codex.saved',
    },
  };

  function closeEditor() {
    open?.draft.close();
    open = null;
    editor.replaceChildren();
    showWaiting();
  }

  /** Once an editor or a note about it is gone, the keyboard goes on at the button that opens it, or at "New card" when that is not shown. */
  function focusOpener(kind, ref) {
    (body.querySelector?.(`[id="codex-${kind}-${ref}"]`) ?? newCard).focus?.();
  }

  /** Opens the editor of an entry (null: a new card); one that was open closes and keeps its unsaved changes. */
  function edit(kind, item, focus = true) {
    closeEditor();
    const { form: makeForm, values, beside, send, done } = EDITORS[kind];
    const ref = refOf(kind, item);
    const key = keyOf(kind, ref);
    const { form, read, write } = makeForm(item);
    // The entry as it was last loaded, whose version a save names.
    let now = item;
    const fresh = !values || !item;
    const latest = async () => {
      await load();
      const found = entryOf(codex, kind, ref);
      if (found === undefined) throw Object.assign(new Error('not shown'), { text: t(comesBack(kind) ? 'codex.entryAway' : secrets ? 'codex.entryGone' : 'codex.entryNotShown') });
      now = found;
      return values(now);
    };
    const isOpen = () => open?.draft === draft;
    /**
     * The entry was saved: its editor closes, unless another one is open by now or it holds text for something else that is new, and the page
     * shows the Codex as it is.
     */
    const ended = async () => {
      const closes = isOpen() && !(fresh && hasDraft(key));
      if (closes) closeEditor();
      await load(t(done));
      if (closes || focusLost()) focusOpener(kind, ref);
    };
    /** The Codex was drawn anew after the user had gone "Back": the button that had the keyboard is another one now. */
    const keepKeyboard = () => {
      if (focusLost()) focusOpener(kind, ref);
    };
    /** Why nothing was saved; with another editor open, it says what was not. */
    const failed = (text) => showError({ text: isOpen() ? text : `${nameOf(key) ?? t('codex.entry')}: ${text}` });
    const draft = keepDraft(form, key, {
      saved: values ? values(item) : { text: '', visibility: 'public' },
      read,
      write,
      latest: fresh ? undefined : latest,
      beside,
      savedAway: () => ended().catch(showError),
    });
    form.append(draft.note, el('div', { class: 'actions' },
      el('button', { type: 'submit', class: 'btn btn-primary' }, t(kind === 'note' ? 'codex.note.add' : 'common.save')),
      el('button', { type: 'button', class: 'btn', onclick: () => {
        closeEditor();
        focusOpener(kind, ref);
      } }, t('common.back'))));

    const save = () => draft.save(async (typed) => {
      const saved = await send(typed, now);
      return saved ? values(saved) : undefined;
    });
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      status.replaceChildren();
      try {
        // Changed between asking for its version and saving it: asked again, the new version is shown first.
        const saved = await save().catch((error) => (['card_changed', 'chapter_changed'].includes(error.code) ? save() : Promise.reject(error)));
        if (saved) await ended();
        else if (isOpen()) draft.note.scrollIntoView?.({ block: 'nearest' });
        else {
          if (draftNewer(key)) failed(t('draft.notSaved'));
          keepKeyboard();
        }
      } catch (error) {
        // Not found: the entry is gone, or the whole adventure, which loading the Codex tells.
        const why = error.status === 404 && !error.text ? await load().then(() => ({ text: t(comesBack(kind) ? 'codex.entryAway' : 'codex.entryGone') }), (e) => e) : error;
        failed(why.text ?? errorText(why.code));
        if (!isOpen()) keepKeyboard();
      }
    });
    open = { kind, ref, key, draft };
    showWaiting();
    editor.replaceChildren(el('section', { class: 'card' }, el('h2', {}, titleOf(kind, item)), form));
    if (!focus) return;
    editor.querySelector?.('input, textarea')?.focus();
    editor.scrollIntoView?.({ block: 'nearest' });
  }

  const handlers = {
    edit,
    note: (card) => edit('note', card),
    /** Gives an entry back to the Archivist and loads the Codex again; an open editor stays. */
    async unpin(kind, item, button) {
      const path = kind === 'card' ? `/cards/${item.id}/unpin${view()}` : kind === 'chapter' ? `/chapters/${item.firstRound}/unpin` : '/synopsis/unpin';
      status.replaceChildren();
      if (button) button.disabled = true;
      try {
        await api('POST', `${base}${path}`);
        await load(t('codex.unpinned'));
        // The pressed button is gone; the keyboard stays where the host has taken it meanwhile.
        if (focusLost()) focusOpener(kind, refOf(kind, item));
      } catch (error) {
        if (button) button.disabled = false;
        showError(error);
      }
    },
  };

  function render() {
    heading.replaceChildren(t('codex.heading', { title: codex.title }));
    titled(root, t('codex.open'), codex.title);
    fillFilters();
    newCard.hidden = !codex.canEdit;
    showSecrets.replaceChildren(t(secrets ? 'codex.secrets.hide' : 'codex.secrets.show'));
    showWaiting();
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
  settle();
  // An editor that was open with unsaved changes when the page went away is open again, but not with text of a DM-only entry.
  const left = codex.canEdit ? draftKeys(drafts).find((key) => draftOpen(key) && nameOf(key) !== null && !isAway(key)) : undefined;
  if (left) {
    const [kind, ref] = partsOf(left);
    edit(kind, entryOf(codex, kind, ref), false);
  }
  render();
  root.append(
    el('div', { class: 'page-head' },
      heading,
      el('div', { class: 'actions' },
        el('a', { class: 'btn', href: `#/adventures/${id}/feed` }, t('feed.open')),
        el('a', { class: 'btn', href: `#/adventures/${id}` }, t('feed.details')))),
    el('p', { class: 'muted' }, t('codex.intro')),
    el('div', { class: 'card codex-controls' },
      el('div', { class: 'codex-search' }, field(t('codex.search'), search), field(t('codex.filter'), filterSelect)),
      codex.host ? el('small', { class: 'hint' }, t('codex.secrets.hint')) : null,
      codex.host ? el('div', { class: 'actions' }, newCard, showSecrets) : null),
    status,
    waiting.node,
    editor,
    body);
  return root;
}
