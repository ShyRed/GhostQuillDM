// The people of an adventure and their characters (docs/spec.md §3 and §8): the players on their own, as the setup shows them beside the list of
// characters, and both in one list on the page of an adventure that has started (#126).
import { api } from '../api.js';
import { confirmButton, el, keptParts, keyedRows, place } from '../dom.js';
import { plural, t } from '../i18n.js';
import { roleBadge } from './adventures.js';
import { characterBadges, characterLine, departureToggle, playerLabel } from './characters.js';
import { builderUrl } from './joining.js';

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
        p.id === adventure.host.id ? roleBadge('host') : kickForm(adventure, p, characters.find((c) => c.player?.id === p.id), run)))),
    el('small', { class: 'hint' }, t('adventures.hostPlaysHint')),
    ...blockedList(adventure, run));
}

/**
 * The host's kick for one player, folded away until opened: written out (the default) or NPC, an optional block, and a confirmation. `update(character)`
 * tells which character they have by now; what the host has begun stays, except that a dead one can only be written out.
 */
function kickForm(adventure, player, character, run) {
  const name = `kick-${player.id}`;
  const choice = (value, label, checked) => el('label', { class: 'check' },
    el('input', { type: 'radio', name, value, checked }), el('span', {}, label));
  const legend = el('legend', { class: 'field-label' });
  const writtenOut = choice('written_out', t('adventures.kickWrittenOut'), true);
  const asNpc = choice('npc', t('adventures.kickNpc'), false);
  const becomes = el('fieldset', { class: 'fieldset' }, legend, writtenOut, asNpc);
  const update = (now) => {
    becomes.hidden = !now;
    // The server always writes a dead character out.
    asNpc.hidden = Boolean(now?.dead);
    if (asNpc.hidden) {
      asNpc.querySelector('input').checked = false;
      writtenOut.querySelector('input').checked = true;
    }
    legend.textContent = now ? t('adventures.kickCharacter', { name: now.name }) : '';
  };
  update(character);
  const block = el('input', { type: 'checkbox', name: `${name}-block` });
  const form = el('div', { class: 'kick-form' },
    becomes,
    el('label', { class: 'check' }, block, el('span', {}, t('adventures.kickBlock'))),
    el('div', { class: 'actions' }, confirmButton(t('adventures.kick'), t('adventures.kickConfirm', { name: player.username }), () => {
      const npc = !becomes.hidden && form.querySelector(`input[name="${name}"]:checked`)?.value === 'npc';
      run(() => api('POST', `/api/adventures/${adventure.id}/players/${player.id}/kick`, { npc, block: block.checked }),
        t('adventures.kicked', { name: player.username }), player.id);
    })));
  const node = el('details', { class: 'kick' }, el('summary', {}, t('adventures.kickOpen')), form);
  node.update = update;
  return node;
}

/** The users the host has blocked, each with the way back in; nothing while there are none. */
function blockedList(adventure, run) {
  const blocked = adventure.blocked ?? [];
  if (blocked.length === 0) return [];
  return [
    el('h3', { class: 'sheet-subhead' }, t('adventures.blockedTitle')),
    el('p', { class: 'muted' }, plural('adventures.blockedHint', blocked.length)),
    el('ul', { class: 'people' }, blocked.map((b) => el('li', {},
      el('span', {}, b.username),
      el('button', { type: 'button', class: 'btn btn-small', name: `unblock-${b.id}`, onclick: () => run(
        () => api('DELETE', `/api/adventures/${adventure.id}/blocks/${b.id}`), t('adventures.unblocked', { name: b.username })) },
      t('adventures.unblock'))))),
  ];
}

/** A player leaves the adventure, after a second click; a refusal is said in the page's `answers`. */
function leaveBox(adventure, answers) {
  return el('div', { class: 'leave-box' },
    el('p', { class: 'muted' }, t('adventures.leaveHint')),
    confirmButton(t('adventures.leave'), t('adventures.leaveConfirm'), async () => {
      const answer = answers.begin();
      try {
        await api('POST', `/api/adventures/${adventure.id}/leave`);
        location.hash = '#/';
      } catch (error) {
        answer.refused(error);
      }
    }));
}

