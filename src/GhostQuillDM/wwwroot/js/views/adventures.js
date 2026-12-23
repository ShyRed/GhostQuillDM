import { api, FALLBACK } from '../api.js';
import { deadlineForm, deadlineLine, formatDuration } from '../deadline.js';
import { announce, confirmButton, el, field, message } from '../dom.js';
import { draftNewer, draftOpen, dropIfGone, hasDraft, keepDraft, settleDrafts, settleDraftsByList, tellNote, waitingDraft, whileShown } from '../drafts.js';
import { errorText, formatDate, formatNumber, language, t } from '../i18n.js';
import { renderMarkdown } from '../markdown.js';
import { fetchList, notificationState, setNotifications, watchList } from '../notify.js';
import { charactersPanel, settleCharacterDrafts, signed } from './characters.js';
import { failedJobsSection } from './jobs.js';
import { rebuildButton } from './memory.js';
import { usageDetails, usageFacts, usageLoader } from './usage.js';

const LANGUAGES = ['de', 'en'];

function badge(kind, text) {
  return el('span', { class: `badge badge-${kind}` }, text);
}

function roleBadge(role) {
  return badge(role === 'requested' ? 'pending' : 'active', t(`adventures.role.${role}`));
}

/**
 * What an adventure waits for from this user (#28), as badges with text: their turn (a link to the feed), and for the host a failed DM turn
 * to retry or a deadline that passed with nobody acting. Join requests keep their own badge in the meta line.
 */
function attentionBadges(a) {
  const needs = (a.needs ?? []).filter((need) => need !== 'join_requests');
  if (!a.yourTurn && needs.length === 0) return null;
  const feed = `#/adventures/${a.id}/feed`;
  return el('div', { class: 'adventure-attention' },
    a.yourTurn ? el('a', { class: 'badge badge-turn', href: feed }, t('adventures.yourTurn')) : null,
    needs.map((need) => el('a', { class: 'badge badge-needs', href: need === 'retry' ? feed : `#/adventures/${a.id}` },
      t(`adventures.needs.${need}`))));
}

export function adventureList(adventures) {
  if (adventures.length === 0) return el('p', { class: 'muted' }, t('adventures.none'));
  return el('ul', { class: 'adventure-list' }, adventures.map((a) => {
    const meta = el('div', { class: 'adventure-meta' },
      roleBadge(a.role),
      badge('state', t(`adventures.state.${a.state}`)),
      el('span', {}, t(`adventures.language.${a.language}`)),
      el('span', {}, t('adventures.players', { count: a.playerCount, max: a.maxPlayers })),
      a.role !== 'host' ? el('span', {}, t('adventures.hostedBy', { name: a.hostName })) : null,
      a.joinRequestCount ? badge('pending', t('adventures.requestsWaiting', { count: a.joinRequestCount })) : null,
      // Informational only: the window closes by itself with the next round's first action.
      a.editWindow ? el('span', { class: 'edit-window-note' }, t('adventures.editWindow')) : null);
    const title = a.role === 'requested'
      ? el('span', { class: 'adventure-title' }, a.title)
      : el('a', { class: 'adventure-title', href: `#/adventures/${a.id}` }, a.title);
    const wanted = a.yourTurn || (a.needs ?? []).length > 0;
    return el('li', { class: wanted ? 'card adventure-item wanted' : 'card adventure-item' }, title, attentionBadges(a), meta,
      a.role === 'requested' ? el('small', { class: 'hint' }, t('adventures.waitingHint')) : null);
  }));
}

/**
 * The opt-in to browser notifications, remembered in this browser for this user; the browser asks for permission only from this toggle
 * (#28). It says when the browser blocks notifications, cannot show them, or keeps no site data to remember the choice.
 */
export function notificationToggle() {
  const box = el('input', { type: 'checkbox', name: 'notifications' });
  const note = el('div');
  const NOTES = { denied: 'notify.denied', unsupported: 'notify.unsupported', unsaved: 'notify.unsaved' };
  function show(state) {
    box.checked = state === 'on';
    box.disabled = state === 'unsupported';
    note.replaceChildren(NOTES[state] ? message('info', t(NOTES[state])) : '');
  }
  show(notificationState());
  box.addEventListener('change', async () => {
    box.disabled = true;
    let state;
    try {
      state = await setNotifications(box.checked);
    } catch {
      // e.g. an older browser whose permission request fails: show where things stand.
      state = notificationState();
    }
    show(state);
    if (NOTES[state]) announce(t(NOTES[state]));
  });
  return el('div', { class: 'notify-toggle' },
    el('label', { class: 'check' }, box, el('span', {}, t('notify.toggle'))),
    el('small', { class: 'hint' }, t('notify.hint')),
    note);
}

/**
 * Home: the adventures the user hosts, plays in, or waits to join, with what waits for them (#28). The list comes from the notifications'
 * copy of it (notify.js), which is asked for every minute while it is shown and when the user comes back to the tab; an older answer
 * arriving late never replaces a newer one.
 */
export async function adventureListView(app) {
  const holder = el('div');
  const unwatch = watchList((adventures) => holder.replaceChildren(adventureList(adventures)));
  try {
    settleDraftsByList(await fetchList());
  } catch (error) {
    unwatch();
    throw error;
  }
  let fetchedAt = Date.now();

  async function refresh() {
    // Coming back fires both focus and visibilitychange: one request is enough.
    if (document.visibilityState !== 'visible' || Date.now() - fetchedAt < 2000) return;
    fetchedAt = Date.now();
    try {
      await fetchList();
    } catch {
      // Keep showing the last list; the next refresh tries again.
    }
  }
  document.addEventListener('visibilitychange', refresh);
  window.addEventListener('focus', refresh);

  const view = el('div', { class: 'stack' },
    el('div', { class: 'page-head' },
      el('div', {},
        el('h1', {}, t('adventures.title')),
        el('p', { class: 'muted' }, t('home.title', { name: app.me.username }))),
      el('div', { class: 'actions' },
        el('a', { class: 'btn btn-primary', href: '#/adventures/new' }, t('adventures.new')),
        el('a', { class: 'btn', href: '#/join' }, t('adventures.join')))),
    holder,
    notificationToggle());
  view.cleanup = () => {
    unwatch();
    document.removeEventListener('visibilitychange', refresh);
    window.removeEventListener('focus', refresh);
  };
  return view;
}

