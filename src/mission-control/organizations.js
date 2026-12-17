import { button, el, highlightCode, json } from './ui.js';
import { renderTopologyPreview } from './explore.js';

function link(label, page, id, params = {}) {
  const node = el('a', '', label);
  const query = new URLSearchParams(params);
  if (id != null) query.set('org', id);
  node.href = `#${page}${query.size ? '?' + query : ''}`;
  return node;
}

function badge(status) {
  const node = el('span', 'badge org-status', status || 'Not reported');
  node.dataset.status = status;
  return node;
}

function facts(entries) {
  return el('dl', 'org-facts', ...entries.map(([name, value]) =>
    el('div', '', el('dt', 'muted', name), el('dd', '', value ?? '—'))));
}

function fingerprints(record) {
  return facts([['Contract SHA-256', record.contractSha256], ['Law SHA-256', record.lawSha256]]);
}

function inventory({ orgs, org }, lifecycle) {
  const count = el('span', 'badge', orgs.length);
  const panel = el('section', 'card stack',
    el('div', 'row', el('h2', '', 'Inventory'), count,
      lifecycle ? link('Deploy new', 'deploy', org?.id) : null));
  if (!orgs.length) {
    panel.append(el('p', 'empty', 'No organizations deployed.'));
    return panel;
  }
  const search = el('input');
  search.type = 'search';
  search.placeholder = 'Name, ID or status';
  const empty = el('p', 'muted', 'No matches');
  empty.hidden = true;
  const items = orgs.map(item => {
    const node = link(item.name || item.id, 'orgs', item.id);
    if (item.id === org?.id) node.setAttribute('aria-current', 'true');
    node.append(el('small', '', item.id, item.version ? ` · ${item.version}` : ''), badge(item.status));
    return node;
  });
  search.oninput = () => {
    const term = search.value.trim().toLowerCase();
    let shown = 0;
    items.forEach((node, i) => {
      const { name, id, status } = orgs[i];
      node.hidden = ![name, id, status].join(' ').toLowerCase().includes(term);
      if (!node.hidden) shown++;
    });
    count.textContent = shown;
    empty.hidden = shown !== 0;
  };
  if (orgs.length > 1) panel.append(el('label', '', 'Find organization', search));
  panel.append(el('div', 'org-list', ...items), empty);
  return panel;
}

function overview({ api, org }, record) {
  const map = api.has('bootstrap') || api.has('topology');
  const links = [
    [map, 'Map', 'map'],
    [api.has('state') || api.has('keyedState'), 'State', 'state'],
    [api.has('inbox') || api.has('roleTasks') || api.has('memories'), 'Inbox', 'inbox'],
    [api.has('flights'), 'Flights', 'flights'],
    [map || org.contractSha256 || org.lawSha256, 'Assurance', 'assurance'],
  ].filter(([available]) => available).map(([, label, page]) => link(label, page, org.id));
  return el('section', 'card stack',
    el('div', 'row', el('h2', '', org.name || org.id), badge(org.status)),
    facts([['Organization ID', org.id], ['Version', org.version],
      ['Generation', org.generation], ['Updated', record?.updatedAt && new Date(record.updatedAt).toLocaleString()]]),
    fingerprints(org), links.length ? el('div', 'row org-links', ...links) : null);
}

function history(entries) {
  return el('section', 'card', el('h2', '', 'Deployment history'),
    !entries.length ? el('p', 'muted', 'No changes recorded.') :
      el('div', 'org-history', ...[...entries].reverse().map(entry =>
        el('details', '',
          el('summary', '', el('strong', '', `#${entry.generation} · ${entry.action}`),
            ` · ${entry.orgVersion}`, el('small', '', new Date(entry.timestamp).toLocaleString())),
          fingerprints(entry)))));
}

const changed = 'The deployment changed. Refresh and review the target before continuing.';

async function current({ api, signal, org }, expected) {
  const record = await api.get(`/v1/orgs/${org.id}`, signal);
  if (record.orgId !== org.id || record.generation !== org.generation || record.status !== org.status ||
      record.contractSha256 !== org.contractSha256 || record.lawSha256 !== org.lawSha256 ||
      (expected && (expected.updatedAt !== record.updatedAt || expected.deleteRevision !== record.deleteRevision)))
    throw new Error(changed);
  return record;
}

