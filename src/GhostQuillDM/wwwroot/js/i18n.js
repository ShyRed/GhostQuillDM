// UI translations live in the browser (ADR-0009). The server only sends error codes.
export const SUPPORTED = ['en', 'de'];
let dictionary = {};
let current = 'en';

export function language() { return current; }

export function initialLanguage() {
  try {
    const stored = localStorage.getItem('gq.lang');
    if (SUPPORTED.includes(stored)) return stored;
  } catch { /* storage unavailable */ }
  return (navigator.language || 'en').toLowerCase().startsWith('de') ? 'de' : 'en';
}

async function load(lang) {
  const response = await fetch(`i18n/${lang}.json`, { cache: 'no-cache' });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  return response.json();
}

export async function setLanguage(lang) {
  current = SUPPORTED.includes(lang) ? lang : 'en';
  try {
    dictionary = await load(current);
  } catch {
    // Keep whatever dictionary is loaded (or show raw keys) rather than a blank page.
    if (current !== 'en' && Object.keys(dictionary).length === 0) {
      try { dictionary = await load('en'); current = 'en'; } catch { /* show keys */ }
    }
  }
  document.documentElement.lang = current;
  try { localStorage.setItem('gq.lang', current); } catch { /* storage unavailable */ }
}

export function t(key, vars) {
  let text = dictionary[key] ?? key;
  if (vars) {
    for (const [name, value] of Object.entries(vars)) text = text.replaceAll(`{${name}}`, String(value));
  }
  return text;
}

/**
 * A text with a number in it: `key` has the plural and `key.one` the form for exactly one, which is the only other form of both UI languages.
 * `count` is the number that decides; the text itself gets `vars`, where the same number may stand formatted.
 */
export function plural(key, count, vars) {
  return t(count === 1 ? `${key}.one` : key, vars);
}

/** The rounds of a chapter: "rounds 3–5", "round 3" for a single one, or that it is only the opening. */
export function chapterRounds(first, last) {
  if (last === 0) return t('codex.chapterOpening');
  return first === last ? t('codex.chapterRound', { round: first }) : t('codex.chapterRounds', { first, last });
}

export function errorText(code) {
  const key = `error.${code}`;
  return key in dictionary ? dictionary[key] : t('error.server_error');
}

/** A chat timestamp: the time alone for today, with the date otherwise. */
export function formatTime(iso) {
  const date = new Date(iso);
  const today = date.toDateString() === new Date().toDateString();
  return new Intl.DateTimeFormat(current, today ? { timeStyle: 'short' } : { dateStyle: 'short', timeStyle: 'short' }).format(date);
}

export function formatDate(iso) {
  return new Intl.DateTimeFormat(current, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(iso));
}

/** A count or token number, grouped the way the UI language writes numbers. */
export function formatNumber(value) {
  return new Intl.NumberFormat(current).format(value);
}
