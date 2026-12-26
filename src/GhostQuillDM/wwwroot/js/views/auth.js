import { api } from '../api.js';
import { el, field, message } from '../dom.js';
import { tellSignIn } from '../drafts.js';
import { errorText, language, t } from '../i18n.js';
import { inviteUrl } from '../invite.js';
import { keepChecking } from '../keep-checking.js';
import { titled } from '../page-title.js';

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
  form.firstField = username;
  return titled(form, title);
}

/** What the forms say to somebody who came by an invite link; its code stays in the address, so each form leads to the other with it. */
const inviteNote = (invite) => (invite ? [message('info', t('auth.invited'))] : []);

export function loginView(app, invite = null) {
  return credentialsForm({
    title: t('auth.login.title'),
    submitLabel: t('auth.login.submit'),
    extra: inviteNote(invite),
    onSubmit: async (username, password) => app.signedIn(await api('POST', '/api/auth/login', { username, password })),
    footer: el('p', { class: 'switch' }, el('a', { href: invite ? inviteUrl(invite.code, true) : '#/register' }, t('auth.login.toRegister'))),
  });
}

export async function registerView(app, invite = null) {
  const info = await api('GET', '/api/auth/registration');
  const footer = el('p', { class: 'switch' }, el('a', { href: invite ? inviteUrl(invite.code) : '#/login' }, t('auth.register.toLogin')));
  if (!info.open) {
    return titled(el('section', { class: 'card narrow' },
      el('h1', {}, t('auth.register.title')),
      message('info', t('auth.register.closed')),
      footer), t('auth.register.title'));
  }
  return credentialsForm({
    title: t('auth.register.title'),
    submitLabel: t('auth.register.submit'),
    extra: [...inviteNote(invite), message('info', info.firstUser ? t('auth.register.firstUser') : t('auth.register.hint'))],
    onSubmit: async (username, password) =>
      app.signedIn(await api('POST', '/api/auth/register', { username, password, uiLanguage: language() })),
    footer,
  });
}

/** The page of a user who waits for an admin: it asks by itself and goes on once they are unlocked. `invited`: to the invite they came with. */
export function pendingView(app, invited = false) {
  // There from the start, so screen readers hear what changes in it.
  const note = el('p', { class: 'waiting-note', role: 'status' });
  const say = (text) => { if (note.textContent !== text) note.textContent = text; };
  let left = false;

  async function check() {
    const me = await api('GET', '/api/auth/me');
    if (left) return;
    say('');
    if (me.status !== 'active') return;
    left = true;
    app.sayNext(t('pending.unlocked'));
    await app.signedIn(me);
  }

  const failed = (error) => {
    if (left) return;
    // The session has ended, or the account is gone.
    if (error.status === 401) app.refresh();
    else say(t('waiting.offline'));
  };
  let checks = { check: () => {}, stop: () => {} };
  const now = el('button', { type: 'button', class: 'btn btn-primary', onclick: async () => {
    say('');
    await checks.check();
    if (!left && !note.textContent) say(t('pending.still'));
  } }, t('pending.check'));
  const view = el('section', { class: 'card narrow waiting' },
    el('h1', {}, t('pending.title')),
    el('p', {}, t('pending.body', { name: app.me.username })),
    invited ? el('p', {}, t('pending.invited')) : null,
    note,
    el('p', { class: 'hint' }, t('pending.auto')),
    el('div', { class: 'actions' }, now,
      el('button', { type: 'button', class: 'btn', onclick: () => app.logout() }, t('nav.logout'))));
  view.shown = () => { checks = keepChecking(check, failed); };
  view.cleanup = () => {
    left = true;
    checks.stop();
  };
  return titled(view, t('pending.title'));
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
      if (forced) {
        app.sayNext(t('password.changed'));
        tellSignIn();
        await app.refresh();
      } else {
        status.replaceChildren(message('success', t('password.changed')));
      }
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    } finally {
      submit.disabled = false;
    }
  });
  return titled(form, t('password.title'));
}
