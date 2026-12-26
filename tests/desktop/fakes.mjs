// Outside services for the connection tests: an AI service with a sign-in page, and an MCP server protected by OAuth.
// Both answer with the credential they were sent, as careless real ones do.
import { createHash, createHmac, generateKeyPairSync, randomBytes, randomUUID, sign } from 'node:crypto';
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
        : method === 'tools/call' ? (self.calls.push({ tool: params.name, args: params.arguments, headers: request.headers }), self.answer?.(params) ?? { content: [{ type: 'text', text: `${params.name} done as ${request.headers.authorization}` }] })
          : null;
    return result ? reply.json(200, { jsonrpc: '2.0', id, result }) : reply.json(400, { jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } });
  });
  self.expire = () => { for (const item of access.values()) item.until = 0; };
  self.revoke = () => { grant++; };
  return Object.assign(self, http, { url: `${http.origin}/mcp` });
}

/** What a service's list looks like in one of the ways real servers return one. */
export function resultOf({ style, names, text }, items) {
  const [structured, json] = [value => ({ content: [{ type: 'text', text: 'See the data.' }], structuredContent: value }), value => ({ content: [{ type: 'text', text: JSON.stringify(value) }] })];
  if (style === 'text') return { content: [{ type: 'text', text }] };
  if (style === 'bare') return json(items);
  if (style === 'nested') return json({ total: items.length, [names.outer]: { [names.list]: items } });
  return (style === 'structured' ? structured : json)({ [names.list]: items, more: false });
}

/** An MCP server with something to read. Every name in it is random, so nothing can depend on one. */
export async function eventService() {
  // Letters only: a name with a long number in it looks like data.
  const name = () => `n${randomBytes(4).toString('hex').replace(/\d/g, d => 'ghijklmnop'[d])}`;
  const names = { tool: name(), list: name(), id: name(), title: name(), outer: name(), uri: `${name()}://${name()}` };
  const self = { names, items: [], reads: [], style: 'json', text: 'Nothing yet.', version: '2025-06-18', hint: true, only: 'tool', fail: 0 };
  self.item = (id, title = `About ${id}`) => ({ [names.id]: id, [names.title]: title });
  self.add = (...ids) => self.items.push(...ids.map(id => self.item(id)));
  self.describe = () => ({ name: names.tool, inputSchema: { type: 'object', properties: self.accepts ?? {} }, ...(self.hint === undefined ? {} : { annotations: { readOnlyHint: self.hint } }) });
  const http = await listen(async (request, reply) => {
    if (request.method !== 'POST') return reply.empty(405);
    const { id, method, params } = JSON.parse(request.body);
    if (id === undefined) return reply.empty(202);
    const read = () => { self.reads.push(params); return self.error ? { isError: true, content: [{ type: 'text', text: self.error }] } : resultOf(self, self.items); };
    if (method === 'tools/call') await self.onRead?.();
    if (self.fail && method !== 'initialize') return reply.empty(self.fail);
    const result = {
      initialize: () => ({ protocolVersion: self.version, capabilities: self.only === 'tool' ? { tools: {} } : { resources: {} }, serverInfo: { name: 'service', version: '1' } }),
      'tools/list': () => self.only === 'tool' ? { tools: [self.describe()] } : undefined,
      'tools/call': () => params.name === names.tool ? read() : undefined,
      'resources/list': () => self.only === 'resource' ? { resources: [{ uri: names.uri, name: 'Everything' }] } : undefined,
      'resources/read': () => ({ contents: [{ uri: names.uri, text: read().content[0].text }] }),
    }[method]?.();
    return result ? reply.json(200, { jsonrpc: '2.0', id, result }) : reply.json(200, { jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } });
  });
  return Object.assign(self, http, { url: `${http.origin}/mcp` });
}

const base64 = value => Buffer.from(typeof value === 'string' ? value : JSON.stringify(value)).toString('base64url');

/** Signs a token with any header and key, including the ways an attacker would. */
export function signToken(header, claims, key) {
  const data = `${base64(header)}.${base64(claims)}`;
  const signature = header.alg === 'none' ? '' : header.alg.startsWith('HS') ? createHmac('sha256', key).update(data).digest('base64url')
    : sign('sha256', Buffer.from(data), header.alg.startsWith('ES') ? { key, dsaEncoding: 'ieee-p1363' } : key).toString('base64url');
  return `${data}.${signature}`;
}

