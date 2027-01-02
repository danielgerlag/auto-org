import assert from 'node:assert/strict';
import test from 'node:test';
import { connect } from '../../src/mission-control/api.js';

function host(t, mode, capabilities, routes = {}, discovery = {}) {
    const calls = [];
    const info = { protocolVersion: 1, runtime: 'dotnet', cluster: 'none', node: { id: 'n' },
        mode, capabilities, ...discovery };
    t.mock.method(globalThis, 'fetch', async (url, options) => {
        assert.equal(options.mode, 'same-origin');
        assert.equal(options.redirect, 'error');
        const key = `${options.method} ${url}`;
        calls.push([key, options.body && JSON.parse(options.body)]);
        if (url.endsWith('/mission/discovery')) return Response.json(info);
        assert.ok(Object.hasOwn(routes, key), `Unexpected request: ${key}`);
        const result = routes[key];
        if (typeof result === 'function') return result(options);
        return Response.json(result);
    });
    return calls;
}

test('visualizer uses bootstrap and the singular memory and respond endpoints', async t => {
    const bootstrap = {
        topology: { orgName: 'Shop', version: '1', nodes: [], edges: [] },
        bundle: { lawSha256: 'law', contractSha256: 'contract' },
        actorStates: { Seller: { a: { count: 1 } } }, flights: [{ id: 'f' }],
        memories: { Ledger: { staged: [] } }, pendingRoleTasks: [{ taskId: 'req' }],
        scenarios: [{ id: 'order' }], interactiveRoleTasks: true,
    };
    const calls = host(t, 'visualizer', ['bootstrap', 'roleTasks', 'memories', 'state', 'flights'], {
        'GET /api/bootstrap': bootstrap,
        'POST /api/role-tasks/a%20b/respond': { resolved: true },
        'POST /api/memory/Ledger/curate': { promoted: 0 },
    }, { runtime: 'Python' });
    const { signal } = new AbortController();
    const api = await connect(signal);
    assert.equal(api.info.runtime, 'Python');
    assert.deepEqual(await api.orgs(signal), [{ id: 'local', name: 'Shop', version: '1',
        lawSha256: 'law', contractSha256: 'contract', generation: null, status: null }]);
    assert.deepEqual(await api.snapshot('local', signal), bootstrap);
    assert.equal(calls.length, 2);
    await api.respondRoleTask('local', 'a b', { approved: false });
    const expectedProposal = { proposedBy: 'Seller', entry: 'note' };
    await api.curate('local', 'Ledger', 0, 'discard', expectedProposal);
    assert.deepEqual(calls.slice(-2), [
        ['POST /api/role-tasks/a%20b/respond', { response: { approved: false } }],
        ['POST /api/memory/Ledger/curate', { index: 0, action: 'discard', expectedProposal }],
    ]);
});

test('embedded appliance uses bootstrap for state but REST for deferred role tasks and curation', async t => {
    host(t, 'appliance', ['bootstrap', 'roleTasks', 'memories', 'state'], {
        'GET /api/bootstrap': { actorStates: { Buyer: {} }, pendingRoleTasks: [] },
        'GET /v1/role-tasks/pending': { mode: 'deferred', total: 2, pending: [{ taskId: 'deferred' }] },
        'GET /v1/role-tasks/pending?limit=500&offset=1': { pending: [{ taskId: 'second' }] },
        'POST /v1/memories/Notes/curate': { promoted: 1 },
    });
    const api = await connect();
    const data = await api.snapshot('local');
    assert.deepEqual(data.actorStates, { Buyer: {} });
    assert.deepEqual(data.pendingRoleTasks, [{ taskId: 'deferred' }, { taskId: 'second' }]);
    assert.equal((await api.curate('local', 'Notes', 0, 'promote', { proposedBy: 'A', entry: 'note' })).promoted, 1);
});

