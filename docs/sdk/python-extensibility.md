---
title: Python SDK — Sandboxes & Custom Plugins
description: Run Python tools inside portable sandboxes, attach custom thread compactors, and register custom memory, actor, thread, file, and reminder backends.
---

# Python SDK: Sandboxes & Custom Plugins

## 1. Run custom tools inside a portable sandbox

When `[sandboxes]` is configured in `bindings/aorg.<env>.toml` (`local_dir`, `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `e2b`, or `daytona`), `engine.sandboxes` exposes the sandbox manager to your Python tool functions:

```python
if engine.sandboxes is not None:
    profiles = engine.sandboxes.cfg.get("profiles") or {}
    profile_name = "builder"
    profile_cfg = profiles[profile_name]

    # Inside your tool handler(op, ctx, args):
    sandbox, _, _, _ = engine.sandboxes.acquire(
        "GitWorkspace", ctx["correlation_id"], profile_name, profile_cfg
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
    register_actor_store,
    register_file_store,
    register_memory_backend,
    register_thread_store,
)

class RedisMemoryBackend(MemoryBackendBase):
    ...

register_memory_backend("redis_kv", lambda store_key, kind, cfg, base_dir, embed: RedisMemoryBackend(cfg))
register_actor_store("dynamodb", lambda cfg, base_dir: DynamoActorStore(cfg))
register_thread_store("redis_threads", lambda cfg, base_dir, ttl_hours: RedisThreadStore(cfg, ttl_hours))
register_file_store("custom_blob", lambda cfg, base_dir: MyFileStore(cfg))
```

| Extension point | Base class / protocol | Registration helper |
| :--- | :--- | :--- |
| Memory store (`[memories.<Name>]`) | `MemoryBackendBase` | `register_memory_backend(name, factory)` |
| Actor state (`[actors]`) | `ActorStateStore` | `register_actor_store(name, factory)` |
| Agent threads (`[threads]`) | `ThreadStore` | `register_thread_store(name, factory)` |
| File attachments (`[files]`) | `FileStore` | `register_file_store(name, factory)` |
| Reminders | `ReminderStore` | `autoorg_core.backends.register_reminder_store(name, factory)` |

## Full API Reference

See the auto-generated [Python SDK API Reference](/api/) for every public class and function in [`autoorg-core`](/api/python/autoorg-core) and [`autoorg-langgraph`](/api/python/autoorg-langgraph).
