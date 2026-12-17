import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { renderAnalysis, summarize } from '../../src/mission-control/analysis.js';
import { tokenizeCode } from '../../src/mission-control/ui.js';

test('model sample excludes adjacent tools and escalations and counts only measured usage', () => {
  const summary = summarize([
    { eventKind: 'AGENT_RUN', inputTokens: 10, outputTokens: 2, latencyMs: 21, costUsd: .001 },
    { eventKind: 'AGENT_ERROR', inputTokens: 0, outputTokens: 0, latencyMs: 10 },
    { event_kind: 'JUDGE_EVAL', detail: 'reject [33ms]' },
    { eventKind: 'AGENT_RUN', detail: 'on Pay [turns=1] (15ms)', inputTokens: 5 },
    { eventKind: 'AGENT_TOOL_CALL', inputTokens: 1, outputTokens: 5, latencyMs: 999 },
    { eventKind: 'AGENT_ERROR_ESCALATE' },
  ]);
  assert.equal(summary.samples.length, 4);
  assert.equal(summary.errors, 1);
  assert.equal(summary.timed, 4);
  assert.equal(summary.p95, 33);
  assert.deepEqual(summary.tokens, { total: 12, n: 1 });
  assert.deepEqual(summary.cost, { total: .001, n: 1 });
});

test('missing, default and malformed usage is unknown, not free', () => {
  const summary = summarize([
    { event_kind: 'AGENT_RUN', detail: 'on Pay' },
    { eventKind: 'JUDGE_EVAL', inputTokens: 0, outputTokens: 0, costUsd: null },
    { eventKind: 'AGENT_ERROR', inputTokens: '5', outputTokens: 3, costUsd: -1 },
  ]);
  assert.equal(summary.tokens.total, null);
  assert.equal(summary.cost.total, null);
  assert.equal(summary.p95, null);
  assert.equal(summarize([{ eventKind: 'JUDGE_EVAL', costUsd: 0 }]).cost.total, 0);
});

class Element {
  children = [];
  classList = { add() {} };
  constructor(tag) { this.tag = tag; }
  setAttribute(name, value) { this[name] = value; }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this.children = items; }
  set textContent(value) { this.replaceChildren(value); }
  all(tag) { return [this, ...this.children.flatMap(child => child.all?.(tag) ?? [])].filter(child => child.tag === tag); }
  get text() { return this.children.map(child => child.text ?? child).join(' '); }
}
globalThis.document = { createElement: tag => new Element(tag) };

test('live intelligence reconciles the scoped log without replacing configuration or unrelated tables', async () => {
  const root = new Element('div');
  const signal = new AbortController().signal;
  let flights = [{ eventKind: 'AGENT_ERROR', timestamp: 't1', correlationId: 'c' }];
  const api = {
    info: { mode: 'control' }, has: cap => cap === 'flights',
    snapshot: async () => ({ topology: { nodes: [{ id: 'Judge', kind: 'judge' }] } }),
    path: (org, suffix) => `/v1/orgs/${org}/${suffix}`,
    get: async (path, abort) => {
      assert.equal(path, '/v1/orgs/west/flights');
      assert.equal(abort, signal);
      return flights;
    },
  };
  const update = await renderAnalysis({ root, signal, org: { id: 'west' }, api, page: 'intelligence' });
  const configuration = root.all('section')[2], activity = root.all('table')[0];
  const send = data => ({ eventType: 'flight', payload: { data, correlationId: 'c' } });
  assert.equal(await update([{ eventType: 'actor_state' }, send(flights[0]), send({ event_kind: 'AGENT_TOOL_CALL' })]), true);
  assert.equal(root.all('table')[0], activity);
  assert.match(root.text, /1 agent tool calls/);
  await update([send({ event_kind: 'JUDGE_EVAL', detail: 'ok [23ms]' })]);
  assert.match(root.text, /Model events 2/);
  assert.match(root.text, /P95 latency 23 ms/);
  flights = [];
  await update([{ eventType: 'resync' }]);
  assert.match(root.text, /Model events 0/);
  assert.equal(root.all('section')[2], configuration);
});

