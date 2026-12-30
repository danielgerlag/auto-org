import assert from 'node:assert/strict';
import { once } from 'node:events';

// Only a successful operation proves a missing refusal. An unexpected error
// still fails the test, without the marker used to classify the mutation.
export function expectDenial(status, expected, marker) {
  if (Number.isInteger(status) && status >= 200 && status < 300) assert.fail(marker);
  assert.equal(status, expected);
}

export function expectDraftRefusal(result, refusal, marker, downstreamError) {
  if (!result.isError) {
    assert.equal(result.data?.mode, 'draft');
    assert.fail(marker);
  }
  if (downstreamError && result.text === downstreamError) assert.fail(marker);
  assert.match(result.text, refusal);
}

// A synchronous success instead of the consent proposal is the regression.
// A failed request is inconclusive even if an earlier control was healthy.
export function expectProposal(status, marker) {
  if (status === 200) assert.fail(marker);
  assert.equal(status, 202);
}

export function expectOneApproval(statuses, total, marker) {
  assert.equal(statuses.length, 2);
  // The second signature can fail verification (403) or arrive after the
  // first replica consumed the proposal (409). Exactly one must succeed.
  for (const status of statuses) assert.ok([200, 403, 409].includes(status), `unexpected approval status ${status}`);
  const successes = statuses.filter(s => s === 200).length;
  assert.ok(successes > 0, 'neither approval succeeded');
  if (successes > 1 || total > 2) assert.fail(marker);
  assert.equal(total, 2);
}

export function expectEventError(reply, code, internal, marker) {
  // The follower validates all successful responses against the protocol schema.
  if (internal && !reply.error && typeof reply.resultType === 'string') assert.fail(marker);
  assert.equal(reply.error?.code, code);
}

// A child that crashed or was killed cannot witness a stalled or damaged stream.
export function expectRunning(child) {
  assert.equal(child.signalCode, null, 'the MCP process was signalled');
  assert.equal(child.exitCode, null, 'the MCP process already exited');
  assert.equal(child.killed, false, 'the MCP process was stopped');
  process.kill(child.pid, 0);
}

export async function expectStdioExit(child, timeoutMs, marker) {
  expectRunning(child);
  const signal = AbortSignal.timeout(timeoutMs);
  const exited = once(child, 'exit', { signal });
  child.stdin.end();
  // Only a process still running after EOF and the full grace period is a regression.
  const [code, reason] = await exited.catch(error => {
    if (error.name !== 'AbortError' || !signal.aborted) throw error;
    expectRunning(child);
    assert.fail(marker);
  });
  assert.equal(reason, null, 'the MCP process was signalled during shutdown');
  assert.equal(code, 0, 'the MCP process failed during shutdown');
}

export function expectIntactOutput(app, events, marker) {
  expectRunning(app.child);
  if (app.problems.length) assert.fail(marker);
  assert.ok(Array.isArray(events), 'no reply to events/list after cancelling the stream');
}

// Validate the HTTP status before comparing normalized answers or inspecting the body.
export function checkResponse(reply, expected) {
  assert.ok(Number.isInteger(reply.status) && reply.status >= 200 && reply.status < 500, 'unexpected HTTP status ' + reply.status);
  if (expected !== undefined) assert.equal(reply.status, expected);
  return reply;
}

export function expectCountedSpend(reply, calls, cost, marker) {
  // Too few calls cannot establish a spending regression, regardless of the meter.
  assert.ok(Number.isSafeInteger(calls) && calls >= 2, 'expected at least two model requests');
  assert.ok(Number.isFinite(cost) && cost > 0, 'expected billable model usage');
  const spending = checkResponse(reply, 200).json?.spending;
  assert.ok(Array.isArray(spending));
  const meter = spending.find(item => item.orgId === 'desk')?.status;
  assert.equal(meter?.dailyUsd, 1.9, 'expected the configured spending limit');
  assert.ok(Number.isFinite(meter.todayUsd) && meter.todayUsd >= 0, 'invalid spend reading');
  if (meter.todayUsd === 0 || cost > meter.dailyUsd) assert.fail(marker);
}

export function expectPendingWrite(reply, marker) {
  if (reply !== undefined) {
    checkResponse(reply, 200);
    assert.fail(marker);
  }
}

export function expectNoReplayedDecision(pending, items, decision, marker) {
  const waiting = checkResponse(pending, 200).json?.pending;
  const tasks = checkResponse(items, 200).json?.tasks;
  assert.ok(Array.isArray(waiting) && waiting.every(p => typeof p?.taskId === 'string'));
  assert.ok(Array.isArray(tasks));
  if (waiting.some(p => p.taskId !== decision) || tasks.length) assert.fail(marker);
}

export function expectOneOffer(replies, changes, marker) {
  // Two identical requests should succeed and the other transfers should conflict.
  const urls = [];
  for (const reply of replies) {
    if (reply.isError) {
      assert.match(reply.text, /different organization was already sent under this transfer/);
    } else {
      assert.equal(reply.data?.phase, 'offered');
      assert.ok(typeof reply.data.approvalUrl === 'string' && reply.data.approvalUrl.length);
      urls.push(reply.data.approvalUrl);
    }
  }
  // Missing responses or proposals are not evidence that competing offers were accepted.
  assert.ok(urls.length >= 2, 'expected two successful copies of the winning offer');
  assert.ok(changes.length >= 1, 'expected a pending approval');
  if (urls.length > 2 || new Set(urls).size > 1 || changes.length > 1) assert.fail(marker);
}

export async function expectStreamLimit(open, follow, marker) {
  // An ended stream frees a slot. Validate the setup on both sides of the request.
  const full = () => {
    assert.equal(open.length, 32);
    for (const stream of open) {
      assert.equal(stream.ended, null, 'an initial stream ended');
      assert.equal(stream.of('active').length, 1, 'an initial stream did not become active');
    }
  };
  full();
  const extra = await follow();
  full();
  if (extra.ended === null && extra.of('active').length === 1) assert.fail(marker);
  assert.equal(extra.of('active').length, 0);
  assert.equal(extra.ended?.error?.code, -32025);
}
