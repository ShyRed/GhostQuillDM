// The title of the browser's tab (#123, docs/spec.md §8): what the page is, then the adventure's title where there is one, then the app's name. Every
// page names itself with `titled`, and app.js shows its title together with the page, so a title is never there without its page.
const APP = 'GhostQuillDM';
const titles = new WeakMap();

/** Names the page `view`; one that is on the screen already gets its new title at once. Returns the view. */
export function titled(view, what, adventure = null) {
  titles.set(view, [what, adventure, APP].filter(Boolean).join(' · '));
  if (view.isConnected) showTitle(view);
  return view;
}

/** Shows the title of `view`, which has just been put on the screen; without one, as when nothing is there, the app's name alone. */
export function showTitle(view = null) {
  document.title = titles.get(view) ?? APP;
}
