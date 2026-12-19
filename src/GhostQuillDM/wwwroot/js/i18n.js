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

export async function setLanguage(lang) {
  current = SUPPORTED.includes(lang) ? lang : 'en';
  const response = await fetch(`i18n/${current}.json`, { cache: 'no-cache' });
  dictionary = await response.json();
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

export function errorText(code) {
  const key = `error.${code}`;
  return key in dictionary ? dictionary[key] : t('error.server_error');
}

export function formatDate(iso) {
  return new Intl.DateTimeFormat(current, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(iso));
}
