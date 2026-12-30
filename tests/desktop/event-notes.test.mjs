import assert from 'node:assert/strict';
import { mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { assertNotes, listenerSaved, recordNotes } from './event-notes.mjs';

test('listener persistence waits for the atomic replacement and rejects extra files', t => {
  const folder = mkdtempSync(join(tmpdir(), 'aorg-listener-'));
  t.after(() => rmSync(folder, { recursive: true, force: true }));
  const name = 'watcher.new_item.json', file = join(folder, name), partial = `${file}.${'a'.repeat(32)}.tmp`;
  const saved = () => listenerSaved(folder, name, 1);

  writeFileSync(file, '{"delivered":0}');
  assert.equal(saved(), false, 'the previous check is still on disk');
  writeFileSync(partial, '{"delivered":1}');
  assert.equal(saved(), false, 'the new check is only in the temporary file');
  renameSync(partial, file);
  assert.equal(saved(), true);

  writeFileSync(partial, 'unfinished');
  assert.equal(saved(), false, 'a leftover temporary file still counts');
  renameSync(partial, join(folder, 'other.json'));
  assert.equal(saved(), false, 'a second document still counts');
  rmSync(file);
  writeFileSync(join(folder, 'other.json'), '{"delivered":1}');
  assert.equal(saved(), false, 'the right count in another document is insufficient');
});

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
