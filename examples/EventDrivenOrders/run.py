"""Compile one bundle, preview its mappings and exercise local broker round trips."""

import argparse
import hashlib
import json
import os
from contextlib import ExitStack, contextmanager
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from time import monotonic, sleep
import uuid


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
PROVIDERS = {"kafka": "Kafka", "amqp": "Amqp", "aws": "Aws", "azure-storage": "AzureStorage"}
HOSTS = ("server", "maf", "langgraph")


def build(project, name):
    subprocess.run(["dotnet", "build", project, "-c", "Release", "-v:q"], check=True)
    return project / "bin/Release/net10.0" / f"{name}.dll"


def preview(cli, bundle, bindings):
    def mapped(direction, route, fixture):
        result = subprocess.check_output([
            "dotnet", cli, "bindings", "test", bundle, direction, route,
            "--bindings", bindings, "--fixture", HERE / "fixtures" / fixture,
        ])
        return json.loads(result)

    incoming = mapped("--input", "orders", "order-received.json")["envelope"]
    outgoing = mapped("--output", "confirmed", "order-confirmed.json")["message"]
    print("Actor receives:", incoming["payload"])
    print("Broker receives:", outgoing["body"], outgoing["headers"])
    if (incoming["payload"] != {"order_id": "ord-1", "amount": 42, "trace": "trace-1"}
            or outgoing["body"] != {"order": {"id": "ord-1"}, "status": "confirmed"}
            or outgoing["headers"] != {"trace-id": "trace-1"}):
        raise ValueError("Unexpected mapping for the order fixtures")


def prepare_server(work, provider, bundle):
    server = build(ROOT / "src/maf/AutoOrg.Server", "aorg-server")
    name = "AutoOrg.Messaging." + PROVIDERS[provider]
    project = ROOT / "src/messaging" / name / f"{name}.csproj"
    subprocess.run([sys.executable, ROOT / "scripts/package_server_plugin.py", project,
                    "--id", provider, "--export", f"messaging:{provider}", "--version", "0.0.0-local", "--output", work], check=True)
    archive = work / f"aorg-plugin-{provider}-0.0.0-local.zip"
    plugins = work / "plugins"
    with archive.open("rb") as stream:
        checksum = hashlib.file_digest(stream, "sha256").hexdigest()
    subprocess.run(["dotnet", server, "plugin", "install", archive, "--sha256", checksum,
                    "--plugin-dir", plugins], check=True)
    return ["dotnet", server, "--plugin-dir", plugins, "--bundle", bundle, "--proof-policy", "dev"]


@contextmanager
def running(command, cwd):
    with subprocess.Popen(command, cwd=cwd) as process:
        try:
            yield process
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    process.kill()
                    raise


