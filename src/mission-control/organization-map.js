import { button, countLabel, el } from './ui.js';
import { formatMs, formatUsd } from './evidence.js';
import { mapLinks } from './map-links.js';

function summarizeLatencies(latencies) {
  if (!latencies.length) return { p95: null, max: null, timed: 0 };
  const sorted = [...latencies].sort((a, b) => a - b);
  return {
    p95: sorted[Math.ceil(sorted.length * 0.95) - 1],
    max: sorted[sorted.length - 1],
    timed: sorted.length,
  };
}

function summarizeNodeLatency(stat) {
  const localCount = stat?.latencies?.length ?? 0;
  const serverTimed = stat?.serverTimed ?? 0;
  if (serverTimed > localCount && stat?.serverP95Ms != null) {
    return { p95: stat.serverP95Ms, max: stat.serverMaxMs ?? stat.serverP95Ms, timed: serverTimed };
  }
  if (localCount) return summarizeLatencies(stat.latencies);
  return { p95: null, max: null, timed: 0 };
}

function previewState(value) {
  if (!value || typeof value !== 'object') return String(value ?? '');
  const entries = Object.entries(value).slice(0, 3);
  if (!entries.length) return 'Empty state';
  return entries.map(([k, v]) => `${k}: ${typeof v === 'object' ? JSON.stringify(v) : v}`).join(' · ').slice(0, 80);
}

const types = new Map([
  ['external', 'World'], ['actor', 'Actors'], ['judge', 'Judges & decisions'],
  ['decision', 'Judges & decisions'], ['tool', 'Tools & memory'], ['memory', 'Tools & memory'],
  ['role', 'Roles'], ['agent', 'AI agents'],
]);
const tones = ['accent', 'green', 'violet', 'accent', 'amber', 'violet'];
const categories = [...new Set(types.values())];
const pageSize = 12;

function membership({ nodes, domains = [] }) {
  const byId = new Map(nodes.map(node => [node.id, node]));
  const byType = new Map(categories.map(name => [name, []]));
  const byDomain = new Map();
  const assigned = new Set();
  for (const node of nodes) {
    const name = types.get(node.kind) ?? 'Other';
    if (!byType.has(name)) byType.set(name, []);
    byType.get(name).push(node);
  }
  for (const [name, members] of byType) if (!members.length) byType.delete(name);
  for (const domain of domains) {
    const ids = new Set();
    for (const id of domain.actors ?? []) if (byId.get(id)?.kind === 'actor') ids.add(id);
    for (const id of domain.agents ?? []) if (byId.get(id)?.kind === 'agent') ids.add(id);
    if (!ids.size) continue;
    byDomain.set(domain.name, [...ids].map(id => byId.get(id)));
    for (const id of ids) assigned.add(id);
  }
  if (assigned.size && assigned.size < nodes.length) {
    byDomain.set(null, nodes.filter(node => !assigned.has(node.id)));
  }
  return { byId, byType, byDomain };
}

function connections(groups, edges) {
  const indices = new Map(), pairs = new Map();
  groups.forEach(([, members], i) => {
    for (const node of members) {
      if (!indices.has(node.id)) indices.set(node.id, []);
      indices.get(node.id).push(i);
    }
  });
  for (const edge of edges) {
    for (const a of indices.get(edge.source) ?? []) {
      for (const b of indices.get(edge.target) ?? []) {
        if (a === b) continue;
        const from = Math.min(a, b), to = Math.max(a, b), key = `${from}:${to}`;
        if (!pairs.has(key)) pairs.set(key, { from, to, edges: [] });
        const bundle = pairs.get(key);
        if (bundle.edges.at(-1) !== edge) bundle.edges.push(edge);
      }
    }
  }
  return [...pairs.values()];
}

