// The page of an adventure (docs/spec.md §8): for the host once it has started, for its players in any state. It is sorted by what matters now (#126):
// what waits for the user, playing on, the group, and the rest folded. The host's setup is in setup.js, what both pages show in adventures.js.
import { answerBar } from '../answers.js';
import { api } from '../api.js';
import { deadlineForm, deadlineLine, formatDuration } from '../deadline.js';
import { announce, confirmButton, el, field, focusLost, headerEdge, holdFocus, holdOneOf, holdView, keptParts, message, place } from '../dom.js';
import { errorText, plural, t } from '../i18n.js';
import { watchRequests } from '../join-requests.js';
import { putInPlace, titled } from '../page-title.js';
import { isHostsSetup } from '../settings-draft.js';
import { storyUrl } from '../story-rounds.js';
import {
  badge, biblePanel, contextWarning, deleteParts, exportPanel, invitePanel, loadAdventure, requestsPanel, roleBadge, usagePanel,
} from './adventures.js';
import { signed } from './characters.js';
import { noProviderLine } from './first-steps.js';
import { foldedParts } from './folded.js';
import { groupPanel } from './group.js';
import { builderUrl } from './joining.js';
import { setupView } from './setup.js';
import { usageTotal } from './usage.js';

/**
 * One adventure: the host manages it, players see its settings; for the host of one in Setup its checklist. `loaded` is what {@link loadAdventure}
 * gave, if it was asked already; `part` is the folded part the address leads to. After a host action the same page is brought up to date, and what
 * has not changed stays as it is: what the user is typing, what is open, the focus and the place on the screen.
 */
