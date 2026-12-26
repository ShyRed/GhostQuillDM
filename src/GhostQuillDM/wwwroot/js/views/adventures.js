import { api, FALLBACK } from '../api.js';
import { deadlineForm, deadlineLine, formatDuration } from '../deadline.js';
import { copyText } from '../copy.js';
import { announce, confirmButton, el, field, holdFocus, holdView, keyedRows, message } from '../dom.js';
import { draftOpen, dropIfGone, keepDraft, settleDrafts, settleDraftsByList, waitingDraft } from '../drafts.js';
import { errorText, formatDate, formatNumber, language, t } from '../i18n.js';
import { inviteLink, onlyHereText } from '../invite.js';
import { askAdventure, newestOf, watchRequests } from '../join-requests.js';
import { renderMarkdown } from '../markdown.js';
import { fetchList, notificationState, setNotifications, watchList } from '../notify.js';
import { showTitle, titled } from '../page-title.js';
import { isHostsSetup, savesDone, setupUrl } from '../settings-draft.js';
import { charactersPanel, settleCharacterDrafts, signed } from './characters.js';
import { noProviderLine, noProviderNote, startNotes } from './first-steps.js';
import { failedJobsSection } from './jobs.js';
import { builderUrl, waitingUrl } from './joining.js';
import { rebuildButton } from './memory.js';
import { firstStepHead, setupView, titleField } from './setup.js';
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
 * to retry or a deadline that passed with nobody acting. Join requests keep their own badge in the meta line. A player without a character is led
 * to the builder (#116).
 */
function attentionBadges(a) {
  const needs = (a.needs ?? []).filter((need) => need !== 'join_requests');
  if (!a.yourTurn && !a.needsCharacter && needs.length === 0) return null;
  const feed = `#/adventures/${a.id}/feed`;
  return el('div', { class: 'adventure-attention' },
    a.needsCharacter ? el('a', { class: 'badge badge-turn', href: builderUrl(a.id) }, t('adventures.needsCharacter')) : null,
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
    const title = el('a', { class: 'adventure-title', href: a.role === 'requested' ? waitingUrl(a.id) : `#/adventures/${a.id}` }, a.title);
    const wanted = a.yourTurn || a.needsCharacter || (a.needs ?? []).length > 0;
    return el('li', { class: wanted ? 'card adventure-item wanted' : 'card adventure-item' }, title, attentionBadges(a), meta,
      a.role === 'requested' ? el('small', { class: 'hint' }, t('adventures.waitingHint')) : null,
      isHostsSetup(a) ? el('div', { class: 'actions' }, el('a', { class: 'btn btn-small', href: `#/adventures/${a.id}` }, t('setup.continue'))) : null);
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

/** Tells screen readers what became of the user's join requests between two copies of the list. */
function tellAnswers(before, after) {
  for (const { id, title } of before.filter((a) => a.role === 'requested')) {
    const now = after.find((a) => a.id === id);
    if (!now) announce(t('join.declined', { title }));
    else if (now.role === 'player') announce(t('join.letIn', { title }));
  }
}

/**
 * Home: the adventures the user hosts, plays in, or waits to join, with what waits for them (#28). The list comes from the notifications'
 * copy of it (notify.js), which is asked for every minute while it is shown and when the user comes back to the tab; an older answer
 * arriving late never replaces a newer one. Above it stand an admin's first steps, or that there is no provider yet (#122); the page waits for that too, so nothing
 * appears late or for a moment only.
 */
export async function adventureListView(app) {
  const holder = el('div');
  const heading = el('h1', {}, t('adventures.title'));
  // Nobody may be signed in any more once the list is here.
  const { username } = app.me;
  const notes = startNotes(app, heading);
  let noted = null;
  let shown = [];
  const unwatch = watchList((adventures) => {
    tellAnswers(shown, adventures);
    shown = adventures;
    holder.replaceChildren(adventureList(adventures));
    noted = notes.update(adventures);
  });
  try {
    settleDraftsByList(await fetchList());
    await noted;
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
        heading,
        el('p', { class: 'muted' }, t('home.title', { name: username }))),
      el('div', { class: 'actions' },
        el('a', { class: 'btn btn-primary', href: '#/adventures/new' }, t('adventures.new')),
        el('a', { class: 'btn', href: '#/join' }, t('adventures.join')))),
    el('div', {}, notes.node, holder),
    notificationToggle());
  view.cleanup = () => {
    unwatch();
    document.removeEventListener('visibilitychange', refresh);
    window.removeEventListener('focus', refresh);
  };
  return titled(view, t('adventures.title'));
}

/** The first step of the setup, before there is an adventure: its title and its language, which cannot change later. */
export function newAdventureView(app) {
  const status = el('div');
  const title = titleField();
  const lang = el('select', { name: 'language' },
    LANGUAGES.map((code) => el('option', { value: code, selected: code === language() }, t(`adventures.language.${code}`))));
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('setup.create'));
  // Only worth knowing, as the adventure can be prepared without one: below the fields, so that it moves none of them when it comes.
  const provider = el('div', { 'aria-live': 'polite' });
  api('GET', '/api/adventures/providers').then((providers) => {
    if (providers.length === 0) provider.replaceChildren(noProviderNote(app));
  }).catch(() => {});
  const form = el('form', { class: 'card narrow', novalidate: true },
    ...firstStepHead(),
    title.node,
    field(t('adventures.field.language'), lang, t('adventures.languageFixedHint')),
    provider,
    status);
  const draft = keepDraft(form, 'new-adventure', {
    saved: { title: '', language: language() },
    read: () => ({ title: title.value(), language: lang.value }),
    write: (values) => {
      title.set(values.title);
      lang.value = LANGUAGES.includes(values.language) ? values.language : language();
    },
  });
  form.append(draft.note, el('div', { class: 'actions' }, submit, el('a', { class: 'btn', href: '#/' }, t('common.back'))));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    status.replaceChildren();
    if (!title.check()) {
      title.point();
      return;
    }
    // A disabled button loses the focus.
    const focused = document.activeElement;
    submit.disabled = true;
    try {
      const saved = await draft.save(async (values) => {
        const adventure = await api('POST', '/api/adventures', values);
        const next = setupUrl(adventure.id, 'story');
        // In place of this form, which going back would open again, empty; but not of a page the user went to meanwhile.
        if (location.hash === '#/adventures/new') location.replace(next);
        else location.hash = next;
      });
      // Still being created, from this page before it was rebuilt; if that fails, the user can try again.
      if (!saved) submit.disabled = false;
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
      submit.disabled = false;
      if (form.contains(focused)) focused.focus();
    }
  });
  form.firstField = title;
  return titled(form, t('adventures.new'));
}

