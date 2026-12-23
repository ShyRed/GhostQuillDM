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
  /** Whether the replay has reached the adventure's end (a finished adventure has no round to wait for). */
  let endSeen = false;
  let timer = null;
  let frame = 0;
  /** The highest round the reader has got to. */
  let reached = -1;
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

  function goTo(turn) {
    window.scrollTo(0, window.scrollY + turn.article.getBoundingClientRect().top - topEdge() - GAP_PX);
    reached = Math.max(reached, turn.round);
  }

  /** Whether everything the replay must hold has come: the round before the one being played, or the end of a finished adventure. */
  function complete() {
    if (state === 'finished') return endSeen;
    if (!roundKnown) return false;
    const round = phase.round();
    return !round || round.phase === 'none' || (story.newest()?.round ?? -1) >= round.round - 1;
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
      if (story.rounds() > 1) goTo(newest);
      reached = newest.round;
    }
    announced = newest?.state === 'here' ? newest.round : (newest?.round ?? 0) - 1;
    onOpened();
    update();
  }

  function news(turn) {
    if (turn.round === 0) return t(turn.state === 'writing' ? 'bar.openingWriting' : 'bar.openingHere');
    return t(`bar.${turn.state}`, { number: turn.round });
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
    if (newest && newest.round > reached && atArticle(newest.article)) reached = newest.round;
    if (newest && newest.round > reached) {
      const below = newest.article.getBoundingClientRect().top > 0;
      show(news(newest), `${t('bar.read')} ${below ? '↓' : '↑'}`, () => {
        goTo(newest);
        // The keyboard and a screen reader go on from here too.
        newest.heading.focus({ preventScroll: true });
      });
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
  const restoration = window.history?.scrollRestoration;
  if (restoration) window.history.scrollRestoration = 'manual';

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
        announce(data.round === 0 ? t('bar.openingHere') : t('bar.here', { number: data.round }));
      }
      updateSoon();
    },
    /** The round's view was fetched or changed. */
    roundChanged() {
      if (opening && !roundKnown) {
        roundKnown = true;
        wait();
      }
      roundKnown = true;
      updateSoon();
    },
    /** The server replays the whole feed again (its database was restored): the page opens anew. */
    reset() {
      opening = true;
      moved = false;
      endSeen = false;
      reached = -1;
      show(null);
      wait();
    },
    stop() {
      clearTimeout(timer);
      cancelAnimationFrame(frame);
      for (const type of MOVES) window.removeEventListener(type, onMoved);
      window.removeEventListener('scroll', updateSoon);
      window.removeEventListener('resize', updateSoon);
      if (restoration) window.history.scrollRestoration = restoration;
    },
  };
}
