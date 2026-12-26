import { el, focusLost } from './dom.js';

/**
 * A table of the admin pages (docs/spec.md §8, #129). The stylesheet shows it as a table on a wide screen and each row as a card on a narrow one, so
 * there is one set of markup for both. `columns` are the columns' names, or { name, class } for one whose cells have a class of their own (its heading
 * has it only for numbers, which stand at the right); `rows` the rows' cells, each what el() takes as children. The first cell of a row names the row.
 * `keys` says for each row what it is about, for {@link holdRow}.
 *
 * The roles say what the elements are anyway: some browsers forget it for an element that is no longer displayed as a part of a table. A card shows
 * the column's name beside each value from `data-label`; for a screen reader the column's heading stays on the page.
 */
export function dataTable(columns, rows, keys = []) {
  const all = columns.map((column) => (typeof column === 'string' ? { name: column } : column));
  const cell = (content, i) => el(i === 0 ? 'th' : 'td', {
    role: i === 0 ? 'rowheader' : 'cell', scope: i === 0 ? 'row' : null, class: all[i].class, 'data-label': all[i].name,
  }, el('div', { class: 'cell' }, ...[content].flat(Infinity)));
  return el('div', { class: 'table-wrap' }, el('table', { class: 'table', role: 'table' },
    el('thead', { role: 'rowgroup' }, el('tr', { role: 'row' },
      all.map((column) => el('th', { role: 'columnheader', scope: 'col', class: column.class === 'num' ? 'num' : null }, column.name)))),
    el('tbody', { role: 'rowgroup' }, rows.map((cells, i) => el('tr', { role: 'row', 'data-row': keys[i] }, cells.map(cell))))));
}

/**
 * Shows the table in `host` anew by `change`, after an action in one of its rows. The user stays where they are: a table that is scrolled sideways stays
 * so, and the focus stays in its row, on the button that stands where the one with the focus was, else on the row's name. With the row gone it goes to
 * the name of the one that took its place, and with no row left to `heading`.
 */
export function holdRow(host, heading, change) {
  if (host.childNodes.length === 0) {
    change();
    return;
  }
  const rows = () => [...host.querySelectorAll('tr')].filter((row) => row.getAttribute('data-row') != null);
  const controls = (row) => [...row.querySelectorAll('a, button, summary')];
  const before = rows();
  const at = before.findIndex((row) => row.contains(document.activeElement));
  const control = at < 0 ? -1 : controls(before[at]).indexOf(document.activeElement);
  const left = host.querySelector('.table-wrap')?.scrollLeft;
  change();
  const wrap = host.querySelector('.table-wrap');
  if (wrap && left) wrap.scrollLeft = left;
  if (at < 0 || !focusLost()) return;
  const after = rows();
  const same = after.find((row) => row.getAttribute('data-row') === before[at].getAttribute('data-row'));
  const button = same && controls(same)[control];
  const next = button ?? (same ?? after[Math.min(at, after.length - 1)])?.querySelector('th') ?? heading;
  if (!button) next.tabIndex = -1;
  next.focus({ preventScroll: true });
}
