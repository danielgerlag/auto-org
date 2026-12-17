import assert from 'node:assert/strict';
import test from 'node:test';
import { renderOrganizations } from '../../src/mission-control/organizations.js';

class Element {
  children = [];
  dataset = {};
  value = '';
  constructor(tag) { this.tag = tag; }
  append(...children) {
    this.children.push(...children);
    if (this.tag === 'select') this.value = this.children[0].value;
  }
  replaceChildren(...children) { this.children = children; }
  setAttribute(key, value) { this[key] = value; }
  focus() {}
  get nodes() { return [this, ...this.children.flatMap(item => item.nodes ?? [])]; }
  find(tag, label) {
    const result = this.nodes.find(node => node.tag === tag && (!label || node.children[0] === label));
    assert.ok(result, `Missing ${tag} ${label ?? ''}`);
    return result;
  }
}

const org = { id: 'shop', name: '<shop>', status: 'active', generation: 2, version: '1',
  contractSha256: 'contract', lawSha256: 'law' };
const record = { ...org, orgId: org.id, updatedAt: '2026-04-01', deleteRevision: '2:shop#abc', history: [] };

function page(t, overrides = {}) {
  const calls = [];
  globalThis.document = { createElement: tag => new Element(tag) };
  globalThis.Option = class { constructor(text, value) { this.text = text; this.value = value; } };
  t.after(() => {
    delete globalThis.document;
    delete globalThis.Option;
  });
  const controller = new AbortController();
  const api = {
    info: { mode: 'control' }, has: () => true,
    path: (id, path) => `/v1/orgs/${id}/${path}`,
    get: async () => record, orgs: async () => [org],
    post: async (path, body) => {
      calls.push([path, body]);
      if (path.endsWith('/diff')) return { orgId: org.id, currentContractSha256: 'contract',
        currentLawSha256: 'law', canHotSwap: true, classification: 'HOT_SWAP_SAFE', detail: 'Compatible' };
      return { status: 'paused', generation: 3 };
    },
    remove: async path => { calls.push([path]); return { inboxPurgePending: true }; },
  };
  const ctx = { page: 'orgs', orgs: [org], org, api, root: new Element('div'), params: new URLSearchParams(),
    signal: controller.signal, confirmAction: async () => true, go() {}, refresh() {}, notify() {}, ...overrides };
  return { ctx, calls, root: ctx.root, api, controller };
}

test('single-org hosts use local capabilities and never request control details', async t => {
  const { api, ctx, root } = page(t);
  api.info.mode = 'visualizer';
  api.has = cap => ['bootstrap', 'state'].includes(cap);
  api.get = t.mock.fn();
  await renderOrganizations(ctx);
  assert.equal(api.get.mock.callCount(), 0);
  assert.equal(root.find('a', 'Map').href, '#map?org=shop');
  assert.equal(root.nodes.some(node => node.tag === 'button' || node.href?.startsWith('#deploy')), false);
  ctx.page = 'deploy';
  await renderOrganizations(ctx);
  assert.equal(root.nodes.some(node => node.tag === 'textarea'), false);
});

test('pause requires confirmation and blocks concurrent actions and outdated generations', async t => {
  const { ctx, api, root, calls } = page(t);
  await renderOrganizations(ctx);
  const pause = root.find('button', 'Pause');
  ctx.confirmAction = async () => false;
  await pause.onclick();
  ctx.confirmAction = async () => true;
  api.get = async () => ({ ...record, generation: 3 });
  await pause.onclick();
  assert.equal(calls.length, 0);
  api.get = async () => record;
  await Promise.all([pause.onclick(), root.find('button', 'Retire').onclick()]);
  assert.deepEqual(calls, [['/v1/orgs/shop/pause', {}]]);
});

test('retirement reports an outstanding inbox purge and targets only the selected organization', async t => {
  const { ctx, root, calls } = page(t, { notify: t.mock.fn() });
  await renderOrganizations(ctx);
  await root.find('button', 'Retire').onclick();
  assert.deepEqual(calls, [['/v1/orgs/shop?expectedRevision=2%3Ashop%23abc']]);
  assert.match(ctx.notify.mock.calls[0].arguments[0], /purge pending/);
});

test('retirement requires server support and the reviewed deployment revision', async t => {
  const { ctx, root, api, calls } = page(t);
  await renderOrganizations(ctx);
  api.get = async () => ({ ...record, deleteRevision: '2:shop#replacement' });
  await root.find('button', 'Retire').onclick();
  assert.deepEqual(calls, []);
  api.get = async () => ({ ...record, deleteRevision: undefined });
  ctx.root = new Element('div');
  await renderOrganizations(ctx);
  assert.ok(ctx.root.find('button', 'Pause'));
  assert.equal(ctx.root.nodes.some(node => node.children[0] === 'Retire'), false);
});

test('leaving during the target check cancels retirement', async t => {
  const { ctx, root, calls, controller } = page(t);
  await renderOrganizations(ctx);
  const pending = root.find('button', 'Retire').onclick();
  controller.abort();
  await pending;
  assert.deepEqual(calls, []);
});

