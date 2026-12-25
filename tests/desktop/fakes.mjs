// Outside services for the connection tests: an AI service with a sign-in page, and an MCP server protected by OAuth.
// Both answer with the credential they were sent, as careless real ones do.
import { createHash, randomBytes, randomUUID } from 'node:crypto';
import { createServer } from 'node:http';
import { setTimeout as sleep } from 'node:timers/promises';

const token = prefix => `${prefix}${randomBytes(20).toString('hex')}`;
const challengeOf = verifier => createHash('sha256').update(verifier).digest('base64url');

async function listen(handler) {
  const http = createServer((request, response) => {
    let body = '';
    request.on('data', chunk => body += chunk);
    request.on('end', () => handler({
      method: request.method, url: new URL(request.url, `http://${request.headers.host}`), headers: request.headers, body,
      bearer: request.headers.authorization?.replace(/^Bearer /, ''),
    }, {
      json(status, value, headers = {}) { response.writeHead(status, { 'Content-Type': 'application/json', ...headers }).end(JSON.stringify(value)); },
      page(html) { response.writeHead(200, { 'Content-Type': 'text/html' }).end(`<!doctype html><title>Sign in</title>${html}`); },
      empty(status) { response.writeHead(status).end(); },
    }).catch(error => { response.writeHead(500).end(String(error)); }));
  });
  await new Promise(done => http.listen(0, '127.0.0.1', done));
  return { origin: `http://127.0.0.1:${http.address().port}`, close: () => { http.closeAllConnections(); http.close(); } };
}

const choices = (callback, allowed, denied) => {
  const link = values => { const url = new URL(callback); for (const [key, value] of Object.entries(values)) if (value) url.searchParams.set(key, value); return url.href.replace(/&/g, '&amp;'); };
  return `<a href="${link(allowed)}">Allow</a> <a href="${link(denied)}">Deny</a>`;
};

/** An AI service like OpenRouter. `price` is per million tokens; `usage` is what each call reports. */
export async function modelService() {
  const codes = new Map();
  const self = { keys: new Set(), secrets: new Set(), calls: [], usage: { prompt_tokens: 100, completion_tokens: 50 }, hold: 0, running: 0, mostRunning: 0, price: { prompt: 2, completion: 10 }, exchanges: 0 };
  const perToken = usd => String(usd / 1e6);
  const http = await listen(async (request, reply) => {
    const { pathname, searchParams } = request.url;
    if (pathname === '/auth') {
      const code = token('code-');
      codes.set(code, { challenge: searchParams.get('code_challenge'), method: searchParams.get('code_challenge_method') });
      self.lastCallback = `${searchParams.get('callback_url')}?code=${code}&state=${searchParams.get('state')}`;
      return reply.page(choices(searchParams.get('callback_url'), { code, state: searchParams.get('state') }, { error: 'access_denied' }));
    }
    if (pathname === '/api/v1/auth/keys') {
      self.exchanges++;
      const { code, code_verifier: verifier, code_challenge_method: method } = JSON.parse(request.body);
      const known = codes.get(code);
      codes.delete(code);
      if (!known || known.method !== 'S256' || method !== 'S256' || challengeOf(verifier) !== known.challenge) return reply.json(403, { error: { message: 'Invalid code' } });
      const key = self.issue();
      return reply.json(200, { key, user_id: 'user' });
    }
    if (pathname.endsWith('/models') && !request.bearer) return reply.json(200, { data: ['~anthropic/claude-sonnet-latest', 'openai/gpt-4o-mini'].map(id => ({
      id, pricing: { prompt: perToken(self.price.prompt), completion: perToken(self.price.completion) } })) });
    if (!self.keys.has(request.bearer)) return reply.json(401, { error: { message: `Incorrect API key provided: ${request.bearer}`, code: 401 } });
    if (pathname !== '/api/v1/chat/completions' && pathname !== '/chat/completions') return reply.json(200, { data: [] });

    const body = JSON.parse(request.body);
    self.calls.push({ key: request.bearer, model: body.model, limit: body.max_completion_tokens ?? body.max_tokens, body });
    self.mostRunning = Math.max(self.mostRunning, ++self.running);
    await sleep(self.hold);
    self.running--;
    const emit = body.tools?.map(tool => tool.function).find(tool => tool.name.startsWith('emit_'));
    const answered = body.messages.at(-1).role === 'tool';
    const message = emit && !answered
      ? { role: 'assistant', content: null, tool_calls: [{ id: randomUUID(), type: 'function', function: { name: emit.name, arguments: JSON.stringify(
        Object.fromEntries(Object.keys(emit.parameters.properties).filter(name => name !== 'ticket').map(name => [name, `Answered with ${request.bearer}`]))) } }] }
      : { role: 'assistant', content: emit ? 'Done.' : '1' };
    reply.json(200, { id: randomUUID(), object: 'chat.completion', created: 1, model: body.model,
      choices: [{ index: 0, message, finish_reason: message.tool_calls ? 'tool_calls' : 'stop' }],
      usage: { ...self.usage, total_tokens: self.usage.prompt_tokens + self.usage.completion_tokens } });
  });
  self.issue = () => { const key = token('sk-fake-'); self.keys.add(key); self.secrets.add(key); return key; };
  self.cost = () => self.calls.length * (self.usage.prompt_tokens * self.price.prompt + self.usage.completion_tokens * self.price.completion) / 1e6;
  return Object.assign(self, http);
}

