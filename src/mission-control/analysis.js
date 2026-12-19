import { button, el, highlightCode, json, metric, table } from './ui.js';
import { liveFlights, readFlights, retention, transport } from './evidence.js';
import { levels, matrixRows } from './assurance-matrix.js';

const kind = event => event.eventKind ?? event.event_kind;
const text = value => typeof value === 'string' && value.trim() ? value : null;
const record = value => value && typeof value === 'object' && !Array.isArray(value);
const count = value => Number.isSafeInteger(value) && value >= 0 ? value : null;
const number = value => value == null ? 'Unknown' : value.toLocaleString();
const note = message => el('p', 'muted', message);
const card = (heading, ...body) => el('section', 'card stack', el('h2', '', heading), ...body);
const badge = label => el('span', 'badge', label);
const modelEvents = new Set(['AGENT_RUN', 'AGENT_ERROR', 'JUDGE_EVAL']);
const interventions = new Set(['AGENT_ERROR_ESCALATE', 'MAX_TURNS_ESCALATE', 'AGENT_TOOL_ERROR',
  'AGENT_EMIT_REJECTED', 'BUDGET_EXCEEDED', 'THREAD_COMPACTED']);
const governance = new Set(['ACTOR_GUARD_BLOCK', 'CONTRACT_VIOLATION', 'BUDGET_EXCEEDED', 'ESCALATED',
  'BUNDLE_HOT_SWAPPED', 'HOT_SWAP_LAW', 'LEGACY_UNVERIFIED_REPLAY', 'SHADOW_DIVERGED',
  'OUTBOX_IRREVERSIBLE_CALL', 'CASCADE_BOUND_EXCEEDED', 'DELIVERY_MAX_HOPS_EXCEEDED']);

function readings(event) {
  const input = count(event.inputTokens ?? event.input_tokens);
  const output = count(event.outputTokens ?? event.output_tokens);
  const usd = event.costUsd ?? event.cost_usd;
  let latency = count(event.latencyMs ?? event.latency_ms);
  // Python records elapsed time as a terminal suffix, not a structured field.
  if (latency == null && typeof event.detail === 'string') {
    const suffix = kind(event) === 'JUDGE_EVAL' ? /\[(\d+)ms\]$/ : /\((\d+)ms\)$/;
    latency = count(Number(event.detail.match(suffix)?.[1]));
  }
  return {
    latency,
    // FlightEvent defaults both counters to zero even without usage telemetry.
    tokens: input != null && output != null && input + output > 0 ? count(input + output) : null,
    cost: Number.isFinite(usd) && usd >= 0 ? usd : null,
  };
}

export function summarize(events) {
  const samples = events.filter(event => modelEvents.has(kind(event)));
  const values = samples.map(readings);
  const latency = values.map(v => v.latency).filter(v => v != null).sort((a, b) => a - b);
  function sum(key) {
    const known = values.map(v => v[key]).filter(v => v != null);
    return { total: known.length ? known.reduce((a, b) => a + b, 0) : null, n: known.length };
  }
  return {
    samples, tokens: sum('tokens'), cost: sum('cost'),
    p95: latency[Math.ceil(latency.length * .95) - 1] ?? null, timed: latency.length,
    errors: samples.filter(event => kind(event) === 'AGENT_ERROR').length,
  };
}

function flightLink(org, event) {
  const correlation = text(event.correlationId ?? event.correlation_id);
  if (!correlation) return 'No correlation ID';
  const link = el('a', '', correlation);
  link.href = `#flights?${new URLSearchParams({ org: org.id, correlation })}`;
  return link;
}

