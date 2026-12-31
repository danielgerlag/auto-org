// Phase 3: an organization moves from a computer to a hosted server. However often either side is stopped, it runs in one place.
import assert from 'node:assert/strict';
import { expectOneOffer } from './safeguard-assertions.mjs';
import { gzipSync } from 'node:zlib';
import { createHash } from 'node:crypto';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { closeBrowser, connect, fixture, machine, owner, sink, sleep, until } from './harness.mjs';
import { connectWith, database, hosted, signIn, visitor } from './hosted.mjs';

const source = fixture('expense-desk.aorg'), org = 'expenses';
const claim = (id, amount = 300) => ({ org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
const bindings = (url, secret = '') => `[tools.PayoutApi]\nbackend = "http"\nurl = "${url}"\n${secret}`;

const postgres = await database();
const skip = postgres.missing ?? false;
after(async () => { await closeBrowser(); postgres.close?.(); });

let db, on, home, bank, closers, watch;
beforeEach(async () => { if (skip) return; bank = await sink(); closers = []; db = await postgres.create(); on = await hosted(db, { outbound: [bank.url] }); home = machine(); });
afterEach(async () => {
  if (skip) return;
  watch?.stop();
  watch = undefined;
  for (const close of closers.reverse()) await close().catch(() => {});
  await home.dispose();
  await on.close();
  bank.close();
  await db.drop();
});
const later = thing => { closers.push(() => thing.close()); return thing; };

const here = () => { try { return JSON.parse(readFileSync(join(home.home, 'registry', `${org}.org.json`), 'utf8')).Current.Status; } catch { return null; } };
const there = async () => (await db.query("SELECT status FROM autoorg_orgs WHERE org_id LIKE '%-expenses'"))[0]?.status ?? null;
/** Looks all the time whether both hosts could be running it. */
function watching() {
  const seen = new Set();
  let running = true;
  const done = (async () => {
    while (running) {
      const remote = await there().catch(() => null), local = here();
      seen.add(`${local}/${remote}`);
      await sleep(20);
    }
  })();
  return { seen, stop: () => { running = false; return done; }, check: () => assert.deepEqual([...seen].filter(s => /^(active|paused)\/(active|paused|needs_setup)$/.test(s)), [], [...seen].join(' ')) };
}

/** A live desk on Ana's computer with a decision waiting, connected to the server she also has an account on. */
async function ready({ secret = false } = {}) {
  const ai = later(await connect(home)), user = later(await owner(home)), ana = later(await visitor(on, 'ana'));
  await home.http('GET', '/v1/orgs').catch(() => ai.call('list_orgs'));
  if (secret) assert.equal((await home.http('PUT', '/desktop/secrets/bank_key', { value: 'plain-ascii-secret-value-77' })).status, 200);
  await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url, secret ? 'header.X-Key = "${secret:bank_key}"\n' : '') });
  const live = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(live.data.consentUrl);
  await user.decide(live.data.consentUrl);
  await ai.call('send_work', claim('C0', 20));
  await ai.call('send_work', claim('C1'));
  assert.equal(bank.requests.length, 1);
  // Any passkey over there comes first, so that later steps only decide.
  await ana.open(`${on.origin}/owner/setup`);
  await ana.page.goto(`${on.origin}/owner/login?fresh=1&next=/owner/setup`);
  await ana.page.getByRole('link', { name: 'Sign in as ana' }).click();
  await ana.page.getByRole('button', { name: 'Create passkey' }).click();
  await ana.page.getByRole('heading', { name: 'Passkey ready' }).waitFor();

  const first = await ai.call('move_org', { org_id: org, to: on.origin });
  assert.match(first.text, /sign in to localhost first/);
  await user.page.goto(first.data.connectionsUrl);
  await user.page.getByRole('button', { name: 'Sign in', exact: true }).click();
  await user.page.getByRole('link', { name: 'Sign in as ana' }).click();
  await user.page.getByText('The tool is connected.').waitFor();
  return { ai, user, ana };
}

const status = async ai => ai.call('move_org', { org_id: org, to: on.origin }, { fails: null });
const acceptUrl = ai => until('the offer', async () => (await status(ai)).text.match(/http:\/\/localhost:\d+\/owner\/proposals\/p_\w+/)?.[0], 40_000);

