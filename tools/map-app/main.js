// Mission Control's map as an MCP App. It is read-only and reaches the server only through host tool calls.
import { App, applyDocumentTheme, applyHostStyleVariables } from '@modelcontextprotocol/ext-apps';
import { connect } from '../../src/mission-control/api.js';
import { render } from '../../src/mission-control/explore.js';
import { button, countLabel, el } from '../../src/mission-control/ui.js';

const pollMs = 1500, maxBackoffMs = 15000, requestMs = 10000, detailsMs = 60000, launchMs = 1500, compactWidth = 600;
// Everything else in discovery either writes or belongs to pages the app does not have.
const capabilities = new Set(['orgs', 'topology', 'roleTasks', 'state', 'flights', 'correlations', 'telemetry']);

const app = new App({ name: 'aorg-map', version: '1.0.0' }, { availableDisplayModes: ['inline', 'fullscreen'] });
const page = document.documentElement;

let api;
let org = null;             // The organization on screen: its id plus the show_org details known so far.
let picking = false;        // Launched without an organization, so the user chooses one.
let params = new URLSearchParams();
let mounted, update;        // The rendered view's AbortController and its update function.
let latest, applied = '';   // The last snapshot read, and the text of the last one drawn.
let compact = false, moveFocus = false;
let timer, busy = false, failures = 0, lastRead, intersecting = true, detailsRead = 0;

// ---- Frame ----

const title = el('h1'), mode = el('span', 'badge'), simulated = el('span', '', 'Tools are simulated');
const paused = el('span', 'badge app-paused', 'Paused');
const waiting = el('span', 'app-waiting');
waiting.setAttribute('role', 'status');
const approve = button('Open to approve', () => openLink(org.approvalsUrl), 'app-approve');
const mission = button('Open Mission Control', () => openLink(org.missionUrl));
const all = button('All organizations', () => choose());
const expand = button('', toggleFullscreen, 'app-expand');
const head = el('header', 'app-head', el('div', 'app-identity', title, mode, paused, el('small', 'app-facts', simulated, waiting)),
  el('div', 'app-actions', approve, mission, all, expand));
const notice = el('p', 'app-notice'), noticeText = el('span');
notice.setAttribute('role', 'status');
const retry = button('Retry now', () => wake());
notice.append(noticeText, retry);
const view = el('main', 'app-view', el('p', 'app-message', 'Loading the organization map…'));
view.tabIndex = -1;
document.querySelector('#app').append(head, notice, view);

const icons = {
  fullscreen: 'M9 4H4v5M15 4h5v5M9 20H4v-5M15 20h5v-5',
  inline: 'M4 9h5V4M20 9h-5V4M4 15h5v5M20 15h-5v5',
};
function icon(path) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  svg.classList.add('glyph');
  const line = document.createElementNS(svg.namespaceURI, 'path');
  line.setAttribute('d', path);
  svg.append(line);
  return svg;
}

function frame() {
  const status = latest?.snapshot.status ?? org?.status;
  const count = latest?.snapshot.pendingRoleTasks.length ?? 0;
  title.textContent = org ? org.title ?? latest?.snapshot.topology?.orgName ?? org.id : 'Choose an organization';
  title.title = title.textContent;
  mode.hidden = !['draft', 'live'].includes(org?.mode);
  mode.textContent = org?.mode === 'draft' ? 'DRAFT' : 'LIVE';
  mode.dataset.mode = org?.mode ?? '';
  mode.title = org?.mode === 'draft' ? 'Draft: tools are simulated, so nothing real happens.' : 'Live: tools act for real.';
  simulated.hidden = org?.mode !== 'draft';
  paused.hidden = status !== 'paused';
  paused.title = 'New work is not accepted while the organization is paused.';
  const label = count ? `${countLabel(count, 'approval')} waiting` : '';
  if (waiting.textContent !== label) waiting.textContent = label;
  waiting.hidden = !count;
  approve.hidden = !count || !org?.approvalsUrl;
  mission.hidden = !org?.missionUrl;
  all.hidden = !picking || !org;
}

let noticeTimer;
function notify(message, { sticky = false, retryable = false } = {}) {
  clearTimeout(noticeTimer);
  if (noticeText.textContent !== message) noticeText.textContent = message;
  notice.hidden = !message;
  retry.hidden = !retryable;
  notice.dataset.sticky = sticky;
  if (message && !sticky) noticeTimer = setTimeout(() => notify(''), 6000);
}

// ---- Host ----

