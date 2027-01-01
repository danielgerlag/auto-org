# Contributing to `auto-org`

Thanks for your interest in contributing to **auto-org**! Whether you are sharing an example `.aorg` organization, reporting a verifier counterexample edge case, improving docs, or opening a pull request, contributions are welcome.

## Community channels

- **[Discord](https://discord.gg/39d3tYAwgY):** Quick questions, live discussion, and feedback.
- **[GitHub Discussions](https://github.com/danielgerlag/auto-org/discussions):** Searchable Q&A, *Show and Tell* for `.aorg` specs, and language/runtime RFCs.
- **[GitHub Issues](https://github.com/danielgerlag/auto-org/issues):** Reproducible bug reports and scoped feature proposals.
- **[YouTube](https://www.youtube.com/@auto-org):** Walkthroughs and demos.

## Ways to contribute

- **Share an example org:** Real-world `.aorg` specs, invariants, and demos are some of the most valuable contributions.
- **Report bugs & verifier edge cases:** Minimal `.aorg` reproductions make fixes fast.
- **Improve docs & tutorials:** Click *Edit this page on GitHub* on any page at [auto-org.io](https://auto-org.io/) or edit files under `docs/`.
- **Contribute code:** Compiler/verifier improvements (`.NET 10`), runtime & provider adapters (`.NET 10` / `Python 3.12`), `aorg-server`, or the VS Code extension.

For larger language or architecture changes, please start a thread in [GitHub Discussions](https://github.com/danielgerlag/auto-org/discussions) before writing a large PR so we can align on the design.

## Local development

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/) (compiler, verifier, `aorg` CLI, `aorg-server`, .NET runtime SDK)
- [Python 3.12+](https://www.python.org/) (for `src/langgraph` and Python examples)
- [Node.js 18+](https://nodejs.org/) (for the `docs/` VitePress site and `editors/vscode-aorg/`)
- Optional: [`mise`](https://mise.jdx.dev/) (`mise install`) for local TLA+ / TLC verifier tests

### Running tests

```bash
# .NET 10 test suite
dotnet test AutoOrg.slnx

# Python 3.12 test suite
cd src/langgraph
python3.12 -m venv .venv
.venv/bin/pip install -e ".[dev,deepagents]"
.venv/bin/pytest -v
```

### Previewing documentation

```bash
cd docs
npm install
npm run docs:dev     # live reload at http://localhost:5173
npm run docs:build   # production build check
```

## Pull request guidelines

1. Keep PRs focused on a single bug fix, feature, example, or documentation update.
2. Add or update unit/verifier tests covering new behavior.
3. If you change `.aorg` syntax, CLI flags, or runtime behavior, update the relevant pages under `docs/`.
4. Run the relevant test suite (`dotnet test`, `pytest`, or `npm run docs:build`) before opening the PR.

By contributing, you agree that your contributions will be licensed under the [MIT License](./LICENSE).
