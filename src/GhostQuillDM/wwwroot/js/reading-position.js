// How far the user has read in an adventure (#146, docs/spec.md §8, ADR-0032): the newest round whose DM turn they have seen to its end, and which version
// of it; and the gap they left on the way, the rounds they skipped because the page did not have them. The server keeps both for them alone, and nothing
// takes them back, so what is sent twice, late or by two devices does no harm. No page waits for it or says that it could not be stored.
//
// A position is { round, attempt, firstUnread, gap: { first, last } }, as in a slice of the story; `firstUnread` and `gap` only if there is such a thing.
// What a page has to tell is a report: { round, attempt, from } for a round read, on a page that had every round from `from` on, none of them in a gap it
// knew of; `caughtUp`, the round up to which the gap was read from its start; `dismissed`, the round up to which the unread ones are given up.
import { api } from './api.js';
import { headerEdge } from './dom.js';

// While the user moves fast, the position is sent this often at most.
const PAUSE_MS = 1000;
// A line of the story has to be on the screen, not only its lower edge.
const LINE_PX = 20;

/** What the server has not confirmed yet, by user and adventure: { report, sent, failed }, `sent` while its request is under way. */
const unsaved = new Map();
const keyOf = ({ me }, id) => `${me?.id}.${me?.username}/${id}`;

const isLater = (a, b) => !b || a.round > b.round || (a.round === b.round && a.attempt > b.attempt);

/** What is left of a gap once its rounds up to `round` are read or given up. */
const gapAfter = (gap, round) => (!gap || round >= gap.last ? undefined : round < gap.first ? gap : { first: round + 1, last: gap.last });

/** What is left of a gap once a page is heard of that had the rounds from `from` on and on which `round` was read, by the rule of ReadingGap.Without. */
const gapWithout = (gap, from, round) => (!gap || from <= gap.first ? gapAfter(gap, round)
  : from <= gap.last && round >= gap.last ? { first: gap.first, last: from - 1 } : gap);

/**
 * The position after a report, by the rules of ReadingPositionStore.MoveAsync. `written` are the DM turns the page knows, { round, attempt } each, in their
 * order: they tell what is unread then.
 */
function after(position, { round, attempt, from, caughtUp, dismissed }, written) {
  let now = position;
  // Which version of a round given up there is does not matter: they do not want it.
  if (now && dismissed !== undefined) {
    const isBehind = now.round < dismissed || (now.round === dismissed && now.firstUnread === dismissed);
    now = isBehind ? { round: dismissed, attempt: Infinity } : { ...now, gap: gapAfter(now.gap, dismissed) };
  }
  if (round !== undefined) {
    if (isLater({ round, attempt }, now)) {
      const first = now?.firstUnread ?? (now ? now.round + 1 : from);
      now = { round, attempt, gap: first < from ? { first: now.gap?.first ?? first, last: from - 1 } : now?.gap };
    }
    now = { ...now, gap: gapWithout(now.gap, from, round) };
  }
  if (now && caughtUp !== undefined) now = { ...now, gap: gapAfter(now.gap, caughtUp) };
  return !now || (now.round === position?.round && now.attempt === position.attempt) ? now : withFirstUnread(now, written);
}

/** A position with its first unread round, by the rule of ReadingPositionStore.ReadAsync, as far as the page knows. */
function withFirstUnread(position, written) {
  const isChanged = written.some((turn) => turn.round === position.round && turn.attempt > position.attempt);
  const { round } = position;
  return { ...position, firstUnread: isChanged ? round : round < (written.at(-1)?.round ?? -1) ? round + 1 : undefined };
}

/** Two reports in one, `next` being the later one; `before` is the position after the first. */
function together(last, next, before) {
  const max = (name) => (last[name] === undefined ? next[name] : next[name] === undefined ? last[name] : Math.max(last[name], next[name]));
  const read = next.round === undefined ? last : next;
  // What was read on the page before leads up to this one: there is no gap between them.
  const hasBoth = next.round !== undefined && last.round !== undefined;
  const leadsOn = hasBoth && next.from <= last.round + 1;
  // Else there is one, which begins behind what was read before, unless an older one goes on.
  const caughtUp = hasBoth && !leadsOn && !before.gap ? last.round : max('caughtUp');
  return { round: read.round, attempt: read.attempt, from: leadsOn ? last.from : read.from, caughtUp, dismissed: max('dismissed') };
}

/** What the page knows and what the server has said, which may be older: neither takes the other back. */
function newer(known, stored) {
  if (!stored) return known;
  if (!known || isLater(stored, known) || (stored.round === known.round && known.attempt === Infinity)) return stored;
  if (stored.round !== known.round || stored.attempt !== known.attempt || !known.gap) return known;
  return { ...known, gap: gapAfter(stored.gap, known.gap.first - 1) };
}

