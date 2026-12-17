import assert from 'node:assert/strict';
import test from 'node:test';
import { connect } from '../../src/mission-control/api.js';
import { renderInbox } from '../../src/mission-control/inbox.js';

class Element {
  constructor(tag) { this.tag = this.tagName = tag; }
  children = [];
  append(...children) {
    for (const child of children) this.insertBefore(child, null);
  }
  insertBefore(child, before) {
    if (child instanceof Element) {
      child.remove();
      child.parent = this;
    }
    this.children.splice(before ? this.children.indexOf(before) : this.children.length, 0, child);
  }
  replaceChildren(...children) { this.children = []; this.append(...children); }
  remove() {
    if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1);
    this.parent = null;
  }
  isEqualNode(node) { return node?.tag === this.tag && node.text === this.text; }
  setAttribute(key, value) { this[key] = value; }
  focus() {}
  get text() { return this.textContent ?? this.children.map(child => child.text ?? child).join(' '); }
  querySelector(tag) { return this.querySelectorAll(tag)[0]; }
  querySelectorAll(tag) {
    return this.children.flatMap(child => child instanceof Element
      ? [...(child.tag === tag ? [child] : []), ...child.querySelectorAll(tag)] : []);
  }
  button(label) { return this.querySelectorAll('button').find(node => node.text === label); }
}
globalThis.document = { createElement: tag => new Element(tag) };

async function page(t, mode, capabilities, routes, action) {
  const writes = [], reads = [];
  const root = new Element('div');
  t.mock.method(globalThis, 'fetch', async (path, { method, body }) => {
    if (path === '/mission/discovery') return Response.json({ protocolVersion: 1, mode, capabilities });
    if (method === 'POST') {
      writes.push([path, JSON.parse(body)]);
      if (action) return action;
      return Response.json({ resolved: true, ok: true, promoted: 1 });
    }
    assert.ok(Object.hasOwn(routes, path), `Unexpected read: ${path}`);
    reads.push(path);
    return routes[path] instanceof Response ? routes[path] : Response.json(routes[path]);
  });
  const confirmAction = t.mock.fn(async () => true);
  const refresh = t.mock.fn();
  const orgs = [{ id: 'shop' }, { id: 'west' }];
  const controller = new AbortController();
  const { signal } = controller;
  const update = await renderInbox({ api: await connect(signal), root, orgs, org: orgs[0], signal,
    params: new URLSearchParams(), confirmAction, refresh, notify() {} });
  return { root, writes, reads, refresh, update, controller, confirmAction };
}

test('deferred responses use the selected org and task, not the flight or another org', async t => {
  const request = { taskId: 'r 8', correlationId: 'c&x', actorName: 'Buyer', roleName: 'Manager',
    actorStateSnapshot: { note: '<img>' } };
  const { root, writes, refresh } = await page(t, 'control', ['roleTasks', 'flights'], {
    '/v1/orgs/shop/flights': [],
    '/v1/orgs/shop/role-tasks/pending': { mode: 'deferred', interactive: false, pending: [request] },
    '/v1/role-tasks/pending': { pending: [{ orgId: 'shop' }, { orgId: 'west' }] },
  });
  assert.match(root.text, /Buyer Manager.*<img>/s);
  assert.deepEqual(root.querySelectorAll('a').map(a => a.href), ['#flights?org=shop&correlation=c%26x', '#inbox?org=west']);
  await root.button('Reject').onclick();
  assert.deepEqual(writes, [['/v1/orgs/shop/role-tasks/r%208/respond', { response: { approved: false } }]]);
  assert.equal(refresh.mock.callCount(), 0);
});

test('curation binds the action to the displayed proposal, not just its position', async t => {
  const staged = [{ proposedBy: 'A', entry: 8 }, { proposedBy: 'B', entry: 9 }];
  const { root, writes } = await page(t, 'visualizer', ['bootstrap', 'memories'], {
    '/api/bootstrap': { memories: { Ledger: { staged, conditionalCuration: true }, Other: { staged } } },
  });
  staged.shift();
  assert.equal(root.querySelectorAll('button').filter(b => b.text === 'Discard').length, 2);
  await root.querySelectorAll('button').filter(b => b.text === 'Discard')[1].onclick();
  assert.deepEqual(writes, [['/api/memory/Ledger/curate', { index: 1, action: 'discard',
    expectedProposal: { proposedBy: 'B', entry: 9 } }]]);
});

