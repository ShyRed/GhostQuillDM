// A page that waits for somebody else (an admin, a host, a player who asks to join) checks by itself (#116).

/** How often such a page asks. */
export const CHECK_MS = 10_000;
// A request that a lost connection has swallowed may never end; after this long the next one goes out anyway.
const HANGS_MS = 30_000;

/**
 * Runs `check` every few seconds while the tab can be seen, and at once when it comes back to the front or the connection does. One at a time.
 * `failed(error)` is told when one fails; the checks go on. Returns `check()`, to run one now, and `stop()`.
 */
export function keepChecking(check, failed = () => {}) {
  let running = null;
  let startedAt = 0;
  let stopped = false;

  function now() {
    if (running && Date.now() - startedAt < HANGS_MS) return running;
    startedAt = Date.now();
    const mine = (async () => {
      try {
        await check();
      } catch (error) {
        if (!stopped) failed(error);
      } finally {
        if (running === mine) running = null;
      }
    })();
    running = mine;
    return mine;
  }

  const whenSeen = () => { if (document.visibilityState === 'visible') now(); };
  const timer = setInterval(whenSeen, CHECK_MS);
  document.addEventListener('visibilitychange', whenSeen);
  window.addEventListener('online', whenSeen);
  return {
    check: now,
    stop() {
      stopped = true;
      clearInterval(timer);
      document.removeEventListener('visibilitychange', whenSeen);
      window.removeEventListener('online', whenSeen);
    },
  };
}
