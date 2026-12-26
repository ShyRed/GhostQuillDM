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

  // It closes when the finger comes down. After that the browser takes the focus to what was tapped, or away if that cannot have it.
  let tappedAway = false;
  document.addEventListener('pointerdown', (event) => {
    tappedAway = isOpen() && !menu.contains(event.target) && !button.contains(event.target);
    if (tappedAway) close();
  });
  document.addEventListener('click', () => {
    if (tappedAway && focusLost()) button.focus({ preventScroll: true });
    tappedAway = false;
  });

  // It lies over the page, so it must not cover what the keyboard goes on to.
  menu.addEventListener('focusout', ({ relatedTarget }) => {
    if (relatedTarget && !menu.contains(relatedTarget) && relatedTarget !== button) set(false);
  });

  return { close };
}
