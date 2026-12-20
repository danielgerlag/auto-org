import assert from 'node:assert/strict';
import test from 'node:test';
import { layout, render, traffic } from '../../src/mission-control/explore.js';

const nodes = [
  { id: 'Shop', kind: 'external', metadata: { role: 'External Source' } },
  { id: 'Order', kind: 'actor' }, { id: 'Stock', kind: 'actor' }, { id: 'Mail', kind: 'tool' },
];

test('semantic lanes stay stable and separated with crowded and sparse snapshots', () => {
  const many = nodes.concat(Array.from({ length: 80 }, (_, i) => ({ id: `Item${i}`, kind: 'actor', y: i })));
  for (const source of [nodes, many, [nodes[1]]]) {
    const result = layout(source);
    assert.deepEqual(result, layout([...source].reverse()));
    const { positions, width, height } = result;
    assert.equal(positions.size, source.length);
    for (const [id, { x, y }] of positions) {
      assert.ok(x >= 0 && y >= 0 && x + 178 <= width && y + 76 <= height);
      for (const [other, p] of positions)
        assert.ok(id === other || Math.abs(p.x - x) >= 178 || Math.abs(p.y - y) >= 76);
    }
  }
});

test('only explicit actor turns light inbound routes; failures stay with the exact principal', () => {
  const { stats, routes } = traffic(nodes, [
    { principal: 'World:Shop', eventKind: 'EXTERNAL_IN', detail: 'Pay -> Order' },
    { principal: 'Order[ab]', event_kind: 'ACTOR_TURN', detail: 'on Buy from Shop' },
    { principal: 'Order[a]', eventKind: 'CONTRACT_VIOLATION' },
    { principal: 'OrderExtra[a]', eventKind: 'OUTBOX_BATCH_DEAD' },
    { principal: 'Tool:Mail.send', eventKind: 'ACTOR_TOOL_CALL' },
    { principal: 'Judge:Stock', eventKind: 'ERROR' },
  ]);
  assert.deepEqual([...routes].map(key => JSON.parse(key)), [['Shop', 'Order', 'Buy']]);
  assert.equal(stats.get('Order').events, 2);
  assert.equal(stats.get('Order').failures, 1);
  assert.equal(stats.get('Mail').events, 1);
  assert.equal(stats.get('Stock').events, 0);
});

class Element {
  children = [];
  classList = { toggle() {} };
  style = { setProperty(name, value) { this[name] = value; } };
  constructor(tag) { this.tag = tag; }
  setAttribute(key, value) { this[key] = String(value); }
  getAttribute(key) { return this[key]; }
  removeAttribute(key) { delete this[key]; }
  set textContent(text) { this.replaceChildren(text); }
  isConnected = true;
  scrollIntoView(options) { this.scrolled = options; }
  append(...items) { this.children.push(...items); }
  insertBefore(item, before) { this.children.splice(before ? this.children.indexOf(before) : this.children.length, 0, item); }
  replaceChildren(...items) { this.children = items; }
  focus() {}
  get text() { return this.children.map(item => item.text ?? item).join(' '); }
  all(tag) { return [this, ...this.children.flatMap(item => item.all?.(tag) ?? [])].filter(item => item.tag === tag); }
}
globalThis.document = { createElement: tag => new Element(tag), createElementNS: (_, tag) => new Element(tag) };
globalThis.Option = class extends Element {
  constructor(label, value) { super('option'); this.append(label); this.value = value; }
};

async function page(page, api, actor = 'Stock') {
  const root = new Element('root');
  root.update = await render({ root, page, api, org: { id: 'north' }, signal: new AbortController().signal,
    params: new URLSearchParams({ actor }), confirmAction: options => root.review(options) });
  return root;
}
const api = {
  info: { mode: 'visualizer' }, has: () => true,
  snapshot: async () => ({
    topology: { nodes, edges: [{ source: 'Order', target: 'Stock', label: 'Reserve' }] },
    flights: [], defaultEntry: { externalSender: 'Shop', targetActor: 'Order', msgType: 'Buy' },
    actorStates: { Stock: { a: { name: 'Lime' }, b: { name: 'Apple' } }, Order: { c: { name: 'Pineapple' } } },
  }),
};

