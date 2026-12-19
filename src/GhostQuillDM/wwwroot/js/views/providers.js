import { api } from '../api.js';
import { confirmButton, el, field, message } from '../dom.js';
import { errorText, t } from '../i18n.js';

export async function providersView() {
  const status = el('div');
  const listHost = el('div', { class: 'table-wrap' });
  const formHost = el('div');
  const testHost = el('div');
  let stream = null;

  function stopStream() {
    if (stream) { stream.close(); stream = null; }
  }

  function showForm(provider) {
    stopStream();
    testHost.replaceChildren();
    const input = (name, attrs = {}) => el('input', { name, ...attrs });
    const name = input('name', { required: true, value: provider?.name ?? '' });
    const baseUrl = input('baseUrl', { type: 'url', required: true, placeholder: 'http://localhost:11434/v1', value: provider?.baseUrl ?? '' });
    const apiKey = input('apiKey', { type: 'password', autocomplete: 'off', placeholder: provider?.hasApiKey ? t('providers.apiKeyKeep') : '' });
    const clearKey = input('clearApiKey', { type: 'checkbox' });
    const narration = input('narrationModel', { required: true, value: provider?.narrationModel ?? '' });
    const utility = input('utilityModel', { value: provider?.utilityModel ?? '' });
    const context = input('contextSize', { type: 'number', min: 1024, step: 1024, value: provider?.contextSize ?? 8192 });
    const parallel = input('maxParallel', { type: 'number', min: 1, max: 64, value: provider?.maxParallel ?? 1 });
    const formStatus = el('div');

    const form = el('form', { class: 'card', novalidate: true },
      el('h2', {}, provider ? provider.name : t('providers.add')),
      el('div', { class: 'grid-2' },
        field(t('providers.name'), name),
        field(t('providers.baseUrl'), baseUrl, t('providers.baseUrlHint')),
        field(t('providers.narrationModel'), narration),
        field(t('providers.utilityModel'), utility, t('providers.utilityModelHint')),
        field(t('providers.apiKey'), apiKey),
        field(t('providers.contextSize'), context),
        field(t('providers.maxParallel'), parallel)),
      provider?.hasApiKey ? el('label', { class: 'switch-row' }, clearKey, el('span', {}, t('providers.clearApiKey'))) : null,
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
      };
      try {
        if (provider) await api('PUT', `/api/admin/providers/${provider.id}`, body);
        else await api('POST', '/api/admin/providers', body);
        formHost.replaceChildren();
        await load();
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
    };

    start.addEventListener('click', () => {
      output.textContent = '';
      info.replaceChildren();
      start.disabled = true;
      stop.disabled = false;
      stream = new EventSource(`/api/admin/providers/${provider.id}/test-stream?prompt=${encodeURIComponent(prompt.value)}`);
      stream.addEventListener('delta', (e) => { output.textContent += JSON.parse(e.data).text; });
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
      field(t('providers.testPrompt'), prompt),
      el('div', { class: 'actions' }, start, stop),
      output,
      info));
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
        el('th', {}, t('providers.narrationModel')), el('th', {}, t('providers.apiKey')), el('th', {}, t('users.actions')))),
      el('tbody', {}, providers.map((p) => el('tr', {},
        el('td', {}, p.name),
        el('td', { class: 'mono' }, p.baseUrl),
        el('td', { class: 'mono' }, p.narrationModel),
        el('td', {}, p.hasApiKey ? t('providers.hasKey') : '—'),
        el('td', { class: 'row-actions' },
          el('button', { type: 'button', class: 'btn btn-small btn-primary', onclick: () => showTest(p) }, t('providers.test')),
          el('button', { type: 'button', class: 'btn btn-small', onclick: () => showForm(p) }, t('common.edit')),
          confirmButton(t('common.delete'), t('common.confirmDelete'), async () => {
            try { await api('DELETE', `/api/admin/providers/${p.id}`); await load(); }
            catch (error) { status.replaceChildren(message('error', errorText(error.code))); }
          })))))));
  }

  await load();
  const view = el('div', { class: 'stack' },
    el('h1', {}, t('providers.title')),
    el('p', { class: 'muted' }, t('providers.intro')),
    el('div', { class: 'actions' }, el('button', { type: 'button', class: 'btn btn-primary', onclick: () => showForm(null) }, t('providers.add'))),
    status,
    listHost,
    formHost,
    testHost);
  view.cleanup = stopStream;
  return view;
}
