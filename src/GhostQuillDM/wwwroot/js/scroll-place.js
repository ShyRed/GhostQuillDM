// Where the user was on each page they have visited (#123, docs/spec.md §8), so that going back brings them there again. The browser cannot do it: it
// would scroll the page that still stands while the one they go back to is loading. So the app does it for every page, and each entry of the browser's
// history has a mark to know it by. Kept in the tab's sessionStorage for a reload; it holds nothing but these marks and numbers.
const KEY = 'gq.scroll';

function read() {
  try { return new Map(JSON.parse(sessionStorage.getItem(KEY)) ?? []); } catch { return new Map(); }
}

// How long parts of a page may come in after it: until then, or until the user does something, a page they came back to is held at their place.
const HOLD_MS = 3000;
const ACTS = ['wheel', 'touchstart', 'pointerdown', 'keydown'];

const places = read();
// The mark of the page on the screen.
let shown = null;
let visits = 0;
// The hold of the page on the screen: its `place`, and `end()`.
let hold = null;

const mark = () => window.history?.state?.visited ?? null;

/** Whether the page's address is one the user has just gone to, not one they came back to; it is marked as visited then. */
export function newlyVisited() {
  const { history } = window;
  if (!history) return false;
  history.scrollRestoration = 'manual';
  if (mark() !== null) return false;
  history.replaceState({ visited: `${Date.now()}.${visits++}` }, '');
  return true;
}

function remember() {
  if (shown !== null) places.set(shown, hold ? hold.place : window.scrollY);
}

/** The page on the screen goes: remembers where the user is on it. */
export function keepPlace() {
  remember();
  hold?.end();
  shown = null;
}

/** The page of the current address is on the screen. Returns where the user was on it: at its top, if they have not been there. */
export function placeHere() {
  shown = mark();
  return places.get(shown) ?? 0;
}

/**
 * Takes the user to their `place` on the page they came back to, and again whenever `content` has changed its height: the parts of a page that come
 * in later would push it away, or the page is not long enough yet.
 */
export function returnTo(place, content) {
  const go = () => window.scrollTo(0, place);
  // Else some browsers move along with what comes in above.
  const { style } = document.documentElement;
  style.overflowAnchor = 'none';
  const observer = new ResizeObserver(go);
  const end = () => {
    style.overflowAnchor = '';
    observer.disconnect();
    clearTimeout(timer);
    for (const type of ACTS) window.removeEventListener(type, end);
    hold = null;
  };
  const timer = setTimeout(end, HOLD_MS);
  for (const type of ACTS) window.addEventListener(type, end, { passive: true });
  hold = { place, end };
  go();
  observer.observe(content);
}

window.addEventListener('pagehide', () => {
  remember();
  try { sessionStorage.setItem(KEY, JSON.stringify([...places])); } catch { /* storage unavailable */ }
});