/** What the adventure's page and the host's setup show, once what is being saved is saved; drops the drafts that can no longer be. */
export async function loadAdventure(app, id) {
  await savesDone();
  const [answer, providers, characters, round] = await Promise.all([
    askAdventure(id),
    api('GET', '/api/adventures/providers'),
    api('GET', `/api/adventures/${id}/characters`),
    api('GET', `/api/adventures/${id}/round`),
  ]).catch(dropIfGone(`${id}/`));
  // The page may have learned of a new join request while the others were on their way.
  const adventure = newestOf(answer);
  // The newest written DM turn: round 1 opens with the opening.
  settleDrafts({ ...adventure, turn: round.round > 0 || round.phase === 'done' ? round.round : null });
  settleCharacterDrafts(id, characters, app.me);
  return { adventure, providers, characters, round };
}

/**
 * One adventure: the host manages it, players see its settings; for the host of one in Setup its checklist. `loaded` is what {@link loadAdventure}
 * gave, if it was asked already. After a host action the same page is filled anew, so whatever belongs to it (the watch for join requests) is there
 * once and ends with it.
 */
export async function adventureView(app, id, { loaded = null } = {}) {
  const first = loaded ?? await loadAdventure(app, id);
  if (isHostsSetup(first.adventure)) return setupView(app, id, 'start', first);
  const root = el('div', { class: 'stack' });
  const status = el('div');
  // The adventure as the page shows it, and the card with its join requests, if it has one.
  let current = null;
  let requests = null;
  let watch = null;
  let reloads = 0;
  // The host's setup, once it stands here instead.
  let instead = null;
  let left = false;

  async function reload(note) {
    const mine = ++reloads;
    const fresh = await loadAdventure(app, id);
    // After two quick actions the page shows what the second one brings.
    if (left || instead || mine !== reloads) return;
    if (isHostsSetup(fresh.adventure)) {
      watch?.stop();
      const setup = await setupView(app, id, 'start', fresh);
      if (left || instead) return;
      instead = setup;
      root.replaceWith(instead);
      showTitle(instead);
      instead.shown?.();
      return;
    }
    show(fresh, draftOpen(`${id}/bible`) && root.querySelector('.bible-form') !== null);
    status.replaceChildren(note ? message('success', note) : '');
    if (requests) watch?.goOn();
    else watch?.stop();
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

  /** Fills the page; `reopenBible`: while the host was editing the campaign bible. */
  function show({ adventure, providers, characters, round }, reopenBible = false) {
    const isHost = adventure.role === 'host';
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

    current = adventure;
    requests = isHost && adventure.state !== 'finished' ? requestsPanel(adventure, run) : null;
    // Put in place only once it is complete: what a note says that is on the page already is not read out again.
    const parts = [head, status];
    // First of all a player needs somebody to play (#116); the host may do without.
    if (!isHost && adventure.state !== 'finished' && !characters.some((c) => c.player?.id === app.me.id)) parts.push(buildFirst(id));
    if (adventure.state === 'setup') parts.push(message('info', t('setup.playerNote')));
    // Your turn: the player phase is open and this user's character has not acted yet.
    // Fields without a value are left out of the JSON, so a user without a character has myCharacterId undefined.
    if (adventure.state === 'active' && round.phase === 'players' && round.myCharacterId != null && !round.myAction) {
      parts.push(el('p', { class: 'msg msg-info your-turn-hint', role: 'status' },
        el('strong', {}, t('phase.yourTurn')), ' ',
        el('a', { href: `#/adventures/${id}/feed` }, t('phase.goWrite', { number: round.round }))));
    }
    const finished = adventure.state === 'finished';
    // A finished adventure is read-only: taking its story along is what is left to do, so the export comes first.
    if (isHost && finished) parts.push(exportPanel(adventure));
    if (isHost) {
      if (!finished) parts.push(contextWarning(id));
      parts.push(hostControls(app, adventure, run, providers), usagePanel(id));
      if (!finished) parts.push(deadlinePanel(adventure, round, run), chapterPanel(id));
      parts.push(biblePanel(adventure, reopenBible));
      if (requests) parts.push(invitePanel(adventure, run), requests.node);
    }
    if (!isHost && !finished) parts.push(deadlinePanel(adventure, round, null));
    parts.push(charactersPanel(adventure, characters, app.me, run), playersPanel(adventure, characters, run, status));
    parts.push(settingsSummary(adventure, providers));
    if (isHost) {
      if (!finished) parts.push(exportPanel(adventure));
      parts.push(deletePanel(id, status));
    }
    root.replaceChildren(...parts);
    titled(root, t('page.adventure'), adventure.title);
  }

  show(first);
  root.shown = () => {
    if (!requests) return;
    // Only the card with the requests changes: what the host is typing, the focus and what they were asked stay.
    watch = watchRequests(app, id, () => current, (changes) => {
      current = { ...current, ...changes };
      holdView(requests.node, () => requests.update(current));
    }, status);
  };
  root.cleanup = () => {
    left = true;
    watch?.stop();
    instead?.cleanup?.();
  };
  return root;
}

/** What a player without a character does next, at the top of the adventure's page. */
const buildFirst = (id) => el('section', { class: 'card build-first' },
  el('h2', {}, t('characters.buildFirstTitle')),
  el('p', {}, t('characters.buildFirst')),
  el('div', { class: 'actions' }, el('a', { class: 'btn btn-primary', href: builderUrl(id) }, t('characters.build'))));

/** Deletes the adventure for good, after a second click; a refusal is said in `status`. */
export function deletePanel(id, status) {
  return el('section', { class: 'card danger-zone' },
    el('h2', {}, t('adventures.deleteTitle')),
    el('p', { class: 'muted' }, t('adventures.deleteHint')),
    confirmButton(t('adventures.delete'), t('common.confirmDelete'), async () => {
      try {
        await api('DELETE', `/api/adventures/${id}`);
        location.hash = '#/';
      } catch (error) {
        status.replaceChildren(message('error', errorText(error.code)));
      }
    }));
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

/** The host's controls for the adventure's life once it has started: pause and resume it, and finish it for good. */
function hostControls(app, adventure, run, providers) {
  const id = adventure.id;
  const action = (name) => () => api('POST', `/api/adventures/${id}/${name}`);
  const section = el('section', { class: 'card host-controls' }, el('h2', {}, t('lifecycle.title')));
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
    field(t('adventures.field.provider'), provider, providers.length === 0 ? noProviderLine(app, t('noProvider.running')) : t('lifecycle.providerHint')),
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

/**
 * The host's view of the adventure's token totals: numbers only, never the prompts or calls behind them (#29, ADR-0020). Only the host
 * may read them (players get 403), so only the host asks. The card fills itself, so the rest of the page neither waits for the request
 * nor breaks when it fails.
 */
export function usagePanel(id) {
  const usage = usageLoader(() => api('GET', `/api/adventures/${id}/usage`), usageFacts);
  usage.refresh();
  return el('section', { class: 'card usage-panel' },
    el('h2', {}, t('usage.title')),
    el('p', { class: 'muted' }, t('usage.hostHint')),
    usage.node);
}

/**
 * The turn deadline (#12): the host's setting, which they may change here once it has started (run is null for players, who only see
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
 * open editor (`reopen`). In Setup there is one only after a start that failed at the opening: it is kept for the next one.
 */
export function biblePanel(adventure, reopen = false) {
  const url = `/api/adventures/${adventure.id}/bible`;
  const key = `${adventure.id}/bible`;
  const body = el('div', { class: 'bible-body' });
  const status = el('div');
  const reveal = el('button', { type: 'button', class: 'btn' }, t('bible.reveal'));
  const waiting = waitingDraft(key, () => load(editNow), { opening: reopen });
  const section = el('section', { class: 'card bible' },
    el('h2', {}, t('bible.title')),
    el('p', { class: 'muted' }, t('bible.hint')),
    waiting.node, status, body,
    el('div', { class: 'actions' }, reveal));

  function hide() {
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
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      save.disabled = true;
      status.replaceChildren();
      let saved = null;
      try {
        await draft.save(async (values) => { saved = await api('PUT', url, values); return { text: saved.text }; });
      } catch (error) {
        status.replaceChildren(message('error', errorText(error.code)));
      }
      save.disabled = false;
      if (!saved) return;
      show(saved);
      status.replaceChildren(message('success', t('bible.saved')));
    });
    body.replaceChildren(form);
    waiting.hide();
  }

  reveal.onclick = () => load();
  if (reopen) load(edit);
  return section;
}

/**
 * The host's invite (#116): a link with the invite code in it, and the code itself for typing. Both stop working when the host makes a new code. The
 * link can be copied by hand too, where the browser does not do it.
 */
export function invitePanel(adventure, run) {
  const link = el('input', { class: 'invite-link', readonly: true, id: 'invite-link', onfocus: () => link.select() });
  link.value = inviteLink(adventure.inviteCode);
  const onlyHere = onlyHereText();
  const status = el('p', { class: 'hint' });
  const copy = (label, text, shownIn) => el('button', { type: 'button', class: 'btn btn-small', onclick: async () => {
    status.textContent = t(await copyText(text, shownIn) ? 'adventures.copied' : 'kept.copyFailed');
    announce(status.textContent);
  } }, t(label));
  return el('section', { class: 'card invite' },
    el('h2', {}, t('adventures.inviteTitle')),
    el('p', { class: 'muted' }, t('adventures.inviteHint')),
    onlyHere ? el('p', { class: 'msg msg-info' }, onlyHere) : null,
    el('label', { class: 'field-label', for: 'invite-link' }, t('invite.link')),
    el('div', { class: 'invite-row' }, link, copy('invite.copyLink', link.value, link)),
    el('p', { class: 'field-label' }, t('adventures.field.code')),
    el('div', { class: 'invite-row' }, el('code', { class: 'invite-code' }, adventure.inviteCode),
      copy('adventures.copy', adventure.inviteCode),
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => run(
        () => api('POST', `/api/adventures/${adventure.id}/invite-code`), t('adventures.regenerated')) },
      t('adventures.regenerate'))),
    status);
}

