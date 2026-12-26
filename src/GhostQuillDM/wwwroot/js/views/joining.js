// The player's way into a friend's adventure (#116, docs/spec.md §3 and §8): asking to join with an invite code, typed or from a link, and waiting for
// the host.
import { api } from '../api.js';
import { announce, el, field, message } from '../dom.js';
import { errorText, plural, t } from '../i18n.js';
import { forgetInvite, inviteAt } from '../invite.js';
import { fetchList, watchClosely } from '../notify.js';
import { titled } from '../page-title.js';

/** The page of a user who has asked to join an adventure. */
export const waitingUrl = (id) => `#/adventures/${id}/waiting`;
/** Where a user builds their character for an adventure. */
export const builderUrl = (id) => `#/adventures/${id}/characters/new`;

/** Asks to join by invite code, for the host to approve; `invited` is the code of the link that led here. It is only filled in: the user asks. */
export function joinView(app, invited = '') {
  const here = location.hash;
  const user = app.me;
  const status = el('div');
  const code = el('input', { name: 'code', required: true, maxlength: 16, autocomplete: 'off', autocapitalize: 'characters',
    spellcheck: 'false', placeholder: 'ABCD-EFGH', class: 'code-input' });
  code.value = invited;
  code.addEventListener('input', () => code.removeAttribute('aria-invalid'));
  const submit = el('button', { type: 'submit', class: 'btn btn-primary' }, t('adventures.joinSubmit'));
  const form = el('form', { class: 'card narrow', novalidate: true },
    el('h1', {}, t('adventures.join')),
    el('p', { class: 'muted' }, t(invited ? 'join.linkIntro' : 'adventures.joinIntro')),
    field(t('adventures.field.code'), code),
    status,
    el('div', { class: 'actions' }, submit, el('a', { class: 'btn', href: '#/' }, t('common.cancel'))));

  /** What there is to say about a code that did not lead to a request. */
  async function refused(error) {
    if (error.code === 'already_joined') {
      const item = await fetchList().then((list) => list.find((a) => a.id === error.adventureId), () => null);
      const says = item ? t(item.role === 'host' ? 'join.yours' : 'join.already', { title: item.title }) : errorText(error.code);
      announce(says, form);
      status.replaceChildren(el('div', { class: 'msg msg-info' }, el('p', {}, says),
        el('div', { class: 'actions' },
          item?.needsCharacter ? el('a', { class: 'btn btn-small btn-primary', href: builderUrl(error.adventureId) }, t('characters.build')) : null,
          el('a', { class: 'btn btn-small', href: `#/adventures/${error.adventureId}` }, t('join.open')))));
      return;
    }
    const wrongCode = error.code === 'invalid_invite_code';
    status.replaceChildren(message('error', wrongCode && invited && code.value === invited ? t('join.linkInvalid') : errorText(error.code)));
    if (!wrongCode) return;
    code.setAttribute('aria-invalid', 'true');
    code.focus();
  }

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    if (submit.disabled) return;
    // A disabled button loses the focus.
    const focused = document.activeElement;
    submit.disabled = true;
    status.replaceChildren();
    let failure = null;
    try {
      const { adventureId } = await api('POST', '/api/adventures/join', { code: code.value });
      // In place of this form, which has done its work; but not of a page the user went to meanwhile.
      if (location.hash === here) location.replace(waitingUrl(adventureId));
      return;
    } catch (error) {
      failure = error;
    } finally {
      submit.disabled = false;
    }
    if (form.contains(focused)) focused.focus();
    await refused(failure);
  });

  // The invite has led here; from the next page on it is no longer waiting for the user. A sign-out leaves it for their next sign-in.
  form.cleanup = () => { if (app.me?.id === user.id && !inviteAt(location.hash.slice(1))) forgetInvite(user); };
  // With the code from a link there is nothing to type: the page starts at its heading.
  if (!invited) form.firstField = code;
  return titled(form, t('adventures.join'));
}

/**
 * Waiting for the host of adventure `id`. The adventure list tells how the request stands: as long as it waits the adventure is in it as `requested`;
 * then the user is a player, or it is gone. Why it is gone the list does not say, so neither does the page: whoever is not in an adventure learns no
 * more about it.
 */
export async function waitingView(app, id) {
  const here = location.hash;
  const heading = el('h1', {}, t('join.waitingTitle'));
  const body = el('p', {}, t('join.waitingBody'));
  // There from the start, so screen readers hear what changes in it.
  const note = el('p', { class: 'waiting-note', role: 'status' });
  const actions = el('div', { class: 'actions' }, el('a', { class: 'btn', href: '#/' }, t('adventures.back')));
  const view = titled(el('section', { class: 'card narrow waiting' }, heading, body, note, el('p', { class: 'hint' }, t('join.waitingHint')), actions),
    t('join.waitingTitle'));
  let title = null;
  let over = false;
  let stop = () => {};

  const say = (text) => { if (note.textContent !== text) note.textContent = text; };

  function end() {
    over = true;
    stop();
  }

  function take(adventures) {
    if (over || location.hash !== here) return;
    const item = adventures.find((a) => a.id === id);
    if (item?.role === 'requested') {
      title = item.title;
      titled(view, t('join.waitingTitle'), title);
      body.textContent = t('join.waitingFor', { title, host: item.hostName });
      say(item.playerCount >= item.maxPlayers ? plural('join.full', item.maxPlayers, { count: item.playerCount, max: item.maxPlayers }) : '');
      return;
    }
    end();
    if (item) {
      if (title !== null) app.sayNext(t('join.letIn', { title }));
      location.replace(item.needsCharacter ? builderUrl(id) : `#/adventures/${id}`);
      return;
    }
    // The heading stays the element it is: the focus may be on it.
    heading.textContent = t('join.overTitle');
    titled(view, t('join.overTitle'));
    body.textContent = title === null ? t('join.notWaiting') : t('join.declined', { title });
    // What is said before the page is there would go with the one before.
    if (view.isConnected) announce(body.textContent);
    note.remove();
    view.querySelector('.hint').remove();
    actions.prepend(el('a', { class: 'btn', href: '#/join' }, t('adventures.join')));
  }

  function failed(error) {
    if (over) return;
    // Signed out, or locked: the app shows what there is to do about it.
    if (error.status === 401 || error.status === 403) {
      end();
      app.refresh();
    } else {
      say(t('waiting.offline'));
    }
  }

  try {
    take(await fetchList());
  } catch (error) {
    if (error.status === 401 || error.status === 403) throw error;
    failed(error);
  }
  view.shown = () => {
    if (!over) stop = watchClosely(take, failed);
    else if (location.hash === here) announce(body.textContent);
  };
  view.cleanup = end;
  return view;
}