test('control scopes requests under the prefix and supplements topology with deferred tasks and stores', async t => {
    const org = { orgId: 'shop-1', orgName: 'Shop', orgVersion: '2', status: 'paused', generation: 3,
        lawSha256: 'l', contractSha256: 'c' };
    const topology = { nodes: [{ kind: 'actor', id: 'Worker' },
        { kind: 'memory', id: 'Journal', metadata: { classification: 'internal' } }] };
    const routes = {
        'GET /west/v1/orgs': { orgs: [org] },
        'GET /west/api/orgs/shop-1/topology': { topology, pendingRoleTasks: [], flights: [1] },
        'GET /west/v1/orgs/shop-1/role-tasks/pending': { mode: 'deferred', pending: [{ taskId: 'r' }] },
        'GET /west/v1/orgs/shop-1/memories/Journal': { staged: [{ entry: 5 }], canonical: [] },
        'POST /west/v1/orgs/shop-1/role-tasks/r/respond': { resolved: true },
        'POST /west/v1/orgs/shop-1/memories/Journal/curate': { promoted: 1 },
    };
    const calls = host(t, 'control', ['orgs', 'topology', 'roleTasks', 'memories', 'flights'], routes);
    const api = await connect(undefined, '/west/');
    assert.equal(calls[0][0], 'GET /west/mission/discovery');
    assert.deepEqual(await api.orgs(), [{ id: 'shop-1', name: 'Shop', version: '2', status: 'paused',
        generation: 3, lawSha256: 'l', contractSha256: 'c' }]);
    assert.equal(api.path('shop-1', 'inbox?limit=10'), '/v1/orgs/shop-1/inbox?limit=10');
    const snap = await api.snapshot('shop-1');
    assert.deepEqual(snap.flights, [1]);
    assert.deepEqual(snap.pendingRoleTasks, [{ taskId: 'r' }]);
    assert.deepEqual(snap.memories.Journal, { classification: 'internal', staged: [{ entry: 5 }], canonical: [] });
    assert.equal((await api.respondRoleTask('shop-1', 'r', { approved: true })).resolved, true);
    assert.equal((await api.curate('shop-1', 'Journal', 1, 'promote', { proposedBy: 'B', entry: 'note' })).promoted, 1);
});

test('Orleans does not probe unavailable aggregate state, flights or bootstrap', async t => {
    host(t, 'appliance', ['health', 'ring', 'roleTasks', 'memories'], {
        'GET /healthz': { org: 'Shop', version: '1', lawSha256: 'l' },
        'GET /ring': { peers: ['a'] },
        'GET /v1/role-tasks/pending': { pending: [], mode: 'deferred', interactive: false },
        'POST /v1/role-tasks/r/respond': { applied: true },
    }, { cluster: 'orleans' });
    const api = await connect();
    const [org] = await api.orgs();
    assert.equal(org.name, 'Shop');
    assert.equal(org.lawSha256, 'l');
    assert.deepEqual(await api.ring(), { peers: ['a'] });
    assert.deepEqual(await api.snapshot(org.id), { topology: null, bundle: {}, actorStates: {}, memories: {},
        pendingRoleTasks: [], flights: [], interactiveRoleTasks: false, roleTaskMode: 'deferred' });
    assert.equal((await api.respondRoleTask(org.id, 'r', { approved: true })).applied, true);
});

test('REST fallback reads only advertised resources and rejects unsupported operations', async t => {
    host(t, 'appliance', ['state', 'flights'], {
        'GET /v1/state': { Seller: {} }, 'GET /v1/flights': [1],
    });
    const api = await connect();
    const data = await api.snapshot('local');
    assert.deepEqual(data.actorStates, { Seller: {} });
    assert.deepEqual(data.flights, [1]);
    await assert.rejects(api.health(), /Unsupported capability/);
    await assert.rejects(api.respondRoleTask('local', 'r', { approved: false }), /Unsupported capability/);
});

test('invalid origins, traversal, bad scopes and ambiguous writes never reach fetch', async t => {
    const calls = host(t, 'control', ['roleTasks', 'memories']);
    const api = await connect();
    for (const path of ['https://example.org', '//host/a', '/\\host/a', '/a/..', '/%2e%2e/b', '/%2f/a']) {
        await assert.rejects(connect(undefined, path), TypeError);
        await assert.rejects(api.get(path), TypeError);
    }
    for (const id of ['', null, 'other/id', '..', '_org', 'x'.repeat(65)]) {
        assert.throws(() => api.path(id, 'state'), TypeError);
        await assert.rejects(api.snapshot(id), TypeError);
    }
    assert.throws(() => api.path('x', '../y'), TypeError);
    await assert.rejects(api.respondRoleTask('x', '..', { approved: false }), TypeError);
    await assert.rejects(api.respondRoleTask('x', 'r', 'false'), TypeError);
    for (const index of [null, undefined, -1, 1.5, 2147483648]) {
        await assert.rejects(api.curate('x', 'Journal', index, 'discard'), TypeError);
    }
    await assert.rejects(api.curate('x', 'Journal', 0, 'unknown'), TypeError);
    assert.equal(calls.length, 1);
});

