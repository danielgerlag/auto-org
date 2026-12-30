// An organization is told by another app's MCP server, through the MCP Events extension or a resource that changes, with every AI app closed.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { join } from 'node:path';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { tellingService } from './fakes.mjs';
import { closeBrowser, connect, filesWith, fixture, machine, owner, root, sink, sleep, until } from './harness.mjs';

const source = fixture('watcher.aorg'), org = 'watcher', every = 250;
let on, ai, user, log, service, closers, enrolled;

beforeEach(async () => {
  on = machine();
  on.env.AORG_EVENTS_INTERVAL_MS = String(every);
  [log, service, enrolled] = [await sink(), await tellingService(), false];
  ai = await connect(on);
  user = await owner(on);
  closers = [async () => log.close(), async () => service.close(), ai.close, user.close];
});
afterEach(async () => {
  for (const close of closers.reverse()) await close().catch(() => {});
  await on.dispose();
});
after(closeBrowser);

const toToml = values => Object.entries(values).filter(([, value]) => value !== undefined).map(([key, value]) => `${key} = ${JSON.stringify(value)}`).join('\n');
const bindings = values => `[tools.Log]\nbackend = "http"\nurl = "${log.url}"\n[events.told]\n${toToml({ message: 'Noticed', sender: 'Source', ...values })}\n`;
const told = (changes = {}) => {
  const { names } = service;
  return bindings({ url: service.url, event: names.event, 'map.item_id': `data.${names.id}`, 'map.title': `data.${names.title}`, ...changes });
};
const connectService = (extra = {}) => ai.call('connect_tool', { name: 'Service', url: service.url, ...extra });
// A call whose answer was lost in a crash is made again with the same key, so that a service can tell. That is one call.
const calls = op => [...new Map(log.requests.map(r => JSON.parse(r.body)).filter(r => r.op === op).map(r => [r.idempotencyKey, r.args])).values()];
const noted = () => calls('note').map(a => a.item_id);
// Each item has an actor of its own, and tool calls can overtake each other. What shows the order is the inbox, for one actor.
const toOne = () => ({ message: 'ReportChanged', 'map.item_id': undefined, 'map.title': undefined, 'map.text': `data.${service.names.id}`, 'map.previous': `data.${service.names.title}` });
const stored = () => {
  const folder = join(on.home, 'actors', '_inbox', 'entries');
  return (existsSync(folder) ? readdirSync(folder) : []).filter(f => f.endsWith('.json')).map(f => JSON.parse(readFileSync(join(folder, f), 'utf8')));
};
const read = () => stored().sort((a, b) => a.lane.seq - b.lane.seq).map(e => e.envelope.payload.text);
const state = async () => (await ai.call('show_org', { org_id: org })).data.events[0];
const act = async action => assert.equal((await on.http('POST', `/desktop/orgs/${org}/events/told/${action}`, {})).status, 200, action);
const saved = () => join(on.home, 'owner', 'events', readdirSync(join(on.home, 'owner', 'events'))[0]);

async function approve(link) {
  if (!enrolled) await user.enroll(link);
  enrolled = true;
  await user.decide(link);
}

async function goLive(toml) {
  await ai.call('create_org', { org_id: org, source, bindings: toml });
  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  await approve(proposal.data.consentUrl);
  return proposal;
}

async function listen(changes) {
  await connectService();
  const proposal = await goLive(told(changes));
  await until('it to listen', async () => (await state()).state === 'listening');
  return proposal;
}

/** The MCP project's own example server, so this isn't only tested against our reading of the specification. */
const reference = join(root, 'tests/desktop/node_modules/@modelcontextprotocol/server-everything/dist/index.js');
async function referenceOverHttp() {
  const port = await new Promise(done => { const probe = createServer().listen(0, '127.0.0.1', () => { const { port } = probe.address(); probe.close(() => done(port)); }); });
  const server = spawn(process.execPath, [reference, 'streamableHttp'], { env: { ...process.env, PORT: String(port) }, stdio: 'ignore' });
  closers.push(async () => server.kill());
  const url = `http://localhost:${port}/mcp`;
  await until('the reference server', () => fetch(url).then(() => true, () => false));
  return url;
}

