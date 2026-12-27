// An AI app that supports MCP Events, as plain messages: nothing here corrects or hides what the server sends.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import Ajv from 'ajv/dist/2020.js';
import { root, server, until } from './harness.mjs';

const version = '2026-07-28';
const meta = { 'io.modelcontextprotocol/protocolVersion': version, 'io.modelcontextprotocol/clientInfo': { name: 'follower', version: '1' }, 'io.modelcontextprotocol/clientCapabilities': { extensions: { 'io.modelcontextprotocol/events': {} } } };
// The schema is from github.com/modelcontextprotocol/ext-events (Apache-2.0).
const ajv = new Ajv({ strict: false, validateFormats: false });
ajv.addSchema(JSON.parse(readFileSync(join(root, 'tests/desktop/fixtures/mcp-events.schema.json'), 'utf8')), 'events');
const answers = { 'events/list': 'ListEventsResult', 'events/poll': 'PollEventsResult', 'events/stream': 'StreamEventsResult' };
const notices = { active: 'EventsActiveNotification', event: 'EventNotification', heartbeat: 'EventsHeartbeatNotification', error: 'EventsErrorNotification', terminated: 'EventsTerminatedNotification' };
const errors = { [-32023]: 'NotFoundError', [-32025]: 'ResourceExhaustedError' };
const fits = (kind, value) => assert.ok(ajv.validate(`events#/$defs/${kind}`, value), `${JSON.stringify(value)}: ${ajv.errorsText()}`);

/** `send(message, onMessage)` delivers one request, calls back for everything that belongs to it, and returns a way to cancel it. */
function follower(send, close) {
  let last = 0;
  const open = (method, params, onNotice) => {
    const id = ++last;
    let cancel;
    const answer = new Promise((done, fail) => {
      cancel = send({ jsonrpc: '2.0', id, method, params: { ...params, _meta: meta } }, message => {
        try {
          if (message.method) {
            assert.equal(message.params._meta['io.modelcontextprotocol/subscriptionId'], id, 'whose it is');
            fits(notices[message.method.replace('notifications/events/', '')], message);
            return onNotice?.(message.method.replace('notifications/events/', ''), message.params);
          }
          if (message.error) {
            fits(errors[message.error.code] ?? 'Error', message.error);
            return done({ error: message.error });
          }
          if (answers[method]) fits(answers[method], message.result);
          done(message.result);
        } catch (error) { fail(error); }
      }, fail);
    });
    answer.catch(() => {});
    return { answer, cancel: () => cancel() };
  };
  const self = {
    ask: (method, params = {}) => open(method, params).answer,
    list: async () => (await self.ask('events/list')).events,
    poll: (name, cursor, more = {}) => self.ask('events/poll', { name, cursor, ...more }),
    /** Follows an event by push. */
    async follow(name, cursor = null, more = {}) {
      const seen = { events: [], notices: [], ended: null, cursor };
      const { answer, cancel } = open('events/stream', { name, cursor, ...more }, (kind, params) => {
        seen.notices.push({ kind, ...params });
        if (kind === 'event') seen.events.push(params);
        if ('cursor' in params) seen.cursor = params.cursor;
      });
      answer.then(result => { seen.ended = result; }, error => { seen.ended = { error }; });
      seen.stop = cancel;
      seen.of = kind => seen.notices.filter(n => n.kind === kind);
      await until('the stream', () => seen.notices.length > 0 || seen.ended);
      return seen;
    },
    close,
  };
  return self;
}

export function followOverStdio(on) {
  const child = spawn(server, ['mcp'], { env: on.env, stdio: ['pipe', 'pipe', 'ignore'] }), waiting = new Map();
  const problems = [];
  createInterface({ input: child.stdout }).on('line', line => {
    let message;
    try { message = JSON.parse(line); } catch { return problems.push(line); }
    if (message.jsonrpc !== '2.0') return problems.push(line);
    waiting.get(message.id ?? message.params?._meta?.['io.modelcontextprotocol/subscriptionId'])?.(message);
  });
  const write = message => child.stdin.write(JSON.stringify(message) + '\n');
  const self = follower((message, onMessage) => {
    waiting.set(message.id, onMessage);
    write(message);
    return () => write({ jsonrpc: '2.0', method: 'notifications/cancelled', params: { requestId: message.id, _meta: meta } });
  }, async () => { child.kill('SIGKILL'); });
  return Object.assign(self, { child, problems });
}

export function followOverHttp(on, token) {
  return follower((message, onMessage, fail) => {
    const stop = new AbortController();
    (async () => {
      const { name } = message.params;
      const reply = await fetch(`${on.origin}/mcp`, {
        method: 'POST', signal: stop.signal, body: JSON.stringify(message),
        headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream', 'MCP-Protocol-Version': version, 'Mcp-Method': message.method, ...(name ? { 'Mcp-Name': name } : {}) },
      });
      if (!reply.headers.get('content-type')?.includes('text/event-stream')) {
        const text = await reply.text();
        if (!text.startsWith('{')) throw new Error(`${reply.status} ${text}`);
        return onMessage(JSON.parse(text));
      }
      let rest = '';
      for await (const chunk of reply.body.pipeThrough(new TextDecoderStream())) {
        const parts = (rest + chunk).split('\n\n');
        rest = parts.pop();
        for (const part of parts) for (const line of part.split('\n')) if (line.startsWith('data:') && line.length > 6) onMessage(JSON.parse(line.slice(5)));
      }
    })().catch(error => stop.signal.aborted || fail(error));
    return () => stop.abort();
  }, async () => {});
}
