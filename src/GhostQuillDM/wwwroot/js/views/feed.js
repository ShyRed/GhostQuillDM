import { api, ApiError } from '../api.js';
import { deadlineLine, formatDuration } from '../deadline.js';
import { announce, confirmButton, el, focusLost, holdStill, holdWriting, message } from '../dom.js';
import { draftKeys, draftOf, dropDrafts, dropIfGone, hasDraft, keepDraft, settleDrafts, tellNote, waitingDraft } from '../drafts.js';
import { errorText, formatTime, plural, t } from '../i18n.js';
import { keptText } from '../kept-text.js';
import { renderMarkdown } from '../markdown.js';
import { checkSoon } from '../notify.js';
import { titled } from '../page-title.js';
import { readingPosition } from '../reading-position.js';
import { storySoFar } from '../story-so-far.js';

/** A roll's modifier with its sign, a zero included (+0), and a real minus sign. */
const modifier = (n) => (n < 0 ? `−${-n}` : `+${n}`);

// The playing page (docs/spec.md §8, ADR-0032): it opens with the newest rounds, and "Show rounds …" adds a few more.
const ROUNDS_SHOWN = 3;
const ROUNDS_MORE = 5;
// The most rounds the server gives at a time.
const ROUNDS_PER_SLICE = 10;
// A long way back is loaded a few slices at a time.
const SLICES_AT_ONCE = 5;
// Long enough for screen readers to have passed over messages that came in above, before new ones are read out again.
const PAST_MESSAGES_MS = 1000;

const MAX_OOC_LENGTH = 2000;
const RETRY_MIN_MS = 1000;
const RETRY_MAX_MS = 30000;
// Persisted feed events carry an id; the browser keeps the last one for events without, so only these may be checked against it.
const PERSISTED = ['ooc', 'adventure_state', 'dm_turn', 'action_submitted', 'dm_turn_started', 'dm_turn_failed', 'dm_turn_regenerating',
  'dm_turn_final', 'dm_turn_retrying', 'mechanics_applied', 'turn_deadline', 'turn_deadline_passed', 'player_joined', 'player_left',
  'character_joined', 'character_status', 'character_died', 'codex_changed'];
// Changes to the players and the cast (#14): a line in the story each.
const CAST_CHANGES = new Set(['player_joined', 'player_left', 'character_joined', 'character_status', 'character_died']);
/** How long "Really send for round N?" stands before a press answers it: longer than the second click of a double click takes to come. */
const ASKED_MS = 600;
// Events after which the round's phase (who has acted, whether the DM is writing, the edit window) is fetched again.
const PHASE_CHANGES = new Set(['adventure_state', 'dm_turn', 'action_submitted', 'dm_turn_started', 'dm_turn_failed', 'dm_turn_regenerating',
  'dm_turn_final', 'dm_turn_retrying', 'mechanics_applied', 'turn_deadline', 'turn_deadline_passed', 'player_left', 'character_joined',
  'character_died']);
// Events after which the character sheets (HP, conditions, inventory, Down or dead, who still plays) are fetched again (#13, #14).
const SHEET_CHANGES = new Set(['mechanics_applied', 'adventure_state', 'player_left', 'character_joined', 'character_status', 'character_died']);
// The longest text the host may give a DM turn (PlayService.DmTurnMax), in code points.
const DM_TURN_MAX = 20000;
const PHASE_REFRESH_MS = 150;
// While the user's own action is being condensed, the round is fetched again this often (the feed says nothing about it: it is private).
const CONDENSE_POLL_MS = 1500;
const LIVE = ['dm_turn_snapshot', 'dm_turn_delta'];
// Events after which the notifications ask for the adventure list at once (#28): a DM turn starting, written or failing here.
const NOTIFY_CHANGES = new Set(['adventure_state', 'dm_turn', 'dm_turn_started', 'dm_turn_failed']);

/** What the note of an unsent text says, by its draft's state; `newer`, when it stands on something else by now. */
const unsentWords = (newer = () => 'unsentBack') => (state) => {
  const usual = { unsaved: 'unsent', restored: 'unsentBack', saving: 'sending', refused: 'notSent', discarded: 'discarded' };
  return usual[state] ?? newer(state);
};

/** A text as the server keeps it. */
const cleaned = (text) => text.replace(/[\u202A-\u202E\u2066-\u2069]/g, '').replace(/\r\n?/g, '\n').trim();

/** Puts `text` into a box, unless it is there: that would take the cursor to its end. */
function fill(area, text) {
  if (area.value !== text) area.value = text;
}

/**
 * The playing page (docs/spec.md §8): the newest rounds of the story with the story so far above them, the round's player phase with the action
 * box, and the OOC chat panel. It loads a slice of the feed (ADR-0032) and goes on live over the adventure's one stream from where that ends.
 */
export async function feedView(app, id) {
  const load = () => Promise.all([api('GET', `/api/adventures/${id}`), api('GET', `/api/adventures/${id}/story?last=${ROUNDS_SHOWN}`)]);
  const [adventure, slice] = await load().catch(dropIfGone(`${id}/`));
  settleDrafts({ id, state: adventure.state });
  const stateBadge = el('span', { class: 'badge badge-state' });
  const status = el('span', { class: 'conn', role: 'status' });
  const errors = el('div');
  /** The reader went to another page: what arrives now must not scroll that one, or be read out there. */
  let left = false;
  const story = storyPanel(adventure, (text) => { if (!left) announce(text); });
  // The round's view says whether the latest DM turn is still in its edit window; the story shows it there.
  const phase = phasePanel(adventure, (round) => {
    // Before the round is there, nothing is known about the window; "none" would mean that the turn is final.
    if (round) story.setEditWindow(round.editWindow ?? null);
    position.roundChanged();
  }, (round, characterId) => story.actionIn(round, characterId));
  const party = partyPanel(app, adventure);
  const chat = oocPanel(app, adventure);
  const position = readingPosition({ story, phase });
  let wished = 0;
  const soFar = storySoFar(id, {
    async showFrom(round) {
      const now = ++wished;
      const focused = document.activeElement;
      await story.showFrom(round, (turn) => {
        // Not for someone who has started to write meanwhile, or asked for another round.
        const writing = document.activeElement !== focused && ['TEXTAREA', 'INPUT'].includes(document.activeElement?.tagName);
        if (left || writing || now !== wished) return false;
        position.goTo(turn);
        return true;
      });
    },
    // The card stands above the story: what changes in it must not move the text.
    change: (change) => holdStill(story.node, change),
  });

  function setState(state) {
    stateBadge.textContent = t(`adventures.state.${state}`);
    settleDrafts({ id, state });
    chat.setState(state);
    phase.setState(state);
  }

  /** Draws what was loaded. The slice may know a newer state than the adventure, or an older one: then the stream brings the change. */
  function show(state, loaded) {
    story.show(loaded, state);
    chat.show(loaded.ooc);
    soFar.show(loaded);
    setState(loaded.events.filter((e) => e.type === 'adventure_state').at(-1)?.data.state ?? state);
  }

  function open() {
    position.open();
    chat.setLive(true);
  }

  const heading = el('h1', {}, adventure.title);
  const head = el('div', { class: 'page-head' },
    el('div', {},
      heading,
      el('div', { class: 'adventure-meta' },
        stateBadge,
        el('span', {}, t('adventures.hostedBy', { name: adventure.host.username })),
        status)),
    el('div', { class: 'actions' },
      el('a', { class: 'btn', href: `#/adventures/${id}/codex` }, t('codex.open')),
      el('a', { class: 'btn', href: `#/adventures/${id}` }, t('feed.details'))));

  show(adventure.state, slice);
  // The page opens at its newest round as soon as the app has put it on the screen.
  const opening = setTimeout(open, 0);

  const connection = feedConnection(app, id, slice.through, {
    status(state) {
      status.className = `conn conn-${state}`;
      status.textContent = t(`ooc.status.${state}`);
    },
    /** The server's database was restored: the page is drawn anew. */
    async reload() {
      const [fresh, newest] = await load();
      if (left) return newest.through;
      heading.textContent = fresh.title;
      titled(view, t('feed.open'), fresh.title);
      show(fresh.state, newest);
      open();
      phase.refreshSoon();
      party.refreshSoon();
      return newest.through;
    },
    event(type, data, eventId) {
      if (type === 'ooc') chat.append(data, eventId);
      else story.handle(type, data, eventId);
      if (type === 'adventure_state') setState(data.state);
      if (PHASE_CHANGES.has(type)) phase.refreshSoon();
      if (SHEET_CHANGES.has(type)) party.refreshSoon();
      if (NOTIFY_CHANGES.has(type)) checkSoon();
      // A chapter closes in the background once a turn is final, and the feed does not say so.
      if (type === 'dm_turn_started' || type === 'dm_turn') soFar.refreshSoon();
      position.event(type, data);
    },
    failed(text, gone) {
      errors.replaceChildren(message('error', text));
      chat.disable();
      if (gone) dropDrafts(`${id}/`);
    },
    info(text) {
      errors.replaceChildren(text ? message('info', text) : '');
    },
  });

  const layout = el('div', { class: 'feed-layout' }, el('div', { class: 'feed-main' }, soFar.node, story.node, phase.node, party.node), chat.node);
  const view = el('div', { class: 'stack feed-view' }, head, errors, layout, position.space, position.node);
  position.watch(layout);
  Promise.all([phase.ready, party.ready]).then(() => position.answered());
  // And then goes to its newest round, not where the user was: the story has gone on.
  view.opensAtTop = true;
  view.cleanup = () => {
    left = true;
    clearTimeout(opening);
    connection.stop();
    story.stop();
    soFar.stop();
    position.stop();
    phase.stop();
    party.stop();
  };
  return titled(view, t('feed.open'), adventure.title);
}

/**
 * The adventure's stream, from the event after `through` on. It keeps the id of the last persisted event it passed on: the browser sends it as
 * Last-Event-ID when it reconnects by itself, and a new connection after the browser gave up passes it as ?after=.
 */
function feedConnection(app, id, through, on) {
  let source = null;
  let lastId = through;
  let retryTimer = null;
  let retryDelay = RETRY_MIN_MS;
  let stopped = false;
  let waitingForSlot = false;

  const streamUrl = () => `/api/adventures/${id}/events${lastId ? `?after=${lastId}` : ''}`;

  function connect() {
    if (stopped) return;
    on.status('connecting');
    source = new EventSource(streamUrl());
    source.addEventListener('open', () => {
      on.status('live');
      retryDelay = RETRY_MIN_MS;
      if (waitingForSlot) {
        waitingForSlot = false;
        on.info(null);
      }
    });
    // The server no longer knows our position (its database was restored) and would replay the whole feed: load the newest rounds instead.
    source.addEventListener('reset', () => {
      source.close();
      reload();
    });
    for (const type of PERSISTED) {
      source.addEventListener(type, (event) => {
        const eventId = Number(event.lastEventId);
        if (eventId <= lastId) return;
        lastId = eventId;
        on.event(type, JSON.parse(event.data), eventId);
      });
    }
    for (const type of LIVE) {
      source.addEventListener(type, (event) => on.event(type, JSON.parse(event.data)));
    }
    source.addEventListener('error', () => {
      if (stopped) return;
      // CONNECTING: the browser reconnects by itself, sending Last-Event-ID.
      if (source.readyState === EventSource.CONNECTING) {
        on.status('reconnecting');
        return;
      }
      // CLOSED: the browser gave up after an HTTP error, which EventSource does not reveal. Ask the stream itself why.
      source.close();
      probe().then((result) => diagnose(result, connect));
    });
  }

  /** Loads the newest rounds and goes on from there; what is shown stays until they are here. */
  async function reload() {
    on.status('connecting');
    try {
      lastId = await on.reload();
      connect();
    } catch (error) {
      diagnose(error, reload);
    }
  }

  /** The status the stream answers with right now (0 when the server cannot be reached); the stream is not kept open. */
  async function probe() {
    const abort = new AbortController();
    try {
      const response = await fetch(streamUrl(), { headers: { Accept: 'text/event-stream' }, credentials: 'same-origin', signal: abort.signal });
      const code = response.ok ? null : (await response.json().catch(() => null))?.error;
      return new ApiError(response.status, code ?? 'server_error');
    } catch {
      return new ApiError(0, 'network');
    } finally {
      abort.abort();
    }
  }

  /** What to do about an answer other than the stream; `again` tries what failed once more. */
  async function diagnose(result, again) {
    if (stopped) return;
    if (result.status === 404) {
      fail('gone', t('ooc.gone'));
    } else if (result.status === 401) {
      stop();
      await app.refresh();
    } else if (result.status === 400) {
      // Retrying would only get the same answer.
      fail('failed', errorText(result.code));
    } else if (result.status === 429) {
      // Too many open streams (other tabs): say so, and keep trying in case one closes.
      waitingForSlot = true;
      on.info(errorText(result.code));
      retryLater(again);
    } else {
      // Reachable again, or a proxy error during a restart: try again later.
      retryLater(again);
    }
  }

  function fail(state, text) {
    stop();
    on.status(state);
    on.failed(text, state === 'gone');
  }

  function retryLater(again) {
    if (stopped) return;
    on.status('reconnecting');
    retryTimer = setTimeout(again, retryDelay);
    retryDelay = Math.min(retryDelay * 2, RETRY_MAX_MS);
  }

  function stop() {
    stopped = true;
    clearTimeout(retryTimer);
    source?.close();
  }

  connect();
  return { stop };
}

