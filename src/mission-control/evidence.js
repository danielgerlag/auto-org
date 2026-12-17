import { button, el, json } from './ui.js';

export const retention = 10_000;

export async function readFlights({ api, org, signal }, query) {
  const canQuery = api.queryFlights && (api.info.mode !== 'visualizer' || api.has('correlations'));
  if (query && canQuery && Object.values(query).some(v => v != null && v !== '')) {
    return api.queryFlights(org.id, query, signal);
  }
  return api.info.mode === 'visualizer' ? (await api.snapshot(org.id, signal)).flights
    : api.get(api.path(org.id, 'flights'), signal);
}

export function identity(raw) {
  if (raw.eventId) return raw.eventId;
  return JSON.stringify([raw.timestamp, raw.correlationId ?? raw.correlation_id, raw.principal,
    raw.eventKind ?? raw.event_kind, raw.detail, raw.latencyMs ?? raw.latency_ms,
    raw.inputTokens ?? raw.input_tokens, raw.outputTokens ?? raw.output_tokens, raw.costUsd ?? raw.cost_usd]);
}

export function liveFlights(ctx, initial, display) {
  let rows = initial;
  let seen = new Set(rows.map(identity));
  return async events => {
    if (ctx.signal.aborted) return true;
    let changed;
    if (events.some(e => e.eventType === 'resync')) {
      const snapshot = await readFlights(ctx);
      if (ctx.signal.aborted) return true;
      if (!Array.isArray(snapshot)) return false;
      rows = snapshot.slice(-retention);
      seen = new Set(rows.map(identity));
    } else {
      const added = new Map();
      for (const { eventType, payload } of events) {
        if (eventType !== 'flight') continue;
        const raw = payload?.data;
        if (typeof (raw?.eventKind ?? raw?.event_kind) !== 'string' ||
            typeof (raw.principal ?? '') !== 'string') return false;
        const row = raw.correlationId != null || raw.correlation_id != null ? raw
          : { ...raw, correlationId: payload.correlationId };
        const key = identity(row);
        if (seen.has(key)) continue;
        added.set(key, row);
      }
      if (!added.size) return true;
      for (const key of added.keys()) seen.add(key);
      changed = [...added.values()];
      rows = rows.concat(changed);
      const removed = rows.splice(0, Math.max(0, rows.length - retention));
      for (const row of removed) seen.delete(identity(row));
      changed = changed.concat(removed);
    }
    display(rows, changed);
    return true;
  };
}

function flight(raw, index) {
  const principal = raw.principal ?? '';
  const name = principal.split('[', 1)[0];
  return {
    raw, number: index + 1, principal, actor: name.includes(':') ? '' : name,
    correlation: raw.correlationId ?? raw.correlation_id ?? '',
    kind: raw.eventKind ?? raw.event_kind, detail: raw.detail, timestamp: raw.timestamp,
  };
}

export function parseTrace(text) {
  const rows = [];
  for (const [i, line] of text.split('\n').entries()) {
    if (!line.trim()) continue;
    let raw;
    try { raw = JSON.parse(line); }
    catch { throw new Error(`Invalid JSON on line ${i + 1}.`); }
    const fields = new Map(Object.entries(raw ?? {}).map(([k, v]) => [k.toLowerCase(), v]));
    const actor = fields.get('target'), payload = fields.get('payload'), effects = fields.get('effectresults');
    if (['envelopeid', 'correlationid', 'sender', 'target', 'msgtype'].some(k => typeof fields.get(k) !== 'string') ||
        !payload || typeof payload !== 'object' || Array.isArray(payload) || (effects != null && !Array.isArray(effects)))
      throw new Error(`Expected an AutoOrg replay turn on line ${i + 1}.`);
    rows.push({
      raw, number: rows.length + 1, actor, principal: actor, sender: fields.get('sender'), correlation: fields.get('correlationid'),
      kind: fields.get('msgtype'), detail: `${fields.get('sender')} → ${actor}`,
    });
  }
  if (!rows.length) throw new Error('No recorded turns in this file.');
  return rows;
}

