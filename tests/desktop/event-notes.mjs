import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

// DesktopFiles.WritePrivate flushes a temporary sibling before replacing the JSON.
// Wait for the committed receipt and an exact directory match. A leaked file must
// prevent success even if the expected document is already up to date.
export function listenerSaved(folder, filename, delivered) {
  const names = readdirSync(folder);
  if (names.length !== 1 || names[0] !== filename) return false;
  try {
    return JSON.parse(readFileSync(join(folder, filename), 'utf8')).delivered === delivered;
  } catch (error) {
    // Another check can replace the document between listing and opening it on Windows.
    if (['ENOENT', 'EBUSY', 'EPERM', 'EACCES'].includes(error.code)) return false;
    throw error;
  }
}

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
