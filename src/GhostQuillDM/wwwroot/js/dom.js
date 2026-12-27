// Tiny DOM builder: text is always set as text, never parsed as HTML.
export function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs ?? {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key.startsWith('on') && typeof value === 'function') node.addEventListener(key.slice(2), value);
    else if (key === 'class') node.className = value;
    else if (value === true) node.setAttribute(key, '');
    else node.setAttribute(key, String(value));
  }
  for (const child of children.flat()) {
    if (child === undefined || child === null || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

export function field(label, input, hint) {
  return el('label', { class: 'field' }, el('span', { class: 'field-label' }, label), input, hint ? el('small', { class: 'hint' }, hint) : null);
}

// Long enough for a screen reader to notice the line; then it goes, so nobody finds it later.
const ANNOUNCED_MS = 5000;

/**
 * Says something to screen readers without showing it. The page itself is no live region, so what changes in place (an answer, a button that
 * asks again) is read out only when it is said here, stands in an alert, or changes in a status line that was there before: many screen
 * readers miss a status line that appears together with its text. Each announcement is a line of its own, so the same text can be said twice.
 *
 * It belongs to the page it is made on, and goes with it ({@link pageIs}). What comes after a wait may come when the page is gone: `about`, a node of
 * that page, says then that there is nobody to tell. What the next page is to say goes to `app.sayNext`.
 */
export function announce(text, about = null) {
  const announcer = document.getElementById?.('announcer');
  if (!announcer || (about && !isHere(about))) return;
  const line = el('p', {}, text);
  announcer.append(line);
  setTimeout(() => line.remove(), ANNOUNCED_MS);
  return line;
}

// The page on the screen, and what it was before it was shown again, as in another language: what the user began there still has its answer to come.
let pages = new WeakSet();

/** `view` is on the screen now. `isAnother` says that the page before is gone, or its user, and what was announced goes with it; null: nothing is there. */
export function pageIs(view, isAnother = true) {
  if (isAnother) {
    document.getElementById('announcer').replaceChildren();
    pages = new WeakSet();
  }
  if (view) pages.add(view);
}

/** Whether `node` belongs to the page on the screen, or did so before that was shown again. */
function isHere(node) {
  if (node.isConnected !== false) return true;
  for (let n = node; n; n = n.parentNode) if (pages.has(n)) return true;
  return false;
}

/**
 * A message for the user, to be put on the page at once. A success is the answer to something they just did, so it is announced, unless the page it is put
 * on is gone by now; announce() an info that is one too.
 */
export function message(kind, text) {
  if (kind === 'success') {
    const node = el('p', { class: `msg msg-${kind}` }, text);
    const line = announce(text);
    queueMicrotask(() => { if (!isHere(node)) line?.remove(); });
    return node;
  }
  return el('p', { class: `msg msg-${kind}`, role: kind === 'error' ? 'alert' : 'status' }, text);
}

/**
 * A button that asks for a second click before running a destructive (or costly) action; only while `needed()` if that is given. On a narrow screen the
 * stylesheet makes it as wide as its question needs, so it stands still when it asks.
 */
export function confirmButton(label, confirmLabel, action, className = 'btn btn-small btn-danger', needed = () => true) {
  const button = el('button', { type: 'button', class: className, 'data-confirm': confirmLabel }, label);
  let armed = false;
  let timer;
  button.addEventListener('click', () => {
    if (!armed && needed()) {
      armed = true;
      button.textContent = confirmLabel;
      announce(confirmLabel);
      timer = setTimeout(() => { armed = false; button.textContent = label; }, 4000);
      return;
    }
    clearTimeout(timer);
    // Back to unarmed, so a button that stays on the page (e.g. a rebuild) asks again next time.
    armed = false;
    button.textContent = label;
    action();
  });
  return button;
}

/** Whether the keyboard has no place on the page any more: what had the focus is gone. */
export const focusLost = () => !document.activeElement?.isConnected || document.activeElement === document.body;

/** Where the part of the screen begins that the page's header leaves free: what stands above that is not seen. */
export const headerEdge = () => Math.max(0, document.querySelector?.('.topbar')?.getBoundingClientRect().bottom ?? 0);

// Whether the page is held where it is by other means now. Then what comes in must not be made up for here as well.
let isHeld = () => false;

/** `held` says from now on whether the page is held by other means (scroll-place.js). */
export function leaveHoldTo(held) {
  isHeld = held;
}

// When something above the user changes, the browser may keep the page still by itself. Both elements say if it does: Chromium goes by the body alone (#133).
const setAnchoring = (value) => { for (const { style } of [document.documentElement, document.body]) style.overflowAnchor = value; };

/** From now on the browser does not keep the page still by itself. */
export const stopAnchoring = () => setAnchoring('none');

/** The browser keeps the page still by itself again. */
export const resumeAnchoring = () => setAnchoring('');

/** The same from the next frame on; while the user is held at their place that is up to the hold. */
const resumeAnchoringSoon = () => requestAnimationFrame(() => { if (!isHeld()) resumeAnchoring(); });

/** Puts content above `anchor` without moving it on the screen. Not every browser does that by itself, and one that does must not do it as well. */
export function holdStill(anchor, change) {
  if (isHeld()) {
    change();
    return;
  }
  stopAnchoring();
  try {
    const before = anchor.getBoundingClientRect().top;
    change();
    window.scrollBy(0, anchor.getBoundingClientRect().top - before);
  } finally {
    resumeAnchoringSoon();
  }
}

/**
 * Changes the page around the user: the first of `anchors` that can be seen on the page before and after stays where it is on the screen. Each is a
 * function that gives the node, as the change may put another one in its place.
 */
export function holdOneOf(anchors, change) {
  if (isHeld()) {
    change();
    return;
  }
  // What is hidden has no place.
  const placeOf = (node) => (node?.isConnected && node.getClientRects().length > 0 ? node.getBoundingClientRect().top : undefined);
  stopAnchoring();
  try {
    const before = anchors.map((node) => placeOf(node()));
    change();
    const held = anchors.findIndex((node, i) => before[i] !== undefined && placeOf(node()) !== undefined);
    if (held >= 0) window.scrollBy(0, anchors[held]().getBoundingClientRect().top - before[held]);
  } finally {
    resumeAnchoringSoon();
  }
}

/** Makes `nodes` the children of `parent`. Those that are there already are not taken out, so they keep the focus and what is in them. */
export function place(parent, nodes) {
  for (const child of [...parent.childNodes]) if (!nodes.includes(child)) child.remove();
  nodes.forEach((node, i) => {
    const there = parent.childNodes[i] ?? null;
    if (there !== node) parent.insertBefore(node, there);
  });
}

/**
 * Changes `part` of the page by itself, while the user may be anywhere on it: what they are at (the control with the focus, if it can be seen), or
 * else what stands below a part they have scrolled past, does not move on the screen.
 */
export function holdView(part, change) {
  const edge = headerEdge();
  const seen = (node) => { const { top, bottom } = node.getBoundingClientRect(); return bottom > edge && top < window.innerHeight; };
  const focused = document.activeElement;
  const at = focused && focused !== document.body && !part.contains(focused) && seen(focused) ? focused
    : part.getBoundingClientRect().bottom <= edge ? part.nextElementSibling : null;
  if (at) holdStill(at, change);
  else change();
}

/** Changes `part` of the page; if what has the focus in it goes away or is hidden, the focus goes to `heading`. */
export function holdFocus(part, heading, change) {
  const within = part.contains(document.activeElement);
  change();
  // A browser takes the focus from what is hidden only later.
  if (!within || !(focusLost() || document.activeElement.getClientRects().length === 0)) return;
  heading.tabIndex = -1;
  heading.focus({ preventScroll: true });
}

/**
 * The rows of `list`, one per item: call the returned function with the items to show. An item that is there already, by its `key`, keeps its row,
 * and with it the focus and what was pressed in it; `change(row, item)` brings that up to date.
 */
export function keyedRows(list, key, make, change = () => {}) {
  const rows = new Map();
  return (items) => {
    const keys = new Set(items.map(key));
    for (const k of [...rows.keys()]) if (!keys.has(k)) rows.delete(k);
    place(list, items.map((item) => {
      const k = key(item);
      const row = rows.get(k) ?? make(item);
      rows.set(k, row);
      change(row, item);
      return row;
    }));
  };
}

/**
 * The parts of something that is brought up to date: the returned function gives the part `name`, made anew only when what it `shows` has changed; else
 * `again(node)` brings it up to date.
 */
export function keptParts() {
  const made = new Map();
  return (name, shows, make, again = () => {}) => {
    const now = JSON.stringify(shows);
    const known = made.get(name);
    if (known && known.shows === now) {
      again(known.node);
      return known.node;
    }
    const node = make();
    made.set(name, { shows: now, node });
    return node;
  };
}

/** Whether `node` stands still by itself while the page is scrolled, as the chat does beside the story on a wide screen. */
function standsStill(node) {
  for (let n = node; n && n !== document.body; n = n.parentElement) if (/sticky|fixed/.test(getComputedStyle(n).position)) return true;
  return false;
}

/**
 * Changes the page around the box the user is writing in: that stays where it is on the screen, unless it goes away with the change. Only one that they see:
 * who has left it behind to read elsewhere on the page is not moved for its sake. With one that does not go along with the page there is nothing to make up
 * for, and the browser keeps the page still as it does for who writes nowhere.
 */
export function holdWriting(change) {
  const box = document.activeElement;
  if (box?.tagName !== 'TEXTAREA' || !box.isConnected || standsStill(box)) {
    change();
    return;
  }
  const { top, bottom } = box.getBoundingClientRect();
  if (bottom > headerEdge() && top < window.innerHeight) holdOneOf([() => box], change);
  else change();
}
