import assert from 'node:assert/strict';
import test from 'node:test';
import { eventReadings, flightTiming, parseTrace, render } from '../../src/mission-control/evidence.js';

const turn = {
  envelopeId: 'env', correlationId: 'c1', sender: 'Client', target: 'Cart', msgType: 'Pay',
  payload: { id: '<img>' }, effectResults: [{ success: true }],
};
const line = JSON.stringify(turn);

test('JSONL preserves payloads, optional effects, and order; reports physical error lines', () => {
  const other = { EnvelopeId: 'e2', CorrelationId: 'c2', Sender: 'Cart', Target: 'Stock', MsgType: 'Reserve', Payload: {} };
  const rows = parseTrace(`${line}\r\n\n${JSON.stringify(other)}\n`);
  assert.deepEqual(rows.map(row => row.raw), [turn, other]);
  assert.equal(rows[1].actor, 'Stock');
  for (const bad of ['{', 'null', JSON.stringify({ ...turn, effectResults: {} }), JSON.stringify({ ...turn, payload: [] })])
    assert.throws(() => parseTrace(`${line}\n\n${bad}`), /line 3/);
  assert.throws(() => parseTrace('\n'), /No recorded turns/);
});

class Element {
  children = [];
  isConnected = true;
  constructor(tag) { this.tag = tag; }
  setAttribute(k, v) { this[k] = v; }
  removeAttribute(k) { delete this[k]; }
  click() { this.onclick?.(); }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this.children = items; }
  set textContent(text) { this.replaceChildren(text); }
  get textContent() { return this.children.map(item => item.textContent ?? item).join(''); }
  all(tag) { return [this, ...this.children.flatMap(item => item.all?.(tag) ?? [])].filter(item => item.tag === tag); }
  button(text) { return this.all('button').find(item => item.textContent === text); }
}

async function page(api, query) {
  const controller = new AbortController();
  const root = new Element('root');
  globalThis.document = Object.assign(new EventTarget(), { createElement: tag => new Element(tag), querySelector: () => null });
  const update = await render({ root, page: 'flights', signal: controller.signal, org: { id: 'shop' },
    api: { has: () => true, ...api }, params: new URLSearchParams(query) });
  const key = key => document.dispatchEvent(Object.assign(new Event('keydown'), { key }));
  document.matches = () => false;
  document.closest = () => null;
  return { root, controller, key, update };
}

const frame = data => ({ eventType: 'flight', payload: { data, correlationId: 'c1' } });

test('live recorder keeps filters, selection and playback while reconciling the host log', async t => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const first = { principal: 'Cart', correlationId: 'c1', eventKind: 'RUN', timestamp: 't1' };
  const second = { principal: 'Cart[k]', correlation_id: 'c1', event_kind: 'TURN' };
  let flights = [first];
  const { root, update, controller } = await page({
    info: { mode: 'visualizer' }, snapshot: async () => ({ flights }),
  }, 'actor=Cart&correlation=c1');
  const actor = root.all('input').find(i => i.type === 'search');
  const track = root.all('article')[0];
  assert.equal(await update([frame(first), frame(second), frame(second), frame({ ...first, principal: 'Other' })]), true);
  assert.equal(root.all('article')[0], track);
  assert.equal(root.all('input').find(i => i.type === 'search'), actor);
  assert.match(root.textContent, /2 of 3/);
  root.button('Play').click();
  await update([frame({ ...first, timestamp: 't3' })]);
  assert.ok(root.button('Pause'));
  t.mock.timers.tick(1000);
  assert.equal(root.all('output')[0].textContent, '2 / 2');
  root.button('Catch up').click();
  assert.equal(root.all('output')[0].textContent, '2 / 3');
  flights = [second, first];
  await update([{ eventType: 'resync' }]);
  assert.equal(root.all('output')[0].textContent, '1 / 2');
  assert.deepEqual(JSON.parse(root.all('pre')[0].textContent), second);
  controller.abort();
  await update([frame({ ...first, timestamp: 't4' })]);
  assert.match(root.textContent, /2 of 2/);
});