/**
 * The story: each round's actions (revealed when its DM turn starts) and DM turn in the sanitized Markdown subset, the one being
 * written growing live, and the adventure's state changes. A round's DM turn shows its newest finished attempt; the finished text
 * replaces whatever was streamed for it, and a failed attempt's text disappears. When the DM retries a failed attempt by itself (#11),
 * its text disappears and the retry streams in its place; a turn that still fails leaves the DM "lost in thought". The latest DM turn
 * says whether it is still in its edit window or final; while it is open, the host can regenerate it (the new version streams in place of
 * the shown one, which comes back if regenerating fails, and the host may retry) or edit its text (#10).
 *
 * `tell(text)` has screen readers told what nobody may miss and nothing else on the page says: a start or a regeneration that failed, the
 * adventure's end, a death, and a turn deadline that passed with nobody acting. The other lines of the story are only shown, and nothing of what
 * was loaded is told.
 *
 * It shows a slice of the story (`show()`) and what the stream brings after it (`handle()`). Earlier rounds come in above on request, each slice as
 * a story of its own: they are over, so of the stream only late events reach them (a turn's mechanics can be applied long after it).
 */
export function storyPanel(adventure, tell = () => {}) {
  const isHost = adventure.role === 'host';
  // The host's unsaved edits (#101), one per turn: `{adventure}/turn/{round}`.
  const edits = `${adventure.id}/turn/`;
  let state = adventure.state;
  /** The latest DM turn while it is in its edit window ({ round, attempt, kind }), as the round's view last said; null once final. */
  let editWindow = null;
  /** Whether the round's view has said yet: until then the latest turn shows neither "open" nor "final". */
  let windowKnown = false;
  /**
   * roundId → { round, attempt, settled, text, kind, good, regenerating, retrying, editing, actions, body, label, controls, badge, note }.
   * `settled`: the text shown is a finished attempt's; `good`: the round's DM turn (its newest finished attempt), shown again if a
   * regeneration fails; `retrying`: the DM is starting over by itself and its retry has not streamed yet; `retryable`: a regeneration
   * failed and the host may retry it (`retryButton` while that is possible now).
   */
  const turns = new Map();
  /** The first round of the slice shown, or null without one. */
  let firstRound = null;
  /** The slices with earlier rounds, the earliest first: { firstRound, lastRound, story }. */
  let earlier = [];
  /** Events the stream brought for rounds that are not shown: { type, data, id }. */
  let unshown = [];
  /** Counts what was drawn anew (or that the page was left), so that an answer asked for before does not come into the new story. */
  let drawn = 0;
  /** Drawing a slice: nothing in it is news. */
  let drawing = false;
  /** Rounds are loaded one request of the reader after the other. */
  let loads = Promise.resolve();
  let loadingMore = false;

  const placeholder = el('p', { class: 'muted story-placeholder' });
  const preparing = el('p', { class: 'story-preparing', role: 'status' }, t('story.preparing'));
  const list = el('div', { class: 'story-list' });
  const more = el('button', { type: 'button', class: 'btn btn-small', onclick: () => showMore() });
  const moreErrors = el('div');
  const moreBox = el('div', { class: 'story-more', hidden: true }, more, moreErrors);
  const earlierRounds = el('div', { class: 'story-earlier', hidden: true });
  /** The host's unsaved edits of turns that are not shown. */
  const keptAbove = el('div', { class: 'story-kept' });
  const node = el('section', { class: 'card story', 'aria-labelledby': 'story-title' },
    el('h2', { id: 'story-title' }, t('feed.storyTitle')),
    moreBox, keptAbove, earlierRounds, list, preparing, placeholder);

  const say = (text) => { if (!drawing) tell(text); };

  function hasTurn() {
    return [...turns.values()].some((turn) => turn.text !== '');
  }

  function refresh() {
    const playing = state === 'active' || state === 'paused';
    preparing.hidden = !(playing && !hasTurn());
    placeholder.hidden = list.childElementCount > 0 || playing;
    placeholder.textContent = t('feed.storyPending');
  }

  function turnFor(data) {
    let turn = turns.get(data.roundId);
    if (!turn) {
      const actions = el('div', { class: 'turn-actions' });
      const body = el('div', { class: 'turn-body' });
      const label = el('p', { class: 'turn-kind muted' });
      const controls = el('div', { class: 'turn-controls' });
      const badge = el('span', { class: 'badge turn-window', hidden: true });
      const note = el('div', { class: 'turn-note' });
      const kept = el('div', { class: 'turn-kept' });
      const checks = el('ul', { class: 'turn-checks', 'aria-label': t('story.checks.title') });
      const effects = el('ul', { class: 'turn-effects', 'aria-label': t('story.mechanics.title') });
      const mechanics = el('div', { class: 'turn-mechanics' });
      const title = data.round === 0 ? t('story.opening') : t('story.round', { number: data.round });
      const heading = el('h3', { class: 'turn-title', tabindex: -1 }, title);
      const article = el('article', { class: 'turn', 'aria-label': title },
        el('div', { class: 'turn-head' }, heading, badge), actions, checks, body, label, effects, mechanics, controls, note, kept);
      list.append(article);
      turn = { round: data.round, article, heading, attempt: 0, settled: false, text: '', kind: 'generated', good: null, regenerating: null, retrying: false, waits: false,
        retryable: false, retryButton: null, editing: false, editor: null, actions, checks, body, label, effects, mechanics, controls, badge, note, kept, keptText: null, frame: 0 };
      turns.set(data.roundId, turn);
    }
    return turn;
  }

  /**
   * The newest round in the story, whether or not its DM turn is written: `state` is 'here' (written), 'writing', or 'started' (its actions
   * are there, but its DM turn failed, or the adventure was finished before it was written).
   */
  function newest() {
    let latest = null;
    for (const turn of turns.values()) {
      if (!latest || turn.round > latest.round) latest = turn;
    }
    if (!latest) return null;
    const failed = state === 'finished' || (latest.text === '' && !latest.retrying && (latest.failed ?? 0) > 0);
    return { round: latest.round, article: latest.article, heading: latest.heading, state: latest.good ? 'here' : failed ? 'started' : 'writing' };
  }

  /** The latest DM turn shown: the round's with the highest number that has a finished attempt. */
  function latestTurn() {
    let latest = null;
    for (const turn of turns.values()) {
      if (turn.good && (!latest || turn.round > latest.round)) latest = turn;
    }
    return latest;
  }

  /** The edit window's state on the latest turn (open or final), and the host's controls while it is open. */
  function renderWindow() {
    const latest = latestTurn();
    for (const turn of turns.values()) {
      const isLatest = turn === latest;
      const open = isLatest && editWindow?.round === turn.round && state !== 'finished';
      turn.badge.hidden = !isLatest || (!windowKnown && state !== 'finished');
      turn.badge.className = open ? 'badge badge-pending turn-window' : 'badge turn-window';
      turn.badge.textContent = t(open ? 'story.window.open' : 'story.window.final');
      turn.badge.title = t(open ? 'story.window.openHint' : 'story.window.finalHint');
      const known = windowKnown || !isLatest || adventure.past || state === 'finished';
      if (isHost && !open && known) renderKept(turn);
      if (open && turn.editing) {
        turn.editor.rewritten();
        turn.editor.follow();
      }
      renderRetry(turn, open);
      renderControls(turn, open);
      renderMechanics(turn, open);
    }
  }

  /** The turn as the host edits it: its attempt, and its text with its tag lines (#13), which only the host ever sees. */
  function versionOf(turn) {
    const tags = editWindow?.round === turn.round ? editWindow.mechanics : null;
    return { attempt: turn.good?.attempt ?? turn.attempt, text: [turn.good?.text ?? turn.text, tags].filter(Boolean).join('\n\n') };
  }

  /**
   * Whether an unsaved edit is the turn by now: it was saved, but the page was reloaded before it heard so. The server writes white space and tag
   * lines in its own way, and nobody can read a final turn's tag lines any more.
   */
  function wasSaved(turn, { base, values }) {
    if (!turn.good || !(base?.attempt < turn.good.attempt)) return false;
    const bare = (text, tags) => (tags ? text : text.replace(/\[\[[^\]]*\]\]/g, '')).replace(/\s+/g, '');
    const now = versionOf(turn).text;
    return bare(values.text, false) === bare(now, false) && (editWindow?.round !== turn.round || bare(values.text, true) === bare(now, true));
  }

  /** The unsaved edit of a turn, or null. */
  function editOf(turn) {
    const key = edits + turn.round;
    if (isHost && hasDraft(key) && wasSaved(turn, draftOf(key))) dropDrafts(key);
    return isHost ? draftOf(key) : null;
  }

  function keptEdit(round, text, done) {
    const label = round === 0 ? t('story.keptOpening') : t('story.keptEdit', { round });
    return keptText(`${label}: ${t('story.editClosed')}`, label, text, () => {
      dropDrafts(edits + round);
      done();
    });
  }

  /** The turn is final: what the host typed and had not saved stays below it, to be read and copied, also when they were editing just now. */
  function renderKept(turn) {
    const typed = turn.editing ? turn.editor.unsaved() : null;
    const focused = turn.editing && turn.editor.focused();
    const top = turn.editing ? turn.editor.top() : 0;
    const open = turn.editing || turn.waits;
    turn.waits = false;
    if (turn.editing) {
      turn.editing = false;
      showSettled(turn);
    }
    const text = editOf(turn)?.values.text ?? (typed && !wasSaved(turn, typed) ? typed.values.text : null);
    if (text === null) {
      if (focused) turn.heading.focus({ preventScroll: true });
      return;
    }
    if (text === turn.keptText) return;
    turn.keptText = text;
    const kept = keptEdit(turn.round, text, () => {
      turn.keptText = null;
      turn.kept.replaceChildren();
      turn.heading.focus({ preventScroll: true });
    });
    turn.kept.replaceChildren(kept.node);
    // It changes in place, wherever the host is on the page.
    if (open) say(kept.says);
    // The turn's whole text stands above it now.
    if (focused) kept.focus(top);
  }

  /**
   * The host's view of the open turn's mechanics (#13): the tag lines that apply to the character sheets once it is final (players never
   * see them), or that the DM's tags could not be read, so the host can add them by editing the turn.
   */
  function renderMechanics(turn, open) {
    const lines = open && isHost && !turn.editing ? editWindow?.mechanics : null;
    const unreadable = open && isHost && !turn.editing && editWindow?.mechanicsError;
    const unresolved = open && isHost && !turn.editing ? editWindow?.unresolved : null;
    if (!lines && !unreadable && !unresolved) {
      turn.mechanics.replaceChildren();
      return;
    }
    const count = (text) => text.trim().split('\n').length;
    // replaceChildren would show a null as text: only the parts there are.
    turn.mechanics.replaceChildren(...[
      unreadable ? message('error', t('story.hostMechanics.unreadable')) : null,
      unresolved ? el('div', { class: 'host-unresolved', role: 'alert' },
        message('error', plural('story.hostMechanics.unresolved', count(unresolved))), el('pre', { class: 'host-mechanics-lines' }, unresolved)) : null,
      lines ? el('details', { class: 'host-mechanics' },
        el('summary', {}, t('story.hostMechanics.title')),
        el('pre', { class: 'host-mechanics-lines' }, lines),
        el('small', { class: 'hint' }, plural('story.hostMechanics.hint', count(lines)))) : null,
    ].filter(Boolean));
  }

  /**
   * The host's Retry after a failed regeneration: shown while the turn can be regenerated (the adventure active, the window open or not yet
   * known, nothing being rewritten), so it comes back after a pause and goes once the turn is final.
   */
  function renderRetry(turn, open) {
    const canRetry = isHost && turn.retryable && turn.regenerating === null && state === 'active' && (open || !windowKnown);
    if (canRetry && !turn.retryButton) {
      turn.retryButton = el('button', { type: 'button', class: 'btn btn-small btn-primary' }, t('story.retry'));
      turn.retryButton.addEventListener('click', () => regenerateTurn(turn));
      turn.note.append(turn.retryButton);
    } else if (!canRetry && turn.retryButton) {
      turn.retryButton.remove();
      turn.retryButton = null;
    }
  }

  function renderControls(turn, open) {
    const canRegenerate = state === 'active';
    const canEdit = state === 'active' || state === 'paused';
    if (!(isHost && open && turn.regenerating === null && !turn.editing && (canRegenerate || canEdit))) {
      turn.controls.replaceChildren();
      return;
    }
    const regenerate = canRegenerate
      ? confirmButton(t('story.regenerate'), t('story.regenerateConfirm'), () => regenerateTurn(turn), 'btn btn-small')
      : null;
    const edit = canEdit ? el('button', { type: 'button', class: 'btn btn-small' }, t('story.edit')) : null;
    edit?.addEventListener('click', () => startEditing(turn));
    const waiting = edit && editOf(turn)
      ? waitingDraft(edits + turn.round, () => startEditing(turn), { text: t('story.editWaiting'), discarded: () => {
        renderWindow();
        turn.editButton?.focus({ preventScroll: true });
      } }).node
      : '';
    turn.editButton = edit;
    turn.waits = waiting !== '';
    turn.controls.replaceChildren(waiting, el('small', { class: 'hint' }, t('story.hostHint')), el('div', { class: 'actions' }, regenerate, edit));
  }

  async function regenerateTurn(turn) {
    turn.note.replaceChildren();
    turn.retryButton = null;
    turn.retryable = false;
    try {
      // The dm_turn_regenerating event and the new version's live text follow through the stream, as for everyone.
      await api('POST', `/api/adventures/${adventure.id}/turn/regenerate`, { round: turn.round });
    } catch (error) {
      turn.note.replaceChildren(message('error', errorText(error.code)));
    }
  }

  /**
   * The host edits the latest turn's text in place: its Markdown source, counted in code points like the server does. The edit names
   * the version it started from, and the server refuses to save over another one (dm_turn_changed). If a newer one arrives meanwhile (a
   * regeneration, an edit in another tab), the editor says so and shows it below the host's text, and the next save replaces it.
   */
  function startEditing(turn) {
    turn.editing = true;
    turn.note.replaceChildren();
    const key = edits + turn.round;
    const text = el('textarea', { rows: 10, id: `turn-edit-${turn.round}`, name: 'turn' });
    const counter = el('small', { class: 'hint phase-counter', 'aria-live': 'polite' });
    const count = () => {
      const length = [...text.value].length;
      counter.textContent = t('phase.counter', { count: length, max: DM_TURN_MAX });
      counter.classList.toggle('over', length > DM_TURN_MAX);
    };
    const save = el('button', { type: 'submit', class: 'btn btn-primary btn-small' }, t('story.editSave'));
    const back = el('button', { type: 'button', class: 'btn btn-small' }, t('common.back'));
    const errors = el('div');
    const form = el('form', { class: 'action-form turn-edit', novalidate: true },
      el('label', { class: 'field-label', for: text.id }, t('story.editLabel')),
      text);
    /** The version the editor stands on, and the attempt its own save made, which the stream brings as a new version like any other. */
    let base = null;
    let ownAttempt = null;
    /** The last save was refused because the DM is rewriting the turn. */
    let rewriting = false;
    const draft = keepDraft(form, key, {
      saved: versionOf(turn),
      read: (version) => {
        base = version;
        return text.value === version.text ? version : { attempt: version.attempt, text: text.value };
      },
      write: (version) => {
        fill(text, version.text);
        count();
      },
      // The stream may not have brought the page's own save yet.
      latest: async () => (ownAttempt !== null && turn.good?.attempt <= ownAttempt ? base : versionOf(turn)),
      beside: (version) => el('section', { 'aria-label': t('story.newVersion') }, el('h4', {}, t('story.newVersion')), renderMarkdown(version.text)),
      words: (next) => (next.startsWith('newer') ? next.replace('newer', 'turnNewer') : next),
    });
    form.append(
      el('div', { class: 'action-form-foot' }, counter, el('div', { class: 'actions' }, back, save)),
      draft.note,
      el('small', { class: 'hint' }, t('story.editHint')),
      errors);
    function close() {
      const focused = form.contains(document.activeElement);
      turn.editing = false;
      showSettled(turn);
      renderWindow();
      if (focused) turn.editButton?.focus({ preventScroll: true });
    }
    back.addEventListener('click', () => {
      draft.close();
      close();
    });
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      save.disabled = true;
      errors.replaceChildren();
      try {
        const saved = await draft.save(async ({ attempt, text: typed }) => {
          const answer = await api('PUT', `/api/adventures/${adventure.id}/turn`, { round: turn.round, attempt, text: typed });
          ownAttempt = answer?.editWindow?.attempt ?? null;
          return { attempt: ownAttempt ?? attempt, text: typed };
        });
        // The edited version arrives through the stream as a dm_turn event, for everyone alike.
        if (saved && turn.editing && !hasDraft(key)) close();
      } catch (error) {
        errors.replaceChildren(message('error', errorText(error.code)));
        rewriting = error.code === 'dm_turn_regenerating';
      }
      const lost = save.disabled && focusLost();
      save.disabled = false;
      if (lost && turn.editing) save.focus({ preventScroll: true });
      // What the stream brought during the save; it may be this very text.
      if (turn.editing) turn.editor.follow();
    });
    turn.editor = {
      /** Another version became the turn: told once the window describes that one too, with its tag lines. */
      follow() {
        if (!turn.good || turn.good.attempt <= ownAttempt || editWindow?.attempt !== turn.good.attempt) return;
        const typed = turn.editor.unsaved();
        if (!save.disabled && typed && wasSaved(turn, typed)) {
          // It is what the host has typed: it was saved, and only the answer was lost.
          dropDrafts(key);
          close();
        } else {
          draft.follow(versionOf(turn));
        }
      },
      /** The refusal of a save goes once the DM has ended rewriting the turn. */
      rewritten() {
        if (!rewriting || turn.regenerating !== null) return;
        rewriting = false;
        errors.replaceChildren();
      },
      /** Whether the keyboard is in the editor; while it saves, its button is off and has lost the focus. */
      focused: () => form.contains(document.activeElement) || (save.disabled && focusLost()),
      /** Where the box is on the screen. */
      top: () => text.getBoundingClientRect().top,
      /** What the host typed and has not saved, as a draft, or null. */
      unsaved: () => (text.value === base.text ? null : { base, values: { text: text.value } }),
    };
    text.addEventListener('input', count);
    count();
    turn.body.replaceChildren(form);
    turn.label.textContent = '';
    turn.controls.replaceChildren();
    turn.mechanics.replaceChildren();
    text.focus();
  }

  /** Shows the round's DM turn (its newest finished attempt) as it is, with how it came about. */
  function showSettled(turn) {
    if (!turn.good) return;
    cancelAnimationFrame(turn.frame);
    turn.attempt = turn.good.attempt;
    turn.settled = true;
    turn.text = turn.good.text;
    turn.kind = turn.good.kind;
    turn.body.classList.remove('streaming');
    if (turn.editing) return;
    turn.editor = null;
    turn.body.replaceChildren(renderMarkdown(turn.text));
    const kind = turn.kind === 'edited' || turn.kind === 'regenerated' ? t(`story.kind.${turn.kind}`) : '';
    turn.label.textContent = [kind, turn.good.autoRetry ? t('story.kind.retried') : ''].filter(Boolean).join(' ');
  }

  /**
   * The round's actions, as revealed when its DM turn started; characters without one are holding back. A long action shows in full;
   * its shorter version for the DM opens on demand.
   */
  function showActions(turn, round, actions) {
    turn.told = actions;
    turn.actions.replaceChildren(...actions.map((action) => el('section', { class: action.holdingBack ? 'action holding-back' : 'action' },
      el('h4', { class: 'action-name' }, action.characterName),
      action.holdingBack ? el('p', { class: 'muted' }, t('phase.holdingBack')) : renderMarkdown(action.text),
      action.condensed ? condensedDisclosure(round, action) : null)));
  }

  /** The round's check requests with the server's rolls (#13), revealed to everyone with the actions when the DM turn starts. */
  function showChecks(turn, checks) {
    turn.checks.replaceChildren(...checks.map((check) => el('li', { class: check.roll ? `turn-check ${check.roll.success ? 'success' : 'failure'}` : 'turn-check' },
      check.roll
        ? t(check.roll.success ? 'story.checks.success' : 'story.checks.failure', { name: check.characterName, attribute: check.attribute,
          difficulty: check.difficulty, die: check.roll.die, modifier: modifier(check.roll.modifier), total: check.roll.total })
        : t(check.unable ? `story.checks.${check.unable}` : 'story.checks.unrolled',
          { name: check.characterName, attribute: check.attribute, difficulty: check.difficulty }))));
  }

  /** What a final turn's mechanics changed on the character sheets (#13), once it is final. */
  function showEffects(turn, changes) {
    turn.effects.replaceChildren(...changes.map((change) => el('li', { class: 'turn-effect' }, effectText(change))));
  }

  function effectText(change) {
    const name = change.characterName;
    switch (change.kind) {
      case 'hp': {
        const text = t(change.amount < 0 ? 'story.mechanics.hpLost' : 'story.mechanics.hpGained',
          { name, amount: Math.abs(change.amount), hp: change.hp, max: change.maxHp });
        if (change.dead) return `${text} ${t('story.mechanics.dead', { name })}`;
        return change.down ? `${text} ${t('story.mechanics.down', { name })}` : text;
      }
      case 'condition+': return t('story.mechanics.conditionAdded', { name, text: change.text });
      case 'condition-': return t('story.mechanics.conditionRemoved', { name, text: change.text });
      case 'item+': return t('story.mechanics.itemGained', { name, text: change.text });
      case 'item-': return t('story.mechanics.itemLost', { name, text: change.text });
      default: return t('story.mechanics.check', { name, attribute: change.attribute, difficulty: change.difficulty });
    }
  }

  /** The action's shorter version for the DM, fetched when opened (it may still have been settling when the turn began). */
  function condensedDisclosure(round, action) {
    const body = el('div', { class: 'action-condensed-body' }, el('p', { class: 'muted' }, t('story.condensed.loading')));
    const details = el('details', { class: 'action-condensed' }, el('summary', {}, t('story.condensed.open')), body);
    let loaded = false;
    details.addEventListener('toggle', async () => {
      if (!details.open || loaded) return;
      try {
        const result = await api('GET', `/api/adventures/${adventure.id}/rounds/${round}/condensed`);
        const found = result.actions.find((a) => (action.characterId != null ? a.characterId === action.characterId : a.characterName === action.characterName));
        // A shorter version still being made may settle later: fetch again next time.
        loaded = found?.state !== 'pending';
        body.replaceChildren(...condensedView(found));
      } catch (error) {
        body.replaceChildren(message('error', errorText(error.code)));
      }
    });
    return details;
  }

  /**
   * The shorter version and what the DM read of the action when it wrote the round's DM turn (`read`, recorded with the attempt). Turns
   * written before that was recorded have none, and the text says what the DM read as a rule.
   */
  function condensedView(found) {
    const read = found?.read ? el('p', { class: 'muted' }, t(`story.condensed.read.${found.read}`)) : null;
    switch (found?.state) {
      case 'done':
      case 'author':
        if (!read) {
          return [el('p', { class: 'muted' }, t(found.state === 'author' ? 'story.condensed.author' : 'story.condensed.done')), renderMarkdown(found.text)];
        }
        return [el('p', { class: 'muted' }, t(found.state === 'author' ? 'story.condensed.byAuthor' : 'story.condensed.made')), read,
          renderMarkdown(found.text)];
      case 'pending':
        return [el('p', { class: 'muted' }, t('story.condensed.pending'))];
      default: {
        const reason = errorText(found?.error ?? 'server_error');
        return read
          ? [el('p', { class: 'muted' }, t('story.condensed.failedShort', { reason })), read]
          : [el('p', { class: 'muted' }, t('story.condensed.failed', { reason }))];
      }
    }
  }

  /** Drops the streamed text of attempt `attempt`, which will never finish: the round shows no DM turn for now. */
  function discard(turn, attempt) {
    cancelAnimationFrame(turn.frame);
    turn.attempt = attempt;
    turn.failed = Math.max(turn.failed ?? 0, attempt);
    turn.settled = false;
    turn.text = '';
    turn.body.classList.remove('streaming');
    turn.body.replaceChildren();
  }

  /**
   * A failed attempt (after the DM's own retry, or one not worth retrying): its streamed text disappears and the DM is "lost in thought".
   * The host learns why and retries in the round's panel below. Players learn that the host can ask again only after the automatic retry
   * failed too (a passing fault); a failure that would repeat until the host changes something just says the DM is lost in thought. An
   * automatic retry dropped because the adventure finished ends quietly: the story's state line says it is finished.
   */
  function showFailure(turn, data) {
    discard(turn, data.attempt);
    turn.retrying = false;
    if (data.error === 'adventure_finished') {
      turn.note.replaceChildren();
      return;
    }
    const hint = isHost ? t('story.lostInThoughtHost', { reason: errorText(data.error) }) : data.autoRetry === true ? t('story.lostInThoughtPlayer') : '';
    turn.note.replaceChildren(el('p', { class: 'story-event story-event-error' },
      el('span', {}, t('story.lostInThought')),
      hint ? el('span', { class: 'muted' }, ` ${hint}`) : null,
      el('time', { datetime: data.at }, ` · ${formatTime(data.at)}`)));
  }

  /**
   * The DM retries a failed attempt by itself (#11): the failed attempt's text disappears (a regeneration falls back to the version shown
   * before it), and a note says the DM starts over until the retry streams in its place.
   */
  function showRetrying(turn, data) {
    if (data.regeneration) {
      turn.failed = Math.max(turn.failed ?? 0, data.failedAttempt);
      turn.regenerating = data.attempt;
      if (turn.good) showSettled(turn);
    } else {
      discard(turn, data.failedAttempt);
    }
    turn.retrying = true;
    turn.note.replaceChildren(el('p', { class: 'story-preparing', role: 'status' }, t('story.retrying')));
  }

  /** A finished attempt becomes the round's DM turn and is shown at once (an open editor is told it changed). */
  function showFinished(turn, data) {
    turn.good = { attempt: data.attempt, text: data.text, kind: data.kind ?? 'generated', autoRetry: data.autoRetry === true };
    turn.regenerating = null;
    turn.retrying = false;
    turn.retryable = false;
    turn.retryButton = null;
    showSettled(turn);
  }

  /** Streamed text of an attempt being written, drawn at most once per frame however fast pieces arrive. */
  function showStreaming(turn, data, text) {
    if (turn.retrying) {
      // The retry is writing: the note about starting over gives way (to the rewriting note, for a regeneration).
      turn.retrying = false;
      if (turn.regenerating !== null) turn.note.replaceChildren(el('p', { class: 'story-preparing', role: 'status' }, t('story.regenerating')));
      else turn.note.replaceChildren();
    }
    turn.attempt = data.attempt;
    turn.settled = false;
    turn.text = text;
    turn.label.textContent = '';
    turn.body.classList.add('streaming');
    cancelAnimationFrame(turn.frame);
    turn.frame = requestAnimationFrame(() => turn.body.replaceChildren(renderMarkdown(turn.text)));
  }

  /**
   * A regeneration failed: the round's DM turn shown before comes back, and the host is told why and may retry it (while the adventure
   * is active, as regenerating needs). One dropped because the adventure finished just ends quietly: the story's state line says it is
   * finished.
   */
  function showRegenerationFailure(turn, data) {
    turn.failed = Math.max(turn.failed ?? 0, data.attempt);
    turn.regenerating = null;
    turn.retrying = false;
    showSettled(turn);
    if (data.error === 'adventure_finished') {
      turn.note.replaceChildren();
      return;
    }
    const text = isHost ? t('story.regenerateFailedHost', { reason: errorText(data.error) }) : t('story.regenerateFailedPlayer');
    say(text);
    turn.note.replaceChildren(el('p', { class: 'story-event story-event-error' },
      el('span', {}, text),
      el('time', { datetime: data.at }, ` · ${formatTime(data.at)}`)));
    // The note was replaced: renderWindow adds the host's Retry to it while the turn can be regenerated.
    turn.retryButton = null;
    turn.retryable = true;
  }

  /**
   * Streamed text of an attempt that will never finish (a failed or dropped turn) disappears; revealed actions stay, and a dropped
   * regeneration gives way to the version it would have replaced.
   */
  function dropUnfinished() {
    for (const [roundId, turn] of turns) {
      if (turn.retrying) {
        // An automatic retry that will never write: its "starting over" note goes with it.
        turn.retrying = false;
        turn.note.replaceChildren();
      }
      if (turn.regenerating !== null) {
        // A regeneration that never streamed (or was replayed) leaves the turn settled; its note must not stay.
        turn.regenerating = null;
        turn.note.replaceChildren();
      }
      if (turn.settled) continue;
      if (turn.good) {
        showSettled(turn);
        turn.note.replaceChildren();
        continue;
      }
      cancelAnimationFrame(turn.frame);
      if (turn.actions.childElementCount > 0) {
        turn.text = '';
        turn.body.classList.remove('streaming');
        turn.body.replaceChildren();
        continue;
      }
      turn.article.remove();
      turns.delete(roundId);
    }
  }

  function stateLine(data) {
    const key = data.failure ? 'story.startFailed' : `story.state.${data.state}`;
    const reason = data.failure ? errorText(data.failure.error) : '';
    const text = t(key, { reason });
    const hint = data.failure ? t(isHost ? 'story.startFailedHost' : 'story.startFailedPlayer') : null;
    if (data.failure) say(`${text} ${hint}`);
    else if (data.state === 'finished') say(text);
    list.append(el('p', { class: data.failure ? 'story-event story-event-error' : 'story-event' },
      el('span', {}, text), hint ? el('span', { class: 'muted' }, ` ${hint}`) : null,
      el('time', { datetime: data.at }, ` · ${formatTime(data.at)}`)));
  }

  /**
   * A line in the story: the host set or cleared the turn deadline (#12), or it passed and started a round's DM turn; a player joined, left or
   * was kicked, a character joined, became an NPC or was written out, or died (#14).
   */
  function storyEvent(text, at) {
    list.append(el('p', { class: 'story-event' }, el('span', {}, text), el('time', { datetime: at }, ` · ${formatTime(at)}`)));
  }

  /** The story's line for the host's edit of the Codex (#22): it names only what is public, so a secret's edit is a line without content. */
  function codexText(data) {
    switch (data.entry) {
      case 'card': return t('story.codexCard', { name: data.name });
      case 'chapter': return plural('story.codexChapter', data.lastRound - data.firstRound + 1, { first: data.firstRound, last: data.lastRound });
      case 'synopsis': return t('story.codexSynopsis');
      default: return t('story.codexChanged');
    }
  }

  /** The story's line for a change to the players or the cast (#14). */
  function castText(type, data) {
    switch (type) {
      case 'player_joined': return t('story.playerJoined', { name: data.username });
      case 'player_left': {
        const who = t(data.deleted ? 'story.playerDeleted' : data.kicked ? 'story.playerKicked' : 'story.playerLeft', { name: data.username });
        if (!data.characterName) return who;
        return `${who} ${t(data.status === 'npc' ? 'story.characterNpc' : 'story.characterWrittenOut', { name: data.characterName })}`;
      }
      case 'character_joined': return data.replaces
        ? t('story.characterReplaces', { name: data.name, player: data.player, dead: data.replaces })
        : t('story.characterJoined', { name: data.name, player: data.player });
      case 'character_status': return t(data.status === 'npc' ? 'story.characterNpc' : 'story.characterWrittenOut', { name: data.name });
      default: return t('story.characterDied', { name: data.name });
    }
  }

  /** Draws an event into the story; true when it changed a round or the adventure's state, not only added a line. */
  function draw(type, data) {
    if (CAST_CHANGES.has(type)) {
      const text = castText(type, data);
      storyEvent(text, data.at);
      if (type === 'character_died') say(text);
      return false;
    }
    if (type === 'codex_changed') {
      storyEvent(codexText(data), data.at);
      return false;
    }
    if (type === 'turn_deadline') {
      storyEvent(data.seconds == null ? t('story.deadlineCleared') : t('story.deadlineSet', { duration: formatDuration(data.seconds) }), data.at);
      return false;
    }
    if (type === 'turn_deadline_passed') {
      const text = t(isHost ? 'story.deadlineWaitingHost' : 'story.deadlineWaiting', { number: data.round });
      storyEvent(text, data.at);
      say(text);
      return false;
    }
    if (type === 'adventure_state') {
      state = data.state;
      if (state === 'setup' || state === 'finished') dropUnfinished();
      stateLine(data);
    } else if (type === 'dm_turn') {
      const turn = turnFor(data);
      if (!(turn.good && turn.good.attempt >= data.attempt)) showFinished(turn, data);
      turn.note.replaceChildren();
    } else if (type === 'dm_turn_started') {
      if (data.deadline) storyEvent(t('story.deadlinePassed', { number: data.round }), data.at);
      const turn = turnFor(data);
      showActions(turn, data.round, data.actions);
      showChecks(turn, data.checks ?? []);
      turn.note.replaceChildren();
    } else if (type === 'mechanics_applied') {
      showEffects(turnFor(data), data.changes);
    } else if (type === 'dm_turn_regenerating') {
      const turn = turnFor(data);
      turn.regenerating = data.attempt;
      turn.retryable = false;
      turn.retryButton = null;
      turn.note.replaceChildren(el('p', { class: 'story-preparing', role: 'status' }, t('story.regenerating')));
    } else if (type === 'dm_turn_retrying') {
      const turn = turnFor(data);
      if (!(turn.good && turn.good.attempt >= data.attempt)) showRetrying(turn, data);
    } else if (type === 'dm_turn_failed') {
      const turn = turnFor(data);
      if (data.regeneration) showRegenerationFailure(turn, data);
      else if (!turn.settled && turn.attempt <= data.attempt) showFailure(turn, data);
    } else if (type === 'dm_turn_final') {
      if (editWindow?.round === data.round) editWindow = null;
      const turn = turns.get(data.roundId);
      if (turn?.retryable) {
        // The host can no longer try again: the version shown is the turn, as for everyone who opens the page from now on.
        turn.retryable = false;
        turn.retryButton = null;
        turn.note.replaceChildren();
      }
    } else if (type === 'action_submitted') {
      // Who has acted shows in the round's phase panel; the story only gets the actions once the DM turn starts.
      return false;
    } else {
      const turn = turnFor(data);
      // Live text of an attempt already shown in finished form or failed, or older than the one shown, is stale.
      if (turn.attempt > data.attempt || (turn.good && turn.good.attempt >= data.attempt) || (turn.failed ?? 0) >= data.attempt) return false;
      if (turn.editing) return false;
      const text = type === 'dm_turn_delta' && turn.attempt === data.attempt && !turn.settled ? turn.text + data.text : data.text;
      showStreaming(turn, data, text);
    }
    return true;
  }

  /** Shows an event the stream brought. One of an earlier round goes to its slice, or waits until that is loaded. */
  function handle(type, data, id = 0) {
    if (firstRound !== null && data.round < firstRound) {
      const part = partWith(data.round);
      if (part) part.story.handle(type, data);
      else unshown.push({ type, data, id });
      return;
    }
    if (!draw(type, data)) return;
    refresh();
    renderWindow();
  }

  /** Shows a slice in place of everything shown so far; `next` is the adventure's state. */
  function show(slice, next) {
    drawn += 1;
    turns.clear();
    list.replaceChildren();
    firstRound = slice.firstRound;
    earlier = [];
    unshown = [];
    state = next;
    drawing = true;
    // In the order they come: a rewritten opening stands where the opening stood, not where its id would put it.
    for (const event of slice.events) draw(event.type, event.data);
    drawing = false;
    refresh();
    renderWindow();
    renderEarlier();
  }

  const partWith = (round) => earlier.find((part) => round >= part.firstRound && round <= part.lastRound);
  const earliest = () => earlier[0]?.firstRound ?? firstRound;
  const turnOf = (round) => [...turns.values()].find((turn) => turn.round === round) ?? null;
  const shownTurn = (round) => (round < firstRound ? partWith(round)?.story.turnOf(round) ?? null : turnOf(round));

  /** Where the next step back starts; it takes a last single round along. */
  const nextStep = () => (earliest() - ROUNDS_MORE <= 1 ? 0 : earliest() - ROUNDS_MORE);

  function renderEarlier() {
    if (isHost && !adventure.past) {
      const away = draftKeys(edits).map((key) => Number(key.slice(edits.length))).filter((round) => round < earliest());
      keptAbove.replaceChildren(...away.map((round) => keptEdit(round, draftOf(edits + round).values.text, () => {
        renderEarlier();
        more.focus({ preventScroll: true });
      }).node));
    }
    earlierRounds.replaceChildren(...earlier.map((part) => part.story.list));
    earlierRounds.hidden = earlier.length === 0;
    moreBox.hidden = !(earliest() > 0);
    moreErrors.replaceChildren();
    more.textContent = earliest() === 1 ? t('story.earlierOpening') : t('story.earlier', { first: nextStep(), last: earliest() - 1 });
  }

  function inTurn(work) {
    const run = loads.then(work);
    loads = run.catch(() => {});
    return run;
  }

  function addSlice(slice) {
    const part = { firstRound: slice.firstRound, lastRound: slice.lastRound, story: storyPanel({ id: adventure.id, role: adventure.role, state: 'active', past: true }) };
    part.story.show(slice, 'active');
    // The slice has what was stored before it was cut; what the stream brought later comes on top.
    const waited = unshown.filter((e) => e.data.round >= slice.firstRound && e.data.round <= slice.lastRound);
    for (const e of waited) if (e.id > slice.through) part.story.handle(e.type, e.data);
    unshown = unshown.filter((e) => !waited.includes(e));
    earlier.unshift(part);
  }

  /**
   * Loads the rounds from `round` on that are missing and puts them above the ones shown, while the text on the screen stays where it is.
   * Resolves to the rounds that came, { first, last }, or to null when there was nothing to load or the story was drawn anew meanwhile. When an
   * answer fails, the rounds after it are kept.
   */
  async function loadFrom(round) {
    const now = drawn;
    const last = earliest() - 1;
    const slices = [];
    let failure = null;
    let before = earliest();
    while (before > round && !failure) {
      const asked = [];
      for (; before > round && asked.length < SLICES_AT_ONCE; before -= ROUNDS_PER_SLICE) {
        asked.push(api('GET', `/api/adventures/${adventure.id}/story?before=${before}&count=${Math.min(ROUNDS_PER_SLICE, before - round)}`));
      }
      for (const answer of await Promise.allSettled(asked)) {
        if (answer.status === 'rejected') failure ??= answer.reason;
        else if (!failure) slices.push(answer.value);
      }
      if (now !== drawn) return null;
    }
    if (slices.length > 0) {
      const anchor = shownTurn(last + 1);
      slices.forEach(addSlice);
      holdStill(anchor.article, renderEarlier);
    }
    if (failure) throw failure;
    return slices.length > 0 ? { first: earliest(), last } : null;
  }

  function tellAbove({ first, last }) {
    if (first < last) tell(t('story.earlierShown', { first, last }));
    else tell(first === 0 ? t('story.earlierShownOpening') : t('story.earlierShownRound', { round: first }));
  }

  /** "Show rounds …": a few more above, and the keyboard's focus goes to the round that was the first until then. */
  async function showMore() {
    if (loadingMore) return;
    loadingMore = true;
    const [now, first] = [drawn, nextStep()];
    more.textContent = t('common.loading');
    let failure = null;
    try {
      const came = await inTurn(() => (now === drawn ? loadFrom(first) : null));
      if (came) {
        if (document.activeElement === more) shownTurn(came.last + 1).heading.focus({ preventScroll: true });
        tellAbove(came);
      }
    } catch (error) {
      failure = message('error', errorText(error.code));
    }
    loadingMore = false;
    renderEarlier();
    if (failure) moreErrors.replaceChildren(failure);
  }

  /** Shows the story from `round` on without a gap, then goes there with `goTo(turn)`; where that says no, the reader is told what is above now. */
  async function showFrom(round, goTo) {
    const now = drawn;
    const came = await inTurn(() => (now === drawn ? loadFrom(round) : null));
    const turn = now === drawn ? shownTurn(round) : null;
    if (turn && !goTo(turn) && came) tellAbove(came);
  }

  /** What a character did in a round, once its DM turn has started: its text, or undefined when it held back or the round is not shown. */
  const actionIn = (round, characterId) => shownTurn(round)?.told?.find((a) => a.characterId === characterId && !a.holdingBack)?.text;

  /** The page is left: what is still to be loaded for it no longer is. */
  function stop() {
    drawn += 1;
  }

  function setEditWindow(next) {
    editWindow = next;
    windowKnown = true;
    holdWriting(node, renderWindow);
  }

  refresh();
  return { node, list, handle, show, showFrom, setEditWindow, newest, turnOf, actionIn, rounds: () => turns.size, earlierRounds, stop };
}

