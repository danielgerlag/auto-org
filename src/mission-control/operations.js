import { renderOrganizations } from './organizations.js';
import { liveFlights, readFlights } from './evidence.js';
import { roleTaskChanged, memoryChanges, queueChanged } from './inbox.js';
import { button, el, metric, table } from './ui.js';

const history = new Map();
const number = value => Number.isFinite(value) && value >= 0 ? value : null;
const count = value => number(value)?.toLocaleString() ?? 'Unknown';
const note = text => el('small', '', text);
const heading = (title, extra) => el('div', 'row op-heading', el('h2', '', title), extra);

function link(page, label, orgId) {
  const anchor = el('a', '', label);
  anchor.href = '#' + page + (orgId == null ? '' : '?' + new URLSearchParams({ org: orgId }));
  return anchor;
}

function duration(seconds) {
  if (number(seconds) == null) return 'Unknown';
  const minutes = Math.floor(seconds / 60);
  const hours = Math.floor(minutes / 60);
  if (hours >= 24) return `${Math.floor(hours / 24)}d ${hours % 24}h`;
  if (hours) return `${hours}h ${minutes % 60}m`;
  if (minutes) return `${minutes}m ${Math.floor(seconds % 60)}s`;
  return `${Math.floor(seconds)}s`;
}

function sample(api) {
  const { id, uptimeSeconds, cpuSeconds, processors, workingSetBytes } = api.info.node ?? {};
  const key = JSON.stringify([api.base ?? '', id]);
  const uptime = number(uptimeSeconds);
  const cpu = number(cpuSeconds);
  const points = id == null ? [] : history.get(key) ?? [];
  const last = points.at(-1);
  let load = null;
  const hasClock = last?.uptime != null && uptime != null;
  const hasCpu = last?.cpu != null && cpu != null;
  if ((hasClock && uptime < last.uptime) || (hasCpu && cpu < last.cpu)) points.length = 0;
  else if (hasClock && hasCpu && uptime > last.uptime && number(processors) > 0 && processors === last.processors) {
    load = number(100 * (cpu - last.cpu) / (uptime - last.uptime) / processors);
  }
  points.push({ uptime, cpu, load, processors, memory: number(workingSetBytes) });
  if (points.length > 36) points.shift();
  if (id != null) history.set(key, points);
  return points;
}

function svg(tag, attrs) {
  const element = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [key, value] of Object.entries(attrs)) element.setAttribute(key, value);
  return element;
}

function trend(points, field, title, format) {
  const values = points.map(p => p[field]);
  const latest = values.at(-1);
  const chart = svg('svg', { viewBox: '0 0 180 44', preserveAspectRatio: 'none', 'aria-hidden': true });
  const peak = Math.max(...values);
  let path = '';
  values.forEach((value, i) => {
    if (value == null) return;
    const x = 176 - (values.length - 1 - i) * (172 / Math.max(5, values.length - 1));
    const y = 40 - (peak ? 36 * value / peak : 0);
    path += `${values[i - 1] == null ? 'M' : 'L'}${x},${y}`;
    if (values[i + 1] == null) chart.append(svg('circle', { cx: x, cy: y, r: 2.6 }));
  });
  if (path) chart.append(svg('path', { d: path }));
  const waiting = field === 'load' && points.length === 1 && points[0].cpu != null &&
    points[0].uptime != null && number(points[0].processors) > 0;
  return el('div', 'op-trend', note(title),
    el('strong', '', latest != null ? format(latest) : waiting ? 'Sampling…' : 'Unknown'),
    path ? chart : null);
}

