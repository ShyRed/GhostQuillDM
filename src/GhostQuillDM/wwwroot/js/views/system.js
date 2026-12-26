import { api } from '../api.js';
import { confirmButton, el, message } from '../dom.js';
import { errorText, formatDate, language, t } from '../i18n.js';
import { titled } from '../page-title.js';
import { callLogSection } from './calls.js';

export async function systemView() {
  const report = await api('GET', '/api/admin/diagnostics');
  const yesNo = (value) => (value ? t('common.yes') : t('common.no'));
  return titled(el('div', { class: 'stack' },
    el('h1', {}, t('system.title')),
    el('dl', { class: 'facts card' },
      // "0.1.0+<commit>", with the commit shortened as GitHub shows it.
      el('dt', {}, t('system.version')), el('dd', {}, report.version.replace(/\+(\w{7})\w*$/, ' ($1)')),
      el('dt', {}, t('system.runtime')), el('dd', {}, report.runtime),
      el('dt', {}, t('system.aot')), el('dd', {}, yesNo(report.nativeAot)),
      el('dt', {}, t('system.invariant')), el('dd', {}, yesNo(report.invariantGlobalization)),
      el('dt', {}, t('system.sqlite')), el('dd', {}, report.sqliteVersion)),
    el('div', { class: 'table-wrap' }, el('table', { class: 'table' },
      el('thead', {}, el('tr', {}, el('th', {}, t('system.check')), el('th', {}, t('system.result')))),
      el('tbody', {}, report.checks.map((c) => el('tr', {},
        el('td', { class: 'mono' }, c.name),
        el('td', {}, el('span', { class: `badge ${c.passed ? 'badge-active' : 'badge-locked'}` },
          c.passed ? t('system.passed') : t('system.failed')), c.detail ? ` ${c.detail}` : '')))))),
    await callLogSection(),
    await backupsSection()), t('system.title'));
}

/** A file size in the reader's language, in SI units (1 kB = 1000 bytes): kB below a megabyte, MB above. */
function formatSize(bytes) {
  const megabytes = bytes >= 1e6;
  return new Intl.NumberFormat(language(), {
    style: 'unit',
    unit: megabytes ? 'megabyte' : 'kilobyte',
    maximumFractionDigits: 1,
  }).format(bytes / (megabytes ? 1e6 : 1e3));
}

// "Backup now" writes on the server (docs/spec.md §11); the browser only lists and prunes the files.
async function backupsSection() {
  const status = el('div');
  const listHost = el('div');
  const backupButton = el('button', { type: 'button', class: 'btn btn-primary' }, t('backups.now'));

  async function load() {
    const backups = await api('GET', '/api/admin/backups');
    if (backups.length === 0) {
      listHost.replaceChildren(el('p', { class: 'muted' }, t('backups.none')));
      return;
    }
    listHost.replaceChildren(el('ul', { class: 'backup-list' }, backups.map((backup) => el('li', { class: 'card backup-item' },
      el('div', {},
        el('div', { class: 'mono' }, backup.name),
        el('small', { class: 'muted' }, `${formatSize(backup.size)} · ${formatDate(backup.createdAt)}`)),
      deleteButton(backup)))));
  }

  // Disabled while its request runs, so a further click cannot send a second delete.
  function deleteButton(backup) {
    const button = confirmButton(t('common.delete'), t('common.confirmDelete'), async () => {
      button.disabled = true;
      await run(() => api('DELETE', `/api/admin/backups/${encodeURIComponent(backup.name)}`));
      button.disabled = false;
    });
    return button;
  }

  async function run(action, after) {
    status.replaceChildren();
    try {
      const result = await action();
      if (after) after(result);
      await load();
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  }

  backupButton.addEventListener('click', async () => {
    backupButton.disabled = true;
    backupButton.textContent = t('backups.running');
    await run(() => api('POST', '/api/admin/backups'),
      (backup) => status.replaceChildren(message('success', t('backups.done', { name: backup.name }))));
    backupButton.disabled = false;
    backupButton.textContent = t('backups.now');
  });

  try {
    await load();
  } catch (error) {
    status.replaceChildren(message('error', errorText(error.code)));
  }
  return el('section', { class: 'stack' },
    el('h2', {}, t('backups.title')),
    el('div', { class: 'card' },
      el('p', {}, t('backups.intro')),
      message('info', t('backups.keys')),
      el('small', { class: 'hint' }, t('backups.restore')),
      el('div', { class: 'actions' }, backupButton)),
    status,
    listHost);
}