describe('told by another app', () => {
  for (const over of ['http', 'a program'])
    test(`E2-01 the reference server tells about its events, over ${over}`, async () => {
      const target = over === 'http' ? { url: await referenceOverHttp() } : { command: process.execPath, args: [reference, 'stdio'] };
      const request = { name: 'Reference', ...target, listen_to: 'clock-tick' };
      const asked = await ai.call('connect_tool', request);
      if (target.command) await approve(asked.data.consentUrl);
      const { text } = target.command ? await ai.call('connect_tool', request) : asked;
      assert.match(text, /"data":\{"tick":"number","label":"text"\}/);
      assert.match(text, /event = "clock-tick"/);
      await goLive(bindings({ ...target, event: 'clock-tick', 'with.label': 'from the clock', 'map.item_id': 'data.tick', 'map.title': 'data.label' }));
      // Each tick has an actor of its own, so what they send can swap places. The order they arrive in is E2-16.
      const heard = () => [...new Set(noted().map(Number))].sort((a, b) => a - b);
      await until('two ticks', () => heard().length >= 2, 30_000);
      const ticks = heard();
      assert.equal(calls('note')[0].title, 'from the clock');
      assert.equal((await state()).problem, null);

      await on.kill();
      await sleep(6_000);
      await on.start();
      await until('the ones it missed', () => heard().at(-1) >= ticks.at(-1) + 2, 30_000);
      // The last ones can still be on their way.
      await until('all of them', () => heard().every((tick, i, all) => tick === all[0] + i), 10_000).catch(() => {});
      const all = heard();
      assert.deepEqual(all, all.map((_, i) => all[0] + i), 'none is missing');
      assert.equal((await state()).mayHaveMissedAt, null);
    });

  for (const mode of ['push', 'poll'])
    test(`E2-01 what happens reaches the organization once, by ${mode}, with every AI app closed`, async () => {
      service.delivery = [mode];
      service.tell('before');
      const proposal = await listen({ [`with.${service.names.filter}`]: 'open', ...toOne() });
      assert.ok(proposal.data.points.some(p => p.text.includes(`Is told about ${service.names.event} as it happens, without asking you, and sends each one to Reader`)));
      await ai.close();
      service.tell('one');
      service.tell('two');
      await until('both', () => read().length === 2);
      await sleep(every * 6);
      assert.deepEqual(read(), ['one', 'two'], 'in order, once, and nothing from before');
      assert.ok(service.asked(mode === 'push' ? 'events/stream' : 'events/poll').length > 0);
      assert.equal(service.asked(mode === 'push' ? 'events/poll' : 'events/stream').length, 0);
    });

  test('E2-02 after the connection drops, what happened meanwhile arrives in order', async () => {
    await listen(toOne());
    service.tell('first');
    await until('it', () => read().length === 1);
    service.trouble.status = 503;
    service.drop();
    for (const id of ['a', 'b', 'c']) service.tell(id);
    await until('the problem', async () => (await state()).state === 'problem');
    service.trouble = {};
    await until('all of them', () => read().length === 4, 30_000);
    assert.deepEqual(read(), ['first', 'a', 'b', 'c']);
    assert.equal((await state()).mayHaveMissedAt, null);
    assert.equal((await state()).problem, null);
  });

  test('E2-03 an event that is told twice is handled once, also after a crash before its place was written down', async () => {
    await listen();
    log.hold = true;
    service.tell('one');
    service.tell('one');
    service.tell('two');
    await until('both', () => noted().length === 2);
    await until('both to be stored', async () => (await state()).delivered === 2);
    await on.kill();
    log.release();
    const before = JSON.parse(readFileSync(saved(), 'utf8'));
    Object.assign(before.value ?? before, { cursor: 'at:0', heard: [] });
    writeFileSync(saved(), JSON.stringify(before));
    await on.start();
    await until('the repeats', async () => (await state()).delivered >= 4);
    await sleep(1_000);
    assert.equal(stored().length, 2, 'each event is stored once');
    assert.deepEqual(noted().sort(), ['one', 'two']);
  });

  test('E2-04 when the service lost some, it goes on and says so', async () => {
    await listen();
    service.tell('one');
    await until('it', () => noted().length === 1);
    [...service.streams][0].gap();
    await until('the notice', async () => (await state()).mayHaveMissedAt);
    assert.match((await ai.call('show_org', { org_id: org })).text, /It may have missed some\./);
    service.tell('two');
    await until('the next one', () => noted().length === 2);
  });

  test('E2-05 a long quiet time isn’t a gap', async () => {
    await listen();
    // What it was told so far is forgotten by the service, but the heartbeat already moved the place on.
    for (const id of ['x', 'y', 'z']) service.tell(id);
    await until('them', () => noted().length === 3);
    service.forget();
    await until('a heartbeat to be written down', () => readFileSync(saved(), 'utf8').includes('at:3'));
    await on.restart();
    await until('it to listen again', () => service.streams.size === 1);
    service.tell('after');
    await until('it', () => noted().length === 4);
    assert.equal((await state()).mayHaveMissedAt, null);
  });

  test('E2-06 an event that disappears or changes stops with a reason, and never becomes a wrong message', async () => {
    await listen();
    const { names } = service;
    [...service.streams][0].send('notifications/events/terminated', { error: { code: -32023, message: 'NotFound', data: { kind: 'event' } } });
    service.offers = false;
    await until('the reason', async () => /doesn't tell about/.test((await state()).problem));

    Object.assign(service, { offers: true, payloadSchema: { type: 'object', properties: { [names.id]: { type: 'string' }, renamed: { type: 'string' } }, additionalProperties: false } });
    service.tell('changed', { data: { [names.id]: 'changed', renamed: 'x' } });
    await until('the other reason', async () => {
      const current = await state();
      assert.equal(current.skipped.length, 0, "an event that changed isn't guessed at");
      return current.problem?.includes(`has no 'data.${names.title}'. It has: ${names.id}, renamed`);
    }, 30_000);
    assert.deepEqual(noted(), [], "an event that changed isn't guessed at");

    service.payloadSchema.properties[names.title] = { type: 'string' };
    await until('it to listen again', async () => (await state()).state === 'listening', 30_000);
    service.tell('back');
    await until('it', () => noted().includes('back'));
    assert.deepEqual((await state()).skipped.length, 1, 'the one that didn’t fit was skipped with a reason');
  });

  test('E2-07 a connection that is open but dead is replaced', async () => {
    await listen();
    service.trouble.silent = true;
    const before = service.asked('events/stream').length;
    const silentAt = Date.now();
    await until('a new connection', () => service.asked('events/stream').length > before || Date.now() - silentAt >= 30_000, 30_000);
    if (service.asked('events/stream').length === before) {
      assert.equal((await state()).state, 'listening');
      assert.equal(service.streams.size, 1);
    }
    assert.ok(service.asked('events/stream').length > before, "a dead connection is noticed");
    service.trouble = {};
    service.tell('after');
    await until('it', () => noted().length === 1, 30_000);
  });

  // The schema is from github.com/modelcontextprotocol/ext-events (Apache-2.0).
  test('E2-08 every message fits the extension’s own schema', async () => {
    const { default: Ajv } = await import('ajv/dist/2020.js');
    const ajv = new Ajv({ strict: false, validateFormats: false });
    ajv.addSchema(JSON.parse(readFileSync(join(root, 'tests/desktop/fixtures/mcp-events.schema.json'), 'utf8')), 'events');
    const kinds = { 'events/list': 'ListEventsRequest', 'events/poll': 'PollEventsRequest', 'events/stream': 'StreamEventsRequest' };
    await listen({ [`with.${service.names.filter}`]: 'open' });
    service.tell('one');
    await until('it', () => noted().length === 1);
    service.trouble.noPush = true;
    service.drop();
    await until('it to poll', () => service.asked('events/poll').length > 1, 30_000);
    for (const [method, kind] of Object.entries(kinds)) {
      const sent = service.asked(method);
      assert.ok(sent.length > 0, method);
      for (const { body } of sent) assert.ok(ajv.validate(`events#/$defs/${kind}`, body), `${JSON.stringify(body)}: ${ajv.errorsText()}`);
    }
    service.tell('two');
    await until('the next one, by polling', () => noted().length === 2);
  });

  test('E2-09 a server that doesn’t announce events is never asked about them', async () => {
    Object.assign(service, { announces: false });
    service.change('a');
    const { text } = await connectService({ listen_to: service.names.uri });
    assert.equal(service.asked('events/list').length, 0, "a server without events isn't asked");
    assert.doesNotMatch(text, /tells about/);
    await ai.call('create_org', { org_id: org, source, bindings: told() });
    assert.match((await ai.call('propose_change', { org_id: org, go_live: true }, { fails: true })).text, /It tells about nothing by itself\. Read a tool or resource on a timer instead/);
    assert.deepEqual(service.requests.filter(r => r.body.method.startsWith('events/')), [], "a server without events isn't asked");
  });

  for (const era of ['2026-07-28', '2025-11-25'])
    test(`E2-10 a resource that changes is read at once, and on its timer when the notice is lost: ${era}`, async () => {
      Object.assign(service, { era, announces: false });
      on.env.AORG_EVENTS_INTERVAL_MS = '6000';
      await on.restart();
      await connectService();
      const { names } = service;
      await goLive(bindings({ url: service.url, resource: names.uri, id: names.id, 'map.item_id': names.id, 'map.title': names.title }));
      await until('it to wait for changes', () => service.streams.size > 0 && service.readings > 0);
      await sleep(1_500);
      const [readings, changed] = [service.readings, Date.now()];
      service.change('told');
      await until('it', () => noted().includes('told'));
      assert.ok(Date.now() - changed < 4_000, 'it didn’t wait for the timer');
      assert.ok(service.readings <= readings + 2, 'one change is one reading');
      service.trouble.lost = true;
      service.subscribed = false;
      service.change('told', 'not-told');
      await until('the timer', () => noted().includes('not-told'), 20_000);
      assert.deepEqual(noted(), ['told', 'not-told']);
    });

  test('E2-11 pausing ends the connection, and starting again goes on where it was', async () => {
    await listen();
    service.tell('one');
    await until('it', () => noted().length === 1);
    await act('pause');
    const pausedAt = Date.now();
    await until('the connection to end', () => service.streams.size === 0 || Date.now() - pausedAt >= 3_000, 3_000);
    assert.equal((await state()).state, 'paused');
    assert.equal(service.streams.size, 0, "pausing ends a connection");
    service.tell('while-paused');
    await sleep(every * 6);
    assert.deepEqual([noted().length, service.streams.size], [1, 0]);
    await act('resume');
    await until('what happened meanwhile', () => noted().includes('while-paused'));
    const gone = await ai.call('delete_org', { org_id: org }, { fails: null });
    await approve(gone.data.consentUrl);
    await until('the connection to end', () => service.streams.size === 0, 5_000);
  });

  test('E2-12 too many stop it, and nothing is lost when the owner starts it again', async () => {
    await listen({ max_per_hour: 3 });
    for (const id of ['a', 'b', 'c', 'd', 'e']) service.tell(id);
    await until('it to stop', async () => (await state()).state === 'limit');
    await until('three', () => noted().length === 3);
    await until('the connection to end', () => service.streams.size === 0);
    const refused = await on.http('POST', `/desktop/orgs/${org}/events/told/resume`, {});
    assert.deepEqual([refused.status, refused.json.code], [403, 'owner_required']);
    const { json } = await on.http('POST', '/owner/api/ticket', { next: '/owner/connections' });
    await user.page.goto(json.url);
    await user.page.getByText(`Is told about ${service.names.event} by`).waitFor();
    await user.page.getByRole('button', { name: 'Start listening' }).click();
    const resumed = await until('the new stream', () => service.asked('events/stream')[1]);
    assert.equal(resumed.body.params.cursor, 'at:3', "a place is saved only after its event is stored");
    await until('the others', () => noted().length === 5);
    assert.deepEqual(noted().sort(), ['a', 'b', 'c', 'd', 'e'], "a place is saved only after its event is stored");
  });

  test('E2-13 a service that keeps no past events says what that means', async () => {
    Object.assign(service, { replays: false, delivery: ['push'] });
    await listen();
    service.tell('one');
    await until('it', () => noted().length === 1);
    assert.match((await ai.call('show_org', { org_id: org })).text, /keeps no past events, so what happens while this isn't connected is lost/);
    await on.kill();
    service.tell('lost');
    await on.start();
    await until('it to listen again', () => service.streams.size === 1);
    service.tell('two');
    await until('the next one', () => noted().length === 2);
    assert.deepEqual(noted(), ['one', 'two']);
  });

  test('E2-14 the AI app learns what an event looks like without reading or approving anything', async () => {
    service.tell('private-id', { title: 'private title' });
    const { text, data } = await connectService({ listen_to: service.names.event });
    const { names } = service;
    assert.equal(data.consentUrl, undefined);
    assert.match(text, new RegExp(`tells about these by itself|${names.event}: Something happened`));
    assert.ok(text.includes(JSON.stringify({ eventId: 'text', timestamp: 'text', data: { [names.id]: 'text', [names.title]: 'text' } })));
    assert.ok(text.includes(`event = "${names.event}"\nwith`) || text.includes(`event = "${names.event}"`));
    assert.ok(text.includes(`"${names.filter}":{"type":"string"`), 'and what it accepts');
    assert.doesNotMatch(text, /private/);
    assert.equal(service.asked('events/poll').length + service.asked('events/stream').length, 0);
  });

  test('E2-15 a subscription that can’t work is refused before it starts', async () => {
    await connectService();
    const { names } = service;
    await ai.call('create_org', { org_id: org, source });
    const refused = async (changes, pattern) => {
      await ai.call('propose_change', { org_id: org, bindings: told(changes) });
      assert.match((await ai.call('propose_change', { org_id: org, go_live: true }, { fails: true })).text, pattern);
    };
    await refused({ event: 'missing' }, new RegExp(`doesn't tell about 'missing'\\. It tells about: ${names.event}`));
    await refused({ 'map.title': 'data.missing' }, new RegExp(`has no 'data\\.missing'\\. It has: ${names.id}, ${names.title}`));
    await refused({ 'map.title': names.title }, /Paths start with data\./);
    for (const [changes, pattern] of [[{ every: '5m' }, /'every' is for a 'tool' or 'resource'/], [{ tool: 'x' }, /give either 'tool', 'resource' or 'event'/], [{ 'map.title': '$result' }, /Use a path such as "data\.title"/]])
      assert.match((await ai.call('propose_change', { org_id: org, bindings: told(changes) }, { fails: true })).text, pattern);
    service.delivery = ['webhook'];
    await connectService();
    await refused({}, /only by calling a web address, which aorg doesn't have/);
  });

  test('E2-27 a field that isn’t listed can still be there, so it is only warned about', async () => {
    const { names } = service;
    service.payloadSchema = { type: 'object', properties: { [names.id]: { type: 'string' } } };
    const proposal = await listen();
    assert.match(JSON.stringify(proposal.data), new RegExp(`doesn't list data\\.${names.title} in ${names.event}`));
    service.tell('a', { title: 'There after all' });
    await until('it', () => noted().length === 1);
    assert.equal(calls('note')[0].title, 'There after all');
    // One without it isn't guessed at.
    service.tell('b', { data: { [names.id]: 'b' } });
    await until('the reason', async () => (await state()).skipped.length === 1);
    assert.deepEqual(noted(), ['a']);
  });

  test('E2-28 many resources leave connections for events, and are still read on their timer', async () => {
    const { names } = service, orgs = ['one', 'two'], each = 15;
    service.announces = false;
    await connectService();
    const one = toToml({ url: service.url, resource: names.uri, id: names.id, message: 'Noticed', sender: 'Source', 'map.item_id': names.id, 'map.title': names.title });
    const toml = `[tools.Log]\nbackend = "http"\nurl = "${log.url}"\n${Array.from({ length: each }, (_, i) => `[events.r${i}]\n${one}\n`).join('')}`;
    for (const org_id of orgs) {
      await ai.call('create_org', { org_id, source, bindings: toml });
      await approve((await ai.call('propose_change', { org_id, go_live: true })).data.consentUrl);
    }
    for (const org_id of orgs) await until(`${org_id} to listen`, async () => {
      const { events } = (await ai.call('show_org', { org_id })).data;
      return events.length === each && events.every(e => e.state === 'listening');
    }, 30_000);
    // A watcher can open after the first twenty are already connected.
    const resourceStreams = () => {
      const count = service.streams.size;
      assert.ok(Number.isSafeInteger(count) && count >= 0);
      if (count > 20) assert.fail('resources leave connections for events');
      return count;
    };
    await until('the connections', () => resourceStreams() === 20, 30_000);
    service.change('new');
    await until('each to notice it', () => noted().length === orgs.length * each, 60_000);
    assert.equal(resourceStreams(), 20);
  });

  test('E2-29 a place in the events with a secret in it isn’t written down', async () => {
    const secret = `key-${randomUUID()}`, headers = { 'X-Key': '${secret:service_key}' };
    await ai.call('list_orgs');
    assert.equal((await on.http('PUT', '/desktop/secrets/service_key', { value: secret })).status, 200);
    await approve((await connectService({ headers })).data.consentUrl);
    service.trouble.placeSuffix = `:${secret}`;
    await goLive(told({ 'header.X-Key': headers['X-Key'] }));
    await until('the reason', async () => {
      assert.deepEqual(filesWith(on, secret), [], "a place in the events can't hold a secret");
      return /has a stored secret in it/.test((await state()).problem);
    });
    assert.deepEqual(filesWith(on, secret), [], "a place in the events can't hold a secret");
    service.trouble = {};
    await until('it to listen', async () => (await state()).state === 'listening', 30_000);
    service.tell('after');
    await until('it', () => noted().includes('after'));
  });

  test('E2-17 a service that repeats the secret it was given can’t put it in the organization', async () => {
    const secret = `key-${randomUUID()}`, headers = { 'X-Key': '${secret:service_key}' };
    await ai.call('list_orgs');
    assert.equal((await on.http('PUT', '/desktop/secrets/service_key', { value: secret })).status, 200);
    await approve((await connectService({ headers })).data.consentUrl);
    await goLive(told({ 'header.X-Key': headers['X-Key'] }));
    await until('it to listen', async () => (await state()).state === 'listening');
    assert.equal(service.asked('events/stream')[0].headers['x-key'], secret, 'the service gets it');
    service.tell('echo', { title: `You sent ${secret}.` });
    await until('it', () => noted().length === 1);
    assert.equal(calls('note')[0].title, 'You sent [secret].', "an event can't put a secret in a message");
    assert.deepEqual(filesWith(on, secret), []);
  });

  test('E2-19 a service that always promises more, or always hangs up, is asked less and less', async () => {
    service.delivery = ['poll'];
    await listen();
    service.trouble.promisesMore = true;
    let before = service.asked('events/poll').length;
    await sleep(3_000);
    assert.ok(service.asked('events/poll').length - before <= 3_000 / every + 2, 'promises');

    Object.assign(service, { delivery: ['push'], trouble: { ends: true } });
    await act('pause');
    await act('resume');
    await until('it to try', () => service.asked('events/stream').length > 0);
    before = service.asked('events/stream').length;
    await sleep(6_000);
    assert.ok(service.asked('events/stream').length - before <= 5, `hangs up: ${service.asked('events/stream').length - before}`);
  });

  test('E2-20 a message that can’t be read stops nothing else', async () => {
    await listen();
    const [stream] = service.streams;
    stream.garble('data', 'garbled');
    stream.garble('top', 'lost');
    service.tell('after');
    await until('the next one', () => noted().length === 1);
    assert.deepEqual(noted(), ['after']);
    assert.equal(service.streams.has(stream), true, 'on the same connection');
    assert.match((await state()).skipped[0].reason, /couldn't be read/);
  });

  for (const mode of ['push', 'poll'])
    test(`E2-21 a place the service doesn’t take is only given up when it answers without it, by ${mode}`, async () => {
      service.delivery = [mode];
      await listen();
      service.tell('one');
      await until('it', () => noted().length === 1);
      // It takes nothing at all for a while. What happens then isn't lost.
      service.trouble.refuse = [-32602, 'Invalid arguments'];
      service.drop();
      await until('the problem', async () => /Invalid arguments/.test((await state()).problem));
      service.tell('meanwhile');
      service.trouble = {};
      await until('it', () => noted().includes('meanwhile'), 30_000);
      assert.equal((await state()).mayHaveMissedAt, null);

      service.trouble.refusesPlace = true;
      service.drop();
      await until('it to go on from now', async () => (await state()).mayHaveMissedAt, 30_000);
      service.trouble = {};
      service.tell('later');
      await until('it', () => noted().includes('later'), 30_000);
    });

  test('E2-22 while it polls it notices that an event changed', async () => {
    service.delivery = ['poll'];
    await listen();
    const { names } = service;
    service.payloadSchema = { type: 'object', properties: { [names.id]: { type: 'string' } }, additionalProperties: false };
    await until('the reason', async () => (await state()).problem?.includes(`has no 'data.${names.title}'`), 20_000);
  });

  test('E2-23 a flood of notices is one reading a second, and a service that ignores a goodbye isn’t waited for', async () => {
    Object.assign(service, { era: '2025-11-25', announces: false });
    on.env.AORG_EVENTS_INTERVAL_MS = '6000';
    await on.restart();
    await connectService();
    const { names } = service;
    await goLive(bindings({ url: service.url, resource: names.uri, id: names.id, 'map.item_id': names.id, 'map.title': names.title }));
    await until('it to wait for changes', () => service.subscribed && service.readings > 0);
    await sleep(1_500);
    const readings = service.readings;
    for (let i = 0; i < 5_000; i++) service.change('told');
    await until('it', () => noted().includes('told'));
    await sleep(3_000);
    assert.ok(service.readings - readings <= 6, `${service.readings - readings} readings`);

    service.trouble.ignoresGoodbye = true;
    await act('pause');
    await until('the connection to end', () => service.streams.size === 0, 15_000);
    service.trouble = {};
    service.subscribed = false;
    await act('resume');
    await until('it to wait again', () => service.subscribed && service.streams.size > 0, 15_000);
  });

  test('E2-25 a service that never stops sending is cut off, and what it tells later still arrives', async () => {
    await listen();
    const [stream] = service.streams;
    for (let i = 0; i < 20_000; i++) stream.send('notifications/events/heartbeat', { cursor: 'at:0' });
    await until('it to be cut off', () => !service.streams.has(stream), 15_000);
    // Asking instead is one way to go on.
    await until('it to go on', () => service.streams.size === 1 || service.asked('events/poll').length > 0, 15_000);
    service.tell('after');
    await until('it', () => noted().length === 1);
  });

  test('E2-24 a program that won’t stop is ended, also with the host', { skip: process.platform === 'win32' && 'Windows has no signals to ignore' }, async () => {
    const file = join(on.tools, 'started.txt'), args = [join(root, 'tests/desktop/fixtures/telling-program.mjs'), file];
    const runs = pid => { try { process.kill(pid, 0); return true; } catch { return false; } };
    const started = () => { try { return readFileSync(file, 'utf8').trim().split('\n').map(Number); } catch { return []; } };
    await approve((await ai.call('connect_tool', { name: 'Stubborn', command: process.execPath, args })).data.consentUrl);
    await goLive(bindings({ command: process.execPath, args, event: 'happened', 'map.item_id': 'eventId', 'map.title': 'eventId' }));
    await until('it to run', () => started().length === 1);
    await act('pause');
    await until('it to end', () => !runs(started()[0]), 10_000);
    await act('resume');
    await until('it to run again', () => started().length === 2);
    process.kill(JSON.parse(readFileSync(join(on.home, 'endpoint.json'), 'utf8')).processId, 'SIGTERM');
    await until('it to end with the host', () => !runs(started()[1]), 15_000);
  });

  test('E2-16 many events at once arrive in the order they happened', async () => {
    await listen({ max_per_hour: 1000, ...toOne() });
    const ids = Array.from({ length: 200 }, (_, i) => `n-${i}`);
    for (const id of ids) service.tell(id);
    await until('all of them', () => read().length === ids.length, 60_000);
    assert.deepEqual(read(), ids);
  });
});