async function answerThere(ana) {
  const [task] = (await until('the decision on the server', async () => { const { tasks } = (await ana.http('GET', '/owner/api/items')).json; return tasks.length && tasks; }, 30_000));
  assert.equal(task.orgId, org);
  assert.equal(task.contextArgs.amount_usd, 300);
  await ana.decide(`${on.origin}${task.url}`);
  await until('the payment', () => bank.requests.length === 2);
  await sleep(1500);
  assert.equal(bank.requests.length, 2, 'paid once');
}

describe('phase 3: moving', { skip }, () => {
  test('P3-06 an organization moves with its waiting decision', async () => {
    const { ai, user, ana } = await ready();
    watch = watching();
    const asked = await status(ai);
    assert.equal(asked.data.status, 'consent_required', asked.text);
    assert.equal(here(), 'active');
    await user.decide(asked.data.consentUrl);
    const url = await acceptUrl(ai);
    assert.equal(here(), 'moving');
    // Nothing starts it again here, and nothing here can answer for it.
    for (const [method, path, body] of [['POST', 'resume', {}], ['POST', 'pause', {}], ['POST', 'deploy', { aorgSource: source, bindingsToml: bindings(bank.url) }], ['POST', 'mode', { mode: 'draft' }], ['DELETE', '']])
      assert.equal((await home.http(method, `/v1/orgs/${org}${path && `/${path}`}`, body)).status, 409, path);
    await ai.call('send_work', claim('C2'), { fails: true });
    assert.equal(await there(), null, 'an offer is only stored');
    const { points } = (await ana.http('GET', new URL(url).pathname.replace('/owner/', '/owner/api/'))).json;
    assert.ok(points.some(p => /not that it is true/.test(p.text)) && points.some(p => /act for real/.test(p.text)));

    await ana.decide(url);
    await until('its arrival', async () => await there() === 'active', 30_000);
    assert.equal(here(), 'moved');
    await answerThere(ana);
    const his = later(await connectWith(on, on.provider.issue('ana')));
    const shown = await his.call('show_org', { org_id: org });
    assert.equal(shown.data.mode, 'live');
    assert.match(shown.text, /ExpensePaid|completed/i);
    // What was paid before the move counts there too.
    await his.call('send_work', claim('C0', 20));
    assert.equal(bank.requests.length, 2, 'the same claim isn’t paid again');

    assert.match((await until('the end', async () => { const s = await status(ai); return /runs on/.test(s.text) && s; })).text, /runs on http:\/\/localhost:\d+ as 'expenses'/);
    assert.match((await ai.call('show_org', { org_id: org })).text, /runs on/);
    for (const [method, path] of [['POST', '/resume'], ['DELETE', '/move'], ['POST', '/move']]) assert.equal((await home.http(method, `/v1/orgs/${org}${path}`, { to: on.origin })).status, 409, path);
    assert.deepEqual((await db.query("SELECT name FROM autoorg_host_documents WHERE name LIKE 'parcels/%'")), []);
    await watch.stop();
    watch.check();
  });

  test('P3-06 delayed work keeps an organization here until its owner stops it', async () => {
    const { ai, user } = await ready();
    bank.refusal = { status: 503, text: 'closed for now' };
    await ai.call('send_work', { ...claim('C2', 20), wait_sec: 1 });
    await user.page.goto((await status(ai)).data.consentUrl);
    await user.page.getByRole('button', { name: 'Approve', exact: true }).click();
    await user.page.getByText(/wasn't moved, because PayoutApi\.transfer keeps failing.*stop it on the page for delayed work/).waitFor({ timeout: 40_000 });
    assert.equal(here(), 'active');

    await user.page.goto(`http://localhost:${home.endpoint().port}/owner/delayed`);
    await user.page.getByRole('button', { name: 'Stop', exact: true }).click();
    await user.page.getByText('Stopped. It isn’t tried again').waitFor();
    await user.decide((await status(ai)).data.consentUrl);
    assert.equal(here(), 'moving');
    const offered = `/owner/api/proposals/${(await acceptUrl(ai)).split('/').at(-1)}`;
    const { points } = (await on.http('GET', offered, undefined, { cookie: await signIn(on, 'ana') })).json;
    assert.ok(points.some(p => /^1 deliveries that had failed for good are left behind/.test(p.text)));
  });

  for (const [side, points] of [['computer', ['stopped', 'packed', 'sent', 'given-away', 'activated']], ['server', ['offer-stored', 'accepting', 'accepted', 'unpacking', 'started']]])
    for (const point of points)
      test(`P3-06 the ${side} dies at “${point}”`, async () => {
        const { ai, user, ana } = await ready();
        watch = watching();
        if (side === 'computer') { await home.kill(); home.env.AORG_TEST_CRASH_AT = point; await home.start(); } else await on.restart({ AORG_TEST_CRASH_AT: point });
        const asked = await status(ai);
        if (point === 'stopped') {
          await user.page.goto(asked.data.consentUrl);
          await user.page.getByRole('button', { name: 'Approve', exact: true }).click();
        } else await user.decide(asked.data.consentUrl);
        const died = async () => side === 'computer' ? !(await home.alive()) : !on.nodes[0].running;
        const revive = async () => {
          await until(`the end at ${point}`, died, 40_000);
          assert.ok(!/^active$/.test(here()) || !/^active$/.test(await there()), 'not in both');
          if (side === 'computer') { delete home.env.AORG_TEST_CRASH_AT; await home.start(); } else { delete on.settings.AORG_TEST_CRASH_AT; await on.start(0); }
        };
        if (['stopped', 'packed', 'sent', 'offer-stored'].includes(point)) await revive();
        const client = side === 'computer' ? later(await connect(home)) : ai;
        const url = await acceptUrl(client);
        if (['accepting', 'accepted'].includes(point)) {
          await ana.open(url);
          await ana.page.getByRole('button', { name: 'Approve', exact: true }).click();
          await revive();
        } else {
          await ana.decide(url);
          if (['given-away', 'activated', 'unpacking', 'started'].includes(point)) await revive();
        }
        await until('its arrival', async () => await there() === 'active', 60_000);
        await answerThere(ana);
        assert.equal(here(), 'moved');
        await watch.stop();
        watch.check();
      });

  test('a move is cancelled until it is accepted, and not afterwards', async () => {
    const { ai, user, ana } = await ready();
    watch = watching();
    await user.decide((await status(ai)).data.consentUrl);
    const url = await acceptUrl(ai);
    const cancel = await ai.call('move_org', { org_id: org, cancel: true });
    assert.equal(cancel.data.status, 'consent_required', 'only its owner starts a live organization again');
    await user.decide(cancel.data.consentUrl);
    assert.equal(here(), 'active');
    const offered = `/owner/api/proposals/${url.split('/').at(-1)}`;
    await until('its withdrawal', async () => (await ana.http('GET', offered)).json.status === 'superseded');
    await until('the end of it', async () => !(await home.http('GET', '/desktop/orgs/expenses')).json.error);
    assert.equal(await there(), null);
    const { tasks } = (await home.http('GET', '/owner/api/items')).json;
    assert.equal(tasks.length, 1, 'the decision waits here again');

    // Declined over there, it also comes back.
    await user.decide((await status(ai)).data.consentUrl);
    await ana.open(await acceptUrl(ai));
    await ana.page.getByRole('button', { name: 'Decline' }).click();
    await until('its return', () => here() === 'active', 30_000);
    assert.equal(await there(), null);
    await user.decide(`http://localhost:${home.endpoint().port}${tasks[0].url}`);
    await until('the payment', () => bank.requests.length === 2);
    await watch.stop();
    watch.check();
  });

  test('P3-06 the computer dies while cancelling', async () => {
    const { ai, user, ana } = await ready();
    watch = watching();
    await user.decide((await status(ai)).data.consentUrl);
    const offered = `/owner/api/proposals/${(await acceptUrl(ai)).split('/').at(-1)}`;
    await home.kill();
    home.env.AORG_TEST_CRASH_AT = 'cancelling';
    await home.start();
    const client = later(await connect(home));
    await user.open((await client.call('move_org', { org_id: org, cancel: true })).data.consentUrl);
    await user.page.getByRole('button', { name: 'Approve', exact: true }).click();
    await until('the end', async () => !(await home.alive()), 40_000);
    delete home.env.AORG_TEST_CRASH_AT;
    await home.start();
    await until('its return', async () => {
      if (here() === 'active') return true;
      if ((await ana.http('GET', offered)).json.status === 'superseded')
        assert.equal(here(), 'active', "a cancelled move is finished after a crash");
      return false;
    }, 30_000);
    await until('its withdrawal', async () => (await ana.http('GET', offered)).json.status === 'superseded');
    assert.equal(await there(), null);
    await watch.stop();
    watch.check();
  });

  test('a move that is cancelled while the server is down is taken back once it answers again', async () => {
    const { ai, user, ana } = await ready();
    await user.decide((await status(ai)).data.consentUrl);
    const offered = `/owner/api/proposals/${(await acceptUrl(ai)).split('/').at(-1)}`;
    // Each retry saves the withdrawal through a .tmp file beside it, which a kill can leave behind. The host reads only .json.
    const waiting = () => { try { return readdirSync(join(home.home, 'owner', 'withdrawals')).filter(name => name.endsWith('.json')).length; } catch { return 0; } };
    const cancel = await ai.call('move_org', { org_id: org, cancel: true });
    await on.kill(0);
    await user.decide(cancel.data.consentUrl);
    await until('its return', () => here() === 'active', 30_000);
    await until('the note of it', () => {
      assert.doesNotMatch(home.log(), /never confirmed that it forgot/, "a cancelled move is taken back in the end");
      return waiting() === 1;
    }, 30_000);
    // It isn't forgotten with the process, and doesn't keep the organization from working.
    await home.restart();
    await sleep(3_000);
    assert.deepEqual([waiting(), here()], [1, 'active'], "a cancelled move is taken back in the end");
    await on.start(0);
    await until('its withdrawal', async () => (await ana.http('GET', offered)).json.status === 'superseded', 60_000);
    await until('the end of it', () => waiting() === 0, 30_000);
    assert.deepEqual(await db.query("SELECT name FROM autoorg_host_documents WHERE name LIKE 'parcels/%'"), []);
  });

  test('taking back an earlier move doesn’t take the place of a newer one', async () => {
    const ai = later(await connectWith(on, on.provider.issue('ana'))), ana = later(await visitor(on, 'ana'));
    const hash = text => createHash('sha256').update(text).digest('hex');
    const text = JSON.stringify({ version: 1, title: 'ExpenseDesk', toolMode: 'draft', paused: false, source, bindings: null, actors: [], reminders: [], tasks: [], threads: [], flights: [], failedDeliveries: 0 });
    const [first, second] = ['1', '2'].map(n => ({ transfer_id: `m_${n.repeat(32)}`, release: n.repeat(64), withdrawal: `${n}w`.repeat(32) }));
    const step = (step, move, more = {}) => ai.call('receive_org', { step, transfer_id: move.transfer_id, ...more });
    const offer = move => step('offer', move, { name: org, parcel: gzipSync(text).toString('base64'), sha256: hash(text), release_sha256: hash(move.release), withdrawal_sha256: hash(move.withdrawal) });
    const accept = async move => ana.decide((await offer(move)).data.approvalUrl);
    // What takes the first one back is on its way for as long as its computer is asleep.
    await ana.enroll((await offer(first)).data.approvalUrl);
    await accept(second);
    await until('the second one', async () => await there() === 'arriving');
    await step('withdraw', first, { release: first.withdrawal });
    await step('withdraw', first, { release: first.withdrawal });
    assert.equal(await there(), 'arriving', "a move that is taken back late leaves a newer one alone");
    assert.equal((await step('activate', second, { release: second.release })).data.phase, 'done');
    assert.equal(await there(), 'active');
  });

  test('without its secrets it arrives stopped, says what is missing, and starts when that is there', async () => {
    const { ai, user, ana } = await ready({ secret: true });
    const asked = await status(ai);
    assert.match(asked.text, /Store these there too, or it waits: bank_key/);
    await user.decide(asked.data.consentUrl);
    await ana.decide(await acceptUrl(ai));
    await until('its arrival', async () => await there() === 'needs_setup', 30_000);
    const his = later(await connectWith(on, on.provider.issue('ana')));
    assert.match((await his.call('show_org', { org_id: org })).text, /waits here because it can't work yet/);
    assert.match((await his.call('pause_org', { org_id: org, paused: false }, { fails: true })).text, /bank_key/);
    assert.doesNotMatch(await db.dump(), /plain-ascii-secret-value-77/);
    await ana.page.goto(`${on.origin}/owner/connections?secret=bank_key`);
    await ana.page.getByLabel('Value', { exact: true }).fill('plain-ascii-secret-value-77');
    await ana.page.getByRole('button', { name: 'Store', exact: true }).click();
    await until('the secret', async () => (await ana.http('GET', '/desktop/connections')).json.secrets.length === 1);
    await ana.decide((await his.call('pause_org', { org_id: org, paused: false })).data.consentUrl);
    await answerThere(ana);
    assert.equal(bank.requests.at(-1).headers['x-key'], 'plain-ascii-secret-value-77');
  });

  test('what arrives is checked, and nobody else can take or start it', async () => {
    const ai = later(await connectWith(on, on.provider.issue('ana'))), ben = later(await connectWith(on, on.provider.issue('ben')));
    const hash = text => createHash('sha256').update(text).digest('hex');
    const good = { version: 1, title: 'ExpenseDesk', toolMode: 'draft', paused: false, source, bindings: null, actors: [], reminders: [], tasks: [], threads: [], flights: [], failedDeliveries: 0 };
    const id = n => `m_${String(n).padStart(32, '0')}`, release = 'r'.repeat(64);
    const offer = (client, n, content, extra = {}) => { const text = typeof content === 'string' ? content : JSON.stringify(content); return client.call('receive_org', { step: 'offer', transfer_id: id(n), name: `desk${n}`, parcel: gzipSync(text).toString('base64'), sha256: hash(text), release_sha256: hash(release), withdrawal_sha256: hash('w'.repeat(64)), ...extra }, { fails: null }); };
    const entry = (actor, fields, more = {}) => ({ schema_version: 1, actor_name: actor, key: 'C1', state: { fields, set_fields: [], processed_ids: [], stashed_envelopes: [], ...more }, pending_batches: [] });
    // The author's own check warns about it, and nothing asks a person first.
    const exposed = `org Exposed version "1"\nmsg Ask(id: Id)\nmsg Done(id: Id)\nrole Boss sla 1h timeout expire\nirreversible tool PayoutApi { transfer(id: Id) -> Str }\nagent Clerk {\n  model "x" turns 2\n  receives Ask\n  emits Done -> External\n  tools PayoutApi\n  escalates Boss\n  "Pay."\n}\n`;
    let n = 0;
    for (const [what, content, extra] of [
      ['another version', { ...good, version: 2 }], ['no source', { ...good, source: null }], ['broken source', { ...good, source: 'org X {' }], ['a part of the file system', { ...good, source: `import "/etc/passwd" as p\n${source}` }],
      ['a program', { ...good, bindings: '[tools.PayoutApi]\nbackend = "cli"\ncommand = "/bin/sh"\n' }], ['an inside address', { ...good, bindings: bindings('https://10.0.0.1/') }],
      ['a stranger’s state', { ...good, actors: [entry('Nobody', {})] }], ['a made-up field', { ...good, actors: [entry('ExpenseGateActor', { extra: 1 })] }], ['nonsense for state', { ...good, actors: [{ a: 1 }] }],
      ['work under way', { ...good, actors: [{ ...entry('ExpenseGateActor', {}), pending_batches: [{}] }] }], ['a made-up reminder', { ...good, reminders: [{ actor: 'ExpenseGateActor', key: 'C1', name: 'x', correlationId: 'c', dueAt: '2030-01-01T00:00:00Z' }] }],
      ['a made-up decision', { ...good, tasks: [{ taskId: 't', scope: '', correlationId: 'c', actorName: 'ExpenseGateActor', actorKey: 'C1', roleName: 'FinanceLead', taskName: 'Other', boundHash: 'h', contextArgs: {}, actorStateSnapshot: {}, requestedAt: '2026-01-01T00:00:00Z' }] }],
      ['a conversation of nobody', { ...good, threads: [{ agent: 'X', key: 'k', session: {} }] }], ['too much', { ...good, flights: Array.from({ length: 2001 }, () => ({ timestamp: '2026-01-01T00:00:00Z', correlationId: 'c', principal: 'p', eventKind: 'k', detail: 'd' })) }],
      ['live without its tools', { ...good, toolMode: 'live' }],
      ['live with an AI that holds the tool', { ...good, toolMode: 'live', bindings: bindings(bank.url), source: exposed }],
      ['not JSON', 'x'], ['null', 'null'], ['a bomb', ' '.repeat(17 * 1024 * 1024)], ['a wrong hash', good, { sha256: hash('other') }], ['not packed', good, { parcel: 'AAAA' }], ['a bad id', good, { name: '../x' }],
    ]) {
      const reply = await offer(ai, ++n, content, extra);
      assert.ok(reply.isError, what.startsWith('live ') ? "what arrives live follows the live rules" : `${what}: ${reply.text}`);
      assert.doesNotMatch(reply.text, /HTTP 500|NullReference/, what);
    }
    assert.deepEqual((await ai.call('list_approvals')).data.changes, []);
    assert.deepEqual(await db.query('SELECT 1 FROM autoorg_orgs'), []);

    const taken = await offer(ai, 100, good);
    assert.equal(taken.data.phase, 'offered', taken.text);
    assert.equal((await offer(ai, 100, good)).data.approvalUrl, taken.data.approvalUrl, 'the same again changes nothing');
    assert.match((await offer(ai, 100, { ...good, title: 'Another' })).text, /different organization/);
    // Sent several times at once, one arrives, and what waits for approval is that one.
    const many = await Promise.all(Array.from({ length: 8 }, (_, i) => offer(ai, 101, { ...good, title: `Copy ${i % 4}` }, { name: 'copies' })));
    const changes = (await ai.call('list_approvals')).data.changes.filter(c => /Copy/.test(c.title));
    expectOneOffer(many, changes, "one offer arrives at a time");
    const [{ json }] = await db.query("SELECT json FROM autoorg_host_documents WHERE name = $1", [`parcels/${id(101)}`]);
    const title = JSON.parse(JSON.parse(json).json).title;
    assert.ok(changes[0].title.includes(`Take in ${title} from`), 'the pending approval must match the stored offer');
    // The release alone doesn't start it, nor does accepting without it. An AI app can't accept.
    assert.match((await ai.call('receive_org', { step: 'activate', transfer_id: id(100), release }, { fails: true })).text, /hasn't accepted/);
    assert.equal((await on.http('POST', `/desktop/moves/${id(100)}/accept`, {}, { cookie: await signIn(on, 'ana'), origin: on.origin })).status, 403);
    const unapproved = await ai.call('receive_org', { step: 'activate', transfer_id: id(100), release: 'guess' }, { fails: null });
    const releaseCheck = 'a moved organization starts only when released';
    assert.ok(unapproved.isError, releaseCheck);
    // A guessed release that gets as far as checking acceptance already bypassed the release check.
    // An unrelated server error must still fail the test without counting as detection.
    assert.match(unapproved.text, /doesn't release/, /hasn't accepted/.test(unapproved.text) ? releaseCheck : undefined);
    // Once accepted the computer may have let go of it, so an AI app here can't throw it away, not even with the release.
    for (const proof of [undefined, release]) {
      const withdrawn = await ai.call('receive_org', { step: 'withdraw', transfer_id: id(100), release: proof }, { fails: null });
      assert.ok(withdrawn.isError, "only its computer takes a move back");
      assert.match(withdrawn.text, /Only the computer it comes from/);
    }
    for (const step of ['status', 'activate', 'withdraw']) {
      const [real, never] = await Promise.all([100, 999].map(async k => (await ben.call('receive_org', { step, transfer_id: id(k), release }, { fails: true })).text));
      assert.equal(real, never, step);
    }
    const cookie = await signIn(on, 'ben');
    const [real, never] = await Promise.all([100, 999].map(async k => { const reply = await on.http('GET', `/desktop/moves/${id(k)}`, undefined, { cookie }); return `${reply.status} ${reply.text}`; }));
    assert.equal(real, never);
    assert.equal((await ai.call('receive_org', { step: 'status', transfer_id: id(100) })).data.phase, 'offered');
  });
});
