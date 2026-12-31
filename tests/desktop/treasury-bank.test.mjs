// examples/LiveTreasuryBank, run both ways: from an AI app, and with a standard aorg-server and the bank's own page.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { after, afterEach, beforeEach, test } from 'node:test';
import { browserFor, call, closeBrowser, connect, machine, owner, root, server, sleep, until } from './harness.mjs';
import { freePort } from './hosted.mjs';

const example = join(root, 'examples/LiveTreasuryBank'), read = file => readFileSync(join(example, file), 'utf8').replaceAll('\r\n', '\n');
const org = 'treasury';
let closers, bank, analyst;
after(closeBrowser);
beforeEach(async () => { closers = []; analyst = await riskAnalyst(); });
afterEach(async () => { for (const close of closers.reverse()) await close(); });

/** The model behind TreasuryAnalystAgent: checks the balance, writes a note, then scores urgent wires 90 and the rest 20. */
async function riskAnalyst() {
  const self = { delay: 0, reviews: 0 };
  const http = createServer(async (request, reply) => {
    const body = JSON.parse(Buffer.concat(await request.toArray()).toString() || '{}');
    if (!body.messages) return reply.writeHead(200, { 'Content-Type': 'application/json' }).end('{"data":[]}');
    await sleep(self.delay);
    const said = JSON.stringify(body.messages), transfer_id = said.match(/TX-[A-Za-z0-9-]+/)[0], risk_score = said.includes('urgent wire') ? 90 : 20;
    const step = [
      ['BankRead_get_account', { account_id: 'Operating' }],
      ['BankBoard_post_note', { transfer_id, author: 'TreasuryAnalystAgent', note: `Checked [risk_score=${risk_score}]` }],
      [body.tools?.map(tool => tool.function.name).find(name => name.startsWith('emit_')), { transfer_id, risk_score, summary: 'Reviewed' }],
    ][body.messages.filter(message => message.role === 'tool').length];
    if (step?.[0]?.startsWith('emit_')) self.reviews++;
    const message = step ? { role: 'assistant', content: null, tool_calls: [{ id: randomUUID(), type: 'function', function: { name: step[0], arguments: JSON.stringify(step[1]) } }] }
      : { role: 'assistant', content: 'Done.' };
    reply.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ id: randomUUID(), object: 'chat.completion', created: 1, model: body.model,
      choices: [{ index: 0, message, finish_reason: step ? 'tool_calls' : 'stop' }], usage: { prompt_tokens: 10, completion_tokens: 10, total_tokens: 20 } }));
  });
  await new Promise(done => http.listen(0, '127.0.0.1', done));
  closers.push(() => { http.closeAllConnections(); http.close(); });
  return Object.assign(self, { origin: `http://127.0.0.1:${http.address().port}` });
}

const stopped = child => new Promise(done => { if (child.exitCode !== null || child.signalCode) return done(); child.on('exit', done); child.kill(); });

/** The bank as its README starts it, with its page open in a browser. */
async function openBank(aorg = 'http://127.0.0.1:9') {
  const port = await freePort(), url = `http://127.0.0.1:${port}`;
  const child = spawn(process.platform === 'win32' ? 'python' : 'python3', [join(example, 'app/server.py')], { env: { ...process.env, PORT: String(port), AORG_SERVER_URL: aorg, PYTHONDONTWRITEBYTECODE: '1' }, stdio: 'ignore' });
  closers.push(() => stopped(child));
  const state = async () => (await call(`${url}/api/state`)).json();
  await until('the bank', () => state().then(() => true, () => false));
  const context = await (await browserFor()).newContext(), page = await context.newPage(), problems = [];
  closers.push(() => context.close());
  page.on('pageerror', error => problems.push(String(error)));
  await page.goto(url);
  return {
    url, page, problems, state,
    balance: async id => (await state()).accounts.find(account => account.Id === id).BalanceUsd,
    /** Waits until the page itself shows a transfer with exactly this status, and with all of these texts. While it is still SETTLING, its details already say "Auto-settled". */
    async shows(id, status, ...texts) {
      const row = page.locator('#transfers tr', { hasText: id });
      try {
        await row.getByText(status, { exact: true }).waitFor({ timeout: 30_000 });
        for (const text of texts) await row.getByText(text).first().waitFor({ timeout: 30_000 });
      }
      catch { throw new Error(`The page doesn't show ${[status, ...texts].join(', ')} for ${id}: ${await page.locator('#transfers').innerText()}`); }
    },
  };
}

