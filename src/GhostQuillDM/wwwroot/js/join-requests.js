// The join requests on the host's open page (#116, docs/spec.md §8). The adventure list, which the app asks for anyway, tells that they changed (how
// many wait, and since when the newest) or that a place was taken or given up; only then is the adventure itself asked for.
import { api } from './api.js';
import { announce, holdView, message } from './dom.js';
import { errorText, t } from './i18n.js';
import { watchClosely } from './notify.js';

let asked = 0;
// The newest answer about a host's adventure, by when it was asked for.
let newest = { seq: 0, adventure: null };

/** The newest answer there is about the host's adventure that `adventure` is an answer about; what is made of an older one would hide a request. */
export const newestOf = (adventure) => (adventure.role === 'host' && newest.adventure?.id === adventure.id ? newest.adventure : adventure);

/**
 * The adventure as the server has it; for its host the answer to a request that was sent later, if that is here already: one that comes late neither
 * hides a new join request nor brings back one the host has just decided on.
 */
export async function askAdventure(id) {
  const seq = ++asked;
  const adventure = await api('GET', `/api/adventures/${id}`);
  if (adventure.role === 'host' && (newest.adventure?.id !== id || newest.seq < seq)) newest = { seq, adventure };
  return newestOf(adventure);
}

/** Whether the list's `item` says the same of the join requests and the places as the page's `adventure`. */
const upToDate = ({ joinRequests, players, maxPlayers }, item) => joinRequests.length === (item.joinRequestCount ?? 0)
  && (joinRequests.length === 0 || joinRequests.at(-1).requestedAt === item.newestJoinRequestAt)
  && players.length === item.playerCount && maxPlayers === item.maxPlayers;

/**
 * Looks after the join requests on a page of the host's adventure `id` until `stop()`. `shown()` is the adventure as the page has it; when its join
 * requests or places are others by now, `take(changes)` gets them, and screen readers are told who is new. When the session has ended, `status` says
 * so and nothing is asked any more, until the app finds the host signed in again (#120) or the server has answered the page: `goOn()`, which does
 * nothing while the page is looking.
 */
export function watchRequests(app, id, shown, take, status) {
  let watching = false;
  let unwatch = () => {};
  let note = null;
  // The adventure is not the host's in the list: deleted, or it is another user's list.
  let missing = false;

  async function look(adventures) {
    const item = adventures.find((a) => a.id === id);
    if (item?.role !== 'host') {
      // Asked once: for the same user, asking again would not bring it back.
      if (!missing) app.lookAgain();
      missing = true;
      return;
    }
    missing = false;
    sayIsIn();
    if (upToDate(shown(), item)) return;
    let adventure;
    try {
      adventure = await askAdventure(id);
    } catch {
      return; // The next copy of the list tries again.
    }
    if (!watching) return;
    const { joinRequests, players, maxPlayers } = adventure;
    const known = new Set(shown().joinRequests.map((r) => r.userId));
    const names = joinRequests.filter((r) => !known.has(r.userId)).map((r) => r.username);
    take({ joinRequests, players, maxPlayers });
    if (names.length > 0) announce(t('setup.check.requests', { names: names.join(', ') }));
  }

  /** Takes away what `status` says about the session: the note, or a host action's own words, if it was refused before a check was. */
  function sayIsIn() {
    const over = [...status.childNodes].filter((said) => said === note || said.textContent === errorText('unauthorized'));
    if (over.length > 0) holdView(status, () => over.forEach((said) => said.remove()));
  }

  function failed(error) {
    if (error.status !== 401 && error.status !== 403) return;
    pause();
    app.ended = true;
    note = message('error', errorText(error.code));
    holdView(status, () => status.replaceChildren(note));
  }

  function start(atOnce) {
    watching = true;
    app.resume = resume;
    unwatch = watchClosely(look, failed, { atOnce });
  }

  function pause() {
    watching = false;
    unwatch();
  }

  function stop() {
    pause();
    if (app.resume !== resume) return;
    app.resume = null;
    app.ended = false;
  }

  /** The host is signed in. Starts anew even while watching: a check under way may be one from before, which the server refuses. */
  function resume() {
    pause();
    app.ended = false;
    sayIsIn();
    start(true);
  }

  start(false);
  return { stop, goOn: () => { if (!watching) resume(); } };
}
