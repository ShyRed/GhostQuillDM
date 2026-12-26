// The parts of the adventure's page that are folded until they are wanted (#126, docs/spec.md §8): a card whose heading opens it. It is a
// <details>, so it works by touch and keyboard, and the browser's search on the page can look into it.
import { el } from '../dom.js';
import { hasDraft, whileShown } from '../drafts.js';
import { t } from '../i18n.js';

// Which parts are open, per user and adventure, for as long as the app is open in this tab: the page may be built anew, or left and come back to.
const remembered = new Map();

/**
 * The folded parts of one page. `fold(name, card, line)` makes one of a card that starts with its heading: `line` says beside the heading what is inside;
 * `draft` names what may be unsaved in it, which is said beside the heading too; `unfolded`: open until the user folds it. A part made anew stays as
 * the user left it, but one with unsaved text never comes folded. `wanted` is the part the user has come for. `show(name)` leads to a part.
 */
export function foldedParts({ me }, id, wanted) {
  const key = `${me.id} ${me.username} ${id}`;
  if (!remembered.has(key)) remembered.set(key, new Map());
  const open = remembered.get(key);
  if (wanted) open.set(wanted, true);
  const parts = new Map();

  function fold(name, card, line, { draft = null, unfolded = false } = {}) {
    // The event that tells about a click may still be on its way.
    parts.get(name)?.remember();
    const [heading, ...inside] = card.childNodes;
    heading.setAttribute('id', `part-${name}`);
    const unsaved = draft && el('span', { class: 'badge badge-pending' }, t('part.unsaved'));
    if (unsaved) {
      const mark = () => { unsaved.hidden = !hasDraft(draft); };
      mark();
      whileShown(unsaved, mark);
    }
    const details = el('details', { open: (open.get(name) ?? unfolded) || (draft !== null && hasDraft(draft)) },
      el('summary', {}, heading, ' ', unsaved, el('small', { class: 'part-line' }, line)),
      el('div', { class: 'part-body' }, inside));
    // Only what the user has changed is theirs: the browser also tells about a part that was built open.
    let known = details.open;
    const remember = () => {
      if (details.open === known) return;
      known = details.open;
      open.set(name, known);
    };
    details.addEventListener('toggle', remember);
    parts.set(name, { details, remember });
    card.replaceChildren(details);
    card.classList.add('part');
    // Not every screen reader finds a heading within a summary: the part can be found as a region as well.
    card.setAttribute('aria-labelledby', `part-${name}`);
    return card;
  }

  /** What opens the part `name`, or null when it is not on the page. */
  function summaryOf(name) {
    const details = parts.get(name)?.details;
    return details?.isConnected ? details.querySelector('summary') : null;
  }

  function show(name) {
    const summary = summaryOf(name);
    if (!summary) return;
    parts.get(name).details.open = true;
    summary.focus({ preventScroll: true });
    summary.scrollIntoView({ block: 'start' });
  }

  return { fold, summaryOf, show, has: (name) => parts.has(name) };
}
