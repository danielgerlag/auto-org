// Pure, zero-dependency `.aorg` code generation and surgical edit engine
// for the VS Code Visual Drag-and-Drop Designer.

'use strict';

function sanitizeIdentifier(raw, fallback = 'Node') {
  const cleaned = String(raw || '')
    .trim()
    .replace(/[^A-Za-z0-9_]+/g, ' ')
    .split(/\s+/)
    .filter(Boolean)
    .map((part) => part[0].toUpperCase() + part.slice(1))
    .join('');
  if (!cleaned) return fallback;
  return /^[A-Za-z_]/.test(cleaned) ? cleaned : fallback + cleaned;
}

function existingDeclarationNames(source) {
  const names = new Set();
  const rx = /\b(?:actor|agent|role|judge|decision|memory|group|policy|verify|msg|approval|enum|extern|tool)\s+([A-Za-z_][A-Za-z0-9_]*)/g;
  let m;
  while ((m = rx.exec(source)) !== null) {
    names.add(m[1]);
  }
  return names;
}

function nextUniqueName(source, base) {
  const clean = sanitizeIdentifier(base, 'Node');
  const used = existingDeclarationNames(source);
  if (!used.has(clean)) return clean;
  let idx = 2;
  while (used.has(`${clean}${idx}`)) idx++;
  return `${clean}${idx}`;
}

function findMatchingBrace(source, openBrace) {
  let depth = 0;
  let inStr = false;
  let inTriple = false;
  let inLineComment = false;
  for (let i = openBrace; i < source.length; i++) {
    const ch = source[i];
    const next = source[i + 1];
    if (inLineComment) {
      if (ch === '\n') inLineComment = false;
      continue;
    }
    if (inTriple) {
      if (ch === '"' && next === '"' && source[i + 2] === '"') {
        inTriple = false;
        i += 2;
      }
      continue;
    }
    if (inStr) {
      if (ch === '\\') { i++; continue; }
      if (ch === '"') inStr = false;
      continue;
    }
    if (ch === '/' && next === '/') {
      inLineComment = true;
      i++;
      continue;
    }
    if (ch === '"' && next === '"' && source[i + 2] === '"') {
      inTriple = true;
      i += 2;
      continue;
    }
    if (ch === '"') {
      inStr = true;
      continue;
    }
    if (ch === '{') depth++;
    else if (ch === '}') {
      depth--;
      if (depth === 0) return i;
    }
  }
  return -1;
}

/**
 * Finds the character range `{ start, openBrace, closeBrace }` of a braced top-level
 * declaration such as `actor Foo[id: Id] { ... }` or `agent Bar { ... }`.
 */
function findBracedBlock(source, keywordPattern, name) {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const rx = new RegExp(`(^|\\n)([ \\t]*(?:${keywordPattern})\\s+${escaped}\\b[^\\n{]*\\{)`, 'm');
  const m = rx.exec(source);
  if (!m) return null;
  const start = m.index + (m[1] ? m[1].length : 0);
  const openBrace = m.index + m[0].length - 1;
  const closeBrace = findMatchingBrace(source, openBrace);
  return closeBrace >= 0 ? { start, openBrace, closeBrace } : null;
}

function findSingleLineDeclaration(source, keywordPattern, name) {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const rx = new RegExp(`(^|\\n)([ \\t]*(?:${keywordPattern})\\s+${escaped}\\b[^\\n]*)`, 'm');
  const m = rx.exec(source);
  if (!m) return null;
  const start = m.index + (m[1] ? m[1].length : 0);
  const end = m.index + m[0].length;
  return { start, end, line: m[2] };
}

function insertBeforePolicyOrVerify(source, snippet) {
  const normalized = source.endsWith('\n') ? source : source + '\n';
  const anchor = /\n(?=(?:policy|verify)\s+[A-Za-z_])/.exec(normalized);
  if (anchor) {
    const idx = anchor.index + 1;
    return normalized.slice(0, idx) + snippet + '\n' + normalized.slice(idx);
  }
  return normalized + '\n' + snippet;
}

function insertTopMessageDecl(source, declLine) {
  const normalized = source.endsWith('\n') ? source : source + '\n';
  // Insert right after the last `msg ` or `org ` header line.
  const lines = normalized.split('\n');
  let insertAfter = -1;
  for (let i = 0; i < lines.length; i++) {
    const trimmed = lines[i].trim();
    if (trimmed.startsWith('org ') || trimmed.startsWith('msg ')) {
      insertAfter = i;
    }
  }
  if (insertAfter >= 0) {
    lines.splice(insertAfter + 1, 0, declLine);
    return lines.join('\n');
  }
  return declLine + '\n' + normalized;
}

function ensureMessageDecl(source, msgName, fields = 'id: Id, payload: Str') {
  const escaped = msgName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  if (new RegExp(`\\bmsg\\s+${escaped}\\b`).test(source)) return source;
  return insertTopMessageDecl(source, `msg ${msgName}(${fields})`);
}

function ensureApprovalDecl(source, approvalName, promptText = 'Review and approve this request') {
  const escaped = approvalName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  if (new RegExp(`\\bapproval\\s+${escaped}\\b`).test(source)) return source;
  const block = `approval ${approvalName}(id: Id) {\n  prompt "${promptText}"\n  optional reason: Str = ""\n}\n`;
  return insertBeforePolicyOrVerify(source, block);
}

