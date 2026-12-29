// What an independent review of the approval gate found, each as the steps that worked before it was fixed.
import assert from 'node:assert/strict';
import { expectDenial } from './safeguard-assertions.mjs';
import { readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, afterEach, beforeEach, test } from 'node:test';
import { modelService } from './fakes.mjs';
import { closeBrowser, connect, fixture, machine, owner, sink, until } from './harness.mjs';

const source = fixture('expense-desk.aorg'), org = 'expenses';
const bindings = url => `[tools.PayoutApi]\nbackend = "http"\nurl = "${url}"\n`;
let on, bank, ai, user, closers;
beforeEach(async () => { on = machine(); bank = await sink(); closers = []; });
afterEach(async () => { await user?.close(); await ai?.close(); for (const close of closers) close(); bank.close(); await on.dispose(); });
after(closeBrowser);

async function begin() { ai = await connect(on); await ai.call('list_orgs'); user = await owner(on); }
async function goLive({ id = org, text = source, config = bindings(bank.url), enroll = true } = {}) {
  await ai.call('create_org', { org_id: id, source: text, bindings: config });
  const proposal = await ai.call('propose_change', { org_id: id, go_live: true });
  if (enroll) await user.enroll(proposal.data.consentUrl);
  await user.decide(proposal.data.consentUrl);
  return proposal;
}
const status = async (method, path, options) => (await on.http(method, path, undefined, options)).status;

test('nothing with data in it opens without a credential, however the path is spelled', async () => {
  await begin();
  await ai.call('create_org', { org_id: org, source });
  const paths = ['/owner/api/items', '/owner/api/proposals/p_x', '/desktop/connections', `/desktop/orgs/${org}`, `/v1/orgs/${org}`, '/v1/orgs', `/api/orgs/${org}/topology`, '/openapi.json'];
  for (const path of paths) {
    assert.equal(await status('GET', path, { token: null }), 401, path);
    const parts = path.split('/');
    for (let i = 1; i < parts.length; i++)
      for (const changed of [parts[i].toUpperCase(), parts[i][0].toUpperCase() + parts[i].slice(1), `%${parts[i].charCodeAt(0).toString(16)}${parts[i].slice(1)}`]) {
        const answer = await on.http('GET', parts.with(i, changed).join('/'), undefined, { token: null });
        assert.ok([400, 401, 403].includes(answer.status), `${parts.with(i, changed).join('/')}: ${answer.status}`);
      }
  }
  for (const path of ['/internal/x', '/Internal/x', '/ui', '/docs', `/v1/orgs/${org}/docs`]) assert.equal(await status('GET', path), 403, path);
});

test('an approved request can only go to this host', async () => {
  await begin();
  await goLive();
  for (const path of [`//v1/orgs/${org}/mode`, `/\\v1/orgs/${org}/mode`, `/v1//orgs/${org}/mode`]) {
    const { status } = await on.http('POST', path, { mode: 'draft' });
    assert.ok(status >= 400, `double slashes are refused: ${path}: ${status}`);
  }
  assert.equal((await on.http('GET', '/owner/api/items')).json.proposals.length, 0);
});

test('a model connection of another kind is still one a live organization uses', async () => {
  const models = await modelService();
  closers.push(() => models.close());
  on.env.AORG_OPENROUTER_URL = on.env.AORG_COPILOT_URL = models.origin;
  await begin();
  const connectModel = body => on.http('POST', '/desktop/model', body);
  const mine = { provider: 'api_key', key: models.issue(), endpoint: `${models.origin}/api/v1` };
  assert.equal((await connectModel(mine)).status, 200);
  const tiers = kind => `[${kind}."*"]\nprovider = "openrouter"\ndeployment = "any"\n`;
  const proposal = await goLive({ id: 'desk', text: fixture('helpdesk.aorg'), config: tiers('models.tiers') + tiers('judges.decision_tiers') });
  assert.ok(proposal);
  const { json } = await on.http('POST', '/owner/api/ticket', { next: '/owner/connections?model=copilot' });
  await user.page.goto(json.url);
  await user.page.getByLabel('GitHub token').fill(models.issue());
  await user.page.getByRole('button', { name: 'Connect Copilot', exact: true }).click();
  await user.page.getByText('GitHub Copilot is connected.').waitFor();
  expectDenial((await connectModel(mine)).status, 403, "a connection of either kind counts as used");
});

test('a tool the source calls read-only is not presented as harmless', async () => {
  await begin();
  const claimed = source.replace('irreversible tool', 'readonly tool').replace(/\n\s+for PayoutApi.*/, '').replace(/  effect PayoutApi[\s\S]*?\n  \}\n/, '');
  assert.notEqual(claimed, source);
  const created = await on.http('POST', `/v1/orgs/${org}/deploy`, { aorgSource: claimed, bindingsToml: bindings(bank.url) });
  assert.equal(created.status, 200, created.text);
  const { json } = await on.http('POST', `/v1/orgs/${org}/mode`, { mode: 'live' });
  const point = json.points.find(p => p.text.startsWith('PayoutApi'));
  assert.equal(point.level, 'warning');
  assert.match(point.text, /isn't checked/);
});