function orbit(peers, self, processors) {
  const ring = svg('svg', { viewBox: '0 0 120 120', 'aria-hidden': true });
  for (const radius of [39, 49, 57]) ring.append(svg('circle', { cx: 60, cy: 60, r: radius }));
  peers?.forEach((peer, i) => {
    const angle = i * 2 * Math.PI / peers.length;
    const dot = svg('circle', {
      cx: 60 + 49 * Math.sin(angle), cy: 60 - 49 * Math.cos(angle),
      r: Math.min(5, 125 / peers.length), class: peer === self ? 'op-self' : 'op-peer',
    });
    const title = svg('title', {});
    title.append(peer);
    dot.append(title);
    ring.append(dot);
  });
  return el('div', 'op-orbit', ring, el('div', '', el('strong', '', count(peers?.length ?? processors)),
    note(peers ? 'Peers' : 'CPUs')));
}

function telemetry({ api, page, org }, health, peers, self, points) {
  const { node = {}, runtime, mode, cluster } = api.info;
  const current = points.at(-1);
  const status = health?.ok === true ? el('span', 'badge op-ok', 'Healthy')
    : health?.ok === false ? el('span', 'badge danger', 'Unhealthy')
    : el('span', 'badge muted', api.has('health') ? 'Health unknown' : 'Health not reported');
  const secondary = node.workingSetBytes == null
    ? trend(points, 'cpu', 'CPU time', value => `${value.toFixed(2)} s`)
    : trend(points, 'memory', 'Working set', value => `${(value / 1048576).toFixed(1)} MiB`);
  return el('section', 'card op-telemetry',
    el('div', 'op-node', orbit(peers, self, node.processors),
      el('div', '', el('div', 'row', note('Local node'), status),
        el('h2', '', node.id ?? 'Unknown'),
        el('p', 'muted', [runtime, mode, cluster].filter(Boolean).join(' · ')))),
    el('div', 'op-trends', trend(points, 'load', 'Process CPU', value => `${value.toFixed(1)}%`), secondary),
    el('div', 'row op-meta', note(`Uptime · ${duration(current.uptime)}`),
      note(`Processors · ${count(node.processors)}`),
      node.workingSetBytes == null ? null : note(`CPU time · ${current.cpu == null ? 'Unknown' : current.cpu.toFixed(2) + ' s'}`),
      note(`Session · ${points.length} sample${points.length === 1 ? '' : 's'}`),
      page === 'overview' ? link('cluster', 'Inspect cluster →', org?.id) : null));
}

function members({ api }, health, ring, peers, self) {
  const panel = el('section', 'card', heading('Ring members', note(api.info.cluster)));
  if (api.has('ring')) panel.append(el('p', 'muted', `Pod · ${ring?.podName ?? health?.podName ?? 'Unknown'} · ${self ?? 'Unknown'}`));
  if (health?.registry) panel.append(el('p', 'muted', `Registry · ${health.registry}`));
  if (!peers) {
    panel.append(note(api.has('ring') ? 'Membership unavailable.' : 'This host does not expose a ring.'));
  } else {
    const list = el('div', 'op-list');
    for (const peer of peers) {
      list.append(el('div', 'row op-item', el('code', '', peer),
        peer === self ? el('span', 'badge', 'Local') : note('Member')));
    }
    if (!peers.length) list.append(note('No members reported.'));
    panel.append(list);
  }
  return panel;
}

