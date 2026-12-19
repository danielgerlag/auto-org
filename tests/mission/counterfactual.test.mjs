import assert from 'node:assert/strict';
import test from 'node:test';
import { connect } from '../../src/mission-control/api.js';
import { render, summarizeTrace, tunableChanges, verdict } from '../../src/mission-control/counterfactual.js';

class Element {
  children = [];
  constructor(tag) { this.tag = tag; }
  setAttribute(k, v) { this[k] = v; }
  removeAttribute(k) { delete this[k]; }
  click() { return this.onclick?.(); }
  append(...items) { this.children.push(...items.filter(item => item != null)); }
  replaceChildren(...items) { this.children = items; }
  set textContent(text) { this.replaceChildren(text); }
  get textContent() { return this.children.map(item => item.textContent ?? item).join(''); }
  all(tag) { return [this, ...this.children.flatMap(item => item.all?.(tag) ?? [])].filter(item => item.tag === tag); }
  button(text) { return this.all('button').find(item => item.textContent === text); }
}

const side = (outcome, intents = []) => ({ outcome, intents, decisions: [], turns: 1, openEnded: false, notes: [] });
const diff = (status, b, c, extra = {}) => ({ correlationId: 'TX-1', status, outcomeChanged: b !== c, intentChanged: false,
  baseline: side(b), candidate: side(c), reasons: [], ...extra });

test('trace summary lists correlations newest first without keeping payloads and counts bad lines', () => {
  const rows = [
    { EnvelopeId: 'e1', CorrelationId: 'a', Sender: 'Client', Target: 'Desk', MsgType: 'Tx', Payload: { card: 'secret' } },
    { envelopeId: 'e2', correlationId: 'b', sender: 'Client', target: 'Desk', msgType: 'Tx', payload: {} },
    { envelopeId: 'e3', correlationId: 'a', sender: 'Desk', target: 'Review', msgType: 'Flag', payload: {} },
  ];
  const summary = summarizeTrace(`${rows.map(r => JSON.stringify(r)).join('\n')}\n{bad\n[]\n`);
  assert.equal(summary.records, 3);
  assert.equal(summary.malformed, 2);
  assert.deepEqual(summary.correlations.map(c => [c.correlationId, c.turns, c.firstMsgType, c.lastMsgType, c.actors]),
    [['a', 2, 'Tx', 'Flag', ['Desk', 'Review']], ['b', 1, 'Tx', 'Tx', ['Desk']]]);
  assert.doesNotMatch(JSON.stringify(summary), /secret/);
  assert.deepEqual(summarizeTrace(JSON.stringify(rows, null, 2)).correlations, summary.correlations);
  assert.equal(summarizeTrace(JSON.stringify([{ ...rows[1], payload: null }])).malformed, 1);
});

test('verdict never presents uncertain, incompatible or incomplete replays as answers', () => {
  assert.equal(verdict(diff('replayed', 'Approved', 'Approved')).tone, 'green');
  assert.match(verdict(diff('replayed', 'Approved', 'Awaiting Review from Analyst')).title, /Outcome changes: Approved → Awaiting/);
  assert.match(verdict(diff('replayed', 'A', 'A', { intentChanged: true })).title, /different actions/);
  for (const [status, text] of [['uncertain', /Cannot be decided/], ['incompatible', /cannot accept/], ['incomplete_trace', /incomplete/]]) {
    const v = verdict(diff(status, 'A', 'B', { reasons: ['why'] }));
    assert.match(v.title, text);
    assert.equal(v.detail, 'why');
    assert.notEqual(v.tone, 'green');
  }
  assert.deepEqual(tunableChanges({ 'A#0': 0.85, 'B#0': 1 }, { 'A#0': 0.55, 'B#0': 1, 'C#0': 2 }), ['A#0: 0.85 → 0.55', 'C#0: default → 2']);
});

