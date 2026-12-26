import { answerBar } from '../answers.js';
import { api, FALLBACK } from '../api.js';
import { copyText } from '../copy.js';
import { announce, confirmButton, el, field, holdFocus, holdView, keyedRows, message } from '../dom.js';
import { dropIfGone, keepDraft, settleDrafts, settleDraftsByList, waitingDraft } from '../drafts.js';
import { errorText, formatDate, formatNumber, language, plural, t } from '../i18n.js';
import { inviteLink, onlyHereText } from '../invite.js';
import { askAdventure, newestOf } from '../join-requests.js';
import { renderMarkdown } from '../markdown.js';
import { fetchList, notificationState, setNotifications, watchList } from '../notify.js';
import { titled } from '../page-title.js';
import { isHostsSetup, savesDone, setupUrl, whenFull } from '../settings-draft.js';
import { dataTable, holdRow } from '../table.js';
import { settleCharacterDrafts } from './characters.js';
import { noProviderNote, startNotes } from './first-steps.js';
import { failedJobsSection } from './jobs.js';
import { builderUrl, waitingUrl } from './joining.js';
import { rebuildButton } from './memory.js';
import { firstStepHead, titleField } from './setup.js';
import { usageDetails, usageFacts, usageLoader } from './usage.js';

const LANGUAGES = ['de', 'en'];

export function badge(kind, text) {
  return el('span', { class: `badge badge-${kind}` }, text);
}