const modelKinds = new Set(['AGENT_RUN', 'AGENT_ERROR', 'JUDGE_EVAL']);
const executionKinds = new Set([
  'ACTOR_TURN', 'ACTOR_TOOL_CALL', 'AGENT_TOOL_CALL', 'OUTBOX_IRREVERSIBLE_CALL',
  'EXTERN_FN_CALL', 'ACTOR_GUARD_BLOCK', 'ACTOR_STASHED', 'CONTRACT_VIOLATION',
]);

function nonNegativeInt(value) {
  return Number.isSafeInteger(value) && value >= 0 ? value : null;
}

export function formatMs(ms) {
  if (ms == null || !Number.isFinite(ms)) return 'Unknown';
  return ms >= 1000 ? `${(ms / 1000).toFixed(2)}s` : `${Math.round(ms)} ms`;
}

export function formatUsd(usd) {
  if (usd == null || !Number.isFinite(usd)) return 'Unknown';
  return `$${usd.toLocaleString(undefined, { maximumSignificantDigits: 4 })}`;
}

export function eventReadings(raw) {
  const kind = raw?.eventKind ?? raw?.event_kind ?? '';
  const category = modelKinds.has(kind) ? 'model' : executionKinds.has(kind) ? 'execution' : 'other';
  const rawLatency = raw?.latencyMs ?? raw?.latency_ms;
  let latency = nonNegativeInt(rawLatency);
  if (latency === 0 && category === 'other') latency = null;
  if (latency == null && rawLatency == null && typeof raw?.detail === 'string') {
    const suffix = kind === 'JUDGE_EVAL' ? /\[(\d+)ms\]$/ : /\((\d+)ms\)$/;
    const match = raw.detail.match(suffix);
    if (match) latency = nonNegativeInt(Number(match[1]));
  }
  const input = nonNegativeInt(raw?.inputTokens ?? raw?.input_tokens);
  const output = nonNegativeInt(raw?.outputTokens ?? raw?.output_tokens);
  const tokens = input != null && output != null && input + output > 0 ? nonNegativeInt(input + output) : null;
  const usd = raw?.costUsd ?? raw?.cost_usd;
  const cost = Number.isFinite(usd) && usd >= 0 ? usd : null;
  const parsedTs = typeof raw?.timestamp === 'string' && raw.timestamp ? Date.parse(raw.timestamp) : NaN;
  const timestampMs = Number.isFinite(parsedTs) ? parsedTs : null;
  return { kind, category, latency, tokens, cost, timestampMs };
}

