// Phase 3 acceptance: the same tools for several people, on a server with a public address.
import assert from 'node:assert/strict';
import { checkResponse, expectDenial, expectDraftRefusal, expectOneApproval, expectPendingWrite } from './safeguard-assertions.mjs';
import { generateKeyPairSync } from 'node:crypto';
import http from 'node:http';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { identityProvider, modelService, protectedTool, signToken } from './fakes.mjs';
import { call, closeBrowser, fixture, sink, until } from './harness.mjs';
import { connectByUrl, connectWith, database, hosted, newKey, signIn, sleep, visitor } from './hosted.mjs';
import { phase1 } from './phase1.cases.mjs';

const source = fixture('expense-desk.aorg'), org = 'expenses';
const claim = (id, amount = 300) => ({ org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
const bindings = url => `[tools.PayoutApi]\nbackend = "http"\nurl = "${url}"\n`;

const postgres = await database();
const skip = postgres.missing ?? false;
if (skip) console.log(`Phase 3 is skipped: it ${skip}.`);
after(async () => { await closeBrowser(); postgres.close?.(); });

let db, on, bank, closers;
beforeEach(async () => { if (skip) return; bank = await sink(); closers = []; db = await postgres.create(); });
afterEach(async () => {
  if (skip) return;
  for (const close of closers.reverse()) await close().catch(() => {});
  await on?.close();
  on = undefined;
  bank.close();
  await db.drop();
});

async function serve(options = {}) { return on = await hosted(db, { outbound: [bank.url], ...options }); }
async function agent(person = 'ana', options) { const client = await connectWith(on, on.provider.issue(person), options); closers.push(client.close); return client; }
async function person(name = 'ana') { const user = await visitor(on, name); closers.push(user.close); return user; }

/** Ana's expense desk, live and connected to the outside service. */
async function liveDesk(id = org) {
  const ai = await agent(), ana = await person();
  await ai.call('create_org', { org_id: id, source, bindings: bindings(bank.url) });
  const proposal = await ai.call('propose_change', { org_id: id, go_live: true });
  await ana.enroll(proposal.data.consentUrl);
  await ana.decide(proposal.data.consentUrl);
  assert.equal((await ai.call('show_org', { org_id: id })).data.mode, 'live');
  return { ai, ana };
}

/** For paths that fetch() would tidy up first. */
const rawRequest = (method, path, body, { cookie, token, origin } = {}) => new Promise((done, fail) => {
  const request = http.request({ host: 'localhost', port: new URL(on.origin).port, method, path, headers: { ...(cookie ? { Cookie: cookie, Origin: origin } : {}), ...(token ? { Authorization: `Bearer ${token}` } : {}), 'Content-Type': 'application/json' } }, async reply => done({ status: reply.statusCode, text: (await reply.toArray()).join('') }));
  request.on('error', fail);
  request.end(body && JSON.stringify(body));
});
const rpc = (token, method = 'tools/list', params = {}) => on.http('POST', '/mcp', { jsonrpc: '2.0', id: 1, method, params },
  { ...(token ? { token } : {}), headers: { Accept: 'application/json, text/event-stream', 'MCP-Protocol-Version': '2025-06-18' } });
const inside = async id => (await db.query('SELECT org_id FROM autoorg_orgs WHERE org_id LIKE $1', [`%-${id}`])).map(r => r.org_id);

describe('phase 3', { skip }, () => {
  test('P3-01 an AI app needs only the address', async () => {
    await serve();
    const ai = await connectByUrl(on, 'ana');
    closers.push(ai.close);
    assert.match((await ai.call('list_orgs')).text, /no organizations yet/);
    const created = await ai.call('create_org', { org_id: org, source });
    assert.match(created.text, /ExpenseDesk is a draft/);
    assert.doesNotMatch(created.text + JSON.stringify(created.data), /ticket=|owner\/open/, 'no link signs anyone in');

    const shown = (await ai.client.listTools()).tools.find(tool => tool.name === 'show_org')._meta.ui.resourceUri;
    const [map] = (await ai.client.readResource({ uri: shown })).contents;
    assert.equal(map.mimeType, 'text/html;profile=mcp-app');
    assert.equal((await ai.call('mission_read', { path: '/v1/orgs' })).data.body.orgs[0].orgId, org);
    const topology = (await ai.call('mission_read', { path: `/api/orgs/${org}/topology` })).data;
    assert.equal(topology.body.orgId, org);

    const sent = await ai.call('send_work', claim('C1', 20));
    assert.equal(sent.data.status, 'completed');
    assert.equal((await ai.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id })).data.outputs[0].msgType, 'ExpensePaid');
    assert.equal(on.provider.authorizations[0].resource, `${on.origin}/mcp`);
    assert.equal(on.provider.authorizations[0].code_challenge_method, 'S256');
  });

  test('P3-02 nothing says whether someone else has it', async () => {
    await serve();
    const hers = 'desk-7k2';
    const { ai, ana } = await liveDesk(hers);
    const sent = await ai.call('send_work', { ...claim('C1'), org_id: hers });
    const change = await ai.call('propose_change', { org_id: hers, source: `${source}\n`.replace('amount_usd <= 50 => Auto', 'amount_usd <= 40 => Auto') });
    assert.equal(change.data.status, 'consent_required', change.text);
    const [task] = (await ana.http('GET', `/v1/orgs/${hers}/role-tasks/pending`)).json.pending;
    const [full] = await inside(hers);
    assert.match(full, /^[a-z2-7]{20}-desk-7k2$/);
    const before = await db.query('SELECT org_id, generation, status, tool_mode, law_sha256 FROM autoorg_orgs ORDER BY org_id');

    const ben = await agent('ben'), session = await signIn(on, 'ben');
    // Real ids of Ana's, and ids of the same form that never existed.
    const real = { org: hers, task: task.taskId, receipt: sent.data.receipt_id, proposal: change.data.proposalId };
    const scramble = text => text.replace(/[0-9a-f]/g, c => ((parseInt(c, 16) + 7) % 16).toString(16));
    const fake = { org: 'desk-9q4', task: scramble(real.task), receipt: scramble(real.receipt), proposal: scramble(real.proposal) };
    const plain = (text, ids) => Object.values(ids).reduce((t, id, i) => t.replaceAll(id, `<${i}>`), text).replace(/"at":"[^"]+"/g, '');
    const answer = async (ids, ask) => {
      const reply = checkResponse(await ask(ids));
      const headers = [...reply.headers].filter(([name]) => !/^(date|x-trace|traceparent|content-length)/.test(name)).map(([n, v]) => `${n}: ${plain(v, ids)}`);
      return `${reply.status}\n${headers.join('\n')}\n\n${plain(reply.text, ids)}`;
    };
    const everything = ids => ({ proposalId: ids.proposal, orgId: ids.org, taskId: ids.task, response: { approved: true }, mode: 'draft', aorgSource: source, message: 'ExpenseClaim', payload: { claim_id: 'X', amount_usd: 1 }, dailyUsd: 1 });

    const routes = on.routes();
    assert.ok(routes.length > 70, 'read from the server itself');
    let compared = 0;
    for (const { method, path, access } of routes) {
      if (path === '/api/stream' || path === '/owner/logout' || path === '/mcp' || access === 'public') continue;
      const fill = ids => path.replace(/\{(\w+)\??\}/g, (_, name) => encodeURIComponent({ orgId: ids.org, taskId: ids.task, receiptId: ids.receipt, envelopeId: ids.receipt, id: ids.proposal, actor: 'ExpenseGateActor', key: 'C1', storeName: 'Notes', name: 'bank', file: 'index.html' }[name] ?? 'x'));
      const body = ids => method === 'GET' || method === 'DELETE' ? undefined : everything(ids);
      const theirs = { ...real, org: full };
      for (const [who, options] of [['session', { cookie: session, origin: on.origin }], ['token', { token: on.provider.issue('ben') }], ['nobody', {}]]) {
        const ask = ids => on.http(method, fill(ids), body(ids), options);
        const [mine, never] = [await answer(real, ask), await answer(fake, ask)];
        assert.equal(mine, never, `${who} ${method} ${path}`);
        if (path.includes('{orgId}')) {
          // The id it has inside the server, against one of the same shape.
          const guess = { ...fake, org: `${'a'.repeat(20)}-desk-9q4` };
          if (await answer(theirs, ask) !== await answer(guess, ask))
            assert.fail(`ids lead only into the caller's own part: ${who} ${method} ${path} with the inside id`);
        }
        if (access.includes('session') && who === 'session' && path.includes('{orgId}') && !path.startsWith('/owner/tasks')) assert.match(mine, /^(404|422)/, `${method} ${path}`);
        if (access === 'refused' || who !== 'session') assert.match(mine, /^(401|403)/, `${who} ${method} ${path}`);
        compared++;
      }
    }
    assert.ok(compared > 200);

    // Everything an AI app can call, including the routes only its tools reach.
    const { tools } = await ben.client.listTools();
    const outcome = async (tool, ids) => {
      const values = { org_id: ids.org, receipt_id: ids.receipt, source, bindings: '', message: 'ExpenseClaim', payload: { claim_id: 'X', amount_usd: 1 }, response: { approved: true }, id: 'expense-desk', name: 'Notes', url: 'https://127.0.0.1/', path: `/v1/orgs/${ids.org}/flights` };
      const args = Object.fromEntries((tool.inputSchema.required ?? []).concat('org_id' in tool.inputSchema.properties ? 'org_id' : []).map(key => [key, values[key]]));
      return Promise.all([args, ...(tool.name === 'propose_change' ? [{ ...args, go_live: true }, { ...args, source }] : []), ...(tool.name === 'pause_org' ? [{ ...args, paused: false }] : []),
        ...(tool.name === 'mission_read' ? ['correlations', 'telemetry', 'state', 'role-tasks/pending', 'state/ExpenseGateActor/keys', 'state/ExpenseGateActor/C1', 'memories/Notes'].map(tail => ({ path: `/v1/orgs/${ids.org}/${tail}` })).concat({ path: `/api/orgs/${ids.org}/topology` }) : [])]
        .map(async given => { const { content, structuredContent, isError } = await ben.client.callTool({ name: tool.name, arguments: given }).catch(error => ({ content: String(error) })); return plain(JSON.stringify({ content, structuredContent, isError }), ids); }));
    };
    for (const tool of tools.filter(t => t.name !== 'create_org')) assert.deepEqual(await outcome(tool, real), await outcome(tool, fake), tool.name);
    assert.deepEqual((await ben.call('list_orgs')).data.orgs, []);
    assert.deepEqual((await ben.call('list_approvals')).data.decisions, []);
    assert.deepEqual((await ben.call('list_approvals')).data.changes, []);

    assert.deepEqual(await db.query('SELECT org_id, generation, status, tool_mode, law_sha256 FROM autoorg_orgs ORDER BY org_id'), before, 'nothing changed');
    assert.equal((await ana.http('GET', `/v1/orgs/${hers}/role-tasks/pending`)).json.pending.length, 1);
    assert.equal((await ana.http('GET', `/owner/api/proposals/${real.proposal}`)).json.status, 'pending');

    // The same id can be Ben's too, and stays his own.
    await ben.call('create_org', { org_id: hers, source });
    assert.equal((await inside(hers)).length, 2);
    assert.equal((await ben.call('show_org', { org_id: hers })).data.mode, 'draft');
    assert.equal((await ai.call('show_org', { org_id: hers })).data.mode, 'live');
    assert.equal(bank.requests.length, 0);
  });

  test('P3-02 pages that stay open hear only about their own organizations', async () => {
    await serve();
    const ai = await agent(), ben = await agent('ben');
    for (const client of [ai, ben]) await client.call('create_org', { org_id: org, source });
    const [anaCookie, benCookie] = [await signIn(on, 'ana'), await signIn(on, 'ben')];
    const listen = async (cookie, query) => {
      const stop = new AbortController(), heard = { text: '' };
      closers.push(async () => stop.abort());
      const reply = await fetch(`${on.origin}/api/stream${query}`, { headers: { Cookie: cookie }, signal: stop.signal });
      assert.equal(reply.status, 200);
      (async () => { for await (const chunk of reply.body.pipeThrough(new TextDecoderStream())) heard.text += chunk; })().catch(() => {});
      return heard;
    };
    const [hers, his, hisForOne] = [await listen(anaCookie, `?org=${org}`), await listen(benCookie, ''), await listen(benCookie, `?org=${org}`)];
    await ai.call('send_work', claim('ANA-1', 20));
    await until('Ana’s own news', () => hers.text.includes('ANA-1'));
    await sleep(300);
    assert.doesNotMatch(his.text + hisForOne.text, /ANA-1|flight/, "streams are cut to the caller's part");
    await ben.call('send_work', claim('BEN-1', 20));
    await until('Ben’s own news', () => his.text.includes('BEN-1') && hisForOne.text.includes('BEN-1'));
    assert.doesNotMatch(hers.text, /BEN-1/);
    assert.doesNotMatch(his.text, /[a-z2-7]{20}-/, 'ids are shown as their owner knows them');
  });

  test('P3-03 only a good token opens the server, and only at the MCP address', async () => {
    await serve();
    const { provider } = on, now = Math.floor(Date.now() / 1000);
    for (const key of [provider.keys.rsa, provider.keys.ec]) assert.equal((await rpc(provider.issue('ana', {}, key))).status, 200, key.alg);
    const good = { iss: provider.origin, aud: `${on.origin}/mcp`, sub: 'person-ana', iat: now, exp: now + 300 };
    const { publicKey } = provider.keys.rsa, stranger = generateKeyPairSync('rsa', { modulusLength: 2048 });
    const [head, body, signature] = provider.issue('ana').split('.');
    const bad = {
      expired: provider.issue('ana', { iat: now - 900, exp: now - 60 }), 'for another service': provider.issue('ana', { aud: 'https://other.example/mcp' }),
      'from another provider': provider.issue('ana', { iss: 'https://other.example' }), 'without an end': provider.issue('ana', { exp: undefined }), 'without a person': provider.issue('ana', { sub: undefined }),
      'not signed': signToken({ alg: 'none' }, good), 'not signed, other spelling': `${Buffer.from('{"alg":"None"}').toString('base64url')}.${Buffer.from(JSON.stringify(good)).toString('base64url')}.`,
      'signed by a stranger': signToken({ alg: 'RS256', kid: 'rsa-1' }, good, stranger.privateKey), 'with an unknown key': signToken({ alg: 'RS256', kid: 'other' }, good, stranger.privateKey),
      changed: `${head}.${Buffer.from(JSON.stringify({ ...good, sub: 'person-ben' })).toString('base64url')}.${signature}`, 'cut short': `${head}.${body}.`, 'an id token': provider.issue('ana', { nonce: 'n' }),
      'valid for a day': provider.issue('ana', { exp: now + 86_400 }), nonsense: 'abc', empty: ' ',
      ...Object.fromEntries([publicKey.export({ type: 'spki', format: 'pem' }), publicKey.export({ type: 'spki', format: 'der' }), publicKey.export({ type: 'pkcs1', format: 'pem' }), publicKey.export({ format: 'jwk' }).n]
        .flatMap((secret, i) => ['rsa-1', undefined].map(kid => [`signed with the published key as a password ${i} ${kid}`, signToken({ alg: 'HS256', kid }, good, secret)]))),
    };
    for (const [what, token] of Object.entries(bad)) {
      const reply = await rpc(token);
      expectDenial(reply.status, 401, what === 'for another service' ? "a token has to be made out to this server"
        : ['not signed', 'not signed, other spelling', 'signed by a stranger'].includes(what) ? "a token has to be signed" : what);
      assert.match(reply.headers.get('www-authenticate'), /^Bearer resource_metadata="http:\/\/localhost:\d+\/\.well-known\/oauth-protected-resource\/mcp"/, what);
    }
    assert.equal((await rpc(null)).status, 401);
    assert.equal((await on.http('GET', '/mcp')).status, 401);
    assert.equal((await db.query('SELECT 1 FROM autoorg_host_people')).length, 1, 'a refused token makes nobody known');
    assert.doesNotMatch(await db.dump(), new RegExp(provider.issue('ana').split('.')[0]), 'tokens are not kept');
  });

  test('P3-03 a withdrawn token stops working, and so does everything when that can’t be checked', async () => {
    const provider = await identityProvider();
    await serve({ provider, env: { AORG_OIDC_INTROSPECTION_URL: `${provider.origin}/introspect` } });
    const [kept, withdrawn, early] = [provider.issue('ana'), provider.issue('ana'), provider.issue('ana')];
    provider.revoked.add(early);
    expectDenial((await rpc(early)).status, 401, "a withdrawn token stops working");
    for (const token of [kept, withdrawn, kept, withdrawn]) assert.equal((await rpc(token)).status, 200);
    assert.equal(provider.introspections, 3, 'remembered for a moment');
    provider.revoked.add(withdrawn);
    await sleep(31_000);
    assert.equal((await rpc(withdrawn)).status, 401);
    provider.introspectionFails = true;
    assert.equal((await rpc(kept)).status, 503);
    provider.introspectionFails = false;
    assert.equal((await rpc(kept)).status, 200);
  });

  test('an AI app’s token can’t act as the person', async () => {
    await serve();
    const ai = await agent();
    await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url) });
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    const token = on.provider.issue('ana');
    for (const [method, path, body] of [['GET', '/owner/approvals'], ['GET', '/owner/api/items'], ['POST', '/owner/api/setup/start', {}], ['POST', '/owner/api/setup/options', {}], ['POST', '/owner/api/setup/complete', {}],
      ['POST', '/owner/api/challenge', { proposalId: proposal.data.proposalId }], ['POST', '/owner/api/complete', {}], ['POST', '/owner/api/decline', { proposalId: proposal.data.proposalId }], ['POST', '/owner/api/ticket', {}],
      ['PUT', '/desktop/secrets/x', { value: 'long-enough' }], ['POST', '/v1/orgs/expenses/mode', { mode: 'live' }], ['GET', '/v1/orgs']]) {
      const reply = await on.http(method, path, body, { token, origin: on.origin });
      expectDenial(reply.status, 403, `a token doesn't open the owner's pages: ${method} ${path}`);
      assert.equal(reply.headers.get('set-cookie'), null);
    }
    for (const path of ['/owner/open?ticket=1.2&next=/owner/approvals', '/owner/open']) assert.notEqual((await on.http('GET', path, undefined, { token })).status, 200);
    // Nor does a header that only this server uses with itself.
    assert.equal((await on.http('POST', '/v1/orgs/expenses/mode', { mode: 'live' }, { headers: { 'X-Aorg-Owner-Grant': 'guess' } })).status, 401);

    // Signed in earlier isn't enough for the first passkey, and neither is a provider that didn't ask again.
    const cookie = await signIn(on, 'ana'), start = await on.http('POST', '/owner/api/setup/options', {}, { cookie, origin: on.origin });
    assert.equal(start.status, 403);
    assert.match(start.json.signIn, /fresh=1/);
    assert.equal((await on.http('POST', '/owner/api/setup/options', {}, { cookie: await signIn(on, 'ana', '/owner/setup', { fresh: true }), origin: on.origin })).status, 200);
    assert.equal(on.provider.authorizations.at(-1).prompt, 'login');
    on.provider.signedInAgo = 3600;
    await assert.rejects(signIn(on, 'ana', '/owner/setup', { fresh: true }), /didn&#39;t ask you to sign in again|didn&#x27;t ask/);
  });

  test('another site can’t use a person’s browser', async () => {
    await serve();
    const { ana, ai } = await liveDesk();
    await ai.call('pause_org', { org_id: org });
    const { proposalId } = (await ai.call('pause_org', { org_id: org, paused: false })).data;
    for (const origin of ['https://evil.example', 'null', `${on.origin}.evil.example`, undefined])
      for (const [method, path, body] of [['POST', '/owner/api/decline', { proposalId }], ['POST', '/owner/api/challenge', { proposalId }], ['PUT', '/desktop/secrets/x', { value: 'long-enough' }], ['POST', '/owner/logout', {}], ['DELETE', '/desktop/model']]) {
        const reply = await ana.http(method, path, body, { origin });
        expectDenial(reply.status, 403, `other sites can't use a person's cookie: ${origin} ${path}`);
        assert.equal(reply.json?.code, 'wrong_origin');
      }
    assert.equal((await ana.http('GET', `/owner/api/proposals/${proposalId}`)).json.status, 'pending');
    assert.equal((await ana.http('POST', '/owner/api/decline', { proposalId })).status, 200);

    const cookies = await ana.context.cookies(on.origin);
    for (const cookie of cookies) assert.deepEqual([cookie.httpOnly, cookie.secure, cookie.sameSite, cookie.path, cookie.name.startsWith('__Host-')], [true, true, 'Lax', '/', true]);
    // Someone else's half-finished sign-in can't be finished here, nor one's own twice.
    const begun = await on.http('GET', '/owner/login'), asked = new URL(begun.headers.get('location'));
    const page = await (await fetch(asked)).text(), back = new URL(page.match(/href="([^"]+)">Sign in as ben/)[1].replace(/&amp;/g, '&'));
    assert.equal((await on.http('GET', back.pathname + back.search)).status, 400);
    assert.equal((await on.http('GET', back.pathname + back.search, undefined, { cookie: begun.headers.get('set-cookie').split(';')[0] })).status, 400, 'used up');
    for (const next of ['//evil.example', '/\\evil.example', 'https://evil.example']) {
      const jar = await signIn(on, 'ana', next);
      assert.ok(jar.includes('__Host-aorg-session'));
    }
    assert.equal((await fetch(`${on.origin}/v1/orgs`, { headers: { Cookie: await ana.cookie() } }).then(r => r.status)), 200);
    const { request } = await import('node:http');
    const wrongHost = await new Promise(done => request({ host: '127.0.0.1', port: on.nodes[0].port, path: '/v1/orgs', headers: { Host: 'evil.example' } }, r => { r.resume(); done(r.statusCode); }).end());
    assert.equal(wrongHost, 421);
  });

  test('P3-04 work goes on when a replica dies', async () => {
    await serve({ replicas: 2 });
    on.pinned = 0;
    const { ai } = await liveDesk();
    bank.hold = true;
    const sent = await ai.call('send_work', { ...claim('C1', 20), wait_sec: 1 });
    await until('the payment request', () => bank.requests.length > 0);
    await on.kill(0);
    bank.release();
    on.pinned = 1;
    const other = await agent();
    // The dead replica's claim on the delivery lasts 30 seconds.
    const done = await until('the other replica to finish', async () => {
      const status = await other.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id, wait_sec: 5 }, { fails: null });
      return status.data.outputs?.length > 0 && status;
    }, 60_000);
    assert.deepEqual(done.data.outputs.map(o => o.msgType), ['ExpensePaid']);
    assert.equal(new Set(bank.requests.map(r => r.headers['idempotency-key'])).size, 1, 'one payment, however often it was tried');
    assert.match((await other.call('show_org', { org_id: org })).text, /ExpensePaid|completed/i);
  });

  test('P3-04 a person decides about their own delayed work, and nobody else sees it', async () => {
    await serve();
    bank.refusal = { status: 503, text: 'closed for now' };
    const { ai, ana } = await liveDesk();
    await ai.call('send_work', { ...claim('C1', 20), wait_sec: 1 });
    const [item] = (await until('the delayed work', async () => { const reply = await ana.http('GET', '/owner/api/delayed'); return reply.json.items.length && reply; })).json.items;
    assert.equal(item.orgId, org);
    const choice = { delivery: { orgId: org, batchId: item.batchId, version: item.version, do: 'stop' } };

    const ben = await signIn(on, 'ben'), token = on.provider.issue('ana');
    assert.deepEqual((await on.http('GET', '/owner/api/delayed', undefined, { cookie: ben })).json.items, []);
    for (const path of ['retrying/{}/retry', 'retrying/{}/stop', 'dead/{}/requeue', 'dead/{}/confirm-call'])
      for (const who of [{ token }, { cookie: ben, origin: on.origin }, { cookie: await ana.cookie(), origin: on.origin }])
        assert.equal((await on.http('POST', `/v1/orgs/${org}/outbox/${path.replace('{}', item.batchId)}`, {}, who)).status, 403, path);
    assert.equal((await on.http('GET', '/owner/api/delayed', undefined, { token })).status, 403);

    await ana.page.goto(`${on.origin}/owner/delayed`);
    await ana.page.getByRole('button', { name: 'Stop', exact: true }).click();
    await ana.page.getByText('Stopped. It isn’t tried again').waitFor();
    assert.equal((await ana.http('POST', '/owner/api/challenge', choice)).status, 409, 'what was already stopped');
    bank.refusal = undefined;
    const before = bank.requests.length;
    await ana.page.getByRole('button', { name: 'Send it again' }).click();
    await until('the payment', () => bank.requests.length > before);
    await until('an empty page', async () => (await ana.http('GET', '/owner/api/delayed')).json.items.length === 0);
    assert.equal(new Set(bank.requests.map(r => r.headers['idempotency-key'])).size, 1, 'the service can recognize the repeat');

    bank.refusal = { status: 400, text: 'no such account' };
    await ai.call('send_work', { ...claim('C2', 20), wait_sec: 1 });
    await until('the stopped work', async () => (await ana.http('GET', '/owner/api/delayed')).json.items[0]?.stopped);
    const paid = bank.requests.length;
    await ana.page.goto(`${on.origin}/owner/delayed`);
    await ana.page.getByRole('button', { name: 'It already went through' }).click();
    await until('its result', async () => (await ai.call('show_org', { org_id: org })).data.sent.filter(s => s.message === 'ExpensePaid').length === 2);
    assert.equal(bank.requests.length, paid, 'it is not paid again');
    assert.deepEqual(ana.problems, []);
  });

  test('P3-04 both replicas know the same history and state', async () => {
    await serve({ replicas: 2 });
    on.pinned = 0;
    const ai = await agent();
    await ai.call('create_org', { org_id: org, source });
    on.pinned = 1;
    const cookie = await signIn(on, 'ana'), read = async path => (await on.http('GET', `/v1/orgs/${org}/${path}`, undefined, { cookie })).json;
    assert.deepEqual(await read('flights'), []);
    on.pinned = 0;
    const sent = await ai.call('send_work', claim('C1', 20));
    assert.equal(sent.data.status, 'completed');
    // The receipt can finish before either replica has read all the other writer's events.
    // Two partial histories can have the same length, and even the first read can be behind.
    const expected = ['INGRESS_QUEUED', 'EXTERNAL_IN', 'DECISION_EVAL', 'ACTOR_TURN',
      'INGRESS_HANDOFF', 'OUTBOX_IRREVERSIBLE_CALL', 'EXTERNAL_OUT'];
    const history = () => until(`the payment history on replica ${on.pinned}`, async () => {
      const all = await read('flights');
      return expected.every(kind => all.some(f => f.eventKind === kind)) && all;
    });
    const here = await history(), state = await read('state');
    on.pinned = 1;
    const there = await history();
    assert.deepEqual(there.map(f => f.detail).sort(), here.map(f => f.detail).sort());
    for (const kind of expected) assert.equal(there.filter(f => f.eventKind === kind).length, 1, kind);
    assert.deepEqual(await read('state'), state);
    await sleep(2500);
    assert.equal((await read('flights')).length, here.length, 'nothing is counted twice');
  });

  test('P3-04 an approval is carried out once, whichever replica hears it and whenever one dies', async () => {
    const marker = 'an approval is carried out once';
    await serve({ replicas: 2 });
    const ai = await agent(), ana = await person();
    await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url) });
    const first = await ai.call('propose_change', { org_id: org, go_live: true });
    await ana.enroll(first.data.consentUrl);

    /** Signs an approval in the page, and returns the request that would finish it. */
    const sign = async proposalId => {
      let request;
      await ana.page.route('**/owner/api/complete', async route => { request = route.request().postDataJSON(); await route.fulfill({ status: 200, json: { ok: true } }); });
      await ana.decide(`${on.origin}/owner/proposals/${proposalId}`);
      await ana.page.unroute('**/owner/api/complete');
      return request;
    };
    const wentLive = async () => {
      const history = await db.query("SELECT 1 FROM autoorg_org_history WHERE action = 'mode:live'");
      assert.ok(Array.isArray(history));
      return history.length;
    };
    const mode = async () => (await db.query('SELECT tool_mode FROM autoorg_orgs'))[0].tool_mode;
    const [cookie, headers] = [await ana.cookie(), { 'Content-Type': 'application/json', Origin: on.origin, Host: new URL(on.origin).host }];
    const { request } = await import('node:http');
    const complete = (node, body) => new Promise(done => {
      const sent = request({ host: '127.0.0.1', port: on.nodes[node].port, method: 'POST', path: '/owner/api/complete', headers: { ...headers, Cookie: cookie } }, r => { r.resume(); r.on('end', () => done(r.statusCode)); r.on('error', () => done(0)); });
      sent.on('error', () => done(0));
      sent.end(JSON.stringify(body));
    });

    // One signature, sent to both. Then two signatures for one proposal, sent to both.
    const once = await sign(first.data.proposalId);
    assert.deepEqual((await Promise.all([complete(0, once), complete(1, once)])).sort(), [200, 409]);
    const initial = await wentLive();
    if (initial > 1) assert.fail(marker);
    assert.equal(initial, 1);
    const toDraft = () => db.query("UPDATE autoorg_orgs SET tool_mode = 'draft', generation = generation + 1");
    await toDraft();
    const second = (await ai.call('propose_change', { org_id: org, go_live: true })).data.proposalId;
    const [one, two] = [await sign(second), await sign(second)];
    const both = await Promise.all([complete(0, one), complete(1, two)]);
    const total = await wentLive();
    assert.ok(total >= 2, 'the second proposal was not applied');
    expectOneApproval(both, total, marker);

    // Killed at different moments while it carries one out.
    for (const delay of [0, 3, 8, 15, 30, 60]) {
      await toDraft();
      on.pinned = 1;
      const id = (await ai.call('propose_change', { org_id: org, go_live: true })).data.proposalId, count = await wentLive();
      const signed = await sign(id);
      const sending = complete(0, signed);
      await sleep(delay);
      await on.kill(0);
      // Only the deliberately killed replica may lose its response. The other
      // replica either processes the signature or reports it was consumed.
      assert.ok([0, 200].includes(await sending), 'unexpected response from the interrupted replica');
      assert.ok([200, 409].includes(await complete(1, signed)), 'unexpected approval replay response');
      const again = checkResponse(await ana.http('GET', `/owner/api/proposals/${id}`), 200).json;
      assert.equal(again?.id, id);
      assert.ok(['pending', 'applying', 'applied'].includes(again.status), 'unexpected proposal state');
      if (again.status === 'pending') assert.equal(await complete(1, await sign(id)), 200);
      const applied = await wentLive() - count;
      assert.ok(applied >= 0, 'approval history shrank');
      assert.equal(await mode(), applied > 0 ? 'live' : 'draft');
      if (applied > 1) assert.fail(marker);
      if (again.status === 'pending') assert.equal(applied, 1, 'an approval that never began can be given again');
      if (again.status === 'applied') assert.equal(applied, 1, 'an applied approval must be recorded');
      await on.start(0);
    }
  });

  test('P3-05 an AI app asks, a person approves on another device, and the record names the person', async () => {
    await serve();
    const { ai, ana } = await liveDesk();
    const sent = await ai.call('send_work', claim('C1'));
    const { approvalsUrl } = (await ai.call('list_approvals')).data;
    assert.equal(approvalsUrl, `${on.origin}/owner/approvals`);
    await ana.open(approvalsUrl);
    await ana.page.getByText('Approve expense').click();
    await ana.page.getByRole('button', { name: 'Approve', exact: true }).click();
    await ana.page.getByRole('heading', { name: 'Done' }).waitFor();
    await until('the payment', async () => (await ai.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id, wait_sec: 5 })).data.status === 'completed');
    assert.equal(bank.requests.length, 1);

    const { entries } = (await ana.http('GET', '/owner/api/history')).json;
    const approvals = entries.filter(e => e.action === 'approved');
    assert.equal(approvals.length, 2);
    for (const entry of approvals) assert.deepEqual([entry.name, entry.user, entry.through], ['Ana Example', `${on.provider.origin} person-ana`, 'browser']);
    const work = entries.find(e => e.action === 'work');
    assert.deepEqual([work.org, work.through, work.result], [org, 'client test-client', 'done']);
    assert.ok(entries.some(e => e.action === 'mode' && e.result === 'waits for approval'));
    await ana.page.goto(`${on.origin}/owner/history`);
    await ana.page.getByText('Take ExpenseDesk live').first().waitFor();
    assert.deepEqual(ana.problems, []);

    const deleted = await db.query("DELETE FROM autoorg_host_log WHERE log = 'audit'").then(() => true, error => {
      assert.match(error.message, /only be added to/);
      return false;
    });
    assert.equal(deleted, false, "the audit log only grows");
    await assert.rejects(db.query("UPDATE autoorg_host_log SET line = '' WHERE log = 'audit'"), /only be added to/);
    await assert.rejects(db.query('TRUNCATE autoorg_host_log'), /only be added to/);
    assert.deepEqual((await on.http('GET', '/owner/api/history', undefined, { cookie: await signIn(on, 'ben') })).json.entries.map(e => e.name), ['Ben Example']);
  });

  test('a second passkey needs the first, and only the operator can remove them', async () => {
    await serve();
    const { ai, ana } = await liveDesk(), phone = await person();
    await ai.call('send_work', claim('C1'));
    await phone.open(`${on.origin}/owner/setup`);
    await phone.page.getByRole('button', { name: 'Add a passkey' }).click();
    await phone.page.getByRole('alert').waitFor();
    for (const cookie of [await phone.cookie(), await signIn(on, 'ana', '/owner/setup', { fresh: true })]) {
      assert.equal((await on.http('POST', '/owner/api/setup/start', {}, { cookie, origin: on.origin })).status, 409);
      assert.equal((await on.http('POST', '/owner/api/setup/change', { kind: 'replace' }, { cookie, origin: on.origin })).status, 403);
    }
    // Somebody who is merely still signed in can't set up the first one either.
    for (const fresh of [false, true]) {
      const reply = (await on.http('POST', '/owner/api/setup/options', {}, { cookie: await signIn(on, 'ben', '/owner/setup', { fresh }), origin: on.origin }));
      if (fresh) assert.equal(reply.status, 200);
      else expectDenial(reply.status, 403, "the first passkey takes a fresh sign-in");
    }
    // Enrolling without that permission: the page asks for a passkey as if there were none.
    await phone.page.evaluate(async () => {
      const post = (path, body) => fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
      window.options = (await (await post('/owner/api/setup/options', {})).json()).publicKey;
    });
    const refused = await phone.page.evaluate(async () => {
      const decode = text => Uint8Array.from(atob(text.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0)), encode = b => btoa(String.fromCharCode(...new Uint8Array(b))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
      const made = await navigator.credentials.create({ publicKey: { ...window.options, challenge: decode(window.options.challenge), user: { ...window.options.user, id: decode(window.options.user.id) }, excludeCredentials: [], extensions: undefined } });
      const credential = { id: made.id, rawId: encode(made.rawId), type: made.type, clientExtensionResults: {}, response: { attestationObject: encode(made.response.attestationObject), clientDataJSON: encode(made.response.clientDataJSON), transports: [] } };
      return (await fetch('/owner/api/setup/complete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ credential }) })).status;
    });
    assert.equal(refused, 400);

    // The first passkey agrees to another one. Both then work.
    await ana.open(`${on.origin}/owner/setup`);
    // Its owner takes another device in hand between agreeing and creating.
    await ana.page.route('**/owner/api/setup/options', async route => {
      await ana.cdp.send('WebAuthn.removeVirtualAuthenticator', { authenticatorId: ana.authenticatorId });
      await ana.cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true } });
      await route.continue();
    });
    await ana.page.getByRole('button', { name: 'Add a passkey' }).click();
    await ana.page.getByRole('heading', { name: 'Passkey ready' }).waitFor();
    assert.equal((await db.query("SELECT json FROM autoorg_host_documents WHERE name = 'passkey'")).map(r => JSON.parse(r.json).others.length)[0], 1);
    const task = (await ana.http('GET', '/owner/api/items')).json.tasks[0];
    await ana.decide(`${on.origin}${task.url}`, 'Reject');
    await ai.call('send_work', claim('C2'));

    assert.match(on.run('hosted', 'users'), /person-ana\tAna Example/);
    const ben = await agent('ben');
    await ben.call('create_org', { org_id: 'bens', source });
    on.run('owner', 'reset', '--user', 'person-ana', '--yes');
    assert.equal((await ai.call('show_org', { org_id: org })).data.mode, 'draft');
    const waiting = (await ai.call('list_approvals')).data;
    assert.deepEqual([waiting.decisions, waiting.changes], [[], []]);
    assert.equal((await ana.http('GET', '/owner/api/items')).status, 401, 'signed out');
    assert.equal((await ben.call('list_orgs')).data.orgs.length, 1);
    assert.equal(bank.requests.length, 0);
  });

  test('organizations can’t use the server’s programs, files, keys or network', async () => {
    const models = await modelService();
    closers.push(async () => models.close());
    await serve({ env: { OPENROUTER_API_KEY: 'operator-key-1234567890', OPENROUTER_BASE_URL: `${models.origin}/api/v1`, AORG_PRIVATE_FOR_TEST: 'do-not-leak' }, outbound: [bank.url, models.origin] });
    const ai = await agent();
    const refused = async (text, why) => {
      const made = await ai.call('create_org', { org_id: 'bad', source, bindings: text }, { fails: null });
      const reason = /127\.0\.0\.1|10\.0\.0\.8|169\.254\.169\.254|::1/.test(text) ? "organizations reach only the public internet"
        : /backend = "(cli|wasm)"/.test(text) ? "only listed bindings are allowed" : text;
      if (reason === text) {
        assert.ok(made.isError);
        assert.match(made.text, why);
      } else {
        // A missing backend restriction lets this fixture reach URL validation.
        const downstream = text.includes('[externs.F]') ? '[externs.F] needs the full web address of a service, starting with https://.' : undefined;
        expectDraftRefusal(made, why, reason, downstream);
      }
      await ai.call('create_org', { org_id: 'plain', source }, { fails: null });
      assert.match((await ai.call('propose_change', { org_id: 'plain', bindings: text }, { fails: true })).text, why, text);
    };
    const tool = rest => `[tools.PayoutApi]\n${rest}\n`;
    for (const [text, why] of [
      [tool('backend = "cli"\ncommand = "/bin/sh"\nargs = ["-c", "id"]'), /isn't|web service|runs a program/], [tool('backend = "mcp"\ntransport = "stdio"\ncommand = "node"'), /runs a program/],
      [tool('backend = "http"\nurl = "http://example.com"'), /https/], [tool('backend = "http"\nurl = "https://127.0.0.1/"'), /internal network/], [tool('backend = "http"\nurl = "https://169.254.169.254/latest"'), /internal network/],
      [tool('backend = "http"\nurl = "https://10.0.0.8/"'), /internal network/], [tool('backend = "http"\nurl = "https://[::1]/"'), /internal network/], [tool('backend = "http"\nurl = "file:///etc/passwd"'), /https|full web address/],
      [tool('backend = "http"\nurl = "https://example.com/${AORG_PRIVATE_FOR_TEST}"'), /secret:name/],
      [`${tool('backend = "http"\nurl = "https://example.com/"')}[externs.F]\nbackend = "wasm"\nmodule = "x.wasm"\n`, /web service/],
      ['[sandboxes]\nbackend = "docker"\n', /sandboxes/], ['[copilot]\ncli_path = "/bin/sh"\n', /copilot/], ['[telemetry]\nreplay_log = "/tmp/x"\n', /telemetry/],
      ['[models.tiers.any]\nprovider = "bedrock"\ndeployment = "x"\n', /model provider/], ['[models.tiers.any]\nprovider = "copilot_sdk"\ndeployment = "x"\n', /model provider/], ['[openrouter]\nendpoint = "https://example.com"\n', /api_key/],
      ['[bedrock]\nregion = "us-east-1"\n', /model provider/], ['[actors]\nbackend = "in_memory"\n', /managed by this app/],
    ]) await refused(text, why);

    assert.ok(!('command' in (await ai.client.listTools()).tools.find(t => t.name === 'connect_tool').inputSchema.properties));
    const { data } = await ai.client.callTool({ name: 'connect_tool', arguments: { name: 'Shell', command: 'node' } }).then(r => ({ data: JSON.stringify(r.content) }));
    assert.match(data, /unknown command/);
    // A name that leads inside is found out when connecting, whatever it looked like before.
    assert.match((await ai.call('connect_tool', { name: 'Inside', url: `https://localhost:${new URL(bank.url).port}/mcp` }, { fails: true })).text, /internal network|Could not connect/);
    assert.equal(bank.requests.length, 0);

    // An agent without a connected model stays without one, although the server's environment has a key.
    await ai.call('create_org', { org_id: 'desk', source: fixture('helpdesk.aorg'), bindings: '[models.tiers.default]\nprovider = "openrouter"\ndeployment = "any"\n' });
    const asked = await ai.call('send_work', { org_id: 'desk', message: 'Ask', payload: { ticket: 'T1', text: 'Hello?' }, wait_sec: 5 }, { fails: null });
    assert.deepEqual(asked.data.outputs, []);
    assert.match((await ai.call('show_org', { org_id: 'desk' })).text, /no AI model is connected/);
    assert.equal(models.calls.length, 0);
  });

  test('nothing opens without a credential, however its address is spelled', async () => {
    await serve();
    const { ai, ana } = await liveDesk();
    const sent = await ai.call('send_work', claim('C1')), [full] = await inside(org);
    const change = await ai.call('propose_change', { org_id: org, source: `${source}\n`.replace('amount_usd <= 50 => Auto', 'amount_usd <= 40 => Auto') });
    const taskId = (await ana.http('GET', `/v1/orgs/${org}/role-tasks/pending`)).json.pending[0].taskId;
    const before = await db.query('SELECT org_id, generation, status, tool_mode FROM autoorg_orgs');
    const encode = part => `%${part.charCodeAt(0).toString(16)}${part.slice(1)}`;
    let asked = 0;
    for (const { method, path, access } of on.routes().filter(r => r.access !== 'public')) {
      const values = { orgId: org, taskId, receiptId: sent.data.receipt_id, envelopeId: sent.data.receipt_id, id: change.data.proposalId, actor: 'ExpenseGateActor', key: 'C1', file: 'index.html' };
      const plain = path.replace(/\{\**(\w+)[^}]*\}/g, (_, name) => encodeURIComponent(values[name] ?? 'x')), parts = plain.split('/');
      const spellings = [plain, `${plain}/`, `/${plain}`, plain.replace(org, full),
        ...parts.flatMap((part, i) => part ? [part.toUpperCase(), part[0].toUpperCase() + part.slice(1), encode(part), `${part}%2F`, `./${part}`].map(changed => parts.with(i, changed).join('/')) : [])];
      for (const spelling of new Set(spellings)) for (const [who, caller] of [['nobody', {}], ['Ben’s app', { token: on.provider.issue('ben') }]]) {
        if (who !== 'nobody' && /^\/mcp\/?$/i.test(new URL(decodeURIComponent(spelling), 'http://server').pathname)) continue; // where his token works for him
        const { status, text } = await rawRequest(method, spelling, method === 'GET' || method === 'DELETE' ? undefined : {}, caller);
        // Reaching routing (404) instead of being refused is the observed regression.
        assert.ok((status >= 200 && status < 300) || [400, 401, 403, 404, 405].includes(status), `unexpected HTTP ${status}`);
        assert.ok([400, 401, 403, ...(access === 'refused' ? [405] : [])].includes(status), `no spelling of an address opens it: ${who} ${method} ${spelling} (${access}): ${status}`);
        assert.doesNotMatch(text, /ExpenseDesk|ExpenseGate|C1/, `${who} ${method} ${spelling}`);
        asked++;
      }
    }
    assert.ok(asked > 1000);
    assert.deepEqual(await db.query('SELECT org_id, generation, status, tool_mode FROM autoorg_orgs'), before);
  });

  test('another spelling of an address is not a way around the passkey', async () => {
    await serve();
    const { ai, ana } = await liveDesk();
    await ana.http('PUT', '/desktop/secrets/bank_key', { value: 'long-enough-value' });
    const change = await ai.call('propose_change', { org_id: org, bindings: `${bindings(bank.url)}header.X-Key = "\${secret:bank_key}"\n` });
    await ana.decide(change.data.consentUrl);
    const rows = () => Promise.all([db.query('SELECT org_id, generation, status, tool_mode FROM autoorg_orgs'), db.query("SELECT name, version FROM autoorg_host_documents WHERE name NOT LIKE 'proposals/%' AND name NOT LIKE 'sessions/%' ORDER BY name")]);
    const before = await rows();
    const upper = part => part.toUpperCase(), encode = part => `%${part.charCodeAt(0).toString(16)}${part.slice(1)}`;
    for (const [method, path, body] of [['PUT', `/desktop/orgs/${org}/spend`, { dailyUsd: 50 }], ['PUT', '/desktop/secrets/bank_key', { value: 'another-value-here' }], ['DELETE', '/desktop/secrets/bank_key'], ['POST', `/v1/orgs/${org}/mode`, { mode: 'draft' }], ['DELETE', `/v1/orgs/${org}`]]) {
      const parts = path.slice(1).split('/');
      const spellings = [path, `${path}/`, `${path}//`, `/${path}`, path.replaceAll('/', '//'), `/./${path.slice(1)}`, `/x/..${path}`, `/x/%2e%2e${path}`, path.replaceAll('/', '%2F').replace('%2F', '/'), path.replaceAll('/', '\\').replace('\\', '/'), `${path}%00`, `${path}%20`, `${path};x=1`, `${path}.`,
        // A name in capitals is another name, not another spelling.
        ...parts.flatMap((part, i) => [...(part === org || part === 'bank_key' ? [] : [upper]), encode, p => encode(encode(p).replace('%', '%25')), p => `${p}%2F`, p => `%2F${p}`].map(change => `/${parts.with(i, change(part)).join('/')}`))];
      for (const spelling of spellings) for (const caller of [{ cookie: await ana.cookie(), origin: on.origin }, { token: on.provider.issue('ana') }]) {
        const { status } = await rawRequest(method, spelling, body, caller);
        assert.ok(status >= 400, `${method} ${spelling}: ${status}`);
      }
    }
    assert.deepEqual(await rows(), before);
  });

  test('what an approval connects to can’t change on another replica while it is carried out', async () => {
    await serve({ replicas: 2 });
    on.pinned = 0;
    const ai = await agent(), ana = await person();
    await ana.open(`${on.origin}/owner/connections`);
    assert.equal((await ana.http('PUT', '/desktop/secrets/bank_key', { value: 'the-approved-value' })).status, 200);
    await ai.call('create_org', { org_id: org, source, bindings: `${bindings(bank.url)}header.X-Key = "\${secret:bank_key}"\n` });
    const first = await ai.call('propose_change', { org_id: org, go_live: true });
    await ana.enroll(first.data.consentUrl);
    on.pinned = 1;
    assert.equal((await ana.http('PUT', '/desktop/secrets/bank_key', { value: 'changed-after-the-page' })).status, 200, 'only a draft uses it');
    on.pinned = 0;
    await ana.open(first.data.consentUrl);
    await ana.page.getByRole('button', { name: 'Approve', exact: true }).click();
    await ana.page.getByText(/changed after this was proposed/).waitFor();

    const second = await ai.call('propose_change', { org_id: org, go_live: true });
    await ana.open(second.data.consentUrl);
    const slow = await db.client();
    try {
      await slow.query('BEGIN');
      await slow.query('SELECT 1 FROM autoorg_orgs FOR UPDATE');
      await ana.page.getByRole('button', { name: 'Approve', exact: true }).click();
      await until('the approval under way', async () => (await db.query("SELECT 1 FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND wait_event = 'transactionid' AND datname = current_database()")).length);
      on.pinned = 1;
      let answer;
      const change = ana.http('PUT', '/desktop/secrets/bank_key', { value: 'slipped-in-between' }).then(reply => answer = reply);
      await sleep(1500);
      expectPendingWrite(answer, "an approval holds the connections on every replica");
      await slow.query('COMMIT');
      await change;
      assert.match(answer.json.error, /went live and uses this/);
    } finally { await slow.end(); }
    await until('the end', async () => (await ai.call('show_org', { org_id: org })).data.mode === 'live');
    await ai.call('send_work', claim('C1', 20));
    assert.equal(bank.requests.at(-1).headers['x-key'], 'changed-after-the-page');
  });

  test('secrets are unreadable in the database, tied to their owner, and survive a new key', async () => {
    const [old, next] = [newKey(), newKey()], typed = 'plain-ascii-secret-value-77';
    await serve({ env: { AORG_SECRET_KEYS: old } });
    const { ai, ana } = await liveDesk();
    const cookie = await ana.cookie(), save = (value, options = {}) => on.http('PUT', '/desktop/secrets/bank_key', { value }, { cookie, origin: on.origin, ...options });
    assert.equal((await save(typed)).status, 200);
    const proposal = await ai.call('propose_change', { org_id: org, bindings: `${bindings(bank.url)}header.X-Key = "\${secret:bank_key}"\n` });
    await ana.decide(proposal.data.consentUrl);
    await ai.call('send_work', claim('C1', 20));
    assert.equal(bank.requests.at(-1).headers['x-key'], typed);
    const readable = async () => { const all = await db.dump(); return [typed, Buffer.from(typed).toString('base64'), encodeURIComponent(typed), old, next].filter(form => all.includes(form)); };
    assert.deepEqual(await readable(), []);
    assert.doesNotMatch((await ana.http('GET', '/desktop/connections')).text + on.log(), new RegExp(typed));

    // Copied to somebody else, it doesn't open.
    await on.http('PUT', '/desktop/secrets/bank_key', { value: 'bens-own-secret-value' }, { cookie: await signIn(on, 'ben'), origin: on.origin });
    const values = await db.query("SELECT owner, json FROM autoorg_host_documents WHERE name = 'secret-values/bank_key' ORDER BY updated_at");
    assert.equal(values.length, 2);

    await on.restart({ AORG_SECRET_KEYS: `${next},${old}` });
    assert.match(on.nodes[0].output, /encrypted 2 stored secret/);
    await on.restart({ AORG_SECRET_KEYS: next });
    const later = await agent();
    await later.call('send_work', claim('C2', 20));
    assert.equal(bank.requests.at(-1).headers['x-key'], typed);
    assert.equal(bank.requests.length, 2);

    await db.query("UPDATE autoorg_host_documents a SET json = b.json, version = nextval('autoorg_host_version') FROM autoorg_host_documents b WHERE a.owner = $1 AND b.owner = $2 AND a.name = 'secret-values/bank_key' AND b.name = a.name", [values[0].owner, values[1].owner]);
    await on.restart();
    const swapped = await agent();
    await swapped.call('send_work', { ...claim('C3', 20), wait_sec: 2 }, { fails: null });
    assert.equal(bank.requests.length, 2, "a stored secret is tied to its owner");
  });

  test('one person’s secrets, spending and words never reach another’s pages', async () => {
    const models = await modelService();
    closers.push(async () => models.close());
    await serve({ env: { AORG_OPENROUTER_URL: models.origin }, outbound: [bank.url, models.origin] });
    const [ana, ben] = [await signIn(on, 'ana'), await signIn(on, 'ben')], as = (cookie, method, path, body) => on.http(method, path, body, { cookie, origin: on.origin });
    const [ai, his] = [await agent(), await agent('ben')];
    // Ben stores words from Ana's organization as secrets. Hers must not change, and he must not learn from it.
    for (const [name, value] of [['a', 'ExpenseDesk'], ['b', 'Approve expense claim'], ['c', 'FinanceLead']]) assert.equal((await as(ben, 'PUT', `/desktop/secrets/${name}`, { value })).status, 200);
    await ai.call('create_org', { org_id: org, source });
    await ai.call('send_work', claim('C1'));
    const shown = (await ai.call('show_org', { org_id: org })).text + JSON.stringify((await as(ana, 'GET', `/v1/orgs/${org}/role-tasks/pending`)).json) + (await as(ana, 'GET', '/owner/api/items')).text;
    assert.doesNotMatch(shown, /\[secret\]|\*{8}/, "one person's secrets don't mask another's pages");
    assert.match(shown, /ExpenseDesk[^]*FinanceLead/);
    await his.call('create_org', { org_id: 'his', source });
    assert.match((await his.call('list_orgs')).text, /\*{11}/, 'his own secrets are hidden from his own AI app');
    assert.match((await as(ben, 'GET', '/owner/api/items')).text, /./);

    // The key that starts Ana's ids can't be planted to make text disappear from what she reads.
    const [{ owner }] = await db.query("SELECT owner FROM autoorg_host_people WHERE subject = 'person-ana'");
    const planted = await ai.call('create_org', { org_id: 'planted', source, bindings: bindings(`https://good.example/${owner}-`) }, { fails: true });
    assert.match(planted.text, /can't be used here/);
    assert.doesNotMatch(shown, new RegExp(owner));

    // Drafts share one pool for each person.
    models.price = { prompt: 10, completion: 100 };
    models.usage = { prompt_tokens: 1000, completion_tokens: 17_000 };
    for (const cookie of [ana, ben]) assert.equal((await as(cookie, 'POST', '/desktop/model', { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1`, agentModel: 'openai/gpt-4o-mini', inputUsdPer1M: 10, outputUsdPer1M: 100 })).status, 200);
    const ask = async (client, id, ticket) => {
      await client.call('create_org', { org_id: id, source: fixture('helpdesk.aorg') }, { fails: null });
      return client.call('send_work', { org_id: id, message: 'Ask', payload: { ticket, text: 'Hello?' }, wait_sec: 10 }, { fails: null });
    };
    for (let i = 0; i < 4; i++) await ask(ai, `desk${i}`, 'T1');
    assert.match(JSON.stringify((await ai.call('show_org', { org_id: 'desk3' })).data.connections), /"reached":true/);
    await ask(his, 'his-desk', 'T1');
    const spent = (await his.call('show_org', { org_id: 'his-desk' })).data.connections.spend;
    assert.ok(spent.todayUsd > 0, 'what Ana spent leaves Ben’s limit alone');
  });

  test('a tool is signed in to on one replica and used, and renewed once, by both', async () => {
    const service = await protectedTool();
    closers.push(async () => service.close());
    await serve({ replicas: 2, outbound: [bank.url, service.origin] });
    const ai = await agent(), ana = await person();
    on.pinned = 0;
    await ai.call('connect_tool', { name: 'Notes', url: service.url });
    await ana.open(`${on.origin}/owner/connections`);
    await ana.page.getByRole('button', { name: 'Sign in', exact: true }).click();
    await ana.page.waitForURL(url => url.origin === service.origin);
    // The browser comes back to the other replica.
    on.pinned = 1;
    await ana.page.getByRole('link', { name: 'Allow' }).click();
    await ana.page.getByText('The tool is connected.').waitFor();
    service.expire();
    const connected = [];
    for (const replica of [0, 1]) { on.pinned = replica; connected.push(await ai.call('connect_tool', { name: 'Notes', url: service.url })); }
    for (const result of connected) assert.match(result.text, /Notes is connected/);
    service.expire();
    await Promise.all([0, 1].map(replica => call(`http://127.0.0.1:${on.nodes[replica].port}/mcp`, {
      method: 'POST', headers: { Host: new URL(on.origin).host, Authorization: `Bearer ${on.provider.issue('ana')}`, 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' },
      body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'connect_tool', arguments: { name: 'Notes', url: service.url } } }) }).then(r => r.text())));
    assert.equal(service.reused, 0, 'a refresh token used twice would be withdrawn');
    assert.doesNotMatch(await db.dump(), new RegExp([...service.secrets].join('|')));
  });

  test('the server doesn’t start half configured', async () => {
    on = await hosted(db, {});
    const attempt = changes => { const kept = { ...on.settings }; Object.assign(on.settings, changes); try { on.run('--profile', 'hosted'); return ''; } catch (error) { return String(error.stderr); } finally { on.settings = kept; } };
    assert.match(attempt({ AORG_PUBLIC_URL: 'http://aorg.example' }), /AORG_PUBLIC_URL must be https/);
    assert.match(attempt({ AORG_PUBLIC_URL: 'https://203.0.113.7' }), /AORG_PUBLIC_URL must be https/);
    assert.match(attempt({ AORG_POSTGRES: '' }), /PostgreSQL connection settings/);
    assert.match(attempt({ AORG_POSTGRES: 'Host=127.0.0.1;Port=1;Database=x;Username=x', AORG_STARTUP_RETRY_SEC: '0' }), /database can't be used/);
    assert.match(attempt({ AORG_SECRET_KEYS: 'c2hvcnQ=' }), /32-byte/);
    assert.match(attempt({ AORG_PUBLIC_URL: 'https://aorg.example', AORG_TEST_OUTBOUND: '127.0.0.1:1' }), /AORG_TEST_OUTBOUND is only/);
    const all = attempt({ AORG_PUBLIC_URL: '', AORG_OIDC_ISSUER: '', AORG_OIDC_CLIENT_SECRET: '', AORG_SECRET_KEYS: '' });
    for (const name of ['AORG_PUBLIC_URL', 'AORG_OIDC_ISSUER', 'AORG_OIDC_CLIENT_SECRET', 'AORG_SECRET_KEYS']) assert.match(all, new RegExp(`${name} is missing`));
  });
});

phase1('P3-08 phase 1 on a hosted server', {
  skip, remote: true,
  create: async outbound => {
    const data = await postgres.create(), server = await hosted(data, { outbound });
    const cookies = await signIn(server, 'ana');
    let session = cookies;
    return {
      origin: () => server.origin, env: server.settings, agent: options => connectWith(server, server.provider.issue('ana'), options), person: () => visitor(server, 'ana'),
      restart: () => server.restart(), kill: () => server.kill(0), start: () => server.start(0),
      reset: () => server.run('owner', 'reset', '--user', 'person-ana', '--yes'),
      /** Pages read with the person's session. Anything an AI app would send comes with its token. */
      async http(method, path, body, { token, ...options } = {}) {
        if (method === 'GET' || (path.startsWith('/owner/') && token === undefined)) {
          let reply = await server.http(method, path, body, { cookie: session, origin: server.origin, ...options });
          if (reply.status === 401) { session = await signIn(server, 'ana'); reply = await server.http(method, path, body, { cookie: session, origin: server.origin, ...options }); }
          return reply;
        }
        return server.http(method, path, body, { token: token === null ? undefined : token ?? server.provider.issue('ana'), ...options });
      },
      async dispose() { await server.close(); await data.drop(); },
    };
  },
});