/**
 * The round's player phase (docs/spec.md §5): who has acted (never what, until the DM turn starts), the user's own action box, and
 * the host's control to start the DM turn now. It reads the round from the server whenever the stream reports a change, so each
 * user gets only what they may see.
 *
 * What the user typed and has not sent is kept (#101, drafts.js). An action belongs to the round and the character it was written for: when that
 * has moved on, the text stays in the box, the page says so, and the player is asked before it is sent. A shorter version belongs to one round's
 * action for good: later it can only be read and copied. `actionIn(round, characterId)` tells what a character did in a round that is over.
 */
export function phasePanel(adventure, onRound, actionIn = () => undefined) {
  const id = adventure.id;
  const isHost = adventure.role === 'host';
  let state = adventure.state;
  let round = null;
  let timer = null;
  let stopped = false;
  let lastShown = '';
  /** The user is in the shorter version's form right now: when it goes, they are told. */
  let tellShorter = false;
  let pollTimer = null;

  const title = el('h2', { id: 'phase-title', tabindex: -1 });
  const statusLine = el('p', { class: 'phase-status', role: 'status' });
  // The round's turn deadline (#12), counting down live; the DM turn's own events refresh the round when it passes.
  const deadline = deadlineLine();
  const people = el('ul', { class: 'phase-people', 'aria-label': t('phase.whoTitle') });
  const errors = el('div');
  const yourTurn = el('p', { class: 'your-turn', hidden: true }, t('phase.yourTurn'));
  const text = el('textarea', { name: 'action', id: 'action-text', rows: 5, 'aria-label': t('phase.actionLabel'), placeholder: t('phase.placeholder') });
  const counter = el('small', { class: 'hint phase-counter', 'aria-live': 'polite' });
  const readLimit = el('small', { class: 'hint phase-read-limit', hidden: true });
  const replaceNote = el('small', { class: 'hint phase-read-limit', hidden: true }, t('phase.condensed.replaceAuthor'));
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' });
  const actionNote = el('div', { class: 'phase-draft' });
  const form = el('form', { class: 'action-form', novalidate: true, hidden: true },
    el('label', { class: 'field-label', for: 'action-text' }, t('phase.actionLabel')),
    text,
    el('div', { class: 'action-form-foot' }, counter, submit),
    actionNote,
    readLimit,
    replaceNote,
    el('small', { class: 'hint' }, t('phase.privacyHint')));
  // Stands in for the action box while the user cannot act.
  const actionKey = `${id}/action`;
  const actionKept = waitingDraft(actionKey, null, { text: t('phase.kept'), opening: true, discarded: () => {
    actionDraft?.clear();
    actionKept.hide();
    title.focus({ preventScroll: true });
  } });
  // The shorter version the DM reads of a long action (#23): its state, and the author's own edit of it, a form per round.
  const condensedStatus = el('p', { class: 'condensed-status', role: 'status' });
  const condensedErrors = el('div');
  const condensedForm = el('div', { class: 'condensed-editor' });
  const condensedWaits = el('p', { class: 'msg msg-info', hidden: true }, t('phase.condensed.kept'));
  const condensedKept = el('div', { class: 'phase-kept' });
  const gone = el('p', { class: 'muted', hidden: true }, t('kept.discarded'));
  // The unsent action, once it cannot be sent: the adventure is finished, or the character is dead.
  const actionOver = el('div', { class: 'phase-kept' });
  let overShown = null;
  /** The form the user was in when the adventure was finished, and where its box was: the keyboard goes to the text kept from it. */
  let leftAt = null;
  let leftTop = 0;
  /** The server could not be asked how the finished round ended. */
  let unanswered = false;
  const condensedBox = el('section', { class: 'condensed', hidden: true, 'aria-labelledby': 'condensed-title' },
    el('h3', { id: 'condensed-title', class: 'condensed-title' }, t('phase.condensed.title')),
    condensedStatus, condensedErrors, condensedForm, condensedWaits);
  // The check requests that ask the user's character to roll this round (#13): a Roll button each, then the server's result.
  const checksList = el('ul', { class: 'phase-checks' });
  const checksErrors = el('div');
  const checksBox = el('section', { class: 'phase-checks-box', hidden: true, 'aria-labelledby': 'checks-title' },
    el('h3', { id: 'checks-title', class: 'condensed-title' }, t('phase.checks.title')),
    checksList, checksErrors, el('small', { class: 'hint' }, t('phase.checks.hint')));
  const deadNote = el('p', { class: 'phase-dead', hidden: true });
  // What a Down or dead character's player can do (#14): let a Down character die (heroic, confirmed), or build a new character after death.
  const outActions = el('div', { class: 'out-actions', hidden: true });
  let outShown = '';
  const force = el('button', { type: 'button', class: 'btn' });
  const forceHint = el('small', { class: 'hint' });
  const hostBox = el('div', { class: 'phase-host', hidden: true }, forceHint, force);
  const node = el('section', { class: 'card phase', 'aria-labelledby': 'phase-title', hidden: true },
    title, statusLine, deadline.node, people, yourTurn, deadNote, outActions, errors, checksBox, form, actionKept.node, gone, actionOver, condensedBox, condensedKept,
    hostBox);

  /** The action's draft, once the user can act; `written`: the round and the character the text in the box is for; `asked`: for which round
   * and character the player has been asked whether to send a text written for something else. */
  let actionDraft = null;
  let written = null;
  let asked = null;
  const askingFor = () => `${round.roundId}:${round.myCharacterId}`;
  /** Runs while the question has only just been asked. */
  let justAsked = null;
  /** The form of the round's shorter version: { round, form, draft, known }, `known` being the version it stands on. */
  let shorter = null;
  /** Unsaved shorter versions of rounds that are over: their key → the node that shows it, or null while the server is asked whether it has it. */
  const shorterKept = new Map();

  /** The user's action in a round as the server has it. */
  const actionOf = (of) => ({ round: of.round, character: of.myCharacterId, text: of.myAction?.text ?? '' });
  const dirty = () => cleaned(text.value) !== cleaned(round?.myAction?.text ?? '');
  /** Whether the text in the box was written for another round, or for another character. */
  const carried = () => written !== null && dirty() && (written.round !== round.round || written.character !== round.myCharacterId);
  /** What the server answered to a request about a round; an answer about an earlier round than the page knows by now is late. */
  const take = (answer) => { if ((answer.round ?? 0) >= (round.round ?? 0)) round = answer; };
  const playing = () => state === 'active' && round?.phase === 'players';

  /** Characters as the server counts them: Unicode code points, so an emoji counts once (the string iterator walks code points). */
  const length = (value) => [...value].length;

  /** The counter against the safety cap, and a note once the DM would read only the start of the action. */
  function updateCounter() {
    const max = round?.actionMaxLength ?? 0;
    const count = length(text.value);
    counter.textContent = t('phase.counter', { count, max });
    counter.classList.toggle('over', count > max);
    const limit = round?.actionReadLimit;
    readLimit.hidden = !(limit != null && count > limit);
    if (!readLimit.hidden) readLimit.textContent = t('phase.readLimit', { limit });
  }

  function updateSubmit() {
    submit.textContent = carried() && asked === askingFor() ? t('phase.sendCarried', { round: round.round })
      : round.myAction ? t('phase.saveEdit') : t('phase.submit');
  }

  function keepAction() {
    const draft = keepDraft(form, actionKey, {
      saved: actionOf(round),
      read: (version) => {
        if (cleaned(text.value) !== cleaned(version.text)) return { round: written.round, character: written.character, text: text.value };
        written = version;
        return version;
      },
      write: (version) => {
        fill(text, version.text);
        written = version;
      },
      latest: async () => {
        round = await api('GET', `/api/adventures/${id}/round`);
        return actionOf(round);
      },
      words: unsentWords((next) => {
        if (written.character !== round.myCharacterId) return 'unsentCharacter';
        if (written.round !== round.round) return ['unsentRound', { written: written.round, round: round.round }];
        return next.replace('newer', 'unsentNewer');
      }),
    });
    actionNote.replaceChildren(draft.note);
    return draft;
  }

  function dropAction() {
    if (actionDraft) actionDraft.clear();
    else dropDrafts(actionKey);
  }

  /** What was sent is no draft, however its answer fared: it is the action of the round it was written for. */
  function dropSentAction() {
    const values = draftOf(actionKey)?.values;
    if (!values) return;
    const now = round && values.round === round.round && values.character === round.myCharacterId;
    const sent = now ? round.myAction?.text : actionIn(values.round, values.character);
    if (sent !== undefined && cleaned(sent) === cleaned(values.text)) dropAction();
  }

  /**
   * Shows the unsent action to be read and copied, with `why` it cannot be sent; null when it can, or may still be on its way. Returns the
   * text shown if it is a new one.
   */
  function renderActionOver(why) {
    const values = why === null ? null : draftOf(actionKey)?.values ?? null;
    const says = values && `${t('phase.keptLabel', { round: values.round })}: ${why}`;
    const shown = values && `${says}\n${values.text}`;
    if (shown === overShown) return null;
    overShown = shown;
    const kept = values && keptText(says, t('phase.keptLabel', { round: values.round }), values.text, () => {
      dropAction();
      discarded();
    });
    actionOver.replaceChildren(...(kept ? [kept.node] : []));
    tellNote(`${actionKey} over`, actionOver, says);
    return kept;
  }

  /** The keyboard goes on in the text kept from `box`, if it was there when the adventure was finished and has not gone elsewhere. */
  function goOnIn(box, kept) {
    if (leftAt !== box) return;
    leftAt = null;
    if (focusLost() || node.contains(document.activeElement)) kept.focus(leftTop);
  }

  /** A kept text was discarded; once the adventure is finished, the panel stays to say so. */
  function discarded() {
    render();
    if (state === 'finished') {
      gone.hidden = false;
      announce(gone.textContent);
    }
    title.focus({ preventScroll: true });
  }

  /** The adventure is finished: of the round's panel only the texts stay that were typed and not sent, without them nothing. */
  function renderFinished() {
    deadline.update(null);
    clearTimeout(pollTimer);
    // Only the round as it ended says what arrived in the last moment; without an answer, what the page knows must do.
    // Until then the panel stays as it is.
    if (round?.phase !== 'finished' && !unanswered) return;
    const box = document.activeElement;
    const writing = [form, condensedBox].find((part) => part.contains(box));
    if (writing) {
      leftAt = writing;
      leftTop = box.getBoundingClientRect().top;
    }
    dropSentAction();
    const kept = renderActionOver(submit.disabled ? null : t('kept.finished'));
    if (shorter && !shorter.busy()) {
      condensedForm.replaceChildren();
      shorter = null;
    }
    renderShorterKept();
    const parts = [title, actionOver, condensedKept];
    if (actionOver.childNodes.length + condensedKept.childNodes.length > 0) {
      title.textContent = t('phase.notSent');
      for (const part of node.childNodes) if (part !== gone) part.hidden = !parts.includes(part);
      node.hidden = false;
      if (kept) goOnIn(form, kept);
    } else if (title.textContent !== t('phase.notSent')) {
      node.hidden = true;
    }
  }

  /** The action box follows the round, and what is typed in it stays; while the user cannot act, the page says that their text is kept. */
  function renderAction(canAct) {
    dropSentAction();
    if (canAct) {
      if (actionDraft) actionDraft.follow(actionOf(round));
      else actionDraft = keepAction();
      updateSubmit();
      // No maxLength: it would cut a long paste silently; the counter and the server's action_too_long say so instead.
      updateCounter();
    }
    const dead = !canAct && !submit.disabled && round.myCharacterDead === true;
    renderActionOver(dead ? t('phase.keptDead') : null);
    if (!canAct && !submit.disabled && !dead) actionKept.update();
    else actionKept.hide();
  }

  // ---- The shorter version: one draft per round, `{adventure}/condensed/{round}`

  const condensedDrafts = `${id}/condensed/`;
  const shorterOf = (of) => ({ action: of.myAction.text, text: of.myAction.condensed.text ?? '' });

  /** The form in which the author writes the shorter version of this round's action. */
  function keepShorter() {
    const area = el('textarea', { name: 'condensed', rows: 4, id: 'condensed-text' });
    const count = el('small', { class: 'hint phase-counter', 'aria-live': 'polite' });
    const save = el('button', { type: 'submit', class: 'btn' }, t('phase.condensed.save'));
    const node = el('form', { class: 'action-form condensed-form', novalidate: true },
      el('label', { class: 'field-label', for: 'condensed-text' }, t('phase.condensed.label')),
      area,
      el('div', { class: 'action-form-foot' }, count, save));
    /** The counter, against what the DM reads of an action (just the count when there is no read limit). */
    function updateCount() {
      const limit = round?.actionReadLimit;
      const used = length(area.value);
      count.textContent = limit != null ? t('phase.counter', { count: used, max: limit }) : plural('phase.condensed.length', used, { count: used });
      count.classList.toggle('over', limit != null && used > limit);
    }
    const editor = { round: round.round, form: node, known: shorterOf(round), updateCount, busy: () => save.disabled };
    const draft = keepDraft(node, condensedDrafts + editor.round, {
      saved: editor.known,
      read: (version) => (cleaned(area.value) === cleaned(version.text) ? version : { action: version.action, text: area.value }),
      write: (version) => {
        fill(area, version.text);
        updateCount();
      },
      latest: async () => {
        round = await api('GET', `/api/adventures/${id}/round`);
        // If the round is over, or the action has no shorter version any more, the server says so to the save.
        if (round.round === editor.round && round.myAction?.condensed) editor.known = shorterOf(round);
        return editor.known;
      },
      words: (next) => next.replace('newer', 'shorterNewer'),
    });
    node.append(draft.note, el('small', { class: 'hint' }, t('phase.condensed.hint')));
    async function send() {
      if (save.disabled || !round) return;
      save.disabled = true;
      condensedErrors.replaceChildren();
      try {
        const saved = await draft.save(async (values) => {
          const answer = await api('PUT', `/api/adventures/${id}/action/condensed`, { round: editor.round, text: values.text });
          take(answer);
          return answer.round === editor.round && answer.myAction?.condensed ? shorterOf(answer) : values;
        });
        if (stopped) return;
        save.disabled = false;
        render();
        if (saved && round.phase === 'players') condensedErrors.replaceChildren(message('success', t('phase.condensed.saved')));
      } catch (error) {
        const problem = error.code === 'condensed_too_long' && error.limit != null
          ? t('phase.condensed.tooLong', { limit: error.limit })
          : errorText(error.code);
        condensedErrors.replaceChildren(message('error', problem));
        refreshSoon();
      } finally {
        save.disabled = false;
      }
    }
    node.addEventListener('submit', (event) => {
      event.preventDefault();
      send();
    });
    area.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' && (event.ctrlKey || event.metaKey) && !event.isComposing) {
        event.preventDefault();
        send();
      }
    });
    area.addEventListener('input', updateCount);
    condensedForm.replaceChildren(node);
    return Object.assign(editor, { draft });
  }

  /** What was typed for a round that is over, or for an action that is short now, is shown below, to be read and copied. */
  function renderShorterKept() {
    const over = draftKeys(condensedDrafts).filter((key) => {
      const of = Number(key.slice(condensedDrafts.length));
      if (of !== round?.round) return true;
      // Still to be saved, or being saved.
      if (shorter?.busy() || (shorter && !condensedForm.hidden)) return false;
      if (state === 'finished') return true;
      const waits = round.phase === 'regenerating' || (round.phase === 'players' && (!playing() || round.myAction?.condensed));
      return !waits;
    });
    for (const key of over) {
      if (!shorterKept.has(key)) {
        shorterKept.set(key, null);
        showShorter(key);
      }
    }
    for (const key of shorterKept.keys()) if (!over.includes(key)) shorterKept.delete(key);
    // The same nodes put in again would lose the focus and the selection.
    const shown = [...shorterKept.values()].filter(Boolean);
    if (shown.length !== condensedKept.childNodes.length || shown.some((kept, i) => kept !== condensedKept.childNodes[i])) condensedKept.replaceChildren(...shown);
  }

  async function showShorter(key) {
    const of = Number(key.slice(condensedDrafts.length));
    const over = state === 'finished' && (!round || of === round.round);
    const tell = tellShorter || over;
    const { text: typed } = draftOf(key).values;
    const isOver = of !== round?.round || round.phase !== 'players';
    // It may have been saved, and only the answer was lost.
    const answer = isOver ? await api('GET', `/api/adventures/${id}/rounds/${of}/condensed`).catch(() => null) : null;
    if (stopped || !shorterKept.has(key) || !hasDraft(key)) return;
    const saved = over ? round?.myAction?.condensed?.text : undefined;
    if ((saved !== undefined && cleaned(saved) === cleaned(typed))
      || answer?.actions.some((a) => a.characterId === round?.myCharacterId && cleaned(a.text ?? '') === cleaned(typed))) {
      dropDrafts(key);
    } else {
      const label = t('phase.condensed.keptLabel', { round: of });
      const says = over ? `${label}: ${t('kept.finishedSave')}` : t(isOver ? 'phase.condensed.over' : 'phase.condensed.unneeded', { round: of });
      if (tell) announce(says);
      const kept = keptText(says, label, typed, () => {
        dropDrafts(key);
        discarded();
      });
      shorterKept.set(key, kept.node);
      if (state === 'finished') {
        holdWriting(node, renderFinished);
        goOnIn(condensedBox, kept);
        return;
      }
    }
    holdWriting(node, state === 'finished' ? renderFinished : renderShorterKept);
  }

  /** Before an edit of the full text replaces the author's own shorter version, say so (saving still replaces it). */
  function updateReplaceNote() {
    replaceNote.hidden = !(round?.myAction?.condensed?.state === 'author' && dirty());
  }

  /** The user's shorter version: being made, made by the model, written by them, or failed (then they may write one). */
  function renderCondensed(canAct) {
    const condensed = canAct ? round.myAction?.condensed : null;
    condensedBox.hidden = !condensed;
    clearTimeout(pollTimer);
    pollTimer = null;
    if (shorter && (!condensed || shorter.round !== round.round) && !shorter.busy()) {
      condensedForm.replaceChildren();
      shorter = null;
    }
    if (!condensed) {
      renderShorterKept();
      return;
    }
    const limit = round.actionReadLimit ?? 0;
    condensedBox.dataset.state = condensed.state;
    condensedStatus.textContent = condensed.state === 'failed'
      ? t('phase.condensed.failed', { reason: errorText(condensed.error), limit })
      : t(`phase.condensed.${condensed.state}`, { limit });
    condensedForm.hidden = condensed.state === 'pending';
    const waits = condensedForm.hidden && hasDraft(condensedDrafts + round.round);
    if (waits && condensedWaits.hidden) announce(condensedWaits.textContent);
    condensedWaits.hidden = !waits;
    if (condensed.state !== 'pending') {
      if (!shorter) {
        shorter = keepShorter();
      } else if (shorter.round === round.round) {
        shorter.known = shorterOf(round);
        shorter.draft.follow(shorter.known);
      }
      shorter.updateCount();
    }
    renderShorterKept();
    if (condensed.state === 'pending' && !stopped) pollTimer = setTimeout(refreshSoon, CONDENSE_POLL_MS);
  }

  /** The user's check requests: Roll while unrolled, then the result, which only they see until the DM turn starts. */
  function renderChecks(canAct) {
    const checks = canAct ? round.myChecks ?? [] : [];
    checksBox.hidden = checks.length === 0;
    if (checksBox.hidden) checksErrors.replaceChildren();
    checksList.replaceChildren(...checks.map((check) => {
      const asked = t('phase.checks.asked', { attribute: check.attribute, difficulty: check.difficulty });
      if (check.roll) {
        return el('li', { class: `phase-check rolled ${check.roll.success ? 'success' : 'failure'}` },
          el('span', {}, asked),
          el('strong', { class: 'phase-check-result' }, rollText(check)));
      }
      const roll = el('button', { type: 'button', class: 'btn btn-primary' }, t('phase.checks.roll'));
      roll.addEventListener('click', () => sendRoll(check, roll));
      return el('li', { class: 'phase-check' }, el('span', {}, asked), roll);
    }));
  }

  const rollText = ({ roll, difficulty }) => t(roll.success ? 'phase.checks.success' : 'phase.checks.failure',
    { die: roll.die, modifier: modifier(roll.modifier), total: roll.total, difficulty });

  async function sendRoll(check, button) {
    button.disabled = true;
    checksErrors.replaceChildren();
    try {
      round = await api('POST', `/api/adventures/${id}/roll`, { round: round.round, check: check.id });
      render();
      const rolled = round.myChecks?.find((c) => c.id === check.id && c.roll);
      if (rolled) announce(rollText(rolled), node);
    } catch (error) {
      checksErrors.replaceChildren(message('error', errorText(error.code)));
      button.disabled = false;
      refreshSoon();
    }
  }

  function statusText() {
    if (state === 'paused') return t('phase.paused');
    switch (round.phase) {
      case 'players': return t('phase.players');
      case 'regenerating': return t('phase.regenerating');
      case 'writing': return t('phase.writing');
      case 'failed': return isHost ? t('phase.failedHost', { reason: errorText(round.error) }) : t('phase.failed');
      default: return '';
    }
  }

  /** The Down or dead player's way on (#14); rebuilt only when it changes, so a confirmation in progress survives a refresh. */
  function renderOutActions(out) {
    const key = out && state !== 'finished' ? `${out}:${round.myCharacterId}` : '';
    outActions.hidden = !key;
    if (key === outShown) return;
    outShown = key;
    if (out === 'down') {
      const mine = round.characters.find((c) => c.id === round.myCharacterId);
      outActions.replaceChildren(
        el('small', { class: 'hint' }, t('characters.letDieHint')),
        confirmButton(t('characters.letDie'), t('characters.letDieConfirm', { name: mine?.name ?? '' }), async () => {
          errors.replaceChildren();
          try {
            await api('POST', `/api/adventures/${id}/characters/${round.myCharacterId}/die`, { confirm: true });
            await refresh();
          } catch (error) {
            errors.replaceChildren(message('error', errorText(error.code)));
          }
        }));
    } else if (out === 'dead') {
      outActions.replaceChildren(el('a', { class: 'btn btn-primary', href: `#/adventures/${id}/characters/new` }, t('characters.buildNew')));
    } else {
      outActions.replaceChildren();
    }
  }

  function badgeFor(character) {
    if (character.dead) return el('span', { class: 'badge badge-warning' }, t('characters.dead'));
    if (character.down) return el('span', { class: 'badge badge-warning' }, t('characters.down'));
    if (character.acted) return el('span', { class: 'badge badge-active' }, t('phase.acted'));
    if (round.phase === 'players' || round.phase === 'regenerating') return el('span', { class: 'badge badge-pending' }, t('phase.notActed'));
    return el('span', { class: 'badge' }, t('phase.holdingBack'));
  }

  function render() {
    onRound(round);
    // Notes about the previous round or phase (e.g. "saved") no longer apply.
    const shown = round ? `${round.roundId}:${round.phase}` : '';
    if (shown !== lastShown) errors.replaceChildren();
    lastShown = shown;
    if (state === 'finished') {
      renderFinished();
      return;
    }
    // An adventure can go on after its end only when a backup from before was restored.
    for (const part of [statusLine, people, errors]) part.hidden = false;
    gone.hidden = true;
    const visible = round && round.phase !== 'none' && state !== 'setup';
    node.hidden = !visible;
    deadline.update(visible ? round.deadline ?? null : null);
    if (!visible) return;
    title.textContent = t('story.round', { number: round.round });
    statusLine.textContent = statusText();
    people.replaceChildren(...round.characters.map((c) => el('li', { class: c.id != null && c.id === round.myCharacterId ? 'own' : null },
      el('span', {}, el('strong', {}, c.name), c.player ? el('small', { class: 'muted' }, ` · ${c.player}`) : null),
      badgeFor(c))));
    if (round.characters.length === 0) people.replaceChildren(el('li', { class: 'muted' }, t('phase.nobody')));

    // Fields without a value are left out of the JSON: a missing character is undefined, not null.
    // A dead or Down character (#13) cannot act or roll: it holds back, and its player is told why.
    const out = round.myCharacterDead === true ? 'dead' : round.myCharacterDown === true ? 'down' : null;
    const canAct = playing() && round.myCharacterId != null && !out;
    deadNote.hidden = !(out && playing());
    if (!deadNote.hidden) {
      const mine = round.characters.find((c) => c.id === round.myCharacterId);
      deadNote.textContent = t(`phase.${out}`, { name: mine?.name ?? '' });
    }
    renderOutActions(out);
    renderChecks(canAct);
    const writing = [form, condensedBox].find((box) => !box.hidden && box.contains(document.activeElement));
    tellShorter = writing === condensedBox;
    form.hidden = !canAct;
    renderAction(canAct);
    yourTurn.hidden = !(canAct && !round.myAction);
    renderCondensed(canAct);
    updateReplaceNote();
    // The form goes away with the keyboard in it: the next Tab goes on from the round's heading.
    if (writing?.hidden) title.focus({ preventScroll: true });

    const canForce = isHost && state === 'active' && (round.phase === 'players' || round.phase === 'failed');
    hostBox.hidden = !canForce;
    // After a failed turn the same control is the host's Retry (#11): a new attempt at the round, from the same actions.
    const failed = round.phase === 'failed';
    force.textContent = failed ? t('phase.retry') : t('phase.force');
    force.className = failed ? 'btn btn-primary' : 'btn';
    forceHint.textContent = failed ? t('phase.retryHint') : t('phase.forceHint');
    force.disabled = false;
  }

  async function refresh() {
    timer = null;
    try {
      round = await api('GET', `/api/adventures/${id}/round`);
      if (!stopped) holdWriting(node, render);
    } catch (error) {
      if (stopped) return;
      errors.replaceChildren(message('error', errorText(error.code)));
      if (state === 'finished') {
        unanswered = true;
        holdWriting(node, render);
      }
    }
  }

  function refreshSoon() {
    if (stopped || timer !== null) return;
    timer = setTimeout(refresh, PHASE_REFRESH_MS);
  }

  async function send() {
    if (submit.disabled || !round || !actionDraft) return;
    if (carried() && asked !== askingFor()) {
      asked = askingFor();
      clearTimeout(justAsked);
      justAsked = setTimeout(() => { justAsked = null; }, ASKED_MS);
      updateSubmit();
      announce(submit.textContent);
      return;
    }
    if (justAsked !== null) return;
    submit.disabled = true;
    errors.replaceChildren();
    try {
      const saved = await actionDraft.save(async (values, version) => {
        // For the round the page had when it was checked, whatever it hears of meanwhile.
        const answer = await api('PUT', `/api/adventures/${id}/action`, { round: version.round, text: values.text });
        take(answer);
        return actionOf(answer);
      });
      if (stopped) return;
      submit.disabled = false;
      render();
      if (saved) {
        if (round.phase === 'players') errors.replaceChildren(message('success', t('phase.saved')));
        condensedErrors.replaceChildren();
      }
    } catch (error) {
      errors.replaceChildren(message('error', errorText(error.code)));
      refreshSoon();
    } finally {
      submit.disabled = false;
    }
  }

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    send();
  });

  // The question on the button needs a press of its own: not the second click of a double click, and not the Enter that is still held.
  submit.addEventListener('click', (event) => {
    if (event.detail > 1) event.preventDefault();
  });
  submit.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && event.repeat) event.preventDefault();
  });

  // Enter makes a new line (actions are often long); Ctrl/Cmd+Enter submits, once however long it is held: the second time answers a question.
  text.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey) && !event.isComposing) {
      event.preventDefault();
      if (!event.repeat) send();
    }
  });
  form.addEventListener('input', () => {
    updateCounter();
    updateReplaceNote();
    if (actionDraft) updateSubmit();
  });
  force.addEventListener('click', async () => {
    force.disabled = true;
    errors.replaceChildren();
    try {
      // Names the round shown, so a stale page cannot start the next round before anyone could act in it.
      round = await api('POST', `/api/adventures/${id}/turn`, { round: round.round });
      render();
    } catch (error) {
      errors.replaceChildren(message('error', errorText(error.code)));
      force.disabled = false;
      refreshSoon();
    }
  });

  return {
    node,
    /** Resolves once the server has answered for the first time, also when it could not. */
    ready: refresh(),
    refreshSoon,
    round: () => round,
    /** Whether the user's character can act in this round and has not yet. */
    awaitsAction: () => playing() && !form.hidden && !round.myAction,
    actionBox: text,
    /** Brings the user to the action box, ready to write. */
    write() {
      form.scrollIntoView({ block: 'start' });
      text.focus({ preventScroll: true });
    },
    setState(next) {
      const changed = state !== next;
      state = next;
      holdWriting(node, render);
      if (state === 'finished' && changed && round?.phase !== 'finished') refreshSoon();
    },
    stop() {
      stopped = true;
      clearTimeout(timer);
      clearTimeout(pollTimer);
      deadline.stop();
    },
  };
}

