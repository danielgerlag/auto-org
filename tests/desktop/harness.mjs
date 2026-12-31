// Drives the real aorg-server binary the way an AI app and its user do: MCP over stdio on one side, a browser with a passkey on the other.
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { chmodSync, copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { createServer, request } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

export const root = fileURLToPath(new URL('../../', import.meta.url));
const windows = process.platform === 'win32';
const built = join(root, 'src/maf/AutoOrg.Server/bin/Debug/net10.0', windows ? 'aorg-server.exe' : 'aorg-server');
/** AORG_SERVER runs the suite against another build, such as a released single-file binary. */
export const server = process.env.AORG_SERVER ?? built;
export { sleep };

export async function until(what, check, timeout = 40_000) {
  const end = Date.now() + timeout;
  for (;;) {
    const value = await check();
    if (value) return value;
    if (Date.now() > end) throw new Error(`Timed out waiting for ${what}`);
    await sleep(100);
  }
}

/** Ends a process and everything below it. */
export function endTree(pid) {
  if (windows) return execFileSync('taskkill', ['/PID', String(pid), '/T', '/F']);
  const rows = execFileSync('ps', ['-A', '-o', 'pid=,ppid='], { encoding: 'utf8' }).trim().split('\n').map(row => row.trim().split(/\s+/).map(Number));
  const tree = [pid];
  for (const parent of tree) tree.push(...rows.filter(row => row[1] === parent).map(row => row[0]));
  for (const found of tree) try { process.kill(found, 'SIGTERM'); } catch { /* already gone */ }
}

/** Like fetch, on a connection of its own. fetch keeps them, and one to a host that was replaced since fails. */
export const call = (url, { method = 'GET', headers = {}, body } = {}) => new Promise((done, fail) => {
  const sent = request(url, { method, headers, agent: false }, reply => {
    const chunks = [];
    reply.on('data', chunk => chunks.push(chunk));
    reply.on('error', fail);
    reply.on('end', () => {
      const found = new Headers();
      for (const [name, values] of Object.entries(reply.headersDistinct)) for (const value of values) found.append(name, value);
      done(new Response([204, 304].includes(reply.statusCode) ? null : Buffer.concat(chunks), { status: reply.statusCode, headers: found }));
    });
  });
  sent.on('error', fail);
  sent.end(body);
});

/** Compiles a small program for Windows, once. */
const compiled = {};
function windowsProgram(name, code) {
  if (compiled[name]) return compiled[name];
  const folder = mkdtempSync(join(tmpdir(), `aorg-${name}-`)), source = join(folder, `${name}.cs`), file = join(folder, `${name}.exe`);
  writeFileSync(source, code);
  execFileSync(join(process.env.WINDIR, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe'), ['/nologo', `/out:${file}`, source]);
  return compiled[name] = file;
}

/** Runs the script of the same name. A .cmd file would cut its arguments at every `&`. */
const windowsRunner = () => windowsProgram('runner', `using System; using System.Diagnostics; using System.IO; using System.Reflection;
class Runner { static int Main() {
  string self = Assembly.GetExecutingAssembly().Location, line = Environment.CommandLine;
  int end = line.StartsWith("\\"") ? line.IndexOf('"', 1) + 1 : (line + " ").IndexOf(' ');
  var start = new ProcessStartInfo(@"${process.execPath}", "\\"" + Path.ChangeExtension(self, ".mjs") + "\\" " + line.Substring(end)) { UseShellExecute = false };
  using (var node = Process.Start(start)) { node.WaitForExit(); return node.ExitCode; } } }`);

/**
 * Kills a process and waits until it is gone, with everything it had open. On Windows a process already counts as gone for
 * process.kill(pid, 0) while the system is still closing its files, and until then nobody else can write them.
 */
async function killAndWait(pid) {
  if (windows) return execFileSync(windowsProgram('kill', `using System; using System.Diagnostics;
class Kill { static int Main(string[] args) {
  try { using (var process = Process.GetProcessById(int.Parse(args[0]))) {
    try { process.Kill(); } catch (Exception) { /* it is ending already */ }
    return process.WaitForExit(40000) ? 0 : 1; } }
  catch (ArgumentException) { return 0; } } }`), [String(pid)]);
  try { process.kill(pid, 'SIGKILL'); } catch { return; }
  await until('the host to die', () => { try { process.kill(pid, 0); return false; } catch { return true; } });
}

/** Writes a command that runs `source` with node, for the environment variables that replace a system program. */
export function program(directory, name, source) {
  const script = join(directory, `${name}.mjs`), command = join(directory, windows ? `${name}.exe` : `${name}.sh`);
  writeFileSync(script, source);
  if (windows) copyFileSync(windowsRunner(), command);
  else writeFileSync(command, `#!/bin/sh\nexec '${process.execPath}' '${script}' "$@"\n`);
  chmodSync(command, 0o755);
  return command;
}

export const lines = path => existsSync(path) ? readFileSync(path, 'utf8').trim().split('\n').filter(Boolean).map(line => JSON.parse(line)) : [];

/** One user's computer: a private data directory, and commands that record what the browser and the notifications were asked to show. */
export function machine() {
  const home = realpathSync(mkdtempSync(join(tmpdir(), 'aorg-desktop-')));
  const opened = join(home, 'opened.txt');
  const browser = join(home, windows ? 'browser.cmd' : 'browser.sh');
  writeFileSync(browser, windows ? `@echo %~1>>"${opened}"\r\n` : `#!/bin/sh\nprintf '%s\\n' "$1" >> '${opened}'\n`);
  chmodSync(browser, 0o755);
  const tools = realpathSync(mkdtempSync(join(tmpdir(), 'aorg-tools-'))), notified = join(tools, 'notified.jsonl');
  const notify = program(tools, 'notify', `import { appendFileSync } from 'node:fs';
const [title, body, url] = process.argv.slice(2);
appendFileSync(${JSON.stringify(notified)}, JSON.stringify({ title, body, url, extra: process.argv.length - 5 }) + '\\n');`);
  // Every place an app's settings can be, so that no test reaches the real ones.
  const user = join(tools, 'user');
  mkdirSync(user);
  const env = {
    ...process.env, AORG_DESKTOP_HOME: home, BROWSER: browser, AORG_NOTIFY_COMMAND: notify, AORG_SECRET_STORE: 'file',
    HOME: user, USERPROFILE: user, APPDATA: join(user, 'AppData', 'Roaming'), LOCALAPPDATA: join(user, 'AppData', 'Local'),
    XDG_CONFIG_HOME: join(user, '.config'), XDG_DATA_HOME: join(user, '.local', 'share'), CODEX_HOME: join(user, '.codex'), COPILOT_HOME: join(user, '.copilot'),
  };
  const endpoint = () => existsSync(join(home, 'endpoint.json')) ? JSON.parse(readFileSync(join(home, 'endpoint.json'), 'utf8')) : null;
  const self = {
    home, tools, user, env, endpoint,
    notified: () => lines(notified),
    opened: () => existsSync(opened) ? readFileSync(opened, 'utf8').trim().split(/\r?\n/) : [],
    log: () => existsSync(join(home, 'host.log')) ? readFileSync(join(home, 'host.log'), 'utf8') : '',
    run: (...args) => execFileSync(server, args, { env, encoding: 'utf8' }),
    /** Starts the host the way an AI app's MCP process would, without a client. */
    async start() {
      const launch = () => {
        const child = spawn(server, ['--profile', 'desktop', '--detached'], { env, stdio: 'ignore', detached: true });
        child.unref();
        return child;
      };
      let child = launch();
      return until('the host', async () => {
        if (await self.alive()) return endpoint();
        // Windows can report the old PID gone before host.lock is released. The competing
        // launcher exits successfully, so waiting for that process to become ready cannot work.
        if (child.exitCode === 0 && self.log().trimEnd().endsWith('[aorg-server] a desktop host is already running.')) {
          child = launch();
        }
        return false;
      }).catch(error => { throw new Error(`${error.message}\n${self.log().slice(-2000)}`); });
    },
    async alive() {
      const at = endpoint();
      if (!at) return false;
      try { process.kill(at.processId, 0); } catch { return false; } // another host may have its port by now
      try { return (await call(`http://127.0.0.1:${at.port}/healthz`)).ok; } catch { return false; }
    },
    async kill() {
      const at = endpoint();
      if (at) await killAndWait(at.processId);
    },
    async restart() { await self.kill(); return self.start(); },
    /** A raw HTTP call, as an agent with a shell could make. `token: null` sends no credential. */
    async http(method, path, body, { token, headers } = {}) {
      const at = endpoint();
      const auth = token === null ? {} : { Authorization: `Bearer ${token ?? at.token}` };
      const response = await call(`http://127.0.0.1:${at.port}${path}`, {
        method, redirect: 'manual', headers: { ...auth, ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers },
        body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body),
      });
      const text = await response.text();
      let json;
      try { json = JSON.parse(text); } catch { json = null; }
      return { status: response.status, json, text, headers: response.headers };
    },
    async dispose() { await self.kill(); for (const dir of [home, tools]) rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }); },
  };
  return self;
}

