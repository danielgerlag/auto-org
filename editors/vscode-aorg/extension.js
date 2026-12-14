// Zero-dependency VS Code LSP client connecting `.aorg` editors to `aorg lsp` over stdio JSON-RPC 2.0.
const vscode = require('vscode');
const { spawn } = require('child_process');

class StdioLspClient {
  constructor(command, args, diagnostics, outputChannel, initializationOptions) {
    this.command = command;
    this.args = args;
    this.diagnostics = diagnostics;
    this.output = outputChannel;
    this.initializationOptions = initializationOptions || {};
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
    }
  }
}

let client = null;

async function activate(context) {
  const cfg = vscode.workspace.getConfiguration('aorg.lsp');
  if (!cfg.get('enabled', true)) return;

  const output = vscode.window.createOutputChannel('auto-org (.aorg) LSP');
  const diagnostics = vscode.languages.createDiagnosticCollection('aorg');
  context.subscriptions.push(output, diagnostics);

  client = new StdioLspClient(cfg.get('command', 'aorg'), cfg.get('args', ['lsp']), diagnostics, output,
    { verifyOnSave: cfg.get('verifyOnSave', true) });
  try {
    await client.start();
  } catch (err) {
    output.appendLine(`auto-org LSP startup failed: ${err.message}`);
    return;
  }

  const syncOpen = (doc) => {
    if (doc.languageId !== 'aorg') return;
    client.notify('textDocument/didOpen', {
      textDocument: { uri: doc.uri.toString(), languageId: 'aorg', version: doc.version, text: doc.getText() }
    });
  };

  vscode.workspace.textDocuments.forEach(syncOpen);
  context.subscriptions.push(
    vscode.workspace.onDidOpenTextDocument(syncOpen),
    vscode.workspace.onDidChangeTextDocument((e) => {
      if (e.document.languageId !== 'aorg') return;
      client.notify('textDocument/didChange', {
        textDocument: { uri: e.document.uri.toString(), version: e.document.version },
        contentChanges: [{ text: e.document.getText() }]
      });
    }),
    vscode.workspace.onDidSaveTextDocument((doc) => {
      if (doc.languageId !== 'aorg') return;
      client.notify('textDocument/didSave', { textDocument: { uri: doc.uri.toString() }, text: doc.getText() });
    }),
    vscode.workspace.onDidCloseTextDocument((doc) => {
      if (doc.languageId !== 'aorg') return;
      client.notify('textDocument/didClose', { textDocument: { uri: doc.uri.toString() } });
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
}

function deactivate() {
  if (client) {
    client.stop();
    client = null;
  }
}

module.exports = { activate, deactivate };