function observations(org, events) {
  if (!events.length) return note('No matching events in this sample.');
  return el('div', 'analysis-events', table(['Event', 'Principal', 'Detail', 'Correlation → Flights'],
    events.slice(-50).reverse().map(event => {
      const detail = el('div', '', event.detail);
      if (modelEvents.has(kind(event))) {
        const { latency, tokens, cost } = readings(event);
        detail.append(el('small', '', `Latency (ms): ${number(latency)} · Tokens: ${number(tokens)} · USD: ${cost ?? 'Unknown'}`));
      }
      return [el('code', '', kind(event)), event.principal, detail, flightLink(org, event)];
    })));
}

function scope(ctx, data) {
  const limit = ctx.api.info.mode === 'control' && !ctx.api.has('flights') ? ' · up to the last 50' : '';
  return `${ctx.org.name ?? ctx.org.id} · ${number(data.flights.length)} flight events in this host snapshot${limit}. Not lifetime totals.`;
}

function modelActivity(org, flights, metrics, activity, log) {
  const { samples, tokens, cost, p95, timed, errors } = summarize(flights);
  const coverage = n => `${n} of ${samples.length} events measured`;
  const groups = new Map();
  for (const event of samples) {
    const principal = text(event.principal) ?? 'Unknown principal';
    if (!groups.has(principal)) groups.set(principal, []);
    groups.get(principal).push(event);
  }
  const rows = [...groups].sort((a, b) => b[1].length - a[1].length).map(([name, events]) => {
    const group = summarize(events);
    const bar = el('progress');
    bar.max = samples.length;
    bar.value = events.length;
    bar.setAttribute('aria-label', `${name} share of model events`);
    return [name, el('div', 'analysis-share', bar, events.length), group.errors,
      group.p95 == null ? 'Unknown' : `${number(group.p95)} ms (${group.timed})`,
      group.tokens.n ? `${number(group.tokens.total)} (${group.tokens.n})` : 'Unknown',
      flightLink(org, events.at(-1))];
  });
  metrics.replaceChildren(
    metric('Model events', samples.length, `${errors} agent errors`),
    metric('P95 latency', p95 == null ? 'Unknown' : `${number(p95)} ms`, coverage(timed)),
    metric('Reported tokens', number(tokens.total), coverage(tokens.n)),
    metric('Reported cost · USD', cost.total == null ? 'Unknown' :
      cost.total.toLocaleString(undefined, { maximumSignificantDigits: 8 }), coverage(cost.n)));
  activity.replaceChildren(rows.length ? table(['Principal', 'Events', 'Errors', 'P95 (n)', 'Tokens (n)', 'Last correlation → Flights'], rows)
    : note('No agent runs or judge evaluations in the sample.'));
  log.replaceChildren(observations(org, samples));
}

function intelligence(ctx, data) {
  const { root, org } = ctx;
  const agents = data.topology?.nodes?.filter(node => ['agent', 'judge'].includes(node.kind));
  const sample = note(''), metrics = el('div', 'metrics');
  const activity = el('div'), harness = el('div', 'stack'), log = el('div');
  root.append(sample, metrics,
  card('Observed model activity',
    note('Agent runs, agent errors and judge evaluations only. A run can include multiple requests. Totals include measured events only; missing or all-zero token pairs are unknown.'),
    activity),
  card('Harness & budget signals', harness),
  card('Configured agents & judges', note('Current topology, not evidence of model usage.'),
    agents?.length ? table(['Name', 'Kind', 'Tier', 'Deployment / binding', 'Turn limit', 'Escalates to'],
      agents.map(({ id, kind, subtitle, metadata }) => [id, kind, metadata?.tier,
        metadata?.deployment ?? subtitle, metadata?.maxTurns, metadata?.escalatesTo]))
      : note(agents ? 'No agents or judges declared.' : 'Topology unavailable.')),
  card('Model flight log', note('Last 50 model events, newest first.'), log));
  const live = ctx.api.has('flights');
  const snapshotScope = scope(ctx, data);
  const signal = e => interventions.has(kind(e)) || kind(e) === 'AGENT_ERROR';
  const tool = e => kind(e) === 'AGENT_TOOL_CALL';
  function update(flights, changed) {
    sample.replaceChildren(live
      ? `${org.name ?? org.id} · ${number(flights.length)} flight events · up to the last ${number(retention)}. Not lifetime totals.`
      : snapshotScope);
    if (!changed || changed.some(e => modelEvents.has(kind(e))))
      modelActivity(org, flights, metrics, activity, log);
    if (!changed || changed.some(e => signal(e) || tool(e))) {
      const signals = flights.filter(signal);
      harness.replaceChildren(
        note(`${flights.filter(tool).length} agent tool calls · ${signals.length} errors, escalations, rejections, compactions or budget breaches. Budget events can span the whole correlation. Last 50 matching events, newest first.`),
        observations(org, signals));
    }
  }
  const initial = live ? data.flights.slice(-retention) : data.flights;
  update(initial);
  if (live) return liveFlights(ctx, initial, update);
}

