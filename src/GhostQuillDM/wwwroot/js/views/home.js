import { el } from '../dom.js';
import { t } from '../i18n.js';
import { titled } from '../page-title.js';
import { passwordForm } from './auth.js';

export function accountView(app) {
  return titled(el('div', { class: 'stack' },
    el('h1', {}, t('account.title')),
    passwordForm(app)), t('account.title'));
}