/** Files that contain a value, other than the secret store itself. */
export function filesWith(on, value, attempts = 20) {
  const found = [];
  const walk = folder => { for (const name of readdirSync(folder)) {
    const path = join(folder, name);
    if (statSync(path).isDirectory()) walk(path);
    // Windows doesn't let anyone read a file that is locked, and these are empty.
    else if (path !== join(on.home, 'owner', 'secret-values.json') && !name.endsWith('.lock') && readFileSync(path).includes(value)) found.push(path);
  } };
  try { walk(on.home); }
  catch (error) {
    // The host replaced a file during the search. What was in it may now be where this has already looked, so start over.
    if (!['ENOENT', 'EBUSY', 'EPERM'].includes(error.code) || attempts === 1) throw error;
    return filesWith(on, value, attempts - 1);
  }
  return found;
}

/** A real outside service that remembers every request. `hold` keeps requests unanswered, and `refusal` answers with an error. */
export async function sink() {
  const requests = [];
  const self = { requests, hold: false };
  const http = createServer((request, response) => {
    let body = '';
    request.on('data', chunk => body += chunk);
    request.on('end', () => {
      requests.push({ method: request.method, url: request.url, headers: request.headers, body });
      self.onRequest?.(JSON.parse(body));
      if (self.hold) return;
      response.setHeader('Content-Type', 'application/json');
      response.statusCode = self.refusal?.status ?? 200;
      response.end(JSON.stringify(self.refusal?.text ?? 'ok'));
    });
  });
  await new Promise(done => http.listen(0, '127.0.0.1', done));
  self.url = `http://127.0.0.1:${http.address().port}`;
  /** Answers again, after dropping the requests it never answered. */
  self.release = () => { self.hold = false; http.closeAllConnections(); };
  self.close = () => { http.closeAllConnections(); http.close(); };
  return self;
}