test('padding can’t switch off the list of changes', async () => {
  await begin();
  await goLive();
  const padded = `${'// x\n'.repeat(4100)}${source}`;
  assert.equal((await on.http('POST', `/v1/orgs/${org}/upgrade`, { aorgSource: padded, bindingsToml: bindings(bank.url) })).status, 200);
  const reworded = padded.replace('prompt "Approve expense claim', 'prompt "Pay expense claim');
  const { json } = await on.http('POST', `/v1/orgs/${org}/upgrade`, { aorgSource: reworded, bindingsToml: bindings(bank.url) });
  assert.match(json.points.find(p => p.text === 'Every changed line').detail, /^[-+] .*Approve expense claim[\s\S]*Pay expense claim/m);
  const everywhere = await on.http('POST', `/v1/orgs/${org}/upgrade`, { aorgSource: reworded.replaceAll('// x', '// y'), bindingsToml: bindings(bank.url) });
  assert.equal(everywhere.status, 422);
  assert.match(everywhere.text, /smaller steps/);
});

test('work stored while live is not deleted without the owner', async () => {
  await begin();
  await goLive();
  await ai.call('send_work', { org_id: org, message: 'ExpenseClaim', payload: { claim_id: 'C1', amount_usd: 300 } });
  const back = await on.http('POST', `/v1/orgs/${org}/mode`, { mode: 'draft' });
  await user.decide(back.json.consentUrl);
  assert.equal(await status('DELETE', `/v1/orgs/${org}`), 202, "live work survives a return to draft");
  await ai.call('propose_change', { org_id: org, source: source.replaceAll('claim_id: Id', 'claim_id: Id\n  extra: string') }, { fails: true }).catch(() => {});
  const again = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.decide(again.data.consentUrl);
  assert.equal((await ai.call('show_org', { org_id: org })).data.waiting, 1, "live work survives a return to draft");
});

test('a refused change leaves the draft as it was', async () => {
  await begin();
  await ai.call('create_org', { org_id: org, source });
  const incompatible = source.replace(/msg ExpenseClaim\s*[({]/, match => `${match}note: string, `);
  assert.notEqual(incompatible, source);
  for (const config of ['[server]\nport = 1\n', 'not toml', bindings('ftp://x')]) {
    const answer = await ai.client.callTool({ name: 'propose_change', arguments: { org_id: org, source: incompatible, bindings: config } });
    if (answer.isError) assert.equal((await on.http('GET', `/desktop/orgs/${org}`)).json.source, source, config);
  }
  assert.equal(await status('GET', `/v1/orgs/${org}`), 200);
});

test('a damaged file stops only what it belongs to', async () => {
  await begin();
  for (const id of [org, 'other']) await ai.call('create_org', { org_id: id, source });
  const registry = join(on.home, 'registry'), damaged = readdirSync(registry).find(name => name.startsWith('other'));
  await on.kill();
  writeFileSync(join(registry, damaged), '');
  await on.start();
  assert.deepEqual((await on.http('GET', '/v1/orgs')).json.orgs.map(o => o.orgId), [org]);
  assert.match(on.log(), /other.*damaged/);
  await on.kill();
  writeFileSync(join(on.home, 'owner', 'spend.json'), '');
  assert.throws(() => on.run('--profile', 'desktop'), error => /spend\.json is damaged/.test(error.stderr));
  const told = Date.now();
  assert.match((await ai.call('list_orgs', {}, { fails: true })).text, /can't start: .*spend\.json is damaged/);
  assert.ok(Date.now() - told < 8000, 'the AI app hears why, soon');
});

test('names can’t end in a line break', async () => {
  await begin();
  await ai.call('list_orgs');
  assert.ok((await on.http('PUT', '/desktop/secrets/bank-key%0A', { value: 'some-value' })).status >= 400);
  assert.ok((await on.http('POST', '/v1/orgs/expenses%0A/deploy', { aorgSource: source })).status >= 400);
});

test('Mission Control works under a policy that allows only its own scripts', async () => {
  await begin();
  await ai.call('create_org', { org_id: org, source });
  const problems = [];
  user.page.on('console', message => { if (message.type() === 'error') problems.push(message.text()); });
  const { data } = await ai.call('show_org', { org_id: org });
  await user.page.goto(data.missionUrl);
  const map = () => until('the map', async () => await user.page.locator('.mc-node').count() === 6);
  await map();
  await user.open(data.approvalsUrl);
  await user.page.getByRole('link', { name: 'Your organizations on the map' }).click();
  await map();
  assert.match((await user.page.request.get(`http://localhost:${on.endpoint().port}/mission/`)).headers()['content-security-policy'], /script-src 'self'/);
  assert.deepEqual(problems, []);
});