test('deployment rejects existing targets, handles 401 and preserves candidate text', async t => {
  const { ctx, root, api, calls } = page(t, { page: 'deploy' });
  await renderOrganizations(ctx);
  const id = root.find('input');
  const deploy = root.find('button', 'Deploy');
  const source = root.find('textarea');
  source.value = '{"a": 1}';
  id.value = 'shop';
  await deploy.onclick();
  assert.equal(calls.length, 0);
  id.value = 'shop-2';
  api.post = async (path, body) => {
    calls.push([path, body]);
    throw Object.assign(new Error('Unauthorized'), { status: 401 });
  };
  await deploy.onclick();
  assert.deepEqual(calls, [['/v1/orgs/shop-2/deploy', { bundleJson: source.value }]]);
  assert.match(root.nodes.find(node => node.role === 'status').textContent, /admin authorization/);
  assert.equal(source.value, '{"a": 1}');
});

test('an upgrade requires a comparison of the exact candidate and omits bindings from diff', async t => {
  const { ctx, root, calls } = page(t, { page: 'deploy', params: new URLSearchParams('mode=upgrade&org=shop') });
  await renderOrganizations(ctx);
  const [source, bindings] = root.nodes.filter(node => node.tag === 'textarea');
  const [format, policy] = root.nodes.filter(node => node.tag === 'select');
  format.value = 'aorgSource';
  policy.value = 'drain_in_flight';
  policy.selectedOptions = [policy.children[1]];
  source.value = 'v2';
  bindings.value = '[actors]';
  const upgrade = root.find('button', 'Upgrade');
  const compare = root.find('button', 'Compare');
  await compare.onclick();
  source.value = 'v3';
  await upgrade.onclick();
  assert.equal(calls.length, 1);
  await compare.onclick();
  await upgrade.onclick();
  assert.deepEqual(calls.slice(1), [
    ['/v1/orgs/shop/diff', { aorgSource: 'v3' }],
    ['/v1/orgs/shop/upgrade', { aorgSource: 'v3', bindingsToml: '[actors]', policy: 'drain_in_flight' }],
  ]);
});

test('deploy file pickers load .aorg and .toml files, switch format, suggest org ID, and reject oversized files', async t => {
  const { ctx, root, calls } = page(t, { page: 'deploy' });
  await renderOrganizations(ctx);
  const [id, candidateFile, bindingsFile] = root.nodes.filter(node => node.tag === 'input');
  const [source, bindings] = root.nodes.filter(node => node.tag === 'textarea');
  const [format] = root.nodes.filter(node => node.tag === 'select');
  candidateFile.files = [{ name: 'good-helpdesk.aorg', size: 64, text: async () => 'org Helpdesk version "1.0.0" {}' }];
  await candidateFile.onchange();
  assert.equal(format.value, 'aorgSource');
  assert.equal(id.value, 'good-helpdesk');
  assert.equal(source.value, 'org Helpdesk version "1.0.0" {}');
  bindingsFile.files = [{ name: 'good-bindings.toml', size: 40, text: async () => '[server]\napproval_mode = "deferred"\n' }];
  await bindingsFile.onchange();
  assert.equal(bindings.value, '[server]\napproval_mode = "deferred"\n');
  await root.find('button', 'Deploy').onclick();
  assert.deepEqual(calls, [['/v1/orgs/good-helpdesk/deploy', {
    aorgSource: 'org Helpdesk version "1.0.0" {}',
    bindingsToml: '[server]\napproval_mode = "deferred"\n',
  }]]);
  candidateFile.files = [{ name: 'huge.aorg', size: 6 * 1024 * 1024, text: async () => 'nope' }];
  await candidateFile.onchange();
  assert.equal(source.value, 'org Helpdesk version "1.0.0" {}');
});

test('deploy verification pipeline pinpoints static firewall AORG failures and parses diagnostics', async t => {
  const { ctx, root, api } = page(t, { page: 'deploy' });
  api.post = async () => {
    throw new Error("HTTP 422: Static analysis failed:\n  AORG001: Agent 'RogueAgent' binds tool 'WireApi'.");
  };
  await renderOrganizations(ctx);
  const id = root.find('input');
  const source = root.find('textarea');
  id.value = 'bad-org';
  source.value = 'org Bad version "1.0.0" {}';
  await root.find('button', 'Deploy').onclick();
  const stages = root.nodes.filter(n => n.className === 'dp-stage');
  assert.equal(stages[0]['data-state'], 'done');
  assert.equal(stages[1]['data-state'], 'fail');
  assert.equal(stages[2]['data-state'], 'pending');
  assert.ok(root.nodes.some(n => n.className === 'badge danger' && n.children[0] === 'AORG001'));
});

test('verifying a valid candidate keeps the deploy fieldset and button enabled', async t => {
  const { ctx, root, api } = page(t, { page: 'deploy' });
  api.post = async path => {
    if (path === '/v1/verify') {
      return {
        ok: true,
        parse: { ok: true, elapsedMs: 1.2, actors: 1, agents: 0, tools: 0, roles: 0, domains: 0 },
        staticAnalysis: { ok: true, elapsedMs: 0.4, errorCount: 0, warningCount: 0, errors: [], warnings: [] },
        modelCheck: { ok: true, elapsedMs: 12, blocksCount: 1, totalStates: 42, totalTransitions: 99, blocks: [] },
        seal: { ok: true, elapsedMs: 0.5, lawSha256: 'abc123', contractSha256: 'def456' },
      };
    }
    return { generation: 1 };
  };
  await renderOrganizations(ctx);
  const [format] = root.nodes.filter(n => n.tag === 'select');
  format.value = 'aorgSource';
  root.find('input').value = 'wallet';
  root.find('textarea').value = 'org Wallet version "1.0.0" {}';
  await root.find('button', 'Verify candidate').onclick();
  assert.equal(root.find('fieldset').disabled, false);
  assert.equal(root.find('button', 'Deploy').disabled, false);
});