test('durable actions require confirmation and only target queued or dead envelopes', async t => {
  const entries = ['failed', 'completed', 'queued', 'dead'].map((status, i) => ({ status, envelopeId: `id ${i}` }));
  const { root, writes, confirmAction } = await page(t, 'appliance', ['inbox'], {
    '/v1/inbox?limit=25': { entries, nextCursor: 'a&b' },
  });
  assert.deepEqual(root.querySelectorAll('button').map(b => b.text), ['Cancel', 'Requeue']);
  assert.equal(root.querySelectorAll('a')[0].href, '#inbox?org=shop&cursor=a%26b');
  confirmAction.mock.mockImplementationOnce(async () => false);
  await root.button('Cancel').onclick();
  assert.deepEqual(writes, []);
  assert.equal(confirmAction.mock.calls[0].arguments[0].action, 'Cancel delivery');
  await root.button('Requeue').onclick();
  assert.deepEqual(writes, [['/v1/inbox/id%203/requeue', {}]]);
});

test('admin denial leaves webhook tasks visible but not actionable', async t => {
  const { root } = await page(t, 'appliance', ['roleTasks', 'inbox'], {
    '/v1/role-tasks/pending': { mode: 'webhook', pending: [{ taskId: 'r' }] },
    '/v1/inbox?limit=25': Response.json({ error: 'Admin required' }, { status: 403 }),
  });
  assert.match(root.text, /Awaiting webhook response/);
  assert.match(root.text, /HTTP 403: Admin required/);
  assert.ok(!root.button('Approve') && !root.button('Reject'));
});

test('role task batches refresh only their organization and preserve open requests', async t => {
  const local = '/v1/orgs/shop/role-tasks/pending';
  const aggregate = '/v1/role-tasks/pending';
  const routes = {
    [local]: { pending: [{ taskId: 'existing' }] },
    [aggregate]: { pending: [] },
  };
  const { root, reads, update, controller } = await page(t, 'control', ['roleTasks'], routes);
  const details = root.querySelector('details');
  details.open = true;
  const button = root.button('Approve');
  reads.length = 0;
  routes[aggregate].pending.push({ orgId: 'west' });
  await update([{ eventType: 'role_task_pending', orgId: 'west' }, { eventType: 'packet' }]);
  assert.deepEqual(reads, [aggregate]);
  assert.match(root.text, /west · 1 pending/);
  routes[local].pending.unshift({ taskId: 'new' });
  const event = { eventType: 'role_task_pending', orgId: 'shop' };
  await update([event, event]);
  assert.deepEqual(reads, [aggregate, local]);
  assert.match(root.text, /new/);
  assert.equal(root.querySelector('details'), details);
  assert.ok(details.open);
  assert.equal(root.button('Approve'), button);
  controller.abort();
  await update([{ eventType: 'resync' }]);
  assert.equal(reads.length, 2);
});

test('large role task queues page summaries, filter by role and submit only the inspected task', async t => {
  const pending = Array.from({ length: 5000 }, (_, i) => ({
    taskId: `request-${i}`, actorName: `Actor ${i}`, roleName: i % 2 ? 'Finance' : 'Operations',
    actorStateSnapshot: { reference: `state-${i}` },
  }));
  pending[4999].expiresAt = new Date(Date.now() + 600000).toISOString();
  const path = '/api/role-tasks/pending';
  const { root, writes, reads, update } = await page(t, 'visualizer', ['bootstrap', 'roleTaskQueue', 'roleTasks'], {
    [path]: { pending },
  });
  const choices = () => root.querySelectorAll('button').filter(node => node.className === 'approval-choice');
  assert.equal(choices().length, 25);
  assert.equal(root.querySelectorAll('pre').length, 1);
  assert.match(root.text, /5000 · 1 due within 1h/);
  assert.match(root.querySelector('article').text, /state-4999/);
  root.button('Next').onclick();
  assert.match(root.text, /26–50 of 5000/);
  const role = root.querySelector('select');
  role.value = 'Finance';
  role.onchange();
  assert.equal(choices().length, 25);
  assert.ok(choices().every(choice => choice.text.includes('Finance')));
  const search = root.querySelector('input');
  search.value = 'request-123';
  search.oninput();
  choices().find(choice => choice.text.includes('request-1235')).onclick();
  await update([{ eventType: 'role_task_pending' }]);
  assert.match(root.querySelector('article').text, /state-1235/);
  await root.button('Approve').onclick();
  assert.deepEqual(writes, [['/api/role-tasks/request-1235/respond', { response: { approved: true } }]]);
  assert.deepEqual(reads, [path, path, path]);
});

