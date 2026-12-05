# Bootstrap entry point for `aker-mcp blender`: loads the AkerMCP Blender plug without installing it into user
# preferences (works with `--factory-startup` for reproducible builds). In `--background` mode it drives the main-thread
# pump in its own loop; in GUI mode it registers the addon and connects through `bpy.app.timers`.
import os
import sys
import time

# Never litter `__pycache__` folders into the user's game repository when `execute` imports local modules.
sys.dont_write_bytecode = True

# Add the parent folder containing `akermcp_blender` so `import akermcp_blender` works under `--factory-startup`.
_pkg_dir = os.path.dirname(os.path.abspath(__file__))
_parent_dir = os.path.dirname(_pkg_dir)
if _parent_dir not in sys.path:
    sys.path.insert(0, _parent_dir)

import bpy  # noqa: E402
import akermcp_blender  # noqa: E402
from akermcp_blender.plug import Plug  # noqa: E402


def _bridge_url():
    if "--" in sys.argv:
        tail = sys.argv[sys.argv.index("--") + 1 :]
        if tail and tail[0].strip():
            return tail[0].strip()
    return os.environ.get(akermcp_blender.URL_VARIABLE, "").strip()


def main():
    url = _bridge_url()
    if not url:
        print("AkerMCP: no bridge URL provided (pass after `--` or set AKER_MCP_REMOTE_URL).", file=sys.stderr, flush=True)
        sys.exit(2)

    if bpy.app.background:
        plug = Plug(url)
        plug.start()
        try:
            while not plug.stopped:
                plug.update()
                time.sleep(0.005)
        except KeyboardInterrupt:
            pass
        finally:
            plug.stop()
    else:
        akermcp_blender.register()
        akermcp_blender.connect(url)


if __name__ == "__main__":
    main()