export async function adventureView(app, id, { loaded = null, part = null } = {}) {
  const first = loaded ?? await loadAdventure(app, id);
  if (isHostsSetup(first.adventure)) return setupView(app, id, 'start', first);
  const isHost = first.adventure.role === 'host';
  const root = el('div', { class: 'adventure-page' });
  const answers = answerBar();
  const waiting = el('div', { class: 'waiting' });
  const playing = el('section', { class: 'card playing' });
  const group = groupPanel(app.me, run, answers);
  const folded = foldedParts(app, id, part);
  // What the page shows, its parts by name in their order, the host's warning about the context and open chapter, which
  // fill themselves, and the card with the join requests, while there can be any.
  let data = null;
  let parts = [];
  let context = null;
  let chapter = null;
  let requests = null;
  let watch = null;
  let reloads = 0;
  // Host actions under way, and whether the group has changed elsewhere meanwhile.
  let acting = 0;
  let behind = false;
  // The players the host has been told of.
  let told = first.adventure.players;
  // The host's setup, once it stands here instead.
  let instead = null;
  let left = false;

  /** Asks for everything the page shows and brings it up to date, or puts the host's setup in its place; whether the page shows the answer. */
  async function reload() {
    const mine = ++reloads;
    const fresh = await loadAdventure(app, id);
    // After two quick actions the page shows what the second one brings.
    if (left || instead || mine !== reloads) return false;
    if (isHostsSetup(fresh.adventure)) {
      watch?.stop();
      const setup = await setupView(app, id, 'start', fresh);
      if (left || instead) return false;
      instead = setup;
      putInPlace(root, instead);
      return false;
    }
    change(() => show(fresh));
    if (requests) watch?.goOn();
    else watch?.stop();
    return true;
  }

  /** Runs a host action and says what came of it. `about` is the id of the user it is about, if it is about one. */
  async function run(action, note, about) {
    const answer = answers.begin();
    acting++;
    try {
      await action();
      if (await reload()) {
        answer.worked(note);
        tellGroup(about);
      }
    } catch (error) {
      answer.refused(error);
    }
    acting--;
    if (behind) followGroup();
  }

  /** Announces how many players there are now if somebody came or went, except `about`: what the host did about them has been said. */
  function tellGroup(about) {
    const { players, maxPlayers } = data.adventure;
    const others = (list) => list.map((p) => p.id).filter((userId) => userId !== about).join();
    const isNews = others(players) !== others(told);
    told = players;
    if (isNews) announce(t('group.title', { count: players.length, max: maxPlayers }));
  }

  /**
   * Somebody came, went or built a character elsewhere (#130): the group and what waits are others too. An action under way comes first, as its answer
   * would take the place of this one. If this fails, the page still has the old group, so the next copy of the adventure list leads here again.
   */
  async function followGroup() {
    behind = acting > 0;
    if (behind || left || instead) return;
    try {
      if (await reload()) tellGroup();
    } catch { /* The next copy of the list tries again. */ }
  }

  /**
   * The deadline's countdown is over, or a minute has gone by: asks how the round stands, and what waits for the user follows. What is new there is
   * announced.
   */
  async function askRound() {
    const asked = reloads;
    let round;
    try {
      round = await api('GET', `/api/adventures/${id}/round`);
    } catch {
      return; // Keep what is shown; the next time tries again.
    }
    // A host action since then brings a newer answer.
    if (left || instead || asked !== reloads) return;
    data = { ...data, round };
    const before = [...waiting.childNodes];
    change(() => {
      place(waiting, waits(data));
      play(data);
    });
    for (const node of waiting.childNodes) if (!before.includes(node) && node.getAttribute('role') !== 'alert') announce(node.textContent);
  }

  /**
   * Changes the page while the user may be anywhere on it. What they are at stays where it is on the screen, or else the first part they can see below
   * the header; the page's own head only while it is there in full, so at the top of the page what is new comes into view. When the control with the
   * focus goes away, the focus goes to the one that has taken its place, or to the heading of its part.
   */
  function change(alter) {
    const nodeOf = (name) => parts.find((p) => p.name === name)?.node;
    const top = (node) => node.getBoundingClientRect().top;
    const bottom = (node) => node.getBoundingClientRect().bottom;
    const edge = headerEdge();
    const isInView = ({ name, node }) => (name === 'head' ? top(node) >= edge : bottom(node) > edge && bottom(node) > top(node));
    const focused = document.activeElement;
    const at = focused ? parts.find((p) => p.node.contains(focused))?.name : undefined;
    const isSeen = at !== undefined && bottom(focused) > edge && top(focused) < window.innerHeight;
    const inView = parts.find(isInView)?.name;
    const name = at && focused.getAttribute('name');
    const same = () => (name ? root.querySelector(`[name="${name}"]`) : null);
    holdOneOf([...(isSeen ? [() => focused, same, () => nodeOf(at)] : []), () => nodeOf(inView)], alter);
    if (at === undefined || !focusLost()) return;
    const headings = [nodeOf(at)?.querySelector('h2'), root.querySelector('h1')];
    for (const next of [same(), folded.summaryOf(at), ...headings]) {
      if (!next) continue;
      if (headings.includes(next)) next.tabIndex = -1;
      next.focus({ preventScroll: true });
      if (!focusLost()) return;
    }
  }

  const once = keptParts();

  /** The way to the provider among the settings. */
  const chooseProvider = () => el('button', { type: 'button', class: 'link', onclick: () => folded.show('settings') }, t('waits.chooseProvider'));

  /**
   * What waits for this user, the most urgent first; nothing when nothing does. The join requests come last: many of them must not push the rest off
   * the first screen.
   */
  function waits({ adventure, providers, characters, round }) {
    const { state } = adventure;
    if (state === 'finished') return [];
    const feed = `#/adventures/${id}/feed`;
    const says = (kind, role, ...text) => el('p', { class: `msg msg-${kind}`, role }, ...text);
    const list = [];
    if (isHost && state === 'active' && round.phase === 'failed') {
      list.push(once('failed', round.error, () => says('error', 'alert', t('phase.failedHost', { reason: errorText(round.error) }), ' ',
        el('a', { href: feed }, t('waits.retry')))));
    }
    if (isHost && !providers.some((p) => p.id === adventure.providerId)) {
      list.push(once('no provider', providers.length, () => (providers.length === 0
        ? says('error', 'alert', noProviderLine(app, t('noProvider.running')))
        : says('error', 'alert', t('waits.noProvider'), ' ', chooseProvider()))));
    }
    if (isHost && state === 'active' && round.deadline?.state === 'waiting') {
      list.push(once('deadline passed', round.round, () => says('info', 'status', t('waits.deadline'), ' ', el('a', { href: feed }, t('waits.start')))));
    }
    if (context) list.push(context);
    const mine = characters.find((c) => c.player?.id === app.me.id);
    // First of all a player needs somebody to play (#116); the host may do without.
    if (!isHost && !mine) list.push(once('build', null, () => buildFirst(id)));
    if (mine?.dead) {
      list.push(once('dead', mine.name, () => says('info', 'status', t('phase.dead', { name: mine.name }), ' ',
        el('a', { href: builderUrl(id) }, t('characters.buildNew')))));
    }
    if (state === 'setup') list.push(once('preparing', null, () => message('info', t('setup.playerNote'))));
    // Your turn: the player phase is open and this user's character has not acted yet.
    // Fields without a value are left out of the JSON, so a user without a character has myCharacterId undefined.
    if (state === 'active' && round.phase === 'players' && round.myCharacterId != null && !round.myAction) {
      list.push(once('turn', round.round, () => says('info your-turn-hint', 'status',
        el('strong', {}, t('phase.yourTurn')), ' ', el('a', { href: feed }, t('phase.goWrite', { number: round.round })))));
    }
    if (requests && adventure.joinRequests.length > 0) list.push(requests.node);
    return list;
  }

  /** Playing on: the story, a break, and for the host the turn deadline and the chapter. */
  function play({ adventure, round }) {
    const { state } = adventure;
    const goesOn = state === 'active' || state === 'paused';
    const list = [
      once('play heading', goesOn, () => el('h2', {}, t(goesOn ? 'play.title' : 'play.story'))),
      once('play actions', state, () => el('div', { class: 'actions' },
        el('a', { class: 'btn btn-primary', href: `#/adventures/${id}/feed` }, t('feed.open')),
        state === 'finished' ? el('a', { class: 'btn', href: storyUrl(id, 0) }, t('soFar.beginning')) : null,
        state === 'setup' ? null : el('a', { class: 'btn', href: `#/adventures/${id}/codex` }, t('codex.open')),
        isHost && goesOn ? pauseButton(id, state === 'paused', run) : null)),
    ];
    if (state === 'paused' || state === 'finished' || (isHost && state === 'active')) {
      list.push(once('play hint', state, () => el('p', { class: 'muted' }, t(`lifecycle.${state}Hint`))));
    }
    if (state !== 'finished') {
      // In Setup no round is under way.
      const part = once('deadline', state === 'setup', () => deadlinePart(id, state === 'setup', isHost ? run : null, askRound));
      part.show(adventure.turnDeadlineSeconds ?? null, state === 'setup' ? null : round.deadline ?? null);
      list.push(part);
    }
    if (isHost && state !== 'finished') list.push(chapter ??= chapterPart(id, answers));
    place(playing, list);
  }

  // The form for the provider that is on the page.
  let provider = null;

  /** What is needed now and then, each part folded behind its heading. */
  function rest({ adventure, providers }) {
    const { state, providerId, turnDeadlineSeconds, inviteCode } = adventure;
    const finished = state === 'finished';
    const settings = { name: 'settings', node: once('settings', [providerId, providers, turnDeadlineSeconds, finished], () => folded.fold('settings',
      el('section', { class: 'card' },
        el('h2', {}, t('part.settings')),
        isHost && !finished ? once('provider', [providerId, providers], () => (provider = providerForm(app, adventure, providers, run, provider?.chosen()))) : null,
        settingsSummary(adventure, providers)),
      isHost ? t('part.settingsHost', { name: providerName(providers, providerId) }) : t('part.settingsLine'),
      // While the host is still preparing it, this is what there is to see.
      { unfolded: state === 'setup' })) };
    if (!isHost) return [settings];
    return [
      { name: 'bible', node: once('bible', finished, () => folded.fold('bible', biblePanel(adventure, answers), t('part.bible'), { draft: `${id}/bible` })) },
      ...(finished ? [] : [{ name: 'invite', node: once('invite', inviteCode, () => folded.fold('invite', invitePanel(adventure, run), t('part.invite'))) }]),
      settings,
      { name: 'usage', node: once('usage', null, () => foldedUsage(id, folded), (node) => node.refresh()) },
      ...(finished ? [] : [{ name: 'export', node: once('export', finished, () => folded.fold('export', exportPanel(adventure, answers), t('part.export'))) }]),
      { name: 'end', node: once('end', finished, () => folded.fold('end', endPanel(id, finished, run, answers), t(finished ? 'part.delete' : 'part.end'))) },
    ];
  }

  /** Fills the page, or brings it up to date. */
  function show(fresh) {
    data = fresh;
    const { adventure, characters } = data;
    const finished = adventure.state === 'finished';
    if (!isHost || finished) requests = null;
    else if (requests) requests.update(adventure);
    else requests = requestsPanel(adventure, run);
    if (!isHost || finished) context = null;
    else if (context) context.check();
    else context = contextWarning(id, chooseProvider, change);
    chapter?.refresh();
    place(waiting, waits(data));
    play(data);
    group.update(adventure, characters);
    parts = [
      { name: 'head', node: once('head', [adventure.title, adventure.state], () => pageHead(adventure)) },
      { name: 'waiting', node: waiting },
      // A finished adventure is read-only: taking its story along is what is left to do, so the export comes first.
      ...(isHost && finished ? [{ name: 'export', node: once('export', finished, () => exportPanel(adventure, answers)) }] : []),
      { name: 'playing', node: playing },
      { name: 'group', node: group.node },
      ...rest(data),
    ];
    // The bar is no part: it stands on the screen, not on the page.
    place(root, [...parts.map((p) => p.node), answers.node]);
    titled(root, t('page.adventure'), adventure.title);
  }

  show(first);
  if (part && folded.has(part)) root.firstField = { focus: () => folded.show(part) };
  root.shown = () => {
    if (!requests) return;
    // What waits changes, and the group; what the host is typing, the focus and what they were asked stay. The page has the new players only once it has
    // their characters too, and the new state (`data.state` until then) only once it has everything else of it.
    watch = watchRequests(app, id, () => ({ ...data.adventure, state: data.state ?? data.adventure.state, characters: data.characters }), ({ players, state, ...changes }, group) => {
      data = { ...data, state, adventure: { ...data.adventure, ...changes } };
      change(() => {
        requests.update({ ...data.adventure, players, state });
        place(waiting, waits(data));
      });
      if (group) followGroup();
    }, answers);
  };
  root.cleanup = () => {
    left = true;
    watch?.stop();
    answers.stop();
    instead?.cleanup?.();
  };
  return root;
}

