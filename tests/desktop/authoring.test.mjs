// What an AI app needs to get an organization right without a person explaining the errors. Each case tripped a real trial run.
import assert from 'node:assert/strict';
import { afterEach, beforeEach, test } from 'node:test';
import { connect, fixture, machine } from './harness.mjs';

const source = fixture('expense-desk.aorg'), org = 'expenses';
const claim = (id, amount) => ({ org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
let on, ai;
beforeEach(async () => { on = machine(); ai = await connect(on); });
afterEach(async () => { await ai.close(); await on.dispose(); });
const refused = async (text, code) => {
  const { data, text: said } = await ai.call('verify_org', { source: text }, { fails: true });
  const problem = data.problems.find(p => p.code === code);
  assert.ok(problem, said);
  return problem;
};

test('adding to a number with += is refused instead of replacing it', async () => {
  const problem = await refused(source.replace('pending_usd = amount_usd\n', 'pending_usd += amount_usd\n'), 'AORG038');
  assert.ok(problem.line > 0);
  assert.match(problem.fix, /total = total \+ n/);
});

test('a role that can never send is reported when checking, not when sending', async () => {
  const problem = await refused(source.replaceAll('from Employee', 'from FinanceLead').replace('input Employee:', 'input FinanceLead:'), 'INPUT_NOT_SENDABLE');
  assert.match(problem.message, /is a role/);
});

test('an unfinished check says so and how to shrink it', async () => {
  const problem = await refused(`org Big version "1"
msg Add(id: Id, n: Int)
actor Total[id: Id] {
  state { sum = 0  count = 0 }
  on Add {n} from Clerk {
    require n > 0 && count < 1000
    sum = sum + n
    count = count + 1
  }
}
verify V {
  bounds { Id: {"A"} n: {1, 7, 13, 29, 61, 127} max_mailboxes: 6 max_agent_steps: 0 max_world_inputs_per_key: 9 }
  input Clerk: Add -> Total
  for Total { invariant Counted: sum >= count }
}
`, 'TOO_BIG');
  assert.doesNotMatch(problem.fix, /[Rr]aise/);
});

test('rules that were never exercised are named first', async () => {
  const { text, data } = await ai.call('verify_org', { source: source.replace(
    'invariant ExactApproval: amount_usd > 50 implies approved_by(FinanceLead)',
    'invariant ExactApproval: amount_usd > 50 implies approved_by(FinanceLead)\n    invariant Unreached: amount_usd < 0 implies approved_by(FinanceLead)') });
  assert.deepEqual(data.untestedRules, ['Unreached']);
  assert.match(text.split('\n')[0], /never put to the test.*Unreached/);
  assert.doesNotMatch(text, /__aorg_/);
});

test('wrong arguments are named', async () => {
  const { text } = await ai.call('create_org', { id: org, source }, { fails: true });
  assert.match(text, /missing org_id\. unknown id\. It takes org_id, source, bindings \(optional\)/);
  assert.match((await ai.call('get_authoring_guide', { topic: 'nonsense' }, { fails: true })).text, /no topic 'nonsense'/);
  assert.match((await ai.call('get_authoring_guide', { topic: 'cognition-and-actors' })).text, /stash_until/);
});

test('a whole draft can be tried: fields, decisions, and what happened to each message', async () => {
  assert.match((await ai.call('create_org', { org_id: org, source })).text, /ExpenseClaim from Employee \(claim_id: string, amount_usd: integer\)/);
  const sent = await ai.call('send_work', claim('C1', 300));
  assert.match((await ai.call('send_work', claim('C1', 300))).text, /^Ignored: a `require`/);
  assert.match((await ai.call('simulate_decision', { org_id: org, response: { approved: true }, role: 'Nobody' }, { fails: true })).text, /ApproveExpense for FinanceLead/);
  await ai.call('simulate_decision', { org_id: org, response: { approved: true } });
  const done = await ai.call('get_status', { org_id: org, receipt_id: sent.data.receipt_id, wait_sec: 5 });
  assert.match(done.text, /^Finished\. Results: ExpensePaid/);
  await ai.call('simulate_decision', { org_id: org, response: { approved: true } }, { fails: true });
});

test('a change that restarts a draft says what was lost', async () => {
  await ai.call('create_org', { org_id: org, source });
  await ai.call('send_work', claim('C1', 300));
  const kept = await ai.call('propose_change', { org_id: org, source: source.replace('amount_usd <= 50 => Auto', 'amount_usd <= 40 => Auto') });
  assert.doesNotMatch(kept.text, /started over/);
  assert.equal(kept.data.waiting, 1);
  const restarted = await ai.call('propose_change', { org_id: org, source: source.replace('msg ExpensePaid(claim_id: Id, amount_usd: Int)', 'msg ExpensePaid(claim_id: Id, amount_usd: Int)\nmsg Unused(claim_id: Id)') });
  assert.match(restarted.text, /started over: earlier test work, 1 waiting decision and old receipts are gone/);
  assert.equal(restarted.data.waiting, 0);
});
