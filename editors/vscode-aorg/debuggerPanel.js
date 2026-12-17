const vscode = require('vscode');
const crypto = require('crypto');

class AorgDebuggerPanel {
  constructor(callbacks) {
    this.callbacks = callbacks;
    this.panel = null;
    this.currentUri = null;
    this.latestState = null;
  }

  open(uri, state, options = {}) {
    this.currentUri = uri;
    this.latestState = state || null;
    if (this.panel) {
      this.panel.reveal(vscode.ViewColumn.Beside, true);
    } else {
      this.panel = vscode.window.createWebviewPanel(
        'aorgVisualDebugger',
        'Auto-Org Visual Debugger',
        { viewColumn: vscode.ViewColumn.Beside, preserveFocus: true },
        { enableScripts: true, retainContextWhenHidden: true }
      );
      this.panel.webview.html = buildWebviewHtml(this.panel.webview);
      this.panel.webview.onDidReceiveMessage((msg) => this._onMessage(msg));
      this.panel.onDidDispose(() => {
        this.panel = null;
        this.callbacks.onClearTrace?.();
      });
    }
    this.update(uri, state, options);
  }

  update(uri, state, options = {}) {
    if (!this.panel) return;
    if (uri) this.currentUri = uri;
    if (state) this.latestState = state;
    const title = this.latestState?.orgName
      ? `Auto-Org: ${this.latestState.orgName}`
      : 'Auto-Org Visual Debugger';
    this.panel.title = title;
    this.panel.webview.postMessage({
      type: 'state',
      state: this.latestState,
      focusNode: options.focusNode || null,
      debugVerify: options.debugVerify || null,
    });
  }

  dispose() {
    if (this.panel) {
      this.panel.dispose();
      this.panel = null;
    }
  }

  _onMessage(msg) {
    if (!msg || typeof msg !== 'object') return;
    switch (msg.type) {
      case 'ready':
        if (this.latestState) {
          this.panel?.webview.postMessage({ type: 'state', state: this.latestState });
        }
        break;
      case 'verifyNow':
        if (this.currentUri) this.callbacks.onVerifyNow?.(this.currentUri);
        break;
      case 'jumpToLine':
        if (this.currentUri && typeof msg.line === 'number') {
          this.callbacks.onJumpToLine?.(this.currentUri, msg.line, msg.col || 0);
        }
        break;
      case 'highlightStep':
        if (this.currentUri) this.callbacks.onHighlightStep?.(this.currentUri, msg);
        break;
      case 'clearTrace':
        this.callbacks.onClearTrace?.();
        break;
    }
  }
}

