// Listening on a hosted server: one replica at a time, and only what is a person's own. And an organization that moves there keeps what it heard.
import assert from 'node:assert/strict';
import { after, afterEach, beforeEach, describe, test } from 'node:test';
import { eventService, tellingService } from './fakes.mjs';
import { closeBrowser, connect, fixture, machine, owner, sink, sleep, until } from './harness.mjs';
import { connectWith, database, hosted, signIn, visitor } from './hosted.mjs';

const source = fixture('watcher.aorg'), org = 'watcher', env = { AORG_EVENTS_INTERVAL_MS: '300' };
const postgres = await database();
const skip = postgres.missing ?? false;
after(async () => { await closeBrowser(); postgres.close?.(); });

let db, on, log, service, closers;
beforeEach(async () => {
  if (skip) return;
  [db, log, service, closers] = [await postgres.create(), await sink(), await eventService(), []];
});
afterEach(async () => {
  if (skip) return;
  for (const close of closers.reverse()) await close().catch(() => {});
  await on?.close();
  on = undefined;
  log.close();
  service.close();
  await db.drop();
});
const later = thing => { closers.push(() => thing.close()); return thing; };
const serve = async (options = {}) => on = await hosted(db, { outbound: [log.url, service.origin], env, ...options });
const noted = () => log.requests.map(r => JSON.parse(r.body).args.item_id);
const bindings = () => {
  const { names } = service;
  return `[tools.Log]\nbackend = "http"\nurl = "${log.url}"\n[events.new_item]\nurl = "${service.url}"\ntool = "${names.tool}"\nitems = "${names.list}"\nid = "${names.id}"\nmessage = "Noticed"\nsender = "Source"\nmap.item_id = "${names.id}"\nmap.title = "${names.title}"\n`;
};
const listening = async ai => (await ai.call('show_org', { org_id: org })).data.events?.[0]?.state === 'listening';

async function live(person = 'ana') {
  const ai = later(await connectWith(on, on.provider.issue(person))), user = later(await visitor(on, person));
  await ai.call('connect_tool', { name: 'Service', url: service.url });
  await ai.call('create_org', { org_id: org, source, bindings: bindings() });
  const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
  await user.enroll(proposal.data.consentUrl);
  await user.decide(proposal.data.consentUrl);
  await until('it to listen', () => listening(ai));
  return { ai, user };
}

