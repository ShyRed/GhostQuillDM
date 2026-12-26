// The title of the browser's tab (#123, docs/spec.md §8): what the page is, then the adventure's title where there is one, then the app's name. Every
// page names itself with `titled`; its title is shown while the page is on the screen, and never without it.
const APP = 'GhostQuillDM';
const titles = new WeakMap();

/** Names the page `view`; one that is on the screen already gets its new title at once. Returns the view. */
export function titled(view, what, adventure = null) {
  titles.set(view, [what, adventure, APP].filter(Boolean).join(' · '));
  showTitle(view);
  return view;
}

/** Shows the title of `view`, if it is on the screen; without one, as when nothing is there, the app's name alone. */
export function showTitle(view = null) {
  if (view === null || view.isConnected) document.title = titles.get(view) ?? APP;
}

/** Puts the page `fresh` in the place of `view`, with its title; false when `view` has left the screen, and there is no place for it any more. */
export function putInPlace(view, fresh) {
  if (!view.isConnected) return false;
  view.replaceWith(fresh);
  showTitle(fresh);
  fresh.shown?.();
  return true;
}