function disclosure(title, value, language) {
  if (value == null || value === '') return null;
  const details = el('details', '', el('summary', '', title));
  details.ontoggle = () => {
    if (!details.open || details.children.length > 1) return;
    try {
      details.append(typeof value === 'string'
        ? (language ? highlightCode(value, language) : el('pre', '', value))
        : json(value));
    } catch {
      details.append(note('This value is too large or deeply nested to display.'));
    }
  };
  return details;
}

function verificationVisualizer(signal, att, report, counterexample, host) {
  const states = count(report?.exploredStates) ?? count(att?.exploredStates);
  const transitions = count(report?.transitionsExplored) ?? count(att?.transitionsExplored);
  const elapsedMs = count(report?.elapsedMs);
  const passed = report?.passed ?? att?.passed ?? null;
  const cert = record(att?.certificate) ? att.certificate : null;
  const rawProps = Array.isArray(cert?.properties) && cert.properties.length
    ? cert.properties.filter(record).map(p => ({
      name: text(p.name) ?? text(p.verify) ?? 'Property',
      kind: text(p.kind) ?? '',
      result: text(p.result) ?? (passed === true ? 'passed' : passed === false ? 'failed' : 'unknown'),
    }))
    : Array.isArray(att?.propertiesProved)
      ? att.propertiesProved.map(name => ({ name: String(name), kind: 'invariant', result: passed === false ? 'failed' : 'passed' }))
      : [];
  const cov = record(report?.coverage) ? report.coverage : record(cert?.coverage) ? cert.coverage : null;
  const hasEvidence = states != null || transitions != null || rawProps.length > 0 || cov != null || record(att);
  if (!hasEvidence) return null;

  const reduced = globalThis.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false;
  const stageDefs = [
    { key: 'parse', title: '1. Parse & Law', detail: digest(host?.lawSha256)?.slice(0, 12) ?? 'IR loaded' },
    { key: 'explore', title: '2. State Space', detail: `${number(states)} states` },
    { key: 'coverage', title: '3. Coverage', detail: cov && count(cov.handlersTotal) ? `${count(cov.handlersCompleted) ?? 0}/${cov.handlersTotal} handlers` : (text(att?.tier) ?? 'Bounded') },
    { key: 'props', title: '4. Properties', detail: rawProps.length ? `${rawProps.length} checked` : 'None declared' },
    { key: 'verdict', title: '5. Verdict', detail: passed === true ? 'Pass claimed' : passed === false ? (text(report?.violatedProperty) ?? 'Violation') : 'Unknown' },
  ];
  const stageNodes = stageDefs.map(s => {
    const node = el('div', 'vf-stage', el('span', 'vf-dot'), el('strong', '', s.title), el('small', 'muted', s.detail));
    node.setAttribute('data-state', 'pending');
    return node;
  });
  const pipeline = el('div', 'vf-pipeline', ...stageNodes);

  const statesOut = el('strong', '', '0');
  const transOut = el('strong', '', '0');
  const statusOut = el('span', 'badge', 'Ready');
  const replayBtn = button('Replay verification', () => startAnimation());
  const pauseBtn = button('Pause', () => togglePause());
  const canvas = el('canvas', 'vf-canvas');
  canvas.width = 760;
  canvas.height = 240;
  canvas.setAttribute('aria-label', 'State-space exploration visualization');

  const propItems = rawProps.slice(0, 16).map(p => {
    const failed = /fail|violat|false/i.test(p.result);
    const chip = el('div', 'vf-prop',
      el('span', 'vf-prop-icon', failed ? '✕' : '✓'),
      el('strong', '', p.name),
      p.kind ? el('small', 'muted', p.kind) : null);
    chip.setAttribute('data-result', failed ? 'fail' : 'pass');
    chip.setAttribute('data-state', 'pending');
    return chip;
  });
  const propGrid = propItems.length ? el('div', 'vf-props', ...propItems) : null;

  const covBars = [];
  if (cov) {
    for (const [label, hit, total] of [
      ['Handlers', count(cov.handlersCompleted), count(cov.handlersTotal)],
      ['Branches', count(cov.branchesTaken), count(cov.branchesTotal)],
      ['Decision rows', count(cov.decisionRowsHit), count(cov.decisionRowsTotal)],
    ]) {
      if (hit == null || !total) continue;
      const pct = Math.min(100, Math.round((hit / total) * 100));
      const fill = el('i', 'vf-bar-fill');
      covBars.push({ fill, pct, node: el('div', 'vf-cov-item', el('small', '', `${label} · ${hit}/${total} (${pct}%)`), el('div', 'vf-bar', fill)) });
    }
  }
  const covStrip = covBars.length ? el('div', 'vf-cov', ...covBars.map(b => b.node)) : null;

  // Deterministic BFS graph layout for canvas visualization (scaled to real exploredStates).
  const visualNodes = Math.min(96, Math.max(12, Math.round(Math.log2((states ?? 16) + 2) * 12)));
  const graph = [];
  const edges = [];
  const cx = canvas.width / 2, cy = canvas.height / 2;
  graph.push({ x: cx, y: cy, depth: 0, order: 0 });
  let order = 1;
  const maxDepth = 4;
  for (let d = 1; d <= maxDepth && order < visualNodes; d++) {
    const ringCount = Math.min(visualNodes - order, d * 9);
    const rx = (canvas.width * 0.43) * (d / maxDepth);
    const ry = (canvas.height * 0.42) * (d / maxDepth);
    const prevRing = graph.filter(n => n.depth === d - 1);
    for (let i = 0; i < ringCount; i++) {
      const angle = (i / ringCount) * Math.PI * 2 + d * 0.37;
      const jitter = ((i * 31 + d * 17) % 11 - 5) * 0.025;
      const x = cx + Math.cos(angle) * rx * (1 + jitter);
      const y = cy + Math.sin(angle) * ry * (1 - jitter);
      const idx = graph.length;
      graph.push({ x, y, depth: d, order: order++ });
      const parent = prevRing[i % prevRing.length];
      edges.push({ from: parent, to: graph[idx], order: idx });
    }
  }

  let raf = null, paused = false, progress = 0, lastTs = 0;
  const durationMs = 3600;

  function applyState(p) {
    const stageIdx = p < 0.14 ? 0 : p < 0.56 ? 1 : p < 0.72 ? 2 : p < 0.90 ? 3 : 4;
    stageNodes.forEach((node, i) => {
      const state = i < stageIdx ? 'done'
        : i === stageIdx ? (p >= 1 ? (passed === false ? 'fail' : 'done') : 'active')
          : 'pending';
      node.setAttribute('data-state', state);
    });
    const exploreP = Math.max(0, Math.min(1, (p - 0.12) / 0.46));
    const shownStates = states != null ? Math.round(states * exploreP) : null;
    const shownTrans = transitions != null ? Math.round(transitions * exploreP) : null;
    statesOut.textContent = shownStates == null ? 'Unknown' : shownStates.toLocaleString();
    transOut.textContent = shownTrans == null ? 'Unknown' : shownTrans.toLocaleString();
    const covP = Math.max(0, Math.min(1, (p - 0.54) / 0.20));
    for (const bar of covBars) {
      if (bar.fill.style) bar.fill.style.width = `${Math.round(bar.pct * covP)}%`;
    }
    const propP = Math.max(0, Math.min(1, (p - 0.68) / 0.24));
    propItems.forEach((chip, i) => {
      const threshold = (i + 1) / Math.max(1, propItems.length);
      chip.setAttribute('data-state', propP >= threshold ? 'done' : propP >= threshold - 0.15 ? 'active' : 'pending');
    });
    if (p >= 1) {
      statusOut.textContent = passed === true ? 'Verification complete · Pass claimed'
        : passed === false ? `Violation found · ${text(report?.violatedProperty) ?? 'Property failed'}`
          : 'Exploration complete';
      statusOut.className = passed === false ? 'badge danger' : 'badge';
    } else {
      statusOut.textContent = stageDefs[stageIdx].title;
      statusOut.className = 'badge';
    }

    const ctx2d = canvas.getContext?.('2d');
    if (!ctx2d) return;
    ctx2d.clearRect(0, 0, canvas.width, canvas.height);
    const visibleCount = Math.max(1, Math.floor(graph.length * exploreP));
    const frontierStart = Math.max(0, visibleCount - 8);
    for (const edge of edges) {
      if (edge.order >= visibleCount) continue;
      const fresh = edge.order >= frontierStart && p < 0.95;
      ctx2d.beginPath();
      ctx2d.moveTo(edge.from.x, edge.from.y);
      ctx2d.lineTo(edge.to.x, edge.to.y);
      ctx2d.strokeStyle = fresh ? 'rgba(249, 197, 115, 0.75)' : 'rgba(96, 228, 243, 0.28)';
      ctx2d.lineWidth = fresh ? 1.8 : 1;
      ctx2d.stroke();
    }
    for (let i = 0; i < visibleCount; i++) {
      const n = graph[i];
      const isRoot = i === 0;
      const isViolation = passed === false && i === visibleCount - 1 && p >= 0.56;
      const isFrontier = i >= frontierStart && p < 0.95;
      ctx2d.beginPath();
      ctx2d.arc(n.x, n.y, isRoot ? 6 : isViolation ? 6.5 : isFrontier ? 4.5 : 3.2, 0, Math.PI * 2);
      ctx2d.fillStyle = isViolation ? '#ff6b7a' : isRoot ? '#b7a2ff' : isFrontier ? '#f9c573' : '#66dfaf';
      ctx2d.fill();
      if (isViolation) {
        ctx2d.beginPath();
        ctx2d.arc(n.x, n.y, 12 + Math.sin(p * 30) * 3, 0, Math.PI * 2);
        ctx2d.strokeStyle = 'rgba(255, 107, 122, 0.75)';
        ctx2d.lineWidth = 2;
        ctx2d.stroke();
      }
    }
  }

  function stepFrame(ts) {
    if (signal.aborted) return;
    if (!lastTs) lastTs = ts;
    if (!paused) {
      progress = Math.min(1, progress + (ts - lastTs) / durationMs);
      applyState(progress);
    }
    lastTs = ts;
    if (progress < 1) raf = globalThis.requestAnimationFrame?.(stepFrame);
    else raf = null;
  }

  function startAnimation() {
    if (raf != null) globalThis.cancelAnimationFrame?.(raf);
    paused = false;
    pauseBtn.textContent = 'Pause';
    if (reduced || typeof globalThis.requestAnimationFrame !== 'function') {
      progress = 1;
      applyState(1);
      return;
    }
    progress = 0;
    lastTs = 0;
    applyState(0);
    raf = globalThis.requestAnimationFrame(stepFrame);
  }

  function togglePause() {
    if (progress >= 1) return startAnimation();
    paused = !paused;
    pauseBtn.textContent = paused ? 'Resume' : 'Pause';
    if (!paused) lastTs = 0;
  }

  signal.addEventListener('abort', () => {
    if (raf != null) globalThis.cancelAnimationFrame?.(raf);
  }, { once: true });

  const hud = el('div', 'row vf-hud',
    el('span', 'vf-counter', el('small', 'muted', 'Explored states'), statesOut),
    el('span', 'vf-counter', el('small', 'muted', 'Transitions'), transOut),
    elapsedMs != null ? el('span', 'vf-counter', el('small', 'muted', 'Verifier time'), el('strong', '', `${elapsedMs.toLocaleString()} ms`)) : null,
    statusOut, replayBtn, pauseBtn);

  // Counterexample trace player when a failing trace is present.
  let tracePlayer = null;
  const trace = counterexample?.report?.counterexampleTrace;
  if (Array.isArray(trace) && trace.length) {
    const stepView = el('div', 'vf-trace-step');
    const player = transport(signal, index => {
      const s = trace[index];
      if (!s) return;
      const changes = record(s.changes) ? Object.entries(s.changes).map(([k, v]) => `${k}: ${JSON.stringify(v)}`).join(' · ') : '';
      stepView.replaceChildren(...[
        el('div', 'row', el('code', 'badge', `Step ${index + 1}`),
          el('strong', '', text(s.node) ?? text(s.action) ?? 'Transition'),
          text(s.consumed) ? el('small', 'muted', `← ${s.consumed}`) : null),
        changes ? el('small', 'vf-diff', changes) : null,
        json(s)].filter(Boolean));
    });
    player.reset(trace.length);
    tracePlayer = el('div', 'stack vf-trace',
      el('div', 'row', el('h3', '', `Counterexample trace · ${trace.length} steps`),
        text(counterexample.violation?.summary) ? el('span', 'badge danger', counterexample.violation.summary) : null),
      player.node, stepView);
  }

  startAnimation();
  return el('div', 'stack vf-viz', hud, pipeline, canvas, covStrip, propGrid, tracePlayer);
}

