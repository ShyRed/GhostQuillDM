import { announce, el } from './dom.js';
import { errorText, t } from './i18n.js';

/** Stands in for the input of a group, which has several and none to mark as wrong. */
export const noInput = { setAttribute() {}, removeAttribute() {} };

/**
 * A field that says itself what is wrong with it (the setup's settings, a character's details): a label, the `control` (an input, or `{ node, input }`
 * around one), what is wrong with it, a hint, and above it the question when somebody else changed the same setting. `value()` and `set(value)` speak of its text, `display` words a value for people; `wrong(value)` gives
 * an error code for what the browser can tell itself. `point()` leads the user to what is wrong. `max` is the longest text allowed;
 * `prefix` begins the ids of its parts. A `required` one is only said to be so: its message here says more than the browser's own would.
 */
export function checkedField(name, label, control, hint, {
  value, set, display = (v) => v, wrong = () => null, group = false, max, prefix = 'setting', required = false,
} = {}) {
  const input = control.input ?? control;
  const id = `${prefix}-${name}`;
  const error = el('span', { class: 'field-error', id: `${id}-error` });
  const question = el('div');
  const hints = el('small', { class: 'hint', id: `${id}-hint` }, hint ?? '');
  const parts = [question, control.node ?? control, error, hints];
  const node = group
    ? el('fieldset', { class: 'fieldset', 'aria-describedby': `${id}-error ${id}-hint` }, el('legend', { class: 'field-label' }, label), parts)
    : el('div', { class: 'field' }, el('label', { class: 'field-label', for: id }, label), parts);
  if (!group) {
    input.setAttribute('id', id);
    input.setAttribute('aria-describedby', `${id}-error ${id}-hint`);
  }
  if (required) input.setAttribute('aria-required', 'true');
  // Once for one press: Enter in a field is a change first and then sends the form.
  let told = false;
  // What the server refused: only it can tell whether that is right by now.
  let refusedValue = null;
  const tell = () => {
    if (told) return;
    told = true;
    setTimeout(() => { told = false; });
    announce(error.textContent);
  };
  const say = (code) => {
    refusedValue = null;
    error.textContent = code ? errorText(code) : '';
    if (code) input.setAttribute('aria-invalid', 'true');
    else input.removeAttribute('aria-invalid');
  };
  const own = {
    name,
    label,
    max,
    node,
    value: value ?? (() => input.value),
    set(next) {
      if (set) set(next);
      else input.value = next;
      if (error.textContent) own.check();
    },
    focus: () => input.focus(),
    say,
    /** Says what the server found wrong, until the value is another one. */
    refuse(code) {
      say(code);
      refusedValue = JSON.stringify(own.value());
    },
    /** Puts the focus on the field, whose message is read out with it; if it is there already, nothing would be, so the message is told. */
    point() {
      if (node.contains(document.activeElement)) tell();
      else own.focus();
    },
    /** Says what is wrong, if anything is; whether it is right. */
    check() {
      const code = wrong(own.value());
      say(code);
      return code === null;
    },
    ask(other, answer) {
      if (other === null) {
        question.replaceChildren();
        return;
      }
      const choose = (mine) => () => {
        answer(mine);
        own.focus();
      };
      question.replaceChildren(el('div', { class: 'msg msg-error conflict', role: 'alert' },
        el('p', {}, el('strong', {}, t('setup.conflict', { field: label }))),
        el('p', {}, t('setup.other'), ' ', el('span', { class: 'conflict-other' }, display(other) || t('setup.empty'))),
        el('div', { class: 'actions' },
          el('button', { type: 'button', class: 'btn btn-small', onclick: choose(true) }, t('setup.mine')),
          el('button', { type: 'button', class: 'btn btn-small', onclick: choose(false) }, t('setup.theirs')))));
    },
  };
  // Wrong only once the host is done with the field, right again at once.
  node.addEventListener('change', () => {
    // Enter that sends a value need not be a change; leaving the field afterwards is one.
    if (refusedValue === JSON.stringify(own.value())) return;
    if (!own.check()) tell();
  });
  // A click may be one on a button that changes the value.
  for (const type of ['input', 'click']) {
    node.addEventListener(type, () => { if (error.textContent && refusedValue !== JSON.stringify(own.value())) own.check(); });
  }
  return own;
}

export const textField = (name, label, max, hint, options) =>
  checkedField(name, label, el('input', { name, maxlength: max, autocomplete: 'off' }), hint, { max, ...options });
export const areaField = (name, label, max, rows, hint, options) =>
  checkedField(name, label, el('textarea', { name, rows, maxlength: max }), hint, { max, ...options });

/** A whole number from `min` to `max`. */
export function numberField(name, label, min, max, hint, code) {
  const wrong = (value) => (value.trim() !== '' && Number.isInteger(Number(value)) && Number(value) >= min && Number(value) <= max ? null : code);
  return checkedField(name, label, el('input', { name, type: 'number', inputmode: 'numeric', min, max, class: 'input-short' }), hint, { wrong });
}

/** Says at every field what is wrong with it and leads to the first of them; whether all are right. */
export function allRight(fields) {
  const wrong = fields.filter((f) => !f.check());
  wrong[0]?.point();
  return wrong.length === 0;
}

/** Says what the server refused at the field it is about (`places` names that by the error code); false when it is about none of them. */
export function refusedAt(fields, { code }, places) {
  const at = fields.find((f) => f.name === places[code]);
  at?.refuse(code);
  at?.point();
  return at !== undefined;
}
