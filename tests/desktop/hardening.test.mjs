// Ways an agent might get around the owner without touching the passkey, each found by trying it.
import assert from 'node:assert/strict';
import { expectProposal } from './safeguard-assertions.mjs';
import { unlinkSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { after, afterEach, beforeEach, test } from 'node:test';
import { call, closeBrowser, connect, fixture, machine, owner, sink, until } from './harness.mjs';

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
  expectProposal(reply.status, "a redeploy is not a resume");
  assert.match(reply.text, /Resumes this paused organization/);
  await user.decide(reply.json.consentUrl);
  assert.equal((await on.http('GET', `/v1/orgs/${org}`)).json.status, 'active');
});

test('whoever has the port of a stopped host never gets the token, not even by passing on what the real one says', async () => {
  await ai.call('list_orgs');
  const { port } = on.endpoint(), asked = [];
  const file = join(on.home, 'endpoint.json');
  let sentAuthorization = false;
  await on.kill();
  let real, putBack = () => unlinkSync(file);
  const stranger = createServer(async (request, reply) => {
    // Record only the violation. The reporter must never serialize the header.
    sentAuthorization ||= Boolean(request.headers.authorization);
    asked.push(request.url);
    if (!real || request.headers.authorization) return reply.writeHead(200, { 'Content-Type': 'application/json' }).end('{"orgs":[],"tasks":[]}');
    // Before the answer: a client that looks again and still finds this one would start another host, which outlives the test.
    putBack();
    const said = await call(`http://127.0.0.1:${real}${request.url}`);
    assert.equal(said.status, 204);
    reply.writeHead(204, { 'X-Aorg-Proof': said.headers.get('x-aorg-proof') }).end();
  });
  // Windows can take a while to give up a port.
  await until('the port', () => new Promise(done => stranger.once('error', () => done(false)).listen(port, '127.0.0.1', () => done(true))), 60_000);
  try {
    // The number of a process that ended is given to another one sooner or later.
    const pretend = () => writeFileSync(file, JSON.stringify({ ...on.endpoint(), port, processId: process.pid }));
    pretend();
    assert.match((await ai.call('list_orgs')).text, /no organizations yet/);
    real = on.endpoint().port;
    if (sentAuthorization) assert.fail("whoever answers proves to be the host");
    assert.notEqual(real, port);
    const own = on.endpoint(), before = asked.length;
    putBack = () => writeFileSync(file, JSON.stringify(own));
    pretend();
    await ai.call('list_orgs');
    if (sentAuthorization) assert.fail("a proof is good for one port");
    assert.ok(asked.length > before, 'the question was passed on');
    assert.equal(on.endpoint().processId, own.processId);
  } finally {
    stranger.closeAllConnections();
    stranger.close();
    // A failed assertion must not leave the test runner as the PID for dispose() to kill.
    const current = on.endpoint();
    if (current?.port === port && current.processId === process.pid) putBack();
  }
  assert.ok(asked.length > 0 && asked.every(url => url.startsWith('/desktop/identity?challenge=')), asked.join(' '));
  assert.equal(sentAuthorization, false);
});