function actions(ctx, title) {
  const controls = el('fieldset', 'stack org-controls', el('legend', '', title));
  const message = el('p', 'muted');
  message.tabIndex = -1;
  message.setAttribute('role', 'status');
  const panel = el('section', 'card stack', controls, message);
  async function run(label, task) {
    if (controls.disabled || ctx.signal.aborted) return;
    controls.disabled = true;
    message.className = 'muted';
    message.textContent = `${label}…`;
    message.focus();
    try {
      const result = await task();
      if (ctx.signal.aborted) return;
      if (result) {
        message.textContent = result;
        ctx.notify(result);
        return;
      }
      message.textContent = '';
    } catch (error) {
      if (ctx.signal.aborted) return;
      message.className = 'danger';
      message.textContent = error.status === 401
        ? 'Unauthorized (401). Check your session. Changes require separate control plane admin authorization.'
        : error.message;
    }
    controls.disabled = false;
  }
  return { controls, panel, run };
}

function lifecyclePanel(ctx, record) {
  const { api, org, signal, go, refresh } = ctx;
  const { controls, panel, run } = actions(ctx, 'Lifecycle');
  function change(label, effect) {
    const retire = label === 'Retire';
    return button(label, () => run(label, async () => {
      if (!await ctx.confirmAction({ context: `${org.id} · Generation ${org.generation}`,
        title: `${label} organization?`, detail: effect, action: label, danger: retire })) return;
      await current(ctx, record);
      signal.throwIfAborted();
      const result = retire
        ? await api.remove(`/v1/orgs/${org.id}?expectedRevision=${encodeURIComponent(record.deleteRevision)}`, signal)
        : await api.post(api.path(org.id, label.toLowerCase()), {}, signal);
      if (signal.aborted) return;
      if (retire) go('orgs');
      else refresh();
      return `${org.id} · ${retire ? 'retired' : result.status}${result.inboxPurgePending ? ' · Inbox purge pending' : ''}`;
    }), retire ? 'danger' : '');
  }
  controls.append(el('div', 'row',
    org.status === 'active' ? change('Pause', 'Stop accepting new ingress.') : null,
    org.status === 'paused' ? change('Resume', 'Start accepting ingress again.') : null,
    link('Compare & upgrade', 'deploy', org.id, { mode: 'upgrade' }),
    record.deleteRevision ? change('Retire', 'Remove this deployment and purge its inbox. This cannot be undone.') : null));
  return panel;
}

function comparison(diff) {
  const version = (label, prefix) => el('div', 'stack',
    el('h3', '', `${label} · ${diff[prefix + 'Version']}`),
    fingerprints({ lawSha256: diff[prefix + 'LawSha256'], contractSha256: diff[prefix + 'ContractSha256'] }));
  return el('section', 'stack', el('h2', '', diff.classification),
    el('p', diff.canHotSwap ? 'muted' : 'danger', diff.canHotSwap
      ? 'Eligible for hot swap. The server checks proof and bindings on upgrade.'
      : 'Hot swap unavailable. This candidate cannot be upgraded in place.'),
    typeof diff.detail === 'string' ? el('p', '', diff.detail) : json(diff.detail),
    el('div', 'grid', version('Current', 'current'), version('Candidate', 'candidate')));
}

