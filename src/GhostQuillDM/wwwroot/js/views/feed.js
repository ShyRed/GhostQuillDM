import { api, ApiError } from '../api.js';
import { el, message } from '../dom.js';
import { errorText, formatTime, t } from '../i18n.js';

const MAX_OOC_LENGTH = 2000;
const RETRY_MIN_MS = 1000;
const RETRY_MAX_MS = 30000;

/** The adventure feed (docs/spec.md §8): the story (from #8) and the OOC chat panel, live over the adventure's stream. */
export async function feedView(app, id) {
  const adventure = await api('GET', `/api/adventures/${id}`);
  const chat = oocPanel(app, adventure);

  const head = el('div', { class: 'page-head' },
    el('div', {},
      el('h1', {}, adventure.title),
      el('div', { class: 'adventure-meta' },
        el('span', { class: 'badge badge-state' }, t(`adventures.state.${adventure.state}`)),
        el('span', {}, t('adventures.hostedBy', { name: adventure.host.username })))),
    el('a', { class: 'btn', href: `#/adventures/${id}` }, t('feed.details')));

  const story = el('section', { class: 'card story', 'aria-labelledby': 'story-title' },
    el('h2', { id: 'story-title' }, t('feed.storyTitle')),
    el('p', { class: 'muted story-placeholder' }, t('feed.storyPending')));

  const view = el('div', { class: 'stack' }, head, el('div', { class: 'feed-layout' }, story, chat.node));
  view.cleanup = chat.stop;
  return view;
}

/**
 * The OOC chat. It follows the adventure's stream and keeps the id of the last event it showed: the browser sends it as
 * Last-Event-ID when it reconnects by itself, and a new connection after the browser gave up passes it as ?after=.
 */
function oocPanel(app, adventure) {
  const id = adventure.id;
  let source = null;
  let lastId = 0;
  let retryTimer = null;
  let retryDelay = RETRY_MIN_MS;
  let stopped = false;
  let waitingForSlot = false;

  const status = el('span', { class: 'conn', role: 'status' });
  const empty = el('li', { class: 'ooc-empty muted' }, t('ooc.none'));
  const list = el('ol', { class: 'ooc-list', 'aria-live': 'polite', 'aria-label': t('ooc.title') }, empty);
  const errors = el('div');
  const input = el('textarea', { name: 'text', rows: 2, maxlength: MAX_OOC_LENGTH, placeholder: t('ooc.placeholder'),
    'aria-label': t('ooc.placeholder') });
  const send = el('button', { type: 'submit', class: 'btn btn-primary' }, t('ooc.send'));
  const form = el('form', { class: 'ooc-form', novalidate: true },
    input, send, el('small', { class: 'hint' }, t('ooc.sendHint')));
  const finished = adventure.state === 'finished';
  if (finished) {
    form.replaceChildren(el('p', { class: 'muted' }, t('ooc.finished')));
  }

  function setStatus(state) {
    status.className = `conn conn-${state}`;
    status.textContent = t(`ooc.status.${state}`);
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

  const streamUrl = () => `/api/adventures/${id}/events${lastId ? `?after=${lastId}` : ''}`;

  function connect() {
    if (stopped) return;
    setStatus('connecting');
    source = new EventSource(streamUrl());
    source.addEventListener('open', () => {
      setStatus('live');
      retryDelay = RETRY_MIN_MS;
      if (waitingForSlot) {
        waitingForSlot = false;
        errors.replaceChildren();
      }
    });
    // The server no longer knows our position (its database was restored): drop what we show; the whole feed follows.
    source.addEventListener('reset', () => {
      lastId = 0;
      list.replaceChildren(empty);
    });
    source.addEventListener('ooc', (event) => {
      const eventId = Number(event.lastEventId);
      if (eventId <= lastId) return;
      lastId = eventId;
      append(JSON.parse(event.data));
    });
    source.addEventListener('error', () => {
      if (stopped) return;
      // CONNECTING: the browser reconnects by itself, sending Last-Event-ID.
      if (source.readyState === EventSource.CONNECTING) {
        setStatus('reconnecting');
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
      errors.replaceChildren(message('info', errorText(result.code)));
      retryLater();
    } else {
      // Reachable again, or a proxy error during a restart: try again later.
      retryLater();
    }
  }

  function fail(state, text) {
    stop();
    setStatus(state);
    errors.replaceChildren(message('error', text));
    input.disabled = true;
    send.disabled = true;
  }

  function retryLater() {
    if (stopped) return;
    setStatus('reconnecting');
    retryTimer = setTimeout(connect, retryDelay);
    retryDelay = Math.min(retryDelay * 2, RETRY_MAX_MS);
  }

  function stop() {
    stopped = true;
    clearTimeout(retryTimer);
    source?.close();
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

  const node = el('section', { class: 'card ooc', 'aria-labelledby': 'ooc-title' },
    el('div', { class: 'ooc-head' }, el('h2', { id: 'ooc-title' }, t('ooc.title')), status),
    el('p', { class: 'hint' }, t('ooc.hint')),
    list,
    errors,
    form);
  connect();
  return { node, stop };
}
