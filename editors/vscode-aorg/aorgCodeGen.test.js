const test = require('node:test');
const assert = require('node:assert/strict');

const {
  sanitizeIdentifier,
  nextUniqueName,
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

const BASE_SPEC = `org DemoOrg version "0.1.0"

msg Start(id: Id)

actor GateActor[id: Id] {
  state {
    done = false
  }
}

policy Safety {
  deny agent(*) -> tool(PayApi)
}
`;

test('sanitizeIdentifier and nextUniqueName produce valid non-colliding identifiers', () => {
  assert.equal(sanitizeIdentifier('my cool-agent 1'), 'MyCoolAgent1');
  assert.equal(nextUniqueName(BASE_SPEC, 'GateActor'), 'GateActor2');
  assert.equal(nextUniqueName(BASE_SPEC, 'FreshAgent'), 'FreshAgent');
});

test('insertDeclaration inserts nodes before policy/verify blocks', () => {
  const r1 = insertDeclaration(BASE_SPEC, 'agent', { name: 'TriageAgent', model: 'fast-llm', turns: 6 });
  assert.equal(r1.name, 'TriageAgent');
  assert.match(r1.source, /agent TriageAgent \{/);
  assert.match(r1.source, /model "fast-llm" turns 6/);
  assert.ok(r1.source.indexOf('agent TriageAgent') < r1.source.indexOf('policy Safety'));

  const r2 = insertDeclaration(r1.source, 'tool-irreversible', { name: 'PayApi' });
  assert.match(r2.source, /irreversible tool PayApi \{/);
  const r2b = insertDeclaration(r2.source, 'tool-irreversible', { name: 'PayApi' });
  assert.match(r2b.source, /irreversible tool PayApi2 \{/);

  const r3 = insertDeclaration(r2.source, 'role', { name: 'Approver', sla: '2h' });
  assert.match(r3.source, /role Approver sla 2h timeout expire/);
});

test('connectNodes wires agent->actor, agent->tool, agent->role, and actor->role', () => {
  let src = insertDeclaration(BASE_SPEC, 'agent', { name: 'ScannerAgent' }).source;
  src = insertDeclaration(src, 'tool', { name: 'RepoTool' }).source;
  src = insertDeclaration(src, 'role', { name: 'Lead' }).source;

  // Agent -> Actor
  src = connectNodes(src, {
    sourceId: 'ScannerAgent',
    sourceKind: 'agent',
    targetId: 'GateActor',
    targetKind: 'actor',
    msgName: 'ScanFinding',
  }).source;
  assert.match(src, /msg ScanFinding\(id: Id, payload: Str\)/);
  assert.match(src, /emits ScanFinding -> GateActor/);
  assert.match(src, /on m: ScanFinding from ScannerAgent \{/);

  // Agent -> Tool
  src = connectNodes(src, {
    sourceId: 'ScannerAgent',
    sourceKind: 'agent',
    targetId: 'RepoTool',
    targetKind: 'tool',
  }).source;
  assert.match(src, /tools RepoTool/);

  // Agent -> Role
  src = connectNodes(src, {
    sourceId: 'ScannerAgent',
    sourceKind: 'agent',
    targetId: 'Lead',
    targetKind: 'role',
  }).source;
  assert.match(src, /escalates Lead/);

  // Actor -> Role
  src = connectNodes(src, {
    sourceId: 'GateActor',
    sourceKind: 'actor',
    targetId: 'Lead',
    targetKind: 'role',
    msgName: 'ApproveAction',
  }).source;
  // Actor -> Tool (readonly binds return value; irreversible uses fire-and-forget outbox call)
  src = insertDeclaration(src, 'tool-irreversible', { name: 'BankApi', opName: 'transfer' }).source;
  src = updateNodeProperties(src, 'RepoTool', 'tool', { operations: ['list_files() -> Str', 'read_file(path: Str) -> Str'] }).source;
  src = connectNodes(src, {
    sourceId: 'GateActor',
    sourceKind: 'actor',
    targetId: 'RepoTool',
    targetKind: 'tool',
  }).source;
  assert.match(src, /let tool_res = call RepoTool\.list_files\(\)/);

  src = connectNodes(src, {
    sourceId: 'GateActor',
    sourceKind: 'actor',
    targetId: 'BankApi',
    targetKind: 'tool',
  }).source;
  assert.match(src, /^\s+call BankApi\.transfer\(""\)/m);
  assert.doesNotMatch(src, /let \w+ = call BankApi\.transfer/);

  // Removing a tool operation works cleanly via operations array
  src = updateNodeProperties(src, 'RepoTool', 'tool', { operations: ['read_file(path: Str) -> Str'] }).source;
  const repoProps = extractNodeProperties(src, 'RepoTool', 'tool');
  assert.deepEqual(repoProps.operations, ['read_file(path: Str) -> Str']);

  // Actor -> External
  src = connectNodes(src, {
    sourceId: 'GateActor',
    sourceKind: 'actor',
    targetId: 'External',
    targetKind: 'external',
    msgName: 'GateDone',
  }).source;
  assert.match(src, /emit GateDone\(id\) -> External/);
});

test('extractNodeProperties and updateNodeProperties round-trip agent, tool, role, and actor edits', () => {
  let src = insertDeclaration(BASE_SPEC, 'agent', { name: 'AuditAgent', model: 'kimi', turns: 8 }).source;
  src = insertDeclaration(src, 'tool', { name: 'CodeTool', effect: 'readonly' }).source;
  src = insertDeclaration(src, 'role', { name: 'SecLead', sla: '4h' }).source;

  const agProps = extractNodeProperties(src, 'AuditAgent', 'agent');
  assert.equal(agProps.model, 'kimi');
  assert.equal(agProps.turns, 8);

  src = updateNodeProperties(src, 'AuditAgent', 'agent', { model: 'deepseek', turns: 12, prompt: 'Audit carefully.' }).source;
  const agAfter = extractNodeProperties(src, 'AuditAgent', 'agent');
  assert.equal(agAfter.model, 'deepseek');
  assert.equal(agAfter.turns, 12);
  assert.equal(agAfter.prompt, 'Audit carefully.');

  src = updateNodeProperties(src, 'CodeTool', 'tool', { effect: 'sandboxed', addOperation: 'search(q: Str) -> Str' }).source;
  const toolAfter = extractNodeProperties(src, 'CodeTool', 'tool');
  assert.equal(toolAfter.effect, 'sandboxed');
  assert.ok(toolAfter.operations.some((op) => op.includes('search(q: Str) -> Str')));

  src = updateNodeProperties(src, 'SecLead', 'role', { sla: '1h', timeout: 'escalate' }).source;
  const roleAfter = extractNodeProperties(src, 'SecLead', 'role');
  assert.equal(roleAfter.sla, '1h');
  assert.equal(roleAfter.timeout, 'escalate');

  src = updateNodeProperties(src, 'GateActor', 'actor', { addStateField: 'count = 0' }).source;
  assert.match(src, /count = 0/);
});

test('deleteNodeDeclaration cleanly removes braced and single-line declarations', () => {
  let src = insertDeclaration(BASE_SPEC, 'agent', { name: 'TempAgent' }).source;
  src = insertDeclaration(src, 'role', { name: 'TempRole' }).source;

  src = deleteNodeDeclaration(src, 'TempAgent', 'agent').source;
  assert.doesNotMatch(src, /agent TempAgent/);
  assert.match(src, /actor GateActor/);

  src = deleteNodeDeclaration(src, 'TempRole', 'role').source;
  assert.doesNotMatch(src, /role TempRole/);
});

test('decision table, judge questions, edge disconnect, and schema/invariant builders work end-to-end', () => {
  let src = insertDeclaration(BASE_SPEC, 'decision', { name: 'RiskRoute' }).source;
  src = insertDeclaration(src, 'judge', { name: 'ScreenMsg' }).source;
  src = insertDeclaration(src, 'agent', { name: 'BotAgent' }).source;
  src = insertDeclaration(src, 'tool', { name: 'DocsTool' }).source;
  src = connectNodes(src, { sourceId: 'BotAgent', sourceKind: 'agent', targetId: 'DocsTool', targetKind: 'tool' }).source;

  // Edit decision table rows
  src = updateNodeProperties(src, 'RiskRoute', 'decision', {
    rows: [
      { cond: 'score >= 80', result: '"Block"' },
      { cond: 'else', result: '"Allow"' },
    ],
  }).source;
  const decProps = extractNodeProperties(src, 'RiskRoute', 'decision');
  assert.equal(decProps.rows.length, 2);
  assert.equal(decProps.rows[0].result, '"Block"');

  // Edit judge tier + add question
  src = updateNodeProperties(src, 'ScreenMsg', 'judge', {
    decisionTier: 'ultra-judge',
    addQuestionName: 'pii_leak',
    addQuestionPrompt: 'Contains sensitive PII',
  }).source;
  const jProps = extractNodeProperties(src, 'ScreenMsg', 'judge');
  assert.equal(jProps.decisionTier, 'ultra-judge');
  assert.ok(jProps.questions.some((q) => q.name === 'pii_leak'));

  // Attenuate agent tools + set max_tokens
  src = updateNodeProperties(src, 'BotAgent', 'agent', {
    maxTokens: 50000,
    toolsSpec: 'DocsTool(inspect)',
  }).source;
  const agProps = extractNodeProperties(src, 'BotAgent', 'agent');
  assert.equal(agProps.maxTokens, 50000);
  assert.equal(agProps.toolsSpec, 'DocsTool(inspect)');

  // Disconnect agent -> tool edge
  src = disconnectEdge(src, { sourceId: 'BotAgent', sourceKind: 'agent', targetId: 'DocsTool', targetKind: 'tool' }).source;
  assert.doesNotMatch(src, /tools DocsTool/);

  // Schemas & verify invariant builder
  src = upsertMessageSchema(src, 'Start', 'id: Id, amount: Int').source;
  src = insertEnumDecl(src, 'Risk', 'Low, High').source;
  src = addInvariantToVerify(src, {
    verifyName: 'DemoProofs',
    actorName: 'GateActor',
    invariantName: 'AlwaysSafe',
    invariantExpr: 'done || !done',
  }).source;

  const schemas = extractDocumentSchemas(src);
  assert.ok(schemas.messages.some((m) => m.name === 'Start' && m.fields.includes('amount: Int')));
  assert.ok(schemas.enums.some((e) => e.name === 'Risk'));
  assert.ok(schemas.verifications.some((v) => v.name === 'DemoProofs' && v.invariants.includes('AlwaysSafe')));
});

test('regression: actor->agent emits in source, empty tool rejects cleanly, and disconnectEdge targets exact op', () => {
  let src = insertDeclaration(BASE_SPEC, 'agent', { name: 'HelperAgent' }).source;
  src = insertDeclaration(src, 'tool', { name: 'EmptyTool' }).source;

  // Connecting actor -> empty tool gives actionable error instead of bogus `.invoke`
  assert.throws(
    () => connectNodes(src, { sourceId: 'GateActor', sourceKind: 'actor', targetId: 'EmptyTool', targetKind: 'tool' }),
    /has no operations yet/
  );

  // Connecting actor -> agent inserts both `emit ... -> HelperAgent` in actor AND `receives` in agent
  src = connectNodes(src, {
    sourceId: 'GateActor',
    sourceKind: 'actor',
    targetId: 'HelperAgent',
    targetKind: 'agent',
    msgName: 'AssignWork',
  }).source;
  assert.match(src, /emit AssignWork\(id, ""\) -> HelperAgent/);
  assert.match(src, /receives AssignWork/);

  // Disconnecting one tool op preserves other calls to the same tool
  src = updateNodeProperties(src, 'EmptyTool', 'tool', { operations: ['check() -> Str', 'fetch() -> Str'] }).source;
  src = connectNodes(src, { sourceId: 'GateActor', sourceKind: 'actor', targetId: 'EmptyTool', targetKind: 'tool' }).source;
  src = src.replace('let tool_res = call EmptyTool.check()', 'let r1 = call EmptyTool.check()\n    let r2 = call EmptyTool.fetch()');
  src = disconnectEdge(src, { sourceId: 'GateActor', sourceKind: 'actor', targetId: 'EmptyTool', targetKind: 'tool', label: 'check' }).source;
  assert.doesNotMatch(src, /EmptyTool\.check/);
  assert.match(src, /EmptyTool\.fetch/);
});
