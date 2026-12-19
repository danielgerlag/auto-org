import { button, countLabel, el, highlightCode, metric, table } from './ui.js';
import { formatUsd } from './evidence.js';

// Evidence classes are kept visually distinct so nobody mistakes an estimate or a replay for a proof.
const evidence = {
  recorded: ['Recorded input', 'What the replay log actually contains.'],
  replayed: ['Replayed outcome', 'Computed by the real OrgStepKernel from recorded inputs and recorded effect results only.'],
  estimate: ['Estimate', 'Derived from replayed call counts and unit prices; not a measurement.'],
  proof: ['Formal proof', 'What is (and is not) formally established.'],
};

const statusText = {
  replayed: 'Replayed',
  uncertain: 'Uncertain',
  incompatible: 'Incompatible',
  incomplete_trace: 'Incomplete trace',
};

const outcomeText = {
  committed: 'Committed',
  guard_blocked: 'Guard blocked',
  stashed: 'Stashed',
  duplicate: 'Duplicate ignored',
  violation: 'Contract violation',
  rejected: 'Rejected',
  unknown: 'Unknown',
  suppressed: 'Would not happen',
  not_delivered: 'Not delivered',
  incompatible: 'Incompatible',
  error: 'Kernel error',
};

const originText = {
  recorded_input: 'Recorded input',
  actor_emit: 'Actor emit',
  approval_response: 'Human response',
  approval_timeout: 'Approval timeout',
  agent_output: 'Agent output',
  timer: 'Timer',
  redelivery: 'Redelivery',
  candidate_only: 'Candidate only',
};

/** Correlations in a replay JSONL text, most recent first. Tolerates bad lines; never keeps payload values. */
export function summarizeTrace(text) {
  const map = new Map();
  let records = 0, malformed = 0, index = 0;
  const array = text.trimStart().startsWith('[');
  let rows;
  try { rows = array ? JSON.parse(text) : text.split('\n'); }
  catch { return { records: 0, malformed: 1, correlations: [] }; }
  for (const row of rows) {
    if (!array && !row.trim()) continue;
    let raw = row;
    if (!array) {
      try { raw = JSON.parse(row); } catch { malformed++; continue; }
    }
    const fields = new Map(Object.entries(raw && typeof raw === 'object' && !Array.isArray(raw) ? raw : {})
      .map(([k, v]) => [k.toLowerCase(), v]));
    const corr = fields.get('correlationid'), msg = fields.get('msgtype'), target = fields.get('target');
    const payload = fields.get('payload');
    if (![corr, msg, target, fields.get('envelopeid'), fields.get('sender')].every(v => typeof v === 'string' && v)
      || !payload || typeof payload !== 'object' || Array.isArray(payload)
      || (fields.get('effectresults') != null && !Array.isArray(fields.get('effectresults')))) {
      malformed++;
      continue;
    }
    records++;
    const entry = map.get(corr) ?? { correlationId: corr, turns: 0, firstMsgType: msg, actors: new Set(), lastIndex: 0 };
    entry.turns++;
    entry.lastMsgType = msg;
    entry.lastIndex = index++;
    entry.actors.add(target);
    map.set(corr, entry);
  }
  const correlations = [...map.values()]
    .sort((a, b) => b.lastIndex - a.lastIndex)
    .map(({ actors, ...rest }) => ({ ...rest, actors: [...actors].sort() }));
  return { records, malformed, correlations };
}

