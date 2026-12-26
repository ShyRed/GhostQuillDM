import { focusLost } from './dom.js';

/**
 * The header's menu on a narrow screen (docs/spec.md §8, #129): `button` opens and closes `menu`, which holds the links in `nav`, the language and the
 * theme. Whether it is open stands in the button's aria-expanded alone, which the stylesheet reads; on a wide screen it hides the button and shows
 * what is in the menu as a part of the header. Nothing here belongs to a page, so the menu outlives what app.js puts into `nav`.
 */
export function headerMenu(button, menu, nav) {
  const isOpen = () => button.getAttribute('aria-expanded') === 'true';
  const set = (open) => button.setAttribute('aria-expanded', String(open));

  /** Closes the menu; the focus goes back to the button, unless it is somewhere else on the page. */
  function close() {
    if (!isOpen()) return;
    const within = menu.contains(document.activeElement);
    set(false);
    if (within || focusLost()) button.focus({ preventScroll: true });
  }

  button.addEventListener('click', () => (isOpen() ? close() : set(true)));
  // Also for the page that is open already: nothing else would happen then.
  nav.addEventListener('click', (event) => { if (event.target !== nav) close(); });
  document.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape' || !isOpen()) return;
    event.preventDefault();
    close();
  });

  // It closes when the finger comes down, and what was tapped takes no notice: neither the focus (or a list that opens) nor the click gets there.
  let tappedAway = false;
  document.addEventListener('pointerdown', (event) => {
    tappedAway = isOpen() && !menu.contains(event.target) && !button.contains(event.target);
    if (tappedAway) close();
  }, true);
  document.addEventListener('mousedown', (event) => { if (tappedAway) event.preventDefault(); }, true);
  document.addEventListener('click', (event) => {
    // A key's click (its detail is 0) belongs to no tap.
    if (tappedAway && event.detail > 0) {
      event.preventDefault();
      event.stopPropagation();
    }
    tappedAway = false;
  }, true);

  // The touch became scrolling: no click of it follows.
  document.addEventListener('pointercancel', () => { tappedAway = false; }, true);

  // It lies over the page, so it must not cover what the keyboard goes on to, in either direction: backwards the focus
  // comes to the page's end by way of the browser's own controls.
  const header = button.parentNode;
  // What had the focus when it was hidden.
  let gone = null;
  document.addEventListener('focusin', ({ target }) => {
    gone = null;
    if (!header.contains(target)) set(false);
  });
  header.addEventListener('focusout', ({ target }) => { if (target.getClientRects().length === 0) gone = target; });

  // The screen is turned, or the window gets another size: the button or what is in the menu goes, and the focus with it, in some browsers before they
  // tell of the change. The same width as in app.css.
  const narrow = window.matchMedia?.('(max-width: 960px)');
  narrow?.addEventListener('change', () => {
    const at = focusLost() ? gone : document.activeElement;
    set(false);
    if (at === button) menu.querySelector('a, button, select').focus({ preventScroll: true });
    else if (narrow.matches && menu.contains(at)) button.focus({ preventScroll: true });
  });

  return { close };
}