/** Step one of Setup: title and the adventure language, which cannot change later. */
export function newAdventureView() {
  const status = el('div');
  const title = el('input', { name: 'title', required: true, maxlength: 80 });
  const lang = el('select', { name: 'language' },
    LANGUAGES.map((code) => el('option', { value: code, selected: code === language() }, t(`adventures.language.${code}`))));
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('adventures.create'));
  const form = el('form', { class: 'card narrow', novalidate: true },
    el('h1', {}, t('adventures.new')),
    field(t('adventures.field.title'), title),
    field(t('adventures.field.language'), lang, t('adventures.languageFixedHint')),
    status);
  const draft = keepDraft(form, 'new-adventure', {
    saved: { title: '', language: language() },
    read: () => ({ title: title.value, language: lang.value }),
    write: (values) => {
      title.value = values.title;
      lang.value = LANGUAGES.includes(values.language) ? values.language : language();
    },
  });
  form.append(draft.note, el('div', { class: 'actions' }, submit, el('a', { class: 'btn', href: '#/' }, t('common.back'))));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    submit.disabled = true;
    status.replaceChildren();
    try {
      const saved = await draft.save(async (values) => {
        const adventure = await api('POST', '/api/adventures', values);
        location.hash = `#/adventures/${adventure.id}`;
      });
      // Still being created, from this page before it was rebuilt; if that fails, the user can try again.
      if (!saved) submit.disabled = false;
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
      submit.disabled = false;
    }
  });
  setTimeout(() => title.focus()); // after the router has attached the view
  return form;
}

/** Join by invite code: creates a request the host approves. */
export function joinView() {
  const status = el('div');
  const code = el('input', { name: 'code', required: true, maxlength: 16, autocomplete: 'off', autocapitalize: 'characters',
    spellcheck: 'false', placeholder: 'ABCD-EFGH', class: 'code-input' });
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('adventures.joinSubmit'));
  const form = el('form', { class: 'card narrow', novalidate: true },
    el('h1', {}, t('adventures.join')),
    el('p', { class: 'muted' }, t('adventures.joinIntro')),
    field(t('adventures.field.code'), code),
    status,
    el('div', { class: 'actions' }, submit, el('a', { class: 'btn', href: '#/' }, t('common.cancel'))));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    submit.disabled = true;
    status.replaceChildren();
    try {
      const result = await api('POST', '/api/adventures/join', { code: code.value });
      status.replaceChildren(message('success', t('adventures.joinRequested', { title: result.title })));
      code.value = '';
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    } finally {
      submit.disabled = false;
    }
  });
  setTimeout(() => code.focus());
  return form;
}

/**
 * One adventure in Setup: the host configures and manages players; players see the settings. `reopenBible` is for a rebuild of the page while the
 * host was editing the campaign bible.
 */
export async function adventureView(app, id, { reopenBible = false } = {}) {
  const [adventure, providers, characters, round] = await Promise.all([
    api('GET', `/api/adventures/${id}`),
    api('GET', '/api/adventures/providers'),
    api('GET', `/api/adventures/${id}/characters`),
    api('GET', `/api/adventures/${id}/round`),
  ]).catch(dropIfGone(`${id}/`));
  // The newest written DM turn: round 1 opens with the opening.
  settleDrafts({ ...adventure, turn: round.round > 0 || round.phase === 'done' ? round.round : null });
  settleCharacterDrafts(id, characters, app.me);
  const isHost = adventure.role === 'host';
  const root = el('div', { class: 'stack' });
  const status = el('div');

  async function reload(note, kind = 'success') {
    const fresh = await adventureView(app, id, { reopenBible: draftOpen(`${id}/bible`) && root.querySelector('.bible-form') !== null });
    root.replaceWith(fresh);
    if (note) fresh.querySelector('[data-status]')?.replaceChildren(message(kind, note));
  }

  async function run(action, note) {
    status.replaceChildren();
    try {
      await action();
      await reload(note);
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  }

  const head = el('div', { class: 'page-head' },
    el('div', {},
      el('h1', {}, adventure.title),
      el('div', { class: 'adventure-meta' },
        roleBadge(adventure.role),
        badge('state', t(`adventures.state.${adventure.state}`)),
        el('span', {}, t(`adventures.language.${adventure.language}`)),
        el('span', {}, t('adventures.hostedBy', { name: adventure.host.username })))),
    el('div', { class: 'actions' },
      el('a', { class: 'btn btn-primary', href: `#/adventures/${id}/feed` }, t('feed.open')),
      adventure.state === 'setup' ? null : el('a', { class: 'btn', href: `#/adventures/${id}/codex` }, t('codex.open')),
      el('a', { class: 'btn', href: '#/' }, t('adventures.back'))));

  const settings = isHost && adventure.state === 'setup' ? settingsForm(adventure, providers, reload) : null;
  status.dataset.status = '';
  root.append(head, status);
  if (hasDraft(`${id}/settings`) && isHost && adventure.state === 'setup') root.append(settingsWaiting(id, () => settings.show()));
  // Your turn: the player phase is open and this user's character has not acted yet.
  // Fields without a value are left out of the JSON, so a user without a character has myCharacterId undefined.
  if (adventure.state === 'active' && round.phase === 'players' && round.myCharacterId != null && !round.myAction) {
    root.append(el('p', { class: 'msg msg-info your-turn-hint', role: 'status' },
      el('strong', {}, t('phase.yourTurn')), ' ',
      el('a', { href: `#/adventures/${id}/feed` }, t('phase.goWrite', { number: round.round }))));
  }
  // After a failed opening the bible is kept for the next start, so the host can read and edit it in Setup too.
  const bible = isHost && (adventure.state !== 'setup' || adventure.startFailure?.stage === 'opening') ? biblePanel(adventure, reopenBible) : null;
  const finished = adventure.state === 'finished';
  // A finished adventure is read-only: taking its story along is what is left to do, so the export comes first.
  if (isHost && finished) root.append(exportPanel(adventure));
  if (isHost) {
    if (!finished) root.append(contextWarning(id));
    root.append(hostControls(adventure, characters, run, status, providers, [settings, bible], reload), usagePanel(id));
    if (!finished) root.append(deadlinePanel(adventure, round, run));
    if (!finished && adventure.state !== 'setup') root.append(chapterPanel(id));
    if (bible) root.append(bible.section);
    if (!finished) root.append(invitePanel(adventure, run), requestsPanel(adventure, run));
  }
  if (!isHost && !finished) root.append(deadlinePanel(adventure, round, null));
  root.append(charactersPanel(adventure, characters, app.me, run), playersPanel(adventure, characters, run, status));
  root.append(settings?.form ?? settingsSummary(adventure, providers));
  if (isHost) {
    if (!finished) root.append(exportPanel(adventure));
    root.append(el('section', { class: 'card danger-zone' },
      el('h2', {}, t('adventures.deleteTitle')),
      el('p', { class: 'muted' }, t('adventures.deleteHint')),
      confirmButton(t('adventures.delete'), t('common.confirmDelete'), async () => {
        try {
          await api('DELETE', `/api/adventures/${id}`);
          location.hash = '#/';
        } catch (error) {
          status.replaceChildren(message('error', errorText(error.code)));
        }
      })));
  }
  return root;
}

// The object URL of the newest export handed to the browser. iOS Safari reads it only once the user confirms the download, so it is revoked a
// minute later, or when the next export starts, whichever comes first.
const KEEP_EXPORT_MS = 60_000;
let handedOver = null;

function revokeExport() {
  if (!handedOver) return;
  clearTimeout(handedOver.timer);
  URL.revokeObjectURL(handedOver.href);
  handedOver = null;
}

/** The file name a download's Content-Disposition gives: its UTF-8 filename* if there is one, else its filename. */
function downloadName(disposition) {
  const star = /filename\*=UTF-8''([^;]+)/i.exec(disposition ?? '');
  if (star) {
    try { return decodeURIComponent(star[1]); } catch { /* the plain name below */ }
  }
  return /filename="?([^";]+)"?/i.exec(disposition ?? '')?.[1] ?? 'export';
}

