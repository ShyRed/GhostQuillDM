import { announce, confirmButton, el, message } from './dom.js';
import { t } from './i18n.js';

/** Without the clipboard (a page not served over HTTPS has none) the selected text is copied the old way. */
async function copy(area) {
  if (globalThis.navigator?.clipboard) {
    try {
      await navigator.clipboard.writeText(area.value);
      return true;
    } catch { /* refused: try the other way */ }
  }
  area.focus({ preventScroll: true });
  area.select?.();
  try {
    return document.execCommand('copy') === true;
  } catch {
    return false;
  }
}

/**
 * Text the user typed that can no longer be sent (#101): `says` why, and it stays to be read and copied until `discard`. `label` names the text.
 * Returns the `node`, `says` as it was given and `focus(top)` for when the form
 * that held the text goes away with the keyboard in it; with `top`, the text takes the place on the screen where the box was.
 */
export function keptText(says, label, text, discard) {
  const area = el('textarea', { rows: 6, readonly: true, 'aria-label': label });
  area.value = text;
  const status = el('small', { class: 'hint' });
  const button = el('button', { type: 'button', class: 'btn btn-small', onclick: async () => {
    status.textContent = t(await copy(area) ? 'kept.copied' : 'kept.copyFailed');
    announce(status.textContent);
  } }, t('kept.copy'));
  const node = el('div', { class: 'kept-text' },
    message('info', says), area,
    el('div', { class: 'actions' }, button, confirmButton(t('kept.discard'), t('draft.discardConfirm'), discard), status));
  return { node, says, focus: (top) => {
    area.focus({ preventScroll: true });
    if (top !== undefined) window.scrollBy(0, area.getBoundingClientRect().top - top);
  } };
}