export function matrixView(att) {
  const rows = matrixRows(att);
  if (!rows.length) return null;
  const level = row => {
    const node = el('span', 'badge am-level', levels[row.level] ?? text(row.level) ?? 'Unknown');
    node.setAttribute('data-level', text(row.level) ?? 'unknown');
    return node;
  };
  const why = row => text(row.reason)
    ? el('div', 'stack am-why', el('span', '', row.otherReasons > 0 ? `${row.reason} (+${row.otherReasons} more, spec-wide)` : row.reason),
      text(row.fix) ? el('small', 'muted', `Fix: ${row.fix}`) : null, text(row.hint) ? el('small', 'muted', row.hint) : null)
    : text(row.hint) ? el('small', 'muted', row.hint) : '—';
  return el('div', 'stack am-matrix', el('h3', '', 'Assurance by declared property'),
    note('Strongest evidence per property. Only validated unbounded proofs and exhaustive bounded results count toward strict_formal.'),
    table(['Property', 'Assurance', 'Why not stronger', 'Assumptions'],
      rows.map(row => [text(row.property), level(row), why(row), Array.isArray(row.assumptions) && row.assumptions.length ? row.assumptions.join('; ') : null])));
}

function attestation(att) {
  if (!record(att)) return note('No attestation supplied.');
  const cert = att.certificate;
  const properties = Array.isArray(cert?.properties) ? cert.properties.filter(record) : [];
  const verdict = att.passed === true ? 'Pass claimed' : att.passed === false ? 'Failure reported' : 'Result unknown';
  return el('div', 'stack', el('div', 'row', badge(verdict), badge(text(att.tier) ?? 'Tier unknown'),
    badge(record(att.envelope) || att.envelopePresent === true ? 'Envelope present · unchecked'
      : att.envelopePresent === false ? 'No envelope supplied' : 'Envelope status unavailable'),
    el('small', '', text(att.verifierVersion))),
  note(`${number(count(att.exploredStates))} states explored · ${number(count(att.transitionsExplored))} transitions`),
  cert?.coverage?.truncated === true ? el('strong', 'danger', 'Certificate reports truncated exploration.') : null,
  matrixView(att),
  properties.length ? table(['Verify block', 'Property', 'Kind', 'Reported result', 'Scope', 'Engine'],
    properties.slice(0, 100).map(p => [text(p.verify), text(p.name), text(p.kind), text(p.result),
      text(p.scope) ?? (p.scope == null ? 'Bounded (default)' : 'Unknown'), text(p.engine)])) : disclosure('Properties claimed', att.propertiesProved),
  properties.length > 100 ? note('First 100 properties shown. See certificate for all results.') : null,
  disclosure('Coverage & gaps', cert?.coverage), disclosure('Mutation evidence', cert?.mutation),
  disclosure('Certificate · unsigned copy', cert));
}

