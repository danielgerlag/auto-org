import assert from 'node:assert/strict';
import test, { after, before } from 'node:test';
import { FakeServer, approvalsUrl, missionUrl, start } from './harness.mjs';

let host;
before(async () => { host = await start(); });
after(() => host?.close());

async function open(t, options) {
  const session = await host.open(options);
  t.after(() => session.page.close());
  return session;
}
const node = (app, name) => app.locator('.mc-node').filter({ hasText: name });
const named = (app, name, role = 'button') => app.getByRole(role, { name, exact: true });
async function until(check, message, timeout = 5000) {
  const end = Date.now() + timeout;
  while (!await check()) {
    assert.ok(Date.now() < end, message);
    await new Promise(done => setTimeout(done, 25));
  }
}

test('P1-15: renders in a sandbox with no requests, no console errors and no markup from names', async t => {
  const fake = new FakeServer();
  const markup = '<img src=x onerror="window.pwned=1"><script>window.pwned=1</script>';
  for (const { topology: snapshot } of Object.values(fake.data.states['expense-desk'])) {
    snapshot.topology.orgName = `Org ${markup}`;
    for (const item of snapshot.topology.nodes) {
      item.label = `<b>${item.id}</b>${markup}`;
      item.subtitle = `<i>${item.id}</i>`;
    }
  }
  fake.current['expense-desk'] = 'parked';
  const { app, frame, appRequests, problems } = await open(t, { fake });
  await app.getByRole('heading', { level: 1 }).getByText(`Org ${markup}`).waitFor();
  await app.locator('.mc-node').nth(5).waitFor();
  assert.equal(await app.locator('.mc-node').count(), 6);
  await node(app, '<b>FinanceLead').click();
  await app.locator('.mc-inspector h2').getByText(`<b>FinanceLead</b>${markup}`).waitFor();
  await named(app, 'Type').click();
  await app.locator('.mc-tile').first().click();
  assert.deepEqual(await frame().evaluate(() => ({
    pwned: window.pwned, origin: window.origin, injected: document.querySelectorAll('body :is(img, b:not(.mc-count b), i:not(.mc-history i)), #app script').length,
  })), { pwned: undefined, origin: 'null', injected: 0 });
  assert.deepEqual(appRequests(), []);
  assert.deepEqual(problems, []);
  // The frame really is locked down, so the checks above mean something.
  await assert.rejects(frame().evaluate(() => fetch('data:,x')));
});

test('P1-16: new work shows within 3 seconds and keeps the selected node', async t => {
  const { app, fake } = await open(t);
  await node(app, 'ExpenseGateActor').click();
  await app.locator('.mc-inspector').getByText('0 events').waitFor();
  assert.equal(await named(app, 'Open to approve').count(), 0);
  const changed = Date.now();
  fake.current['expense-desk'] = 'parked';
  await app.locator('.mc-packet').first().waitFor({ state: 'attached', timeout: 3000 });
  await app.getByText('1 approval waiting').waitFor({ timeout: 3000 });
  await app.locator('.mc-approvals').getByText('1 pending').waitFor({ timeout: 3000 });
  assert.ok(Date.now() - changed < 3000);
  assert.equal(await node(app, 'ExpenseGateActor').getAttribute('aria-pressed'), 'true');
  await app.locator('.mc-inspector').getByText('3 events').waitFor();
});

