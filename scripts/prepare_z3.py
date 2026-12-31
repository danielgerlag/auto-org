"""Stage one pinned Z3 command-line executable for an aorg standalone publish."""
import hashlib
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

VERSION = "4.15.4"
RELEASE = f"https://github.com/Z3Prover/z3/releases/download/z3-{VERSION}/z3-{VERSION}"
ASSETS = {
    # The upstream manylinux wheel includes a standalone executable with an older
    # glibc baseline than the GitHub x64 archive. No Python runtime is packaged.
    "linux-x64": (
        "https://files.pythonhosted.org/packages/21/c9/bb51a96af0091324c81b803f16c49f719f9f6ea0b0bb52200f5c97ec4892/"
        f"z3_solver-{VERSION}.0-py3-none-manylinux_2_17_x86_64.manylinux2014_x86_64.whl",
        "7e103a6f203f505b8b8b8e5c931cc407c95b61556512d4921c1ddc0b3f41b08e"),
    "linux-arm64": (f"{RELEASE}-arm64-glibc-2.34.zip",
                    "9e832578e28d9ed51a79b97948728a874854a3c38ee49e7aae05e7d6e0e93508"),
    "osx-arm64": (f"{RELEASE}-arm64-osx-13.7.6.zip",
                  "8bb3439772cafd75240d61abf255e89122850bab93563d1283b048359ab4e88f"),
    "win-x64": (f"https://codeload.github.com/Z3Prover/z3/zip/refs/tags/z3-{VERSION}",
                "cb139b62611df4e2d7784f2f1e25639e50a1ef216fa8f66f71788b40d1640872"),
}


def prepare(rid: str, target: Path):
    url, digest = ASSETS[rid]
    target.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as tmp:
        archive = Path(tmp) / "z3.zip"
        urllib.request.urlretrieve(url, archive)
        if hashlib.sha256(archive.read_bytes()).hexdigest() != digest:
            raise ValueError(f"Z3 {VERSION} {rid} archive checksum mismatch")
        with zipfile.ZipFile(archive) as package:
            if rid == "win-x64":
                # Upstream z3.exe imports the VC++ redistributable. Link the CRT
                # statically so fresh Windows machines can run the extracted file.
                package.extractall(tmp)
                build = Path(tmp) / "build"
                subprocess.run(["cmake", "-S", Path(tmp) / f"z3-z3-{VERSION}", "-B", build,
                                "-A", "x64", "-DZ3_BUILD_LIBZ3_MSVC_STATIC=ON",
                                "-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded",
                                "-DCMAKE_POLICY_DEFAULT_CMP0091=NEW"], check=True)
                subprocess.run(["cmake", "--build", build, "--config", "Release",
                                "--target", "shell", "--parallel"], check=True)
                (exe,) = build.rglob("z3.exe")
                shutil.copyfile(exe, target / "z3.exe")
            else:
                (member,) = [p for p in package.namelist() if p.endswith("/bin/z3")]
                exe = target / "z3"
                with package.open(member) as src, exe.open("wb") as dst:
                    shutil.copyfileobj(src, dst)
                exe.chmod(0o755)


if __name__ == "__main__":
    prepare(sys.argv[1], Path(sys.argv[2]))
