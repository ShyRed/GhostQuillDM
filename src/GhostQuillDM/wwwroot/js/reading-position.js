// How far the user has read in an adventure (#146, docs/spec.md §8, ADR-0032): the last round whose DM turn they have seen to its end, and which version
// of it. The server keeps it for them alone and it only moves forward, so what is sent twice, late or by two devices does no harm. No page waits for it
// or says that it could not be stored.
import { api } from './api.js';
import { headerEdge } from './dom.js';

// While the user moves fast, the position is sent this often at most.
const PAUSE_MS = 1000;
// A line of the story has to be on the screen, not only its lower edge.
const LINE_PX = 20;

/** What the server has not confirmed yet, by user and adventure: { round, attempt, sent, failed }, `sent` while its request is under way. */
const unsaved = new Map();
const keyOf = ({ me }, id) => `${me?.id}.${me?.username}/${id}`;

const isLater = (a, b) => !b || a.round > b.round || (a.round === b.round && a.attempt > b.attempt);

/** The position on its way to the server now; to be asked for before a slice of the story is ({@link withUnsaved}). */
export const unsavedPosition = (app, id) => unsaved.get(keyOf(app, id)) ?? null;

/** The server's database was restored: what it had not confirmed belongs to another story. */
export const forgetUnsaved = (app, id) => unsaved.delete(keyOf(app, id));

/** A slice as it would be if the server had had the position `waiting` already: the page before this one may have sent it a moment ago. */
export function withUnsaved(slice, waiting) {
  if (!waiting || !isLater(waiting, slice.read)) return slice;
  const written = slice.events.filter((e) => e.type === 'dm_turn').map((e) => e.data);
  const hasChanged = written.some((turn) => turn.round === waiting.round && turn.attempt > waiting.attempt);
  const isLast = waiting.round >= Math.max(-1, ...written.map((turn) => turn.round));
  const { round, attempt } = waiting;
  return { ...slice, read: { round, attempt, firstUnread: hasChanged ? round : isLast ? undefined : round + 1 } };
}

/**
 * Follows what the user reads on a page and has the server know. `read` is the position when the page was loaded, or null. `turns()` gives the page's
 * rounds in their order, as story-rounds.js draws them. A round is read once the end of its DM turn is on the screen, between the header and
 * `bottomEdge()`, in a tab that is seen. With `readingOn` only the round after the position counts, and the position's own in a newer version: who looks
 * something up elsewhere has not read what is in between. `looked(position)` is called whenever the page has looked.
 *
 * It begins at `start(content)`, when the page is where it opens: what was on the screen before was not read. `content` holds the rounds.
 */
export function readingPosition(app, id, read, { turns, readingOn = false, bottomEdge = () => window.innerHeight, looked = () => {} }) {
  const key = keyOf(app, id);
  let known = read ?? null;
  let started = false;
  let gone = false;
  let frame = 0;
  let timer = null;
  let observer = null;
  /** Where the end of a turn was when the page looked last: turn → { attempt, y }. */
  const ends = new WeakMap();

  /** Whether the end of the turn is on the screen, or went across it since the last look, as with a page down that hides a line behind the header. */
  function isAtEnd(turn, top, bottom) {
    const y = turn.body.getBoundingClientRect().bottom;
    const last = ends.get(turn);
    ends.set(turn, { attempt: turn.good.attempt, y });
    const step = last?.attempt === turn.good.attempt ? last.y - y : 0;
    const from = step > 0 && step <= window.innerHeight ? last.y : y;
    return from >= top + LINE_PX && y <= bottom + 1;
  }

  function look() {
    if (!started) return;
    if (document.visibilityState === 'visible') {
      // Zoomed in with two fingers, or with a keyboard over it, the screen shows less than the window has.
      const zoomed = window.visualViewport;
      const top = Math.max(headerEdge(), zoomed?.offsetTop ?? 0);
      const bottom = Math.min(bottomEdge(), zoomed ? zoomed.offsetTop + zoomed.height : Infinity);
      let next = known;
      for (const turn of turns()) {
        // Not one that is being written, nor the editor in its place.
        if (!turn.good || turn.settled === false || turn.editing) continue;
        const at = { round: turn.round, attempt: turn.good.attempt };
        if (!isLater(at, next) || (readingOn && !(next && at.round <= next.round + 1))) continue;
        if (isAtEnd(turn, top, bottom)) next = at;
      }
      move(next);
    }
    looked(known);
  }

  function lookSoon() {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(look);
  }

  function move(next) {
    if (!next || !isLater(next, known)) return;
    known = next;
    if (gone) return;
    unsaved.set(key, { round: next.round, attempt: next.attempt, sent: false });
    if (timer === null) send();
  }

  /** Sends what the server does not have yet; not when somebody else is signed in by now. */
  function send() {
    const mine = unsaved.get(key);
    if (!mine || mine.sent || keyOf(app, id) !== key) return;
    mine.sent = true;
    clearTimeout(timer);
    timer = setTimeout(() => {
      timer = null;
      if (!unsaved.get(key)?.failed) send();
    }, PAUSE_MS);
    // The request goes on when the tab is closed.
    api('PUT', `/api/adventures/${id}/read`, { round: mine.round, attempt: mine.attempt }, { keepalive: true }).then((stored) => {
      if (unsaved.get(key) === mine) unsaved.delete(key);
      // Another device may have been further.
      if (stored && isLater(stored, known)) known = stored;
    }, ({ status }) => {
      // The server does not take it: they are no longer in the adventure, or signed in. Anything else is tried again with the next round, or on leaving.
      if (status >= 400 && status < 500) {
        if (unsaved.get(key) === mine) unsaved.delete(key);
      } else Object.assign(mine, { sent: false, failed: true });
    });
  }

  function onVisibility() {
    if (document.visibilityState === 'hidden') send();
    else lookSoon();
  }

  const listening = [[window, 'scroll', lookSoon], [window, 'resize', lookSoon], [window, 'pagehide', send], [document, 'visibilitychange', onVisibility],
    [window.visualViewport, 'scroll', lookSoon], [window.visualViewport, 'resize', lookSoon]].filter(([target]) => target);

  return {
    start(content) {
      if (!observer) {
        for (const [target, type, listener] of listening) target.addEventListener(type, listener);
        observer = new ResizeObserver(lookSoon);
        observer.observe(content);
      }
      started = true;
      send();
      look();
    },
    look,
    /** The user knows this version of a round's DM turn without having looked at it: they wrote it. */
    knows(round, attempt) {
      move({ round, attempt });
    },
    /** The page has heard from the server again. */
    learn(stored) {
      if (stored && isLater(stored, known)) known = stored;
    },
    /** The page is drawn anew, after the server's database was restored; `stored` is what that one says. */
    restart(stored) {
      known = stored ?? null;
      started = false;
    },
    /** The user is not in the adventure any more: there is nobody to keep a position for. */
    end() {
      gone = true;
      unsaved.delete(key);
    },
    /** The user is about to leave the page. */
    leaving: send,
    stop() {
      send();
      clearTimeout(timer);
      cancelAnimationFrame(frame);
      observer?.disconnect();
      for (const [target, type, listener] of listening) target.removeEventListener(type, listener);
    },
  };
}