/**
 * Downloads an export (#26): the file is fetched first, so a refusal (the session ended, the adventure was deleted, the user is no longer its host)
 * is said in `note` in the UI language rather than saved as a file of error JSON; the file itself is handed to the browser under the name the
 * server gave it.
 */
export async function saveExport(url, note) {
  note.replaceChildren();
  revokeExport();
  let response;
  try {
    response = await fetch(url, { credentials: 'same-origin' });
  } catch {
    note.replaceChildren(message('error', errorText('network')));
    return;
  }
  if (!response.ok) {
    const isJson = (response.headers.get('content-type') || '').includes('json');
    const data = isJson ? await response.json().catch(() => null) : null;
    note.replaceChildren(message('error', errorText(data?.error ?? FALLBACK[response.status] ?? 'server_error')));
    return;
  }
  const href = URL.createObjectURL(await response.blob());
  const link = el('a', { href, download: downloadName(response.headers.get('content-disposition')) });
  document.body.append(link);
  link.click();
  link.remove();
  handedOver = { href, timer: setTimeout(revokeExport, KEEP_EXPORT_MS) };
}

/** A click that asks for something of its own (a new tab or window, the context menu's save): left to the browser, as for any link. */
const ownClick = (event) => event.button !== 0 || ['ctrlKey', 'metaKey', 'shiftKey', 'altKey'].some((key) => event[key]);

/**
 * A link to an export: it works as a plain download (a long press, a modified click), and a plain click fetches it first to say why when it is
 * refused; a second click while that runs does nothing.
 */
function exportLink(className, href, label, note) {
  let running = false;
  return el('a', {
    class: className, href, download: true,
    onclick: async (event) => {
      if (ownClick(event)) return;
      event.preventDefault();
      if (running) return;
      running = true;
      try {
        await saveExport(href, note);
      } finally {
        running = false;
      }
    },
  }, label);
}

/**
 * The host's export (#26, ADR-0031): the story as Markdown, which holds only what the players saw, and all of the adventure's data as JSON, which
 * holds everything, the campaign bible and every secret included (so the hint says so to a host who stays surprised). In any state; once the
 * adventure is finished the card stands first and the story is the primary download.
 */
export function exportPanel(adventure) {
  const finished = adventure.state === 'finished';
  const base = `/api/adventures/${adventure.id}/export`;
  const note = el('div', { 'aria-live': 'polite' });
  return el('section', { class: finished ? 'card export-panel export-finished' : 'card export-panel' },
    el('h2', {}, t('export.title')),
    el('p', { class: 'muted' }, t(finished ? 'export.finishedIntro' : 'export.intro')),
    el('div', { class: 'actions' },
      exportLink(finished ? 'btn btn-primary' : 'btn', `${base}/markdown`, t('export.story'), note),
      exportLink('btn', `${base}/json`, t('export.data'), note)),
    el('small', { class: 'hint' }, t('export.hint')),
    note);
}

/**
 * The host's controls for the adventure's life: start it from Setup (the DM writes the campaign bible, then the opening), pause and
 * resume it, and finish it for good. Starting asks first when one of the `parts` it depends on, the settings and the campaign bible (null when
 * there is none to edit), has unsaved changes: most settings are fixed afterwards, and the opening is written from the bible.
 */
