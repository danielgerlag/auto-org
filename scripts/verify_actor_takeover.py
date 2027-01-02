"""Compatibility launcher. The installed CLI and Python packages own the handoff protocol."""
import subprocess
import sys

if __name__ == "__main__":
    sys.exit(subprocess.call(["dotnet", "run", "--project", "src/core/AutoOrg.Cli", "--", "certify",
                              "--interop", "--builtin", "dotnet", "--adapter", "python -m autoorg.tck_adapter",
                              "--store", "postgres", *sys.argv[1:]]))
