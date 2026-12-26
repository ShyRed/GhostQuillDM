// The people of an adventure and their characters (docs/spec.md §3 and §8): the players on their own, as the setup shows them beside the list of
// characters, and both in one list on the page of an adventure that has started (#126).
import { api } from '../api.js';
import { confirmButton, el, keyedRows, message } from '../dom.js';
import { errorText, t } from '../i18n.js';
import { characterBadges, characterLine, departureToggle, playerLabel } from './characters.js';
import { builderUrl } from './joining.js';

const hostBadge = () => el('span', { class: 'badge badge-active' }, t('adventures.role.host'));

/**
 * The setup's list of players (#14): the host kicks a player, deciding whether their character is written out or kept as an NPC, and may block them
 * from asking to join again; the users blocked so far can be let back in.
 */
export function playersPanel(adventure, characters, run) {
  return el('section', { class: 'card' },
    el('h2', {}, t('adventures.playersTitle', { count: adventure.players.length, max: adventure.maxPlayers })),
    adventure.players.length === 0
      ? el('p', { class: 'muted' }, t('adventures.playersNone'))
      : el('ul', { class: 'people' }, adventure.players.map((p) => el('li', { class: 'player-row' },
        el('span', {}, p.username),
        p.id === adventure.host.id ? hostBadge() : kickForm(adventure, p, characters.find((c) => c.player?.id === p.id), run)))),
    el('small', { class: 'hint' }, t('adventures.hostPlaysHint')),
    ...blockedList(adventure, run));
}

/** The host's kick for one player, folded away until opened: written out (the default) or NPC, an optional block, and a confirmation. */
function kickForm(adventure, player, character, run) {
  const name = `kick-${player.id}`;
  const choice = (value, label, checked) => el('label', { class: 'check' },
    el('input', { type: 'radio', name, value, checked }), el('span', {}, label));
  const block = el('input', { type: 'checkbox', name: `${name}-block` });
  const form = el('div', { class: 'kick-form' },
    character ? el('fieldset', { class: 'fieldset' },
      el('legend', { class: 'field-label' }, t('adventures.kickCharacter', { name: character.name })),
      choice('written_out', t('adventures.kickWrittenOut'), true),
      choice('npc', t('adventures.kickNpc'), false)) : null,
    el('label', { class: 'check' }, block, el('span', {}, t('adventures.kickBlock'))),
    el('div', { class: 'actions' }, confirmButton(t('adventures.kick'), t('adventures.kickConfirm', { name: player.username }), () => {
      const npc = form.querySelector(`input[name="${name}"]:checked`)?.value === 'npc';
      run(() => api('POST', `/api/adventures/${adventure.id}/players/${player.id}/kick`, { npc, block: block.checked }),
        t('adventures.kicked', { name: player.username }));
    })));
  return el('details', { class: 'kick' }, el('summary', {}, t('adventures.kickOpen')), form);
}

/** The users the host has blocked, each with the way back in; nothing while there are none. */
function blockedList(adventure, run) {
  const blocked = adventure.blocked ?? [];
  if (blocked.length === 0) return [];
  return [
    el('h3', { class: 'sheet-subhead' }, t('adventures.blockedTitle')),
    el('p', { class: 'muted' }, t('adventures.blockedHint')),
    el('ul', { class: 'people' }, blocked.map((b) => el('li', {},
      el('span', {}, b.username),
      el('button', { type: 'button', class: 'btn btn-small', onclick: () => run(
        () => api('DELETE', `/api/adventures/${adventure.id}/blocks/${b.id}`), t('adventures.unblocked', { name: b.username })) },
      t('adventures.unblock'))))),
  ];
}

/** A player leaves the adventure, after a second click; a refusal is said in `status`. */
function leaveBox(adventure, status) {
  return el('div', { class: 'leave-box' },
    el('p', { class: 'muted' }, t('adventures.leaveHint')),
    confirmButton(t('adventures.leave'), t('adventures.leaveConfirm'), async () => {
      status.replaceChildren();
      try {
        await api('POST', `/api/adventures/${adventure.id}/leave`);
        location.hash = '#/';
      } catch (error) {
        status.replaceChildren(message('error', errorText(error.code)));
      }
    }));
}

/**
 * The group (#126): everybody who plays with their character, then the characters without a player, with what the host and the user can do about each.
 * `update(adventure, characters)` brings it up to date; whoever is the same as before keeps their row, and with it what the host has begun there.
 */
export function groupPanel(me, run, status) {
  const heading = el('h2');
  const list = el('ul', { class: 'people group' });
  const none = el('p', { class: 'muted' }, t('adventures.playersNone'));
  const foot = el('div');
  let adventure = null;
  let footShows = null;

  const rows = keyedRows(list, (row) => JSON.stringify(row), ({ player, character, isHost, open }) => {
    const hosted = adventure.role === 'host';
    return el('li', {},
      character ? characterLine(adventure.id, character)
        : el('span', { class: 'character-line' }, el('span', { class: 'character-name' }, player.username), el('span', { class: 'muted' }, t('group.noCharacter'))),
      el('span', { class: 'adventure-meta' },
        character ? [
          ...characterBadges(character), player?.id === me.id ? playerLabel(character, me) : null,
          player ? el('span', {}, t('characters.playedBy', { name: player.username })) : playerLabel(character, me),
        ] : null,
        isHost ? hostBadge() : null,
        hosted && character ? departureToggle(adventure.id, character, run) : null),
      hosted && open && player && !isHost ? kickForm(adventure, player, character, run) : null);
  });

  /** What stands below the list: the way to the user's character, what may still be decided, who is blocked, and leaving. */
  function footNodes(mine, departing) {
    const isHost = adventure.role === 'host';
    const open = adventure.state !== 'finished';
    const full = adventure.players.length >= adventure.maxPlayers;
    // The host takes a place with their first character only; a dead character's player keeps theirs. A player without any is led on from the top.
    const canBuild = open && (mine ? mine.dead : isHost && !full);
    const hint = (key) => el('small', { class: 'hint' }, t(key));
    return [
      isHost && departing ? hint('characters.departureHint') : null,
      canBuild ? el('div', { class: 'actions' },
        el('a', { class: 'btn', href: builderUrl(adventure.id) }, t(mine ? 'characters.buildNew' : 'characters.build'))) : null,
      !mine && isHost && open ? hint(full ? 'characters.hostFullLaterHint' : 'characters.hostBuildHint') : null,
      adventure.players.some((p) => p.id === adventure.host.id) ? null : hint('adventures.hostPlaysHint'),
      ...(isHost ? blockedList(adventure, run) : []),
      !isHost && open ? leaveBox(adventure, status) : null,
    ].filter(Boolean);
  }

  function update(now, characters) {
    adventure = now;
    const { players, maxPlayers, state, blocked, host } = adventure;
    heading.textContent = t('group.title', { count: players.length, max: maxPlayers });
    none.hidden = players.length > 0;
    const open = state !== 'finished';
    rows([
      ...players.map((player) => ({ player, character: characters.find((c) => c.player?.id === player.id) ?? null, isHost: player.id === host.id, open })),
      ...characters.filter((c) => !c.player).map((character) => ({ player: null, character, isHost: false, open })),
    ]);
    const mine = characters.find((c) => c.player?.id === me.id);
    const departing = characters.some((c) => c.departureOpen);
    const shows = JSON.stringify([players, maxPlayers, open, blocked, mine?.dead, departing]);
    if (shows === footShows) return;
    footShows = shows;
    foot.replaceChildren(...footNodes(mine, departing));
  }

  return { node: el('section', { class: 'card' }, heading, none, list, foot), update };
}
