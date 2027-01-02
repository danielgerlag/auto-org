import assert from 'node:assert/strict';
import test from 'node:test';
import { render } from '../../src/mission-control/operations.js';

class Element {
  children = [];
  append(...nodes) { this.children.push(...nodes); }
  replaceChildren(...nodes) { this.children = nodes; }
  isEqualNode(node) { return node.text === this.text; }
  contains() { return false; }
  get childElementCount() { return this.children.length; }
  setAttribute(name, value) { this[name] = String(value); }
  get text() { return this.children.map(node => node.text ?? node).join(' '); }
  get links() { return this.children.flatMap(node => node.href ?? node.links ?? []); }
}
globalThis.document = { createElement: () => new Element(), createElementNS: () => new Element() };

async function page(api, page = 'overview', orgs = []) {
  const root = new Element();
  root.controller = new AbortController();
  root.update = await render({ api, page, root, orgs, org: orgs[0], signal: root.controller.signal });
  return root;
}

test('CPU samples are normalized, isolated by source and node, and reset on restart', async () => {
  const node = { id: 'A', uptimeSeconds: 10, cpuSeconds: 2, processors: 2 };
  const api = { info: { node, runtime: 'Python', mode: 'visualizer' }, has: () => false };
  assert.match((await page(api)).text, /Sampling/);
  Object.assign(node, { uptimeSeconds: 20, cpuSeconds: 7 });
  assert.match((await page(api, 'cluster')).text, /25\.0%/);
  assert.match((await page({ ...api, base: '/west' })).text, /Sampling/);
  node.id = 'B';
  assert.match((await page(api)).text, /Sampling/);
  Object.assign(node, { id: 'A', uptimeSeconds: 1, cpuSeconds: 1 });
  assert.match((await page(api)).text, /Session · 1 sample\b/);
});

test('Orleans distinguishes unknown batch counts from zero and shows only reported members', async () => {
  const api = {
    info: { mode: 'appliance', cluster: 'orleans', node: { id: 'a' } },
    has: cap => ['ring', 'health'].includes(cap),
    ring: async () => ({ self: 'a', peers: ['a', 'b'] }),
    health: async () => ({ ok: true, delivery: { pendingBatches: null, oldestPendingAgeSec: null, waiters: 0 } }),
  };
  const cluster = await page(api, 'cluster');
  assert.match(cluster.text, /a Local b Member/);
  assert.match(cluster.text, /Pending batches Unknown Oldest batch Unknown Delivery waiters 0/);
  api.ring = async () => { throw new Error('offline'); };
  assert.match((await page(api, 'cluster')).text, /Membership unavailable/);
});

test('control role task links target the owning org; aggregate load is not compared to a per-org limit', async () => {
  let pending = [{ orgId: 'b' }, { orgId: 'b' }];
  const reads = [];
  const api = {
    info: { mode: 'control' },
    has: cap => ['roleTasks', 'health'].includes(cap),
    health: async () => ({ ok: true, ingress: { inflight: 8, maxInflight: 5 } }),
    get: async path => { reads.push(path); return { pending }; },
  };
  const overview = await page(api, 'overview', [{ id: 'a' }, { id: 'b' }]);
  assert.match(overview.text, /b · 2 pending role tasks/);
  assert.equal(overview.links.at(-1), '#inbox?org=b');
  assert.doesNotMatch(overview.text, /Ingress at capacity/);
  pending = [];
  const resolved = { eventType: 'role_task_resolved', orgId: 'b' };
  await overview.update([resolved, resolved, { eventType: 'packet' }]);
  assert.deepEqual(reads, ['/v1/role-tasks/pending', '/v1/role-tasks/pending']);
  assert.match(overview.text, /No pending role tasks/);
  assert.doesNotMatch(overview.text, /b · 2 pending/);
});