const pageHead = (adventure) => el('div', { class: 'page-head' },
  el('div', {},
    el('h1', {}, adventure.title),
    el('div', { class: 'adventure-meta' },
      roleBadge(adventure.role),
      badge('state', t(`adventures.state.${adventure.state}`)),
      el('span', {}, t(`adventures.language.${adventure.language}`)),
      el('span', {}, t('adventures.hostedBy', { name: adventure.host.username })))),
  el('div', { class: 'actions' }, el('a', { class: 'btn', href: '#/' }, t('adventures.back'))));

/** What a player without a character does next, at the top of the adventure's page. */
const buildFirst = (id) => el('section', { class: 'card build-first' },
  el('h2', {}, t('characters.buildFirstTitle')),
  el('p', {}, t('characters.buildFirst')),
  el('div', { class: 'actions' }, el('a', { class: 'btn btn-primary', href: builderUrl(id) }, t('characters.build'))));

function pauseButton(id, paused, run) {
  const [action, note] = paused ? ['resume', 'lifecycle.resumed'] : ['pause', 'lifecycle.pausedNote'];
  return el('button', { type: 'button', class: 'btn', name: 'pause', onclick: () => run(() => api('POST', `/api/adventures/${id}/${action}`), t(note)) },
    t(`lifecycle.${action}`));
}

