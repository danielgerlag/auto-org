"""Install PR archives on a disposable CI runner without publishing any packages."""
import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import subprocess
import tempfile
from threading import Thread

import render_chocolatey_packages as choco
import render_homebrew_formulae as brew
import update_scoop_manifests as scoop


def localize(path, version, base_url):
    """Redirect only the generated download URLs, retaining the renderer's checksums."""
    text = path.read_text(encoding="utf-8")
    prefix = f"{brew.RELEASE_BASE}/v{version}/"
    if prefix not in text:
        raise ValueError(f"No release download URL in {path}")
    path.write_text(text.replace(prefix, base_url + "/"), encoding="utf-8")


def install(manager, version, checksums, base_url, work):
    def run(*command):
        subprocess.run(command, check=True)

    if manager == "homebrew":
        tap = "auto-org/pr-build"
        # CI builds no macOS archives, but a formula names one. Linux never downloads it.
        absent = {f"{spec['archive_prefix']}-osx-arm64.tar.gz": "0" * 64 for spec in brew.FORMULAE}
        rendered = brew.render_all(version, absent | checksums)
        run("brew", "tap-new", "--no-git", tap)
        repo = subprocess.check_output(["brew", "--repo", tap], text=True).strip()
        formulae = Path(repo) / "Formula"
        brew.write_formulae(rendered, formulae)
        for name in rendered:
            localize(formulae / name, version, base_url)
        names = [f"{tap}/{spec['binary']}" for spec in brew.FORMULAE]
        if subprocess.run(["brew", "trust", "--help"], stdout=subprocess.DEVNULL).returncode == 0:
            for name in names:
                run("brew", "trust", "--formula", name)
        run("brew", "install", *names)
    elif manager == "chocolatey":
        packages = choco.render_all(version, checksums, work / "choco")
        for package in packages:
            localize(package / "tools/chocolateyinstall.ps1", version, base_url)
        source = work / "packages"
        choco.pack_packages(packages, source)
        for package in packages:
            run("choco", "install", package.name, f"--source={source}", "--pre", "-y")
    elif manager == "scoop":
        # Scoop was installed in the preceding workflow step.
        shims = Path(os.environ["USERPROFILE"]) / "scoop" / "shims"
        os.environ["PATH"] = str(shims) + os.pathsep + os.environ["PATH"]
        for manifest in scoop.update_bucket(work, version, checksums):
            localize(manifest, version, base_url)
            run("pwsh", "-NoProfile", "-File", shims / "scoop.ps1", "install", manifest)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manager", choices=("homebrew", "chocolatey", "scoop"))
    parser.add_argument("run_id", type=int)
    parser.add_argument("dist", type=Path)
    args = parser.parse_args()
    checksums = brew.compute_sha256sums(args.dist)
    # Use the package managers' normal download and checksum paths. Bind only to
    # loopback, serve only the downloaded archives, and stop when installation ends.
    handler = partial(SimpleHTTPRequestHandler, directory=str(args.dist.resolve()))
    with tempfile.TemporaryDirectory() as work, ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            install(args.manager, f"0.0.0-pr{args.run_id}", checksums,
                    f"http://127.0.0.1:{server.server_port}", Path(work))
        finally:
            server.shutdown()


if __name__ == "__main__":
    main()
