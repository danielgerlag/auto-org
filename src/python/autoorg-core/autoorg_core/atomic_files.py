"""Reads and replaces the files that stores keep, while other programs may have them open.

On Windows, a file another program has open can't be replaced or deleted, or even read when it was opened exclusively. Backups,
virus scanners and editors do that for moments, so every operation here tries again for up to a second. An operation that
succeeds at once costs nothing extra. .NET `AtomicFileIO` does the same."""
from __future__ import annotations

from collections.abc import Callable
from contextlib import suppress
import os
from pathlib import Path
import time
from typing import TypeVar
import uuid

T = TypeVar("T")

_LIMIT_SEC = 1.0
_PAUSE_SEC = 0.01
# How long to try again after an "access denied" that nothing explains: the other program may have just let go.
_UNEXPLAINED_LIMIT_SEC = 0.1
_SHARING_VIOLATION, _LOCK_VIOLATION = 32, 33
_IN_USE_ERRORS = (_SHARING_VIOLATION, _LOCK_VIOLATION)


class FileInUseError(OSError):
    """Another program had the file open for longer than a store waits. Nothing was written."""

    def __init__(self, path: Path):
        super().__init__(f"{path} is in use by another program. Close it there, or try again.")


def write_text(path: Path, text: str) -> None:
    """Writes the whole file or nothing. It doesn't wait for the disk, so a power cut can lose it."""
    # Shorter than any name a store uses, for the path limit of Windows.
    tmp = path.with_name(f".{uuid.uuid4().hex}.tmp")
    try:
        tmp.write_text(text, encoding="utf-8")
        replace(tmp, path)
    except BaseException:
        discard(tmp)
        raise


def discard(path: Path) -> None:
    """Deletes a file that is only in the way. Never hides the error that made it so."""
    with suppress(OSError):
        path.unlink(missing_ok=True)


def replace(source: Path, path: Path) -> None:
    """Moves the finished file `source` over `path`. The caller deletes it on failure."""
    while_in_use(lambda: os.replace(source, path), path, source)


def read_bytes(path: Path) -> bytes:
    return while_in_use(path.read_bytes, path)


def read_text(path: Path, encoding: str = "utf-8") -> str:
    return while_in_use(lambda: path.read_text(encoding=encoding), path)


def unlink(path: Path) -> None:
    """Deletes the file, if there is one."""
    while_in_use(lambda: path.unlink(missing_ok=True), path)


def while_in_use(action: Callable[[], T], path: Path, source: Path | None = None) -> T:
    started: float | None = None
    last_in_use = 0.0
    while True:
        try:
            return action()
        except PermissionError as exc:
            if os.name != "nt":
                raise
            now = time.monotonic()
            if started is None:
                started = last_in_use = now
            # Python and Windows also say "access denied" for an open file, so ask whether someone has it.
            if exc.winerror in _IN_USE_ERRORS or _is_open(path) or (source is not None and _is_open(source)):
                if now - started >= _LIMIT_SEC:
                    raise FileInUseError(path) from exc
                last_in_use = now
            elif now - last_in_use >= _UNEXPLAINED_LIMIT_SEC or now - started >= _LIMIT_SEC:
                raise
        time.sleep(_PAUSE_SEC)


def _is_open(path: Path) -> bool:
    """Whether opening the file for this process alone is a sharing violation."""
    import ctypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CreateFileW.restype = ctypes.c_void_p
    generic_read, open_existing = 0x80000000, 3
    handle = kernel32.CreateFileW(str(path), generic_read, 0, None, open_existing, 0, None)
    if handle == ctypes.c_void_p(-1).value:
        return ctypes.get_last_error() == _SHARING_VIOLATION
    kernel32.CloseHandle(ctypes.c_void_p(handle))
    return False