/**
 * The provider is, beside the turn deadline, the one setting the host may change after the start, e.g. when an admin deleted the one in use. `begun` is
 * what the form before this one had `chosen()`: a choice not saved yet.
 */
function providerForm(app, adventure, providers, run, begun) {
  const provider = el('select', { name: 'providerId', 'aria-label': t('adventures.field.provider') },
    adventure.providerId == null ? el('option', { value: '', selected: true }, t('adventures.noProvider')) : null,
    providers.map((p) => el('option', { value: p.id, selected: p.id === adventure.providerId }, p.name)));
  const form = el('form', { class: 'inline-form provider-form', novalidate: true },
    field(t('adventures.field.provider'), provider, providers.length === 0 ? noProviderLine(app, t('noProvider.running')) : t('lifecycle.providerHint')),
    el('button', { type: 'submit', class: 'btn', name: 'saveProvider' }, t('common.save')));
  const saved = provider.value;
  if (providers.some((p) => String(p.id) === begun)) provider.value = begun;
  form.chosen = () => (provider.value === saved ? null : provider.value);
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    run(() => api('PUT', `/api/adventures/${adventure.id}/provider`, { providerId: provider.value ? Number(provider.value) : null }),
      t('lifecycle.providerSaved'));
  });
  return form;
}

/**
 * The turn deadline (#12): the host's setting, which they may change here once it has started (run is null for players, who only see
 * it), and the time left in the round's player phase, counting down live. `show(seconds, deadline)` brings both up to date.
 */
function deadlinePart(id, isSetup, run, askRound) {
  // The page has no feed: when the countdown reaches zero, and every minute, it asks for the round again (the turn may have started, or the
  // deadline found nobody acting), until the page is left.
  const line = deadlineLine(() => setTimeout(() => { if (node.isConnected) askRound(); }, 2000));
  const hint = el('p', { class: 'muted' });
  const form = run ? deadlineForm(id, run) : null;
  const node = el('div', { class: 'play-part deadline-panel' },
    el('h3', {}, t('deadline.title')),
    hint, line.node, form);
  node.show = (seconds, deadline) => {
    hint.textContent = seconds === null ? t('deadline.noneHint') : t('deadline.setHint', { duration: formatDuration(seconds) });
    line.update(deadline);
    form?.show(seconds);
  };
  if (!isSetup) {
    const poll = setInterval(() => (node.isConnected ? askRound() : clearInterval(poll)), 60_000);
  }
  return node;
}

