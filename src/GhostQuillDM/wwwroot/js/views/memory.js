// The admins' view of an adventure's memory (#17, ADR-0021; entity cards #18, ADR-0023): what the Archivist derived from each final round
// (summaries, facts with importance, visibility and entities, threads with their history, entity cards with their history and notes), the
// chapters and the synopsis with its history (#21), and its jobs, with the rebuild. DM-only facts, cards and notes are shown, marked: only admins see this page (the players' Codex is #22). Every text
// is model or player text, so it is set as text, never as Markdown or HTML.
import { api } from '../api.js';
import { confirmButton, el, message } from '../dom.js';
import { chapterRounds, errorText, plural, t } from '../i18n.js';
import { titled } from '../page-title.js';

/** A translated label for a value the server sends, or the value itself if the UI has no text for it. */
function label(prefix, value) {
  const key = `${prefix}.${value}`;
  const text = t(key);
  return text === key ? value : text;
}

/**
 * The rebuild button (a second click confirms: it costs one LLM call per final round). `begin` is called when it begins and gives what says how it went, as
 * answerBar() does; `done`, if given, runs once the rounds are queued.
 */
export function rebuildButton(adventureId, begin, done) {
  return confirmButton(t('memory.rebuild'), t('memory.rebuildConfirm'), async () => {
    const answer = begin();
    try {
      const result = await api('POST', `/api/admin/adventures/${adventureId}/memory/rebuild`, {});
      answer.worked(plural('memory.rebuiltFrom', result.rounds, { rounds: result.rounds, from: result.fromRound }));
      await done?.();
    } catch (error) {
      answer.refused(error);
    }
  }, 'btn btn-small');
}

/** A hook's jobs that are not done: their state, round, tries and last error, or that they wait for the host to choose a provider (#90). */
function openJobs(jobs) {
  const open = jobs.filter((j) => j.state !== 'done');
  return open.length === 0 ? null : el('ul', { class: 'memory-list' }, open.map((j) => el('li', {},
    el('span', { class: `badge ${j.state === 'failed' ? 'badge-locked' : 'badge-pending'}` }, label('memory.job', j.state)), ' ',
    t('memory.jobLine', { round: j.round, attempts: j.attempts }),
    j.waitingForProvider ? el('span', { class: 'muted' }, ` · ${t('memory.jobWaitsForProvider')}`)
      : j.error ? el('span', { class: 'muted', title: j.error }, ` · ${label('error', j.error)}`) : null)));
}

function jobsCard(memory) {
  const done = memory.jobs.filter((j) => j.state === 'done').length;
  return el('section', { class: 'card memory-jobs' },
    el('h2', {}, t('memory.jobs')),
    el('p', {}, t('memory.archivedCount', { done, total: memory.jobs.length })),
    openJobs(memory.jobs));
}

function pinnedBadge(pinned) {
  return pinned ? el('span', { class: 'badge badge-warning' }, t('memory.pinned')) : null;
}

/**
 * The chapters and the synopsis (#21, ADR-0027): the current synopsis and the chapters it covers, its earlier versions (folded), the chapters jobs
 * not done, and every closed chapter, newest first, with its rounds, why it closed and its summary.
 */
function chaptersCard(memory, opened) {
  const [synopsis, ...older] = memory.synopses;
  const covers = (s) => t('memory.synopsisCovers', { chapters: s.chapters, round: s.throughRound });
  return el('section', { class: 'card memory-chapters' },
    el('h2', {}, t('memory.chapters')),
    el('h3', {}, t('memory.synopsis')),
    synopsis
      ? el('div', { class: 'memory-synopsis' }, el('p', {}, synopsis.text), el('p', { class: 'muted' }, covers(synopsis), ' ', pinnedBadge(synopsis.pinned)))
      : el('p', { class: 'muted' }, t('memory.noSynopsis')),
    older.length === 0 ? null : folding(opened, 'synopses', t('memory.synopsisHistory', { count: older.length }),
      el('ol', { class: 'memory-history' }, older.map((s) => el('li', {}, el('span', { class: 'muted' }, `${covers(s)}: `), s.text, ' ', pinnedBadge(s.pinned))))),
    openJobs(memory.chapterJobs),
    memory.chapters.length === 0 ? el('p', { class: 'muted' }, t('memory.noChapters')) : el('ul', { class: 'memory-list' },
      [...memory.chapters].reverse().map((c) => el('li', { class: 'memory-chapter' },
        el('div', { class: 'memory-head' },
          el('strong', {}, t('memory.chapter', { number: c.number })),
          el('span', { class: 'muted' }, chapterRounds(c.firstRound, c.lastRound)),
          el('span', { class: 'badge badge-state' }, label('memory.closedBy', c.closedBy)),
          pinnedBadge(c.pinned)),
        c.summary ? el('p', {}, c.summary) : el('p', { class: 'muted' }, t('memory.chapterNoSummary'))))));
}