/**
 * The group (#126): everybody who plays with their character, then the characters without a player, with what the host and the user can do about each.
 * `update(adventure, characters)` brings it up to date, also when somebody comes or goes elsewhere: only what is different is made anew, so what the
 * host has begun and the focus stay.
 */
export function groupPanel(me, run, answers) {
  const heading = el('h2');
  const list = el('ul', { class: 'people group' });
  const none = el('p', { class: 'muted' }, t('adventures.playersNone'));
  const foot = el('div');
  let adventure = null;

  /** One person's row, or that of a character without a player: who it is, what there is to know, and the host's kick, each as long as it is the same. */
  function personRow() {
    const row = el('li');
    const once = keptParts();
    row.update = ({ player, character, isHost, open }) => {
      const hosted = adventure.role === 'host';
      const line = once('line', character && [character.id, character.name, character.concept], () => (character ? characterLine(adventure.id, character)
        : el('span', { class: 'character-line' }, el('span', { class: 'character-name' }, player.username), el('span', { class: 'muted' }, t('group.noCharacter')))));
      const meta = once('meta', [character, isHost], () => el('span', { class: 'adventure-meta' },
        character ? [
          ...characterBadges(character), player?.id === me.id ? playerLabel(character, me) : null,
          player ? el('span', {}, t('characters.playedBy', { name: player.username })) : playerLabel(character, me),
        ] : null,
        isHost ? roleBadge('host') : null,
        hosted && character ? departureToggle(adventure.id, character, run) : null));
      const kick = hosted && open && player && !isHost
        ? once('kick', null, () => kickForm(adventure, player, character, run), (node) => node.update(character)) : null;
      place(row, [line, meta, kick].filter(Boolean));
    };
    return row;
  }

  // The id of a deleted user can be given to somebody else.
  const rows = keyedRows(list, ({ player, character }) => (player ? `${player.id} ${player.username}` : `character ${character.id}`), personRow,
    (row, item) => row.update(item));
  const once = keptParts();

  /** What stands below the list: the way to the user's character, what may still be decided, who is blocked, and leaving. */
  function footNodes(mine, departing) {
    const isHost = adventure.role === 'host';
    const open = adventure.state !== 'finished';
    const full = adventure.players.length >= adventure.maxPlayers;
    // The host takes a place with their first character only; a dead character's player keeps theirs. A player without any is led on from the top.
    const canBuild = open && (mine ? mine.dead : isHost && !full);
    const blocked = isHost ? adventure.blocked ?? [] : [];
    const build = mine ? 'characters.buildNew' : 'characters.build';
    const hint = (key) => once(key, null, () => el('small', { class: 'hint' }, t(key)));
    return [
      isHost && departing ? hint('characters.departureHint') : null,
      canBuild ? once('build', build, () => el('div', { class: 'actions' }, el('a', { class: 'btn', href: builderUrl(adventure.id) }, t(build)))) : null,
      !mine && isHost && open ? hint(full ? 'characters.hostFullLaterHint' : 'characters.hostBuildHint') : null,
      adventure.players.some((p) => p.id === adventure.host.id) ? null : hint('adventures.hostPlaysHint'),
      blocked.length > 0 ? once('blocked', blocked, () => el('div', {}, blockedList(adventure, run))) : null,
      !isHost && open ? once('leave', null, () => leaveBox(adventure, answers)) : null,
    ].filter(Boolean);
  }

  function update(now, characters) {
    adventure = now;
    const { players, maxPlayers, state, host } = adventure;
    heading.textContent = t('group.title', { count: players.length, max: maxPlayers });
    none.hidden = players.length > 0;
    const open = state !== 'finished';
    rows([
      ...players.map((player) => ({ player, character: characters.find((c) => c.player?.id === player.id) ?? null, isHost: player.id === host.id, open })),
      ...characters.filter((c) => !c.player).map((character) => ({ player: null, character, isHost: false, open })),
    ]);
    const mine = characters.find((c) => c.player?.id === me.id);
    place(foot, footNodes(mine, characters.some((c) => c.departureOpen)));
  }

  return { node: el('section', { class: 'card' }, heading, none, list, foot), update };
}
