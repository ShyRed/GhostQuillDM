import { api, ApiError } from '../api.js';
import { el, message } from '../dom.js';
import { errorText, formatTime, t } from '../i18n.js';
import { renderMarkdown } from '../markdown.js';

const MAX_OOC_LENGTH = 2000;
const RETRY_MIN_MS = 1000;
const RETRY_MAX_MS = 30000;
// Persisted feed events carry an id; the browser keeps the last one for events without, so only these may be checked against it.
const PERSISTED = ['ooc', 'adventure_state', 'dm_turn'];
const LIVE = ['dm_turn_snapshot', 'dm_turn_delta'];

/** The adventure feed (docs/spec.md §8): the story and the OOC chat panel, live over the adventure's one stream. */
export async function feedView(app, id) {
  const adventure = await api('GET', `/api/adventures/${id}`);
  const stateBadge = el('span', { class: 'badge badge-state' }, t(`adventures.state.${adventure.state}`));
  const status = el('span', { class: 'conn', role: 'status' });
  const errors = el('div');
  const story = storyPanel(adventure);
  const chat = oocPanel(app, adventure);

  const head = el('div', { class: 'page-head' },
    el('div', {},
      el('h1', {}, adventure.title),
      el('div', { class: 'adventure-meta' },
        stateBadge,
        el('span', {}, t('adventures.hostedBy', { name: adventure.host.username })),
        status)),
    el('a', { class: 'btn', href: `#/adventures/${id}` }, t('feed.details')));

  const connection = feedConnection(app, id, {
    status(state) {
      status.className = `conn conn-${state}`;
      status.textContent = t(`ooc.status.${state}`);
    },
    reset() {
      story.reset();
      chat.reset();
    },
    event(type, data) {
      if (type === 'ooc') chat.append(data);
      else story.handle(type, data);
      if (type === 'adventure_state') {
        stateBadge.textContent = t(`adventures.state.${data.state}`);
        chat.setState(data.state);
      }
    },
    failed(text) {
      errors.replaceChildren(message('error', text));
      chat.disable();
    },
    info(text) {
      errors.replaceChildren(text ? message('info', text) : '');
    },
  });

  const view = el('div', { class: 'stack' }, head, errors, el('div', { class: 'feed-layout' }, story.node, chat.node));
  view.cleanup = connection.stop;
  return view;
}

/**
 * The adventure's stream. It keeps the id of the last persisted event it passed on: the browser sends it as Last-Event-ID when it
 * reconnects by itself, and a new connection after the browser gave up passes it as ?after=.
 */
