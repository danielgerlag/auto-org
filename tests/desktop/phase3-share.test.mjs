// Phase 3: several people on one server. What one of them does, or what goes wrong for one, leaves the others alone.
import assert from 'node:assert/strict';
import { expectNoReplayedDecision } from './safeguard-assertions.mjs';
import { createServer } from 'node:http';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { modelService } from './fakes.mjs';
import { closeBrowser, fixture, sink, sleep, until } from './harness.mjs';
import { connectWith, database, hosted, signIn } from './hosted.mjs';

const desk = fixture('expense-desk.aorg'), letters = fixture('refund-letter.aorg');
const postgres = await database(), skip = postgres.missing ?? false;
after(async () => { await closeBrowser(); postgres.close?.(); });

let db, on, models, closers, clients, cookies;
beforeEach(async () => { if (skip) return; closers = []; db = await postgres.create(); models = await modelService(); });
afterEach(async () => {
  if (skip) return;
  models.hold = 0;
  for (const close of closers.reverse()) await close().catch(() => {});
  await on?.close();
  models.close();
  await db.drop();
});

/** Ana and Ben with an AI app each. Ben's own model is the slow one. */
async function serve(replicas = 1, outbound = []) {
  on = await hosted(db, { replicas, outbound: [models.origin, ...outbound], env: { AORG_OPENROUTER_URL: models.origin } });
  on.pinned = 0;
  clients = {}; cookies = {};
  for (const who of ['ana', 'ben']) {
    clients[who] = await connectWith(on, on.provider.issue(who));
    closers.push(clients[who].close);
    cookies[who] = await signIn(on, who);
  }
  await as('ben', 'POST', '/desktop/model', { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1`, agentModel: 'openai/gpt-4o-mini', inputUsdPer1M: 0.01, outputUsdPer1M: 0.01 });
}
const as = (who, method, path, body) => on.http(method, path, body, { cookie: cookies[who], origin: on.origin });
const claim = (id, amount = 20) => ({ org_id: 'desk', message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
const start = async (org, id, wait_sec = 0) => { const reply = await clients.ben.call('send_work', { org_id: org, message: 'Start', payload: { ticket: id }, wait_sec }, { fails: null }); assert.doesNotMatch(reply.text, /not a field|not found/); return reply; };
const refunds = async (org, id) => (await as('ben', 'GET', `/v1/orgs/${org}/state/Refunds/${id}`)).json;
const timed = async work => { const began = Date.now(), result = await work(); return { result, ms: Date.now() - began }; };

describe('phase 3: shared', { skip }, () => {
  test('a decision that was answered isn’t asked for again when a replica dies', async () => {
    await serve(2);
    await clients.ben.call('create_org', { org_id: 'letters', source: letters });
    models.hold = 600_000;
    await start('letters', 'R1');
    const decision = await until('the decision', async () => (await as('ben', 'GET', '/v1/orgs/letters/role-tasks/pending')).json.pending[0]?.taskId);
    void clients.ben.call('simulate_decision', { org_id: 'letters', response: { approved: true } }, { fails: null }).catch(() => {});
    await until('the answer', async () => JSON.stringify(await refunds('letters', 'R1')).includes('"times":1'));
    await on.kill(0);
    models.hold = 0;
    on.pinned = 1;
    const asked = models.calls.length;
    await until('the work to go on', async () => models.calls.length > asked && JSON.stringify(await refunds('letters', 'R1')).includes('"written":true'), 90_000);
    await sleep(3000);
    const waiting = await as('ben', 'GET', '/v1/orgs/letters/role-tasks/pending');
    const items = await as('ben', 'GET', '/owner/api/items');
    expectNoReplayedDecision(waiting, items, decision, "a decision has one name on every replica");
    await as('ben', 'POST', `/v1/orgs/letters/role-tasks/${decision}/respond`, { response: { approved: true } });
    await clients.ben.call('simulate_decision', { org_id: 'letters', response: { approved: true } }, { fails: null });
    assert.match(JSON.stringify(await refunds('letters', 'R1')), /"times":1\b/);
  });

  test('a service that never stops sending doesn’t fill the server’s memory', async () => {
    let sent = 0, limitReached;
    const endless = createServer((request, response) => {
      request.resume();
      response.writeHead(200, { 'Content-Type': request.url === '/sse' ? 'text/event-stream' : 'application/json' });
      const block = Buffer.alloc(1024 * 1024, request.url === '/sse' ? ': \n' : ' ');
      const more = () => {
        while (!response.destroyed && sent < 60) {
          sent++; // write(false) still queued this block.
          if (!response.write(block)) break;
        }
        if (sent >= 60) limitReached();
      };
      response.on('drain', more);
      response.on('error', () => {});
      more();
    });
    await new Promise(done => endless.listen(0, '127.0.0.1', done));
    closers.push(async () => { endless.closeAllConnections(); endless.close(); });
    const origin = `http://127.0.0.1:${endless.address().port}`;
    await serve(1, [origin]);
    for (const path of ['/json', '/sse']) {
      sent = 0;
      const tooMuch = new Promise(resolve => { limitReached = resolve; });
      await Promise.race([tooMuch, clients.ben.call('connect_tool', { name: `Big${path.slice(1)}`, url: origin + path }, { fails: true })]);
      assert.ok(sent < 60, `replies are limited: ${path}: ${sent} MB were read`);
    }
  });

  test('one person’s slow work leaves room for everyone else’s', async () => {
    await serve();
    await clients.ana.call('create_org', { org_id: 'desk', source: desk });
    for (let i = 0; i < 5; i++) await clients.ben.call('create_org', { org_id: `letters${i}`, source: letters });
    models.hold = 120_000;
    for (let i = 0; i < 15; i++) void start(`letters${i % 5}`, `R${i}`).catch(() => {});
    await until('his calls', () => models.running >= 3);
    await sleep(2000);
    assert.ok(models.running <= 3, `each person has a share: ${models.running} of his calls run at once`);
    const work = await timed(() => clients.ana.call('send_work', { ...claim('C1'), wait_sec: 20 }));
    assert.equal(work.result.data.status, 'completed');
    assert.ok(work.ms < 5000, `her work took ${work.ms} ms`);
  });

  test('one person’s slow answers don’t stop others from creating and pausing', async () => {
    await serve();
    await clients.ana.call('create_org', { org_id: 'desk', source: desk });
    for (let i = 0; i < 6; i++) {
      await clients.ben.call('create_org', { org_id: `letters${i}`, source: letters });
      await start(`letters${i}`, 'R1', 1);
    }
    await until('his decisions', async () => (await as('ben', 'GET', '/owner/api/items')).json.tasks.length === 6);
    await until('his letters', () => models.calls.length >= 6 && models.running === 0);
    // Each answer goes on until the letter it asks for is written.
    models.hold = 120_000;
    for (let i = 0; i < 6; i++) void clients.ben.call('simulate_decision', { org_id: `letters${i}`, response: { approved: true } }, { fails: null }).catch(() => {});
    await until('the answers', () => models.running >= 2);
    await sleep(2000);
    for (const [what, call] of [['creating', () => clients.ana.call('create_org', { org_id: 'another', source: desk })], ['pausing', () => clients.ana.call('pause_org', { org_id: 'desk' })],
      ['his own creating', () => clients.ben.call('create_org', { org_id: 'fresh', source: desk })]]) {
      const { ms } = await timed(call);
      assert.ok(ms < 8000, `${what} took ${ms} ms`);
    }
  });

  test('one person’s stuck deliveries don’t delay another’s recovery', { timeout: 120_000 }, async () => {
    const bank = await sink();
    closers.push(async () => bank.close());
    // Alone at first, so that everything under way is on the replica that dies.
    await serve(1, [bank.url]);
    for (let i = 0; i < 6; i++) await clients.ben.call('create_org', { org_id: `letters${i}`, source: letters });
    // Two of hers, because each one hangs too.
    const hers = ['A1', 'A2'];
    for (const ticket of hers) await clients.ana.call('create_org', { org_id: `mail-${ticket}`, source: letters });
    await as('ana', 'POST', '/desktop/model', { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1`, agentModel: 'openai/gpt-4o-mini', inputUsdPer1M: 0.01, outputUsdPer1M: 0.01 });
    models.hold = 600_000;
    for (let i = 0; i < 6; i++) void start(`letters${i}`, 'R1').catch(() => {});
    for (const ticket of hers) void clients.ana.call('send_work', { org_id: `mail-${ticket}`, message: 'Start', payload: { ticket }, wait_sec: 0 }, { fails: null }).catch(() => {});
    const key = [...models.keys].at(-1), counts = () => hers.map(ticket => models.calls.filter(call => call.key === key && JSON.stringify(call.body).includes(ticket)).length);
    await until('their calls', () => models.running >= 5 && counts().every(n => n > 0));
    const before = counts();
    await on.start(1);
    await on.kill(0);
    on.pinned = 1;
    // The claim of the replica that died lasts 30 seconds.
    const resumed = () => counts().every((n, i) => n > before[i]);
    const started = Date.now(), held = models.calls.length;
    // A recovery waits 10 seconds for a call that hangs. In turn, no two of these would go on closer together than that. Each
    // on its own, two of hers and two of his start as soon as their claims are over, which is within about 12 seconds.
    const together = () => { const at = models.calls.slice(held).map(call => call.at); return at.some((time, i) => i > 0 && time - at[i - 1] < 7000); };
    const independent = () => resumed() && together();
    await until('her work to go on', () => independent() || Date.now() - started >= 75_000, 75_000);
    if (!independent()) {
      // Distinguish serialized recovery from a replica that made no progress at all.
      assert.ok(models.calls.length > held, 'recovery started on the surviving replica');
      assert.equal((await as('ana', 'GET', '/owner/api/items')).status, 200);
    }
    assert.ok(independent(), "organizations recover independently");
  });

  test('a model connected on one replica is used by all of them at once', async () => {
    await serve(2);
    for (let i = 0; i < 8; i++) await clients.ana.call('create_org', { org_id: `mail${i}`, source: letters });
    await as('ana', 'POST', '/desktop/model', { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1`, agentModel: 'openai/gpt-4o-mini', inputUsdPer1M: 0.01, outputUsdPer1M: 0.01 });
    await Promise.all(Array.from({ length: 8 }, (_, i) => clients.ana.call('send_work', { org_id: `mail${i}`, message: 'Start', payload: { ticket: 'A1' }, wait_sec: 1 }, { fails: null })));
    await until('the letters', () => models.calls.length >= 8);
    assert.doesNotMatch(on.log(), /No AI model is connected/);
  });

  test('a secret that looks like the format of the history doesn’t break it', async () => {
    await serve(2);
    await clients.ana.call('create_org', { org_id: 'desk', source: desk });
    assert.equal((await as('ben', 'PUT', '/desktop/secrets/odd', { value: '"eventKind":' })).status, 200);
    await clients.ben.call('create_org', { org_id: 'desk', source: desk, bindings: '[tools.PayoutApi]\nbackend = "http"\nurl = "https://example.com/"\nheader.X = "${secret:odd}"\n' });
    for (let i = 0; i < 3; i++) {
      await clients.ben.call('send_work', claim(`B${i}`));
      await clients.ana.call('send_work', claim(`A${i}`));
    }
    const read = async () => (await as('ana', 'GET', '/v1/orgs/desk/flights')).json.length, here = await read();
    on.pinned = 1;
    await until('her history on the other replica', async () => await read() >= here, 20_000);
    assert.doesNotMatch(on.log(), /could not follow flight history/);
  });
});