/** An MCP client on the current protocol, launched as an AI app would. */
export async function connect(on, { legacy = false } = {}) {
  const stderr = [];
  let client, transport;
  const command = { command: server, args: ['mcp'], env: on.env, stderr: 'pipe' };
  if (legacy) {
    const { Client } = await import('@modelcontextprotocol/sdk/client/index.js');
    const { StdioClientTransport } = await import('@modelcontextprotocol/sdk/client/stdio.js');
    client = new Client({ name: 'acceptance', version: '1' }, { capabilities: {} });
    transport = new StdioClientTransport(command);
  } else {
    const { Client } = await import('@modelcontextprotocol/client');
    const { StdioClientTransport } = await import('@modelcontextprotocol/client/stdio');
    client = new Client({ name: 'acceptance', version: '1' }, { capabilities: { extensions: { 'io.modelcontextprotocol/ui': { mimeTypes: ['text/html;profile=mcp-app'] } } } });
    transport = new StdioClientTransport(command);
  }
  transport.stderr?.on('data', chunk => stderr.push(chunk));
  await client.connect(transport);
  return {
    client, transport, stderr: () => Buffer.concat(stderr).toString(),
    async call(name, args = {}, { fails = false } = {}) {
      const result = await client.callTool({ name, arguments: args });
      const text = result.content.map(part => part.text ?? '').join('\n');
      if (fails !== null) assert.equal(Boolean(result.isError), fails, `${name}: ${text}`);
      return { ...result, text, data: result.structuredContent };
    },
    close: () => client.close(),
  };
}

let shared;
export async function browserFor() { return shared ??= await chromium.launch(); }
export async function closeBrowser() { await shared?.close(); shared = undefined; }

/** The person at the keyboard: a browser profile with a platform passkey. */
export async function owner(on) {
  const context = await (await browserFor()).newContext();
  const page = await context.newPage();
  const problems = [];
  page.on('pageerror', error => problems.push(String(error)));
  const cdp = await context.newCDPSession(page);
  await cdp.send('WebAuthn.enable');
  const { authenticatorId } = await cdp.send('WebAuthn.addVirtualAuthenticator', { options: {
    protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true,
  } });
  return {
    page, context, cdp, authenticatorId, problems,
    open: link => page.goto(link),
    /** First use: ask for setup, then finish in the page the host opened. */
    async enroll(link) {
      const before = on.opened().filter(url => url.includes('/owner/setup')).length;
      await page.goto(link);
      await page.getByRole('button', { name: 'Set up passkey' }).click();
      const setup = await until('the setup page', () => on.opened().filter(url => url.includes('/owner/setup'))[before]);
      await page.goto(setup);
      await page.getByRole('button', { name: 'Create passkey' }).click();
      await page.getByRole('heading', { name: 'Passkey ready' }).waitFor();
    },
    async decide(link, button = 'Approve') {
      await page.goto(link);
      await page.getByRole('button', { name: button, exact: true }).click();
      await page.getByRole('heading', { name: 'Done' }).waitFor();
    },
    close: () => context.close(),
  };
}

/** With the line endings tests are written for, whatever git made of them. */
export const fixture = name => readFileSync(join(root, 'tests/desktop/fixtures', name), 'utf8').replaceAll('\r\n', '\n');
