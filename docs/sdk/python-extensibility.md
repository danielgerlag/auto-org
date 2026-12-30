---
title: Python SDK — Sandboxes & Custom Plugins
description: Run Python tools inside portable sandboxes, attach custom thread compactors, and register custom memory, actor, thread, file, and reminder backends or model providers.
---

# Python SDK: Sandboxes & Custom Plugins

## 1. Run custom tools inside a portable sandbox

When `[sandboxes]` is configured in `bindings/aorg.<env>.toml` (`local_dir`, `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `e2b`, or `daytona`), `engine.sandboxes` exposes the sandbox manager to your Python tool functions:

```python
if engine.sandboxes is not None:
    profile = engine.sandboxes.binding.profiles["builder"]

    # Inside your tool handler(op, ctx, args):
    sandbox, _, _, _ = engine.sandboxes.acquire(
        "GitWorkspace", ctx["correlation_id"], profile.name, profile
    )
    res = sandbox.exec("pytest -q", working_directory="/workspace/repo")
```

For declarative `backend = "cli"` tools, set `sandbox_profile = "<name>"` in `[tools.<Name>]` so the runtime routes calls into the sandbox automatically. See [Portable Agent Sandboxes](/sandboxes) for egress rules and zero-secret credential injection.

## 2. Custom thread compaction

To override declarative `[threads.compaction]` (`prune_tools`, `sliding_window`, `summarize`, `max_tool_result_chars`), pass `compactor=...` when constructing `AutoOrgLangGraphEngine`.

## 3. Custom memory, actor, thread, and file backends

Register custom Python backends before calling `AutoOrgLangGraphEngine.from_files(...)`, then reference them by `backend = "<name>"` in `bindings/aorg.<env>.toml`:

```python
from autoorg_core import (
    MemoryBackendBase,
    SectionReader,
    register_actor_store,
    register_file_store,
    register_memory_backend,
    register_thread_store,
)

class RedisMemoryBackend(MemoryBackendBase):
    ...

def create_redis_memory(store_key, kind, binding, base_dir, embed):
    options = SectionReader(f"memories.{store_key}", binding.extra)
    return RedisMemoryBackend(store_key, kind, options.required("url"), options.integer("db", 0))

register_memory_backend("redis_kv", create_redis_memory)
register_actor_store("dynamodb", lambda binding, base_dir: DynamoActorStore(binding.extra))
register_thread_store("redis_threads", lambda binding, base_dir, ttl_hours: RedisThreadStore(binding.extra, ttl_hours))
register_file_store("custom_blob", lambda binding, base_dir: MyFileStore(binding.path, binding.extra))
```

Each factory gets the typed entry of its section from `autoorg_core.bindings`, such as `MemoryBindingEntry`. The keys that auto-org doesn't know are in `extra`, a read-only mapping. `SectionReader` reads it with the same conversion and the same errors as the built-in keys: a missing `url` above fails with `[memories.Orders].url is required.`

| Extension point | Base class / protocol | Registration helper |
| :--- | :--- | :--- |
| Memory store (`[memories.<Name>]`) | `MemoryBackendBase` | `register_memory_backend(name, factory)` |
| Actor state (`[actors]`) | `ActorStateStore` | `register_actor_store(name, factory)` |
| Agent threads (`[threads]`) | `ThreadStore` | `register_thread_store(name, factory)` |
| File attachments (`[files]`) | `FileStore` | `register_file_store(name, factory)` |
| Reminders | `ReminderStore` | `autoorg_core.backends.register_reminder_store(name, factory)` |
| Sandboxes (`[sandboxes]`) | `SandboxProviderBase` | `autoorg_core.sandbox.register_sandbox_provider(name, factory)` |

## 4. Custom model providers

A `ModelDriver` serves every model tier and decision tier with its `provider` name, like `IOrgModelDriver` in .NET. Subclass it and implement what your provider supports. The defaults cover the rest:

```python
from autoorg import ModelDriver, ModelTurn, ModelTurnRequest, OrgBindingsConfig, register_model_driver

class AcmeDriver(ModelDriver):
    name = "acme"

    def __init__(self, bindings: OrgBindingsConfig):
        self.client = AcmeClient(api_key=bindings.provider_value("acme", "api_key"))

    def run_turn(self, request: ModelTurnRequest) -> ModelTurn:
        reply = self.client.chat(request.tier.deployment, request.instructions, request.messages, request.tools)
        return ModelTurn(
            messages=[reply.message],     # appended to the conversation and sent back on the next turn
            tool_calls=reply.tool_calls,  # [{"id": ..., "name": ..., "arguments": ...}]
            text=reply.text,
            input_tokens=reply.input_tokens,
            output_tokens=reply.output_tokens,
        )

register_model_driver("acme", AcmeDriver)  # before creating the engine
```

```toml
[acme]
api_key = "${ACME_API_KEY}"

[models.tiers.writer]
provider = "acme"
deployment = "acme-large"
```

`bindings.providers["acme"]` is the whole `[acme]` section, and `request.tier` is a `ModelTierEntry` whose `extra` has the tier keys that auto-org doesn't know.

| Member | Purpose | Default |
| :--- | :--- | :--- |
| `validate(bindings)` | Reject bad bindings at startup | Accepts everything |
| `run_turn(request)` | One model call of the agent loop | Required for agent tiers |
| `summarize(tier, transcript, message_count)` | Summaries for thread compaction | One `run_turn` without tools |
| `supports_judges`, `evaluate_judge(judge, evidence)` | Decision tiers | Not supported |
| `embedding_rank()`, `embedder(deployment)` | Memory embeddings. The lowest rank wins: Foundry `0`, OpenRouter `1`, Vertex AI `2` | Not supported |
| `retry` | `RetryPolicy(max_retries=3)`. The runner retries `429` and `503`, so turn off your SDK's own retries of those | 3 retries |
| `langchain_model(tier)` | The model for `provider = "deepagents"` with this `backend_provider` | Not supported |

The engine creates one driver per registered provider, and refuses to start when an agent or judge uses a provider that has none, or whose driver doesn't support it. To pass drivers directly instead, use `AutoOrgLangGraphEngine(..., model_drivers=[...])`. A driver with a `run_agent(request)` method (`AgentHarness`) replaces the whole agent loop, the way `deepagents` does.

## Full API Reference

See the auto-generated [Python SDK API Reference](/api/) for every public class and function in [`autoorg-core`](/api/python/autoorg-core) and [`autoorg-langgraph`](/api/python/autoorg-langgraph).