test('map plays only the exact correlation from the full control log and clears unknown nodes', async t => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const controller = new AbortController();
  const root = new Element('root');
  const params = new URLSearchParams({ correlation: 'a&b' });
  const control = {
    ...api, info: { mode: 'control' }, path: (org, suffix) => `/v1/orgs/${org}/${suffix}`,
    async get(path, signal) {
      assert.equal(path, '/v1/orgs/north/flights');
      assert.equal(signal, controller.signal);
      return [
        { principal: 'Stock[k]', correlationId: 'a&bc' },
        { principal: 'Order[k]', correlation_id: 'a&b', event_kind: 'ACTOR_TURN' },
        { principal: 'Judge:Stock', correlationId: 'a&b', eventKind: 'ERROR' },
        { principal: 'Tool:Mail.send', correlationId: 'a&b', eventKind: 'ACTOR_TOOL_CALL' },
      ];
    },
  };
  const update = await render({ root, page: 'map', api: control, org: { id: 'north' }, params, signal: controller.signal });
  assert.equal(update, undefined);
  const click = label => root.all('button').find(b => b.text === label).onclick();
  const current = () => root.all('g').filter(g => g['aria-current'] === 'step');
  const playing = () => root.all('div').some(item => item['data-playing'] === 'true');
  assert.match(root.text, /1 \/ 3.*ACTOR_TURN/);
  assert.match(current()[0]['aria-label'], /^Order/);
  assert.equal(current()[0].scrolled, undefined);
  assert.equal(root.all('a').find(a => a.text === 'Return to live map').href, '#map?org=north');
  click('Play');
  assert.ok(playing());
  t.mock.timers.tick(1000);
  assert.match(root.text, /2 \/ 3.*Unknown node/);
  assert.equal(current().length, 0);
  assert.ok(!root.all('g').some(g => g['aria-pressed'] === 'true'));
  click('Pause');
  t.mock.timers.tick(1000);
  assert.match(root.text, /2 \/ 3/);
  const slider = root.all('input').find(input => input['aria-label'] === 'Recorded step');
  slider.value = 3;
  slider.oninput();
  assert.match(current()[0]['aria-label'], /^Mail/);
  click('Play');
  controller.abort();
  t.mock.timers.tick(1000);
  assert.ok(!playing());
  assert.match(root.text, /1 \/ 3/);
});

test('recorded handoffs light only the current and earlier exact routes, including on rewind', async t => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const data = await api.snapshot();
  data.topology.edges.push({ source: 'Stock', target: 'Mail', label: 'send' },
    { source: 'Stock', target: 'Mail', label: 'cancel' });
  data.flights = [
    { principal: 'Stock[k]', event_kind: 'ACTOR_TURN', detail: 'on Reserve from Order' },
    { principal: 'Tool:Mail.send', eventKind: 'ACTOR_TOOL_CALL', detail: 'caller=Stock => ok' },
    { principal: 'Stock[k]', eventKind: 'ERROR', detail: 'missing data' },
  ].map(event => ({ ...event, correlationId: 'flight' }));
  const root = new Element('root');
  await render({ root, page: 'map', api: { ...api, snapshot: async () => data }, org: { id: 'north' },
    signal: new AbortController().signal, params: new URLSearchParams({ correlation: 'flight' }) });
  const paths = tone => root.all('path').filter(path => path['marker-end'] === `url(#mc-${tone})`).map(path => path.text);
  assert.deepEqual(paths('step'), ['Order → Stock · Reserve']);
  assert.deepEqual(paths('active'), []);
  const speed = root.all('select').find(node => node['aria-label'] === 'Playback speed');
  speed.value = '2';
  speed.onchange();
  root.all('button').find(node => node.text === 'Play').onclick();
  t.mock.timers.tick(500);
  assert.deepEqual(paths('step'), ['Stock → Mail · send']);
  assert.deepEqual(paths('active'), ['Order → Stock · Reserve']);
  t.mock.timers.tick(500);
  assert.deepEqual(paths('step'), []);
  root.all('button').find(node => node.text.includes('1 · ACTOR_TURN')).onclick();
  assert.deepEqual(paths('step'), ['Order → Stock · Reserve']);
  assert.deepEqual(paths('active'), []);
});

test('missing correlation recording has a live exit without dispatch or unrelated traffic', async () => {
  const root = new Element('root');
  await render({ root, page: 'map', api, org: { id: 'north' }, signal: new AbortController().signal,
    params: new URLSearchParams({ correlation: 'expired' }) });
  assert.match(root.text, /No recorded events/);
  assert.equal(root.all('form').length, 0);
  assert.equal(root.all('a')[0].href, '#map?org=north');
  assert.ok(root.all('button').find(b => b.text === 'Play').disabled);
});

