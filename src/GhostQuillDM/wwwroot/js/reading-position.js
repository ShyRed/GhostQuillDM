import { announce, el } from './dom.js';
import { t } from './i18n.js';

// The replay of the feed has no end marker: it is over once the rounds it must hold are there and no stored event came for this long.
const QUIET_MS = 250;
// Without the round's view (it could not be fetched) the replay counts as over after a longer silence.
const GIVE_UP_MS = 10000;
const GAP_PX = 8;

/**
 * Where the reader stands in the feed: the page opens at the top of the newest round, once, after the replay, unless the reader already
 * moved. From then on it never moves by itself. A bar at the bottom of the screen says that a newer round is there than the one the reader
 * has reached, or else that it is their turn while the action box is out of sight, and takes them there.
 *
 * `story`: { newest() → { round, state, article, heading } | null, rounds() }; `phase`: { round(), awaitsAction(), actionBox, write() };
 * `onOpened`: called when the replay is over.
 */
export function readingPosition({ story, phase, state, onOpened }) {
  const text = el('p', { class: 'turn-bar-text' });
  const button = el('button', { type: 'button', class: 'btn btn-primary btn-small' });
  const node = el('div', { class: 'turn-bar', hidden: true }, el('div', { class: 'turn-bar-row' }, el('div', { class: 'turn-bar-box' }, text, button)));

  let opening = true;
  /** The reader scrolled, tapped or typed while the page was opening: leave them where they are. */
  let moved = false;
  let connected = false;
  let roundKnown = false;
  /** The round's view from before a reset: it belongs to the database that was replaced. */
  let outdated = null;
  /** Whether the replay has reached the adventure's end (a finished adventure has no round to wait for). */
  let endSeen = false;
  let timer = null;
  let frame = 0;
  /** The highest round the reader has got to, and whether it was finished then (or has been while they stayed at it). */
  let reached = -1;
  let reachedFinished = false;
  let announced = -1;
  let shown = '';
  let act = null;

  const topEdge = () => document.querySelector('.topbar')?.getBoundingClientRect().bottom ?? 0;
  const bottomEdge = () => window.innerHeight - node.getBoundingClientRect().height;

  function onScreen(target) {
    const box = target.getBoundingClientRect();
    return box.top < bottomEdge() && box.bottom > topEdge();
  }

  /** Whether the reader has got to an article: all of it is on the screen, or its top is in the upper half, not just peeking in below. */
  function atArticle(article) {
    const box = article.getBoundingClientRect();
    const middle = (topEdge() + bottomEdge()) / 2;
    return box.bottom > topEdge() && (box.top < middle || box.bottom <= bottomEdge());
  }

  function goTo(turn, takeFocus = true) {
    window.scrollTo(0, window.scrollY + turn.article.getBoundingClientRect().top - topEdge() - GAP_PX);
    reach(turn);
    // The keyboard and a screen reader go on from here too.
    if (takeFocus) turn.heading.focus({ preventScroll: true });
  }

  function reach(turn) {
    if (turn.round < reached) return;
    reachedFinished = turn.state === 'here';
    reached = turn.round;
  }

  /** Whether the reader has not seen the round yet, or saw it only while it was being written. */
  const isNews = (turn) => turn.round > reached || (turn.round === reached && turn.state === 'here' && !reachedFinished);

  /** Whether the focus is where a new page puts it (nowhere, or on its heading), not where the user went. */
  function focusUntouched() {
    const focused = document.activeElement;
    return !focused || focused === document.body || focused.tagName === 'H1';
  }

  /** Whether everything the replay must hold has come: the round before the one being played, or the end of a finished adventure. */
  function complete() {
    if (state === 'finished') return endSeen;
    if (!roundKnown) return false;
    const round = phase.round();
    return round.phase === 'none' || (story.newest()?.round ?? -1) >= round.round - 1;
  }

  function wait() {
    clearTimeout(timer);
    timer = null;
    if (opening && connected) timer = setTimeout(opened, complete() ? QUIET_MS : GIVE_UP_MS);
  }

  function opened() {
    clearTimeout(timer);
    timer = null;
    opening = false;
    const newest = story.newest();
    // A story of one round starts at the top of the page anyway, with the adventure's name above it.
    if (newest && !moved) {
      if (story.rounds() > 1) goTo(newest, focusUntouched());
      else reach(newest);
    }
    announced = newest?.state === 'here' ? newest.round : (newest?.round ?? 0) - 1;
    onOpened();
    update();
  }

  function news({ round, state: turnState }) {
    if (round === 0) return t(turnState === 'writing' ? 'bar.openingWriting' : 'bar.openingHere');
    return t(`bar.${turnState}`, { number: round });
  }

  function show(message, label, action) {
    act = action;
    const next = message ? `${message}|${label}` : '';
    if (next === shown) return;
    shown = next;
    node.hidden = !message;
    text.textContent = message ?? '';
    button.textContent = label ?? '';
  }

  function update() {
    if (opening) return;
    const newest = story.newest();
    if (newest && isNews(newest) && atArticle(newest.article)) reach(newest);
    if (newest && isNews(newest)) {
      const below = newest.article.getBoundingClientRect().top > 0;
      show(news(newest), `${t('bar.read')} ${below ? '↓' : '↑'}`, () => goTo(newest));
    } else if (phase.awaitsAction() && !onScreen(phase.actionBox)) {
      show(t('bar.turn', { number: phase.round().round }), t('bar.write'), () => phase.write());
    } else {
      show(null);
    }
  }

  function updateSoon() {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(update);
  }

  function onMoved() {
    if (opening) moved = true;
  }

  button.addEventListener('click', () => {
    act?.();
    updateSoon();
  });
  const MOVES = ['wheel', 'touchmove', 'pointerdown', 'keydown'];
  for (const type of MOVES) window.addEventListener(type, onMoved, { passive: true });
  window.addEventListener('scroll', updateSoon, { passive: true });
  window.addEventListener('resize', updateSoon);
  // The page decides where it opens, also after a reload; a position the browser restores would come before the story is there.
  const setRestoration = (value) => { if (window.history) window.history.scrollRestoration = value; };
  setRestoration('manual');

  return {
    node,
    /** The stream is open: the replay begins. */
    connected() {
      connected = true;
      wait();
    },
    /** An event was shown; `live`: one that is never replayed (streamed text), so the replay is over. */
    event(type, data, live) {
      if (type === 'adventure_state') endSeen = data.state === 'finished';
      if (opening) {
        if (live && complete()) opened();
        else if (!live) wait();
        return;
      }
      if (type === 'dm_turn' && data.round > announced) {
        announced = data.round;
        announce(news({ round: data.round, state: 'here' }));
      }
      updateSoon();
    },
    /** Announces a line of the story, unless it is the replay's: old news is not read out at every visit. */
    tell(text) {
      if (!opening) announce(text);
    },
    /** The round's panel shows something new: the round's view once it was fetched, but before that only the adventure's state. */
    roundChanged() {
      const round = phase.round();
      if (!round || round === outdated) return;
      roundKnown = true;
      if (opening) wait();
      else updateSoon();
    },
    /** The server replays the whole feed again (its database was restored): the page opens anew. */
    reset() {
      opening = true;
      moved = false;
      endSeen = false;
      roundKnown = false;
      outdated = phase.round();
      reached = -1;
      reachedFinished = false;
      show(null);
      wait();
    },
    stop() {
      clearTimeout(timer);
      cancelAnimationFrame(frame);
      for (const type of MOVES) window.removeEventListener(type, onMoved);
      window.removeEventListener('scroll', updateSoon);
      window.removeEventListener('resize', updateSoon);
      // Not the value found at the start: the browser keeps it per visited page, and a second visit would find 'manual'.
      setRestoration('auto');
    },
  };
}