function report(focusDiff) {
  const spec = { orgName: 'Desk', version: '1', contractSha256: 'c', lawSha256: 'abcdef0123456789', tunables: {} };
  return {
    ok: true, traceSource: 'host', malformedLines: 0, malformedLineNumbers: [], sourceChanged: false,
    report: {
      schema: 'autoorg.counterfactual.v1', baseline: spec, candidate: spec,
      compatibility: { classification: 'NO_SEMANTIC_CHANGE', detail: 'same law', staticDiagnostics: [], incompatibilities: [] },
      trace: { records: 4, correlations: 2, ingressRecords: 2, derivedRecords: 2, redeliveries: 0, truncated: false,
        baselineMissingEffects: 0, baselineUnreproducedDeliveries: 0, baselineUnrecordedEmits: 0, notes: [] },
      population: { correlations: 2, unchanged: 1, changed: 1, outcomeChanged: 1, intentChanged: 0, uncertain: 0, incompatible: 0,
        incompleteTrace: 0, affectedUpperBound: 1, differences: [focusDiff], differencesTruncated: false },
      costs: { lines: [{ category: 'approval', name: 'Analyst.Review', baselineCount: 0, candidateCount: 1, unitUsd: null, baselineUsd: null, candidateUsd: null }],
        baselinePricedUsd: 0.5, candidatePricedUsd: 0.25, baselineUnpricedCalls: 0, candidateUnpricedCalls: 0,
        baselineApprovals: 0, candidateApprovals: 1, baselineEscalations: 0, candidateEscalations: 0,
        baselineHumanMinutes: 0, candidateHumanMinutes: 10, sources: ['declared'] },
      focus: { correlationId: 'TX-1', found: true, diff: focusDiff, stepsTruncated: false, steps: [{
        sequence: 1, recordIndex: 0, origin: 'recorded_input', sender: 'Client', target: 'Desk', msgType: 'Tx', payloadFields: ['amount'],
        baseline: { outcome: 'committed', key: 'k', detail: null, decisions: [], intents: [], note: null },
        candidate: { outcome: 'committed', key: 'k', detail: null, decisions: [], intents: ['approval request'], note: null },
        diverged: true }] },
      proof: { established: false, kind: 'tunable_envelope', statement: 'Within proven bounds.', notes: [] },
      assumptions: ['Baseline is the active law.'], bounded: true, limits: [],
    },
  };
}

async function page(api, query = '') {
  globalThis.document = { createElement: tag => new Element(tag) };
  const root = new Element('root');
  const controller = new AbortController();
  const update = await render({ root, api, org: { id: 'local' }, page: 'whatif', params: new URLSearchParams(query),
    signal: controller.signal, notify: () => {} });
  return { root, update, controller };
}

test('hosts without the capability explain the page is unavailable and make no requests', async () => {
  const { root, update } = await page({ has: () => false, info: { mode: 'visualizer' },
    counterfactualInfo: () => assert.fail('no request') });
  assert.match(root.textContent, /not available here/);
  assert.equal(await update([]), true);
  const control = await page({ has: () => true, info: { mode: 'control' }, counterfactualInfo: () => assert.fail('no request') });
  assert.match(control.root.textContent, /Control planes/);
});