test('callerless evaluations and outbox calls connect only unique, visited actors without claiming observed traffic', async () => {
  const root = new Element('root');
  const data = await api.snapshot();
  data.topology.nodes = [...nodes, { id: 'Tier', kind: 'decision' }, { id: 'Check', kind: 'judge' }];
  data.topology.edges.push(
    { source: 'Order', target: 'Tier', label: 'decide' },
    { source: 'Order', target: 'Mail', label: 'send' },
    { source: 'Stock', target: 'Mail', label: 'cancel' },
    { source: 'Order', target: 'Check', label: 'judge' },
    { source: 'Stock', target: 'Check', label: 'judge' });
  data.flights = [
    { principal: 'Decision:Tier', eventKind: 'DECISION_EVAL' },
    { principal: 'Order[1]', eventKind: 'ACTOR_TURN', detail: 'on Buy from Shop' },
    { principal: 'Tool:Mail.send', event_kind: 'OUTBOX_IRREVERSIBLE_CALL', detail: 'idem=abc' },
    { principal: 'Judge:Check', eventKind: 'JUDGE_EVAL' },
    { principal: 'Tool:Mail.send', eventKind: 'ACTOR_TOOL_CALL', detail: 'caller=Order => ok' },
  ].map(event => ({ ...event, correlationId: 'run' }));
  await render({ root, page: 'map', api: { ...api, snapshot: async () => data }, org: { id: 'north' },
    signal: new AbortController().signal, params: new URLSearchParams({ correlation: 'run' }) });
  const slider = root.all('input').find(input => input['aria-label'] === 'Recorded step');
  const seek = step => { slider.value = step; slider.oninput(); };
  const inferred = () => root.all('path').filter(p => p['marker-end'] === 'url(#mc-inferred)').map(p => p.text);
  assert.deepEqual(inferred(), []);
  seek(4);
  assert.deepEqual(inferred(), ['Order → Tier · decide · Inferred from current topology',
    'Order → Mail · send · Inferred from current topology']);
  assert.doesNotMatch(root.all('aside')[0].text, /observed/);
  seek(5);
  assert.equal(inferred().length, 1);
  assert.equal(root.all('path').find(p => p['data-step']).text, 'Order → Mail · send');
  seek(3);
  assert.equal(inferred().length, 2);
  assert.doesNotMatch(root.all('aside')[0].text, /observed/);
  seek(1);
  assert.deepEqual(inferred(), []);
});

test('flight network grows beyond the inspector limit and rewinds node visits, routes and counters together', async () => {
  const root = new Element('root');
  const workers = Array.from({ length: 18 }, (_, i) => ({ id: `Worker${i}`, kind: 'actor' }));
  const edges = workers.map(({ id }) => ({ source: 'Order', target: id, label: 'Assign' }));
  const flights = [
    { principal: 'Order[1]', eventKind: 'START' },
    ...workers.slice(0, 17).map(({ id }) => ({ principal: id, eventKind: 'ACTOR_TURN', detail: 'on Assign from Order' })),
    { principal: 'Worker0', eventKind: 'ACTOR_TURN', detail: 'on Assign from Order' },
    { principal: 'Worker0', eventKind: 'ERROR' },
    { principal: 'Tool:Mail.send', eventKind: 'ACTOR_TOOL_CALL' },
    { principal: 'Unknown', eventKind: 'ERROR' },
  ].map(event => ({ ...event, correlationId: 'batch' }));
  const snapshot = async () => ({ topology: { nodes: [...nodes, ...workers], edges }, actorStates: {}, flights });
  await render({ root, page: 'map', api: { ...api, snapshot }, org: { id: 'north' },
    signal: new AbortController().signal, params: new URLSearchParams({ correlation: 'batch' }) });
  const slider = root.all('input').find(input => input['aria-label'] === 'Recorded step');
  const seek = step => { slider.value = step; slider.oninput(); };
  const graph = root.all('svg')[0];
  const routes = () => graph.all('path').filter(p => p['marker-end']);
  const order = graph.all('g')[0];
  assert.equal(graph.all('g').length, 1);
  assert.equal(routes().length, 0);
  seek(19);
  assert.equal(graph.all('g').length, 18);
  assert.equal(routes().length, 17);
  assert.equal(graph.all('g')[0], order);
  assert.equal(routes().find(p => p['data-step']).text, 'Order → Worker0 · Assign');
  assert.match(graph.all('g')[1]['aria-label'], /2 events · 0 failures/);
  seek(flights.length);
  assert.equal(graph.all('g').length, 19);
  assert.equal(routes().length, 17);
  assert.match(graph.all('g')[1]['aria-label'], /3 events · 1 failure/);
  assert.ok(!graph.all('g').some(node => node['aria-current']));
  seek(2);
  assert.equal(graph.all('g').length, 2);
  assert.equal(routes().length, 1);
  assert.match(graph.all('g')[1]['aria-label'], /1 event · 0 failures/);
  seek(1);
  assert.deepEqual(graph.all('g'), [order]);
  assert.equal(routes().length, 0);
});

test('exploring dependencies during playback pauses the flight and Back returns to the overview', async t => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const root = new Element('root');
  const data = await api.snapshot();
  data.flights = ['Order', 'Stock'].map(principal => ({ principal, eventKind: 'ACTOR_TURN', correlationId: 'c' }));
  await render({ page: 'map', root, org: { id: 'north' }, api: { ...api, snapshot: async () => data },
    signal: new AbortController().signal, params: new URLSearchParams({ correlation: 'c' }) });
  const click = label => root.all('button').find(b => b.text === label).onclick();
  click('Play');
  click('Explore dependencies');
  t.mock.timers.tick(2000);
  assert.match(root.text, /1 \/ 2.*Downstream · 1/);
  click('↑ Back');
  assert.equal(root.all('aside')[0].hidden, true);
  assert.ok(root.all('button').some(b => b.className === 'mc-tile'));
});

