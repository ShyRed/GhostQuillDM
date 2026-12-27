// Which page an address leads to: all of them stand here, so that a test can go through every one. Routing only picks a page; the server enforces
// every rule.
import { STEPS } from './settings-draft.js';
import { storyUrl } from './story-rounds.js';
import { adventureView } from './views/adventure-page.js';
import { adminAdventuresView, adventureListView, newAdventureView } from './views/adventures.js';
import { registerView } from './views/auth.js';
import { callDetailView, callLogView } from './views/calls.js';
import { characterBuilderView, characterSheetView } from './views/characters.js';
import { codexView } from './views/codex.js';
import { feedView } from './views/feed.js';
import { accountView } from './views/home.js';
import { joinView, waitingView } from './views/joining.js';
import { memoryView } from './views/memory.js';
import { providersView } from './views/providers.js';
import { readingView } from './views/reading.js';
import { settingsView } from './views/settings.js';
import { setupView } from './views/setup.js';
import { systemView } from './views/system.js';
import { usersView } from './views/users.js';

/** The current address: the part behind the #. */
export const route = () => location.hash.replace(/^#/, '') || '/';

/** Changes the address in place: the page is shown anyway. */
export const setAddress = (hash) => history.replaceState(history.state, '', hash);

/** The page of adventure `id`, at its folded part `part` if the address leads to one, such as #/adventures/12/invite. */
async function adventureAt(app, id, part) {
  const path = route();
  const view = await adventureView(app, Number(id), { part });
  // The address is the page's own once that is there: the same link works again, and coming back does not jump there.
  if (part && route() === path) setAddress(`#/adventures/${id}`);
  return view;
}

/** The reading page with `round`. As more of its chapter is loaded its address goes along, so that a reload and going back find the reader's place again. */
function storyAt(app, id, round) {
  // Without what a chat app has added behind the link.
  setAddress(storyUrl(id, round));
  let path = route();
  return readingView(app, Number(id), Number(round), (next) => {
    // Not once the user has gone elsewhere.
    if (route() !== path) return;
    app.moveTo(storyUrl(id, next));
    path = route();
  });
}

/** For somebody who is signed in: an address, or a pattern whose groups the page gets. What starts with /admin/ is for admins only. */
export const ROUTES = [
  ['/', adventureListView],
  ['/adventures/new', newAdventureView],
  ['/join', (app) => joinView(app)],
  ['/account', accountView],
  ['/admin/users', usersView],
  ['/admin/settings', settingsView],
  ['/admin/providers', providersView],
  ['/admin/adventures', adminAdventuresView],
  ['/admin/system', systemView],
  ['/admin/calls', (app) => callLogView(app, null)],
  [/^\/admin\/calls\/(\d+)$/, (app, id) => callDetailView(app, Number(id))],
  [/^\/admin\/adventures\/(\d+)\/calls$/, (app, id) => callLogView(app, Number(id))],
  [/^\/admin\/adventures\/(\d+)\/memory$/, (app, id) => memoryView(app, Number(id))],
  [/^\/adventures\/(\d+)(?:\/(invite|settings))?$/, adventureAt],
  // A step that does not exist leads to the checklist, which has the way to every step.
  [/^\/adventures\/(\d+)\/setup(?:\/(.*))?$/, (app, id, name) => setupView(app, Number(id), STEPS.find((step) => step === name) ?? 'start')],
  [/^\/adventures\/(\d+)\/waiting$/, (app, id) => waitingView(app, Number(id))],
  [/^\/adventures\/(\d+)\/feed$/, (app, id) => feedView(app, Number(id))],
  // Made to be sent, so only what a number can hold is taken from it: chat apps like to add a full stop, a slash, or a parameter of their own.
  [/^\/adventures\/(\d+)\/story\/(\d+)(?:\D.*)?$/, storyAt],
  [/^\/adventures\/(\d+)\/codex$/, (app, id) => codexView(app, Number(id))],
  [/^\/adventures\/(\d+)\/characters\/new$/, (app, id) => characterBuilderView(app, Number(id))],
  [/^\/adventures\/(\d+)\/characters\/(\d+)$/, (app, id, character) => characterSheetView(app, Number(id), Number(character))],
];

/** For visitors; every other address shows them the form to sign in. */
export const ANONYMOUS_ROUTES = [['/register', registerView]];

/** The page that `routes` have at `path`, as a function that makes it for the app, or null. */
export function pageOf(routes, path) {
  for (const [route, make] of routes) {
    const found = typeof route === 'string' ? (route === path ? [path] : null) : route.exec(path);
    if (found) return (app) => make(app, ...found.slice(1));
  }
  return null;
}
