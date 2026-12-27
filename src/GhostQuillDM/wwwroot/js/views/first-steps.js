// An admin's first steps on a new server (#122, docs/spec.md §8): add a provider, create an adventure, invite people. The start page shows them as a
// list until all of them are done, judged by what the server has, or until the admin hides it. Also what a page says while there is no provider yet.
import { api } from '../api.js';
import { linkTo } from '../copy.js';
import { announce, el, holdFocus, holdView } from '../dom.js';
import { t } from '../i18n.js';
import { onlyHereText } from '../invite.js';
import { fetchList } from '../notify.js';
import { isHostsSetup, setupUrl } from '../settings-draft.js';

const PROVIDERS = '#/admin/providers';
const USERS = '#/admin/users';
const SETTINGS = '#/admin/settings';
const NEW_ADVENTURE = '#/adventures/new';

const isAdmin = (app) => app?.me?.isAdmin === true;
const hosted = (adventures) => adventures.filter((a) => a.role === 'host' && a.state !== 'finished').sort((a, b) => b.id - a.id);

/** What to do about a missing provider: an admin gets the way there, everybody else is told to ask one. */
export const whoAddsProvider = (app) => (isAdmin(app) ? el('a', { href: PROVIDERS }, t('noProvider.add')) : t('noProvider.ask'));

/** That there is no provider (`text`), and what to do about it. */
export const noProviderLine = (app, text = t('noProvider.text')) => [text, ' ', whoAddsProvider(app)];

export const noProviderNote = (app) => el('p', { class: 'msg msg-info no-provider' }, noProviderLine(app));

// ---- Hidden

const KEY = 'gq.firstSteps';
// Without site data the list stays hidden while the page is open.
const hiddenHere = new Set();
// The name too: the id of a deleted user can be given to the next one who registers.
const keyOf = ({ id, username }) => `${KEY}.${id}.${username}`;

function isHidden(user) {
  if (hiddenHere.has(keyOf(user))) return true;
  try { return localStorage.getItem(keyOf(user)) === 'hidden'; } catch { return false; }
}

function hide(user) {
  hiddenHere.add(keyOf(user));
  try { localStorage.setItem(keyOf(user), 'hidden'); } catch { /* storage unavailable */ }
}

// ---- The steps

const hasProvider = async () => (await api('GET', '/api/adventures/providers')).length > 0;

/**
 * What the server has of each step, for an admin with these `adventures` of their own; throws when one of them cannot be told. An adventure counts
 * whoever hosts it, and people have been invited once somebody else is an active user. `open`: whether they can register.
 */
async function lookAtSteps(app, adventures) {
  const [provider, people, adventure, { open }] = await Promise.all([
    hasProvider(),
    api('GET', '/api/admin/users').then((users) => users.some((u) => u.id !== app.me.id && u.status === 'active')),
    adventures.length > 0 || api('GET', '/api/admin/adventures').then((all) => all.length > 0),
    api('GET', '/api/auth/registration'),
  ]);
  return { provider, adventure, people, open };
}

/** The steps in their order, each with whether it is `done`, what it is for and where it is done: `links` as [address, label], the main one first. */
function stepsOf(done, adventures) {
  const [mine] = hosted(adventures);
  const invite = mine && [isHostsSetup(mine) ? setupUrl(mine.id, 'players') : `#/adventures/${mine.id}/invite`, t('firstSteps.toInvite')];
  const onlyHere = onlyHereText();
  const register = !done.open ? t('firstSteps.people.closed')
    : onlyHere ? t('firstSteps.people.serverHere') : t('firstSteps.people.server', { address: linkTo('') });
  return [
    { name: 'provider', done: done.provider, says: [t('firstSteps.provider.why')], links: [[PROVIDERS, t('firstSteps.toProviders')]] },
    { name: 'adventure', done: done.adventure, says: [t('firstSteps.adventure.why')], links: [[NEW_ADVENTURE, t('adventures.new')]] },
    {
      name: 'people', done: done.people,
      says: [
        register, t('firstSteps.people.adventure'), done.open && t('firstSteps.people.newcomers'), onlyHere, !done.people && t('firstSteps.people.done'),
      ].filter(Boolean),
      links: [!done.open && [SETTINGS, t('firstSteps.toSettings')], invite, [USERS, t('firstSteps.toUsers')]].filter(Boolean),
    },
  ];
}

const nextOf = (steps) => steps.find((step) => !step.done);
const titleOf = (step) => t(`firstSteps.${step.name}`);
const linksOf = (step, main) => step.links.map(([href, label], i) => el('a', { class: main && i === 0 ? 'btn btn-primary' : 'btn', href }, label));

