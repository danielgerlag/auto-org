// Build src/maf/AutoOrg.Server and (for --all) src/core/AutoOrg.Cli before node tests/mission/browser.mjs [--all].
// Requires Playwright with Chromium, and python3 with the autoorg-core dependencies.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import { resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const { chromium } = createRequire(import.meta.url)('playwright');
const root = fileURLToPath(new URL('../../', import.meta.url));
const host = '127.0.0.1';
const adminKey = 'mission-loopback-smoke-fixture-only';
const all = process.argv.includes('--all');
const extra = all
  ? ['map', 'state', 'inbox', 'flights', 'intelligence', 'assurance', 'fleet'] : [];

const python = `
from types import SimpleNamespace
import sys
from autoorg_core import OrgBindingsConfig, visualizer
ir = {"roles": [{"name": "Finance"}, {"name": "Audit"}],
      "verifications": [{"externalEmits": [{"externalName": "Client", "targetActor": "ExpenseActor", "msgType": "ExpenseClaim"}]}],
      "actors": [{"name": "ExpenseActor", "handlers": [
          {"allowedSources": ["Client"], "msgType": "ExpenseClaim"},
          {"allowedSources": ["Reviewer"], "msgType": "ReviewClaim"}]}],
      "messages": [{"name": "ExpenseClaim", "fields": [
          {"name": "claim_id", "typeName": "Id"}, {"name": "amount", "typeName": "Int"}]},
          {"name": "ReviewClaim", "fields": [{"name": "approved", "typeName": "Bool"}]}]}
engine = SimpleNamespace(bundle={"ir": ir}, ir=ir, bindings=OrgBindingsConfig(), on_signal=None,
                         actor_states={}, flight_log=[
    {"principal": "World:Client", "eventKind": "EXTERNAL_IN", "correlationId": "demo & review", "detail": "ExpenseClaim -> ExpenseActor"},
    {"principal": "ExpenseActor[1]", "eventKind": "ACTOR_TURN", "correlationId": "demo & review", "detail": "on ExpenseClaim from Client"}])
with visualizer.AutoOrgVisualizerServer(engine, host="${host}", port=0, allow_anonymous_loopback=True) as server:
    print(server.base_url, flush=True)
    for line in sys.stdin:
        if line.startswith("approvals "):
            count = int(line.split()[1])
            with server._lock:
                server._pending_approvals = {str(i): {
                    "requestId": str(i), "actorName": "ExpenseActor", "actorKey": f"claim-{i}",
                    "roleName": "Finance" if i % 2 else "Audit", "correlationId": f"run-{i}",
                    "actorStateSnapshot": {"amount": i, "currency": "USD"},
                } for i in range(count)}
            server.broadcast("approval_pending", {})
            continue
        amount = int(line)
        fields = {"amount": amount}
        engine.actor_states["ExpenseActor"] = {"live-key": SimpleNamespace(fields=fields)}
        if amount == 42:
            # Change the snapshot without sending its patch, then end the stream.
            with server._lock:
                for subscriber in server._subscribers.values():
                    subscriber.put_nowait("__CLOSE__")
        else:
            engine.on_signal("actor_state", "live-key",
                             {"actorName":"ExpenseActor", "key":"live-key", "state":fields})
`;

async function controlArgs() {
  // aorg-server requires a nonzero port.
  const socket = createServer().listen(0, host);
  await once(socket, 'listening');
  const { port } = socket.address();
  await new Promise(done => socket.close(done));
  return ['dotnet', resolve(root, 'src/maf/AutoOrg.Server/bin/Debug/net10.0/aorg-server.dll'),
    '--mode', 'api', '--ui', '--host', host, '--port', String(port), '--registry-dir', 'registry'];
}