function declarations(ir) {
  if (!record(ir)) return null;
  const sections = [
    ['Assurance requirements', ir.assurance], ['Verification blocks & bounds', ir.verifications],
    ['Policies', ir.policies], ['Budgets', ir.budgetDecls], ['Domains', ir.domainDecls],
    ['Agents', ir.agents], ['Judges', ir.judges], ['Decisions', ir.decisions],
    ['Roles', ir.roles], ['Tools', ir.tools], ['Actors', ir.actors],
  ];
  return el('div', 'stack', el('h3', '', 'Law declarations'),
    ...sections.map(([title, value]) => Array.isArray(value)
      ? value.length ? disclosure(`${title} · ${value.length}`, value) : null
      : disclosure(title, value)), disclosure('Full intermediate representation', ir));
}

function digest(value) {
  return typeof value === 'string' && /^[0-9a-f]{64}$/i.test(value) ? value.toLowerCase() : null;
}

function hashes(host, local) {
  return el('div', 'grid', ...['lawSha256', 'contractSha256'].map(key => {
    const running = digest(host[key]);
    const supplied = digest(local?.[key]);
    const comparison = !running || !supplied ? 'Unavailable' : running === supplied ? 'Matches host' : 'Mismatch';
    return el('div', 'analysis-digest', el('h3', '', key === 'lawSha256' ? 'Law · SHA-256' : 'Contract · SHA-256'),
      el('code', '', (local ? supplied : running) ?? 'Unavailable'),
      local ? el('strong', comparison === 'Mismatch' ? 'danger' : 'muted', comparison) : null);
  }));
}

