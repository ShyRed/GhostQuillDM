// Turn final jobs that were given up (#30, ADR-0017): a hook (the mechanics, the Archivist) tried a final round until its last try and stopped.
// Such a job holds back that hook's later rounds of the adventure, so an admin retries it (a fresh budget of tries) or skips it for good: then the
// later rounds run, and the skipped round's effect never happens (no mechanics applied; no memory until a rebuild).
import { api } from '../api.js';
import { confirmButton, el, message } from '../dom.js';
import { errorText, formatDate, formatNumber, t } from '../i18n.js';

/** A translated label for a value the server sends (a hook name, an error code), or the value itself if the UI has no text for it. */
function label(prefix, value) {
  const key = `${prefix}.${value}`;
  const text = t(key);
  return text === key ? value : text;
}

/** What skipping a job of each hook means; another hook's job simply never runs. */
const SKIP_MEANS = { mechanics: 'jobs.skipMeansMechanics', archivist: 'jobs.skipMeansArchivist' };

/**
 * The server-wide list of given-up jobs, as a section with its own status line. `changed` runs after a retry or skip (e.g. to reload the
 * adventure list's counts). The section's `show(adventureId)` narrows it to one adventure (null: all).
 */
export function failedJobsSection(changed) {
  const status = el('div');
  const listHost = el('div');
  const filterNote = el('div');
  const section = el('section', { class: 'stack', id: 'failed-jobs' },
    el('h2', {}, t('jobs.title')),
    el('p', { class: 'muted' }, t('jobs.intro')),
    status,
    filterNote,
    listHost);
  let jobs = [];
  let only = null;

  function render() {
    // Once the adventure shown alone has nothing given up any more, the list shows every adventure again.
    if (only !== null && !jobs.some((j) => j.adventureId === only)) only = null;
    const shown = only === null ? jobs : jobs.filter((j) => j.adventureId === only);
    if (only === null) filterNote.replaceChildren();
    else {
      filterNote.replaceChildren(el('p', { class: 'muted' }, t('jobs.filtered', { title: shown[0].adventureTitle }), ' ',
        el('button', { type: 'button', class: 'link', onclick: () => section.show(null) }, t('jobs.showAll'))));
    }
    if (shown.length === 0) {
      listHost.replaceChildren(el('p', { class: 'muted' }, t('jobs.none')));
      return;
    }
    listHost.replaceChildren(el('ul', { class: 'job-list' }, shown.map((job) => el('li', { class: 'card job-item' },
      el('div', { class: 'job-head' },
        el('strong', {}, job.adventureTitle),
        el('span', { class: 'badge badge-locked' }, label('jobs.hook', job.hook))),
      el('p', { class: 'job-line' },
        t('jobs.line', { round: formatNumber(job.round), attempts: formatNumber(job.attempts), at: formatDate(job.failedAt) })),
      job.error
        ? el('p', { class: 'job-line muted' }, `${t('jobs.error')}: `, el('span', { title: job.error }, label('error', job.error)), ' ',
          el('span', { class: 'mono' }, `(${job.error})`))
        : null,
      el('small', { class: 'hint' }, t(SKIP_MEANS[job.hook] ?? 'jobs.skipMeansOther')),
      job.hookRegistered ? null : el('small', { class: 'hint' }, t('jobs.hookGone')),
      el('div', { class: 'actions' },
        job.hookRegistered
          ? el('button', { type: 'button', class: 'btn btn-small btn-primary', onclick: (event) => change(event.currentTarget, job, 'retry') }, t('jobs.retry'))
          : null,
        skipButton(job))))));
  }

  // Skipping cannot be undone, so it asks for a second click.
  function skipButton(job) {
    const button = confirmButton(t('jobs.skip'), t('jobs.skipConfirm'), () => change(button, job, 'skip'));
    return button;
  }

  async function change(button, job, what) {
    button.disabled = true;
    status.replaceChildren();
    try {
      await api('POST', `/api/admin/turn-final-jobs/${job.id}/${what}`);
      status.replaceChildren(message('success',
        t(what === 'retry' ? 'jobs.retried' : 'jobs.skipped', { round: formatNumber(job.round), title: job.adventureTitle })));
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
    await load();
    await changed?.();
  }

  async function load() {
    try {
      jobs = await api('GET', '/api/admin/turn-final-jobs');
      render();
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  }

  section.load = load;
  section.show = (adventureId) => {
    only = adventureId;
    render();
    if (adventureId !== null) section.scrollIntoView({ behavior: 'smooth', block: 'start' });
  };
  return section;
}
