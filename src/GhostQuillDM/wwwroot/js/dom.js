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

/**
 * Says something to screen readers without showing it: the page itself is no live region, so only what is said here, alerts and status
 * lines are read out. The region stays on the page, since many screen readers miss one that appears together with its text.
 */
export function announce(text) {
  const announcer = document.getElementById?.('announcer');
  if (announcer) announcer.textContent = text;
}

/** A message for the user. A success is the answer to something they just did, so it is announced as well. */
export function message(kind, text) {
  if (kind === 'success') {
    announce(text);
    return el('p', { class: `msg msg-${kind}` }, text);
  }
  return el('p', { class: `msg msg-${kind}`, role: kind === 'error' ? 'alert' : 'status' }, text);
}

/** A button that asks for a second click before running a destructive (or costly) action. */
export function confirmButton(label, confirmLabel, action, className = 'btn btn-small btn-danger') {
  const button = el('button', { type: 'button', class: className }, label);
  let armed = false;
  let timer;
  button.addEventListener('click', () => {
    if (!armed) {
      armed = true;
      button.textContent = confirmLabel;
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
