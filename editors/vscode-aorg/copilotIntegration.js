// GitHub Copilot Chat participant (@aorg) and Language Model Tools for `.aorg` authoring & verification.
const fs = require('fs');
const path = require('path');

const PARTICIPANT_ID = 'auto-org.aorg';
const TOOL_NAMES = {
  authoringSkill: 'aorg_get_authoring_skill',
  verifySpec: 'aorg_verify_spec',
  getTopology: 'aorg_get_topology',
};

function loadAuthoringSkill(vscodeApi, extensionPath) {
  const candidates = [];
  for (const folder of vscodeApi?.workspace?.workspaceFolders || []) {
    if (folder?.uri?.fsPath) {
      candidates.push(path.join(folder.uri.fsPath, 'skills', 'auto-org-author', 'SKILL.md'));
    }
  }
  candidates.push(path.join(extensionPath || __dirname, 'aorg-author-skill.md'));

  for (const candidate of candidates) {
    try {
      if (fs.existsSync(candidate)) {
        return fs.readFileSync(candidate, 'utf8');
      }
    } catch {}
  }
  return 'Author valid .aorg specifications with a file-scoped org header and msg, tool, role, task, approval, agent, actor, policy, and verify declarations.';
}

function formatVerificationReport(state) {
  if (!state) {
    return 'No .aorg document inspection is available. Ensure a .aorg file is open and `aorg lsp` is running.';
  }

  const lines = [];
  const header = state.orgName
    ? `### ${state.orgName}${state.orgVersion ? ` v${state.orgVersion}` : ''}`
    : '### .aorg Inspection';
  lines.push(header);

  if (state.parseError) {
    const loc = typeof state.parseErrorLine === 'number' ? ` (line ${state.parseErrorLine + 1})` : '';
    lines.push(`- **Parse error${loc}:** ${state.parseError}`);
    return lines.join('\n');
  }

  const staticDiags = state.staticDiagnostics || [];
  if (staticDiags.length > 0) {
    lines.push('#### Static Diagnostics');
    for (const d of staticDiags) {
      const loc = typeof d.line === 'number' ? `line ${d.line + 1}` : 'unknown line';
      lines.push(`- [${d.severity || 'ERROR'}] \`${d.code || 'AORG'}\` (${loc}): ${d.message}`);
    }
  } else {
    lines.push('- **Static analysis:** 0 errors');
  }

  const decisionProofs = state.decisionProofs || [];
  if (decisionProofs.length > 0) {
    lines.push('#### Decision SMT Proofs');
    for (const dp of decisionProofs) {
      if (dp.proved) {
        lines.push(`- ✓ \`${dp.decisionName}\` (${dp.propertyName})`);
      } else {
        lines.push(`- ✗ \`${dp.decisionName}\` (${dp.propertyName}, line ${(dp.line || 0) + 1}): ${dp.counterexample || 'failed'}`);
      }
    }
  }

  const verifications = state.verifications || [];
  if (verifications.length > 0) {
    lines.push('#### Formal Verification');
    for (const v of verifications) {
      if (v.passed) {
        lines.push(`- ✓ \`${v.name}\`: verified (${v.totalStates || 0} states, ${v.elapsedMs || 0} ms)`);
      } else {
        lines.push(`- ✗ \`${v.name}\`: violated \`${v.violatedProperty || v.failureKind || 'property'}\` (line ${(v.violatedLine ?? v.line ?? 0) + 1})`);
        if (v.explanation?.summary) {
          lines.push(`  - Summary: ${v.explanation.summary}`);
        }
        if (v.explanation?.bindings && Object.keys(v.explanation.bindings).length > 0) {
          const binds = Object.entries(v.explanation.bindings).map(([k, val]) => `${k}=${val}`).join(', ');
          lines.push(`  - Bindings: ${binds}`);
        }
        const trace = Array.isArray(v.trace) ? v.trace : [];
        if (trace.length > 0) {
          lines.push(`  - Counterexample (${trace.length} step${trace.length === 1 ? '' : 's'}):`);
          for (const step of trace.slice(0, 12)) {
            const changes = (step.changes || [])
              .map(c => `${c.path ?? c.Path}: ${(c.before ?? c.Before) ?? '∅'}→${(c.after ?? c.After) ?? '∅'}`)
              .join(', ');
            const stepLine = typeof step.line === 'number' ? ` [line ${step.line + 1}]` : '';
            lines.push(`    ${step.step ?? ''}. ${step.principal || 'step'}${stepLine}: ${step.action || ''}${changes ? ` (${changes})` : ''}`);
          }
          const lastWithGuards = [...trace].reverse().find(s => Array.isArray(s.guards) && s.guards.length > 0);
          if (lastWithGuards) {
            lines.push('  - Permissive guards on final step:');
            for (const g of lastWithGuards.guards) {
              const binds = g.bindings ? Object.entries(g.bindings).map(([k, val]) => `${k}=${val}`).join(', ') : '';
              const status = g.passed ? 'allowed counterexample' : 'blocked';
              const gLine = typeof g.line === 'number' ? `line ${g.line + 1}` : 'guard';
              lines.push(`    - ${gLine} (${status}): ${g.expression || ''}${binds ? ` [${binds}]` : ''}`);
            }
          }
        }
      }
    }
  } else if (state.modelChecked) {
    lines.push('- **Formal verification:** No `verify` blocks declared.');
  }

  return lines.join('\n');
}