/** One-line answer for the selected request. */
export function verdict(diff) {
  if (!diff) return { tone: 'muted', title: 'Request not found in this trace', detail: '' };
  const b = diff.baseline.outcome, c = diff.candidate.outcome;
  switch (diff.status) {
    case 'incompatible':
      return { tone: 'red', title: 'The candidate cannot accept this request', detail: diff.reasons[0] ?? '' };
    case 'incomplete_trace':
      return { tone: 'amber', title: 'The recording is incomplete for this request', detail: diff.reasons[0] ?? '' };
    case 'uncertain':
      return { tone: 'amber', title: 'Cannot be decided from the recording',
        detail: diff.reasons[0] ?? 'The candidate needs data that was never recorded.' };
  }
  if (diff.outcomeChanged) return { tone: 'violet', title: `Outcome changes: ${b} → ${c}`, detail: diff.intentChanged ? 'The actions taken change too.' : '' };
  if (diff.intentChanged) return { tone: 'violet', title: `Same outcome (${b}), different actions`, detail: '' };
  return { tone: 'green', title: `No change: ${b}`, detail: 'Identical outcome and actions under both laws.' };
}

function tag(kind) {
  const [label, title] = evidence[kind];
  const node = el('span', `cf-tag cf-${kind}`, label);
  node.title = title;
  return node;
}

function section(kind, title, ...children) {
  const head = el('div', 'row cf-head', el('h2', '', title), tag(kind));
  return el('section', `card stack cf-section cf-section-${kind}`, head, ...children);
}

function chip(text, tone) {
  return el('span', `badge cf-tone-${tone}`, text);
}

function delta(b, c, format = v => String(v)) {
  if (b == null || c == null) return '—';
  const d = c - b;
  return d === 0 ? '±0' : `${d > 0 ? '+' : '−'}${format(Math.abs(d))}`;
}

function lines(items, empty = 'None') {
  return items?.length ? el('ul', 'cf-list', ...items.map(item => el('li', '', item))) : el('span', 'muted', empty);
}

function sideCard(label, law, summary, highlight, changes = []) {
  return el('div', `cf-side${highlight ? ' cf-changed' : ''}`,
    el('div', 'row', el('strong', '', label), el('small', 'muted', law)),
    changes.length ? el('div', 'row cf-changes', ...changes.map(text => el('code', '', text))) : null,
    el('div', 'cf-outcome', summary.outcome),
    summary.openEnded ? el('small', 'muted', 'Continues beyond the recording (awaiting a response that was never recorded).') : null,
    el('h4', '', 'Decisions'), lines(summary.decisions),
    el('h4', '', 'Actions'), lines(summary.intents),
    summary.notes?.length ? el('details', '', el('summary', '', countLabel(summary.notes.length, 'note')), lines(summary.notes)) : null);
}

function turnCell(view) {
  const tone = view.outcome === 'suppressed' || view.outcome === 'not_delivered' ? 'muted'
    : ['unknown', 'error', 'incompatible', 'rejected', 'violation'].includes(view.outcome) ? 'amber' : 'accent';
  const details = [...(view.decisions ?? []), ...(view.intents ?? [])];
  return el('div', 'cf-turn', chip(outcomeText[view.outcome] ?? view.outcome, tone),
    view.key ? el('small', 'muted', ` [${view.key}]`) : null,
    details.length ? lines(details) : null,
    view.note || view.detail ? el('small', 'muted cf-note', view.note ?? view.detail) : null);
}

function timeline(focus) {
  if (!focus?.steps?.length) return el('p', 'muted', 'No recorded turns for this request.');
  const rows = focus.steps.map(step => {
    const row = el('tr', step.diverged ? 'cf-diverged' : '',
      el('td', '', String(step.sequence)),
      el('td', '', el('span', `cf-origin${step.origin === 'recorded_input' ? ' cf-recorded' : ''}`, originText[step.origin] ?? step.origin)),
      el('td', '', el('div', '', el('strong', '', step.msgType)),
        el('small', 'muted', `${step.sender} → ${step.target}`),
        step.payloadFields?.length ? el('small', 'muted cf-fields', `fields: ${step.payloadFields.join(', ')}`) : null),
      el('td', '', turnCell(step.baseline)),
      el('td', '', turnCell(step.candidate)));
    return row;
  });
  const wrap = el('div', 'table-wrap', el('table', 'cf-timeline',
    el('thead', '', el('tr', '', ...['#', 'Origin', 'Message', 'Baseline', 'Candidate'].map(h => el('th', '', h)))),
    el('tbody', '', ...rows)));
  return el('div', 'stack', wrap,
    focus.stepsTruncated ? el('small', 'muted', 'Timeline truncated.') : null,
    el('small', 'muted', 'Payload values and recorded effect results are never shown; only field names.'));
}