test('selecting a recorded request and tuning a rule renders a separated side-by-side comparison', async () => {
  const sent = [];
  const focusDiff = diff('replayed', 'Approved', 'Awaiting Review from Analyst');
  const api = {
    has: cap => cap === 'counterfactual', info: { mode: 'appliance' },
    counterfactualInfo: async () => ({
      recording: { configured: true, records: 4, malformedLines: 0, truncated: false, bytes: 100 },
      baseline: { orgName: 'Desk', version: '1', lawSha256: 'abcdef0123456789', irSha256: 'initial', source: null, sourceIssue: 'Not self-contained.',
        tunables: [{ key: 'Route#0', defaultValue: 0.85, min: 0.45, max: 0.9, current: 0.85 }] },
      correlations: [{ correlationId: 'TX-2', turns: 1, firstMsgType: 'Tx', lastMsgType: 'Tx', actors: ['Desk'] },
        { correlationId: 'TX-1', turns: 3, firstMsgType: 'Tx', lastMsgType: 'Flag', actors: ['Desk'] }],
      limits: { maxUploadBytes: 1024, maxSourceBytes: 1024, maxRecords: 10 },
    }),
    counterfactual: async (orgId, body) => { sent.push(body); return report(focusDiff); },
  };
  const { root, update } = await page(api, 'correlation=TX-1');
  assert.equal(root.all('button').find(b => b['aria-selected'] === 'true').textContent.startsWith('TX-1'), true);
  assert.match(root.textContent, /Not self-contained/);
  const input = root.all('input').find(i => i.type === 'number' && i.max === '0.9');
  input.value = '2';
  await root.button('Compare baseline and candidate').click();
  assert.equal(sent.length, 0);
  assert.match(root.textContent, /between 0.45 and 0.9/);
  input.value = '0.55';
  await root.button('Compare baseline and candidate').click();
  assert.deepEqual(sent[0], { correlationId: 'TX-1', baselineIrSha256: 'initial', candidateTunables: { 'Route#0': 0.55 } });
  const text = root.textContent;
  assert.match(text, /Outcome changes: Approved → Awaiting Review from Analyst/);
  for (const label of ['Recorded input', 'Replayed outcome', 'Estimate', 'Formal proof', 'Tunables inside the bounds aorg verify covers', 'Deploy: same bundle', 'Unpriced'])
    assert.ok(text.includes(label), label);
  // The deployment classification must never read as a verdict on behaviour next to a changed outcome.
  assert.doesNotMatch(text, /no semantic change/i);
  assert.match(text, /fields: amount/);
  assert.equal(await update([{ eventType: 'flight' }]), true);
  assert.match(root.textContent, /Outcome changes/);
  const filter = root.all('input').find(i => i.type === 'search');
  filter.value = 'not in the list';
  filter.oninput();
  assert.ok(root.button('Compare baseline and candidate').disabled);
  assert.doesNotMatch(root.textContent, /Outcome changes/);

  const older = await page(api, 'correlation=TX-OLD');
  await older.root.button('Compare baseline and candidate').click();
  assert.equal(sent.at(-1).correlationId, 'TX-OLD');
});

test('candidate diagnostics from the host are listed', async () => {
  const api = {
    has: () => true, info: { mode: 'visualizer' },
    counterfactualInfo: async () => ({
      recording: { configured: true, records: 1, malformedLines: 0, truncated: false, bytes: 1 },
      baseline: { orgName: 'Desk', version: '1', lawSha256: 'abcdef0123456789', source: 'org Desk {}', sourceIssue: null, tunables: [] },
      correlations: [{ correlationId: 'TX-1', turns: 1, firstMsgType: 'Tx', lastMsgType: 'Tx', actors: ['Desk'] }],
      limits: { maxUploadBytes: 1024, maxSourceBytes: 1024, maxRecords: 10 },
    }),
    counterfactual: async () => {
      throw Object.assign(new Error('HTTP 422: Candidate has errors'), { diagnostics: [{ severity: 'ERROR', code: 'E1', message: 'bad rule' }] });
    },
  };
  const { root } = await page(api);
  await root.button('Compare baseline and candidate').click();
  assert.match(root.textContent, /HTTP 422: Candidate has errors/);
  assert.match(root.textContent, /ERROR E1: bad rule/);
});

test('api uses the embedded counterfactual endpoint and keeps 422 diagnostics', async t => {
  const info = { protocolVersion: 1, runtime: 'dotnet', cluster: 'none', node: { id: 'n' }, mode: 'appliance', capabilities: ['counterfactual'] };
  const calls = [];
  t.mock.method(globalThis, 'fetch', async (url, options) => {
    if (url.endsWith('/mission/discovery')) return Response.json(info);
    calls.push([`${options.method} ${url}`, options.body && JSON.parse(options.body)]);
    if (options.method === 'GET') return Response.json({ available: true });
    return Response.json({ ok: false, error: 'bad', diagnostics: [{ code: 'E1' }] }, { status: 422 });
  });
  const api = await connect();
  assert.deepEqual(await api.counterfactualInfo('local'), { available: true });
  await assert.rejects(api.counterfactual('local', { correlationId: 'c' }), error =>
    error.status === 422 && error.diagnostics[0].code === 'E1' && /bad/.test(error.message));
  assert.deepEqual(calls, [['GET /api/counterfactual', undefined], ['POST /api/counterfactual', { correlationId: 'c' }]]);
  await assert.rejects(api.counterfactual('local', null), TypeError);
  info.capabilities = [];
  const bare = await connect();
  await assert.rejects(bare.counterfactualInfo('local'), /Unsupported capability/);
});
