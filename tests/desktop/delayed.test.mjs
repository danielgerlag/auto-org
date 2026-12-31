// Work that keeps failing: the owner retries it, stops it or sends it again, and an AI app can only say where.
import assert from 'node:assert/strict';
import { after, afterEach, beforeEach, test } from 'node:test';
import { expectDenial } from './safeguard-assertions.mjs';
import { closeBrowser, connect, fixture, machine, owner, sink, sleep, until } from './harness.mjs';

const org = 'expenses', source = fixture('expense-desk.aorg');
let on, ai, user, bank;
beforeEach(async () => {
  on = machine();
  bank = await sink();
  ai = await connect(on);
  user = await owner(on);
});
afterEach(async () => {
  await user.close();
  await ai.close().catch(() => {});
  bank.close();
  await on.dispose();
});
after(closeBrowser);

const link = async next => (await on.http('POST', '/owner/api/ticket', { next })).json.url;
const press = name => user.page.getByRole('button', { name, exact: true }).click();
const says = text => user.page.getByText(text).first().waitFor();
const items = async () => (await on.http('GET', '/owner/api/delayed')).json.items;
const openPage = async () => user.page.goto(await link('/owner/delayed'));

/** A live desk whose payment of $20 the bank refuses. */
async function refused(refusal, bindings = '', claim = 'C1') {
  bank.refusal = refusal;
  await ai.call('create_org', { org_id: org, source, bindings: `[tools.PayoutApi]\nbackend = "http"\nurl = "${bank.url}"\n${bindings}` });
  const { data } = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(data.consentUrl);
  await user.decide(data.consentUrl);
  await ai.call('send_work', { org_id: org, message: 'ExpenseClaim', payload: { claim_id: claim, amount_usd: 20 }, wait_sec: 1 });
  return until('the failed work', async () => (await items())[0]);
}

test('D1-01 delayed work is retried, stopped and sent again by the owner only', async () => {
  const item = await refused({ status: 503, text: 'closed for now' });
  await until('the notification', () => on.notified().find(n => n.title === 'Work is delayed'), 60_000);
  const shown = await ai.call('show_org', { org_id: org });
  assert.match(shown.text, /Only the user can decide what happens with it, here: http:\S+delayed/);
  assert.ok(shown.data.delayedUrl);

  const routes = ['retrying/{}/stop', 'retrying/{}/retry', 'dead/{}/requeue', 'dead/{}/requeue?confirm=true'];
  for (const route of routes) {
    const reply = await on.http('POST', `/v1/orgs/${org}/outbox/${route.replace('{}', item.batchId)}`, {});
    expectDenial(reply.status, 403, 'delayed work needs the owner');
    assert.equal(reply.json.code, 'owner_required');
    assert.match(reply.json.consentUrl, /delayed$/);
  }
  for (const [method, route] of [['POST', `/${item.batchId}/confirm-call`], ['DELETE', `/${item.batchId}`]])
    assert.equal((await on.http(method, `/v1/orgs/${org}/outbox/dead${route}`)).status, 403, `${method} ${route}`);
  assert.equal((await on.http('GET', '/owner/api/items')).json.proposals.length, 0, 'it is not even a proposal');
  assert.equal((await items())[0].stopped, false);
  const later = (await on.http('GET', '/owner/api/delayed?from=1')).json;
  assert.deepEqual([later.items.length, later.total], [0, 1]);

  await user.page.goto(on.notified().find(n => n.title === 'Work is delayed').url);
  for (const text of ['PayoutApi.transfer', '20', /closed for now/, 'Gives up']) await says(text);
  await press('Stop');
  await says('Stopped. It isn’t tried again');
  // Whoever stopped it knows, also when the host restarts before it looks, which is every 10 seconds.
  await on.restart();
  await sleep(12_000);
  assert.deepEqual(on.notified().filter(n => n.title === 'Work stopped'), []);

  await openPage();
  await press('Send it again');
  await says('It is sent again within a few seconds.');
  await until('another failure', async () => (await items())[0]?.lastError);
  bank.refusal = undefined;
  await openPage();
  await press('Retry now');
  await until('the payment', async () => (await items()).length === 0);
  await press('Look again');
  await says('No work is delayed');
  assert.equal(new Set(bank.requests.map(r => r.headers['idempotency-key'])).size, 1, 'the service can recognize every repeat');
  assert.deepEqual(user.problems, []);
});

