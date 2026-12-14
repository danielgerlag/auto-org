# `autoorg-langgraph`

Plane 1 Python runtime (`AutoOrgLangGraphEngine`, Sans-I/O `PythonOrgStepKernel`, Z3 SMT verifier, declarative MCP/CLI tools, thread compaction, GitHub Copilot model access, and optional LangChain Deep Agents support) for **[auto-org (`.aorg`)](https://danielgerlag.github.io/auto-org/)**.

## Install

```bash
pip install autoorg-langgraph

# Optional: enable declarative `provider = "deepagents"` (LangChain Deep Agents)
pip install "autoorg-langgraph[deepagents]"
```

To use Claude or GPT models through your Copilot account, follow the
[GitHub Copilot setup guide](https://danielgerlag.github.io/auto-org/copilot).
No extra Python package is required.

## Documentation

Full guides and examples: https://danielgerlag.github.io/auto-org/langgraph-guide
