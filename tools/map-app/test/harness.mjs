// Runs the built map-app.html in a sandboxed, default-deny frame inside a real MCP Apps host, against recorded server data.
import { readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { once } from 'node:events';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';
import { chromium } from 'playwright';

const built = new URL('../../../src/maf/AutoOrg.Server/Desktop/map-app.html', import.meta.url);
const recorded = JSON.parse(await readFile(new URL('fixtures.json', import.meta.url), 'utf8'));
const csp = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'";

export const missionUrl = 'http://localhost:4711/owner/open?ticket=t-mission&next=%2Fmission%2F%23map';
export const approvalsUrl = 'http://localhost:4711/owner/open?ticket=t-approve&next=%2Fowner%2Fapprovals';

// Answers mission_read and show_org the way the MCP server does.
export class FakeServer {
  data = structuredClone(recorded);
  current = { 'expense-desk': 'idle', 'deal-desk': 'idle', 'agent-desk': 'idle' };
  mode = 'draft';
  failing = false;
  links = { missionUrl, approvalsUrl };
  delay = 0;
  reads = [];
  polling = 0;
  overlapped = false;

  state(id) { return this.data.states[id]?.[this.current[id]]; }

  details(id) {
    const { topology } = this.state(id);
    return { orgId: id, title: topology.topology.orgName, mode: this.mode, status: topology.status,
      summary: '', ...this.links };
  }

  answer(path) {
    const url = new URL(path, 'http://server');
    if (url.pathname === '/mission/discovery') return this.data.discovery;
    if (url.pathname === '/v1/orgs') return this.data.orgs;
    const [, id, resource] = /^\/(?:api|v1)\/orgs\/([^/]+)\/(.+)$/.exec(url.pathname) ?? [];
    const state = this.state(id);
    if (!state) return;
    if (resource === 'flights') return this.data.flights.filter(row => row.correlationId === url.searchParams.get('correlationId'));
    return { topology: state.topology, telemetry: state.telemetry, correlations: this.data.correlations,
      'role-tasks/pending': state.pending }[resource];
  }

  async call({ name, arguments: input }) {
    if (this.failing) throw new Error('Host is not running');
    if (name === 'show_org') return { content: [], structuredContent: this.details(input.org_id) };
    if (name !== 'mission_read') return { isError: true, content: [{ type: 'text', text: `Unknown tool ${name}` }] };
    this.reads.push(input.path);
    const poll = input.path.endsWith('/topology');
    if (poll && this.polling++) this.overlapped = true;
    if (this.delay) await sleep(this.delay);
    if (poll) this.polling--;
    const body = this.answer(input.path);
    return { content: [], structuredContent: body ? { status: 200, body } : { status: 404, body: { error: 'Not found' } } };
  }
}

async function serve() {
  const bundle = await build({
    entryPoints: [fileURLToPath(new URL('host.js', import.meta.url))], bundle: true, write: false, format: 'iife', logLevel: 'warning',
  });
  const html = await readFile(built);
  const server = createServer((request, response) => {
    if (request.url === '/app') {
      response.writeHead(200, { 'Content-Type': 'text/html', 'Content-Security-Policy': csp });
      return response.end(html);
    }
    if (request.url === '/host.js') return response.end(bundle.outputFiles[0].text);
    response.writeHead(200, { 'Content-Type': 'text/html' });
    response.end(`<!doctype html><link rel="icon" href="data:,"><style>body{margin:0}iframe{display:block;border:0;width:100%;height:600px}</style>
      <iframe sandbox="allow-scripts"></iframe><script src="/host.js"></script>`);
  }).listen(0, '127.0.0.1');
  await once(server, 'listening');
  return { server, url: `http://127.0.0.1:${server.address().port}/` };
}

export async function start() {
  const { server, url } = await serve();
  const browser = await chromium.launch();
  return {
    async open({ fake = new FakeServer(), org = 'expense-desk', width = 720, height = 640, theme = 'dark', context = {}, result, input, reducedMotion } = {}) {
      const page = await browser.newPage({ viewport: { width, height }, reducedMotion });
      const requests = [], problems = [];
      page.on('request', request => requests.push(request.url()));
      page.on('console', message => { if (['error', 'warning'].includes(message.type())) problems.push(message.text()); });
      page.on('pageerror', error => problems.push(String(error)));
      await page.exposeFunction('callTool', params => fake.call(params));
      await page.goto(url);
      const before = requests.length;
      await page.evaluate(options => window.host.start(options), {
        context: { theme, displayMode: 'inline', availableDisplayModes: ['inline', 'fullscreen'], ...context },
        input: input ?? (org ? { org_id: org } : undefined),
        result: result ?? (org ? { content: [], structuredContent: fake.details(org) } : undefined),
      });
      return {
        page, fake, problems, app: page.frameLocator('iframe'),
        frame: () => page.frames().find(frame => frame !== page.mainFrame()),
        appRequests: () => requests.slice(before).filter(address => address !== `${url}app`),
        host: change => page.evaluate(value => window.host.context(value), change),
        log: () => page.evaluate(() => window.host.log),
      };
    },
    async close() {
      await browser.close();
      server.close();
    },
  };
}
