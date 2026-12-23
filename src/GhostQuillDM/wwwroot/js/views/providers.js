import { api } from '../api.js';
import { announce, confirmButton, el, field, message } from '../dom.js';
import { errorText, formatDate, formatNumber, t } from '../i18n.js';
import { usageLoader, usageTotal } from './usage.js';

export async function providersView() {
  const status = el('div');
  const listHost = el('div', { class: 'table-wrap' });
  const formHost = el('div');
  const testHost = el('div', { class: 'stack' });
  let stream = null;

  function stopStream() {
    if (stream) { stream.close(); stream = null; }
  }

  /** After a test: its calls count toward the usage table once the call log has written them, a moment after the call ends. */
  function refreshUsageSoon() {
    setTimeout(() => usage.refresh(), 1000);
  }

  async function showForm(provider) {
    stopStream();
    testHost.replaceChildren();
    const input = (name, attrs = {}) => el('input', { name, ...attrs });
    const name = input('name', { required: true, value: provider?.name ?? '' });
    const baseUrl = input('baseUrl', { type: 'url', required: true, placeholder: 'http://127.0.0.1:11434/v1', value: provider?.baseUrl ?? '' });
    const apiKey = input('apiKey', { type: 'password', autocomplete: 'off', placeholder: provider?.hasApiKey ? t('providers.apiKeyKeep') : '' });
    const clearKey = input('clearApiKey', { type: 'checkbox' });
    const narration = input('narrationModel', { required: true, value: provider?.narrationModel ?? '' });
    const utility = input('utilityModel', { value: provider?.utilityModel ?? '' });
    const context = input('contextSize', { type: 'number', min: 1024, step: 1024, value: provider?.contextSize ?? 8192 });
    const utilityContext = input('utilityContextSize', { type: 'number', min: 1024, step: 1024, value: provider?.utilityContextSize ?? '',
      placeholder: t('providers.utilityContextSame') });
    // The minimum by the typed narration model's calibration (the seeds for a new provider or a model never measured).
    const minimumFor = async (model) => {
      const query = provider ? `?providerId=${provider.id}&model=${encodeURIComponent(model)}` : '';
      try { return (await api('GET', `/api/admin/providers/dm-context${query}`)).dmContextMinimum; } catch { return 0; }
    };
    let minimum = provider?.dmContextMinimum || await minimumFor(provider?.narrationModel ?? '');
    const warning = el('div', { 'aria-live': 'polite' });
    const warn = () => warning.replaceChildren(...[contextWarning(Number(context.value), minimum) ?? contextHint(Number(context.value))].filter(Boolean));
    context.addEventListener('input', warn);
    narration.addEventListener('change', async () => { minimum = await minimumFor(narration.value.trim()); warn(); });
    warn();
    const parallel = input('maxParallel', { type: 'number', min: 1, max: 64, value: provider?.maxParallel ?? 1 });
    // The optional embeddings endpoint (#24): retrieval adds a cosine score while it has a model; empty fields mean full-text search only.
    const embeddingUrl = input('embeddingBaseUrl', { type: 'url', placeholder: t('providers.embeddingBaseUrlSame'), value: provider?.embeddingBaseUrl ?? '' });
    const embeddingModel = input('embeddingModel', { value: provider?.embeddingModel ?? '', placeholder: 'text-embedding-nomic-embed-text-v1.5' });
    const embeddingDimension = input('embeddingDimension', { type: 'number', min: 1, max: 8192, value: provider?.embeddingDimension ?? '', placeholder: '768' });
    const embeddingPrefix = el('select', { name: 'embeddingPrefix' },
      ['none', 'nomic'].map((scheme) => el('option', { value: scheme, selected: scheme === (provider?.embeddingPrefix ?? 'none') },
        t(`providers.embeddingPrefix.${scheme}`))));
    const embeddingKey = input('embeddingApiKey', { type: 'password', autocomplete: 'off',
      placeholder: provider?.hasEmbeddingApiKey ? t('providers.apiKeyKeep') : t('providers.embeddingApiKeyNone') });
    const clearEmbeddingKey = input('clearEmbeddingApiKey', { type: 'checkbox' });
    const formStatus = el('div');

    const form = el('form', { class: 'card', novalidate: true },
      el('h2', {}, provider ? provider.name : t('providers.add')),
      el('div', { class: 'grid-2' },
        field(t('providers.name'), name),
        field(t('providers.baseUrl'), baseUrl, t('providers.baseUrlHint')),
        field(t('providers.narrationModel'), narration),
        field(t('providers.utilityModel'), utility, t('providers.utilityModelHint')),
        field(t('providers.apiKey'), apiKey, t('providers.apiKeyHint')),
        field(t('providers.contextSize'), context, t('providers.contextSizeHint')),
        field(t('providers.utilityContextSize'), utilityContext, t('providers.utilityContextSizeHint')),
        field(t('providers.maxParallel'), parallel)),
      warning,
      provider ? el('div', { class: 'stack' }, el('h3', {}, t('providers.calibrationTitle')), calibrationLines(provider)) : null,
      provider?.hasApiKey ? el('label', { class: 'switch-row' }, clearKey, el('span', {}, t('providers.clearApiKey'))) : null,
      el('fieldset', { class: 'fieldset' },
        el('legend', {}, t('providers.embeddingsTitle')),
        el('small', { class: 'hint' }, t('providers.embeddingsIntro')),
        el('div', { class: 'grid-2' },
          field(t('providers.embeddingModel'), embeddingModel, t('providers.embeddingModelHint')),
          field(t('providers.embeddingDimension'), embeddingDimension, t('providers.embeddingDimensionHint')),
          field(t('providers.embeddingBaseUrl'), embeddingUrl, t('providers.embeddingBaseUrlHint')),
          field(t('providers.embeddingPrefix'), embeddingPrefix, t('providers.embeddingPrefixHint')),
          field(t('providers.embeddingApiKey'), embeddingKey, t('providers.embeddingApiKeyHint'))),
        provider?.hasEmbeddingApiKey
          ? el('label', { class: 'switch-row' }, clearEmbeddingKey, el('span', {}, t('providers.clearEmbeddingApiKey'))) : null,
        message('info', t('providers.embeddingsEvict')),
        message('info', t('providers.embeddingsGerman'))),
      formStatus,
      el('div', { class: 'actions' },
        el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save')),
        el('button', { type: 'button', class: 'btn', onclick: () => formHost.replaceChildren() }, t('common.cancel'))));

    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      const body = {
        name: name.value, baseUrl: baseUrl.value, apiKey: apiKey.value || null, clearApiKey: clearKey.checked,
        narrationModel: narration.value, utilityModel: utility.value || null,
        contextSize: Number(context.value) || null, maxParallel: Number(parallel.value) || null,
        utilityContextSize: Number(utilityContext.value) || null,
        embeddingBaseUrl: embeddingUrl.value.trim() || null, embeddingModel: embeddingModel.value.trim() || null,
        embeddingDimension: Number(embeddingDimension.value) || null, embeddingPrefix: embeddingPrefix.value,
        embeddingApiKey: embeddingKey.value || null, clearEmbeddingApiKey: clearEmbeddingKey.checked,
      };
      try {
        const saved = provider ? await api('PUT', `/api/admin/providers/${provider.id}`, body) : await api('POST', '/api/admin/providers', body);
        formHost.replaceChildren();
        await load();
        // A key goes only to the server it was entered for (#90, #24): a save that moved the provider or its embeddings endpoint without a new key forgot it.
        const forgotten = [
          saved?.apiKeyForgotten ? t('providers.apiKeyForgotten', { name: saved.name }) : null,
          saved?.embeddingKeyForgotten ? t('providers.embeddingKeyForgotten', { name: saved.name }) : null,
        ].filter(Boolean);
        status.replaceChildren(...forgotten.map((text) => message('info', text)));
        forgotten.forEach(announce);
      } catch (error) {
        formStatus.replaceChildren(message('error', errorText(error.code)));
      }
    });
    formHost.replaceChildren(form);
    name.focus();
  }

  function showTest(provider) {
    stopStream();
    formHost.replaceChildren();
    const prompt = el('textarea', { rows: 3 }, t('providers.testDefault'));
    const output = el('div', { class: 'stream-output', 'aria-live': 'polite' });
    const info = el('div');
    const start = el('button', { type: 'button', class: 'btn btn-primary' }, t('providers.testStart'));
    const stop = el('button', { type: 'button', class: 'btn', disabled: true }, t('providers.testStop'));

    const finish = (node) => {
      stopStream();
      start.disabled = false;
      stop.disabled = true;
      if (node) info.append(node);
      refreshUsageSoon();
    };

    start.addEventListener('click', () => {
      output.textContent = '';
      info.replaceChildren();
      start.disabled = true;
      stop.disabled = false;
      stream = new EventSource(`/api/admin/providers/${provider.id}/test-stream?prompt=${encodeURIComponent(prompt.value)}`);
      stream.addEventListener('delta', (e) => { output.textContent += JSON.parse(e.data).text; });
      stream.addEventListener('model', (e) => {
        const { model, requestedModel } = JSON.parse(e.data);
        info.append(message('error', t('providers.testSubstituted', { answered: model, requested: requestedModel })));
      });
      stream.addEventListener('usage', (e) => {
        const { usage } = JSON.parse(e.data);
        info.append(el('p', { class: 'muted' }, t('providers.testUsage', { prompt: usage.promptTokens, completion: usage.completionTokens })));
      });
      stream.addEventListener('done', () => finish(message('success', t('providers.testDone'))));
      stream.addEventListener('error', (e) => {
        // Named "error" events come from the server; plain errors mean the connection itself failed.
        if (e.data) {
          const data = JSON.parse(e.data);
          finish(el('div', {}, message('error', errorText(data.error)), el('pre', { class: 'error-detail' }, data.message ?? '')));
        } else {
          finish(message('error', errorText('network')));
        }
      });
    });
    stop.addEventListener('click', () => finish());

    testHost.replaceChildren(el('section', { class: 'card' },
      el('h2', {}, t('providers.testTitle', { name: provider.name })),
      contextWarning(provider.contextSize, provider.dmContextMinimum),
      field(t('providers.testPrompt'), prompt),
      el('div', { class: 'actions' }, start, stop),
      output,
      info),
    jsonTest(provider),
    embeddingTest(provider));
  }

  /** The embeddings test (#24): the endpoint embeds a short text; the result says its dimension, the model that answered and the latency. */
  function embeddingTest(provider) {
    const result = el('div');
    const run = el('button', { type: 'button', class: 'btn', disabled: !provider.embeddingModel }, t('providers.embeddingTestStart'));
    run.addEventListener('click', async () => {
      run.disabled = true;
      result.replaceChildren(el('p', { class: 'muted' }, t('providers.embeddingTestRunning')));
      try {
        result.replaceChildren(embeddingTestResult(await api('POST', `/api/admin/providers/${provider.id}/test-embeddings`)));
      } catch (error) {
        result.replaceChildren(message('error', errorText(error.code)));
      }
      run.disabled = false;
      refreshUsageSoon();
    });
    return el('section', { class: 'card' },
      el('h2', {}, t('providers.embeddingTestTitle')),
      el('p', { class: 'muted' }, provider.embeddingModel
        ? t('providers.embeddingTestIntro', { model: provider.embeddingModel, dimension: formatNumber(provider.embeddingDimension) })
        : t('providers.embeddingTestNone')),
      el('div', { class: 'actions' }, run),
      result);
  }

  /** The structured-output test: the utility model answers a small JSON schema through the fallback chain. */
  function jsonTest(provider) {
    const result = el('div');
    const run = el('button', { type: 'button', class: 'btn' }, t('providers.jsonTestStart'));
    run.addEventListener('click', async () => {
      run.disabled = true;
      result.replaceChildren(el('p', { class: 'muted' }, t('providers.jsonTestRunning')));
      try {
        const answer = await api('POST', `/api/admin/providers/${provider.id}/test-json`);
        const nodes = [];
        if (answer.modelSubstituted) {
          nodes.push(message('error', t('providers.testSubstituted', { answered: answer.answeringModel, requested: answer.requestedModel })));
        }
        if (answer.error) {
          nodes.push(message('error', errorText(answer.error)), el('pre', { class: 'error-detail' }, answer.message ?? ''));
        } else {
          nodes.push(message('success', t(`providers.jsonMode.${answer.mode}`)));
          if (answer.retried) nodes.push(el('p', { class: 'muted' }, t('providers.jsonTestRetried')));
          nodes.push(el('pre', { class: 'stream-output call-text' }, JSON.stringify(answer.reply, null, 2)));
        }
        result.replaceChildren(...nodes);
      } catch (error) {
        result.replaceChildren(message('error', errorText(error.code)));
      }
      run.disabled = false;
      refreshUsageSoon();
    });
    return el('section', { class: 'card' },
      el('h2', {}, t('providers.jsonTestTitle')),
      el('p', { class: 'muted' }, t('providers.jsonTestIntro', { model: provider.utilityModel || provider.narrationModel })),
      el('div', { class: 'actions' }, run),
      result);
  }

  async function load() {
    const providers = await api('GET', '/api/admin/providers');
    if (providers.length === 0) {
      listHost.replaceChildren(el('p', { class: 'muted' }, t('providers.none')));
      return;
    }
    listHost.replaceChildren(el('table', { class: 'table' },
      el('thead', {}, el('tr', {},
        el('th', {}, t('providers.name')), el('th', {}, t('providers.baseUrl')),
        el('th', {}, t('providers.narrationModel')), el('th', { class: 'num' }, t('providers.context')), el('th', {}, t('providers.apiKey')),
        el('th', {}, t('users.actions')))),
      el('tbody', {}, providers.map((p) => el('tr', {},
        el('td', {}, p.name),
        el('td', { class: 'mono' }, p.baseUrl),
        el('td', { class: 'mono' }, p.narrationModel,
          p.embeddingModel ? [' ', el('small', { class: 'badge' }, t('providers.embeddingsBadge'))] : null,
          embeddingFailure(p)),
        el('td', { class: 'num' }, formatNumber(p.contextSize),
          p.dmContextMinimum > p.contextSize ? [' ', el('small', { class: 'badge badge-danger' }, t('providers.contextTooSmallShort'))] : null),
        el('td', {}, p.hasApiKey ? t('providers.hasKey') : '—'),
        el('td', { class: 'row-actions' },
          el('button', { type: 'button', class: 'btn btn-small btn-primary', onclick: () => showTest(p) }, t('providers.test')),
          el('button', { type: 'button', class: 'btn btn-small', onclick: () => showForm(p) }, t('common.edit')),
          confirmButton(t('common.delete'), t('common.confirmDelete'), async () => {
            try { await api('DELETE', `/api/admin/providers/${p.id}`); await load(); }
            catch (error) { status.replaceChildren(message('error', errorText(error.code))); }
          })))))));
  }

  // The usage table has its own request and error line, so provider management works even when the statistics fail.
  const usage = usageLoader(() => api('GET', '/api/admin/usage'), providerUsage);
  await Promise.all([load(), usage.refresh()]);
  const view = el('div', { class: 'stack' },
    el('h1', {}, t('providers.title')),
    el('p', { class: 'muted' }, t('providers.intro')),
    el('div', { class: 'actions' }, el('button', { type: 'button', class: 'btn btn-primary', onclick: () => showForm(null) }, t('providers.add'))),
    status,
    listHost,
    formHost,
    testHost,
    el('section', { class: 'stack' }, el('h2', {}, t('usage.providersTitle')), usage.node));
  view.cleanup = stopStream;
  return view;
}

