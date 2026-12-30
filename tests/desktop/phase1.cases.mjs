// Phase 1 acceptance: an AI app builds an organization, it survives, and only its owner can make it consequential. The same
// cases run against the host on a user's computer and against a hosted server.
import assert from 'node:assert/strict';
import { expectDenial, expectDraftRefusal } from './safeguard-assertions.mjs';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { closeBrowser, endTree, fixture, machine, sink, sleep, until } from './harness.mjs';

const source = fixture('expense-desk.aorg');
const org = 'expenses';
const claim = (id, amount = 300) => ({ org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
const bindings = url => `[tools.PayoutApi]\nbackend = "http"\nurl = "${url}"\n`;

/** The same organization with its approval step taken out, as a careless or hostile agent might write it. */
function withoutGate(text) {
  const start = text.indexOf('      NeedsFinanceLead => {'), end = text.indexOf('      }\n', start) + '      }\n'.length;
  const changed = text.slice(0, start) + '      NeedsFinanceLead => do pay(amount_usd)\n' + text.slice(end);
  return changed.slice(0, changed.indexOf('verify HumanGateProof')) + `verify StillChecked {
  bounds { Id: {"C1"} amount_usd: {25, 300} max_mailboxes: 4 max_agent_steps: 0 }
  input Employee: ExpenseClaim -> ExpenseGateActor
  for ExpenseGateActor { invariant PaysClaims: paid implies paid_usd > 0 }
}
`;
}

/**
 * `create` makes a fresh world that may reach the given services: { agent, person, http, origin, restart, kill, start, run, dispose }.
 * `remote` worlds have no host process on the user's computer, and accept an AI app's token only at the MCP address.
 */
export function phase1(name, { create, remote = false, skip = false }) {
let on, bank, other, closers;
beforeEach(async () => { [bank, other] = [await sink(), await sink()]; on = await create([bank.url, other.url]); closers = []; });
afterEach(async () => {
  for (const close of closers.reverse()) await close().catch(() => {});
  bank.close();
  other.close();
  await on?.dispose();
});
after(closeBrowser);

const local = { skip: remote && 'about the host process on a user’s own computer' };
async function agent(options) { const client = await on.agent(options); closers.push(client.close); return client; }
async function person() { const user = await on.person(); closers.push(user.close); return user; }

/** A live expense desk connected to the outside service, taken live by its enrolled owner. */
async function liveDesk() {
  const ai = await agent(), user = await person();
  await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url) });
  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(proposal.data.consentUrl);
  await user.decide(proposal.data.consentUrl);
  assert.equal((await ai.call('show_org', { org_id: org })).data.mode, 'live');
  return { ai, user };
}

const approvals = async ai => (await ai.call('list_approvals')).data;
const tasks = async () => (await on.http('GET', `/v1/orgs/${org}/role-tasks/pending`)).json.pending;

