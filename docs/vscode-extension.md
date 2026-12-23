---
title: VS Code Extension
description: Syntax highlighting, live formal verification, interactive topology graph, and step-by-step counterexample debugging for .aorg files in Visual Studio Code.
---

# VS Code Extension

The **Autonomous Organization Language (.aorg)** extension adds syntax highlighting, live verification, an interactive topology graph, and a visual debugger to Visual Studio Code.

Using another editor? Go straight to [Language Basics](/language-tutorial). The CLI is all you need for the tutorial.

## Installation

1. [Install the `aorg` CLI](/installing#aorg-cli) for live verification and language features.
2. Open [Autonomous Organization Language (.aorg) on the Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=auto-org.aorg) and select **Install**. Or search for `@id:auto-org.aorg` in the VS Code **Extensions** view.
3. Open a `.aorg` file. If VS Code can't find `aorg`, set `aorg.lsp.command` to the full path of the executable.

To install the same extension from a terminal, run:

```sh
code --install-extension auto-org.aorg
```

### Install from source for development

If you're developing the extension on macOS or Linux, run this from the repository root instead of installing from the Marketplace:

```sh
ln -sfn "$(pwd)/editors/vscode-aorg" "$HOME/.vscode/extensions/auto-org.aorg"
```

Run **Developer: Reload Window** from the Command Palette, then open a `.aorg` file.

## Visual Drag-and-Drop Designer and Node Inspector

Click the **graph icon** in the editor title bar (or run **Auto-Org: Open Visual Drag-and-Drop Designer** / **Auto-Org: Open Visual Designer & Formal Debugger**) to open the side-by-side two-way designer. `.aorg` text remains the single source of truth — every visual action applies a clean, undoable `WorkspaceEdit` (`Cmd/Ctrl+Z`) and immediately re-runs live LSP verification:

- **Node Palette:** Drag onto the canvas (or click) to insert **Actor**, **Agent**, **Tool** (`readonly`, `sandboxed`, `irreversible`), **Human Role**, **Judge**, **Decision Table**, **Memory**, and **Firewall Policy** declarations.
- **Interactive Canvas & Drag-to-Connect Wiring:** Free-drag nodes (custom positions persist per file) or click **Auto-Layout** to snap back to swimlanes. Drag from a node's right output port (`●`) to another node to auto-wire messages (`msg`/`emits`/`on`), tool calls (`call`/`tools`), approvals (`approval`/`on`), escalations (`escalates`), memory groups, or firewall `deny` rules. Click any edge to inspect or delete the connection.
- **Editable Node Inspector & `Schemas` Tab:** Edit Agents (`model`, `turns`, `tokens`, attenuated `tools`, directive prompt), Tools (`effect` + inline add/edit/remove operations), Decision Table rule rows, Judge questions, Roles (`sla`, `timeout`), Memories, and Actor state fields — or use the **Schemas** tab to manage `msg` schemas, `enum`s, and `verify` invariants.

![Verified ApprovalGateFlow topology graph and PayoutGate Node Inspector in VS Code](/screenshots/vscode-verified-graph.png)

## Step-by-Step Counterexample Debugger

When a `verify` block fails model checking (capped at 20,000 states in the editor to stay responsive), the extension highlights the violated invariant inline, flags the culprit actor with a red `!` badge on the graph, and attaches a **Debug Counterexample** CodeLens directly above the `verify` block.

In the **Counterexample Stepper**, use **Play**, **Pause**, **Prev**, **Next**, or the step slider to walk through every state transition from initialization to the violation:

- The active node glows amber (`STEP`) and the dispatched or consumed message route animates across the graph.
- The **State Changes** panel shows exact before/after diffs (`∅ -> ...`, `false -> true`), **Guards** lists every evaluated `require`, `stash_until`, and `if` condition with concrete bindings, and **Full State Snapshot** exposes actor instances and mailbox state.
- As you step, VS Code highlights and scrolls to the exact `.aorg` handler line with an inline state-diff summary.

![Counterexample Stepper debugging BrokenWallet NonNegativeBalance violation in VS Code](/screenshots/vscode-counterexample-debugger.png)

## Static Firewall Diagnostics

Before model checking runs, `aorg lsp` enforces the static governance firewall (`AORG001`–`AORG007`) and decision-table SMT completeness proofs on every edit.

If an agent binds a denied irreversible tool or violates a `policy` rule, the violating node turns red on the graph with a `!` badge and the **Static Firewall** drawer lists the rule code, source line, and message. Clicking any diagnostic jumps directly to that line in the editor.

![Static firewall error AORG001 highlighting RogueAgent binding WireApi in VS Code](/screenshots/vscode-static-firewall.png)

## Large Multi-Domain Topologies and SMT Proofs

Larger specifications with multiple domains, judges, decision tables, actors, agents, roles, tools, and shared memories render in one scrollable, zoomable canvas alongside their live **Decision SMT Proofs** (`UniversalCompleteness`, `MutualExclusion`, and determinism checks).

![Multi-domain CommercePlatform topology graph and SMT decision proofs in VS Code](/screenshots/vscode-multi-domain-graph.png)

## Formatting and snippets

Use **Format Document** for `.aorg` files. The editor and `aorg fmt <file>` use the same formatter. Run `aorg fmt <file> --check` in CI to detect formatting changes without rewriting the file. Declaration snippets include `actor`, `approval`, `decision`, and `verify`.

## In-Editor Formal Indicators

Even without opening the side-by-side graph, the extension surfaces formal metadata inline while you edit `.aorg` files:

- **CodeLens:** Verification summaries above every `verify` block (`Verified (N states, X ms)` or `Violated: <Prop> - Debug Counterexample`), SMT proof badges above `decision` tables, and `Show in Graph` links above `actor`, `agent`, `role`, `tool`, and `judge` declarations.
- **Inlay hints:** Inline badges showing tool effects (`irreversible`, `readonly`) on `call Tool.op(...)`, role SLAs and timeout actions on `assign`, and target kinds (`(actor)`, `(agent)`) on `emit`.
- **Formal line decorations:** Subtle red highlights with end-of-line counterexample values on violated invariants, amber hints on guards that let a counterexample through, and a blue step highlight while stepping through a trace.
- **Status bar badge:** Shows live formal status (`aorg: Verified (N)` or `aorg: N formal issues`) and opens the Visual Debugger on click.

## GitHub Copilot Integration (`@aorg`)

On VS Code `1.95+` with GitHub Copilot, the extension registers both a **`@aorg` Chat Participant** and **Language Model Tools** backed by the bundled `.aorg` authoring skill (`aorg-author-skill.md`, or workspace `skills/auto-org-author/SKILL.md` when present) and live `aorg lsp` inspection:

- **Chat Participant (`@aorg`):**
  - `@aorg /new <description>` — Author a new `.aorg` specification using the bundled authoring skill.
  - `@aorg /fix` — Pull live parse errors, static firewall diagnostics, SMT failures, counterexample steps, and permissive guards from `aorg lsp` to fix the active spec.
  - `@aorg /explain` — Explain the active spec's topology, governance policies, or why a counterexample violates an invariant.
  - `@aorg /verify` — Run formal verification on the active file and show a report with a button to open the Visual Debugger.
- **Language Model Tools (Copilot Agent mode & `#` references):**
  - `aorg_get_authoring_skill` (`#aorgSkill`) — Returns the `.aorg` grammar, rules, and pitfalls.
  - `aorg_verify_spec` (`#aorgVerify`) — Runs static analysis, SMT proofs, and bounded BFS model checking via `aorg lsp`.
  - `aorg_get_topology` (`#aorgTopology`) — Returns the parsed org nodes and message routes.
- **CodeLens handoff:** Violated `verify` blocks and failed SMT `decision` proofs show a **`Fix with @aorg`** CodeLens that opens Copilot Chat pre-filled with `@aorg /fix`.

## Commands and Settings

| Command | Purpose |
| :--- | :--- |
| `Auto-Org: Open Visual Designer & Formal Debugger` | Open the side-by-side two-way visual designer and formal debugger panel. |
| `Auto-Org: Open Visual Drag-and-Drop Designer` | Open the visual drag-and-drop designer panel for the active `.aorg` file. |
| `Auto-Org: Verify Current Specification` | Re-run static analysis, SMT decision proofs, and BFS model checking on the active file. |
| `Auto-Org: Debug Counterexample` | Jump directly into the counterexample stepper for a failing `verify` block. |
| `Auto-Org: Show Node in Graph` | Open the graph focused on a specific actor, agent, role, tool, or decision. |
| `Auto-Org: Clear Debugger Trace Highlight` | Remove the active step decoration from the editor. |
| `Auto-Org: Fix Specification with @aorg Copilot` | Open Copilot Chat pre-filled with `@aorg /fix` for the active file or violated property. |

| Setting | Default | Purpose |
| :--- | :--- | :--- |
| `aorg.lsp.enabled` | `true` | Enable the `aorg lsp` language server. |
| `aorg.lsp.command` | `"aorg"` | Path or binary name for the `aorg` CLI. |
| `aorg.lsp.args` | `["lsp"]` | Arguments passed to `aorg.lsp.command`. |
| `aorg.lsp.verifyOnSave` | `true` | Run bounded BFS model checking when opening or saving `.aorg` files. |
| `aorg.editor.codeLens` | `true` | Show CodeLens verification status and graph jump links. |
| `aorg.editor.inlayHints` | `true` | Show inline tool effects, role SLAs, and emit target kinds. |
| `aorg.editor.formalDecorations` | `true` | Show inline violation, guard, and active debugger step highlights. |
| `aorg.copilot.enabled` | `true` | Register the `@aorg` Copilot Chat participant and Language Model Tools. |

## Related Docs

- [Verification Walkthrough](/verification-walkthrough)
- [CLI & Authoring Skills](/cli)
- [Language Basics](/language-tutorial)