async function largeMap(page) {
  await page.evaluate(async () => {
    const { render } = await import('/mission/explore.js');
    const kinds = ['external', 'actor', 'judge', 'tool', 'role', 'agent'];
    const nodes = Array.from({ length: 684 }, (_, i) => ({ id: `Node${i}`, kind: kinds[i % kinds.length] }));
    const domains = ['North', 'South'].map((name, i) => {
      const members = nodes.slice(i * 342, (i + 1) * 342);
      return { name, actors: members.filter(n => n.kind === 'actor').map(n => n.id),
        agents: members.filter(n => n.kind === 'agent').map(n => n.id) };
    });
    const edges = nodes.slice(1).map(({ id }, i) => ({ source: nodes[i].id, target: id, label: 'Forward' }));
    const flights = nodes.slice(1, 49).map(({ id }, i) => ({
      principal: id, eventKind: i === 12 ? 'ERROR' : 'ACTOR_TURN', detail: `on Forward from Node${i}`,
    }));
    const data = { topology: { nodes, edges, domains }, actorStates: {}, flights, pendingApprovals: [{ roleName: 'Node4' }] };
    const root = document.querySelector('#view');
    root.replaceChildren();
    await render({ root, page: 'map', signal: new AbortController().signal, params: new URLSearchParams(),
      org: { id: 'test' }, api: { info: { mode: 'visualizer' }, has: () => true, snapshot: async () => data } });
  });
  assert.equal(await page.locator('.mc-tile').count(), 6);
  assert.equal(await page.locator('.mc-node').count(), 0);
  await page.locator('.mc-groups path[d]').first().waitFor({ state: 'attached' });
  await page.getByRole('button', { name: 'Domain', exact: true }).click();
  await page.locator('.mc-tile').filter({ hasText: 'South' }).click();
  await page.locator('.mc-tile').filter({ hasText: 'Actors' }).click();
  assert.equal(await page.locator('.mc-catalog .mc-person').count(), 12);
  await page.getByLabel('Find a node').fill('Node679');
  await page.getByLabel('Find a node').press('Enter');
  await page.locator('.mc-hero').getByText('Node679').waitFor();
  assert.equal(await page.locator('.mc-focus .mc-person').count(), 3);
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('.mc-catalog .mc-person').count(), 12);

  await page.evaluate(async () => {
    const { render } = await import('/mission/explore.js');
    const nodes = Array.from({ length: 14 }, (_, i) => ({ id: `Stage${i}`, kind: 'actor' }));
    const flights = nodes.map(({ id }, i) => ({ principal: id, correlationId: 'run', eventKind: 'START',
      detail: i % 2 ? 'Long event detail. '.repeat(60) : '' }));
    nodes[2].kind = 'decision';
    nodes[3].kind = 'tool';
    Object.assign(flights[1], { eventKind: 'ACTOR_TURN', detail: 'on Start from Stage0' });
    Object.assign(flights[2], { principal: 'Decision:Stage2', eventKind: 'DECISION_EVAL' });
    Object.assign(flights[3], { principal: 'Tool:Stage3.send', eventKind: 'OUTBOX_IRREVERSIBLE_CALL' });
    const edges = [
      { source: 'Stage1', target: 'Stage2', label: 'decide' },
      { source: 'Stage1', target: 'Stage3', label: 'send' },
    ];
    const root = document.querySelector('#view');
    root.replaceChildren();
    await render({ root, page: 'map', signal: new AbortController().signal, params: new URLSearchParams('correlation=run'),
      org: { id: 'test' }, api: { info: { mode: 'visualizer' }, has: () => true,
        snapshot: async () => ({ topology: { nodes, edges }, actorStates: {}, flights }) } });
  });
  const canvas = page.locator('.mc-canvas');
  const position = () => canvas.evaluate(node => ({
    page: window.scrollY, canvas: node.getBoundingClientRect().top,
    first: node.querySelector('.mc-node').getBoundingClientRect().top, pan: node.scrollTop,
  }));
  await page.getByLabel('Playback speed').selectOption('4');
  const exportVideo = page.getByRole('button', { name: 'Export video' });
  await exportVideo.click();
  await page.getByRole('button', { name: 'Cancel export' }).click();
  await page.getByText('Export cancelled').waitFor();
  const downloading = page.waitForEvent('download');
  await exportVideo.click();
  const download = await downloading;
  assert.equal(download.suggestedFilename(), 'flight-replay.webm');
  assert.equal(await canvas.locator('.mc-node').count(), 1);
  const decoder = await page.context().browser().newPage();
  try {
    const bytes = await readFile(await download.path());
    const result = await decoder.evaluate(async base64 => {
      const video = document.createElement('video');
      video.muted = true;
      video.src = `data:video/webm;base64,${base64}`;
      const frame = document.createElement('canvas');
      frame.width = 1280;
      frame.height = 720;
      const ctx = frame.getContext('2d', { willReadFrequently: true });
      function bottomRowPixels() {
        ctx.drawImage(video, 0, 0);
        const pixels = ctx.getImageData(0, 540, 1280, 80).data;
        let bright = 0;
        for (let i = 0; i < pixels.length; i += 4) if (pixels[i] > 100) bright++;
        return bright;
      }
      const ended = new Promise((resolve, reject) => {
        video.onended = resolve;
        video.onerror = () => reject(new Error(video.error.message));
      });
      video.playbackRate = 2;
      await video.play();
      const first = bottomRowPixels();
      await ended;
      return [video.videoWidth, video.videoHeight, video.currentTime, first, bottomRowPixels()];
    }, bytes.toString('base64'));
    assert.deepEqual(result.slice(0, 2), [1280, 720]);
    assert.ok(result[2] >= 3 && result[2] < 6, result);
    assert.ok(result[4] > result[3] + 20, result);
  } finally { await decoder.close(); }
  const play = page.getByRole('button', { name: 'Play', exact: true });
  await play.scrollIntoViewIfNeeded();
  const initial = await position();
  await play.click();
  await page.locator('.mc-node').nth(11).waitFor({ state: 'attached' });
  assert.deepEqual(await position(), initial);
  assert.deepEqual(await canvas.locator('.mc-edge.inferred').evaluateAll(lines =>
    lines.map(line => getComputedStyle(line).strokeDasharray !== 'none' && line.getTotalLength() > 0)), [true, true]);
  await play.waitFor();
  assert.deepEqual(await position(), initial);
  const follow = page.getByRole('checkbox', { name: 'Follow active node' });
  await follow.scrollIntoViewIfNeeded();
  const beforeFollow = await position();
  await follow.check();
  await page.waitForFunction(() => document.querySelector('.mc-canvas').scrollTop > 0);
  assert.equal((await position()).page, beforeFollow.page);
  const frame = await canvas.boundingBox();
  const middle = frame.y + frame.height / 2;
  await page.mouse.move(frame.x + 8, middle);
  await page.mouse.down();
  await page.mouse.move(frame.x + 8, middle + 20);
  await page.mouse.up();
  assert.equal(await follow.isChecked(), false);
}

