// An AI app that supports MCP Events is told what an organization sends to the outside, while nobody is asking.
import assert from 'node:assert/strict';
import { expectEventError } from './safeguard-assertions.mjs';
import { readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { followOverStdio } from './follower.mjs';
import { closeBrowser, connect, fixture, machine, owner, server, sink, sleep, until } from './harness.mjs';

const desk = fixture('expense-desk.aorg'), followUp = fixture('follow-up.aorg'), paid = 'desk.ExpensePaid';
let on, ai, app, closers;

beforeEach(async () => {
  on = machine();
  ai = await connect(on);
  app = followOverStdio(on);
  closers = [ai.close, app.close];
});
afterEach(async () => {
  for (const close of closers.reverse()) await close().catch(() => {});
  await on.dispose();
});
after(closeBrowser);

const claim = (id, amount = 25, to = 'desk') => ai.call('send_work', { org_id: to, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
const draft = (id = 'desk') => ai.call('create_org', { org_id: id, source: desk });
const ids = events => events.map(e => e.data.claim_id);
const inbox = kind => join(on.home, 'actors', '_inbox', kind);
const outputs = () => readdirSync(inbox('outputs')).filter(f => f.endsWith('.json')).map(f => join(inbox('outputs'), f));

describe('events out', () => {
  test('E3-01 an app is told of the output that a much later approval caused', async () => {
    const [log, user] = [await sink(), await owner(on)];
    closers.push(async () => log.close(), user.close);
    await ai.call('create_org', { org_id: 'desk', source: desk, bindings: `[tools.PayoutApi]\nbackend = "http"\nurl = "${log.url}"\n` });
    const [type] = await app.list();
    assert.deepEqual([type.name, type.delivery, Object.keys(type.payloadSchema.properties)], [paid, ['push', 'poll'], ['claim_id', 'amount_usd']]);
    assert.match(type.description, /draft/);
    const { consentUrl } = (await ai.call('propose_change', { org_id: 'desk', go_live: true })).data;
    await user.enroll(consentUrl);
    await user.decide(consentUrl);
    assert.doesNotMatch((await app.list())[0].description, /draft/);

    const pushed = await app.follow(paid, null, { heartbeatMs: 1_000 });
    const { cursor } = await app.poll(paid, null);
    await claim('large', 300);
    // Whoever sent it is gone, and nothing asks about it again.
    await ai.close();
    await until('two heartbeats', () => pushed.of('heartbeat').length > 1);
    assert.deepEqual(pushed.events, [], 'nothing before the approval');
    const waiting = (await on.http('GET', '/owner/api/items')).json.tasks[0];
    await user.decide(new URL(waiting.url, `http://localhost:${on.endpoint().port}`).href);
    await until('the event', () => pushed.events.length === 1);
    assert.deepEqual(pushed.events[0].data, { claim_id: 'large', amount_usd: 300 });
    const polled = await app.poll(paid, cursor);
    assert.deepEqual([polled.events.map(e => e.eventId), polled.truncated, polled.hasMore], [[pushed.events[0].eventId], false, false]);
  });

  test('E3-03 it goes on from its place after the host and the app were restarted', async () => {
    await draft();
    const first = await app.follow(paid);
    await claim('a');
    await until('it', () => first.events.length === 1);
    const at = first.events[0].cursor;
    await app.close();
    await claim('b');
    await on.kill();
    await claim('c'); // starts the host again
    app = followOverStdio(on);
    closers.push(app.close);
    const again = await app.follow(paid, at);
    await until('what it missed', () => again.events.length === 2);
    assert.deepEqual([ids(again.events), again.of('active')[0].truncated, again.of('active')[0].cursor], [['b', 'c'], false, at]);
    // The same stream survives a host that goes away under it, and tells whoever takes its port nothing.
    const { port } = on.endpoint(), heard = [];
    await on.kill();
    const stranger = createServer((request, reply) => { heard.push(request.headers); reply.writeHead(404).end('{}'); });
    // Windows can take a while to give up a port.
    await until('the port', () => new Promise(done => stranger.once('error', () => done(false)).listen(port, '127.0.0.1', () => done(true))), 60_000);
    closers.push(async () => { stranger.closeAllConnections(); stranger.close(); });
    await until('two tries', () => {
      assert.equal(on.endpoint()?.port ?? port, port, "following an event doesn't start the host");
      return again.of('error').length > 1;
    }, 40_000);
    assert.match((await app.poll(paid, at)).error.message, /isn't running/);
    assert.deepEqual([heard, again.ended], [[], null]);
    assert.throws(() => process.kill(on.endpoint().processId, 0), 'an app that only listens doesn’t bring the host back');
    await claim('d');
    await until('the next one', () => again.events.length === 3, 30_000);
    assert.deepEqual(ids(again.events), ['b', 'c', 'd']);
    // From now on, and one page at a time.
    assert.deepEqual((await app.poll(paid, null)).events, []);
    const page = await app.poll(paid, at, { maxEvents: 2 });
    assert.deepEqual([ids(page.events), page.hasMore], [['b', 'c'], true]);
    assert.deepEqual(ids((await app.poll(paid, page.cursor, { maxEvents: 2 })).events), ['d']);
  });

  test('E3-04 it is told when something is missing: too old, or of an organization that was made again', async () => {
    await draft();
    const start = (await app.poll(paid, null)).cursor;
    await claim('old');
    await claim('new');
    const end = (await app.poll(paid, null)).cursor;
    await on.kill();
    const old = outputs().find(f => readFileSync(f, 'utf8').includes('"old"')), stored = JSON.parse(readFileSync(old, 'utf8'));
    stored.output.emittedAtUtc = '2020-01-01T00:00:00.000Z';
    writeFileSync(old, JSON.stringify(stored));
    await on.start();
    await until('the old one to go', () => outputs().length === 1, 60_000);
    const late = await app.poll(paid, start);
    assert.deepEqual([ids(late.events), late.truncated], [['new'], true], "an app is told that it missed something");
    assert.deepEqual([(await app.poll(paid, late.cursor)).truncated, (await app.poll(paid, end)).truncated], [false, false]);
    // An app can leave out what is too old for it, and is told that it did.
    const young = await app.poll(paid, start, { maxAgeMs: 0 });
    assert.deepEqual([young.events, young.truncated, young.cursor], [[], true, end]);

    const pushed = await app.follow(paid, end);
    await ai.call('delete_org', { org_id: 'desk' });
    await until('the end', () => pushed.ended);
    assert.equal(pushed.of('terminated')[0].error.code, -32023);
    assert.equal((await app.poll(paid, end)).error.code, -32023);
    await draft();
    await claim('again');
    const other = await app.follow(paid, end);
    await until('what the new one sent', () => other.events.length === 1);
    assert.deepEqual([other.of('active')[0].truncated, ids(other.events)], [true, ['again']]);
    assert.notEqual(other.cursor.split('.')[0], end.split('.')[0]);
  });

  test('E3-14 an app that leaves out what is old goes on right before the first event it is told', async () => {
    await draft();
    const start = (await app.poll(paid, null)).cursor;
    for (const id of ['old-1', 'old-2']) await claim(id);
    const between = (await app.poll(paid, null)).cursor;
    await sleep(6_000);
    await claim('new');
    const stream = await app.follow(paid, start, { maxAgeMs: 4_000 });
    const active = await until('the start', () => stream.of('active')[0]);
    assert.equal(active.cursor, between, "an app that leaves out what is old isn't told of the same gap twice");
    await until('the new one', () => stream.events.length === 1);
    assert.deepEqual([ids(stream.events), active.truncated, active.cursor], [['new'], true, between], "an app that leaves out what is old isn't told of the same gap twice");
    // Whoever goes on from there, because it was cut off right then, isn't told of the same gap again.
    const again = await app.poll(paid, active.cursor, { maxAgeMs: 4_000 });
    assert.deepEqual([ids(again.events), again.truncated], [['new'], false]);
    // It is about what was there before, not about what comes, and says nothing when there is no place to go on from.
    const live = await app.follow(paid, null, { maxAgeMs: 0 });
    await claim('live');
    await until('it, on both', () => stream.events.length === 2 && live.events.length === 1);
    assert.deepEqual([live.of('active')[0].truncated, stream.of('active').length], [false, 1]);
  });

  test('E3-15 heartbeats come as promised while the host doesn’t answer', { skip: process.platform === 'win32' && 'Windows can’t suspend a program by signal' }, async () => {
    await draft();
    const stream = await app.follow(paid, null, { heartbeatMs: 1_000 }), { processId } = on.endpoint();
    assert.equal(stream.of('active')[0].heartbeatMs, 1_000);
    const beats = () => stream.of('heartbeat').length;
    process.kill(processId, 'SIGSTOP');
    try {
      const before = beats();
      await sleep(7_500);
      assert.ok(beats() - before >= 5, `a stream is never silent for longer than was promised: ${beats() - before} heartbeats in 7.5 seconds`);
    } finally { process.kill(processId, 'SIGCONT'); }
    await claim('a');
    await until('it', () => stream.events.length === 1, 30_000);
    // Also while it waits before it tries again.
    await on.kill();
    await until('two tries', () => stream.of('error').length > 1, 40_000);
    const kinds = stream.notices.map(n => n.kind), from = kinds.indexOf('error');
    assert.ok(kinds.slice(from, kinds.indexOf('error', from + 1)).filter(k => k === 'heartbeat').length >= 3, "a stream is never silent for longer than was promised: " + kinds.join(' '));
  });

  test('E3-16 an app that is gone without reading what was sent doesn’t keep the program alive', async () => {
    const gone = new Promise(done => app.child.on('exit', done));
    await app.list();
    app.child.stdout.pause();
    for (let i = 0; i < 200; i++) app.ask('tools/list');
    await sleep(2_000);
    app.child.stdin.end();
    assert.equal(await Promise.race([gone, sleep(20_000).then(() => 'still running')]), 0, "a program whose app is gone ends");
  });

  test('E3-06 what an earlier version stored still opens, and is not in the feed', async () => {
    await draft();
    const { data } = await claim('before');
    await on.kill();
    for (const file of outputs()) {
      const { seq, ...stored } = JSON.parse(readFileSync(file, 'utf8'));
      assert.equal(seq, 1);
      writeFileSync(file, JSON.stringify(stored));
    }
    rmSync(inbox('feeds'), { recursive: true });
    await on.start();
    assert.match((await ai.call('get_status', { org_id: 'desk', receipt_id: data.receipt_id })).text, /before/);
    const { cursor } = await app.poll(paid, null);
    await claim('after');
    const next = await app.poll(paid, cursor);
    assert.deepEqual([ids(next.events), next.truncated], [['after'], false]);
  });

  test('E3-07 an output that no work asked for is told too', async () => {
    await ai.call('create_org', { org_id: 'chaser', source: followUp });
    assert.deepEqual((await app.list()).map(e => e.name), ['chaser.FollowedUp', 'chaser.RequestClosed']);
    const [reminders, closed] = [await app.follow('chaser.FollowedUp'), await app.follow('chaser.RequestClosed')];
    await ai.call('send_work', { org_id: 'chaser', message: 'RequestOpened', payload: { request_id: 'r1' } });
    await until('the reminder', () => reminders.events.length === 1);
    assert.deepEqual(reminders.events[0].data, { request_id: 'r1', times: 1 });
    await ai.call('simulate_decision', { org_id: 'chaser', response: { approved: true } });
    await until('the end of it', () => closed.events.length === 1);
    assert.equal(reminders.events.length, 1, 'each stream has its own kind of event');
    reminders.stop();
    await ai.call('send_work', { org_id: 'chaser', message: 'RequestOpened', payload: { request_id: 'r2' } });
    await sleep(4_500);
    assert.equal(reminders.events.length, 1, 'nothing after it was stopped');
  });

  test('E3-08 apps without events see no difference, and only the protocol is on stdout', async () => {
    const legacy = await connect(on, { legacy: true });
    closers.push(legacy.close);
    await legacy.call('create_org', { org_id: 'desk', source: desk });
    assert.match((await legacy.call('send_work', { org_id: 'desk', message: 'ExpenseClaim', payload: { claim_id: 'x', amount_usd: 5 } })).text, /ExpensePaid/);
    assert.deepEqual((await legacy.client.listTools()).tools.map(t => t.name).filter(n => /event/i.test(n)), []);

    const wrong = [
      ['desk.ExpenseClaim', {}, -32023], ['nobody.ExpensePaid', {}, -32023], ['desk.Nothing', {}, -32023], ['desk', {}, -32023], ['../v1.x', {}, -32023],
      [paid, { cursor: 'x' }, -32602], [paid, { cursor: 5 }, -32602], [paid, { arguments: { a: 1 } }, -32602], [paid, { maxAgeMs: -1 }, -32602],
    ];
    for (const [name, more, code] of wrong) {
      for (const method of ['events/poll', 'events/stream']) {
        const reply = await app.ask(method, { name, ...more });
        expectEventError(reply, code, name === 'desk.ExpenseClaim', "only what is sent to the outside can be followed");
      }
    }
    assert.equal((await app.poll(paid, null, { arguments: {} })).truncated, false);

    const pushed = await app.follow(paid);
    await claim('quote " and \n line');
    await until('it', () => pushed.events.length === 1);
    assert.deepEqual(app.problems, []);

    // The app goes away with that still open.
    const gone = new Promise(done => app.child.on('exit', done));
    app.child.stdin.end();
    assert.equal(await Promise.race([gone, sleep(10_000).then(() => 'still running')]), 0, "a stream ends with its app");
  });

  test('E3-09 an organization on another computer can be the one that is told', async () => {
    const [log, user, other] = [await sink(), await owner(on), machine()];
    const theirs = await connect(other);
    closers.push(async () => log.close(), user.close, other.dispose, theirs.close);
    await theirs.call('create_org', { org_id: 'desk', source: desk });
    // Reaches the other computer's aorg, as a program that carries its messages would.
    const bridge = join(on.tools, 'bridge.mjs');
    writeFileSync(bridge, `import { spawn } from 'node:child_process';
const child = spawn(${JSON.stringify(server)}, ['mcp'], { env: ${JSON.stringify(other.env)}, stdio: 'inherit' });
child.on('exit', code => process.exit(code ?? 1));
process.on('SIGTERM', () => child.kill());`);
    const reach = { command: process.execPath, args: [bridge] };
    const asked = await ai.call('connect_tool', { name: 'Theirs', ...reach });
    await user.enroll(asked.data.consentUrl);
    await user.decide(asked.data.consentUrl);
    await until('what it tells about', async () => /desk\.ExpensePaid/.test((await ai.call('connect_tool', { name: 'Theirs', ...reach })).text));
    await ai.call('create_org', { org_id: 'watcher', source: fixture('watcher.aorg'), bindings: `[tools.Log]\nbackend = "http"\nurl = "${log.url}"
[events.told]\ncommand = ${JSON.stringify(process.execPath)}\nargs = ${JSON.stringify([bridge])}\nevent = "${paid}"\nmessage = "Noticed"\nsender = "Source"\nmap.item_id = "data.claim_id"\nmap.title = "eventId"\n` });
    await user.decide((await ai.call('propose_change', { org_id: 'watcher', go_live: true })).data.consentUrl);
    await until('it to listen', async () => (await ai.call('show_org', { org_id: 'watcher' })).data.events[0].state === 'listening');
    for (const id of ['a', 'b']) await theirs.call('send_work', { org_id: 'desk', message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: 5 } });
    await until('both', () => log.requests.length === 2);
    assert.deepEqual(log.requests.map(r => JSON.parse(r.body).args.item_id).sort(), ['a', 'b']);
  });

  test('E3-12 stopping a stream while the app reads slowly doesn’t damage what comes next', async () => {
    await ai.call('create_org', { org_id: 'echo', source: fixture('echo.aorg') });
    const stream = await app.follow('echo.Said');
    app.child.stdout.pause();
    await ai.call('send_work', { org_id: 'echo', message: 'Say', payload: { note_id: 'a', text: 'a'.repeat(900_000) } });
    await sleep(2_000); // its event waits for the app to read by now, as nothing else is being sent
    stream.stop();
    await sleep(500);
    const next = app.list();
    app.child.stdout.resume();
    assert.deepEqual((await Promise.race([next, sleep(20_000).then(() => [{ name: 'nothing came' }])])).map(e => e.name), ['echo.Said'], "a stopped stream doesn't garble the others");
    assert.deepEqual(app.problems, [], "a stopped stream doesn't garble the others");
  });

  test('E3-13 an organization that can’t start doesn’t hide the others', async () => {
    await draft();
    await ai.call('create_org', { org_id: 'chaser', source: followUp });
    await on.kill();
    const folder = join(on.home, 'registry'), file = readdirSync(folder, { recursive: true }).map(f => join(folder, f)).find(f => f.endsWith('.json') && readFileSync(f, 'utf8').includes('FollowUp'));
    writeFileSync(file, readFileSync(file, 'utf8').replaceAll('actor Request[', 'actor ['));
    assert.deepEqual((await app.list()).map(e => e.name), [paid]);
    assert.ok((await app.ask('events/poll', { name: 'chaser.FollowedUp' })).error);
  });

  test('an app that forgets to stop is told to, and stopping makes room', async () => {
    await draft();
    const open = [];
    for (let i = 0; i < 32; i++) open.push(await app.follow(paid));
    assert.equal((await app.ask('events/stream', { name: paid })).error.code, -32025);
    open[0].stop();
    await until('room', async () => (await app.follow(paid)).ended === null);
    await claim('a');
    await until('it, on each', () => open.slice(1).every(s => s.events.length === 1));
  });
});