function pressure({ api }, health) {
  const panel = el('section', 'card', heading('Backpressure', note('Host health')));
  if (!health?.ingress && !health?.delivery) {
    panel.append(note(api.has('health') ? 'Metrics unavailable.' : 'This host does not report ingress or delivery metrics.'));
    return panel;
  }
  const { ingress = {}, delivery = {} } = health;
  const inbox = ingress.inbox;
  const control = api.info.mode === 'control';
  const limit = n => n === 0 ? 'Unlimited' : count(n);
  const rows = [
    ['In flight', count(ingress.inflight)],
    ['In-flight limit', limit(ingress.maxInflight)],
    ['Waiters per key limit', limit(ingress.maxWaitersPerKey)],
    ['Pending batches', count(delivery.pendingBatches)],
    ['Oldest batch', duration(delivery.oldestPendingAgeSec)],
    ['Delivery waiters', count(delivery.waiters)],
  ];
  if (inbox?.enabled) {
    rows.push(['Inbox depth', count(inbox.depth)], ['Oldest message', duration(inbox.oldestAgeSec)],
      ['Dead letters', count(inbox.dead)]);
    if (control) rows.push(['Running dispatchers', count(inbox.dispatchersRunning)],
      ['Paused dispatchers', count(inbox.dispatchersPaused)]);
    else rows.push(['Dispatcher', inbox.dispatcherRunning == null ? 'Unknown' : inbox.dispatcherRunning ? 'Running' : 'Stopped']);
  } else rows.push(['Inbox', inbox?.enabled === false ? 'Disabled' : 'Unknown']);
  if (control) panel.append(el('p', 'muted', 'Totals across mounted organizations. Limits apply per organization.'));
  panel.append(el('dl', 'op-facts', ...rows.map(([label, value]) =>
    el('div', '', el('dt', '', label), el('dd', '', value)))));
  return panel;
}

function fleet({ api, orgs, org }) {
  const list = el('div', 'op-list');
  for (const item of orgs) {
    const details = [item.id, item.version != null ? `v${item.version}` : '', item.generation != null ? `Gen ${item.generation}` : ''];
    list.append(el('div', 'row op-item',
      el('div', 'op-name', link('orgs', item.name || item.id, item.id), note(details.filter(Boolean).join(' · '))),
      el('div', 'row op-actions',
        item.status != null || api.info.mode === 'control'
          ? el('span', `badge ${item.status === 'active' ? 'op-ok' : 'muted'}`, item.status ?? 'Unknown') : null,
        api.has('topology') || api.has('bootstrap') ? link('map', 'Map', item.id) : null,
        api.has('roleTasks') || api.has('inbox') ? link('inbox', 'Inbox', item.id) : null,
        api.has('flights') ? link('flights', 'Flights', item.id) : null)));
  }
  if (!orgs.length) list.append(el('p', 'empty', 'No organizations registered.'));
  return el('section', 'card', heading(`Organizations · ${orgs.length}`, link('orgs', 'Manage →', org?.id)), list);
}

function attention({ api, orgs, org }, health, { pending, staged }) {
  const list = el('div', 'op-list');
  const inbox = health?.ingress?.inbox;
  const control = api.info.mode === 'control';
  function item(title, page, id, action) {
    list.append(el('div', 'row op-item', el('div', '', title), link(page, action, id)));
  }
  if (api.has('health') && health?.ok !== true) item(health?.ok === false ? 'Unhealthy host' : 'Health unknown', 'cluster', org?.id, 'Inspect');
  if (inbox?.dead > 0) item(`Dead letters · ${count(inbox.dead)}`, control ? 'cluster' : 'inbox', org?.id, 'Inspect');
  if (inbox?.dispatchersPaused > 0) item(`Paused dispatchers · ${count(inbox.dispatchersPaused)}`, 'cluster', org?.id, 'Inspect');
  if (inbox?.dispatcherRunning === false) item('Dispatcher stopped', 'inbox', org?.id, 'Inspect');
  if (!control && health?.ingress?.maxInflight > 0 && health.ingress.inflight >= health.ingress.maxInflight)
    item('Ingress at capacity', 'cluster', org?.id, 'Inspect');
  if (Array.isArray(pending)) {
    const totals = new Map();
    for (const record of pending) {
      const id = control ? record.orgId : org?.id;
      totals.set(id, (totals.get(id) ?? 0) + 1);
    }
    for (const [id, total] of totals) item(`${id} · ${total} pending role task${total === 1 ? '' : 's'}`, 'inbox', id, 'Review');
  } else if (api.has('roleTasks')) list.append(note('Pending role tasks unavailable.'));
  if (staged > 0) item(`Staged memory proposals · ${count(staged)}`, 'inbox', org?.id, 'Review');
  for (const record of orgs) {
    if (record.status === 'paused') item(`${record.id} · Paused`, 'orgs', record.id, 'Manage');
  }
  if (!list.childElementCount) list.append(el('p', 'muted', api.has('roleTasks') ? 'No pending role tasks or reported issues.' : 'No issues reported.'));
  return el('section', 'card', heading('Needs attention', control ? note('Mounted org role tasks') : null), list);
}

