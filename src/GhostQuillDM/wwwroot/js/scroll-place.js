// Where the user was on each page they have visited (#123, docs/spec.md §8), so that going back brings them there again. The browser cannot do it: it
// would scroll the page that still stands while the one they go back to is loading. So the app does it for every page, and each entry of the browser's
// history has a mark to know it by. The places belong to the signed-in user and go with them. For a reload they are kept in the tab's sessionStorage,
// with nothing but the user, these marks and numbers.
import { leaveHoldTo } from './dom.js';

const KEY = 'gq.scroll';
// How long parts of a page may come in after it: until then, or until the user does something, a page they came back to is held at their place.
const HOLD_MS = 3000;
// A screen reader presses a button without any of the first four.
const ACTS = ['wheel', 'touchstart', 'pointerdown', 'keydown', 'click'];

// Not known until the first page is shown.
let owner;
let places = new Map();
// The mark of the page on the screen, if its place is kept.
let shown = null;
let visits = 0;
// Where the page on the screen was put when the user came back to it: `place`, where they were, and `at`, where that got them: less far while the page
// is too short.
let returned = null;
let holding = false;
let endHold = () => {};

const mark = () => window.history?.state?.visited ?? null;

/** Marks the browser's history entry of the current address, unless the user has been there before. */
export function markVisit() {
  const { history } = window;
  if (!history) return;
  history.scrollRestoration = 'manual';
  if (mark() === null) history.replaceState({ visited: `${Date.now()}.${visits++}` }, '');
}

/** The places are those of `user` from now on; null while nobody is signed in. What there is of anybody else goes. The name too: an id can be given again. */
export function placesOf(user) {
  const now = user && `${user.id}.${user.username}`;
  if (now === owner) return;
  owner = now;
  places = new Map();
  shown = null;
  try {
    const kept = JSON.parse(sessionStorage.getItem(KEY));
    if (now !== null && kept?.user === now) places = new Map(kept.places);
    else sessionStorage.removeItem(KEY);
  } catch { /* storage unavailable */ }
}

/** Whether the page is not where it was put: the user has moved it, by whatever means. */
const hasMoved = () => Math.abs(window.scrollY - returned.at) > 1 && !isCutOff();

/** A page that gets shorter takes the user to its end: they have not moved. */
const isCutOff = () => window.scrollY < returned.at && window.scrollY + window.innerHeight >= document.documentElement.scrollHeight - 1;

// While the user who has just come back is held at their place, a part that comes in is not made up for as well: their place was taken with everything
// on the page, and the hold would take that scrolling for the user's own.
leaveHoldTo(() => holding && !hasMoved());

function remember() {
  if (shown !== null) places.set(shown, returned && !hasMoved() ? returned.place : window.scrollY);
}

/** The page on the screen goes: remembers where the user is on it. */
export function keepPlace() {
  remember();
  endHold();
  returned = null;
  shown = null;
}

/** The page of the current address is on the screen. Returns where the user was on it: at its top, if they have not been there. */
export function placeHere() {
  shown = mark();
  return places.get(shown) ?? 0;
}

/**
 * Takes the user to their `place` on the page they came back to, and again whenever `content` has changed its height: the parts of a page that come
 * in later would push it away, or the page is not long enough yet. It never pulls back a user who has moved.
 */
export function returnTo(place, content) {
  const go = () => {
    window.scrollTo(0, place);
    returned = { place, at: window.scrollY };
  };
  // Else some browsers move along with what comes in above.
  const { style } = document.documentElement;
  style.overflowAnchor = 'none';
  const observer = new ResizeObserver(() => (hasMoved() ? endHold() : go()));
  const onScroll = () => { if (hasMoved()) endHold(); };
  holding = true;
  endHold = () => {
    holding = false;
    style.overflowAnchor = '';
    observer.disconnect();
    clearTimeout(timer);
    window.removeEventListener('scroll', onScroll);
    for (const type of ACTS) window.removeEventListener(type, endHold);
    endHold = () => {};
  };
  const timer = setTimeout(endHold, HOLD_MS);
  window.addEventListener('scroll', onScroll, { passive: true });
  for (const type of ACTS) window.addEventListener(type, endHold, { passive: true });
  go();
  observer.observe(content);
}

function save() {
  remember();
  if (!owner) return;
  try { sessionStorage.setItem(KEY, JSON.stringify({ user: owner, places: [...places] })); } catch { /* storage unavailable */ }
}

window.addEventListener('pagehide', save);
// A phone's browser may throw a tab in the background away without a word.
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'hidden') save(); });