/**
 * The characters at the table (#13): HP, Down or dead, conditions and inventory from their sheets, fetched again when a final turn's
 * mechanics change them, so everyone sees the sheets update at final. Each name opens the full sheet.
 */
export function partyPanel(app, adventure) {
  const id = adventure.id;
  const list = el('ul', { class: 'party-list' });
  const errors = el('div');
  const node = el('section', { class: 'card party', 'aria-labelledby': 'party-title', hidden: true },
    el('h2', { id: 'party-title' }, t('party.title')), errors, list);
  let timer = null;
  let stopped = false;

  function chips(items, empty) {
    return items.length === 0
      ? el('span', { class: 'muted' }, empty)
      : el('ul', { class: 'chips' }, items.map((item) => el('li', { class: 'badge' }, item)));
  }

  function row(character) {
    // The CSP forbids style attributes, so the bar's width is set through the CSSOM.
    const fill = el('span');
    fill.style.width = `${character.maxHp > 0 ? Math.round((100 * Math.min(Math.max(character.hp, 0), character.maxHp)) / character.maxHp) : 0}%`;
    const state = character.dead
      ? el('span', { class: 'badge badge-warning' }, t('characters.dead'))
      : character.down ? el('span', { class: 'badge badge-warning' }, t('characters.down')) : null;
    return el('li', { class: character.player?.id === app.me.id ? 'party-member own' : 'party-member' },
      el('div', { class: 'party-head' },
        el('a', { class: 'character-name', href: `#/adventures/${id}/characters/${character.id}` }, character.name),
        el('span', { class: 'adventure-meta' }, state, el('span', { class: 'hp-value party-hp' }, `${character.hp} / ${character.maxHp}`))),
      el('div', { class: character.down || character.dead ? 'hp-bar hp-bar-low' : 'hp-bar', role: 'meter', 'aria-label': t('characters.hp'),
        'aria-valuemin': 0, 'aria-valuemax': character.maxHp, 'aria-valuenow': character.hp }, fill),
      el('dl', { class: 'party-lists' },
        el('dt', {}, t('characters.conditions')), el('dd', {}, chips(character.conditions, t('characters.conditionsNone'))),
        el('dt', {}, t('characters.inventory')), el('dd', {}, chips(character.inventory, t('characters.inventoryNone')))));
  }

  async function refresh() {
    timer = null;
    try {
      const characters = (await api('GET', `/api/adventures/${id}/characters`)).filter((c) => c.player);
      if (stopped) return;
      node.hidden = characters.length === 0;
      list.replaceChildren(...characters.map(row));
      errors.replaceChildren();
    } catch (error) {
      if (!stopped) errors.replaceChildren(message('error', errorText(error.code)));
    }
  }

  function refreshSoon() {
    if (stopped || timer !== null) return;
    timer = setTimeout(refresh, PHASE_REFRESH_MS);
  }

  return {
    node,
    /** Resolves once the server has answered for the first time, also when it could not. */
    ready: refresh(),
    refreshSoon,
    stop() {
      stopped = true;
      clearTimeout(timer);
    },
  };
}