export function flightTiming(rows) {
  const firstTsByCorr = new Map();
  const prevTsByCorr = new Map();
  const distinctCorrs = new Set();
  let firstTs = null, lastTs = null;
  let modelMs = 0, modelCount = 0, executionMs = 0, executionCount = 0, waitMs = 0, waitCount = 0;
  let tokens = 0, tokensCount = 0, cost = 0, costCount = 0, maxStepMs = 0;
  const steps = rows.map(entry => {
    const raw = entry?.raw ?? entry;
    const r = eventReadings(raw);
    const corrKey = entry?.correlation ?? raw?.correlationId ?? raw?.correlation_id ?? '';
    distinctCorrs.add(corrKey);
    if (r.timestampMs != null) {
      if (firstTs == null) firstTs = r.timestampMs;
      lastTs = r.timestampMs;
      if (!firstTsByCorr.has(corrKey)) firstTsByCorr.set(corrKey, r.timestampMs);
    }
    const corrFirst = firstTsByCorr.get(corrKey);
    const corrPrev = prevTsByCorr.get(corrKey);
    const offsetMs = r.timestampMs != null && corrFirst != null && r.timestampMs >= corrFirst
      ? r.timestampMs - corrFirst : null;
    const deltaMs = r.timestampMs != null && corrPrev != null && r.timestampMs >= corrPrev
      ? r.timestampMs - corrPrev : null;
    const stepWait = deltaMs != null
      ? (r.latency != null ? Math.max(0, deltaMs - r.latency) : deltaMs) : null;
    if (r.timestampMs != null) prevTsByCorr.set(corrKey, r.timestampMs);
    if (r.latency != null) {
      if (r.category === 'model') { modelMs += r.latency; modelCount++; }
      else if (r.category === 'execution') { executionMs += r.latency; executionCount++; }
    }
    if (stepWait != null) { waitMs += stepWait; waitCount++; }
    if (r.tokens != null) { tokens += r.tokens; tokensCount++; }
    if (r.cost != null) { cost += r.cost; costCount++; }
    const stepTotal = (stepWait ?? 0) + (r.latency ?? 0);
    if (stepTotal > maxStepMs) maxStepMs = stepTotal;
    return {
      offsetMs, deltaMs, waitMs: stepWait, latency: r.latency, category: r.category,
      tokens: r.tokens, cost: r.cost,
      cumulative: {
        modelMs: modelCount ? modelMs : null,
        executionMs: executionCount ? executionMs : null,
        waitMs: waitCount ? waitMs : null,
        tokens: tokensCount ? tokens : null,
        cost: costCount ? cost : null,
      },
    };
  });
  const singleFlight = distinctCorrs.size <= 1;
  const spanMs = singleFlight && firstTs != null && lastTs != null && lastTs >= firstTs && steps.length > 1
    ? lastTs - firstTs
    : (steps.length === 1 && steps[0].latency != null ? steps[0].latency : null);
  return {
    spanMs,
    modelMs: modelCount ? modelMs : null, modelCount,
    executionMs: executionCount ? executionMs : null, executionCount,
    waitMs: waitCount ? waitMs : null, waitCount,
    tokens: tokensCount ? tokens : null, tokensCount,
    cost: costCount ? cost : null, costCount,
    maxStepMs, steps,
  };
}

function download(rows) {
  const blob = new Blob([JSON.stringify(rows.map(row => row.raw), null, 2)], { type: 'application/json' });
  const link = el('a');
  link.href = URL.createObjectURL(blob);
  link.download = 'recording.json';
  link.click();
  URL.revokeObjectURL(link.href);
}

function timingSummary(timing) {
  const hasAny = timing.spanMs != null || timing.modelMs != null || timing.executionMs != null ||
    timing.waitMs != null || timing.tokens != null || timing.cost != null;
  if (!hasAny) return null;
  const items = [
    el('span', 'fr-stat', el('small', '', 'Span'), el('strong', '', formatMs(timing.spanMs))),
    el('span', 'fr-stat fr-tone-model', el('small', '', `Model (${timing.modelCount})`), el('strong', '', formatMs(timing.modelMs))),
    el('span', 'fr-stat fr-tone-exec', el('small', '', `Execution (${timing.executionCount})`), el('strong', '', formatMs(timing.executionMs))),
    el('span', 'fr-stat fr-tone-wait', el('small', '', `Queue / wait (${timing.waitCount})`), el('strong', '', formatMs(timing.waitMs))),
  ];
  if (timing.tokens != null) items.push(el('span', 'fr-stat', el('small', '', 'Tokens'), el('strong', '', timing.tokens.toLocaleString())));
  if (timing.cost != null) items.push(el('span', 'fr-stat', el('small', '', 'Cost'), el('strong', '', formatUsd(timing.cost))));
  const totalParts = (timing.modelMs ?? 0) + (timing.executionMs ?? 0) + (timing.waitMs ?? 0);
  const bar = totalParts > 0 ? el('div', 'fr-breakdown-bar',
    timing.waitMs ? Object.assign(el('i', 'fr-seg-wait'), { title: `Queue / wait: ${formatMs(timing.waitMs)}` }) : null,
    timing.modelMs ? Object.assign(el('i', 'fr-seg-model'), { title: `Model: ${formatMs(timing.modelMs)}` }) : null,
    timing.executionMs ? Object.assign(el('i', 'fr-seg-exec'), { title: `Execution: ${formatMs(timing.executionMs)}` }) : null) : null;
  if (bar) {
    for (const child of bar.children) {
      const value = child.className === 'fr-seg-wait' ? (timing.waitMs ?? 0)
        : child.className === 'fr-seg-model' ? (timing.modelMs ?? 0) : (timing.executionMs ?? 0);
      if (child.style) child.style.width = `${Math.max(2, (value / totalParts) * 100)}%`;
    }
  }
  return el('div', 'fr-timing', el('div', 'row fr-stats', ...items), bar);
}

