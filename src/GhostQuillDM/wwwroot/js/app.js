import { api } from './api.js';
import { el, focusLost, message } from './dom.js';
import { errorText, initialLanguage, language, setLanguage, t } from './i18n.js';
import { loginView, passwordForm, pendingView, registerView } from './views/auth.js';
import { accountView } from './views/home.js';
import { adminAdventuresView, adventureListView, adventureView, newAdventureView } from './views/adventures.js';
import { joinView, waitingView } from './views/joining.js';
import { feedView } from './views/feed.js';
import { characterBuilderView, characterSheetView } from './views/characters.js';
import { usersView } from './views/users.js';
import { providersView } from './views/providers.js';
import { systemView } from './views/system.js';
import { callDetailView, callLogView } from './views/calls.js';
import { memoryView } from './views/memory.js';
import { codexView } from './views/codex.js';
import { settingsView } from './views/settings.js';
import { setupView } from './views/setup.js';
import { inviteAt, inviteUrl, keepInvite, keptInvite } from './invite.js';
import { startNotifications, stopNotifications, watchList } from './notify.js';
import { dropEndedDrafts, endDrafts, hasSetupDraft, leaveDrafts, onSessionChange, onSignIn, settleDrafts, startDrafts, tellSignIn } from './drafts.js';
import { showTitle, titled } from './page-title.js';
import { keepPlace, newlyVisited, placeHere, returnTo } from './scroll-place.js';
import { STEPS } from './settings-draft.js';

const main = document.getElementById('app');
const nav = document.getElementById('nav');
const langSelect = document.getElementById('lang');
const themeButton = document.getElementById('theme');

const ROUTES = {
  '/': adventureListView,
  '/adventures/new': newAdventureView,
  '/join': (app) => joinView(app),
  '/account': accountView,
  '/admin/users': usersView,
  '/admin/settings': settingsView,
  '/admin/providers': providersView,
  '/admin/adventures': adminAdventuresView,
  '/admin/system': systemView,
  '/admin/calls': (app) => callLogView(app, null),
};

/** Routes with a parameter, e.g. #/adventures/12, a step of its setup #/adventures/12/setup/story, its feed #/adventures/12/feed, its Codex #/adventures/12/codex, or #/adventures/12/characters/3. */
function paramRoute(path) {
  const calls = /^\/admin\/adventures\/(\d+)\/calls$/.exec(path);
  if (calls) return (app) => callLogView(app, Number(calls[1]));
  const memory = /^\/admin\/adventures\/(\d+)\/memory$/.exec(path);
  if (memory) return (app) => memoryView(app, Number(memory[1]));
  const call = /^\/admin\/calls\/(\d+)$/.exec(path);
  if (call) return (app) => callDetailView(app, Number(call[1]));
  const adventure = /^\/adventures\/(\d+)$/.exec(path);
  if (adventure) return (app) => adventureView(app, Number(adventure[1]));
  const setup = /^\/adventures\/(\d+)\/setup(?:\/(.*))?$/.exec(path);
  // A step that does not exist leads to the checklist, which has the way to every step.
  if (setup) return (app) => setupView(app, Number(setup[1]), STEPS.find((step) => step === setup[2]) ?? 'start');
  const waiting = /^\/adventures\/(\d+)\/waiting$/.exec(path);
  if (waiting) return (app) => waitingView(app, Number(waiting[1]));
  const feed = /^\/adventures\/(\d+)\/feed$/.exec(path);
  if (feed) return (app) => feedView(app, Number(feed[1]));
  const codex = /^\/adventures\/(\d+)\/codex$/.exec(path);
  if (codex) return (app) => codexView(app, Number(codex[1]));
  const builder = /^\/adventures\/(\d+)\/characters\/new$/.exec(path);
  if (builder) return (app) => characterBuilderView(app, Number(builder[1]));
  const sheet = /^\/adventures\/(\d+)\/characters\/(\d+)$/.exec(path);
  return sheet ? (app) => characterSheetView(app, Number(sheet[1]), Number(sheet[2])) : null;
}
// Screens for signed-out visitors. Routing only picks a screen; the server enforces every rule.
const ANONYMOUS_ROUTES = { '/register': registerView };