function deployPipeline() {
  const defs = [
    ['1. Parse', 'Syntax & AST'],
    ['2. Static Firewall', 'Policy & safety rules'],
    ['3. Model Check (BFS)', 'State-space & invariants'],
    ['4. Bundle Seal', 'Law & contract digests'],
  ];
  const stages = defs.map(([title, sub]) => {
    const detail = el('small', 'muted', sub);
    const node = el('div', 'dp-stage', el('span', 'dp-dot'), el('strong', '', title), detail);
    node.setAttribute('data-state', 'pending');
    return { node, detail, sub };
  });
  const statsHost = el('div', 'row dp-stats');
  const diagHost = el('div', 'stack dp-diags');
  const root = el('div', 'stack dp-pipeline-wrap', el('div', 'dp-pipeline', ...stages.map(s => s.node)), statsHost, diagHost);
  root.hidden = true;

  function statBox(label, value, tone = '') {
    return el('div', `dp-stat${tone ? ` ${tone}` : ''}`, el('small', 'muted', label), el('strong', '', value));
  }

  function start(label = 'Running verification…') {
    root.hidden = false;
    statsHost.replaceChildren(statBox('Status', label));
    diagHost.replaceChildren();
    stages.forEach((s, i) => {
      s.detail.textContent = i === 0 ? 'Running…' : s.sub;
      s.node.setAttribute('data-state', i === 0 ? 'active' : 'pending');
    });
  }

  function renderReport(rep) {
    root.hidden = false;
    const p = rep.parse;
    const st = rep.staticAnalysis;
    const mc = rep.modelCheck;
    const sl = rep.seal;

    if (p) {
      stages[0].node.setAttribute('data-state', p.ok ? 'done' : 'fail');
      stages[0].detail.textContent = p.ok
        ? `${p.elapsedMs} ms · ${p.actors} actors · ${p.agents} agents · ${p.domains} domains`
        : `${p.elapsedMs} ms · Parse error`;
    }
    if (st) {
      stages[1].node.setAttribute('data-state', st.ok ? 'done' : 'fail');
      stages[1].detail.textContent = `${st.elapsedMs} ms · ${st.errorCount} err · ${st.warningCount} warn`;
    } else {
      stages[1].node.setAttribute('data-state', 'pending');
      stages[1].detail.textContent = stages[1].sub;
    }
    if (mc) {
      stages[2].node.setAttribute('data-state', mc.ok ? 'done' : 'fail');
      stages[2].detail.textContent = mc.blocksCount
        ? `${mc.elapsedMs} ms · ${mc.totalStates.toLocaleString()} states · ${mc.totalTransitions.toLocaleString()} trans`
        : `${mc.elapsedMs} ms · No verify blocks`;
    } else {
      stages[2].node.setAttribute('data-state', 'pending');
      stages[2].detail.textContent = stages[2].sub;
    }
    if (sl) {
      stages[3].node.setAttribute('data-state', sl.ok ? 'done' : 'fail');
      stages[3].detail.textContent = `${sl.elapsedMs} ms · law ${String(sl.lawSha256 ?? '').slice(0, 10)}`;
    } else {
      stages[3].node.setAttribute('data-state', 'pending');
      stages[3].detail.textContent = stages[3].sub;
    }

    const boxes = [];
    if (p?.ok) {
      boxes.push(statBox('Declarations', `${p.actors} actors · ${p.agents} agents · ${p.tools} tools · ${p.roles} roles`));
    }
    if (mc) {
      boxes.push(statBox('Explored states', mc.totalStates.toLocaleString()));
      boxes.push(statBox('Transitions', mc.totalTransitions.toLocaleString()));
      boxes.push(statBox('BFS time', `${mc.elapsedMs} ms`));
    }
    if (st) {
      boxes.push(statBox('Diagnostics', `${st.errorCount} errors · ${st.warningCount} warnings`, st.errorCount ? 'danger' : ''));
    }
    const totalMs = (p?.elapsedMs ?? 0) + (st?.elapsedMs ?? 0) + (mc?.elapsedMs ?? 0) + (sl?.elapsedMs ?? 0);
    if (totalMs > 0) boxes.push(statBox('Total time', `${totalMs.toFixed(1)} ms`));
    statsHost.replaceChildren(...boxes);

    const cards = [];
    if (p && !p.ok && p.error) {
      cards.push(el('div', 'dp-diag', el('code', 'badge danger', 'PARSE'), el('span', '', p.error)));
    }
    for (const err of st?.errors ?? []) {
      cards.push(el('div', 'dp-diag', el('code', 'badge danger', err.code), el('span', '', err.message)));
    }
    for (const warn of st?.warnings ?? []) {
      cards.push(el('div', 'dp-diag dp-warn', el('code', 'badge', warn.code), el('span', '', warn.message)));
    }
    for (const block of mc?.blocks ?? []) {
      const cov = block.coverage;
      const covParts = cov ? [
        cov.handlersTotal ? `Handlers ${cov.handlersCompleted}/${cov.handlersTotal} (${Math.round((cov.handlersCompleted / cov.handlersTotal) * 100)}%)` : null,
        cov.branchesTotal ? `Branches ${cov.branchesTaken}/${cov.branchesTotal} (${Math.round((cov.branchesTaken / cov.branchesTotal) * 100)}%)` : null,
        cov.decisionRowsTotal ? `Decision rows ${cov.decisionRowsHit}/${cov.decisionRowsTotal}` : null,
      ].filter(Boolean).join(' · ') : '';
      const header = el('div', 'row',
        el('code', block.passed ? 'badge' : 'badge danger', block.passed ? 'PASS' : 'FAIL'),
        el('strong', '', block.verifyName),
        el('small', 'muted', `${block.exploredStates.toLocaleString()} states · ${block.transitionsExplored.toLocaleString()} transitions · ${block.elapsedMs} ms`),
        block.violatedProperty ? el('span', 'danger', `Violated: ${block.violatedProperty}`) : null);
      const blockEl = el('div', block.passed ? 'dp-block' : 'dp-block dp-block-fail',
        header, covParts ? el('small', 'muted', covParts) : null);
      if (Array.isArray(block.counterexampleTrace) && block.counterexampleTrace.length) {
        blockEl.append(el('div', 'stack dp-trace',
          el('small', 'danger', `Counterexample (${block.counterexampleTrace.length} steps)`),
          ...block.counterexampleTrace.slice(0, 8).map((step, i) => {
            const diff = step.changes && typeof step.changes === 'object'
              ? Object.entries(step.changes).map(([k, v]) => `${k}=${JSON.stringify(v)}`).join(' · ')
              : '';
            return el('small', 'dp-trace-step', `#${i + 1} ${step.node ?? step.action ?? 'step'}${step.consumed ? ` ← ${step.consumed}` : ''}${diff ? ` · ${diff}` : ''}`);
          })));
      }
      cards.push(blockEl);
    }
    diagHost.replaceChildren(...cards);
  }

  function succeed(stageCount = 4) {
    root.hidden = false;
    stages.forEach((s, i) => s.node.setAttribute('data-state', i < stageCount ? 'done' : 'pending'));
  }

  function fail(message, explicitStage) {
    root.hidden = false;
    const text = String(message ?? '');
    let stage = explicitStage;
    if (stage == null) {
      if (/Static analysis failed|\bAORG\d{3}\b/i.test(text)) stage = 1;
      else if (/Line \d+:|Expected |Unexpected |Invalid JSON|Unknown effect/i.test(text)) stage = 0;
      else if (/verify|proof|invariant|attestation|strict_formal|hot[- ]swap|REDEPLOY_REQUIRED/i.test(text)) stage = 2;
      else stage = 3;
    }
    const codeMatch = /\b(AORG\d{3})\b/.exec(text);
    const note = codeMatch ? `Rejected · ${codeMatch[1]}` : stage === 0 ? 'Parse error' : stage === 1 ? 'Static error' : stage === 2 ? 'Verification failed' : 'Rejected';
    stages.forEach((s, i) => {
      if (i < stage) s.node.setAttribute('data-state', 'done');
      else if (i === stage) {
        s.node.setAttribute('data-state', 'fail');
        s.detail.textContent = note;
      } else s.node.setAttribute('data-state', 'pending');
    });
    statsHost.replaceChildren();
    const lines = text.split('\n').map(l => l.trim()).filter(Boolean);
    diagHost.replaceChildren(...lines.map(line => {
      const m = /\b(AORG\d{3})\b:\s*(.*)$/.exec(line);
      return m
        ? el('div', 'dp-diag', el('code', 'badge danger', m[1]), el('span', '', m[2]))
        : el('div', 'dp-diag', el('span', '', line));
    }));
  }

  function hide() {
    root.hidden = true;
    statsHost.replaceChildren();
    diagHost.replaceChildren();
  }

  return { root, start, renderReport, succeed, fail, hide, stop() {} };
}

