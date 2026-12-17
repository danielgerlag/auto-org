from pathlib import Path
from shutil import copy2

from setuptools import setup
from setuptools.command.build_py import build_py
from setuptools.command.sdist import sdist


def bundle_mission(output):
    source = Path(__file__).resolve().parents[2] / "mission-control"
    target = Path(output) / "autoorg_core" / "mission"
    target.mkdir(parents=True, exist_ok=True)
    for asset in [source / "index.html", *source.glob("*.js"), *source.glob("*.css")]:
        copy2(asset, target / asset.name)


class BuildPackage(build_py):
    def run(self):
        super().run()
        if not self.editable_mode:
            bundle_mission(self.build_lib)


class SourceDistribution(sdist):
    def make_release_tree(self, base_dir, files):
        super().make_release_tree(base_dir, files)
        bundle_mission(base_dir)


# A wheel built from the sdist already has the assets as package data.
setup(cmdclass={} if Path("autoorg_core/mission/index.html").is_file() else {
    "build_py": BuildPackage,
    "sdist": SourceDistribution,
})
