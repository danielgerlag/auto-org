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
