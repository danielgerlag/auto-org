import assert from 'node:assert/strict';
import test from 'node:test';
import { eventBatch, mapEventKey } from '../../src/mission-control/stream.js';
import { inboxEventKey } from '../../src/mission-control/inbox.js';

test('a burst of telemetry and decisions only invalidates affected inbox panels once', t => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const api = { has: () => true, info: { mode: 'control' } };
  const batches = [];
  const receive = eventBatch(new AbortController().signal, frames => batches.push(frames), assert.fail,
    { delay: 350, key: frame => inboxEventKey(frame, 'north', api) });
  for (let i = 0; i < 10000; i++) {
    receive({ eventType: 'flight', payload: { data: { eventKind: 'ACTOR_TURN' } } });
    receive({ eventType: 'role_task_pending', orgId: i % 2 ? 'north' : 'west' });
    receive({ eventType: 'ingress_queue', orgId: 'north' });
  }
  t.mock.timers.tick(350);
  assert.deepEqual(batches, [[{ eventType: 'role_task_pending', orgId: 'west' },
    { eventType: 'ingress_queue', orgId: 'north' }, { eventType: 'role_task_pending', orgId: 'north' }]]);
});

test('map coalesces repeated route pulses and status while preserving distinct flight events', t => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const batches = [];
  const receive = eventBatch(new AbortController().signal, frames => batches.push(frames), assert.fail, { key: mapEventKey });
  for (let i = 0; i < 5000; i++) {
    receive({ eventType: 'packet', payload: { data: { from: 'A', to: 'B', label: 'M' } } });
    receive({ eventType: 'node_status', payload: { data: { nodeId: 'A', status: String(i) } } });
  }
  receive({ eventType: 'flight' });
  receive({ eventType: 'flight' });
  t.mock.timers.tick(60);
  assert.deepEqual(batches[0].map(frame => frame.eventType), ['packet', 'node_status', 'flight', 'flight']);
  assert.equal(batches[0][1].payload.data.status, '4999');
});

test('a busy view serializes updates, resyncs on overflow and keeps changes during recovery', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const controller = new AbortController();
  const batches = [];
  let finish;
  const receive = eventBatch(controller.signal, events => {
    batches.push(events);
    return new Promise(resolve => { finish = resolve; });
  }, assert.fail);
  const tick = () => t.mock.timers.tick(100);
  const event = { eventType: 'actor_state' };
  receive(event);
  receive(event);
  tick();
  for (let i = 0; i < 300; i++) receive(event);
  tick();
  assert.deepEqual(batches, [[event, event]]);
  finish();
  await Promise.resolve();
  tick();
  assert.deepEqual(batches[1], [{ eventType: 'resync' }]);
  receive(event);
  finish();
  await Promise.resolve();
  tick();
  assert.deepEqual(batches[2], [event]);
  receive(event);
  controller.abort();
  finish();
  await Promise.resolve();
  tick();
  assert.equal(batches.length, 3);
});