async function smoke(page, url, mode, upstream, stdin) {
  const admin = mode === 'Admin';
  const errors = [];
  let streams = 0;
  page.on('request', request => {
    if (request.url() === `${url}/api/stream`) streams++;
  });
  page.setDefaultTimeout(10000);
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  page.on('response', response => {
    if (response.status() >= 400) errors.push(`${response.status()} ${response.url()}`);
  });
  page.on('requestfailed', request => errors.push(`${request.url()} ${request.failure().errorText}`));

  async function rendered(route) {
    await page.locator(`nav [data-page="${route}"][aria-current="page"]`).waitFor({ state: 'attached' });
    const state = mode === 'Gateway' || route === 'fleet' ? 'Polling' : 'Live';
    await page.locator(`#status[data-state="${state}"], #failure:not([hidden])`).waitFor({ state: 'attached' });
    assert.ok(await page.locator('#failure').isHidden(), await page.locator('#failure').textContent());
    assert.ok((await page.locator('#view').innerText()).trim(), `${route} is empty`);
    assert.deepEqual(errors, []);
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
    assert.ok(overflow <= 0, `${route} overflows by ${overflow}px at ${page.viewportSize().width}px`);
  }

  async function navigate(route) {
    if (await page.locator('#menu').isVisible()) await page.locator('#menu').click();
    await page.locator(`nav [data-page="${route}"]`).click();
    await rendered(route);
  }

  async function authorize(action) {
    const dialog = page.locator('#authorize');
    await dialog.waitFor();
    assert.equal(await dialog.locator('code').textContent(), `POST ${action}`);
    const input = dialog.locator('input');
    assert.equal(await input.inputValue(), '');
    await input.fill(adminKey);
    await dialog.getByRole('button', { name: 'Authorize' }).click();
  }

  let scale = { deployment: 'test', namespace: 'local', replicas: 2, resourceVersion: '1' };
  let scaleRequest;
  if (admin) {
    await page.route(`${url}/mission/discovery`, async route => {
      const response = await route.fetch();
      const info = await response.json();
      info.capabilities.push('scale');
      await route.fulfill({ response, json: info });
    });
    await page.route(`${url}/mission/scale`, route => {
      if (route.request().method() === 'POST') {
        scaleRequest = route.request().postDataJSON();
        scale = { ...scale, replicas: scaleRequest.replicas, resourceVersion: '2' };
      }
      return route.fulfill({ json: scale });
    });
  }

  try {
    if (mode === 'Gateway') {
      await page.goto(url);
      await rendered('fleet');
      const reached = page.locator('.metric').filter({ hasText: 'Reached' });
      assert.equal(await reached.locator('strong').innerText(), '1');
      await page.getByRole('row').filter({ hasText: new URL(upstream).host })
        .filter({ hasText: 'Level01ExpenseCheck' }).waitFor();
      return;
    }
    await page.goto(`${url}/mission/`);
    if (admin) {
      await page.waitForURL(`${url}/ui/login?mission=1`);
      await page.getByLabel('Admin API key').fill(adminKey);
      await page.getByRole('button', { name: 'Open UI' }).click();
      await page.waitForURL(target => target.origin === url && /^\/mission\/?$/.test(target.pathname));
    }
    const initial = mode === 'Python visualizer' ? 'map' : 'overview';
    await rendered(initial);
    // Neither this control plane nor the Python visualizer exposes the .NET-only replay endpoint.
    assert.ok(await page.locator('nav [data-page="whatif"]').isHidden());
    if (initial !== 'overview') await navigate('overview');
    await page.getByRole('heading', { name: /^Organizations · / }).waitFor();
    await navigate('orgs');
    await page.getByRole('heading', { name: 'Inventory' }).waitFor();
    await navigate('deploy');
    if (mode !== 'Python visualizer') {
      const source = await readFile(resolve(root, 'examples/learning-curve/01-hello-actor.aorg'), 'utf8');
      await page.getByLabel('New organization ID').fill('expense');
      await page.getByLabel('Candidate format').selectOption('aorgSource');
      await page.getByRole('textbox', { name: /^Candidate/ }).fill(source);
      await page.locator('nav [data-page="orgs"]').click();
      await page.locator('#decision[open]').waitFor();
      await page.keyboard.press('Escape');
      await page.waitForURL(/#deploy/);
      assert.equal(await page.getByRole('textbox', { name: /^Candidate/ }).inputValue(), source);
      await page.getByRole('button', { name: 'Deploy', exact: true }).click();
      await page.locator('#decision').getByText('Deploy', { exact: true }).click();
      if (admin) await authorize('/v1/orgs/expense/deploy');
      await rendered('orgs');
      await page.getByRole('heading', { name: 'Level01ExpenseCheck' }).waitFor();
      assert.equal(await page.locator('#org').inputValue(), 'expense');
      if (admin) {
        await page.getByRole('button', { name: 'Pause', exact: true }).click();
        await page.locator('#decision').getByRole('button', { name: 'Pause' }).click();
        await authorize('/v1/orgs/expense/pause');
        await page.getByRole('button', { name: 'Resume', exact: true }).waitFor();
      }
    } else {
      await page.getByText('This host does not support deployments.').waitFor();
    }
    await navigate('cluster');
    await page.getByRole('heading', { name: 'Ring members' }).waitFor();
    if (admin) {
      const desired = page.getByLabel('Desired replicas');
      const apply = page.getByRole('button', { name: 'Scale deployment' });
      await apply.click();
      await page.getByText('Choose a different replica count.').waitFor();
      await desired.fill('3');
      await apply.click();
      await page.locator('#decision').getByRole('button', { name: 'Scale deployment' }).click();
      await authorize('/mission/scale');
      await page.getByText('local/test · Desired replicas: 3').waitFor();
      assert.deepEqual(scaleRequest, { replicas: 3, resourceVersion: '1' });
      await apply.and(page.locator(':enabled')).waitFor();
      assert.equal(await desired.inputValue(), '3');
      await navigate('orgs');
      await page.getByRole('button', { name: 'Resume', exact: true }).waitFor();
      assert.equal(await page.locator('#org').inputValue(), 'expense');
      return;
    }
    for (const route of extra) await navigate(route);

    if (all) {
      await navigate('state');
      const filter = page.getByLabel('Search keys, fields and values');
      await filter.fill('live-key');
      const input = await filter.elementHandle();
      assert.equal(streams, 1, 'one shared stream across navigation');
      if (mode === 'Python visualizer') {
        stdin.write('25\n');
      } else {
        const response = await page.request.post(`${url}/v1/orgs/expense/ingress/ExpenseActor/ExpenseClaim`, {
          data: { sender: 'Employee', envelopeId: 'stream-check', correlationId: 'live-key',
            payload: { claim_id: 'live-key', amount_usd: 25 } },
        });
        assert.ok(response.ok(), await response.text());
      }
      const amount = value => page.locator('#view article pre').filter({ hasText: `"amount": ${value}` });
      await amount(25).waitFor({ timeout: 3000 });
      if (mode === 'Python visualizer') {
        stdin.write('42\n');
        await amount(42).waitFor({ timeout: 8000 });
        assert.equal(streams, 2, 'reconnected and recovered the missed update');
      }
      assert.ok(await input.evaluate(node => node.isConnected && node === document.activeElement));
      assert.equal(await filter.inputValue(), 'live-key');
      if (mode === 'Python visualizer') {
        await navigate('map');
        await page.locator('.mc-tile').filter({ hasText: 'Actors' }).click();
        await page.locator('.mc-catalog button').filter({ hasText: 'ExpenseActor' }).click();
        await page.locator('.mc-detail[open] + .mc-atlas').waitFor();
        const canvas = page.locator('.mc-canvas');
        await page.getByRole('slider', { name: 'Zoom' }).press('End');
        await canvas.evaluate(node => { node.scrollLeft = 0; node.scrollTop = 0; });
        const bounds = await canvas.boundingBox();
        await page.mouse.move(bounds.x + 180, bounds.y + 24);
        await page.mouse.down();
        await page.mouse.move(bounds.x + 50, bounds.y + 24);
        await page.mouse.up();
        assert.ok(await canvas.evaluate(node => node.scrollLeft > 100));
        await page.getByRole('button', { name: 'Fit', exact: true }).click();
        assert.ok(await canvas.evaluate(node => node.scrollWidth <= node.clientWidth + 1));
        await page.getByRole('button', { name: 'Recorded flights' }).click();
        await page.getByRole('searchbox', { name: 'Search recorded flights' }).fill('expenseactor');
        await page.getByRole('link', { name: /demo & review/ }).click();
        await page.locator('.mc-focus').getByText('Next event').waitFor();
        await page.locator('.mc-detail[open] + .mc-replay').waitFor();
        await page.getByLabel('Recorded flight network').waitFor();
        assert.equal(await page.locator('.mc-node').count(), 1);
        assert.equal(await page.locator('.mc-edge').count(), 0);
        await page.locator('.mc-steps button').nth(1).click();
        await page.locator('.mc-edge[data-step]').waitFor({ state: 'attached' });
        assert.equal(await page.locator('.mc-node').count(), 2);
        await page.locator('.mc-packet.recorded').waitFor({ state: 'attached' });
        await page.locator('.mc-packet.recorded').waitFor({ state: 'detached' });
        await page.locator('.mc-steps button').first().click();
        assert.equal(await page.locator('.mc-node').count(), 1);
        assert.equal(await page.locator('.mc-edge').count(), 0);
        await page.getByRole('link', { name: 'Return to live map' }).click();
        await page.getByRole('button', { name: 'Recorded flights' }).click();
        const turn = { envelopeId: 'one', correlationId: 'local', sender: 'Client', target: 'ExpenseActor',
          msgType: 'ExpenseClaim', payload: {} };
        await page.locator('.mc-recordings input[type=file]').setInputFiles({
          name: 'local.jsonl', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(turn)),
        });
        await page.locator('.mc-replay').getByText(/local.jsonl/).waitFor();
        await page.locator('.mc-edge[data-step]').waitFor({ state: 'attached' });
        assert.equal(await page.locator('.mc-node').count(), 2);
        await page.getByRole('button', { name: 'Return to live map' }).click();
        await rendered('map');
        const loaded = page.waitForResponse(`${url}/api/approvals/pending`);
        stdin.write('approvals 5000\n');
        await loaded;
        await page.locator('.mc-tile').filter({ hasText: 'Roles' }).click();
        await page.getByRole('link', { name: 'Review 2500 pending approvals for Finance' }).click();
        await rendered('inbox');
        const queue = page.locator('.approval-panel');
        await queue.getByText('5000', { exact: true }).waitFor();
        assert.equal(await queue.getByLabel('Approval role').inputValue(), 'Finance');
        await queue.getByText('1–25 of 2500').waitFor();
        await queue.getByLabel('Approval role').selectOption('');
        assert.equal(await queue.locator('.approval-choice').count(), 25);
        assert.equal(await queue.locator('pre').count(), 1);
        await queue.getByRole('button', { name: 'Next' }).click();
        await queue.getByText('26–50 of 5000').waitFor();
        await queue.getByLabel('Approval role').selectOption('Finance');
        await queue.getByLabel('Search approvals').fill('claim-4999');
        await queue.locator('.approval-review').getByText('claim-4999', { exact: true }).waitFor();
        await queue.getByRole('button', { name: 'Approve' }).click();
        await page.locator('#decision-detail').getByText(/Request 4999/).waitFor();
        await page.keyboard.press('Escape');
        await page.setViewportSize({ width: 375, height: 812 });
        await rendered('inbox');
        stdin.write('approvals 0\n');
        await queue.getByText('No approvals waiting for a decision.').waitFor();
      }
      if (mode === 'Control plane') {
        await navigate('orgs');
        for (const [action, label] of [['pause', 'Resume'], ['resume', 'Pause']]) {
          const response = await page.request.post(`${url}/v1/orgs/expense/${action}`, { data: {} });
          assert.ok(response.ok(), await response.text());
          await page.getByRole('button', { name: label, exact: true }).waitFor({ timeout: 3000 });
        }
      }
    }

    await page.setViewportSize({ width: 375, height: 812 });
    await page.locator('#search').click();
    await page.locator('#query').fill('Overview');
    await page.locator('#query').press('Enter');
    await rendered('overview');
    for (const route of ['orgs', 'deploy', 'cluster', ...extra]) await navigate(route);
    if (all && mode === 'Python visualizer') {
      await navigate('map');
      await page.getByRole('button', { name: 'Dispatch message' }).click();
      const sender = page.getByRole('combobox', { name: 'External sender' });
      await sender.selectOption('Reviewer');
      assert.equal(await page.getByLabel('Message type').inputValue(), 'ReviewClaim');
      await page.getByLabel('approved', { exact: true }).selectOption('false');
      await sender.selectOption('Client');
      assert.equal(await page.getByLabel('Target actor').inputValue(), 'ExpenseActor');
      assert.equal(await page.getByLabel('Message type').inputValue(), 'ExpenseClaim');
      const amount = page.getByLabel('amount', { exact: true });
      await amount.fill('10');
      await page.getByRole('button', { name: 'Edit JSON' }).click();
      assert.deepEqual(JSON.parse(await page.getByLabel('Payload JSON').inputValue()), { amount: 10 });
      await page.getByRole('button', { name: 'Use fields' }).click();
      await page.getByRole('button', { name: 'Review message' }).click();
      await page.locator('#decision pre').getByText(/"amount": 10/).waitFor();
      await page.getByRole('button', { name: 'Go back' }).click();
      assert.equal(await amount.inputValue(), '10');
      let sent;
      await page.route(`${url}/api/dispatch`, route => {
        sent = route.request().postDataJSON();
        return route.fulfill({ json: { ok: true, correlationId: sent.correlationId } });
      });
      await page.getByRole('button', { name: 'Review message' }).click();
      await page.getByRole('button', { name: 'Send message' }).click();
      await page.locator('.mc-composer [role=status]').getByText(/Accepted/).waitFor();
      assert.deepEqual(sent.payload, { claim_id: sent.correlationId, amount: 10 });
      await rendered('map');
      await page.setViewportSize({ width: 1440, height: 900 });
      await largeMap(page);
      await rendered('map');
    }
  } catch (error) {
    console.error(page.url(), errors, await page.locator('#view').innerText().catch(() => ''));
    throw error;
  }
}

