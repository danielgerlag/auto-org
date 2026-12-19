export function el(tag, className, ...children) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  node.append(...children.filter(child => child != null));
  return node;
}

export function button(label, action, className = '') {
  const node = el('button', className, label);
  node.type = 'button';
  node.onclick = action;
  return node;
}

export function metric(label, value, detail) {
  return el('div', 'metric', el('span', 'muted', label), el('strong', '', value ?? '—'),
    detail == null ? null : el('small', 'muted', detail));
}

export function countLabel(count, noun) {
  return `${count} ${noun}${count === 1 ? '' : 's'}`;
}

export function json(value) {
  return el('pre', '', JSON.stringify(value, null, 2));
}

export function table(headers, rows) {
  return el('div', 'table-wrap', el('table', '',
    el('thead', '', el('tr', '', ...headers.map(title => el('th', '', title)))),
    el('tbody', '', ...rows.map(row => el('tr', '', ...row.map(cell => el('td', '', cell ?? '—')))))));
}

const aorgKeywords = new Set([
  'org', 'version', 'domain', 'from', 'exports', 'imports', 'assume', 'assumes', 'guarantee', 'guarantees',
  'lib', 'import', 'as', 'msg', 'enum', 'role', 'sla', 'tool', 'effect', 'cost_usd', 'extern', 'ensures',
  'pure', 'readonly', 'sandboxed', 'irreversible', 'memory', 'group', 'classification', 'decision', 'by',
  'first', 'unique', 'collect', 'utility', 'protocol', 'when', 'judge', 'model', 'turns', 'tokens',
  'decision_tier', 'questions', 'noul', 'agent', 'private_memory', 'skills', 'tools', 'skill',
  'decisions', 'receives', 'emits', 'escalates', 'actor', 'stateless', 'reentrant', 'state', 'on',
  'action', 'do', 'match', 'timer', 'reminder', 'cancel', 'after', 'every', 'stash_until', 'escalate',
  'require', 'let', 'if', 'else', 'call', 'emit', 'append', 'curate', 'assign', 'task', 'approval', 'prompt',
  'response', 'optional', 'authorizes', 'timeout', 'expire', 'on_hash', 'for', 'input', 'at_most_once',
  'policy', 'deny', 'budget', 'world', 'verify', 'bounds', 'invariant', 'whenever', 'forall', 'implies',
  'temporal', 'eventually', 'decreases', 'under', 'fair_delivery', 'conservation', 'same', 'key',
  'exists', 'in', 'true', 'false', 'tunable', 'actors', 'agents', 'assurance', 'migration', 'learn',
]);
const aorgTypes = new Set(['Id', 'Str', 'Int', 'Float', 'Bool', 'Hash', 'Role', 'Set', 'List', 'Map', 'Judgment', 'External']);
const tlaKeywords = new Set([
  'MODULE', 'EXTENDS', 'CONSTANTS', 'CONSTANT', 'VARIABLES', 'VARIABLE', 'ASSUME', 'THEOREM', 'LEMMA',
  'PROPOSITION', 'COROLLARY', 'PROOF', 'QED', 'BY', 'DEF', 'DEFS', 'OBVIOUS', 'OMITTED', 'LOCAL',
  'INSTANCE', 'WITH', 'LET', 'IN', 'IF', 'THEN', 'ELSE', 'CASE', 'OTHER', 'CHOOSE', 'EXCEPT', 'DOMAIN',
  'SUBSET', 'UNION', 'ENABLED', 'UNCHANGED', 'TRUE', 'FALSE', 'BOOLEAN', 'STRING',
]);

const aorgPattern = /\/\/[^\n]*|\/\*[\s\S]*?\*\/|"""[\s\S]*?"""|"(?:\\.|[^"\\])*"|\b\d+(?:\.\d+)?(?:ms|[smhd])?\b|\b[A-Za-z_]\w*\b|->|=>|==|!=|>=|<=|&&|\|\||\.\./g;
const tlaPattern = /\\\*[^\n]*|\(\*[\s\S]*?\*\)|^-{4,}\s*MODULE\s+[A-Za-z_]\w*\s*-{4,}|^={4,}|"(?:\\.|[^"\\])*"|\\(?:in|notin|subseteq|subset|cup|cap|union|intersect|A|E|X|o|div|leq|geq|neq)\b|\b(?:SF_|WF_)[A-Za-z_]\w*\b|\b\d+\b|\b[A-Za-z_]\w*\b|\/\\|\\\/|<=>|\|->|->|=>|~>|==|\/=|\[\]|<>|~|#/gm;

export function tokenizeCode(source, language) {
  if (typeof source !== 'string' || !source) return [];
  const pattern = language === 'tla' ? tlaPattern : aorgPattern;
  pattern.lastIndex = 0;
  const tokens = [];
  let cursor = 0;
  for (const match of source.matchAll(pattern)) {
    const start = match.index;
    if (start > cursor) tokens.push([null, source.slice(cursor, start)]);
    const text = match[0];
    let cls = null;
    if (language === 'tla') {
      if (text.startsWith('\\*') || text.startsWith('(*')) cls = 'hl-comment';
      else if (text.startsWith('----') || text.startsWith('====')) cls = 'hl-heading';
      else if (text.startsWith('"')) cls = 'hl-string';
      else if (/^\d/.test(text)) cls = 'hl-num';
      else if (tlaKeywords.has(text) || text.startsWith('SF_') || text.startsWith('WF_')) cls = 'hl-kw';
      else if (!/^[A-Za-z_]/.test(text) || text.startsWith('\\')) cls = 'hl-op';
    } else {
      if (text.startsWith('//') || text.startsWith('/*')) cls = 'hl-comment';
      else if (text.startsWith('"')) cls = 'hl-string';
      else if (/^\d/.test(text)) cls = 'hl-num';
      else if (aorgKeywords.has(text)) cls = 'hl-kw';
      else if (aorgTypes.has(text)) cls = 'hl-type';
      else if (!/^[A-Za-z_]/.test(text)) cls = 'hl-op';
    }
    tokens.push([cls, text]);
    cursor = start + text.length;
  }
  if (cursor < source.length) tokens.push([null, source.slice(cursor)]);
  return tokens;
}

export function highlightCode(source, language) {
  const pre = el('pre', 'hl-code');
  pre.setAttribute('data-lang', language);
  if (typeof source !== 'string' || source.length > 200_000) {
    pre.textContent = String(source ?? '');
    return pre;
  }
  const code = el('code');
  for (const [cls, text] of tokenizeCode(source, language)) {
    code.append(cls ? el('span', cls, text) : text);
  }
  pre.append(code);
  return pre;
}