function hostControls(adventure, characters, run, status, providers, parts, reload) {
  const id = adventure.id;
  const action = (name) => () => api('POST', `/api/adventures/${id}/${name}`);
  const section = el('section', { class: 'card host-controls' }, el('h2', {}, t('lifecycle.title')));
  if (adventure.state === 'setup') {
    const ready = adventure.providerId !== null && characters.some((c) => c.player);
    const start = el('button', { type: 'button', class: 'btn btn-primary' },
      adventure.startFailure ? t('lifecycle.startAgain') : t('lifecycle.start'));
    const unsaved = el('div', { role: 'alert' });
    // `saved`: the settings were just saved, so a refused start shows them as they are now.
    const begin = async (saved) => {
      start.disabled = true;
      status.replaceChildren();
      asked = '';
      unsaved.replaceChildren();
      try {
        await api('POST', `/api/adventures/${id}/start`);
        location.hash = `#/adventures/${id}/feed`;
      } catch (error) {
        if (saved) await reload(errorText(error.code), 'error').catch(() => {});
        status.replaceChildren(message('error', errorText(error.code)));
        start.disabled = false;
      }
    };
    const changed = () => parts.filter((part) => part && hasDraft(part.key));
    const saveAndStart = async () => {
      let saved = false;
      for (const part of changed()) {
        // A newer saved version is replaced only from its own form, which says so.
        if (draftNewer(part.key) || !(await part.save())) {
          await part.show(saved ? t('lifecycle.savedNotStarted') : null);
          return;
        }
        saved = true;
      }
      await begin(true);
    };
    let asked = '';
    // Asks about what is unsaved now; the question goes with the changes.
    const ask = () => {
      const about = changed();
      const keys = about.map((part) => part.key).join();
      if (keys === asked) return;
      asked = keys;
      unsaved.replaceChildren(about.length === 0 ? '' : el('div', { class: 'msg msg-info draft-note' },
        el('div', {}, about.map((part) => el('p', {}, t(part.question)))),
        el('button', { type: 'button', class: 'btn btn-small btn-primary', onclick: saveAndStart }, t('lifecycle.saveAndStart')),
        el('button', { type: 'button', class: 'btn btn-small', onclick: () => begin(false) }, t('lifecycle.startWithout'))));
    };
    start.addEventListener('click', () => {
      if (changed().length === 0) {
        begin(false);
        return;
      }
      asked = '';
      ask();
      whileShown(unsaved, () => { if (asked) ask(); });
    });
    section.append(
      el('p', { class: 'muted' }, t('lifecycle.startHint')),
      adventure.startFailure
        ? message('error', t('lifecycle.startFailed', { reason: errorText(adventure.startFailure.error) }))
        : '',
      ready ? '' : el('small', { class: 'hint' }, t('lifecycle.notReady')),
      el('div', { class: 'actions' }, start),
      unsaved);
    return section;
  }
  if (adventure.state === 'finished') {
    section.append(el('p', { class: 'muted' }, t('lifecycle.finishedHint')));
    return section;
  }
  const paused = adventure.state === 'paused';
  // The provider is the one setting the host may change after the start, e.g. when an admin deleted the one in use.
  const provider = el('select', { name: 'providerId', 'aria-label': t('adventures.field.provider') },
    adventure.providerId == null ? el('option', { value: '', selected: true }, t('adventures.noProvider')) : null,
    providers.map((p) => el('option', { value: p.id, selected: p.id === adventure.providerId }, p.name)));
  const providerForm = el('form', { class: 'inline-form provider-form', novalidate: true },
    field(t('adventures.field.provider'), provider, t('lifecycle.providerHint')),
    el('button', { type: 'submit', class: 'btn' }, t('common.save')));
  providerForm.addEventListener('submit', (event) => {
    event.preventDefault();
    run(() => api('PUT', `/api/adventures/${id}/provider`, { providerId: provider.value ? Number(provider.value) : null }),
      t('lifecycle.providerSaved'));
  });
  section.append(
    el('p', { class: 'muted' }, t(paused ? 'lifecycle.pausedHint' : 'lifecycle.activeHint')),
    providerForm,
    el('div', { class: 'actions' },
      paused
        ? el('button', { type: 'button', class: 'btn btn-primary', onclick: () => run(action('resume'), t('lifecycle.resumed')) }, t('lifecycle.resume'))
        : el('button', { type: 'button', class: 'btn', onclick: () => run(action('pause'), t('lifecycle.pausedNote')) }, t('lifecycle.pause')),
      confirmButton(t('lifecycle.finish'), t('lifecycle.confirmFinish'), () => run(action('finish'), t('lifecycle.finishedNote')))));
  return section;
}

/**
 * The host's view of the adventure's token totals: numbers only, never the prompts or calls behind them (#29, ADR-0020). Only the host
 * may read them (players get 403), so only the host asks. The card fills itself, so the rest of the page neither waits for the request
 * nor breaks when it fails.
 */
/**
 * The host's early warning (#19): when this adventure, as it is (its settings, characters and NPCs, its bible at its full share), needs more context
 * than its provider has, every DM turn would fail as "context too small". Loads on its own; a failure leaves the page as it is.
 */
export function contextWarning(id) {
  const host = el('div', { 'aria-live': 'polite' });
  api('GET', `/api/adventures/${id}/dm-context`).then((check) => {
    if (check.tooSmall) {
      host.replaceChildren(message('error', t('adventures.contextTooSmall', { size: formatNumber(check.contextSize), minimum: formatNumber(check.minimum) })));
    } else if (check.cramped) {
      host.replaceChildren(message('info', t('adventures.contextCramped', { size: formatNumber(check.contextSize), limit: formatNumber(check.readLimit) })));
    }
  }).catch(() => {});
  return host;
}

function usagePanel(id) {
  const usage = usageLoader(() => api('GET', `/api/adventures/${id}/usage`), usageFacts);
  usage.refresh();
  return el('section', { class: 'card usage-panel' },
    el('h2', {}, t('usage.title')),
    el('p', { class: 'muted' }, t('usage.hostHint')),
    usage.node);
}

/**
 * The turn deadline (#12): the host's setting, which they may change in Setup, Active and Paused (run is null for players, who only see
 * it), and the time left in the round's player phase, counting down live.
 */
function deadlinePanel(adventure, round, run) {
  // The page has no feed: when the countdown reaches zero, and every minute, it asks for the round again (the turn may have started, or the
  // deadline found nobody acting), until the page is left.
  const refresh = async () => {
    if (!section.isConnected) return;
    try {
      line.update((await api('GET', `/api/adventures/${adventure.id}/round`)).deadline ?? null);
    } catch {
      // Keep what is shown; the next refresh tries again.
    }
  };
  const line = deadlineLine(() => setTimeout(refresh, 2000));
  const section = el('section', { class: 'card deadline-panel' },
    el('h2', {}, t('deadline.title')),
    el('p', { class: 'muted' }, adventure.turnDeadlineSeconds == null
      ? t('deadline.noneHint')
      : t('deadline.setHint', { duration: formatDuration(adventure.turnDeadlineSeconds) })),
    line.node,
    run ? deadlineForm(adventure, run) : null);
  line.update(adventure.state === 'setup' ? null : round.deadline ?? null);
  if (adventure.state !== 'setup') {
    const poll = setInterval(() => (section.isConnected ? refresh() : clearInterval(poll)), 60_000);
  }
  return section;
}

/**
 * The host's chapter control (#21, ADR-0027): the open chapter (its number, where it began, its rounds so far) and "end chapter", which closes it
 * with the next round to become final; the summary and the synopsis are written in the background then. Players see none of it. The card fills
 * itself, so the rest of the page neither waits for it nor breaks when it fails.
 */