function insertDeclaration(source, kind, options = {}) {
  const k = String(kind || '').toLowerCase();
  const defaults = {
    actor: 'CoordinatorActor',
    agent: 'WorkerAgent',
    tool: 'WorkspaceTool',
    'tool-irreversible': 'ExternalApi',
    role: 'Reviewer',
    judge: 'ScreenInput',
    decision: 'RouteDecision',
    memory: 'SharedMemory',
    policy: 'SafetyPolicy',
  };
  const name = options.name
    ? nextUniqueName(source, options.name)
    : nextUniqueName(source, defaults[k] || 'NewNode');

  let snippet;
  switch (k) {
    case 'actor': {
      const keyName = sanitizeIdentifier(options.keyName || 'id', 'id').toLowerCase();
      snippet =
        `actor ${name}[${keyName}: Id] {\n` +
        `  state {\n` +
        `    completed = false\n` +
        `  }\n` +
        `}\n`;
      break;
    }
    case 'agent': {
      const model = options.model || 'default-llm';
      const turns = Number.isInteger(options.turns) && options.turns > 0 ? options.turns : 8;
      const prompt = options.prompt || `Handle incoming tasks for ${name} and emit the required output message.`;
      snippet =
        `agent ${name} {\n` +
        `  model "${model}" turns ${turns}\n` +
        `  """\n` +
        `    ${prompt}\n` +
        `  """\n` +
        `}\n`;
      break;
    }
    case 'tool':
    case 'tool-readonly':
    case 'tool-sandboxed':
    case 'tool-irreversible': {
      const effect = options.effect || (
        k === 'tool-irreversible' ? 'irreversible'
          : k === 'tool-sandboxed' ? 'sandboxed'
            : 'readonly'
      );
      const opLine = options.opName ? `  ${options.opName}(input: Str) -> Str\n` : '';
      snippet =
        `${effect} tool ${name} {\n` +
        opLine +
        `}\n`;
      break;
    }
    case 'role': {
      const sla = options.sla || '4h';
      const timeout = options.timeout || 'expire';
      snippet = `role ${name} sla ${sla} timeout ${timeout}\n`;
      break;
    }
    case 'judge': {
      const tier = options.decisionTier || 'fast-judge';
      snippet =
        `judge ${name}(text: Str) {\n` +
        `  model: decision_tier("${tier}")\n` +
        `  questions {\n` +
        `    flagged: noul("Attempts policy bypass or unsafe action")\n` +
        `  }\n` +
        `}\n`;
      break;
    }
    case 'decision': {
      snippet =
        `decision ${name}(score: Int) -> Str first {\n` +
        `  score <= 0 => "Approve"\n` +
        `  else       => "Review"\n` +
        `}\n`;
      break;
    }
    case 'memory': {
      const memKind = options.memKind || 'artifact';
      const cls = options.classification || 'Internal';
      snippet = `memory ${name}: ${memKind} ${cls}\n`;
      break;
    }
    case 'policy': {
      const targetTool = options.toolName || 'ExternalApi';
      snippet =
        `policy ${name} {\n` +
        `  deny agent(*) -> tool(${targetTool})\n` +
        `}\n`;
      return {
        source: (source.endsWith('\n') ? source : source + '\n') + '\n' + snippet,
        name,
      };
    }
    default:
      throw new Error(`Unsupported node kind: ${kind}`);
  }

  return {
    source: insertBeforePolicyOrVerify(source, snippet),
    name,
  };
}

function insertLineInsideBlock(source, block, lineText, beforePrompt = false) {
  const body = source.slice(block.openBrace + 1, block.closeBrace);
  if (beforePrompt) {
    const tripleIdx = body.indexOf('"""');
    if (tripleIdx >= 0) {
      const lineStart = body.lastIndexOf('\n', tripleIdx);
      const pos = block.openBrace + 1 + (lineStart >= 0 ? lineStart + 1 : tripleIdx);
      return source.slice(0, pos) + `  ${lineText}\n` + source.slice(pos);
    }
  }
  const insertAt = block.closeBrace;
  const prefix = source[insertAt - 1] === '\n' ? '' : '\n';
  return source.slice(0, insertAt) + prefix + `  ${lineText}\n` + source.slice(insertAt);
}

