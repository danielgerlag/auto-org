import assert from 'node:assert/strict';

// The destination applies a write before the HTTP response. Its ledger survives a desktop host crash.
export function recordNotes(log) {
  const seen = new Set(), attempts = [], applied = [];
  log.onRequest = request => {
    attempts.push(request);
    if (seen.has(request.idempotencyKey)) return;
    seen.add(request.idempotencyKey);
    applied.push(request);
  };
  return { attempts, applied };
}

export function assertNotes(ids, { attempts, applied }) {
  const byItem = new Map(), byKey = new Map();
  for (const request of attempts) {
    const { idempotencyKey: key, args } = request;
    assert.equal(request.tool, 'Log');
    assert.equal(request.op, 'note');
    assert.match(key, /\S/, 'each note needs an idempotency key');
    if (byItem.has(args.item_id))
      assert.equal(key, byItem.get(args.item_id), 'a retry must reuse its key');
    if (byKey.has(key))
      assert.deepEqual(request, byKey.get(key), 'a key must always carry the same payload');
    assert.deepEqual(args, { item_id: args.item_id, title: `About ${args.item_id}` });
    byItem.set(args.item_id, key);
    byKey.set(key, request);
  }
  assert.deepEqual([...byItem.keys()].sort(), [...ids].sort(), 'all and only the listed items arrived');
  assert.deepEqual(applied, [...byKey.values()], 'the destination must apply each key exactly once');
}