function populationView(pop, select) {
  const pct = pop.correlations ? Math.round(pop.changed * 1000 / pop.correlations) / 10 : 0;
  const metrics = el('div', 'metrics',
    metric('Requests replayed', String(pop.correlations)),
    metric('Affected', String(pop.changed), `${pct}% · outcome ${pop.outcomeChanged} · actions ${pop.intentChanged}`),
    metric('Unchanged', String(pop.unchanged)),
    metric('Could be affected', String(pop.affectedUpperBound), 'Includes uncertain, incompatible and incomplete requests'),
    metric('Uncertain', String(pop.uncertain)),
    metric('Incompatible', String(pop.incompatible)),
    metric('Incomplete trace', String(pop.incompleteTrace)));
  if (!pop.differences.length)
    return el('div', 'stack', metrics, el('p', 'empty', 'No request in the recording changes or needs attention.'));
  const rows = pop.differences.map(d => [
    button(d.correlationId, () => select(d.correlationId), 'cf-link'),
    chip(statusText[d.status] ?? d.status, d.status === 'replayed' ? 'violet' : d.status === 'incompatible' ? 'red' : 'amber'),
    d.baseline.outcome,
    d.candidate.outcome,
    [d.outcomeChanged && 'outcome', d.intentChanged && 'actions'].filter(Boolean).join(' + ') || '—',
    d.reasons[0] ?? '',
  ]);
  return el('div', 'stack', metrics,
    table(['Request', 'Status', 'Baseline', 'Candidate', 'Changes', 'Why'], rows),
    pop.differencesTruncated ? el('small', 'muted', 'Only the first differences are listed.') : null);
}

function costView(costs) {
  const usd = v => formatUsd(v);
  const priced = costs.lines.some(line => line.unitUsd != null);
  const metrics = el('div', 'metrics',
    priced
      ? metric('Estimated spend', `${usd(costs.baselinePricedUsd)} → ${usd(costs.candidatePricedUsd)}`,
        `Δ ${delta(costs.baselinePricedUsd, costs.candidatePricedUsd, usd)} on priced calls`)
      : metric('Estimated spend', 'Unpriced', 'No unit price is known for any call involved.'),
    metric('Human approvals', `${costs.baselineApprovals} → ${costs.candidateApprovals}`, `Δ ${delta(costs.baselineApprovals, costs.candidateApprovals)}`),
    metric('Escalations', `${costs.baselineEscalations} → ${costs.candidateEscalations}`, `Δ ${delta(costs.baselineEscalations, costs.candidateEscalations)}`),
    costs.baselineHumanMinutes != null
      ? metric('Reviewer time', `${costs.baselineHumanMinutes} → ${costs.candidateHumanMinutes} min`, `Δ ${delta(costs.baselineHumanMinutes, costs.candidateHumanMinutes)} min`)
      : null);
  const rows = costs.lines.map(line => [
    line.category.replace('_', ' '), line.name, String(line.baselineCount), String(line.candidateCount),
    delta(line.baselineCount, line.candidateCount),
    line.unitUsd == null ? (['approval', 'escalation', 'extern'].includes(line.category) ? 'n/a' : 'Unpriced') : usd(line.unitUsd),
    line.baselineUsd == null || line.candidateUsd == null ? '—' : delta(line.baselineUsd, line.candidateUsd, usd),
  ]);
  const unpriced = costs.baselineUnpricedCalls + costs.candidateUnpricedCalls;
  return el('div', 'stack', metrics,
    rows.length ? table(['Kind', 'Name', 'Baseline', 'Candidate', 'Δ calls', 'Unit price', 'Δ USD'], rows)
      : el('p', 'muted', 'No billable calls or human work in the replayed requests.'),
    unpriced ? el('small', 'muted', `Unpriced calls (excluded from the dollar estimate): ${costs.baselineUnpricedCalls} baseline, ${costs.candidateUnpricedCalls} candidate.`) : null,
    lines(costs.sources, 'No price sources.'));
}