function formatTopologyReport(state) {
  if (!state) {
    return 'No .aorg topology is available. Open a .aorg file and ensure `aorg lsp` is running.';
  }
  if (state.parseError) {
    return `Cannot extract topology because the file has a parse error: ${state.parseError}`;
  }

  const lines = [`### Topology: ${state.orgName || 'Unnamed'}${state.orgVersion ? ` v${state.orgVersion}` : ''}`];
  const nodes = state.topology?.nodes || [];
  const edges = state.topology?.edges || [];

  if (nodes.length > 0) {
    const byKind = new Map();
    for (const n of nodes) {
      const kind = n.kind || 'node';
      if (!byKind.has(kind)) byKind.set(kind, []);
      byKind.get(kind).push(n.name || n.id);
    }
    lines.push('#### Nodes');
    for (const [kind, names] of byKind.entries()) {
      lines.push(`- **${kind}:** ${names.join(', ')}`);
    }
  } else if ((state.symbols || []).length > 0) {
    lines.push('#### Symbols');
    for (const s of state.symbols) {
      lines.push(`- ${s.kind} \`${s.name}\` (line ${(s.line || 0) + 1})`);
    }
  }

  if (edges.length > 0) {
    lines.push('#### Routes');
    for (const e of edges.slice(0, 60)) {
      const label = e.label || e.kind || '';
      lines.push(`- ${e.from} -> ${e.to}${label ? ` (${label})` : ''}`);
    }
    if (edges.length > 60) {
      lines.push(`- ... (${edges.length - 60} more routes)`);
    }
  }

  return lines.join('\n');
}

async function resolveTargetDocument(vscodeApi, explicitUri, resolveActiveAorgUri) {
  let uriStr = null;
  if (typeof explicitUri === 'string' && explicitUri.trim()) {
    const trimmed = explicitUri.trim();
    uriStr = trimmed.includes('://') ? trimmed : vscodeApi.Uri.file(trimmed).toString();
  } else {
    uriStr = await resolveActiveAorgUri();
  }
  if (!uriStr) return { uriStr: null, doc: null };

  const existing = (vscodeApi.workspace.textDocuments || []).find(d => d.uri.toString() === uriStr);
  if (existing) return { uriStr, doc: existing };

  try {
    const doc = await vscodeApi.workspace.openTextDocument(vscodeApi.Uri.parse(uriStr));
    return { uriStr: doc.uri.toString(), doc };
  } catch {
    return { uriStr, doc: null };
  }
}