test('imports remain local while the bounded live log keeps advancing', async () => {
  const { root, update } = await page({ info: { mode: 'visualizer' }, snapshot: async () => ({ flights: [] }) });
  const files = root.all('input').find(item => item.type === 'file');
  files.files = [{ name: 'trace', text: async () => line }];
  await files.onchange();
  await update(Array.from({ length: 10001 }, (_, timestamp) => frame({ eventKind: 'TURN', timestamp })));
  assert.deepEqual(JSON.parse(root.all('pre')[0].textContent), turn);
  root.button('Clear imports').click();
  assert.match(root.textContent, /10000 of 10000/);
  assert.equal(JSON.parse(root.all('pre')[0].textContent).timestamp, 1);
});

test('full scoped flight log supports exact actor and correlation drill-down across runtimes', async t => {
  const { root } = await page({
    info: { mode: 'control' }, path: (org, suffix) => `/v1/orgs/${org}/${suffix}`,
    async get(path) {
      assert.equal(path, '/v1/orgs/shop/flights');
      return [
        { principal: 'CartExtra', correlationId: 'c1', eventKind: 'OTHER' },
        { principal: 'Cart[k]', correlation_id: 'c1', event_kind: 'ACTOR_TURN' },
        { principal: 'Cart[k]', correlationId: 'c10', eventKind: 'OTHER' },
        { principal: 'Tool:Cart', correlationId: 'c1', eventKind: 'TOOL_CALL' },
      ];
    },
  }, 'actor=Cart&correlation=c1');
  assert.match(root.textContent, /1 of 4/);
  assert.deepEqual(root.all('a').map(link => link.href),
    ['#map?org=shop&correlation=c1', '#map?org=shop&actor=Cart', '#state?org=shop&actor=Cart']);
  const urls = t.mock.method(URL, 'createObjectURL');
  root.button('Export JSON').click();
  const blob = urls.mock.calls[0].arguments[0];
  assert.deepEqual(JSON.parse(await blob.text()), [{ principal: 'Cart[k]', correlation_id: 'c1', event_kind: 'ACTOR_TURN' }]);
  root.button('Follow c1').onclick();
  assert.match(root.textContent, /3 of 4/);
  root.button('Next').onclick();
  assert.match(root.all('pre')[0].textContent, /ACTOR_TURN/);
});

test('host non-actor events link by encoded correlation only when a map is available', async () => {
  for (const topology of [true, false]) {
    const { root } = await page({
      info: { mode: 'visualizer' }, has: cap => cap === 'flights' || (topology && cap === 'bootstrap'),
      snapshot: async () => ({ flights: [
        { principal: 'Tool:Mail.send', correlationId: 'a&b#' }, { principal: 'Tool:Mail.send' },
      ] }),
    });
    assert.deepEqual(root.all('a').map(link => [link.textContent, link.href]),
      topology ? [['Play on map', '#map?org=shop&correlation=a%26b%23']] : []);
    root.button('Next').click();
    assert.equal(root.all('a').length, 0);
  }
});

test('local comparison, keyboard transport, scrubbing and navigation cleanup', async t => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const { root, key, controller } = await page({ info: { mode: 'visualizer' }, snapshot: async () => ({ flights: [] }) });
  const files = root.all('input').find(item => item.type === 'file');
  files.files = [{ name: 'one', text: async () => line }, { name: 'two', text: async () => [line, line, line].join('\n') }];
  await files.onchange();
  assert.equal(root.all('article').length, 2);
  assert.equal(root.all('a').length, 0);
  assert.deepEqual(JSON.parse(root.all('pre')[0].textContent), turn);
  const position = root.all('output')[0];
  key(' ');
  assert.ok(root.all('div').some(item => item['data-playing'] === 'true'));
  assert.ok(root.all('details')[0].open);
  t.mock.timers.tick(1000);
  assert.equal(position.textContent, '2 / 3');
  assert.match(root.textContent, /End of recording/);
  key('ArrowLeft');
  t.mock.timers.tick(1000);
  assert.equal(position.textContent, '1 / 3');
  const slider = root.all('input').find(item => item.type === 'range');
  slider.value = '3';
  slider.oninput();
  assert.equal(position.textContent, '3 / 3');
  key(' ');
  controller.abort();
  assert.ok(!root.all('div').some(item => item['data-playing'] === 'true'));
  t.mock.timers.tick(1000);
  assert.equal(position.textContent, '1 / 3');
  assert.ok(root.button('Play'));
});