function inspect({ api, org }, event, local, follow, stepTiming) {
  const links = el('div', 'row');
  if (event.correlation) links.append(button(`Follow ${event.correlation}`, () => follow(event.correlation)));
  const map = !local && (api.has('topology') || api.has('bootstrap'));
  if (map && event.correlation) {
    const query = new URLSearchParams({ org: org.id, correlation: event.correlation });
    links.append(Object.assign(el('a', '', 'Play on map'), { href: `#map?${query}` }));
  }
  if (!local && event.actor) {
    const query = new URLSearchParams({ org: org.id, actor: event.actor });
    if (map)
      links.append(Object.assign(el('a', '', 'Map'), { href: `#map?${query}` }));
    if (api.has('state')) links.append(Object.assign(el('a', '', 'Current state'), { href: `#state?${query}` }));
  }
  let context = null;
  if (stepTiming && (stepTiming.latency != null || stepTiming.waitMs != null || stepTiming.offsetMs != null ||
      stepTiming.tokens != null || stepTiming.cost != null)) {
    const parts = [];
    if (stepTiming.offsetMs != null) parts.push(`T+${formatMs(stepTiming.offsetMs)}`);
    if (stepTiming.waitMs != null) parts.push(`Wait: ${formatMs(stepTiming.waitMs)}`);
    if (stepTiming.latency != null) parts.push(`${stepTiming.category === 'model' ? 'Model' : 'Exec'}: ${formatMs(stepTiming.latency)}`);
    if (stepTiming.tokens != null) parts.push(`${stepTiming.tokens.toLocaleString()} tok`);
    if (stepTiming.cost != null) parts.push(formatUsd(stepTiming.cost));
    const cum = stepTiming.cumulative;
    const cumParts = [
      cum.modelMs != null && `Model ${formatMs(cum.modelMs)}`,
      cum.executionMs != null && `Exec ${formatMs(cum.executionMs)}`,
      cum.waitMs != null && `Wait ${formatMs(cum.waitMs)}`,
      cum.tokens != null && `${cum.tokens.toLocaleString()} tok`,
      cum.cost != null && formatUsd(cum.cost),
    ].filter(Boolean);
    context = el('div', 'fr-context',
      el('small', '', `Step timing · ${parts.join(' · ')}`),
      cumParts.length ? el('small', 'muted', `Cumulative through #${event.number} · ${cumParts.join(' · ')}`) : null);
  }
  const structured = local && event.raw && typeof event.raw === 'object' ? (() => {
    const fields = new Map(Object.entries(event.raw).map(([k, v]) => [k.toLowerCase(), v]));
    const effects = fields.get('effectresults');
    const summary = Array.isArray(effects) ? `${effects.length} recorded effect${effects.length === 1 ? '' : 's'}` : null;
    return summary ? el('small', 'muted', `Turn context · ${summary}`) : null;
  })() : null;
  return el('section', 'stack fr-inspect', el('div', 'row', el('code', 'badge', `#${event.number}`),
    el('h3', '', event.kind), el('strong', '', event.principal)), el('p', '', event.detail),
    event.timestamp ? el('small', '', event.timestamp) : null, context, structured, links, json(event.raw));
}

