"""A server image must be built with everything the server project embeds, and CI only builds one on release."""
import fnmatch
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src/maf/AutoOrg.Server/AutoOrg.Server.csproj"
DOCKERFILES = ["src/maf/AutoOrg.Server/Dockerfile", "infra/aws/ecs/Dockerfile", "infra/scale-test/server/Dockerfile.acr"]


def embedded() -> set[str]:
    """Files outside src that the project embeds, relative to the repository."""
    found = set()
    for pattern in re.findall(r'Include="((?:\.\.\\){3}[^"]+)"', PROJECT.read_text(encoding="utf-8")):
        relative = pattern.replace("\\", "/").removeprefix("../../../")
        found.update(p.relative_to(ROOT).as_posix() for p in ROOT.glob(relative) if p.is_file())
    return found


class ServerDockerfileTests(unittest.TestCase):
    def test_images_copy_what_the_server_embeds(self):
        needed = embedded()
        self.assertTrue(needed)
        for name in DOCKERFILES:
            copied = re.findall(r"^COPY (?!--from)(\S+)/ ", (ROOT / name).read_text(encoding="utf-8"), re.M)
            missing = sorted(f for f in needed if not any(f.startswith(c.rstrip("/") + "/") for c in copied) and "." not in copied)
            self.assertEqual([], missing, f"{name} doesn't copy these")

    def test_the_build_context_includes_them(self):
        ignored = {}
        for line in (ROOT / ".dockerignore").read_text(encoding="utf-8").split():
            ignored[line.lstrip("!")] = not line.startswith("!")
        for file in embedded():
            parents = [file, *(p.as_posix() for p in Path(file).parents if p.as_posix() != ".")]
            verdict = False
            for pattern, excludes in ignored.items():
                if any(fnmatch.fnmatchcase(p, pattern) and p.count("/") == pattern.count("/") for p in parents):
                    verdict = excludes
            self.assertFalse(verdict, f"{file} is left out by .dockerignore")


if __name__ == "__main__":
    unittest.main()