function inspector(ctx, host) {
  const input = el('input');
  input.type = 'file';
  input.accept = '.json,application/json';
  const result = el('div', 'stack');
  result.setAttribute('role', 'status');
  input.onchange = async () => {
    const file = input.files[0];
    result.replaceChildren();
    if (!file) return;
    if (file.size > 8 * 1024 * 1024) {
      result.append(el('p', 'danger', 'Choose a bundle no larger than 8 MiB.'));
      return;
    }
    try {
      const bundle = JSON.parse(await file.text());
      if (ctx.signal.aborted || input.files[0] !== file) return;
      if (!text(bundle?.ir?.name)) throw new Error('Invalid bundle');
      result.append(el('div', 'stack',
        el('div', 'row', badge('Local · unverified'), el('strong', '', bundle.ir.name), text(bundle.ir.version)),
        hashes(host, bundle), el('h3', '', 'Local attestation claims'),
        verificationVisualizer(ctx.signal, bundle.attestation, null, null, bundle),
        attestation(bundle.attestation),
        declarations(bundle.ir), disclosure('Local law source', text(bundle.rawSource), 'aorg')));
    } catch {
      if (!ctx.signal.aborted && input.files[0] === file)
        result.replaceChildren(el('p', 'danger', 'Cannot inspect this file. Choose an exported OrgBundle JSON with an ir.name.'));
    }
  };
  return card('Compare a local bundle',
    note('Read only in this tab. Nothing is uploaded. Only declared hashes are compared; neither content nor signatures are verified.'),
    el('label', '', 'Exported .orgir.json · up to 8 MiB', input), result);
}

