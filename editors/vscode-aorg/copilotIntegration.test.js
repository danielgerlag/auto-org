const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const {
  PARTICIPANT_ID,
  TOOL_NAMES,
  loadAuthoringSkill,
  formatVerificationReport,
  formatTopologyReport,
  registerCopilotIntegration,
} = require('./copilotIntegration');

test('package.json declares matching Copilot chat participant and language model tools', () => {
  const pkg = JSON.parse(fs.readFileSync(path.join(__dirname, 'package.json'), 'utf8'));
  const participants = pkg.contributes.chatParticipants || [];
  assert.equal(participants.length, 1);
  assert.equal(participants[0].id, PARTICIPANT_ID);
  assert.equal(participants[0].name, 'aorg');
  assert.deepEqual(
    participants[0].commands.map((c) => c.name),
    ['new', 'fix', 'explain', 'verify']
  );

  const toolNames = (pkg.contributes.languageModelTools || []).map((t) => t.name).sort();
  assert.deepEqual(toolNames, Object.values(TOOL_NAMES).sort());
});

test('loadAuthoringSkill returns bundled skill text with core .aorg grammar', () => {
  const skill = loadAuthoringSkill({ workspace: { workspaceFolders: [] } }, __dirname);
  assert.match(skill, /approval \w+\(/);
  assert.match(skill, /agent \w+\[\w+\]/);
  assert.match(skill, /irreversible tool/);
});

test('formatVerificationReport renders counterexample steps and permissive guards', () => {
  const report = formatVerificationReport({
    orgName: 'BrokenWallet',
    orgVersion: '1.0.0',
    modelChecked: true,
    staticDiagnostics: [],
    decisionProofs: [{ decisionName: 'Route', propertyName: 'Completeness', proved: true, line: 5 }],
    verifications: [{
      name: 'WalletProof',
      line: 20,
      passed: false,
      violatedProperty: 'NonNegativeBalance',
      violatedLine: 25,
      explanation: { summary: 'Balance went negative', bindings: { balance: -10 } },
      trace: [{
        step: 1,
        principal: 'Wallet[W1]',
        action: 'Withdraw',
        line: 14,
        changes: [{ path: 'balance', before: 5, after: -10 }],
        guards: [{ line: 12, passed: true, expression: 'amount > 0', bindings: { amount: 15 } }],
      }],
    }],
  });

  assert.match(report, /BrokenWallet v1\.0\.0/);
  assert.match(report, /NonNegativeBalance/);
  assert.match(report, /Balance went negative/);
  assert.match(report, /balance: 5→-10/);
  assert.match(report, /allowed counterexample/);
});

test('formatTopologyReport groups nodes by kind and lists routes', () => {
  const report = formatTopologyReport({
    orgName: 'SupportDesk',
    orgVersion: '0.1.0',
    topology: {
      nodes: [
        { id: 'A1', name: 'RefundGate', kind: 'actor' },
        { id: 'G1', name: 'SupportAgent', kind: 'agent' },
      ],
      edges: [{ from: 'SupportAgent', to: 'RefundGate', label: 'DraftResolution' }],
    },
  });

  assert.match(report, /SupportDesk v0\.1\.0/);
  assert.match(report, /\*\*actor:\*\* RefundGate/);
  assert.match(report, /\*\*agent:\*\* SupportAgent/);
  assert.match(report, /SupportAgent -> RefundGate \(DraftResolution\)/);
});

test('registerCopilotIntegration wires LM tools and @aorg /verify + /fix handlers', async () => {
  const registeredTools = new Map();
  const registeredCommands = new Map();
  let participantHandler = null;

  const docUri = 'file:///tmp/demo.aorg';
  const mockVscode = {
    Uri: {
      file: (p) => ({ toString: () => `file://${p}`, fsPath: p }),
      parse: (s) => ({ toString: () => s, fsPath: s.replace('file://', '') }),
      joinPath: (base, seg) => ({ toString: () => `${base}/${seg}` }),
    },
    workspace: {
      workspaceFolders: [],
      textDocuments: [{ uri: { toString: () => docUri, fsPath: '/tmp/demo.aorg' }, getText: () => 'org Demo version "1.0.0"' }],
      getConfiguration: () => ({ get: (_k, def) => def }),
    },
    commands: {
      registerCommand: (name, fn) => { registeredCommands.set(name, fn); return { dispose() {} }; },
      executeCommand: async () => {},
    },
    lm: {
      registerTool: (name, tool) => { registeredTools.set(name, tool); return { dispose() {} }; },
    },
    chat: {
      createChatParticipant: (id, handler) => {
        assert.equal(id, PARTICIPANT_ID);
        participantHandler = handler;
        return { dispose() {} };
      },
    },
    LanguageModelToolResult: class { constructor(parts) { this.parts = parts; } },
    LanguageModelTextPart: class { constructor(value) { this.value = value; } },
    LanguageModelChatMessage: { User: (content) => ({ role: 'user', content }) },
  };

  const inspectCalls = [];
  const fakeState = {
    uri: docUri,
    orgName: 'Demo',
    orgVersion: '1.0.0',
    modelChecked: true,
    staticDiagnostics: [],
    decisionProofs: [],
    verifications: [{ name: 'P1', line: 3, passed: true, totalStates: 12, elapsedMs: 4 }],
    topology: { nodes: [{ name: 'Gate', kind: 'actor' }], edges: [] },
  };

  const context = { subscriptions: [], extensionPath: __dirname, extensionUri: 'file:///ext' };
  registerCopilotIntegration(context, {
    vscode: mockVscode,
    inspectUri: async (uri, runMc) => { inspectCalls.push({ uri, runMc }); return fakeState; },
    getDocState: () => null,
    resolveActiveAorgUri: async () => docUri,
  });

  assert.equal(registeredTools.size, 3);
  assert.ok(registeredCommands.has('aorg.fixWithCopilot'));
  assert.ok(participantHandler);

  // Invoke LM tools
  const skillRes = await registeredTools.get(TOOL_NAMES.authoringSkill).invoke({});
  assert.match(skillRes.parts[0].value, /auto-org/);

  const verifyRes = await registeredTools.get(TOOL_NAMES.verifySpec).invoke({ input: {} });
  assert.match(verifyRes.parts[0].value, /verified \(12 states/);
  assert.deepEqual(inspectCalls[0], { uri: docUri, runMc: true });

  const topoRes = await registeredTools.get(TOOL_NAMES.getTopology).invoke({ input: {} });
  assert.match(topoRes.parts[0].value, /\*\*actor:\*\* Gate/);

  // Invoke @aorg /verify
  const chunks = [];
  const buttons = [];
  const stream = {
    markdown: (s) => chunks.push(s),
    progress: () => {},
    button: (b) => buttons.push(b),
  };
  const verifyMeta = await participantHandler({ command: 'verify', prompt: '' }, {}, stream, {});
  assert.equal(verifyMeta.metadata.passed, true);
  assert.match(chunks.join(''), /Demo v1\.0\.0/);
  assert.equal(buttons[0].command, 'aorg.openVisualDebugger');

  // Invoke @aorg /fix and confirm skill + file + live inspection are sent to the model
  const capturedMessages = [];
  const fixChunks = [];
  await participantHandler(
    {
      command: 'fix',
      prompt: 'tighten guard',
      model: {
        sendRequest: async (msgs) => {
          capturedMessages.push(...msgs);
          return { text: (async function* () { yield 'Suggested fix'; })() };
        },
      },
    },
    {},
    { markdown: (s) => fixChunks.push(s), progress: () => {}, button: () => {} },
    {}
  );
  assert.equal(fixChunks.join(''), 'Suggested fix');
  assert.match(capturedMessages[0].content, /## \.aorg Authoring Skill/);
  assert.match(capturedMessages[0].content, /org Demo version "1\.0\.0"/);
  assert.match(capturedMessages[1].content, /tighten guard/);
});

test('registerCopilotIntegration degrades gracefully when chat/lm APIs are unavailable', () => {
  const context = { subscriptions: [], extensionPath: __dirname };
  registerCopilotIntegration(context, {
    vscode: { workspace: { getConfiguration: () => ({ get: (_k, d) => d }) } },
    inspectUri: async () => null,
    getDocState: () => null,
    resolveActiveAorgUri: async () => null,
  });
  assert.equal(context.subscriptions.length, 0);
});