def scale_out(work, server, bindings, broker, compose):
    from confluent_kafka import Consumer, TopicPartition
    from confluent_kafka.admin import AdminClient

    local = 'backend = "json_dir"\npath = "./state"'
    source = bindings.read_text()
    if local not in source or 'group_id = "order-managers"' not in source:
        raise ValueError("Expected local storage and the order-managers group in kafka.toml")
    config = source.replace(local, '''backend = "postgres"
connection_string = "Host=127.0.0.1;Port=15432;Database=orders;Username=orders;Password=orders"''')
    bindings.write_text(config)
    kafka = {"bootstrap.servers": "localhost:9092", "broker.address.family": "v4"}
    client = AdminClient(kafka)

    def wait_for(condition, description):
        deadline = monotonic() + 100
        while monotonic() < deadline:
            if condition():
                return
            sleep(1)
        raise TimeoutError(description)

    def assigned():
        group = "order-managers"
        groups = client.list_consumer_groups(request_timeout=5).result(timeout=6)
        if not any(g.group_id == group for g in groups.valid):
            return False
        members = client.describe_consumer_groups([group])[group].result(timeout=5).members
        return len(members) == 3 and all(m.assignment and m.assignment.topic_partitions for m in members)

    def counts():
        return subprocess.check_output([*compose, "exec", "-T", "postgres", "psql", "-U", "orders",
            "-Atc", "SELECT (SELECT count(*) FROM autoorg_inbox_entries), "
            "(SELECT count(*) FROM autoorg_inbox_outputs)"], text=True).strip()

    with ExitStack() as stack:
        replicas = [stack.enter_context(running([*server, "--bindings", bindings, "--port", str(port)], work))
                    for port in range(18101, 18104)]
        wait_for(assigned, "Three consumers did not receive partitions")
        print("Three replicas assigned. Killing one before sending the batch.", flush=True)
        replicas[0].kill()
        replicas[0].wait()
        subprocess.run([*broker, "check", "--count", "30", "--timeout", "120"], check=True, timeout=150)
        wait_for(lambda: counts() == "30|30", "Expected 30 inbox entries and 30 logged results")
        if any(p.poll() is not None for p in replicas[1:]):
            raise RuntimeError("A surviving replica exited")

    # A new group reads the same offsets. The input name, organization and storage stay unchanged.
    bindings.write_text(config.replace('group_id = "order-managers"', 'group_id = "replay"'))
    with running([*server, "--bindings", bindings, "--port", "18104"], work):
        observer = Consumer({**kafka, "group.id": "replay", "enable.auto.commit": False})
        try:
            topic = observer.list_topics("orders", timeout=5).topics["orders"]
            partitions = [TopicPartition("orders", p) for p in topic.partitions]
            ends = [observer.get_watermark_offsets(p, timeout=5)[1] for p in partitions]
            if sum(ends) != 30:
                raise RuntimeError(f"Expected 30 Kafka records, found offsets {ends}")
            wait_for(lambda: all(not end or p.offset == end for p, end in
                                 zip(observer.committed(partitions, timeout=5), ends)), "Replay did not commit")
        finally:
            observer.close()
    if counts() != "30|30":
        raise RuntimeError("Replay changed the number of admissions or logged results")
    print("Replayed the same offsets: still 30 admissions and 30 logged results.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("provider", choices=PROVIDERS)
    parser.add_argument("host", nargs="?", default="server", choices=(*HOSTS, "all", "scale", "offline"))
    args = parser.parse_args()
    if args.host == "scale" and args.provider != "kafka":
        parser.error("The scale-out walkthrough uses Kafka")

    with TemporaryDirectory() as tmp:
        work = Path(tmp)
        cli = build(ROOT / "src/core/AutoOrg.Cli", "aorg")
        bundle = work / "orders.orgir.json"
        subprocess.run(["dotnet", cli, "build", HERE / "orders.aorg", "-o", bundle], check=True)
        source = HERE / "bindings" / f"{args.provider}.toml"
        preview(cli, bundle, source)
        if args.host == "offline":
            return
        if args.provider == "aws":
            for name in list(os.environ):
                if name.startswith("AWS_"):
                    del os.environ[name]
            os.environ.update(AWS_ACCESS_KEY_ID="test", AWS_SECRET_ACCESS_KEY="test",
                              AWS_ENDPOINT_URL="http://127.0.0.1:5019", AWS_EC2_METADATA_DISABLED="true",
                              AWS_CONFIG_FILE=str(work / "config"), AWS_SHARED_CREDENTIALS_FILE=str(work / "credentials"))
        hosts = HOSTS if args.host == "all" else [args.host]
        if "server" in hosts or "scale" in hosts:
            server = prepare_server(work, args.provider, bundle)
        if "maf" in hosts:
            maf = build(HERE / "maf", "EventDrivenOrders")

        broker = [sys.executable, HERE / "broker.py", args.provider]
        compose = ["docker", "compose", "-p", "orders-" + uuid.uuid4().hex[:10],
                   "-f", HERE / "docker-compose.yml", "--profile", args.provider]
        if args.host == "scale":
            compose.extend(["--profile", "scale"])
        try:
            subprocess.run([*compose, "up", "-d", "--wait"], check=True, timeout=240)
            subprocess.run([*broker, "setup"], check=True, timeout=120)
            for host in hosts:
                print(f"Running {args.provider} with {host}", flush=True)
                directory = work / host
                directory.mkdir()
                bindings = directory / "orders.toml"
                bindings.write_bytes(source.read_bytes())
                if host == "scale":
                    scale_out(directory, server, bindings, broker, compose)
                    return
                if host == "server":
                    command = [*server, "--bindings", bindings, "--port", "18100"]
                elif host == "maf":
                    command = ["dotnet", maf, bundle, bindings]
                else:
                    command = [sys.executable, HERE / "langgraph/app.py", bundle, bindings]
                with running(command, directory) as process:
                    subprocess.run([*broker, "check"], check=True, timeout=120)
                    if process.poll() is not None:
                        raise RuntimeError(f"{host} exited during delivery")
        finally:
            subprocess.run([*compose, "down", "-v"], check=True, timeout=90)


if __name__ == "__main__":
    main()