const app = {
  me: null,
  current: null,
  // Set by a page that stays when the session ends, and taken back by it: `resume` is what it does once its user is known to be signed in, `ended`
  // whether it has noticed that they no longer are.
  resume: null,
  ended: false,

  /** Asks who is signed in and shows the screen for them; `navigated`: see {@link render}. */
  refresh(navigated = true) {
    return askWho({ show: true, navigated });
  },

  /** Something on the page says that its user may no longer be the one who is signed in: finds out, and acts on it ({@link askWho}). */
  lookAgain: () => askWho(),

  /** Somebody has signed in or registered in this tab, or an admin has unlocked them. */
  async signedIn(me) {
    known();
    const shown = showFor(me);
    tellSignIn();
    await shown;
  },

  async logout() {
    await api('POST', '/api/auth/logout').catch(() => {});
    endDrafts();
    known();
    this.me = null;
    location.hash = '#/login';
    await render(true);
  },
};

function route() {
  const path = location.hash.replace(/^#/, '') || '/';
  return path;
}

const isIn = (me) => me?.status === 'active' && !me.mustChangePassword;

/** Changes the address in place: the page is shown anyway. */
const setAddress = (hash) => history.replaceState(history.state, '', hash);

/**
 * Where an invite link leads somebody who is signed in: to the join form, also from the form for a new account, and from the start page when they
 * had to wait for an admin first and have signed in again since.
 */
function followInvite() {
  if (!app.me) return;
  const invite = inviteAt(route());
  const code = invite?.register ? invite.code : isIn(app.me) && route() === '/' ? keptInvite(app.me) : null;
  if (code !== null) setAddress(inviteUrl(code));
}

/** The address whose page is shown at `path`: one that leads nowhere, and an admin's for anybody else, shows the start page. */
function pageAt(path) {
  const known = path in ROUTES || paramRoute(path) !== null || inviteAt(path) !== null;
  return known && (app.me.isAdmin || !path.startsWith('/admin/')) ? path : '/';
}

/** The entry of the menu that the page at `path` belongs to; a single call says so itself, once it is known whether it has an adventure. */
function areaOf(path) {
  if (path === '/account') return path;
  if (path.startsWith('/admin/calls')) return path === '/admin/calls' ? '/admin/system' : null;
  return /^\/admin\/\w+/.exec(path)?.[0] ?? '/';
}

/** Marks the current page in the menu, or on a sub-page the area it belongs to. */
function markNav() {
  const page = pageAt(route());
  const area = app.current?.area ?? areaOf(page);
  for (const link of nav.querySelectorAll('a')) {
    const href = link.getAttribute('href').slice(1);
    if (href === area) link.setAttribute('aria-current', href === page ? 'page' : 'true');
    else link.removeAttribute('aria-current');
  }
}

function renderNav() {
  const me = app.me;
  if (!isIn(me)) {
    nav.replaceChildren(me ? el('button', { type: 'button', class: 'link', onclick: () => app.logout() }, t('nav.logout')) : '');
    return;
  }
  const link = (href, label) => el('a', { href: `#${href}` }, label);
  const admin = me.isAdmin
    ? [link('/admin/users', t('nav.users')), link('/admin/settings', t('nav.settings')), link('/admin/providers', t('nav.providers')),
      link('/admin/adventures', t('nav.adminAdventures')), link('/admin/system', t('nav.system'))]
    : [];
  // replaceChildren would print null as text, so admin links are added only for admins.
  nav.replaceChildren(
    link('/', t('nav.home')),
    link('/account', t('nav.account')),
    ...admin,
    el('button', { type: 'button', class: 'link', onclick: () => app.logout() }, t('nav.logout')));
  markNav();
}

/** What stands in place of a page that could not be loaded. */
const errorPage = (error) => titled(
  el('div', { class: 'stack' }, el('h1', {}, t('page.error')), message('error', errorText(error.code))), t('page.error'));

let renderSeq = 0;
let unwatchStarts = null;

/**
 * Unsaved settings outlive the start of their adventure until its opening is written. The open feed does not look after them, so the adventure
 * list (asked for every minute) tells when they can go; until then closing the tab warns.
 */
function watchStarts() {
  unwatchStarts?.();
  unwatchStarts = null;
  if (!app.me || !hasSetupDraft()) return;
  unwatchStarts = watchList((adventures) => {
    adventures.forEach(settleDrafts);
    if (!hasSetupDraft()) watchStarts();
  });
}

/**
 * Puts the focus where a screen starts: at its `firstField`, for one that is there to be typed into, else at its heading. The first page of the tab
 * takes the focus only for such a field, and only if the user has not put it anywhere yet; the same screen shown again leaves it alone.
 */
function focusStart(view, navigated, first) {
  if (main.contains(document.activeElement)) return;
  if (view.firstField && (navigated || (first && focusLost()))) {
    view.firstField.focus();
    return;
  }
  const heading = navigated ? main.querySelector('h1') : null;
  if (!heading) return;
  heading.tabIndex = -1;
  heading.focus({ preventScroll: true });
}

/**
 * Shows the current route's screen; `navigated`: another screen than before, so the keyboard and screen readers start at its beginning
 * ({@link focusStart}); `fromTop`: it was not visited before, so it starts at its top, not where the user was on it.
 */
async function render(navigated = false, fromTop = false) {
  const seq = ++renderSeq;
  if (app.current?.cleanup) app.current.cleanup();
  app.current = null;
  renderNav();
  // Browser notifications (#28) run for a signed-in user who opted in in this browser, on every screen.
  if (isIn(app.me)) startNotifications(app.me.id);
  else stopNotifications();
  watchStarts();
  const path = route();
  const invite = inviteAt(path);
  let view;
  try {
    if (!app.me && invite) view = await (invite.register ? registerView : loginView)(app, invite);
    else if (!app.me) view = await (ANONYMOUS_ROUTES[path] ?? loginView)(app);
    else if (app.me.status !== 'active') {
      if (invite) keepInvite(app.me, invite.code);
      view = pendingView(app, invite !== null || keptInvite(app.me) !== null);
    }
    else if (app.me.mustChangePassword) view = passwordForm(app, { forced: true });
    else if (invite) view = joinView(app, invite.code);
    else view = await (ROUTES[pageAt(path)] ?? paramRoute(path))(app);
  } catch (error) {
    if (seq !== renderSeq) return;
    if (error.status === 401) {
      app.me = null;
      clearPage();
      return render(true, true);
    }
    view = errorPage(error);
  }
  // A newer render started while this one was loading: drop this view (and stop anything it started).
  if (seq !== renderSeq) {
    view.cleanup?.();
    return;
  }
  keepPlace();
  app.current = view;
  main.replaceChildren(view);
  showTitle(view);
  if (view.area) markNav();
  view.shown?.();
  const place = placeHere();
  const anew = navigated || seq === 1;
  if (anew) window.scrollTo(0, 0);
  focusStart(view, navigated === true, seq === 1);
  // After the focus, as the browser scrolls to a field that gets it.
  if (anew && !fromTop && !view.opensItself && place > 0) returnTo(place, main);
}

/**
 * Takes the page off the screen, before the drafts of another user begin: a browser tells a field that goes away with the cursor in it that it has
 * changed, and its form would keep the text as a draft of theirs. Its title goes with it. A page still on its way no longer gets there either.
 */
function clearPage() {
  renderSeq++;
  app.current?.cleanup?.();
  app.current = null;
  keepPlace();
  main.replaceChildren();
  showTitle();
}

/** Shows the screen for `me`, who is signed in now, or for nobody. */
async function showFor(me, navigated = true) {
  const before = app.me;
  app.me = me;
  if (before && me && !isSame(before, me)) leaveDrafts();
  if (before) clearPage();
  if (me) startDrafts(me);
  else dropEndedDrafts();
  if (me && (location.hash === '#/login' || location.hash === '#/register')) location.hash = '#/';
  followInvite();
  if (me && me.uiLanguage !== language()) await applyLanguage(me.uiLanguage, false);
  await render(navigated, navigated);
}

let asked = 0;
// Whether a screen has to be shown whatever the answer is.
let owed = false;

/** Who is signed in is known without the server: what it was asked before says nothing any more. */
function known() {
  asked++;
  owed = false;
}

// The id alone does not do: the one of a deleted user can be given to the next one who registers.
const isSame = (a, b) => a.id === b.id && a.username === b.username;

/**
 * Asks who is signed in, which another tab may have changed (#120), and only the answer to the newest question counts, so whoever hears of a change
 * asks. Another user than this tab's gets their own screen, also in place of the sign-in form; for the same one a page that stayed goes on. Nobody:
 * everything stays as it is, unless `show` says that there has to be a screen for whoever it is.
 */
async function askWho({ show = false, navigated = true } = {}) {
  owed ||= show;
  const mine = ++asked;
  const me = await api('GET', '/api/auth/me').catch(() => null);
  if (mine !== asked) return;
  if (owed || (me && !(app.me && isSame(me, app.me)))) {
    owed = false;
    await showFor(me, navigated);
  } else if (me) {
    // Their rights may be others by now.
    app.me = me;
    if (!app.resume || !isIn(me)) return;
    startNotifications(me.id);
    app.resume();
  }
}

// Without site data the other tab cannot tell, so a page that stayed also asks when the user comes back to it, once for all the events that brings.
// The sign-in form does not: after a sign-out that never reached the server it would sign them in again.
let looking = false;
async function whenSeen() {
  if (looking || !app.ended || document.visibilityState !== 'visible') return;
  looking = true;
  try {
    await askWho();
  } finally {
    looking = false;
  }
}

async function applyLanguage(lang, persist) {
  await setLanguage(lang);
  langSelect.value = language();
  updateThemeButton();
  if (persist && app.me) await api('PUT', '/api/auth/me/language', { language: language() }).catch(() => {});
  if (app.me) app.me.uiLanguage = language();
}

// Theme: follow the OS by default; the button cycles system → light → dark.
const THEMES = ['system', 'light', 'dark'];
function currentTheme() {
  try { return THEMES.includes(localStorage.getItem('gq.theme')) ? localStorage.getItem('gq.theme') : 'system'; } catch { return 'system'; }
}
function applyTheme(theme) {
  if (theme === 'system') delete document.documentElement.dataset.theme;
  else document.documentElement.dataset.theme = theme;
  try { localStorage.setItem('gq.theme', theme); } catch { /* storage unavailable */ }
  updateThemeButton();
}
function updateThemeButton() {
  const label = t(`theme.${currentTheme()}`);
  themeButton.textContent = { system: '◐', light: '☀', dark: '☾' }[currentTheme()];
  themeButton.title = label;
  themeButton.setAttribute('aria-label', label);
}

themeButton.addEventListener('click', () => applyTheme(THEMES[(THEMES.indexOf(currentTheme()) + 1) % THEMES.length]));
langSelect.addEventListener('change', async () => { await applyLanguage(langSelect.value, true); await render(); });
window.addEventListener('hashchange', () => render(true, newlyVisited()));
onSessionChange(() => {
  // The sign-in form stays as it is, with what is typed in it, unless somebody has signed in.
  const signedOut = app.me !== null;
  if (signedOut) {
    // The invite was for whoever was signed in here, not for the next user of this browser.
    if (inviteAt(route())) setAddress('#/');
    // Nor is their page, however long the server takes to say who that is.
    app.me = null;
    clearPage();
    renderNav();
  }
  askWho({ show: signedOut });
});
onSignIn(app.lookAgain);
document.addEventListener('visibilitychange', whenSeen);
for (const type of ['focus', 'online']) window.addEventListener(type, whenSeen);

applyTheme(currentTheme());
await applyLanguage(initialLanguage(), false);
newlyVisited();
await app.refresh(false);