test('visualizer replay marks deployed agents without moving the page and stops at the end', async t => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const media = globalThis.matchMedia;
  globalThis.matchMedia = query => ({ matches: query.includes('prefers-reduced-motion') });
  t.after(() => { globalThis.matchMedia = media; });
  const root = new Element('root');
  const snapshot = async () => ({
    topology: { nodes: [...nodes, { id: 'Buyer', kind: 'agent' }], edges: [] },
    actorStates: {}, flights: [
      { principal: 'Order[1]', correlationId: 'c' },
      { principal: 'Agent:Buyer(prod)', correlationId: 'c', eventKind: 'AGENT_RUN' },
    ],
  });
  await render({ root, page: 'map', api: { ...api, snapshot }, org: { id: 'north' },
    signal: new AbortController().signal, params: new URLSearchParams({ correlation: 'c' }) });
  root.all('button').find(b => b.text === 'Play').onclick();
  t.mock.timers.tick(2000);
  const active = root.all('g').find(g => g['aria-current'] === 'step');
  assert.match(active['aria-label'], /^Buyer/);
  assert.equal(active.scrolled, undefined);
  assert.ok(!root.all('div').some(item => item['data-playing'] === 'true'));
  assert.match(root.text, /2 \/ 2/);
});

test('selecting nodes updates scoped links, zoom resizes the graph and dispatch requires confirmation', async () => {
  const calls = [];
  const root = await page('map', { ...api, post: async (...args) => {
    calls.push(args);
    return { correlationId: 'ok' };
  } });
  assert.equal(root.all('a')[0].href, '#state?org=north&actor=Stock');
  root.all('g').find(group => group['aria-label'].startsWith('Order')).onclick();
  assert.equal(root.all('a')[1].href, '#flights?org=north&actor=Order');
  const zoom = root.all('input').find(input => input.type === 'range');
  const graph = root.all('svg')[0];
  const width = graph.style.width;
  zoom.value = 150;
  zoom.oninput();
  assert.notEqual(graph.style.width, width);
  const submit = () => root.all('form')[0].onsubmit({ preventDefault() {} });
  const composer = root.all('aside').find(node => node['aria-label'] === 'Dispatch message');
  assert.ok(composer.hidden);
  root.all('button').find(node => node.text === 'Dispatch message').onclick();
  assert.equal(composer.hidden, false);
  root.review = async () => false;
  await submit();
  root.review = async options => {
    assert.match(options.detail, /Shop → Order/);
    assert.deepEqual(options.payload, { quantity: 2 });
    return true;
  };
  root.all('textarea')[0].value = '[]';
  await submit();
  assert.equal(calls.length, 0);
  root.all('textarea')[0].value = '{"quantity":2}';
  await submit();
  assert.equal(calls.length, 1);
  const { correlationId, ...message } = calls[0][1];
  assert.ok(correlationId);
  await submit();
  assert.notEqual(calls[1][1].correlationId, correlationId);
  assert.deepEqual([calls[0][0], message], ['/api/dispatch',
    { externalSender: 'Shop', targetActor: 'Order', msgType: 'Buy', payload: { quantity: 2 } }]);
  const control = await page('map', { ...api, info: { mode: 'control' } });
  assert.equal(control.all('form').length, 0);
});

