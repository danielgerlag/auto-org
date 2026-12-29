import assert from 'node:assert/strict';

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