/** An OpenID provider: people sign in on its page, AI apps register themselves, and both get signed tokens. */
export async function identityProvider() {
  const rsa = { kid: 'rsa-1', alg: 'RS256', ...generateKeyPairSync('rsa', { modulusLength: 2048 }) }, ec = { kid: 'ec-1', alg: 'ES256', ...generateKeyPairSync('ec', { namedCurve: 'P-256' }) };
  const people = {
    ana: { sub: 'person-ana', name: 'Ana Example', email: 'shared@example.com' },
    ben: { sub: 'person-ben', name: 'Ben Example', email: 'shared@example.com' },
  };
  const codes = new Map(), refresh = new Map();
  const web = { client_id: 'approval-pages', client_secret: token('cs-') };
  const clients = new Map([[web.client_id, web]]);
  const self = { people, web, keys: { rsa, ec }, signWith: rsa, revoked: new Set(), introspections: 0, introspectionFails: false, authorizations: [], lifetime: 600 };
  self.issue = (person, claims = {}, key = self.signWith) => signToken({ alg: key.alg, kid: key.kid, typ: 'at+jwt' }, {
    iss: self.origin, sub: people[person].sub, aud: self.audience, azp: 'test-client', iat: Math.floor(Date.now() / 1000), exp: Math.floor(Date.now() / 1000) + self.lifetime, jti: randomUUID(), ...claims,
  }, key.privateKey);
  const http = await listen(async (request, reply) => {
    const { pathname, searchParams, origin } = request.url;
    if (pathname === '/.well-known/openid-configuration' || pathname === '/.well-known/oauth-authorization-server') return reply.json(200, {
      issuer: origin, authorization_endpoint: `${origin}/authorize`, token_endpoint: `${origin}/token`, jwks_uri: `${origin}/jwks`, registration_endpoint: `${origin}/register`,
      introspection_endpoint: `${origin}/introspect`, response_types_supported: ['code'], subject_types_supported: ['public'], id_token_signing_alg_values_supported: ['RS256', 'ES256'],
      code_challenge_methods_supported: ['S256'], grant_types_supported: ['authorization_code', 'refresh_token'], token_endpoint_auth_methods_supported: ['none', 'client_secret_basic'],
      scopes_supported: ['openid', 'profile', 'email', 'offline_access'] });
    if (pathname === '/jwks') return reply.json(200, { keys: [rsa, ec].map(key => ({ ...key.publicKey.export({ format: 'jwk' }), kid: key.kid, alg: key.alg, use: 'sig' })) });
    if (pathname === '/register') {
      const client = { ...JSON.parse(request.body), client_id: randomUUID(), token_endpoint_auth_method: 'none' };
      clients.set(client.client_id, client);
      return reply.json(201, client);
    }
    if (pathname === '/authorize') {
      const asked = Object.fromEntries(searchParams);
      self.authorizations.push(asked);
      if (!clients.has(asked.client_id) || !asked.code_challenge) return reply.json(400, { error: 'invalid_request' });
      return reply.page(Object.keys(people).map(person => {
        const code = token('code-');
        codes.set(code, { ...asked, person });
        const back = new URL(asked.redirect_uri);
        for (const [key, value] of Object.entries({ code, state: asked.state, iss: origin })) back.searchParams.set(key, value);
        return `<a href="${back.href.replace(/&/g, '&amp;')}">Sign in as ${person}</a>`;
      }).join(' '));
    }
    if (pathname === '/token') {
      const form = Object.fromEntries(new URLSearchParams(request.body));
      const [id, secret] = request.headers.authorization?.startsWith('Basic ') ? Buffer.from(request.headers.authorization.slice(6), 'base64').toString().split(':').map(decodeURIComponent) : [form.client_id];
      const client = clients.get(id);
      if (!client || client.client_secret !== secret) return reply.json(401, { error: 'invalid_client' });
      const asked = form.grant_type === 'refresh_token' ? refresh.get(form.refresh_token) : codes.get(form.code);
      codes.delete(form.code);
      refresh.delete(form.refresh_token);
      if (!asked || asked.client_id !== id || (form.code && (challengeOf(form.code_verifier) !== asked.code_challenge || form.redirect_uri !== asked.redirect_uri))) return reply.json(400, { error: 'invalid_grant' });
      const now = Math.floor(Date.now() / 1000), next = token('rt-');
      refresh.set(next, asked);
      return reply.json(200, {
        access_token: self.issue(asked.person, { aud: form.resource ?? asked.resource ?? 'nothing', azp: id }), token_type: 'Bearer', expires_in: self.lifetime, refresh_token: next,
        id_token: signToken({ alg: self.signWith.alg, kid: self.signWith.kid, typ: 'JWT' }, { iss: origin, aud: id, iat: now, exp: now + 300, nonce: asked.nonce, auth_time: now - (self.signedInAgo ?? 0), ...people[asked.person], ...self.idClaims }, self.signWith.privateKey),
      });
    }
    if (pathname === '/introspect') {
      self.introspections++;
      if (self.introspectionFails) return reply.empty(500);
      return reply.json(200, { active: !self.revoked.has(new URLSearchParams(request.body).get('token')) });
    }
    return reply.empty(404);
  });
  return Object.assign(self, http);
}