function feedConnection(app, id, on) {
  let source = null;
  let lastId = 0;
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
    // The server no longer knows our position (its database was restored): drop what we show; the whole feed follows.
    source.addEventListener('reset', () => {
      lastId = 0;
      on.reset();
    });
    for (const type of PERSISTED) {
      source.addEventListener(type, (event) => {
        const eventId = Number(event.lastEventId);
        if (eventId <= lastId) return;
        lastId = eventId;
        on.event(type, JSON.parse(event.data));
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
      diagnose();
    });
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

  async function diagnose() {
    const result = await probe();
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
      retryLater();
    } else {
      // Reachable again, or a proxy error during a restart: try again later.
      retryLater();
    }
  }

  function fail(state, text) {
    stop();
    on.status(state);
    on.failed(text);
  }

  function retryLater() {
    if (stopped) return;
    on.status('reconnecting');
    retryTimer = setTimeout(connect, retryDelay);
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
 * The story: DM turns in the sanitized Markdown subset, the one being written growing live, and the adventure's state changes.
 * A round's DM turn shows its newest attempt; the finished text replaces whatever was streamed for it.
 */
function storyPanel(adventure) {
  const isHost = adventure.role === 'host';
  let state = adventure.state;
  /** roundId → { attempt, final, body } */
  const turns = new Map();

  const placeholder = el('p', { class: 'muted story-placeholder' });
  const preparing = el('p', { class: 'story-preparing', role: 'status' }, t('story.preparing'));
  const list = el('div', { class: 'story-list' });
  const node = el('section', { class: 'card story', 'aria-labelledby': 'story-title' },
    el('h2', { id: 'story-title' }, t('feed.storyTitle')),
    list, preparing, placeholder);

  function hasTurn() {
    return [...turns.values()].some((turn) => turn.text !== '');
  }

  function refresh() {
    const playing = state === 'active' || state === 'paused';
    preparing.hidden = !(playing && !hasTurn());
    placeholder.hidden = list.childElementCount > 0 || playing;
    placeholder.textContent = t('feed.storyPending');
  }

  function keepScrolled(change) {
    const nearBottom = window.innerHeight + window.scrollY >= document.body.scrollHeight - 80;
    change();
    if (nearBottom) node.scrollIntoView({ block: 'end' });
  }

  function turnFor(data) {
    let turn = turns.get(data.roundId);
    if (!turn) {
      const body = el('div', { class: 'turn-body' });
      const title = data.round === 0 ? t('story.opening') : t('story.round', { number: data.round });
      list.append(el('article', { class: 'turn', 'aria-label': title }, el('h3', { class: 'turn-title' }, title), body));
      turn = { attempt: 0, final: false, text: '', body, frame: 0 };
      turns.set(data.roundId, turn);
    }
    return turn;
  }

  function show(turn, data, text, final) {
    turn.attempt = data.attempt;
    turn.final = final;
    turn.text = text;
    turn.body.classList.toggle('streaming', !final);
    // Streamed text is drawn at most once per frame, however fast pieces arrive; the final text at once.
    cancelAnimationFrame(turn.frame);
    if (final) {
      turn.body.replaceChildren(renderMarkdown(text));
      return;
    }
    turn.frame = requestAnimationFrame(() => keepScrolled(() => turn.body.replaceChildren(renderMarkdown(turn.text))));
  }

  /** Streamed text of an attempt that will never finish (a failed or dropped turn) disappears. */
  function dropUnfinished() {
    for (const [roundId, turn] of turns) {
      if (turn.final) continue;
      cancelAnimationFrame(turn.frame);
      turn.body.closest('.turn').remove();
      turns.delete(roundId);
    }
  }

  function stateLine(data) {
    const key = data.failure ? 'story.startFailed' : `story.state.${data.state}`;
    const reason = data.failure ? errorText(data.failure.error) : '';
    const text = t(key, { reason });
    const hint = data.failure ? t(isHost ? 'story.startFailedHost' : 'story.startFailedPlayer') : null;
    list.append(el('p', { class: data.failure ? 'story-event story-event-error' : 'story-event' },
      el('span', {}, text), hint ? el('span', { class: 'muted' }, ` ${hint}`) : null,
      el('time', { datetime: data.at }, ` · ${formatTime(data.at)}`)));
  }

  function handle(type, data) {
    keepScrolled(() => {
      if (type === 'adventure_state') {
        state = data.state;
        if (state === 'setup' || state === 'finished') dropUnfinished();
        stateLine(data);
      } else if (type === 'dm_turn') {
        const turn = turnFor(data);
        if (!(turn.final && turn.attempt >= data.attempt)) show(turn, data, data.text, true);
      } else {
        const turn = turnFor(data);
        // Live text of an attempt already shown in final form, or older than the one shown, is stale.
        if (turn.attempt > data.attempt || (turn.final && turn.attempt >= data.attempt)) return;
        const text = type === 'dm_turn_delta' && turn.attempt === data.attempt ? turn.text + data.text : data.text;
        show(turn, data, text, false);
      }
      refresh();
    });
  }

  function reset() {
    turns.clear();
    list.replaceChildren();
    state = adventure.state;
    refresh();
  }

  refresh();
  return { node, handle, reset };
}

/** The OOC chat; the DM never sees it. Its messages come in through the adventure's stream. */
function oocPanel(app, adventure) {
  const id = adventure.id;
  const empty = el('li', { class: 'ooc-empty muted' }, t('ooc.none'));
  const list = el('ol', { class: 'ooc-list', 'aria-live': 'polite', 'aria-label': t('ooc.title') }, empty);
  const errors = el('div');
  const input = el('textarea', { name: 'text', rows: 2, maxlength: MAX_OOC_LENGTH, placeholder: t('ooc.placeholder'),
    'aria-label': t('ooc.placeholder') });
  const send = el('button', { type: 'submit', class: 'btn btn-primary' }, t('ooc.send'));
  const form = el('form', { class: 'ooc-form', novalidate: true },
    input, send, el('small', { class: 'hint' }, t('ooc.sendHint')));

  function setState(state) {
    if (state === 'finished') form.replaceChildren(el('p', { class: 'muted' }, t('ooc.finished')));
  }

  function append(ooc) {
    const nearBottom = list.scrollHeight - list.scrollTop - list.clientHeight < 48;
    empty.remove();
    list.append(el('li', { class: ooc.authorId === app.me.id ? 'ooc-message own' : 'ooc-message' },
      el('div', { class: 'ooc-meta' },
        el('strong', {}, ooc.author),
        el('time', { datetime: ooc.at }, formatTime(ooc.at))),
      el('p', { class: 'ooc-text' }, ooc.text)));
    if (nearBottom) list.scrollTop = list.scrollHeight;
  }

  function reset() {
    list.replaceChildren(empty);
  }

  function disable() {
    input.disabled = true;
    send.disabled = true;
  }

  async function submit() {
    const text = input.value;
    if (text.trim() === '' || send.disabled) return;
    send.disabled = true;
    errors.replaceChildren();
    try {
      // The message comes back through the stream, like everyone else's.
      await api('POST', `/api/adventures/${id}/ooc`, { text });
      input.value = '';
    } catch (error) {
      errors.replaceChildren(message('error', errorText(error.code)));
    } finally {
      send.disabled = input.disabled;
      input.focus();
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
    list,
    errors,
    form);
  return { node, append, reset, setState, disable };
}
