// The reading pages (docs/spec.md §8, ADR-0032): every chapter of the story on a page of its own, to be read and nothing else. The address names a round, not
// the chapter: a rebuild may close the chapters again with other numbers and bounds, and the address still leads to the same scene.
import { api, ApiError } from '../api.js';
import { copyText, linkTo } from '../copy.js';
import { announce, el, focusLost, holdOneOf, holdStill, message, place } from '../dom.js';
import { dropIfGone } from '../drafts.js';
import { chapterRounds, errorText, plural, t } from '../i18n.js';
import { titled } from '../page-title.js';
import { readingPosition, unsavedPosition, withUnsaved } from '../reading-position.js';
import { storyRounds, storyUrl } from '../story-rounds.js';

// Parts of a long chapter that are asked for side by side.
const PARTS_AT_ONCE = 5;
// How often a chapter is loaded from its start again because its bounds have changed meanwhile.
const TRIES = 3;

/** The chapter that holds `round`: every round told is in exactly one. */
const chapterWith = (chapters, round) => chapters.find((c) => c.firstRound <= round && round <= c.lastRound);

/** The chapter that holds `round`, or the part of it that does when it is long. */
const partWith = (id, round) => api('GET', `/api/adventures/${id}/story?chapterOf=${round}`);

/**
 * The chapter that holds `round` from its start to the part with that round: { parts, chapters }, `chapters` as the server had them last. A chapter that
 * closes between two answers comes in other parts, or ends before the round: then it is loaded anew.
 */
async function chapterUpTo(id, round) {
  for (let i = 0; i < TRIES; i++) {
    const wanted = await partWith(id, round);
    const start = chapterWith(wanted.chapters, round).firstRound;
    if (wanted.firstRound === start) return { parts: [wanted], chapters: wanted.chapters };
    const parts = [await partWith(id, start)];
    // Every part but the last is as long as the first.
    const size = parts[0].lastRound - start + 1;
    let next = start + size;
    while (next < wanted.firstRound) {
      const asked = [];
      for (; next < wanted.firstRound && asked.length < PARTS_AT_ONCE; next += size) asked.push(partWith(id, next));
      parts.push(...await Promise.all(asked));
    }
    const { chapters } = parts.at(-1);
    if (parts.at(-1).lastRound < round) parts.push(wanted);
    const isWhole = parts.every((part, i) => (i === 0 ? part.firstRound === start : part.firstRound === parts[i - 1].lastRound + 1)
      && chapterWith(part.chapters, part.firstRound).firstRound === start);
    if (isWhole && chapterWith(chapters, round)?.firstRound === start) return { parts, chapters };
  }
  throw new ApiError(0, 'server_error');
}

/** What the page is called: the chapter with its rounds. While a rebuild has not numbered it again, only the rounds. */
function chapterName({ number, firstRound, lastRound }) {
  if (number != null) return t('reading.chapter', { number, rounds: chapterRounds(firstRound, lastRound) });
  if (lastRound === 0) return t('story.opening');
  return plural('reading.rounds', lastRound - firstRound + 1, { first: firstRound, last: lastRound });
}

const feedUrl = (id) => `#/adventures/${id}/feed`;

/** The page's head: what is read here, the adventure, and the ways to its other pages. */
const pageHead = (id, heading, title, ...links) => el('div', { class: 'page-head' },
  el('div', {}, heading, el('p', { class: 'muted reading-adventure' }, title)),
  el('div', { class: 'actions' },
    links,
    el('a', { class: 'btn', href: feedUrl(id) }, t('feed.open')),
    el('a', { class: 'btn', href: `#/adventures/${id}/codex` }, t('codex.open'))));