test('live assurance updates observations without replacing the local bundle inspector', async () => {
  const root = new Element('div');
  const api = { info: { mode: 'visualizer' }, has: cap => cap === 'flights', snapshot: async () => ({ flights: [] }) };
  const update = await renderAnalysis({ root, signal: new AbortController().signal, org: { id: 'local' }, api, page: 'assurance' });
  const input = root.all('input')[0];
  await update([{ eventType: 'flight', payload: { data: { eventKind: 'CONTRACT_VIOLATION', detail: 'guard failed' } } }]);
  assert.match(root.text, /guard failed/);
  await update([{ eventType: 'resync' }]);
  assert.doesNotMatch(root.text, /guard failed/);
  assert.equal(root.all('input')[0], input);
});

async function render(page, snapshot, org = { id: 'west' }) {
  const root = new Element('div');
  const api = { info: { mode: 'control' }, has: () => false, snapshot: async () => ({ flights: [], ...snapshot }) };
  await renderAnalysis({ root, page, org, api, signal: new AbortController().signal });
  return root;
}

test('host observations link to exact correlations; configured agents do not count as usage', async () => {
  const root = await render('intelligence', {
    topology: { nodes: [{ id: 'Idle', kind: 'agent', metadata: { tier: 'small' } }] },
    flights: [{ event_kind: 'JUDGE_EVAL', principal: 'Judge:Routing', correlation_id: 'a&b' }],
  });
  assert.match(root.text, /up to the last 50/);
  assert.match(root.text, /Model events 1/);
  assert.match(root.text, /Idle agent small/);
  assert.ok(root.all('a').some(link => link.href === '#flights?org=west&correlation=a%26b'));
});

test('local certificate remains unchecked; hash comparison is independent for law and contract', async () => {
  const file = new URL('../../src/python/autoorg-core/tests/fixtures/cert-desk.signed.orgir.json', import.meta.url);
  const bundle = JSON.parse(await readFile(file, 'utf8'));
  const root = await render('assurance', {
    topology: { verified: true, verification: { passed: true } },
    flights: [{ eventKind: 'CONTRACT_VIOLATION', correlationId: 'x' }],
  }, { id: 'west', contractSha256: bundle.contractSha256, lawSha256: '0'.repeat(64) });
  assert.match(root.text, /No attestation supplied/);
  assert.doesNotMatch(root.text, /Pass claimed/);
  assert.equal(root.all('a')[0].href, '#flights?org=west&correlation=x');
  const input = root.all('input')[0];
  input.files = [new File([JSON.stringify(bundle)], 'bundle.json')];
  await input.onchange();
  assert.match(root.text, /Local · unverified CertDesk.*Mismatch.*Matches host/);
  assert.match(root.text, /Envelope present · unchecked/);
  assert.match(root.text, /Route\.UniversalCompleteness/);
  const blocks = root.all('details').find(d => d.text.includes('Verification blocks'));
  blocks.open = true;
  blocks.ontoggle();
  assert.match(blocks.text, /PayProof/);
  input.files = [new File(['{}'], 'invalid.json')];
  await input.onchange();
  assert.match(root.text, /Cannot inspect/);
  assert.doesNotMatch(root.text, /CertDesk/);
});

test('local inspection works without a host and never treats absent digests as matches', async () => {
  const root = await render('assurance', {}, null);
  const input = root.all('input')[0];
  input.files = [new File(['{"ir":{"name":"<img>"}}'], 'local.json')];
  await input.onchange();
  assert.match(root.text, /Local · unverified <img>/);
  assert.equal(root.all('img').length, 0);
  assert.doesNotMatch(root.text, /Matches host/);
});

