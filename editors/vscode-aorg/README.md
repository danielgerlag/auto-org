# VS Code Syntax Highlighting for `.aorg`

Zero-dependency TextMate grammar extension for Autonomous Organization Language (`.aorg`) files.

## Local Install (Symlink)

```bash
ln -sfn "$(pwd)/editors/vscode-aorg" "$HOME/.vscode/extensions/auto-org.aorg-1.0.0"
```

Then run **`Developer: Reload Window`** in VS Code (Cmd+Shift+P) and open any `.aorg` file (for example `examples/SimpleSupportDesk/desk.aorg`).

## Language server and verification diagnostics

With the `aorg` CLI on your `PATH`, the extension starts `aorg lsp` for live parse, static-analysis, and decision-proof diagnostics, plus go-to-definition, hover, outline, and completions.

When a `.aorg` file is opened or saved, every `verify` block is also model-checked, capped at 20,000 states to stay responsive:

- A violated invariant or temporal property gets an **error** on its declaration. The message names the violating instance and its field values. Each counterexample step is attached as related information that links to the handler that ran.
- The guards (`require`, `stash_until`, `if`) that let the final step through get an **information** squiggle with the values that satisfied them.

| Setting | Default | Purpose |
| :--- | :--- | :--- |
| `aorg.lsp.enabled` | `true` | Start the language server. |
| `aorg.lsp.command` / `aorg.lsp.args` | `aorg` / `["lsp"]` | How to launch it. |
| `aorg.lsp.verifyOnSave` | `true` | Model-check `verify` blocks on open/save. |

To see the counterexample animated, run `aorg viz <spec.aorg>`. To check that your invariants would catch real bugs, run `aorg mutate <spec.aorg>`.
