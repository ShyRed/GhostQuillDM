import { el } from './dom.js';

/**
 * A table of the admin pages (docs/spec.md §8, #129). The stylesheet shows it as a table on a wide screen and each row as a card on a narrow one, so
 * there is one set of markup for both. `columns` are the columns' names, or { name, class } for one whose cells have a class of their own; `rows` the
 * rows' cells, each what el() takes as children. The first cell of a row names the row.
 *
 * The roles say what the elements are anyway: some browsers forget it for an element that is no longer displayed as a part of a table. A card shows
 * the column's name beside each value from `data-label`; for a screen reader the column's heading stays on the page.
 */
export function dataTable(columns, rows) {
  const all = columns.map((column) => (typeof column === 'string' ? { name: column } : column));
  const cell = (content, i) => el(i === 0 ? 'th' : 'td', {
    role: i === 0 ? 'rowheader' : 'cell', scope: i === 0 ? 'row' : null, class: all[i].class, 'data-label': all[i].name,
  }, el('div', { class: 'cell' }, ...[content].flat(Infinity)));
  return el('div', { class: 'table-wrap' }, el('table', { class: 'table', role: 'table' },
    el('thead', { role: 'rowgroup' }, el('tr', { role: 'row' },
      all.map((column) => el('th', { role: 'columnheader', scope: 'col', class: column.class === 'num' ? 'num' : null }, column.name)))),
    el('tbody', { role: 'rowgroup' }, rows.map((cells) => el('tr', { role: 'row' }, cells.map(cell))))));
}
