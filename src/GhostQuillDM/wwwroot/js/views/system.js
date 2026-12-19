import { api } from '../api.js';
import { el } from '../dom.js';
import { t } from '../i18n.js';

export async function systemView() {
  const report = await api('GET', '/api/admin/diagnostics');
  const yesNo = (value) => (value ? t('common.yes') : t('common.no'));
  return el('div', { class: 'stack' },
    el('h1', {}, t('system.title')),
    el('dl', { class: 'facts card' },
      el('dt', {}, t('system.runtime')), el('dd', {}, report.runtime),
      el('dt', {}, t('system.aot')), el('dd', {}, yesNo(report.nativeAot)),
      el('dt', {}, t('system.invariant')), el('dd', {}, yesNo(report.invariantGlobalization)),
      el('dt', {}, t('system.sqlite')), el('dd', {}, report.sqliteVersion)),
    el('div', { class: 'table-wrap' }, el('table', { class: 'table' },
      el('thead', {}, el('tr', {}, el('th', {}, t('system.check')), el('th', {}, t('system.result')))),
      el('tbody', {}, report.checks.map((c) => el('tr', {},
        el('td', { class: 'mono' }, c.name),
        el('td', {}, el('span', { class: `badge ${c.passed ? 'badge-active' : 'badge-locked'}` },
          c.passed ? t('system.passed') : t('system.failed')), c.detail ? ` ${c.detail}` : '')))))));
}