const proofChips = {
  tunable_envelope: ['Tunables inside the bounds aorg verify covers', 'accent'],
  identical_law: ['Same law and tunables as the active bundle', 'accent'],
};

// The StateMigrator classification is about how a candidate deploys, never about whether behaviour changes.
const deployChips = {
  NO_SEMANTIC_CHANGE: ['Deploy: same bundle', 'accent'],
  HOT_SWAP_SAFE: ['Deploy: hot-swap safe', 'accent'],
  MIGRATION_SAFE: ['Deploy: verified state migration', 'accent'],
  REDEPLOY_REQUIRED: ['Deploy: full redeploy required', 'amber'],
};

export function deployChip(classification) {
  return deployChips[classification] ?? [`Deploy: ${String(classification).replaceAll('_', ' ').toLowerCase()}`, 'amber'];
}

function proofView(report) {
  const { proof, compatibility } = report;
  const [label, tone] = proof.established ? ['Established', 'green']
    : proofChips[proof.kind] ?? ['Not proven: verify the candidate before deploying', 'amber'];
  return el('div', 'stack',
    el('div', 'row', chip(label, tone), chip(...deployChip(compatibility.classification))),
    el('p', '', proof.statement),
    el('small', 'muted', compatibility.detail),
    compatibility.incompatibilities.length ? el('div', '', el('h4', '', 'Incompatibilities'), lines(compatibility.incompatibilities)) : null,
    compatibility.staticDiagnostics.length
      ? el('details', '', el('summary', '', countLabel(compatibility.staticDiagnostics.length, 'static diagnostic')),
        lines(compatibility.staticDiagnostics.map(d => `${d.severity} ${d.code}: ${d.message}`)))
      : null,
    lines(proof.notes));
}

function traceView(report, response) {
  const t = report.trace;
  return el('div', 'stack',
    el('div', 'metrics',
      metric('Recorded turns', String(t.records), response.traceSource === 'upload' ? 'uploaded trace' : 'host replay log'),
      metric('Requests', String(t.correlations)),
      metric('External inputs', String(t.ingressRecords)),
      metric('Derived deliveries', String(t.derivedRecords), `${t.redeliveries} redeliveries`)),
    t.truncated ? el('p', 'cf-warn', 'Only the most recent part of the recording was used; state at the start of the window is rebuilt from defaults.') : null,
    response.malformedLines ? el('p', 'cf-warn', `${countLabel(response.malformedLines, 'malformed line')} skipped (lines ${response.malformedLineNumbers.join(', ')}).`) : null,
    t.notes.length ? lines(t.notes) : el('small', 'muted', 'The baseline replay reproduces every recorded delivery.'),
    el('details', '', el('summary', '', 'Assumptions'), lines(report.assumptions)),
    report.limits.length ? el('p', 'cf-warn', report.limits.join(' ')) : null);
}

/** Tunables whose value differs between the two sides, e.g. "FraudRoute#0: 0.85 → 0.55". */
export function tunableChanges(baseline = {}, candidate = {}) {
  return [...new Set([...Object.keys(baseline), ...Object.keys(candidate)])].sort()
    .filter(key => baseline[key] !== candidate[key])
    .map(key => `${key}: ${baseline[key] ?? 'default'} → ${candidate[key] ?? 'default'}`);
}

