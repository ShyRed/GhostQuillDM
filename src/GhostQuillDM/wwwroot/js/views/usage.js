// Token usage (docs/spec.md §7, #29): the totals the host sees for their adventure and admins see per adventure and per provider.
// Numbers come from the server as plain JSON numbers; the browser formats them in the UI language.
import { el } from '../dom.js';
import { formatNumber, t } from '../i18n.js';

/** The total tokens, marked "≈" when the server reported no usage for some of the calls and their tokens are estimated. */
export function usageTotal(usage) {
  const total = formatNumber(usage.totalTokens);
  return usage.estimatedCalls ? t('usage.totalEstimated', { total }) : total;
}

/** Prompt, completion and total tokens and the number of calls, with a note when some of them are estimates. */
export function usageFacts(usage) {
  const row = (label, value) => [el('dt', {}, label), el('dd', { class: 'num' }, formatNumber(value))];
  return el('div', { class: 'usage' },
    el('dl', { class: 'facts usage-facts' },
      row(t('usage.prompt'), usage.promptTokens),
      row(t('usage.completion'), usage.completionTokens),
      usage.reasoningTokens ? row(t('usage.reasoning'), usage.reasoningTokens) : null,
      row(t('usage.total'), usage.totalTokens),
      row(t('usage.calls'), usage.calls)),
    usage.estimatedCalls
      ? el('small', { class: 'hint' }, t('usage.estimatedNote', { count: formatNumber(usage.estimatedCalls), calls: formatNumber(usage.calls) }))
      : null);
}
