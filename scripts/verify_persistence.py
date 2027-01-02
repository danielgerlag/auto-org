#!/usr/bin/env python3
"""Run required .NET/Python persistence contracts against disposable local services."""
from __future__ import annotations

import argparse
from contextlib import ExitStack
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
AZURITE_KEY = (
    "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/"
    "K1SZFPTOtr/KBHBeksoGMGw=="
)
COSMOS_KEY = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw=="
# Pinned: what this preview emulator can serve changes between releases. This is vnext-latest of 2026-12-02.
COSMOS_IMAGE = "mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator@sha256:84c17aaea89478e4bad9a6136ef3980952c4e19d482d82306c8d756127082c37"


def run(command: list[str], **kwargs: object) -> subprocess.CompletedProcess[str]:
    return subprocess.run(command, cwd=ROOT, text=True, check=True, **kwargs)


def stop_container(name: str) -> None:
    result = subprocess.run(
        ["docker", "stop", "--time", "5", name],
        text=True,
        capture_output=True,
        timeout=30,
    )
    if result.returncode and "No such container" not in result.stderr:
        raise RuntimeError(f"Could not stop disposable container {name}: {result.stderr.strip()}")


def start_container(stack: ExitStack, name: str, arguments: list[str]) -> None:
    stack.callback(stop_container, name)
    run(["docker", "run", "--detach", "--rm", "--name", name, *arguments],
        capture_output=True, timeout=120)


def mapped_port(name: str, port: int) -> int:
    value = run(["docker", "port", name, f"{port}/tcp"], capture_output=True, timeout=15).stdout.strip()
    host, _, number = value.rpartition(":")
    if host != "127.0.0.1" or not number.isdigit():
        raise RuntimeError(f"Expected one loopback-only port for {name}, got {value!r}")
    return int(number)


def wait_for_postgres(name: str) -> None:
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        result = subprocess.run(
            ["docker", "exec", name, "pg_isready", "-h", "127.0.0.1", "-U", "autoorg", "-d", "autoorg"],
            text=True, capture_output=True, timeout=10,
        )
        if result.returncode == 0:
            return
        time.sleep(0.25)
    raise RuntimeError(f"PostgreSQL container {name} did not become ready: {result.stderr.strip()}")


def wait_for_azurite(port: int) -> None:
    deadline = time.monotonic() + 60
    url = f"http://127.0.0.1:{port}/devstoreaccount1"
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(url, timeout=2):
                return
        except urllib.error.HTTPError as error:
            if error.code in (400, 401, 403, 404):
                return
            raise
        except (urllib.error.URLError, ConnectionError, TimeoutError):
            time.sleep(0.25)
    raise RuntimeError(f"Azurite did not become responsive at {url}")


def wait_for_cosmos(port: int) -> None:
    deadline = time.monotonic() + 180
    url = f"http://127.0.0.1:{port}/"
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(url, timeout=2):
                return
        except urllib.error.HTTPError as error:
            if error.code in (400, 401, 403, 404):
                return
            if error.code < 500:
                raise
            time.sleep(0.5)  # It answers 503 while it starts.
        except (urllib.error.URLError, ConnectionError, TimeoutError):
            time.sleep(0.5)
    raise RuntimeError(f"The Cosmos DB emulator did not become responsive at {url}")


def require_executed_report(path: Path, kind: str) -> int:
    root = ET.parse(path).getroot()
    if kind == "dotnet":
        counters = root.find(".//{*}Counters")
        if counters is None:
            raise RuntimeError(f"No .NET test counters in {path}")
        total = int(counters.get("total", "0"))
        passed = int(counters.get("passed", "0"))
        executed = int(counters.get("executed", "0"))
        if total <= 0 or executed != total or passed != total:
            raise RuntimeError(f"Required .NET contracts must all execute and pass: {counters.attrib}")
        return total
    cases = root.findall(".//{*}testcase")
    incomplete = [
        case.get("name", "<unnamed>")
        for case in cases
        if any(case.find(f"{{*}}{status}") is not None for status in ("skipped", "failure", "error"))
    ]
    if not cases or incomplete:
        raise RuntimeError(f"Required Python contracts were missing, skipped or failed: {incomplete}")
    return len(cases)