test('an AI app can run the treasury bank, and only its owner approves', async () => {
  bank = await openBank();
  const on = machine(), ai = await connect(on), user = await owner(on);
  closers.push(() => on.dispose(), ai.close, user.close);
  const at = text => text.replaceAll('http://127.0.0.1:3000', bank.url), source = read('treasury.aorg'), bindings = at(read('bindings/ai-app.toml'));
  const send = (transfer_id, amount_usd, memo, to_account = 'VendorEscrow') => ai.call('send_work', { org_id: org, message: 'TransferRequested', payload: { transfer_id, from_account: 'Operating', to_account, amount_usd, memo }, wait_sec: 20 }, { fails: null });

  await ai.call('create_org', { org_id: org, source, bindings });
  const { json } = await on.http('POST', '/owner/api/ticket', { next: '/owner/connections' });
  await user.page.goto(json.url);
  const connected = await user.page.evaluate(body => fetch('/desktop/model', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body }).then(reply => reply.status),
    JSON.stringify({ provider: 'api_key', key: 'sk-fake-123456789', endpoint: `${analyst.origin}/v1`, agentModel: 'openai/gpt-4o-mini', inputUsdPer1M: 0.1, outputUsdPer1M: 0.1 }));
  assert.equal(connected, 200);

  assert.match((await send('TX-DRAFT', 2500, 'June invoice')).text, /"status":"SETTLED"/);
  assert.deepEqual((await bank.state()).transfers, [], 'a draft never reaches the bank');

  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(proposal.data.consentUrl);
  await user.decide(proposal.data.consentUrl);

  assert.match((await send('TX-SMALL', 2500, 'June invoice')).text, /"status":"SETTLED"/);
  await bank.shows('TX-SMALL', 'SETTLED', 'Operating → VendorEscrow', 'June invoice', '$2,500', 'risk_score=20');
  assert.equal(await bank.balance('Operating'), 47_500);

  // Waiting for a person is when the page has to say what for.
  assert.equal((await send('TX-LARGE', 15_000, 'Quarterly escrow')).data.status, 'awaiting_role_task');
  await bank.shows('TX-LARGE', 'AWAITING_APPROVAL', 'Operating → VendorEscrow', '$15,000', 'risk_score=20');
  assert.equal(await bank.balance('Operating'), 47_500);
  assert.match((await ai.call('simulate_decision', { org_id: org, response: { approved: true } }, { fails: true })).text, /Only the owner/);
  const decide = async approved => {
    await user.open((await ai.call('list_approvals')).data.approvalsUrl ?? (await ai.call('show_org', { org_id: org })).data.approvalsUrl);
    await user.page.locator('a.card').first().click();
    await user.page.getByLabel('Approved').selectOption(String(approved));
    await user.page.getByRole('button', { name: 'Submit' }).click();
    await user.page.getByRole('heading', { name: 'Done' }).waitFor();
  };
  await decide(true);
  await bank.shows('TX-LARGE', 'SETTLED');
  assert.equal(await bank.balance('Operating'), 32_500);

  await send('TX-RISKY', 100, 'urgent wire');
  await bank.shows('TX-RISKY', 'AWAITING_APPROVAL', 'risk_score=90');
  await decide(false);
  await bank.shows('TX-RISKY', 'REJECTED');
  assert.equal(await bank.balance('Operating'), 32_500);

  // Sent again with another destination while the first is under review: the review was about the first.
  analyst.delay = 700;
  const first = send('TX-SWAP', 500, 'June payroll', 'Payroll');
  await bank.shows('TX-SWAP', 'UNDER_REVIEW');
  const reviews = analyst.reviews;
  const second = await send('TX-SWAP', 500, 'urgent wire', 'Reserve');
  assert.doesNotMatch(second.text, /SETTLED/);
  assert.match((await first).text, /"status":"SETTLED"/);
  await bank.shows('TX-SWAP', 'SETTLED', 'Operating → Payroll');
  assert.deepEqual([await bank.balance('Payroll'), await bank.balance('Reserve'), analyst.reviews - reviews], [25_500, 100_000, 1]);
  assert.deepEqual([...bank.problems, ...user.problems], []);
});

