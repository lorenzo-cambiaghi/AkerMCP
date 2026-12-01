# Blender in the background as the engine of the end-to-end test (e2e.mjs): the default scene (Cube, Camera, Light)
# with a material and a keyframed cube, and the plug run by this loop, since a background Blender has no timers.
#   blender -b --factory-startup --python plugs/blender/test/run_in_blender.py -- ws://127.0.0.1:<port>/?token=<token>
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import bpy  # noqa: E402

from akermcp_blender.plug import Plug  # noqa: E402

url = sys.argv[sys.argv.index("--") + 1]

cube = bpy.data.objects["Cube"]
material = bpy.data.materials.new("Red")
material.use_nodes = True
bsdf = next(n for n in material.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
bsdf.inputs["Base Color"].default_value = (0.8, 0.1, 0.1, 1.0)
cube.data.materials.append(material)

# The cube rises from z 0 at frame 1 to z 6 at frame 61, linearly: play and step move it.
cube.location.z = 0.0
cube.keyframe_insert("location", index=2, frame=1)
cube.location.z = 6.0
cube.keyframe_insert("location", index=2, frame=61)
for curve in cube.animation_data.action.fcurves if hasattr(cube.animation_data.action, "fcurves") else []:
    for point in curve.keyframe_points:
        point.interpolation = "LINEAR"
bpy.context.scene.frame_set(1)

PROBE_LINE = "probe: a line on Blender's stderr\n"

if bpy.app.background:
    # No timers without a window: this loop is the engine's frame.
    plug = Plug(url)
    plug.start()
    said = False
    while not plug.stopped:
        plug.update()
        if plug.status == "connected" and plug._stderr is not None and not said:
            # A line on stderr, as a failing driver or addon would print: it reaches get_console_logs as an error.
            sys.stderr.write(PROBE_LINE)
            said = True
        time.sleep(0.005)
    print("plug stopped:", plug.error, flush=True)
else:
    # With a window, as a user has it: the addon registered, its timer running the plug, this script returning.
    import akermcp_blender

    akermcp_blender.register()
    akermcp_blender.connect(url)

    def say_once():
        plug = akermcp_blender._plug
        if plug is None or plug.status != "connected" or plug._stderr is None:
            return 0.1
        sys.stderr.write(PROBE_LINE)
        return None

    bpy.app.timers.register(say_once, first_interval=0.1)