function makeToolResult(vscodeApi, text) {
  if (vscodeApi.LanguageModelToolResult && vscodeApi.LanguageModelTextPart) {
    return new vscodeApi.LanguageModelToolResult([new vscodeApi.LanguageModelTextPart(text)]);
  }
  return { content: [{ value: text }] };
}

function registerCopilotIntegration(context, deps) {
  const vscodeApi = deps.vscode || require('vscode');
  const { inspectUri, getDocState, resolveActiveAorgUri, output } = deps;
  const copilotCfg = vscodeApi.workspace?.getConfiguration?.('aorg.copilot');
  if (copilotCfg && !copilotCfg.get('enabled', true)) return;

  const extensionPath = context?.extensionPath || __dirname;

  // 1. Command to jump from a failing verify block / SMT proof straight into @aorg /fix
  if (vscodeApi.commands?.registerCommand) {
    context.subscriptions.push(
      vscodeApi.commands.registerCommand('aorg.fixWithCopilot', async (uriArg, propertyName) => {
        const prompt = propertyName
          ? `@aorg /fix Fix the failing verification or proof for ${propertyName}`
          : '@aorg /fix';
        try {
          await vscodeApi.commands.executeCommand('workbench.action.chat.open', { query: prompt });
        } catch (err) {
          output?.appendLine?.(`Failed to open Copilot Chat: ${err.message}`);
          vscodeApi.window?.showInformationMessage?.('Open Copilot Chat and run `@aorg /fix`.');
        }
      })
    );
  }

  // 2. Language Model Tools (available automatically in Copilot Agent mode & #tool references)
  if (vscodeApi.lm && typeof vscodeApi.lm.registerTool === 'function') {
    context.subscriptions.push(
      vscodeApi.lm.registerTool(TOOL_NAMES.authoringSkill, {
        async invoke() {
          const skill = loadAuthoringSkill(vscodeApi, extensionPath);
          return makeToolResult(vscodeApi, skill);
        }
      }),
      vscodeApi.lm.registerTool(TOOL_NAMES.verifySpec, {
        async invoke(options) {
          const input = options?.input || {};
          const runModelCheck = input.runModelCheck !== false;
          const { uriStr } = await resolveTargetDocument(vscodeApi, input.uri, resolveActiveAorgUri);
          if (!uriStr) {
            return makeToolResult(vscodeApi, 'No .aorg file is open and no `uri` was provided.');
          }
          const state = await inspectUri(uriStr, runModelCheck);
          return makeToolResult(vscodeApi, formatVerificationReport(state));
        }
      }),
      vscodeApi.lm.registerTool(TOOL_NAMES.getTopology, {
        async invoke(options) {
          const input = options?.input || {};
          const { uriStr } = await resolveTargetDocument(vscodeApi, input.uri, resolveActiveAorgUri);
          if (!uriStr) {
            return makeToolResult(vscodeApi, 'No .aorg file is open and no `uri` was provided.');
          }
          const state = getDocState?.(uriStr) || await inspectUri(uriStr, false);
          return makeToolResult(vscodeApi, formatTopologyReport(state));
        }
      })
    );
  }

  // 3. @aorg Chat Participant
  if (vscodeApi.chat && typeof vscodeApi.chat.createChatParticipant === 'function') {
    const participant = vscodeApi.chat.createChatParticipant(PARTICIPANT_ID, async (request, _chatContext, stream, token) => {
      const command = request.command || '';
      const { uriStr, doc } = await resolveTargetDocument(vscodeApi, null, resolveActiveAorgUri);

      if (command === 'verify') {
        if (!uriStr) {
          stream.markdown('Open a `.aorg` file first, then run `@aorg /verify`.');
          return { metadata: { command: 'verify', hasDocument: false } };
        }
        stream.progress?.('Running `aorg` static analysis and formal verification...');
        const state = await inspectUri(uriStr, true);
        stream.markdown(formatVerificationReport(state));
        const failed = (state?.verifications || []).find(v => !v.passed);
        if (failed && typeof stream.button === 'function') {
          stream.button({
            command: 'aorg.debugCounterexample',
            title: `Debug ${failed.name} Counterexample`,
            arguments: [uriStr, failed.name]
          });
        } else if (typeof stream.button === 'function') {
          stream.button({
            command: 'aorg.openVisualDebugger',
            title: 'Open Visual Graph',
            arguments: [uriStr]
          });
        }
        return { metadata: { command: 'verify', passed: !failed && !state?.parseError } };
      }

      if (!request.model || typeof request.model.sendRequest !== 'function') {
        stream.markdown('No Copilot language model is available for this chat request.');
        return { metadata: { command, error: 'no_model' } };
      }

      const skill = loadAuthoringSkill(vscodeApi, extensionPath);
      let state = null;
      if (uriStr && (command === 'fix' || command === 'explain' || !command)) {
        stream.progress?.(command === 'fix' ? 'Inspecting and model-checking active .aorg file...' : 'Reading active .aorg file...');
        state = command === 'fix'
          ? await inspectUri(uriStr, true)
          : (getDocState?.(uriStr) || await inspectUri(uriStr, false));
      }

      const sections = [
        'You are the @aorg assistant for Autonomous Organization Language (.aorg) specifications.',
        'Follow the .aorg authoring skill strictly. Never invent unsupported syntax or bind irreversible tools to agents.',
        '',
        '## .aorg Authoring Skill',
        skill,
      ];

      if (doc) {
        sections.push('', `## Active File (${path.basename(doc.uri.fsPath || doc.uri.toString())})`, '```aorg', doc.getText(), '```');
      }
      if (state) {
        sections.push('', '## Live LSP Inspection & Verification', formatVerificationReport(state));
        sections.push('', formatTopologyReport(state));
      }

      let taskInstruction;
      if (command === 'new') {
        taskInstruction = `Author a complete, formally verifiable .aorg specification for the following request. Include appropriate roles, policies, and a bounded verify block.\n\nRequest: ${request.prompt}`;
      } else if (command === 'fix') {
        taskInstruction = `Diagnose and fix all parse errors, static firewall diagnostics, SMT decision failures, and formal verification counterexamples in the active .aorg file. Reference the permissive guards and counterexample steps when explaining the fix, and provide the corrected .aorg code.\n\nAdditional user guidance: ${request.prompt || '(none)'}`;
      } else if (command === 'explain') {
        taskInstruction = `Explain the active .aorg specification's topology, governance boundaries, and formal verification results (including any counterexample trace) clearly.\n\nQuestion: ${request.prompt || 'Explain this specification.'}`;
      } else {
        taskInstruction = request.prompt || 'How can I help with your .aorg specification?';
      }

      const createUserMsg = vscodeApi.LanguageModelChatMessage?.User
        ? (text) => vscodeApi.LanguageModelChatMessage.User(text)
        : (text) => ({ role: 'user', content: text });

      const messages = [
        createUserMsg(sections.join('\n')),
        createUserMsg(taskInstruction),
      ];

      const response = await request.model.sendRequest(messages, {}, token);
      for await (const fragment of response.text) {
        stream.markdown(fragment);
      }

      if (uriStr && typeof stream.button === 'function') {
        stream.button({
          command: 'aorg.verifyDocument',
          title: 'Re-run Formal Verification',
          arguments: [uriStr]
        });
      }

      return { metadata: { command: command || 'default', uri: uriStr } };
    });

    if (context?.extensionUri && vscodeApi.Uri?.joinPath) {
      participant.iconPath = vscodeApi.Uri.joinPath(context.extensionUri, 'icon.png');
    }
    context.subscriptions.push(participant);
  }
}

module.exports = {
  PARTICIPANT_ID,
  TOOL_NAMES,
  loadAuthoringSkill,
  formatVerificationReport,
  formatTopologyReport,
  registerCopilotIntegration,
};