test('the bank speaks MCP well enough for connect_tool', async () => {
  bank = await openBank();
  const notified = await call(`${bank.url}/mcp`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) });
  assert.deepEqual([notified.status, await notified.text()], [202, ''], 'a notification gets no answer');
  const on = machine(), ai = await connect(on);
  closers.push(() => on.dispose(), ai.close);
  const { text } = await ai.call('connect_tool', { name: 'Bank', url: `${bank.url}/mcp` });
  assert.match(text, /offers 6 operations/);
  assert.match(text, /readonly tool \w+ \{[^}]*get_account\(account_id: Str\)[^}]*list_transfers/);
  assert.match(text, /execute_transfer\(transfer_id: Str, from_account: Str, to_account: Str, amount_usd: Int, memo: Str\)/);
});

test('a standard aorg-server runs the treasury bank from its own page', async t => {
  const port = await freePort(), aorg = `http://127.0.0.1:${port}`;
  bank = await openBank(aorg);
  const on = machine();
  closers.push(() => on.dispose());
  // As documented, with another model provider in place of Foundry.
  const bindings = read('bindings/aorg.dev.toml').replaceAll('http://127.0.0.1:3000', bank.url).replace(/\[foundry\]\n.*\n/, '[openrouter]\napi_key = "sk-fake"\n')
    .replace('provider = "foundry"', 'provider = "openrouter"').replace('gpt-5.4-mini', 'openai/gpt-4o-mini').replace(/^protocol = .*\n/m, '');
  const file = join(on.tools, 'bank.toml');
  writeFileSync(file, bindings);
  let log = '';
  const child = spawn(server, ['--spec', join(example, 'treasury.aorg'), '--bindings', file, '--port', String(port), '--ui'],
    { cwd: on.tools, env: { ...on.env, OPENROUTER_BASE_URL: `${analyst.origin}/api/v1` }, stdio: ['ignore', 'pipe', 'pipe'] });
  for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => log += chunk);
  closers.push(() => stopped(child));
  await until('aorg-server', () => call(`${aorg}/healthz`).then(reply => reply.ok, () => false), 30_000).catch(error => { throw new Error(`${error.message}\n${log.slice(-2000)}`); });

  const { page } = bank;
  const submit = async (preset, memo) => {
    const known = (await bank.state()).transfers.length;
    await page.getByRole('button', { name: preset }).click();
    if (memo) await page.locator('#memo').fill(memo);
    await page.locator('#transferForm button[type=submit]').click();
    return (await until('the transfer', async () => { const { transfers } = await bank.state(); return transfers.length > known && transfers[0]; })).Id;
  };
  try {
    await bank.shows(await submit(/2,500/), 'SETTLED', '$2,500', 'risk_score=20');
    assert.equal(await bank.balance('Operating'), 47_500);
    assert.equal((await bank.state()).transfers.length, 1, 'the board has it once');

    const large = await submit(/15,000/);
    await bank.shows(large, 'AWAITING_APPROVAL');
    assert.equal(await bank.balance('Operating'), 47_500);
    await page.locator('#approvals').getByRole('button', { name: 'Approve' }).click();
    await bank.shows(large, 'SETTLED');
    assert.equal(await bank.balance('Operating'), 32_500);

    const risky = await submit(/2,500/, 'urgent wire');
    await bank.shows(risky, 'AWAITING_APPROVAL', 'risk_score=90');
    await page.locator('#approvals').getByRole('button', { name: 'Reject' }).click();
    await bank.shows(risky, 'REJECTED');
    assert.equal(await bank.balance('Operating'), 32_500);
    assert.deepEqual(bank.problems, []);
  } catch (error) {
    t.diagnostic(`aorg-server said:\n${log.slice(-4000)}`);
    throw error;
  }
});