function chapterPanel(id) {
  const body = el('div', { 'aria-live': 'polite' });
  const status = el('div');
  const show = (chapter) => body.replaceChildren(...chapterFacts(chapter, async () => {
    status.replaceChildren();
    try {
      show(await api('POST', `/api/adventures/${id}/chapter/end`));
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  }));
  api('GET', `/api/adventures/${id}/chapter`).then(show).catch((error) => status.replaceChildren(message('error', errorText(error.code))));
  return el('section', { class: 'card chapter-panel' }, el('h2', {}, t('chapter.title')), body, status);
}

/**
 * The open chapter's lines, and "end chapter" (a second click confirms; `end` runs then), or the round the host ended it with, or, while none of its
 * rounds is final yet, that it has just begun (ending it then would make a chapter of one round).
 */
export function chapterFacts(chapter, end) {
  return [
    el('p', {}, t('chapter.open', { number: chapter.number, from: chapter.fromRound, rounds: chapter.rounds })),
    el('p', { class: 'muted' }, t('chapter.hint', { fallback: chapter.fallbackRounds })),
    chapter.endsWith != null
      ? message('info', t('chapter.ending', { round: chapter.endsWith }))
      : chapter.canEnd
        ? el('div', { class: 'actions' }, confirmButton(t('chapter.end'), t('chapter.endConfirm'), end, 'btn'))
        : el('p', { class: 'muted' }, t('chapter.justStarted')),
  ];
}

/**
 * The campaign bible, the DM's secret plan. Hidden until the host asks for it, so a host who plays can stay surprised; nothing is
 * loaded before that. The same goes for unsaved changes to it: the panel only says that there are some, unless the page is rebuilt under the
 * open editor (`reopen`). Returns the `section`, with `save()` (resolves to whether the unsaved changes were saved) and `show()`, which open the
 * editor if need be.
 */
function biblePanel(adventure, reopen) {
  const url = `/api/adventures/${adventure.id}/bible`;
  const key = `${adventure.id}/bible`;
  const body = el('div', { class: 'bible-body' });
  const status = el('div');
  const reveal = el('button', { type: 'button', class: 'btn' }, t('bible.reveal'));
  const waiting = waitingDraft(key, () => load(editNow), { opening: reopen });
  // The open editor's save, if it is open.
  let saveOpen = null;
  const section = el('section', { class: 'card bible' },
    el('h2', {}, t('bible.title')),
    el('p', { class: 'muted' }, t('bible.hint')),
    waiting.node, status, body,
    el('div', { class: 'actions' }, reveal));

  function hide() {
    saveOpen = null;
    body.replaceChildren();
    status.replaceChildren();
    reveal.textContent = t('bible.reveal');
    reveal.onclick = () => load();
    waiting.update();
  }

  /** Asks for the bible and shows it, or opens the editor with it (`then`). */
  async function load(then = show) {
    status.replaceChildren();
    try {
      const bible = await api('GET', url);
      (bible.status === 'done' ? then : show)(bible);
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  }

  function show(bible) {
    saveOpen = null;
    reveal.textContent = t('bible.hide');
    reveal.onclick = hide;
    waiting.update();
    if (bible.status !== 'done') {
      const note = bible.status === 'failed' ? message('error', errorText(bible.error)) : message('info', t(`bible.status.${bible.status}`));
      body.replaceChildren(note, bible.status === 'pending'
        ? el('button', { type: 'button', class: 'btn btn-small', onclick: () => load() }, t('bible.refresh')) : '');
      return;
    }
    const editable = adventure.state !== 'finished';
    body.replaceChildren(
      el('div', { class: 'bible-text' }, renderMarkdown(bible.text)),
      bible.editedAt ? el('small', { class: 'hint' }, t('bible.edited', { date: formatDate(bible.editedAt) })) : '',
      editable ? el('div', { class: 'actions' }, el('button', { type: 'button', class: 'btn btn-small', onclick: () => editNow(bible) }, t('common.edit'))) : '');
  }

  /** Opens the editor for a host who asked for it, not for a rebuild of the page, which leaves the focus alone. */
  function editNow(bible) {
    edit(bible);
    body.querySelector('textarea').focus();
  }

  function edit(bible) {
    reveal.textContent = t('bible.hide');
    reveal.onclick = () => { draft.close(); hide(); };
    const text = el('textarea', { name: 'bible', rows: 16, maxlength: 20000, 'aria-label': t('bible.title') }, bible.text);
    const save = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
    const form = el('form', { class: 'bible-form', novalidate: true },
      text,
      el('small', { class: 'hint' }, t('bible.editHint')));
    const draft = keepDraft(form, key, {
      saved: { text: bible.text },
      read: () => ({ text: text.value }),
      write: (values) => { text.value = values.text; },
      latest: async () => ({ text: (await api('GET', url)).text }),
    });
    form.append(draft.note,
      el('div', { class: 'actions' }, save, el('button', { type: 'button', class: 'btn', onclick: () => { draft.close(); load(); } }, t('common.back'))));
    saveOpen = async () => {
      save.disabled = true;
      status.replaceChildren();
      let saved = null;
      try {
        await draft.save(async (values) => { saved = await api('PUT', url, values); return { text: saved.text }; });
      } catch (error) {
        status.replaceChildren(message('error', errorText(error.code)));
      }
      save.disabled = false;
      return saved;
    };
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      const saved = await saveOpen();
      if (!saved) return;
      show(saved);
      status.replaceChildren(message('success', t('bible.saved')));
    });
    body.replaceChildren(form);
    waiting.hide();
  }

  reveal.onclick = () => load();
  if (reopen) load(edit);
  return {
    section, key, question: 'lifecycle.unsavedBible',
    async save() {
      if (!saveOpen) await load(edit);
      // Opening it may have found a newer version.
      return saveOpen !== null && !draftNewer(key) && (await saveOpen()) !== null;
    },
    /** Leads to the editor, or to the button that opens it if it could not be loaded; `note` says what happened to the rest. */
    async show(note) {
      if (!saveOpen) await load(edit);
      if (note) status.append(message('error', note));
      section.scrollIntoView({ block: 'center' });
      (body.querySelector('textarea') ?? reveal).focus({ preventScroll: true });
    },
  };
}

