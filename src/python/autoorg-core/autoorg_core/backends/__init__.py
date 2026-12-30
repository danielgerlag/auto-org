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

from ..bindings import ActorStoreBindingEntry, MemoryBindingEntry, SectionReader, ThreadStoreBindingEntry

_MEMORY_REGISTRY: dict[str, Callable[..., Any]] = {}
_ACTOR_REGISTRY: dict[str, Callable[..., Any]] = {}
_THREAD_REGISTRY: dict[str, Callable[..., Any]] = {}
_REMINDER_REGISTRY: dict[str, Callable[..., Any]] = {}
_INBOX_REGISTRY: dict[str, Callable[..., Any]] = {}
_ENTRY_POINTS_LOADED = False


def register_memory_backend(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom memory backend factory: `(store_key, kind, binding, base_dir, embed_factory) -> MemoryBackendBase`.

    `binding.extra` holds the keys of the section that only this backend knows. The same is true of every store."""
    _MEMORY_REGISTRY[name.strip().lower()] = factory


def register_actor_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom actor store factory: `(binding, base_dir) -> ActorStateStore`."""
    _ACTOR_REGISTRY[name.strip().lower()] = factory


def register_thread_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom thread store factory: `(binding, base_dir, ttl_hours) -> ThreadStore`."""
    _THREAD_REGISTRY[name.strip().lower()] = factory


def register_reminder_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom reminder store factory: `(binding, base_dir) -> ReminderStore`."""
    _REMINDER_REGISTRY[name.strip().lower()] = factory


def register_inbox_store(name: str, factory: Callable[..., Any]) -> None:
    """Register a custom durable ingress inbox store factory: `(binding, base_dir) -> InboxStore`."""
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
    binding: MemoryBindingEntry,
    base_dir: Path,
    embed_factory: Callable[[str], Callable[[str], list[float] | None]] | None = None,
) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _MEMORY_REGISTRY:
        return _MEMORY_REGISTRY[key](store_key, kind, binding, base_dir, embed_factory)
    options = SectionReader(f"memories.{store_key}", binding.extra)
    if key in ("postgres_kv", "postgres_log", "postgres_pgvector"):
        from .postgres import PostgresHashLogMemoryBackend, PostgresKvMemoryBackend, PostgresPgVectorMemoryBackend
        # `scope` keeps the stores of several organizations apart in one database.
        scope = options.text("scope")
        name = f"{scope}::{store_key}" if scope else store_key
        connection = options.required("connection_string")
        if key == "postgres_kv":
            return PostgresKvMemoryBackend(name, kind, connection)
        if key == "postgres_log":
            return PostgresHashLogMemoryBackend(name, connection)
        deployment = binding.deployment
        if deployment and embed_factory is None:
            raise ValueError("An embedding deployment is configured but no embedding provider is available")
        return PostgresPgVectorMemoryBackend(
            name, connection, embed_fn=embed_factory(deployment) if embed_factory and deployment else None,
            dimensions=options.integer("dimensions", 1536, minimum=1))
    if key == "azure_blob":
        from .azure_storage import AzureBlobMemoryBackend, AzureStorageOptions, sanitize_azure_container
        container = options.text("container") or sanitize_azure_container(f"autoorg-{store_key}")
        return AzureBlobMemoryBackend(store_key, kind, AzureStorageOptions.read(options), container)
    if key == "azure_table":
        from .azure_storage import AzureStorageOptions, AzureTableMemoryBackend, sanitize_azure_table
        table = options.text("table") or sanitize_azure_table(f"AutoOrgMem{store_key}")
        return AzureTableMemoryBackend(store_key, kind, AzureStorageOptions.read(options), table)
    if key == "cosmos_kv":
        from .cosmos import CosmosKvMemoryBackend, CosmosOptions
        return CosmosKvMemoryBackend(store_key, kind, CosmosOptions.read(options, "container", "autoorg-memories"))
    return None


