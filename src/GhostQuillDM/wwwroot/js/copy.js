import { el } from './dom.js';

/** The whole link to `hash`, a part of the app, from the address this browser shows: behind a reverse proxy the server does not know it. */
export const linkTo = (hash) => `${location.origin}${location.pathname}${hash}`;

/**
 * Copies `text`; whether that worked. A page that is not served over HTTPS has no clipboard to write to: there it is selected and copied the old way,
 * in `shownIn`, the field the page shows it in, where it stays selected for the user if that fails too; without one, in a field just for that.
 */
export async function copyText(text, shownIn = null) {
  if (globalThis.navigator?.clipboard) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch { /* refused: try the other way */ }
  }
  const focused = document.activeElement;
  const field = shownIn ?? el('textarea', { readonly: true, class: 'visually-hidden', 'aria-hidden': 'true' });
  if (!shownIn) {
    field.value = text;
    document.body.append(field);
  }
  field.focus({ preventScroll: true });
  field.select();
  let copied = false;
  try {
    copied = document.execCommand('copy') === true;
  } catch { /* said by the caller */ }
  if (!shownIn) field.remove();
  if (copied || !shownIn) focused?.focus({ preventScroll: true });
  return copied;
}
