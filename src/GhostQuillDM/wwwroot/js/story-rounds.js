// How a story is drawn (docs/spec.md §8): its rounds, and the lines between them. Every page that shows the story draws it with this from the feed's events
// (ADR-0013, ADR-0032), so that a round looks the same everywhere. What can still happen to a round, a DM turn being written or rewritten, is the playing
// page's own (views/feed.js).
import { api } from './api.js';
import { formatDuration } from './deadline.js';
import { el, message } from './dom.js';
import { errorText, formatTime, plural, t } from './i18n.js';
import { renderMarkdown } from './markdown.js';

/** The address of the reading page that shows round `round` (views/reading.js). */
export const storyUrl = (adventureId, round) => `#/adventures/${adventureId}/story/${round}`;

/** A roll's modifier with its sign, a zero included (+0), and a real minus sign. */
export const modifier = (n) => (n < 0 ? `−${-n}` : `+${n}`);

// Changes to the players and the cast (#14): a line in the story each.
const CAST_CHANGES = new Set(['player_joined', 'player_left', 'character_joined', 'character_status', 'character_died']);
const LINES = new Set([...CAST_CHANGES, 'codex_changed', 'turn_deadline', 'turn_deadline_passed']);

/** Whether an event of this type is only a line in the story, and changes neither a round nor the adventure's state. */
export const isLine = (type) => LINES.has(type);

/**
 * A story, or a part of one, drawn into `list`: `draw(type, data)` draws an event of the feed at its end, or into its round. It draws the finished DM turns
 * alone and passes over the events that say how the next one is getting on.
 *
 * `turns` holds the rounds: roundId → { round, article, head, heading, actions, checks, body, label, effects, told, good }. `told` are the round's actions as
 * revealed, `good` is its DM turn, the newest finished attempt: { attempt, text, kind, autoRetry }, or null without one. `added(turn)` is called for each
 * new round, so that the page can add to it; `say(text)` for the lines nobody may miss.
 */