test('a slow server never gets overlapping polls, and a map nobody sees stops polling', async t => {
  const { app, fake, page, frame } = await open(t);
  fake.delay = 2000;
  await app.locator('.mc-node').first().waitFor();
  await page.waitForTimeout(5000);
  assert.equal(fake.overlapped, false);
  fake.delay = 0;
  const scroll = offscreen => page.evaluate(value => { document.body.style.paddingTop = value ? '3000px' : ''; }, offscreen);
  const hide = hidden => frame().evaluate(value => {
    Object.defineProperty(document, 'hidden', { value, configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
  }, hidden);
  for (const [name, pause] of [['offscreen', scroll], ['hidden', hide]]) {
    await pause(true);
    await page.waitForTimeout(name === 'offscreen' ? 2500 : 500);
    const paused = fake.reads.length;
    await page.waitForTimeout(2500);
    assert.equal(fake.reads.length, paused, `an ${name} map still polls`);
    await pause(false);
    await until(() => fake.reads.length > paused, `polling did not resume after ${name}`, 1000);
  }
});

test('errors show reconnecting, then disconnected, and recovery updates the map', async t => {
  const { app, fake, problems } = await open(t);
  await app.locator('.mc-node').first().waitFor();
  fake.failing = true;
  const notice = app.locator('.app-notice');
  await notice.getByText('Reconnecting to AutoOrg').waitFor({ timeout: 4000 });
  assert.equal(await app.locator('.mc-node').count(), 6);
  await notice.getByText('Disconnected from AutoOrg').waitFor({ timeout: 15000 });
  await notice.getByText('This is how it looked at').waitFor();
  fake.failing = false;
  fake.current['expense-desk'] = 'parked';
  await named(app, 'Retry now').click();
  await app.getByText('1 approval waiting').waitFor({ timeout: 3000 });
  await notice.waitFor({ state: 'hidden' });
  assert.deepEqual(problems, []);
});

test('starts while the server is down and appears when it answers', async t => {
  const fake = new FakeServer();
  fake.failing = true;
  const { app } = await open(t, { fake, result: { content: [], structuredContent: fake.details('expense-desk') } });
  await app.getByText('The map appears here when AutoOrg answers.').waitFor();
  fake.failing = false;
  await app.locator('.mc-node').first().waitFor();
});

test('a changed structure renders again from scratch', async t => {
  const { app, fake } = await open(t);
  await app.locator('.mc-node').first().waitFor();
  const { topology } = fake.state('expense-desk').topology;
  topology.nodes.push({ id: 'Auditor', label: 'Auditor', kind: 'role', subtitle: 'Role' });
  topology.edges.push({ source: 'ExpenseGateActor', target: 'Auditor', label: 'assign Review' });
  await node(app, 'Auditor').waitFor({ timeout: 3000 });
  assert.equal(await app.locator('.mc-node').count(), 7);
});

test('launching without an organization lets the user choose one', async t => {
  const { app, fake, log, appRequests } = await open(t, { org: null });
  await app.getByRole('heading', { name: 'Choose an organization' }).waitFor();
  assert.equal(await app.locator('.app-org').count(), 3);
  assert.equal(await named(app, 'Open Mission Control').count(), 0);
  await app.locator('.app-org').filter({ hasText: 'deal-desk' }).click();
  await node(app, 'DealDeskActor').waitFor();
  await named(app, 'Open Mission Control').waitFor();
  await app.getByText('DRAFT').waitFor();
  assert.ok((await log()).tools.some(call => call.name === 'show_org' && call.arguments.org_id === 'deal-desk'));
  await named(app, 'All organizations').click();
  fake.data.orgs.orgs = [];
  await app.getByText('There are no organizations yet').waitFor();
  assert.deepEqual(appRequests(), []);
});

test('a deleted organization says so and offers the others', async t => {
  const { app, fake } = await open(t);
  await app.locator('.mc-node').first().waitFor();
  delete fake.data.states['expense-desk'];
  fake.details = () => ({});
  await app.getByText('This organization was not found.').waitFor();
  await named(app, 'All organizations').click();
  await app.locator('.app-org').first().waitFor();
  await app.locator('.app-notice').waitFor({ state: 'hidden' });
});

test('links leave through the host, and links stay hidden until they are known', async t => {
  const fake = new FakeServer();
  fake.current['expense-desk'] = 'parked';
  const { app, log } = await open(t, { fake });
  const opened = async count => {
    await until(async () => (await log()).links.length === count, `expected ${count} opened links`);
    return (await log()).links.at(-1);
  };
  await named(app, 'Open to approve').click();
  assert.equal(await opened(1), approvalsUrl);
  await named(app, 'Open Mission Control').click();
  assert.equal(await opened(2), missionUrl);
  await node(app, 'ExpenseGateActor').click();
  await app.getByRole('link', { name: /^State/ }).click();
  const state = new URL(await opened(3));
  assert.equal(state.searchParams.get('ticket'), 't-mission');
  assert.equal(state.searchParams.get('next'), '/mission/#state?org=expense-desk&actor=ExpenseGateActor');
  await app.locator('.mc-approvals').click();
  assert.equal(new URL(await opened(4)).searchParams.get('next'), '/mission/#inbox?org=expense-desk&role=FinanceLead');
  assert.deepEqual([...new Set((await log()).tools.map(call => call.name))].sort(), ['mission_read', 'show_org']);

  const unlinked = new FakeServer();
  unlinked.links = {};
  unlinked.current['expense-desk'] = 'parked';
  const second = await open(t, { fake: unlinked });
  await second.app.getByText('1 approval waiting').waitFor();
  assert.equal(await named(second.app, 'Open to approve').count(), 0);
  assert.equal(await named(second.app, 'Open Mission Control').count(), 0);
  await second.app.locator('.mc-approvals').click();
  await second.app.getByText('Open Mission Control in your browser to see this.').waitFor();
});

test('a recorded flight replays in the app without local file features', async t => {
  const fake = new FakeServer();
  fake.current['expense-desk'] = 'parked';
  const { app, problems } = await open(t, { fake });
  await named(app, 'Recorded flights').click();
  assert.equal(await app.locator('input[type=file]').count(), 0);
  await app.getByRole('link', { name: /claim-1002/ }).click();
  await app.locator('.mc-replay').waitFor();
  assert.equal(await app.getByText(/Export video|Video export/).count(), 0);
  await app.getByLabel('Playback speed').selectOption('4');
  await named(app, 'Play').click();
  await app.getByText('7 / 7').waitFor();
  await named(app, 'Return to live map', 'link').click();
  await named(app, 'Recorded flights').waitFor();
  assert.deepEqual(problems, []);
});

test('mode and paused state follow the server', async t => {
  const { app, fake } = await open(t);
  await app.getByText('DRAFT').waitFor();
  await app.getByText('Tools are simulated').waitFor();
  fake.mode = 'live';
  Object.assign(fake.state('expense-desk').topology, { status: 'paused', generation: 2 });
  await app.getByText('Paused', { exact: true }).waitFor();
  await app.getByText('LIVE', { exact: true }).waitFor();
  await app.getByText('Tools are simulated').waitFor({ state: 'hidden' });
});

test('follows the host theme and style variables', async t => {
  const { app, frame, host: change } = await open(t, { theme: 'light' });
  await app.locator('.mc-node').first().waitFor();
  const colors = () => frame().evaluate(() => {
    const { backgroundColor, color, colorScheme } = getComputedStyle(document.body);
    return [backgroundColor, color, colorScheme];
  });
  assert.deepEqual(await colors(), ['rgb(255, 255, 255)', 'rgb(21, 32, 51)', 'light']);
  await change({ theme: 'dark' });
  await until(async () => (await colors())[2] === 'dark', 'theme did not change');
  assert.deepEqual(await colors(), ['rgb(12, 16, 22)', 'rgb(238, 244, 251)', 'dark']);
  await change({ styles: { variables: { '--color-background-primary': '#30302e', '--color-text-primary': '#faf9f5' } } });
  await until(async () => (await colors())[0] === 'rgb(48, 48, 46)', 'host background was not used');
  assert.equal((await colors())[1], 'rgb(250, 249, 245)');
});

test('fits a narrow inline frame and full screen without page overflow', async t => {
  const fake = new FakeServer();
  fake.current['expense-desk'] = 'parked';
  const { app, frame, page, log, host: change } = await open(t, { fake, width: 380, height: 800, context: { containerDimensions: { maxHeight: 700, width: 380 } } });
  const fits = async view => {
    const [content, width] = await frame().evaluate(() => [document.documentElement.scrollWidth, innerWidth]);
    assert.ok(content <= width, `${view} is ${content}px wide in ${width}px`);
  };
  await app.locator('.mc-node').first().waitFor();
  await fits('the map');
  await node(app, 'ExpenseGateActor').click();
  await fits('a selected node');
  await named(app, 'Type').click();
  await app.locator('.mc-tile').first().waitFor();
  await fits('the grouped view');
  await named(app, 'Recorded flights').click();
  await app.getByRole('link', { name: /claim-1002/ }).click();
  await app.locator('.mc-replay').waitFor();
  await fits('a replay');
  const { sizes } = await log();
  assert.ok(sizes.length && Math.max(...sizes) <= 700, `reported ${sizes}`);

  await named(app, 'Return to live map', 'link').click();
  await app.locator('.mc-stage').waitFor();
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.addStyleTag({ content: 'iframe { height: 100vh !important }' });
  await named(app, 'Full screen').click();
  await named(app, 'Exit full screen').waitFor();
  assert.deepEqual((await log()).modes, ['fullscreen']);
  await until(async () => (await app.locator('.mc-canvas').boundingBox())?.width === 1280, 'the map does not fill the width');
  const box = await app.locator('.mc-canvas').boundingBox();
  assert.ok(box.height > 450, `the full screen map is ${box.height}px high`);
  await fits('full screen');
  await change({ availableDisplayModes: ['fullscreen'] });
  await named(app, 'Exit full screen').waitFor({ state: 'hidden' });
});

test('works by keyboard and respects reduced motion', async t => {
  const { app, fake } = await open(t, { reducedMotion: 'reduce' });
  await node(app, 'Employee').focus();
  await node(app, 'Employee').press('Enter');
  await app.locator('.mc-inspector h2').getByText('Employee').waitFor();
  await app.locator('.mc-atlas').press('Escape');
  await app.locator('.mc-inspector').waitFor({ state: 'hidden' });
  fake.current['expense-desk'] = 'parked';
  await app.getByText('1 approval waiting').waitFor();
  assert.equal(await app.locator('.mc-packet').count(), 0);
});