function hostContext() {
  const host = app.getHostContext() ?? {};
  applyDocumentTheme(host.theme ?? (matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark'));
  if (host.styles?.variables) applyHostStyleVariables(host.styles.variables);
  const full = host.displayMode === 'fullscreen';
  const size = host.containerDimensions ?? {};
  page.dataset.fill = full || size.height > 0;
  page.style.setProperty('--app-max-height', `${Math.min(800, size.maxHeight || 800)}px`);
  const { top = 0, right = 0, bottom = 0, left = 0 } = host.safeAreaInsets ?? {};
  page.style.setProperty('--app-insets', [top, right, bottom, left].map(px => `${px}px`).join(' '));
  const next = full ? 'inline' : 'fullscreen';
  expand.hidden = !host.availableDisplayModes?.includes(next);
  if (expand.dataset.next !== next) {
    expand.dataset.next = next;
    expand.replaceChildren(icon(icons[next]));
    expand.title = full ? 'Exit full screen' : 'Full screen';
    expand.setAttribute('aria-label', expand.title);
  }
}

async function toggleFullscreen() {
  try {
    await app.requestDisplayMode({ mode: expand.dataset.next });
  } catch {
    notify('This app could not change the display size.');
  }
}

async function openLink(url) {
  try {
    const result = await app.openLink({ url });
    if (result?.isError) throw new Error('The host declined the link.');
    // A ticket in a link may work only once.
    readDetails();
  } catch {
    notify('This app could not open the link. Open Mission Control in your browser instead.');
  }
}

function navigate(hash) {
  const [name, query] = hash.replace(/^#\/?/, '').split(/\?(.*)/s);
  if (name === 'map') {
    params = new URLSearchParams(query);
    moveFocus = true;
    unmount();
    wake();
  } else if (org?.missionUrl) {
    const url = new URL(org.missionUrl);
    url.searchParams.set('next', `/mission/${hash}`);
    openLink(url.href);
  } else {
    notify('Open Mission Control in your browser to see this.');
  }
}

for (const type of ['click', 'auxclick']) document.addEventListener(type, event => {
  const href = event.target.closest?.('a')?.getAttribute('href');
  if (href == null) return;
  event.preventDefault();
  // Mission Control only links by hash, but appending to a link's href makes it absolute.
  const hash = href.indexOf('#');
  if (event.button < 2 && hash >= 0) navigate(href.slice(hash));
});

// ---- Data ----

async function transport(path, { method, signal }) {
  if (method !== 'GET') throw new Error('The map is read-only.');
  const result = await app.callServerTool({ name: 'mission_read', arguments: { path } }, { signal, timeout: requestMs });
  const { status, body } = result.structuredContent ?? {};
  if (result.isError || !Number.isInteger(status)) throw new Error('AutoOrg did not answer.');
  const data = path === '/mission/discovery' && Array.isArray(body?.capabilities)
    ? { ...body, capabilities: body.capabilities.filter(name => capabilities.has(name)) } : body;
  return {
    ok: status >= 200 && status < 300, status, statusText: '',
    text: async () => data === undefined ? '' : JSON.stringify(data),
  };
}

function adopt({ orgId, title, mode, status, missionUrl, approvalsUrl }) {
  org = { id: orgId, title, mode, status, missionUrl, approvalsUrl };
}

// Refreshes what only show_org knows: draft or live, and links that are still valid.
async function readDetails() {
  const current = org;
  detailsRead = Date.now();
  try {
    const result = await app.callServerTool({ name: 'show_org', arguments: { org_id: current.id } }, { timeout: requestMs });
    if (org?.id !== current.id || result.isError || result.structuredContent?.orgId !== current.id) return;
    adopt(result.structuredContent);
    frame();
  } catch {
    // The map itself does not depend on these details.
  }
}

function unmount() {
  mounted?.abort();
  mounted = update = undefined;
  applied = '';
}

function open(details) {
  unmount();
  latest = undefined;
  params = new URLSearchParams();
  adopt(details);
  view.replaceChildren(el('p', 'app-message', 'Loading the organization map…'));
  frame();
  readDetails();
  wake();
}

function choose() {
  unmount();
  picking = true;
  org = latest = null;
  view.replaceChildren(el('p', 'app-message', 'Loading organizations…'));
  moveFocus = document.hasFocus();
  frame();
  wake();
}

async function mount() {
  const controller = new AbortController(), root = el('div', 'app-map');
  const current = latest, route = params;
  compact = view.clientWidth < compactWidth;
  const next = await render({
    root, page: 'map', params, org: { id: org.id, name: org.title }, signal: controller.signal,
    api: { ...api, snapshot: async () => latest.snapshot, telemetry: async () => latest.telemetry },
    embedded: true, compact, navigate,
  });
  if (current !== latest || route !== params) return controller.abort();
  mounted = controller;
  update = next;
  view.replaceChildren(root);
  if (moveFocus) view.focus({ preventScroll: true });
  moveFocus = false;
}

async function readOrg() {
  const current = org, route = params;
  const [snapshot, telemetry] = await Promise.all([
    api.snapshot(current.id), api.has('telemetry') ? api.telemetry(current.id) : null,
  ]);
  if (org?.id !== current.id || params !== route) return;
  const before = latest?.snapshot;
  latest = { snapshot, telemetry };
  frame();
  if (Date.now() - detailsRead > detailsMs ||
      (before && (before.generation !== snapshot.generation || before.status !== snapshot.status))) readDetails();
  const text = JSON.stringify(latest);
  if (mounted && text === applied) return;
  if (mounted && update && await update([{ eventType: 'resync' }]) === false) {
    unmount();
    notify('The organization changed. This is its current structure.');
  }
  // A recorded flight does not follow the live state.
  if (!mounted) await mount();
  if (mounted) applied = text;
}

async function readOrgs() {
  const list = await api.orgs();
  if (org) return;
  const text = JSON.stringify(list);
  if (text === applied) return;
  const focused = document.activeElement?.dataset?.org;
  applied = text;
  view.replaceChildren(list.length ? el('div', 'app-orgs', ...list.map(item => {
    const action = button('', () => open({ orgId: item.id, title: item.name, status: item.status }), 'app-org');
    action.dataset.org = item.id;
    action.append(el('strong', '', item.name), el('small', '', item.id),
      item.status === 'paused' ? el('span', 'badge app-paused', 'Paused') : '');
    return action;
  })) : el('p', 'app-message', 'There are no organizations yet. Ask your assistant to create one.'));
  if (focused) [...view.querySelectorAll('button')].find(node => node.dataset.org === focused)?.focus();
  else if (moveFocus) view.focus({ preventScroll: true });
  moveFocus = false;
}

// ---- Polling ----

function wake() {
  clearTimeout(timer);
  timer = setTimeout(poll, 0);
}

async function poll() {
  clearTimeout(timer);
  if (busy || (!org && !picking)) return;
  const [id, route] = [org?.id, params];
  const moved = () => org?.id !== id || params !== route;
  busy = true;
  try {
    api ??= await connect(undefined, '', transport);
    await (org ? readOrg() : readOrgs());
    lastRead = new Date();
    if (failures) notify('');
    failures = 0;
  } catch (error) {
    if (!moved()) {
      failures++;
      disconnected(error);
    }
  } finally {
    busy = false;
  }
  // The user moved on during this read, so its delay does not apply.
  if (moved()) return wake();
  if (document.hidden || !intersecting) return;
  timer = setTimeout(poll, failures ? Math.min(maxBackoffMs, pollMs * 2 ** (failures - 1)) : pollMs);
}

function disconnected(error) {
  if (error.status === 404 && org) {
    picking = true;
    frame();
    notify('This organization was not found. It may have been deleted.', { sticky: true, retryable: true });
  } else if (failures < 4) {
    notify('Reconnecting to AutoOrg…', { sticky: true });
  } else {
    const seen = lastRead && (latest || !org) ? ` This is how it looked at ${lastRead.toLocaleTimeString()}.` : '';
    const cause = error.status ? `AutoOrg cannot show this (${error.message}).`
      : 'Disconnected from AutoOrg. Check that it is running on this computer.';
    notify(cause + seen, { sticky: true, retryable: true });
  }
  if (!lastRead && !mounted) view.replaceChildren(el('p', 'app-message', 'The map appears here when AutoOrg answers.'));
}

document.addEventListener('visibilitychange', () => {
  if (document.hidden) clearTimeout(timer);
  else wake();
});
new IntersectionObserver(([entry]) => {
  const before = intersecting;
  intersecting = entry.isIntersecting;
  if (!intersecting) clearTimeout(timer);
  else if (!before) wake();
}).observe(document.querySelector('#app'));
new ResizeObserver(() => {
  if (!mounted || (view.clientWidth < compactWidth) === compact || !view.clientWidth) return;
  unmount();
  wake();
}).observe(view);
matchMedia('(prefers-color-scheme: light)').addEventListener('change', hostContext);

// ---- Launch ----

let requested;
app.ontoolinput = ({ arguments: input }) => { requested = input?.org_id; };
app.ontoolresult = ({ structuredContent, isError }) => {
  if (typeof structuredContent?.orgId === 'string') {
    picking = false;
    open(structuredContent);
  } else if (!org) {
    if (requested && !isError) return open({ orgId: requested });
    choose();
    if (isError) notify('The organization could not be shown. Choose one here.');
  }
};
app.ontoolcancelled = () => { if (!org) choose(); };
app.onhostcontextchanged = hostContext;
app.onteardown = () => {
  clearTimeout(timer);
  unmount();
  org = null;
  picking = false;
  return {};
};

notify('');
frame();
title.textContent = 'Organization map';
app.connect().then(() => {
  hostContext();
  // Hosts can open the app directly, without a show_org call.
  setTimeout(() => {
    if (org || picking) return;
    if (!requested) choose();
    else setTimeout(() => { if (!org && !picking) open({ orgId: requested }); }, requestMs);
  }, launchMs);
}, () => {
  view.replaceChildren(el('p', 'app-message', 'This map runs inside an assistant that supports MCP Apps.'));
});
