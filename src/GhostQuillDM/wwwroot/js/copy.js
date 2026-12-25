import { el } from './dom.js';

/** Copies `text`; whether that worked. A page that is not served over HTTPS has no clipboard to write to: there a field with the text is copied the old way. */
export async function copyText(text) {
  if (globalThis.navigator?.clipboard) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch { /* refused: try the other way */ }
  }
  const focused = document.activeElement;
  const field = el('textarea', { readonly: true, class: 'visually-hidden', 'aria-hidden': 'true' });
  field.value = text;
  document.body.append(field);
  field.focus({ preventScroll: true });
  field.select();
  try {
    return document.execCommand('copy') === true;
  } catch {
    return false;
  } finally {
    field.remove();
    focused?.focus({ preventScroll: true });
  }
}
