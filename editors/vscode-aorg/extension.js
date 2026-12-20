// Zero-dependency VS Code LSP client + Visual Graph & Formal Debugger for `.aorg` specifications.
const vscode = require('vscode');
const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { AorgDebuggerPanel } = require('./debuggerPanel');
const { registerCopilotIntegration } = require('./copilotIntegration');
const {
  insertDeclaration,
  connectNodes,
  disconnectEdge,
  extractNodeProperties,
  updateNodeProperties,
  deleteNodeDeclaration,
  extractDocumentSchemas,
  upsertMessageSchema,
  insertEnumDecl,
  addInvariantToVerify,
} = require('./aorgCodeGen');

function resolveLspCommand(configured) {
  if (!configured || configured !== 'aorg') return configured;
  const home = os.homedir();
  const ext = process.platform === 'win32' ? '.exe' : '';
  const candidates = [];
  for (const folder of vscode.workspace.workspaceFolders || []) {
    candidates.push(
      path.join(folder.uri.fsPath, 'src', 'core', 'AutoOrg.Cli', 'bin', 'Debug', 'net10.0', 'aorg' + ext),
      path.join(folder.uri.fsPath, 'src', 'core', 'AutoOrg.Cli', 'bin', 'Release', 'net10.0', 'aorg' + ext),
    );
  }
  candidates.push(
    path.join(home, '.local', 'bin', 'aorg' + ext),
    path.join(home, '.dotnet', 'tools', 'aorg' + ext),
    '/opt/homebrew/bin/aorg',
    '/usr/local/bin/aorg',
  );
  for (const candidate of candidates) {
    try {
      if (fs.existsSync(candidate)) return candidate;
    } catch {}
  }
  return configured;
}

class StdioLspClient {
  constructor(command, args, diagnostics, outputChannel, initializationOptions, onDocumentState) {
    this.command = command;
    this.args = args;
    this.diagnostics = diagnostics;
    this.output = outputChannel;
    this.initializationOptions = initializationOptions || {};
    this.onDocumentState = onDocumentState;
    this.proc = null;
    this.nextId = 1;
    this.pending = new Map();
    this.buffer = Buffer.alloc(0);
    this.ready = false;
  }

  start() {
    this.proc = spawn(this.command, this.args, { stdio: ['pipe', 'pipe', 'pipe'] });
    const failAll = (reason) => {
      this.ready = false;
      for (const [, { reject }] of this.pending) reject(reason);
      this.pending.clear();
    };
    this.proc.stdout.on('data', (chunk) => this._onData(chunk));
    this.proc.stderr.on('data', (chunk) => this.output.append(chunk.toString('utf8')));
    this.proc.stdin.on('error', (err) => this.output.appendLine(`LSP stdin error: ${err.message}`));
    this.proc.on('error', (err) => {
      this.output.appendLine(`Failed to start '${this.command} ${this.args.join(' ')}': ${err.message}`);
      failAll(err);
    });
    this.proc.on('close', () => failAll(new Error('aorg lsp closed')));
    this.proc.on('exit', () => failAll(new Error('aorg lsp exited')));

    return this.request('initialize', {
      processId: process.pid,
      rootUri: vscode.workspace.workspaceFolders?.[0]?.uri.toString() ?? null,
      capabilities: {},
      initializationOptions: this.initializationOptions
    }).then(() => {
      this.notify('initialized', {});
      this.ready = true;
    });
  }

  stop() {
    if (!this.proc) return;
    try {
      this.notify('exit', {});
      this.proc.kill();
    } catch {}
    this.proc = null;
  }

