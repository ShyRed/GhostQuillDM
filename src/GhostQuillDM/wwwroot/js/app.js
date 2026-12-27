import { api } from './api.js';
import { announce, el, focusLost, message, pageIs } from './dom.js';
import { errorText, initialLanguage, language, setLanguage, t } from './i18n.js';
import { loginView, passwordForm, pendingView, registerView } from './views/auth.js';
import { joinView } from './views/joining.js';
import { inviteAt, inviteUrl, keepInvite, keptInvite } from './invite.js';
import { headerMenu } from './menu.js';
import { startNotifications, stopNotifications, watchList } from './notify.js';
import { dropEndedDrafts, endDrafts, hasSetupDraft, leaveDrafts, onSessionChange, onSignIn, settleDrafts, startDrafts, tellSignIn } from './drafts.js';
import { showTitle, titled } from './page-title.js';
import { ANONYMOUS_ROUTES, pageOf, route, ROUTES, setAddress } from './routes.js';
import { keepPlace, markVisit, placeHere, placesOf, returnTo } from './scroll-place.js';

const main = document.getElementById('app');
const nav = document.getElementById('nav');
const langSelect = document.getElementById('lang');
const themeButton = document.getElementById('theme');
const menuButton = document.getElementById('menu-button');
const menu = headerMenu(menuButton, document.getElementById('menu'), nav);

const app = {
  me: null,
  current: null,
  // Set by a page that stays when the session ends, and taken back by it: `resume` is what it does once its user is known to be signed in, `ended`
  // whether it has noticed that they no longer are.
  resume: null,
  ended: false,

  /** The next page that is shown announces `text`, for what leads there by itself; if it is still this user's. */
  sayNext(text) {
    next = { text, me: this.me };
  },

  /** The page on the screen, which stays, has the address `hash` from now on. */
  moveTo(hash) {
    setAddress(hash);
    shownFor = here();
  },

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
    // Still as this user.
    this.current?.leaving?.();
    await api('POST', '/api/auth/logout').catch(() => {});
    endDrafts();
    known();
    this.me = null;
    location.hash = '#/login';
    await render(true);
  },
};

// What the next page is to announce, and for whom.
let next = null;
// Whose page is on the screen, and its address: what was announced on it stays while it is shown again, as in another language.
let shownFor = null;

/** Whose page is asked for now, and its address. */
const here = () => `${app.me?.id} ${app.me?.username} ${route()}`;

const isIn = (me) => me?.status === 'active' && !me.mustChangePassword;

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
  const known = pageOf(ROUTES, path) !== null || inviteAt(path) !== null;
  return known && (app.me.isAdmin || !path.startsWith('/admin/')) ? path : '/';
}

/** The entry of the menu that the page at `path` belongs to; a single call without an adventure says so itself, once that is known. */
function areaOf(path) {
  if (path === '/account') return path;
  if (path === '/admin/calls') return '/admin/system';
  if (path.startsWith('/admin/calls/')) return '/admin/adventures';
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
 * ({@link focusStart}), and the user is where they were on it, if they have been there, else at its top, or at `startsAt`, the part its address names.
 */
async function render(navigated = false) {
  const seq = ++renderSeq;
  if (app.current?.cleanup) app.current.cleanup();
  app.current = null;
  // Another page, however the user got there; a change of the language leaves the menu as it is.
  if (navigated) menu.close();
  placesOf(app.me);
  renderNav();
  // Browser notifications (#28) run for a signed-in user who opted in in this browser, on every screen.
  if (isIn(app.me)) startNotifications(app.me.id);
  else stopNotifications();
  watchStarts();
  const path = route();
  const invite = inviteAt(path);
  let view;
  // Whether it is a page of the user's, not a form they have to get past or an error: only then its place is kept.
  let isPage = isIn(app.me);
  try {
    if (!app.me && invite) view = await (invite.register ? registerView : loginView)(app, invite);
    else if (!app.me) view = await (pageOf(ANONYMOUS_ROUTES, path) ?? loginView)(app);
    else if (app.me.status !== 'active') {
      if (invite) keepInvite(app.me, invite.code);
      view = pendingView(app, invite !== null || keptInvite(app.me) !== null);
    }
    else if (app.me.mustChangePassword) view = passwordForm(app, { forced: true });
    else if (invite) view = joinView(app, invite.code);
    else view = await pageOf(ROUTES, pageAt(path))(app);
  } catch (error) {
    if (seq !== renderSeq) return;
    if (error.status === 401) {
      app.me = null;
      clearPage();
      return render(true);
    }
    view = errorPage(error);
    isPage = false;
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
  pageIs(view, here() !== shownFor);
  shownFor = here();
  if (view.area) markNav();
  view.shown?.();
  const place = isPage ? placeHere(view) : null;
  const anew = navigated || seq === 1;
  if (anew) {
    window.scrollTo(0, 0);
    view.startsAt?.scrollIntoView();
  }
  focusStart(view, navigated === true, seq === 1);
  const said = next;
  next = null;
  if (said?.me && app.me && isSame(said.me, app.me)) announce(said.text);
  // After the focus, as the browser scrolls to a field that gets it. Who was at the top comes back to the top.
  if (anew && !view.opensAtTop && place !== null && (place !== 0 || window.scrollY > 0)) returnTo(place, main);
}

/**
 * Takes the page off the screen, before the drafts of another user begin: a browser tells a field that goes away with the cursor in it that it has
 * changed, and its form would keep the text as a draft of theirs. Its title and what was announced go with it. A page still on its way no longer gets
 * there either.
 */
function clearPage() {
  renderSeq++;
  app.current?.cleanup?.();
  app.current = null;
  keepPlace();
  main.replaceChildren();
  showTitle();
  pageIs(null);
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
  await render(navigated);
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
    // Their rights may be others by now, and with them the menu.
    const isAdmin = app.me.isAdmin;
    app.me = me;
    if (me.isAdmin !== isAdmin) renderNav();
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
  menuButton.textContent = t('nav.menu');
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
window.addEventListener('hashchange', () => { markVisit(); render(true); });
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
markVisit();
await app.refresh(false);