test('dispatch follows external routes and preserves typed drafts through route and JSON changes', async () => {
  const routes = [
    { externalSender: 'Shop', targetActor: 'Order', msgType: 'Buy' },
    { externalSender: 'Shop', targetActor: 'Stock', msgType: 'Count' },
    { externalSender: 'Shop', targetActor: 'Stock', msgType: 'Restock' },
    { externalSender: 'Vendor', targetActor: 'Stock', msgType: 'Restock' },
    { externalSender: '*', targetActor: 'Mail', msgType: 'Notify' },
  ];
  const dispatchSchema = { routes, enums: [{ name: 'Size', values: ['S', 'M'] }], messages: [
    { name: 'Buy', fields: [{ name: 'id', typeName: 'Id' }, { name: 'quantity', typeName: 'Int' },
      { name: 'size', typeName: 'Size' }, { name: 'gift', typeName: 'Bool' }, { name: 'note', typeName: 'Str?' }] },
    ...['Count', 'Restock', 'Notify'].map(name => ({ name, fields: [] })),
  ] };
  const calls = [];
  const root = await page('map', { ...api, snapshot: async () => ({ ...await api.snapshot(), dispatchSchema }),
    post: async (_, body) => { calls.push(body); return body; } });
  root.review = async () => true;
  root.all('button').find(node => node.text === 'Dispatch message').onclick();
  const form = root.all('form')[0];
  const [sender, actor, type] = form.all('select');
  const options = select => select.children.map(option => option.value);
  const pick = (select, value) => { select.value = value; select.onchange(); };
  const submit = () => form.onsubmit({ preventDefault() {} });
  assert.equal(actor.value, 'Stock');
  assert.deepEqual(options(type), ['Count', 'Restock']);
  pick(sender, 'Vendor');
  assert.deepEqual(options(actor), ['Stock', 'Mail']);
  assert.deepEqual(options(type), ['Restock']);
  pick(sender, 'Shop');
  pick(actor, 'Order');
  const quantity = form.all('input').find(node => node['aria-label'] === 'quantity');
  quantity.value = '2147483648';
  form.all('select')[3].value = 'M';
  form.all('select')[4].value = 'false';
  await submit();
  assert.equal(calls.length, 0);
  assert.match(form.text, /quantity must be Int/);
  quantity.value = '3';
  pick(actor, 'Stock');
  pick(actor, 'Order');
  form.all('button').find(node => node.text === 'Edit JSON').onclick();
  const raw = form.all('textarea')[0];
  assert.deepEqual(JSON.parse(raw.value), { quantity: 3, size: 'M', gift: false });
  raw.value = '{"quantity":3,"size":"XL","gift":false}';
  await submit();
  assert.equal(calls.length, 0);
  assert.match(form.text, /size must be Size/);
  raw.value = '{"quantity":4,"size":"S","gift":false}';
  await submit();
  assert.deepEqual(calls[0].payload, { id: calls[0].correlationId, quantity: 4, size: 'S', gift: false });
  pick(sender, '*');
  assert.deepEqual(options(actor), ['Mail']);
  form.all('input')[0].value = 'Visitor';
  await submit();
  assert.equal(calls[1].externalSender, 'Visitor');
});

test('state search narrows the actor scope and filters field values case-insensitively', async () => {
  const root = await page('state', api);
  const search = root.all('input')[0];
  search.value = 'APPLE';
  search.oninput();
  assert.match(root.text, /Apple/);
  assert.doesNotMatch(root.text, /Lime|Pineapple/);
  assert.equal(root.all('a')[0].href, '#map?org=north&actor=Stock');
});

const signal = (eventType, data) => ({ eventType, payload: { correlationId: 'abc', data } });

test('live map updates exact routes, selected actor and failures without replacing controls', async () => {
  let snapshots = 0;
  const root = await page('map', { ...api, snapshot: async () => {
    snapshots++;
    const data = await api.snapshot();
    data.topology.edges.push({ source: 'Order', target: 'Stock', label: 'Cancel' });
    if (snapshots === 3) data.topology.edges.pop();
    return data;
  } });
  const graph = root.all('svg')[0], payload = root.all('textarea')[0], zoom = root.all('input').find(input => input.type === 'range');
  const node = root.all('g').find(g => g['aria-pressed'] === 'true');
  const routes = () => graph.all('path').filter(p => p['marker-end'] === 'url(#mc-active)').map(p => p.text);
  const details = root.all('aside')[0];
  payload.value = '{"draft":';
  zoom.value = 140;
  zoom.oninput();
  assert.equal(await root.update([
    signal('packet', { from: 'Order', to: 'Stock', label: 'Reserve', category: 'message' }),
    signal('node_status', { nodeId: 'Stock', status: 'error', badge: 'Rejected' }),
    signal('actor_state', { actorName: 'Stock', key: 'c', state: { n: 3 } }),
    signal('flight', { principal: 'Stock[a]', eventKind: 'CONTRACT_VIOLATION' }),
    signal('flight', { principal: 'Stock[b]', event_kind: 'ACTOR_TURN', detail: 'on Receive from Shop' }),
  ]), true);
  assert.deepEqual(routes(), ['Order → Stock · Reserve']);
  assert.match(details.text, /error · Rejected.*State \(3 keys\).*2 events 1 failure.*Reserve · observed/);
  assert.match(node['aria-label'], /2 events · 1 failure.*Rejected/);
  await root.update([signal('flight', { principal: 'Stock[b]', event_kind: 'ACTOR_TURN', detail: 'on Cancel from Order' })]);
  assert.deepEqual(routes(), ['Order → Stock · Reserve', 'Order → Stock · Cancel']);
  assert.equal(await root.update([signal('ingress_queue', {})]), true);
  assert.equal(snapshots, 1);
  assert.equal(await root.update([{ eventType: 'resync' }]), true);
  assert.equal(snapshots, 2);
  assert.deepEqual(routes(), []);
  assert.match(details.text, /State \(2 keys\).*0 events 0 failures/);
  assert.doesNotMatch(details.text, /Rejected|observed/);
  assert.equal(root.all('svg')[0], graph);
  assert.equal(root.all('g').find(g => g['aria-pressed'] === 'true'), node);
  assert.equal(root.all('textarea')[0], payload);
  assert.equal(payload.value, '{"draft":');
  assert.equal(root.all('input').find(input => input.type === 'range').value, 140);
  assert.equal(await root.update([{ eventType: 'resync' }]), false);
});