function summarize(data, flights) {
  data.flights = flights.length;
  data.failures = 0;
  data.actors = new Map();
  for (const event of flights) {
    const kind = event.eventKind;
    if (/(^|_)(FAIL(?:ED|URE)?|ERROR|DEAD|VIOLATION|TIMEOUT|EXCEEDED|LOST|REMOVED)(_|$)/i.test(kind)) data.failures++;
    if (kind === 'ACTOR_TURN' && event.principal) {
      const name = event.principal.split('[', 1)[0];
      data.actors.set(name, (data.actors.get(name) ?? 0) + 1);
    }
  }
}

function traffic({ org }, data) {
  const top = [...data.actors].sort((a, b) => b[1] - a[1]).slice(0, 5);
  return el('section', 'card', heading('Activity', note(org?.name ?? org?.id)),
    el('div', 'row', note(`Recorded flights · ${count(data.flights)}`),
      note(`Failure events · ${count(data.failures)}`), note('Actor turns'),
      ...top.map(([actor, turns]) => el('span', 'badge', `${actor} · ${count(turns)}`))));
}

function setStores(data, memories) {
  data.stores = new Map(Object.entries(memories).map(([name, store]) => [name, store.staged?.length]));
  data.staged = [...data.stores.values()].reduce((sum, n) => sum + n, 0);
}

async function activity(ctx, read) {
  const { api, org, signal } = ctx;
  const data = {};
  const visualizer = api.info.mode === 'visualizer';
  const control = api.info.mode === 'control';
  const bootstrap = org && api.has('bootstrap');
  const stores = org && control && api.has('topology') && api.has('memories');
  const [snapshot, log, roleTasks] = await Promise.all([
    bootstrap || stores ? read('Activity', api.snapshot(org.id, signal)) : null,
    org && api.has('flights') && !bootstrap ? read('Flights', readFlights(ctx)) : null,
    api.has('roleTasks') && !visualizer && !bootstrap ? read('Role tasks', api.get('/v1/role-tasks/pending', signal)) : null,
  ]);
  if (snapshot) {
    data.nodes = snapshot.topology?.nodes?.length;
    if (snapshot.memories) setStores(data, snapshot.memories);
  }
  data.pending = bootstrap ? snapshot?.pendingRoleTasks : roleTasks?.pending;
  const flights = bootstrap ? snapshot?.flights : log;
  if (flights) {
    summarize(data, flights);
    data.updateFlights = liveFlights(ctx, flights, rows => summarize(data, rows));
  }
  return data;
}

function summary({ api, orgs }, health, activity) {
  const control = api.info.mode === 'control';
  const roleTasksMetric = metric('Pending role tasks', count(activity.pending?.length), control ? 'Mounted organizations' : null);
  if (api.info.mode === 'visualizer') return el('div', 'metrics',
    metric('Map nodes', count(activity.nodes)), metric('Recorded flights', count(activity.flights)),
    roleTasksMetric, metric('Staged proposals', count(activity.staged)),
    activity.queue ? metric('Inbox depth', count(activity.queue.depth), `${count(activity.queue.dead)} dead letters`) : null);
  const inbox = health?.ingress?.inbox;
  return el('div', 'metrics',
    control ? metric('Registered', count(orgs.length), `${count(health?.mountedOrgs)} mounted`) : null,
    metric('In flight', count(health?.ingress?.inflight)),
    metric('Pending batches', count(health?.delivery?.pendingBatches)),
    inbox?.enabled ? metric('Inbox depth', count(inbox.depth), `${count(inbox.dead)} dead letters`) : null,
    roleTasksMetric, activity.stores ? metric('Staged proposals', count(activity.staged)) : null);
}