test('a task expiring during confirmation cannot be submitted', async t => {
  t.mock.timers.enable({ apis: ['Date'], now: Date.now() });
  const { root, writes, confirmAction } = await page(t, 'appliance', ['roleTasks'], {
    '/v1/role-tasks/pending': { pending: [{ taskId: 'soon', expiresAt: new Date(Date.now() + 100).toISOString() }] },
  });
  confirmAction.mock.mockImplementationOnce(async () => { t.mock.timers.tick(200); return true; });
  await root.button('Approve').onclick();
  assert.match(root.text, /Approve failed: Expired/);
  assert.deepEqual(writes, []);
});

test('store snapshots update proposal identity without fetching; queue changes keep open envelopes', async t => {
  const envelope = { envelopeId: 'e', status: 'queued', attempts: 0 };
  const queue = '/v1/inbox?limit=25';
  const routes = {
    '/api/bootstrap': { memories: { Journal: { staged: [], conditionalCuration: true } } },
    [queue]: { entries: [envelope] },
  };
  const { root, reads, update } = await page(t, 'appliance', ['bootstrap', 'memories', 'inbox'], routes);
  const details = root.querySelector('details');
  details.open = true;
  reads.length = 0;
  await update([{ eventType: 'memory_state', payload: { data: {
    store: 'Journal', staged: [{ proposedBy: 'Collector', entry: 'fresh' }],
  } } }]);
  assert.match(root.text, /Collector.*fresh/s);
  assert.deepEqual(reads, []);
  envelope.status = 'dead';
  await update([{ eventType: 'ingress_queue' }, { eventType: 'ingress_queue' }]);
  assert.deepEqual(reads, [queue]);
  assert.equal(root.querySelector('details'), details);
  assert.ok(details.open);
  assert.ok(root.button('Requeue'));
  assert.ok(!root.button('Cancel'));
  await update([{ eventType: 'resync' }]);
  assert.doesNotMatch(root.text, /Collector/);
  assert.equal(root.querySelector('details'), details);
});

test('events during a response wait for the action and reconcile once', async t => {
  const pending = [{ taskId: 'draft' }];
  let finish;
  const action = new Promise(resolve => { finish = resolve; });
  const { root, reads, update } = await page(t, 'appliance', ['roleTasks'], {
    '/v1/role-tasks/pending': { pending },
  }, action);
  const button = root.button('Approve');
  const submit = button.onclick();
  pending.length = 0;
  await update([{ eventType: 'role_task_resolved' }]);
  assert.equal(root.button('Approve'), button);
  assert.equal(button.disabled, true);
  finish(Response.json({ resolved: true }));
  await submit;
  assert.equal(reads.length, 2);
  assert.match(root.text, /No role tasks waiting/);
});

test('multiple-choice enum and open-ended role tasks render schema-driven controls', async t => {
  const enumTask = {
    taskId: 'enum-1', taskName: 'SelectRoute', roleName: 'OpsLead', actorName: 'Router',
    schema: {
      prompt: 'Choose incident routing',
      responseFields: [{ name: 'route', type: 'RouteChoice', optional: false, options: ['Rollback', 'Failover', 'Monitor'] }],
    },
  };
  const { root: enumRoot, writes: enumWrites } = await page(t, 'appliance', ['roleTasks'], {
    '/v1/role-tasks/pending': { pending: [enumTask] },
  });
  assert.match(enumRoot.text, /Choose incident routing/);
  await enumRoot.button('Failover').onclick();
  assert.deepEqual(enumWrites, [['/v1/role-tasks/enum-1/respond', { response: { route: 'Failover' } }]]);

  const openTask = {
    taskId: 'open-1', taskName: 'ClarifyScope', roleName: 'ProductOwner', actorName: 'Planner',
    schema: {
      prompt: 'Explain desired launch region and priority',
      responseFields: [
        { name: 'answer', type: 'Str', optional: false },
        { name: 'priority', type: 'Int', optional: true, defaultValue: 2 },
      ],
    },
  };
  const { root: openRoot, writes: openWrites } = await page(t, 'appliance', ['roleTasks'], {
    '/v1/role-tasks/pending': { pending: [openTask] },
  });
  const textarea = openRoot.querySelector('textarea');
  textarea.value = 'Launch EU first with canary';
  await openRoot.button('Submit response').onclick();
  assert.deepEqual(openWrites, [['/v1/role-tasks/open-1/respond', { response: { answer: 'Launch EU first with canary', priority: 2 } }]]);
});
