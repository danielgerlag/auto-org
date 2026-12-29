// WebAssembly is compiled to the computer's own code while the server runs, and stopped by its processor. An emulator, or a missing native library, shows here first.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, test } from 'node:test';
import { call, server, sleep, until } from './harness.mjs';

const spec = `org Pricing version "1.0.0"

msg PlaceOrder(order_id: Id, amount_usd: Int)
msg Settled(order_id: Id, net_usd: Int)

extern discount(amount_usd: Int) -> Int
  ensures result >= 0 && result <= amount_usd

actor Checkout[order_id: Id] {
  state { settled = false }

  on o: PlaceOrder from Shop {
    require !settled
    require o.amount_usd >= 0
    let off = extern discount(o.amount_usd)
    settled = true
    emit Settled(o.order_id, o.amount_usd - off) -> External
  }
}

verify Priced {
  bounds { Id: {"O1"} amount_usd: {100} discount: {0, 10} max_mailboxes: 2 max_agent_steps: 0 }
  input Shop: PlaceOrder -> Checkout

  for Checkout {
    invariant SettledIsKept: settled || !settled
  }
}
`;
/** (module (memory 1) (func (export "f") (param i32) (result i32) <body>)) */
const moduleOf = (...body) => Buffer.from([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, 1, 6, 1, 0x60, 1, 0x7f, 1, 0x7f, 3, 2, 1, 0, 5, 3, 1, 0, 1, 7, 5, 1, 1, 0x66, 0, 0, 0x0a, body.length + 4, 1, body.length + 2, 0, ...body, 0x0b]);
const modules = {
  tenth: moduleOf(0x20, 0, 0x41, 10, 0x6d), // argument / 10
  byZero: moduleOf(0x20, 0, 0x41, 0, 0x6d), // argument / 0
  outside: moduleOf(0x41, 0x7f, 0x28, 2, 0), // reads the last address there is
  deeper: moduleOf(0x20, 0, 0x10, 0), // calls itself
  givesUp: moduleOf(0), // unreachable
  forever: moduleOf(0x03, 0x40, 0x0c, 0, 0x0b, 0x41, 0), // loop
};

let folder, child, output;
beforeEach(() => { folder = mkdtempSync(join(tmpdir(), 'aorg-wasm-')); output = ''; });
afterEach(async () => {
  const gone = new Promise(done => child.exitCode === null ? child.once('exit', done) : done());
  child.kill('SIGKILL');
  await gone;
  rmSync(folder, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
});

async function serve(name) {
  const port = await new Promise(done => { const probe = createServer().listen(0, '127.0.0.1', () => { const { port } = probe.address(); probe.close(() => done(port)); }); });
  writeFileSync(join(folder, 'pricing.aorg'), spec);
  writeFileSync(join(folder, 'module.wasm'), modules[name]);
  writeFileSync(join(folder, 'aorg.toml'), '[externs.discount]\nbackend = "wasm"\nmodule = "module.wasm"\nexport = "f"\nfuel = 10000000\n');
  // The inbox would try a failed one again for most of a minute.
  child = spawn(server, ['--spec', join(folder, 'pricing.aorg'), '--bindings', join(folder, 'aorg.toml'), '--host', '127.0.0.1', '--port', String(port), '--ingress-inbox', 'off'], { stdio: ['ignore', 'pipe', 'pipe'] });
  for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => { output += chunk; });
  await until('the server', async () => {
    assert.equal(child.exitCode, null, output);
    return (await call(`http://127.0.0.1:${port}/healthz`).catch(() => null))?.ok;
  }, 60_000);
  return async id => {
    const died = new Promise((_, fail) => child.once('exit', code => fail(new Error(`the server ended with ${code}\n${output}`))));
    died.catch(() => {});
    const reply = await Promise.race([died, call(`http://127.0.0.1:${port}/v1/ingress/Checkout/PlaceOrder`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ correlationId: id, sender: 'Shop', envelopeId: `e-${id}`, payload: { order_id: id, amount_usd: 200 } }),
    }).catch(async error => { await sleep(1_000); throw error; })]);
    return { status: reply.status, text: await reply.text() };
  };
}

test('an organization calculates with a WebAssembly module', async () => {
  const order = await serve('tenth');
  for (const id of ['A', 'B']) {
    const { status, text } = await order(id);
    assert.equal(status, 200, text);
    assert.match(text, /"net_usd":180/);
  }
});

for (const [name, what, reason] of [
  ['byZero', 'divides by zero', /integer divide by zero/], ['outside', 'reads past its memory', /out of bounds memory access/], ['deeper', 'calls itself without end', /call stack exhausted/],
  ['givesUp', 'gives up', /`unreachable` instruction/], ['forever', 'never ends', /all fuel consumed/],
])
  test(`a WebAssembly module that ${what} is stopped, and the server goes on`, async () => {
    const order = await serve(name);
    for (const id of ['A', 'B']) {
      const { status, text } = await Promise.race([order(id), sleep(20_000).then(() => ({ status: 'no answer', text: output }))]);
      assert.ok(status >= 400, `${status} ${text}`);
      assert.doesNotMatch(text, /Settled/);
    }
    await until('the reason', () => reason.test(output), 5_000).catch(() => assert.match(output, reason));
    assert.equal(child.exitCode, null, output);
  });