/**
 * What the embeddings test found (#24): the dimension, answering model and latency, or why its vectors would not be used (another dimension
 * than configured, another model) or the call failed.
 */
export function embeddingTestResult(answer) {
  const nodes = [];
  if (answer.error === 'embedding_dimension_mismatch') {
    nodes.push(message('error', t('providers.embeddingTestDimension', {
      dimension: formatNumber(answer.dimension), configured: formatNumber(answer.configuredDimension) })));
  } else if (answer.modelSubstituted) {
    nodes.push(message('error', t('providers.testSubstituted', { answered: answer.answeringModel, requested: answer.requestedModel })));
  } else if (answer.error) {
    nodes.push(message('error', errorText(answer.error)));
    if (answer.message) nodes.push(el('pre', { class: 'error-detail' }, answer.message));
  } else {
    nodes.push(message('success', t('providers.embeddingTestDone', {
      dimension: formatNumber(answer.dimension), model: answer.answeringModel ?? answer.requestedModel, ms: formatNumber(answer.latencyMs) })));
  }
  return el('div', { class: 'stack' }, nodes);
}

/** The newest failure of a provider's background embedding (#24), since its last success or save, as a warning under its models; or nothing. */
export function embeddingFailure(provider) {
  if (!provider.embeddingError) return null;
  return el('small', { class: 'badge badge-danger', title: errorText(provider.embeddingError) },
    t('providers.embeddingsFailing', { error: errorText(provider.embeddingError), at: formatDate(provider.embeddingErrorAt) }));
}

