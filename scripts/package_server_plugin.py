"""Build one portable .NET appliance plugin for OCI or offline installation."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
import zipfile


def portable_path(name):
    return len(name) <= 512 and all(
        re.fullmatch(r"[A-Za-z0-9_+.-]{1,255}", part)
        and not part.endswith(".")
        and not re.match(r"(con|prn|aux|nul|com[0-9]|lpt[0-9])(\.|$)", part, re.I)
        for part in name.split("/")
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path)
    parser.add_argument("--id", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--output", type=Path, default=Path("dist-release"))
    parser.add_argument("--export", dest="exports", action="append", help="kind:name (repeat for each export)")
    parser.add_argument("--entry-type", help="Fully qualified IAutoOrgPlugin type")
    parser.add_argument("--schemas", type=Path, help="JSON object mapping exports to binding schemas")
    args = parser.parse_args()
    schemas = None
    if args.schemas:
        schemas = json.loads(args.schemas.read_text(encoding="utf-8"))
        if not args.exports or not isinstance(schemas, dict) or any(
            key not in args.exports or not isinstance(value, dict) for key, value in schemas.items()
        ):
            parser.error("--schemas must map declared exports to schema objects")
    if args.entry_type and not args.exports:
        parser.error("--entry-type requires --export")
    if args.exports:
        if len({e.lower() for e in args.exports}) != len(args.exports) or any(
            not re.fullmatch(r"(messaging|memory|model|sandbox|actor|thread|file|inbox|reminder):[a-zA-Z0-9_.-]+", e)
            or (not args.entry_type and not e.startswith("messaging:")) for e in args.exports
        ):
            parser.error("invalid or duplicate exports (non-messaging plugins require --entry-type)")
    if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,63}", args.id) or not portable_path(args.id):
        parser.error("expected a lowercase plugin id")
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?", args.version):
        parser.error("expected a release version without the v prefix")
    args.output.mkdir(parents=True, exist_ok=True)
    asset = args.output / f"aorg-plugin-{args.id}-{args.version}.zip"
    with tempfile.TemporaryDirectory() as tmp:
        publish = Path(tmp) / "publish"
        subprocess.run([
            "dotnet", "publish", str(args.project), "-c", "Release", "-f", "net10.0",
            "--self-contained", "false", "-p:CopilotSkipCliDownload=true", f"-p:Version={args.version}", "-o", str(publish),
        ], check=True)
        deps = list(publish.glob("*.deps.json"))
        if len(deps) != 1:
            parser.error("expected one published .deps.json")
        assembly = deps[0].name.removesuffix(".deps.json") + ".dll"
        if not (publish / assembly).is_file():
            parser.error("missing entry assembly")
        files = {}
        seen = {"plugin.json"}
        for path in sorted(publish.rglob("*")):
            name = path.relative_to(publish).as_posix()
            if path.is_symlink() or not portable_path(name) or name.lower() in seen:
                parser.error(f"unsupported or duplicate plugin path: {name}")
            seen.add(name.lower())
            if path.is_file():
                files[name] = path
        manifest = {
            "schemaVersion": 1, "contractVersion": 1, "id": args.id,
            "version": args.version, "entryAssembly": assembly,
        }
        if args.exports:
            manifest.update(schemaVersion=2, exports=args.exports)
            if args.entry_type:
                manifest["entryType"] = args.entry_type
        if schemas is not None:
            manifest["schemas"] = schemas
        metadata = json.dumps(manifest, allow_nan=False).encode()
        if len(metadata) > 16384:
            parser.error("plugin manifest exceeds 16 KiB")
        with zipfile.ZipFile(asset, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("plugin.json", metadata)
            for name, path in files.items():
                archive.write(path, name)
    print(f"{hashlib.sha256(asset.read_bytes()).hexdigest()}  {asset.name}")


if __name__ == "__main__":
    main()