/** Nothing has been told of `round`: says so, with the ways on. */
function nothingToRead(id, round, { title, state }) {
  const isOver = state === 'finished';
  const begun = isOver || (round > 0 && state !== 'setup');
  // A longer number would not be shown as it stands in the link, and the opening has none.
  const isNumber = round > 0 && Number.isSafeInteger(round);
  const mayCome = isNumber && !isOver;
  const name = !begun ? t('reading.notBegun')
    : !isNumber ? t('reading.noSuchRound') : t(mayCome ? 'reading.noRoundYet' : 'reading.noRound', { round });
  return titled(el('div', { class: 'stack reading' },
    pageHead(id, el('h1', {}, name), title, begun && round > 0 ? el('a', { class: 'btn', href: storyUrl(id, 0) }, t('soFar.beginning')) : null),
    message('info', t(!begun ? 'reading.notBegunHint' : mayCome ? 'reading.noRoundYetHint' : 'reading.noRoundHint'))), name, title);
}

/**
 * The chapter that holds `round`. A closed one comes whole; one that is still open, or very long, in parts: those up to the round, and the next one with a
 * button at its end. The page has no stream, so it shows the story as it was when it was loaded. `moveTo(round)` changes the page's address in place: once more
 * of the chapter was loaded, a reload and going back bring that much again.
 */