export function renderReport(response, { select } = {}) {
  const report = response.report;
  const focus = report.focus;
  const diff = focus?.diff;
  const v = verdict(diff);
  const baseLaw = `${report.baseline.orgName} ${report.baseline.version} · ${report.baseline.lawSha256.slice(0, 12)}`;
  const candLaw = `${report.candidate.orgName} ${report.candidate.version} · ${report.candidate.lawSha256.slice(0, 12)}${response.sourceChanged ? '' : ' (tunables only)'}`;

  const banner = el('div', `cf-verdict cf-tone-${v.tone}`, el('small', '', focus ? `Request ${focus.correlationId}` : 'Population only'),
    el('strong', '', v.title), v.detail ? el('span', '', v.detail) : null,
    diff ? el('div', 'row', chip(statusText[diff.status] ?? diff.status, v.tone)) : null);
  banner.setAttribute('role', 'status');

  const legend = el('div', 'row cf-legend', ...Object.keys(evidence).map(kind => el('span', 'row', tag(kind), el('small', 'muted', evidence[kind][1]))));

  const nodes = [banner, legend];
  if (diff) {
    nodes.push(section('replayed', 'Side by side',
      el('div', 'cf-sides',
        sideCard('Baseline', baseLaw, diff.baseline, false),
        sideCard('Candidate', candLaw, diff.candidate, diff.outcomeChanged || diff.intentChanged,
          tunableChanges(report.baseline.tunables, report.candidate.tunables))),
      diff.reasons.length && diff.status !== 'replayed' ? el('div', 'cf-warn', el('strong', '', 'Why: '), lines(diff.reasons)) : null));
    nodes.push(section('replayed', 'Step by step', timeline(focus)));
  }
  nodes.push(section('replayed', 'Across the recording', populationView(report.population, select ?? (() => {}))));
  nodes.push(section('estimate', 'Cost and approval workload', costView(report.costs)));
  nodes.push(section('proof', 'Proof and compatibility', proofView(report)));
  nodes.push(section('recorded', 'Recorded input', traceView(report, response)));
  return el('div', 'stack cf-results', ...nodes);
}

function unavailable(api) {
  const reason = api.info.mode === 'control'
    ? 'Control planes manage many organizations; run counterfactual comparisons on the organization\'s own host (aorg viz or the aorg-server UI) or with `aorg diff --impact`.'
    : 'This host does not offer counterfactual replay. Use a .NET host (aorg viz or aorg-server with the UI enabled).';
  return el('div', 'card stack', el('h2', '', 'Counterfactual replay is not available here'), el('p', 'muted', reason));
}

