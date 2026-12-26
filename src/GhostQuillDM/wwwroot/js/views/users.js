import { answerBar } from '../answers.js';
import { api } from '../api.js';
import { announce, confirmButton, el } from '../dom.js';
import { formatDate, t } from '../i18n.js';
import { titled } from '../page-title.js';
import { dataTable, holdRow } from '../table.js';

export async function usersView(app) {
  const heading = el('h1', {}, t('users.title'));
  const tableHost = el('div');
  const answers = answerBar();
  let users = [];
  // The temporary passwords, by their user's id: { name, password, node, told }. Each stays in its user's row until it is closed or the page is left, and
  // is nowhere but on the page, so the same page in another language takes them from the one it replaces, with those the server has yet to answer:
  // `tell` is what the page on the screen does with a new one.
  const temporary = document.getElementById('app').childNodes[0]?.temporaryPasswords ?? { passwords: new Map(), tell: null };
  const { passwords } = temporary;

  async function run(action, after) {
    const answer = answers.begin();
    try {
      const result = await action();
      answers.signedIn();
      after?.(result);
      await load();
    } catch (error) {
      answer.refused(error);
    }
  }

  const passwordText = ({ name, password }) => t('users.tempPassword', { name, password });

  /** A new password comes into view beside what was pressed, also when the list cannot be loaded again after that; not once the page was left. */
  function tellNew() {
    const news = [...passwords.values()].filter((shown) => !shown.told);
    if (news.length === 0) return;
    show();
    for (const shown of news) {
      shown.told = true;
      announce(passwordText(shown));
      shown.node?.scrollIntoView?.({ block: 'nearest' });
    }
  }

  function passwordOf(user) {
    const shown = passwords.get(user.id);
    // The id of a deleted user can be given to the next one who registers.
    if (shown?.name !== user.username) return null;
    shown.node = el('div', { class: 'row-note' },
      el('p', { class: 'msg msg-success' }, passwordText(shown)),
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => { passwords.delete(user.id); show(); } }, t('common.close')));
    return shown.node;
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
        (result) => {
          passwords.set(user.id, { name: user.username, password: result.temporaryPassword });
          temporary.tell?.();
        }) },
      t('users.resetPassword')));
    buttons.push(confirmButton(t('common.delete'), t('common.confirmDelete'),
      () => run(() => api('DELETE', `/api/admin/users/${user.id}`))), passwordOf(user));
    return buttons;
  }

  function show() {
    holdRow(tableHost, heading, () => tableHost.replaceChildren(dataTable(
      [t('auth.username'), t('users.role'), t('users.status'), t('users.created'), { name: t('users.actions'), class: 'table-actions' }],
      users.map((user) => [
        [user.username, user.id === app.me.id ? el('span', { class: 'muted' }, ` (${t('users.you')})`) : null],
        user.isAdmin ? t('users.admin') : t('users.player'),
        el('span', { class: `badge badge-${user.status}` }, t(`users.status.${user.status}`)),
        formatDate(user.createdAt),
        actionsFor(user),
      ]),
      users.map((user) => user.id))));
  }

  async function load() {
    users = await api('GET', '/api/admin/users');
    show();
  }

  await load();
  const view = el('div', { class: 'stack table-page' },
    heading,
    el('p', { class: 'muted' }, t('users.settingsMoved'), ' ', el('a', { href: '#/admin/settings' }, t('settings.title'))),
    tableHost,
    answers.node);
  view.temporaryPasswords = temporary;
  view.shown = () => {
    temporary.tell = tellNew;
    tellNew();
  };
  view.cleanup = () => {
    if (temporary.tell === tellNew) temporary.tell = null;
    answers.stop();
  };
  return titled(view, t('users.title'));
}
