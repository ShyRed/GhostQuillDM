// The admins' call log inspector (docs/spec.md §7, ADR-0020): every LLM call of an adventure, newest first, and each call with its
// prompt and reply. Prompts and replies are shown as plain text only: they are model and player text, never Markdown or HTML here.
import { api } from '../api.js';
import { el, field, message } from '../dom.js';
import { errorText, formatDate, language, t } from '../i18n.js';

/** A translated label for a value the server sends (purpose, outcome), or the value itself if the UI has no text for it. */
function label(prefix, value) {
  const key = `${prefix}.${value}`;
  const text = t(key);
  return text === key ? value : text;
}

function number(value) {
  return new Intl.NumberFormat(language()).format(value);
}

function outcomeBadge(outcome) {
  if (outcome === 'ok') return el('span', { class: 'badge badge-active' }, t('calls.outcome.ok'));
  if (outcome === 'cancelled' || outcome === 'json_mode_unsupported') {
    return el('span', { class: 'badge badge-pending' }, label('calls.outcome', outcome));
  }
  return el('span', { class: 'badge badge-locked', title: errorText(outcome) }, outcome);
}

/** "1,234 in · 56 out (30 thinking)", marked as an estimate when the server sent no usage. */
function tokens(call) {
  if (call.promptTokens == null && call.completionTokens == null) return t('calls.noTokens');
  const text = t('calls.tokens', { prompt: number(call.promptTokens ?? 0), completion: number(call.completionTokens ?? 0) })
    + (call.reasoningTokens ? ` ${t('calls.reasoningTokens', { reasoning: number(call.reasoningTokens) })}` : '');
  return call.usageEstimated ? t('calls.estimated', { tokens: text }) : text;
}

function timing(call) {
  const latency = t('calls.latency', { ms: number(call.latencyMs) });
  return call.firstTokenMs == null ? latency : `${latency} · ${t('calls.firstToken', { ms: number(call.firstTokenMs) })}`;
}

function model(call) {
  return call.modelSubstituted
    ? el('span', { class: 'call-substituted' }, t('calls.substituted', { answered: call.answeringModel, requested: call.requestedModel }))
    : el('span', { class: 'mono' }, call.answeringModel ?? call.requestedModel);
}

/** Round, attempt, the retry and the JSON mode, where the call has them. */
function context(call) {
  const parts = [];
  if (call.round != null) parts.push(t('calls.round', { round: call.round }));
  if (call.attempt != null) parts.push(t('calls.attempt', { attempt: call.attempt }));
  if (call.retry) parts.push(t('calls.retry'));
  if (call.jsonMode) parts.push(t('calls.jsonMode', { mode: call.jsonMode }));
  return parts.join(' · ');
}

/** The note every view of the call log shows: what is stored and for how long. */
export function storedNotice(days) {
  return message('info', t('calls.notice', { days }));
}

/** #/admin/adventures/{id}/calls, or #/admin/calls for the calls without an adventure (provider tests). */
export async function callLogView(app, adventureId) {
  const url = adventureId == null ? '/api/admin/calls' : `/api/admin/adventures/${adventureId}/calls`;
  const first = await api('GET', url);
  const list = el('ul', { class: 'call-list' });
  const more = el('div', { class: 'actions' });
  const status = el('div');

  function append(page) {
    list.append(...page.calls.map((call) => el('li', {},
      el('a', { class: 'card call-item', href: `#/admin/calls/${call.id}` },
        el('div', { class: 'call-head' },
          el('strong', {}, label('calls.purpose', call.purpose)),
          outcomeBadge(call.outcome),
          el('time', { class: 'muted', datetime: call.at }, formatDate(call.at))),
        el('div', { class: 'call-meta' }, model(call), el('span', {}, tokens(call)), el('span', {}, timing(call))),
        context(call) ? el('div', { class: 'call-meta muted' }, context(call)) : null))));
    more.replaceChildren(page.next == null ? '' : el('button', {
      type: 'button',
      class: 'btn',
      onclick: async (event) => {
        event.target.disabled = true;
        try {
          append(await api('GET', `${url}?before=${page.next}`));
        } catch (error) {
          event.target.disabled = false;
          status.replaceChildren(message('error', errorText(error.code)));
        }
      },
    }, t('calls.more')));
  }

  append(first);
  const usage = first.usage;
  return el('div', { class: 'stack' },
    el('p', {}, el('a', { href: adventureId == null ? '#/admin/system' : '#/admin/adventures' }, t('calls.back'))),
    el('h1', {}, adventureId == null ? t('calls.otherTitle') : t('calls.title', { title: first.adventureTitle })),
    storedNotice(first.retentionDays),
    usage ? el('dl', { class: 'facts call-facts card' },
      el('dt', {}, t('calls.totalCalls')), el('dd', {}, number(usage.calls)),
      el('dt', {}, t('calls.totalPrompt')), el('dd', {}, number(usage.promptTokens)),
      el('dt', {}, t('calls.totalCompletion')), el('dd', {}, number(usage.completionTokens)),
      el('dt', {}, t('calls.totalReasoning')), el('dd', {}, number(usage.reasoningTokens)),
      usage.estimatedCalls ? el('dt', {}, t('calls.totalEstimated')) : null,
      usage.estimatedCalls ? el('dd', {}, number(usage.estimatedCalls)) : null) : null,
    first.calls.length === 0 ? el('p', { class: 'muted' }, t('calls.none')) : list,
    more,
    status);
}