test('flightTiming distinguishes queue wait, model inference and execution latency from timestamps', async () => {
  const events = [
    { principal: 'World:Shop', eventKind: 'EXTERNAL_IN', timestamp: '2026-12-16T10:00:00.000Z', latencyMs: 0, inputTokens: 0, outputTokens: 0 },
    { principal: 'Order[1]', eventKind: 'ACTOR_TURN', timestamp: '2026-12-16T10:00:00.500Z', latencyMs: 80, detail: 'on Buy from Shop' },
    { principal: 'Agent:Planner', eventKind: 'AGENT_RUN', timestamp: '2026-12-16T10:00:02.000Z', latencyMs: 1200, inputTokens: 400, outputTokens: 100, costUsd: 0.012 },
    { principal: 'Judge:Risk', event_kind: 'JUDGE_EVAL', timestamp: '2026-12-16T10:00:02.300Z', detail: 'ok [250ms]' },
  ];
  assert.equal(eventReadings(events[0]).latency, null);
  assert.equal(eventReadings(events[0]).tokens, null);
  assert.equal(eventReadings(events[3]).latency, 250);
  const timing = flightTiming(events);
  assert.equal(timing.spanMs, 2300);
  assert.equal(timing.modelMs, 1450);
  assert.equal(timing.modelCount, 2);
  assert.equal(timing.executionMs, 80);
  assert.equal(timing.executionCount, 1);
  assert.equal(timing.waitMs, 770);
  assert.equal(timing.tokens, 500);
  assert.equal(timing.cost, 0.012);
  const { root } = await page({ info: { mode: 'visualizer' }, snapshot: async () => ({ flights: events }) });
  assert.match(root.textContent, /Span2\.30s.*Model \(2\)1\.45s.*Execution \(1\)80 ms.*Queue \/ wait \(3\)770 ms/);
  root.button('Next').click();
  root.button('Next').click();
  assert.match(root.textContent, /Step timing · T\+2\.00s · Wait: 300 ms · Model: 1\.20s · 500 tok · \$0\.012/);
  assert.match(root.textContent, /Cumulative through #3 · Model 1\.20s · Exec 80 ms · Wait 720 ms · 500 tok · \$0\.012/);
});

test('flightTiming isolates wait and offset per correlation and omits span across mixed correlations', () => {
  const mixed = [
    { correlationId: 'c1', principal: 'Order[1]', eventKind: 'ACTOR_TURN', timestamp: '2026-12-16T10:00:00.000Z', latencyMs: 50 },
    { correlationId: 'c2', principal: 'Order[2]', eventKind: 'ACTOR_TURN', timestamp: '2026-12-16T10:05:00.000Z', latencyMs: 40 },
    { correlationId: 'c1', principal: 'Agent:Planner', eventKind: 'AGENT_RUN', timestamp: '2026-12-16T10:00:01.000Z', latencyMs: 600 },
  ];
  const timing = flightTiming(mixed);
  assert.equal(timing.spanMs, null);
  assert.equal(timing.steps[0].waitMs, null);
  assert.equal(timing.steps[1].waitMs, null);
  assert.equal(timing.steps[2].waitMs, 400);
  assert.equal(timing.waitMs, 400);
});