test('live role links count only matching role tasks and clear on resolution or resync', async () => {
  let reads = 0;
  const roleName = 'Finance & Ops';
  const data = await api.snapshot();
  data.topology.nodes = [...nodes, { id: roleName, kind: 'role' }];
  data.pendingRoleTasks = [{ roleName }, { roleName: 'Audit' }];
  const root = await page('map', { ...api, snapshot: async () => data,
    get: async path => {
      assert.equal(path, '/api/role-tasks/pending');
      reads++;
      return { pending: [] };
    } });
  const badge = root.all('a').find(a => a.class === 'mc-approvals');
  assert.equal(badge.href, '#inbox?org=north&role=Finance+%26+Ops');
  assert.equal(badge['aria-label'], 'Review 1 pending role task for Finance & Ops');
  await root.update([signal('role_task_resolved', {}), signal('flight', { eventKind: 'ROLE_TASK_RESPONDED' })]);
  assert.equal(reads, 1);
  assert.equal(badge.display, 'none');
  data.pendingRoleTasks.push({ roleName });
  await root.update([{ eventType: 'resync' }]);
  assert.equal(badge.display, 'inline');
  assert.equal(badge['aria-label'], 'Review 2 pending role tasks for Finance & Ops');
});

test('a live map counts a flight overlapping a resync once, but retains distinct identical events', async () => {
  const flight = { eventId: '1', eventKind: 'ACTOR_TURN', principal: 'Stock[a]' };
  const root = await page('map', { ...api, snapshot: async () => ({ ...await api.snapshot(), flights: [flight] }) });
  await root.update([{ eventType: 'resync' }]);
  await root.update([signal('flight', flight), signal('flight', { ...flight, eventId: '2' })]);
  assert.match(root.all('aside')[0].text, /2 events/);
});

test('large maps bound the overview, catalog, focus and inspector while tracking off-page events', async () => {
  const actors = Array.from({ length: 682 }, (_, i) => ({ kind: 'actor', id: `Worker${i}` }));
  const topology = {
    nodes: [...actors, { kind: 'agent', id: 'Reviewer' }, { kind: 'role', id: 'Supervisor' }],
    edges: actors.slice(1).map(({ id }) => ({ source: id, target: 'Worker0', label: 'Completed' })),
    domains: [{ name: 'West', actors: actors.slice(0, 341).map(n => n.id), agents: ['Reviewer'] },
      { name: 'East', actors: actors.slice(341).map(n => n.id) }],
  };
  const snapshot = async () => ({ topology, flights: [], actorStates: {}, pendingRoleTasks: [
    { roleName: 'Supervisor', expiresAt: '2000-01-01T00:00:00Z' },
  ] });
  const root = await page('map', { ...api, snapshot }, '');
  const tiles = () => root.all('button').filter(b => b.className === 'mc-tile');
  const click = text => root.all('button').find(b => b.text === text).onclick();
  assert.equal(tiles().length, 3);
  assert.match(root.text, /1 pending · 1 overdue/);
  assert.equal(root.all('g').length, 0);
  click('Domain');
  assert.match(root.text, /West 342 nodes.*East 341 nodes.*Unassigned 1 node/);
  tiles()[0].onclick();
  assert.match(root.text, /Actors 341 nodes.*AI agents 1 node/);
  tiles()[0].onclick();
  const catalog = () => root.all('div').find(d => d.className === 'mc-catalog');
  assert.equal(catalog().children.length, 12);
  await root.update([signal('flight', { principal: 'Worker12[1]', eventKind: 'ERROR' })]);
  click('Next');
  assert.match(catalog().text, /Worker12 1 event · 1 failure/);
  const search = root.all('input').find(input => input.type === 'search');
  search.value = 'worker0';
  search.oninput();
  click('Worker0 · actor');
  assert.ok(root.all('g').length <= 13);
  assert.ok(root.all('button').length < 45);
  assert.match(root.text, /Upstream · 681.*Connections · 681.*1–12 of 681/);
  const next = root.all('div').find(d => d.className === 'row mc-routes-pager').all('button')[1];
  next.onclick();
  await root.update([signal('packet', { from: 'Worker13', to: 'Worker0', label: 'Completed' })]);
  assert.match(root.text, /13–24 of 681.*From Worker13 Completed · observed/);
  click('↑ Back');
  assert.match(catalog().text, /Worker12/);
  topology.domains[0].actors.pop();
  assert.equal(await root.update([{ eventType: 'resync' }]), false);
});

test('without domain declarations the type overview goes directly to real members', async () => {
  const root = await page('map', api, '');
  assert.ok(!root.all('button').some(b => b.text === 'Domain'));
  root.all('button').find(b => b.text === 'Type').onclick();
  root.all('button').find(b => b.className === 'mc-tile' && b.text.includes('Actors')).onclick();
  assert.match(root.text, /Order.*Stock/);
  assert.equal(root.all('div').find(d => d.className === 'mc-catalog').children.length, 2);
});