function invitePanel(adventure, run) {
  const code = el('code', { class: 'invite-code' }, adventure.inviteCode);
  const copy = navigator.clipboard
    ? el('button', { type: 'button', class: 'btn btn-small', onclick: async () => {
      try {
        await navigator.clipboard.writeText(adventure.inviteCode);
        copy.textContent = t('adventures.copied');
        announce(t('adventures.copied'));
      } catch { /* clipboard refused; the code is still visible */ }
    } }, t('adventures.copy'))
    : null;
  return el('section', { class: 'card' },
    el('h2', {}, t('adventures.inviteTitle')),
    el('p', { class: 'muted' }, t('adventures.inviteHint')),
    el('div', { class: 'invite-row' }, code, copy,
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => run(
        () => api('POST', `/api/adventures/${adventure.id}/invite-code`), t('adventures.regenerated')) },
      t('adventures.regenerate'))));
}

function requestsPanel(adventure, run) {
  const requests = adventure.joinRequests ?? [];
  const full = adventure.players.length >= adventure.maxPlayers;
  return el('section', { class: 'card' },
    el('h2', {}, t('adventures.requestsTitle')),
    requests.length === 0
      ? el('p', { class: 'muted' }, t('adventures.requestsNone'))
      : el('ul', { class: 'people' }, requests.map((r) => el('li', {},
        el('span', {}, el('strong', {}, r.username), el('small', { class: 'muted' }, ` · ${formatDate(r.requestedAt)}`)),
        el('span', { class: 'row-actions' },
          el('button', { type: 'button', class: 'btn btn-small btn-primary', disabled: full, onclick: () => run(
            () => api('POST', `/api/adventures/${adventure.id}/join-requests/${r.userId}/approve`), t('adventures.approved', { name: r.username })) },
          t('adventures.approve')),
          el('button', { type: 'button', class: 'btn btn-small', onclick: () => run(
            () => api('POST', `/api/adventures/${adventure.id}/join-requests/${r.userId}/reject`), t('adventures.rejected', { name: r.username })) },
          t('adventures.reject')))))),
    full && requests.length > 0 ? el('small', { class: 'hint' }, t('adventures.fullHint')) : null);
}

/**
 * The players (#14): the host kicks a player, deciding whether their character is written out or kept as an NPC, and may block them from
 * asking to join again; the users blocked so far can be let back in. A player leaves, after confirming. The host cannot leave: they finish
 * or delete the adventure instead.
 */
function playersPanel(adventure, characters, run, status) {
  const isHost = adventure.role === 'host';
  const open = adventure.state !== 'finished';
  const characterOf = (userId) => characters.find((c) => c.player?.id === userId);
  const section = el('section', { class: 'card' },
    el('h2', {}, t('adventures.playersTitle', { count: adventure.players.length, max: adventure.maxPlayers })),
    adventure.players.length === 0
      ? el('p', { class: 'muted' }, t('adventures.playersNone'))
      : el('ul', { class: 'people' }, adventure.players.map((p) => el('li', { class: 'player-row' },
        el('span', {}, p.username),
        p.id === adventure.host.id ? badge('active', t('adventures.role.host')) : null,
        isHost && open && p.id !== adventure.host.id ? kickForm(adventure, p, characterOf(p.id), run) : null))),
    el('small', { class: 'hint' }, t('adventures.hostPlaysHint')));
  if (isHost && (adventure.blocked ?? []).length > 0) {
    section.append(
      el('h3', { class: 'sheet-subhead' }, t('adventures.blockedTitle')),
      el('p', { class: 'muted' }, t('adventures.blockedHint')),
      el('ul', { class: 'people' }, adventure.blocked.map((b) => el('li', {},
        el('span', {}, b.username),
        el('button', { type: 'button', class: 'btn btn-small', onclick: () => run(
          () => api('DELETE', `/api/adventures/${adventure.id}/blocks/${b.id}`), t('adventures.unblocked', { name: b.username })) },
        t('adventures.unblock'))))));
  }
  if (!isHost && open) {
    section.append(el('div', { class: 'leave-box' },
      el('p', { class: 'muted' }, t('adventures.leaveHint')),
      confirmButton(t('adventures.leave'), t('adventures.leaveConfirm'), async () => {
        status.replaceChildren();
        try {
          await api('POST', `/api/adventures/${adventure.id}/leave`);
          location.hash = '#/';
        } catch (error) {
          status.replaceChildren(message('error', errorText(error.code)));
        }
      })));
  }
  return section;
}

/** The host's kick for one player, folded away until opened: written out (the default) or NPC, an optional block, and a confirmation. */
function kickForm(adventure, player, character, run) {
  const name = `kick-${player.id}`;
  const choice = (value, label, checked) => el('label', { class: 'check' },
    el('input', { type: 'radio', name, value, checked }), el('span', {}, label));
  const block = el('input', { type: 'checkbox', name: `${name}-block` });
  const form = el('div', { class: 'kick-form' },
    character ? el('fieldset', { class: 'fieldset' },
      el('legend', { class: 'field-label' }, t('adventures.kickCharacter', { name: character.name })),
      choice('written_out', t('adventures.kickWrittenOut'), true),
      choice('npc', t('adventures.kickNpc'), false)) : null,
    el('label', { class: 'check' }, block, el('span', {}, t('adventures.kickBlock'))),
    el('div', { class: 'actions' }, confirmButton(t('adventures.kick'), t('adventures.kickConfirm', { name: player.username }), () => {
      const npc = form.querySelector(`input[name="${name}"]:checked`)?.value === 'npc';
      run(() => api('POST', `/api/adventures/${adventure.id}/players/${player.id}/kick`, { npc, block: block.checked }),
        t('adventures.kicked', { name: player.username }));
    })));
  return el('details', { class: 'kick' }, el('summary', {}, t('adventures.kickOpen')), form);
}

function providerName(providers, id) {
  return providers.find((p) => p.id === id)?.name ?? t('adventures.noProvider');
}

