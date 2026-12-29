// A program that tells about an event and then won't stop: it ignores the end of its input, and being asked to end.
import { appendFileSync } from 'node:fs';
import { createInterface } from 'node:readline';

const [file] = process.argv.slice(2);
process.on('SIGTERM', () => {});
setInterval(() => {}, 1_000);
const write = message => process.stdout.write(`${JSON.stringify({ jsonrpc: '2.0', ...message })}\n`);
createInterface({ input: process.stdin }).on('line', line => {
  const { id, method, params } = JSON.parse(line);
  if (id === undefined) return;
  if (method === 'events/stream') {
    appendFileSync(file, `${process.pid}\n`);
    return write({ method: 'notifications/events/active', params: { cursor: null, truncated: false, heartbeatMs: 60_000, _meta: { 'io.modelcontextprotocol/subscriptionId': id } } });
  }
  const result = {
    'server/discover': { supportedVersions: ['2026-07-28'], capabilities: { tools: {}, extensions: { 'io.modelcontextprotocol/events': {} } }, serverInfo: { name: 'stubborn', version: '1' } },
    initialize: { protocolVersion: params?.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'stubborn', version: '1' } },
    'tools/list': { tools: [] },
    'events/list': { events: [{ name: 'happened', description: '', delivery: ['push'], inputSchema: { type: 'object' }, payloadSchema: {} }] },
  }[method];
  write(result ? { id, result: { resultType: 'complete', ...result } } : { id, error: { code: -32601, message: 'Method not found' } });
});
