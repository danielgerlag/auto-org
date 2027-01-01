import argparse
from pathlib import Path
import signal
from threading import Event

from autoorg import AutoOrgLangGraphEngine


def main() -> None:
    parser = argparse.ArgumentParser(description="Consume orders from the configured broker.")
    parser.add_argument("bundle", type=Path)
    parser.add_argument("bindings", type=Path)
    args = parser.parse_args()
    if not args.bundle.is_absolute() or not args.bindings.is_absolute():
        parser.error("bundle and bindings paths must be absolute")

    stop = Event()
    for sig in (signal.SIGINT, signal.SIGTERM):
        signal.signal(sig, lambda *_: stop.set())

    with AutoOrgLangGraphEngine.from_files(args.bundle, args.bindings) as engine:
        if not engine.bindings.messaging.inputs:
            parser.error("Orders require a messaging input.")
        print(f"Starting {engine.org_name} consumers", flush=True)
        stop.wait()


if __name__ == "__main__":
    main()