test('visualizer uses bootstrap for activity without probing host-only endpoints', async () => {
  const api = {
    info: { runtime: 'Python', mode: 'visualizer' },
    has: cap => ['roleTasks', 'bootstrap', 'flights', 'memories'].includes(cap),
    snapshot: async () => ({
      topology: { nodes: [{}, {}] }, flights: [{}], pendingRoleTasks: [],
      memories: { notes: { staged: [{}] } },
    }),
  };
  const overview = await page(api, 'overview', [{ id: 'local' }]);
  assert.match(overview.text, /Map nodes 2 Recorded flights 1 Pending role tasks 0 Staged proposals 1/);
  assert.match(overview.text, /Staged memory proposals · 1/);
  assert.ok(overview.links.includes('#flights?org=local'));
});

test('sample reads fresh process counters and health without replacing scale edits', async () => {
  const node = { id: 'metrics', uptimeSeconds: 20, processors: 1, cpuSeconds: 1 };
  const requests = [];
  const api = {
    info: { mode: 'control', node },
    has: cap => ['scale', 'health'].includes(cap),
    get: async (path, signal) => {
      requests.push(path);
      signal.throwIfAborted();
      if (path === '/mission/scale') return { replicas: 3 };
      return { node: { ...node, uptimeSeconds: 30, cpuSeconds: 5 } };
    },
    health: async () => ({ ok: true, ingress: { inflight: requests.length } }),
  };
  const root = await page(api, 'cluster');
  const scale = root.children.at(-1);
  const input = scale.children[1].children[0].children[1];
  input.value = '8';
  await root.update([{ eventType: 'sample' }]);
  assert.deepEqual(requests, ['/mission/scale', '/mission/discovery']);
  assert.match(root.text, /40\.0%/);
  assert.match(root.text, /In flight 2/);
  assert.equal(root.children.at(-1), scale);
  assert.equal(input.value, '8');
  root.controller.abort();
  await root.update([{ eventType: 'resync' }]);
  assert.equal(requests.length, 2);
});

test('overview updates flight activity and staged counts locally; resync replaces the baseline', async () => {
  let snapshots = 0;
  const api = {
    info: { mode: 'visualizer' },
    has: cap => ['bootstrap', 'flights', 'memories'].includes(cap),
    get: async () => ({ node: {} }),
    snapshot: async () => {
      snapshots++;
      return { flights: [], pendingApprovals: [], memories: { Notes: { staged: [] } } };
    },
  };
  const root = await page(api, 'overview', [{ id: 'local' }]);
  const fleet = root.children[2].children[0];
  const turn = { eventType: 'flight', payload: { data: { eventKind: 'ACTOR_TURN', principal: 'Shop[2]' } } };
  assert.equal(await root.update([turn, { eventType: 'packet' }, { ...turn, orgId: 'other' },
    { eventType: 'flight', payload: { data: { eventKind: 'CONTRACT_VIOLATION' } } },
    { eventType: 'memory_state', payload: { data: { storeName: 'Notes', staged: [{}] } } },
  ]), true);
  assert.equal(snapshots, 1);
  assert.match(root.text, /Recorded flights 2/);
  assert.match(root.text, /Failure events · 1 Actor turns Shop · 1/);
  assert.match(root.text, /Staged memory proposals · 1/);
  await root.update([{ eventType: 'resync' }]);
  assert.equal(snapshots, 2);
  assert.match(root.text, /Recorded flights 0/);
  assert.doesNotMatch(root.text, /Shop · 1/);
  assert.equal(root.children[2].children[0], fleet);
});

test('cluster shows plugin status and declared dependencies from discovery', async () => {
  const plugins = [{ id: 'store', version: '1.0', source: 'installed', state: 'active',
    health: 'degraded', registrationMs: 2, startupMs: 4, exports: ['memory:vector'], dependencies: ['model:test'] }];
  const root = await page({ info: { mode: 'appliance', plugins }, has: () => false }, 'cluster');
  assert.match(root.text, /store 1.0 installed active degraded 2 ms 4 ms memory:vector model:test/);
});
