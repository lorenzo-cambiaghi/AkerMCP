# AkerMCP's plug core for engines scripted in Python: the WebSocket (ws), the protocol and its main-thread pump (rpc),
# and execute/evaluate (script). Engine-free: an engine gives an object with hello() and dispatch(), see rpc.Plug.
#
# Canonical here, in plugs/python/akermcp_core. Each plug carries a copy as its `core` subpackage, so it installs as one
# folder: `node tools/sync-python-core.mjs` writes the copies, `--check` (in CI) fails when one differs.
