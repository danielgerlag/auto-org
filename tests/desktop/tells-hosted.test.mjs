// What an organization on a shared server sends to the outside: told to its owner's apps, by any replica, and to nobody else.
import assert from 'node:assert/strict';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { followOverHttp } from './follower.mjs';
import { fixture, sleep, until } from './harness.mjs';
import { connectWith, database, hosted } from './hosted.mjs';

const source = fixture('expense-desk.aorg'), paid = 'desk.ExpensePaid';
const postgres = await database();
const skip = postgres.missing ?? false;
after(() => postgres.close?.());

let db, on, closers;
beforeEach(async () => { if (!skip) [db, closers] = [await postgres.create(), []]; });
afterEach(async () => {
  if (skip) return;
  for (const close of closers.reverse()) await close().catch(() => {});
  await on?.close();
  on = undefined;
  await db.drop();
});

const app = person => followOverHttp(on, on.provider.issue(person));
async function desk(person, id = 'desk') {
  const ai = await connectWith(on, on.provider.issue(person));
  closers.push(() => ai.close());
  await ai.call('create_org', { org_id: id, source });
  return (claim, to = id) => ai.call('send_work', { org_id: to, message: 'ExpenseClaim', payload: { claim_id: claim, amount_usd: 25 } });
}
const ids = events => events.map(e => e.data.claim_id);

describe('events out, on a server', { skip }, () => {
  test('E3-05 each person is told of their own, and somebody else’s is one that doesn’t exist', async () => {
    on = await hosted(db);
    const [send, other] = [await desk('ana'), await desk('ben', 'other')];
    const [ana, ben] = [app('ana'), app('ben')];
    assert.deepEqual([(await ana.list()).map(e => e.name), (await ben.list()).map(e => e.name)], [[paid], ['other.ExpensePaid']]);
    const strange = async (name, method) => (await ben.ask(method, { name })).error;
    for (const method of ['events/poll', 'events/stream']) {
      const [theirs, nobodys] = [await strange(paid, method), await strange('nothing.ExpensePaid', method)];
      assert.deepEqual([theirs.code, theirs.message.replaceAll('desk', '*')], [nobodys.code, nobodys.message.replaceAll('nothing', '*')]);
      assert.equal(theirs.code, -32023);
    }
    // The same id for both, and a place from one of them given to the other.
    await (await desk('ben'))('ben-0');
    const [mine, theirs] = [await ana.follow(paid), await ben.follow(paid)];
    await send('ana-1');
    await until('it', () => mine.events.length === 1);
    const moved = await ben.poll(paid, mine.cursor);
    assert.deepEqual([ids(moved.events), moved.truncated], [['ben-0'], true], "a place belongs to one run of an organization");
    await other('ben-1');
    await sleep(2_500);
    assert.deepEqual([ids(mine.events), theirs.events], [['ana-1'], []]);

    // Nothing that is told contains what a person's part of the server is called inside.
    const key = (await db.query('SELECT org_id FROM autoorg_orgs')).map(r => r.org_id).find(id => id.endsWith('-other')).slice(0, -'-other'.length);
    assert.doesNotMatch(JSON.stringify([await ana.list(), await ben.list(), mine.notices, theirs.notices]), new RegExp(key));
    assert.equal((await on.http('GET', '/desktop/outputs')).status, 401);
    assert.equal((await on.http('GET', '/desktop/orgs/desk/outputs', undefined, { token: on.provider.issue('ana') })).status, 403);
  });

  test('E3-10 a stream ends in time to show a token again, and any replica goes on from its place', async () => {
    on = await hosted(db, { replicas: 2, env: { AORG_EVENTS_STREAM_MS: '10000' } });
    const send = await desk('ana');
    on.pinned = 0;
    const first = await app('ana').follow(paid, null, { heartbeatMs: 1_000 });
    on.pinned = 1;
    await send('a');
    await until('it, from the other replica', () => first.events.length === 1);
    await until('the end', () => {
      assert.ok(first.of('heartbeat').length < 16, "a stream on a server ends in time");
      return first.ended;
    }, 20_000);
    assert.equal(first.ended.resultType, 'complete');
    assert.equal(first.of('terminated').length, 0, 'the app may come back');
    await send('b');
    await on.kill(0);
    const second = await app('ana').follow(paid, first.cursor);
    await until('what it missed', () => second.events.length === 1);
    assert.deepEqual([ids(second.events), second.of('active')[0].truncated], [['b'], false]);
    assert.equal((await fetch(`${on.origin}/mcp`, { method: 'POST', headers: { Authorization: 'Bearer nonsense', 'Content-Type': 'application/json' }, body: '{}' })).status, 401);
  });

  test('E3-11 one person can’t keep any number of streams open, and an open one doesn’t hold up a restart', async () => {
    on = await hosted(db);
    await desk('ana');
    await desk('ben');
    const [ana, open] = [app('ana'), []];
    for (let i = 0; i < 32; i++) open.push(await ana.follow(paid));
    const extra = await ana.follow(paid);
    assert.equal(extra.of('active').length, 0, "a person's open streams are limited");
    assert.equal(extra.ended.error.code, -32025);
    assert.equal((await app('ben').follow(paid)).ended, null, 'which is no concern of anybody else');
    open[0].stop();
    await until('room', async () => (await ana.follow(paid)).ended === null);
    const started = Date.now();
    await on.kill(0, 'SIGTERM');
    assert.ok(Date.now() - started < 4_000, `${Date.now() - started} ms`);
    await until('the end of each', () => open.slice(1).every(s => s.ended));
  });

  test('E3-02 four senders at once, and an app that follows sees each result once', async () => {
    on = await hosted(db, { replicas: 2 });
    const send = await desk('ana');
    const [pushed, start] = [await app('ana').follow(paid), (await app('ana').poll(paid, null)).cursor];
    const sent = Array.from({ length: 40 }, (_, i) => `c${i}`);
    await Promise.all([0, 1, 2, 3].map(async w => { for (const id of sent.filter((_, i) => i % 4 === w)) await send(id); }));
    await until('all of them', () => pushed.events.length >= sent.length);
    assert.deepEqual(ids(pushed.events).sort(), [...sent].sort());
    const [polled, reader] = [[], app('ana')];
    for (let page, at = start; page?.hasMore !== false; at = page.cursor) polled.push(...(page = await reader.poll(paid, at, { maxEvents: 7 })).events);
    assert.deepEqual(polled.map(e => e.eventId), pushed.events.map(e => e.eventId), 'the same, in the same order');
  });
});