/** A provider's name in the usage table, marked when it is no longer the name of a provider with that id. */
function providerName(row) {
  if (row.nameStatus === 'current') return row.providerName;
  const note = row.nameStatus === 'deleted' ? t('usage.deletedProvider') : t('usage.earlierName');
  return [row.providerName, ' ', el('small', { class: 'muted' }, note)];
}

/**
 * The token totals per provider over the call log's retention (#29): worked out from the call log, so pruned calls and the calls of
 * deleted adventures no longer count. Rows go by provider id, so a renamed provider's rows sit together, its current name first.
 */
function providerUsage(report) {
  const num = (value) => el('td', { class: 'num' }, formatNumber(value));
  const intro = el('p', { class: 'muted' },
    t('usage.providersIntro', { days: formatNumber(report.retentionDays), since: formatDate(report.since) }));
  const table = report.providers.length === 0
    ? el('p', { class: 'muted' }, t('usage.providersNone'))
    : el('div', { class: 'table-wrap' }, el('table', { class: 'table' },
      el('thead', {}, el('tr', {},
        el('th', {}, t('usage.provider')), el('th', { class: 'num' }, t('usage.calls')), el('th', { class: 'num' }, t('usage.prompt')),
        el('th', { class: 'num' }, t('usage.completion')), el('th', { class: 'num' }, t('usage.total')))),
      el('tbody', {}, report.providers.map((p) => el('tr', {},
        el('td', {}, providerName(p)),
        num(p.usage.calls),
        num(p.usage.promptTokens),
        num(p.usage.completionTokens),
        el('td', { class: 'num' }, usageTotal(p.usage)))))));
  return el('div', { class: 'stack' }, intro, table);
}