test('HTTP failures preserve status and message without retrying writes', async t => {
    const calls = host(t, 'appliance', ['roleTasks'], {
        'POST /v1/role-tasks/r/respond': () => Response.json({ error: 'Unavailable' }, { status: 503 }),
    });
    const api = await connect();
    await assert.rejects(api.respondRoleTask('local', 'r', { approved: true }), { status: 503, message: /Unavailable/ });
    assert.equal(calls.length, 2);
});

test('cancellation reaches in-flight reads and prevents pre-aborted writes', async t => {
    const calls = host(t, 'visualizer', ['bootstrap', 'roleTasks'], {
        'GET /api/bootstrap': ({ signal }) => new Promise((_, reject) =>
            signal.addEventListener('abort', () => reject(signal.reason), { once: true })),
    });
    const api = await connect();
    const controller = new AbortController();
    const read = api.snapshot('local', controller.signal);
    controller.abort();
    await assert.rejects(read, { name: 'AbortError' });
    await assert.rejects(api.respondRoleTask('local', 'r', { approved: false }, controller.signal), { name: 'AbortError' });
    assert.equal(calls.length, 2);
});

test('rejects incompatible discovery before using endpoints', async t => {
    host(t, 'control', ['orgs'], {}, { protocolVersion: 2 });
    await assert.rejects(connect(), /Unsupported mission discovery/);
});

test('a supplied transport replaces fetch for every request and keeps error handling', async t => {
    t.mock.method(globalThis, 'fetch', () => assert.fail('fetch must not be used'));
    const reply = (status, body) => ({ ok: status === 200, status, statusText: '', text: async () => JSON.stringify(body) });
    const calls = [];
    const api = await connect(undefined, '/west', async (url, { method, signal }) => {
        calls.push([method, url, signal]);
        if (url.endsWith('/mission/discovery')) return reply(200, { protocolVersion: 1, mode: 'control', capabilities: ['orgs', 'telemetry'] });
        if (url.endsWith('/v1/orgs')) return reply(200, { orgs: [{ orgId: 'shop', orgName: 'Shop' }] });
        if (url.includes('/files?')) return reply(200, 'content');
        return reply(404, { error: 'Not found' });
    });
    const { signal } = new AbortController();
    assert.equal((await api.orgs(signal))[0].name, 'Shop');
    await assert.rejects(api.telemetry('shop', signal), { status: 404, message: 'HTTP 404: Not found' });
    assert.equal(await api.readSandboxFileText('shop', 'Coder', 'run', 'a.txt', signal), '"content"');
    assert.deepEqual(calls.slice(1, 3), [['GET', '/west/v1/orgs', signal], ['GET', '/west/v1/orgs/shop/telemetry', signal]]);
});

test('an action the owner must confirm opens the approval page instead of looking done', async t => {
    const consentUrl = 'http://localhost:4711/owner/open?ticket=t&next=%2Fowner%2Fapprovals';
    host(t, 'control', ['orgs', 'lifecycle', 'roleTasks'], {
        'POST /v1/orgs/desk/resume': () => Response.json({ ok: false, status: 'consent_required', error: 'The owner must approve this.', consentUrl }, { status: 202 }),
        'POST /v1/orgs/desk/role-tasks/t1/respond': () => Response.json({ resolved: false, error: 'Only the owner can answer this.', consentUrl }, { status: 403 }),
    });
    const opened = [];
    globalThis.location = { assign: url => opened.push(url) };
    t.after(() => { delete globalThis.location; });
    const { signal } = new AbortController();
    const api = await connect(signal);
    await assert.rejects(api.post('/v1/orgs/desk/resume', {}, signal), /owner must approve/);
    await assert.rejects(api.respondRoleTask('desk', 't1', { approved: true }, signal), /Only the owner/);
    assert.deepEqual(opened, [consentUrl, consentUrl]);
});
