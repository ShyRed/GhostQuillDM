// The invite link (#116, docs/spec.md §3): the app's own address with the invite code behind the #, e.g. https://play.example/#/join/ABCD-EFGH, which
// browsers keep to themselves, so no server or proxy log gets to see it. Whoever has to sign in or register first does so at that address
// (`…/register` is the same link with the other form), so nothing is kept for somebody who only looked. Only the code of a user who waits for an
// admin is kept in localStorage too, for a later sign-in in this browser. It belongs to that user: nobody else who signs in here is led to it.

const KEY = 'gq.invite';
// Only what a code can hold is taken from the address: chat apps like to add a full stop, or a parameter of their own.
const INVITE = /^\/join\/([\w-]{0,16})[^/]*(\/register)?$/;

/** The link's part behind the address of the app; `register`: with the form for a new account. */
export const inviteUrl = (code, register = false) => `#/join/${code}${register ? '/register' : ''}`;

/** The whole link, from the address this browser shows: behind a reverse proxy the server does not know it. */
export const inviteLink = (code) => `${location.origin}${location.pathname}${inviteUrl(code)}`;

/** What an invite link's `path` (the part behind the #) says, as `{ code, register }`; null for any other. */
export function inviteAt(path) {
  const [, code, register] = INVITE.exec(path) ?? [];
  return code === undefined ? null : { code, register: register !== undefined };
}

// The name too: the id of a deleted user can be given to the next one who registers.
const keyOf = ({ id, username }) => `${KEY}.${id}.${username}`;

/** Keeps the code for `user`, who waits for an admin. Without site data only the address has it. */
export function keepInvite(user, code) {
  try { localStorage.setItem(keyOf(user), code); } catch { /* storage unavailable */ }
}

/** The code kept for `user`, or null. */
export function keptInvite(user) {
  try { return localStorage.getItem(keyOf(user)); } catch { return null; }
}

export function forgetInvite(user) {
  try { localStorage.removeItem(keyOf(user)); } catch { /* storage unavailable */ }
}
