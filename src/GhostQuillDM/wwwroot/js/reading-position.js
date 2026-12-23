import { announce, el } from './dom.js';
import { t } from './i18n.js';

const GAP_PX = 8;

/**
 * Where the reader stands on the playing page: it opens at the top of the newest round, once its newest rounds are drawn. From then on it never
 * moves by itself. A bar at the bottom of the screen says that a newer round is there than the one the reader has reached, or else that it is
 * their turn while the action box is out of sight, or else that they are reading earlier rounds, and takes them there or back.
 *
 * `story`: { newest() → { round, state, article, heading } | null, rounds(), earlierRounds }; `phase`: { round(), awaitsAction(), actionBox, write() }.
 */
export function readingPosition({ story, phase }) {
  const text = el('p', { class: 'turn-bar-text' });
  const button = el('button', { type: 'button', class: 'btn btn-primary btn-small' });
  const node = el('div', { class: 'turn-bar', hidden: true }, el('div', { class: 'turn-bar-row' }, el('div', { class: 'turn-bar-box' }, text, button)));

  let open = false;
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
    if (!open) return;
    const newest = story.newest();
    if (newest && isNews(newest) && atArticle(newest.article)) reach(newest);
    if (newest && isNews(newest)) {
      const below = newest.article.getBoundingClientRect().top > 0;
      show(news(newest), `${t('bar.read')} ${below ? '↓' : '↑'}`, () => goTo(newest));
    } else if (phase.awaitsAction() && !onScreen(phase.actionBox)) {
      show(t('bar.turn', { number: phase.round().round }), t('bar.write'), () => phase.write());
    } else if (newest && !story.earlierRounds.hidden && story.earlierRounds.getBoundingClientRect().bottom > bottomEdge()) {
      show(t('bar.earlier'), `${t('bar.newest')} ↓`, () => goTo(newest));
    } else {
      show(null);
    }
  }

  function updateSoon() {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(update);
  }

  button.addEventListener('click', () => {
    act?.();
    updateSoon();
  });
  window.addEventListener('scroll', updateSoon, { passive: true });
  window.addEventListener('resize', updateSoon);
  // The page decides where it opens, also after a reload; a position the browser restores would come before the story is there.
  const setRestoration = (value) => { if (window.history) window.history.scrollRestoration = value; };
  setRestoration('manual');

  return {
    node,
    /** The newest rounds are drawn and on the screen, for the first time or after the server's database was restored: the page opens there. */
    open() {
      open = true;
      reached = -1;
      reachedFinished = false;
      const newest = story.newest();
      // A story of one round starts at the top of the page anyway, with the adventure's name above it.
      if (newest) {
        if (story.rounds() > 1) goTo(newest, focusUntouched());
        else reach(newest);
      }
      announced = newest?.state === 'here' ? newest.round : (newest?.round ?? 0) - 1;
      update();
    },
    goTo(turn) {
      goTo(turn);
      updateSoon();
    },
    /** The stream brought an event, and it is shown. */
    event(type, data) {
      if (open && type === 'dm_turn' && data.round > announced) {
        announced = data.round;
        announce(news({ round: data.round, state: 'here' }));
      }
      updateSoon();
    },
    /** The round's panel shows something new. */
    roundChanged: updateSoon,
    stop() {
      cancelAnimationFrame(frame);
      window.removeEventListener('scroll', updateSoon);
      window.removeEventListener('resize', updateSoon);
      // Not the value found at the start: the browser keeps it per visited page, and a second visit would find 'manual'.
      setRestoration('auto');
    },
  };
}
