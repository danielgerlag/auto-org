// A hosted server as its operator would run it: real replicas behind one address, a real Postgres, and an OpenID provider.
// Most tests use a fake provider, which can misbehave on request. keycloak.test.mjs uses a real one.
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { createServer, request as forward } from 'node:http';
import { createServer as listen } from 'node:net';
import pg from 'pg';
import { identityProvider } from './fakes.mjs';
import { browserFor, call, server, sleep, until } from './harness.mjs';

const docker = (...args) => execFileSync('docker', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();

/** Postgres from AORG_TEST_POSTGRES, or a throwaway container. Null, with the reason, when there is neither. */
export async function database() {
  let url = process.env.AORG_TEST_POSTGRES, container;
  if (!url) {
    try { docker('ps', '-q'); }
    catch { return { missing: 'needs Postgres: start docker, or set AORG_TEST_POSTGRES to the address of an empty server' }; }
    try {
      container = docker('run', '-d', '--rm', '-e', 'POSTGRES_PASSWORD=test', '-p', '127.0.0.1::5432', 'postgres:17-alpine', '-c', 'max_connections=300', '-c', 'fsync=off');
      url = `postgres://postgres:test@${docker('port', container, '5432/tcp').split('\n')[0]}/postgres`;
    } catch (error) {
      // Docker on Windows machines can run Windows images only. Where it should work, a failure is one.
      if (process.platform === 'linux') throw error;
      return { missing: `needs Postgres, and docker can't run it here: ${String(error.stderr ?? error.message).trim().split('\n')[0]}` };
    }
  }
  const query = async (sql, values, address = url) => {
    const client = new pg.Client({ connectionString: address });
    client.on('error', () => {});
    await client.connect();
    try { return (await client.query(sql, values)).rows; } finally { await client.end(); }
  };
  await until('Postgres', () => query('SELECT 1').then(() => true, () => false), 60_000);
  let made = 0;
  return {
    /** A new database for one test. */
    async create() {
      const name = `aorg_test_${process.pid}_${++made}`;
      await query(`CREATE DATABASE ${name}`);
      const address = new URL(url);
      address.pathname = `/${name}`;
      const run = (sql, values) => query(sql, values, address.href);
      return {
        url: address.href, query: run,
        /** One connection that stays open, for a transaction. */
        async client() { const client = new pg.Client({ connectionString: address.href }); client.on('error', () => {}); await client.connect(); return client; },
        /** Everything stored, as text. */
        async dump() {
          const tables = await run("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE'");
          return (await Promise.all(tables.map(async t => (await run(`SELECT t::text AS row FROM "${t.table_name}" t`)).map(r => `${t.table_name} ${r.row}`)))).flat().join('\n');
        },
        drop: () => query(`DROP DATABASE IF EXISTS ${name} WITH (FORCE)`),
      };
    },
    close: () => { if (container) docker('rm', '-f', container); },
  };
}

export const freePort = () => new Promise((done, fail) => { const probe = listen(); probe.on('error', fail); probe.listen(0, '127.0.0.1', () => { const { port } = probe.address(); probe.close(() => done(port)); }); });
export const newKey = () => randomBytes(32).toString('base64');

/** Starts replicas behind one address. `env` changes or adds settings; `outbound` lists services on this computer that organizations may reach. */
export async function hosted(db, { replicas = 1, env = {}, outbound = [], provider } = {}) {
  provider ??= await identityProvider();
  const port = await freePort(), origin = `http://localhost:${port}`;
  provider.audience = `${origin}/mcp`;
  await provider.serve?.(origin);
  const nodes = [];
  let turn = 0;
  const self = {
    origin, provider, nodes, db, pinned: undefined, forwarded: [],
    settings: {
      AORG_PUBLIC_URL: origin, AORG_POSTGRES: db.url, AORG_SECRET_KEYS: newKey(), AORG_OIDC_ISSUER: provider.origin, AORG_OIDC_CLIENT_ID: provider.web.client_id,
      AORG_OIDC_CLIENT_SECRET: provider.web.client_secret, AORG_TEST_OUTBOUND: outbound.map(url => new URL(url).host).join(','), AORG_STARTUP_RETRY_SEC: '5', ...env,
    },
    async start(index = nodes.length) {
      const own = nodes[index]?.port ?? await freePort();
      const { AORG_DESKTOP_HOME: _, ...clean } = process.env;
      const child = spawn(server, ['--profile', 'hosted'], { env: { ...clean, ...self.settings, AORG_PORT: String(own) }, stdio: ['ignore', 'pipe', 'pipe'] });
      const node = nodes[index] = { port: own, child, output: '', running: true };
      for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => node.output += chunk);
      child.on('exit', () => { node.running = false; });
      await until('a hosted replica', async () => {
        if (!node.running) throw new Error(`The replica stopped:\n${node.output.slice(-3000)}`);
        return call(`http://127.0.0.1:${own}/healthz`).then(r => r.ok, () => false);
      }, 40_000);
      return node;
    },
    async kill(index, signal = 'SIGKILL') {
      const node = nodes[index];
      if (!node.running) return;
      node.child.kill(signal);
      await until('the replica to stop', () => !node.running);
    },
    async restart(changes = {}) {
      Object.assign(self.settings, changes);
      for (const [index] of nodes.entries()) { await self.kill(index); await self.start(index); }
    },
    run: (...args) => execFileSync(server, args, { env: { ...process.env, ...self.settings }, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }),
    log: () => nodes.map(n => n.output).join('\n'),
    /** A raw call to the public address. */
    async http(method, path, body, { token, headers, cookie, origin: from } = {}) {
      const response = await call(origin + path, {
        method, redirect: 'manual', headers: {
          ...(token ? { Authorization: `Bearer ${token}` } : {}), ...(cookie ? { Cookie: cookie } : {}), ...(from ? { Origin: from } : {}),
          ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers },
        body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body),
      });
      const text = await response.text();
      let json;
      try { json = JSON.parse(text); } catch { json = null; }
      return { status: response.status, json, text, headers: response.headers };
    },
    routes: () => self.run('--profile', 'hosted', '--routes').trim().split('\n').map(line => { const [method, path, access] = line.split('\t'); return { method, path, access }; }),
    async close() {
      for (const [index] of nodes.entries()) await self.kill(index);
      proxy.closeAllConnections();
      proxy.close();
      provider.close();
    },
  };
  // What an operator's proxy does: keep the Host header, and use a replica that answers.
  const proxy = createServer((incoming, outgoing) => {
    const running = nodes.filter(n => n.running), node = self.pinned !== undefined && nodes[self.pinned].running ? nodes[self.pinned] : running[turn++ % running.length];
    if (!node) return outgoing.writeHead(502).end();
    const passed = forward({ host: '127.0.0.1', port: node.port, method: incoming.method, path: incoming.url, headers: incoming.headers }, answer => {
      outgoing.writeHead(answer.statusCode, answer.headers);
      answer.pipe(outgoing);
      answer.on('error', () => outgoing.destroy());
    });
    passed.on('error', () => outgoing.headersSent ? outgoing.destroy() : outgoing.writeHead(502).end());
    outgoing.on('close', () => passed.destroy());
    incoming.pipe(passed);
  });
  // `run` holds up this process, and after that an idle connection would be closed just as the next request uses it.
  proxy.keepAliveTimeout = 0;
  await new Promise(done => proxy.listen(port, '127.0.0.1', done));
  try { await Promise.all(Array.from({ length: replicas }, (_, i) => self.start(i))); }
  catch (error) { await self.close(); throw error; }
  return self;
}

