# VS Code Extension for `.aorg`

Zero-dependency VS Code extension for Autonomous Organization Language (`.aorg`) files with syntax highlighting, live formal verification, a two-way visual drag-and-drop designer, and a step-by-step counterexample debugger.

## Local Install (Symlink)

```bash
ln -sfn "$(pwd)/editors/vscode-aorg" "$HOME/.vscode/extensions/auto-org.aorg-1.3.0"
```

Then run **`Developer: Reload Window`** in VS Code (Cmd+Shift+P) and open any `.aorg` file (for example `examples/SimpleSupportDesk/desk.aorg`).

## Features

- **Authoring:** Use declaration snippets such as `actor`, `approval`, `decision`, and `verify`. **Format Document** uses the same formatter as `aorg fmt <file>`; run `aorg fmt <file> --check` in CI to check formatting without writing.
- **Two-Way Visual Drag-and-Drop Designer (`Auto-Org: Open Visual Drag-and-Drop Designer`):**
  - **Node Palette:** Drag onto the canvas (or click) to insert Actors, Agents, Tools (`readonly`/`sandboxed`/`irreversible`), Roles, Judges, Decisions, Memories, and Firewall Policies. Every edit applies an undoable `WorkspaceEdit` (`Cmd/Ctrl+Z`) directly to `.aorg`.
  - **Interactive Canvas & Wiring:** Free-drag nodes (persisted per file), **Auto-Layout**, pan/zoom, drag from any node's right output port (`●`) to another node to auto-wire messages/tools/approvals/firewall rules, and click any edge to inspect or delete the connection.
  - **Editable Node Inspector & `Schemas` Tab:** Edit Agent (`model`, `turns`, `tokens`, attenuated `tools`, prompt), Tool (`effect`, inline edit/add/remove operations), Decision Table rows, Judge questions, Role SLA/timeout, Memory kind/classification, Actor state fields, plus `msg`, `enum`, and `verify` invariants.
- **Step-by-step Counterexample Debugger:** Play, pause, step, and scrub through BFS counterexamples. Each step lights up the active node and message edge on the graph, shows state diffs, evaluated guards, and full actor state snapshots, and highlights the exact `.aorg` handler line in the editor.
- **In-editor Formal Indicators:** CodeLens verification status above `verify` / `decision` / node blocks, inline formal violation and permissive-guard annotations, inlay hints for tool effects / role SLAs / emit targets, and a live status bar badge.
- **GitHub Copilot Integration (`@aorg` + Language Model Tools):**
  - `@aorg /new`, `@aorg /fix`, `@aorg /explain`, and `@aorg /verify` in VS Code Chat, backed by the bundled `.aorg` authoring skill (`aorg-author-skill.md` / workspace `skills/auto-org-author/SKILL.md`) and live `aorg lsp` diagnostics, counterexamples, and permissive guards.
  - Language Model Tools (`aorg_get_authoring_skill`, `aorg_verify_spec`, `aorg_get_topology`) available in Copilot Agent mode and via `#aorgSkill`, `#aorgVerify`, `#aorgTopology`.
  - One-click **`Fix with @aorg`** CodeLens on violated invariants and failed SMT decision proofs.

## Language server and verification diagnostics

With the `aorg` CLI on your `PATH`, the extension starts `aorg lsp` for live parse, static-analysis, and decision-proof diagnostics, plus go-to-definition, hover, outline, completions, and structured inspection (`aorg/inspectDocument`).

When a `.aorg` file is opened or saved, every `verify` block is also model-checked, capped at 20,000 states to stay responsive:

- A violated invariant or temporal property gets an **error** on its declaration and an inline violation badge. Each counterexample step is attached as related information and can be stepped through visually.
- The guards (`require`, `stash_until`, `if`) that let the final step through get an **information** squiggle and inline hint with the concrete values that satisfied them.

| Setting | Default | Purpose |
| :--- | :--- | :--- |
| `aorg.lsp.enabled` | `true` | Start the language server. |
| `aorg.lsp.command` / `aorg.lsp.args` | `aorg` / `["lsp"]` | How to launch it. |
| `aorg.lsp.verifyOnSave` | `true` | Model-check `verify` blocks on open/save. |
| `aorg.editor.codeLens` | `true` | Show verification status and graph links above declarations. |
| `aorg.editor.inlayHints` | `true` | Show inline tool effects, role SLAs, and emit targets. |
| `aorg.editor.formalDecorations` | `true` | Show inline violation/guard badges and active debugger step highlights. |
| `aorg.copilot.enabled` | `true` | Register the `@aorg` Copilot Chat participant and Language Model Tools. |
