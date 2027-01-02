"""One catalog for server builds, OCI publication, and installer checks."""

import json
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
CATALOG = ROOT / "src/maf/AutoOrg.Server/Plugins.targets"


def catalog():
    return {node.attrib["Id"]: node.attrib for node in ET.parse(CATALOG).findall("ItemGroup/ServerPlugin")}


def optional():
    return {name: item for name, item in catalog().items() if item["Bundle"] == "false"}


if __name__ == "__main__":
    if sys.argv[1:] == ["list"]:
        print(*optional(), sep="\n")
    else:
        for name, item in optional().items():
            project = (CATALOG.parent / item["Include"]).resolve()
            args = [sys.executable, str(ROOT / "scripts/package_server_plugin.py"), str(project),
                    "--id", name, "--version", sys.argv[1]]
            for export in json.loads(item["Exports"]):
                args.extend(["--export", export])
            for export, dependencies in json.loads(item.get("Requires", "{}")).items():
                for dependency in dependencies:
                    args.extend(["--require", f"{export}={dependency}"])
            if "Entry" in item:
                args.extend(["--entry-type", item["Entry"]])
            subprocess.run(args, check=True)
