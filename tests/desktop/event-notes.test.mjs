import assert from 'node:assert/strict';
import { test } from 'node:test';
import { assertNotes, recordNotes } from './event-notes.mjs';

test('E1-04 the destination distinguishes retries from new keys, conflicting payloads and duplicate writes', () => {
  const log = {}, notes = recordNotes(log);
  const note = { tool: 'Log', op: 'note', idempotencyKey: 'one', args: { item_id: 'a', title: 'About a' } };
  log.onRequest(note);
  log.onRequest(structuredClone(note));
  assert.equal(notes.attempts.length, 2);
  assert.equal(notes.applied.length, 1);
  assertNotes(['a'], notes);

  const withRetry = retry => assertNotes(['a'], { attempts: [note, retry], applied: [note] });
  assert.throws(() => withRetry({ ...note, idempotencyKey: 'two' }), /a retry must reuse its key/);
  assert.throws(() => withRetry({ ...note, args: { ...note.args, title: 'different' } }), /same payload/);
  assert.throws(() => assertNotes(['a'], { ...notes, applied: [note, note] }), /apply each key exactly once/);
  assert.throws(() => assertNotes(['a', 'b'], notes), /all and only the listed items/);
});