/**
 * The early warning (#19): a context below the smallest one with room for a usable DM prompt (with the server's reply reserve) makes every DM
 * turn fail with context_too_small. The minimum comes from the provider (by its calibration), or the seeds for a new one.
 */
export function contextWarning(contextSize, minimum) {
  if (!(contextSize > 0) || !(minimum > 0) || contextSize >= minimum) return null;
  return message('error', t('providers.contextTooSmall', { size: formatNumber(contextSize), minimum: formatNumber(minimum) }));
}

/**
 * Below 16k a usable context still leaves German tables of three or four players a few hundred characters or less of each action (ADR-0025):
 * the form recommends 16k, as the spec does.
 */
export function contextHint(contextSize) {
  if (!(contextSize > 0) || contextSize >= 16384) return null;
  return message('info', t('providers.contextHint', { size: formatNumber(contextSize) }));
}

/** What the server measured of the provider's models (ADR-0025): characters per token per model and adventure language. */
export function calibrationLines(provider) {
  const list = provider.calibrations ?? [];
  if (list.length === 0) return el('p', { class: 'muted' }, t('providers.calibrationNone'));
  return el('ul', { class: 'plain-list' }, list.map((c) => el('li', { class: 'muted' }, c.promptCharsPerToken == null
    ? t('providers.calibrationReset', { model: c.model, language: t(`adventures.language.${c.language}`), overflows: formatNumber(c.overflows) })
    : t('providers.calibrationLine', {
      model: c.model, language: t(`adventures.language.${c.language}`), ratio: formatNumber(Math.round(c.promptCharsPerToken * 100) / 100),
      calls: formatNumber(c.promptSamples),
    }))));
}
