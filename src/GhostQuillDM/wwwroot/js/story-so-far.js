import { api } from './api.js';
import { el, message } from './dom.js';
import { chapterRounds, errorText, t } from './i18n.js';

// With fewer rounds above the page's own, the story's button for earlier rounds is enough.
const MANY_ROUNDS = 10;
// After a lost connection many rounds come at once: one question is enough.
const REFRESH_MS = 150;

/**
 * "The story so far" (docs/spec.md §8): a folded card above the newest rounds with the synopsis and the story's contents, every chapter with its
 * summary, loaded when it is opened. Until the chapters have pages of their own (ADR-0032), each entry shows the rounds from its first on in the
 * page: `showFrom(round)` loads them and goes there. It is there once a chapter has closed or many rounds are above the ones shown;
 * `change(change)` makes a change to it while the page is open.
 */
export function storySoFar(adventureId, { showFrom, change }) {
  const summary = el('summary');
  const body = el('div');
  const details = el('details', {}, summary, body);
  const node = el('section', { class: 'card so-far', hidden: true, 'aria-label': t('soFar.title') }, details);
  let asked = 0;
  let timer = null;
  /** Counts what was shown or asked for, so that an older answer does not come over a newer one. */
  let latest = 0;
  /** The first round the page had when it was opened. */
  let pageFrom = 0;

  function title(chapters) {
    const closed = chapters.filter((c) => c.closed);
    if (closed.length === 0) return t('soFar.title');
    const last = closed.at(-1).lastRound;
    if (last === 0) return t('soFar.chapterOpening');
    return t(closed.length === 1 ? 'soFar.chapter' : 'soFar.chapters', { count: closed.length, last });
  }

  /** A button that goes to `round`; what goes wrong is said below it. */
  function readFrom(round, label) {
    const problem = el('div');
    const button = el('button', { type: 'button', class: 'btn btn-small' }, label);
    button.addEventListener('click', async () => {
      problem.replaceChildren();
      button.textContent = t('common.loading');
      try {
        await showFrom(round);
      } catch (error) {
        problem.replaceChildren(message('error', errorText(error.code)));
      }
      button.textContent = label;
    });
    return [button, problem];
  }

  function name({ number, closed }) {
    if (number == null) return null;
    return el('strong', {}, closed ? t('codex.chapter', { number }) : t('soFar.now', { number }));
  }

  async function load() {
    const now = ++asked;
    body.replaceChildren(el('p', { class: 'muted' }, t('common.loading')));
    try {
      // The chapters' bounds come from the story: the Codex has the closed ones only, and one may have closed since the page was opened.
      const [codex, story] = await Promise.all([api('GET', `/api/adventures/${adventureId}/codex`), api('GET', `/api/adventures/${adventureId}/story?last=1`)]);
      if (now !== asked) return;
      summary.textContent = title(story.chapters);
      const summaries = new Map(codex.chapters.map((c) => [c.firstRound, c.summary]));
      body.replaceChildren(
        codex.synopsis ? el('p', { class: 'so-far-synopsis' }, codex.synopsis.text) : '',
        ...readFrom(0, t('soFar.beginning')),
        el('ul', { class: 'so-far-chapters' }, story.chapters.toReversed().map((c) => el('li', {},
          el('p', { class: 'so-far-chapter' }, name(c), ' ', el('span', { class: 'muted' }, chapterRounds(c.firstRound, c.lastRound))),
          c.closed && summaries.get(c.firstRound) ? el('p', { class: 'so-far-summary' }, summaries.get(c.firstRound)) : null,
          readFrom(c.firstRound, c.firstRound === 0 ? t('soFar.fromOpening') : t('soFar.from', { round: c.firstRound }))))));
    } catch (error) {
      if (now === asked) body.replaceChildren(message('error', errorText(error.code)));
    }
  }

  async function refresh() {
    timer = null;
    if (details.open) return;
    const now = ++latest;
    try {
      const { chapters } = await api('GET', `/api/adventures/${adventureId}/story?last=1`);
      if (now === latest && !details.open) change(() => render(chapters));
    } catch {
      // The next round asks again.
    }
  }

  function render(chapters) {
    node.hidden = !(chapters.some((c) => c.closed) || pageFrom > MANY_ROUNDS);
    summary.textContent = title(chapters);
  }

  details.addEventListener('toggle', () => { if (details.open) load(); });

  return {
    node,
    /** The page shows this slice of the newest rounds. */
    show({ chapters, firstRound }) {
      latest += 1;
      pageFrom = firstRound;
      render(chapters);
      if (details.open) load();
    },
    /** A chapter may have closed. While somebody reads the card it stays as it is; opening it again brings it up to date. */
    refreshSoon() {
      timer ??= setTimeout(refresh, REFRESH_MS);
    },
    stop() {
      latest += 1;
      clearTimeout(timer);
    },
  };
}