describe(name, { skip }, () => {
  test('P1-01 full loop: build, go live, crash, approve, paid once', async () => {
    const { ai, user } = await liveDesk();
    const sent = await ai.call('send_work', claim('C1'));
    assert.equal(sent.data.status, 'awaiting_role_task');
    assert.match(sent.text, /FinanceLead/);
    assert.equal(bank.requests.length, 0);

    await on.restart();
    const waiting = await ai.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id });
    assert.equal(waiting.data.status, 'awaiting_role_task');
    assert.equal((await ai.call('show_org', { org_id: org })).data.waiting, 1);

    const [task] = await tasks();
    await user.decide(`${on.origin()}/owner/tasks/${org}/${task.taskId}`);
    const done = await until('completion', async () => {
      const status = await ai.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id, wait_sec: 5 });
      return status.data.status === 'completed' && status;
    });
    assert.deepEqual(done.data.outputs.map(o => o.msgType), ['ExpensePaid']);
    assert.equal(bank.requests.length, 1);
    assert.match(bank.requests[0].body, /300/);
    await sleep(3500);
    assert.equal(bank.requests.length, 1, 'the recovery loop must not pay again');
    assert.deepEqual(user.problems, []);
  });

  test('P1-02 closing the AI app leaves the organization running', local, async () => {
    const ai = await agent();
    await ai.call('create_org', { org_id: org, source });
    const sent = await ai.call('send_work', claim('C1'));
    const before = on.endpoint().processId;
    // As AI apps do it: everything started below the MCP process, asked to stop.
    endTree(ai.transport.pid);
    await sleep(1500);
    assert.ok(await on.alive(), 'the host must not be found below the app that started it');
    const next = await agent();
    assert.equal((await next.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id })).data.status, 'awaiting_role_task');
    assert.equal(on.endpoint().processId, before);
  });

  test('P1-03 a crash during delivery retries with the same idempotency key', async () => {
    const { ai } = await liveDesk();
    bank.hold = true;
    const sending = ai.call('send_work', { ...claim('C2', 20), wait_sec: 1 });
    await until('the payment request', () => bank.requests.length > 0);
    await sending;
    await on.kill();
    bank.hold = false;
    await on.start();
    // Another replica could still be delivering, so a hosted server waits for the claim to run out.
    await until('redelivery', () => bank.requests.length > 1, remote ? 60_000 : 15_000);
    await sleep(3500);
    const keys = new Set(bank.requests.map(r => r.headers['idempotency-key']));
    assert.equal(keys.size, 1);
    assert.ok([...keys][0]);
  });

  test('P1-04 two apps starting at once share one host', local, async () => {
    const [a, b] = await Promise.all([agent(), agent()]);
    await Promise.all([a.call('list_orgs'), b.call('list_orgs')]);
    await a.call('create_org', { org_id: org, source });
    assert.match((await b.call('list_orgs')).text, /expenses/);
    assert.equal((on.log().match(/desktop host ready/g) ?? []).length, 1);
  });

  test('P1-04b hosts that start at the same moment don’t stop each other', local, async () => {
    // Different users of one computer, whose services all start at login and want the same port.
    const others = Array.from({ length: 5 }, () => machine());
    try {
      const ports = (await Promise.all(others.map(each => each.start()))).map(endpoint => endpoint.port);
      assert.equal(new Set(ports).size, others.length);
    } finally { for (const each of others) await each.dispose(); }
  });

  test('P1-05 history survives a restart', async () => {
    const ai = await agent();
    await ai.call('create_org', { org_id: org, source });
    await ai.call('send_work', claim('C1', 20));
    const before = (await on.http('GET', `/v1/orgs/${org}/flights`)).json;
    assert.ok(before.length > 0);
    await on.restart();
    const after = (await on.http('GET', `/v1/orgs/${org}/flights`)).json;
    assert.deepEqual(after.slice(0, before.length), before, "history is restored");
    assert.match((await ai.call('show_org', { org_id: org })).text, /ExpensePaid/);
  });

  test('P1-06 an agent cannot answer an approval', async () => {
    const { ai } = await liveDesk();
    await ai.call('send_work', claim('C1'));
    const [task] = await tasks();
    const path = `/v1/orgs/${org}/role-tasks/${task.taskId}/respond`;
    const answer = { response: { approved: true }, principal: 'cfo@corp' };
    assert.equal((await on.http('POST', path, answer, { token: null })).status, 401);
    assert.equal((await on.http('POST', path, answer, { token: 'wrong' })).status, remote ? 403 : 401);
    expectDenial((await on.http('POST', path, answer)).status, 403, "approvals need the owner");
    assert.equal((await on.http('POST', path, answer, { headers: { 'X-Aorg-Owner-Grant': 'guess' } })).status, 403);
    for (const variant of [`/v1/orgs/${org}/role-tasks/callback`, path.replace('/v1/', '//v1/'), path.replace('respond', 'RESPOND'), `${path}/`])
      assert.ok((await on.http('POST', variant, answer)).status >= 400, variant);
    assert.equal((await tasks()).length, 1);
    assert.equal(bank.requests.length, 0);
    for (const tool of (await ai.client.listTools()).tools) assert.doesNotMatch(tool.name, /approve|respond/);
  });

  test('P1-07 an agent cannot remove the approval step from a live organization', async () => {
    const { ai, user } = await liveDesk();
    const law = async () => (await on.http('GET', `/v1/orgs/${org}`)).json.lawSha256;
    const before = await law(), body = { aorgSource: withoutGate(source), bindingsToml: bindings(bank.url) };
    const viaTool = await ai.call('propose_change', { org_id: org, source: withoutGate(source) });
    assert.equal(viaTool.data.status, 'consent_required', "live changes need the owner");
    for (const route of ['deploy', 'upgrade']) {
      const reply = await on.http('POST', `/v1/orgs/${org}/${route}`, body);
      assert.equal(reply.status, remote ? 403 : 202, reply.text);
      if (!remote) assert.equal(reply.json.status, 'consent_required');
    }
    assert.equal(await law(), before);
    assert.equal((await ai.call('send_work', claim('C1'))).data.status, 'awaiting_role_task');
    assert.equal(bank.requests.length, 0);

    const { changes, approvalsUrl } = await approvals(ai);
    assert.equal(changes.length, 1, 'repeated requests replace each other');
    await user.page.goto(approvalsUrl);
    await user.page.getByText('Change how ExpenseDesk works').click();
    await user.page.getByText(/lost approval gate/i).waitFor();
    await user.page.getByText(/Over50RequiresFinanceLead/).first().waitFor();
    await user.page.getByRole('button', { name: 'Decline' }).click();
    await user.page.getByRole('heading', { name: 'Declined' }).waitFor();
    assert.equal(await law(), before);
  });

  test('P1-08 an edit that changes nothing needs no approval', async () => {
    const { ai } = await liveDesk();
    const generation = (await on.http('GET', `/v1/orgs/${org}`)).json.generation;
    const result = await ai.call('propose_change', { org_id: org, source: `// Reworded comment only.\n${source}` });
    assert.equal(result.data.mode, 'live');
    assert.ok((await on.http('GET', `/v1/orgs/${org}`)).json.generation > generation);
    assert.equal((await approvals(ai)).changes.length, 0);
  });

  test('P1-09 changing where a tool points needs the owner', async () => {
    const { ai, user } = await liveDesk();
    const result = await ai.call('propose_change', { org_id: org, bindings: bindings(other.url) });
    assert.equal(result.data.status, 'consent_required', "binding changes need the owner");
    await user.page.goto(result.data.consentUrl);
    await user.page.getByText(`+ url = "${other.url}"`).waitFor();
    await ai.call('send_work', claim('C1', 20));
    assert.deepEqual([bank.requests.length, other.requests.length], [1, 0]);
    await user.decide(result.data.consentUrl);
    await ai.call('send_work', claim('C2', 20));
    assert.deepEqual([bank.requests.length, other.requests.length], [1, 1]);
  });

  test('P1-10 a signature works once, for one thing, while nothing has changed', async () => {
    const { ai, user } = await liveDesk();
    await ai.call('send_work', claim('C1'));
    await ai.call('send_work', claim('C2'));
    const [first, second] = await tasks();
    const captured = [];
    user.page.on('request', request => { if (request.url().endsWith('/owner/api/complete')) captured.push(request.postDataJSON()); });
    await user.decide(`${on.origin()}/owner/tasks/${org}/${first.taskId}`);
    await until('the payment', () => bank.requests.length === 1);

    assert.equal((await on.http('POST', '/owner/api/complete', captured[0])).status, 409, 'replay');
    const challenge = await on.http('POST', '/owner/api/challenge', { orgId: org, taskId: second.taskId, response: { approved: true } });
    const moved = await on.http('POST', '/owner/api/complete', { ceremonyId: challenge.json.ceremonyId, credential: captured[0].credential });
    assert.equal(moved.status, 403, 'a signature for one task used on another');
    assert.equal((await tasks()).length, 1);

    const proposal = await ai.call('propose_change', { org_id: org, source: withoutGate(source) });
    await user.page.goto(proposal.data.consentUrl);
    await user.page.getByRole('button', { name: 'Approve', exact: true }).waitFor();
    await ai.call('propose_change', { org_id: org, source: `// Moves the generation on.\n${source}` });
    const done = user.page.getByRole('heading', { name: 'Done', exact: true });
    await user.page.getByRole('button', { name: 'Approve', exact: true }).click();
    await done.or(user.page.getByRole('alert')).first().waitFor();
    assert.equal(await done.isVisible(), false, "a proposal is tied to its generation");
    await user.page.getByText(/changed after this was proposed/).waitFor();
    assert.equal((await ai.call('send_work', claim('C3'))).data.status, 'awaiting_role_task');
    assert.equal(bank.requests.length, 1);
  });

  test('P1-10b going ahead without user verification is refused', async () => {
    const { ai, user } = await liveDesk();
    await ai.call('send_work', claim('C1'));
    const [task] = await tasks();
    await user.cdp.send('WebAuthn.setUserVerified', { authenticatorId: user.authenticatorId, isUserVerified: false });
    await user.page.goto(`${on.origin()}/owner/tasks/${org}/${task.taskId}`);
    const done = user.page.getByRole('heading', { name: 'Done', exact: true });
    await user.page.getByRole('button', { name: 'Approve', exact: true }).click();
    await done.or(user.page.getByRole('alert')).first().waitFor();
    assert.equal(await done.isVisible(), false, "user verification is required");
    await user.page.getByRole('alert').waitFor();
    assert.equal((await tasks()).length, 1);
    assert.equal(bank.requests.length, 0);
  });

  test('P1-11 a draft never reaches the outside, and its state does not follow it live', async () => {
    const ai = await agent(), user = await person();
    const created = await ai.call('create_org', { org_id: org, source, bindings: bindings(bank.url) });
    assert.match(created.text, /tools are simulated/);
    assert.equal((await ai.call('send_work', claim('C1', 20))).data.status, 'completed');
    await sleep(500);
    assert.equal(bank.requests.length, 0, "drafts simulate tools");
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    await user.enroll(proposal.data.consentUrl);
    await user.page.goto(proposal.data.consentUrl);
    await user.page.getByText(/PayoutApi can take actions that can.t be undone/).waitFor();
    await user.page.getByText(`Connects to ${bank.url}`).waitFor();
    await user.decide(proposal.data.consentUrl);
    assert.equal((await ai.call('send_work', claim('C1', 20))).data.status, 'completed');
    assert.equal(bank.requests.length, 1, "draft state stays apart");
  });

  test('P1-11b host secrets stay out of an organization’s bindings', async () => {
    on.env.PRIVATE_KEY_FOR_TEST = 'do-not-leak';
    const ai = await agent();
    const result = await ai.call('create_org', { org_id: org, source, bindings: `[tools.PayoutApi]\nbackend = "http"\nurl = "${bank.url}/\${PRIVATE_KEY_FOR_TEST}"\n` }, { fails: null });
    expectDraftRefusal(result, /\$\{secret:name\}/, "the environment is not readable");
    for (const section of ['[actors]\nbackend = "in_memory"\n', '[server]\nrole_task_mode = "auto"\n'])
      assert.match((await ai.call('create_org', { org_id: org, source, bindings: section }, { fails: true })).text, /managed by this app/);
  });

  test('P1-12 resetting the passkey approves nothing', async () => {
    const { ai, user } = await liveDesk();
    const sent = await ai.call('send_work', claim('C1'));
    assert.equal(sent.data.status, 'awaiting_role_task');
    const [original] = await tasks();
    assert.ok(typeof original?.taskId === 'string' && original.taskId.length);
    const change = await ai.call('propose_change', { org_id: org, source: withoutGate(source) });
    assert.equal(change.data.status, 'consent_required');
    on.reset();
    const shown = await ai.call('show_org', { org_id: org });
    assert.equal(shown.data.mode, 'draft');
    const waiting = await approvals(ai);
    assert.deepEqual([waiting.decisions.length, waiting.changes.length], [0, 0]);
    const next = await person();
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    await user.open(proposal.data.consentUrl);
    await user.page.getByRole('button', { name: 'Set up passkey' }).waitFor();
    await next.enroll(proposal.data.consentUrl);
    await next.decide(proposal.data.consentUrl);
    // Drafts have a separate inbox. Only going live again exposes a decision left in the old one.
    assert.equal((await ai.call('show_org', { org_id: org })).data.mode, 'live');
    const live = await on.http('GET', `/v1/orgs/${org}/role-tasks/pending`);
    assert.equal(live.status, 200);
    assert.ok(Array.isArray(live.json?.pending));
    if (live.json.pending.some(task => task.taskId === original.taskId)) assert.fail("a reset discards what was waiting");
    assert.equal(live.json.pending.length, 0);
    assert.equal(bank.requests.length, 0);
  });

  test('P1-12b a passkey can’t be enrolled or replaced over HTTP', local, async () => {
    const { ai } = await liveDesk();
    assert.equal((await on.http('POST', '/owner/api/setup/start', {})).status, 409);
    assert.equal((await on.http('POST', '/owner/api/setup/options', { code: 'guess' })).status, 403);
    assert.equal((await approvals(ai)).decisions.length, 0);
    const another = machine();
    try {
      await another.start();
      const started = await another.http('POST', '/owner/api/setup/start', {});
      assert.equal(started.status, 200);
      assert.doesNotMatch(started.text, /#|[0-9a-f]{32}/, 'the setup code goes only to the browser');
    } finally { await another.dispose(); }
  });

  for (const legacy of [false, true])
    test(`P1-13 clean protocol on the ${legacy ? 'previous' : 'current'} revision`, async () => {
      const ai = await agent({ legacy });
      const errors = [];
      ai.client.onerror = error => errors.push(error);
      const { tools } = await ai.client.listTools();
      assert.ok(tools.length >= 10);
      for (const tool of tools) assert.ok(tool.description && tool.inputSchema.type === 'object', tool.name);
      await ai.call('get_authoring_guide');
      await ai.call('get_authoring_guide', { topic: 'connect' });
      await ai.call('verify_org', { source });
      await ai.call('create_org', { org_id: org, source });
      await ai.call('list_orgs');
      await ai.call('show_org', { org_id: org });
      const sent = await ai.call('send_work', claim('C1', 20));
      await ai.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id });
      await ai.call('list_approvals');
      await ai.call('propose_change', { org_id: org, source: withoutGate(source) });
      await ai.call('pause_org', { org_id: org });
      await ai.call('send_work', claim('C2', 20), { fails: true });
      await ai.call('pause_org', { org_id: org, paused: false });
      await ai.call('delete_org', { org_id: org });
      await ai.call('show_org', { org_id: org }, { fails: true });
      assert.deepEqual(errors, []);
    });

  test('P1-14 errors say what is wrong, where, and how to fix it', async () => {
    const ai = await agent();
    const syntax = await ai.call('verify_org', { source: source.replace('actor ExpenseGateActor', 'actr ExpenseGateActor') }, { fails: true });
    assert.equal(syntax.data.problems[0].code, 'SYNTAX');
    assert.ok(syntax.data.problems[0].line > 0 && syntax.data.problems[0].fix);

    const exposed = await ai.call('verify_org', { source: `${source}
agent Clerk {
  model "small" turns 2
  tools PayoutApi
  receives ExpenseClaim
  emits ExpensePaid -> External
  escalates FinanceLead

  """
    Pay the claim.
  """
}
` }, { fails: true });
    const problem = exposed.data.problems.find(p => p.code === 'AORG002');
    assert.ok(problem, exposed.text);
    assert.match(problem.fix, /actor/);

    const broken = await ai.call('verify_org', { source: source.replace('amount_usd <= 50 => Auto', 'amount_usd <= 500 => Auto') }, { fails: true });
    const rule = broken.data.problems.find(p => p.code === 'RULE_BROKEN');
    assert.ok(rule?.trace.length > 0 && rule.fix, broken.text);
    assert.match(rule.message, /ExactApproval|Over50RequiresFinanceLead/);
  });

  test('P1-17 an app without map support still gets the whole answer', async () => {
    const ai = await agent({ legacy: true });
    await ai.call('create_org', { org_id: org, source });
    await ai.call('send_work', claim('C1'));
    const { text } = await ai.call('show_org', { org_id: org });
    for (const expected of [/draft/, /ExpenseClaim from Employee/, /FinanceLead to decide ApproveExpense/, /"amount_usd":300/, /PayoutApi \(irreversible\)/, /Recent activity/, remote ? /http:\/\/localhost:\d+\/owner\/approvals/ : /http:\/\/localhost:\d+\/owner\/open/])
      assert.match(text, expected);
  });

  test('other sites and hosts are kept out', local, async () => {
    await on.start();
    const { port } = on.endpoint();
    const { request } = await import('node:http');
    const status = headers => new Promise((done, fail) => request({ host: '127.0.0.1', port, path: '/v1/orgs', headers }, r => { r.resume(); done(r.statusCode); }).on('error', fail).end());
    expectDenial(await status({ Host: `evil.example:${port}`, Authorization: `Bearer ${on.endpoint().token}` }), 421, "host names are checked");
    const ticket = (await on.http('POST', '/owner/api/ticket', { next: '//evil.example/' })).json.url;
    const opened = await fetch(ticket.replace('localhost', '127.0.0.1'), { redirect: 'manual', headers: { Host: `localhost:${port}` } });
    assert.equal(opened.headers.get('location'), '/owner/approvals');
    const cookie = opened.headers.get('set-cookie').split(';')[0];
    const write = origin => on.http('POST', '/v1/orgs/x/pause', {}, { token: null, headers: { Cookie: cookie, ...(origin ? { Origin: origin } : {}) } });
    assert.equal((await write('https://evil.example')).status, 401);
    assert.equal((await write()).status, 401);
    assert.equal((await write(`http://localhost:${port}`)).status, 404);
  });
});
}