export function roleBadge(role) {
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
      el('span', {}, plural('adventures.players', a.maxPlayers, { count: a.playerCount, max: a.maxPlayers })),
      a.role !== 'host' ? el('span', {}, t('adventures.hostedBy', { name: a.hostName })) : null,
      a.joinRequestCount ? badge('pending', plural('adventures.requestsWaiting', a.joinRequestCount, { count: a.joinRequestCount })) : null,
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
    if (NOTES[state]) announce(t(NOTES[state]), note);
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

/** Deletes the adventure for good, after a second click; a refusal is said in the page's `answers`. `heading` names it. */
export function deleteParts(id, answers, heading) {
  return [
    el(heading, {}, t('adventures.deleteTitle')),
    el('p', { class: 'muted' }, t('adventures.deleteHint')),
    confirmButton(t('adventures.delete'), t('common.confirmDelete'), async () => {
      const answer = answers.begin();
      try {
        await api('DELETE', `/api/adventures/${id}`);
        location.hash = '#/';
      } catch (error) {
        answer.refused(error);
      }
    }),
  ];
}

export const deletePanel = (id, answers) => el('section', { class: 'card danger-zone' }, deleteParts(id, answers, 'h2'));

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
 * can be said in the UI language rather than saved as a file of error JSON; the file itself is handed to the browser under the name the server gave it.
 * Returns the refusal's error code, or null.
 */
export async function saveExport(url) {
  revokeExport();
  let response;
  try {
    response = await fetch(url, { credentials: 'same-origin' });
  } catch {
    return 'network';
  }
  if (!response.ok) {
    const isJson = (response.headers.get('content-type') || '').includes('json');
    const data = isJson ? await response.json().catch(() => null) : null;
    return data?.error ?? FALLBACK[response.status] ?? 'server_error';
  }
  const href = URL.createObjectURL(await response.blob());
  const link = el('a', { href, download: downloadName(response.headers.get('content-disposition')) });
  document.body.append(link);
  link.click();
  link.remove();
  handedOver = { href, timer: setTimeout(revokeExport, KEEP_EXPORT_MS) };
  return null;
}

/** A click that asks for something of its own (a new tab or window, the context menu's save): left to the browser, as for any link. */
const ownClick = (event) => event.button !== 0 || ['ctrlKey', 'metaKey', 'shiftKey', 'altKey'].some((key) => event[key]);

/**
 * A link to an export: it works as a plain download (a long press, a modified click), and a plain click fetches it first to say why when it is
 * refused; a second click while that runs does nothing. That stands in `note`, so nothing older stays in the page's `answers`; without one it stands there.
 */
function exportLink(className, href, label, answers, note = null) {
  let running = false;
  return el('a', {
    class: className, href, download: true,
    onclick: async (event) => {
      if (ownClick(event)) return;
      event.preventDefault();
      if (running) return;
      running = true;
      const answer = answers.begin();
      note?.replaceChildren();
      try {
        const code = await saveExport(href);
        if (code && note) note.replaceChildren(message('error', errorText(code)));
        else if (code) answer.refused({ code });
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
export function exportPanel(adventure, answers) {
  const finished = adventure.state === 'finished';
  const base = `/api/adventures/${adventure.id}/export`;
  const note = el('div', { 'aria-live': 'polite' });
  return el('section', { class: finished ? 'card export-panel export-finished' : 'card export-panel' },
    el('h2', {}, t('export.title')),
    el('p', { class: 'muted' }, t(finished ? 'export.finishedIntro' : 'export.intro')),
    el('div', { class: 'actions' },
      exportLink(finished ? 'btn btn-primary' : 'btn', `${base}/markdown`, t('export.story'), answers, note),
      exportLink('btn', `${base}/json`, t('export.data'), answers, note)),
    el('small', { class: 'hint' }, t('export.hint')),
    note);
}

/**
 * The host's early warning (#19): when this adventure, as it is (its settings, characters and NPCs, its bible at its full share), needs more context
 * than its provider has, every DM turn would fail as "context too small". Loads on its own; a failure leaves the page as it is. `way()` makes the
 * way to where the provider is chosen, if the page has one; `change(alter)` changes the page without moving what the user is at.
 */
export function contextWarning(id, way = () => null, change = null) {
  const node = el('div', { 'aria-live': 'polite' });
  let asked = 0;
  let shown = '';
  /** Looks again; the same warning stays the same node, so it is not read out again. */
  node.check = async () => {
    const mine = ++asked;
    let check;
    try {
      check = await api('GET', `/api/adventures/${id}/dm-context`);
    } catch {
      return;
    }
    if (mine !== asked) return;
    const [kind, says] = check.tooSmall
      ? ['error', t('adventures.contextTooSmall', { size: formatNumber(check.contextSize), minimum: formatNumber(check.minimum) })]
      : check.cramped ? ['info', t('adventures.contextCramped', { size: formatNumber(check.contextSize), limit: formatNumber(check.readLimit) })] : [null, ''];
    const text = says && `${says} ${t('adventures.contextMeans')}`;
    if (shown === text) return;
    shown = text;
    const said = kind && message(kind, text);
    const link = kind && way();
    if (link) said.append(' ', link);
    const put = () => node.replaceChildren(...(said ? [said] : []));
    if (change) change(put);
    else holdView(node, put);
  };
  node.check();
  return node;
}

/**
 * The host's view of the adventure's token totals: numbers only, never the prompts or calls behind them (#29, ADR-0020). Only the host
 * may read them (players get 403), so only the host asks. The card fills itself, so the rest of the page neither waits for the request
 * nor breaks when it fails. `told(usage)` hears of each answer; the section's `refresh()` asks again.
 */
export function usagePanel(id, told = () => {}) {
  const usage = usageLoader(() => api('GET', `/api/adventures/${id}/usage`), (answer) => {
    told(answer);
    return usageFacts(answer);
  });
  usage.refresh();
  const section = el('section', { class: 'card usage-panel' },
    el('h2', {}, t('usage.title')),
    el('p', { class: 'muted' }, t('usage.hostHint')),
    usage.node);
  section.refresh = usage.refresh;
  return section;
}

/**
 * The campaign bible, the DM's secret plan. Hidden until the host asks for it, so a host who plays can stay surprised; nothing is
 * loaded before that. The same goes for unsaved changes to it: the panel only says that there are some. In Setup
 * there is one only after a start that failed at the opening: it is kept for the next one. What goes wrong is said in
 * the page's `answers`; opening and hiding it takes nothing away there but what the bible itself has said.
 */
export function biblePanel(adventure, answers) {
  const url = `/api/adventures/${adventure.id}/bible`;
  const key = `${adventure.id}/bible`;
  const body = el('div', { class: 'bible-body' });
  const reveal = el('button', { type: 'button', class: 'btn' }, t('bible.reveal'));
  const waiting = waitingDraft(key, () => load(edit));
  const section = el('section', { class: 'card bible' },
    el('h2', {}, t('bible.title')),
    el('p', { class: 'muted' }, t('bible.hint')),
    waiting.node, body,
    el('div', { class: 'actions' }, reveal));

  // Takes away why the bible could not be shown.
  let unsay = () => {};

  function hide() {
    unsay();
    body.replaceChildren();
    reveal.textContent = t('bible.reveal');
    reveal.onclick = () => load();
    waiting.update();
  }

  /** Asks for the bible and shows it, or opens the editor with it (`then`). */
  async function load(then = show) {
    unsay();
    const answer = answers.begin(false);
    try {
      const bible = await api('GET', url);
      (bible.status === 'done' ? then : show)(bible);
    } catch (error) {
      unsay = answer.refused(error);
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
      editable ? el('div', { class: 'actions' }, el('button', { type: 'button', class: 'btn btn-small', onclick: () => edit(bible) }, t('common.edit'))) : '');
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
      const answer = answers.begin();
      let saved = null;
      try {
        await draft.save(async (values) => { saved = await api('PUT', url, values); return { text: saved.text }; });
      } catch (error) {
        answer.refused(error);
      }
      save.disabled = false;
      if (!saved) return;
      show(saved);
      answer.worked(t('bible.saved'));
    });
    body.replaceChildren(form);
    waiting.hide();
    text.focus();
  }

  reveal.onclick = () => load();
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
    announce(status.textContent, status);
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
      el('button', { type: 'button', class: 'btn btn-small', name: 'newCode', onclick: () => run(
        () => api('POST', `/api/adventures/${adventure.id}/invite-code`), t('adventures.regenerated')) },
      t('adventures.regenerate'))),
    status);
}

/** The join requests: the card's `node`, and `update(adventure)`, which changes only the rows that are new or gone. */
export function requestsPanel(adventure, run) {
  const decide = (r, answer, done) => run(() => api('POST', `/api/adventures/${adventure.id}/join-requests/${r.userId}/${answer}`),
    t(done, { name: r.username }), r.userId);
  const heading = el('h2', {}, t('adventures.requestsTitle'));
  const none = el('p', { class: 'muted' }, t('adventures.requestsNone'));
  const list = el('ul', { class: 'people' });
  const fullHint = el('small', { class: 'hint' });
  let full = false;
  const rows = keyedRows(list, (r) => `${r.userId} ${r.requestedAt}`, (r) => el('li', {},
    el('span', {}, el('strong', {}, r.username), el('small', { class: 'muted' }, ` · ${formatDate(r.requestedAt)}`)),
    el('span', { class: 'row-actions' },
      el('button', { type: 'button', class: 'btn btn-small btn-primary approve', onclick: () => decide(r, 'approve', 'adventures.approved') }, t('adventures.approve')),
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => decide(r, 'reject', 'adventures.rejected') }, t('adventures.reject')))),
  (row) => { row.querySelector('.approve').disabled = full; });

  function show(now) {
    const { joinRequests, players, maxPlayers, maxPlayersLimit } = now;
    full = players.length >= maxPlayers;
    rows(joinRequests);
    none.hidden = joinRequests.length > 0;
    fullHint.hidden = !full || joinRequests.length === 0;
    fullHint.textContent = {
      raise: t('adventures.fullHint'),
      ceiling: plural('adventures.fullAtCeiling', maxPlayersLimit, { max: maxPlayersLimit }),
      running: t('adventures.fullRunning'),
    }[whenFull(now)];
  }

  function update(fresh) {
    // Somebody else may have decided on the request the host is at.
    holdFocus(list, heading, () => show(fresh));
  }

  show(adventure);
  return { node: el('section', { class: 'card' }, heading, none, list, fullHint), update };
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
  const heading = el('h1', {}, t('adventures.adminTitle'));
  const host = el('div');
  const answers = answerBar();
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
    holdRow(host, heading, () => host.replaceChildren(list()));
  }

  function list() {
    const shown = adminAdventureRows(adventures, stateFilter.value, sortBy.value);
    if (adventures.length === 0) return el('p', { class: 'muted' }, t('adventures.adminNone'));
    if (shown.length === 0) return el('p', { class: 'muted' }, t('adventures.adminNoneInState'));
    return dataTable(
      [t('adventures.field.title'), t('adventures.host'), t('users.status'), t('adventures.playersShort'), t('adventures.lastActivity'),
        { name: t('usage.tokensColumn'), class: 'num' }, t('adventures.created'), { name: t('users.actions'), class: 'table-actions' }],
      shown.map((a) => [
        [a.title, ' ', failedBadge(a)],
        a.hostName,
        badge('state', t(`adventures.state.${a.state}`)),
        String(a.playerCount),
        formatDate(a.lastActivityAt),
        usageDetails(a.usage),
        formatDate(a.createdAt),
        [el('a', { class: 'btn btn-small', href: `#/admin/adventures/${a.id}/calls` }, t('calls.open')),
          el('a', { class: 'btn btn-small', href: `#/admin/adventures/${a.id}/memory` }, t('memory.open')),
          exportLink('btn btn-small', `/api/admin/adventures/${a.id}/export/markdown`, t('export.storyShort'), answers),
          exportLink('btn btn-small', `/api/admin/adventures/${a.id}/export/json`, t('export.dataShort'), answers),
          rebuildButton(a.id, answers.begin),
          confirmButton(t('common.delete'), t('common.confirmDelete'), async () => {
            const answer = answers.begin();
            try { await api('DELETE', `/api/admin/adventures/${a.id}`); answers.signedIn(); await load(); await jobs.load(); }
            catch (error) { answer.refused(error); }
          })],
      ]),
      shown.map((a) => a.id));
  }

  async function load() {
    adventures = await api('GET', '/api/admin/adventures');
    render();
  }

  await Promise.all([load(), jobs.load()]);
  const view = el('div', { class: 'stack table-page' },
    heading,
    el('p', { class: 'muted' }, t('adventures.adminIntro')),
    el('div', { class: 'inline-form list-controls' },
      field(t('adventures.filterState'), stateFilter),
      field(t('adventures.sortBy'), sortBy)),
    host,
    jobs,
    answers.node);
  view.cleanup = answers.stop;
  return titled(view, t('adventures.adminTitle'));
}