def verify(report_dir: Path, only: str, with_cosmos: bool = False) -> None:
    report_dir.mkdir(parents=True, exist_ok=True)
    token = uuid.uuid4().hex[:12]
    pg_name = f"autoorg-persistence-pg-{token}"
    az_name = f"autoorg-persistence-az-{token}"
    cosmos_name = f"autoorg-persistence-cosmos-{token}"
    with ExitStack() as stack:
        start_container(stack, pg_name, [
            "-p", "127.0.0.1::5432",
            "-e", "POSTGRES_USER=autoorg",
            "-e", "POSTGRES_PASSWORD=autoorg",
            "-e", "POSTGRES_DB=autoorg",
            "docker.io/pgvector/pgvector:pg16",
        ])
        start_container(stack, az_name, [
            "-p", "127.0.0.1::10000", "-p", "127.0.0.1::10002",
            "mcr.microsoft.com/azure-storage/azurite:latest",
            "azurite", "--silent", "--skipApiVersionCheck",
            "--blobHost", "0.0.0.0", "--tableHost", "0.0.0.0",
        ])
        if with_cosmos:
            start_container(stack, cosmos_name, ["-p", "127.0.0.1::8081", COSMOS_IMAGE, "--protocol", "http"])
        pg_port = mapped_port(pg_name, 5432)
        blob_port = mapped_port(az_name, 10000)
        table_port = mapped_port(az_name, 10002)
        wait_for_postgres(pg_name)
        wait_for_azurite(blob_port)
        wait_for_azurite(table_port)
        env = os.environ.copy()
        if with_cosmos:
            cosmos_port = mapped_port(cosmos_name, 8081)
            wait_for_cosmos(cosmos_port)
            env["AUTOORG_PERSISTENCE_COSMOS"] = f"AccountEndpoint=http://127.0.0.1:{cosmos_port}/;AccountKey={COSMOS_KEY}"
        else:
            env.pop("AUTOORG_PERSISTENCE_COSMOS", None)
        env.update({
            "AUTOORG_RUN_PERSISTENCE": "1",
            "AUTOORG_PERSISTENCE_POSTGRES": (
                f"Host=127.0.0.1;Port={pg_port};Database=autoorg;Username=autoorg;Password=autoorg"
            ),
            "AUTOORG_PERSISTENCE_POSTGRES_DSN": (
                f"postgresql://autoorg:autoorg@127.0.0.1:{pg_port}/autoorg"
            ),
            "AUTOORG_PERSISTENCE_AZURE": (
                f"DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey={AZURITE_KEY};"
                f"BlobEndpoint=http://127.0.0.1:{blob_port}/devstoreaccount1;"
                f"TableEndpoint=http://127.0.0.1:{table_port}/devstoreaccount1;"
            ),
        })
        if only in ("all", "dotnet"):
            run([
                "dotnet", "test", "tests/AutoOrg.Tests/AutoOrg.Tests.csproj",
                "--filter", "FullyQualifiedName~PersistenceProviderContractTests"
                "|FullyQualifiedName~PluginPackageTests.PostgresPackageOwnsHostedData"
                "|FullyQualifiedName~PluginPackageTests.HostedServerUsesAdministratorPackages"
                "|FullyQualifiedName~PersistenceOutputFeedTests"
                "|FullyQualifiedName~PersistenceAgentReplayTests"
                "|FullyQualifiedName~PersistenceSharedWorkspaceTests"
                "|FullyQualifiedName~PostgresBackpressureAndHttpErrorTests.PostgresAcceptedCascade"
                + ("|FullyQualifiedName~CosmosProviderContractTests" if with_cosmos else ""),
                "--logger", "trx;LogFileName=dotnet-persistence.trx",
                "--results-directory", str(report_dir), "--verbosity", "quiet", "--nologo",
            ], env=env, timeout=1200)
            count = require_executed_report(report_dir / "dotnet-persistence.trx", "dotnet")
            print(f".NET provider contracts: {count} executed and passed.", flush=True)
        if only in ("all", "python"):
            report = report_dir / "python-persistence.xml"
            # The agent replay test compiles its organization with the CLI.
            run(["dotnet", "build", "src/core/AutoOrg.Cli", "--verbosity", "quiet", "--nologo"], timeout=600)
            run([
                sys.executable, "-m", "pytest", "-q",
                "src/python/autoorg-core/tests/test_persistence_provider_contracts.py",
                *(["src/python/autoorg-core/tests/test_cosmos_provider_contracts.py"] if with_cosmos else []),
                "infra/scale-test/python-host/test_server.py",
                "src/langgraph/tests/test_agent_replay.py",
                f"--junitxml={report}",
            ], env=env, timeout=1200)
            count = require_executed_report(report, "python")
            print(f"Python provider contracts: {count} executed and passed.", flush=True)
        if only == "all":
            run([sys.executable, "-m", "unittest", "discover", "-s", "scripts", "-p",
                 "test_verify_actor_takeover.py"], env=env, timeout=480)
            run(["dotnet", "run", "--no-build", "--project", "src/core/AutoOrg.Cli", "--", "certify",
                 "--interop", "--builtin", "dotnet", "--adapter", "python -m autoorg.tck_adapter",
                 "--store", "postgres", "--report-dir",
                 str(report_dir / "actor-takeover")], env=env, timeout=600)
            run([sys.executable, "scripts/verify_memory_interop.py"], env=env, timeout=1200)
            for backend in ("postgres", "azure_table", *(("cosmos",) if with_cosmos else ())):
                run([sys.executable, "scripts/verify_inbox_interop.py", "--backend", backend], env=env, timeout=1200)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--only", choices=("all", "dotnet", "python"), default="all")
    parser.add_argument("--report-dir", type=Path)
    parser.add_argument("--with-cosmos", action="store_true",
                        help=f"Also run the Cosmos DB contracts and inbox interop against a disposable emulator")
    options = parser.parse_args()
    try:
        if options.report_dir:
            verify(options.report_dir.resolve(), options.only, options.with_cosmos)
        else:
            with tempfile.TemporaryDirectory(prefix="autoorg-persistence-reports-") as directory:
                verify(Path(directory), options.only, options.with_cosmos)
    except (OSError, subprocess.SubprocessError, RuntimeError, ET.ParseError) as error:
        print(f"Persistence verification failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