test('all nodes view defaults on below 100 nodes, renders every node, and hides at 100 or more', async () => {
  const smallNodes = Array.from({ length: 15 }, (_, i) => ({ id: `Node${i}`, kind: i % 2 ? 'actor' : 'agent' }));
  const smallEdges = smallNodes.slice(1).map(({ id }) => ({ source: 'Node0', target: id, label: 'Step' }));
  const root = await page('map', {
    ...api,
    snapshot: async () => ({ topology: { nodes: smallNodes, edges: smallEdges }, actorStates: {}, flights: [] }),
  }, '');
  const allBtn = root.all('button').find(b => b.text === 'All nodes');
  assert.ok(allBtn);
  assert.equal(allBtn['aria-pressed'], 'true');
  assert.equal(root.all('svg')[0].all('g').length, 15);
  // Clicking a node in All nodes mode opens the inspector while keeping all 15 nodes rendered
  root.all('svg')[0].all('g')[0].onclick();
  assert.equal(root.all('svg')[0].all('g').length, 15);
  assert.equal(root.all('aside')[0].hidden, false);
  // Switching back to Type restores grouped tiles
  root.all('button').find(b => b.text === 'Type').onclick();
  assert.equal(allBtn['aria-pressed'], 'false');
  assert.ok(root.all('button').some(b => b.className === 'mc-tile'));

  const largeNodes = Array.from({ length: 100 }, (_, i) => ({ id: `Big${i}`, kind: 'actor' }));
  const largeRoot = await page('map', {
    ...api,
    snapshot: async () => ({ topology: { nodes: largeNodes, edges: [] }, actorStates: {}, flights: [] }),
  }, '');
  assert.ok(!largeRoot.all('button').some(b => b.text === 'All nodes'));
  assert.ok(largeRoot.all('button').some(b => b.className === 'mc-tile'));
});

test('an exact node ID wins over partial matches beyond the search result limit', async () => {
  const ids = Array.from({ length: 10 }, (_, i) => `Broker${i}`).concat('Broker');
  const data = await api.snapshot();
  data.topology = { nodes: ids.map(id => ({ id, kind: 'actor' })), edges: [] };
  const root = await page('map', { ...api, snapshot: async () => data }, '');
  const search = root.all('input').find(input => input.type === 'search');
  search.value = 'broker';
  search.oninput();
  const results = root.all('div').find(d => d.className === 'mc-matches');
  assert.equal(results.children.length, 8);
  assert.equal(results.children[0].text, 'Broker · actor');
});

test('live state applies complete keyed snapshots while preserving search, pagination and lookup drafts', async () => {
  const snapshot = async () => ({
    ...await api.snapshot(),
    actorStates: { Stock: Object.fromEntries(Array.from({ length: 35 }, (_, i) => [i, { fruit: 'pear' }])) },
  });
  const root = await page('state', { ...api, info: { mode: 'control' }, snapshot });
  const [search, actor, key] = root.all('input');
  key.value = 'draft';
  search.value = 'PEAR';
  search.oninput();
  root.all('button').find(b => b.text === 'Load more keys').onclick();
  const first = root.all('article')[0];
  const change = (actorName, key, state) => signal('actor_state', { actorName, key, state });
  assert.equal(await root.update([
    change('Stock', '34', { fruit: 'banana' }),
    change('Stock', '__proto__', { note: 'pear jam' }),
    change('Order', '2', { fruit: 'pear hidden' }),
  ]), true);
  assert.equal(root.all('article').length, 35);
  assert.match(root.text, /pear jam/);
  assert.doesNotMatch(root.text, /banana|hidden/);
  await root.update([change('Stock', '__proto__', { fruit: 'plum' })]);
  assert.equal(root.all('article').length, 34);
  assert.doesNotMatch(root.text, /pear jam/);
  assert.equal(await root.update([{ eventType: 'resync' }]), true);
  assert.equal(root.all('article')[0], first);
  assert.equal(root.all('article').length, 35);
  assert.deepEqual(root.all('input'), [search, actor, key]);
  assert.equal(search.value, 'PEAR');
  assert.equal(key.value, 'draft');
});

test('Orleans does not request a bulk snapshot and encodes each lookup segment', async () => {
  const paths = [];
  const root = await page('state', {
    info: { mode: 'appliance', cluster: 'orleans' }, has: cap => cap === 'keyedState',
    path: (_, suffix) => `/v1/${suffix}`, get: async path => { paths.push(path); return { fields: { n: 3 } }; },
  });
  root.all('input')[1].value = 'a?#';
  await root.all('form')[0].onsubmit({ preventDefault() {} });
  assert.deepEqual(paths, ['/v1/state/Stock/a%3F%23']);
  assert.match(root.text, /"n": 3/);
});

