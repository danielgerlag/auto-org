// The map app against the real MCP server: the page the server hands out, in a locked-down frame, fed only by its tools.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, afterEach, before, beforeEach, test } from 'node:test';
import { start } from '../../tools/map-app/test/harness.mjs';
import { connect, fixture, machine, root, until } from './harness.mjs';

const org = 'expenses';
let host, on, ai;
before(async () => { host = await start(); });
after(() => host?.close());
beforeEach(async () => { on = machine(); ai = await connect(on); });
afterEach(async () => { await ai.close(); await on.dispose(); });

async function openMap() {
  await ai.call('create_org', { org_id: org, source: fixture('expense-desk.aorg') });
  const result = await ai.client.callTool({ name: 'show_org', arguments: { org_id: org } });
  return host.open({ fake: { call: params => ai.client.callTool(params), details: () => result.structuredContent }, org, result, input: { org_id: org } });
}
const send = id => ai.call('send_work', { org_id: org, message: 'ExpenseClaim', payload: { claim_id: id, amount_usd: 300 } });

test('the server announces the map and hands out the committed page', async () => {
  const { tools } = await ai.client.listTools();
  const uri = tools.find(tool => tool.name === 'show_org')._meta.ui.resourceUri;
  assert.match(uri, /^ui:\/\/aorg\/map-[0-9a-f]{16}\.html$/);
  assert.deepEqual(tools.find(tool => tool.name === 'mission_read')._meta.ui.visibility, ['app']);
  assert.ok((await ai.client.listResources()).resources.some(resource => resource.uri === uri));
  const { contents: [page] } = await ai.client.readResource({ uri });
  assert.equal(page.mimeType, 'text/html;profile=mcp-app');
  assert.equal(page.text, readFileSync(join(root, 'src/maf/AutoOrg.Server/Desktop/map-app.html'), 'utf8'));
  assert.ok(ai.client.getServerCapabilities().extensions['io.modelcontextprotocol/ui']);
});

test('P1-15 and P1-16 a parked approval appears on the live map without a network request', async () => {
  const { app, page, appRequests, problems, log } = await openMap();
  await app.getByText('DRAFT').waitFor();
  await app.locator('.mc-node').nth(5).waitFor();
  assert.equal(await app.locator('.mc-node').count(), 6);
  await send('C1');
  await app.getByText('1 approval waiting').waitFor({ timeout: 3000 });
  await app.getByRole('button', { name: 'Open to approve' }).click();
  const link = await until('the link', async () => (await log()).links[0]);
  assert.match(link, /^http:\/\/localhost:\d+\/owner\/open\?ticket=.+approvals$/);
  assert.equal((await fetch(link.replace('localhost', '127.0.0.1'), { redirect: 'manual', headers: { Host: new URL(link).host } })).status, 302);
  assert.deepEqual(appRequests(), []);
  assert.deepEqual(problems, []);
  await page.close();
});

test('P3-07 opened without a conversation, the map lists the organizations and opens one', async () => {
  for (const id of [org, 'second']) await ai.call('create_org', { org_id: id, source: fixture('expense-desk.aorg') });
  const { app, page, problems } = await host.open({ org: null, fake: { call: params => ai.client.callTool(params) } });
  await app.getByText('Choose an organization').waitFor();
  assert.equal(await app.locator('.app-org').count(), 2);
  await app.locator('.app-org', { hasText: 'second' }).click();
  await app.getByText('DRAFT').waitFor();
  await app.locator('.mc-node').nth(5).waitFor();
  assert.equal(await app.locator('.mc-node').count(), 6);
  await app.getByRole('button', { name: 'All organizations' }).click();
  await app.locator('.app-org').nth(1).waitFor();
  assert.deepEqual(problems, []);
  await page.close();
});

test('the map recovers when the host restarts', async () => {
  const { app, page } = await openMap();
  await app.getByText('DRAFT').waitFor();
  await on.kill();
  await send('C1');
  await app.getByText('1 approval waiting').waitFor({ timeout: 20_000 });
  await page.close();
});

test('the map’s read tool can’t be pointed anywhere else', async () => {
  await ai.call('create_org', { org_id: org, source: fixture('expense-desk.aorg') });
  for (const path of ['/owner/api/items', '/desktop/orgs/expenses', '/v1/orgs/expenses', `/v1/orgs/${org}/../../owner/api/items`,
    'http://example.com/v1/orgs', '//example.com/v1/orgs', `/v1/orgs/${org}/files/x`, '/openapi.json'])
    await ai.call('mission_read', { path }, { fails: true });
});
