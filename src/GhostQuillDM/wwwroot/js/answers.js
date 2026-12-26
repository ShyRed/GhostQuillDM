// Where a long page says how an action went (#130, docs/spec.md §8): in a bar at the lower edge of the screen, as what was pressed may stand anywhere on
// the page, or be gone by then. It lies over the page and moves nothing.
import { announce, el, headerEdge, message } from './dom.js';
import { errorText, t } from './i18n.js';

// Long enough for a line to be read. An error stays: until the next action, or until it is closed.
const SUCCESS_MS = 10_000;
// What stays free between the header and the bar, so that a button or a field can be scrolled there: with some room around it, and at the least.
// What the bar needs around its text, and the least for that: two lines, the longer ones scroll.
const FREE_PX = 56;
const CONTROL_PX = 44;
const AROUND_PX = 26;
const TEXT_PX = 56;

/**
 * The bar's `node`, for the end of the page. Beside the answer to the last action it has room for notes that stay for as long as what they say is so.
 * - `begin()`: an action begins, so what the one before has said goes. How it went: `worked(text)`, or `refused(error)` on what this returns; an action
 *   that says so beside its control needs neither. `begin(false)`: only something to look at is asked for, which takes nothing away; what `refused`
 *   returns takes its words away again.
 * - `keep(said)` puts a note there and returns what takes it away. `signedOut(error)` and `signedIn()` do that for the end of the session.
 * - `stop()` when the page is left.
 */
export function answerBar() {
  const said = el('div', { class: 'answer' });
  const close = el('button', {
    type: 'button', class: 'icon-btn', 'aria-label': t('common.close'), 'aria-keyshortcuts': 'Escape', title: `${t('common.close')} (Esc)`,
  }, '✕');
  const node = el('div', { class: 'answer-bar' }, el('div', { class: 'answer-box' }, said, close));
  let answer = null;
  let session = null;
  // How many errors there were: a success does not take the place of one that came after its action began.
  let errors = 0;
  // Where the user was when the bar last said something.
  let from = null;

  /** Puts `line` there, the notes above the answer. */
  function put(line, isNote = false) {
    if (isNote) said.prepend(line);
    else said.append(line);
    if (!node.contains(document.activeElement)) from = document.activeElement;
    fit();
    return line;
  }

  const show = (line) => {
    answer?.remove();
    answer = put(line);
  };

  function signedIn() {
    session?.remove();
    session = null;
  }

  function signedOut(error) {
    signedIn();
    session = put(message('error', errorText(error.code)), true);
  }

  // The success whose time was over while the focus was in the bar: it goes with the focus.
  let overdue = null;
  node.addEventListener('focusout', (event) => { if (!node.contains(event.relatedTarget)) overdue?.remove(); });

  function begin(isAction = true) {
    const before = errors;
    if (isAction) {
      answer?.remove();
      answer = null;
    }
    return {
      worked(text) {
        signedIn();
        if (errors !== before && answer?.isConnected) {
          announce(text);
          return;
        }
        const line = message('success', text);
        show(line);
        setTimeout(() => {
          if (node.contains(document.activeElement)) overdue = line;
          else line.remove();
        }, SUCCESS_MS);
      },
      refused(error) {
        if (error.code === 'unauthorized') {
          signedOut(error);
          return () => {};
        }
        errors++;
        const line = message('error', errorText(error.code));
        show(line);
        return () => line.remove();
      },
    };
  }

  // A click leaves the focus, and with it a phone's keyboard, where it is. From the keyboard the focus goes back to where the user was.
  let cameFrom = null;
  function shut() {
    const focused = node.contains(document.activeElement);
    said.replaceChildren();
    answer = null;
    session = null;
    if (!focused) return;
    from?.focus();
    if (document.activeElement !== from) cameFrom?.focus();
  }
  close.addEventListener('mousedown', (event) => event.preventDefault());
  close.addEventListener('focus', (event) => { cameFrom = event.relatedTarget; });
  close.addEventListener('click', shut);
  // The button is the last one on the page, so the key works from everywhere.
  const byKey = (event) => { if (event.key === 'Escape' && !event.defaultPrevented && !event.isComposing && said.childNodes.length > 0) shut(); };
  window.addEventListener('keydown', byKey);

  // A phone's keyboard lies over the page's lower edge without making the page smaller: the bar moves above it. A text that is too long for what is free
  // scrolls within the bar, and the page gets as much room at its end as the bar takes. That stays, as the page would move with it.
  const { visualViewport } = window;
  let raised = 0;
  let room = 0;
  function fit() {
    if (!node.isConnected) return;
    const seen = visualViewport ?? { offsetTop: 0, height: window.innerHeight };
    const header = Math.max(0, headerEdge() - seen.offsetTop);
    const free = seen.height - header;
    // Where the header leaves too little for both a button or a field and the bar (a small screen, one that is zoomed in, a phone held sideways with its
    // keyboard open), the bar lies over the header.
    const isOver = free < CONTROL_PX + AROUND_PX + TEXT_PX && header > 0;
    node.classList.toggle('answer-bar-over', isOver);
    if (isOver) {
      node.style.top = `${seen.offsetTop}px`;
      node.style.bottom = 'auto';
    } else {
      node.style.top = '';
      node.style.bottom = `${raised}px`;
      raised = Math.max(0, Math.round(node.getBoundingClientRect().bottom + raised - seen.offsetTop - seen.height));
      node.style.bottom = `${raised}px`;
    }
    said.style.maxHeight = `${Math.max(TEXT_PX, Math.floor(isOver ? header - AROUND_PX : free - FREE_PX - AROUND_PX))}px`;
    // Some browsers let the keyboard scroll only what can have the focus.
    if (said.scrollHeight > said.clientHeight) said.tabIndex = 0;
    else said.removeAttribute('tabindex');
    if (!isOver) room = Math.max(room, Math.ceil(node.getBoundingClientRect().height));
    document.documentElement.style.setProperty('--answer-room', `${room}px`);
  }
  for (const type of ['resize', 'scroll']) visualViewport?.addEventListener(type, fit);

  return {
    node, begin, signedOut, signedIn,
    keep(line) {
      put(line, true);
      return () => line.remove();
    },
    stop() {
      for (const type of ['resize', 'scroll']) visualViewport?.removeEventListener(type, fit);
      window.removeEventListener('keydown', byKey);
      document.documentElement.style.removeProperty('--answer-room');
    },
  };
}
