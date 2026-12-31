// Phase 2 acceptance: the host outlives reboots and upgrades, tells its owner when it needs them, and connects to and leaves AI apps cleanly.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, lstatSync, mkdirSync, readdirSync, readFileSync, statSync, symlinkSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { dirname, isAbsolute, join } from 'node:path';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { closeBrowser, connect, fixture, lines, machine, owner, program, server, sink, sleep, until } from './harness.mjs';

const { platform } = process;
const windows = platform === 'win32';
const desk = fixture('expense-desk.aorg'), followUp = fixture('follow-up.aorg');
const claim = (org, id, amount) => ({ org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: amount } });
const bindings = url => `[tools.PayoutApi]\nbackend = "http"\nurl = "${url}"\n`;

let on, closers;
beforeEach(() => { on = machine(); closers = []; });
afterEach(async () => {
  for (const close of closers.reverse()) await close();
  await on.dispose();
});
after(closeBrowser);

async function agent(version) {
  const env = version ? { ...on.env, AORG_DESKTOP_VERSION: version } : on.env;
  const client = await connect({ ...on, env });
  closers.push(() => client.close().catch(() => {}));
  return client;
}
async function outside() { const service = await sink(); closers.push(async () => service.close()); return service; }

const run = (...args) => {
  const result = spawnSync(server, args, { env: on.env, encoding: 'utf8', input: '', timeout: 60_000 });
  return { code: result.status, out: result.stdout, err: result.stderr, text: result.stdout + result.stderr };
};
const flights = async org => (await on.http('GET', `/v1/orgs/${org}/flights`)).json;
const tasks = async org => (await on.http('GET', `/v1/orgs/${org}/role-tasks/pending`)).json.pending;
const starts = () => (on.log().match(/desktop host ready/g) ?? []).length;
const deploy = async (org, source) => assert.equal((await on.http('POST', `/v1/orgs/${org}/deploy`, { aorgSource: source })).status, 200);
const work = (org, message, payload) => on.http('POST', `/desktop/orgs/${org}/work`, { message, payload, waitSec: 1 });

/** Takes an organization live. The first time also sets up the owner's passkey. */
async function goLive(ai, user, org, url) {
  await ai.call('create_org', { org_id: org, source: desk, bindings: bindings(url) });
  const { data } = await ai.call('propose_change', { org_id: org, go_live: true });
  if (!on.opened().length) await user.enroll(data.consentUrl);
  await user.decide(data.consentUrl);
}

/** Stands in for launchctl, systemctl and reg: remembers what it was asked, and starts the host when the real one would. */
function supervisor() {
  const calls = join(on.tools, 'supervisor.jsonl'), loaded = join(on.tools, 'loaded');
  on.env.AORG_SERVICE_COMMAND = program(on.tools, 'supervisor', `
import { appendFileSync, existsSync, rmSync, writeFileSync } from 'node:fs';
import { execFileSync, spawn } from 'node:child_process';
const args = process.argv.slice(2), has = word => args.includes(word), loaded = ${JSON.stringify(loaded)};
appendFileSync(${JSON.stringify(calls)}, JSON.stringify(args) + '\\n');
const fail = code => process.exit(code);
const start = definition => {
  let command = ${JSON.stringify([server, '--profile', 'desktop', '--detached'])}, env = {};
  if (args[0] === 'launchctl' && process.platform === 'darwin') {
    const plist = JSON.parse(execFileSync('/usr/bin/plutil', ['-convert', 'json', '-o', '-', definition]));
    command = plist.ProgramArguments; env = plist.EnvironmentVariables;
  }
  spawn(command[0], command.slice(1), { detached: true, stdio: 'ignore', env: { ...process.env, ...env } }).unref();
};
if (args[0] === 'launchctl') {
  if (has('bootstrap')) { writeFileSync(loaded, args[3]); start(args[3]); }
  else if (has('enable')) fail(0);
  else if (!existsSync(loaded)) fail(113);
  else if (has('bootout')) rmSync(loaded);
  else if (has('kickstart')) start((await import('node:fs')).readFileSync(loaded, 'utf8'));
} else if (args[0] === 'systemctl') {
  if (has('enable')) writeFileSync(loaded, '');
  else if (has('disable')) rmSync(loaded, { force: true });
  else if (has('is-enabled')) fail(existsSync(loaded) ? 0 : 1);
  else if (has('start') || has('restart')) start();
} else if (has('add')) writeFileSync(loaded, '');
else if (!existsSync(loaded)) fail(1);
else if (has('delete')) rmSync(loaded);
`);
  // On Windows a process of ours restarts the host, and would go on doing so.
  closers.push(async () => { if (existsSync(join(on.home, 'service.json'))) run('service', 'uninstall', '--keep-data'); });
  return { calls: () => lines(calls), loaded: () => existsSync(loaded) };
}