function stepsCard(steps, onHide) {
  const next = nextOf(steps);
  return el('section', { class: 'card first-steps' },
    el('h2', {}, t('firstSteps.title')),
    el('p', { class: 'muted' }, t('firstSteps.intro')),
    el('ol', { class: 'first-steps-list' }, steps.map((step, i) => el('li', {
      class: step.done ? 'done' : step === next ? 'next' : null, 'aria-current': step === next ? 'step' : null,
    },
    step.done
      ? el('span', { class: 'step-number', role: 'img', 'aria-label': t('setup.mark.ok') }, '✓')
      : el('span', { class: 'step-number', 'aria-hidden': 'true' }, String(i + 1)),
    el('div', {},
      el('strong', {}, titleOf(step)), step === next ? [' ', el('span', { class: 'badge badge-turn' }, t('firstSteps.next'))] : null,
      step.says.map((line) => el('p', {}, line)),
      el('div', { class: 'actions' }, linksOf(step, step === next)))))),
    el('div', { class: 'actions' }, el('button', { type: 'button', class: 'btn btn-small', onclick: onHide }, t('firstSteps.hide'))),
    el('small', { class: 'hint' }, t('firstSteps.hideHint')));
}

/**
 * What the start page says before the list of adventures: to an admin their first steps; while there is no provider, to whoever hosts an adventure or
 * has none yet, that one is missing. `update(adventures)` looks again, as long as something is still open, and is done once that is on the page; what
 * cannot be told is not shown, or stays as it was. What changes by itself is announced. `heading` gets the focus when what had it goes away.
 */
export function startNotes(app, heading) {
  const node = el('div', { class: 'start-notes' });
  const user = app.me;
  const wantsSteps = () => isAdmin(app) && !isHidden(user);
  const mayHost = () => own.length === 0 || hosted(own).length > 0;
  let done = null;
  let own = [];
  let looks = 0;
  // The newest look, for whoever waits for one that it has overtaken.
  let newest = null;
  let shown = '';

  function show() {
    const steps = wantsSteps() ? stepsOf(done, own) : null;
    const open = steps !== null && nextOf(steps) !== undefined;
    const missing = !open && !done.provider && mayHost();
    // Only a change touches the page.
    const now = open ? JSON.stringify(steps) : String(missing);
    if (now === shown) return;
    shown = now;
    const parts = open ? [stepsCard(steps, () => { hide(user); show(); })] : missing ? [noProviderNote(app)] : [];
    holdView(node, () => holdFocus(node, heading, () => node.replaceChildren(...parts)));
  }

  /** Says what has changed since `before`, if that was on the page. */
  function tell(before) {
    const [list, note] = ['.first-steps', '.no-provider'].map((part) => node.querySelector(part) !== null);
    return () => {
      if (list && wantsSteps()) {
        const now = stepsOf(done, own);
        if (!nextOf(now)) announce(t('firstSteps.allDone'));
        else now.filter((step) => step.done && !before[step.name]).forEach((step) => announce(t('firstSteps.stepDone', { step: titleOf(step) })));
      } else if (note && done.provider) {
        announce(t('noProvider.gone'));
      }
    };
  }

  async function look() {
    const steps = wantsSteps();
    // Nothing to ask for: all is there, or a note would not be for this user. The list may have been hidden in another tab.
    if (steps ? done?.provider && done.adventure && done.people : done?.provider || !mayHost()) {
      if (done) show();
      return null;
    }
    const mine = ++looks;
    let found = null;
    try {
      found = steps ? await lookAtSteps(app, own) : { provider: await hasProvider() };
    } catch (error) {
      if (mine === looks && steps && error.status === 403 && await lostRights(app, user)) return lookAgain();
      // Else the next copy of the list tries again.
    }
    if (mine !== looks) return newest;
    if (!found) return null;
    const changed = done && tell(done);
    done = found;
    show();
    // Not on the page the user has gone to meanwhile.
    if (node.isConnected) changed?.();
    return null;
  }

  function lookAgain() {
    newest = look();
    return newest;
  }

  function update(adventures) {
    own = adventures;
    return lookAgain();
  }

  return { node, update };
}

/** Whether the user is no longer an admin, although the page still took them for one. If it is another user by now, the app shows them their own screen. */
async function lostRights(app, user) {
  await app.lookAgain();
  return app.me?.id === user.id && app.me.username === user.username && !isAdmin(app);
}

/**
 * The way on once the first provider is saved: to the admin's own adventure, which has none chosen yet, else to the next of the first steps, else back
 * to the start page. What it `says`, and the `node` with that and the links, the main one first.
 */
export async function afterFirstProvider(app) {
  let says = t('firstSteps.saved');
  let links = [el('a', { class: 'btn btn-primary', href: '#/' }, t('firstSteps.toStart'))];
  try {
    const adventures = await fetchList();
    const [mine] = hosted(adventures);
    const next = mine || isHidden(app.me) ? undefined : nextOf(stepsOf(await lookAtSteps(app, adventures), adventures));
    if (mine) {
      says = t('firstSteps.savedChoose', { title: mine.title });
      links = [el('a', { class: 'btn btn-primary', href: isHostsSetup(mine) ? setupUrl(mine.id, 'rules') : `#/adventures/${mine.id}/settings` }, t('firstSteps.choose'))];
    } else if (next) {
      says = t('firstSteps.savedNext', { step: titleOf(next) });
      links = linksOf(next, true);
    }
  } catch {
    // The start page knows the way as well.
  }
  return { says, node: el('div', { class: 'msg msg-success after-provider' }, el('p', {}, says), el('div', { class: 'actions' }, links)) };
}