function threadsCard(memory) {
  return el('section', { class: 'card' },
    el('h2', {}, t('memory.threads')),
    memory.threads.length === 0 ? el('p', { class: 'muted' }, t('memory.noThreads')) : el('ul', { class: 'memory-list' },
      memory.threads.map((thread) => el('li', { class: 'memory-thread' },
        el('div', { class: 'memory-head' },
          el('strong', {}, thread.title),
          el('span', { class: `badge ${thread.status === 'open' ? 'badge-pending' : 'badge-active'}` }, label('memory.status', thread.status))),
        el('ol', { class: 'memory-history' }, thread.entries.map((entry) => el('li', {},
          el('span', { class: 'muted' }, `${t('memory.round', { round: entry.round })} · ${label('memory.change', entry.change)}: `),
          entry.note)))))));
}

function visibilityBadge(visibility) {
  return el('span', { class: `badge ${visibility === 'dm_only' ? 'badge-warning' : 'badge-active'}` }, label('memory.visibility', visibility));
}

/** A fact's entity names; those that stand for an entity card are bold and name the card in their tooltip. */
function entityNames(fact, cards) {
  return fact.entities.flatMap((name, i) => {
    const card = cards.get(fact.entityCards?.[i]);
    return [i > 0 ? ', ' : '', card ? el('strong', { title: t('memory.linkedCard', { name: card.name }) }, name) : name];
  });
}

function factItem(fact, cards) {
  return el('li', { class: 'memory-fact' },
    el('span', {}, fact.text),
    el('span', { class: 'memory-tags' },
      el('span', { class: 'badge' }, t('memory.importance', { importance: fact.importance })),
      visibilityBadge(fact.visibility),
      fact.entities.length > 0 ? el('span', { class: 'muted' }, t('memory.about'), ' ', entityNames(fact, cards)) : null));
}

/** One value of a card's history as a line: the round, the field and its value (aliases one per line in the API, shown as a list). */
function historyItem(value) {
  const shown = value.field === 'aliases' ? (value.value === '' ? t('memory.card.noAliases') : value.value.split('\n').join(', '))
    : value.field === 'kind' ? label('memory.kind', value.value)
      : value.field === 'status' ? label('memory.cardStatus', value.value)
        : value.field === 'visibility' ? label('memory.visibility', value.value)
          : value.value;
  return el('li', {},
    el('span', { class: 'muted' }, `${t('memory.round', { round: value.round })} · ${label('memory.field', value.field)}: `),
    shown,
    value.pinned ? [' ', el('span', { class: 'badge badge-warning' }, t('memory.pinned'))] : null,
    value.source === 'archivist' ? null : [' ', el('span', { class: 'muted' }, `(${label('memory.source', value.source)})`)]);
}

/**
 * A folding section that stays open across the view's reloads (it polls while the Archivist works): `opened` holds the keys of the open
 * ones, kept by the view.
 */
function folding(opened, key, summary, content) {
  return el('details', {
    class: 'memory-details',
    open: opened.has(key),
    ontoggle: (event) => (event.target.open ? opened.add(key) : opened.delete(key)),
  }, el('summary', {}, summary), content);
}

function cardItem(card, facts, opened) {
  const about = facts.filter((f) => (f.entityCards ?? []).includes(card.id));
  return el('li', { class: `memory-card${card.status === 'retired' ? ' memory-retired' : ''}` },
    el('div', { class: 'memory-head' },
      el('strong', {}, card.name),
      el('span', { class: 'badge' }, label('memory.kind', card.kind)),
      el('span', { class: `badge ${card.status === 'retired' ? 'badge-locked' : 'badge-active'}` }, label('memory.cardStatus', card.status)),
      visibilityBadge(card.visibility),
      card.origin === 'character' ? el('span', { class: 'badge badge-state' }, t('memory.card.fromCharacter')) : null,
      card.sharedName ? el('span', { class: 'badge badge-warning', title: t('memory.card.sharedNameHint') }, t('memory.card.sharedName')) : null),
    card.aliases.length > 0 ? el('p', { class: 'muted' }, t('memory.card.aliases', { names: card.aliases.join(', ') })) : null,
    card.description ? el('p', {}, card.description) : null,
    el('p', { class: 'muted' }, t('memory.card.created', { round: card.round }),
      card.pinned.length > 0 ? [' · ', t('memory.card.pinnedFields', { fields: card.pinned.map((f) => label('memory.field', f)).join(', ') })] : null),
    card.notes.length === 0 ? null : el('ol', { class: 'memory-history' }, card.notes.map((note) => el('li', {},
      el('span', { class: 'muted' }, `${t('memory.round', { round: note.round })}: `), note.text, ' ', visibilityBadge(note.visibility)))),
    folding(opened, `history-${card.id}`, plural('memory.card.history', card.history.length, { count: card.history.length }),
      el('ol', { class: 'memory-history' }, card.history.map(historyItem))),
    about.length === 0 ? null : folding(opened, `facts-${card.id}`, t('memory.card.facts', { count: about.length }),
      el('ul', { class: 'memory-history' }, about.map((f) => el('li', {},
        el('span', { class: 'muted' }, `${t('memory.round', { round: f.round })}: `), f.text, ' ', visibilityBadge(f.visibility))))));
}