describe('phase 2: background service', () => {
  test('P2-06 what was waiting before a reboot is still there after it, and a missed reminder arrives once', async () => {
    await on.start();
    await deploy('requests', followUp);
    await work('requests', 'RequestOpened', { request_id: 'R1' });
    const [parked] = await tasks('requests');
    const before = (await flights('requests')).length;
    await on.kill();
    await sleep(3500);
    await on.start();
    await until('the reminder', async () => (await flights('requests')).length > before);
    await sleep(3000);
    const events = (await flights('requests')).filter(f => /FollowedUp/.test(JSON.stringify(f)));
    const kinds = Object.groupBy(events, f => f.eventKind);
    for (const [kind, all] of Object.entries(kinds)) assert.equal(all.length, 1, `${kind} happened more than once`);
    assert.ok(events.length > 0);
    assert.deepEqual((await tasks('requests')).map(t => t.taskId), [parked.taskId]);
  });

  test('P2-07 a newer version takes over with everything intact, and an older one never takes it back', async () => {
    const bank = await outside(), old = await agent('1.0.0'), user = await owner(on);
    closers.push(user.close);
    await goLive(old, user, 'first', bank.url);
    await goLive(old, user, 'second', bank.url);
    const waiting = await old.call('send_work', claim('first', 'C1', 300));
    assert.equal(waiting.data.status, 'awaiting_role_task');
    bank.hold = true;
    const paying = await old.call('send_work', { ...claim('second', 'C2', 20), wait_sec: 1 });
    await until('the payment request', () => bank.requests.length > 0);
    const history = await flights('first'), replaced = on.endpoint();
    assert.equal(replaced.version, '1.0.0');

    const next = await agent('1.1.0');
    // The payment service still doesn't answer, which must hold up neither the old host's exit nor the new one's start.
    await next.call('list_orgs');
    bank.release();
    const now = on.endpoint();
    assert.equal(now.version, '1.1.0');
    assert.notEqual(now.processId, replaced.processId);
    assert.deepEqual((await flights('first')).slice(0, history.length), history);
    // Its receipt says so only later: the runtime closes receipts of interrupted deliveries in a sweep, after five minutes.
    await until('the interrupted payment', async () => (await flights('second')).some(f => f.eventKind === 'EXTERNAL_OUT' && /ExpensePaid/.test(f.detail)), 30_000);
    assert.equal(new Set(bank.requests.map(r => r.headers['idempotency-key'])).size, 1, 'the interrupted payment keeps its key');

    const [task] = await tasks('first');
    await user.decide(`http://localhost:${now.port}/owner/tasks/first/${task.taskId}`);
    await until('the approved payment', async () =>
      (await next.call('get_status', { org_id: 'first', receipt_id: waiting.data.receipt_id, wait_sec: 2 })).data.status === 'completed', 30_000);
    assert.match((await next.call('show_org', { org_id: 'first' })).text, /ExpensePaid/);

    for (let i = 0; i < 3; i++) await Promise.all([old.call('list_orgs'), next.call('list_orgs')]);
    assert.equal(on.endpoint().processId, now.processId, 'the older app uses the newer host');
    assert.equal(starts(), 2);
  });

  test('P2-07b apps of different versions that start together settle on one host', async () => {
    on.env.AORG_DESKTOP_VERSION = '1.0.0';
    await on.start();
    delete on.env.AORG_DESKTOP_VERSION;
    const apps = await Promise.all(['1.2.0', '1.0.0', '1.2.0', '1.1.0'].map(agent));
    for (let i = 0; i < 3; i++) await Promise.all(apps.map(app => app.call('list_orgs')));
    assert.equal(on.endpoint().version, '1.2.0');
    // At most one step for each newer version: 1.0.0, 1.1.0, 1.2.0.
    assert.ok(starts() <= 3, on.log());
    const { processId } = on.endpoint();
    await sleep(500);
    await Promise.all(apps.map(app => app.call('list_orgs')));
    assert.equal(on.endpoint().processId, processId);
  });

  test('P2-07c the installed service moves to the newer version', async () => {
    const system = supervisor();
    on.env.AORG_DESKTOP_VERSION = '1.0.0';
    assert.equal(run('service', 'install').code, 0);
    const service = () => JSON.parse(readFileSync(join(on.home, 'service.json'), 'utf8'));
    assert.equal(service().version, '1.0.0');
    on.env.AORG_DESKTOP_VERSION = '1.1.0';
    await (await agent()).call('list_orgs');
    assert.equal(service().version, '1.1.0');
    assert.equal(on.endpoint().version, '1.1.0');
    assert.ok(system.loaded());

    // Later the host is down and an older app asks first: it starts the service as it is.
    await on.kill();
    await (await agent('1.0.0')).call('list_orgs');
    assert.equal(service().version, '1.1.0');
    on.env.AORG_DESKTOP_VERSION = '1.0.0';
    const refused = run('service', 'install');
    assert.equal(refused.code, 1);
    assert.match(refused.err, /newer aorg \(1\.1\.0\)/);
  });

  test('P2-15 the service installs once, reports itself, and leaves the data unless told otherwise', async () => {
    const system = supervisor();
    await on.start();
    await deploy('kept', desk);
    assert.equal(run('service', 'status').code, 1);
    const installed = run('service', 'install');
    assert.equal(installed.code, 0, installed.text);
    assert.equal((await on.http('GET', '/v1/orgs')).status, 200);
    const { processId } = on.endpoint();
    assert.match(run('service', 'install').out, /already installed/);
    assert.equal(on.endpoint().processId, processId);
    assert.match(run('service', 'status').out, /installed, starts at login[^]*running, version/);

    for (const flags of [['--keep-data'], []]) {
      const removed = run('service', 'uninstall', ...flags);
      assert.equal(removed.code, 0, removed.text);
      assert.equal(await on.alive(), false);
      assert.equal(system.loaded(), false);
      assert.ok(existsSync(join(on.home, 'registry', 'kept.org.json')), 'data is kept unless DELETE is typed');
      assert.equal(existsSync(join(on.home, 'service.json')), false);
      for (const name of existsSync(join(on.user, 'Library/LaunchAgents')) ? readdirSync(join(on.user, 'Library/LaunchAgents')) : []) assert.fail(`${name} was left behind`);
    }
    assert.equal(run('service', 'install').code, 0);
    assert.equal((await on.http('GET', '/v1/orgs/kept')).status, 200, 'the kept data is picked up again');

    // Saves that were cut off, at the top and below it, and two files of the user's with similar names.
    const partial = `.${'a'.repeat(32)}.tmp`, mine = [`orgs.notes.tmp`, `mine.json${partial}`];
    for (const name of ['endpoint.json', 'notifications.json', 'owner/secret-values.json', 'registry/kept.org.json']) writeFileSync(join(on.home, name + partial), 'secret');
    for (const name of mine) writeFileSync(join(on.home, name), 'mine');
    const gone = run('service', 'uninstall', '--delete-data');
    assert.equal(gone.code, 0, gone.text);
    assert.equal(await on.alive(), false);
    assert.deepEqual(readdirSync(on.home).filter(name => !name.startsWith('browser') && name !== 'opened.txt').sort(), mine.sort(), 'everything aorg created is gone, and nothing else');
    assert.match(gone.out, /browser\.(sh|cmd)/, 'and what it did not create is named');
    assert.equal(run('service', 'uninstall', '--delete-data').code, 1, 'the directory is no longer an aorg one');
  });

  test('P2-15b typing DELETE deletes, and a directory that is not aorg’s is refused', async () => {
    supervisor();
    await on.start();
    const typed = spawnSync(server, ['service', 'uninstall'], { env: on.env, encoding: 'utf8', input: 'DELETE\n' });
    assert.equal(typed.status, 0, typed.stderr);
    assert.equal(existsSync(join(on.home, 'registry')), false);

    const papers = join(on.user, 'Documents');
    mkdirSync(join(papers, 'registry'), { recursive: true });
    writeFileSync(join(papers, 'registry', 'mine.txt'), 'mine');
    const refused = spawnSync(server, ['service', 'uninstall', '--delete-data'], { env: { ...on.env, AORG_DESKTOP_HOME: papers }, encoding: 'utf8' });
    assert.equal(refused.status, 1);
    assert.match(refused.stderr, /doesn't look like an aorg data directory/);
    assert.equal(readFileSync(join(papers, 'registry', 'mine.txt'), 'utf8'), 'mine');
  });

  test('the login entry for systems without a supervisor restarts the host after a crash but not after a clean exit', async () => {
    const child = spawn(server, ['service', 'run', on.home], { env: on.env, stdio: 'ignore' });
    const ended = new Promise(done => child.on('exit', done));
    await until('the host', () => on.alive());
    const { processId } = on.endpoint();
    await on.kill();
    await until('another host', async () => on.endpoint()?.processId !== processId && await on.alive());
    await on.http('POST', '/desktop/shutdown', {});
    assert.equal(await ended, 0);
    assert.equal(await on.alive(), false);
  });
});

describe('phase 2: notifications', () => {
  test('P2-13 one notification for an approval with every app closed, none again after a restart', async () => {
    const setup = await agent();
    await setup.call('create_org', { org_id: 'expenses', source: desk });
    await setup.close();
    await work('expenses', 'ExpenseClaim', { claim_id: 'SECRET-CLAIM', amount_usd: 300 });
    const [shown] = await until('the notification', () => on.notified().length && on.notified());
    assert.match(shown.body, /ExpenseDesk.*ApproveExpense/);
    assert.doesNotMatch(JSON.stringify([shown.title, shown.body]), /SECRET-CLAIM|300|ticket|token/);

    const user = await owner(on);
    closers.push(user.close);
    await user.enroll(shown.url);
    await user.page.goto(shown.url);
    await user.page.getByText('SECRET-CLAIM').first().waitFor();

    await on.restart();
    await sleep(5000);
    assert.equal(on.notified().length, 1);
  });

  test('P2-13b a deadline is announced once, at 80% of its time', async () => {
    await on.start();
    // The host looks every 2 s, so the last 20% has to be several times longer or a slow check can miss it.
    await deploy('requests', followUp.replace('sla 20s', 'sla 30s'));
    await work('requests', 'RequestOpened', { request_id: 'R1' });
    const sent = Date.now();
    await until('both notifications', () => on.notified().length === 2, 35_000);
    assert.ok(Date.now() - sent > 20_000);
    assert.deepEqual(on.notified().map(n => n.title), ['Decision needed', 'Decision due soon']);
    await sleep(7000);
    assert.equal(on.notified().length, 2);
  });

  test('P2-13c proposed changes, work that keeps failing and work that stopped are announced', async () => {
    let status = 500;
    const broken = createServer((request, response) => { request.resume(); response.statusCode = status; response.end('no'); });
    await new Promise(done => broken.listen(0, '127.0.0.1', done));
    closers.push(async () => { broken.closeAllConnections(); broken.close(); });
    const ai = await agent(), user = await owner(on);
    closers.push(user.close);
    await goLive(ai, user, 'expenses', `http://127.0.0.1:${broken.address().port}`);
    const proposal = await ai.call('propose_change', { org_id: 'expenses', bindings: bindings('http://127.0.0.1:9') });
    const shown = await until('the proposal', () => on.notified().find(n => n.title === 'Approval needed' && /change how ExpenseDesk works/.test(n.body)));
    assert.ok(shown.url.includes(encodeURIComponent(`/owner/proposals/${proposal.data.proposalId}`)));
    await ai.call('send_work', { ...claim('expenses', 'C1', 20), wait_sec: 1 });
    // An error that can pass is retried for a day, so the owner hears about it early and not only when it is given up.
    const titled = title => on.notified().filter(n => n.title === title);
    await until('the delayed work', () => titled('Work is delayed').length, 60_000);
    assert.equal(titled('Work stopped').length, 0);
    assert.ok(titled('Work is delayed')[0].url.endsWith(encodeURIComponent('/owner/delayed')));
    assert.match((await ai.call('show_org', { org_id: 'expenses' })).text, /Delayed: .* has kept failing since/);
    // An answer that refuses the request ends the retries.
    status = 400;
    await until('the stopped work', () => titled('Work stopped').length, 60_000);
    assert.match((await ai.call('show_org', { org_id: 'expenses' })).text, /Stopped: .* failed and isn't tried again/);
    assert.ok(titled('Work stopped')[0].url.endsWith(encodeURIComponent('/owner/delayed')));
    assert.deepEqual([titled('Work is delayed').length, titled('Work stopped').length], [1, 1]);
  });

  test('P2-13d notifications can be turned off, and turning them on again does not replay what was missed', async () => {
    await on.start();
    await deploy('expenses', desk);
    assert.match(run('notifications', 'off').out, /off/);
    await work('expenses', 'ExpenseClaim', { claim_id: 'C1', amount_usd: 300 });
    await sleep(3500);
    run('notifications', 'on');
    await sleep(3000);
    assert.equal(on.notified().length, 0);
    await work('expenses', 'ExpenseClaim', { claim_id: 'C2', amount_usd: 300 });
    await until('the notification', () => on.notified().length === 1);
  });

  test('P2-13e a hostile organization name stays text', async () => {
    await on.start();
    await deploy('expenses', desk);
    await on.kill();
    const marker = join(on.tools, 'pwned');
    const name = `x" & (do shell script "touch ${marker}") & "$(touch ${marker})\`touch ${marker}\`'; touch ${marker}\n-e`;
    const path = join(on.home, 'registry', 'expenses.org.json'), record = JSON.parse(readFileSync(path, 'utf8'));
    record.Current.OrgName = name;
    writeFileSync(path, JSON.stringify(record));
    await on.start();
    await work('expenses', 'ExpenseClaim', { claim_id: 'C1', amount_usd: 300 });
    const [shown] = await until('the notification', () => on.notified().length && on.notified());
    assert.equal(shown.extra, 0);
    assert.ok(shown.body.startsWith('x" & (do shell script "touch '), shown.body);
    assert.doesNotMatch(shown.body, /\n/);
    assert.equal(existsSync(marker), false);
  });
});

describe('phase 2: connecting AI apps', () => {
  const settings = platform === 'darwin' ? 'Library/Application Support' : windows ? 'AppData/Roaming' : '.config';
  const apps = {
    claude: { path: `${settings}/Claude/claude_desktop_config.json`, with: '{\n  // Kept by hand.\n  "globalShortcut": "Ctrl+Space",\n  "mcpServers": {\n    "notes": { "command": "notes", "args": ["--all"], "env": { "KEY": "k" } }, // trailing\n  }\n}\n' },
    vscode: { path: '.copilot/mcp-config.json', marker: `${settings}/Code/User`, with: '{\r\n\t"mcpServers": {\r\n\t\t"notes": { "type": "http", "url": "https://notes.example" }\r\n\t}\r\n}' },
    antigravity: { path: '.gemini/config/mcp_config.json', with: '{"mcpServers":{"notes":{"command":"notes"}},"other":[1,2]}' },
    chatgpt: { path: '.codex/config.toml', with: '# Mine.\nmodel = "gpt" # fast\n\n[mcp_servers.notes]\ncommand = "notes"\nargs = [\n  "--all", # everything\n]\n\n[projects."/work"]\ntrust_level = "trusted"' },
  };
  const file = id => join(on.user, apps[id].path);
  const install = (id, content) => {
    mkdirSync(dirname(file(id)), { recursive: true });
    if (apps[id].marker) mkdirSync(join(on.user, apps[id].marker), { recursive: true });
    if (content !== undefined) writeFileSync(file(id), content);
  };
  const read = id => readFileSync(file(id), 'utf8');
  /** Everything of the original is still there, in order. */
  const keeps = (now, original) => { let at = 0; for (const c of original) { at = now.indexOf(c, at); if (at < 0) return false; at++; } return true; };

  test('P2-12 every app: other entries, comments and layout stay, and undo restores the original', async () => {
    for (const id of Object.keys(apps)) install(id, apps[id].with);
    if (!windows) chmodSync(file('claude'), 0o640);
    const preview = run('connect', '--dry-run');
    assert.equal(preview.code, 0, preview.text);
    assert.match(preview.out, /\+ .*aorg/);
    for (const id of Object.keys(apps)) {
      assert.equal(read(id), apps[id].with, `${id}: a dry run writes nothing`);
      assert.equal(readdirSync(dirname(file(id))).length, 1);
    }

    const done = run('connect');
    assert.equal(done.code, 0, done.text);
    for (const name of ['Claude', 'VS Code', 'Antigravity', 'ChatGPT']) assert.match(done.out, new RegExp(`${name}: connected\\. .*(restart|open it again)`, 'i'));
    const after = Object.fromEntries(Object.keys(apps).map(id => [id, read(id)]));
    for (const id of Object.keys(apps)) {
      assert.ok(keeps(after[id], apps[id].with), after[id]);
      assert.equal(readFileSync(`${file(id)}.aorg-backup`, 'utf8'), apps[id].with);
    }
    assert.doesNotMatch(after.vscode.replaceAll('\r\n', ''), /\n/, 'line endings are kept');
    assert.deepEqual(JSON.parse(after.antigravity).other, [1, 2]);
    if (!windows) assert.equal(statSync(file('claude')).mode & 0o777, 0o640);

    assert.doesNotMatch(run('connect', 'all').out, /: connected/, 'a second run changes nothing');
    for (const id of Object.keys(apps)) assert.equal(read(id), after[id]);

    // The registered command is what an app would run.
    const { command, args } = JSON.parse(after.vscode).mcpServers.aorg;
    assert.ok(isAbsolute(command));
    const { Client } = await import('@modelcontextprotocol/client');
    const { StdioClientTransport } = await import('@modelcontextprotocol/client/stdio');
    const client = new Client({ name: 'registered', version: '1' }, { capabilities: {} });
    await client.connect(new StdioClientTransport({ command, args, env: on.env }));
    assert.ok((await client.listTools()).tools.length >= 10);
    await client.close();

    assert.match(run('connect', '--undo', '--dry-run').out, /would change/);
    for (const id of Object.keys(apps)) assert.equal(read(id), after[id]);
    assert.equal(run('connect', '--undo').code, 0);
    for (const id of Object.keys(apps)) {
      assert.equal(read(id), apps[id].with, id);
      assert.equal(readdirSync(dirname(file(id))).length, 1, 'no backup or partial file is left');
    }
  });

  test('P2-12f runs at the same time take turns, and remove what a killed one left', async () => {
    for (const id of Object.keys(apps)) install(id, apps[id].with);
    const partials = Object.keys(apps).map(id => `${file(id)}.aorg.${'a'.repeat(32)}.tmp`);
    for (const partial of partials) writeFileSync(partial, 'another server’s key');
    const results = await Promise.all(Array.from({ length: 6 }, () => new Promise(done => {
      const child = spawn(server, ['connect'], { env: on.env, stdio: ['ignore', 'pipe', 'pipe'] });
      let text = '';
      for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => text += chunk);
      child.on('close', code => done({ code, text }));
    })));
    for (const { code, text } of results) assert.equal(code, 0, text);
    assert.equal(results.filter(r => /VS Code: connected/.test(r.text)).length, 1, 'one run makes the change');
    for (const partial of partials) assert.equal(existsSync(partial), false, 'an unfinished save is removed');
    assert.equal(run('connect', '--undo').code, 0);
    for (const id of Object.keys(apps)) {
      assert.equal(read(id), apps[id].with, id);
      assert.equal(readdirSync(dirname(file(id))).length, 1);
    }
  });

  test('P2-12b undo keeps what was added since, and removes only our entry', () => {
    for (const id of Object.keys(apps)) install(id, apps[id].with);
    run('connect');
    writeFileSync(file('claude'), read('claude').replace('"Ctrl+Space"', '"Ctrl+K"'));
    writeFileSync(file('chatgpt'), `${read('chatgpt')}\n[mcp_servers.aorg.env]\nA = "b"\n\n[later]\nx = 1\n`);
    run('connect', '--undo');
    assert.equal(read('claude'), apps.claude.with.replace('"Ctrl+Space"', '"Ctrl+K"'));
    assert.equal(read('chatgpt'), `${apps.chatgpt.with}\n\n[later]\nx = 1\n`);
    assert.equal(read('vscode'), apps.vscode.with);
  });

  test('P2-12c invalid or conflicting files are reported and left alone', () => {
    const cases = {
      claude: ['{ "mcpServers": { "notes": ', /isn't valid JSON \(line 1\)/],
      vscode: ['{ "mcpServers": [] }', /isn't a list of servers/],
      antigravity: ['{ "mcpServers": { "aorg": { "command": "/other/tool", "args": [] } } }', /different server named "aorg"/],
      chatgpt: ['model = \n[mcp_servers', /isn't valid TOML \(line 1\)/],
    };
    for (const [id, [content]] of Object.entries(cases)) install(id, content);
    const result = run('connect');
    assert.equal(result.code, 1);
    for (const [id, [content, message]] of Object.entries(cases)) {
      assert.match(result.err, message);
      assert.equal(read(id), content);
      assert.equal(readdirSync(dirname(file(id))).length, 1);
    }
    run('connect', '--undo');
    for (const [id, [content]] of Object.entries(cases)) assert.equal(read(id), content);
  });

  test('P2-12d missing and empty files, links, and apps that are not there', { skip: windows && 'links need extra rights' }, () => {
    assert.equal(run('connect').code, 1, 'no apps');
    install('chatgpt');
    install('antigravity', '');
    install('claude');
    const managed = join(on.user, 'dotfiles.json');
    writeFileSync(managed, apps.claude.with);
    symlinkSync(managed, file('claude'));
    const done = run('connect');
    assert.equal(done.code, 0, done.text);
    assert.doesNotMatch(done.out, /VS Code/);
    assert.ok(lstatSync(file('claude')).isSymbolicLink());
    assert.match(readFileSync(managed, 'utf8'), /"aorg"/);
    assert.match(read('chatgpt'), /^\[mcp_servers\.aorg\]\ncommand = ".*"\nargs = \["mcp"\]\n$/);
    run('connect', '--undo');
    assert.ok(lstatSync(file('claude')).isSymbolicLink());
    assert.equal(readFileSync(managed, 'utf8'), apps.claude.with);
    assert.equal(existsSync(file('chatgpt')), false, 'a file that held only our entry is removed');
    assert.equal(read('antigravity'), '');

    assert.equal(run('connect', 'vscode').code, 0, 'naming an app connects it even when it was not found');
    assert.ok(existsSync(file('vscode')));
    assert.equal(run('connect', 'notepad').code, 1);
  });

  test('P2-12e a newer install updates its entry and keeps the settings around it', () => {
    install('claude', '{ "mcpServers": { "aorg": { "command": "/old/aorg-server", "args": ["mcp"], "env": { "A": "b" } } } }');
    install('chatgpt', '[mcp_servers.aorg]\ncommand = "/old/aorg-server" # path\nargs = ["mcp"]\nstartup_timeout_sec = 30\n');
    assert.equal(run('connect').code, 0);
    const { aorg } = JSON.parse(read('claude')).mcpServers;
    assert.notEqual(aorg.command, '/old/aorg-server');
    assert.deepEqual(aorg.env, { A: 'b' });
    assert.match(read('chatgpt'), /aorg-server(\.exe)?["'] # path\nargs = \["mcp"\]\nstartup_timeout_sec = 30\n/);
  });
});