describe('events in, on a server', { skip }, () => {
  test('E1-15 of two replicas one checks at a time, and the other goes on when it dies', async () => {
    await serve({ replicas: 2 });
    let running = 0, most = 0;
    let slow = 150;
    service.onRead = async () => { most = Math.max(most, ++running); await sleep(slow); running--; };
    await live();
    service.add('a', 'b');
    await until('both', () => noted().length === 2);
    await sleep(2_000);
    assert.equal(most, 1, "one replica checks at a time");
    assert.deepEqual(noted().sort(), ['a', 'b']);

    // Whoever is checking dies in the middle of it, so the lease has to run out before another one starts.
    await on.kill(1);
    slow = 2_000;
    await until('a check by the first one', () => running === 0);
    await until('its next check', () => running === 1);
    await on.kill(0);
    // The service counts a read when it answers it.
    await until('the answer nobody waits for', () => running === 0);
    slow = 150;
    const reads = service.reads.length;
    await on.start(1);
    await sleep(3_000);
    assert.equal(service.reads.length, reads, "one replica checks at a time");
    service.add('c');
    await until('the other one', () => noted().includes('c'), 30_000);
    await sleep(1_500);
    assert.deepEqual(noted().sort(), ['a', 'b', 'c']);
  });

  test('E1-30 two replicas together don’t ask more often than was approved, and forget a person’s last organization', async () => {
    // Each has more to check than it does at once, so it waits, and by then the other one may have done it.
    const many = 8, wait = 1_000;
    service.onRead = () => sleep(wait);
    await serve({ replicas: 2, env: { AORG_EVENTS_INTERVAL_MS: '60000' } });
    const ai = later(await connectWith(on, on.provider.issue('ana'))), user = later(await visitor(on, 'ana'));
    await ai.call('connect_tool', { name: 'Service', url: service.url });
    const [tool, one] = bindings().split('[events.new_item]\n');
    const all = Array.from({ length: many }, (_, i) => `[events.list_${i}]\n${one}with.number = ${i}\n`).join('');
    await ai.call('create_org', { org_id: org, source, bindings: tool + all });
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    await user.enroll(proposal.data.consentUrl);
    await user.decide(proposal.data.consentUrl);
    await until('each', () => new Set(service.reads.map(r => r.arguments.number)).size === many, 60_000);
    await sleep(5 * wait);
    assert.equal(service.reads.length, many, "replicas don't ask again before it is time: " + JSON.stringify(service.reads.map(r => r.arguments.number)));

    const kept = async () => (await db.query("SELECT name FROM autoorg_host_documents WHERE name LIKE 'events/%'")).length;
    assert.equal(await kept(), many);
    await user.decide((await ai.call('delete_org', { org_id: org })).data.consentUrl);
    await until('nothing to be kept of it', async () => await kept() === 0, 60_000);
  });

  test('E2-18 of two replicas one is told, and the other goes on where it was when that one dies', async () => {
    const telling = await tellingService();
    closers.push(async () => telling.close());
    await serve({ replicas: 2, outbound: [log.url, telling.origin] });
    const { names } = telling;
    const toml = `[tools.Log]\nbackend = "http"\nurl = "${log.url}"\n[events.told]\nurl = "${telling.url}"\nevent = "${names.event}"\nmessage = "Noticed"\nsender = "Source"\nmap.item_id = "data.${names.id}"\nmap.title = "data.${names.title}"\n`;
    const ai = later(await connectWith(on, on.provider.issue('ana'))), user = later(await visitor(on, 'ana'));
    await ai.call('connect_tool', { name: 'Service', url: telling.url });
    await ai.call('create_org', { org_id: org, source, bindings: toml });
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    await user.enroll(proposal.data.consentUrl);
    await user.decide(proposal.data.consentUrl);
    await until('it to listen', () => listening(ai));
    let most = 0;
    const watching = setInterval(() => most = Math.max(most, telling.streams.size), 20);
    telling.tell('a');
    await until('it', () => noted().length === 1);
    await sleep(2_000);

    await on.kill(0);
    await sleep(300);
    telling.tell('b');
    await until('the next one', () => noted().length === 2, 40_000);
    await on.start(0);
    await on.kill(1);
    telling.tell('c');
    await until('the last one', () => noted().length === 3, 40_000);
    await sleep(1_000);
    clearInterval(watching);
    assert.equal(most, 1, "one replica is told at a time");
    assert.deepEqual(noted(), ['a', 'b', 'c'], "one replica is told at a time");
  });

  test('E2-26 an event that is too large to be told on a shared server is asked for, or the reason is shown', async () => {
    const telling = await tellingService();
    closers.push(async () => telling.close());
    await serve({ outbound: [log.url, telling.origin] });
    const { names } = telling;
    const toml = `[tools.Log]\nbackend = "http"\nurl = "${log.url}"\n[events.told]\nurl = "${telling.url}"\nevent = "${names.event}"\nmessage = "Noticed"\nsender = "Source"\nmap.item_id = "data.${names.id}"\nmap.title = "data.${names.title}"\n`;
    const ai = later(await connectWith(on, on.provider.issue('ana'))), user = later(await visitor(on, 'ana'));
    await ai.call('connect_tool', { name: 'Service', url: telling.url });
    await ai.call('create_org', { org_id: org, source, bindings: toml });
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    await user.enroll(proposal.data.consentUrl);
    await user.decide(proposal.data.consentUrl);
    await until('it to listen', () => listening(ai));
    const large = { [names.id]: 'large', [names.title]: 'short', extra: 'x'.repeat(300_000) };
    telling.tell('large', { data: large });
    telling.tell('after');
    await until('both', () => noted().length === 2, 30_000);
    assert.deepEqual(noted().sort(), ['after', 'large']);

    telling.delivery = ['push'];
    telling.trouble.status = 503;
    telling.drop();
    await sleep(1_500);
    telling.trouble = {};
    telling.tell('large-again', { data: { ...large, [names.id]: 'large-again' } });
    await until('the reason', async () => {
      assert.ok(!noted().includes('large-again'), "one event can't fill a shared server's memory");
      return /an event of more than 256 KB/.test((await ai.call('show_org', { org_id: org })).data.events[0].problem);
    }, 30_000);
  });

  test('another person sees and stops nothing of it, and a program can’t be listened to', async () => {
    await serve();
    const { ai, user } = await live();
    const ben = later(await connectWith(on, on.provider.issue('ben'))), cookie = await signIn(on, 'ben');
    assert.doesNotMatch(JSON.stringify(await ben.call('list_orgs')), /watcher/);
    for (const action of ['pause', 'resume', 'check'])
      assert.equal((await on.http('POST', `/desktop/orgs/${org}/events/new_item/${action}`, {}, { cookie, origin: on.origin })).status, 404, action);
    assert.equal((await ai.call('show_org', { org_id: org })).data.events[0].state, 'listening');
    await user.page.goto(`${on.origin}/owner/connections`);
    await user.page.getByRole('button', { name: 'Pause' }).click();
    await user.page.getByRole('button', { name: 'Start listening' }).click();
    await user.page.getByRole('status').getByText('Watcher listens again.').waitFor();
    const program = bindings().replace(/^url = .*mcp"$/m, 'command = "node"');
    assert.match((await ben.call('create_org', { org_id: 'mine', source, bindings: program }, { fails: true })).text, /\[events\.new_item\] runs a program\. This server doesn't run programs/);
    const inside = bindings().replace(service.url, 'https://169.254.169.254/mcp');
    assert.match((await ben.call('create_org', { org_id: 'mine', source, bindings: inside }, { fails: true })).text, /\[events\.new_item\]/);
  });

  test('E1-14 after a move only the server listens, and it doesn’t repeat what was heard before', async () => {
    await serve();
    const home = machine();
    Object.assign(home.env, env);
    closers.push(() => home.dispose());
    const ai = later(await connect(home)), user = later(await owner(home)), ana = later(await visitor(on, 'ana')), his = later(await connectWith(on, on.provider.issue('ana')));
    service.add('before');
    await ai.call('connect_tool', { name: 'Service', url: service.url });
    await ai.call('create_org', { org_id: org, source, bindings: bindings() });
    const proposal = await ai.call('propose_change', { org_id: org, go_live: true });
    await user.enroll(proposal.data.consentUrl);
    await user.decide(proposal.data.consentUrl);
    await until('it to listen', () => listening(ai));
    service.add('heard-at-home');
    await until('it', () => noted().length === 1);

    await ana.open(`${on.origin}/owner/setup`);
    await ana.page.goto(`${on.origin}/owner/login?fresh=1&next=/owner/setup`);
    await ana.page.getByRole('link', { name: 'Sign in as ana' }).click();
    await ana.page.getByRole('button', { name: 'Create passkey' }).click();
    await ana.page.getByRole('heading', { name: 'Passkey ready' }).waitFor();
    await his.call('connect_tool', { name: 'Service', url: service.url });
    const move = () => ai.call('move_org', { org_id: org, to: on.origin }, { fails: null });
    await user.page.goto((await move()).data.connectionsUrl);
    await user.page.getByRole('button', { name: 'Sign in', exact: true }).click();
    await user.page.getByRole('link', { name: 'Sign in as ana' }).click();
    await user.page.getByText('The tool is connected.').waitFor();
    await user.decide((await move()).data.consentUrl);
    const url = await until('the offer', async () => (await move()).text.match(/http:\/\/localhost:\d+\/owner\/proposals\/p_\w+/)?.[0], 40_000);
    await sleep(1_000);
    const reads = service.reads.length;
    service.add('during-the-move');
    await sleep(1_500);
    assert.equal(service.reads.length, reads, 'nobody listens while it moves');
    const { points } = (await ana.http('GET', new URL(url).pathname.replace('/owner/', '/owner/api/'))).json;
    assert.ok(points.some(p => p.text.includes('without asking you, and sends each new item to Desk')));

    await ana.decide(url);
    await until('what appeared meanwhile', () => noted().includes('during-the-move'), 40_000);
    await sleep(1_500);
    assert.deepEqual(noted(), ['heard-at-home', 'during-the-move']);
  });
});