function track(ctx, source, seek, follow) {
  let matches, timing, start = -1, selected, current, visible = [];
  const save = button('Export JSON', () => download(matches));
  const list = el('div', 'fr-list');
  const range = el('small');
  const earlier = button('Earlier', () => seek(start - 50));
  const later = button('Later', () => seek(start + 50));
  const pages = el('div', 'row', earlier, later);
  const timeline = el('section', 'stack', el('div', 'row', el('h3', '', 'Timeline'), range), list, pages);
  const detail = el('div', 'fr-detail');
  const summary = el('div', 'fr-timing-host');
  const total = el('span', 'badge');
  const heading = el('div', 'row', el('h2', '', source.title), total, save);
  const body = el('div', 'fr-body', timeline, detail);
  const empty = el('p', 'empty');
  const node = el('article', 'card stack fr-track', heading);
  function update(rows, preserve) {
    if (!matches || !!matches.length !== !!rows.length) {
      node.replaceChildren(...(rows.length ? [heading, summary, body] : [heading, empty]));
    }
    if (!rows.length) empty.textContent = source.rows.length ? 'No matches. Try clearing filters.' : 'No recorded events.';
    total.textContent = `${rows.length} of ${source.rows.length}`;
    save.disabled = !rows.length;
    pages.hidden = rows.length <= 50;
    matches = rows;
    timing = flightTiming(rows);
    const bar = timingSummary(timing);
    summary.replaceChildren(...(bar ? [bar] : []));
    summary.hidden = !bar;
    if (!preserve || !current) return 0;
    const index = rows.indexOf(current);
    if (index >= 0) return index;
    const key = identity(current.raw);
    return Math.max(0, rows.findIndex(row => identity(row.raw) === key));
  }
  function show(index) {
    if (!matches.length) return;
    const page = Math.floor(Math.min(index, matches.length - 1) / 50) * 50;
    later.disabled = page + 50 >= matches.length;
    const next = matches.slice(page, page + 50);
    if (start !== page || visible.some((row, i) => row !== next[i])) {
      list.replaceChildren();
      visible = [];
    }
    start = page;
    if (visible.length !== next.length) {
      earlier.disabled = !start;
      range.textContent = `${start + 1}–${start + next.length}`;
      for (let offset = visible.length; offset < next.length; offset++) {
        const event = next[offset];
        const step = timing?.steps[page + offset];
        const item = button('', () => seek(page + offset), 'fr-event');
        let stepMeta = null;
        if (step && (step.waitMs != null || step.latency != null)) {
          const labels = [
            step.waitMs > 0 && `+${formatMs(step.waitMs)} wait`,
            step.latency != null && `${formatMs(step.latency)} ${step.category === 'model' ? 'model' : 'exec'}`,
          ].filter(Boolean);
          const bar = timing.maxStepMs > 0 ? el('span', 'fr-step-bar') : null;
          if (bar) {
            if (step.waitMs > 0) {
              const w = el('i', 'fr-seg-wait');
              if (w.style) w.style.width = `${Math.max(3, (step.waitMs / timing.maxStepMs) * 100)}%`;
              bar.append(w);
            }
            if (step.latency > 0) {
              const l = el('i', step.category === 'model' ? 'fr-seg-model' : 'fr-seg-exec');
              if (l.style) l.style.width = `${Math.max(3, (step.latency / timing.maxStepMs) * 100)}%`;
              bar.append(l);
            }
          }
          if (labels.length || bar?.children.length)
            stepMeta = el('small', 'fr-step-meta', labels.join(' · '), bar);
        }
        item.append(el('small', '', `#${event.number}`), el('span', '',
          el('code', '', event.kind), el('strong', '', event.principal),
          el('small', '', event.correlation || event.detail), stepMeta));
        list.append(item);
      }
      visible = next;
    }
    if (current === matches[index] && selected === list.children[index - start] && detail.children.length) return;
    selected?.removeAttribute('aria-current');
    selected = list.children[index - start];
    if (selected) {
      selected.setAttribute('aria-current', 'step');
      if (selected.offsetTop < list.scrollTop || selected.offsetTop + selected.offsetHeight > list.scrollTop + list.clientHeight)
        list.scrollTop = selected.offsetTop - list.clientHeight / 3;
    }
    if (current !== matches[index] || !detail.children.length) {
      current = matches[index];
      detail.replaceChildren(current ? inspect(ctx, current, source.local, follow, timing?.steps[index]) : el('p', 'empty', 'End of recording'));
    }
  }
  return { node, show, update };
}