async function run(browser, mode, upstream) {
  const [command, ...args] = mode === 'Gateway'
    ? ['dotnet', resolve(root, 'src/core/AutoOrg.Cli/bin/Debug/net10.0/aorg.dll'), 'ui', '--connect', upstream, '--port', '0']
    : mode === 'Python visualizer' ? ['python3', '-B', '-c', python] : await controlArgs();
  const cwd = await mkdtemp(resolve(root, '.mission-smoke-'));
  const env = { PATH: process.env.PATH, HOME: cwd, PYTHONPATH: resolve(root, 'src/python/autoorg-core') };
  if (mode === 'Admin') {
    await writeFile(resolve(cwd, 'server.toml'), `[server]\nadmin_api_key = "${adminKey}"\n`);
    args.push('--bindings', 'server.toml');
  }
  const child = spawn(command, args, { cwd, env });
  let log = '';
  child.stdout.on('data', data => { log += data; });
  child.stderr.on('data', data => { log += data; });
  const closed = new Promise(done => child.once('close', done));
  try {
    await once(child, 'spawn');
    for (let i = 0; i < 200 && child.exitCode === null; i++) {
      const url = log.match(/^(?:\s*Now listening on: )?(http:\/\/127\.0\.0\.1:\d+)(?:\/mission#fleet)?\r?$/m)?.[1];
      if (url) {
        const page = await browser.newPage();
        try {
          await smoke(page, url, mode, upstream, child.stdin);
        } finally {
          await page.close();
        }
        console.log(`${mode} passed`);
        if (all && mode === 'Control plane') await run(browser, 'Gateway', url);
        return;
      }
      await sleep(100);
    }
    throw new Error(`${command} did not start:\n${log}`);
  } finally {
    child.kill();
    await closed;
    await rm(cwd, { recursive: true, force: true });
  }
}

const browser = await chromium.launch();
try {
  await run(browser, 'Control plane');
  await run(browser, 'Python visualizer');
  if (all) await run(browser, 'Admin');
} finally {
  await browser.close();
}