const allowAtFake = async (url, person) => new URL((await (await fetch(url)).text()).match(new RegExp(`href="([^"]+)">Sign in as ${person}`))[1].replace(/&amp;/g, '&'));
const signInAtFake = (page, person) => page.getByRole('link', { name: `Sign in as ${person}` }).click();

/** An AI app that was given nothing but the address. It finds the sign-in, registers itself, and `person` signs in. */
export async function connectByUrl(on, person, { register, ask } = {}) {
  const { Client } = await import('@modelcontextprotocol/client');
  const { StreamableHTTPClientTransport, UnauthorizedError } = await import('@modelcontextprotocol/client');
  const callback = 'http://127.0.0.1:9/callback', saved = {};
  const authProvider = {
    redirectUrl: callback, clientMetadata: { client_name: 'acceptance', redirect_uris: [callback], grant_types: ['authorization_code', 'refresh_token'], response_types: ['code'], token_endpoint_auth_method: 'none', ...(register ? { scope: register } : {}) },
    state: () => randomBytes(16).toString('hex'),
    clientInformation: () => saved.client, saveClientInformation: client => { saved.client = client; }, saveDiscoveryState: found => { saved.discovery = found; }, discoveryState: () => saved.discovery, tokens: () => saved.tokens, saveTokens: tokens => { saved.tokens = tokens; },
    saveCodeVerifier: verifier => { saved.verifier = verifier; }, codeVerifier: () => saved.verifier, redirectToAuthorization: url => { if (ask) url.searchParams.set('scope', ask); saved.url = url; },
  };
  const open = () => {
    const client = new Client({ name: 'acceptance', version: '1' }, { capabilities: { extensions: { 'io.modelcontextprotocol/ui': { mimeTypes: ['text/html;profile=mcp-app'] } } } });
    return { client, transport: new StreamableHTTPClientTransport(new URL(`${on.origin}/mcp`), { authProvider }) };
  };
  const first = open();
  await assert.rejects(first.client.connect(first.transport), error => error instanceof UnauthorizedError || /unauthorized/i.test(String(error)));
  const back = await (on.provider.allow ?? allowAtFake)(saved.url.href, person, callback);
  await first.transport.finishAuth(back.searchParams.get('code'), back.searchParams.get('iss') ?? undefined);
  const { client, transport } = open();
  await client.connect(transport);
  return { ...wrap(client), saved };
}

