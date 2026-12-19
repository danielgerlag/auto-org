---
title: VS Code Extension
description: Syntax highlighting, live formal verification, interactive topology graph, and step-by-step counterexample debugging for .aorg files in Visual Studio Code.
---

# VS Code Extension

The `editors/vscode-aorg` extension adds `.aorg` language intelligence, an interactive topology graph, and a visual formal debugger to Visual Studio Code. It has zero npm dependencies and communicates directly with `aorg lsp` over stdio JSON-RPC.

## Installation

1. Ensure the `aorg` CLI is installed or built on your machine. The extension automatically resolves `aorg` from `PATH`, `~/.local/bin/aorg`, `~/.dotnet/tools/aorg`, Homebrew, or a local workspace build (`src/core/AutoOrg.Cli/bin/Release/net10.0/aorg`).
2. Symlink the extension into your VS Code extensions directory:

```sh
ln -sfn "$(pwd)/editors/vscode-aorg" "$HOME/.vscode/extensions/auto-org.aorg-1.2.0"
```

3. Run **Developer: Reload Window** (`Cmd+Shift+P` / `Ctrl+Shift+P`) in VS Code and open any `.aorg` file.

## Visual Graph and Node Inspector

Click the **graph icon** in the editor title bar (or run **Auto-Org: Open Visual Graph & Formal Debugger**) to open the side-by-side topology view. Nodes are organized into semantic lanes by kind (externals, judges and decisions, actors and agents, roles, tools, and memories) with pan, zoom, and **Fit** controls.

Clicking any node highlights its incoming and outgoing routes, opens its metadata, state fields, handlers, and connections in the **Node Inspector**, and jumps the editor cursor to the node's declaration.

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

Use **Format Document** for `.aorg` files. The editor and `aorg fmt <file>` use the same formatter. Run `aorg fmt <file> --check` in CI to detect formatting changes without rewriting the file. Declaration snippets include `actor`, `approval`, `decision`, and `verify`. See [Updating existing specs](/language#updating-existing-specs) before formatting an older file.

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
| `Auto-Org: Open Visual Graph & Formal Debugger` | Open the side-by-side SVG topology and formal debugger panel. |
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