function settingsSummary(adventure, providers) {
  const row = (label, value) => [el('dt', {}, label), el('dd', {}, value || '—')];
  return el('section', { class: 'card' },
    el('h2', {}, t('adventures.settingsTitle')),
    el('dl', { class: 'facts' },
      row(t('adventures.field.premise'), adventure.premise),
      row(t('adventures.field.genre'), adventure.genre),
      row(t('adventures.field.tone'), adventure.tone),
      row(t('adventures.field.lines'), adventure.lines),
      row(t('adventures.field.veils'), adventure.veils),
      row(t('adventures.field.provider'), providerName(providers, adventure.providerId)),
      row(t('adventures.field.deathMode'), t(`adventures.death.${adventure.deathMode}`)),
      row(t('adventures.field.attributes'),
        `${adventure.attributes.join(', ')} (${signed(adventure.attributeMin)} … ${signed(adventure.attributeMax)})`),
      row(t('adventures.field.maxPlayers'), String(adventure.maxPlayers)),
      row(t('adventures.field.maxHp'), String(adventure.maxHp)),
      row(t('deadline.field'), adventure.turnDeadlineSeconds == null ? t('deadline.none') : formatDuration(adventure.turnDeadlineSeconds))));
}

/** At the top of the host's page, as the settings are far down: they came back with unsaved changes. */
function settingsWaiting(id, go) {
  const node = el('div', { class: 'msg msg-info draft-note' },
    el('p', {}, t('draft.settings')),
    el('button', { type: 'button', class: 'btn btn-small', onclick: go }, t('draft.toSettings')));
  // Told when the page is shown; what happens to the changes after that, the form tells.
  tellNote(`${id}/settings above`, node, t('draft.settings'));
  whileShown(node, () => { node.hidden = !hasDraft(`${id}/settings`); });
  return node;
}

/** The settings as {@link settingsForm} holds them: as text, as its fields do. */
function settingsValues(a) {
  return {
    title: a.title, premise: a.premise, genre: a.genre, tone: a.tone, lines: a.lines, veils: a.veils,
    providerId: String(a.providerId ?? ''), deathMode: a.deathMode, maxPlayers: String(a.maxPlayers), maxHp: String(a.maxHp),
    attributeMin: String(a.attributeMin), attributeMax: String(a.attributeMax), attributes: a.attributes,
  };
}

/** The host's settings in Setup: the `form`, `save()` (resolves to whether they were saved; the form says why not) and `show()`, which leads to it. */
function settingsForm(adventure, providers, reload) {
  const formStatus = el('div');
  const input = (name, attrs = {}) => el('input', { name, ...attrs });
  const area = (name, value, max, rows = 3) => el('textarea', { name, rows, maxlength: max }, value);
  const title = input('title', { required: true, maxlength: 80, value: adventure.title });
  const premise = area('premise', adventure.premise, 4000, 5);
  const genre = input('genre', { maxlength: 100, value: adventure.genre });
  const tone = input('tone', { maxlength: 100, value: adventure.tone });
  const lines = area('lines', adventure.lines, 2000);
  const veils = area('veils', adventure.veils, 2000);
  const provider = el('select', { name: 'providerId' },
    el('option', { value: '' }, t('adventures.noProvider')),
    providers.map((p) => el('option', { value: p.id, selected: p.id === adventure.providerId }, p.name)));
  const deathMode = el('select', { name: 'deathMode' },
    ['heroic', 'deadly'].map((mode) => el('option', { value: mode, selected: mode === adventure.deathMode }, t(`adventures.death.${mode}`))));
  const min = input('attributeMin', { type: 'number', min: -10, max: 10, value: adventure.attributeMin });
  const max = input('attributeMax', { type: 'number', min: -10, max: 10, value: adventure.attributeMax });
  const maxPlayers = input('maxPlayers', { type: 'number', min: 1, max: adventure.maxPlayersLimit, value: adventure.maxPlayers });
  const maxHp = input('maxHp', { type: 'number', min: 1, max: 100, value: adventure.maxHp });

  const attributeList = el('div', { class: 'attribute-list' });
  const addAttribute = (name = '') => {
    const nameInput = input('attribute', { maxlength: 32, value: name, 'aria-label': t('adventures.attributeName') });
    const row = el('div', { class: 'attribute-row' }, nameInput,
      el('button', { type: 'button', class: 'btn btn-small', 'aria-label': t('adventures.removeAttribute'), title: t('adventures.removeAttribute'),
        onclick: () => row.remove() }, '✕'));
    attributeList.append(row);
    return nameInput;
  };

  const form = el('form', { class: 'card', novalidate: true },
    el('h2', {}, t('adventures.settingsTitle')),
    field(t('adventures.field.title'), title),
    field(t('adventures.field.premise'), premise, t('adventures.premiseHint')),
    el('div', { class: 'grid-2' },
      field(t('adventures.field.genre'), genre),
      field(t('adventures.field.tone'), tone),
      field(t('adventures.field.lines'), lines, t('adventures.linesHint')),
      field(t('adventures.field.veils'), veils, t('adventures.veilsHint')),
      field(t('adventures.field.provider'), provider, providers.length === 0 ? t('adventures.noProvidersHint') : null),
      field(t('adventures.field.deathMode'), deathMode, t('adventures.deathHint')),
      field(t('adventures.field.maxPlayers'), maxPlayers, t('adventures.maxPlayersHint', { max: adventure.maxPlayersLimit })),
      field(t('adventures.field.maxHp'), maxHp, t('adventures.maxHpHint')),
      field(t('adventures.field.language'), el('input', { value: t(`adventures.language.${adventure.language}`), disabled: true }),
        t('adventures.languageFixed'))),
    el('fieldset', { class: 'fieldset' },
      el('legend', { class: 'field-label' }, t('adventures.field.attributes')),
      el('small', { class: 'hint' }, t('adventures.attributesHint')),
      attributeList,
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => addAttribute().focus() }, t('adventures.addAttribute')),
      el('div', { class: 'range-row' },
        field(t('adventures.field.attributeMin'), min),
        field(t('adventures.field.attributeMax'), max))),
    formStatus);
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
  const actions = el('div', { class: 'actions' }, submit);

  const url = `/api/adventures/${adventure.id}`;
  const inputs = { title, premise, genre, tone, lines, veils, providerId: provider, deathMode, maxPlayers, maxHp, attributeMin: min, attributeMax: max };
  const key = `${adventure.id}/settings`;
  const saved = settingsValues(adventure);
  const draft = keepDraft(form, key, {
    saved,
    returnTold: true,
    read: () => ({
      ...Object.fromEntries(Object.entries(inputs).map(([name, node]) => [name, node.value])),
      attributes: [...attributeList.querySelectorAll('input')].map((i) => i.value).filter((v) => v.trim() !== ''),
    }),
    write: (values) => {
      for (const [name, node] of Object.entries(inputs)) node.value = values[name];
      // A choice that is no longer offered: the saved one, or no provider.
      if (deathMode.selectedIndex < 0) deathMode.value = saved.deathMode;
      if (provider.selectedIndex < 0) provider.value = '';
      attributeList.replaceChildren();
      values.attributes.forEach((name) => addAttribute(name));
    },
    latest: async () => settingsValues(await api('GET', url)),
  });
  form.append(draft.note, actions);

  const number = (value) => (value === '' ? null : Number(value));
  const put = async (values) => {
    const body = { ...values };
    for (const name of ['providerId', 'attributeMin', 'attributeMax', 'maxPlayers', 'maxHp']) body[name] = number(values[name]);
    return settingsValues(await api('PUT', url, body));
  };

  async function save(then) {
    formStatus.replaceChildren();
    try {
      if (!(await draft.save(put))) return false;
      await then?.();
      return true;
    } catch (error) {
      formStatus.replaceChildren(message('error', errorText(error.code)));
      return false;
    }
  }
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    save(() => reload(t('adventures.saved')));
  });
  return {
    form, key, question: 'lifecycle.unsavedSettings', save: () => save(),
    show() {
      actions.scrollIntoView({ block: 'center' });
      submit.focus({ preventScroll: true });
    },
  };
}