function search(label, value = '') {
  const input = el('input');
  input.type = 'search';
  input.value = value ?? '';
  return { input, field: el('label', '', label, input) };
}

export function transport(signal, display, interact) {
  let index, count, timer, interval = 1000;
  const previous = button('Previous', () => seek(index - 1));
  const play = button('Play', toggle, 'primary');
  const next = button('Next', () => seek(index + 1));
  const slider = el('input', 'fr-scrub');
  slider.type = 'range';
  slider.min = 1;
  slider.setAttribute('aria-label', 'Recorded step');
  slider.oninput = () => seek(Number(slider.value) - 1);
  const position = el('output');
  const node = el('div', 'row', previous, play, next, slider, position);
  function pause() {
    clearInterval(timer);
    timer = null;
    node.removeAttribute?.('data-playing');
    play.textContent = 'Play';
  }
  function toggle() {
    if (timer != null) return pause();
    if (count < 2 || signal.aborted) return;
    interact?.();
    if (index === count - 1) show(0);
    play.textContent = 'Pause';
    node.setAttribute('data-playing', 'true');
    timer = setInterval(() => show(index + 1), interval);
  }
  function setRate(rate) {
    interval = 1000 / rate;
    if (timer != null) {
      clearInterval(timer);
      timer = setInterval(() => show(index + 1), interval);
    }
  }
  function show(step) {
    index = Math.max(0, Math.min(step, count - 1));
    previous.disabled = !index;
    next.disabled = index >= count - 1;
    if (next.disabled) pause();
    slider.value = index + 1;
    position.textContent = `${count ? index + 1 : 0} / ${count}`;
    display(index);
  }
  function seek(step) {
    pause();
    interact?.();
    show(step);
  }
  function reset(length, step = 0) {
    pause();
    count = length;
    slider.max = Math.max(1, count);
    play.disabled = slider.disabled = count < 2;
    show(step);
  }
  signal.addEventListener('abort', pause, { once: true });
  return { node, pause, toggle, seek, reset, setRate, step: delta => seek(index + delta) };
}