  request(method, params) {
    if (!this.proc || !this.proc.stdin.writable) return Promise.resolve(null);
    const id = this.nextId++;
    const body = JSON.stringify({ jsonrpc: '2.0', id, method, params });
    this._writeFrame(body);
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
    });
  }

  notify(method, params) {
    if (!this.proc || !this.proc.stdin.writable) return;
    this._writeFrame(JSON.stringify({ jsonrpc: '2.0', method, params }));
  }

  _writeFrame(json) {
    const buf = Buffer.from(json, 'utf8');
    const hdr = Buffer.from(`Content-Length: ${buf.length}\r\n\r\n`, 'ascii');
    this.proc.stdin.write(Buffer.concat([hdr, buf]));
  }

  _onData(chunk) {
    this.buffer = Buffer.concat([this.buffer, chunk]);
    while (true) {
      const idx = this.buffer.indexOf('\r\n\r\n');
      if (idx < 0) return;
      const header = this.buffer.subarray(0, idx).toString('ascii');
      const m = /Content-Length:\s*(\d+)/i.exec(header);
      if (!m) { this.buffer = this.buffer.subarray(idx + 4); continue; }
      const len = parseInt(m[1], 10);
      if (this.buffer.length < idx + 4 + len) return;
      const raw = this.buffer.subarray(idx + 4, idx + 4 + len).toString('utf8');
      this.buffer = this.buffer.subarray(idx + 4 + len);
      try {
        this._dispatch(JSON.parse(raw));
      } catch (e) {
        this.output.appendLine(`LSP parse error: ${e.message}`);
      }
    }
  }

  _dispatch(msg) {
    if (msg.id !== undefined && this.pending.has(msg.id)) {
      const { resolve, reject } = this.pending.get(msg.id);
      this.pending.delete(msg.id);
      if (msg.error) reject(new Error(msg.error.message));
      else resolve(msg.result);
      return;
    }
    if (msg.method === 'textDocument/publishDiagnostics' && msg.params) {
      const uri = vscode.Uri.parse(msg.params.uri);
      const diags = (msg.params.diagnostics || []).map((d) => {
        const range = new vscode.Range(
          d.range.start.line, d.range.start.character,
          d.range.end.line, d.range.end.character
        );
        const sev = d.severity === 1 ? vscode.DiagnosticSeverity.Error
          : d.severity === 3 ? vscode.DiagnosticSeverity.Information
          : d.severity === 4 ? vscode.DiagnosticSeverity.Hint
          : vscode.DiagnosticSeverity.Warning;
        const diag = new vscode.Diagnostic(range, d.message, sev);
        diag.code = d.code;
        diag.source = d.source || 'aorg';
        if (Array.isArray(d.relatedInformation)) {
          diag.relatedInformation = d.relatedInformation.map((ri) => new vscode.DiagnosticRelatedInformation(
            new vscode.Location(
              vscode.Uri.parse(ri.location.uri),
              new vscode.Range(
                ri.location.range.start.line, ri.location.range.start.character,
                ri.location.range.end.line, ri.location.range.end.character
              )
            ),
            ri.message
          ));
        }
        return diag;
      });
      this.diagnostics.set(uri, diags);
      return;
    }
    if (msg.method === 'aorg/documentState' && msg.params) {
      this.onDocumentState?.(msg.params);
    }
  }
}

let client = null;
let debuggerPanel = null;