test('D1-02 after the retry window, sending again takes the owner’s word that they checked', async () => {
  await refused({ status: 503, text: 'closed for now' }, '[delivery]\nfailure_window_hours = 0.001\n');
  const item = await until('the end of the window', async () => (await items()).find(i => i.stopped && i.needsConfirmation));
  bank.refusal = undefined;
  const tried = bank.requests.length;
  const choice = { orgId: org, batchId: item.batchId, version: item.version, do: 'resend' };
  for (const confirmed of [undefined, false, 'true']) {
    const reply = await on.http('POST', '/owner/api/challenge', { delivery: { ...choice, confirmed } });
    expectDenial(reply.status, 409, 'a late repeat needs a check');
    assert.equal(reply.json.code, 'confirmation_required');
  }
  // What the owner looked at is what they decide about.
  assert.equal((await on.http('POST', '/owner/api/challenge', { delivery: { ...choice, confirmed: true, version: '0.0.stopped' } })).json.code, 'changed');

  await openPage();
  await says('This may already have happened.');
  await says(/A payment would be paid twice/);
  await press('Send it again');
  await says('Check first whether it already happened, then tick the box.');
  await sleep(3000);
  assert.equal(bank.requests.length, tried);
  await user.page.getByLabel('I checked, and it did not happen.').check();
  await press('Send it again');
  await until('the payment', () => bank.requests.length === tried + 1);
  await until('an empty page', async () => (await items()).length === 0);
  assert.deepEqual(user.problems, []);
});

test('D1-03 an error on the page can’t show a secret', async () => {
  const next = 'the-key-after-this-one-88';
  await on.start();
  assert.equal((await on.http('PUT', '/desktop/secrets/bank_key', { value: 'the-key-of-today-77' })).status, 200);
  // Not a secret yet when it arrives, so it is stored as it is.
  await refused({ status: 400, text: `use ${next}` }, 'header.X-Key = "${secret:bank_key}"\n', `claim-${next}`);
  await until('the end of the retries', async () => (await items())[0]?.stopped);
  await user.page.goto(await link('/owner/connections'));
  await user.page.locator('summary', { hasText: /^bank_key/ }).click();
  await user.page.getByLabel('New value').fill(next);
  await press('Replace');
  await says('bank_key was replaced.');

  await openPage();
  await says(/returned 400/);
  const reply = await user.page.evaluate(async () => { const r = await fetch('/owner/api/delayed'); return { status: r.status, text: await r.text() }; });
  assert.equal(reply.status, 200);
  assert.match(reply.text, /returned 400/);
  assert.ok(!reply.text.includes(next), 'errors of delayed work are redacted');
  assert.ok(!(await user.page.content()).includes(next));
});

const flights = async kind => (await on.http('GET', `/v1/orgs/${org}/flights`)).json.filter(f => f.eventKind === kind).map(f => f.detail);
const results = async () => (await ai.call('show_org', { org_id: org })).data.sent.map(s => s.message);

test('D1-04 a payment that went through after all counts as done, and what comes after it goes on', async () => {
  const item = await refused({ status: 503, text: 'closed for now' });
  // Not while it is still retried.
  const choice = { orgId: org, batchId: item.batchId, version: item.version };
  for (const what of ['went-through', 'drop']) assert.equal((await on.http('POST', '/owner/api/challenge', { delivery: { ...choice, do: what } })).status, 400, what);
  await openPage();
  assert.equal(await user.page.getByRole('button', { name: 'It already went through' }).count(), 0);
  await press('Stop');
  await says('Comes after it:');
  await says('Sends the result ExpensePaid · Claim id: C1 · Amount usd: 20');
  bank.refusal = undefined;
  const calls = bank.requests.length;
  await press('It already went through');
  await says('It counts as done. What comes after it goes on within a few seconds.');
  await until('the result', async () => (await results()).includes('ExpensePaid'));
  await until('an empty page', async () => (await items()).length === 0);
  assert.equal(bank.requests.length, calls, 'it is not paid again');
  assert.match((await flights('OUTBOX_CALL_CONFIRMED'))[0], /by=owner call=PayoutApi\.transfer/);
  assert.deepEqual(user.problems, []);
});

test('D1-05 dropped work is gone with what comes after it, and the page says so first', async () => {
  await refused({ status: 400, text: 'no such account' });
  await openPage();
  await user.page.getByText('Give it up instead').click();
  await says('None of this will happen, and it can’t be brought back:');
  await says('PayoutApi.transfer, unless it already went through');
  bank.refusal = undefined;
  const calls = bank.requests.length;
  await press('Drop it');
  await says('It was dropped, with everything after it.');
  await sleep(4000);
  assert.deepEqual([bank.requests.length, await items(), await results()], [calls, [], []]);
  assert.match((await flights('OUTBOX_BATCH_DISCARDED'))[0], /by=owner dropped=PayoutApi\.transfer, emit ExpensePaid -> External/);
  assert.deepEqual(user.problems, []);
});