/** The OOC chat; the DM never sees it. The newest messages are loaded with the page, older ones on request, new ones come over the stream. */
function oocPanel(app, adventure) {
  const id = adventure.id;
  const empty = el('li', { class: 'ooc-empty muted' }, t('ooc.none'));
  const older = el('button', { type: 'button', class: 'btn btn-small', onclick: () => showOlder() }, t('ooc.older'));
  const olderErrors = el('div');
  const olderItem = el('li', { class: 'ooc-older' }, older, olderErrors);
  // It scrolls by itself and holds a button, so the keyboard needs a way into it.
  const list = el('ol', { class: 'ooc-list', tabindex: 0, 'aria-label': t('ooc.messages') }, empty);
  const log = el('div', { role: 'log', 'aria-live': 'off', 'aria-label': t('ooc.title') }, list);
  /** The page is open: from now on messages are news. */
  let live = false;
  /** Runs while older messages have just come in: the log says nothing then, so a new message is announced instead. */
  let quiet = null;
  let oldestId = 0;
  /** Counts what was drawn anew, as in the story. */
  let drawn = 0;
  const errors = el('div');
  /** The newest message the page has, and the newest there was when the user began to write theirs. */
  let newestId = 0;
  let began = 0;
  /** The user's own messages, as they came: { id, text }. */
  let mine = [];
  /** The last message may have reached the server, though no answer came. */
  let unsure = false;
  const input = el('textarea', { name: 'text', rows: 2, maxlength: MAX_OOC_LENGTH, placeholder: t('ooc.placeholder'),
    'aria-label': t('ooc.placeholder') });
  const send = el('button', { type: 'submit', class: 'btn btn-primary' }, t('ooc.send'));
  const form = el('form', { class: 'ooc-form', novalidate: true },
    input, send, el('small', { class: 'hint' }, t('ooc.sendHint')));
  input.addEventListener('input', () => { began ||= newestId; });
  const draft = keepDraft(form, `${id}/ooc`, {
    saved: { text: '', after: 0 },
    read: (nothing) => {
      if (input.value.trim() !== '') return { text: input.value, after: began };
      began = 0;
      return nothing;
    },
    write: ({ text, after }) => {
      fill(input, text);
      began = after;
    },
    // Not while a message is typed: that is what the chat is for.
    words: (state) => (state === 'unsaved' ? null : unsentWords()(state)),
  });
  form.append(draft.note);
  const keptBox = el('div');

  function came(ooc, eventId) {
    newestId = Math.max(newestId, eventId ?? 0);
    if (ooc.authorId === app.me.id) mine.push({ id: eventId ?? 0, text: cleaned(ooc.text) });
  }

  /**
   * Whether the text in the box is one of the user's own messages by now, sent from another tab or by a request whose answer was lost: then it is
   * no unsent text any more. While the page is sending, only the answer tells which of two equal messages came.
   */
  function dropSent() {
    if (send.disabled || input.value.trim() === '' || !mine.some((m) => m.id > began && m.text === cleaned(input.value))) return false;
    draft.clear();
    errors.replaceChildren();
    showOver();
    return true;
  }

  let finished = false;
  /** The message kept from the form once the adventure is finished, and whether the user was writing it then. */
  let over = null;
  let writing = false;
  let boxTop = 0;

  function setState(state) {
    if (state !== 'finished' || finished) return;
    finished = true;
    writing = input === document.activeElement;
    boxTop = input.getBoundingClientRect().top;
    form.replaceChildren(el('p', { class: 'muted' }, t('ooc.finished')));
    showOver();
  }

  /** The adventure is finished: a message that was typed and not sent stays to be read and copied, unless it may still be on its way. */
  function showOver() {
    if (!finished) return;
    const text = send.disabled ? null : draftOf(`${id}/ooc`)?.values.text ?? null;
    if (text === over) return;
    over = text;
    const says = `${t('ooc.kept')}: ${t('kept.finished')}`;
    const kept = text !== null && keptText(says, t('ooc.kept'), text, () => {
      draft.clear();
      showOver();
      announce(t('kept.discarded'));
      list.focus({ preventScroll: true });
    });
    keptBox.replaceChildren(...(kept ? [kept.node] : []));
    tellNote(`${id}/ooc over`, keptBox, kept ? says : null);
    if (!kept) return;
    errors.replaceChildren();
    if (writing && (focusLost() || document.activeElement === input)) kept.focus(boxTop);
    writing = false;
  }

  const entry = (ooc) => el('li', { class: ooc.authorId === app.me.id ? 'ooc-message own' : 'ooc-message' },
    el('div', { class: 'ooc-meta' },
      el('strong', {}, ooc.author),
      el('time', { datetime: ooc.at }, formatTime(ooc.at))),
    el('p', { class: 'ooc-text' }, ooc.text));

  function append(ooc, eventId) {
    came(ooc, eventId);
    dropSent();
    const nearBottom = live && list.scrollHeight - list.scrollTop - list.clientHeight < 48;
    empty.remove();
    list.append(entry(ooc));
    if (nearBottom) list.scrollTop = list.scrollHeight;
    if (quiet !== null) announce(`${ooc.author}: ${ooc.text}`);
  }

  /** Shows the newest messages in place of everything shown so far. */
  function show({ messages, more }) {
    drawn += 1;
    setLive(false);
    oldestId = messages[0]?.id ?? 0;
    newestId = 0;
    mine = [];
    messages.forEach((m) => came(m.data, m.id));
    dropSent();
    list.replaceChildren(...(more ? [olderItem] : []), ...(messages.length > 0 ? messages.map((m) => entry(m.data)) : [empty]));
  }

  /** The messages before the ones shown come in above them; the ones on the screen stay where they are, and the keyboard with them. */
  async function showOlder() {
    if (older.dataset.busy) return;
    older.dataset.busy = 'true';
    older.textContent = t('common.loading');
    olderErrors.replaceChildren();
    const now = drawn;
    try {
      const page = await api('GET', `/api/adventures/${id}/ooc?before=${oldestId}`);
      if (now !== drawn) return;
      hush();
      const focused = document.activeElement === older;
      const { scrollTop, scrollHeight } = list;
      olderItem.remove();
      list.prepend(...(page.more ? [olderItem] : []), ...page.messages.map((m) => entry(m.data)));
      list.scrollTop = scrollTop + list.scrollHeight - scrollHeight;
      if (focused) list.focus({ preventScroll: true });
      oldestId = page.messages[0]?.id ?? oldestId;
    } catch (error) {
      olderErrors.replaceChildren(message('error', errorText(error.code)));
    } finally {
      delete older.dataset.busy;
      older.textContent = t('ooc.older');
    }
  }

  /** Once the page is open the chat shows its newest message, and new ones are read out as they come, never the ones loaded. */
  function setLive(next) {
    clearTimeout(quiet);
    quiet = null;
    live = next;
    log.setAttribute('aria-live', live ? 'polite' : 'off');
    if (live) list.scrollTop = list.scrollHeight;
  }

  function hush() {
    clearTimeout(quiet);
    log.setAttribute('aria-live', 'off');
    quiet = setTimeout(() => {
      quiet = null;
      log.setAttribute('aria-live', 'polite');
    }, PAST_MESSAGES_MS);
  }

  function disable() {
    input.disabled = true;
    send.disabled = true;
  }

  /** Posts a message and returns its number. Without an answer, or with one from a server or proxy in trouble, nobody knows whether it arrived. */
  async function post(text) {
    try {
      return (await api('POST', `/api/adventures/${id}/ooc`, { text }))?.eventId ?? 0;
    } catch (error) {
      unsure = !error.status || error.status >= 500;
      throw error;
    }
  }

  /** The number of the user's own message with this text among the newest ones, if it came after they began to write; else 0. */
  async function find(text) {
    const { messages } = await api('GET', `/api/adventures/${id}/ooc?before=${Number.MAX_SAFE_INTEGER}`);
    return messages.find((m) => m.id > began && m.data.authorId === app.me.id && cleaned(m.data.text) === cleaned(text))?.id ?? 0;
  }

  async function submit() {
    if (input.value.trim() === '' || send.disabled) return;
    send.disabled = true;
    errors.replaceChildren();
    try {
      // The message comes back through the stream, like everyone else's.
      await draft.save(async ({ text }) => {
        // The stream may be down as well, so the page looks for itself.
        const arrived = unsure ? await find(text) : 0;
        unsure = false;
        const sent = arrived || await post(text);
        // What is written from now on is another message, also with the same words.
        newestId = Math.max(newestId, sent);
        if (began) began = newestId;
      });
    } catch (error) {
      send.disabled = input.disabled;
      if (!dropSent()) errors.replaceChildren(message('error', errorText(error.code)));
    } finally {
      send.disabled = input.disabled;
      // Not away from where the user went on meanwhile.
      if (!finished && (focusLost() || form.contains(document.activeElement))) input.focus();
      showOver();
    }
  }

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    submit();
  });
  input.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      submit();
    }
  });
  setState(adventure.state);

  const node = el('section', { class: 'card ooc', 'aria-labelledby': 'ooc-title' },
    el('div', { class: 'ooc-head' }, el('h2', { id: 'ooc-title' }, t('ooc.title'))),
    el('p', { class: 'hint' }, t('ooc.hint')),
    log,
    errors,
    form,
    keptBox);
  return { node, append, show, setState, setLive, disable };
}