export function storyRounds(adventure, { added = () => {}, say = () => {} } = {}) {
  const isHost = adventure.role === 'host';
  const list = el('div', { class: 'story-list' });
  const turns = new Map();

  /** The round an event is about; a new one comes at the end. */
  function turnFor(data) {
    let turn = turns.get(data.roundId);
    if (!turn) {
      const actions = el('div', { class: 'turn-actions' });
      const body = el('div', { class: 'turn-body' });
      const label = el('p', { class: 'turn-kind muted' });
      const checks = el('ul', { class: 'turn-checks', 'aria-label': t('story.checks.title') });
      const effects = el('ul', { class: 'turn-effects', 'aria-label': t('story.mechanics.title') });
      const title = data.round === 0 ? t('story.opening') : t('story.round', { number: data.round });
      const heading = el('h3', { class: 'turn-title', tabindex: -1 }, title);
      const head = el('div', { class: 'turn-head' }, heading);
      const article = el('article', { class: 'turn', 'aria-label': title }, head, actions, checks, body, label, effects);
      list.append(article);
      turn = { round: data.round, article, head, heading, actions, checks, body, label, effects, good: null };
      turns.set(data.roundId, turn);
      added(turn);
    }
    return turn;
  }

  /** A finished attempt becomes its round's DM turn, unless a newer one is; whether it did. */
  function take(turn, data) {
    if (turn.good && turn.good.attempt >= data.attempt) return false;
    turn.good = { attempt: data.attempt, text: data.text, kind: data.kind ?? 'generated', autoRetry: data.autoRetry === true };
    return true;
  }

  /** Shows the round's DM turn, with how it came about. */
  function showTurn({ good, body, label }) {
    body.replaceChildren(renderMarkdown(good.text));
    const kind = good.kind === 'edited' || good.kind === 'regenerated' ? t(`story.kind.${good.kind}`) : '';
    label.textContent = [kind, good.autoRetry ? t('story.kind.retried') : ''].filter(Boolean).join(' ');
  }

  /**
   * The round's actions, as revealed when its DM turn started; characters without one are holding back. A long action shows in full;
   * its shorter version for the DM opens on demand.
   */
  function showActions(turn, round, actions) {
    turn.told = actions;
    turn.actions.replaceChildren(...actions.map((action) => el('section', { class: action.holdingBack ? 'action holding-back' : 'action' },
      el('h4', { class: 'action-name' }, action.characterName),
      action.holdingBack ? el('p', { class: 'muted' }, t('phase.holdingBack')) : renderMarkdown(action.text),
      action.condensed ? condensedDisclosure(round, action) : null)));
  }

  /** The round's check requests with the server's rolls (#13), revealed to everyone with the actions when the DM turn starts. */
  function showChecks(turn, checks) {
    turn.checks.replaceChildren(...checks.map((check) => el('li', { class: check.roll ? `turn-check ${check.roll.success ? 'success' : 'failure'}` : 'turn-check' },
      check.roll
        ? t(check.roll.success ? 'story.checks.success' : 'story.checks.failure', { name: check.characterName, attribute: check.attribute,
          difficulty: check.difficulty, die: check.roll.die, modifier: modifier(check.roll.modifier), total: check.roll.total })
        : t(check.unable ? `story.checks.${check.unable}` : 'story.checks.unrolled',
          { name: check.characterName, attribute: check.attribute, difficulty: check.difficulty }))));
  }

  /** What a final turn's mechanics changed on the character sheets (#13), once it is final. */
  function showEffects(turn, changes) {
    turn.effects.replaceChildren(...changes.map((change) => el('li', { class: 'turn-effect' }, effectText(change))));
  }

  function effectText(change) {
    const name = change.characterName;
    switch (change.kind) {
      case 'hp': {
        const text = t(change.amount < 0 ? 'story.mechanics.hpLost' : 'story.mechanics.hpGained',
          { name, amount: Math.abs(change.amount), hp: change.hp, max: change.maxHp });
        if (change.dead) return `${text} ${t('story.mechanics.dead', { name })}`;
        return change.down ? `${text} ${t('story.mechanics.down', { name })}` : text;
      }
      case 'condition+': return t('story.mechanics.conditionAdded', { name, text: change.text });
      case 'condition-': return t('story.mechanics.conditionRemoved', { name, text: change.text });
      case 'item+': return t('story.mechanics.itemGained', { name, text: change.text });
      case 'item-': return t('story.mechanics.itemLost', { name, text: change.text });
      default: return t('story.mechanics.check', { name, attribute: change.attribute, difficulty: change.difficulty });
    }
  }

  /** The action's shorter version for the DM, fetched when opened (it may still have been settling when the turn began). */
  function condensedDisclosure(round, action) {
    const body = el('div', { class: 'action-condensed-body' }, el('p', { class: 'muted' }, t('story.condensed.loading')));
    const details = el('details', { class: 'action-condensed' }, el('summary', {}, t('story.condensed.open')), body);
    let loaded = false;
    details.addEventListener('toggle', async () => {
      if (!details.open || loaded) return;
      try {
        const result = await api('GET', `/api/adventures/${adventure.id}/rounds/${round}/condensed`);
        const found = result.actions.find((a) => (action.characterId != null ? a.characterId === action.characterId : a.characterName === action.characterName));
        // A shorter version still being made may settle later: fetch again next time.
        loaded = found?.state !== 'pending';
        body.replaceChildren(...condensedView(found));
      } catch (error) {
        body.replaceChildren(message('error', errorText(error.code)));
      }
    });
    return details;
  }

  /**
   * The shorter version and what the DM read of the action when it wrote the round's DM turn (`read`, recorded with the attempt). Turns
   * written before that was recorded have none, and the text says what the DM read as a rule.
   */
  function condensedView(found) {
    const read = found?.read ? el('p', { class: 'muted' }, t(`story.condensed.read.${found.read}`)) : null;
    switch (found?.state) {
      case 'done':
      case 'author':
        if (!read) {
          return [el('p', { class: 'muted' }, t(found.state === 'author' ? 'story.condensed.author' : 'story.condensed.done')), renderMarkdown(found.text)];
        }
        return [el('p', { class: 'muted' }, t(found.state === 'author' ? 'story.condensed.byAuthor' : 'story.condensed.made')), read,
          renderMarkdown(found.text)];
      case 'pending':
        return [el('p', { class: 'muted' }, t('story.condensed.pending'))];
      default: {
        const reason = errorText(found?.error ?? 'server_error');
        return read
          ? [el('p', { class: 'muted' }, t('story.condensed.failedShort', { reason })), read]
          : [el('p', { class: 'muted' }, t('story.condensed.failed', { reason }))];
      }
    }
  }

  function stateLine(data) {
    const key = data.failure ? 'story.startFailed' : `story.state.${data.state}`;
    const reason = data.failure ? errorText(data.failure.error) : '';
    const text = t(key, { reason });
    const hint = data.failure ? t(isHost ? 'story.startFailedHost' : 'story.startFailedPlayer') : null;
    if (data.failure) say(`${text} ${hint}`);
    else if (data.state === 'finished') say(text);
    list.append(el('p', { class: data.failure ? 'story-event story-event-error' : 'story-event' },
      el('span', {}, text), hint ? el('span', { class: 'muted' }, ` ${hint}`) : null,
      el('time', { datetime: data.at }, ` · ${formatTime(data.at)}`)));
  }

  /**
   * A line in the story: the host set or cleared the turn deadline (#12), or it passed and started a round's DM turn; a player joined, left or
   * was kicked, a character joined, became an NPC or was written out, or died (#14).
   */
  function storyEvent(text, at) {
    list.append(el('p', { class: 'story-event' }, el('span', {}, text), el('time', { datetime: at }, ` · ${formatTime(at)}`)));
  }

  /** The story's line for the host's edit of the Codex (#22): it names only what is public, so a secret's edit is a line without content. */
  function codexText(data) {
    switch (data.entry) {
      case 'card': return t('story.codexCard', { name: data.name });
      case 'chapter': return plural('story.codexChapter', data.lastRound - data.firstRound + 1, { first: data.firstRound, last: data.lastRound });
      case 'synopsis': return t('story.codexSynopsis');
      default: return t('story.codexChanged');
    }
  }

  /** The story's line for a change to the players or the cast (#14). */
  function castText(type, data) {
    switch (type) {
      case 'player_joined': return t('story.playerJoined', { name: data.username });
      case 'player_left': {
        const who = t(data.deleted ? 'story.playerDeleted' : data.kicked ? 'story.playerKicked' : 'story.playerLeft', { name: data.username });
        if (!data.characterName) return who;
        return `${who} ${t(data.status === 'npc' ? 'story.characterNpc' : 'story.characterWrittenOut', { name: data.characterName })}`;
      }
      case 'character_joined': return data.replaces
        ? t('story.characterReplaces', { name: data.name, player: data.player, dead: data.replaces })
        : t('story.characterJoined', { name: data.name, player: data.player });
      case 'character_status': return t(data.status === 'npc' ? 'story.characterNpc' : 'story.characterWrittenOut', { name: data.name });
      default: return t('story.characterDied', { name: data.name });
    }
  }

  function draw(type, data) {
    if (CAST_CHANGES.has(type)) {
      const text = castText(type, data);
      storyEvent(text, data.at);
      if (type === 'character_died') say(text);
    } else if (type === 'codex_changed') {
      storyEvent(codexText(data), data.at);
    } else if (type === 'turn_deadline') {
      storyEvent(data.seconds == null ? t('story.deadlineCleared') : t('story.deadlineSet', { duration: formatDuration(data.seconds) }), data.at);
    } else if (type === 'turn_deadline_passed') {
      const text = t(isHost ? 'story.deadlineWaitingHost' : 'story.deadlineWaiting', { number: data.round });
      storyEvent(text, data.at);
      say(text);
    } else if (type === 'adventure_state') {
      stateLine(data);
    } else if (type === 'dm_turn_started') {
      if (data.deadline) storyEvent(t('story.deadlinePassed', { number: data.round }), data.at);
      const turn = turnFor(data);
      showActions(turn, data.round, data.actions);
      showChecks(turn, data.checks ?? []);
    } else if (type === 'dm_turn') {
      const turn = turnFor(data);
      if (take(turn, data)) showTurn(turn);
    } else if (type === 'mechanics_applied') {
      showEffects(turnFor(data), data.changes);
    }
  }

  return { list, turns, turnFor, take, showTurn, draw };
}