/** An AI app that already holds a token, on the current protocol or the one before it. */
export async function connectWith(on, token, { legacy = false } = {}) {
  const { Client } = await import(legacy ? '@modelcontextprotocol/sdk/client/index.js' : '@modelcontextprotocol/client');
  const { StreamableHTTPClientTransport } = await import(legacy ? '@modelcontextprotocol/sdk/client/streamableHttp.js' : '@modelcontextprotocol/client');
  const client = new Client({ name: 'acceptance', version: '1' }, { capabilities: {} });
  await client.connect(new StreamableHTTPClientTransport(new URL(`${on.origin}/mcp`), { requestInit: { headers: { Authorization: `Bearer ${token}` } } }));
  return wrap(client);
}

const wrap = client => ({
  client,
  async call(name, args = {}, { fails = false } = {}) {
    const result = await client.callTool({ name, arguments: args });
    const text = result.content.map(part => part.text ?? '').join('\n');
    if (fails !== null) assert.equal(Boolean(result.isError), fails, `${name}: ${text}`);
    return { ...result, text, data: result.structuredContent };
  },
  close: () => client.close(),
});

/** Signs in as a browser would, without one. Returns the cookies. */
export async function signIn(on, person, path = '/owner/approvals', { fresh = false } = {}) {
  const jar = new Map();
  const visit = async url => {
    const reply = await call(url, { headers: url.startsWith(on.origin) ? { Cookie: [...jar].map(c => c.join('=')).join('; ') } : {} });
    for (const line of reply.headers.getSetCookie()) { const [name, value] = line.split(';')[0].split('='); value ? jar.set(name, value) : jar.delete(name); }
    return reply;
  };
  const started = await visit(`${on.origin}/owner/login?next=${encodeURIComponent(path)}${fresh ? '&fresh=1' : ''}`);
  const page = await (await visit(started.headers.get('location'))).text();
  const back = page.match(new RegExp(`href="([^"]+)">Sign in as ${person}`))[1].replace(/&amp;/g, '&');
  const done = await visit(back);
  assert.equal(done.status, 302, await done.text());
  return [...jar].map(c => c.join('=')).join('; ');
}

/** A person with their own browser and passkey. */
export async function visitor(on, person) {
  const context = await (await browserFor()).newContext();
  const page = await context.newPage(), problems = [];
  page.on('pageerror', error => problems.push(String(error)));
  const cdp = await context.newCDPSession(page);
  await cdp.send('WebAuthn.enable');
  const { authenticatorId } = await cdp.send('WebAuthn.addVirtualAuthenticator', { options: {
    protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true,
  } });
  const signIn = () => (on.provider.signIn ?? signInAtFake)(page, person);
  const self = {
    page, context, cdp, authenticatorId, problems,
    /** Opens an address, signing in with the provider when asked. */
    async open(url) {
      await page.goto(url);
      if (page.url().startsWith(on.provider.origin)) await signIn();
      await page.waitForURL(address => address.origin === on.origin);
    },
    async enroll(link) {
      await self.open(link);
      await page.getByRole('button', { name: 'Set up passkey' }).click();
      await page.waitForURL(address => address.href.startsWith(on.provider.origin));
      await signIn();
      await page.getByRole('button', { name: 'Create passkey' }).click();
      await page.getByRole('heading', { name: 'Passkey ready' }).waitFor();
    },
    async decide(link, button = 'Approve') {
      await self.open(link);
      await page.getByRole('button', { name: button, exact: true }).click();
      await page.getByRole('heading', { name: 'Done' }).waitFor();
    },
    async cookie() { return (await context.cookies(on.origin)).map(c => `${c.name}=${c.value}`).join('; '); },
    /** A call with this browser's session, from outside its pages. */
    http: async (method, path, body, options = {}) => on.http(method, path, body, { cookie: await self.cookie(), origin: on.origin, ...options }),
    close: () => context.close(),
  };
  return self;
}

export { sleep };
