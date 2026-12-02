# AkerMCP for Blender: connects Blender to `aker-mcp remote`, so an AI client drives it through the AkerMCP server as it
# drives Unity, Godot or Stride. The protocol is in plug.py, the WebSocket in ws.py; this file is the addon around them:
# a preference for the bridge's address, a panel in the 3D View's sidebar, and the timer that runs the requests.
import os

import bpy

bl_info = {
    "name": "AkerMCP",
    "author": "AkerMCP",
    "version": (1, 7, 0),
    "blender": (4, 2, 0),
    "location": "3D View > Sidebar > AkerMCP",
    "description": "Let an AI client inspect and change this scene through the AkerMCP server (aker-mcp remote)",
    "category": "Development",
}

# The bridge's address, with its token, as `aker-mcp remote` prints it. The variable lets a script or a launcher hand it
# over without the preferences: the addon then connects as soon as it is enabled.
URL_VARIABLE = "AKER_MCP_REMOTE_URL"

_plug = None


def _status_changed(status, error):
    for window in bpy.context.window_manager.windows if bpy.context.window_manager else []:
        for area in window.screen.areas:
            if area.type == "VIEW_3D":
                area.tag_redraw()


def _tick():
    if _plug is None:
        return None  # the timer ends with the plug
    try:
        _plug.update()
    except Exception as e:
        # An error out of a timer unregisters it for good (one while a .blend loads, say): said, and the timer goes on.
        print(f"AkerMCP: {type(e).__name__}: {e}")
    return 0.01


def connect(url):
    global _plug
    from .plug import Plug

    disconnect()
    _plug = Plug(url, on_status=_status_changed)
    _plug.start()
    if not bpy.app.timers.is_registered(_tick):
        bpy.app.timers.register(_tick, first_interval=0.01, persistent=True)


def disconnect():
    global _plug
    if _plug is not None:
        _plug.stop()
        _plug = None
    if bpy.app.timers.is_registered(_tick):
        bpy.app.timers.unregister(_tick)


class AKERMCP_Preferences(bpy.types.AddonPreferences):
    bl_idname = __package__

    url: bpy.props.StringProperty(
        name="Bridge address",
        description="The address `aker-mcp remote` prints, ws://127.0.0.1:<port>/?token=<token>",
        subtype="PASSWORD",  # it carries the token
    )

    def draw(self, context):
        self.layout.prop(self, "url")


class AKERMCP_OT_connect(bpy.types.Operator):
    bl_idname = "akermcp.connect"
    bl_label = "Connect"
    bl_description = "Connect to `aker-mcp remote` at the address in the preferences"

    def execute(self, context):
        url = context.preferences.addons[__package__].preferences.url.strip() or os.environ.get(URL_VARIABLE, "")
        if not url:
            self.report({"ERROR"}, "Paste the address `aker-mcp remote` printed into the AkerMCP preferences first")
            return {"CANCELLED"}
        connect(url)
        return {"FINISHED"}


class AKERMCP_OT_disconnect(bpy.types.Operator):
    bl_idname = "akermcp.disconnect"
    bl_label = "Disconnect"
    bl_description = "Close the connection to the bridge"

    def execute(self, context):
        disconnect()
        return {"FINISHED"}


class AKERMCP_PT_panel(bpy.types.Panel):
    bl_label = "AkerMCP"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "AkerMCP"

    def draw(self, context):
        layout = self.layout
        status = _plug.status if _plug is not None else "disconnected"
        icon = {"connected": "CHECKMARK", "connecting": "TIME", "refused": "ERROR"}.get(status, "UNLINKED")
        layout.label(text=status.capitalize(), icon=icon)
        if _plug is not None and _plug.error and status != "connected":
            layout.label(text=_plug.error[:80])
        layout.prop(context.preferences.addons[__package__].preferences, "url", text="")
        row = layout.row()
        if _plug is None:
            row.operator("akermcp.connect", icon="LINKED")
        else:
            row.operator("akermcp.disconnect", icon="UNLINKED")


_classes = (AKERMCP_Preferences, AKERMCP_OT_connect, AKERMCP_OT_disconnect, AKERMCP_PT_panel)


def register():
    for cls in _classes:
        bpy.utils.register_class(cls)
    url = os.environ.get(URL_VARIABLE, "").strip()
    if url:
        connect(url)


def unregister():
    disconnect()
    for cls in reversed(_classes):
        bpy.utils.unregister_class(cls)
