#!/bin/sh
set -eu

here=$(CDPATH= cd "$(dirname "$0")" && pwd)
if ! command -v dotnet >/dev/null 2>&1; then
    echo "PulseMetrics requires the .NET 10 SDK. Install it and reopen Terminal." >&2
    exit 1
fi

# macOS may put Apple's older /usr/bin/python3 ahead of a versioned install.
if [ -n "${PYTHON:-}" ]; then
    exec "$PYTHON" "$here/demo.py" "$@"
fi
for python in python3 python3.14 python3.13 python3.12; do
    if command -v "$python" >/dev/null 2>&1 && "$python" -c 'import sys; sys.exit(sys.version_info < (3, 12))'; then
        exec "$python" "$here/demo.py" "$@"
    fi
done
echo "Install Python 3.12+ or set PYTHON to its executable and retry." >&2
exit 1