function deployment(ctx, record) {
  const { org, orgs, api, signal, go } = ctx;
  const upgrade = !!record;
  const { controls, panel, run } = actions(ctx, upgrade ? `Upgrade ${org.id}` : 'Deploy a new organization');
  const id = el('input');
  id.required = true;
  id.title = 'Start with a letter or number. Use up to 64 letters, numbers, hyphens or underscores.';
  const format = el('select', '', new Option('Sealed bundle (JSON)', 'bundleJson'), new Option('Source (.aorg)', 'aorgSource'));
  const candidate = el('textarea');
  candidate.rows = 10;
  candidate.spellcheck = false;
  candidate.required = true;
  const candidateFile = el('input');
  candidateFile.type = 'file';
  candidateFile.accept = '.aorg,.json,.txt';
  const candidateFileNote = el('small', 'muted');
  const bindings = el('textarea');
  bindings.rows = 4;
  bindings.spellcheck = false;
  const bindingsFile = el('input');
  bindingsFile.type = 'file';
  bindingsFile.accept = '.toml,.txt';
  const bindingsFileNote = el('small', 'muted');
  const policy = el('select', '', new Option('Migrate in place', 'migrate_in_place'), new Option('Drain in flight', 'drain_in_flight'));
  const output = el('div', 'org-comparison');
  output.setAttribute('aria-live', 'polite');
  const pipeline = deployPipeline();
  signal.addEventListener('abort', pipeline.stop, { once: true });
  let reviewed;
  const submit = button(upgrade ? 'Upgrade' : 'Deploy', () => run('Applying deployment', async () => {
    const target = upgrade ? org.id : id.value;
    const path = api.path(target, upgrade ? 'upgrade' : 'deploy');
    const body = payload();
    if (upgrade && reviewed !== JSON.stringify(body)) throw new Error('Compare this candidate before upgrading.');
    if (!upgrade && orgs.some(item => item.id === target)) throw new Error('ID already deployed. Select it to compare and upgrade.');
    if (!await ctx.confirmAction({ context: target, title: upgrade ? 'Upgrade organization?' : 'Deploy and activate?',
      detail: [upgrade ? `Generation ${org.generation} · ${policy.selectedOptions[0].text}` : 'This organization will start accepting messages.',
        body.bindingsToml ? 'Apply the supplied bindings.' : 'Use default or existing bindings.'].join('\n'),
      action: upgrade ? 'Upgrade' : 'Deploy' })) return;
    pipeline.start();
    try {
      if (upgrade) await current(ctx, record);
      else if ((await api.orgs(signal)).some(item => item.id === target)) throw new Error(changed);
      signal.throwIfAborted();
      const result = await api.post(path, body, signal);
      pipeline.succeed(4);
      if (!signal.aborted) {
        controls.dispatchEvent(new Event('deployment-applied', { bubbles: true }));
        go('orgs', target);
      }
      return `${target} · Deployed generation ${result.generation}`;
    } catch (error) {
      if (!signal.aborted) pipeline.fail(error.message);
      throw error;
    }
  }), 'primary');

  function payload() {
    if (!candidate.value.trim()) throw new Error('Paste a sealed bundle or source first.');
    const body = { [format.value]: candidate.value };
    if (bindings.value.trim()) body.bindingsToml = bindings.value;
    if (upgrade) body.policy = policy.value;
    return body;
  }
  const backdrop = el('pre', 'hl-code hl-backdrop');
  backdrop.setAttribute('aria-hidden', 'true');
  const editorWrap = el('div', 'hl-editor', backdrop, candidate);
  function updateHighlight() {
    const active = format.value === 'aorgSource';
    editorWrap.classList?.toggle?.('hl-active', active);
    if (!active) {
      backdrop.replaceChildren();
      return;
    }
    const text = candidate.value;
    const highlighted = highlightCode(text.endsWith('\n') ? `${text} ` : text, 'aorg');
    backdrop.replaceChildren(...highlighted.children);
    backdrop.scrollTop = candidate.scrollTop;
    backdrop.scrollLeft = candidate.scrollLeft;
  }
  candidate.onscroll = () => {
    backdrop.scrollTop = candidate.scrollTop;
    backdrop.scrollLeft = candidate.scrollLeft;
  };
  const diagramHost = el('div', 'dp-diagram');
  diagramHost.hidden = true;
  let cachedDiagramSource = null;
  let cachedTopology = null;
  const sourceTab = button('Source', () => setTab('source'), 'dp-tab');
  const diagramTab = api.has('verify') ? button('Diagram', () => setTab('diagram'), 'dp-tab') : null;
  sourceTab.setAttribute('aria-pressed', 'true');
  diagramTab?.setAttribute('aria-pressed', 'false');
  const tabs = diagramTab ? el('div', 'row dp-tabs', sourceTab, diagramTab) : null;
  const candidateLabel = el('label', '', 'Candidate', editorWrap, el('small', '', 'Strict proof policies require a sealed bundle from aorg build.'));

  async function setTab(mode) {
    const isDiagram = mode === 'diagram';
    sourceTab.setAttribute('aria-pressed', String(!isDiagram));
    diagramTab?.setAttribute('aria-pressed', String(isDiagram));
    candidateLabel.hidden = isDiagram;
    diagramHost.hidden = !isDiagram;
    if (!isDiagram) return;
    if (format.value !== 'aorgSource') {
      diagramHost.replaceChildren(el('p', 'empty', 'Diagram preview is available for Source (.aorg) candidates.'));
      return;
    }
    const src = candidate.value;
    if (!src.trim()) {
      diagramHost.replaceChildren(el('p', 'empty', 'Paste or load a .aorg file first to preview its diagram.'));
      return;
    }
    if (cachedDiagramSource === src && cachedTopology) {
      diagramHost.replaceChildren(renderTopologyPreview(cachedTopology));
      return;
    }
    diagramHost.replaceChildren(el('p', 'muted', 'Building diagram…'));
    try {
      const rep = await api.post('/v1/verify', { aorgSource: src }, signal);
      if (signal.aborted) return;
      if (rep.topology) {
        cachedDiagramSource = src;
        cachedTopology = rep.topology;
        diagramHost.replaceChildren(renderTopologyPreview(rep.topology));
      } else {
        diagramHost.replaceChildren(el('p', 'danger', rep.parse?.error ?? rep.error ?? 'Could not parse .aorg source to build diagram.'));
      }
    } catch (e) {
      if (!signal.aborted) diagramHost.replaceChildren(el('p', 'danger', e.message));
    }
  }

  function reset() {
    reviewed = undefined;
    submit.disabled = upgrade;
    output.replaceChildren();
    pipeline.hide();
    updateHighlight();
    if (cachedDiagramSource !== candidate.value) {
      cachedDiagramSource = null;
      cachedTopology = null;
      if (!diagramHost.hidden) void setTab('diagram');
    }
  }
  reset();
  controls.oninput = reset;
  format.onchange = reset;
  candidateFile.onchange = async () => {
    const file = candidateFile.files?.[0];
    candidateFile.value = '';
    if (!file) return;
    if (file.size > 5 * 1024 * 1024) {
      candidateFileNote.className = 'danger';
      candidateFileNote.textContent = 'Choose a file of 5 MiB or smaller.';
      return;
    }
    const text = await file.text();
    if (signal.aborted) return;
    candidate.value = text;
    const lower = (file.name ?? '').toLowerCase();
    if (lower.endsWith('.aorg')) format.value = 'aorgSource';
    else if (lower.endsWith('.json')) format.value = 'bundleJson';
    if (!upgrade && !id.value.trim() && file.name) {
      const stem = file.name.replace(/\.[^.]+$/, '').replace(/[^A-Za-z0-9_-]+/g, '-').replace(/^[^A-Za-z0-9]+/, '').slice(0, 64);
      if (stem) id.value = stem;
    }
    candidateFileNote.className = 'muted';
    candidateFileNote.textContent = `Loaded ${file.name} (${text.length.toLocaleString()} chars)`;
    reset();
  };
  bindingsFile.onchange = async () => {
    const file = bindingsFile.files?.[0];
    bindingsFile.value = '';
    if (!file) return;
    if (file.size > 1024 * 1024) {
      bindingsFileNote.className = 'danger';
      bindingsFileNote.textContent = 'Choose a bindings file of 1 MiB or smaller.';
      return;
    }
    const text = await file.text();
    if (signal.aborted) return;
    bindings.value = text;
    bindingsFileNote.className = 'muted';
    bindingsFileNote.textContent = `Loaded ${file.name} (${text.length.toLocaleString()} chars)`;
    reset();
  };
  const compare = button('Compare', () => run('Comparing', async () => {
    reset();
    const body = payload();
    pipeline.start();
    try {
      const diff = await api.post(api.path(org.id, 'diff'), { [format.value]: candidate.value }, signal);
      if (signal.aborted) return;
      if (diff.orgId !== org.id || diff.currentLawSha256 !== org.lawSha256 ||
          diff.currentContractSha256 !== org.contractSha256) throw new Error(changed);
      output.replaceChildren(comparison(diff));
      if (diff.canHotSwap === true) {
        pipeline.succeed(3);
        reviewed = JSON.stringify(body);
        submit.disabled = false;
      } else {
        pipeline.fail(`${diff.classification}: ${typeof diff.detail === 'string' ? diff.detail : 'Hot swap unavailable.'}`, 2);
      }
    } catch (error) {
      if (!signal.aborted) pipeline.fail(error.message);
      throw error;
    }
  }));
  const verifyBtn = api.has('verify') ? button('Verify candidate', () => run('Verifying', async () => {
    if (format.value !== 'aorgSource') throw new Error('Select Source (.aorg) to run live verification.');
    if (!candidate.value.trim()) throw new Error('Paste or load .aorg source first.');
    pipeline.start('Running parser, static analyzer & BFS model checker…');
    const report = await api.post('/v1/verify', { aorgSource: candidate.value }, signal);
    if (signal.aborted) return;
    if (report.topology) {
      cachedDiagramSource = candidate.value;
      cachedTopology = report.topology;
    }
    pipeline.renderReport(report);
    if (!report.ok) {
      throw new Error(report.failedStage === 'parse' ? `Parse failed: ${report.parse?.error ?? ''}`
        : report.failedStage === 'static' ? `Static analysis failed (${report.staticAnalysis?.errorCount ?? 0} error(s))`
          : 'Model checking found a property violation.');
    }
    const summary = `Verified · ${(report.modelCheck?.totalStates ?? 0).toLocaleString()} states · ${(report.modelCheck?.totalTransitions ?? 0).toLocaleString()} transitions`;
    ctx.notify(summary);
  })) : null;
  controls.append(
    upgrade ? el('div', 'row', `Generation ${org.generation} · ${org.version}`, link('Deploy new instead', 'deploy', org.id)) :
      el('div', 'stack', el('label', '', 'New organization ID', id, el('small', '', id.title)),
        org ? link(`Compare & upgrade ${org.id}`, 'deploy', org.id, { mode: 'upgrade' }) : null),
    el('div', 'grid', el('label', '', 'Candidate format', format), upgrade ? el('label', '', 'Upgrade policy', policy) : null),
    el('label', '', 'Load candidate from file (.aorg or .json)', candidateFile, candidateFileNote),
    tabs,
    candidateLabel,
    diagramHost,
    el('details', '', el('summary', '', 'Optional bindings'),
      el('label', '', 'Load bindings from file (.toml)', bindingsFile, bindingsFileNote),
      el('label', '', 'Bindings (TOML)', bindings, el('small', '', upgrade ? 'Leave blank to keep current bindings.' : 'Leave blank for host defaults.'))),
    pipeline.root, output, el('div', 'row', verifyBtn, upgrade ? compare : null, submit, link('Cancel', 'orgs', org?.id)));
  return panel;
}

