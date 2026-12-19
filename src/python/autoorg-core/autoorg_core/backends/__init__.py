"""
Pluggable persistence backend registry for `autoorg-langgraph`.

Supports:
  - Built-in lazy-loaded cloud submodules (`postgres`, `azure_storage`, `cosmos`)
  - Programmatic registration (`register_memory_backend`, `register_actor_store`, `register_thread_store`)
  - Automatic third-party plugin discovery via `importlib.metadata.entry_points(group="autoorg.backends")`
    where each entry point is a zero-arg callable that registers its backends.
"""
from __future__ import annotations

from importlib.metadata import entry_points
from pathlib import Path
from typing import Any, Callable

_MEMORY_REGISTRY: dict[str, Callable[..., Any]] = {}
_ACTOR_REGISTRY: dict[str, Callable[..., Any]] = {}
_THREAD_REGISTRY: dict[str, Callable[..., Any]] = {}
_REMINDER_REGISTRY: dict[str, Callable[..., Any]] = {}
_INBOX_REGISTRY: dict[str, Callable[..., Any]] = {}
_ENTRY_POINTS_LOADED = False


def register_memory_backend(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom memory backend factory: `(store_key, kind, cfg, base_dir, embed_factory) -> MemoryBackendBase`."""
    _MEMORY_REGISTRY[name.strip().lower()] = factory


def register_actor_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom actor store factory: `(cfg, base_dir) -> ActorStateStore`."""
    _ACTOR_REGISTRY[name.strip().lower()] = factory


def register_thread_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom thread store factory: `(cfg, base_dir, ttl_hours) -> ThreadStore`."""
    _THREAD_REGISTRY[name.strip().lower()] = factory


def register_reminder_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom reminder store factory: `(cfg, base_dir) -> ReminderStore`."""
    _REMINDER_REGISTRY[name.strip().lower()] = factory


def register_inbox_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom durable ingress inbox store factory: `(cfg, base_dir) -> InboxStore`."""
    _INBOX_REGISTRY[name.strip().lower()] = factory


def _ensure_entry_points_loaded() -> None:
    global _ENTRY_POINTS_LOADED
    if _ENTRY_POINTS_LOADED:
        return
    _ENTRY_POINTS_LOADED = True
    for ep in entry_points(group="autoorg.backends"):
        register_fn = ep.load()
        if callable(register_fn):
            register_fn()


def resolve_memory_backend(
    backend_name: str,
    store_key: str,
    kind: str,
    cfg: dict[str, Any],
    base_dir: Path,
    embed_factory: Callable[[str], Callable[[str], list[float] | None]] | None = None,
) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _MEMORY_REGISTRY:
        return _MEMORY_REGISTRY[key](store_key, kind, cfg, base_dir, embed_factory)
    if key == "postgres_kv":
        from .postgres import PostgresKvMemoryBackend
        return PostgresKvMemoryBackend(store_key, kind, str(cfg["connection_string"]))
    if key == "postgres_log":
        from .postgres import PostgresHashLogMemoryBackend
        return PostgresHashLogMemoryBackend(store_key, str(cfg["connection_string"]))
    if key == "postgres_pgvector":
        from .postgres import PostgresPgVectorMemoryBackend
        dep = cfg.get("deployment")
        if dep and embed_factory is None:
            raise ValueError("An embedding deployment is configured but no embedding provider is available")
        efn = embed_factory(dep) if (embed_factory and dep) else None
        dims = int(cfg.get("dimensions", 1536))
        return PostgresPgVectorMemoryBackend(store_key, str(cfg["connection_string"]), embed_fn=efn, dimensions=dims)
    if key == "azure_blob":
        from .azure_storage import AzureBlobMemoryBackend, sanitize_azure_container
        container = str(cfg.get("container") or sanitize_azure_container(f"autoorg-{store_key}"))
        return AzureBlobMemoryBackend(store_key, kind, cfg.get("connection_string"), container, cfg=cfg)
    if key == "azure_table":
        from .azure_storage import AzureTableMemoryBackend, sanitize_azure_table
        table = str(cfg.get("table") or sanitize_azure_table(f"AutoOrgMem{store_key}"))
        return AzureTableMemoryBackend(store_key, kind, cfg.get("connection_string"), table, cfg=cfg)
    if key == "cosmos_kv":
        from .cosmos import CosmosKvMemoryBackend
        return CosmosKvMemoryBackend(store_key, kind, cfg)
    return None


def resolve_actor_store(backend_name: str, cfg: dict[str, Any], base_dir: Path) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _ACTOR_REGISTRY:
        return _ACTOR_REGISTRY[key](cfg, base_dir)
    if key == "postgres":
        from .postgres import PostgresActorStateStore
        return PostgresActorStateStore(str(cfg["connection_string"]))
    if key == "azure_table":
        from .azure_storage import AzureTableActorStateStore
        return AzureTableActorStateStore(cfg.get("connection_string"), str(cfg.get("table", "AutoOrgActors")), cfg=cfg)
    if key == "cosmos":
        from .cosmos import CosmosActorStateStore
        return CosmosActorStateStore(cfg)
    return None


def resolve_thread_store(backend_name: str, cfg: dict[str, Any], base_dir: Path, ttl_hours: float | None) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _THREAD_REGISTRY:
        return _THREAD_REGISTRY[key](cfg, base_dir, ttl_hours)
    if key == "postgres":
        from .postgres import PostgresThreadStore
        return PostgresThreadStore(str(cfg["connection_string"]), ttl_hours=ttl_hours)
    if key == "azure_table":
        from .azure_storage import AzureTableThreadStore
        return AzureTableThreadStore(
            cfg.get("connection_string"), str(cfg.get("table", "AutoOrgThreads")), ttl_hours=ttl_hours, cfg=cfg
        )
    if key == "cosmos":
        from .cosmos import CosmosThreadStore
        return CosmosThreadStore(cfg, ttl_hours=ttl_hours)
    return None


def resolve_reminder_store(backend_name: str, cfg: dict[str, Any], base_dir: Path) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _REMINDER_REGISTRY:
        return _REMINDER_REGISTRY[key](cfg, base_dir)
    if key == "postgres":
        from .postgres import PostgresReminderStore
        return PostgresReminderStore(str(cfg["connection_string"]))
    if key == "azure_table":
        from .azure_storage import AzureTableReminderStore
        return AzureTableReminderStore(cfg.get("connection_string"), str(cfg.get("reminders_table", "AutoOrgReminders")), cfg=cfg)
    if key == "cosmos":
        from .cosmos import CosmosReminderStore
        return CosmosReminderStore(cfg)
    return None


def has_inbox_store(backend_name: str) -> bool:
    _ensure_entry_points_loaded()
    return backend_name.strip().lower() in _INBOX_REGISTRY


def resolve_inbox_store(backend_name: str, cfg: dict[str, Any], base_dir: Path) -> Any | None:
    """The durable ingress inbox store for an `[actors]` backend."""
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _INBOX_REGISTRY:
        return _INBOX_REGISTRY[key](cfg, base_dir)
    if key == "postgres":
        from .postgres import PostgresInboxStore
        return PostgresInboxStore(str(cfg["connection_string"]))
    if key == "azure_table":
        from .azure_storage import azure_table_inbox_store
        return azure_table_inbox_store(cfg)
    if key == "cosmos":
        from .cosmos import cosmos_inbox_store
        return cosmos_inbox_store(cfg)
    return None


__all__ = [
    "has_inbox_store",
    "register_actor_store",
    "register_inbox_store",
    "register_memory_backend",
    "register_reminder_store",
    "register_thread_store",
    "resolve_actor_store",
    "resolve_inbox_store",
    "resolve_memory_backend",
    "resolve_reminder_store",
    "resolve_thread_store",
]
