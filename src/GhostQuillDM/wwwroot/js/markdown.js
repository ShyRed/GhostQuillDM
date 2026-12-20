// The sanitized Markdown subset of DM turns (docs/spec.md §8): paragraphs, **bold**, *italic*, bulleted and numbered lists, and
// > quotes. Nothing else is interpreted: raw HTML, images, links and headings stay literal text. Rendering builds elements one by
// one from a fixed list of tags and puts all text in text nodes, so no input can ever become markup.
import { el } from './dom.js';

const QUOTE = /^ {0,3}> ?/;
const BULLET = /^ {0,3}[-*+][ \t]+/;
const ORDERED = /^ {0,3}\d{1,9}[.)][ \t]+/;
const WORD = /[\p{L}\p{N}]/u;
const SPACE = /\s/;

/**
 * Parses text into blocks: { type: 'p', lines }, { type: 'ul' | 'ol', items }, { type: 'quote', blocks }. A line (of a paragraph
 * or a list item) is a list of inline nodes: { type: 'text', text } or { type: 'strong' | 'em', children }.
 */
export function parseMarkdown(text) {
  const lines = String(text ?? '').replace(/\r\n?/g, '\n').split('\n');
  const blocks = [];
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    if (line.trim() === '') {
      i++;
    } else if (QUOTE.test(line)) {
      const quoted = [];
      while (i < lines.length && QUOTE.test(lines[i])) quoted.push(lines[i++].replace(QUOTE, ''));
      blocks.push({ type: 'quote', blocks: parseMarkdown(quoted.join('\n')) });
    } else if (BULLET.test(line) || ORDERED.test(line)) {
      const marker = BULLET.test(line) ? BULLET : ORDERED;
      const items = [];
      while (i < lines.length && marker.test(lines[i])) {
        const item = [lines[i++].replace(marker, '')];
        // Indented lines continue the item.
        while (i < lines.length && /^[ \t]+\S/.test(lines[i]) && !BULLET.test(lines[i]) && !ORDERED.test(lines[i])) item.push(lines[i++].trim());
        items.push(item.map(parseInline));
      }
      blocks.push({ type: marker === BULLET ? 'ul' : 'ol', items });
    } else {
      const paragraph = [];
      while (i < lines.length && lines[i].trim() !== '' && !QUOTE.test(lines[i]) && !BULLET.test(lines[i]) && !ORDERED.test(lines[i])) {
        paragraph.push(parseInline(lines[i++].trim()));
      }
      blocks.push({ type: 'p', lines: paragraph });
    }
  }
  return blocks;
}

/** Inline emphasis: **strong** or __strong__, *em* or _em_ (underscores only at word boundaries, so snake_case stays). */
export function parseInline(text) {
  const nodes = [];
  let plain = 0;
  let i = 0;
  while (i < text.length) {
    const ch = text[i];
    if (ch !== '*' && ch !== '_') {
      i++;
      continue;
    }
    const mark = text[i + 1] === ch ? ch + ch : ch;
    const close = canOpen(text, i, mark) ? findClose(text, i + mark.length, mark) : -1;
    if (close === -1) {
      i += mark.length;
      continue;
    }
    if (i > plain) nodes.push({ type: 'text', text: text.slice(plain, i) });
    nodes.push({ type: mark.length === 2 ? 'strong' : 'em', children: parseInline(text.slice(i + mark.length, close)) });
    i = close + mark.length;
    plain = i;
  }
  if (plain < text.length) nodes.push({ type: 'text', text: text.slice(plain) });
  return nodes;
}

function canOpen(text, at, mark) {
  const next = text[at + mark.length];
  if (next === undefined || SPACE.test(next)) return false;
  return mark[0] !== '_' || at === 0 || !WORD.test(text[at - 1]);
}

/** Where the emphasis opened before <from> closes, or -1: a mark after a non-space, and for single marks not half of a double. */
function findClose(text, from, mark) {
  const ch = mark[0];
  for (let j = text.indexOf(mark, from); j !== -1; j = text.indexOf(mark, j + 1)) {
    if (j === from || SPACE.test(text[j - 1])) continue;
    if (mark.length === 1 && (text[j + 1] === ch || text[j - 1] === ch)) continue;
    if (ch === '_' && j + mark.length < text.length && WORD.test(text[j + mark.length])) continue;
    return j;
  }
  return -1;
}

/** The text as elements of the subset, inside a <div class="md">. */
export function renderMarkdown(text) {
  return el('div', { class: 'md' }, parseMarkdown(text).map(renderBlock));
}

function renderBlock(block) {
  switch (block.type) {
    case 'quote':
      return el('blockquote', {}, block.blocks.map(renderBlock));
    case 'ul':
    case 'ol':
      return el(block.type, {}, block.items.map((item) => el('li', {}, renderLines(item))));
    default:
      return el('p', {}, renderLines(block.lines));
  }
}

function renderLines(lines) {
  return lines.flatMap((line, index) => (index === 0 ? renderInline(line) : [el('br'), ...renderInline(line)]));
}

function renderInline(nodes) {
  return nodes.map((node) => (node.type === 'text' ? node.text : el(node.type === 'strong' ? 'strong' : 'em', {}, renderInline(node.children))));
}