export async function render(ctx) {
  const { root, api, org, params, signal, notify } = ctx;
  if (!api.has('counterfactual') || api.info.mode === 'control') {
    root.append(unavailable(api));
    return async () => true;
  }
  const info = await api.counterfactualInfo(org?.id, signal);
  signal.throwIfAborted();

  let traceMode = info.recording.records > 0 ? 'host' : 'upload';
  let upload = null;
  let selected = params.get('correlation') || '';
  let running = null;

  // --- Recording ---------------------------------------------------------------------------
  const hostChoice = el('input');
  hostChoice.type = 'radio';
  hostChoice.name = 'cf-trace';
  hostChoice.checked = traceMode === 'host';
  hostChoice.disabled = !info.recording.records;
  const uploadChoice = el('input');
  uploadChoice.type = 'radio';
  uploadChoice.name = 'cf-trace';
  uploadChoice.checked = traceMode === 'upload';
  const file = el('input');
  file.type = 'file';
  file.accept = '.jsonl,.json,application/json,text/plain';
  const fileNote = el('small', 'muted', 'Processed in memory by this host for this comparison only; not stored.');
  const recordingNote = info.recording.issue ?? (info.recording.configured
    ? `${countLabel(info.recording.records, 'recorded turn')}${info.recording.truncated ? ' (most recent part)' : ''}`
    : 'No replay log configured on this host ([telemetry].replay_log).');

  const filter = el('input');
  filter.type = 'search';
  filter.placeholder = 'Filter by correlation ID, message or actor';
  filter.setAttribute('aria-label', 'Filter requests');
  const list = el('div', 'cf-incidents');
  list.setAttribute('role', 'listbox');
  list.setAttribute('aria-label', 'Recorded requests');

  function correlations() {
    return traceMode === 'upload' ? upload?.summary.correlations ?? [] : info.correlations;
  }
  function drawList() {
    const term = (filter.value ?? '').trim().toLowerCase();
    const items = correlations().filter(c => !term ||
      [c.correlationId, c.firstMsgType, c.lastMsgType, ...(c.actors ?? [])].some(v => String(v).toLowerCase().includes(term)));
    // A deep link or a report row may refer to an older incident outside the recent list.
    if (!term && selected && traceMode === 'host' && !items.some(c => c.correlationId === selected))
      items.unshift({ correlationId: selected, firstMsgType: 'Outside the recent list' });
    if (!items.some(c => c.correlationId === selected)) selected = items[0]?.correlationId ?? '';
    const visible = items.slice(0, 200);
    const chosen = items.find(c => c.correlationId === selected);
    if (chosen && !visible.includes(chosen)) visible.unshift(chosen);
    list.replaceChildren(...visible.map(c => {
      const item = button('', () => { invalidate(); selected = c.correlationId; drawList(); }, 'cf-incident');
      item.setAttribute('role', 'option');
      item.setAttribute('aria-selected', String(c.correlationId === selected));
      item.append(el('strong', '', c.correlationId),
        el('small', 'muted', `${c.turns == null ? '' : `${countLabel(c.turns, 'turn')} · `}${c.firstMsgType}${c.lastMsgType && c.lastMsgType !== c.firstMsgType ? ` → ${c.lastMsgType}` : ''}`),
        el('small', 'muted', (c.actors ?? []).join(', ')));
      return item;
    }));
    if (!items.length) list.append(el('p', 'empty', traceMode === 'upload' && !upload
      ? 'Choose a replay JSONL file to list its requests.' : 'No recorded requests match.'));
    runButton.disabled = !!running || !selected || (traceMode === 'upload' && !upload);
  }
  filter.oninput = () => { invalidate(); drawList(); };
  hostChoice.onchange = () => { invalidate(); selected = ''; traceMode = 'host'; drawList(); };
  uploadChoice.onchange = () => { invalidate(); selected = ''; traceMode = 'upload'; drawList(); };
  file.onchange = async () => {
    const chosen = file.files?.[0];
    if (!chosen) return;
    invalidate();
    upload = null;
    selected = '';
    traceMode = 'upload';
    uploadChoice.checked = true;
    fileNote.textContent = '';
    drawList();
    if (chosen.size > info.limits.maxUploadBytes) {
      notify(`Trace is larger than ${Math.round(info.limits.maxUploadBytes / 1048576)} MB.`);
      return;
    }
    let text;
    try { text = await chosen.text(); }
    catch (error) { notify(`Cannot read this trace: ${error.message}`); return; }
    if (signal.aborted || file.files?.[0] !== chosen) return;
    const summary = summarizeTrace(text);
    upload = { name: chosen.name, text, summary };
    fileNote.textContent = `${chosen.name}: ${countLabel(summary.records, 'turn')} in ${countLabel(summary.correlations.length, 'request')}` +
      (summary.malformed ? `, ${summary.malformed} malformed line(s) skipped` : '') + '. Not stored.';
    drawList();
  };

  const recording = el('section', 'card stack cf-step',
    el('div', 'row cf-head', el('h2', '', '1 · Pick a recorded request'), tag('recorded')),
    el('div', 'cf-sources',
      el('label', 'cf-choice', el('span', 'row', hostChoice, el('strong', '', 'This host\'s replay log')), el('small', 'muted', recordingNote)),
      el('label', 'cf-choice', el('span', 'row', uploadChoice, el('strong', '', 'Upload a replay trace')), file, fileNote)),
    filter, list);

  // --- Candidate -------------------------------------------------------------------------------
  let candidateMode = info.baseline.tunables.length ? 'tunables' : 'source';
  const tunableInputs = new Map();
  const tunableRows = info.baseline.tunables.map(t => {
    const input = el('input');
    input.type = 'number';
    input.min = String(t.min);
    input.max = String(t.max);
    input.step = 'any';
    input.value = String(t.current);
    input.setAttribute('aria-label', `Candidate value for ${t.key}`);
    tunableInputs.set(t.key, { input, spec: t });
    const range = el('input');
    range.type = 'range';
    range.min = String(t.min);
    range.max = String(t.max);
    range.step = String((t.max - t.min) / 100 || 0.01);
    range.value = String(t.current);
    range.setAttribute('aria-label', `${t.key} slider`);
    range.oninput = () => { input.value = range.value; };
    input.oninput = () => { range.value = input.value; };
    return el('div', 'cf-tunable', el('div', 'row', el('code', '', t.key),
      el('small', 'muted', `active ${t.current} · default ${t.defaultValue} · declared bounds ${t.min}..${t.max}`)), el('div', 'row', range, input));
  });

  const source = el('textarea');
  source.rows = 22;
  source.spellcheck = false;
  source.value = info.baseline.source ?? '';
  source.setAttribute('aria-label', 'Candidate .aorg source');
  const backdrop = el('pre', 'hl-code hl-backdrop');
  backdrop.setAttribute('aria-hidden', 'true');
  const editor = el('div', 'hl-editor hl-active', backdrop, source);
  function highlight() {
    const text = source.value;
    backdrop.replaceChildren(...highlightCode(text.endsWith('\n') ? `${text} ` : text, 'aorg').children);
    backdrop.scrollTop = source.scrollTop;
    backdrop.scrollLeft = source.scrollLeft;
  }
  source.addEventListener?.('input', highlight);
  source.onscroll = () => { backdrop.scrollTop = source.scrollTop; backdrop.scrollLeft = source.scrollLeft; };
  highlight();
  const changedLines = el('small', 'muted');
  function countChanges() {
    if (!info.baseline.source) return;
    const a = info.baseline.source.split(/\r?\n/), b = source.value.split(/\r?\n/);
    let n = Math.abs(a.length - b.length);
    for (let i = 0; i < Math.min(a.length, b.length); i++) if (a[i] !== b[i]) n++;
    changedLines.textContent = n ? `${countLabel(n, 'line')} changed from the active law.` : 'Identical to the active law — edit a rule to fork it.';
  }
  source.addEventListener?.('input', countChanges);
  countChanges();

  const tunablesPane = el('div', 'stack',
    tunableRows.length ? el('div', 'stack', ...tunableRows)
      : el('p', 'muted', 'The active law declares no tunables. Edit the source instead.'),
    el('small', 'muted', 'Values must stay inside the declared bounds.'));
  const sourcePane = el('div', 'stack',
    info.baseline.source ? null : el('p', 'cf-warn', `${info.baseline.sourceIssue ?? 'The active source is not available.'} Paste a self-contained candidate below.`),
    editor, info.baseline.source ? el('div', 'row', changedLines,
      button('Reset to active law', () => { invalidate(); source.value = info.baseline.source; highlight(); countChanges(); })) : null,
    el('small', 'muted', 'Must be self-contained: imports, file-backed domains and skills are refused.'));
  const tunablesTab = button('Tune a rule', () => { invalidate(); setMode('tunables'); }, 'cf-tab');
  const sourceTab = button('Edit the law', () => { invalidate(); setMode('source'); }, 'cf-tab');
  function setMode(mode) {
    candidateMode = mode;
    tunablesTab.setAttribute('aria-pressed', String(mode === 'tunables'));
    sourceTab.setAttribute('aria-pressed', String(mode === 'source'));
    tunablesPane.hidden = mode !== 'tunables';
    sourcePane.hidden = mode !== 'source';
  }
  setMode(candidateMode);

  const minutes = el('input');
  minutes.type = 'number';
  minutes.min = '0';
  minutes.max = '10000';
  minutes.step = 'any';
  minutes.placeholder = 'optional';
  minutes.setAttribute('aria-label', 'Reviewer minutes per approval');

  const candidate = el('section', 'card stack cf-step',
    el('div', 'row cf-head', el('h2', '', '2 · Fork the law'),
      el('small', 'muted', `Baseline: ${info.baseline.orgName} ${info.baseline.version} · law ${info.baseline.lawSha256.slice(0, 12)}`)),
    el('div', 'row cf-tabs', tunablesTab, sourceTab),
    tunablesPane, sourcePane,
    el('label', 'cf-minutes', 'Reviewer minutes per approval', minutes,
      el('small', 'muted', 'Used only to estimate human workload.')));

  // --- Run -------------------------------------------------------------------------------------
  const results = el('div', 'stack');
  results.setAttribute('aria-live', 'polite');
  const failure = el('p', 'cf-error');
  failure.setAttribute('role', 'alert');
  failure.hidden = true;

  function invalidate() {
    running?.abort();
    results.replaceChildren();
    failure.hidden = true;
  }
  candidate.addEventListener?.('input', invalidate);

  function request() {
    const body = { correlationId: selected };
    if (info.baseline.irSha256) body.baselineIrSha256 = info.baseline.irSha256;
    if (candidateMode === 'source') {
      if (!source.value.trim()) throw new Error('The candidate source is empty.');
      body.candidateSource = source.value;
    } else {
      const tunables = {};
      for (const [key, { input, spec }] of tunableInputs) {
        const value = Number(input.value);
        if (input.value === '' || !Number.isFinite(value) || value < spec.min || value > spec.max)
          throw new Error(`${key} must be between ${spec.min} and ${spec.max}.`);
        tunables[key] = value;
      }
      body.candidateTunables = tunables;
    }
    if (traceMode === 'upload') {
      if (!upload) throw new Error('Choose a replay trace file first.');
      body.trace = upload.text;
    }
    const m = Number(minutes.value);
    if (minutes.value) {
      if (!Number.isFinite(m) || m < 0 || m > 10000) throw new Error('Reviewer minutes must be between 0 and 10000.');
      body.minutesPerApproval = m;
    }
    return body;
  }

  async function run() {
    if (running) return;
    invalidate();
    let body;
    try { body = request(); }
    catch (error) {
      failure.textContent = error.message;
      failure.hidden = false;
      return;
    }
    const controller = new AbortController();
    running = controller;
    const abort = () => controller.abort();
    signal.addEventListener('abort', abort, { once: true });
    runButton.disabled = true;
    runButton.textContent = 'Replaying…';
    try {
      const response = await api.counterfactual(org?.id, body, controller.signal);
      if (controller.signal.aborted) return;
      results.replaceChildren(renderReport(response, {
        select: id => {
          filter.value = '';
          selected = id;
          drawList();
          run();
        },
      }));
      results.scrollIntoView?.({ behavior: 'smooth', block: 'start' });
    } catch (error) {
      if (controller.signal.aborted) return;
      failure.replaceChildren(el('strong', '', error.message),
        error.diagnostics?.length ? lines(error.diagnostics.slice(0, 20).map(d => `${d.severity} ${d.code}: ${d.message}`)) : '');
      failure.hidden = false;
    } finally {
      signal.removeEventListener('abort', abort);
      running = null;
      runButton.textContent = 'Compare baseline and candidate';
      drawList();
    }
  }
  const runButton = button('Compare baseline and candidate', run, 'primary');
  const actions = el('div', 'row cf-run', runButton,
    el('small', 'muted', 'Runs the real kernel twice on isolated state. Nothing is dispatched and live state is untouched.'));

  const intro = el('p', 'muted cf-intro',
    'Pick a request from history, change a rule, and see what would have happened: the outcome, how many other requests move, and what it costs in calls and human approvals.');
  root.append(intro, el('div', 'cf-setup', recording, candidate), actions, failure, results);
  drawList();
  return async () => true;
}