/** What is on its way to the server now; to be asked for before a slice of the story is ({@link withUnsaved}). */
export const unsavedReport = (app, id) => unsaved.get(keyOf(app, id))?.report ?? null;

/** The server's database was restored: what it had not confirmed belongs to another story. */
export const forgetUnsaved = (app, id) => unsaved.delete(keyOf(app, id));

/** A slice as it would be if the server had had `report` already: the page before this one may have sent it a moment ago. */
export function withUnsaved(slice, report) {
  if (!report) return slice;
  const written = slice.events.filter((e) => e.type === 'dm_turn').map((e) => e.data);
  return { ...slice, read: after(slice.read, report, written) };
}

/**
 * Where the user can read on, on a page whose rounds began with `from` when it was opened: { first, through }, the first round they skipped and the last
 * one the page did not have. null when there is neither a gap nor more unread rounds than the page had.
 */
export function skippedOf(position, from) {
  const through = position?.firstUnread < from ? from - 1 : position?.gap?.last;
  return through === undefined ? null : { first: position.gap?.first ?? position.firstUnread, through };
}

/**
 * Follows what the user reads on a page and has the server know. `read` is the position when the page was loaded, or null. `turns()` gives the page's
 * rounds in their order, as story-rounds.js draws them. A round is read once the end of its DM turn is on the screen, between the header and
 * `bottomEdge()`, in a tab that is seen. With `readingOn` only the round after the position counts, and the position's own in a newer version: who looks
 * something up elsewhere has not read what is in between. The first round of the gap counts everywhere. `looked(position)` is called whenever the page
 * has looked.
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

  // Not one that is being written, nor the editor in its place.
  const isThere = (turn) => turn.good && turn.settled !== false && !turn.editing;
  const written = () => turns().filter((turn) => turn.good).map((turn) => ({ round: turn.round, attempt: turn.good.attempt }));

  /** From which round on the page has them all, but for those of the gap: that they stand here too does not mean that they were read. */
  const pageFrom = () => Math.max(turns()[0].round, (known?.gap?.last ?? -1) + 1);

  function look() {
    if (!started) return;
    if (document.visibilityState === 'visible') {
      // Zoomed in with two fingers, or with a keyboard over it, the screen shows less than the window has.
      const zoomed = window.visualViewport;
      const top = Math.max(headerEdge(), zoomed?.offsetTop ?? 0);
      const bottom = Math.min(bottomEdge(), zoomed ? zoomed.offsetTop + zoomed.height : Infinity);
      for (const turn of turns().filter(isThere)) {
        const at = { round: turn.round, attempt: turn.good.attempt };
        const isInGap = turn.round === known?.gap?.first;
        const isNext = isLater(at, known) && (!readingOn || (known && at.round <= known.round + 1));
        if ((isInGap || isNext) && isAtEnd(turn, top, bottom)) tell(isInGap ? { caughtUp: turn.round } : { ...at, from: pageFrom() });
      }
      sendSoon();
    }
    looked(known);
  }

  function lookSoon() {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(look);
  }

  /** Takes a report into the position, and among what the server is still to hear. */
  function tell(report) {
    const before = known;
    known = after(known, report, written());
    if (gone) return;
    const last = unsaved.get(key);
    unsaved.set(key, { report: last ? together(last.report, report, before) : report });
  }

  /** Sends what there is, unless something was sent a moment ago: then it goes with the next. */
  function sendSoon() {
    if (timer === null && !unsaved.get(key)?.failed) send();
  }

  /** Sends what the server does not have yet; not when somebody else is signed in by now. */
  function send() {
    const mine = unsaved.get(key);
    if (!mine || mine.sent || keyOf(app, id) !== key) return;
    mine.sent = true;
    clearTimeout(timer);
    timer = setTimeout(() => {
      timer = null;
      sendSoon();
    }, PAUSE_MS);
    // The request goes on when the tab is closed.
    api('PUT', `/api/adventures/${id}/read`, mine.report, { keepalive: true }).then((stored) => {
      if (unsaved.get(key) === mine) unsaved.delete(key);
      learn(stored);
    }, ({ status }) => {
      // The server does not take it: they are no longer in the adventure, or signed in. Anything else is tried again with the next round, or on leaving.
      if (status >= 400 && status < 500) {
        if (unsaved.get(key) === mine) unsaved.delete(key);
      } else Object.assign(mine, { sent: false, failed: true });
    });
  }

  /** The page has heard from the server again; another device may have been further. */
  function learn(stored) {
    const now = newer(known, stored);
    known = now && now !== known && now.firstUnread === undefined ? withFirstUnread(now, written()) : now;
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
      if (!isLater({ round, attempt }, known)) return;
      tell({ round, attempt, from: pageFrom() });
      sendSoon();
    },
    /** The user gives up the unread rounds up to `round`: nothing leads to them any more, on any device. */
    dismiss(round) {
      tell({ dismissed: round });
      // Pressed once, not with every round read.
      send();
    },
    learn,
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