function assurance(ctx, data) {
  const { root, org } = ctx;
  const host = {
    lawSha256: data.bundle?.lawSha256 ?? org?.lawSha256,
    contractSha256: data.bundle?.contractSha256 ?? org?.contractSha256,
  };
  let update;
  if (org) {
    const topology = data.topology;
    const report = topology?.verification;
    const relevant = e => governance.has(kind(e)) || kind(e)?.startsWith('APPROVAL_') || kind(e)?.endsWith('_ESCALATE');
    const sample = note(''), log = el('div');
    const display = (flights, changed) => {
      sample.replaceChildren(scope(ctx, { flights }));
      if (!changed || changed.some(relevant)) log.replaceChildren(observations(org, flights.filter(relevant)));
    };
    const initial = data.flights.slice(-retention);
    display(initial);
    if (ctx.api.has('flights')) update = liveFlights(ctx, initial, display);
    const controls = topology?.nodes?.filter(n => ['role', 'decision', 'tool'].includes(n.kind));
    root.append(card('Host law & contract',
      el('div', 'row', badge(org.name ?? org.id), text(org.version ?? topology?.version)),
      hashes(host), disclosure('Law source · host snapshot', data.aorgSource, 'aorg'),
      disclosure('TLA+ source', data.tlaSource, 'tla')),
    card('Verification evidence',
      note('Host-reported claims only. This view does not verify signatures, trust keys or check the law.'),
      verificationVisualizer(ctx.signal, data.bundle?.attestation, report, data.counterexample, host),
      attestation(data.bundle?.attestation),
      report?.verifyName ? disclosure(`Host report · ${report.verifyName} · ${report.passed === false ? 'failed' : report.passed === true ? 'passed' : 'unknown'}`, report) : null,
      disclosure('Counterexample', data.counterexample)),
    card('Runtime observations', sample,
      note('Approvals, guard and contract events, limits, escalations, law changes, replay warnings, irreversible calls and shadow divergence. Last 50 matches. Silence is not proof of compliance.'),
      log),
    card('Declared controls', note('Topology describes configuration, not enforcement.'),
      controls?.length ? table(['Name', 'Kind', 'Rule / effect'], controls.map(n => [n.id, n.kind, n.subtitle]))
        : note(controls ? 'No roles, decisions or tools declared.' : 'Topology unavailable.'),
      topology?.domains?.length ? disclosure('Domain assumptions & guarantees', topology.domains) : null,
      declarations(data.bundle?.ir)));
  } else root.append(note('No organization selected. Host comparisons are unavailable.'));
  root.append(inspector(ctx, host));
  return update;
}

export async function renderAnalysis(ctx) {
  const { root, api, org, page, signal } = ctx;
  root.classList.add('analysis');
  if (page === 'intelligence' && !org) {
    root.append(el('div', 'empty', 'Select an organization to inspect model activity.'));
    return;
  }
  const data = org ? await api.snapshot(org.id, signal) : {};
  signal.throwIfAborted();
  if (api.info.mode === 'control' && api.has('flights')) {
    const flights = await readFlights(ctx);
    signal.throwIfAborted();
    data.flights = flights;
  }
  return page === 'assurance' ? assurance(ctx, data) : intelligence(ctx, data);
}