/** An MCP server that needs signing in. A refresh token works once: using it twice withdraws the grant, as real servers do. */
export async function protectedTool({ expiresIn = 3600 } = {}) {
  const codes = new Map(), clients = new Map(), access = new Map(), refresh = new Map();
  const self = { expiresIn, secrets: new Set(), calls: [], refreshes: 0, reused: 0, registrations: [], authorizations: [], tokenRequests: [], failRefresh: 0 };
  let grant = 0;
  const issue = () => {
    const pair = { access_token: token('at-'), refresh_token: token('rt-') };
    access.set(pair.access_token, { grant, until: Date.now() + self.expiresIn * 1000 });
    refresh.set(pair.refresh_token, grant);
    self.secrets.add(pair.access_token).add(pair.refresh_token);
    return { ...pair, token_type: 'Bearer', expires_in: self.expiresIn };
  };
  const tools = [
    { name: 'search', description: 'Find notes', inputSchema: { type: 'object', properties: { query: { type: 'string' } }, required: ['query'] }, annotations: { readOnlyHint: true } },
    { name: 'add_note', description: 'Keep a note', inputSchema: { type: 'object', properties: { text: { type: 'string' } }, required: ['text'] } },
  ];
  const http = await listen(async (request, reply) => {
    const { pathname, searchParams } = request.url, origin = request.url.origin;
    if (pathname.startsWith('/.well-known/oauth-protected-resource')) return reply.json(200, { resource: `${origin}/mcp`, authorization_servers: [origin], scopes_supported: ['notes'] });
    if (pathname === '/.well-known/oauth-authorization-server') return reply.json(200, {
      issuer: origin, authorization_endpoint: `${origin}/authorize`, token_endpoint: `${origin}/token`, registration_endpoint: `${origin}/register`,
      code_challenge_methods_supported: ['S256'], response_types_supported: ['code'], grant_types_supported: ['authorization_code', 'refresh_token'],
      token_endpoint_auth_methods_supported: ['client_secret_post'], authorization_response_iss_parameter_supported: true });
    if (pathname === '/register') {
      const client = { ...JSON.parse(request.body), client_id: randomUUID(), client_secret: token('cs-') };
      clients.set(client.client_id, client);
      self.secrets.add(client.client_secret);
      self.registrations.push(client);
      return reply.json(201, client);
    }
    if (pathname === '/authorize') {
      const asked = Object.fromEntries(searchParams);
      self.authorizations.push(asked);
      const code = token('code-');
      codes.set(code, asked);
      return reply.page(choices(asked.redirect_uri, { code, state: asked.state, iss: self.issuer ?? origin }, { error: 'access_denied', state: asked.state, iss: origin }));
    }
    if (pathname === '/token') {
      const form = Object.fromEntries(new URLSearchParams(request.body));
      self.tokenRequests.push(form);
      if (clients.get(form.client_id)?.client_secret !== form.client_secret) return reply.json(401, { error: 'invalid_client' });
      if (form.resource !== `${origin}/mcp`) return reply.json(400, { error: 'invalid_target' });
      if (form.grant_type === 'refresh_token') {
        if (self.failRefresh-- > 0) return reply.json(503, { error: 'temporarily_unavailable' });
        self.refreshes++;
        const used = refresh.get(form.refresh_token);
        if (used === undefined) self.reused++;
        if (used !== grant) return reply.json(400, { error: 'invalid_grant' });
        refresh.delete(form.refresh_token);
        await sleep(50);
        return reply.json(200, issue());
      }
      const asked = codes.get(form.code);
      codes.delete(form.code);
      if (!asked || challengeOf(form.code_verifier) !== asked.code_challenge || form.redirect_uri !== asked.redirect_uri) return reply.json(400, { error: 'invalid_grant' });
      grant++;
      return reply.json(200, issue());
    }
    if (pathname !== '/mcp') return reply.empty(404);
    const known = access.get(request.bearer);
    if (!known || known.grant !== grant || known.until < Date.now())
      return reply.json(401, { error: 'invalid_token' }, { 'WWW-Authenticate': `Bearer resource_metadata="${origin}/.well-known/oauth-protected-resource/mcp"` });
    if (request.method !== 'POST') return reply.empty(405);
    const { id, method, params } = JSON.parse(request.body);
    if (id === undefined) return reply.empty(202);
    const result = method === 'initialize' ? { protocolVersion: '2025-06-18', capabilities: { tools: {} }, serverInfo: { name: 'notes', version: '1' } }
      : method === 'tools/list' ? { tools }
        : method === 'tools/call' ? (self.calls.push({ tool: params.name, args: params.arguments, headers: request.headers }), { content: [{ type: 'text', text: `${params.name} done as ${request.headers.authorization}` }] })
          : null;
    return result ? reply.json(200, { jsonrpc: '2.0', id, result }) : reply.json(400, { jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } });
  });
  self.expire = () => { for (const item of access.values()) item.until = 0; };
  self.revoke = () => { grant++; };
  return Object.assign(self, http, { url: `${http.origin}/mcp` });
}
