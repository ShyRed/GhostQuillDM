import { api } from '../api.js';
import { confirmButton, el, field, message } from '../dom.js';
import { errorText, formatDate, t } from '../i18n.js';

export async function usersView(app) {
  const status = el('div');
  const tableHost = el('div', { class: 'table-wrap' });
  const settings = await api('GET', '/api/admin/settings');

  const toggle = el('input', { type: 'checkbox', checked: settings.registrationOpen });
  toggle.addEventListener('change', () => run(() => api('PUT', '/api/admin/settings', { registrationOpen: toggle.checked })));

  const ceiling = el('input', { type: 'number', min: 1, max: 20, value: settings.maxPlayersCeiling, class: 'input-short' });
  const ceilingForm = el('form', { novalidate: true },
    el('div', { class: 'inline-form' },
      field(t('users.maxPlayersCeiling'), ceiling),
      el('button', { type: 'submit', class: 'btn' }, t('common.save'))),
    el('small', { class: 'hint' }, t('users.maxPlayersCeilingHint')));
  ceilingForm.addEventListener('submit', (event) => {
    event.preventDefault();
    run(() => api('PUT', '/api/admin/settings', { maxPlayersCeiling: ceiling.value === '' ? 0 : Number(ceiling.value) }),
      () => status.replaceChildren(message('success', t('users.settingsSaved'))));
  });

  const actionCap = el('input', { type: 'number', min: 1000, max: 100000, step: 1000, value: settings.actionMaxLength, class: 'input-short' });
  const actionCapForm = el('form', { novalidate: true },
    el('div', { class: 'inline-form' },
      field(t('users.actionMaxLength'), actionCap),
      el('button', { type: 'submit', class: 'btn' }, t('common.save'))),
    el('small', { class: 'hint' }, t('users.actionMaxLengthHint')));
  actionCapForm.addEventListener('submit', (event) => {
    event.preventDefault();
    run(() => api('PUT', '/api/admin/settings', { actionMaxLength: actionCap.value === '' ? 0 : Number(actionCap.value) }),
      () => status.replaceChildren(message('success', t('users.settingsSaved'))));
  });

  async function run(action, after) {
    status.replaceChildren();
    try {
      const result = await action();
      if (after) after(result);
      await load();
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  }

  function actionsFor(user) {
    const self = user.id === app.me.id;
    const buttons = [];
    if (user.status !== 'active') {
      buttons.push(el('button', { type: 'button', class: 'btn btn-small btn-primary',
        onclick: () => run(() => api('POST', `/api/admin/users/${user.id}/unlock`)) }, t('users.unlock')));
    }
    if (self) return buttons;
    if (user.status === 'active') {
      buttons.push(el('button', { type: 'button', class: 'btn btn-small',
        onclick: () => run(() => api('POST', `/api/admin/users/${user.id}/lock`)) }, t('users.lock')));
    }
    buttons.push(el('button', { type: 'button', class: 'btn btn-small',
      onclick: () => run(() => api('POST', `/api/admin/users/${user.id}/admin`, { isAdmin: !user.isAdmin })) },
      user.isAdmin ? t('users.removeAdmin') : t('users.makeAdmin')));
    buttons.push(el('button', { type: 'button', class: 'btn btn-small',
      onclick: () => run(
        () => api('POST', `/api/admin/users/${user.id}/reset-password`),
        (result) => status.replaceChildren(message('success',
          t('users.tempPassword', { name: user.username, password: result.temporaryPassword })))) },
      t('users.resetPassword')));
    buttons.push(confirmButton(t('common.delete'), t('common.confirmDelete'),
      () => run(() => api('DELETE', `/api/admin/users/${user.id}`))));
    return buttons;
  }

  async function load() {
    const users = await api('GET', '/api/admin/users');
    tableHost.replaceChildren(el('table', { class: 'table' },
      el('thead', {}, el('tr', {},
        el('th', {}, t('auth.username')), el('th', {}, t('users.role')), el('th', {}, t('users.status')),
        el('th', {}, t('users.created')), el('th', {}, t('users.actions')))),
      el('tbody', {}, users.map((user) => el('tr', {},
        el('td', {}, user.username, user.id === app.me.id ? el('span', { class: 'muted' }, ` (${t('users.you')})`) : null),
        el('td', {}, user.isAdmin ? t('users.admin') : t('users.player')),
        el('td', {}, el('span', { class: `badge badge-${user.status}` }, t(`users.status.${user.status}`))),
        el('td', {}, formatDate(user.createdAt)),
        el('td', { class: 'row-actions' }, actionsFor(user)))))));
  }

  await load();
  return el('div', { class: 'stack' },
    el('h1', {}, t('users.title')),
    el('label', { class: 'switch-row' }, toggle, el('span', {}, t('users.registrationOpen'))),
    ceilingForm,
    actionCapForm,
    status,
    tableHost);
}
