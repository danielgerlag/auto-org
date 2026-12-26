import { button, countLabel, el, json } from './ui.js';
import { payloadEditor } from './payload.js';
import { eventReadings, flightTiming, formatMs, formatUsd, identity, parseTrace, readFlights, transport } from './evidence.js';
import { camera } from './map-camera.js';
import { videoExport } from './replay-video.js';
import { organizationMap } from './organization-map.js';
import { roleTaskChanged, readRoleTasks, renderInbox } from './inbox.js';

const boxWidth = 178, boxHeight = 76;

function lane(node) {
  if (node.kind === 'external') return node.metadata?.role === 'External Source' ? 0 : 2;
  if (['judge', 'decision'].includes(node.kind)) return 0;
  return ['actor', 'agent'].includes(node.kind) ? 1 : 2;
}

function lanes(nodes) {
  return [0, 1, 2].map(i => nodes.filter(node => lane(node) === i)
    .sort((a, b) => (a.y ?? 0) - (b.y ?? 0) || a.id.localeCompare(b.id))).filter(column => column.length);
}

export function layout(nodes) {
  const columns = lanes(nodes);
  const height = Math.max(320, ...columns.map(column => column.length * 112 + 24));
  const positions = new Map();
  columns.forEach((column, i) => {
    const spacing = Math.min(172, (height - 24) / column.length);
    column.forEach((node, j) => positions.set(node.id, {
      x: 48 + i * 258,
      y: (height - boxHeight) / 2 + (j - (column.length - 1) / 2) * spacing,
    }));
  });
  return { positions, height, width: columns.length * 258 + 16 };
}

// The same lanes stacked top to bottom, two nodes wide, for narrow embedded views.
export function stackedLayout(nodes) {
  const positions = new Map(), column = boxWidth + 40, width = 38 + column + boxWidth + 12;
  let y = 30;
  for (const members of lanes(nodes)) {
    for (let i = 0; i < members.length; i += 2) {
      const row = members.slice(i, i + 2);
      row.forEach(({ id }, j) => positions.set(id, {
        x: row.length === 1 ? 38 + column / 2 : 38 + j * column, y,
      }));
      y += boxHeight + 56;
    }
  }
  return { positions, width, height: y - 26 };
}

function route(a, b, offset) {
  const y = a.y + boxHeight / 2, end = b.y + boxHeight / 2;
  if (a.x === b.x) {
    const x = a.x + boxWidth;
    const bend = x + 48 + offset;
    return `M${x} ${y - 12} C${bend} ${y - 28} ${bend} ${end + 28} ${x} ${end + 12}`;
  }
  const x = a.x < b.x ? a.x + boxWidth : a.x;
  const to = a.x < b.x ? b.x : b.x + boxWidth;
  const mid = (x + to) / 2;
  return `M${x} ${y + offset} C${mid} ${y + offset} ${mid} ${end + offset} ${to} ${end + offset}`;
}

const kinds = new Map([
  ['World', 'external'], ['Agent', 'agent'], ['Harness', 'agent'], ['Role', 'role'],
  ['RoleTask', 'role'], ['Escalate', 'role'], ['Tool', 'tool'], ['Judge', 'judge'],
  ['Decision', 'decision'], ['Memory', 'memory'],
]);

function recordedNode(stats, flight) {
  const principal = (flight.principal ?? '').split('[', 1)[0];
  const [prefix, name] = principal.split(/:(.*)/);
  let id = name ?? prefix;
  if (prefix === 'Tool' && name) id = name.split('.')[0];
  if (prefix === 'Agent' && name) id = name.replace(/\(.*\)$/, '');
  const stat = stats.get(id);
  if (stat && (name == null || kinds.get(prefix) === stat.kind)) return id;
}