function buildWebviewHtml(webview) {
  const nonce = crypto.randomBytes(16).toString('hex');
  const csp = [
    "default-src 'none'",
    `style-src 'nonce-${nonce}'`,
    `script-src 'nonce-${nonce}'`,
  ].join('; ');

  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8" />
  <meta http-equiv="Content-Security-Policy" content="${csp}" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>Auto-Org Visual Debugger</title>
  <style nonce="${nonce}">
    :root {
      --bg: var(--vscode-editor-background, #11151c);
      --panel: var(--vscode-sideBar-background, #161b22);
      --border: var(--vscode-panel-border, #2b323d);
      --fg: var(--vscode-editor-foreground, #e6edf3);
      --muted: var(--vscode-descriptionForeground, #8b949e);
      --accent: #38bdf8;
      --green: #34d399;
      --red: #f87171;
      --amber: #fbbf24;
      --violet: #a78bfa;
      --indigo: #818cf8;
      --slate: #94a3b8;
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      padding: 0;
      background: var(--bg);
      color: var(--fg);
      font-family: var(--vscode-font-family, system-ui, -apple-system, sans-serif);
      font-size: 12px;
      display: flex;
      flex-direction: column;
      height: 100vh;
      overflow: hidden;
    }
    header {
      display: flex;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
      padding: 8px 12px;
      background: var(--panel);
      border-bottom: 1px solid var(--border);
    }
    .title { font-weight: 600; font-size: 13px; margin-right: 4px; }
    .pill {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      padding: 2px 8px;
      border-radius: 999px;
      font-size: 11px;
      font-weight: 600;
      border: 1px solid var(--border);
      background: rgba(148,163,184,0.12);
    }
    .pill.ok { color: var(--green); border-color: rgba(52,211,153,0.4); background: rgba(52,211,153,0.12); }
    .pill.err { color: var(--red); border-color: rgba(248,113,113,0.45); background: rgba(248,113,113,0.14); }
    .pill.warn { color: var(--amber); border-color: rgba(251,191,36,0.45); background: rgba(251,191,36,0.12); }
    .spacer { flex: 1; }
    button {
      background: var(--vscode-button-secondaryBackground, #21262d);
      color: var(--vscode-button-secondaryForeground, var(--fg));
      border: 1px solid var(--border);
      border-radius: 5px;
      padding: 4px 9px;
      font-size: 11px;
      cursor: pointer;
    }
    button:hover { filter: brightness(1.12); }
    button.primary {
      background: var(--vscode-button-background, #0ea5e9);
      color: var(--vscode-button-foreground, #fff);
      border-color: transparent;
    }
    button.active {
      border-color: var(--accent);
      color: var(--accent);
    }
    button:disabled { opacity: 0.45; cursor: default; }
    .workspace {
      display: flex;
      flex: 1;
      min-height: 0;
      overflow: hidden;
    }
    .canvas-wrap {
      flex: 1;
      position: relative;
      overflow: hidden;
      background:
        radial-gradient(circle at 1px 1px, rgba(148,163,184,0.12) 1px, transparent 0);
      background-size: 20px 20px;
      cursor: grab;
    }
    .canvas-wrap.dragging { cursor: grabbing; }
    svg#graph { width: 100%; height: 100%; display: block; }
    .edge {
      fill: none;
      stroke: rgba(148,163,184,0.42);
      stroke-width: 1.6;
      transition: stroke 120ms, stroke-width 120ms, opacity 120ms;
    }
    .edge.dim { opacity: 0.16; }
    .edge.related { stroke: var(--accent); stroke-width: 2.3; }
    .edge.active-step {
      stroke: var(--amber);
      stroke-width: 3;
      stroke-dasharray: 6 4;
      animation: dash 0.7s linear infinite;
    }
    @keyframes dash { to { stroke-dashoffset: -20; } }
    .edge-label {
      fill: var(--muted);
      font-size: 10px;
      pointer-events: none;
    }
    .node { cursor: pointer; }
    .node rect.card {
      fill: var(--panel);
      stroke: var(--border);
      stroke-width: 1.5;
      rx: 10;
      transition: stroke 120ms, stroke-width 120ms, filter 120ms;
    }
    .node:hover rect.card { stroke: var(--accent); }
    .node.selected rect.card { stroke: var(--accent); stroke-width: 2.4; }
    .node.has-error rect.card { stroke: var(--red); stroke-width: 2.2; }
    .node.has-warn rect.card { stroke: var(--amber); stroke-width: 2; }
    .node.active-step rect.card {
      stroke: var(--amber);
      stroke-width: 3;
      filter: drop-shadow(0 0 8px rgba(251,191,36,0.55));
    }
    .node text.kind { font-size: 9px; text-transform: uppercase; letter-spacing: 0.06em; fill: var(--muted); }
    .node text.name { font-size: 12px; font-weight: 600; fill: var(--fg); }
    .node text.sub { font-size: 10px; fill: var(--muted); }
    .sidebar {
      width: 320px;
      min-width: 250px;
      max-width: 46%;
      background: var(--panel);
      border-left: 1px solid var(--border);
      display: flex;
      flex-direction: column;
      overflow: hidden;
    }
    .tabs {
      display: flex;
      border-bottom: 1px solid var(--border);
    }
    .tabs button {
      flex: 1;
      border: none;
      border-bottom: 2px solid transparent;
      border-radius: 0;
      padding: 7px 6px;
      background: transparent;
      color: var(--muted);
      font-weight: 600;
    }
    .tabs button.active {
      color: var(--fg);
      border-bottom-color: var(--accent);
    }
    .pane {
      flex: 1;
      overflow-y: auto;
      padding: 10px;
      display: flex;
      flex-direction: column;
      gap: 10px;
    }
    .card-box {
      border: 1px solid var(--border);
      border-radius: 7px;
      padding: 8px 10px;
      background: rgba(0,0,0,0.14);
      display: flex;
      flex-direction: column;
      gap: 6px;
    }
    .card-box.err { border-color: rgba(248,113,113,0.45); }
    .card-box.ok { border-color: rgba(52,211,153,0.35); }
    .card-box h3 { margin: 0; font-size: 12px; display: flex; align-items: center; justify-content: space-between; gap: 6px; }
    .muted { color: var(--muted); }
    .mono { font-family: var(--vscode-editor-font-family, ui-monospace, monospace); font-size: 11px; }
    .row { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
    .list-item {
      padding: 5px 7px;
      border-radius: 5px;
      border: 1px solid var(--border);
      background: rgba(255,255,255,0.02);
      cursor: pointer;
    }
    .list-item:hover { border-color: var(--accent); }
    .diff-add { color: var(--green); }
    .diff-chg { color: var(--amber); }
    .diff-rem { color: var(--red); }
    .guard-pass { color: var(--amber); }
    .guard-block { color: var(--green); }
    .stepper {
      display: flex;
      flex-direction: column;
      gap: 6px;
      padding: 8px;
      border: 1px solid rgba(251,191,36,0.45);
      border-radius: 7px;
      background: rgba(251,191,36,0.06);
    }
    .stepper input[type="range"] { width: 100%; }
    pre.state-json {
      margin: 0;
      padding: 6px;
      border-radius: 5px;
      background: rgba(0,0,0,0.28);
      overflow-x: auto;
      max-height: 180px;
      font-size: 10.5px;
    }
    .legend {
      position: absolute;
      left: 10px;
      bottom: 10px;
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
      padding: 5px 9px;
      border-radius: 6px;
      background: rgba(22,27,34,0.88);
      border: 1px solid var(--border);
      font-size: 10px;
      pointer-events: none;
    }
    .dot { width: 8px; height: 8px; border-radius: 50%; display: inline-block; margin-right: 4px; }
    .dot-actor { background: #38bdf8; }
    .dot-agent { background: #a78bfa; }
    .dot-judge { background: #818cf8; }
    .dot-role { background: #fbbf24; }
    .dot-tool { background: #34d399; }
    .dot-err { background: #f87171; }
    .ok-text { color: var(--green); }
    .err-text { color: var(--red); }
    .empty { color: var(--muted); text-align: center; padding: 24px 12px; }
  </style>
</head>
<body>
  <header>
    <span class="title" id="orgTitle">Auto-Org Visual Debugger</span>
    <span class="pill" id="statusPill">Loading…</span>
    <span class="spacer"></span>
    <button id="btnFit" title="Fit entire graph">Fit</button>
    <button id="btnZoomOut" title="Zoom out">−</button>
    <button id="btnZoomIn" title="Zoom in">+</button>
    <button id="btnVerify" class="primary" title="Run formal verification now">Verify</button>
  </header>
  <div class="workspace">
    <div class="canvas-wrap" id="canvasWrap">
      <svg id="graph">
        <defs>
          <marker id="arrow-muted" markerWidth="7" markerHeight="7" refX="6" refY="3.5" orient="auto">
            <path d="M0,0 L7,3.5 L0,7 Z" fill="rgba(148,163,184,0.65)" />
          </marker>
          <marker id="arrow-accent" markerWidth="7" markerHeight="7" refX="6" refY="3.5" orient="auto">
            <path d="M0,0 L7,3.5 L0,7 Z" fill="#38bdf8" />
          </marker>
          <marker id="arrow-step" markerWidth="8" markerHeight="8" refX="6.5" refY="4" orient="auto">
            <path d="M0,0 L8,4 L0,8 Z" fill="#fbbf24" />
          </marker>
        </defs>
        <g id="viewport"></g>
      </svg>
      <div class="legend">
        <span><i class="dot dot-actor"></i>Actor</span>
        <span><i class="dot dot-agent"></i>Agent</span>
        <span><i class="dot dot-judge"></i>Judge / Decision</span>
        <span><i class="dot dot-role"></i>Role</span>
        <span><i class="dot dot-tool"></i>Tool / Memory</span>
        <span><i class="dot dot-err"></i>Violation</span>
      </div>
    </div>
    <aside class="sidebar">
      <div class="tabs">
        <button id="tabDebugger" class="active">Formal Debugger</button>
        <button id="tabInspector">Node Inspector</button>
      </div>
      <div class="pane" id="paneContent"></div>
    </aside>
  </div>

  <script nonce="${nonce}">
    const vscode = acquireVsCodeApi();
    const KIND_COLORS = {
      actor: '#38bdf8',
      agent: '#a78bfa',
      judge: '#818cf8',
      decision: '#818cf8',
      role: '#fbbf24',
      tool: '#34d399',
      memory: '#2dd4bf',
      external: '#94a3b8',
    };
    const BOX_W = 176, BOX_H = 68;

    let docState = null;
    let selectedNodeId = null;
    let activeTab = 'debugger';
    let activeVerifyName = null;
    let stepIndex = 0; // 0 = initial state, 1..N = trace[stepIndex-1]
    let playTimer = null;

    let panX = 24, panY = 24, zoom = 1;
    let dragging = false, dragStartX = 0, dragStartY = 0;
    let graphBounds = { width: 900, height: 600 };

    const svgEl = document.getElementById('graph');
    const viewportEl = document.getElementById('viewport');
    const canvasWrap = document.getElementById('canvasWrap');
    const paneEl = document.getElementById('paneContent');
    const orgTitleEl = document.getElementById('orgTitle');
    const statusPillEl = document.getElementById('statusPill');
    const tabDebuggerBtn = document.getElementById('tabDebugger');
    const tabInspectorBtn = document.getElementById('tabInspector');

    function esc(s) {
      return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    }

    function applyTransform() {
      viewportEl.setAttribute('transform', 'translate(' + panX + ',' + panY + ') scale(' + zoom + ')');
    }

    function fitGraph() {
      const rect = canvasWrap.getBoundingClientRect();
      if (!rect.width || !rect.height) return;
      const sx = (rect.width - 40) / Math.max(240, graphBounds.width);
      const sy = (rect.height - 60) / Math.max(200, graphBounds.height);
      zoom = Math.max(0.25, Math.min(1.35, Math.min(sx, sy)));
      panX = Math.max(16, (rect.width - graphBounds.width * zoom) / 2);
      panY = Math.max(16, (rect.height - graphBounds.height * zoom) / 2);
      applyTransform();
    }

    canvasWrap.addEventListener('pointerdown', (e) => {
      if (e.target.closest('.node')) return;
      dragging = true;
      dragStartX = e.clientX - panX;
      dragStartY = e.clientY - panY;
      canvasWrap.classList.add('dragging');
    });
    window.addEventListener('pointermove', (e) => {
      if (!dragging) return;
      panX = e.clientX - dragStartX;
      panY = e.clientY - dragStartY;
      applyTransform();
    });
    window.addEventListener('pointerup', () => {
      dragging = false;
      canvasWrap.classList.remove('dragging');
    });
    canvasWrap.addEventListener('wheel', (e) => {
      e.preventDefault();
      const factor = e.deltaY < 0 ? 1.12 : 0.9;
      zoom = Math.max(0.2, Math.min(2.5, zoom * factor));
      applyTransform();
    }, { passive: false });

    document.getElementById('btnFit').onclick = fitGraph;
    document.getElementById('btnZoomIn').onclick = () => { zoom = Math.min(2.5, zoom * 1.18); applyTransform(); };
    document.getElementById('btnZoomOut').onclick = () => { zoom = Math.max(0.2, zoom / 1.18); applyTransform(); };
    document.getElementById('btnVerify').onclick = () => {
      statusPillEl.className = 'pill';
      statusPillEl.textContent = 'Verifying…';
      vscode.postMessage({ type: 'verifyNow' });
    };
    tabDebuggerBtn.onclick = () => { activeTab = 'debugger'; renderSidebar(); };
    tabInspectorBtn.onclick = () => { activeTab = 'inspector'; renderSidebar(); };

    function laneFor(node) {
      if (node.kind === 'external') return node.metadata?.role === 'External Source' ? 0 : 3;
      if (node.kind === 'judge' || node.kind === 'decision') return 1;
      if (node.kind === 'actor' || node.kind === 'agent') return 2;
      return 3;
    }

    function computeLayout(nodes) {
      const cols = [[], [], [], []];
      for (const n of nodes) cols[laneFor(n)].push(n);
      const nonEmpty = cols.filter(c => c.length > 0);
      const positions = new Map();
      let maxY = 120;
      nonEmpty.forEach((col, ci) => {
        const x = 36 + ci * 240;
        col.forEach((n, ri) => {
          const y = 36 + ri * 96;
          positions.set(n.id, { x, y });
          if (y + BOX_H + 40 > maxY) maxY = y + BOX_H + 40;
        });
      });
      return { positions, width: Math.max(300, nonEmpty.length * 240 + 40), height: maxY };
    }

    function getActiveVerify() {
      const list = docState?.verifications || [];
      return list.find(v => v.name === activeVerifyName) || list.find(v => !v.passed) || list[0] || null;
    }

    function getCurrentTraceStep() {
      const v = getActiveVerify();
      if (!v || !Array.isArray(v.trace) || !v.trace.length || stepIndex <= 0) return null;
      return v.trace[Math.min(v.trace.length - 1, stepIndex - 1)] || null;
    }

    function computeNodeStatuses() {
      const errors = new Map();
      const warns = new Map();
      for (const d of docState?.staticDiagnostics || []) {
        if (!d.nodeId) continue;
        const map = d.severity === 'ERROR' ? errors : warns;
        if (!map.has(d.nodeId)) map.set(d.nodeId, []);
        map.get(d.nodeId).push(d.code + ': ' + d.message);
      }
      for (const dp of docState?.decisionProofs || []) {
        if (!dp.proved) {
          if (!errors.has(dp.decisionName)) errors.set(dp.decisionName, []);
          errors.get(dp.decisionName).push('SMT: ' + (dp.counterexample || dp.propertyName));
        }
      }
      for (const v of docState?.verifications || []) {
        if (!v.passed && Array.isArray(v.trace) && v.trace.length) {
          const last = v.trace[v.trace.length - 1];
          const culprit = last?.node || (last?.principal || '').split('[')[0];
          if (culprit) {
            if (!errors.has(culprit)) errors.set(culprit, []);
            errors.get(culprit).push(v.name + ': ' + (v.violatedProperty || v.failureKind));
          }
        }
      }
      return { errors, warns };
    }

    function renderHeader() {
      if (!docState) return;
      orgTitleEl.textContent = docState.orgName
        ? docState.orgName + (docState.orgVersion ? ' v' + docState.orgVersion : '')
        : 'Auto-Org Visual Debugger';
      const staticErrs = (docState.staticDiagnostics || []).filter(d => d.severity === 'ERROR').length;
      const smtFails = (docState.decisionProofs || []).filter(d => !d.proved).length;
      const verFails = (docState.verifications || []).filter(v => !v.passed).length;
      const verPass = (docState.verifications || []).filter(v => v.passed).length;

      if (docState.parseError) {
        statusPillEl.className = 'pill err';
        statusPillEl.textContent = '✗ Parse error';
      } else if (staticErrs + smtFails + verFails > 0) {
        statusPillEl.className = 'pill err';
        const parts = [];
        if (verFails) parts.push(verFails + ' formal violation' + (verFails === 1 ? '' : 's'));
        if (staticErrs) parts.push(staticErrs + ' static error' + (staticErrs === 1 ? '' : 's'));
        if (smtFails) parts.push(smtFails + ' SMT failure' + (smtFails === 1 ? '' : 's'));
        statusPillEl.textContent = '✗ ' + parts.join(' · ');
      } else if (verPass > 0) {
        statusPillEl.className = 'pill ok';
        statusPillEl.textContent = '✓ Verified (' + verPass + ' spec' + (verPass === 1 ? '' : 's') + ')';
      } else {
        statusPillEl.className = 'pill warn';
        statusPillEl.textContent = 'Parsed · Click Verify';
      }
    }

    function normNode(n) {
      return {
        id: n.id ?? n.Id,
        label: n.label ?? n.Label ?? n.id ?? n.Id,
        kind: (n.kind ?? n.Kind ?? 'actor').toLowerCase(),
        subtitle: n.subtitle ?? n.Subtitle ?? '',
        metadata: n.metadata ?? n.Metadata ?? null,
      };
    }

    function normEdge(e) {
      return {
        id: e.id ?? e.Id,
        source: e.source ?? e.Source,
        target: e.target ?? e.Target,
        label: e.label ?? e.Label ?? '',
        category: e.category ?? e.Category ?? '',
      };
    }

    function normChange(c) {
      return {
        path: c.path ?? c.Path ?? '',
        before: c.before ?? c.Before ?? null,
        after: c.after ?? c.After ?? null,
      };
    }

    function normMsg(m) {
      if (!m) return null;
      return {
        sender: m.sender ?? m.Sender ?? '',
        target: m.target ?? m.Target ?? '',
        type: m.type ?? m.Type ?? '',
      };
    }

    function getNodes() {
      return (docState?.topology?.nodes || docState?.topology?.Nodes || []).map(normNode).filter(n => n.id);
    }

    function getEdges() {
      return (docState?.topology?.edges || docState?.topology?.Edges || []).map(normEdge).filter(e => e.source && e.target);
    }

    function renderGraph(autoFit) {
      const nodes = getNodes();
      const edges = getEdges();
      if (!nodes.length) {
        viewportEl.innerHTML = '<text x="40" y="60" fill="#8b949e" font-size="13">' +
          esc(docState?.parseError ? 'Fix parse error to render topology graph.' : 'No topology nodes in this .aorg file.') +
          '</text>';
        return;
      }

      const { positions, width, height } = computeLayout(nodes);
      graphBounds = { width, height };
      const { errors, warns } = computeNodeStatuses();
      const step = getCurrentTraceStep();
      const stepNode = step ? (step.node || (step.principal || '').split('[')[0]) : null;
      const activeEdges = new Set();
      const consumed = normMsg(step?.consumed);
      if (consumed) {
        activeEdges.add(consumed.sender + '->' + consumed.target);
      }
      for (const rawS of step?.sent || []) {
        const s = normMsg(rawS);
        if (s) activeEdges.add(s.sender + '->' + s.target);
      }

      const parts = [];
      // Render edges
      for (const e of edges) {
        const a = positions.get(e.source);
        const b = positions.get(e.target);
        if (!a || !b) continue;
        const x1 = a.x + BOX_W, y1 = a.y + BOX_H / 2;
        const x2 = b.x, y2 = b.y + BOX_H / 2;
        const isSelf = e.source === e.target;
        const d = isSelf
          ? 'M ' + (a.x + BOX_W * 0.7) + ' ' + a.y + ' C ' + (a.x + BOX_W + 25) + ' ' + (a.y - 36) + ', ' + (a.x + BOX_W * 0.3) + ' ' + (a.y - 36) + ', ' + (a.x + BOX_W * 0.3) + ' ' + a.y
          : (x2 >= x1 - 10
              ? 'M ' + x1 + ' ' + y1 + ' C ' + (x1 + 52) + ' ' + y1 + ', ' + (x2 - 52) + ' ' + y2 + ', ' + x2 + ' ' + y2
              : 'M ' + (a.x + BOX_W / 2) + ' ' + (a.y + BOX_H) + ' C ' + (a.x + BOX_W / 2) + ' ' + (a.y + BOX_H + 46) + ', ' + (b.x + BOX_W / 2) + ' ' + (b.y + BOX_H + 46) + ', ' + (b.x + BOX_W / 2) + ' ' + (b.y + BOX_H));

        const isStepEdge = activeEdges.has(e.source + '->' + e.target);
        const isRelated = selectedNodeId && (e.source === selectedNodeId || e.target === selectedNodeId);
        const dim = selectedNodeId && !isRelated && !isStepEdge;
        const cls = 'edge' + (isStepEdge ? ' active-step' : isRelated ? ' related' : dim ? ' dim' : '');
        const marker = isStepEdge ? 'url(#arrow-step)' : isRelated ? 'url(#arrow-accent)' : 'url(#arrow-muted)';
        parts.push('<path class="' + cls + '" d="' + d + '" marker-end="' + marker + '"><title>' + esc(e.source + ' → ' + e.target + ' (' + e.label + ')') + '</title></path>');
        if (isRelated || isStepEdge || edges.length <= 28) {
          const lx = isSelf ? a.x + BOX_W * 0.5 : (x1 + x2) / 2;
          const ly = isSelf ? a.y - 26 : (y1 + y2) / 2 - 4;
          parts.push('<text class="edge-label" x="' + lx + '" y="' + ly + '" text-anchor="middle">' + esc((e.label || '').slice(0, 20)) + '</text>');
        }
      }

      // Render nodes
      for (const n of nodes) {
        const pos = positions.get(n.id);
        if (!pos) continue;
        const tone = KIND_COLORS[n.kind] || '#94a3b8';
        const nodeErrs = errors.get(n.id) || [];
        const nodeWarns = warns.get(n.id) || [];
        const isSel = selectedNodeId === n.id;
        const isStep = stepNode === n.id;
        const cls = 'node' + (isSel ? ' selected' : '') + (isStep ? ' active-step' : nodeErrs.length ? ' has-error' : nodeWarns.length ? ' has-warn' : '');
        const label = (n.label || n.id).length > 18 ? (n.label || n.id).slice(0, 17) + '…' : (n.label || n.id);
        const sub = (n.subtitle || '').length > 23 ? (n.subtitle || '').slice(0, 22) + '…' : (n.subtitle || '');

        let badge = '';
        if (nodeErrs.length) {
          badge = '<rect x="' + (BOX_W - 26) + '" y="6" width="20" height="16" rx="8" fill="#f87171" />' +
            '<text x="' + (BOX_W - 16) + '" y="17" text-anchor="middle" fill="#111" font-size="10" font-weight="700">!</text>';
        } else if (isStep) {
          badge = '<rect x="' + (BOX_W - 44) + '" y="6" width="38" height="16" rx="8" fill="#fbbf24" />' +
            '<text x="' + (BOX_W - 25) + '" y="17" text-anchor="middle" fill="#111" font-size="9" font-weight="700">STEP</text>';
        }

        parts.push(
          '<g class="' + cls + '" data-node-id="' + esc(n.id) + '" transform="translate(' + pos.x + ',' + pos.y + ')">' +
            '<rect class="card" width="' + BOX_W + '" height="' + BOX_H + '" />' +
            '<circle cx="15" cy="17" r="4.5" fill="' + tone + '" />' +
            '<text class="kind" x="26" y="20">' + esc(n.kind) + '</text>' +
            badge +
            '<text class="name" x="12" y="40">' + esc(label) + '</text>' +
            '<text class="sub" x="12" y="56">' + esc(sub) + '</text>' +
          '</g>'
        );
      }

      viewportEl.innerHTML = parts.join('');
      viewportEl.querySelectorAll('.node').forEach(el => {
        el.addEventListener('click', () => {
          selectedNodeId = el.getAttribute('data-node-id');
          activeTab = 'inspector';
          const sym = (docState?.symbols || []).find(s => s.name === selectedNodeId);
          if (sym) vscode.postMessage({ type: 'jumpToLine', line: sym.line, col: sym.col });
          renderGraph(false);
          renderSidebar();
        });
      });

      if (autoFit) fitGraph();
      else applyTransform();
    }

    function stopPlayback() {
      if (playTimer) { clearInterval(playTimer); playTimer = null; }
    }

    function syncEditorStep() {
      const v = getActiveVerify();
      const step = getCurrentTraceStep();
      if (!v || !step) {
        vscode.postMessage({ type: 'clearTrace' });
        return;
      }
      vscode.postMessage({
        type: 'highlightStep',
        verifyName: v.name,
        step: step.step,
        total: v.trace.length,
        line: step.line,
        col: step.col || 0,
        principal: step.principal,
        action: step.action,
        changes: step.changes || [],
        guards: step.guards || [],
      });
    }

    function setStep(next) {
      const v = getActiveVerify();
      const max = v?.trace?.length || 0;
      stepIndex = Math.max(0, Math.min(max, next));
      renderGraph(false);
      renderSidebar();
      syncEditorStep();
    }

    function renderSidebar() {
      tabDebuggerBtn.classList.toggle('active', activeTab === 'debugger');
      tabInspectorBtn.classList.toggle('active', activeTab === 'inspector');
      if (!docState) {
        paneEl.innerHTML = '<div class="empty">Open a .aorg file to inspect its topology and formal proofs.</div>';
        return;
      }
      if (activeTab === 'inspector') {
        renderInspectorPane();
      } else {
        renderDebuggerPane();
      }
    }

    function renderInspectorPane() {
      const nodes = getNodes();
      const edges = getEdges();
      const node = nodes.find(n => n.id === selectedNodeId);
      if (!node) {
        paneEl.innerHTML = '<div class="empty">Click any node in the graph to inspect its connections, state fields, and formal diagnostics.</div>';
        return;
      }
      const sym = (docState.symbols || []).find(s => s.name === node.id);
      const incoming = edges.filter(e => e.target === node.id);
      const outgoing = edges.filter(e => e.source === node.id);
      const diags = (docState.staticDiagnostics || []).filter(d => d.nodeId === node.id);

      let html = '<div class="card-box">' +
        '<h3><span>' + esc(node.label || node.id) + '</span><span class="pill">' + esc(node.kind) + '</span></h3>' +
        '<div class="muted">' + esc(node.subtitle || '') + '</div>' +
        (sym ? '<div class="row"><button id="btnJumpDecl">Jump to line ' + (sym.line + 1) + '</button></div>' : '') +
      '</div>';

      if (diags.length) {
        html += '<div class="card-box err"><h3>Formal Diagnostics (' + diags.length + ')</h3>' +
          diags.map(d => '<div class="list-item" data-jump-line="' + d.line + '"><strong>' + esc(d.code) + '</strong>: ' + esc(d.message) + '</div>').join('') +
        '</div>';
      }

      if (node.metadata && Object.keys(node.metadata).length) {
        html += '<div class="card-box"><h3>Metadata</h3><pre class="state-json mono">' + esc(JSON.stringify(node.metadata, null, 2)) + '</pre></div>';
      }

      html += '<div class="card-box"><h3>Incoming (' + incoming.length + ')</h3>' +
        (incoming.length
          ? incoming.map(e => '<div class="list-item" data-select-node="' + esc(e.source) + '">' + esc(e.source) + ' <span class="muted">· ' + esc(e.label) + '</span></div>').join('')
          : '<div class="muted">None</div>') +
      '</div>';

      html += '<div class="card-box"><h3>Outgoing (' + outgoing.length + ')</h3>' +
        (outgoing.length
          ? outgoing.map(e => '<div class="list-item" data-select-node="' + esc(e.target) + '">' + esc(e.target) + ' <span class="muted">· ' + esc(e.label) + '</span></div>').join('')
          : '<div class="muted">None</div>') +
      '</div>';

      paneEl.innerHTML = html;
      const jumpBtn = document.getElementById('btnJumpDecl');
      if (jumpBtn && sym) jumpBtn.onclick = () => vscode.postMessage({ type: 'jumpToLine', line: sym.line, col: sym.col });
      bindPaneLinks();
    }

    function renderDebuggerPane() {
      const parts = [];

      if (docState.parseError) {
        parts.push('<div class="card-box err"><h3>Parse Error</h3><div class="list-item" data-jump-line="' + (docState.parseErrorLine || 0) + '">' + esc(docState.parseError) + '</div></div>');
      }

      const staticDiags = docState.staticDiagnostics || [];
      if (staticDiags.length) {
        parts.push('<div class="card-box err"><h3>Static Firewall (' + staticDiags.length + ')</h3>' +
          staticDiags.map(d => '<div class="list-item" data-jump-line="' + d.line + '"><strong>' + esc(d.code) + '</strong> <span class="muted">L' + (d.line + 1) + '</span><div>' + esc(d.message) + '</div></div>').join('') +
        '</div>');
      }

      const decisions = docState.decisionProofs || [];
      if (decisions.length) {
        parts.push('<div class="card-box"><h3>Decision SMT Proofs (' + decisions.length + ')</h3>' +
          decisions.map(dp => '<div class="list-item" data-jump-line="' + dp.line + '">' +
            (dp.proved ? '<span class="ok-text">✓</span> ' : '<span class="err-text">✗</span> ') +
            '<strong>' + esc(dp.decisionName) + '</strong> · ' + esc(dp.propertyName) +
            (dp.counterexample ? '<div class="mono err-text">' + esc(dp.counterexample) + '</div>' : '') +
          '</div>').join('') +
        '</div>');
      }

      const verifications = docState.verifications || [];
      if (verifications.length) {
        parts.push('<div class="card-box"><h3>Model Checking (' + verifications.length + ')</h3>' +
          verifications.map(v => {
            const selected = (getActiveVerify()?.name === v.name);
            return '<div class="list-item' + (selected ? ' active' : '') + '" data-select-verify="' + esc(v.name) + '">' +
              (v.passed ? '<span class="ok-text">✓</span> ' : '<span class="err-text">✗</span> ') +
              '<strong>' + esc(v.name) + '</strong> ' +
              '<span class="muted">' + (v.totalStates || 0).toLocaleString() + ' states · ' + (v.elapsedMs || 0) + ' ms</span>' +
              (!v.passed ? '<div class="err-text">' + esc(v.violatedProperty || v.failureKind) + ' (' + (v.trace?.length || 0) + ' steps)</div>' : '') +
            '</div>';
          }).join('') +
        '</div>');
      }

      const active = getActiveVerify();
      if (active && !active.passed && active.trace?.length) {
        const total = active.trace.length;
        const step = getCurrentTraceStep();
        let stepHtml = '';
        if (!step) {
          stepHtml = '<div class="muted">Initial state (Step 0 / ' + total + '). Press Next or Play to step through the counterexample.</div>' +
            (active.initialState ? '<pre class="state-json mono">' + esc(JSON.stringify(active.initialState, null, 2)) + '</pre>' : '');
        } else {
          const changes = (step.changes || []).map(normChange);
          const changesHtml = changes.length
            ? changes.map(c => {
                const cls = c.before == null ? 'diff-add' : c.after == null ? 'diff-rem' : 'diff-chg';
                return '<div class="mono ' + cls + '">' + esc(c.path + ': ' + (c.before ?? '∅') + ' → ' + (c.after ?? '∅')) + '</div>';
              }).join('')
            : '<div class="muted">No actor state mutations</div>';

          const guardsHtml = (step.guards || []).length
            ? step.guards.map(g => {
                const cls = g.passed ? 'guard-pass' : 'guard-block';
                const binds = g.bindings && Object.keys(g.bindings).length
                  ? ' [' + Object.entries(g.bindings).map(([k, val]) => k + '=' + val).join(', ') + ']'
                  : '';
                return '<div class="mono list-item ' + cls + '"' + (g.line != null ? ' data-jump-line="' + g.line + '"' : '') + '>' +
                  (g.passed ? '⚠ passed: ' : '✓ blocked: ') + esc(g.kind + ' ' + g.expression + binds) +
                '</div>';
              }).join('')
            : '<div class="muted">No guards evaluated</div>';

          stepHtml =
            '<div><strong>Step ' + step.step + ' / ' + total + '</strong> · <span class="mono">' + esc(step.principal) + '</span></div>' +
            '<div class="mono muted">' + esc(step.action) + '</div>' +
            (step.line != null ? '<div class="row"><button id="btnJumpStep">Jump to handler L' + (step.line + 1) + '</button></div>' : '') +
            '<div><strong>State Changes</strong>' + changesHtml + '</div>' +
            '<div><strong>Guards</strong>' + guardsHtml + '</div>' +
            (step.state ? '<details><summary class="muted">Full State Snapshot</summary><pre class="state-json mono">' + esc(JSON.stringify(step.state, null, 2)) + '</pre></details>' : '');
        }

        const why = active.explanation;
        const whyHtml = why
          ? '<div class="list-item" data-jump-line="' + (why.line ?? active.line ?? 0) + '"><strong style="color:var(--red)">Violated: ' + esc(why.property) + '</strong><div class="mono">' + esc(why.expression) + '</div></div>'
          : '';

        parts.push(
          '<div class="stepper">' +
            '<h3>Counterexample Stepper · ' + esc(active.name) + '</h3>' +
            whyHtml +
            '<div class="row">' +
              '<button id="stInit" ' + (stepIndex === 0 ? 'disabled' : '') + '>⏮</button>' +
              '<button id="stPrev" ' + (stepIndex === 0 ? 'disabled' : '') + '>◀</button>' +
              '<button id="stPlay" class="primary">' + (playTimer ? '⏸ Pause' : '▶ Play') + '</button>' +
              '<button id="stNext" ' + (stepIndex >= total ? 'disabled' : '') + '>▶</button>' +
              '<button id="stEnd" ' + (stepIndex >= total ? 'disabled' : '') + '>⏭</button>' +
            '</div>' +
            '<input id="stRange" type="range" min="0" max="' + total + '" value="' + stepIndex + '" />' +
            stepHtml +
          '</div>'
        );
      }

      if (!parts.length) {
        parts.push('<div class="empty">No formal errors detected. Click <strong>Verify</strong> above to run model checking.</div>');
      }

      paneEl.innerHTML = parts.join('');
      bindPaneLinks();
      bindStepperControls();
    }

    function bindPaneLinks() {
      paneEl.querySelectorAll('[data-jump-line]').forEach(el => {
        el.addEventListener('click', () => {
          const line = Number(el.getAttribute('data-jump-line'));
          if (!Number.isNaN(line)) vscode.postMessage({ type: 'jumpToLine', line, col: 0 });
        });
      });
      paneEl.querySelectorAll('[data-select-node]').forEach(el => {
        el.addEventListener('click', () => {
          selectedNodeId = el.getAttribute('data-select-node');
          renderGraph(false);
          renderSidebar();
        });
      });
      paneEl.querySelectorAll('[data-select-verify]').forEach(el => {
        el.addEventListener('click', () => {
          stopPlayback();
          activeVerifyName = el.getAttribute('data-select-verify');
          const v = getActiveVerify();
          stepIndex = v && !v.passed && v.trace?.length ? 1 : 0;
          renderGraph(false);
          renderSidebar();
          syncEditorStep();
        });
      });
    }

    function bindStepperControls() {
      const v = getActiveVerify();
      const total = v?.trace?.length || 0;
      const stInit = document.getElementById('stInit');
      const stPrev = document.getElementById('stPrev');
      const stPlay = document.getElementById('stPlay');
      const stNext = document.getElementById('stNext');
      const stEnd = document.getElementById('stEnd');
      const stRange = document.getElementById('stRange');
      const btnJumpStep = document.getElementById('btnJumpStep');

      if (stInit) stInit.onclick = () => { stopPlayback(); setStep(0); };
      if (stPrev) stPrev.onclick = () => { stopPlayback(); setStep(stepIndex - 1); };
      if (stNext) stNext.onclick = () => { stopPlayback(); setStep(stepIndex + 1); };
      if (stEnd) stEnd.onclick = () => { stopPlayback(); setStep(total); };
      if (stRange) stRange.oninput = () => { stopPlayback(); setStep(Number(stRange.value)); };
      if (btnJumpStep) btnJumpStep.onclick = () => {
        const s = getCurrentTraceStep();
        if (s?.line != null) vscode.postMessage({ type: 'jumpToLine', line: s.line, col: s.col || 0 });
      };
      if (stPlay) stPlay.onclick = () => {
        if (playTimer) {
          stopPlayback();
          renderSidebar();
          return;
        }
        if (stepIndex >= total) stepIndex = 0;
        playTimer = setInterval(() => {
          if (stepIndex >= total) {
            stopPlayback();
            renderSidebar();
            return;
          }
          setStep(stepIndex + 1);
        }, 900);
        renderSidebar();
      };
    }

    window.addEventListener('message', (event) => {
      const msg = event.data;
      if (msg?.type === 'state') {
        const firstLoad = !docState || docState.uri !== msg.state?.uri;
        docState = msg.state;
        if (msg.focusNode) {
          selectedNodeId = msg.focusNode;
          activeTab = 'inspector';
        }
        if (msg.debugVerify) {
          stopPlayback();
          activeVerifyName = msg.debugVerify;
          activeTab = 'debugger';
          const v = getActiveVerify();
          stepIndex = v && !v.passed && v.trace?.length ? 1 : 0;
          syncEditorStep();
        } else if (firstLoad) {
          const failing = (docState?.verifications || []).find(v => !v.passed && v.trace?.length);
          activeVerifyName = failing?.name || docState?.verifications?.[0]?.name || null;
          stepIndex = 0;
        }
        renderHeader();
        renderGraph(firstLoad);
        renderSidebar();
      }
    });

    vscode.postMessage({ type: 'ready' });
  </script>
</body>
</html>`;
}

module.exports = { AorgDebuggerPanel, buildWebviewHtml };
