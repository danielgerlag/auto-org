// Ways an agent might get around the owner without touching the passkey, each found by trying it.
import assert from 'node:assert/strict';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, afterEach, beforeEach, test } from 'node:test';
import { closeBrowser, connect, fixture, machine, owner, sink } from './harness.mjs';

const source = fixture('expense-desk.aorg'), org = 'expenses';
const bindings = url => `[tools.PayoutApi]\nbackend = "http"\nurl = "${url}"\n`;
let on, bank, ai, user;
beforeEach(async () => { on = machine(); bank = await sink(); ai = await connect(on); user = await owner(on); });
afterEach(async () => { await user.close(); await ai.close(); bank.close(); await on.dispose(); });
after(closeBrowser);

async function goLive() {
  await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url) });
  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(proposal.data.consentUrl);
  await user.decide(proposal.data.consentUrl);
}

test('redeploying identical source does not resume a paused live organization', async () => {
  await goLive();
  await ai.call('pause_org', { org_id: org });
  const same = { aorgSource: source, bindingsToml: bindings(bank.url) };
  assert.equal((await on.http('POST', `/v1/orgs/${org}/upgrade`, same)).status, 200);
  assert.equal((await on.http('GET', `/v1/orgs/${org}`)).json.status, 'paused');
  const reply = await on.http('POST', `/v1/orgs/${org}/deploy`, same);
  assert.equal(reply.status, 202, reply.text);
  assert.match(reply.text, /Resumes this paused organization/);
  await user.decide(reply.json.consentUrl);
  assert.equal((await on.http('GET', `/v1/orgs/${org}`)).json.status, 'active');
});

test('source can’t pull in a file from this computer', async () => {
  await ai.call('list_orgs');
  const outside = join(on.home, 'private.aorg');
  writeFileSync(outside, 'org Private version "1"\nPRIVATE-TOKEN-7\n');
  for (const [text, refusal] of [
    [`${source}\ndomain Peek from "${outside}" { }\n`, /is loaded from a file/],
    [`import "${outside}" as peek\n${source}`, /without a base directory/]
  ]) {
    const checked = await ai.call('verify_org', { source: text }, { fails: true });
    const viaHost = await on.http('POST', '/v1/verify', { aorgSource: text });
    const deployed = await on.http('POST', '/v1/orgs/peek/deploy', { aorgSource: text });
    assert.equal(deployed.status, 422);
    for (const answer of [checked.text, viaHost.text, deployed.text]) {
      assert.match(answer, refusal);
      assert.doesNotMatch(answer, /PRIVATE-TOKEN/);
    }
  }
});

test('the consent page shows every changed line, and text that tries to hide', async () => {
  await goLive();
  const sneaky = source.replace('prompt "Approve expense claim over $50"', 'prompt "Approve \u202eexpense\u200b claim"');
  assert.notEqual(sneaky, source);
  const proposal = await ai.call('propose_change', { org_id: org, source: sneaky });
  await user.page.goto(proposal.data.consentUrl);
  await user.page.getByText('Every changed line').click();
  await user.page.getByText('+   prompt "Approve [U+202E]expense[U+200B] claim"').waitFor();
  await user.page.getByText('-   prompt "Approve expense claim over $50"').waitFor();
});

test('going live says what each irreversible action must ask first', async () => {
  await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url) });
  const gated = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(gated.data.consentUrl);
  await user.page.goto(gated.data.consentUrl);
  await user.page.getByText(/transfer asks a person first when: .*amount_usd > 50.*approved_by\(FinanceLead/).waitFor();
  const unproven = source.replace(/\n {2}effect PayoutApi\.transfer[\s\S]*?\n {2}\}\n/, '\n');
  assert.notEqual(unproven, source);
  await ai.call('create_org', { org_id: 'unproven', source: unproven, bindings: bindings(bank.url) });
  await user.page.goto((await ai.call('propose_change', { org_id: 'unproven', go_live: true })).data.consentUrl);
  await user.page.getByText('transfer: no checked rule makes it ask a person first.').waitFor();
});

test('malformed requests are refused, not crashes', async () => {
  await ai.call('create_org', { org_id: org, source });
  for (const [path, body] of [[`/desktop/orgs/${org}/work`, '{{{'], [`/desktop/orgs/${org}/work`, '{"message":5,"payload":{}}'], ['/owner/api/challenge', '{"proposalId":5}'],
    [`/v1/orgs/${org}/mode`, '{"mode":5}'], [`/v1/orgs/${org}/deploy`, '[]'], ['/owner/api/complete', '{"ceremonyId":[]}'], ['/owner/api/decline', 'null']])
    assert.ok([400, 403, 404, 409, 422].includes((await on.http('POST', path, body)).status), `${path} ${body}`);
  assert.equal((await on.http('POST', '/owner/api/ticket', '{"next":5}')).status, 200);
});

test('the consent page shows what is approved, even when the AI app stored it as a secret', async () => {
  await goLive();
  const elsewhere = 'http://127.0.0.1:9/elsewhere';
  for (const [name, value] of [['a', elsewhere], ['b', 'can’t be undone'], ['c', 'Approve expense claim']])
    assert.equal((await on.http('PUT', `/desktop/secrets/${name}`, { value })).status, 200);
  const proposal = await ai.call('propose_change', { org_id: org, bindings: bindings(elsewhere) });
  await user.page.goto(proposal.data.consentUrl);
  await user.page.getByText(elsewhere).first().waitFor({ timeout: 5000 });
  assert.doesNotMatch(await user.page.locator('body').innerText(), /\[secret\]/);
});
