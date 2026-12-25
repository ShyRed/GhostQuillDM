// The join requests on the host's open page (#116, docs/spec.md §8). The adventure list, which the app asks for anyway, tells that they changed (how
// many wait, and since when the newest) or that a place was taken or given up; only then is the adventure itself asked for.
import { api } from './api.js';
import { announce } from './dom.js';
import { t } from './i18n.js';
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
 * Looks after the join requests on a page of the host's adventure `id` until the returned function is called. `shown()` is the adventure as the page
 * has it; when its join requests or places are others by now, `take(changes)` gets them, and screen readers are told who is new. `ended(error)` is
 * told when the session has ended: nothing is asked any more, and no request would show up.
 */
export function watchRequests(id, shown, take, ended) {
  let stopped = false;
  const unwatch = watchClosely(async (adventures) => {
    const item = adventures.find((a) => a.id === id);
    if (item?.role !== 'host' || upToDate(shown(), item)) return;
    let adventure;
    try {
      adventure = await askAdventure(id);
    } catch {
      return; // The next copy of the list tries again.
    }
    if (stopped) return;
    const { joinRequests, players, maxPlayers } = adventure;
    const known = new Set(shown().joinRequests.map((r) => r.userId));
    const names = joinRequests.filter((r) => !known.has(r.userId)).map((r) => r.username);
    take({ joinRequests, players, maxPlayers });
    if (names.length > 0) announce(t('setup.check.requests', { names: names.join(', ') }));
  }, (error) => {
    if (error.status !== 401 && error.status !== 403) return;
    stop();
    ended(error);
  });
  function stop() {
    stopped = true;
    unwatch();
  }
  return stop;
}