function recordedRoute(flight, id) {
  if (!id) return;
  const kind = flight.eventKind ?? flight.event_kind;
  if (kind === 'ACTOR_TURN') {
    const match = /^on (\S+) from (\S+)$/.exec(flight.detail);
    if (match) return [match[2], id, match[1]];
  } else if (kind === 'EXTERNAL_OUT') {
    const match = /^(\S+?)\(/.exec(flight.detail);
    if (match) return [id, 'External', match[1]];
  } else if (kind === 'ROLE_TASK_REQUESTED') {
    const actor = /^actor=([^\s[]+)/.exec(flight.detail);
    if (actor) return [actor[1], id, 'assign'];
  } else if (kind === 'ACTOR_TOOL_CALL' || kind === 'AGENT_TOOL_CALL') {
    const caller = /^caller=(\S+)/.exec(flight.detail);
    const op = /^Tool:[^.]+\.(.+)$/.exec(flight.principal);
    if (caller && op) return [caller[1], id, op[1]];
  }
}

export function summarizeStat(stat) {
  const timed = stat?.latencies?.length ?? 0;
  const serverTimed = stat?.serverTimed ?? 0;
  let p95 = null, maxLatency = null, totalTimed = 0;
  if (serverTimed > timed && stat?.serverP95Ms != null) {
    p95 = stat.serverP95Ms;
    maxLatency = stat.serverMaxMs ?? stat.serverP95Ms;
    totalTimed = serverTimed;
  } else if (timed) {
    const sorted = [...stat.latencies].sort((a, b) => a - b);
    p95 = sorted[Math.ceil(sorted.length * 0.95) - 1];
    maxLatency = sorted[sorted.length - 1];
    totalTimed = timed;
  }
  return {
    p95, maxLatency, timed: totalTimed,
    tokens: stat?.tokensCount > 0 ? stat.tokens : null,
    cost: stat?.costCount > 0 ? stat.cost : null,
  };
}

function record(stats, routes, flight, delta = 1) {
  const kind = flight.eventKind ?? flight.event_kind;
  const id = recordedNode(stats, flight);
  const stat = stats.get(id);
  if (!stat) return;
  stat.events += delta;
  if (/(^|_)(FAIL(?:ED|URE)?|ERROR|DEAD|VIOLATION|TIMEOUT|EXCEEDED|LOST|REMOVED)(_|$)/i.test(kind))
    stat.failures += delta;
  const reading = eventReadings(flight);
  if (reading.latency != null) {
    if (delta > 0) {
      stat.latencies.push(reading.latency);
      if (routes && stat.latencies.length > 512) stat.latencies.shift();
    } else if (delta < 0) {
      stat.latencies.pop();
    }
  }
  if (reading.tokens != null) {
    stat.tokens = Math.max(0, stat.tokens + delta * reading.tokens);
    stat.tokensCount = Math.max(0, stat.tokensCount + delta);
  }
  if (reading.cost != null) {
    stat.cost = Math.max(0, stat.cost + delta * reading.cost);
    stat.costCount = Math.max(0, stat.costCount + delta);
  }
  if (routes) {
    const hop = recordedRoute(flight, id);
    if (hop) routes.add(JSON.stringify(hop));
  }
  return id;
}

export function traffic(nodes, flights) {
  const stats = new Map(nodes.map(node => [node.id, {
    kind: node.kind, events: 0, failures: 0,
    latencies: [], tokens: 0, tokensCount: 0, cost: 0, costCount: 0,
  }]));
  const routes = new Set();
  for (const flight of flights) record(stats, routes, flight);
  return { stats, routes };
}

function nodeExecutions(flights, stats) {
  const map = new Map();
  for (let i = flights.length - 1; i >= 0; i--) {
    const flight = flights[i];
    const corr = flight.correlationId ?? flight.correlation_id;
    const id = recordedNode(stats, flight);
    if (!corr || !id) continue;
    let byCorr = map.get(id);
    if (!byCorr) map.set(id, byCorr = new Map());
    let entry = byCorr.get(corr);
    if (!entry) {
      if (byCorr.size >= 12) continue;
      entry = { correlation: corr, count: 0, failures: 0, maxLatency: null, lastTime: flight.timestamp ?? null };
      byCorr.set(corr, entry);
    }
    entry.count++;
    const kind = flight.eventKind ?? flight.event_kind;
    if (/(^|_)(FAIL(?:ED|URE)?|ERROR|DEAD|VIOLATION|TIMEOUT|EXCEEDED|LOST|REMOVED)(_|$)/i.test(kind))
      entry.failures++;
    const { latency } = eventReadings(flight);
    if (latency != null && (entry.maxLatency == null || latency > entry.maxLatency)) entry.maxLatency = latency;
  }
  return map;
}

function flightNetwork(flights, byId, stats, connected) {
  // Evaluations and durable outbox calls record the target, but not the caller.
  const callers = new Map();
  for (const edge of connected) {
    if (byId.get(edge.source).kind !== 'actor') continue;
    const key = JSON.stringify([edge.target, edge.label]);
    if (!callers.has(key)) callers.set(key, edge);
    else if (callers.get(key)?.source !== edge.source) callers.set(key, null);
  }
  const visits = new Map(), routes = new Map(), candidates = new Map();
  flights.forEach((event, index) => {
    const id = recordedNode(stats, event);
    const hop = recordedRoute(event, id);
    for (const key of hop ? hop.slice(0, 2) : [id]) {
      if (byId.has(key) && !visits.has(key)) visits.set(key, index);
    }
    if (!hop) {
      const kind = event.eventKind ?? event.event_kind;
      let operation;
      if (kind === 'DECISION_EVAL' && byId.get(id)?.kind === 'decision') operation = 'decide';
      if (kind === 'JUDGE_EVAL' && byId.get(id)?.kind === 'judge') operation = 'judge';
      if (kind === 'OUTBOX_IRREVERSIBLE_CALL' && byId.get(id)?.kind === 'tool')
        operation = /^Tool:[^.]+\.(.+)$/.exec(event.principal)?.[1];
      const caller = operation && callers.get(JSON.stringify([id, operation]));
      if (caller && !candidates.has(caller)) candidates.set(caller, index);
      return;
    }
    const [source, target, label] = hop, key = JSON.stringify(hop);
    if (byId.has(source) && byId.has(target) && !routes.has(key))
      routes.set(key, { key, source, target, label, first: index, confirmed: index });
  });
  for (const [edge, index] of candidates) {
    if (!visits.has(edge.source)) continue;
    const first = Math.max(index, visits.get(edge.source));
    const confirmed = routes.get(edge.key)?.confirmed ?? Infinity;
    if (first < confirmed) routes.set(edge.key, { ...edge, first, confirmed });
  }
  let cursor = -1;
  return {
    nodes: [...visits.keys()].map(id => byId.get(id)),
    edges: [...routes.values()].sort((a, b) => a.first - b.first),
    visits,
    seek(index) {
      const dirty = new Set();
      while (cursor < index) dirty.add(record(stats, null, flights[++cursor]));
      while (cursor > index) dirty.add(record(stats, null, flights[cursor--], -1));
      return dirty;
    },
    observed(key, index) { return routes.get(key)?.confirmed <= index; },
  };
}

function svg(tag, attrs, text) {
  const node = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [key, value] of Object.entries(attrs)) node.setAttribute(key, value);
  if (text != null) node.textContent = text;
  return node;
}

function link(ctx, page, label, actor) {
  const node = el('a', '', label);
  const query = new URLSearchParams({ org: ctx.org.id });
  if (actor != null) query.set('actor', actor);
  node.href = `#${page}?${query}`;
  return node;
}

function inspector(ctx, node, edges, select) {
  const { api } = ctx;
  const title = el('div', '', el('span', 'badge', node.kind), el('h2', '', node.label || node.id),
    el('p', 'muted', node.subtitle));
  title.setAttribute('role', 'status');
  const links = el('div', 'row');
  const stateLink = link(ctx, 'state', '', node.id);
  if (node.kind === 'actor') {
    if (api.has('state')) links.append(stateLink);
    if (api.has('flights')) links.append(link(ctx, 'flights', 'View flights', node.id));
  }
  const status = el('small'), events = el('span'), failures = el('span'), telemetry = el('small', 'muted mc-inspector-telemetry');
  title.append(status);
  const panel = el('div', 'stack', title, links);
  if (api.has('flights')) panel.append(el('div', 'row', events, failures), telemetry);
  const related = edges.filter(edge => edge.source === node.id || edge.target === node.id);
  panel.append(el('h3', '', `Connections · ${related.length}`));
  const size = 12;
  let start = 0;
  const list = el('div', 'mc-routes'), range = el('small', 'muted');
  range.setAttribute('role', 'status');
  const previous = button('Previous', () => show(start - size));
  const next = button('Next', () => show(start + size));
  const labels = new Map();
  function updateLabels() {
    for (const [edge, label] of labels) {
      label.className = edge.observed ? 'mc-traffic' : '';
      label.textContent = edge.observed ? `${edge.label} · observed` : edge.label;
    }
  }
  function show(offset) {
    start = offset;
    const visible = related.slice(start, start + size);
    previous.disabled = start === 0;
    next.disabled = start + size >= related.length;
    range.textContent = `${start + 1}–${start + visible.length} of ${related.length}`;
    labels.clear();
    list.replaceChildren(...visible.map(edge => {
      const outgoing = edge.source === node.id;
      const other = outgoing ? edge.target : edge.source;
      const action = button(`${outgoing ? 'To' : 'From'} ${other}`, () => select(other, true));
      const label = el('small');
      labels.set(edge, label);
      action.append(label);
      return action;
    }));
    list.scrollTop = 0;
    updateLabels();
  }
  if (related.length > size) panel.append(el('div', 'row mc-routes-pager', previous, range, next));
  if (related.length) {
    panel.append(list);
    show(0);
  }
  if (node.metadata) panel.append(el('details', '', el('summary', '', 'Node metadata'), json(node.metadata)));
  return { panel, update(stat, keys) {
    stateLink.textContent = `State (${keys} keys)`;
    events.textContent = countLabel(stat.events, 'event');
    failures.textContent = countLabel(stat.failures, 'failure');
    failures.className = stat.failures ? 'danger' : 'muted';
    status.textContent = stat.status ?? '';
    const m = summarizeStat(stat);
    const parts = [
      m.p95 != null && `P95 ${formatMs(m.p95)} (max ${formatMs(m.maxLatency)})`,
      m.tokens != null && `${m.tokens.toLocaleString()} tok`,
      m.cost != null && formatUsd(m.cost),
    ].filter(Boolean);
    telemetry.textContent = parts.join(' · ');
    telemetry.hidden = !parts.length;
    updateLabels();
  } };
}

function recordings(ctx, openLocal) {
  const tray = el('section', 'mc-recordings');
  tray.hidden = true;
  const browse = button('Recorded flights', async () => {
    tray.hidden = !tray.hidden;
    browse.setAttribute('aria-expanded', !tray.hidden);
    if (tray.hidden) return;
    const search = el('input');
    search.type = 'search';
    search.placeholder = 'Find a correlation ID or participant';
    search.setAttribute('aria-label', 'Search recorded flights');
    const file = el('input');
    file.type = 'file';
    file.accept = '.jsonl,.ndjson';
    const error = el('small', 'danger');
    error.setAttribute('role', 'alert');
    file.onchange = async () => {
      const trace = file.files[0];
      if (!trace) return;
      try {
        if (trace.size > 10 * 1024 * 1024) throw new Error('Choose a trace of 10 MiB or less.');
        const turns = parseTrace(await trace.text());
        if (ctx.signal.aborted || trace !== file.files[0] || !file.isConnected) return;
        openLocal(trace.name, turns.map(turn => ({
          principal: turn.actor, eventKind: 'ACTOR_TURN', correlationId: turn.correlation,
          detail: `on ${turn.kind} from ${turn.sender}`,
        })));
      } catch (e) { error.textContent = e.message; }
    };
    const list = el('div', 'mc-flight-list', 'Loading recordings…');
    const serverCorrelations = ctx.api.has('correlations') && typeof ctx.api.correlations === 'function';
    const sort = serverCorrelations
      ? el('select', '', new Option('Most recent', 'recent'), new Option('Slowest first', 'latency'), new Option('Most failures', 'failures'))
      : null;
    sort?.setAttribute('aria-label', 'Sort recorded flights');
    tray.replaceChildren(el('div', 'row', search, sort,
      ctx.embedded ? null : el('label', '', 'Open local JSONL', file)), error, list);
    search.focus();
    try {
      if (serverCorrelations) {
        let requestId = 0;
        const load = async () => {
          const currentId = ++requestId;
          try {
            const page = await ctx.api.correlations(ctx.org.id, {
              q: (search.value ?? '').trim(), sort: sort.value || 'recent', limit: 50,
            }, ctx.signal);
            if (ctx.signal.aborted || !list.isConnected || currentId !== requestId) return;
            const rows = (page?.items ?? []).map(group => {
              const item = link(ctx, 'map', '', null);
              item.href += `&${new URLSearchParams({ correlation: group.correlationId })}`;
              const names = (group.participants ?? []).join(' · ');
              const meta = [
                `${group.eventCount} events`,
                group.failureCount ? `${group.failureCount} failed` : null,
                group.maxLatencyMs != null ? `max ${formatMs(group.maxLatencyMs)}` : null,
              ].filter(Boolean).join(' · ');
              item.append(el('strong', '', group.correlationId), el('small', '', names), el('span', 'badge', meta));
              if (group.lastSeenAt) item.title = group.lastSeenAt;
              return item;
            });
            list.replaceChildren(...(rows.length ? rows : ['No matching recordings.']));
          } catch (e) {
            if (!ctx.signal.aborted && currentId === requestId) list.textContent = `Could not load recordings. ${e.message}`;
          }
        };
        search.oninput = sort.onchange = () => load();
        await load();
        return;
      }
      const flights = await readFlights(ctx);
      if (ctx.signal.aborted || !list.isConnected) return;
      const groups = new Map();
      for (let i = flights.length - 1; i >= 0; i--) {
        const event = flights[i], id = event.correlationId ?? event.correlation_id;
        if (!id) continue;
        if (!groups.has(id)) groups.set(id, { count: 0, participants: new Set(), time: event.timestamp });
        const group = groups.get(id);
        group.count++;
        if (event.principal) group.participants.add(event.principal);
      }
      search.oninput = () => {
        const query = search.value.trim().toLowerCase();
        const rows = [];
        for (const [id, group] of groups) {
          const names = [...group.participants].reverse().join(' · ');
          if (!`${id} ${names}`.toLowerCase().includes(query)) continue;
          const item = link(ctx, 'map', '', null);
          item.href += `&${new URLSearchParams({ correlation: id })}`;
          item.append(el('strong', '', id), el('small', '', names), el('span', 'badge', `${group.count} events`));
          if (group.time) item.title = group.time;
          rows.push(item);
          if (rows.length === 50) break;
        }
        list.replaceChildren(...(rows.length ? rows : ['No matching recordings.']));
      };
      search.oninput();
    } catch (e) {
      if (!ctx.signal.aborted) list.textContent = `Could not load recordings. ${e.message}`;
    }
  });
  browse.setAttribute('aria-expanded', 'false');
  return { browse, tray };
}

function replay(ctx, correlation, flights, stats, showStep, exit, scene) {
  const timing = flightTiming(flights);
  const status = el('div', 'row mc-step-status');
  status.setAttribute('role', 'status');
  const strip = el('div', 'mc-steps');
  const rate = el('select', '', ...[0.5, 1, 2, 4].map(value => new Option(`${value}×`, value)));
  rate.value = '1';
  rate.setAttribute('aria-label', 'Playback speed');
  let current;
  const player = transport(ctx.signal, index => {
    const event = flights[index];
    current?.removeAttribute('aria-current');
    if (!event) {
      showStep();
      status.replaceChildren('No recorded events for this correlation.');
      return;
    }
    const id = recordedNode(stats, event);
    const hop = recordedRoute(event, id);
    const step = timing.steps[index];
    const stepTimingText = step ? [
      step.waitMs > 0 && `+${formatMs(step.waitMs)} wait`,
      step.latency != null && `${formatMs(step.latency)} ${step.category === 'model' ? 'model' : 'exec'}`,
    ].filter(Boolean).join(' · ') : '';
    status.scrollTop = 0;
    current = showStep(id, hop, index, Number(rate.value), {
      previous: flights[index - 1], next: flights[index + 1], seek: step => player.seek(index + step),
    });
    status.replaceChildren(...[el('code', 'badge', event.eventKind ?? event.event_kind),
      el('strong', '', event.principal), hop ? `${hop[0]} → ${hop[1]} · ${hop[2]}` : current ? `Node: ${id}` : 'Unknown node',
      stepTimingText ? el('span', 'badge', stepTimingText) : null,
      el('small', '', event.timestamp),
      hop && event.eventKind === 'ACTOR_TURN' ? null : el('span', 'mc-event-detail', event.detail)].filter(Boolean));
    const start = Math.max(0, Math.min(index - 2, flights.length - 5));
    strip.replaceChildren(...flights.slice(start, start + 5).map((row, offset) => {
      const step = start + offset;
      const chip = button('', () => player.seek(step));
      chip.append(el('small', '', `${step + 1} · ${row.eventKind ?? row.event_kind}`),
        el('strong', '', recordedNode(stats, row) ?? row.principal));
      chip.title = row.detail ?? row.principal;
      if (step === index) chip.setAttribute('aria-current', 'step');
      return chip;
    }));
    current?.setAttribute('aria-current', 'step');
  });
  rate.onchange = () => player.setRate(Number(rate.value));
  player.node.append(rate);
  if (scene && !ctx.embedded) {
    player.node.append(videoExport(ctx.signal, scene, flights.length, () => Number(rate.value), () => {
      const counters = traffic(scene.nodes, []).stats;
      return index => {
        const event = flights[index];
        const id = record(counters, null, event);
        return { id, counters, key: JSON.stringify(recordedRoute(event, id)), kind: event.eventKind ?? event.event_kind };
      };
    }));
  }
  player.reset(flights.length);
  const node = el('section', 'mc-replay', el('div', 'row', el('strong', '', 'Recorded events'),
    el('code', '', correlation), exit ?? link(ctx, 'map', 'Return to live map')),
    player.node, strip, status,
    el('small', '', 'Playback only · Current topology and state'));
  return { node, pause: player.pause };
}

function flightLayout(nodes, limit = 3) {
  const columns = Math.min(limit, Math.max(1, nodes.length));
  const positions = new Map();
  // Snake through the rows in first-visit order so existing nodes never shift during playback.
  nodes.forEach(({ id }, i) => {
    const row = Math.floor(i / columns), column = i % columns;
    positions.set(id, { x: 48 + 258 * (row % 2 ? columns - column - 1 : column), y: 42 + row * 140 });
  });
  return { positions, width: columns * 258 + 16, height: 160 };
}

function flightRoute(a, b, offset, gutter = a.x - 30) {
  if (a === b) return route(a, b, offset);
  if (a.y === b.y && Math.abs(a.x - b.x) < 2 * 258) return route(a, b, offset);
  const side = Math.sign(b.x - a.x);
  const x = a.x + boxWidth / 2 + offset + side * 42, end = b.x + boxWidth / 2 + offset - side * 42;
  if (a.y === b.y) return `M${x} ${a.y} v-24 H${end} V${b.y}`;
  const down = b.y > a.y, y = a.y + (down ? boxHeight : 0), target = b.y + (down ? 0 : boxHeight);
  const gap = (down ? 1 : -1) * (side && Math.abs(a.x - b.x) > 258 ? 42 : 24);
  if (Math.abs(target - y) <= 64) return `M${x} ${y} v${gap} H${end} V${target}`;
  return `M${x} ${y} v${gap} H${gutter + offset} V${target - gap} H${end} V${target}`;
}

function diagram(ctx, nodes, connected, visits, select, getOverlay = () => 'traffic') {
  const { positions, width, height } = visits ? flightLayout(nodes, ctx.compact ? 2 : 3)
    : ctx.compact ? stackedLayout(nodes) : layout(nodes);
  const graph = svg('svg', { viewBox: `0 0 ${width} ${height}`, role: 'group',
    'aria-label': visits ? 'Recorded flight network' : 'Organization topology' });
  const defs = svg('defs', {});
  for (const [tone, color] of [['normal', 'muted'], ['active', 'green'], ['step', 'amber'], ['inferred', 'violet']]) {
    const marker = svg('marker', { id: `mc-${tone}`, markerWidth: 7, markerHeight: 7, refX: 6, refY: 3, orient: 'auto' });
    marker.append(svg('path', { d: 'M0 0L6 3L0 6Z', fill: `var(--${color})` }));
    defs.append(marker);
  }
  graph.append(defs);
  const bundles = new Map();
  for (const edge of connected) {
    const pair = JSON.stringify([edge.source, edge.target].sort());
    if (!bundles.has(pair)) bundles.set(pair, []);
    bundles.get(pair).push(edge);
  }
  for (const bundle of bundles.values()) bundle.forEach((edge, i) => {
    edge.offset = (i - (bundle.length - 1) / 2) * Math.min(14, 46 / bundle.length);
  });
  const hint = el('div', 'mc-route-hint');
  hint.hidden = true;
  // Stacked rows keep their left margin free for routes that skip a row.
  const path = visits ? flightRoute
    : ctx.compact ? (a, b, offset, i) => flightRoute(a, b, offset, 9 + i % 5 * 5) : route;
  const inferred = [];
  const lines = connected.map(({ source, target, label, observed, offset, first, confirmed }, i) => {
    const line = svg('path', {
      d: path(positions.get(source), positions.get(target), offset, visits ? undefined : i),
      class: observed || visits ? 'mc-edge active' : 'mc-edge',
      'marker-end': `url(#mc-${observed || visits ? 'active' : 'normal'})`,
    });
    const caption = `${source} → ${target} · ${label}`;
    const title = svg('title', {}, caption);
    line.append(title);
    if (first < confirmed) inferred.push({ line, title, caption, first, confirmed });
    line.onpointerenter = () => {
      hint.textContent = title.textContent;
      hint.hidden = false;
    };
    line.onpointerleave = () => { hint.hidden = true; };
    line.onclick = () => select(target, true);
    if (!visits) graph.append(line);
    return line;
  });
  const inFlight = new Set();
  function pulse(line, rate = 1) {
    if (!line || globalThis.matchMedia?.('(prefers-reduced-motion: reduce)').matches) return;
    if (!visits && (inFlight.has(line) || inFlight.size >= 24)) return;
    const dot = svg('circle', { r: 5, class: visits ? 'mc-packet recorded' : 'mc-packet' });
    const motion = svg('animateMotion', { path: line.getAttribute('d'), dur: `${.72 / rate}s`, begin: 'indefinite' });
    if (!motion.beginElement) return;
    dot.append(motion);
    graph.append(dot);
    if (!visits) inFlight.add(line);
    motion.addEventListener('endEvent', () => {
      inFlight.delete(line);
      dot.remove();
    }, { once: true });
    motion.beginElement();
    return dot;
  }
  const recordedLines = visits && new Map(connected.map((edge, i) => [edge.key, lines[i]]));
  let packet, frame, currentLine, nodeCount = 0, edgeCount = 0;
  function highlight(key, index, rate) {
    packet?.remove();
    if (frame != null) globalThis.cancelAnimationFrame(frame);
    const beforeNodes = nodeCount, beforeEdges = edgeCount;
    while (nodeCount && visits.get(nodes[nodeCount - 1].id) > index) nodeCount--;
    while (nodeCount < nodes.length && visits.get(nodes[nodeCount].id) <= index) nodeCount++;
    while (edgeCount && connected[edgeCount - 1].first > index) edgeCount--;
    while (edgeCount < connected.length && connected[edgeCount].first <= index) edgeCount++;
    if (beforeNodes > nodeCount || beforeEdges > edgeCount) {
      hint.hidden = true;
      graph.replaceChildren(defs, ...lines.slice(0, edgeCount), ...nodes.slice(0, nodeCount).map(n => buttons.get(n.id)));
    } else {
      for (let i = beforeEdges; i < edgeCount; i++)
        graph.insertBefore(lines[i], beforeNodes ? buttons.get(nodes[0].id) : null);
      for (let i = beforeNodes; i < nodeCount; i++) graph.append(buttons.get(nodes[i].id));
    }
    if (nodeCount !== beforeNodes) {
      const last = positions.get(nodes[nodeCount - 1]?.id);
      setHeight(last ? last.y + boxHeight + 42 : height);
    }
    currentLine?.removeAttribute('data-step');
    currentLine?.setAttribute('marker-end', 'url(#mc-active)');
    let inferredCount = 0;
    for (const item of inferred) {
      if (index < item.first) continue;
      const uncertain = index < item.confirmed;
      if (uncertain) inferredCount++;
      item.line.classList.toggle('inferred', uncertain);
      item.line.setAttribute('marker-end', uncertain ? 'url(#mc-inferred)' : 'url(#mc-active)');
      item.title.textContent = item.caption + (uncertain ? ' · Inferred from current topology' : '');
    }
    currentLine = recordedLines.get(key);
    if (currentLine) {
      currentLine.setAttribute('marker-end', 'url(#mc-step)');
      currentLine.setAttribute('data-step', 'true');
      frame = globalThis.requestAnimationFrame?.(() => {
        if (currentLine.isConnected && !ctx.signal.aborted) packet = pulse(currentLine, rate);
      });
    }
    const note = inferredCount ? ` · ${inferredCount} inferred` : '';
    return nodeCount ? `${countLabel(nodeCount, 'node')} · ${countLabel(edgeCount, 'route')}${note}` : '';
  }
  const buttons = new Map();
  const paint = new Map();
  const badges = new Map();
  function showRoleTasks(counts) {
    for (const [id, { badge, text, status }] of badges) {
      const count = counts.get(id) ?? 0;
      badge.setAttribute('display', count ? 'inline' : 'none');
      status.setAttribute('display', count ? 'none' : 'inline');
      text.textContent = `${count} pending →`;
      badge.setAttribute('aria-label', `Review ${count} pending role task${count === 1 ? '' : 's'} for ${id}`);
    }
  }
  let selected;
  function mark(id) {
    selected = id;
    for (const [key, group] of buttons) group.setAttribute('aria-pressed', key === id);
    connected.forEach((edge, i) => lines[i].classList.toggle('related', edge.source === id || edge.target === id));
  }
  for (const node of nodes) {
    const { id, kind } = node;
    const label = node.label || id;
    const { x, y } = positions.get(id);
    const group = svg('g', { class: 'mc-node', 'data-kind': kind, tabindex: 0,
      transform: `translate(${x} ${y})`, role: 'button' });
    const title = svg('title', {});
    const counter = svg('text', { x: 164, y: 25, 'text-anchor': 'end' });
    const status = svg('text', { x: 14, y: 64, class: 'mc-status' });
    group.append(title, svg('rect', { width: boxWidth, height: boxHeight, rx: 13 }),
      svg('circle', { cx: 18, cy: 20, r: 8, opacity: .15 }),
      svg('circle', { cx: 18, cy: 20, r: 3.5 }),
      svg('text', { x: 32, y: 24, class: 'mc-kind' }, kind),
      svg('text', { x: 14, y: 45 }, label.length > 17 ? `${label.slice(0, 16)}…` : label), counter, status);
    group.onpointerenter = group.onpointerleave = event => {
      const hover = event.type === 'pointerenter';
      connected.forEach((edge, i) => {
        if (edge.source === id || edge.target === id) lines[i].classList.toggle('preview', hover);
      });
    };
    paint.set(id, stat => {
      const overlay = getOverlay();
      const { events, failures } = stat;
      const m = summarizeStat(stat);
      const detail = `${label} · ${kind}${events ? ` · ${countLabel(events, 'event')} · ${countLabel(failures, 'failure')}` : ''}`;
      const extra = overlay === 'latency' ? (m.p95 != null ? `P95 ${formatMs(m.p95)}` : 'No latency data')
        : overlay === 'cost' ? ([m.cost != null && formatUsd(m.cost), m.tokens != null && `${m.tokens.toLocaleString()} tok`].filter(Boolean).join(' · ') || 'No usage data')
          : stat.status;
      const description = extra ? `${detail} · ${extra}` : detail;
      title.textContent = description;
      group.setAttribute('aria-label', description);
      group.setAttribute('data-status', stat.tone ?? '');
      if (overlay === 'latency') {
        const heat = m.p95 == null ? '' : m.p95 >= 2000 ? 'hot' : m.p95 >= 500 ? 'warm' : 'cool';
        group.setAttribute('data-heat', heat);
        status.textContent = (m.maxLatency != null ? `max ${formatMs(m.maxLatency)} (${m.timed})` : 'No latency data').slice(0, 22);
        counter.setAttribute('class', heat === 'hot' ? 'mc-failed' : heat === 'warm' ? 'mc-current' : 'mc-traffic');
        counter.textContent = m.p95 != null ? formatMs(m.p95) : '—';
      } else if (overlay === 'cost') {
        const heat = m.cost != null && m.cost >= 0.1 ? 'hot' : (m.cost != null && m.cost > 0) || (m.tokens != null && m.tokens >= 2000) ? 'warm' : '';
        group.setAttribute('data-heat', heat);
        status.textContent = ([m.tokens != null && `${m.tokens.toLocaleString()} tok`, m.cost != null && formatUsd(m.cost)].filter(Boolean).join(' · ') || 'No usage data').slice(0, 22);
        counter.setAttribute('class', heat === 'hot' ? 'mc-failed' : heat === 'warm' ? 'mc-current' : 'mc-traffic');
        counter.textContent = m.cost != null ? formatUsd(m.cost) : m.tokens != null ? `${m.tokens.toLocaleString()}t` : '—';
      } else {
        group.setAttribute('data-heat', '');
        status.textContent = (stat.status || node.subtitle || '').slice(0, 22);
        counter.setAttribute('class', failures ? 'mc-failed' : 'mc-traffic');
        counter.textContent = failures ? `! ${failures}` : events || '';
      }
    });
    group.onclick = () => select(id, true);
    group.onkeydown = event => {
      if (['Enter', ' '].includes(event.key)) {
        event.preventDefault();
        select(id);
      }
    };
    buttons.set(id, group);
    if (!visits) graph.append(group);
    if (!visits && kind === 'role' && ctx.api.has('roleTasks')) {
      const query = new URLSearchParams({ org: ctx.org.id, role: id });
      const badge = svg('a', { class: 'mc-approvals', href: `#inbox?${query}`, transform: `translate(${x + 9} ${y + 50})` });
      const text = svg('text', { x: 80, y: 14, 'text-anchor': 'middle' });
      badge.append(svg('rect', { width: 160, height: 21, rx: 7 }), text);
      graph.append(badge);
      badges.set(id, { badge, text, status });
    }
  }
  const { canvas, controls, setHeight, follow } = camera(graph, width, height,
    () => buttons.get(selected), Boolean(visits), ctx.embedded);
  return { buttons, mark, highlight, showRoleTasks, paint, follow,
    scene: visits && { nodes, positions, visits, width, boxWidth, boxHeight, edges: connected, lines },
    stage: el('div', 'mc-stage', canvas, hint, controls),
    update(changes, reset) {
      connected.forEach((edge, i) => {
        if (!reset && !changes.has(edge.key)) return;
        const line = lines[i];
        line.classList.toggle('active', edge.observed);
        line.setAttribute('marker-end', `url(#mc-${edge.observed ? 'active' : 'normal'})`);
        if (line.isConnected && changes.has(edge.key)) pulse(line);
      });
    },
  };
}

export function renderTopologyPreview(topology) {
  const nodes = topology?.nodes ?? [];
  const rawEdges = topology?.edges ?? [];
  if (!nodes.length) return el('p', 'empty', 'No topology nodes declared in this candidate.');
  const byId = new Map(nodes.map(n => [n.id, n]));
  const edges = rawEdges.filter(e => byId.has(e.source) && byId.has(e.target));
  const { positions, width, height } = layout(nodes);
  const graph = svg('svg', { viewBox: `0 0 ${width} ${height}`, role: 'group', 'aria-label': 'Candidate organization diagram' });
  const defs = svg('defs', {});
  const marker = svg('marker', { id: 'mc-preview-arrow', markerWidth: 7, markerHeight: 7, refX: 6, refY: 3, orient: 'auto' });
  marker.append(svg('path', { d: 'M0 0L6 3L0 6Z', fill: 'var(--muted)' }));
  defs.append(marker);
  graph.append(defs);
  const bundles = new Map();
  for (const edge of edges) {
    const pair = JSON.stringify([edge.source, edge.target].sort());
    if (!bundles.has(pair)) bundles.set(pair, []);
    bundles.get(pair).push(edge);
  }
  const hint = el('div', 'mc-route-hint');
  hint.hidden = true;
  for (const bundle of bundles.values()) {
    bundle.forEach((edge, i) => {
      const offset = (i - (bundle.length - 1) / 2) * Math.min(14, 46 / bundle.length);
      const line = svg('path', {
        d: route(positions.get(edge.source), positions.get(edge.target), offset),
        class: 'mc-edge',
        'marker-end': 'url(#mc-preview-arrow)',
      });
      const caption = `${edge.source} → ${edge.target} · ${edge.label}`;
      line.append(svg('title', {}, caption));
      line.onpointerenter = () => { hint.textContent = caption; hint.hidden = false; };
      line.onpointerleave = () => { hint.hidden = true; };
      graph.append(line);
    });
  }
  for (const node of nodes) {
    const { x, y } = positions.get(node.id);
    const label = node.label || node.id;
    const group = svg('g', { class: 'mc-node', 'data-kind': node.kind, transform: `translate(${x} ${y})` });
    group.append(
      svg('title', {}, `${label} · ${node.kind}${node.subtitle ? ` · ${node.subtitle}` : ''}`),
      svg('rect', { width: boxWidth, height: boxHeight, rx: 13 }),
      svg('circle', { cx: 18, cy: 20, r: 8, opacity: .15 }),
      svg('circle', { cx: 18, cy: 20, r: 3.5 }),
      svg('text', { x: 32, y: 24, class: 'mc-kind' }, node.kind),
      svg('text', { x: 14, y: 45 }, label.length > 17 ? `${label.slice(0, 16)}…` : label),
      svg('text', { x: 14, y: 64, class: 'mc-status' }, (node.subtitle || '').slice(0, 22)),
    );
    graph.append(group);
  }
  const { canvas, controls } = camera(graph, width, height, () => null, false);
  const domains = topology?.domains ?? [];
  const header = el('div', 'row',
    el('small', 'muted', `${countLabel(nodes.length, 'node')} · ${countLabel(edges.length, 'route')}`),
    ...domains.map(d => el('span', 'badge', `${d.name} (${(d.actors?.length ?? 0) + (d.agents?.length ?? 0)})`)));
  return el('div', 'stack', header, el('div', 'mc-stage', canvas, hint, controls));
}

function topology(ctx, data, correlation, composer, exit, initialTelemetry) {
  const { nodes, edges } = data.topology;
  const byId = new Map(nodes.map(node => [node.id, node]));
  const adjacent = new Map(nodes.map(node => [node.id, []]));
  function stateKeys(snapshot) {
    return new Map(Object.entries(snapshot.actorStates ?? {}).map(([name, records]) => [name, new Set(Object.keys(records))]));
  }
  function stateRecords(snapshot) {
    return new Map(Object.entries(snapshot.actorStates ?? {}).map(([name, records]) => [name, new Map(Object.entries(records))]));
  }
  let states = stateKeys(data);
  let recordsByActor = stateRecords(data);
  let overlay = 'traffic';
  let { stats, routes } = traffic(nodes, correlation ? [] : data.flights);
  let executions = correlation ? new Map() : nodeExecutions(data.flights, stats);
  let total = data.flights.length;
  let snapshotEvents = new Set(data.flights.slice(-256).map(identity));
  function mergeTelemetry(rollup) {
    if (!rollup || correlation) return;
    if (typeof rollup.totalEvents === 'number' && rollup.totalEvents > total) total = rollup.totalEvents;
    for (const [id, item] of Object.entries(rollup.nodes ?? {})) {
      const stat = stats.get(id);
      if (!stat) continue;
      if (item.events > stat.events) stat.events = item.events;
      if (item.failures > stat.failures) stat.failures = item.failures;
      if (item.timed > 0) {
        stat.serverP95Ms = item.p95Ms ?? null;
        stat.serverMaxMs = item.maxMs ?? null;
        stat.serverTimed = item.timed;
      }
      if (item.tokensCount > stat.tokensCount && item.tokens != null) {
        stat.tokens = item.tokens;
        stat.tokensCount = item.tokensCount;
      }
      if (item.costCount > stat.costCount && item.costUsd != null) {
        stat.cost = item.costUsd;
        stat.costCount = item.costCount;
      }
    }
    for (const edge of rollup.edges ?? []) {
      routes.add(JSON.stringify([edge.source, edge.target, edge.label]));
    }
  }
  mergeTelemetry(initialTelemetry);
  const connected = [];
  for (const { source, target, label } of edges) {
    if (!byId.has(source) || !byId.has(target)) continue;
    const key = JSON.stringify([source, target, label]);
    const edge = { source, target, label, key, observed: routes.has(key) };
    connected.push(edge);
    adjacent.get(source).push(edge);
    if (source !== target) adjacent.get(target).push(edge);
  }
  const panel = el('aside', 'card mc-inspector');
  panel.setAttribute('aria-label', 'Node inspector');
  panel.hidden = true;
  const detail = el('details', 'mc-detail');
  detail.open = true;
  detail.hidden = true;
  let selected, inspection, drawing, playback;
  let allNodesMode = false, allNodesDiagram = null;
  const network = correlation && flightNetwork(data.flights, byId, stats, connected);
  const progress = el('summary');
  if (network && network.nodes.length) {
    drawing = diagram(ctx, network.nodes, network.edges, network.visits, select, () => overlay);
    for (const [key, paint] of drawing.paint) paint(stats.get(key));
    detail.hidden = false;
    detail.replaceChildren(progress, drawing.stage);
  }
  function getAllNodesStage() {
    if (!allNodesDiagram) {
      allNodesDiagram = diagram(ctx, nodes, connected, null, select, () => overlay);
    }
    drawing = allNodesDiagram;
    for (const [key, paint] of drawing.paint) paint(stats.get(key));
    drawing.showRoleTasks(counts);
    drawing.mark(selected);
    detail.hidden = true;
    return allNodesDiagram.stage;
  }
  const counts = new Map(), overdue = new Map();
  function showRoleTasks(pending = []) {
    counts.clear();
    overdue.clear();
    if (!correlation && ctx.api.has('roleTasks')) {
      const now = Date.now();
      for (const { roleName, expiresAt } of pending) {
        counts.set(roleName, (counts.get(roleName) ?? 0) + 1);
        if (Date.parse(expiresAt) <= now) overdue.set(roleName, (overdue.get(roleName) ?? 0) + 1);
      }
    }
    drawing?.showRoleTasks(counts);
  }
  showRoleTasks(data.pendingRoleTasks);
  function inspect() {
    inspection?.update(stats.get(selected), states.get(selected)?.size ?? 0);
  }
  function select(id, focus = false, execution) {
    if (!execution) playback?.pause();
    selected = id;
    const node = byId.get(id);
    const related = adjacent.get(id) ?? [];
    if (!network && !allNodesMode) {
      const small = nodes.length <= 12 && connected.length <= 24;
      if (node && (!drawing || !small || drawing === allNodesDiagram)) {
        const visible = small ? connected : related.slice(0, 12);
        const ids = new Set([id, ...visible.flatMap(edge => [edge.source, edge.target])]);
        drawing = diagram(ctx, small ? nodes : [...ids].map(key => byId.get(key)), visible, null, select, () => overlay);
        for (const [key, paint] of drawing.paint) paint(stats.get(key));
        drawing.showRoleTasks(counts);
        detail.replaceChildren(el('summary', '', small ? 'Route diagram' : `Local routes · ${visible.length} of ${related.length}`),
          drawing.stage);
      }
      detail.hidden = !node;
    } else if (allNodesMode) {
      detail.hidden = true;
    }
    drawing?.mark(id);
    inspection = node && inspector(ctx, node, related, select);
    inspect();
    panel.replaceChildren(inspection?.panel ?? el('p', 'muted', 'No matching node in the current topology.'));
    if (composer) composer.hidden = true;
    panel.hidden = !node && !execution;
    map.focus(node, execution);
    if (focus && (allNodesMode || detail.open)) drawing?.buttons.get(id)?.focus();
  }
  function showStep(id, hop, index, rate, execution) {
    const key = JSON.stringify(hop);
    for (const dirty of network.seek(index)) drawing?.paint.get(dirty)?.(stats.get(dirty));
    for (const edge of connected) edge.observed = network.observed(edge.key, index);
    if (drawing) {
      const summary = drawing.highlight(key, index, rate);
      progress.textContent = `Flight network · ${summary || 'Awaiting first matched node'}`;
    }
    select(id, false, execution);
    drawing?.follow();
    return drawing?.buttons.get(id);
  }
  const sample = el('small', '', `${correlation ? 'Correlation total' : 'Flight sample'} · ${countLabel(total, 'event')}`);
  const legend = ctx.api.has('flights') ? el('div', 'row',
    el('span', 'mc-traffic', correlation ? '● Traversed routes' : '● Events / observed routes'),
    network && network.edges.some(edge => edge.first < edge.confirmed) ?
      el('span', 'mc-inferred', '┄ Inferred from topology') : null,
    correlation ? el('span', 'mc-current', '● Current step') : el('span', 'danger', '! Failures'),
    sample) : el('small', '', 'Flight overlay unavailable');
  let previousSelection;
  const compose = composer && button('Dispatch message', () => {
    if (selected !== previousSelection) composer.suggest?.(selected);
    previousSelection = selected;
    panel.hidden = true;
    composer.hidden = false;
    composer.focus();
    composer.scrollIntoView({ block: 'nearest' });
  }, 'primary');
  if (composer) {
    composer.hidden = true;
    composer.append(button('Back to inspector', () => {
      composer.hidden = true;
      panel.hidden = !selected;
      compose.focus();
    }));
  }
  const library = !correlation && ctx.api.has('flights') && recordings(ctx, (name, flights) => {
    const local = new AbortController();
    const stop = () => local.abort();
    ctx.signal.addEventListener('abort', stop, { once: true });
    const back = button('Return to live map', () => {
      stop();
      ctx.signal.removeEventListener('abort', stop);
      ctx.root.replaceChildren(workbench);
      library.browse.focus();
    });
    ctx.root.replaceChildren();
    topology({ ...ctx, signal: local.signal }, { ...data, flights }, `Local · ${name}`, null, back);
    back.focus();
  });
  const recent = [];
  function history(flights) {
    recent.splice(0, recent.length, ...flights.slice(-48).map(event => recordedNode(stats, event)));
  }
  if (!correlation) history(data.flights);
  const map = organizationMap(ctx, {
    topology: data.topology, adjacent, connected, counts, overdue, recent, stats: () => stats,
    overlay: () => overlay,
    setOverlay(next) {
      overlay = next;
      if (drawing) for (const [key, paint] of drawing.paint) paint(stats.get(key));
      map.refresh();
    },
    allNodesStage: !correlation && nodes.length < 100 ? getAllNodesStage : null,
    setAllNodes(active) {
      allNodesMode = active;
      if (!active && drawing === allNodesDiagram) drawing = null;
    },
    instances(actorId) {
      const records = recordsByActor.get(actorId);
      if (!records) return [];
      return [...records.entries()].map(([key, value]) => ({ key, value }));
    },
    executions(nodeId) {
      const byCorr = executions.get(nodeId);
      return byCorr ? [...byCorr.values()] : [];
    },
    pause: () => playback?.pause(),
  }, select, correlation);
  if (correlation) playback = replay(ctx, correlation, data.flights, stats, showStep, exit, drawing?.scene);
  const requested = ctx.params.get('actor');
  if (!correlation && byId.has(requested)) select(requested);
  const workbench = el('div', 'mc-workbench',
    el('section', 'card mc-map', el('div', 'row mc-toolbar', el('h2', '', `${countLabel(nodes.length, 'node')} · ${countLabel(connected.length, 'route')}`),
      library?.browse, compose),
    library?.tray, detail, playback?.node, map.root, el('div', 'row', legend)), panel, composer);
  ctx.root.append(workbench);

  return async (events, snapshot, rollup) => {
    const dirty = new Set(), packets = new Set();
    const previous = total;
    if (snapshot) {
      const known = snapshotEvents;
      showRoleTasks(snapshot.pendingRoleTasks);
      ({ stats, routes } = traffic(nodes, snapshot.flights));
      executions = nodeExecutions(snapshot.flights, stats);
      history(snapshot.flights);
      states = stateKeys(snapshot);
      recordsByActor = stateRecords(snapshot);
      total = snapshot.flights.length;
      snapshotEvents = new Set(snapshot.flights.slice(-256).map(identity));
      if (rollup) mergeTelemetry(rollup);
      // Embedded hosts have no event stream, so successive snapshots supply the moving packets.
      if (ctx.embedded) for (const flight of snapshot.flights) {
        const hop = !known.has(identity(flight)) && recordedRoute(flight, recordedNode(stats, flight));
        if (hop) packets.add(JSON.stringify(hop));
      }
      for (const id of byId.keys()) dirty.add(id);
    } else {
      routes.clear();
    }
    for (const { eventType, payload } of events) {
      const value = payload?.data;
      if (!value) continue;
      if (eventType === 'flight') {
        if (snapshotEvents.delete(identity(value))) continue;
        total++;
        const id = record(stats, routes, value);
        dirty.add(id);
        recent.push(id);
        if (recent.length > 48) recent.shift();
        const corr = value.correlationId ?? value.correlation_id ?? payload?.correlationId;
        if (id && corr) {
          let byCorr = executions.get(id);
          if (!byCorr) executions.set(id, byCorr = new Map());
          const prev = byCorr.get(corr) ?? { correlation: corr, count: 0, failures: 0, maxLatency: null, lastTime: null };
          prev.count++;
          const kind = value.eventKind ?? value.event_kind;
          if (/(^|_)(FAIL(?:ED|URE)?|ERROR|DEAD|VIOLATION|TIMEOUT|EXCEEDED|LOST|REMOVED)(_|$)/i.test(kind)) prev.failures++;
          const { latency } = eventReadings(value);
          if (latency != null && (prev.maxLatency == null || latency > prev.maxLatency)) prev.maxLatency = latency;
          if (value.timestamp) prev.lastTime = value.timestamp;
          byCorr.delete(corr);
          executions.set(id, new Map([[corr, prev], ...[...byCorr].slice(0, 11)]));
        }
      } else if (eventType === 'packet') {
        packets.add(JSON.stringify([value.from, value.to, value.label]));
      } else if (eventType === 'node_status' && stats.has(value.nodeId)) {
        const stat = stats.get(value.nodeId);
        stat.tone = value.status;
        stat.status = [value.status, value.badge].filter(Boolean).join(' · ');
        dirty.add(value.nodeId);
      } else if (eventType === 'actor_state' && byId.has(value.actorName) && typeof value.key === 'string') {
        if (!states.has(value.actorName)) states.set(value.actorName, new Set());
        states.get(value.actorName).add(value.key);
        if (!recordsByActor.has(value.actorName)) recordsByActor.set(value.actorName, new Map());
        recordsByActor.get(value.actorName).set(value.key, value.state ?? value.value ?? {});
        dirty.add(value.actorName);
      }
    }
    for (const id of dirty) drawing?.paint.get(id)?.(stats.get(id));
    if (previous !== total) sample.textContent = `Flight sample · ${countLabel(total, 'event')}`;
    for (const key of packets) routes.add(key);
    if (snapshot || routes.size) connected.forEach(edge => {
      const observed = routes.has(edge.key);
      if (!snapshot && !observed) return;
      edge.observed = observed;
      if (edge.source === selected || edge.target === selected) dirty.add(selected);
    });
    drawing?.update(snapshot ? packets : routes, Boolean(snapshot));
    if (dirty.has(selected)) inspect();
    if (!snapshot && ctx.api.has('roleTasks') && events.some(roleTaskChanged)) {
      const { pendingRoleTasks } = await readRoleTasks(ctx);
      if (!ctx.signal.aborted) showRoleTasks(pendingRoleTasks);
    }
    if (!snapshot && events.some(e => e.eventType === 'telemetry_tick') && ctx.api.has('telemetry') && typeof ctx.api.telemetry === 'function') {
      const rollup = await ctx.api.telemetry(ctx.org.id, ctx.signal);
      if (!ctx.signal.aborted && rollup) {
        mergeTelemetry(rollup);
        for (const id of byId.keys()) drawing?.paint.get(id)?.(stats.get(id));
        sample.textContent = `Flight sample · ${countLabel(total, 'event')}`;
        connected.forEach(edge => { if (routes.has(edge.key)) edge.observed = true; });
        drawing?.update(routes, false);
        if (selected) inspect();
      }
    }
    map.refresh();
  };
}

function input(value = '') {
  const field = el('input');
  field.required = true;
  field.value = value;
  return field;
}

function dispatch(ctx, { defaultEntry, scenarios = [], dispatchSchema, topology }) {
  const { api, signal, org } = ctx;
  const entries = [defaultEntry, ...scenarios].filter(Boolean);
  const routes = dispatchSchema?.routes ?? entries;
  const composer = el('aside', 'card stack mc-composer', el('h2', '', 'Dispatch message'));
  composer.tabIndex = -1;
  composer.setAttribute('aria-label', 'Dispatch message');
  if (!routes.length) {
    composer.append(el('p', 'muted', 'This organization declares no external message routes.'));
    return composer;
  }
  const messages = new Map(dispatchSchema?.messages.map(message => [message.name, message.fields]));
  const enums = new Map(dispatchSchema?.enums.map(item => [item.name, item.values]));
  if (!dispatchSchema && defaultEntry?.fields) messages.set(defaultEntry.msgType,
    defaultEntry.fields.map(field => ({ name: field.name, typeName: field.typeName ?? field.type })));
  const sender = el('select'), target = el('select'), type = el('select');
  const custom = input();
  custom.setAttribute('aria-label', 'Custom sender');
  custom.placeholder = 'External sender name';
  const wildcard = routes.some(route => route.externalSender === '*');
  const known = new Set(routes.map(route => route.externalSender).filter(name => name && name !== '*'));
  if (wildcard) {
    for (const node of topology?.nodes ?? [])
      if (node.kind === 'external' && node.metadata?.role === 'External Source') known.add(node.id);
    for (const entry of scenarios) if (entry.externalSender && entry.externalSender !== '*') known.add(entry.externalSender);
  }
  const compatible = name => routes.filter(route => route.externalSender === name || route.externalSender === '*');
  const presets = el('select', '', new Option('Custom message', ''));
  const slot = el('div');
  const result = el('div');
  result.setAttribute('role', 'status');
  const report = message => result.replaceChildren(...(message ? [el('span', 'danger', message)] : []));
  const drafts = new Map();
  let editor;
  function options(select, values, preferred) {
    const names = [...new Set(values)];
    select.replaceChildren(...names.map(name => new Option(name === '*' ? 'Other sender…' : name, name)));
    select.value = names.includes(preferred) ? preferred : names[0];
  }
  function choose(entry, preset = '') {
    const sources = [...known];
    if (wildcard) sources.push('*');
    options(sender, sources, entry.externalSender);
    custom.disabled = custom.hidden = sender.value !== '*';
    const available = compatible(sender.value);
    options(target, available.map(route => route.targetActor), entry.targetActor);
    options(type, available.filter(route => route.targetActor === target.value).map(route => route.msgType), entry.msgType);
    presets.value = preset;
    const key = JSON.stringify([sender.value, target.value, type.value, preset]);
    if (!drafts.has(key)) drafts.set(key, payloadEditor(messages.get(type.value), enums, entry.payload ?? {}, report));
    editor = drafts.get(key);
    slot.replaceChildren(editor.panel);
    report('');
  }
  scenarios.forEach((entry, i) => {
    if (compatible(entry.externalSender).some(route => route.targetActor === entry.targetActor && route.msgType === entry.msgType))
      presets.append(new Option(entry.title || entry.msgType, String(i)));
  });
  presets.onchange = () => choose(scenarios[presets.value] ?? defaultEntry ?? routes[0], presets.value);
  sender.onchange = target.onchange = type.onchange = () => choose({
    externalSender: sender.value, targetActor: target.value, msgType: type.value,
  });
  choose(defaultEntry ?? routes[0]);
  composer.suggest = id => {
    const route = routes.find(item => item.targetActor === id || item.externalSender === id);
    if (route && id !== target.value && id !== sender.value)
      choose({ ...route, externalSender: route.externalSender === '*' ? sender.value : route.externalSender });
  };
  const submit = el('button', 'primary', 'Review message');
  const form = el('form', 'stack', presets.children.length > 1 ? el('label', '', 'Scenario', presets) : null,
    el('div', 'mc-destination', el('label', '', 'External sender', sender), custom,
      el('label', '', 'Target actor', target), el('label', '', 'Message type', type)),
    slot, result, submit);
  form.onsubmit = async event => {
    event.preventDefault();
    if (submit.disabled || signal.aborted) return;
    result.replaceChildren();
    try {
      const correlationId = crypto.randomUUID();
      const body = { correlationId, externalSender: custom.hidden ? sender.value : custom.value.trim(),
        targetActor: target.value, msgType: type.value, payload: editor.value(correlationId) };
      if (!body.externalSender || !body.targetActor || !body.msgType) throw new Error('Fill in all message fields.');
      if (!await ctx.confirmAction({ context: org.name || org.id, title: `Send ${body.msgType}?`,
        detail: `${body.externalSender} → ${body.targetActor}\nThis may trigger external effects.`,
        payload: body.payload, action: 'Send message' })) return;
      submit.disabled = true;
      result.textContent = 'Sending…';
      const response = await api.post('/api/dispatch', body, signal);
      if (response?.ok === false) throw new Error(response.error || 'Dispatch rejected');
      result.replaceChildren(`Accepted · ${response.correlationId}`, response.receiptId ? ` · Receipt ${response.receiptId}` : '');
    } catch (error) {
      if (!signal.aborted) report(error.message);
    } finally {
      submit.disabled = false;
    }
  };
  composer.append(form);
  return composer;
}

function lookup(ctx) {
  const { api, org, signal, params } = ctx;
  const actor = input(params.get('actor') ?? ''), key = input(params.get('key') ?? '');
  const result = el('div');
  result.setAttribute('role', 'status');
  const submit = el('button', '', 'Look up state');
  const form = el('form', 'row', el('label', '', 'Actor', actor), el('label', '', 'Exact key', key), submit);
  form.onsubmit = async event => {
    event.preventDefault();
    if (submit.disabled || signal.aborted) return;
    submit.disabled = true;
    result.textContent = 'Looking up state…';
    try {
      const path = api.path(org.id, `state/${encodeURIComponent(actor.value)}/${encodeURIComponent(key.value)}`);
      result.replaceChildren(json(await api.get(path, signal)));
    } catch (error) {
      if (!signal.aborted) result.replaceChildren(el('p', 'danger', error.message));
    } finally {
      submit.disabled = false;
    }
  };
  ctx.root.append(el('section', 'card stack', el('h2', '', 'Look up persisted state'), form, result));
}

function state(ctx, { topology, actorStates }) {
  const { api, params } = ctx;
  function recordsByActor(records) {
    return new Map(Object.entries(records).map(([name, fields]) => [name, new Map(Object.entries(fields))]));
  }
  let states = recordsByActor(actorStates);
  const actors = new Set(states.keys());
  for (const node of topology?.nodes ?? []) if (node.kind === 'actor') actors.add(node.id);
  const scope = el('select');
  scope.append(new Option('All actors', ''));
  const requested = params.get('actor');
  if (requested) actors.add(requested);
  for (const name of [...actors].sort()) scope.append(new Option(name, name));
  scope.value = requested || '';
  const search = input(params.get('key') ?? '');
  search.type = 'search';
  search.required = false;
  const count = el('p', 'muted'), list = el('div', 'stack');
  count.setAttribute('role', 'status');
  let limit = 30;
  const more = button('Load more keys', () => {
    limit += 30;
    show();
  });
  const matches = new Map();
  let cards = new Map();
  let term;
  function match(actor, key, fields) {
    if (scope.value && scope.value !== actor) return;
    const id = JSON.stringify([actor, key]);
    if (!term || `${actor} ${key} ${JSON.stringify(fields)}`.toLowerCase().includes(term))
      matches.set(id, { actor, key, fields });
    else matches.delete(id);
  }
  function filter() {
    term = search.value.toLowerCase().trim();
    matches.clear();
    for (const [actor, records] of states)
      for (const [key, fields] of records) match(actor, key, fields);
    show();
  }
  function show() {
    count.textContent = matches.size ? `${matches.size} matching keys` : term ? 'No matching keys' : 'No state in this snapshot';
    const visible = new Map();
    for (const [id, { actor, key, fields }] of matches) {
      if (visible.size >= limit) break;
      let card = cards.get(id);
      if (!card) {
        const row = el('div', 'row', el('h3', '', actor), el('code', 'badge', key || '(empty key)'));
        if (topology) row.append(link(ctx, 'map', 'Map', actor));
        if (api.has('flights')) row.append(link(ctx, 'flights', 'Flights', actor));
        const content = json(fields);
        card = { node: el('article', 'card', row, content), content, fields };
      } else if (card.fields !== fields) {
        card.content.textContent = JSON.stringify(fields, null, 2);
        card.fields = fields;
      }
      visible.set(id, card);
    }
    cards = visible;
    const children = [...cards.values()].map(card => card.node);
    if (matches.size > limit) children.push(more);
    if (children.length !== list.children.length || children.some((node, i) => list.children[i] !== node))
      list.replaceChildren(...children);
  }
  scope.onchange = search.oninput = () => {
    limit = 30;
    filter();
  };
  filter();
  ctx.root.append(el('section', 'card stack', el('h2', '', 'Actor state'),
    el('div', 'grid', el('label', '', 'Actor', scope), el('label', '', 'Search keys, fields and values', search)), count), list);
  function addActor(name) {
    if (!actors.has(name)) {
      actors.add(name);
      scope.append(new Option(name, name));
    }
  }
  return (events, snapshot) => {
    if (snapshot) {
      states = recordsByActor(snapshot.actorStates);
      for (const name of states.keys()) addActor(name);
      return filter();
    }
    let changed = false;
    for (const { eventType, payload } of events) {
      if (eventType !== 'actor_state') continue;
      const { actorName, key, state } = payload?.data ?? {};
      if (typeof actorName !== 'string' || typeof key !== 'string' || state == null) continue;
      addActor(actorName);
      if (!states.has(actorName)) states.set(actorName, new Map());
      states.get(actorName).set(key, state);
      if (scope.value && scope.value !== actorName) continue;
      match(actorName, key, state);
      changed = true;
    }
    if (changed) show();
  };
}

function structure({ topology, dispatchSchema }) {
  return JSON.stringify([topology?.nodes, topology?.edges, topology?.domains, dispatchSchema]);
}

export async function render(ctx) {
  const { page, api, org, root, signal } = ctx;
  if (page === 'inbox') return renderInbox(ctx);
  if (!org) return root.append(el('p', 'empty', 'Select an available organization to explore.'));
  if (page === 'state' && !api.has('state')) {
    root.append(el('p', 'empty', 'This host does not expose bulk actor state.'));
    if (api.has('keyedState')) lookup(ctx);
    return;
  }
  if (page === 'map' && !api.has('topology') && !api.has('bootstrap')) {
    root.append(el('p', 'empty', 'Topology is unavailable on this host. ', link(ctx, 'state', 'Explore state')));
    return;
  }
  const correlation = page === 'map' && api.has('flights') && ctx.params.get('correlation');
  const canQueryFlights = typeof api.queryFlights === 'function' && (api.info.mode !== 'visualizer' || api.has('correlations'));
  const [data, fullLog, initialTelemetry] = await Promise.all([
    api.snapshot(org.id, signal),
    correlation
      ? (canQueryFlights
        ? api.queryFlights(org.id, { correlationId: correlation, limit: 2000 }, signal)
        : api.info.mode === 'control' ? api.get(api.path(org.id, 'flights'), signal) : null)
      : null,
    !correlation && page === 'map' && api.has('telemetry') && typeof api.telemetry === 'function'
      ? api.telemetry(org.id, signal)
      : null,
  ]);
  signal.throwIfAborted();
  const initialStructure = structure(data);
  let update;
  if (page === 'state') {
    update = state(ctx, data);
    if (api.info.mode !== 'visualizer') lookup(ctx);
  } else {
    if (correlation) {
      const flights = (fullLog ?? data.flights).filter(row => (row.correlationId ?? row.correlation_id) === correlation);
      topology(ctx, { ...data, flights, topology: data.topology ?? { nodes: [], edges: [] } }, correlation);
      return;
    }
    const composer = api.has('dispatch') && api.info.mode !== 'control' ? dispatch(ctx, data) : null;
    if (data.topology?.nodes?.length) update = topology(ctx, data, null, composer, null, initialTelemetry);
    else root.append(el('div', 'mc-workbench', el('p', 'empty', 'No topology nodes in this snapshot.'), composer));
  }
  return async events => {
    signal.throwIfAborted();
    if (events.some(event => event.eventType === 'resync')) {
      const [snapshot, rollup] = await Promise.all([
        api.snapshot(org.id, signal),
        page === 'map' && !correlation && api.has('telemetry') && typeof api.telemetry === 'function'
          ? api.telemetry(org.id, signal) : null,
      ]);
      signal.throwIfAborted();
      if (structure(snapshot) !== initialStructure) return false;
      await update?.([], snapshot, rollup);
      return true;
    }
    await update?.(events);
    return true;
  };
}