/**
 * The host's chapter control (#21, ADR-0027): the open chapter (its number, where it began, its rounds so far) and "end chapter", which closes it
 * with the next round to become final; the summary and the synopsis are written in the background then. Players see none of it. It fills
 * itself, so the rest of the page neither waits for it nor breaks when it fails; `refresh()` asks again. What comes of ending it stands here, so nothing
 * older stays in the page's `answers`.
 */
function chapterPart(id, answers) {
  const heading = el('h3', {}, t('chapter.title'));
  const body = el('div', { 'aria-live': 'polite' });
  const status = el('div');
  let shown = null;
  let asked = 0;
  const show = (chapter) => {
    status.replaceChildren();
    if (JSON.stringify(chapter) === shown) return;
    shown = JSON.stringify(chapter);
    const facts = chapterFacts(chapter, async () => {
      answers.begin();
      status.replaceChildren();
      try {
        // An answer about the chapter that was asked for before this one is there may still have it open.
        show(await api('POST', `/api/adventures/${id}/chapter/end`).finally(() => { asked++; }));
      } catch (error) {
        status.replaceChildren(message('error', errorText(error.code)));
      }
    });
    // It comes after the page: whoever is further down stays there. The button to end it goes once it was pressed.
    holdView(body, () => holdFocus(body, heading, () => body.replaceChildren(...facts)));
  };
  const node = el('div', { class: 'play-part chapter-panel' }, heading, body, status);
  node.refresh = async () => {
    const mine = ++asked;
    try {
      const chapter = await api('GET', `/api/adventures/${id}/chapter`);
      if (mine === asked) show(chapter);
    } catch (error) {
      if (mine === asked) status.replaceChildren(message('error', errorText(error.code)));
    }
  };
  node.refresh();
  return node;
}

/**
 * The open chapter's lines, and "end chapter" (a second click confirms; `end` runs then), or the round the host ended it with, or, while none of its
 * rounds is final yet, that it has just begun (ending it then would make a chapter of one round).
 */
export function chapterFacts(chapter, end) {
  return [
    el('p', {}, plural('chapter.open', chapter.rounds, { number: chapter.number, from: chapter.fromRound, rounds: chapter.rounds })),
    el('p', { class: 'muted' }, t('chapter.hint', { fallback: chapter.fallbackRounds })),
    chapter.endsWith != null
      ? message('info', t('chapter.ending', { round: chapter.endsWith }))
      : chapter.canEnd
        ? el('div', { class: 'actions' }, confirmButton(t('chapter.end'), t('chapter.endConfirm'), end, 'btn'))
        : el('p', { class: 'muted' }, t('chapter.justStarted')),
  ];
}

/** The token totals, folded, with the total beside the heading once it is there. */
function foldedUsage(id, folded) {
  const total = el('span');
  return folded.fold('usage', usagePanel(id, (usage) => { total.textContent = `${t('part.usageTotal', { total: usageTotal(usage) })} `; }),
    [total, t('part.usage')]);
}

/** What ends the adventure: the host finishes it, and deletes it. Once it is finished only the second is left. */
function endPanel(id, finished, run, answers) {
  if (finished) return el('section', { class: 'card danger-zone' }, deleteParts(id, answers, 'h2'));
  return el('section', { class: 'card danger-zone' },
    el('h2', {}, t('part.endTitle')),
    el('p', { class: 'muted' }, t('lifecycle.finishHint')),
    confirmButton(t('lifecycle.finish'), t('lifecycle.confirmFinish'), () => run(() => api('POST', `/api/adventures/${id}/finish`), t('lifecycle.finishedNote'))),
    deleteParts(id, answers, 'h3'));
}

function providerName(providers, id) {
  return providers.find((p) => p.id === id)?.name ?? t('adventures.noProvider');
}

function settingsSummary(adventure, providers) {
  const row = (label, value) => [el('dt', {}, label), el('dd', {}, value || '—')];
  return el('dl', { class: 'facts' },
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
    row(t('deadline.field'), adventure.turnDeadlineSeconds == null ? t('deadline.none') : formatDuration(adventure.turnDeadlineSeconds)));
}