/** The join requests: the card's `node`, and `update(adventure)`, which changes only the rows that are new or gone. */
export function requestsPanel(adventure, run) {
  const decide = (r, answer, done) => run(() => api('POST', `/api/adventures/${adventure.id}/join-requests/${r.userId}/${answer}`), t(done, { name: r.username }));
  const heading = el('h2', {}, t('adventures.requestsTitle'));
  const none = el('p', { class: 'muted' }, t('adventures.requestsNone'));
  const list = el('ul', { class: 'people' });
  const fullHint = el('small', { class: 'hint' }, t('adventures.fullHint'));
  let full = false;
  const rows = keyedRows(list, (r) => `${r.userId} ${r.requestedAt}`, (r) => el('li', {},
    el('span', {}, el('strong', {}, r.username), el('small', { class: 'muted' }, ` · ${formatDate(r.requestedAt)}`)),
    el('span', { class: 'row-actions' },
      el('button', { type: 'button', class: 'btn btn-small btn-primary approve', onclick: () => decide(r, 'approve', 'adventures.approved') }, t('adventures.approve')),
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => decide(r, 'reject', 'adventures.rejected') }, t('adventures.reject')))),
  (row) => { row.querySelector('.approve').disabled = full; });

  function show({ joinRequests, players, maxPlayers }) {
    full = players.length >= maxPlayers;
    rows(joinRequests);
    none.hidden = joinRequests.length > 0;
    fullHint.hidden = !full || joinRequests.length === 0;
  }

  function update(fresh) {
    // Somebody else may have decided on the request the host is at.
    holdFocus(list, heading, () => show(fresh));
  }

  show(adventure);
  return { node: el('section', { class: 'card' }, heading, none, list, fullHint), update };
}

/**
 * The players (#14): the host kicks a player, deciding whether their character is written out or kept as an NPC, and may block them from
 * asking to join again; the users blocked so far can be let back in. A player leaves, after confirming. The host cannot leave: they finish
 * or delete the adventure instead.
 */
export function playersPanel(adventure, characters, run, status) {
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
  return titled(el('div', { class: 'stack' },
    el('h1', {}, t('adventures.adminTitle')),
    el('p', { class: 'muted' }, t('adventures.adminIntro')),
    el('div', { class: 'inline-form list-controls' },
      field(t('adventures.filterState'), stateFilter),
      field(t('adventures.sortBy'), sortBy)),
    status,
    host,
    jobs), t('adventures.adminTitle'));
}
