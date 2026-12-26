// The same service as `eventService` in fakes.mjs, as a program on this computer. What it returns comes from a file.
import { appendFileSync, readFileSync } from 'node:fs';
import { createInterface } from 'node:readline';

const [file] = process.argv.slice(2);
createInterface({ input: process.stdin }).on('line', line => {
  const { id, method, params } = JSON.parse(line);
  if (id === undefined) return;
  const { tool, result, version, crash, careless } = JSON.parse(readFileSync(file, 'utf8'));
  if (method === 'tools/call') appendFileSync(`${file}.calls`, `${params.name}\n`);
  if (method === 'tools/call' && crash) {
    process.stderr.write(`${crash}\n`, () => process.exit(1));
    return;
  }
  const answer = {
    initialize: { protocolVersion: version, capabilities: { tools: {} }, serverInfo: { name: 'program', version: '1' } },
    'tools/list': { tools: [tool] },
    'tools/call': result,
  }[method] ?? (careless ? { tools: [] } : undefined);
  process.stdout.write(`${JSON.stringify(answer ? { jsonrpc: '2.0', id, result: answer } : { jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } })}\n`);
});
