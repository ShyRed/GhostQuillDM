import { copyText } from './copy.js';
import { announce, confirmButton, el, message } from './dom.js';
import { t } from './i18n.js';

/**
 * Text the user typed that can no longer be sent (#101): `says` why, and it stays to be read and copied until `discard`. `label` names the text.
 * Returns the `node`, `says` as it was given, and `focus(top)` for when the form that held the text goes away with the keyboard in it: the text
 * takes the place on the screen where the box was.
 */
export function keptText(says, label, text, discard) {
  const area = el('textarea', { rows: 6, readonly: true, 'aria-label': label });
  area.value = text;
  const status = el('small', { class: 'hint' });
  const button = el('button', { type: 'button', class: 'btn btn-small', onclick: async () => {
    status.textContent = t(await copyText(text, area) ? 'kept.copied' : 'kept.copyFailed');
    announce(status.textContent, status);
  } }, t('kept.copy'));
  const node = el('div', { class: 'kept-text' },
    message('info', says), area,
    el('div', { class: 'actions' }, button, confirmButton(t('kept.discard'), t('draft.discardConfirm'), discard), status));
  return { node, says, focus: (top) => {
    area.focus({ preventScroll: true });
    window.scrollBy(0, area.getBoundingClientRect().top - top);
  } };
}
