// Turn deadlines (#12): the host's setting and the countdown of a player phase, worded and formatted by the browser (ADR-0009).
import { api } from './api.js';
import { el, field } from './dom.js';
import { formatTime, language, plural, t } from './i18n.js';

const MINUTE = 60;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;
/** The host's choices, in seconds; anything else is a custom value. The server allows 5 minutes to 14 days (invalid_turn_deadline). */
export const PRESETS = [30 * MINUTE, HOUR, 6 * HOUR, 12 * HOUR, DAY, 2 * DAY, 3 * DAY, 7 * DAY];
const UNITS = [['day', DAY], ['hour', HOUR], ['minute', MINUTE]];

/** A duration in seconds in the largest unit that divides it, e.g. "6 hours" or "90 Minuten". */
export function formatDuration(seconds) {
  const [unit, size] = UNITS.find(([, s]) => seconds % s === 0) ?? ['second', 1];
  return new Intl.NumberFormat(language(), { style: 'unit', unit, unitDisplay: 'long' }).format(seconds / size);
}

/**
 * Time left as the browser says it, e.g. "in 5 hours" or "in 3 Minuten": the largest unit of which at least two are left, rounded down,
 * so it never promises more time than there is.
 */
export function formatRemaining(ms) {
  const seconds = Math.max(0, Math.floor(ms / 1000));
  const [unit, size] = UNITS.find(([, s]) => seconds >= 2 * s) ?? ['second', 1];
  return new Intl.RelativeTimeFormat(language(), { numeric: 'always' }).format(Math.floor(seconds / size), unit);
}

/**
 * A live line with the round's turn deadline (deadline: the round view's { at, remainingMs, state }), counting down from the browser's own
 * clock while it runs. Its clock stands still while the adventure is paused or the turn before is regenerated ("paused", "regenerating"),
 * and "waiting" means it passed with nobody acting, so the first action starts the DM turn. update() shows another deadline (or none);
 * stop() ends the ticking, which also ends by itself once the line has left the page. onPassed runs once when the countdown reaches zero.
 */
export function deadlineLine(onPassed) {
  const node = el('p', { class: 'deadline', role: 'timer', hidden: true });
  let target = null;
  let state = 'running';
  let ticker = null;
  let attached = false;
  let passed = false;

  function stop() {
    if (ticker === null) return;
    clearInterval(ticker);
    ticker = null;
  }

  function show() {
    if (node.isConnected) attached = true;
    else if (attached) {
      stop();
      return;
    }
    if (target === null) return;
    const running = state === 'running';
    const left = running ? target - Date.now() : target;
    if (state === 'waiting') {
      node.textContent = t('deadline.waiting');
    } else if (!running) {
      node.textContent = t(`deadline.${state === 'regenerating' ? 'regenerating' : 'paused'}`, { remaining: formatRemaining(left) });
    } else if (left <= 0) {
      node.textContent = t('deadline.passed');
      if (!passed) {
        passed = true;
        onPassed?.();
      }
    } else {
      node.textContent = t('deadline.remaining', { remaining: formatRemaining(left), time: formatTime(new Date(target).toISOString()) });
    }
    node.classList.toggle('deadline-soon', running && left < 5 * 60 * 1000);
  }

  return {
    node,
    update(deadline) {
      stop();
      node.hidden = !deadline;
      if (!deadline) {
        target = null;
        return;
      }
      state = deadline.state ?? 'running';
      passed = false;
      // Standing still: the time left as it is. Running: counted from this browser's clock, so a skewed clock does not matter.
      target = state === 'running' ? Date.now() + deadline.remainingMs : deadline.remainingMs;
      show();
      if (state === 'running') ticker = setInterval(show, 1000);
    },
    stop,
  };
}

/**
 * The choice of a turn deadline: none, a preset or a custom value in minutes, hours or days. `value()` is null for none, or the seconds; `set()`
 * shows such a value. `id` names the choice for its label.
 */
export function deadlineChoice(id = null) {
  const choice = el('select', { name: 'turnDeadline', id, 'aria-label': id ? null : t('deadline.field') },
    el('option', { value: '' }, t('deadline.none')),
    PRESETS.map((s) => el('option', { value: String(s) }, formatDuration(s))),
    el('option', { value: 'custom' }, t('deadline.custom')));
  const amount = el('input', { name: 'turnDeadlineAmount', type: 'number', min: 1, step: 1, inputmode: 'numeric', 'aria-label': t('deadline.amount') });
  const units = UNITS.map(([name]) => el('option', { value: name }, t(`deadline.unit.${name}`)));
  const unit = el('select', { name: 'turnDeadlineUnit', 'aria-label': t('deadline.unit') }, units);
  const customRow = el('div', { class: 'deadline-custom' }, amount, unit);
  const showRow = () => { customRow.hidden = choice.value !== 'custom'; };
  choice.addEventListener('change', showRow);
  /** "1 hour", "2 hours": the units go with the number before them. */
  const nameUnits = () => units.forEach((option) => { option.textContent = plural(`deadline.unit.${option.value}`, Number(amount.value)); });
  amount.addEventListener('input', nameUnits);
  return {
    node: el('div', { class: 'deadline-choice' }, choice, customRow),
    input: choice,
    value() {
      if (choice.value === '') return null;
      if (choice.value !== 'custom') return Number(choice.value);
      const seconds = Math.round(Number(amount.value) * (UNITS.find(([name]) => name === unit.value)?.[1] ?? MINUTE));
      // An empty or unreadable custom value must not clear the deadline (JSON turns NaN into null): 0 is refused by the server with
      // invalid_turn_deadline like any value outside its range.
      return Number.isFinite(seconds) ? seconds : 0;
    },
    set(seconds) {
      const custom = seconds !== null && !PRESETS.includes(seconds);
      const [unitName, unitSize] = custom ? UNITS.find(([, s]) => seconds % s === 0) ?? ['minute', MINUTE] : ['hour', HOUR];
      choice.value = custom ? 'custom' : String(seconds ?? '');
      amount.value = custom ? seconds / unitSize : 1;
      unit.value = unitName;
      nameUnits();
      showRow();
    },
  };
}

/**
 * The host's turn deadline setting once the adventure has started (Active and Paused). run(action, note) saves it the way the adventure page saves
 * its other host actions. `show(seconds)` tells what is saved by now; what the host has chosen and not saved yet stays.
 */
export function deadlineForm(id, run) {
  const choice = deadlineChoice();
  let saved;
  const form = el('form', { class: 'inline-form deadline-form', novalidate: true },
    field(t('deadline.field'), choice.node, t('deadline.hint')),
    el('button', { type: 'submit', class: 'btn', name: 'saveDeadline' }, t('common.save')));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    const seconds = choice.value();
    run(() => api('PUT', `/api/adventures/${id}/turn-deadline`, { seconds }),
      seconds === null ? t('deadline.cleared') : t('deadline.saved'));
  });
  form.show = (seconds) => {
    if (seconds === saved) return;
    if (saved === undefined || choice.value() === saved) choice.set(seconds);
    saved = seconds;
  };
  return form;
}