test('syntax highlighter losslessly tokenizes .aorg and TLA+ source and renders in assurance disclosures', async () => {
  const aorg = '// header\norg Demo version "1.0.0" {\n  msg Pay(id: Id, n: Int)\n  actor A keyed_by(id: Id) { on m: Pay from C { emit Pay(id, 42) -> External } }\n}';
  const tla = '---- MODULE Demo ----\nEXTENDS Naturals\n\\* safety\nSpec == Init /\\ [][Next]_vars\n====';
  const aorgTokens = tokenizeCode(aorg, 'aorg');
  const tlaTokens = tokenizeCode(tla, 'tla');
  assert.equal(aorgTokens.map(([, t]) => t).join(''), aorg);
  assert.equal(tlaTokens.map(([, t]) => t).join(''), tla);
  assert.ok(aorgTokens.some(([c, t]) => c === 'hl-comment' && t === '// header'));
  assert.ok(aorgTokens.some(([c, t]) => c === 'hl-kw' && t === 'actor'));
  assert.ok(aorgTokens.some(([c, t]) => c === 'hl-type' && t === 'Int'));
  assert.ok(aorgTokens.some(([c, t]) => c === 'hl-num' && t === '42'));
  assert.ok(tlaTokens.some(([c, t]) => c === 'hl-heading' && t.includes('MODULE Demo')));
  assert.ok(tlaTokens.some(([c, t]) => c === 'hl-comment' && t === '\\* safety'));
  assert.ok(tlaTokens.some(([c, t]) => c === 'hl-kw' && t === 'EXTENDS'));
  assert.ok(tlaTokens.some(([c, t]) => c === 'hl-op' && t === '/\\'));

  const root = await render('assurance', { aorgSource: aorg, tlaSource: tla });
  const law = root.all('details').find(d => d.text.includes('Law source'));
  const tlaBox = root.all('details').find(d => d.text.includes('TLA+ source'));
  law.open = tlaBox.open = true;
  law.ontoggle();
  tlaBox.ontoggle();
  assert.equal(law.all('pre')[0]['data-lang'], 'aorg');
  assert.equal(tlaBox.all('pre')[0]['data-lang'], 'tla');
  assert.ok(law.all('span').some(s => s.className === 'hl-kw' && s.text === 'actor'));
  assert.ok(tlaBox.all('span').some(s => s.className === 'hl-kw' && s.text === 'EXTENDS'));
});

test('verification visualizer renders animated pipeline, coverage, properties and counterexample player from real evidence', async () => {
  const root = await render('assurance', {
    bundle: {
      lawSha256: 'a'.repeat(64),
      attestation: {
        tier: 'dev_bfs', passed: false, exploredStates: 412, transitionsExplored: 1089,
        certificate: { properties: [{ name: 'NoNegativeBalance', kind: 'invariant', result: 'failed' }] },
      },
    },
    topology: {
      verification: {
        verifyName: 'Safety', passed: false, exploredStates: 412, transitionsExplored: 1089, elapsedMs: 64,
        violatedProperty: 'NoNegativeBalance',
        coverage: { handlersTotal: 4, handlersCompleted: 4, branchesTotal: 6, branchesTaken: 5 },
      },
    },
    counterexample: {
      violation: { summary: 'balance became -10' },
      report: {
        counterexampleTrace: [
          { node: 'Wallet', consumed: 'Withdraw(60)', changes: { balance: -10 } },
        ],
      },
    },
  });
  assert.match(root.text, /Explored states 412.*Transitions 1,089.*64 ms/);
  assert.match(root.text, /1\. Parse & Law.*2\. State Space.*3\. Coverage.*4\. Properties.*5\. Verdict/);
  assert.match(root.text, /Handlers · 4\/4 \(100%\).*Branches · 5\/6 \(83%\)/);
  assert.match(root.text, /NoNegativeBalance/);
  assert.match(root.text, /Counterexample trace · 1 steps.*balance became -10.*Wallet.*balance: -10/);
});
