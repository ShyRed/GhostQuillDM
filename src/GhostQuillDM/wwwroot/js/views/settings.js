// The admins' server settings (#30, docs/spec.md §2): every server-wide setting on one screen, each with what it does and its range. Saving
// sends only the settings changed on this screen, so it never overwrites what another admin saved meanwhile; the server checks each and
// refuses the whole save when one is out of range, naming that one by its error code.
import { api } from '../api.js';
import { announce, el, message } from '../dom.js';
import { keepDraft } from '../drafts.js';
import { errorText, t } from '../i18n.js';
import { titled } from '../page-title.js';

/** The number settings: their field in the server's settings, their range, and the error code the server answers out of range with. */
const NUMBERS = [
  { name: 'maxPlayersCeiling', min: 1, max: 20, step: 1, error: 'invalid_max_players_ceiling' },
  { name: 'actionMaxLength', min: 1000, max: 100000, step: 1000, error: 'invalid_action_max_length' },
  { name: 'callLogRetentionDays', min: 1, max: 365, step: 1, error: 'invalid_call_log_retention' },
  { name: 'chapterFallbackRounds', min: 2, max: 100, step: 1, error: 'invalid_chapter_fallback_rounds' },
];

/** The settings among `values` that differ from `loaded` (what the screen showed), as the body of a partial update. */
export function changedSettings(loaded, values) {
  return Object.fromEntries(Object.entries(values).filter(([name, value]) => loaded[name] !== value));
}

export async function settingsView() {
  let settings = await api('GET', '/api/admin/settings');
  const status = el('div');

  const registration = el('input', { type: 'checkbox', id: 'setting-registrationOpen', checked: settings.registrationOpen });
  const inputs = Object.fromEntries(NUMBERS.map((s) => [s.name, el('input', {
    type: 'number', inputmode: 'numeric', id: `setting-${s.name}`, min: s.min, max: s.max, step: s.step, value: settings[s.name],
    class: 'input-short', 'aria-describedby': `setting-${s.name}-hint`,
  })]));

  const row = (setting, control) => el('div', { class: 'setting' },
    el('label', { class: 'field-label', for: `setting-${setting}` }, t(`settings.${setting}`)),
    control,
    el('small', { class: 'hint', id: `setting-${setting}-hint` }, t(`settings.${setting}Hint`)));

  const form = el('form', { class: 'card settings-form', novalidate: true },
    el('div', { class: 'setting' },
      el('label', { class: 'switch-row' }, registration, el('span', { class: 'field-label' }, t('settings.registrationOpen'))),
      el('small', { class: 'hint' }, t('settings.registrationOpenHint'))),
    NUMBERS.map((s) => row(s.name, inputs[s.name])));

  /** The settings as the form holds them: numbers as text, as its fields do. */
  const values = (from) => ({ registrationOpen: from.registrationOpen, ...Object.fromEntries(NUMBERS.map((s) => [s.name, String(from[s.name])])) });
  const draft = keepDraft(form, 'admin/server-settings', {
    saved: values(settings),
    separate: true,
    beside: (saved, typed) => el('section', {}, el('h3', {}, t('settings.savedNow')), el('ul', {}, Object.keys(typed).filter((name) => typed[name] !== saved[name])
      .map((name) => el('li', {}, `${t(`settings.${name}`)}: ${typeof saved[name] === 'boolean' ? t(saved[name] ? 'common.yes' : 'common.no') : saved[name]}`)))),
    read: () => ({ registrationOpen: registration.checked, ...Object.fromEntries(NUMBERS.map((s) => [s.name, inputs[s.name].value])) }),
    write: (typed) => {
      registration.checked = typed.registrationOpen;
      for (const s of NUMBERS) {
        inputs[s.name].value = typed[s.name];
        inputs[s.name].setAttribute('aria-invalid', 'false');
      }
    },
    latest: async () => {
      settings = await api('GET', '/api/admin/settings');
      return values(settings);
    },
  });
  form.append(draft.note, el('div', { class: 'actions' }, el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save'))));

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    status.replaceChildren();
    for (const s of NUMBERS) {
      const input = inputs[s.name];
      const value = Number(input.value);
      // A fraction or an empty field would not reach the server's range check; say what is allowed instead.
      const valid = input.value !== '' && Number.isInteger(value) && value >= s.min && value <= s.max;
      input.setAttribute('aria-invalid', valid ? 'false' : 'true');
      if (!valid) {
        status.replaceChildren(message('error', errorText(s.error)));
        input.focus();
        return;
      }
    }
    try {
      await draft.save(async (typed) => {
        const body = changedSettings(settings, { ...typed, ...Object.fromEntries(NUMBERS.map((s) => [s.name, Number(typed[s.name])])) });
        if (Object.keys(body).length === 0) {
          status.replaceChildren(message('info', t('settings.unchanged')));
          announce(t('settings.unchanged'), status);
        } else {
          settings = await api('PUT', '/api/admin/settings', body);
          status.replaceChildren(message('success', t('users.settingsSaved')));
        }
        return values(settings);
      });
    } catch (error) {
      const refused = NUMBERS.find((s) => s.error === error.code);
      if (refused) inputs[refused.name].setAttribute('aria-invalid', 'true');
      status.replaceChildren(message('error', errorText(error.code)));
    }
  });

  return titled(el('div', { class: 'stack' },
    el('h1', {}, t('settings.title')),
    el('p', { class: 'muted' }, t('settings.intro')),
    form,
    status), t('settings.title'));
}