async function scaling({ api, signal, refresh, notify, confirmAction }) {
  const { deployment, namespace, replicas, resourceVersion } = await api.get('/mission/scale', signal);
  const target = `${namespace}/${deployment}`;
  const input = Object.assign(el('input'), { type: 'number', min: '1', max: '100', value: replicas, required: true });
  const feedback = el('p', 'muted');
  feedback.setAttribute('role', 'status');
  const apply = button('Scale deployment', async () => {
    if (apply.disabled || !input.reportValidity()) return;
    const desired = input.valueAsNumber;
    if (desired === replicas) {
      feedback.textContent = 'Choose a different replica count.';
      return;
    }
    if (!await confirmAction({ context: target, title: `Scale from ${replicas} to ${desired} replicas?`,
      detail: 'This may interrupt active work or change infrastructure costs.', action: 'Scale deployment', danger: desired < replicas })) return;
    apply.disabled = input.disabled = true;
    feedback.textContent = 'Updating desired replicas…';
    try {
      const result = await api.post('/mission/scale', { replicas: desired, resourceVersion }, signal);
      notify(`${target} · Desired replicas: ${result.replicas}`);
      await refresh();
    } catch (error) {
      if (!signal.aborted) feedback.textContent = `${error.message} Refresh the cluster before trying again.`;
    }
  }, 'primary');
  return el('section', 'card stack', heading('Kubernetes deployment', note(target)),
    el('div', 'row', el('label', '', 'Desired replicas', input), apply),
    note('Changes the deployment target, not the number of ready pods. Requires explicit administrator authorization.'),
    feedback);
}