/** A block of model or player text, shown verbatim as text. */
function textBlock(text) {
  return el('pre', { class: 'call-text' }, text);
}

/** #/admin/calls/{id}: one call with its prompt and reply. */
export async function callDetailView(app, id) {
  const detail = await api('GET', `/api/admin/calls/${id}`);
  const call = detail.call;
  const back = detail.adventureId == null ? '#/admin/calls' : `#/admin/adventures/${detail.adventureId}/calls`;
  const facts = [
    [t('calls.purposeLabel'), label('calls.purpose', call.purpose)],
    [t('calls.outcomeLabel'), outcomeBadge(call.outcome)],
    [t('calls.time'), formatDate(call.at)],
    [t('calls.provider'), call.providerName],
    [t('calls.requestedModel'), el('span', { class: 'mono' }, call.requestedModel)],
    [t('calls.answeringModel'), call.answeringModel ? model(call) : '—'],
    [t('calls.tokensLabel'), tokens(call)],
    [t('calls.timing'), `${timing(call)} · ${t('calls.queued', { ms: number(detail.queuedMs) })}`],
    context(call) ? [t('calls.context'), context(call)] : null,
    detail.maxTokens != null ? [t('calls.maxTokens'), number(detail.maxTokens)] : null,
    detail.finishReason ? [t('calls.finishReason'), el('span', { class: 'mono' }, detail.finishReason)] : null,
    detail.httpStatus != null ? [t('calls.httpStatus'), String(detail.httpStatus)] : null,
  ].filter(Boolean);
  return el('div', { class: 'stack' },
    el('p', {}, el('a', { href: back }, t('calls.backToList'))),
    el('h1', {}, t('calls.detailTitle', { id: call.id })),
    el('dl', { class: 'facts call-facts card' }, facts.flatMap(([name, value]) => [el('dt', {}, name), el('dd', {}, value)])),
    detail.error ? el('section', { class: 'stack' }, el('h2', {}, t('calls.error')), textBlock(detail.error)) : null,
    el('section', { class: 'stack' },
      el('h2', {}, t('calls.prompt')),
      detail.messages.map((m) => el('div', { class: 'card call-message' },
        el('p', { class: 'turn-title' }, label('calls.role', m.role)),
        textBlock(m.content)))),
    detail.reasoning ? el('details', { class: 'card call-message' },
      el('summary', {}, t('calls.reasoning')),
      textBlock(detail.reasoning)) : null,
    el('section', { class: 'stack' },
      el('h2', {}, t('calls.response')),
      detail.response ? el('div', { class: 'card call-message' }, textBlock(detail.response)) : el('p', { class: 'muted' }, t('calls.noResponse'))));
}

/** The call log section of the System page: what is stored, the retention setting, and the provider tests' calls. */
export async function callLogSection() {
  const settings = await api('GET', '/api/admin/settings');
  const status = el('div');
  const notice = el('div', {}, storedNotice(settings.callLogRetentionDays));
  const days = el('input', { type: 'number', min: 1, max: 365, value: settings.callLogRetentionDays, class: 'input-short' });
  const form = el('form', { novalidate: true },
    el('div', { class: 'inline-form' },
      field(t('calls.retention'), days),
      el('button', { type: 'submit', class: 'btn' }, t('common.save'))),
    el('small', { class: 'hint' }, t('calls.retentionHint')));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    status.replaceChildren();
    const value = Number(days.value);
    // A fraction or an empty field would not even reach the server's range check; say what is allowed instead.
    if (days.value === '' || !Number.isInteger(value) || value < 1 || value > 365) {
      status.replaceChildren(message('error', errorText('invalid_call_log_retention')));
      return;
    }
    try {
      const saved = await api('PUT', '/api/admin/settings', { callLogRetentionDays: value });
      notice.replaceChildren(storedNotice(saved.callLogRetentionDays));
      status.replaceChildren(message('success', t('users.settingsSaved')));
    } catch (error) {
      status.replaceChildren(message('error', errorText(error.code)));
    }
  });
  return el('section', { class: 'stack' },
    el('h2', {}, t('calls.sectionTitle')),
    el('div', { class: 'card' },
      el('p', {}, t('calls.sectionIntro')),
      notice,
      form,
      status,
      el('p', {}, el('a', { href: '#/admin/calls' }, t('calls.otherLink')))));
}
