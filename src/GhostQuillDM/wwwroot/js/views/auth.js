import { api } from '../api.js';
import { el, field, message } from '../dom.js';
import { errorText, language, t } from '../i18n.js';

function credentialsForm({ title, submitLabel, onSubmit, extra = [], footer }) {
  const status = el('div');
  const username = el('input', { name: 'username', autocomplete: 'username', required: true, maxlength: 32 });
  const password = el('input', { name: 'password', type: 'password', autocomplete: submitLabel === t('auth.login.submit') ? 'current-password' : 'new-password', required: true, maxlength: 256 });
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, submitLabel);
  const form = el('form', { class: 'card narrow', novalidate: true },
    el('h1', {}, title),
    ...extra,
    field(t('auth.username'), username),
    field(t('auth.password'), password),
    el('small', { class: 'hint' }, t('auth.rules')),
    status,
    el('div', { class: 'actions' }, submit),
    footer);
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    submit.disabled = true;
    status.replaceChildren();
    try {
      await onSubmit(username.value, password.value);
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    } finally {
      submit.disabled = false;
    }
  });
  queueMicrotask(() => username.focus());
  return form;
}

export function loginView(app) {
  return credentialsForm({
    title: t('auth.login.title'),
    submitLabel: t('auth.login.submit'),
    onSubmit: async (username, password) => app.signedIn(await api('POST', '/api/auth/login', { username, password })),
    footer: el('p', { class: 'switch' }, el('a', { href: '#/register' }, t('auth.login.toRegister'))),
  });
}

export async function registerView(app) {
  const info = await api('GET', '/api/auth/registration');
  if (!info.open) {
    return el('section', { class: 'card narrow' },
      el('h1', {}, t('auth.register.title')),
      message('info', t('auth.register.closed')),
      el('p', { class: 'switch' }, el('a', { href: '#/login' }, t('auth.register.toLogin'))));
  }
  return credentialsForm({
    title: t('auth.register.title'),
    submitLabel: t('auth.register.submit'),
    extra: [message('info', info.firstUser ? t('auth.register.firstUser') : t('auth.register.hint'))],
    onSubmit: async (username, password) =>
      app.signedIn(await api('POST', '/api/auth/register', { username, password, uiLanguage: language() })),
    footer: el('p', { class: 'switch' }, el('a', { href: '#/login' }, t('auth.register.toLogin'))),
  });
}

export function pendingView(app) {
  return el('section', { class: 'card narrow' },
    el('h1', {}, t('pending.title')),
    el('p', {}, t('pending.body', { name: app.me.username })),
    el('div', { class: 'actions' },
      el('button', { type: 'button', class: 'btn btn-primary', onclick: () => app.refresh() }, t('pending.check')),
      el('button', { type: 'button', class: 'btn', onclick: () => app.logout() }, t('nav.logout'))));
}

export function passwordForm(app, { forced = false } = {}) {
  const status = el('div');
  const current = el('input', { type: 'password', autocomplete: 'current-password', required: true });
  const next = el('input', { type: 'password', autocomplete: 'new-password', required: true, minlength: 8 });
  const repeat = el('input', { type: 'password', autocomplete: 'new-password', required: true, minlength: 8 });
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'));
  const form = el('form', { class: 'card narrow', novalidate: true },
    // On its own it is the whole page, and a page's heading is where the focus goes.
    el(forced ? 'h1' : 'h2', {}, t('password.title')),
    forced ? message('info', t('password.forced')) : null,
    field(t('password.current'), current),
    field(t('password.new'), next),
    field(t('password.repeat'), repeat),
    status,
    el('div', { class: 'actions' }, submit));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    status.replaceChildren();
    if (next.value !== repeat.value) {
      status.replaceChildren(message('error', t('password.mismatch')));
      return;
    }
    submit.disabled = true;
    try {
      await api('POST', '/api/auth/password', { currentPassword: current.value, newPassword: next.value });
      form.reset();
      status.replaceChildren(message('success', t('password.changed')));
      if (forced) await app.refresh();
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    } finally {
      submit.disabled = false;
    }
  });
  return form;
}