export async function render(context) {
  const { page, root, signal, org } = context;
  if (page === 'orgs' || page === 'deploy') return renderOrganizations(context);
  const api = { ...context.api };
  const ctx = { ...context, api };
  const overview = page === 'overview';
  const warnings = new Map();
  async function read(label, task) {
    try {
      const value = await task;
      warnings.delete(label);
      return value;
    } catch (error) {
      warnings.set(label, `${label} unavailable: ${error.message}`);
      return null;
    }
  }
  let host, membership, data, points, warning;
  const cards = new Map();
  const columns = el('div', 'op-columns', overview ? fleet(ctx) : null);
  function card(parent, key, next) {
    const current = cards.get(key);
    if (!current) {
      parent.append(next);
      cards.set(key, next);
      return;
    }
    if (!current.isEqualNode(next)) {
      const active = document.activeElement;
      const href = current.contains(active) && active.href;
      current.replaceChildren(...next.children);
      if (href) [...current.querySelectorAll('a')].find(a => a.href === href)?.focus({ preventScroll: true });
    }
  }
  async function update(events, initial = false) {
    if (signal.aborted) return true;
    const all = initial || events.some(e => e.eventType === 'resync');
    const sampleHost = all || events.some(e => e.eventType === 'sample');
    const queue = events.some(queueChanged);
    const roleTasks = overview && api.has('roleTasks') && events.some(roleTaskChanged);
    const selected = overview ? events.filter(e => e.orgId == null || e.orgId === org?.id) : [];
    const memories = api.has('memories') ? memoryChanges(selected) : [];
    const flights = selected.filter(e => e.eventType === 'flight' && e.payload?.data);
    const snapshot = overview && (all || (roleTasks && ((api.info.mode === 'visualizer' && !api.has('roleTaskQueue')) || !data)) ||
      memories.some(m => !Array.isArray(m?.staged) || !data?.stores?.has(m.storeName ?? m.store)));
    const refreshHealth = sampleHost || (queue && api.has('health'));
    if (!refreshHealth && !snapshot && !roleTasks && !memories.length && !flights.length && !queue) return true;
    const [info, nextHost, nextRing, nextData, pending, scale] = await Promise.all([
      sampleHost && !initial ? read('Discovery', api.get('/mission/discovery', signal)) : null,
      refreshHealth && api.has('health') ? read('Health', api.health(signal)) : host,
      sampleHost && api.has('ring') ? read('Membership', api.ring(signal)) : membership,
      snapshot ? activity(ctx, read) : data,
      roleTasks && !snapshot ? read('Role tasks', api.get(api.has('roleTaskQueue') ? '/api/role-tasks/pending' : '/v1/role-tasks/pending', signal)) : null,
      initial && !overview && api.has('scale') ? read('Deployment', scaling(ctx)) : null,
    ]);
    if (signal.aborted) return true;
    if (info) api.info = { ...api.info, node: info.node, plugins: info.plugins };
    host = nextHost;
    membership = nextRing;
    data = nextData;
    const local = api.info.node?.id;
    const health = local && host?.podIp && host.podIp !== local ? null : host;
    const ring = local && membership?.self && membership.self !== local ? null : membership;
    if (host !== health || membership !== ring)
      warnings.set('Node', 'Responses from other nodes were excluded. Use a node-specific endpoint for local metrics.');
    else warnings.delete('Node');
    const peers = Array.isArray(ring?.peers) ? ring.peers : null;
    const self = ring?.self ?? health?.podIp ?? local;
    if (initial || info) points = sample(api);
    if (refreshHealth) {
      card(root, 'telemetry', telemetry(ctx, health, peers, self, points));
    }
    if (overview) {
      const ingress = selected.findLast(e => e.eventType === 'ingress_queue');
      if (ingress) data.queue = ingress.payload;
      if (!snapshot && data) {
        if (roleTasks) data.pending = pending?.pending;
        for (const m of memories) {
          if (!data.stores) continue;
          const key = m.storeName ?? m.store;
          data.staged += m.staged.length - data.stores.get(key);
          data.stores.set(key, m.staged.length);
        }
        if (flights.length && data.updateFlights && !await data.updateFlights(flights)) return false;
        if (signal.aborted) return true;
      }
      card(root, 'summary', summary(ctx, health, data));
      if (refreshHealth || snapshot || roleTasks || memories.length)
        card(columns, 'attention', attention(ctx, health, data));
    } else {
      card(columns, 'members', members(ctx, health, ring, peers, self));
      card(columns, 'pressure', pressure(ctx, health));
      if (Array.isArray(api.info.plugins) && api.info.plugins.length) {
        card(root, 'plugins', el('section', 'card', heading('Server plugins'),
          table(['Package', 'Source', 'State', 'Health', 'Registration', 'Startup', 'Exports', 'Dependencies'],
            api.info.plugins.map(p => [`${p.id} ${p.version}`, p.source, p.state,
              p.health === 'unknown' ? 'Unreported' : p.health,
              p.state === 'inactive' ? null : `${p.registrationMs} ms`,
              p.state === 'active' ? `${p.startupMs} ms` : null,
              p.exports.join(', '), p.dependencies.join(', ') || null]))));
      } else {
        cards.get('plugins')?.remove();
        cards.delete('plugins');
      }
    }
    if (initial) root.append(columns);
    if (overview && data?.flights != null && (snapshot || flights.length)) {
      card(root, 'traffic', traffic(ctx, data));
    } else if (snapshot) {
      cards.get('traffic')?.remove();
      cards.delete('traffic');
    }
    if (scale) root.append(scale);
    if (warnings.size) {
      if (!warning) root.append(warning = el('p', 'card'));
      warning.textContent = [...warnings.values()].join(' ');
    } else if (warning) {
      warning.remove();
      warning = null;
    }
    return true;
  }
  await update([], true);
  return update;
}