def resolve_actor_store(backend_name: str, binding: ActorStoreBindingEntry, base_dir: Path) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _ACTOR_REGISTRY:
        return _ACTOR_REGISTRY[key](binding, base_dir)
    options = SectionReader("actors", binding.extra)
    if key == "postgres":
        from .postgres import PostgresActorStateStore
        return PostgresActorStateStore(options.required("connection_string"))
    if key == "azure_table":
        from .azure_storage import AzureStorageOptions, AzureTableActorStateStore
        return AzureTableActorStateStore(AzureStorageOptions.read(options), options.text("table") or "AutoOrgActors")
    if key == "cosmos":
        from .cosmos import CosmosActorStateStore, CosmosOptions
        return CosmosActorStateStore(CosmosOptions.read(options, "container", "autoorg-actors"))
    return None


def resolve_thread_store(
    backend_name: str, binding: ThreadStoreBindingEntry, base_dir: Path, ttl_hours: float | None,
) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _THREAD_REGISTRY:
        return _THREAD_REGISTRY[key](binding, base_dir, ttl_hours)
    options = SectionReader("threads", binding.extra)
    if key == "postgres":
        from .postgres import PostgresThreadStore
        return PostgresThreadStore(options.required("connection_string"), ttl_hours=ttl_hours)
    if key == "azure_table":
        from .azure_storage import AzureStorageOptions, AzureTableThreadStore
        return AzureTableThreadStore(
            AzureStorageOptions.read(options), options.text("table") or "AutoOrgThreads", ttl_hours=ttl_hours)
    if key == "cosmos":
        from .cosmos import CosmosOptions, CosmosThreadStore
        return CosmosThreadStore(CosmosOptions.read(options, "container", "autoorg-threads"), ttl_hours=ttl_hours)
    return None


def resolve_reminder_store(backend_name: str, binding: ActorStoreBindingEntry, base_dir: Path) -> Any | None:
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _REMINDER_REGISTRY:
        return _REMINDER_REGISTRY[key](binding, base_dir)
    options = SectionReader("actors", binding.extra)
    if key == "postgres":
        from .postgres import PostgresReminderStore
        return PostgresReminderStore(options.required("connection_string"))
    if key == "azure_table":
        from .azure_storage import AzureStorageOptions, AzureTableReminderStore
        return AzureTableReminderStore(
            AzureStorageOptions.read(options), options.text("reminders_table") or "AutoOrgReminders")
    if key == "cosmos":
        from .cosmos import CosmosOptions, CosmosReminderStore
        return CosmosReminderStore(CosmosOptions.read(options, "reminders_container", "autoorg-reminders"))
    return None


def has_inbox_store(backend_name: str) -> bool:
    _ensure_entry_points_loaded()
    return backend_name.strip().lower() in _INBOX_REGISTRY


def resolve_inbox_store(backend_name: str, binding: ActorStoreBindingEntry, base_dir: Path) -> Any | None:
    """The durable ingress inbox store for an `[actors]` backend."""
    _ensure_entry_points_loaded()
    key = backend_name.strip().lower()
    if key in _INBOX_REGISTRY:
        return _INBOX_REGISTRY[key](binding, base_dir)
    options = SectionReader("actors", binding.extra)
    if key == "postgres":
        from .postgres import PostgresInboxStore
        return PostgresInboxStore(options.required("connection_string"))
    from ..inbox_documents import DocumentInboxStore
    if key == "azure_table":
        from .azure_storage import AzureStorageOptions, AzureTableInboxDocumentStore
        return DocumentInboxStore(AzureTableInboxDocumentStore(
            AzureStorageOptions.read(options), options.text("inbox_table") or "AutoOrgInbox"))
    if key == "cosmos":
        from .cosmos import CosmosInboxDocumentStore, CosmosOptions
        return DocumentInboxStore(CosmosInboxDocumentStore(
            CosmosOptions.read(options, "inbox_container", "autoorg-inbox")))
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