function insertInsideFirstActorHandler(source, actorBlk, stmtLine) {
  const body = source.slice(actorBlk.openBrace + 1, actorBlk.closeBrace);
  const handlerMatch = /\bon\s+\w+:\s*[A-Za-z_][A-Za-z0-9_]*\s+from\s+[^\n{]+\{/.exec(body);
  if (handlerMatch) {
    const handlerOpen = actorBlk.openBrace + 1 + handlerMatch.index + handlerMatch[0].length - 1;
    const handlerClose = findMatchingBrace(source, handlerOpen);
    if (handlerClose >= 0) {
      const prefix = source[handlerClose - 1] === '\n' ? '' : '\n';
      return source.slice(0, handlerClose) + prefix + `    ${stmtLine}\n  ` + source.slice(handlerClose);
    }
  }
  const newHandler =
    `on ev: WorkEvent from External {\n` +
    `    ${stmtLine}\n` +
    `  }`;
  let next = ensureMessageDecl(source, 'WorkEvent', 'id: Id');
  const freshBlk = findBracedBlock(next, 'actor', source.slice(actorBlk.start, actorBlk.openBrace).match(/\bactor\s+([A-Za-z_][A-Za-z0-9_]*)/)[1]);
  return insertLineInsideBlock(next, freshBlk, newHandler, false);
}

function defaultArgForType(typeStr) {
  const t = String(typeStr || '').trim();
  if (t === 'Int' || t === 'Float') return '0';
  if (t === 'Bool') return 'false';
  return '""';
}

function buildToolCallExpression(source, toolId) {
  const tBlk = findBracedBlock(source, '(?:pure|readonly|sandboxed|irreversible)?\\s*tool', toolId);
  if (!tBlk) throw new Error(`Tool '${toolId}' not found.`);
  const header = source.slice(tBlk.start, tBlk.openBrace);
  const isIrreversible = /\birreversible\s+tool\b/.test(header);
  const body = source.slice(tBlk.openBrace + 1, tBlk.closeBrace);
  const opMatch = /^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)/m.exec(body);
  if (!opMatch) {
    throw new Error(`Tool '${toolId}' has no operations yet. Select '${toolId}' in the Inspector and add an operation first.`);
  }
  const opName = opMatch[1];
  const rawParams = opMatch[2].trim();
  const argVals = rawParams
    ? rawParams.split(',').map((p) => {
        const parts = p.split(':');
        return defaultArgForType(parts[1] || 'Str');
      })
    : [];
  return { isIrreversible, callExpr: `call ${toolId}.${opName}(${argVals.join(', ')})` };
}

function connectNodes(source, { sourceId, sourceKind, targetId, targetKind, msgName }) {
  const sk = String(sourceKind || '').toLowerCase();
  const tk = String(targetKind || '').toLowerCase();
  if (!sourceId || !targetId) throw new Error('Both sourceId and targetId are required.');

  // 1. Agent -> Tool: bind tool inside agent block
  if (sk === 'agent' && tk === 'tool') {
    const blk = findBracedBlock(source, 'agent', sourceId);
    if (!blk) throw new Error(`Agent '${sourceId}' not found.`);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    if (new RegExp(`\\btools\\b[^\\n]*\\b${targetId}\\b`).test(body)) {
      return { source, summary: `${sourceId} already binds ${targetId}` };
    }
    const updated = insertLineInsideBlock(source, blk, `tools ${targetId}`, true);
    return { source: updated, summary: `Bound tool ${targetId} to ${sourceId}` };
  }

  // 1B. Actor -> Tool: insert tool call inside first handler (fire-and-forget for irreversible tools!)
  if (sk === 'actor' && tk === 'tool') {
    const blk = findBracedBlock(source, 'actor', sourceId);
    if (!blk) throw new Error(`Actor '${sourceId}' not found.`);
    const { isIrreversible, callExpr } = buildToolCallExpression(source, targetId);
    const stmt = isIrreversible ? callExpr : `let tool_res = ${callExpr}`;
    const updated = insertInsideFirstActorHandler(source, blk, stmt);
    return { source: updated, summary: `Added ${callExpr} in ${sourceId}` };
  }

  // 1C. Actor -> Judge: insert `let j = judge JudgeName("")` inside first handler
  if (sk === 'actor' && tk === 'judge') {
    const blk = findBracedBlock(source, 'actor', sourceId);
    if (!blk) throw new Error(`Actor '${sourceId}' not found.`);
    const updated = insertInsideFirstActorHandler(source, blk, `let j = judge ${targetId}("")`);
    return { source: updated, summary: `Wired judge ${targetId} into ${sourceId}` };
  }

  // 1D. Actor -> Decision: insert `let route = DecisionName(0)` inside first handler
  if (sk === 'actor' && tk === 'decision') {
    const blk = findBracedBlock(source, 'actor', sourceId);
    if (!blk) throw new Error(`Actor '${sourceId}' not found.`);
    const updated = insertInsideFirstActorHandler(source, blk, `let route = ${targetId}(0)`);
    return { source: updated, summary: `Wired decision ${targetId} into ${sourceId}` };
  }

  // 1E. Actor/Agent -> Memory: create a memory group if needed and bind `memory GroupName`
  if ((sk === 'actor' || sk === 'agent') && tk === 'memory') {
    const groupName = nextUniqueName(source, `${sourceId}Memory`);
    const perms = sk === 'actor' ? 'read | append' : 'read | propose';
    const groupSnippet = `group ${groupName} {\n  ${targetId}: ${perms}\n}\n`;
    let next = insertBeforePolicyOrVerify(source, groupSnippet);
    const blk = findBracedBlock(next, sk, sourceId);
    if (!blk) throw new Error(`${sk} '${sourceId}' not found.`);
    next = insertLineInsideBlock(next, blk, `memory ${groupName}`, sk === 'agent');
    return { source: next, summary: `Bound memory ${targetId} to ${sourceId} via group ${groupName}` };
  }

  // 1F. Actor/Agent -> External: emit message to External
  if ((sk === 'actor' || sk === 'agent') && tk === 'external') {
    const resolvedMsg = sanitizeIdentifier(msgName || `${sourceId}Completed`, 'WorkCompleted');
    let next = ensureMessageDecl(source, resolvedMsg, 'id: Id');
    const blk = findBracedBlock(next, sk, sourceId);
    if (!blk) throw new Error(`${sk} '${sourceId}' not found.`);
    if (sk === 'agent') {
      next = insertLineInsideBlock(next, blk, `emits ${resolvedMsg} -> External`, true);
    } else {
      const header = next.slice(blk.start, blk.openBrace);
      const keyMatch = /\[\s*([A-Za-z_][A-Za-z0-9_]*)\s*:/.exec(header);
      const keyVar = keyMatch ? keyMatch[1] : 'id';
      next = insertInsideFirstActorHandler(next, blk, `emit ${resolvedMsg}(${keyVar}) -> External`);
    }
    return { source: next, summary: `Wired ${sourceId} --(${resolvedMsg})--> External` };
  }

  // 2. Agent -> Role: add `escalates Role`
  if (sk === 'agent' && tk === 'role') {
    const blk = findBracedBlock(source, 'agent', sourceId);
    if (!blk) throw new Error(`Agent '${sourceId}' not found.`);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    if (new RegExp(`\\bescalates\\s+${targetId}\\b`).test(body)) {
      return { source, summary: `${sourceId} already escalates to ${targetId}` };
    }
    const updated = insertLineInsideBlock(source, blk, `escalates ${targetId}`, true);
    return { source: updated, summary: `Wired ${sourceId} escalates -> ${targetId}` };
  }

  // 3. Agent -> Decision: add `decisions DecisionName`
  if (sk === 'agent' && tk === 'decision') {
    const blk = findBracedBlock(source, 'agent', sourceId);
    if (!blk) throw new Error(`Agent '${sourceId}' not found.`);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    if (new RegExp(`\\bdecisions\\b[^\\n]*\\b${targetId}\\b`).test(body)) {
      return { source, summary: `${sourceId} already references decision ${targetId}` };
    }
    const updated = insertLineInsideBlock(source, blk, `decisions ${targetId}`, true);
    return { source: updated, summary: `Bound decision ${targetId} to ${sourceId}` };
  }

  // 4. Actor -> Role: scaffold approval declaration + handler
  if (sk === 'actor' && tk === 'role') {
    const approvalName = sanitizeIdentifier(msgName || `Approve${targetId}`, `Approve${targetId}`);
    let next = ensureApprovalDecl(source, approvalName);
    const blk = findBracedBlock(next, 'actor', sourceId);
    if (!blk) throw new Error(`Actor '${sourceId}' not found.`);
    const body = next.slice(blk.openBrace + 1, blk.closeBrace);
    if (!new RegExp(`\\bon\\s+\\w+:\\s*${approvalName}\\s+from\\s+${targetId}\\b`).test(body)) {
      const handler =
        `\n  on sig: ${approvalName} from ${targetId} {\n` +
        `    if sig.approved {\n` +
        `      completed = true\n` +
        `    }\n` +
        `  }`;
      next = insertLineInsideBlock(next, blk, handler.trimStart(), false);
    }
    return { source: next, summary: `Wired approval ${approvalName} between ${sourceId} and ${targetId}` };
  }

  // 5. Policy -> Tool: add `deny agent(*) -> tool(Target)`
  if (sk === 'policy' && tk === 'tool') {
    const blk = findBracedBlock(source, 'policy', sourceId);
    if (!blk) throw new Error(`Policy '${sourceId}' not found.`);
    const updated = insertLineInsideBlock(source, blk, `deny agent(*) -> tool(${targetId})`, false);
    return { source: updated, summary: `Added firewall rule denying agents access to ${targetId}` };
  }

  // 6. Message routes: Agent/Actor -> Actor/Agent
  if ((sk === 'agent' || sk === 'actor') && (tk === 'actor' || tk === 'agent')) {
    const resolvedMsg = sanitizeIdentifier(
      msgName || `${sourceId}To${targetId}`,
      'WorkEvent'
    );
    let next = ensureMessageDecl(source, resolvedMsg);

    if (sk === 'agent') {
      const srcBlk = findBracedBlock(next, 'agent', sourceId);
      if (!srcBlk) throw new Error(`Agent '${sourceId}' not found.`);
      const srcBody = next.slice(srcBlk.openBrace + 1, srcBlk.closeBrace);
      if (!new RegExp(`\\bemits\\s+${resolvedMsg}\\s*->\\s*${targetId}\\b`).test(srcBody)) {
        next = insertLineInsideBlock(next, srcBlk, `emits ${resolvedMsg} -> ${targetId}`, true);
      }
    } else if (sk === 'actor') {
      const srcBlk = findBracedBlock(next, 'actor', sourceId);
      if (!srcBlk) throw new Error(`Actor '${sourceId}' not found.`);
      const srcBody = next.slice(srcBlk.openBrace + 1, srcBlk.closeBrace);
      if (!new RegExp(`\\bemit\\s+${resolvedMsg}\\([^\\n]*\\)\\s*->\\s*${targetId}\\b`).test(srcBody)) {
        const header = next.slice(srcBlk.start, srcBlk.openBrace);
        const keyMatch = /\[\s*([A-Za-z_][A-Za-z0-9_]*)\s*:/.exec(header);
        const keyVar = keyMatch ? keyMatch[1] : 'id';
        next = insertInsideFirstActorHandler(next, srcBlk, `emit ${resolvedMsg}(${keyVar}, "") -> ${targetId}`);
      }
    }

    if (tk === 'agent') {
      const tgtBlk = findBracedBlock(next, 'agent', targetId);
      if (!tgtBlk) throw new Error(`Agent '${targetId}' not found.`);
      const tgtBody = next.slice(tgtBlk.openBrace + 1, tgtBlk.closeBrace);
      if (!new RegExp(`\\breceives\\b[^\\n]*\\b${resolvedMsg}\\b`).test(tgtBody)) {
        next = insertLineInsideBlock(next, tgtBlk, `receives ${resolvedMsg}`, true);
      }
    } else if (tk === 'actor') {
      const tgtBlk = findBracedBlock(next, 'actor', targetId);
      if (!tgtBlk) throw new Error(`Actor '${targetId}' not found.`);
      const tgtBody = next.slice(tgtBlk.openBrace + 1, tgtBlk.closeBrace);
      if (!new RegExp(`\\bon\\s+\\w+:\\s*${resolvedMsg}\\s+from\\s+${sourceId}\\b`).test(tgtBody)) {
        const handler =
          `on m: ${resolvedMsg} from ${sourceId} {\n` +
          `    // Handle ${resolvedMsg} from ${sourceId}\n` +
          `  }`;
        next = insertLineInsideBlock(next, tgtBlk, handler, false);
      }
    }

    return { source: next, summary: `Connected ${sourceId} --(${resolvedMsg})--> ${targetId}` };
  }

  throw new Error(`Unsupported connection from ${sk} (${sourceId}) to ${tk} (${targetId}).`);
}

function extractNodeProperties(source, nodeId, kind) {
  const k = String(kind || '').toLowerCase();
  if (k === 'agent') {
    const blk = findBracedBlock(source, 'agent', nodeId);
    if (!blk) return null;
    const header = source.slice(blk.start, blk.openBrace);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const mModel = /\bmodel\s+"([^"]*)"(?:\s+turns\s+(\d+))?(?:\s+tokens\s+(\d+))?/.exec(body);
    const mPrompt = /"""([\s\S]*?)"""/.exec(body);
    const mEsc = /\bescalates\s+([A-Za-z_][A-Za-z0-9_]*)/.exec(body);
    const mThread = /\bthread\s+by\s+([A-Za-z_][A-Za-z0-9_]*)/.exec(body) || /\[\s*([A-Za-z_][A-Za-z0-9_]*)\s*\]/.exec(header);
    const toolLines = [];
    const tRx = /^\s*tools\s+(.+)$/gm;
    let tm;
    while ((tm = tRx.exec(body)) !== null) {
      toolLines.push(tm[1].trim());
    }
    return {
      kind: 'agent',
      model: mModel ? mModel[1] : '',
      turns: mModel && mModel[2] ? parseInt(mModel[2], 10) : 8,
      maxTokens: mModel && mModel[3] ? parseInt(mModel[3], 10) : null,
      threadBy: mThread ? mThread[1] : '',
      toolsSpec: toolLines.join(', '),
      prompt: mPrompt ? mPrompt[1].trim() : '',
      escalates: mEsc ? mEsc[1] : '',
    };
  }
  if (k === 'decision') {
    const blk = findBracedBlock(source, 'decision', nodeId);
    if (!blk) return null;
    const header = source.slice(blk.start, blk.openBrace);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const rows = [];
    for (const rawLine of body.split('\n')) {
      const line = rawLine.replace(/\/\/.*$/, '').trim();
      const arrowIdx = line.indexOf('=>');
      if (arrowIdx < 0) continue;
      rows.push({
        cond: line.slice(0, arrowIdx).trim(),
        result: line.slice(arrowIdx + 2).trim(),
      });
    }
    return { kind: 'decision', header: header.trim(), rows };
  }
  if (k === 'judge') {
    const blk = findBracedBlock(source, 'judge', nodeId);
    if (!blk) return null;
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const mTier = /decision_tier\("([^"]*)"\)/.exec(body);
    const questions = [];
    const qRx = /^\s*([A-Za-z_][A-Za-z0-9_]*)\s*:\s*noul\("([^"]*)"\)/gm;
    let qm;
    while ((qm = qRx.exec(body)) !== null) {
      questions.push({ name: qm[1], kind: 'noul', prompt: qm[2] });
    }
    return { kind: 'judge', decisionTier: mTier ? mTier[1] : 'fast-judge', questions };
  }
  if (k === 'tool') {
    const blk = findBracedBlock(source, '(?:pure|readonly|sandboxed|irreversible)?\\s*tool', nodeId);
    if (!blk) return null;
    const header = source.slice(blk.start, blk.openBrace);
    const mEff = /\b(pure|readonly|sandboxed|irreversible)\s+tool\b/.exec(header);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const ops = [];
    const opRx = /^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)\s*->\s*([A-Za-z0-9_<>, ?]+)/gm;
    let om;
    while ((om = opRx.exec(body)) !== null) {
      ops.push(`${om[1]}(${om[2].trim()}) -> ${om[3].trim()}`);
    }
    return {
      kind: 'tool',
      effect: mEff ? mEff[1] : 'readonly',
      operations: ops,
    };
  }
  if (k === 'role') {
    const single = findSingleLineDeclaration(source, 'role', nodeId);
    if (!single) return null;
    const mSla = /\bsla\s+([0-9]+[smhd])/.exec(single.line);
    const mTo = /\btimeout\s+([A-Za-z_][A-Za-z0-9_]*)/.exec(single.line);
    return {
      kind: 'role',
      sla: mSla ? mSla[1] : '4h',
      timeout: mTo ? mTo[1] : 'expire',
    };
  }
  if (k === 'memory') {
    const single = findSingleLineDeclaration(source, 'memory', nodeId);
    if (!single) return null;
    const mMem = /:\s*(kv|semantic|artifact|log)\s+([A-Za-z_][A-Za-z0-9_]*)/.exec(single.line);
    return {
      kind: 'memory',
      memKind: mMem ? mMem[1] : 'artifact',
      classification: mMem ? mMem[2] : 'Internal',
    };
  }
  if (k === 'actor') {
    const blk = findBracedBlock(source, 'actor', nodeId);
    if (!blk) return null;
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const handlers = [];
    const hRx = /\bon\s+\w+:\s*([A-Za-z_][A-Za-z0-9_]*)\s+from\s+([^\n{]+)/g;
    let hm;
    while ((hm = hRx.exec(body)) !== null) {
      handlers.push(`${hm[1]} from ${hm[2].trim()}`);
    }
    return { kind: 'actor', handlers };
  }
  return null;
}

