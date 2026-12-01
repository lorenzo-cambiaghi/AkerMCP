# Copy next to akermcp_unreal in your project's Content/Python: Unreal runs init_unreal.py at every editor start. With
# AKER_MCP_REMOTE_URL set (the address `aker-mcp remote` prints), the editor connects as soon as it opens; without it,
# connect from the Output Log's Python console: import akermcp_unreal; akermcp_unreal.start("ws://...").
import os

import akermcp_unreal

if os.environ.get(akermcp_unreal.URL_VARIABLE):
    akermcp_unreal.start()
