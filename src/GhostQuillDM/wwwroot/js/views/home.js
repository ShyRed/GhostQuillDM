import { el } from '../dom.js';
import { t } from '../i18n.js';
import { passwordForm } from './auth.js';

export function homeView(app) {
  return el('section', { class: 'card' },
    el('h1', {}, t('home.title', { name: app.me.username })),
    el('p', { class: 'lead' }, t('app.tagline')),
    el('p', {}, t('home.body')));
}

export function accountView(app) {
  return el('div', { class: 'stack' },
    el('h1', {}, t('account.title')),
    passwordForm(app));
}