test('map overlays highlight slow and costly nodes, and focused nodes drill into keyed instances and recent executions', async () => {
  const data = await api.snapshot();
  data.topology.nodes.push({ id: 'Planner', kind: 'agent' });
  data.topology.edges.push({ source: 'Order', target: 'Planner', label: 'Plan' });
  data.flights = [
    { principal: 'Order[c]', correlationId: 'corr-slow', eventKind: 'ACTOR_TURN', detail: 'on Buy from Shop', latencyMs: 60, timestamp: '2026-12-16T10:00:00.000Z' },
    { principal: 'Agent:Planner', correlationId: 'corr-slow', eventKind: 'AGENT_RUN', latencyMs: 2400, inputTokens: 1500, outputTokens: 800, costUsd: 0.14, timestamp: '2026-12-16T10:00:02.500Z' },
    { principal: 'Stock[a]', correlationId: 'corr-fast', eventKind: 'ACTOR_TURN', detail: 'on Reserve from Order', latencyMs: 12, timestamp: '2026-12-16T10:00:03.000Z' },
  ];
  const root = await page('map', { ...api, snapshot: async () => data }, '');
  const click = label => root.all('button').find(b => b.text === label).onclick();
  click('Type');
  click('Latency');
  const agentTile = root.all('button').find(b => b.className === 'mc-tile' && b.text.includes('AI agents'));
  assert.equal(agentTile['data-heat'], 'hot');
  assert.match(agentTile.text, /P95 2\.40s.*Max 2\.40s/);
  click('Cost');
  assert.equal(agentTile['data-heat'], 'hot');
  assert.match(agentTile.text, /\$0\.14.*2,300 tokens/);
  const search = root.all('input').find(input => input.type === 'search');
  search.value = 'Stock';
  search.oninput();
  click('Stock · actor');
  assert.match(root.text, /Keyed instances · 2.*a.*Lime.*b.*Apple/);
  assert.match(root.text, /Recent executions · 1.*corr-fast.*1 event.*max 12 ms/);
});

test('live map merges server telemetry rollups and queries server correlations with sort', async () => {
  const corrCalls = [];
  let telemetryCalls = 0;
  const rollup = {
    totalEvents: 50000,
    retainedEvents: 10000,
    nodes: {
      Order: { events: 25000, failures: 4, timed: 512, p50Ms: 120, p95Ms: 2450, maxMs: 3100, tokens: 9000, tokensCount: 20 },
    },
    edges: [{ source: 'Order', target: 'Stock', label: 'Reserve', count: 25000 }],
  };
  const root = await page('map', {
    ...api,
    telemetry: async () => { telemetryCalls++; return rollup; },
    correlations: async (orgId, params) => {
      corrCalls.push({ orgId, params });
      return {
        total: 1,
        items: [{ correlationId: 'slow-1', eventCount: 8, failureCount: 1, maxLatencyMs: 3100, participants: ['Order', 'Stock'] }],
      };
    },
  }, '');
  assert.equal(telemetryCalls, 1);
  assert.match(root.text, /50,000 events|50000 events/);
  root.all('button').find(b => b.text === 'Type').onclick();
  root.all('button').find(b => b.text === 'Latency').onclick();
  const actorsTile = root.all('button').find(b => b.className === 'mc-tile' && b.text.includes('Actors'));
  assert.equal(actorsTile['data-heat'], 'hot');
  assert.match(actorsTile.text, /P95 2\.45s/);
  await root.all('button').find(b => b.text === 'Recorded flights').onclick();
  assert.equal(corrCalls.length, 1);
  assert.match(root.text, /slow-1.*8 events · 1 failed · max 3\.10s/);
  const sort = root.all('select').find(s => s['aria-label'] === 'Sort recorded flights');
  sort.value = 'latency';
  await sort.onchange();
  assert.equal(corrCalls.at(-1).params.sort, 'latency');
  await root.update([{ eventType: 'telemetry_tick', payload: {} }]);
  assert.equal(telemetryCalls, 2);
  // Resync must re-apply server rollups and not let a tiny local tail overwrite server P95
  const baseSnap = await api.snapshot();
  baseSnap.flights = [{ principal: 'Order[1]', eventKind: 'ACTOR_TURN', latencyMs: 10 }];
  const rootWithTail = await page('map', {
    ...api,
    snapshot: async () => baseSnap,
    telemetry: async () => { telemetryCalls++; return rollup; },
  }, '');
  rootWithTail.all('button').find(b => b.text === 'Type').onclick();
  rootWithTail.all('button').find(b => b.text === 'Latency').onclick();
  assert.match(rootWithTail.all('button').find(b => b.className === 'mc-tile' && b.text.includes('Actors')).text, /P95 2\.45s/);
  await rootWithTail.update([{ eventType: 'resync' }]);
  assert.equal(telemetryCalls, 4);
  assert.match(rootWithTail.all('button').find(b => b.className === 'mc-tile' && b.text.includes('Actors')).text, /P95 2\.45s/);
});
