import { connect } from './api.js';
import { button, el, metric, table } from './ui.js';

const prefixes = new Set();
const history = new Map();
const sampleLimit = 60;
const number = value => Number.isFinite(value) && value >= 0 ? value : null;

function configure({ refresh }) {
  const input = el('input');
  input.placeholder = '/hosts/west';
  input.maxLength = 160;
  input.required = true;
  const error = el('span', 'danger');
  error.setAttribute('role', 'alert');
  const form = el('form', 'row fleet-form', el('label', '', 'Same-origin path prefix', input),
    el('button', '', 'Add source'), error);
  form.onsubmit = event => {
    event.preventDefault();
    const prefix = input.value.trim().replace(/\/$/, '');
    if (!/^(?:\/[a-zA-Z0-9_-][a-zA-Z0-9._~-]*)+$/.test(prefix) || prefix.length > 160)
      error.textContent = 'Enter a local path like /hosts/west, not a URL, query or relative path.';
    else if (prefixes.has(prefix)) error.textContent = 'Already listed.';
    else if (prefixes.size >= 12) error.textContent = 'Remove a source before adding another.';
    else {
      prefixes.add(prefix);
      refresh();
    }
  };
  return el('section', 'card', el('h2', '', 'Compare hosts'),
    el('p', 'muted', 'Use an existing reverse proxy on this origin. Paths stay in this tab until reload. Never enter credentials.'),
    form);
}

function nativeLink(url) {
  const link = el('a', '', 'Open Mission Control ↗');
  if (url === undefined) link.href = '/mission';
  else {
    let origin;
    try { origin = new URL(url); } catch { return null; }
    if (!['http:', 'https:'].includes(origin.protocol) || origin.username || origin.password) return null;
    link.href = `${origin.origin}/mission`;
  }
  link.target = '_blank';
  link.rel = 'noopener noreferrer';
  return link;
}

async function observe(source, signal) {
  const request = AbortSignal.any([signal, AbortSignal.timeout(8000)]);
  let api;
  try {
    api = source.api ?? await connect(request, source.prefix);
  } catch {
    signal.throwIfAborted();
    return { source, alerts: [request.aborted ? 'Discovery timed out' : 'Discovery failed'] };
  }
  const control = api.info.mode === 'control';
  const [healthResult, ringResult, orgResult] = await Promise.allSettled([
    api.has('health') ? api.health(request) : null,
    api.has('ring') ? api.ring(request) : null,
    source.orgs ?? (control && api.has('orgs') ? api.orgs(request) : null),
  ]);
  signal.throwIfAborted();
  const local = api.info.node?.id;
  const health = local && healthResult.value?.podIp && healthResult.value.podIp !== local
    ? null : healthResult.value;
  const peers = local && ringResult.value?.self && ringResult.value.self !== local
    ? null : ringResult.value?.peers;
  let orgs = orgResult.value;
  const alerts = [];
  if (api.has('health') && health?.ok !== true)
    alerts.push(health?.ok === false ? 'Health check failed' : 'Health unavailable');
  if (api.has('ring') && !Array.isArray(peers)) alerts.push('Ring unavailable');
  if (orgResult.status === 'rejected') alerts.push('Organizations unavailable');
  if (!control && (health?.org ?? health?.orgName) != null)
    orgs = [{ name: health.orgName ?? health.org, status: health.status, version: health.orgVersion ?? health.version }];
  const ingress = health?.ingress;
  const inbox = ingress?.inbox;
  if (!control && number(ingress?.maxInflight) > 0 && number(ingress.inflight) >= ingress.maxInflight)
    alerts.push('Ingress at capacity');
  if (number(inbox?.dead) > 0) alerts.push(`Dead letters: ${inbox.dead}`);
  if (inbox?.enabled && inbox.dispatcherRunning === false) alerts.push('Dispatcher stopped');
  if (number(inbox?.dispatchersPaused) > 0) alerts.push(`Paused dispatchers: ${inbox.dispatchersPaused}`);
  const node = api.info.node ?? {};
  const point = {
    timeMs: Date.now(), uptimeSeconds: number(node.uptimeSeconds), cpuSeconds: number(node.cpuSeconds),
    processors: number(node.processors), workingSetBytes: number(node.workingSetBytes),
    peers: Array.isArray(peers) ? peers.length : null, inflight: number(ingress?.inflight),
    pendingBatches: number(health?.delivery?.pendingBatches), inboxDepth: number(inbox?.depth),
    deadLetters: number(inbox?.dead),
  };
  return { source, info: api.info, alerts, orgs, point, healthy: health?.ok === true };
}

function record({ source, info, point, alerts }) {
  const id = info.node?.id;
  const key = typeof id === 'string' && id ? JSON.stringify([source.id, id]) : null;
  let points = history.get(key) ?? [];
  const last = points.at(-1);
  if (last) {
    const elapsed = point.uptimeSeconds != null && last.uptimeSeconds != null
      ? point.uptimeSeconds - last.uptimeSeconds : null;
    const cpu = point.cpuSeconds != null && last.cpuSeconds != null ? point.cpuSeconds - last.cpuSeconds : null;
    if (elapsed < 0 || cpu < 0) points = [];
    else if (elapsed > 0 && cpu != null && point.processors > 0 && point.processors === last.processors)
      point.cpuPercent = number(100 * cpu / elapsed / point.processors);
  }
  if (point.cpuPercent >= 90) alerts.push('Process CPU ≥ 90%');
  points = [...points.slice(1 - sampleLimit), point];
  if (key) {
    history.delete(key);
    history.set(key, points);
    if (history.size > 64) history.delete(history.keys().next().value);
  }
  return points;
}

