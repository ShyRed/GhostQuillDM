// Where a long page says how an action went (#130, docs/spec.md §8): in a bar at the lower edge of the screen, as what was pressed may stand anywhere on
// the page, or be gone by then. It lies over the page and moves nothing.
import { el } from './dom.js';
import { t } from './i18n.js';

// Long enough for a line to be read. An error stays: until the next action, or until it is closed.
const SUCCESS_MS = 10_000;

/**
 * The bar's `node`, for the end of the page; it can be seen while there is something in its `status`. `show(said)` puts a message there in place of
 * another, and one about a success goes by itself. `stop()` when the page is left.
 */
export function answerBar() {
  const status = el('div', { class: 'answer' });
  const close = el('button', { type: 'button', class: 'icon-btn', 'aria-label': t('common.close'), title: t('common.close') }, '✕');
  const node = el('div', { class: 'answer-bar' }, el('div', { class: 'answer-box' }, status, close));

  function show(said) {
    status.replaceChildren(said);
    if (!said.classList.contains('msg-success')) return;
    // Not from under the keyboard's focus.
    setTimeout(() => { if (document.activeElement !== close) said.remove(); }, SUCCESS_MS);
  }

  // A click leaves the focus, and with it a phone's keyboard, where it is; from the keyboard, the focus goes back to where it came from.
  let before = null;
  close.addEventListener('mousedown', (event) => event.preventDefault());
  close.addEventListener('focus', (event) => { before = event.relatedTarget; });
  close.addEventListener('click', () => {
    const focused = document.activeElement === close;
    status.replaceChildren();
    if (focused) before?.focus({ preventScroll: true });
  });

  // A phone's keyboard lies over the page's lower edge without making the page smaller: the bar moves above it.
  const { visualViewport } = window;
  let raised = 0;
  const raise = () => {
    const covered = node.getBoundingClientRect().bottom + raised - visualViewport.offsetTop - visualViewport.height;
    raised = Math.max(0, Math.round(covered));
    node.style.bottom = `${raised}px`;
  };
  for (const type of ['resize', 'scroll']) visualViewport?.addEventListener(type, raise);

  return { node, status, show, stop: () => { for (const type of ['resize', 'scroll']) visualViewport?.removeEventListener(type, raise); } };
}
