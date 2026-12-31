// Phase 2 acceptance: the owner connects a model and outside tools; keys never leave the secret store and spending stays limited.
import assert from 'node:assert/strict';
import { expectCountedSpend, expectDenial } from './safeguard-assertions.mjs';
import { existsSync, readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { modelService, protectedTool } from './fakes.mjs';
import { closeBrowser, connect, filesWith, fixture, machine, owner, root, sink, sleep, until } from './harness.mjs';

const helpdesk = fixture('helpdesk.aorg');
let on, ai, user, models, closers;
/** Every MCP message in either direction. */
let traffic;

beforeEach(async () => {
  on = machine();
  models = await modelService();
  on.env.AORG_OPENROUTER_URL = on.env.AORG_COPILOT_URL = models.origin;
  closers = [async () => models.close()];
  traffic = [];
  ai = await connect(on);
  closers.push(ai.close);
  const { transport } = ai, receive = transport.onmessage, send = transport.send.bind(transport);
  transport.onmessage = (message, ...rest) => { traffic.push(JSON.stringify(message)); receive(message, ...rest); };
  transport.send = (message, ...rest) => { traffic.push(JSON.stringify(message)); return send(message, ...rest); };
  user = await owner(on);
  closers.push(user.close);
});
afterEach(async () => {
  for (const close of closers.reverse()) await close().catch(() => {});
  await on.dispose();
});
after(closeBrowser);

const show = async org => (await ai.call('show_org', { org_id: org })).text;
const work = (org, message, payload, wait_sec = 20) => ai.call('send_work', { org_id: org, message, payload, wait_sec });
/** Work that is expected to fail: the organization keeps retrying, so don't wait for it. */
const attempt = (...args) => work(...args, 2).catch(() => {});
const says = text => user.page.getByRole('status').getByText(text).waitFor();
const press = name => user.page.getByRole('button', { name, exact: true }).click();
const secretsFile = () => join(on.home, 'owner', 'secret-values.json');
const stored = () => { try { return JSON.parse(readFileSync(secretsFile(), 'utf8')); } catch { return {}; } };

async function connections(query = '') {
  await ai.call('list_orgs');
  const { json } = await on.http('POST', '/owner/api/ticket', { next: `/owner/connections${query}` });
  await user.page.goto(json.url);
  await user.page.getByRole('heading', { name: 'Connections' }).waitFor();
}

async function signInToModel() {
  const link = await ai.call('connect_model', { provider: 'openrouter' });
  await user.page.goto(link.data.connectionsUrl);
  await press('Sign in with OpenRouter');
  await user.page.getByRole('link', { name: 'Allow' }).click();
  await says('Your AI model is connected.');
}

async function goLive(org, { enroll = true } = {}) {
  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  if (enroll) await user.enroll(proposal.data.consentUrl);
  await user.decide(proposal.data.consentUrl);
  assert.equal((await ai.call('show_org', { org_id: org })).data.mode, 'live');
  return proposal;
}

async function addSecret(name, value) {
  await connections(`?secret=${name}`);
  await user.page.getByLabel('Value', { exact: true }).fill(value);
  await press('Store');
  await says(`${name} is stored.`);
}

/** An organization that uses the tool, built from what connect_tool returned. */
const notesDesk = tool => fixture('notes-desk.aorg').replace('// TOOLS', tool.data.aorg);

async function connectNotes(service) {
  const asked = await ai.call('connect_tool', { name: 'Notes', url: service.url });
  assert.equal(asked.data.status, 'sign_in_required');
  await user.page.goto(asked.data.connectionsUrl);
  await press('Sign in');
  await user.page.getByRole('link', { name: 'Allow' }).click();
  await says('The tool is connected.');
  return ai.call('connect_tool', { name: 'Notes', url: service.url });
}

describe('phase 2: connections', () => {
  test('P2-08 without a model the rest runs; signing in connects it without losing state', async () => {
    const created = await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    assert.match(created.text, /It uses AI \(Writer, Urgency\) and no AI model is connected/);
    assert.match((await ai.call('verify_org', { source: helpdesk })).text, /needs a connected model/);
    assert.equal((await work('desk', 'Ping', { ticket: 'T1' })).data.outputs[0].msgType, 'Pong');
    await work('desk', 'Ask', { ticket: 'T1', text: 'Is anyone there?' });
    assert.match(await show('desk'), /No AI model is connected, so this agent can't run/);
    const refused = await ai.call('propose_change', { org_id: 'desk', go_live: true }, { fails: true });
    assert.match(refused.text, /can't go live yet.*no AI model is connected/);
    assert.match((await ai.call('connect_model')).text, /No AI model is connected/);

    await signInToModel();
    const connected = await ai.call('connect_model');
    assert.equal(connected.data.connected, true);
    assert.match(connected.text, /OpenRouter is connected/);
    const state = (await on.http('GET', '/v1/orgs/desk/state/Desk/T1')).text;
    assert.match(state, /asked/, 'the draft kept what it knew');
    assert.equal((await work('desk', 'Ask', { ticket: 'T2', text: 'And now?' })).data.outputs[0].msgType, 'Answered');
    assert.deepEqual((await work('desk', 'Check', { ticket: 'T2', text: 'It is on fire' })).data.outputs.map(o => o.payload.urgent), [true]);
    assert.deepEqual([...new Set(models.calls.map(call => call.key))], [...models.keys]);
    assert.deepEqual([...new Set(models.calls.map(call => call.model))].sort(), ['openai/gpt-4o-mini', '~anthropic/claude-sonnet-latest']);
    assert.doesNotMatch(await show('desk'), /AI:/);

    const proposal = await goLive('desk');
    assert.match(proposal.text, /spend up to \$2\.00 a day on AI with OpenRouter/);
    assert.equal((await work('desk', 'Ask', { ticket: 'T1', text: 'Live?' })).data.outputs[0].msgType, 'Answered');
    assert.deepEqual(user.problems, []);
  });

  test('P2-08 a declined, forged or repeated sign-in stores nothing and says why', async () => {
    const callback = params => `http://localhost:${on.endpoint().port}/owner/model/callback?${new URLSearchParams(params)}`;
    await connections('?model=openrouter');
    await press('Sign in with OpenRouter');
    await user.page.getByRole('link', { name: 'Deny' }).click();
    await says(/You declined/);
    await user.page.goto(callback({ code: 'stolen', state: 'guessed' }));
    await says(/wasn’t started here/);
    await user.page.goto(callback({ code: 'stolen' }));
    await says(/wasn’t started here/);
    assert.equal(models.exchanges, 0, 'a code without its state is never sent on');

    await press('Sign in with OpenRouter');
    await user.page.getByRole('link', { name: 'Allow' }).waitFor();
    const state = new URL(models.lastCallback).searchParams.get('state');
    await user.page.goto(callback({ code: 'wrong', state }));
    await says(/didn’t accept that sign-in/);
    assert.deepEqual(stored(), {});
    assert.equal((await ai.call('connect_model')).data.connected, false);

    await signInToModel();
    const before = stored();
    await user.page.goto(models.lastCallback);
    await says(/already used/);
    assert.deepEqual(stored(), before);
    assert.equal(models.exchanges, 2);
  });

  test('P2-08 Copilot or an own key can be used instead, and a rejected key is not stored', async () => {
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    await connections('?model=copilot');
    const token = models.issue();
    const connectWith = async key => {
      await user.page.getByLabel('GitHub token').fill(key);
      await press('Connect Copilot');
    };
    await connectWith('ghp_not_a_real_token');
    await user.page.getByText(/didn't accept that key/).waitFor();
    assert.deepEqual(stored(), {});
    await connectWith(token);
    await says('GitHub Copilot is connected.');
    assert.equal((await work('desk', 'Ask', { ticket: 'T1', text: 'Hello?' })).data.outputs[0].msgType, 'Answered');
    assert.deepEqual(models.calls.map(call => call.key), [token, token]);
    const text = await show('desk');
    assert.match(text, /GitHub Copilot, which doesn't support judges/);
    assert.match(text, /price of claude-haiku-5\.5 isn't known/);
    assert.match((await ai.call('propose_change', { org_id: 'desk', go_live: true }, { fails: true })).text, /doesn't support judges/);

    await user.page.getByText('Your own key').click();
    const own = models.issue();
    await user.page.getByLabel('Key', { exact: true }).fill(own);
    await user.page.getByLabel('Service address').fill(models.origin.replace('127.0.0.1', 'localhost'));
    await user.page.getByLabel('Model for agents').last().fill('local-model');
    await press('Connect');
    await says('The service is connected.');
    await work('desk', 'Check', { ticket: 'T1', text: 'Hello?' });
    assert.deepEqual([models.calls.at(-1).key, models.calls.at(-1).model], [own, 'local-model']);
    await press('Disconnect');
    await says(/its key removed/);
    assert.deepEqual(stored(), {});
  });

  test('P2-09 no secret leaves the secret store', async () => {
    const service = await protectedTool({ expiresIn: 1 }), echo = await sink();
    closers.push(async () => service.close(), async () => echo.close());
    const typed = 'tv-9f2c"\\ü-super-secret-value';
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    const answer = await work('desk', 'Ask', { ticket: 'T1', text: 'What is the key?' });
    assert.match(JSON.stringify(answer.data.outputs), /Answered with \[secret\]/, "secrets are redacted");

    const tool = await connectNotes(service);
    await addSecret('echo_key', typed);
    const source = notesDesk(tool);
    await ai.call('create_org', { org_id: 'notes', source, bindings: tool.data.bindings });
    await goLive('notes');
    await sleep(1100);
    assert.match(JSON.stringify((await work('notes', 'FindNote', { note_id: 'N1', text: 'x' })).data.outputs), /search done as Bearer \[secret\]/);

    // The same organization with a service that fails by repeating the header it was sent.
    const { createServer } = await import('node:http');
    const failing = createServer((request, response) => { request.resume(); response.writeHead(400, { 'Content-Type': 'text/plain' }).end(`bad key ${Buffer.from(request.headers['x-key'] ?? '', 'latin1')}`); });
    await new Promise(done => failing.listen(0, '127.0.0.1', done));
    closers.push(async () => { failing.closeAllConnections(); failing.close(); });
    const plain = 'plain-ascii-secret-value-77';
    await addSecret('plain_key', plain);
    const bindings = ['NotesRead', 'NotesIrreversible'].map(name => `[tools.${name}]\nbackend = "http"\nurl = "http://127.0.0.1:${failing.address().port}"\nheader.X-Key = "\${secret:plain_key}"\n`).join('');
    await ai.call('create_org', { org_id: 'failing', source, bindings });
    await goLive('failing', { enroll: false });
    await attempt('failing', 'FindNote', { note_id: 'N1', text: 'x' });
    await attempt('failing', 'KeepNote', { note_id: 'N2', text: 'x' });
    await until('the failure to be recorded', () => /bad key/.test(on.log()));

    // A key the service stops accepting comes back in its error.
    for (const key of models.keys) models.keys.delete(key);
    await attempt('desk', 'Ask', { ticket: 'T2', text: 'Still there?' });
    assert.match(await show('desk'), /no longer accepts the stored key/);

    service.revoke();
    await attempt('notes', 'FindNote', { note_id: 'N3', text: 'x' });
    for (const org of ['desk', 'notes', 'failing']) {
      await show(org);
      for (const path of ['flights', 'correlations', 'telemetry', 'inbox', 'outbox']) await ai.call('mission_read', { path: `/v1/orgs/${org}/${path}` }).catch(() => {});
    }
    await ai.call('list_orgs');
    await ai.call('list_approvals');
    await connections();
    const page = await user.page.content(), listed = (await on.http('GET', '/desktop/connections')).text;
    await on.kill();
    const partial = `${secretsFile()}.${'a'.repeat(32)}.tmp`; // a save the kill cut off
    writeFileSync(partial, plain);
    await on.start();
    assert.equal(existsSync(partial), false, 'the next start removes an unfinished save');
    await show('notes');

    const secrets = [...models.secrets, ...service.secrets, typed, plain];
    assert.ok(secrets.length >= 7);
    const kept = readFileSync(secretsFile(), 'utf8');
    assert.ok(kept.includes([...models.secrets][0]) && kept.includes(plain));
    for (const value of secrets) for (const form of [value, JSON.stringify(value).slice(1, -1), encodeURIComponent(value), Buffer.from(value).toString('base64')]) {
      assert.deepEqual(filesWith(on, form), [], 'files');
      assert.ok(!traffic.some(message => message.includes(form)), 'MCP messages');
      assert.ok(!page.includes(form) && !listed.includes(form), 'owner page');
    }
    if (process.platform !== 'win32') assert.equal(statSync(secretsFile()).mode & 0o777, 0o600);
  });

  test('P2-10 calls stop at the limit, also when they run at the same time', async () => {
    models.price = { prompt: 10, completion: 100 };
    models.usage = { prompt_tokens: 1000, completion_tokens: 900 };
    models.hold = 100;
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    await connections();
    await user.page.getByLabel('Daily limit in US dollars').fill('1.9');
    await press('Set limit');
    await says('The limit was changed.');

    // Each call costs $0.10 but could cost over $1.60, so only one fits beside what is spent.
    await Promise.all(Array.from({ length: 12 }, (_, i) => work('desk', 'Ask', { ticket: `T${i}`, text: 'Hello?' })));
    await until('the limit', async () => {
      const desk = await show('desk');
      const made = models.calls.length;
      if (made < 2 || models.running !== 0) return false;
      const reply = await on.http('GET', '/desktop/connections');
      if (models.calls.length !== made) return false;
      expectCountedSpend(reply, made, models.cost(), "spending is counted");
      return /daily limit is reached/.test(desk);
    }, 30_000);
    // The summary shows only the latest events, so the reason is looked up in all of them.
    await until('the reason', async () => /The daily AI spending limit of \$1\.90 is reached/.test((await on.http('GET', '/v1/orgs/desk/flights')).text));
    const finalReading = await on.http('GET', '/desktop/connections');
    const made = models.calls.length;
    assert.equal(models.running, 0, 'expected the model requests to have finished');
    expectCountedSpend(finalReading, made, models.cost(), "spending is counted");
    assert.equal(models.mostRunning, 1, 'a call waits for the reservation of the one before it');
    for (const call of models.calls) assert.ok(call.limit > 0 && call.limit <= 16384);
    const text = await show('desk');
    assert.match(text, /AI spending today: \$\d\.\d\d of \$1\.90/);

    await on.restart();
    await work('desk', 'Ask', { ticket: 'after', text: 'Hello?' });
    assert.equal(models.calls.length, made, 'a restart does not start the day over');
    await ai.call('delete_org', { org_id: 'desk' });
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    const spent = (await on.http('GET', '/desktop/connections')).json.spending[0].status;
    assert.equal(spent.dailyUsd, 2, 'a new organization has the default limit');
    assert.ok(Math.abs(spent.todayUsd - models.cost()) < 0.001, 'and what was spent today still counts');
  });

  test('P2-08 changing the model under a live organization needs the passkey', async () => {
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    const early = await on.http('POST', '/desktop/model', { provider: 'openrouter' });
    assert.equal(early.status, 200);
    await goLive('desk');
    const [first] = models.keys;
    for (const body of [{ provider: 'openrouter' }, { provider: 'api_key', key: models.issue(), endpoint: models.origin }])
      assert.equal((await on.http('POST', '/desktop/model', body)).json.code, 'owner_required');
    assert.equal((await on.http('DELETE', '/desktop/model')).status, 409);
    await user.page.goto(early.json.url);
    await user.page.getByRole('link', { name: 'Allow' }).click();
    await says(/Nothing was stored/);
    assert.equal(stored()['model.key'], first, 'a sign-in started before it was live can’t change it');

    await connections('?model=openrouter');
    await press('Sign in with OpenRouter');
    await user.page.getByRole('link', { name: 'Allow' }).click();
    await says('Your AI model is connected.');
    assert.notEqual(stored()['model.key'], first);
    await work('desk', 'Ask', { ticket: 'T1', text: 'Hello?' });
    assert.equal(models.calls.at(-1).key, stored()['model.key']);
  });

  test('the model on the approval page is the one that goes live', async () => {
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    const proposal = await ai.call('propose_change', { org_id: 'desk', go_live: true });
    await user.enroll(proposal.data.consentUrl);
    await user.page.goto(proposal.data.consentUrl);
    const swap = { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1`, agentModel: 'someone/else' };
    assert.equal((await on.http('POST', '/desktop/model', swap)).status, 200, 'only a draft uses it');
    const done = user.page.getByRole('heading', { name: 'Done', exact: true });
    await press('Approve');
    await done.or(user.page.getByRole('alert')).first().waitFor();
    assert.equal(await done.isVisible(), false, "an approval covers the connections shown");
    await user.page.getByText(/changed after this was proposed/).waitFor();
    assert.equal((await ai.call('show_org', { org_id: 'desk' })).data.mode, 'draft');

    // A change that was allowed for a draft, but finishes only after the organization went live.
    let answer;
    const slow = createServer((request, response) => { answer = () => { response.setHeader('Content-Type', 'application/json'); response.end('{"data":[]}'); }; });
    await new Promise(done => slow.listen(0, '127.0.0.1', done));
    closers.push(async () => { slow.closeAllConnections(); slow.close(); });
    const kept = stored()['model.key'];
    const late = on.http('POST', '/desktop/model', { ...swap, key: models.issue(), endpoint: `http://127.0.0.1:${slow.address().port}` });
    await until('the key check', () => answer);
    await goLive('desk', { enroll: false });
    answer();
    assert.notEqual((await late).status, 200, "a slow connection change is checked again");
    assert.equal(stored()['model.key'], kept);
  });

  test('a path in another letter case is not a way around the passkey', async () => {
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    await goLive('desk');
    const calls = [
      ['PUT', '/desktop/orgs/desk/spend', { dailyUsd: 500 }], ['POST', '/desktop/model', { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1` }],
      ['DELETE', '/desktop/model'], ['PUT', '/desktop/secrets/some-key', { value: 'some-value' }], ['POST', '/desktop/tools/inspect', { name: 'X', command: '/usr/bin/true' }],
      ['POST', '/v1/orgs/desk/mode', { mode: 'draft' }], ['POST', '/v1/orgs/desk/deploy', { aorgSource: helpdesk }], ['DELETE', '/v1/orgs/desk'],
    ];
    for (const [method, path, body] of calls) {
      const segments = path.split('/');
      for (let i = 1; i < segments.length; i++) {
        if (['desk', 'some-key'].includes(segments[i])) continue; // names, where case makes it another one
        const changed = segments.with(i, segments[i].toUpperCase()).join('/');
        expectDenial((await on.http(method, changed, body)).status, 403, `paths are matched exactly: ${method} ${changed}`);
      }
    }
    assert.equal((await on.http('GET', '/desktop/connections')).json.spending[0].status.dailyUsd, 2);
    assert.equal((await ai.call('show_org', { org_id: 'desk' })).data.mode, 'live');
  });

  test('a service that reports impossible usage earns no credit', async () => {
    models.price = { prompt: 10, completion: 100 };
    models.usage = { prompt_tokens: 1000, completion_tokens: -1_000_000 };
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    await work('desk', 'Ask', { ticket: 'T1', text: 'Hello?' });
    assert.ok(models.calls.length > 0);
    assert.ok((await on.http('GET', '/desktop/connections')).json.spending[0].status.todayUsd > 0, "spending never goes down");
  });

  test('P2-10 raising the limit needs the passkey, lowering it does not', async () => {
    await signInToModel();
    await ai.call('create_org', { org_id: 'desk', source: helpdesk });
    await goLive('desk');
    const set = dailyUsd => on.http('PUT', '/desktop/orgs/desk/spend', { dailyUsd });
    assert.equal((await set(1)).status, 200);
    const raise = await set(500);
    expectDenial(raise.status, 403, "raising a spending limit needs the owner");
    assert.equal(raise.json?.code, 'owner_required');
    for (const bad of [-1, 'lots', 1e9]) assert.equal((await set(bad)).status, 422);
    await connections();
    await user.page.getByText('$1.00 used today').waitFor();
    await user.page.getByLabel('Daily limit in US dollars').fill('5');
    await press('Set limit');
    await says('The limit was changed.');
    assert.match(await show('desk'), /of \$5\.00/);
  });

  test('P2-11 a signed-in tool survives expiry, and a withdrawn permission asks to reconnect', async () => {
    const service = await protectedTool();
    closers.push(async () => service.close());
    const refused = await ai.call('connect_tool', { name: 'Notes', url: service.url });
    await user.page.goto(refused.data.connectionsUrl);
    await press('Sign in');
    await user.page.getByRole('link', { name: 'Deny' }).click();
    await says(/You declined/);
    assert.deepEqual(stored(), {});

    const tool = await connectNotes(service);
    assert.deepEqual(tool.data.operations.map(o => [o.name, o.effect]), [['search', 'readonly'], ['add_note', 'irreversible']]);
    assert.ok(service.authorizations.every(asked => asked.code_challenge_method === 'S256' && asked.resource === service.url && asked.state.length > 20));
    assert.ok(service.tokenRequests.every(form => form.resource === service.url));
    assert.match(service.registrations[0].redirect_uris[0], /^http:\/\/localhost:\d+\/owner\/tools\/callback$/);

    await ai.call('create_org', { org_id: 'notes', source: notesDesk(tool), bindings: tool.data.bindings });
    await work('notes', 'KeepNote', { note_id: 'D1', text: 'draft' });
    assert.equal(service.calls.length, 0, 'drafts simulate it');
    const proposal = await goLive('notes');
    assert.match(proposal.text, /It acts as you in: Notes/);
    assert.equal((await work('notes', 'KeepNote', { note_id: 'N1', text: 'one' })).data.status, 'completed');
    assert.deepEqual([service.calls.at(-1).tool, service.calls.at(-1).args], ['add_note', { text: 'one' }]);
    assert.ok(service.calls.at(-1).headers['idempotency-key']);

    service.failRefresh = 1;
    service.expire();
    await Promise.all(['N2', 'N3', 'N4', 'N5'].map(id => attempt('notes', 'KeepNote', { note_id: id, text: id })));
    await until('the notes to arrive', () => service.calls.filter(call => call.tool === 'add_note').length >= 5);
    assert.equal(service.refreshes, 1, 'one renewal for all of them');
    assert.equal(service.reused, 0);
    assert.doesNotMatch(await show('notes'), /Reconnect/, 'a sign-in server that is briefly down is not a withdrawn permission');

    await on.restart();
    service.expire();
    assert.equal((await work('notes', 'FindNote', { note_id: 'N6', text: 'x' })).data.status, 'completed', 'the renewed sign-in was stored');

    service.revoke();
    await attempt('notes', 'KeepNote', { note_id: 'N7', text: 'later' });
    assert.match(await until('the reconnect request', async () => { const text = await show('notes'); return /Reconnect: /.test(text) && text; }), /sign in again to Notes/);
    const done = service.calls.length;
    await connections();
    await user.page.getByText('You need to sign in again').waitFor();
    // Which account a live organization acts with is the owner's decision.
    assert.equal((await on.http('POST', '/desktop/tools/Notes/sign-in', {})).json.code, 'owner_required');
    await press('Sign in again');
    await user.page.getByRole('link', { name: 'Allow' }).click();
    await says('The tool is connected.');
    assert.doesNotMatch(await show('notes'), /Reconnect/);
    assert.equal((await work('notes', 'KeepNote', { note_id: 'N8', text: 'back' })).data.status, 'completed');
    assert.ok(service.calls.length > done);
    assert.equal((await on.http('DELETE', '/desktop/tools/Notes')).status, 409, 'a live organization uses it');
    assert.deepEqual(user.problems, []);
  });

  test('P2-11 a sign-in answered by a different server is refused', async () => {
    const service = await protectedTool();
    closers.push(async () => service.close());
    service.issuer = 'https://elsewhere.example';
    const asked = await ai.call('connect_tool', { name: 'Notes', url: service.url });
    await user.page.goto(asked.data.connectionsUrl);
    await press('Sign in');
    await user.page.getByRole('link', { name: 'Allow' }).click();
    await says(/didn’t work/);
    assert.deepEqual(stored(), {});
    assert.equal(service.tokenRequests.length, 0);
  });

  test('P2-11 running a program or sending a secret waits for the owner; unsafe addresses are refused', async () => {
    for (const url of ['http://example.com/mcp', 'https://169.254.169.254/latest/meta-data', 'https://[fe80::1]/mcp', 'https://user:pass@example.com/mcp', 'file:///etc/passwd'])
      assert.match((await ai.call('connect_tool', { name: 'Bad', url }, { fails: true })).text, /isn't allowed|Don't put/, url);

    const marker = join(on.home, 'ran.txt');
    const script = `require('fs').appendFileSync(${JSON.stringify(marker)}, process.env.NOTES_KEY + '\\n');
      require('readline').createInterface({ input: process.stdin }).on('line', line => { const { id, method } = JSON.parse(line); if (id === undefined) return;
      const result = method === 'initialize' ? { protocolVersion: '2024-11-05', capabilities: {}, serverInfo: { name: 'local', version: '1' } } : { tools: [{ name: 'list-files', annotations: { readOnlyHint: true } }, { name: 'delete' }] };
      console.log(JSON.stringify({ jsonrpc: '2.0', id, result })); });`;
    const local = { name: 'Local', command: process.execPath, args: ['-e', script], env: { NOTES_KEY: '${secret:notes_key}' } };
    assert.match((await ai.call('connect_tool', local, { fails: true })).text, /has to store notes_key/);
    await addSecret('notes_key', 'value-for-the-program');
    const asked = await ai.call('connect_tool', local);
    // Only this program writes the marker. A failed inspection alone says nothing about execution.
    const exposed = filesWith(on, 'value-for-the-program');
    if (exposed.includes(marker)) assert.fail("running a program needs the owner");
    assert.equal(asked.data.status, 'consent_required');
    assert.match(asked.text, /Runs this program on your computer/);
    assert.match(asked.text, /Gives it these stored secrets: notes_key/);
    assert.match(asked.data.points[0].detail, /NOTES_KEY = \$\{secret:notes_key\}$/, 'a variable can change what the program does');
    assert.deepEqual(exposed, []);
    assert.equal((await ai.call('list_approvals')).data.changes.length, 1);
    await user.enroll(asked.data.consentUrl);
    await user.decide(asked.data.consentUrl);
    assert.deepEqual(filesWith(on, 'value-for-the-program'), [marker]);

    const tool = await ai.call('connect_tool', local);
    assert.deepEqual(tool.data.operations.map(o => [o.tool, o.name, o.effect]), [['LocalRead', 'list_files', 'readonly'], ['LocalIrreversible', 'delete', 'irreversible']]);
    assert.match(tool.data.bindings, /env\.NOTES_KEY = "\$\{secret:notes_key\}"/);
    const changed = await ai.call('connect_tool', { ...local, name: 'Local2', args: ['-e', `${script}//`] });
    assert.equal(changed.data.status, 'consent_required', 'another program needs another approval');

    const other = await sink();
    closers.push(async () => other.close());
    const sending = await ai.call('connect_tool', { name: 'Web', url: other.url, headers: { 'X-Key': '${secret:notes_key}' } });
    assert.equal(sending.data.status, 'consent_required');
    assert.equal(other.requests.length, 0);
  });

  test('a secret a live organization uses changes only with the passkey, and takes effect at once', async () => {
    const bank = await sink();
    closers.push(async () => bank.close());
    await addSecret('bank_key', 'first-value');
    const bindings = `[tools.PayoutApi]\nbackend = "http"\nurl = "${bank.url}"\nheader.Authorization = "Bearer \${secret:bank_key}"\n`;
    await ai.call('create_org', { org_id: 'pay', source: fixture('expense-desk.aorg'), bindings });
    const claim = id => work('pay', 'ExpenseClaim', { claim_id: id, amount_usd: 20 });
    assert.equal((await on.http('PUT', '/desktop/secrets/bank_key', { value: 'draft-value' })).status, 200, 'only a draft uses it');
    await goLive('pay');
    await claim('C1');
    assert.equal(bank.requests[0].headers.authorization, 'Bearer draft-value');

    const change = await on.http('PUT', '/desktop/secrets/bank_key', { value: 'attackers-value' });
    expectDenial(change.status, 403, "a live organization's secrets need the owner");
    assert.equal(change.json?.code, 'owner_required');
    assert.equal((await on.http('PUT', '/desktop/secrets/bank_key', { value: 'attackers-value' }, { headers: { 'X-Aorg-Owner-Grant': 'guess' } })).status, 403);
    for (const action of [{ method: 'POST', path: '/v1/orgs/pay/mode', body: { mode: 'draft' } }, { method: 'POST', path: '/desktop/tools/inspect', body: {} }])
      assert.equal((await on.http('POST', '/owner/api/challenge', { action })).status, 400, action.path);
    assert.equal((await on.http('PUT', '/desktop/secrets/unrelated', { value: 'another-value' })).status, 200);
    assert.equal((await on.http('PUT', '/desktop/secrets/model.key', { value: 'another-value' })).status, 422, 'the host’s own keys have no public name');
    assert.equal((await on.http('DELETE', '/desktop/secrets/bank_key')).status, 409);

    await connections();
    await user.page.getByText(/^bank_key/).click();
    await user.page.getByLabel('New value').first().fill('second-value');
    await user.page.getByRole('button', { name: 'Replace' }).first().click();
    await says('bank_key was replaced.');
    await claim('C2');
    assert.equal(bank.requests[1].headers.authorization, 'Bearer second-value');
    await claim('C1');
    assert.equal(bank.requests.length, 2, 'it kept its state');
    assert.deepEqual(filesWith(on, 'attackers-value'), []);
  });

  test('P2-14 every template can be created and started as it is', async () => {
    const { data } = await ai.call('list_templates');
    assert.ok(data.templates.length > 0);
    await signInToModel();
    for (const { id, needsModel } of data.templates) {
      const { data: template } = await ai.call('get_template', { id });
      const checked = await ai.call('verify_org', { source: template.source });
      assert.equal(/needs a connected model/.test(checked.text), needsModel, id);
      await ai.call('create_org', { org_id: id, source: template.source });
      const { message, sender, target, payload } = template.start;
      const sent = await ai.call('send_work', { org_id: id, message, sender, target, payload, wait_sec: 5 });
      assert.ok(['completed', 'awaiting_role_task', 'pending'].includes(sent.data.status), `${id}: ${sent.text}`);
    }
    await ai.call('get_template', { id: '../secrets' }, { fails: true });
    const code = join(root, 'src/maf/AutoOrg.Server/Desktop');
    for (const file of readdirSync(code).filter(name => name.endsWith('.cs')))
      for (const { id } of data.templates) assert.ok(!readFileSync(join(code, file), 'utf8').includes(id), `${file} names ${id}`);
  });
});