test('source can’t pull in a file from this computer', async () => {
  await ai.call('list_orgs');
  const outside = join(on.home, 'private.aorg');
  writeFileSync(outside, 'org Private version "1"\nPRIVATE-TOKEN-7\n');
  for (const [text, refusal] of [
    [`${source}\ndomain Peek from "${outside}" { }\n`, /is loaded from a file/],
    [`import "${outside}" as peek\n${source}`, /without a base directory/]
  ]) {
    const checked = await ai.call('verify_org', { source: text }, { fails: null });
    assert.ok(checked.isError);
    const viaHost = await on.http('POST', '/v1/verify', { aorgSource: text });
    const deployed = await on.http('POST', '/v1/orgs/peek/deploy', { aorgSource: text });
    assert.equal(deployed.status, 422);
    for (const answer of [checked.text, viaHost.text, deployed.text]) {
      // Only the sentinel from the outside fixture proves the parser read it.
      if (/Unexpected top-level keyword 'PRIVATE'|PRIVATE-TOKEN-7/.test(answer)) assert.fail("source is self-contained");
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
  await user.page.getByRole('button', { name: 'Approve', exact: true }).waitFor();
  const change = user.page.locator('.points li').filter({ hasText: 'Changes what its tools connect to.' }).locator('pre');
  await change.waitFor({ state: 'visible', timeout: 5000 });
  const lines = (await change.innerText()).split('\n');
  assert.ok(lines.includes(`- url = "${bank.url}"`), 'missing original tool URL in the consent diff');
  // The response filter replaces each byte with an asterisk to preserve the content length.
  if (lines.includes(`+ url = "${'*'.repeat(Buffer.byteLength(elsewhere))}"`))
    assert.fail("the owner reads the consent page unmasked");
  assert.doesNotMatch(await user.page.locator('body').innerText(), /\[secret\]/);
  await user.page.getByText(elsewhere).first().waitFor({ timeout: 5000 });
});

test('a line ending that only some readers see can’t hide a change', async () => {
  const before = `${source}\n// note\n// amount_usd > 5000\n`, hiddenChange = `${source}\n// note\r// amount_usd > 5000\n`;
  await ai.call('create_org', { org_id: org, source: before, bindings: `${bindings(bank.url)}# note\n# more\n` });
  const live = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(live.data.consentUrl);
  await user.decide(live.data.consentUrl);
  const malformed = await on.http('POST', `/v1/orgs/${org}/upgrade`, { aorgSource: hiddenChange, bindingsToml: `${bindings(bank.url)}# note\r# more\n` });
  assert.equal(malformed.status, 422, malformed.text);
  assert.match(malformed.text, /Invalid TOML/);
  const reply = await on.http('POST', `/v1/orgs/${org}/upgrade`, { aorgSource: hiddenChange, bindingsToml: `${bindings(bank.url)}# note\n# more\n# visible change\n` });
  assert.equal(reply.status, 202, reply.text);
  const sourcePoint = reply.json.points.find(p => p.text === 'Every changed line');
  assert.match(sourcePoint?.detail ?? "", /\r/, "the source diff shows every differing character");
  const bindingsPoint = reply.json.points.find(p => p.text === 'Changes what its tools connect to.');
  assert.match(bindingsPoint?.detail ?? "", /visible change/, "valid binding changes remain visible");
  await user.page.goto(reply.json.consentUrl);
  await user.page.getByText('[U+000D]').first().waitFor({ state: 'attached' });
});

test('invisible characters are shown on the consent page', async () => {
  await goLive();
  const tag = String.fromCodePoint(0xE0041), others = ['\u2800', '\u3164', '\uFE0F', '\u{E0101}', '\u00a0'];
  const sneaky = source.replace('prompt "Approve expense claim', `prompt "Approve ${tag}${others.join('')} expense claim`);
  const proposal = await ai.call('propose_change', { org_id: org, source: sneaky });
  await user.page.goto(proposal.data.consentUrl);
  await user.page.getByText('Every changed line').click();
  assert.ok((await user.page.locator('body').innerText()).includes('[U+E0041][U+2800][U+3164][U+FE0F][U+E0101][U+00A0]'), "invisible characters are marked");
  await user.page.getByText('Approve [U+E0041][U+2800][U+3164][U+FE0F][U+E0101][U+00A0] expense claim').first().waitFor();
});

test('two ids that differ only in letter case never share an organization', async () => {
  await goLive();
  assert.equal((await on.http('GET', '/v1/orgs/EXPENSES')).status, 404);
  const other = await on.http('POST', '/v1/orgs/EXPENSES/deploy', { aorgSource: source });
  const { mode } = (await ai.call('show_org', { org_id: org })).data;
  assert.equal(mode, 'live');
  // Where the disk tells them apart both can exist; elsewhere the second one is refused.
  if (other.status === 200) assert.equal((await ai.call('show_org', { org_id: 'EXPENSES' })).data.mode, 'draft');
  else assert.match(other.text, /letter case/);
});

test('Windows line endings are not marked as something odd', async () => {
  await ai.call('create_org', { org_id: org, source: source.replaceAll('\n', '\r\n'), bindings: bindings(bank.url) });
  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(proposal.data.consentUrl);
  await user.page.goto(proposal.data.consentUrl);
  await user.page.getByText('The whole organization, as written').click();
  await user.page.getByText('decision ApprovalTier').first().waitFor();
  assert.doesNotMatch(await user.page.locator('body').innerText(), /U\+000D/);
});