function cardsCard(memory, opened) {
  const facts = memory.memories.filter((m) => m.kind === 'fact');
  return el('section', { class: 'card' },
    el('h2', {}, t('memory.cards')),
    memory.cards.length === 0 ? el('p', { class: 'muted' }, t('memory.noCards')) : el('ul', { class: 'memory-list memory-cards' },
      memory.cards.map((card) => cardItem(card, facts, opened))));
}

function roundCard(round, memories, cards) {
  const summary = memories.find((m) => m.kind === 'round_summary');
  const facts = memories.filter((m) => m.kind === 'fact');
  return el('section', { class: 'card memory-round' },
    el('div', { class: 'memory-head' },
      el('h3', {}, t('memory.round', { round: round.round })),
      round.sceneEnded ? el('span', { class: 'badge badge-state' }, t('memory.sceneEnded')) : null,
      round.dropped > 0 ? el('span', { class: 'badge badge-warning' }, plural('memory.dropped', round.dropped, { count: round.dropped })) : null),
    summary ? el('p', {}, summary.text, ' ', el('span', { class: 'badge' }, t('memory.importance', { importance: summary.importance }))) : null,
    facts.length > 0 ? el('ul', { class: 'memory-list' }, facts.map((fact) => factItem(fact, cards))) : null);
}

/**
 * How long until the view looks again: 2 s while the first open job (rounds run in order, the others wait for it) runs or is due within 10 s,
 * 30 s while it waits for a later try, or while the adventure has no provider (`noProvider`), null when every job is settled.
 */
function nextLook(jobs, noProvider) {
  const first = jobs.filter((j) => j.state === 'pending' || j.state === 'running').sort((a, b) => a.round - b.round)[0];
  if (!first) return null;
  if (noProvider) return 30000;
  const soon = first.state === 'running' || first.nextAttemptAt == null || new Date(first.nextAttemptAt).getTime() - Date.now() < 10000;
  return soon ? 2000 : 30000;
}

/** #/admin/adventures/{id}/memory */
export async function memoryView(app, adventureId) {
  const status = el('div');
  const body = el('div', { class: 'stack' });
  const heading = el('h1', {});
  const view = el('div', { class: 'stack' });

  let timer = null;
  let stopped = false;
  // The cards' open history and facts sections, by card, kept across reloads.
  const opened = new Set();

  async function load() {
    clearTimeout(timer);
    const memory = await api('GET', `/api/admin/adventures/${adventureId}/memory`);
    heading.textContent = t('memory.title', { title: memory.title });
    titled(view, t('memory.open'), memory.title);
    const rounds = [...memory.rounds].reverse();
    const cards = new Map(memory.cards.map((card) => [card.id, card]));
    body.replaceChildren(
      jobsCard(memory),
      chaptersCard(memory, opened),
      threadsCard(memory),
      cardsCard(memory, opened),
      el('h2', {}, t('memory.rounds')),
      rounds.length === 0
        ? el('p', { class: 'muted' }, t('memory.none'))
        : el('div', { class: 'stack' }, rounds.map((round) => roundCard(round, memory.memories.filter((m) => m.round === round.round), cards))));
    // Look again soon while the Archivist works or a job is due within moments; slowly while jobs only wait for a later try or a provider;
    // not at all when nothing is left to do.
    const noProvider = [...memory.jobs, ...memory.chapterJobs].some((j) => j.waitingForProvider);
    const looks = [nextLook(memory.jobs, noProvider), nextLook(memory.chapterJobs, noProvider)].filter((d) => d !== null);
    const delay = looks.length === 0 ? null : Math.min(...looks);
    if (!stopped && delay !== null) {
      timer = setTimeout(() => load().catch((error) => status.replaceChildren(message('error', errorText(error.code)))), delay);
    }
  }

  await load();
  view.append(
    el('p', {}, el('a', { href: '#/admin/adventures' }, t('calls.back'))),
    heading,
    message('info', t('memory.intro')),
    el('div', { class: 'actions' },
      rebuildButton(adventureId, () => ({
        worked: (text) => status.replaceChildren(message('success', text)),
        refused: (error) => status.replaceChildren(message('error', errorText(error.code))),
      }), load),
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => load().catch((error) => status.replaceChildren(message('error', errorText(error.code)))) },
        t('memory.refresh'))),
    status,
    body);
  view.cleanup = () => {
    stopped = true;
    clearTimeout(timer);
  };
  return view;
}