export async function readingView(app, id, round, moveTo) {
  const waiting = unsavedPosition(app, id);
  const [adventure, loaded] = await Promise.all([
    api('GET', `/api/adventures/${id}`),
    chapterUpTo(id, round).catch((error) => {
      if (error.code === 'invalid_round' || error.code === 'invalid_request') return null;
      throw error;
    }),
  ]).catch(dropIfGone(`${id}/`));
  if (loaded === null) return nothingToRead(id, round, adventure);

  let { chapters } = loaded;
  let parts = loaded.parts.map(drawn);
  let loading = false;
  let left = false;
  const heading = el('h1');
  const story = el('div', { class: 'reading-story' });
  const more = el('button', { type: 'button', class: 'btn', onclick: () => showMore() });
  const problem = el('div');
  const moreBox = el('div', { class: 'reading-more' }, more, problem);
  const ways = [0, 1].map(() => el('nav', { class: 'chapter-nav', 'aria-label': t('codex.section.chapters') }));
  const view = el('div', { class: 'stack reading' },
    pageHead(id, heading, adventure.title),
    ways[0],
    el('section', { class: 'card story', 'aria-labelledby': 'story-title' },
      el('h2', { id: 'story-title', class: 'visually-hidden' }, t('feed.storyTitle')), story, moreBox),
    ways[1]);

  // Takes back what was said about the link that was copied last.
  let forget = () => {};

  /** The button beside a round's heading that copies the link to this round. If the browser does not copy, the link stands below, to be copied by hand. */
  function addCopyLink({ round: number, article, head, actions }) {
    const [label, name] = number === 0 ? [t('reading.copyOpeningLink'), t('reading.openingLink')]
      : [t('reading.copyLink', { round: number }), t('reading.link', { round: number })];
    const status = el('span', { class: 'copy-status' });
    const byHand = el('div', { class: 'copy-by-hand' });
    head.append(el('button', { type: 'button', class: 'copy-link', 'aria-label': label, title: label, onclick: async () => {
      const link = linkTo(storyUrl(id, number));
      const copied = await copyText(link);
      // A link shown further up takes its room with it.
      holdStill(head, forget);
      forget = () => {
        status.textContent = '';
        byHand.replaceChildren();
      };
      // The page was drawn anew meanwhile: there is no link on it to be copied by hand.
      if (!copied && !article.isConnected) return;
      const said = t(copied ? 'reading.linkCopied' : 'kept.copyFailed');
      announce(said, article);
      if (copied) {
        status.textContent = said;
        return;
      }
      const field = el('input', { class: 'invite-link', readonly: true, 'aria-label': name, value: link, onfocus: () => field.select() });
      byHand.replaceChildren(el('p', { class: 'hint' }, said), field);
      field.focus({ preventScroll: true });
      field.select();
      byHand.scrollIntoView({ block: 'nearest' });
    } }), status);
    article.insertBefore(byHand, actions);
  }

  /** A part of the chapter as it is shown. A round without its DM turn, which is being written or has failed, says where the story goes on. */
  function drawn({ firstRound, lastRound, events }) {
    const { draw, list, turns } = storyRounds(adventure);
    for (const { type, data } of events) draw(type, data);
    for (const turn of turns.values()) {
      addCopyLink(turn);
      if (turn.good || adventure.state === 'finished') continue;
      turn.body.replaceChildren(el('p', { class: 'story-event' }, `${t('reading.goesOn')} `, el('a', { href: feedUrl(id) }, t('feed.open'))));
    }
    return { firstRound, lastRound, list, turns };
  }

  const turnOf = (number) => parts.flatMap((part) => [...part.turns.values()]).find((turn) => turn.round === number);
  const chapter = () => chapterWith(chapters, parts[0].firstRound);

  function show() {
    const now = chapter();
    const at = chapters.indexOf(now);
    heading.textContent = chapterName(now);
    titled(view, heading.textContent, adventure.title);
    place(story, parts.map((part) => part.list));
    const way = (className, href, label) => el('a', { class: `btn ${className}`, href }, label);
    for (const nav of ways) {
      nav.replaceChildren(...[
        at > 0 ? way('chapter-previous', storyUrl(id, chapters[at - 1].firstRound), t('reading.previous')) : null,
        at + 1 < chapters.length
          ? way('chapter-next', storyUrl(id, chapters[at + 1].firstRound), t('reading.next'))
          : way('chapter-next', feedUrl(id), t('reading.toFeed')),
      ].filter(Boolean));
    }
    const { firstRound, lastRound } = parts.at(-1);
    moreBox.hidden = lastRound >= now.lastRound;
    // The next part is as long as this one, or ends with the chapter.
    const [first, last] = [lastRound + 1, Math.min(lastRound + 1 + lastRound - firstRound, now.lastRound)];
    more.textContent = plural('reading.more', last - first + 1, { first, last });
  }

  /**
   * Shows the next part. If the chapter has closed since the last one came, the answer may bring rounds again that are here already, and takes their place. If
   * the chapter has ended before that part, its rounds are in the next one: the page of the first of them takes the place of this one.
   */
  async function showMore() {
    if (loading) return;
    loading = true;
    const next = parts.at(-1).lastRound + 1;
    more.textContent = t('common.loading');
    problem.replaceChildren();
    let failure = null;
    try {
      const slice = await partWith(id, next);
      if (left) return;
      if (chapterWith(slice.chapters, next).firstRound !== parts[0].firstRound) {
        location.replace(storyUrl(id, next));
        return;
      }
      const goesOn = document.activeElement === more || focusLost();
      holdOneOf([() => turnOf(next - 1)?.article], () => {
        chapters = slice.chapters;
        parts = [...parts.filter((part) => part.firstRound < slice.firstRound), drawn(slice)];
        show();
      });
      position.learn(slice.read);
      moveTo(next);
      if (goesOn) turnOf(next).heading.focus({ preventScroll: true });
      announce(plural('reading.shown', slice.lastRound - next + 1, { first: next, last: slice.lastRound }));
    } catch (error) {
      failure = message('error', errorText(error.code));
    } finally {
      loading = false;
    }
    if (left || !failure) return;
    show();
    problem.replaceChildren(failure);
  }

  show();
  if (round !== parts[0].firstRound) {
    const { article, heading: name } = turnOf(round);
    view.startsAt = article;
    view.firstField = { focus: () => name.focus({ preventScroll: true }) };
  }
  // What the page starts with may be another round when the reader is back, so their place on it is a round's.
  view.landmarks = () => parts.flatMap((part) => [...part.turns.values()].map((turn) => [turn.round, turn.article]));
  // Reading on moves the user's reading position along (#146), once the page is where it opens.
  const { read } = withUnsaved(loaded.parts.at(-1), waiting);
  const position = readingPosition(app, id, read, { turns: () => parts.flatMap((part) => [...part.turns.values()]), readingOn: true });
  const opening = setTimeout(() => position.start(story), 0);
  view.leaving = position.leaving;
  view.cleanup = () => {
    left = true;
    clearTimeout(opening);
    position.stop();
  };
  return view;
}