function updateNodeProperties(source, nodeId, kind, patch = {}) {
  const k = String(kind || '').toLowerCase();

  if (k === 'agent') {
    let next = source;
    const blk = findBracedBlock(next, 'agent', nodeId);
    if (!blk) throw new Error(`Agent '${nodeId}' not found.`);
    let body = next.slice(blk.openBrace + 1, blk.closeBrace);

    if (patch.model !== undefined || patch.turns !== undefined || patch.maxTokens !== undefined) {
      const mModel = /\bmodel\s+"([^"]*)"(?:\s+turns\s+(\d+))?(?:\s+tokens\s+(\d+))?/.exec(body);
      const newModel = patch.model !== undefined ? String(patch.model).replace(/"/g, '') : (mModel ? mModel[1] : 'default-llm');
      const newTurns = patch.turns !== undefined ? Math.max(1, parseInt(patch.turns, 10) || 8) : (mModel && mModel[2] ? parseInt(mModel[2], 10) : 8);
      const rawMaxTok = patch.maxTokens !== undefined ? patch.maxTokens : (mModel && mModel[3] ? parseInt(mModel[3], 10) : null);
      const maxTokPart = rawMaxTok && Number(rawMaxTok) > 0 ? ` tokens ${parseInt(rawMaxTok, 10)}` : '';
      const modelLine = `model "${newModel}" turns ${newTurns}${maxTokPart}`;
      if (mModel) {
        body = body.slice(0, mModel.index) + modelLine + body.slice(mModel.index + mModel[0].length);
      } else {
        body = `\n  ${modelLine}` + body;
      }
    }

    if (patch.toolsSpec !== undefined) {
      const cleanedTools = String(patch.toolsSpec).trim();
      body = body.replace(/^[ \t]*tools\s+[^\n]+\n?/gm, '');
      if (cleanedTools) {
        const tripleIdx = body.indexOf('"""');
        if (tripleIdx >= 0) {
          const lineStart = body.lastIndexOf('\n', tripleIdx);
          const pos = lineStart >= 0 ? lineStart + 1 : tripleIdx;
          body = body.slice(0, pos) + `  tools ${cleanedTools}\n` + body.slice(pos);
        } else {
          body = body.trimEnd() + `\n  tools ${cleanedTools}\n`;
        }
      }
    }

    if (patch.prompt !== undefined) {
      const trimmed = String(patch.prompt).trim();
      const indented = trimmed.split('\n').map((l) => `    ${l}`).join('\n');
      const mPrompt = /"""[\s\S]*?"""/.exec(body);
      const replacement = `"""\n${indented}\n  """`;
      if (mPrompt) {
        body = body.slice(0, mPrompt.index) + replacement + body.slice(mPrompt.index + mPrompt[0].length);
      } else {
        body = body.trimEnd() + `\n\n  ${replacement}\n`;
      }
    }

    next = next.slice(0, blk.openBrace + 1) + body + next.slice(blk.closeBrace);
    return { source: next, summary: `Updated agent ${nodeId}` };
  }

  if (k === 'decision' && Array.isArray(patch.rows)) {
    const blk = findBracedBlock(source, 'decision', nodeId);
    if (!blk) throw new Error(`Decision '${nodeId}' not found.`);
    const validRows = patch.rows
      .map((r) => ({ cond: String(r.cond || '').trim(), result: String(r.result || '').trim() }))
      .filter((r) => r.cond && r.result);
    if (!validRows.length) throw new Error('Decision table must have at least one rule row.');
    const formatted = '\n' + validRows.map((r) => `  ${r.cond} => ${r.result}`).join('\n') + '\n';
    const next = source.slice(0, blk.openBrace + 1) + formatted + source.slice(blk.closeBrace);
    return { source: next, summary: `Updated decision table ${nodeId} (${validRows.length} rows)` };
  }

  if (k === 'judge') {
    const blk = findBracedBlock(source, 'judge', nodeId);
    if (!blk) throw new Error(`Judge '${nodeId}' not found.`);
    let body = source.slice(blk.openBrace + 1, blk.closeBrace);
    if (patch.decisionTier !== undefined && String(patch.decisionTier).trim()) {
      const tier = String(patch.decisionTier).trim().replace(/"/g, '');
      if (/decision_tier\("[^"]*"\)/.test(body)) {
        body = body.replace(/decision_tier\("[^"]*"\)/, `decision_tier("${tier}")`);
      }
    }
    if (patch.addQuestionName && patch.addQuestionPrompt) {
      const qName = sanitizeIdentifier(patch.addQuestionName, 'check').toLowerCase();
      const qPrompt = String(patch.addQuestionPrompt).trim().replace(/"/g, '\\"');
      const qBlkMatch = /\bquestions\s*\{/.exec(body);
      if (qBlkMatch) {
        const insertPos = qBlkMatch.index + qBlkMatch[0].length;
        body = body.slice(0, insertPos) + `\n    ${qName}: noul("${qPrompt}")` + body.slice(insertPos);
      }
    }
    const next = source.slice(0, blk.openBrace + 1) + body + source.slice(blk.closeBrace);
    return { source: next, summary: `Updated judge ${nodeId}` };
  }

  if (k === 'tool') {
    let next = source;
    const blk = findBracedBlock(next, '(?:pure|readonly|sandboxed|irreversible)?\\s*tool', nodeId);
    if (!blk) throw new Error(`Tool '${nodeId}' not found.`);

    if (patch.effect && /^(pure|readonly|sandboxed|irreversible)$/.test(patch.effect)) {
      const header = next.slice(blk.start, blk.openBrace);
      const replaced = /\b(?:pure|readonly|sandboxed|irreversible)\s+tool\b/.test(header)
        ? header.replace(/\b(?:pure|readonly|sandboxed|irreversible)\s+tool\b/, `${patch.effect} tool`)
        : header.replace(/\btool\b/, `${patch.effect} tool`);
      next = next.slice(0, blk.start) + replaced + next.slice(blk.openBrace);
    }

    if (Array.isArray(patch.operations)) {
      const freshBlk = findBracedBlock(next, '(?:pure|readonly|sandboxed|irreversible)?\\s*tool', nodeId);
      const oldBody = next.slice(freshBlk.openBrace + 1, freshBlk.closeBrace);
      const preservedLines = oldBody
        .split('\n')
        .map((l) => l.trim())
        .filter((l) => /^cost_usd\s*:/.test(l));
      const normalizedOps = patch.operations
        .map((raw) => String(raw || '').trim())
        .filter(Boolean)
        .map((sig) => (sig.includes('(') ? sig : `${sanitizeIdentifier(sig, 'op').toLowerCase()}(input: Str) -> Str`));
      const allLines = [...preservedLines, ...normalizedOps];
      const bodyStr = allLines.length ? '\n' + allLines.map((l) => `  ${l}`).join('\n') + '\n' : '\n';
      next = next.slice(0, freshBlk.openBrace + 1) + bodyStr + next.slice(freshBlk.closeBrace);
    } else if (patch.addOperation && String(patch.addOperation).trim()) {
      const freshBlk = findBracedBlock(next, '(?:pure|readonly|sandboxed|irreversible)?\\s*tool', nodeId);
      const opSig = String(patch.addOperation).trim();
      const normalizedSig = opSig.includes('(') ? opSig : `${sanitizeIdentifier(opSig, 'op').toLowerCase()}(input: Str) -> Str`;
      next = insertLineInsideBlock(next, freshBlk, normalizedSig, false);
    }

    return { source: next, summary: `Updated tool ${nodeId}` };
  }

  if (k === 'role') {
    const single = findSingleLineDeclaration(source, 'role', nodeId);
    if (!single) throw new Error(`Role '${nodeId}' not found.`);
    let line = single.line;
    if (patch.sla && /^[0-9]+[smhd]$/.test(String(patch.sla).trim())) {
      line = line.replace(/\bsla\s+[0-9]+[smhd]/, `sla ${String(patch.sla).trim()}`);
    }
    if (patch.timeout && /^[A-Za-z_][A-Za-z0-9_]*$/.test(String(patch.timeout).trim())) {
      line = line.replace(/\btimeout\s+[A-Za-z_][A-Za-z0-9_]*/, `timeout ${String(patch.timeout).trim()}`);
    }
    const next = source.slice(0, single.start) + line + source.slice(single.end);
    return { source: next, summary: `Updated role ${nodeId}` };
  }

  if (k === 'memory') {
    const single = findSingleLineDeclaration(source, 'memory', nodeId);
    if (!single) throw new Error(`Memory '${nodeId}' not found.`);
    const mMem = /:\s*(kv|semantic|artifact|log)\s+([A-Za-z_][A-Za-z0-9_]*)/.exec(single.line);
    const newKind = patch.memKind && /^(kv|semantic|artifact|log)$/.test(patch.memKind) ? patch.memKind : (mMem ? mMem[1] : 'artifact');
    const newCls = patch.classification && /^[A-Za-z_][A-Za-z0-9_]*$/.test(patch.classification) ? patch.classification : (mMem ? mMem[2] : 'Internal');
    const line = single.line.replace(/:\s*(?:kv|semantic|artifact|log)\s+[A-Za-z_][A-Za-z0-9_]*/, `: ${newKind} ${newCls}`);
    const next = source.slice(0, single.start) + line + source.slice(single.end);
    return { source: next, summary: `Updated memory ${nodeId}` };
  }

  if (k === 'actor' && patch.addStateField && String(patch.addStateField).trim()) {
    const blk = findBracedBlock(source, 'actor', nodeId);
    if (!blk) throw new Error(`Actor '${nodeId}' not found.`);
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const stateMatch = /\bstate\s*\{/.exec(body);
    const fieldLine = String(patch.addStateField).trim();
    if (stateMatch) {
      const stateOpen = blk.openBrace + 1 + stateMatch.index + stateMatch[0].length;
      const next = source.slice(0, stateOpen) + `\n    ${fieldLine}` + source.slice(stateOpen);
      return { source: next, summary: `Added state field to ${nodeId}` };
    }
    const next = insertLineInsideBlock(source, blk, `state {\n    ${fieldLine}\n  }`, false);
    return { source: next, summary: `Added state block to ${nodeId}` };
  }

  throw new Error(`No supported property updates for ${kind} '${nodeId}'.`);
}

function deleteNodeDeclaration(source, nodeId, kind) {
  const k = String(kind || '').toLowerCase();
  if (k === 'role' || k === 'memory') {
    const single = findSingleLineDeclaration(source, k, nodeId);
    if (!single) throw new Error(`${kind} '${nodeId}' not found.`);
    const endWithNewline = source[single.end] === '\n' ? single.end + 1 : single.end;
    return {
      source: source.slice(0, single.start) + source.slice(endWithNewline),
      summary: `Deleted ${kind} ${nodeId}`,
    };
  }
  const kwPattern = k === 'tool'
    ? '(?:pure|readonly|sandboxed|irreversible)?\\s*tool'
    : k;
  const blk = findBracedBlock(source, kwPattern, nodeId);
  if (!blk) throw new Error(`${kind} '${nodeId}' not found.`);
  let end = blk.closeBrace + 1;
  while (end < source.length && source[end] === '\n' && (end === blk.closeBrace + 1 || source[end - 1] === '\n')) {
    end++;
    if (end - blk.closeBrace > 2) break;
  }
  return {
    source: source.slice(0, blk.start) + source.slice(end),
    summary: `Deleted ${kind} ${nodeId}`,
  };
}

function disconnectEdge(source, { sourceId, sourceKind, targetId, targetKind, label }) {
  const sk = String(sourceKind || '').toLowerCase();
  const tk = String(targetKind || '').toLowerCase();
  const escTarget = String(targetId || '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const escLabel = String(label || '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

  if (sk === 'agent') {
    const blk = findBracedBlock(source, 'agent', sourceId);
    if (!blk) throw new Error(`Agent '${sourceId}' not found.`);
    let body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const before = body;
    if (tk === 'tool') {
      body = body.replace(new RegExp(`^[ \\t]*tools\\s+${escTarget}(?:\\([^)]*\\))?[ \\t]*\\n?`, 'gm'), '');
    } else if (tk === 'role') {
      body = body.replace(new RegExp(`^[ \\t]*escalates\\s+${escTarget}[ \\t]*\\n?`, 'gm'), '');
    } else if (tk === 'decision') {
      body = body.replace(new RegExp(`^[ \\t]*decisions\\s+${escTarget}[ \\t]*\\n?`, 'gm'), '');
    } else {
      const rx = escLabel
        ? new RegExp(`^[ \\t]*emits\\s+${escLabel}\\s*->\\s*${escTarget}[ \\t]*\\n?`, 'gm')
        : new RegExp(`^[ \\t]*emits\\s+[A-Za-z_][A-Za-z0-9_]*\\s*->\\s*${escTarget}[ \\t]*\\n?`, 'gm');
      body = body.replace(rx, '');
    }
    if (body === before) throw new Error(`Could not locate edge ${sourceId} -> ${targetId} in ${sourceId}.`);
    return {
      source: source.slice(0, blk.openBrace + 1) + body + source.slice(blk.closeBrace),
      summary: `Removed connection ${sourceId} -> ${targetId}`,
    };
  }

  if (sk === 'actor') {
    const blk = findBracedBlock(source, 'actor', sourceId);
    if (!blk) throw new Error(`Actor '${sourceId}' not found.`);
    let body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const before = body;
    if (tk === 'tool') {
      const opPattern = escLabel ? `${escLabel}\\s*\\(` : '[^\\n]+';
      body = body.replace(new RegExp(`^[ \\t]*(?:let\\s+\\w+\\s*=\\s*)?call\\s+${escTarget}\\.${opPattern}[^\\n]*\\n?`, 'gm'), '');
    } else {
      const rx = escLabel
        ? new RegExp(`^[ \\t]*emit\\s+${escLabel}\\([^\\n]*\\)\\s*->\\s*${escTarget}[ \\t]*\\n?`, 'gm')
        : new RegExp(`^[ \\t]*emit\\s+[A-Za-z_][A-Za-z0-9_]*\\([^\\n]*\\)\\s*->\\s*${escTarget}[ \\t]*\\n?`, 'gm');
      body = body.replace(rx, '');
    }
    if (body === before) throw new Error(`Could not locate edge ${sourceId} -> ${targetId} in ${sourceId}.`);
    return {
      source: source.slice(0, blk.openBrace + 1) + body + source.slice(blk.closeBrace),
      summary: `Removed connection ${sourceId} -> ${targetId}`,
    };
  }

  if (sk === 'policy' && tk === 'tool') {
    const blk = findBracedBlock(source, 'policy', sourceId);
    if (!blk) throw new Error(`Policy '${sourceId}' not found.`);
    let body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const before = body;
    body = body.replace(new RegExp(`^[ \\t]*deny\\s+[^\\n]*tool\\(${escTarget}\\)[ \\t]*\\n?`, 'gm'), '');
    if (body === before) throw new Error(`Could not locate deny rule for ${targetId} in ${sourceId}.`);
    return {
      source: source.slice(0, blk.openBrace + 1) + body + source.slice(blk.closeBrace),
      summary: `Removed firewall deny rule for ${targetId}`,
    };
  }

  throw new Error(`Deleting edge from ${sk} to ${tk} is not supported visually yet.`);
}

function extractDocumentSchemas(source) {
  const messages = [];
  const msgRx = /^[ \t]*msg\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)/gm;
  let m;
  while ((m = msgRx.exec(source)) !== null) {
    messages.push({ name: m[1], fields: m[2].trim() });
  }

  const enums = [];
  const enumRx = /^[ \t]*enum\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{([^}]*)\}/gm;
  while ((m = enumRx.exec(source)) !== null) {
    enums.push({ name: m[1], members: m[2].trim() });
  }

  const policies = [];
  const polRx = /^[ \t]*policy\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{/gm;
  while ((m = polRx.exec(source)) !== null) {
    const blk = findBracedBlock(source, 'policy', m[1]);
    if (!blk) continue;
    const rules = source.slice(blk.openBrace + 1, blk.closeBrace)
      .split('\n').map((l) => l.trim()).filter((l) => l && !l.startsWith('//'));
    policies.push({ name: m[1], rules });
  }

  const verifications = [];
  const verRx = /^[ \t]*verify\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{/gm;
  while ((m = verRx.exec(source)) !== null) {
    const blk = findBracedBlock(source, 'verify', m[1]);
    if (!blk) continue;
    const body = source.slice(blk.openBrace + 1, blk.closeBrace);
    const invs = [];
    const invRx = /\binvariant\s+([A-Za-z_][A-Za-z0-9_]*)\s*:/g;
    let im;
    while ((im = invRx.exec(body)) !== null) invs.push(im[1]);
    verifications.push({ name: m[1], invariants: invs });
  }

  return { messages, enums, policies, verifications };
}

function upsertMessageSchema(source, name, fields) {
  const cleanName = sanitizeIdentifier(name, 'NewMessage');
  const cleanFields = String(fields || 'id: Id').trim();
  const escaped = cleanName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const rx = new RegExp(`(^[ \\t]*msg\\s+${escaped}\\s*\\()([^)]*)(\\))`, 'm');
  if (rx.test(source)) {
    return {
      source: source.replace(rx, `$1${cleanFields}$3`),
      summary: `Updated msg ${cleanName}(${cleanFields})`,
    };
  }
  return {
    source: insertTopMessageDecl(source, `msg ${cleanName}(${cleanFields})`),
    summary: `Added msg ${cleanName}(${cleanFields})`,
  };
}

function insertEnumDecl(source, name, members) {
  const cleanName = nextUniqueName(source, name || 'Status');
  const cleanMembers = String(members || 'Pending, Approved, Rejected').trim();
  return {
    source: insertTopMessageDecl(source, `enum ${cleanName} { ${cleanMembers} }`),
    summary: `Added enum ${cleanName}`,
  };
}

function addInvariantToVerify(source, { verifyName, actorName, invariantName, invariantExpr }) {
  const cleanInv = sanitizeIdentifier(invariantName || 'SafetyInvariant', 'SafetyInvariant');
  const cleanExpr = String(invariantExpr || 'true').trim();
  const cleanActor = sanitizeIdentifier(actorName || 'GateActor', 'GateActor');

  if (verifyName) {
    const blk = findBracedBlock(source, 'verify', verifyName);
    if (blk) {
      const snippet =
        `\n  for ${cleanActor} {\n` +
        `    invariant ${cleanInv}:\n` +
        `      ${cleanExpr}\n` +
        `  }`;
      return {
        source: insertLineInsideBlock(source, blk, snippet.trimStart(), false),
        summary: `Added invariant ${cleanInv} to verify ${verifyName}`,
      };
    }
  }

  const vName = nextUniqueName(source, verifyName || 'OrgProofs');
  const block =
    `verify ${vName} {\n` +
    `  bounds {\n` +
    `    Id: {"ID-1"}\n` +
    `    max_mailboxes: 4\n` +
    `    max_agent_steps: 2\n` +
    `  }\n\n` +
    `  for ${cleanActor} {\n` +
    `    invariant ${cleanInv}:\n` +
    `      ${cleanExpr}\n` +
    `  }\n` +
    `}\n`;
  return {
    source: (source.endsWith('\n') ? source : source + '\n') + '\n' + block,
    summary: `Created verify ${vName} with invariant ${cleanInv}`,
  };
}

module.exports = {
  sanitizeIdentifier,
  nextUniqueName,
  findBracedBlock,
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
};