function chart(points, field, label, format) {
  const values = points.map(point => point[field]);
  const current = values.at(-1);
  const block = el('div', 'fleet-chart', el('small', '', label),
    el('strong', '', current == null ? '—' : format(current)));
  const reported = values.filter(value => value != null);
  if (!reported.length) return block;
  const peak = Math.max(field === 'cpuPercent' ? 100 : 0, ...reported) || 1;
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 160 36');
  svg.setAttribute('preserveAspectRatio', 'none');
  svg.setAttribute('aria-hidden', 'true');
  const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  let d = '';
  values.forEach((value, index) => {
    if (value == null) return;
    const x = 158 - (values.length - 1 - index) * 156 / Math.max(8, values.length - 1);
    const y = 34 - 32 * (value / peak);
    d += `${values[index - 1] == null ? 'M' : 'L'}${x},${y}h0`;
  });
  path.setAttribute('d', d);
  svg.append(path);
  block.append(svg);
  return block;
}

function download(points) {
  const data = JSON.stringify(points.map(point =>
    Object.fromEntries(Object.entries(point).filter(([, value]) => Number.isFinite(value)))), null, 2);
  const link = el('a');
  link.href = URL.createObjectURL(new Blob([data], { type: 'application/json' }));
  link.download = 'fleet-metrics.json';
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 1000);
}

function card(host, refresh) {
  const { source, info, alerts, healthy, point, orgs } = host;
  const state = !info ? 'Unreachable' : alerts.length ? 'Degraded' : healthy ? 'Healthy' : 'Discovered';
  const panel = el('article', 'card stack fleet-host',
    el('div', 'row fleet-between', el('h3', '', source.name), el('span', `badge fleet-${state}`, state)),
    el('code', 'muted', source.url ?? (source.prefix || 'This origin')));
  if (alerts.length) panel.append(el('ul', 'fleet-alerts', ...alerts.map(alert => el('li', '', alert))));
  const actions = el('div', 'row fleet-actions');
  if (source.api) actions.append(nativeLink());
  else if (source.url != null) {
    const link = nativeLink(source.url);
    if (link) actions.append(link);
  } else actions.append(button('Remove', () => { prefixes.delete(source.prefix); refresh(); }));
  if (info) {
    const points = host.points;
    panel.append(el('p', 'muted', [info.node?.id, info.runtime, info.mode, info.cluster].filter(Boolean).join(' · ')),
      el('div', 'fleet-charts',
        chart(points, 'cpuPercent', 'Process CPU', value => `${value.toFixed(1)}%`),
        point.workingSetBytes == null
          ? chart(points, 'cpuSeconds', 'CPU time', value => `${value.toFixed(2)} s`)
          : chart(points, 'workingSetBytes', 'Working set', value => `${(value / 1048576).toFixed(1)} MiB`)),
      el('dl', 'fleet-facts', ...[
        ['Peers', point.peers], ['Organizations', orgs?.length], ['In flight', point.inflight],
        ['Pending batches', point.pendingBatches], ['Inbox depth', point.inboxDepth], ['Dead letters', point.deadLetters],
      ].map(([label, value]) => el('div', '', el('dt', '', label), el('dd', '', value ?? '—')))),
      el('small', '', `${points.length} sample${points.length === 1 ? '' : 's'} · ${
        point.uptimeSeconds == null ? 'Uptime unknown' : `Uptime ${Math.floor(point.uptimeSeconds).toLocaleString()} s`}`));
    actions.append(button('Export metrics', () => download(points)));
  }
  panel.append(actions);
  return panel;
}

export async function render(ctx) {
  const { root, api, signal = new AbortController().signal, refresh } = ctx;
  const gateway = api.has('fleet');
  const sources = gateway
    ? (await api.get('/mission/fleet', signal)).sources.map(({ id, name, url }) =>
      ({ id, name, url, prefix: `/sources/${encodeURIComponent(id)}` }))
    : [{ id: 'local', name: 'Local host', api, orgs: ctx.orgs },
      ...Array.from(prefixes, prefix => ({ id: prefix, name: prefix, prefix }))];
  const hosts = await Promise.all(sources.map(source => observe(source, signal)));
  signal.throwIfAborted();
  for (const host of hosts) if (host.info) host.points = record(host);
  const offline = hosts.filter(host => !host.info).length;
  const degraded = hosts.filter(host => host.info && host.alerts.length).length;
  root.append(el('div', 'metrics', metric('Sources', hosts.length, gateway ? 'Gateway configuration' : 'This tab'),
    metric('Reached', hosts.length - offline, 'Discovery succeeded'),
    metric('Degraded', degraded, 'Active warnings'), metric('Unreachable', offline, 'Discovery failed')));
  if (!gateway) root.append(configure(ctx));
  if (!hosts.length) {
    root.append(el('p', 'empty', 'No sources configured on the gateway.'));
    return;
  }
  root.append(el('section', 'stack', el('h2', '', 'Host comparison'),
    el('p', 'muted', `Read only · Last ${sampleLimit} samples per node in this tab. CPU needs two readings. A dash means not reported. Manage hosts in their native Mission Control.`),
    el('div', 'grid fleet-grid', ...hosts.map(host => card(host, refresh)))));
  const rows = hosts.flatMap(({ source, orgs }) =>
    (orgs ?? []).map(org => [org.name ?? org.id, source.name, org.status, org.version]));
  rows.sort(([a], [b]) => String(a).localeCompare(String(b)));
  root.append(el('section', 'card', el('h2', '', 'Organization comparison'),
    rows.length ? table(['Organization', 'Source', 'Status', 'Version'], rows)
      : el('p', 'muted', 'No organizations reported by these sources.')));
}
