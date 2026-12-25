// The join requests on the host's open page (#116, docs/spec.md §8). The adventure list, which the app asks for anyway, tells that they changed (how
// many wait, and since when the newest); only then is the adventure itself asked for.
import { api } from './api.js';
import { announce } from './dom.js';
import { t } from './i18n.js';
import { watchClosely } from './notify.js';

let asked = 0;
// The newest answer about a host's adventure, by when it was asked for.
let newest = { id: null, seq: 0, requests: [] };

/**
 * The adventure as the server has it. If a request that was sent later has been answered already, the join requests are the ones it brought: an
 * answer that comes late neither hides a new request nor brings back one the host has just decided on.
 */
export async function askAdventure(id) {
  const seq = ++asked;
  const adventure = await api('GET', `/api/adventures/${id}`);
  if (adventure.role !== 'host') return adventure;
  if (newest.id === id && newest.seq > seq) return { ...adventure, joinRequests: newest.requests };
  newest = { id, seq, requests: adventure.joinRequests };
  return adventure;
}

/** Whether the page's `requests` are the ones the list's `item` is about. */
const upToDate = (requests, item) => requests.length === (item.joinRequestCount ?? 0)
  && (requests.length === 0 || requests.at(-1).requestedAt === item.newestJoinRequestAt);

/**
 * Calls `take(adventure)` when the join requests of the host's adventure `id` are others than `shown()`, and tells screen readers who is new, until
 * the returned function is called.
 */
export function watchRequests(id, shown, take) {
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
    const known = new Set(shown().map((r) => r.userId));
    const names = adventure.joinRequests.filter((r) => !known.has(r.userId)).map((r) => r.username);
    take(adventure);
    if (names.length > 0) announce(t('setup.check.requests', { names: names.join(', ') }));
  });
  return () => {
    stopped = true;
    unwatch();
  };
}
