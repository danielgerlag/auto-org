// The hosted server with a real OpenID provider: Keycloak, from the realm file and the image that operators get.
import assert from 'node:assert/strict';
import { after, afterEach, before, beforeEach, describe, test } from 'node:test';
import { closeBrowser, fixture, sink, sleep, until } from './harness.mjs';
import { connectByUrl, database, hosted, visitor } from './hosted.mjs';
import { keycloak } from './keycloak.mjs';

const postgres = await database(), skip = postgres.missing ?? false;
const source = fixture('expense-desk.aorg'), org = 'expenses';
const claim = (id, amount) => ({ org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
let running, provider, db, on, bank, closers;
before(async () => {
  if (skip) return;
  running = await keycloak();
  // A hosted server closes the provider it was given, and this one serves every test.
  provider = { ...running, close() {} };
});
after(async () => { await closeBrowser(); running?.close(); postgres.close?.(); });
beforeEach(async () => { if (skip) return; closers = []; db = await postgres.create(); bank = await sink(); });
afterEach(async () => {
  if (skip) return;
  for (const close of closers.reverse()) await close().catch(() => {});
  await on?.close();
  bank.close();
  await db.drop();
});
const later = thing => { closers.push(thing.close); return thing; };
const claims = token => JSON.parse(Buffer.from(token.split('.')[1], 'base64url'));

describe('Keycloak', { skip }, () => {
  test('an app needs only the address, and its owner approves with a passkey', async () => {
    on = await hosted(db, { provider, replicas: 2, outbound: [bank.url], env: { AORG_OIDC_SCOPE: 'aorg' } });
    const ai = later(await connectByUrl(on, 'Ana')), ana = later(await visitor(on, 'Ana'));
    const token = claims(ai.saved.tokens.access_token);
    assert.ok(token.aud.includes(`${on.origin}/mcp`));
    assert.equal(token.sub, (await provider.user('ana')).id);

    await ai.call('create_org', { org_id: org, source, bindings: `[tools.PayoutApi]\nbackend = "http"\nurl = "${bank.url}"\n` });
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    // Setting up the first passkey makes Keycloak ask for the password again, although she just signed in.
    await ana.enroll(proposal.data.consentUrl);
    await ana.decide(proposal.data.consentUrl);
    const sent = await ai.call('send_work', claim('C1', 300));
    assert.equal(sent.data.status, 'awaiting_role_task');
    assert.equal(bank.requests.length, 0);
    const [task] = (await ana.http('GET', '/owner/api/items')).json.tasks;
    await ana.decide(`${on.origin}${task.url}`);
    await until('the payment', () => bank.requests.length === 1);
    const history = (await ana.http('GET', '/owner/api/history')).json.entries;
    // Her app came first, with a token that doesn't have her name.
    assert.ok(history.some(entry => entry.action === 'deploy') && history.every(entry => entry.name === 'Ana Example'), JSON.stringify(history));

    const other = later(await connectByUrl(on, 'Ben')), ben = later(await visitor(on, 'Ben'));
    assert.deepEqual((await other.call('list_orgs')).data.orgs, []);
    assert.match((await other.call('show_org', { org_id: org }, { fails: true })).text, /no organization/);
    await ben.open(`${on.origin}/owner/approvals`);
    await ben.page.getByRole('heading', { name: 'Nothing is waiting for you' }).waitFor();
    assert.deepEqual([...ana.problems, ...ben.problems], []);
  });

  test('an app stays connected when its token runs out, until access is withdrawn', async () => {
    on = await hosted(db, { provider, env: { AORG_OIDC_INTROSPECTION_URL: provider.introspection, AORG_OIDC_SCOPE: 'aorg' } });
    await provider.api('PUT', '/aorg', { accessTokenLifespan: 5 });
    // As VS Code does it: registers for what the server says it needs, then also asks to stay signed in.
    const ai = later(await connectByUrl(on, 'Ana', { register: 'aorg', ask: 'aorg offline_access' })), first = ai.saved.tokens.access_token;
    await ai.call('list_orgs');
    // The server allows for clocks that differ by up to 30 seconds.
    await sleep(37_000);
    await ai.call('list_orgs');
    assert.notEqual(ai.saved.tokens.access_token, first, 'renewed without asking her');

    await provider.api('PUT', '/aorg', { accessTokenLifespan: 600 });
    const again = later(await connectByUrl(on, 'Ana')), { access_token } = again.saved.tokens;
    const ask = () => on.http('POST', '/mcp', { jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} }, { token: access_token, headers: { Accept: 'application/json, text/event-stream', 'MCP-Protocol-Version': '2025-06-18' } });
    assert.equal((await ask()).status, 200);
    // As when somebody leaves.
    await provider.api('PUT', `/aorg/users/${(await provider.user('ana')).id}`, { enabled: false });
    await until('the token to be refused', async () => (await ask()).status === 401, 40_000);
    assert.ok(claims(access_token).exp > Date.now() / 1000 + 60, 'it had not run out');
  });
});
