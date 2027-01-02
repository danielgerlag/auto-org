/** The connections page: the AI model, outside tools and stored secrets. Values are sent once and never shown again. */
export async function connections({ el, show, action, api, approve, when, needsSetup }) {
  const path = '/desktop/connections';

  async function send(method, url, body) {
    const request = { method, headers: body ? { 'Content-Type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined };
    const response = await fetch(url, request);
    const data = await response.json().catch(() => ({}));
    if (data.signIn) { location.assign(`${data.signIn}?next=${encodeURIComponent(location.pathname)}`); return new Promise(() => {}); }
    if (response.ok) return data;
    if (data.code !== 'owner_required') throw Object.assign(new Error(data.error ?? `Request failed (${response.status}).`), { status: response.status });
    // This one reaches a live organization: sign exactly this request.
    if (!(await api('items')).owner.enrolled) {
      needsSetup();
      throw new Error(data.error);
    }
    return (await approve({ action: { method, path: url, body } })).result ?? {};
  }

  /** Runs the change, then shows the page as it is now. A sign-in continues on the other service's page. */
  const change = (label, method, url, body, done, className) => action(label, async () => {
    const result = await send(method, url, typeof body === 'function' ? body() : body);
    if (result.url) return location.assign(result.url);
    await render(result.warning ? `${done} ${result.warning}` : done);
  }, className);

  const field = (label, props = {}) => {
    const input = el('input', { autocomplete: 'off', spellcheck: false, ...props });
    return { input, node: el('label', {}, label, input) };
  };
  const secret = (label, props) => field(label, { type: 'password', autocomplete: 'new-password', required: true, ...props });
  const read = (...fields) => {
    for (const { input } of fields) if (!input.reportValidity()) throw new Error('Fill in every required field.');
    const values = fields.map(({ input }) => input.value.trim());
    for (const { input } of fields) if (input.type === 'password') input.value = '';
    return values;
  };
  const optional = text => text || undefined;
  const usedBy = names => names.length ? ` · used by ${names.join(', ')}` : '';
  const section = (title, open, ...content) => {
    const node = el('details', { class: 'card' }, el('summary', {}, title), ...content.flat().filter(Boolean));
    node.open = Boolean(open);
    return node;
  };

  const outcomes = {
    'model-connected': 'Your AI model is connected.',
    'model-declined': 'You declined, so nothing was connected or stored.',
    'model-expired': 'That sign-in had expired, was already used, or wasn’t started here. Nothing was stored. Start again below.',
    'model-failed': 'The service didn’t accept that sign-in. Nothing was stored. Start again below.',
    'tool-connected': 'The tool is connected.',
    'tool-declined': 'You declined, so nothing was connected or stored.',
    'tool-expired': 'That sign-in had expired, was already used, or wasn’t started here. Nothing was stored. Start again below.',
    'tool-failed': 'The sign-in didn’t work. Nothing was stored.',
  };

  function modelForms(model, wanted, forms, offersOpenRouter) {
    const agent = field('Model for agents', { placeholder: 'Recommended model' }), judge = field('Model for judges', { placeholder: 'Recommended model' });
    const key = secret('Key'), endpoint = field('Service address', { type: 'url', placeholder: 'https://… (empty for OpenRouter)' });
    const ownAgent = field('Model for agents'), ownJudge = field('Model for judges');
    const input = field('US dollars per million tokens read (optional)', { type: 'number', min: 0, step: 'any' });
    const output = field('US dollars per million tokens written (optional)', { type: 'number', min: 0, step: 'any' });
    const price = text => text === '' ? undefined : Number(text);
    return [
      offersOpenRouter && section('OpenRouter: sign in, no key needed', wanted === 'openrouter' || (!model && !wanted),
        el('p', { class: 'muted' }, 'One account for models from many companies. You pay OpenRouter for what is used.'), agent.node, judge.node,
        el('div', { class: 'actions' }, change('Sign in with OpenRouter', 'POST', '/desktop/model', () => {
          const [agentModel, judgeModel] = read(agent, judge);
          return { provider: 'openrouter', agentModel: optional(agentModel), judgeModel: optional(judgeModel) };
        }, '', 'primary'))),
      ...forms.map(({ provider, form, settings = [] }) => {
        const token = secret(form.keyLabel), agentModel = field('Model for agents', { placeholder: form.agentModel });
        const judgeModel = form.judgeModel && field('Model for judges', { placeholder: form.judgeModel });
        const selectors = settings.map(({ name, label, choices }) => {
          const input = el('select', { required: true }, choices.map(value => el('option', { value }, value)));
          return { name, input, node: el('label', {}, label, input) };
        });
        return section(form.label, wanted === provider,
          form.description && el('p', { class: 'muted' }, form.description), token.node, selectors.map(s => s.node), agentModel.node, judgeModel?.node,
          el('div', { class: 'actions' }, change(form.button || `Connect ${form.label}`, 'POST', '/desktop/model', () => {
            const [key, agent, judge] = read(token, agentModel, ...(judgeModel ? [judgeModel] : []));
            return { provider, key, agentModel: optional(agent), judgeModel: optional(judge),
              settings: selectors.length ? Object.fromEntries(selectors.map(s => [s.name, s.input.value])) : undefined };
          }, `${form.label} is connected.`, 'primary')));
      }),
      offersOpenRouter && section('Your own key', wanted === 'api_key',
        el('p', { class: 'muted' }, 'For OpenRouter or any service with an OpenAI-compatible API.'), key.node, endpoint.node, ownAgent.node, ownJudge.node, input.node, output.node,
        el('div', { class: 'actions' }, change('Connect', 'POST', '/desktop/model', () => {
          const [value, address, agentModel, judgeModel, inputPrice, outputPrice] = read(key, endpoint, ownAgent, ownJudge, input, output);
          return { provider: 'api_key', key: value, endpoint: optional(address), agentModel: optional(agentModel), judgeModel: optional(judgeModel),
            inputUsdPer1M: price(inputPrice), outputUsdPer1M: price(outputPrice) };
        }, 'The service is connected.', 'primary'))),
    ].filter(Boolean);
  }

  function spending({ orgId, orgName, live, status, note }) {
    const limit = field('Daily limit in US dollars', { type: 'number', min: 0, max: 10000, step: '0.01', required: true, value: status.dailyUsd });
    return el('div', { class: 'card' }, el('strong', {}, orgName), el('p', { class: 'muted' },
      `${live ? 'Live' : 'Draft'} · $${status.todayUsd.toFixed(2)} of $${status.dailyUsd.toFixed(2)} used today`),
    status.reached ? el('p', { class: 'error' }, `The limit is reached. AI calls start again ${when(status.resetsAt)}, or when you raise it.`) : null,
    note ? el('p', { class: 'muted' }, note) : null, limit.node,
    el('div', { class: 'actions' }, change('Set limit', 'PUT', `/desktop/orgs/${encodeURIComponent(orgId)}/spend`, () => ({ dailyUsd: Number(read(limit)[0]) }), 'The limit was changed.')));
  }

  function tool(item, wanted) {
    const id = field('Client ID'), password = field('Client secret', { type: 'password', autocomplete: 'new-password' });
    const url = `/desktop/tools/${encodeURIComponent(item.name)}`;
    const signIn = (label, className) => change(label, 'POST', `${url}/sign-in`, () => {
      const [clientId, clientSecret] = read(id, password);
      return { clientId: optional(clientId), clientSecret: optional(clientSecret) };
    }, '', className);
    const state = { connected: 'Connected', sign_in_required: 'Waiting for you to sign in', reconnect: 'You need to sign in again' }[item.status];
    const count = item.operations?.length ?? 0, writes = item.operations?.filter(o => !o.readOnly).map(o => o.name) ?? [];
    return el('div', { class: 'card', id: `tool-${item.name}` }, el('strong', {}, item.name), el('p', { class: 'muted' }, `${item.target}${usedBy(item.usedBy)}`),
      el('p', { class: item.status === 'connected' ? '' : 'error' }, state),
      item.problem ? el('p', { class: 'error' }, item.problem) : null,
      count ? el('p', {}, `${count} operation${count === 1 ? '' : 's'}. ${writes.length ? `Can change things: ${writes.join(', ')}.` : 'It says all of them only read.'}`) : null,
      item.remote && (item.signIn || item.status !== 'connected')
        ? section('This service gave me a client ID', false, el('p', { class: 'muted' }, 'Most services don’t need this.'), id.node, password.node) : null,
      el('div', { class: 'actions' },
        item.status === 'sign_in_required' ? signIn('Sign in', 'primary') : item.status === 'reconnect' ? signIn('Sign in again', 'primary') : item.signIn ? signIn('Use another account') : null,
        change('Remove', 'DELETE', url, undefined, `${item.name} was removed.`)));
  }

  function listener(org, item) {
    const url = `/desktop/orgs/${encodeURIComponent(org.orgId)}/events/${encodeURIComponent(item.name)}`;
    const state = {
      listening: 'Listening', starting: 'About to start', draft: 'Starts when the organization goes live', org_paused: 'Stopped while the organization is paused',
      paused: 'Paused', limit: `Stopped itself: more than ${item.limit} messages arrived in an hour. Check that it isn’t answering itself before you start it again.`,
      problem: item.problem,
    }[item.state];
    const stopped = item.state === 'paused' || item.state === 'limit';
    return el('div', { class: 'card', id: `events-${org.orgId}-${item.name}` }, el('strong', {}, `${org.orgName}: ${item.name}`),
      el('p', { class: 'muted' }, item.told ? `Is told about ${item.reads} by ${item.from}` : `Reads ${item.reads} at ${item.from} ${item.often}`),
      el('p', { class: ['limit', 'problem'].includes(item.state) ? 'error' : '' }, state),
      el('p', { class: 'muted' }, `${item.delivered} message${item.delivered === 1 ? '' : 's'} so far${item.lastEventAt ? `, the last one ${when(item.lastEventAt)}` : ''}.${item.checkedAt && !item.told ? ` Checked ${when(item.checkedAt)}.` : ''}`),
      item.told && item.forgets ? el('p', { class: 'muted' }, 'This service keeps no past events. What happens while it isn’t connected is lost.') : null,
      item.mayHaveMissedAt ? el('p', { class: 'error' }, `It may have missed some ${when(item.mayHaveMissedAt)}${item.told ? '' : ': everything it found then was new'}.`) : null,
      item.skipped.length ? section('Skipped', false, el('ul', {}, item.skipped.map(s => el('li', {}, `${when(s.at)}: ${s.reason}`)))) : null,
      el('div', { class: 'actions' },
        stopped ? change('Start listening', 'POST', `${url}/resume`, undefined, `${org.orgName} listens again.`, 'primary') : null,
        ['listening', 'problem', 'starting'].includes(item.state) ? [item.told ? null : change('Check now', 'POST', `${url}/check`, undefined, 'It checks now.'), change('Pause', 'POST', `${url}/pause`, undefined, 'It stopped listening.')] : null));
  }

  function storedSecret(item) {
    const value = secret('New value', { minLength: 8 });
    const url = `/desktop/secrets/${encodeURIComponent(item.name)}`;
    return section(`${item.name} · stored ${when(item.updatedAt)}${usedBy(item.usedBy)}`, false, value.node, el('div', { class: 'actions' },
      change('Replace', 'PUT', url, () => ({ value: read(value)[0] }), `${item.name} was replaced.`),
      change('Remove', 'DELETE', url, undefined, `${item.name} was removed.`)));
  }

  async function render(message) {
    const response = await fetch(path, { cache: 'no-store' });
    if (response.status === 401) await api('items');
    if (!response.ok) throw Object.assign(new Error(`Request failed (${response.status}).`), { status: response.status });
    const { model, keyForms, offersOpenRouter, store, secrets, tools, spending: orgs, events } = await response.json();
    const query = new URLSearchParams(location.search);
    const wanted = query.get('model'), wantedTool = query.get('tool');
    const name = field('Name', { required: true, pattern: '[A-Za-z0-9][A-Za-z0-9_\\-]{0,63}', placeholder: 'letters, digits, - and _', value: query.get('secret') ?? '' });
    const value = secret('Value', { minLength: 8 });
    show('Connections',
      message ? el('p', { class: 'notice', role: 'status' }, message) : null,
      el('h2', {}, 'AI model'),
      model ? el('div', { class: 'card' }, el('strong', {}, `${model.label} is connected`),
        el('p', { class: 'muted' }, `Agents use ${model.agentModel}. ${model.judgeModel ? `Judges use ${model.judgeModel}.` : 'It can’t run judges.'}`),
        model.problem ? el('p', { class: 'error' }, model.problem) : null,
        el('div', { class: 'actions' }, change('Disconnect', 'DELETE', '/desktop/model', undefined, 'The AI model was disconnected and its key removed.')))
        : el('p', { class: 'muted' }, 'None yet. Organizations run without one, except for their AI agents and judges.'),
      model ? el('p', { class: 'muted' }, 'Connect something else instead:') : null, modelForms(model, wanted, keyForms, offersOpenRouter),
      orgs.length ? el('h2', {}, 'Daily AI spending') : null, orgs.map(spending),
      el('h2', {}, 'Tools'),
      tools.length ? tools.map(item => tool(item, wantedTool)) : el('p', { class: 'muted' }, 'None yet. Ask your AI app to connect one.'),
      events.length ? el('h2', {}, 'Listening to') : null, events.flatMap(org => org.events.map(item => listener(org, item))),
      el('h2', {}, 'Secrets'),
      el('p', { class: 'muted' }, `Keys and passwords your tools need, kept in ${store.description}. Your AI app can see their names, never their values.`),
      store.warning ? el('p', { class: 'error' }, store.warning) : null,
      secrets.map(storedSecret),
      section('Add a secret', query.has('secret'), name.node, value.node, el('div', { class: 'actions' }, action('Store', async () => {
        const [key, text] = read(name, value);
        if (secrets.some(item => item.name === key)) throw new Error(`${key} is already stored. Replace it above.`);
        const { warning } = await send('PUT', `/desktop/secrets/${encodeURIComponent(key)}`, { value: text });
        await render(warning ? `${key} is stored. ${warning}` : `${key} is stored.`);
      }, 'primary'))),
      el('p', {}, el('a', { href: '/owner/approvals' }, 'See everything waiting for you')));
    if (wantedTool && !message) document.getElementById(`tool-${wantedTool}`)?.scrollIntoView({ block: 'center' });
  }

  const outcome = outcomes[location.hash.slice(1)];
  history.replaceState(null, '', location.pathname + location.search);
  await render(outcome);
}
