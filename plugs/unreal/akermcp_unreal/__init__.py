# AkerMCP for Unreal Editor: connects the editor to `aker-mcp remote`, so an AI client drives it through the AkerMCP
# server as it drives Unity, Godot or Stride. The engine's side is engine.py, the protocol the shared core (core/); this
# file starts and stops it, and runs it on the editor's game thread from a Slate post-tick callback.
#
# In the project's Content/Python (init_unreal.py there runs at every editor start):
#   import akermcp_unreal
#   akermcp_unreal.start("ws://127.0.0.1:<port>/?token=<token>")   # or with AKER_MCP_REMOTE_URL set, start()
import os

import unreal

URL_VARIABLE = "AKER_MCP_REMOTE_URL"

_plug = None
_tick = None


def start(url=None):
    """Connects to the bridge at `url` (or AKER_MCP_REMOTE_URL), and serves it from every editor frame."""
    global _plug, _tick
    from .core.rpc import Plug
    from .engine import UnrealEngine

    url = (url or os.environ.get(URL_VARIABLE, "")).strip()
    if not url:
        unreal.log_warning("AkerMCP: no bridge address. Start `aker-mcp remote` and call akermcp_unreal.start('<the address it prints>').")
        return None
    stop()
    _plug = Plug(url, UnrealEngine(), on_status=_status_changed)
    _plug.start()
    _tick = unreal.register_slate_post_tick_callback(_on_tick)
    unreal.log(f"AkerMCP: connecting to {url.split('?')[0]}")
    return _plug


def stop():
    global _plug, _tick
    if _tick is not None:
        unreal.unregister_slate_post_tick_callback(_tick)
        _tick = None
    if _plug is not None:
        _plug.stop()
        _plug = None


def status():
    return _plug.status if _plug is not None else "disconnected"


def _on_tick(delta_seconds):
    if _plug is not None:
        _plug.update()


def _status_changed(state, error):
    if state == "connected":
        unreal.log("AkerMCP: connected")
    elif error:
        unreal.log_warning(f"AkerMCP: {state}: {error}")
