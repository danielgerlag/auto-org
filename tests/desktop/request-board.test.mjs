// docs/ai-apps/tutorial.md, step by step, with the files it uses: another app starts work, a person decides, and an AI app is told.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, afterEach, beforeEach, test } from 'node:test';
import { followOverStdio } from './follower.mjs';
import { browserFor, call, closeBrowser, connect, machine, owner, root, sleep, until } from './harness.mjs';
import { freePort } from './hosted.mjs';

const example = join(root, 'examples/RequestBoard'), read = file => readFileSync(join(example, file), 'utf8').replaceAll('\r\n', '\n');
let closers;
after(closeBrowser);
beforeEach(() => { closers = []; });
afterEach(async () => { for (const close of closers.reverse()) await close(); });

/** The board as the tutorial starts it, with its page open. */
async function openBoard() {
  const port = await freePort(), url = `http://127.0.0.1:${port}`;
  let child;
  const self = {
    url,
    async start() {
      child = spawn(process.platform === 'win32' ? 'python' : 'python3', [join(example, 'board.py')], { env: { ...process.env, PORT: String(port), PYTHONDONTWRITEBYTECODE: '1' }, stdio: 'ignore' });
      await until('the board', () => call(url).then(reply => reply.ok, () => false));
    },
    stop: () => new Promise(done => { if (child.exitCode !== null || child.signalCode) return done(); child.on('exit', done); child.kill(); }),
  };
  closers.push(self.stop);
  await self.start();
  const context = await (await browserFor()).newContext(), page = await context.newPage(), problems = [];
  closers.push(() => context.close());
  page.on('pageerror', error => problems.push(String(error)));
  await page.goto(url);
  return Object.assign(self, {
    page, problems,
    async ask(what, cost) {
      await page.getByLabel('What you need').fill(what);
      await page.getByLabel('Cost in dollars').fill(String(cost));
      await page.getByRole('button', { name: 'Ask' }).click();
      await self.shows(what, 'waiting|approved');
    },
    shows: (what, status) => page.locator('li', { hasText: what }).getByText(new RegExp(`^(${status})$`)).waitFor({ timeout: 30_000 }),
    status: what => page.locator('li', { hasText: what }).locator('span').last().innerText(),
  });
}

test('the tutorial: requests on another app’s board are handled with every AI app closed, and an AI app hears the answers', async () => {
  const board = await openBoard(), on = machine(), user = await owner(on);
  closers.push(() => on.dispose(), user.close);
  const at = text => text.replaceAll('http://127.0.0.1:4100', board.url);

  // 2. Build it. The AI app connects the board and creates the organization from the two files.
  let ai = await connect(on);
  const found = await ai.call('connect_tool', { name: 'Board', url: `${board.url}/mcp` });
  assert.match(found.text, /It tells about these by itself, which is the best way: request\.made/);
  await ai.call('create_org', { org_id: 'requests', source: read('requests.aorg'), bindings: at(read('bindings.toml')) });
  assert.match((await ai.call('show_org', { org_id: 'requests' })).text, /sent out nothing in the last day/);
  await board.ask('Desk lamp', 20);
  await sleep(2_500);
  assert.equal(await board.status('Desk lamp'), 'waiting', 'a draft doesn’t listen');

  // 3. Take it live.
  const { data } = await ai.call('propose_change', { org_id: 'requests', go_live: true });
  await user.enroll(data.consentUrl);
  await user.open(data.consentUrl);
  const shown = await user.page.locator('main').innerText();
  for (const part of ['request.made', 'answer_request', board.url.replace('http://', '')]) assert.ok(shown.includes(part), `the approval page shows ${part}`);
  await user.decide(data.consentUrl);
  await until('it to listen', async () => (await ai.call('show_org', { org_id: 'requests' })).data.events[0].state === 'listening');

  // 4. Close the AI app, and use the board.
  await ai.close();
  await board.ask('Notebook', 12);
  await board.shows('Notebook', 'approved');
  await board.ask('Office chair', 300);
  await until('the notification', () => on.notified().some(n => /RequestDesk is waiting for you to decide/.test(n.body)));
  assert.equal(await board.status('Office chair'), 'waiting');
  // aorg crashes meanwhile. The page says that the board has to stay open.
  await on.restart();

  // 5. Decide.
  const decide = async answer => {
    const { json } = await on.http('POST', '/owner/api/ticket', { next: '/owner/approvals' });
    await user.open(json.url);
    await user.page.locator('a.card').first().click();
    assert.match(await user.page.locator('main').innerText(), /Buy this\?/);
    await user.page.getByRole('button', { name: answer, exact: true }).click();
    await user.page.getByRole('heading', { name: 'Done' }).waitFor();
  };
  await decide('Approve');
  await board.shows('Office chair', 'approved');
  assert.equal(await board.status('Desk lamp'), 'waiting', 'what was there before it went live');

  // 6. An AI app comes back. One that follows events is told of the next answer; any other can ask.
  const app = followOverStdio(on);
  closers.push(app.close);
  const answers = await app.follow('requests.RequestAnswered');
  await board.ask('Second monitor', 400);
  await until('the task', async () => (await on.http('GET', '/owner/api/items')).json.tasks.length === 1);
  await decide('Reject');
  await board.shows('Second monitor', 'declined');
  await until('the event', () => answers.events.length === 1);
  const { request_id, ...said } = answers.events[0].data;
  assert.match(request_id, /^R-/);
  assert.deepEqual(said, { what: 'Second monitor', approved: false });
  ai = await connect(on);
  closers.push(ai.close);
  // Some apps show their model the text, others only the data.
  const back = await ai.call('show_org', { org_id: 'requests' });
  assert.match(back.text, /"what":"Office chair","approved":true/);
  assert.deepEqual(back.data.sent.map(s => [s.message, JSON.parse(s.data).what, JSON.parse(s.data).approved]), [
    ['RequestAnswered', 'Notebook', true], ['RequestAnswered', 'Office chair', true], ['RequestAnswered', 'Second monitor', false]]);

  // The board forgets when it restarts. The organization goes on with what comes next.
  await board.stop();
  await board.start();
  await board.ask('Whiteboard pens', 9);
  await board.shows('Whiteboard pens', 'approved');
  assert.deepEqual(board.problems, []);
});