// The admins' list of every adventure (#30): filtered by state and sorted by last activity (the server's order), creation or title, in the
// browser. Last activity is when the adventure's newest stored feed event happened, or its creation while it has none. Times are compared as
// instants: their JSON text drops trailing zeros of the fraction, so it does not sort as text.
const ADMIN_STATES = ['setup', 'active', 'paused', 'finished'];
const newestFirst = (a, b) => b - a;
const ADMIN_SORTS = {
  activity: (a, b) => newestFirst(Date.parse(a.lastActivityAt), Date.parse(b.lastActivityAt)) || b.id - a.id,
  created: (a, b) => newestFirst(Date.parse(a.createdAt), Date.parse(b.createdAt)) || b.id - a.id,
  title: (a, b) => a.title.localeCompare(b.title, language()) || a.id - b.id,
};

/** The adventures in `state` (all for an empty one), sorted by `sort` (`activity`, `created` or `title`; activity otherwise). */
export function adminAdventureRows(adventures, state, sort) {
  return adventures.filter((a) => !state || a.state === state).sort(ADMIN_SORTS[sort] ?? ADMIN_SORTS.activity);
}

/** Admins: every adventure on the server, with its last activity, token totals and given-up work, its call log, memory, export (#26) and delete. */
export async function adminAdventuresView() {
  const status = el('div');
  const host = el('div', { class: 'table-wrap' });
  const jobs = failedJobsSection(() => load());
  let adventures = [];

  const stateFilter = el('select', { id: 'admin-state' },
    el('option', { value: '' }, t('adventures.allStates')),
    ADMIN_STATES.map((state) => el('option', { value: state }, t(`adventures.state.${state}`))));
  const sortBy = el('select', { id: 'admin-sort' },
    Object.keys(ADMIN_SORTS).map((key) => el('option', { value: key }, t(`adventures.sort.${key}`))));
  stateFilter.addEventListener('change', () => render());
  sortBy.addEventListener('change', () => render());

  function failedBadge(a) {
    if (!a.failedJobs) return null;
    return el('button', { type: 'button', class: 'badge badge-locked badge-button', onclick: () => jobs.show(a.id) },
      t('adventures.failedJobs', { count: formatNumber(a.failedJobs) }));
  }

  function render() {
    const shown = adminAdventureRows(adventures, stateFilter.value, sortBy.value);
    if (adventures.length === 0) {
      host.replaceChildren(el('p', { class: 'muted' }, t('adventures.adminNone')));
      return;
    }
    if (shown.length === 0) {
      host.replaceChildren(el('p', { class: 'muted' }, t('adventures.adminNoneInState')));
      return;
    }
    host.replaceChildren(el('table', { class: 'table' },
      el('thead', {}, el('tr', {},
        el('th', {}, t('adventures.field.title')), el('th', {}, t('adventures.host')), el('th', {}, t('users.status')),
        el('th', {}, t('adventures.playersShort')), el('th', {}, t('adventures.lastActivity')), el('th', { class: 'num' }, t('usage.tokensColumn')),
        el('th', {}, t('adventures.created')), el('th', {}, t('users.actions')))),
      el('tbody', {}, shown.map((a) => el('tr', {},
        el('td', {}, a.title, ' ', failedBadge(a)),
        el('td', {}, a.hostName),
        el('td', {}, badge('state', t(`adventures.state.${a.state}`))),
        el('td', {}, String(a.playerCount)),
        el('td', {}, formatDate(a.lastActivityAt)),
        el('td', { class: 'num' }, usageDetails(a.usage)),
        el('td', {}, formatDate(a.createdAt)),
        el('td', { class: 'row-actions' },
          el('a', { class: 'btn btn-small', href: `#/admin/adventures/${a.id}/calls` }, t('calls.open')),
          el('a', { class: 'btn btn-small', href: `#/admin/adventures/${a.id}/memory` }, t('memory.open')),
          exportLink('btn btn-small', `/api/admin/adventures/${a.id}/export/markdown`, t('export.storyShort'), status),
          exportLink('btn btn-small', `/api/admin/adventures/${a.id}/export/json`, t('export.dataShort'), status),
          rebuildButton(a.id, status),
          confirmButton(t('common.delete'), t('common.confirmDelete'), async () => {
            try { await api('DELETE', `/api/admin/adventures/${a.id}`); await load(); await jobs.load(); }
            catch (error) { status.replaceChildren(message('error', errorText(error.code))); }
          })))))));
  }

  async function load() {
    adventures = await api('GET', '/api/admin/adventures');
    render();
  }

  await Promise.all([load(), jobs.load()]);
  return el('div', { class: 'stack' },
    el('h1', {}, t('adventures.adminTitle')),
    el('p', { class: 'muted' }, t('adventures.adminIntro')),
    el('div', { class: 'inline-form list-controls' },
      field(t('adventures.filterState'), stateFilter),
      field(t('adventures.sortBy'), sortBy)),
    status,
    host,
    jobs);
}
