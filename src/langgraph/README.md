# `autoorg-langgraph`

Plane 1 Python runtime (`AutoOrgLangGraphEngine`, Sans-I/O `PythonOrgStepKernel`, Z3 SMT verifier, declarative MCP/CLI tools, thread compaction, GitHub Copilot model access, and optional LangChain Deep Agents support) for **[auto-org (`.aorg`)](https://danielgerlag.github.io/auto-org/)**.

## Install

```bash
pip install autoorg-langgraph

# Optional: enable declarative `provider = "deepagents"` (LangChain Deep Agents)
pip install "autoorg-langgraph[deepagents]"
```

Use `provider = "github_copilot"` and `[github_copilot].api_key` for direct
Copilot model access; no extra package or Copilot agent SDK is needed.
See the [cross-runtime Copilot guide](https://danielgerlag.github.io/auto-org/copilot)
for authentication and the distinction from the existing .NET `copilot_sdk` harness.

## Documentation

Full guides and examples: https://danielgerlag.github.io/auto-org/langgraph-guide