export async function render(ctx) {
  if (ctx.page !== 'flights') return (await import('./analysis.js')).renderAnalysis(ctx);
  const { root, api, org, params, signal } = ctx;
  let host;
  if (org && api.has('flights')) {
    const rows = await readFlights(ctx);
    signal.throwIfAborted();
    host = { title: org.name || org.id, rows: rows.slice(-retention).map(flight) };
  }
  const files = el('input');
  files.type = 'file';
  files.multiple = true;
  files.accept = '.jsonl,.ndjson';
  const error = el('p', 'danger');
  error.setAttribute('role', 'alert');
  const actor = search('Exact actor', params.get('actor'));
  const correlation = search('Correlation ID', params.get('correlation'));
  const term = search('Search all fields');
  const help = el('details', 'fr-help', el('summary', '', 'Space to play or pause · ← → to step'),
    el('p', 'muted', 'One step per second, not original timing. Close to resume live updates.'));
  let sources, views, count, pending;
  const player = transport(signal, index => views.forEach(view => view.show(index)), () => { help.open = true; });
  const catchUp = button('Catch up', () => { help.open = false; resume(); });
  catchUp.hidden = true;
  function resume() {
    player.pause();
    if (pending) apply(pending);
  }
  help.ontoggle = () => { if (!help.open) resume(); };
  const tracks = el('div', 'fr-tracks');
  const restore = button('Clear imports', () => load([]));
  const panel = el('section', 'card stack',
    el('div', 'row', el('h2', '', 'Flight recorder'), el('span', 'badge', 'Recorded playback only')),
    el('p', 'muted', 'Nothing is re-executed. Open one local AutoOrg JSONL trace or compare two by matching step number. Files stay in this tab.'),
    el('div', 'row', el('label', '', 'Import JSONL', files), restore), error);
  const deck = el('section', 'card stack fr-deck',
    el('div', 'row fr-search', actor.field, correlation.field, term.field, button('Clear filters', () => follow(''))),
    player.node, catchUp, help);
  root.append(panel, deck, tracks);
  function follow(id) {
    actor.input.value = term.input.value = '';
    correlation.input.value = id;
    filter();
  }
  function filter(preserve = false) {
    const query = term.input.value.trim().toLowerCase();
    const name = actor.input.value, id = correlation.input.value;
    count = 0;
    let step = 0;
    sources.forEach((source, i) => {
      const matches = source.rows.filter(row => (!name || row.actor === name) && (!id || row.correlation === id) &&
        (!query || (row.search ??= JSON.stringify(row.raw).toLowerCase()).includes(query)));
      count = Math.max(count, matches.length);
      step = views[i].update(matches, preserve);
    });
    player.reset(count, step);
  }
  function apply(rows) {
    pending = null;
    catchUp.hidden = true;
    host.rows = rows.map((raw, i) => host.rows[i]?.raw === raw ? host.rows[i] : flight(raw, i));
    if (sources[0] === host) filter(true);
  }
  function load(imports) {
    if (pending) apply(pending);
    help.open = false;
    sources = imports.length ? imports : host ? [host] : [];
    views = sources.map(source => track(ctx, source, player.seek, follow));
    tracks.replaceChildren(...views.map(view => view.node));
    if (!sources.length) tracks.append(el('p', 'empty', 'No host recording available. Select an organization or import a trace.'));
    restore.hidden = !imports.length;
    deck.hidden = !sources.length;
    error.hidden = true;
    term.input.value = '';
    actor.input.value = imports.length ? '' : params.get('actor') ?? '';
    correlation.input.value = imports.length ? '' : params.get('correlation') ?? '';
    filter();
  }
  files.onchange = async () => {
    const chosen = [...files.files];
    if (!chosen.length) return;
    files.value = '';
    files.disabled = restore.disabled = true;
    player.pause();
    try {
      if (chosen.length > 2) throw new Error('Choose up to two traces.');
      const imports = [];
      for (const file of chosen) {
        if (file.size > 10 * 1024 * 1024) throw new Error('Each trace must be 10 MiB or smaller.');
        const text = await file.text();
        if (signal.aborted) return;
        imports.push({ title: file.name, local: true, rows: parseTrace(text) });
      }
      load(imports);
    } catch (e) {
      error.textContent = e.message;
      error.hidden = false;
    } finally {
      files.disabled = restore.disabled = false;
    }
  };
  for (const field of [actor, correlation, term]) field.input.oninput = () => filter();
  document.addEventListener('keydown', event => {
    if (!root.isConnected || event.defaultPrevented || event.isComposing || event.altKey || event.ctrlKey ||
        event.metaKey || event.target.isContentEditable || event.target.matches('input,textarea,select') ||
        document.querySelector('dialog[open]') || !count) return;
    if (event.key === ' ' && !event.target.closest('button,a,summary')) {
      if (!event.repeat) player.toggle();
    } else if (event.key === 'ArrowRight') player.step(1);
    else if (event.key === 'ArrowLeft') player.step(-1);
    else return;
    event.preventDefault();
  }, { signal });
  load([]);
  if (host) return liveFlights(ctx, host.rows.map(row => row.raw), rows => {
    if (sources[0] === host && help.open) {
      pending = rows;
      catchUp.hidden = false;
    } else apply(rows);
  });
}
