from autoorg_core.visualizer import *  # noqa: F401,F403
from autoorg_core.visualizer import main as _core_main

def main() -> None:
    from .engine import AutoOrgLangGraphEngine
    _core_main(engine_factory=AutoOrgLangGraphEngine.from_files)

if __name__ == '__main__':
    main()
