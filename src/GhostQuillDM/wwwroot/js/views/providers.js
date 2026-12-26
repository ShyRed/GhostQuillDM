import { api, ApiError } from '../api.js';
import { announce, confirmButton, el, field, focusLost, message } from '../dom.js';
import { draftKeys, draftNewer, draftOpen, dropDrafts, hasDraft, keepDraft, waitingDrafts } from '../drafts.js';
import { errorText, formatDate, formatNumber, plural, t } from '../i18n.js';
import { titled } from '../page-title.js';
import { afterFirstProvider } from './first-steps.js';
import { usageLoader, usageTotal } from './usage.js';

const DRAFTS = 'admin/providers/';
const draftKey = (provider) => `${DRAFTS}${provider?.id ?? 'new'}`;

/** A provider (null for a new one) as its form holds it: numbers as text, as its fields do. Of a typed key only that there was one. */
function formValues(provider) {
  const text = (value) => String(value ?? '');
  return {
    name: text(provider?.name), baseUrl: text(provider?.baseUrl), narrationModel: text(provider?.narrationModel), utilityModel: text(provider?.utilityModel),
    contextSize: text(provider?.contextSize ?? 8192), utilityContextSize: text(provider?.utilityContextSize), maxParallel: text(provider?.maxParallel ?? 1),
    embeddingBaseUrl: text(provider?.embeddingBaseUrl), embeddingModel: text(provider?.embeddingModel), embeddingDimension: text(provider?.embeddingDimension),
    embeddingPrefix: provider?.embeddingPrefix ?? 'none', clearApiKey: false, clearEmbeddingApiKey: false, apiKeyTyped: false, embeddingApiKeyTyped: false,
  };
}