async function activate(context) {
  const cfg = vscode.workspace.getConfiguration('aorg.lsp');
  if (!cfg.get('enabled', true)) return;

  const output = vscode.window.createOutputChannel('auto-org (.aorg) LSP');
  const diagnostics = vscode.languages.createDiagnosticCollection('aorg');
  const docStates = new Map();
  const codeLensEmitter = new vscode.EventEmitter();
  const inlayHintEmitter = new vscode.EventEmitter();

  const violationDeco = vscode.window.createTextEditorDecorationType({
    isWholeLine: true,
    backgroundColor: 'rgba(248, 113, 113, 0.12)',
    overviewRulerColor: '#f87171',
    overviewRulerLane: vscode.OverviewRulerLane.Right,
    after: { color: '#f87171', margin: '0 0 0 18px', fontStyle: 'italic' }
  });
  const guardDeco = vscode.window.createTextEditorDecorationType({
    isWholeLine: true,
    backgroundColor: 'rgba(251, 191, 36, 0.08)',
    overviewRulerColor: '#fbbf24',
    overviewRulerLane: vscode.OverviewRulerLane.Right,
    after: { color: '#fbbf24', margin: '0 0 0 18px', fontStyle: 'italic' }
  });
  const activeStepDeco = vscode.window.createTextEditorDecorationType({
    isWholeLine: true,
    backgroundColor: 'rgba(56, 189, 248, 0.18)',
    border: '1px solid rgba(56, 189, 248, 0.55)',
    overviewRulerColor: '#38bdf8',
    overviewRulerLane: vscode.OverviewRulerLane.Full,
    after: { color: '#38bdf8', margin: '0 0 0 18px', fontWeight: '600' }
  });

  const statusBar = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
  statusBar.command = 'aorg.openVisualDebugger';
  statusBar.tooltip = 'Open Auto-Org Visual Graph & Formal Debugger';

  context.subscriptions.push(
    output, diagnostics, codeLensEmitter, inlayHintEmitter,
    violationDeco, guardDeco, activeStepDeco, statusBar
  );

  function updateStatusBar(editor) {
    if (!editor || editor.document.languageId !== 'aorg') {
      statusBar.hide();
      return;
    }
    const st = docStates.get(editor.document.uri.toString());
    if (!st) {
      statusBar.text = '$(type-hierarchy-sub) aorg';
      statusBar.backgroundColor = undefined;
      statusBar.show();
      return;
    }
    const staticErrs = (st.staticDiagnostics || []).filter(d => d.severity === 'ERROR').length;
    const smtFails = (st.decisionProofs || []).filter(d => !d.proved).length;
    const verFails = (st.verifications || []).filter(v => !v.passed).length;
    const verPass = (st.verifications || []).filter(v => v.passed).length;

    if (st.parseError || staticErrs + smtFails + verFails > 0) {
      const total = (st.parseError ? 1 : 0) + staticErrs + smtFails + verFails;
      statusBar.text = `$(error) aorg: ${total} formal issue${total === 1 ? '' : 's'}`;
      statusBar.backgroundColor = new vscode.ThemeColor('statusBarItem.errorBackground');
    } else if (verPass > 0) {
      statusBar.text = `$(shield) aorg: Verified (${verPass})`;
      statusBar.backgroundColor = undefined;
    } else {
      statusBar.text = '$(type-hierarchy-sub) aorg: Graph';
      statusBar.backgroundColor = undefined;
    }
    statusBar.show();
  }

  function applyFormalDecorations(editor) {
    if (!editor || editor.document.languageId !== 'aorg') return;
    const enabled = vscode.workspace.getConfiguration('aorg.editor').get('formalDecorations', true);
    if (!enabled) {
      editor.setDecorations(violationDeco, []);
      editor.setDecorations(guardDeco, []);
      return;
    }
    const st = docStates.get(editor.document.uri.toString());
    if (!st) return;

    const vRanges = [];
    const gRanges = [];
    const maxLine = Math.max(0, editor.document.lineCount - 1);

    for (const v of st.verifications || []) {
      if (v.passed) continue;
      if (typeof v.violatedLine === 'number' && v.violatedLine >= 0 && v.violatedLine <= maxLine) {
        const line = editor.document.lineAt(v.violatedLine);
        const binds = v.explanation?.bindings
          ? Object.entries(v.explanation.bindings).map(([k, val]) => `${k}=${val}`).join(', ')
          : '';
        vRanges.push({
          range: line.range,
          renderOptions: {
            after: {
              contentText: `✗ Violated (${v.trace?.length || 0} steps)${binds ? ` [${binds}]` : ''}`
            }
          }
        });
      }
      const lastWithGuards = [...(v.trace || [])].reverse().find(s => Array.isArray(s.guards) && s.guards.length);
      for (const g of lastWithGuards?.guards || []) {
        if (typeof g.line !== 'number' || g.line < 0 || g.line > maxLine) continue;
        const line = editor.document.lineAt(g.line);
        const binds = g.bindings ? Object.entries(g.bindings).map(([k, val]) => `${k}=${val}`).join(', ') : '';
        gRanges.push({
          range: line.range,
          renderOptions: {
            after: {
              contentText: g.passed
                ? `⚠ allowed counterexample${binds ? ` [${binds}]` : ''}`
                : `✓ blocked${binds ? ` [${binds}]` : ''}`
            }
          }
        });
      }
    }

    editor.setDecorations(violationDeco, vRanges);
    editor.setDecorations(guardDeco, gRanges);
  }

  function clearTraceHighlight() {
    for (const ed of vscode.window.visibleTextEditors) {
      if (ed.document.languageId === 'aorg') ed.setDecorations(activeStepDeco, []);
    }
  }

  async function jumpToLine(uriStr, line, col = 0) {
    try {
      const doc = await vscode.workspace.openTextDocument(vscode.Uri.parse(uriStr));
      const ed = await vscode.window.showTextDocument(doc, { viewColumn: vscode.ViewColumn.One, preserveFocus: false });
      const pos = new vscode.Position(Math.max(0, Math.min(line, doc.lineCount - 1)), Math.max(0, col));
      ed.selection = new vscode.Selection(pos, pos);
      ed.revealRange(new vscode.Range(pos, pos), vscode.TextEditorRevealType.InCenter);
    } catch (err) {
      output.appendLine(`Jump failed: ${err.message}`);
    }
  }

  async function highlightStep(uriStr, msg) {
    clearTraceHighlight();
    if (typeof msg.line !== 'number') return;
    try {
      const doc = await vscode.workspace.openTextDocument(vscode.Uri.parse(uriStr));
      const existing = vscode.window.visibleTextEditors.find(e => e.document.uri.toString() === uriStr);
      const ed = existing || await vscode.window.showTextDocument(doc, { viewColumn: vscode.ViewColumn.One, preserveFocus: true });
      const lineIdx = Math.max(0, Math.min(msg.line, doc.lineCount - 1));
      const line = doc.lineAt(lineIdx);
      const diffSummary = (msg.changes || []).slice(0, 2)
        .map(c => `${c.path ?? c.Path}: ${(c.before ?? c.Before) ?? '∅'}→${(c.after ?? c.After) ?? '∅'}`)
        .join(' · ');
      const text = `▶ Step ${msg.step}/${msg.total} · ${msg.principal}${diffSummary ? ` · ${diffSummary}` : ''}`;
      ed.setDecorations(activeStepDeco, [{ range: line.range, renderOptions: { after: { contentText: text } } }]);
      ed.revealRange(line.range, vscode.TextEditorRevealType.InCenterIfOutsideViewport);
    } catch (err) {
      output.appendLine(`Trace highlight failed: ${err.message}`);
    }
  }

  async function inspectUri(uriStr, runModelCheck = false) {
    if (!client || !client.ready) {
      vscode.window.showErrorMessage('auto-org LSP is not running. Check the "auto-org (.aorg) LSP" Output channel or configure aorg.lsp.command.');
      return null;
    }
    const res = await client.request('aorg/inspectDocument', {
      textDocument: { uri: uriStr },
      runModelCheck
    });
    if (res) {
      docStates.set(uriStr, res);
      refreshEditorUi(uriStr);
    }
    return res;
  }

  function enrichStateWithProperties(uriStr, st) {
    if (!st) return st;
    const doc = vscode.workspace.textDocuments.find(d => d.uri.toString() === uriStr);
    if (!doc) return st;
    const text = doc.getText();
    const rawNodes = st.topology?.nodes || st.topology?.Nodes || [];
    const nodeProperties = {};
    for (const n of rawNodes) {
      const id = n.id ?? n.Id;
      const kind = (n.kind ?? n.Kind ?? '').toLowerCase();
      if (!id || !kind) continue;
      const props = extractNodeProperties(text, id, kind);
      if (props) nodeProperties[id] = props;
    }
    return Object.assign({}, st, {
      nodeProperties,
      schemas: extractDocumentSchemas(text),
    });
  }

  async function applyAorgTransform(uriStr, transformFn) {
    try {
      const doc = await vscode.workspace.openTextDocument(vscode.Uri.parse(uriStr));
      const original = doc.getText();
      const result = transformFn(original);
      if (!result || typeof result.source !== 'string' || result.source === original) return result;
      const edit = new vscode.WorkspaceEdit();
      const fullRange = new vscode.Range(
        doc.positionAt(0),
        doc.positionAt(original.length)
      );
      edit.replace(doc.uri, fullRange, result.source);
      await vscode.workspace.applyEdit(edit);
      if (result.summary) vscode.window.setStatusBarMessage(`$(sparkle) aorg: ${result.summary}`, 3000);
      return result;
    } catch (err) {
      vscode.window.showErrorMessage(`Auto-Org Designer: ${err.message}`);
      return null;
    }
  }

  function refreshEditorUi(uriStr) {
    codeLensEmitter.fire();
    inlayHintEmitter.fire();
    for (const ed of vscode.window.visibleTextEditors) {
      if (ed.document.uri.toString() === uriStr) applyFormalDecorations(ed);
    }
    updateStatusBar(vscode.window.activeTextEditor);
    if (debuggerPanel && debuggerPanel.currentUri === uriStr) {
      debuggerPanel.update(uriStr, enrichStateWithProperties(uriStr, docStates.get(uriStr)));
    }
  }

  debuggerPanel = new AorgDebuggerPanel({
    onVerifyNow: (uriStr) => inspectUri(uriStr, true),
    onJumpToLine: (uriStr, line, col) => jumpToLine(uriStr, line, col),
    onHighlightStep: (uriStr, msg) => highlightStep(uriStr, msg),
    onClearTrace: () => clearTraceHighlight(),
    onAddNode: async (uriStr, msg) => {
      const name = await vscode.window.showInputBox({
        prompt: `Name for new ${msg.kind} node (leave blank for auto-name)`,
        placeHolder: 'e.g. RiskReviewer',
      });
      if (name === undefined) return; // cancelled
      await applyAorgTransform(uriStr, (src) => {
        const res = insertDeclaration(src, msg.kind, name.trim() ? { name: name.trim() } : {});
        return { source: res.source, summary: `Added ${msg.kind} '${res.name}'` };
      });
    },
    onConnectNodes: async (uriStr, msg) => {
      const sk = String(msg.sourceKind || '').toLowerCase();
      const tk = String(msg.targetKind || '').toLowerCase();
      let msgName;
      if ((sk === 'agent' || sk === 'actor') && (tk === 'agent' || tk === 'actor' || tk === 'external')) {
        msgName = await vscode.window.showInputBox({
          prompt: `Message type from ${msg.sourceId} to ${msg.targetId}`,
          value: tk === 'external' ? `${msg.sourceId}Completed` : `${msg.sourceId}To${msg.targetId}`,
        });
        if (msgName === undefined) return;
      } else if (sk === 'actor' && tk === 'role') {
        msgName = await vscode.window.showInputBox({
          prompt: `Approval name between ${msg.sourceId} and ${msg.targetId}`,
          value: `Approve${msg.targetId}`,
        });
        if (msgName === undefined) return;
      }
      await applyAorgTransform(uriStr, (src) => connectNodes(src, Object.assign({}, msg, { msgName })));
    },
    onUpdateNode: async (uriStr, msg) => {
      await applyAorgTransform(uriStr, (src) => updateNodeProperties(src, msg.nodeId, msg.kind, msg.patch));
    },
    onDeleteNode: async (uriStr, msg) => {
      const choice = await vscode.window.showWarningMessage(
        `Delete ${msg.kind} '${msg.nodeId}' from .aorg file? (Undoable with Cmd/Ctrl+Z)`,
        { modal: false },
        'Delete'
      );
      if (choice !== 'Delete') return;
      await applyAorgTransform(uriStr, (src) => deleteNodeDeclaration(src, msg.nodeId, msg.kind));
    },
    onDisconnectEdge: async (uriStr, msg) => {
      await applyAorgTransform(uriStr, (src) => disconnectEdge(src, msg));
    },
    onUpsertMessage: async (uriStr, msg) => {
      await applyAorgTransform(uriStr, (src) => upsertMessageSchema(src, msg.name, msg.fields));
    },
    onAddEnum: async (uriStr, msg) => {
      await applyAorgTransform(uriStr, (src) => insertEnumDecl(src, msg.name, msg.members));
    },
    onAddInvariant: async (uriStr, msg) => {
      await applyAorgTransform(uriStr, (src) => addInvariantToVerify(src, msg));
    },
    onFixWithCopilot: () => vscode.commands.executeCommand('aorg.fixWithCopilot'),
  });

  const lspCommand = resolveLspCommand(cfg.get('command', 'aorg'));
  const lspArgs = cfg.get('args', ['lsp']);
  output.appendLine(`Starting auto-org LSP: ${lspCommand} ${lspArgs.join(' ')}`);

  client = new StdioLspClient(
    lspCommand,
    lspArgs,
    diagnostics,
    output,
    { verifyOnSave: cfg.get('verifyOnSave', true), documentStateNotifications: true },
    (state) => {
      if (!state?.uri) return;
      docStates.set(state.uri, state);
      refreshEditorUi(state.uri);
    }
  );

  const syncOpen = (doc) => {
    if (doc.languageId !== 'aorg' || !client?.ready) return;
    client.notify('textDocument/didOpen', {
      textDocument: { uri: doc.uri.toString(), languageId: 'aorg', version: doc.version, text: doc.getText() }
    });
  };

  async function resolveActiveAorgUri(explicitUri) {
    if (typeof explicitUri === 'string') return explicitUri;
    if (explicitUri?.toString) return explicitUri.toString();
    const active = vscode.window.activeTextEditor;
    if (active && active.document.languageId === 'aorg') return active.document.uri.toString();
    const anyAorg = vscode.workspace.textDocuments.find(d => d.languageId === 'aorg');
    return anyAorg ? anyAorg.uri.toString() : null;
  }

  // Always register commands and providers before awaiting LSP startup so commands are never "not found".
  context.subscriptions.push(
    vscode.window.onDidChangeActiveTextEditor((ed) => {
      updateStatusBar(ed);
      applyFormalDecorations(ed);
      if (ed && ed.document.languageId === 'aorg' && debuggerPanel?.panel) {
        const uriStr = ed.document.uri.toString();
        const st = docStates.get(uriStr);
        if (st) debuggerPanel.update(uriStr, enrichStateWithProperties(uriStr, st));
        else inspectUri(uriStr, false);
      }
    }),
    vscode.workspace.onDidOpenTextDocument(syncOpen),
    vscode.workspace.onDidChangeTextDocument((e) => {
      if (e.document.languageId !== 'aorg' || !client?.ready) return;
      client.notify('textDocument/didChange', {
        textDocument: { uri: e.document.uri.toString(), version: e.document.version },
        contentChanges: [{ text: e.document.getText() }]
      });
    }),
    vscode.workspace.onDidSaveTextDocument((doc) => {
      if (doc.languageId !== 'aorg' || !client?.ready) return;
      client.notify('textDocument/didSave', { textDocument: { uri: doc.uri.toString() }, text: doc.getText() });
    }),
    vscode.workspace.onDidCloseTextDocument((doc) => {
      if (doc.languageId !== 'aorg') return;
      docStates.delete(doc.uri.toString());
      if (client?.ready) client.notify('textDocument/didClose', { textDocument: { uri: doc.uri.toString() } });
    }),
    vscode.commands.registerCommand('aorg.openVisualDebugger', async (uriArg) => {
      const uriStr = await resolveActiveAorgUri(uriArg);
      if (!uriStr) {
        vscode.window.showInformationMessage('Open a .aorg file to launch the Visual Designer & Debugger.');
        return;
      }
      const st = docStates.get(uriStr) || await inspectUri(uriStr, false);
      if (st) debuggerPanel.open(uriStr, enrichStateWithProperties(uriStr, st));
    }),
    vscode.commands.registerCommand('aorg.openVisualDesigner', async (uriArg) => {
      await vscode.commands.executeCommand('aorg.openVisualDebugger', uriArg);
    }),
    vscode.commands.registerCommand('aorg.verifyDocument', async (uriArg) => {
      const uriStr = await resolveActiveAorgUri(uriArg);
      if (!uriStr) return;
      const st = await inspectUri(uriStr, true);
      if (st && debuggerPanel?.panel) debuggerPanel.update(uriStr, enrichStateWithProperties(uriStr, st));
    }),
    vscode.commands.registerCommand('aorg.debugCounterexample', async (uriStr, verifyName) => {
      const target = await resolveActiveAorgUri(uriStr);
      if (!target) return;
      const st = docStates.get(target) || await inspectUri(target, true);
      if (st) debuggerPanel.open(target, enrichStateWithProperties(target, st), { debugVerify: verifyName });
    }),
    vscode.commands.registerCommand('aorg.focusNodeInGraph', async (uriStr, nodeName) => {
      const target = await resolveActiveAorgUri(uriStr);
      if (!target) return;
      const st = docStates.get(target) || await inspectUri(target, false);
      if (st) debuggerPanel.open(target, enrichStateWithProperties(target, st), { focusNode: nodeName });
    }),
    vscode.commands.registerCommand('aorg.clearTraceHighlight', () => clearTraceHighlight()),
    vscode.languages.registerCodeLensProvider('aorg', {
      onDidChangeCodeLenses: codeLensEmitter.event,
      provideCodeLenses(doc) {
        if (!vscode.workspace.getConfiguration('aorg.editor').get('codeLens', true)) return [];
        const uriStr = doc.uri.toString();
        const st = docStates.get(uriStr);
        if (!st) return [];
        const lenses = [];
        const maxLine = Math.max(0, doc.lineCount - 1);

        for (const v of st.verifications || []) {
          const line = Math.max(0, Math.min(v.line || 0, maxLine));
          const range = new vscode.Range(line, 0, line, 0);
          if (v.passed) {
            lenses.push(new vscode.CodeLens(range, {
              title: `$(shield) Verified (${(v.totalStates || 0).toLocaleString()} states, ${v.elapsedMs || 0} ms) · Open Graph`,
              command: 'aorg.openVisualDebugger',
              arguments: [uriStr]
            }));
          } else {
            lenses.push(new vscode.CodeLens(range, {
              title: `$(debug-alt) Violated: ${v.violatedProperty || v.failureKind} — Debug Counterexample (${v.trace?.length || 0} steps)`,
              command: 'aorg.debugCounterexample',
              arguments: [uriStr, v.name]
            }));
            lenses.push(new vscode.CodeLens(range, {
              title: '$(sparkle) Fix with @aorg',
              command: 'aorg.fixWithCopilot',
              arguments: [uriStr, v.violatedProperty || v.name]
            }));
          }
        }

        for (const dp of st.decisionProofs || []) {
          const line = Math.max(0, Math.min(dp.line || 0, maxLine));
          const range = new vscode.Range(line, 0, line, 0);
          lenses.push(new vscode.CodeLens(range, {
            title: dp.proved
              ? `$(check) SMT Proved (${dp.propertyName})`
              : `$(error) SMT Counterexample (${dp.propertyName}) · Inspect`,
            command: 'aorg.focusNodeInGraph',
            arguments: [uriStr, dp.decisionName]
          }));
          if (!dp.proved) {
            lenses.push(new vscode.CodeLens(range, {
              title: '$(sparkle) Fix with @aorg',
              command: 'aorg.fixWithCopilot',
              arguments: [uriStr, `${dp.decisionName}.${dp.propertyName}`]
            }));
          }
        }

        const graphKinds = new Set(['actor', 'agent', 'role', 'tool', 'judge']);
        for (const sym of st.symbols || []) {
          if (!graphKinds.has(sym.kind)) continue;
          const line = Math.max(0, Math.min(sym.line || 0, maxLine));
          lenses.push(new vscode.CodeLens(new vscode.Range(line, 0, line, 0), {
            title: '$(type-hierarchy-sub) Show in Graph',
            command: 'aorg.focusNodeInGraph',
            arguments: [uriStr, sym.name]
          }));
        }
        return lenses;
      }
    }),
    vscode.languages.registerInlayHintsProvider('aorg', {
      onDidChangeInlayHints: inlayHintEmitter.event,
      provideInlayHints(doc, range) {
        if (!vscode.workspace.getConfiguration('aorg.editor').get('inlayHints', true)) return [];
        const st = docStates.get(doc.uri.toString());
        if (!st || !Array.isArray(st.inlayHints)) return [];
        const hints = [];
        for (const h of st.inlayHints) {
          if (h.line < range.start.line || h.line > range.end.line || h.line >= doc.lineCount) continue;
          const pos = new vscode.Position(h.line, Math.min(h.character, doc.lineAt(h.line).text.length));
          const hint = new vscode.InlayHint(pos, h.label, vscode.InlayHintKind.Type);
          if (h.tooltip) hint.tooltip = h.tooltip;
          hints.push(hint);
        }
        return hints;
      }
    }),
    vscode.languages.registerDocumentFormattingEditProvider('aorg', {
      async provideDocumentFormattingEdits(doc, options, token) {
        const version = doc.version;
        const edits = await client.request('textDocument/formatting', {
          textDocument: { uri: doc.uri.toString() },
          options: { tabSize: options.tabSize, insertSpaces: options.insertSpaces }
        });
        if (token.isCancellationRequested || version !== doc.version || !Array.isArray(edits)) return [];
        return edits.map(({ range, newText }) => vscode.TextEdit.replace(
          new vscode.Range(range.start.line, range.start.character, range.end.line, range.end.character), newText
        ));
      }
    }),
    vscode.languages.registerDefinitionProvider('aorg', {
      async provideDefinition(doc, pos) {
        const res = await client.request('textDocument/definition', {
          textDocument: { uri: doc.uri.toString() },
          position: { line: pos.line, character: pos.character }
        });
        if (!res) return null;
        return new vscode.Location(
          vscode.Uri.parse(res.uri),
          new vscode.Range(res.range.start.line, res.range.start.character, res.range.end.line, res.range.end.character)
        );
      }
    }),
    vscode.languages.registerHoverProvider('aorg', {
      async provideHover(doc, pos) {
        const res = await client.request('textDocument/hover', {
          textDocument: { uri: doc.uri.toString() },
          position: { line: pos.line, character: pos.character }
        });
        if (!res || !res.contents) return null;
        return new vscode.Hover(new vscode.MarkdownString(res.contents.value));
      }
    }),
    vscode.languages.registerDocumentSymbolProvider('aorg', {
      async provideDocumentSymbols(doc) {
        const res = await client.request('textDocument/documentSymbol', { textDocument: { uri: doc.uri.toString() } });
        if (!Array.isArray(res)) return [];
        return res.map((s) => new vscode.DocumentSymbol(
          s.name, s.detail || '', s.kind ? Math.max(0, s.kind - 1) : vscode.SymbolKind.Object,
          new vscode.Range(s.range.start.line, s.range.start.character, s.range.end.line, s.range.end.character),
          new vscode.Range(s.selectionRange.start.line, s.selectionRange.start.character, s.selectionRange.end.line, s.selectionRange.end.character)
        ));
      }
    }),
    vscode.languages.registerCompletionItemProvider('aorg', {
      async provideCompletionItems(doc, pos) {
        const res = await client.request('textDocument/completion', {
          textDocument: { uri: doc.uri.toString() },
          position: { line: pos.line, character: pos.character }
        });
        if (!Array.isArray(res)) return [];
        return res.map((it) => {
          const ci = new vscode.CompletionItem(it.label, it.kind ? Math.max(0, it.kind - 1) : vscode.CompletionItemKind.Keyword);
          ci.detail = it.detail;
          return ci;
        });
      }
    }, '.', ':')
  );

  registerCopilotIntegration(context, {
    inspectUri,
    getDocState: (uriStr) => docStates.get(uriStr),
    resolveActiveAorgUri,
    output
  });

  updateStatusBar(vscode.window.activeTextEditor);
  try {
    await client.start();
    vscode.workspace.textDocuments.forEach(syncOpen);
  } catch (err) {
    output.appendLine(`auto-org LSP startup failed: ${err.message}`);
    vscode.window.showWarningMessage(`auto-org LSP failed to start (${lspCommand}): ${err.message}`);
  }
}

function deactivate() {
  if (debuggerPanel) {
    debuggerPanel.dispose();
    debuggerPanel = null;
  }
  if (client) {
    client.stop();
    client = null;
  }
}

module.exports = { activate, deactivate };