export async function renderOrganizations(ctx) {
  const { root, org, orgs, api, params, page } = ctx;
  const control = api.info.mode === 'control' && api.has('orgs');
  const lifecycle = control && api.has('lifecycle');
  if (page === 'deploy') {
    if (!lifecycle) {
      root.append(el('section', 'empty', 'This host does not support deployments. ', link('View organizations', 'orgs', org?.id)));
    } else if (params.get('mode') !== 'upgrade') {
      root.append(deployment(ctx));
    } else if (!org || org.id !== params.get('org')) {
      root.append(el('p', 'empty', 'Select an organization to upgrade. ', link('View organizations', 'orgs')));
    } else {
      root.append(deployment(ctx, await current(ctx)));
    }
    return;
  }
  const detail = el('div', 'stack');
  const list = inventory(ctx, lifecycle);
  if (!orgs.length) {
    root.append(list);
    return;
  }
  root.append(el('div', 'org-layout', list, detail));
  if (!org) {
    detail.append(el('p', 'empty', 'Organization unavailable. Select another organization.'));
    return;
  }
  let record;
  if (control) {
    try {
      record = await current(ctx);
    } catch (error) {
      ctx.signal.throwIfAborted();
      detail.append(el('p', 'danger', `Cannot load deployment details. ${error.message}`));
    }
  }
  detail.append(overview(ctx, record));
  if (lifecycle && record) detail.append(lifecyclePanel(ctx, record));
  if (record) detail.append(history(record.history));
}