export async function providersView(app) {
  const status = el('div');
  // The way on after the first provider.
  const onward = el('div', { class: 'onward' });
  const listHost = el('div', { class: 'table-wrap' });
  const formHost = el('div');
  const testHost = el('div', { class: 'stack' });
  let stream = null;
  let providers = [];
  // The open form: its provider's draft key and its draft.
  let open = null;

  function stopStream() {
    if (stream) { stream.close(); stream = null; }
  }

  /** After a test: its calls count toward the usage table once the call log has written them, a moment after the call ends. */
  function refreshUsageSoon() {
    setTimeout(() => usage.refresh(), 1000);
  }

  /** Closes the form; its unsaved changes stay, and the page says so. */
  function closeForm() {
    open?.draft.close();
    open = null;
    formHost.replaceChildren();
    showWaiting();
  }

  const providerOf = (key) => providers.find((p) => draftKey(p) === key) ?? null;

  /** The forms with unsaved changes that are not open. */
  const waiting = waitingDrafts(DRAFTS, {
    text: (key) => t('draft.waitingFor', { name: providerOf(key)?.name ?? t('providers.add') }),
    open: (key) => showForm(providerOf(key)),
    discarded: (key) => {
      showWaiting();
      focusOpener(key);
    },
  });
  const showWaiting = () => waiting.show(open?.key);

  /** Once a form or a note about it is gone, the keyboard goes on at the button that opens the form. */
  function focusOpener(key) {
    (listHost.querySelector?.(`[id="${key}"]`) ?? add).focus?.();
  }

  function showForm(provider, focus = true) {
    stopStream();
    testHost.replaceChildren();
    closeForm();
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
    let minimum = provider?.dmContextMinimum ?? 0;
    const warning = el('div', { 'aria-live': 'polite' });
    const warn = () => warning.replaceChildren(...[contextWarning(Number(context.value), minimum) ?? contextHint(Number(context.value))].filter(Boolean));
    context.addEventListener('input', warn);
    const findMinimum = async () => { minimum = await minimumFor(narration.value.trim()); warn(); };
    narration.addEventListener('change', findMinimum);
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
    // A typed key is never kept: a form that comes back only knows that there was one, and asks for it again.
    const keys = [[apiKey, 'apiKeyTyped'], [embeddingKey, 'embeddingApiKeyTyped']].map(([node, typed]) => {
      const again = el('small', { class: 'hint key-again', hidden: true }, t('providers.keyAgain'));
      node.addEventListener('input', () => { again.hidden = true; });
      return { node, typed, again };
    });

    const form = el('form', { class: 'card', novalidate: true },
      el('h2', {}, provider ? provider.name : t('providers.add')),
      el('div', { class: 'grid-2' },
        field(t('providers.name'), name),
        field(t('providers.baseUrl'), baseUrl, t('providers.baseUrlHint')),
        field(t('providers.narrationModel'), narration),
        field(t('providers.utilityModel'), utility, t('providers.utilityModelHint')),
        keyField(t('providers.apiKey'), keys[0], t('providers.apiKeyHint')),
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
          keyField(t('providers.embeddingApiKey'), keys[1], t('providers.embeddingApiKeyHint'))),
        provider?.hasEmbeddingApiKey
          ? el('label', { class: 'switch-row' }, clearEmbeddingKey, el('span', {}, t('providers.clearEmbeddingApiKey'))) : null,
        message('info', t('providers.embeddingsEvict')),
        message('info', t('providers.embeddingsGerman'))),
      formStatus);

    const inputs = { name, baseUrl, narrationModel: narration, utilityModel: utility, contextSize: context, utilityContextSize: utilityContext, maxParallel: parallel,
      embeddingBaseUrl: embeddingUrl, embeddingModel, embeddingDimension, embeddingPrefix };
    const url = `/api/admin/providers/${provider?.id}`;
    // The draft does not hold the keys, so a save takes them from their fields, and gives them back if the form was written anew without being saved.
    let typedKeys = [];
    const takeKeys = () => { typedKeys = keys.map((k) => k.node.value); };
    const giveKeysBack = () => keys.forEach((k, i) => {
      if (!typedKeys[i]) return;
      k.node.value = typedKeys[i];
      k.again.hidden = true;
    });
    const isOpen = () => open?.draft === draft;
    /**
     * The provider was saved: its form closes, unless another one is open by now or it holds text for another new one, and the page shows the
     * providers as they are.
     */
    const ended = async () => {
      const closes = isOpen() && (provider || !hasDraft(draftKey(provider)));
      const first = !provider && providers.length === 0;
      if (closes) closeForm();
      await load();
      showWaiting();
      if (first && providers.length > 0) {
        const { says, node } = await afterFirstProvider(app);
        onward.replaceChildren(node);
        if (onward.isConnected) announce(says);
      }
      // The admin may have gone on meanwhile.
      if (!focusLost()) return;
      const on = first ? onward.querySelector?.('a') : null;
      if (on) on.focus();
      else focusOpener(draftKey(provider));
    };
    /** Why nothing was saved; with another form open, the page says what was not. */
    const failed = (text) => {
      if (isOpen()) formStatus.replaceChildren(message('error', text));
      else status.replaceChildren(message('error', `${provider?.name ?? t('providers.add')}: ${text}`));
    };
    const draft = keepDraft(form, draftKey(provider), {
      saved: formValues(provider),
      read: () => ({
        ...Object.fromEntries(Object.entries(inputs).map(([field, node]) => [field, node.value])),
        clearApiKey: clearKey.checked, clearEmbeddingApiKey: clearEmbeddingKey.checked,
        ...Object.fromEntries(keys.map((k) => [k.typed, k.node.value !== '' || !k.again.hidden])),
      }),
      write: (values) => {
        for (const [field, node] of Object.entries(inputs)) node.value = values[field];
        clearKey.checked = values.clearApiKey;
        clearEmbeddingKey.checked = values.clearEmbeddingApiKey;
        for (const k of keys) {
          k.node.value = '';
          k.again.hidden = !values[k.typed];
        }
        warn();
      },
      latest: provider && (async () => {
        const now = (await api('GET', '/api/admin/providers')).find((p) => p.id === provider.id);
        if (!now) throw new ApiError(404, 'not_found');
        takeKeys();
        return formValues(now);
      }),
      savedAway: () => ended().catch((error) => failed(errorText(error.code))),
    });
    form.append(draft.note, el('div', { class: 'actions' },
      el('button', { type: 'submit', class: 'btn btn-primary' }, t('common.save')),
      el('button', { type: 'button', class: 'btn', onclick: () => {
        closeForm();
        focusOpener(draftKey(provider));
      } }, t('common.back'))));
    if (!minimum || narration.value !== provider?.narrationModel) findMinimum();

    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      takeKeys();
      const body = (values) => ({
        name: values.name, baseUrl: values.baseUrl, apiKey: typedKeys[0] || null, clearApiKey: values.clearApiKey,
        narrationModel: values.narrationModel, utilityModel: values.utilityModel || null,
        contextSize: Number(values.contextSize) || null, maxParallel: Number(values.maxParallel) || null,
        utilityContextSize: Number(values.utilityContextSize) || null,
        embeddingBaseUrl: values.embeddingBaseUrl.trim() || null, embeddingModel: values.embeddingModel.trim() || null,
        embeddingDimension: Number(values.embeddingDimension) || null, embeddingPrefix: values.embeddingPrefix,
        embeddingApiKey: typedKeys[1] || null, clearEmbeddingApiKey: values.clearEmbeddingApiKey,
      });
      formStatus.replaceChildren();
      let done = false;
      try {
        let saved = null;
        done = await draft.save(async (values) => {
          saved = provider ? await api('PUT', url, body(values)) : await api('POST', '/api/admin/providers', body(values));
          return provider ? formValues(saved) : undefined;
        });
        if (!done) {
          if (!isOpen() && draftNewer(draftKey(provider))) failed(t('draft.notSaved'));
          return;
        }
        await ended();
        // A key goes only to the server it was entered for (#90, #24): a save that moved the provider or its embeddings endpoint without a new key forgot it.
        const forgotten = [
          saved?.apiKeyForgotten ? t('providers.apiKeyForgotten', { name: saved.name }) : null,
          saved?.embeddingKeyForgotten ? t('providers.embeddingKeyForgotten', { name: saved.name }) : null,
        ].filter(Boolean);
        status.replaceChildren(...forgotten.map((text) => message('info', text)));
        forgotten.forEach(announce);
      } catch (error) {
        failed(errorText(error.code));
      } finally {
        if (!done) giveKeysBack();
      }
    });
    open = { key: draftKey(provider), draft };
    showWaiting();
    formHost.replaceChildren(form);
    if (focus) name.focus();
  }

  function showTest(provider) {
    stopStream();
    closeForm();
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
    providers = await api('GET', '/api/admin/providers');
    // A deleted provider takes its unsaved changes along.
    const keep = new Set([null, ...providers].map(draftKey));
    draftKeys(DRAFTS).filter((key) => !keep.has(key)).forEach(dropDrafts);
    if (open && !keep.has(open.key)) {
      open = null;
      formHost.replaceChildren();
    }
    if (providers.length === 0) {
      onward.replaceChildren();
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
          el('button', { type: 'button', class: 'btn btn-small', id: draftKey(p), onclick: () => showForm(p) }, t('common.edit')),
          confirmButton(t('common.delete'), t('common.confirmDelete'), async () => {
            try { await api('DELETE', `/api/admin/providers/${p.id}`); await load(); showWaiting(); }
            catch (error) { status.replaceChildren(message('error', errorText(error.code))); }
          })))))));
  }

  const add = el('button', { type: 'button', class: 'btn btn-primary', onclick: () => showForm(null) }, t('providers.add'));
  // The usage table has its own request and error line, so provider management works even when the statistics fail.
  const usage = usageLoader(() => api('GET', '/api/admin/usage'), providerUsage);
  await Promise.all([load(), usage.refresh()]);
  // A form that was open with unsaved changes when the page went away is open again.
  const left = draftKeys(DRAFTS).find(draftOpen);
  if (left) showForm(providerOf(left), false);
  else showWaiting();
  const view = el('div', { class: 'stack' },
    el('h1', {}, t('providers.title')),
    el('p', { class: 'muted' }, t('providers.intro')),
    el('div', { class: 'actions' }, add),
    status,
    onward,
    listHost,
    waiting.node,
    formHost,
    testHost,
    el('section', { class: 'stack' }, el('h2', {}, t('usage.providersTitle')), usage.node));
  view.cleanup = stopStream;
  return titled(view, t('providers.title'));
}

/** A key's field, with the line that asks for it again. */
function keyField(label, key, hint) {
  const node = field(label, key.node, hint);
  node.append(key.again);
  return node;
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
    plural('usage.providersIntro', report.retentionDays, { days: formatNumber(report.retentionDays), since: formatDate(report.since) }));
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
    ? plural('providers.calibrationReset', c.overflows, { model: c.model, language: t(`adventures.language.${c.language}`), overflows: formatNumber(c.overflows) })
    : plural('providers.calibrationLine', c.promptSamples, {
      model: c.model, language: t(`adventures.language.${c.language}`), ratio: formatNumber(Math.round(c.promptCharsPerToken * 100) / 100),
      calls: formatNumber(c.promptSamples),
    }))));
}
