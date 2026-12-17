import assert from 'node:assert/strict';
import test from 'node:test';
import { render } from '../../src/mission-control/fleet.js';

class Element {
  constructor(tag) { this.tag = tag; }
  children = [];
  append(...nodes) { this.children.push(...nodes); }
  setAttribute(name, value) { this[name] = String(value); }
  click() { this.onclick?.(); }
  get text() { return this.children.map(node => node.text ?? node).join(' '); }
  all(tag) { return [this, ...this.children.flatMap(node => node.all?.(tag) ?? [])].filter(node => node.tag === tag); }
}
globalThis.document = { createElement: tag => new Element(tag), createElementNS: (_, tag) => new Element(tag) };

async function page(api, extra = {}) {
  const root = new Element('main');
  await render({ root, api, signal: new AbortController().signal, ...extra });
  return root;
}

test('gateway probes only allowed resources, isolates errors and links directly to native hosts', async t => {
  const sources = ['east', 'offline', 'visual', 'single'].map(id => ({ id, name: id, url: `https://${id}.test` }));
  const discovery = (mode, ...capabilities) => ({ protocolVersion: 1, mode, capabilities });
  const routes = {
    '/sources/east/mission/discovery': discovery('control', 'health', 'ring', 'orgs', 'bootstrap'),
    '/sources/east/healthz': { ok: true, ingress: { inflight: 9, maxInflight: 8 } },
    '/sources/east/ring': null,
    '/sources/east/v1/orgs': { orgs: [{ orgId: 'cart', orgName: 'Cart', orgVersion: '1.2', status: 'paused' }] },
    '/sources/offline/mission/discovery': null,
    '/sources/visual/mission/discovery': discovery('visualizer', 'bootstrap'),
    '/sources/single/mission/discovery': discovery('appliance', 'health'),
    '/sources/single/healthz': { ok: true, org: 'Cart', version: '2.0' },
  };
  const calls = [];
  t.mock.method(globalThis, 'fetch', async (path, { method }) => {
    calls.push(`${method} ${path}`);
    return routes[path] ? Response.json(routes[path]) : new Response('private detail', { status: 502 });
  });
  const root = await page({ has: cap => cap === 'fleet', get: async path => {
    assert.equal(path, '/mission/fleet');
    return { sources };
  } });
  assert.deepEqual(calls.sort(), Object.keys(routes).map(path => `GET ${path}`).sort());
  assert.match(root.text, /east Degraded .*Ring unavailable/);
  assert.match(root.text, /offline Unreachable/);
  assert.match(root.text, /visual Discovered/);
  assert.match(root.text, /single Healthy/);
  assert.match(root.text, /Cart east paused 1\.2 Cart single — 2\.0/);
  assert.doesNotMatch(root.text, /private detail|Ingress at capacity/);
  assert.deepEqual(root.all('a').map(link => link.href), sources.map(({ url }) => url + '/mission'));
  assert.equal(root.all('form').length, 0);
});

test('session trends use scoped counter deltas, reset on restart and export bounded numeric data only', async t => {
  const node = { id: 'private-node', uptimeSeconds: 0, cpuSeconds: 0, processors: 2, workingSetBytes: 1048576 };
  const api = { info: { mode: 'appliance', node }, has: cap => cap === 'health',
    health: async () => ({ ok: true, org: 'private-org', ingress: { inflight: 4, maxInflight: 4, inbox: { dead: 1 } } }) };
  assert.match((await page(api)).text, /Process CPU — Working set 1\.0 MiB/);
  const tick = () => { node.uptimeSeconds += 10; node.cpuSeconds += 18; return page(api); };
  let root = await tick();
  assert.match(root.text, /Ingress at capacity Dead letters: 1 Process CPU ≥ 90%/);
  assert.match(root.text, /Process CPU 90\.0%/);
  node.id = 'other-node';
  assert.match((await tick()).text, /Process CPU —/);
  for (let index = 0; index < 65; index++) root = await tick();
  let file;
  t.mock.method(URL, 'createObjectURL', blob => { file = blob; return 'blob:test'; });
  root.all('button').find(button => button.text === 'Export metrics').click();
  const points = JSON.parse(await file.text());
  assert.equal(points.length, 60);
  assert.equal(points.at(-1).cpuPercent, 90);
  assert.ok(points.every(point => Object.values(point).every(Number.isFinite)));
  node.uptimeSeconds = 0;
  node.cpuSeconds = 0;
  assert.match((await tick()).text, /Process CPU — .*1 sample ·/);
});

test('local hosts accept existing same-origin prefixes only; removal stops probing', async t => {
  const api = { info: { mode: 'visualizer' }, has: cap => cap === 'bootstrap' };
  const calls = [];
  t.mock.method(globalThis, 'fetch', async path => {
    calls.push(path);
    return Response.json({ protocolVersion: 1, mode: 'visualizer', capabilities: ['bootstrap'] });
  });
  let refreshed = 0;
  const extra = { refresh: () => refreshed++ };
  const root = await page(api, extra);
  const add = value => {
    root.all('input')[0].value = value;
    root.all('form')[0].onsubmit({ preventDefault() {} });
  };
  for (const value of ['//host', 'https://host', '/a/../b', '/a%2Fb', '/a\\b', '/a?x', '/a#b', '/', 'relative']) add(value);
  assert.equal(refreshed, 0);
  add('/proxies/west/');
  assert.equal(refreshed, 1);
  const next = await page(api, extra);
  assert.match(next.text, /Local host Discovered/);
  next.all('button').find(button => button.text === 'Remove').click();
  await page(api, extra);
  assert.deepEqual(calls, ['/proxies/west/mission/discovery']);
});