export function organizationMap(ctx, model, select, correlation) {
  const { topology, adjacent, connected, counts, overdue, recent, stats } = model;
  const { byId, byType, byDomain } = membership(topology);
  const root = el('div', 'mc-atlas');
  const crumbs = el('div', 'row mc-crumbs'), modes = el('div', 'row mc-modes');
  const overlays = el('div', 'row mc-modes mc-overlays');
  const search = el('input'), results = el('div', 'mc-matches');
  search.type = 'search';
  search.onfocus = model.pause;
  search.placeholder = 'Find a node';
  search.setAttribute('aria-label', 'Find a node');
  const body = el('div', 'mc-projection');
  const flights = ctx.api.has('flights');
  const getOverlay = () => model.overlay?.() ?? 'traffic';
  const overlayButtons = new Map();
  if (flights && model.setOverlay) {
    for (const [id, title] of [['traffic', 'Traffic'], ['latency', 'Latency'], ['cost', 'Cost']]) {
      const btn = button(title, () => {
        model.setOverlay(id);
        for (const [key, b] of overlayButtons) b.setAttribute('aria-pressed', key === id);
      });
      btn.setAttribute('aria-pressed', id === getOverlay());
      overlayButtons.set(id, btn);
      overlays.append(btn);
    }
  }
  root.append(el('div', 'row mc-navigation', crumbs, modes, overlayButtons.size ? overlays : null, el('div', 'mc-find', search, results)), body);
  const updates = [];
  const defaultAllNodes = Boolean(topology.nodes.length < 100 && model.allNodesStage);
  let groups = byType, showAll = defaultAllNodes, path = [], page = 0, selected, links, execution;
  if (showAll) model.setAllNodes?.(true);
  const groupLabel = name => name ?? 'Unassigned';
  const secondary = () => groups === byType ? byDomain : byType;
  const label = node => node.label || node.id;
  function go(next, index = 0) {
    clearSearch();
    path = next;
    page = index;
    select();
    root.focus();
  }
  root.tabIndex = -1;
  function mode(title, source) {
    const action = button(title, () => {
      showAll = false;
      model.setAllNodes?.(false);
      groups = source;
      go([]);
    });
    modes.append(action);
    return action;
  }
  const typeMode = mode('Type', byType);
  const domainMode = byDomain.size ? mode('Domain', byDomain) : null;
  const allNodesMode = topology.nodes.length < 100 && model.allNodesStage ? button('All nodes', () => {
    showAll = true;
    model.setAllNodes?.(true);
    go([]);
  }) : null;
  if (allNodesMode) modes.append(allNodesMode);
  function clearSearch() {
    search.value = '';
    results.replaceChildren();
  }
  function open(id) {
    clearSearch();
    select(id);
    root.focus({ preventScroll: true });
  }
  search.oninput = () => {
    const query = search.value.trim().toLowerCase();
    const matches = [];
    if (query) {
      const exact = byId.get(search.value.trim()) ?? topology.nodes.find(n => n.id.toLowerCase() === query);
      const add = node => matches.push(button(`${label(node)} · ${node.kind}`, () => open(node.id)));
      if (exact) add(exact);
      for (const node of topology.nodes) {
        if (node === exact || !`${node.id} ${label(node)} ${node.kind}`.toLowerCase().includes(query)) continue;
        add(node);
        if (matches.length === 8) break;
      }
      if (!matches.length) matches.push(el('small', '', 'No matching nodes'));
    }
    results.replaceChildren(...matches);
  };
  root.onkeydown = event => {
    if (event.isComposing) return;
    if (event.key === 'Enter' && event.target === search) results.firstElementChild?.click();
    if (event.key !== 'Escape') return;
    if (search.value) clearSearch();
    else if (selected) go(path, page);
    else if (path.length) go(path.slice(0, -1));
  };
  function roleTaskBadge(node) {
    if (correlation || node.kind !== 'role' || !ctx.api.has('roleTasks')) return null;
    const link = el('a', 'mc-pending');
    link.href = `#inbox?${new URLSearchParams({ org: ctx.org.id, role: node.id })}`;
    updates.push(() => {
      const n = counts.get(node.id) ?? 0;
      link.hidden = !n;
      link.textContent = `${n} pending →`;
      link.setAttribute('aria-label', `Review ${n} pending role task${n === 1 ? '' : 's'} for ${node.id}`);
    });
    return link;
  }
  function card(node, primary = false) {
    const detail = el('small');
    const kind = el('small', 'mc-kind', node.kind);
    const name = el('strong', '', label(node));
    const content = primary ? el('div', 'mc-hero', kind, name, detail) : button('', () => open(node.id));
    if (!primary) content.append(kind, name, detail);
    const card = el('div', 'mc-person', content, roleTaskBadge(node));
    card.setAttribute('data-kind', node.kind);
    updates.push(() => {
      const stat = stats().get(node.id);
      const overlay = getOverlay();
      if (overlay === 'latency') {
        const { p95, max, timed } = summarizeNodeLatency(stat);
        const heat = p95 == null ? '' : p95 >= 2000 ? 'hot' : p95 >= 500 ? 'warm' : 'cool';
        card.setAttribute('data-heat', heat);
        detail.textContent = p95 != null
          ? `P95 ${formatMs(p95)} · max ${formatMs(max)} (${timed})`
          : 'No latency measured';
        detail.className = heat === 'hot' ? 'danger' : heat === 'warm' ? 'mc-current' : '';
      } else if (overlay === 'cost') {
        const cost = stat.costCount > 0 ? stat.cost : null;
        const tokens = stat.tokensCount > 0 ? stat.tokens : null;
        const heat = cost != null && cost >= 0.1 ? 'hot' : (cost != null && cost > 0) || (tokens != null && tokens >= 2000) ? 'warm' : '';
        card.setAttribute('data-heat', heat);
        detail.textContent = [cost != null && formatUsd(cost), tokens != null && `${tokens.toLocaleString()} tok`].filter(Boolean).join(' · ')
          || 'No usage measured';
        detail.className = heat === 'hot' ? 'danger' : heat === 'warm' ? 'mc-current' : '';
      } else {
        card.removeAttribute('data-heat');
        detail.textContent = [stat.status || node.subtitle, flights ? countLabel(stat.events, 'event') : '',
          stat.failures ? countLabel(stat.failures, 'failure') : ''].filter(Boolean).join(' · ');
        detail.className = stat.failures || stat.tone === 'error' ? 'danger' : '';
      }
    });
    return card;
  }
  function pager(parent, index, size, total, change) {
    if (total <= size) return;
    const prev = button('Previous', () => change(index - 1)), next = button('Next', () => change(index + 1));
    prev.disabled = !index;
    next.disabled = (index + 1) * size >= total;
    parent.append(el('div', 'row mc-pages', prev,
      el('small', '', `${index * size + 1}–${Math.min(total, (index + 1) * size)} of ${total}`), next));
  }
  const offsets = new Map();
  function neighbors(title, ids) {
    const section = el('div', 'mc-neighbors');
    const index = offsets.get(title) ?? 0;
    const list = ids.slice(index * 3, index * 3 + 3);
    section.append(el('h3', '', `${title} · ${ids.length}`), ...list.map(id => card(byId.get(id))));
    pager(section, index, 3, ids.length, next => {
      offsets.set(title, next);
      render();
    });
    return section;
  }
  function recorded(title, event, delta) {
    const section = el('div', 'mc-neighbors', el('h3', '', title));
    if (!event) return section;
    const action = button('', () => execution.seek(delta));
    action.append(el('small', '', event.eventKind ?? event.event_kind), el('strong', '', event.principal));
    section.append(el('div', 'mc-person', action));
    return section;
  }
  function focusView(node) {
    if (execution) {
      body.append(el('div', 'mc-focus', recorded('Previous event', execution.previous, -1),
        node ? card(node, true) : el('p', 'muted', 'Unknown node in current topology'),
        recorded('Next event', execution.next, 1)));
      if (node) body.append(button('Explore dependencies', () => open(node.id), 'mc-dependencies'));
      return;
    }
    const incoming = new Set(), outgoing = new Set();
    for (const edge of adjacent.get(node.id)) {
      if (edge.source === node.id) outgoing.add(edge.target);
      if (edge.target === node.id) incoming.add(edge.source);
    }
    body.append(el('div', 'mc-focus', neighbors('Upstream', [...incoming]), card(node, true),
      neighbors('Downstream', [...outgoing])));
    const drill = el('div', 'mc-drilldown');
    const instancesHost = el('div', 'mc-drill-section');
    const executionsHost = el('div', 'mc-drill-section');
    const navigate = ctx.navigate ?? (hash => { if (globalThis.location) globalThis.location.hash = hash; });
    updates.push(() => {
      const sections = [];
      if (node.kind === 'actor' && ctx.api.has('state') && model.instances) {
        const list = model.instances(node.id);
        const visible = list.slice(0, 6);
        const stateHash = `#state?${new URLSearchParams({ org: ctx.org.id, actor: node.id })}`;
        instancesHost.replaceChildren(
          el('h3', '', `Keyed instances · ${list.length}`),
          ...(visible.length
            ? visible.map(({ key, value }) => {
              const btn = button('', () => navigate(stateHash), 'mc-drill-item');
              btn.append(el('strong', '', key), el('small', 'muted', previewState(value)));
              return btn;
            })
            : [el('small', 'muted', 'No keyed instances')]));
        sections.push(instancesHost);
      }
      if (flights && model.executions) {
        const list = model.executions(node.id);
        const visible = list.slice(0, 6);
        executionsHost.replaceChildren(
          el('h3', '', `Recent executions · ${list.length}`),
          ...(visible.length
            ? visible.map(({ correlation: corr, count, failures, maxLatency }) => {
              const mapHash = `#map?${new URLSearchParams({ org: ctx.org.id, correlation: corr })}`;
              const btn = button('', () => navigate(mapHash), 'mc-drill-item');
              const meta = [
                countLabel(count, 'event'),
                failures ? countLabel(failures, 'failure') : null,
                maxLatency != null ? `max ${formatMs(maxLatency)}` : null,
              ].filter(Boolean).join(' · ');
              btn.append(el('strong', '', corr), el('small', failures ? 'danger' : 'muted', meta));
              return btn;
            })
            : [el('small', 'muted', 'No recorded executions')]));
        sections.push(executionsHost);
      }
      drill.replaceChildren(...sections);
      drill.hidden = !sections.length;
    });
    body.append(drill);
  }
  function tile([name, members], i) {
    const status = el('small'), events = el('small'), chart = el('span', 'mc-history');
    const action = button('', () => go([...path, name]), 'mc-tile');
    const category = path.length ? secondary() : groups;
    const color = category === byType ? categories.indexOf(name) : i;
    action.style.setProperty('--tone', `var(--${tones[color] ?? tones[i]})`);
    const ids = new Set(members.map(node => node.id));
    const bars = Array.from({ length: 16 }, () => el('i'));
    chart.append(...bars);
    chart.setAttribute('aria-hidden', 'true');
    chart.title = 'Recent flight activity · Three events per bar';
    action.append(el('strong', '', groupLabel(name)),
      el('span', 'mc-count', el('b', '', members.length), members.length === 1 ? 'node' : 'nodes', events),
      chart, status);
    updates.push(() => {
      const overlay = getOverlay();
      let total = 0, failures = 0, pending = 0, errors = 0, expired = 0;
      let tokens = 0, tokensCount = 0, cost = 0, costCount = 0;
      const latencies = [];
      let rollupP95 = null, rollupMax = null, rollupTimed = 0;
      for (const { id } of members) {
        const stat = stats().get(id);
        total += stat.events;
        failures += stat.failures;
        if (stat.tone === 'error') errors++;
        pending += counts.get(id) ?? 0;
        expired += overdue.get(id) ?? 0;
        const localCount = stat.latencies?.length ?? 0;
        if ((stat.serverTimed ?? 0) > localCount && stat.serverP95Ms != null) {
          rollupTimed += stat.serverTimed;
          if (rollupP95 == null || stat.serverP95Ms > rollupP95) rollupP95 = stat.serverP95Ms;
          const m = stat.serverMaxMs ?? stat.serverP95Ms;
          if (rollupMax == null || m > rollupMax) rollupMax = m;
        } else if (localCount) {
          latencies.push(...stat.latencies);
        }
        if (stat.tokensCount > 0) { tokens += stat.tokens; tokensCount += stat.tokensCount; }
        if (stat.costCount > 0) { cost += stat.cost; costCount += stat.costCount; }
      }
      chart.hidden = !recent.length;
      for (let j = 0; j < bars.length; j++) {
        const start = recent.length - (bars.length - j) * 3;
        let hits = 0;
        for (let k = start; k < start + 3; k++) if (ids.has(recent[k])) hits++;
        bars[j].style.height = `${2 + hits * 6}px`;
      }
      if (overlay === 'latency') {
        const local = summarizeLatencies(latencies);
        const p95 = local.p95 != null && rollupP95 != null ? Math.max(local.p95, rollupP95) : (local.p95 ?? rollupP95);
        const max = local.max != null && rollupMax != null ? Math.max(local.max, rollupMax) : (local.max ?? rollupMax);
        const timed = local.timed + rollupTimed;
        const heat = p95 == null ? '' : p95 >= 2000 ? 'hot' : p95 >= 500 ? 'warm' : 'cool';
        action.setAttribute('data-heat', heat);
        events.textContent = p95 != null ? `P95 ${formatMs(p95)}` : 'No latency';
        status.className = heat === 'hot' ? 'danger' : heat === 'warm' ? 'mc-current' : '';
        status.textContent = p95 != null
          ? `Max ${formatMs(max)} · ${timed} timed event${timed === 1 ? '' : 's'}`
          : 'No latency measured';
      } else if (overlay === 'cost') {
        const heat = costCount > 0 && cost >= 0.1 ? 'hot' : (costCount > 0 && cost > 0) || tokens >= 2000 ? 'warm' : '';
        action.setAttribute('data-heat', heat);
        events.textContent = costCount > 0 ? formatUsd(cost) : tokensCount > 0 ? `${tokens.toLocaleString()} tok` : 'No usage';
        status.className = heat === 'hot' ? 'danger' : heat === 'warm' ? 'mc-current' : '';
        status.textContent = [
          costCount > 0 && `${formatUsd(cost)} reported`,
          tokensCount > 0 && `${tokens.toLocaleString()} tokens`,
        ].filter(Boolean).join(' · ') || 'No usage measured';
      } else {
        action.removeAttribute('data-heat');
        events.textContent = flights ? countLabel(total, 'event') : '';
        status.className = failures || errors ? 'danger' : pending ? 'mc-current' : '';
        status.textContent = [failures && countLabel(failures, 'failure'), errors && `${errors} in error`,
          pending && `${pending} pending`, expired && `${expired} overdue`].filter(Boolean).join(' · ') ||
          (total ? 'No failures in sample' : flights ? 'No observed events' : 'Flight data unavailable');
      }
    });
    return action;
  }
  function overview(entries) {
    const visible = entries.slice(page * 6, page * 6 + 6);
    const cards = visible.map(tile);
    const board = el('div', 'mc-groups', ...cards);
    body.append(board);
    links = mapLinks(board, cards, connections(visible, connected), ctx.signal);
    pager(body, page, 6, entries.length, index => go(path, index));
    body.append(el('small', 'mc-guide', 'Select a group to explore · Line width shows route count · Dashed lines indicate observed routes'));
  }
  function rail() {
    const entries = [...groups];
    const active = entries.findIndex(([name, members]) => selected ? members.includes(selected) : name === path[0]);
    const start = Math.max(0, Math.floor(active / 6) * 6);
    const chips = el('div', 'row mc-groups-rail');
    for (const [name, members] of entries.slice(start, start + 6)) {
      const chip = button(`${groupLabel(name)} · ${members.length}`, () => go([name]));
      if (selected ? members.includes(selected) : name === path[0]) chip.setAttribute('aria-current', 'true');
      chips.append(chip);
    }
    return chips;
  }
  function render() {
    links?.dispose();
    links = null;
    updates.length = 0;
    typeMode.setAttribute('aria-pressed', !showAll && groups === byType);
    domainMode?.setAttribute('aria-pressed', !showAll && groups === byDomain);
    allNodesMode?.setAttribute('aria-pressed', showAll);
    crumbs.replaceChildren(button('Organization', () => go([])));
    path.forEach((name, i) => crumbs.append(button(groupLabel(name), () => go(path.slice(0, i + 1)))));
    body.replaceChildren();
    if (showAll && !execution) {
      if (selected) crumbs.append(el('strong', '', label(selected)));
      const stage = model.allNodesStage();
      if (stage) body.append(stage);
      refresh();
      return;
    }
    if (path.length || selected || execution) body.append(rail());
    if (selected || execution) {
      crumbs.append(el('strong', '', execution ? 'Execution' : label(selected)), button('↑ Back', () => go(path, page)));
      focusView(selected);
    } else if (!path.length) {
      overview([...groups]);
    } else {
      const members = groups.get(path[0]);
      const allowed = new Set(members);
      const groupsWithin = [...secondary()].map(([name, list]) => [name, list.filter(n => allowed.has(n))])
        .filter(([, list]) => list.length);
      if (path.length === 1 && groupsWithin.length > 1) overview(groupsWithin);
      else {
        const list = path.length === 1 ? members : groupsWithin.find(([name]) => name === path[1])[1];
        body.append(el('div', 'mc-catalog', ...list.slice(page * pageSize, (page + 1) * pageSize).map(n => card(n))));
        pager(body, page, pageSize, list.length, index => go(path, index));
      }
    }
    refresh();
  }
  function refresh() {
    for (const update of updates) update();
    links?.refresh();
  }
  let lastZoom = -Infinity;
  root.onwheel = event => {
    if (!(event.ctrlKey || event.metaKey) || !event.deltaY) return;
    const target = event.target.closest('.mc-tile,.mc-catalog button');
    if (event.deltaY < 0 && !target) return;
    event.preventDefault();
    if (event.timeStamp - lastZoom < 350) return;
    lastZoom = event.timeStamp;
    if (event.deltaY < 0) target.click();
    else if (selected || execution) go(path, page);
    else if (path.length) go(path.slice(0, -1));
  };
  render();
  return { root, refresh, focus(node, step) {
    selected = node;
    execution = step;
    offsets.clear();
    render();
  } };
}
