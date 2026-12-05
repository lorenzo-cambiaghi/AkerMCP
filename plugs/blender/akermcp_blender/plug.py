# Blender's side of the `aker-mcp remote` protocol (docs/remote.md): the scene, values, properties, methods, capture
# and the timeline, as an engine for the shared core (core/rpc.py), which connects on a thread of its own and runs every
# request on Blender's main thread in update(): the addon calls it from a timer, a background script from its own loop.
# bpy is never touched from another thread.
import base64
import contextlib
import fnmatch
import math
import os
import random
import sys
import tempfile
import time

# Prevent `execute` scripts that import local project modules from leaving stray `__pycache__` directories in git repos.
sys.dont_write_bytecode = True

import bpy
import mathutils
import mathutils.noise

from . import exporters
from .core import rpc, script
from .core.rpc import RequestError
from .recorder import SessionRecorder


# ---------------------------------------------------------------------------------------------------------------------
# Scene paths: objects of the current scene, by their parent chain. Blender names objects uniquely, so the last segment
# finds the object and the chain before it is checked.
# ---------------------------------------------------------------------------------------------------------------------

def _scene():
    return bpy.context.scene


def path_of(obj):
    names = []
    while obj is not None:
        names.append(obj.name)
        obj = obj.parent
    return "/" + "/".join(reversed(names))


def object_at(path, required=True):
    if not isinstance(path, str) or not path.startswith("/") or path == "/":
        if required:
            raise RequestError(f"'{path}' is not an object path: absolute and slash-separated, '/Cube' or '/Rig/Arm'")
        return None
    obj = bpy.data.objects.get(path.rsplit("/", 1)[1])
    if obj is None or path_of(obj) != path or _scene().objects.get(obj.name) is None:
        if required:
            raise RequestError(f"No object at '{path}' in the scene '{_scene().name}'")
        return None
    return obj


def node_info(obj):
    return {"path": path_of(obj), "name": obj.name, "type": obj.type.title()}


def _in_scene(obj):
    return _scene().objects.get(obj.name) is not None


def _visible(obj):
    try:
        return not obj.hide_get() and not obj.hide_viewport
    except RuntimeError:  # not in the view layer
        return not obj.hide_viewport


# ---------------------------------------------------------------------------------------------------------------------
# Values: Blender's to JSON and back. Vectors and Eulers are {x, y, z}, colours {r, g, b(, a)}, a datablock its name.
# ---------------------------------------------------------------------------------------------------------------------

_ID_COLLECTIONS = {
    "Object": "objects", "Material": "materials", "Mesh": "meshes", "Image": "images", "Collection": "collections",
    "World": "worlds", "Camera": "cameras", "Light": "lights", "Texture": "textures", "Action": "actions",
    "NodeTree": "node_groups", "Curve": "curves", "Armature": "armatures", "Scene": "scenes", "Text": "texts",
}
_AXES = ("x", "y", "z", "w")
_CHANNELS = ("r", "g", "b", "a")


def to_json(value, depth=0):
    if value is None or isinstance(value, (bool, str)):
        return value
    if isinstance(value, int):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else str(value)
    if isinstance(value, mathutils.Color):
        return {"r": value.r, "g": value.g, "b": value.b}
    if isinstance(value, mathutils.Quaternion):
        return {"w": value.w, "x": value.x, "y": value.y, "z": value.z}
    if isinstance(value, (mathutils.Vector, mathutils.Euler)):
        return {axis: value[i] for i, axis in enumerate(_AXES[: len(value)])}
    if isinstance(value, mathutils.Matrix):
        return [list(row) for row in value]
    if isinstance(value, bpy.types.ID):
        return value.name
    if isinstance(value, bpy.types.bpy_prop_collection):
        return [to_json(item, depth + 1) for item in value[:50]] if depth < 2 else f"<{len(value)} items>"
    if isinstance(value, bpy.types.bpy_struct):
        return getattr(value, "name", None) or type(value).__name__
    if hasattr(value, "__len__") and not isinstance(value, dict) and depth < 6:
        try:
            return [to_json(v, depth + 1) for v in value]
        except TypeError:
            pass
    if isinstance(value, dict) and depth < 6:
        return {str(k): to_json(v, depth + 1) for k, v in value.items()}
    return repr(value)


def _components(current):
    """The component names a value of this kind is written with."""
    if isinstance(current, mathutils.Color):
        return _CHANNELS[:3]
    if isinstance(current, mathutils.Quaternion):
        return ("w", "x", "y", "z")
    if isinstance(current, (mathutils.Vector, mathutils.Euler)):
        return _AXES[: len(current)]
    return None


def from_json(value, current, owner=None, name=None):
    """A JSON value as the property it is written into would take it; a partial object keeps the other components."""
    components = _components(current)
    if components is None and _is_array(current):
        components = _CHANNELS[: len(current)] if len(current) in (3, 4) and _is_color(owner, name) else _AXES[: len(current)]
    if components is not None:
        if isinstance(value, dict):
            unknown = [k for k in value if k.lower() not in components]
            if unknown:
                raise RequestError(f"'{name}' takes {', '.join(components)}; not {', '.join(unknown)}")
            lowered = {k.lower(): v for k, v in value.items()}
            return [_as_element(lowered[c], current[i], name) if c in lowered else current[i] for i, c in enumerate(components)]
        if isinstance(value, (list, tuple)):
            if len(value) != len(current):
                raise RequestError(f"'{name}' has {len(current)} components, not {len(value)}")
            return [_as_element(v, current[i], name) for i, v in enumerate(value)]
        raise RequestError(f"'{name}' is written as an object ({', '.join(components)}) or a list")
    if owner is not None and name is not None:
        prop = owner.bl_rna.properties.get(name)
        if prop is not None and prop.type == "POINTER" and isinstance(value, str):
            type_name = prop.fixed_type.bl_rna.identifier if prop.fixed_type else ""
            collection = getattr(bpy.data, _ID_COLLECTIONS.get(type_name, ""), None)
            found = collection.get(value) if collection is not None else None
            if found is None:
                raise RequestError(f"No {type_name or 'datablock'} named '{value}'")
            return found
    if isinstance(current, bool) and not isinstance(value, bool):
        raise RequestError(f"'{name}' is true or false")
    if isinstance(current, float) and isinstance(value, (int, float)) and not isinstance(value, bool):
        return float(value)
    return value


def _as_element(value, current, name):
    """One element as the array holds them: a boolean array (lock_location, use_axis) takes booleans, an integer array
    integers, the rest floats. Every element used to be made a float, which Blender refuses for the first two."""
    if isinstance(current, bool):
        if not isinstance(value, bool):
            raise RequestError(f"'{name}' holds true or false, not {value!r}")
        return value
    if isinstance(current, int):
        if isinstance(value, bool) or not isinstance(value, (int, float)) or float(value) != int(value):
            raise RequestError(f"'{name}' holds whole numbers, not {value!r}")
        return int(value)
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise RequestError(f"'{name}' holds numbers, not {value!r}")
    return float(value)


def _is_array(value):
    return isinstance(value, bpy.types.bpy_prop_array) or (
        hasattr(value, "__len__") and hasattr(value, "__getitem__") and not isinstance(value, (str, dict, bpy.types.bpy_prop_collection))
        and type(value).__name__ == "bpy_prop_array")


def _is_color(owner, name):
    if owner is None or name is None:
        return False
    try:
        prop = owner.bl_rna.properties.get(name)
        return prop is not None and prop.subtype in ("COLOR", "COLOR_GAMMA")
    except AttributeError:
        return False


# ---------------------------------------------------------------------------------------------------------------------
# Property paths: the dot path the AI wrote, walked on the object. A few short names for what is asked most, then
# Blender's own RNA: 'location.z', 'modifiers.Subdivision.levels', 'material.base_color', 'data.lens'.
# ---------------------------------------------------------------------------------------------------------------------

_ALIASES = {"position": "location", "rotation": "rotation_euler", "material": "active_material"}
# What the eye in the outliner sets (hide_get/hide_set), as two properties: 'hide', and its opposite 'visible'. The alias
# used to send 'visible' to 'hide' as it was: visible read false on a visible object, and setting it true hid it.
_HIDE_PROPERTIES = ("hide", "visible")
_PRINCIPLED = {
    "base_color": "Base Color", "metallic": "Metallic", "roughness": "Roughness", "alpha": "Alpha",
    "emission_color": "Emission Color", "emission_strength": "Emission Strength", "ior": "IOR",
}


def _principled(material):
    if material is None or not material.use_nodes or material.node_tree is None:
        return None
    for node in material.node_tree.nodes:
        if node.type == "BSDF_PRINCIPLED":
            return node
    return None


def _step(target, segment, obj):
    if target is obj and segment in _ALIASES:
        segment = _ALIASES[segment]
    if isinstance(target, bpy.types.bpy_prop_collection):
        found = target.get(segment)
        if found is None and segment.isdigit() and int(segment) < len(target):
            found = target[int(segment)]
        if found is None:
            raise RequestError(f"No '{segment}' in {_describe(target)}; there are: {', '.join(i.name for i in target[:20] if hasattr(i, 'name'))}")
        return found
    if isinstance(target, bpy.types.Material) and segment in _PRINCIPLED:
        bsdf = _principled(target)
        if bsdf is not None:
            return bsdf.inputs[_PRINCIPLED[segment]]
    if hasattr(target, segment):
        return getattr(target, segment)
    raise RequestError(f"{_describe(target)} has no '{segment}'")


def _describe(target):
    if isinstance(target, bpy.types.ID):
        return f"{type(target).__name__} '{target.name}'"
    return type(target).__name__


def resolve(obj, dotted):
    """(owner, name): the object the last segment is read from or written into, and that segment."""
    if not isinstance(dotted, str) or not dotted or any(part == "" for part in dotted.split(".")):
        raise RequestError(f"'{dotted}' is not a property path: dot-separated names, 'location.z'")
    parts = dotted.split(".")
    target = obj
    for segment in parts[:-1]:
        target = _step(target, segment, obj)
    last = parts[-1]
    if target is obj and last in _ALIASES:
        last = _ALIASES[last]
    if isinstance(target, bpy.types.Material) and last in _PRINCIPLED and _principled(target) is not None:
        return _principled(target).inputs[_PRINCIPLED[last]], "default_value"
    return target, last


def read(obj, dotted):
    owner, name = resolve(obj, dotted)
    if owner is obj and name in _HIDE_PROPERTIES:
        return obj.hide_get() == (name == "hide")
    if isinstance(owner, bpy.types.bpy_prop_collection):
        return _step(owner, name, obj)
    if _is_array(owner) and name in _CHANNELS + _AXES:
        index = (_CHANNELS if name in _CHANNELS else _AXES).index(name)
        return owner[index]
    if not hasattr(owner, name):
        raise RequestError(f"{_describe(owner)} has no '{name}'")
    return getattr(owner, name)


def write(obj, dotted, value):
    owner, name = resolve(obj, dotted)
    if owner is obj and name in _HIDE_PROPERTIES:
        if not isinstance(value, bool):
            raise RequestError(f"'{name}' is true or false")
        obj.hide_set(value if name == "hide" else not value)
        return
    if _is_array(owner) and name in _CHANNELS + _AXES:
        index = (_CHANNELS if name in _CHANNELS else _AXES).index(name)
        owner[index] = float(value)
        return
    if isinstance(owner, (mathutils.Vector, mathutils.Euler, mathutils.Color, mathutils.Quaternion)):
        if not hasattr(owner, name):
            raise RequestError(f"{type(owner).__name__} has no '{name}'")
        setattr(owner, name, float(value))
        return
    if not hasattr(owner, name):
        raise RequestError(f"{_describe(owner)} has no '{name}'")
    current = getattr(owner, name)
    try:
        setattr(owner, name, from_json(value, current, owner, name))
    except (TypeError, ValueError, AttributeError) as e:
        raise RequestError(f"'{dotted}' was not written: {e}") from None


# What inspect lists: the object's own few, then each modifier's, the material's and the camera's or light's.
_OBJECT_PROPERTIES = (
    "name", "location", "rotation_mode", "rotation_euler", "scale", "dimensions", "parent", "hide", "hide_render",
    "display_type", "color", "active_material", "data",
)
_SIMPLE = {"BOOLEAN", "INT", "FLOAT", "STRING", "ENUM"}


def _simple_properties(struct, prefix, skip=()):
    out = []
    for prop in struct.bl_rna.properties:
        ident = prop.identifier
        if ident in ("rna_type", "name") or ident in skip or prop.type not in _SIMPLE:
            continue
        try:
            value = getattr(struct, ident)
        except AttributeError:
            continue
        out.append({
            "name": prefix + ident,
            "type": prop.type.lower() if not getattr(prop, "is_array", False) else f"{prop.type.lower()}[{prop.array_length}]",
            "canRead": True,
            "canWrite": not prop.is_readonly,
            "value": to_json(value),
        })
    return out


def properties_of(obj):
    out = []
    for name in _OBJECT_PROPERTIES:
        if name == "rotation_euler" and obj.rotation_mode == "QUATERNION":
            name = "rotation_quaternion"
        value = obj.hide_get() if name == "hide" else getattr(obj, name)
        prop = obj.bl_rna.properties.get(name)
        kind = type(value).__name__ if not isinstance(value, bpy.types.ID) else type(value).__name__
        writable = name == "hide" or (prop is not None and not prop.is_readonly)
        out.append({"name": name, "type": kind, "canRead": True, "canWrite": writable, "value": to_json(value)})
    for modifier in obj.modifiers:
        out += _simple_properties(modifier, f"modifiers.{modifier.name}.", skip=("is_override_data", "persistent_uid"))
    material = obj.active_material
    bsdf = _principled(material)
    if bsdf is not None:
        for short, socket in _PRINCIPLED.items():
            if socket in bsdf.inputs:
                out.append({"name": f"material.{short}", "type": "color" if "color" in short else "float",
                            "canRead": True, "canWrite": True, "value": to_json(bsdf.inputs[socket].default_value)})
    if obj.type in ("CAMERA", "LIGHT") and obj.data is not None:
        out += _simple_properties(obj.data, "data.")
    if obj.type == "MESH" and obj.data is not None:
        stats = exporters.mesh_stats(obj)
        if stats is not None:
            out.append({"name": "data.vertices", "type": "count", "canRead": True, "canWrite": False, "value": stats["vertices"]})
            out.append({"name": "data.polygons", "type": "count", "canRead": True, "canWrite": False, "value": stats["polygons"]})
            out.append({"name": "data.triangles", "type": "count", "canRead": True, "canWrite": False, "value": stats["triangles"]})
            out.append({"name": "data.uv_layers", "type": "list", "canRead": True, "canWrite": False, "value": stats["uv_layers"]})
            out.append({"name": "data.color_attributes", "type": "list", "canRead": True, "canWrite": False, "value": stats["color_attributes"]})
            out.append({"name": "bounds_min", "type": "vector3", "canRead": True, "canWrite": False, "value": stats["bounds_min"]})
            out.append({"name": "bounds_max", "type": "vector3", "canRead": True, "canWrite": False, "value": stats["bounds_max"]})
            out.append({"name": "has_unapplied_scale", "type": "boolean", "canRead": True, "canWrite": False, "value": stats["has_unapplied_scale"]})
    return out


def components_of(obj):
    out = [{"name": m.name, "type": m.type.title(), "enabled": m.show_viewport} for m in obj.modifiers]
    out += [{"name": c.name, "type": c.type.title(), "enabled": not c.mute} for c in obj.constraints]
    return out


# ---------------------------------------------------------------------------------------------------------------------
# Methods: what call_method can run on an object, listed by inspect with include_methods.
# ---------------------------------------------------------------------------------------------------------------------

def _p(name, kind, optional=False):
    return {"name": name, "type": kind, "optional": optional}


_METHODS = [
    {"name": "export_glb", "returnType": "object", "parameters": [_p("path", "string"), _p("options", "object", True)]},
    {"name": "export_fbx", "returnType": "object", "parameters": [_p("path", "string"), _p("options", "object", True)]},
    {"name": "export_batch", "returnType": "object", "parameters": [_p("output_dir", "string"), _p("options", "object", True)]},
    {"name": "export_script", "returnType": "object", "parameters": [_p("path", "string"), _p("options", "object", True)]},
    {"name": "get_history", "returnType": "object", "parameters": []},
    {"name": "clear_history", "returnType": "void", "parameters": []},
    {"name": "add_modifier", "returnType": "string", "parameters": [_p("type", "string"), _p("name", "string", True)]},
    {"name": "apply_modifier", "returnType": "void", "parameters": [_p("name", "string")]},
    {"name": "apply_transforms", "returnType": "object", "parameters": [_p("location", "bool", True), _p("rotation", "bool", True), _p("scale", "bool", True)]},
    {"name": "create_lod", "returnType": "object", "parameters": [_p("ratio", "float", True), _p("name", "string", True), _p("apply_existing", "bool", True)]},
    {"name": "bake_textures", "returnType": "object", "parameters": [_p("output_dir", "string"), _p("options", "object", True)]},
    {"name": "assign_material", "returnType": "string", "parameters": [_p("name", "string"), _p("create", "bool", True)]},
    {"name": "shade_smooth", "returnType": "void", "parameters": []},
    {"name": "shade_flat", "returnType": "void", "parameters": []},
    {"name": "look_at", "returnType": "void", "parameters": [_p("target", "vector3")]},
    {"name": "duplicate", "returnType": "string", "parameters": [_p("name", "string", True)]},
]

_SCENE_METHODS = [
    {"name": "export_batch", "returnType": "object", "parameters": [_p("output_dir", "string"), _p("options", "object", True)]},
    {"name": "export_script", "returnType": "object", "parameters": [_p("path", "string"), _p("options", "object", True)]},
    {"name": "get_history", "returnType": "object", "parameters": []},
    {"name": "clear_history", "returnType": "void", "parameters": []},
]


def _is_virtual_scene(path):
    return path == "/Scene" and bpy.data.objects.get("Scene") is None


def _scene_properties():
    scene = _scene()
    return [
        {"name": "name", "type": "string", "canRead": True, "canWrite": False, "value": scene.name},
        {"name": "filepath", "type": "string", "canRead": True, "canWrite": False, "value": bpy.data.filepath or ""},
        {"name": "camera", "type": "Camera", "canRead": True, "canWrite": True, "value": path_of(scene.camera) if scene.camera else None},
        {"name": "render.engine", "type": "enum", "canRead": True, "canWrite": True, "value": scene.render.engine},
        {"name": "render.resolution_x", "type": "int", "canRead": True, "canWrite": True, "value": scene.render.resolution_x},
        {"name": "render.resolution_y", "type": "int", "canRead": True, "canWrite": True, "value": scene.render.resolution_y},
        {"name": "render.film_transparent", "type": "boolean", "canRead": True, "canWrite": True, "value": scene.render.film_transparent},
        {"name": "view_settings.view_transform", "type": "enum", "canRead": True, "canWrite": True, "value": scene.view_settings.view_transform},
        {"name": "collections", "type": "list", "canRead": True, "canWrite": False, "value": [c.name for c in bpy.data.collections]},
    ]


def _call_scene(method, args, recorder):
    args = list(args or [])
    if method == "export_batch":
        out_dir = args[0] if args else None
        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else {}
        return exporters.export_batch(out_dir, opts)
    if method == "export_script":
        path = args[0] if args else None
        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else {}
        return recorder.export(path, opts)
    if method == "get_history":
        return recorder.summary()
    if method == "clear_history":
        recorder.clear()
        return None
    raise RequestError(f"'/Scene' has no method '{method}'; available: export_batch, export_script, get_history, clear_history")


def call(obj, method, args, recorder=None):
    args = list(args or [])
    if method == "export_glb":
        opts = exporters._parse_export_options(args[1] if len(args) > 1 else None, args[2] if len(args) > 2 else None)
        return exporters.export_glb(obj, args[0] if args else None, opts)
    if method == "export_fbx":
        opts = exporters._parse_export_options(args[1] if len(args) > 1 else None, args[2] if len(args) > 2 else None)
        return exporters.export_fbx(obj, args[0] if args else None, opts)
    if method == "export_batch":
        out_dir = args[0] if args else None
        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else {}
        return exporters.export_batch(out_dir, opts, fallback_parent=obj)
    if method == "export_script":
        if recorder is None:
            raise RequestError("Session recorder is not active")
        path = args[0] if args else None
        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else {}
        return recorder.export(path, opts)
    if method == "get_history":
        return recorder.summary() if recorder is not None else {"step_count": 0, "steps": []}
    if method == "clear_history":
        if recorder is not None:
            recorder.clear()
        return None
    if method == "apply_transforms":
        loc = bool(args[0]) if len(args) > 0 else False
        rot = bool(args[1]) if len(args) > 1 else True
        scl = bool(args[2]) if len(args) > 2 else True
        return exporters.apply_transforms(obj, loc, rot, scl)
    if method == "create_lod":
        ratio = args[0] if len(args) > 0 and args[0] is not None else 0.4
        lod_name = args[1] if len(args) > 1 else None
        apply_existing = bool(args[2]) if len(args) > 2 else True
        result = exporters.create_lod(obj, ratio, lod_name, apply_existing)
        lod_obj = bpy.data.objects.get(result["name"])
        if lod_obj is not None:
            result["path"] = path_of(lod_obj)
        return result
    if method == "bake_textures":
        out_dir = args[0] if args else None
        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else {}
        return exporters.bake_textures(obj, out_dir, opts)
    if method == "add_modifier":
        if not args:
            raise RequestError("add_modifier needs a type: SUBSURF, BEVEL, MIRROR, ARRAY, SOLIDIFY, ...")
        kind = str(args[0]).upper()
        try:
            modifier = obj.modifiers.new(name=str(args[1]) if len(args) > 1 and args[1] else kind.title(), type=kind)
        except TypeError as e:
            raise RequestError(f"'{args[0]}' is not a modifier type: {e}") from None
        return modifier.name
    if method == "apply_modifier":
        name = str(args[0]) if args else ""
        if obj.modifiers.get(name) is None:
            raise RequestError(f"'{obj.name}' has no modifier '{name}'")
        with exporters.selected_only([obj]):
            bpy.ops.object.modifier_apply(modifier=name)
        return None
    if method == "assign_material":
        name = str(args[0]) if args else ""
        material = bpy.data.materials.get(name)
        if material is None:
            if not (len(args) > 1 and args[1]):
                raise RequestError(f"No material '{name}' (pass create true to make it)")
            material = bpy.data.materials.new(name)
            material.use_nodes = True
        if obj.data is None or not hasattr(obj.data, "materials"):
            raise RequestError(f"'{obj.name}' ({obj.type}) takes no material")
        if len(obj.material_slots) == 0:
            obj.data.materials.append(material)
        else:
            obj.active_material = material
        return material.name
    if method in ("shade_smooth", "shade_flat"):
        if obj.type != "MESH":
            raise RequestError(f"'{obj.name}' is not a mesh")
        for polygon in obj.data.polygons:
            polygon.use_smooth = method == "shade_smooth"
        obj.data.update()
        return None
    if method == "look_at":
        target = args[0] if args else None
        point = mathutils.Vector(from_json(target, mathutils.Vector((0.0, 0.0, 0.0)), name="target")) if target is not None else None
        if point is None:
            raise RequestError("look_at needs a point {x, y, z}")
        direction = point - obj.matrix_world.translation
        # Cameras and lights look down their -Z, with +Y up.
        obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        return None
    if method == "duplicate":
        copy = obj.copy()
        if obj.data is not None:
            copy.data = obj.data.copy()
        if args and args[0]:
            copy.name = str(args[0])
        for collection in obj.users_collection:
            collection.objects.link(copy)
        return path_of(copy)
    raise RequestError(f"'{obj.name}' has no method '{method}'; inspect with include_methods lists them")


# ---------------------------------------------------------------------------------------------------------------------
# Creating objects without operators: an operator needs a window and an area the timer does not have.
# ---------------------------------------------------------------------------------------------------------------------

def _mesh(kind, name):
    import bmesh

    bm = bmesh.new()
    try:
        if kind == "cube":
            bmesh.ops.create_cube(bm, size=2.0)
        elif kind in ("sphere", "uvsphere"):
            bmesh.ops.create_uvsphere(bm, u_segments=32, v_segments=16, radius=1.0)
        elif kind in ("icosphere",):
            bmesh.ops.create_icosphere(bm, subdivisions=2, radius=1.0)
        elif kind == "plane":
            bmesh.ops.create_grid(bm, x_segments=1, y_segments=1, size=1.0)
        elif kind == "cylinder":
            bmesh.ops.create_cone(bm, cap_ends=True, segments=32, radius1=1.0, radius2=1.0, depth=2.0)
        elif kind == "cone":
            bmesh.ops.create_cone(bm, cap_ends=True, segments=32, radius1=1.0, radius2=0.0, depth=2.0)
        elif kind in ("monkey", "suzanne"):
            bmesh.ops.create_monkey(bm)
        else:
            return None
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        return mesh
    finally:
        bm.free()


_LIGHTS = {"light": "POINT", "pointlight": "POINT", "sunlight": "SUN", "sun": "SUN", "spotlight": "SPOT", "spot": "SPOT",
           "arealight": "AREA", "area": "AREA"}


def create(kind, name, parent_path):
    kind_key = (kind or "empty").replace("_", "").replace(" ", "").lower()
    name = name or (kind or "Empty").title()
    parent = object_at(parent_path) if parent_path not in (None, "", "/") else None
    if kind_key in ("empty", "object", "node"):
        data = None
    elif kind_key == "camera":
        data = bpy.data.cameras.new(name)
    elif kind_key in _LIGHTS:
        data = bpy.data.lights.new(name, _LIGHTS[kind_key])
    else:
        data = _mesh(kind_key, name)
        if data is None:
            raise RequestError(f"'{kind}' is not something the plug creates: Empty, Cube, Sphere, IcoSphere, Plane, "
                               "Cylinder, Cone, Monkey, Camera, Light, SunLight, SpotLight, AreaLight")
    obj = bpy.data.objects.new(name, data)
    collection = parent.users_collection[0] if parent is not None and parent.users_collection else _scene().collection
    collection.objects.link(obj)
    if parent is not None:
        obj.parent = parent
    return node_info(obj)


def delete(obj, recursive):
    doomed = [obj] + (list(obj.children_recursive) if recursive else [])
    if not recursive:
        for child in obj.children:
            world = child.matrix_world.copy()
            child.parent = obj.parent
            child.matrix_world = world
    for o in reversed(doomed):
        bpy.data.objects.remove(o, do_unlink=True)
    return True


def query(kind, name, tag, limit, include_inactive):
    out = []
    pattern = name.lower() if isinstance(name, str) and name else None
    kind_l = kind.lower() if isinstance(kind, str) and kind else None
    limit = limit if isinstance(limit, int) and limit > 0 else 50
    for obj in _scene().objects:
        if not include_inactive and not _visible(obj):
            continue
        if pattern and not fnmatch.fnmatchcase(obj.name.lower(), pattern):
            continue
        if kind_l and not _is_kind(obj, kind_l):
            continue
        if tag and not any(c.name == tag for c in obj.users_collection):
            continue
        out.append(node_info(obj))
        if len(out) >= limit:
            break
    return out


def _is_kind(obj, kind):
    """A type is the object's (Mesh, Camera), its data's (PointLight), or one of its modifiers' or constraints'."""
    if obj.type.lower() == kind or (obj.data is not None and type(obj.data).__name__.lower() == kind):
        return True
    return any(m.type.lower() == kind or type(m).__name__.lower() == kind for m in obj.modifiers) or \
        any(c.type.lower() == kind for c in obj.constraints)


# ---------------------------------------------------------------------------------------------------------------------
# execute and evaluate: Python, with bpy at hand.
# ---------------------------------------------------------------------------------------------------------------------

def _globals(log):
    return {
        "__name__": "__aker__", "bpy": bpy, "C": bpy.context, "D": bpy.data, "mathutils": mathutils,
        "Vector": mathutils.Vector, "Euler": mathutils.Euler, "Matrix": mathutils.Matrix,
        "Quaternion": mathutils.Quaternion, "Color": mathutils.Color, "scene": _scene(),
        "find": lambda path: object_at(path, required=False), "path_of": path_of, "log": log,
    }


def execute(code, timeout_ms):
    return script.execute(code, timeout_ms, _globals, to_json)


def evaluate(expressions, timeout_ms):
    """Every expression in the same frame, each its own error."""
    return script.evaluate(expressions, timeout_ms, _globals(lambda *a: None), to_json)


# ---------------------------------------------------------------------------------------------------------------------
# Capture: 'game' is the scene's camera, rendered; 'scene' is the 3D viewport, or the camera when there is no window.
# ---------------------------------------------------------------------------------------------------------------------

def _view3d():
    # A background Blender keeps the startup file's screens, but has no OpenGL to draw them with.
    if bpy.app.background:
        return None
    wm = bpy.context.window_manager
    for window in (wm.windows if wm else []):
        for area in window.screen.areas:
            if area.type == "VIEW_3D":
                region = next((r for r in area.regions if r.type == "WINDOW"), None)
                if region is not None:
                    return window, area, region
    return None


def _resolve_render_engine(name):
    if not name:
        return None
    key = str(name).strip().upper()
    if key in ("EEVEE", "BLENDER_EEVEE", "BLENDER_EEVEE_NEXT"):
        # Blender 4.2-4.5 uses BLENDER_EEVEE_NEXT; 4.1 and 5.x use BLENDER_EEVEE.
        candidates = ("BLENDER_EEVEE_NEXT", "BLENDER_EEVEE")
    elif key in ("WORKBENCH", "BLENDER_WORKBENCH"):
        candidates = ("BLENDER_WORKBENCH",)
    elif key == "CYCLES":
        candidates = ("CYCLES",)
    else:
        candidates = (key,)
    scene = _scene()
    saved = scene.render.engine
    for cand in candidates:
        try:
            scene.render.engine = cand
            return cand
        except (TypeError, ValueError):
            pass
    scene.render.engine = saved
    raise RequestError(f"Unsupported render_engine '{name}'; use EEVEE, WORKBENCH, or CYCLES")


@contextlib.contextmanager
def _focus_camera(focus_path):
    """Creates a temporary camera framing `focus_path`'s world bounding box at a 3/4 isometric angle, then cleans it up."""
    target = object_at(focus_path)
    bounds = exporters.world_bounds(target)
    if bounds is not None:
        mn = mathutils.Vector((bounds[0]["x"], bounds[0]["y"], bounds[0]["z"]))
        mx = mathutils.Vector((bounds[1]["x"], bounds[1]["y"], bounds[1]["z"]))
        center = (mn + mx) * 0.5
        radius = max((mx - mn).length * 0.5, 0.25)
    else:
        center = target.matrix_world.translation.copy()
        radius = 1.0

    cam_data = bpy.data.cameras.new("__aker_focus_cam")
    cam_data.lens = 50.0
    cam_obj = bpy.data.objects.new("__aker_focus_cam", cam_data)
    _scene().collection.objects.link(cam_obj)

    # 3/4 isometric view: 45 deg azimuth, ~32 deg elevation, comfortable padding around the bounding sphere.
    direction = mathutils.Vector((1.0, -1.0, 0.78)).normalized()
    distance = radius * 3.1
    cam_obj.location = center + direction * distance
    cam_obj.rotation_euler = (center - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
    try:
        yield cam_obj
    finally:
        bpy.data.objects.remove(cam_obj, do_unlink=True)
        bpy.data.cameras.remove(cam_data, do_unlink=True)


def capture(params):
    if isinstance(params, str):
        params = {"view": params}
    params = params or {}
    view = params.get("view") or "game"
    focus_object = params.get("focus_object")
    has_render_overrides = any(
        params.get(k) is not None
        for k in ("focus_object", "view_transform", "render_engine", "width", "height", "samples", "camera", "transparent", "full_resolution")
    )

    fd, path = tempfile.mkstemp(prefix="akermcp-", suffix=".png")
    os.close(fd)
    try:
        # Use OpenGL viewport capture only when explicitly asked for view="scene" with no render/camera overrides.
        target = _view3d() if (view == "scene" and not has_render_overrides) else None
        if target is not None:
            window, area, region = target
            with bpy.context.temp_override(window=window, area=area, region=region):
                bpy.ops.render.opengl(write_still=False, view_context=True)
        else:
            _render_camera(params)
        image = bpy.data.images.get("Render Result")
        if image is None:
            raise RequestError("Blender rendered no image")
        _save_png(image, path)
        with open(path, "rb") as f:
            data = f.read()
    finally:
        try:
            os.remove(path)
        except OSError:
            pass
    return {"mime": "image/png", "data": base64.b64encode(data).decode("ascii")}


def _save_png(image, path):
    """The render saved as a PNG, whatever the scene's output format (save_render writes that one: a JPEG or an EXR
    labelled image/png, which the server could not decode). The scene's settings are put back after."""
    settings = _scene().render.image_settings
    saved = (settings.file_format, settings.color_mode, settings.color_depth)
    try:
        settings.file_format = "PNG"
        settings.color_mode = "RGBA"
        settings.color_depth = "8"
        image.save_render(path)
    finally:
        settings.file_format, settings.color_mode, settings.color_depth = saved


def _render_camera(params):
    """Renders from the scene camera (or explicit camera / temporary focus_object camera) with optional per-capture
    overrides. Defaults view_transform to 'Standard' so albedo colors match game output instead of AgX tone-mapping;
    pass view_transform='scene' to keep the scene's own transform. Every scene setting is restored afterwards."""
    scene = _scene()
    render = scene.render
    saved_res = (render.resolution_x, render.resolution_y, render.resolution_percentage)
    saved_engine = render.engine
    saved_vt = scene.view_settings.view_transform
    saved_transparent = render.film_transparent
    saved_camera = scene.camera
    saved_samples = None
    samples_target = None

    with contextlib.ExitStack() as stack:
        try:
            if params.get("focus_object"):
                scene.camera = stack.enter_context(_focus_camera(params["focus_object"]))
            elif params.get("camera"):
                cam = object_at(params["camera"])
                if cam.type != "CAMERA":
                    raise RequestError(f"'{params['camera']}' is a {cam.type}, not a Camera")
                scene.camera = cam

            if scene.camera is None:
                raise RequestError("The scene has no camera to render from: add one, set scene.camera, or pass focus_object/camera")

            if params.get("render_engine"):
                _resolve_render_engine(params["render_engine"])

            # Default to Standard view transform for visual color comparisons against reference images / game output.
            vt = params.get("view_transform")
            if vt is None:
                vt = "Standard"
            if str(vt).strip().lower() != "scene":
                try:
                    scene.view_settings.view_transform = str(vt).strip()
                except (TypeError, ValueError) as e:
                    raise RequestError(f"Invalid view_transform '{vt}' (try Standard, AgX, Filmic, Raw, or scene): {e}") from None

            if params.get("transparent") is not None:
                render.film_transparent = bool(params["transparent"])

            req_w = params.get("width")
            req_h = params.get("height")
            if req_w is not None or req_h is not None:
                if req_w is not None:
                    render.resolution_x = max(64, min(4096, int(req_w)))
                if req_h is not None:
                    render.resolution_y = max(64, min(4096, int(req_h)))
                render.resolution_percentage = 100
            elif not params.get("full_resolution"):
                width = render.resolution_x * render.resolution_percentage / 100
                if width > 1280:
                    render.resolution_percentage = max(1, int(100 * 1280 / render.resolution_x))

            req_samples = params.get("samples")
            if render.engine.startswith("BLENDER_EEVEE") and hasattr(scene, "eevee"):
                samples_target = (scene.eevee, "taa_render_samples")
            elif render.engine == "CYCLES" and hasattr(scene, "cycles"):
                samples_target = (scene.cycles, "samples")
            if samples_target is not None:
                saved_samples = getattr(*samples_target)
                target_samples = max(1, min(256, int(req_samples))) if req_samples is not None else min(saved_samples, 16)
                setattr(samples_target[0], samples_target[1], target_samples)

            bpy.ops.render.render(write_still=False)
        finally:
            render.resolution_x, render.resolution_y, render.resolution_percentage = saved_res
            render.engine = saved_engine
            scene.view_settings.view_transform = saved_vt
            render.film_transparent = saved_transparent
            scene.camera = saved_camera
            if samples_target is not None and saved_samples is not None:
                setattr(samples_target[0], samples_target[1], saved_samples)


# ---------------------------------------------------------------------------------------------------------------------
# Play: the timeline, run by the plug's own clock (in a window or in the background alike).
# ---------------------------------------------------------------------------------------------------------------------

class Playback:
    def __init__(self):
        self.playing = False
        self.paused = False
        self.start_frame = 0
        self._clock = 0.0
        self._clock_frame = 0

    def fps(self):
        render = _scene().render
        return render.fps / (render.fps_base or 1.0)

    def state(self):
        scene = _scene()
        return {
            "isPlaying": self.playing, "isPaused": self.playing and self.paused,
            "time": (scene.frame_current - scene.frame_start) / self.fps(), "frameCount": scene.frame_current,
            "fps": self.fps(),
        }

    def enter(self):
        if not self.playing:
            self.start_frame = _scene().frame_current
        self.playing, self.paused = True, False
        self._restart_clock()
        return self.state()

    def exit(self):
        # As Blender's own Esc during playback: back to the frame it started from.
        if self.playing:
            _scene().frame_set(self.start_frame)
        self.playing, self.paused = False, False
        return self.state()

    def pause(self, paused):
        self.paused = bool(paused)
        self._restart_clock()
        return self.state()

    def step(self, frames):
        scene = _scene()
        scene.frame_set(self._wrap(scene.frame_current + max(1, int(frames))))
        self._restart_clock()
        return self.state()

    def tick(self):
        if not self.playing or self.paused:
            return
        due = self._clock_frame + int((time.monotonic() - self._clock) * self.fps())
        scene = _scene()
        if due != scene.frame_current:
            scene.frame_set(self._wrap(due))
            if due > scene.frame_end:
                self._restart_clock()

    def _wrap(self, frame):
        scene = _scene()
        span = scene.frame_end - scene.frame_start + 1
        return scene.frame_start + (frame - scene.frame_start) % span if frame > scene.frame_end else frame

    def _restart_clock(self):
        self._clock = time.monotonic()
        self._clock_frame = _scene().frame_current


# ---------------------------------------------------------------------------------------------------------------------
# The engine, for the core
# ---------------------------------------------------------------------------------------------------------------------

def _seed_rngs(seed):
    """Seeds Python's random, Blender's mathutils.noise, and numpy (if installed) so live sessions match exported scripts."""
    random.seed(seed)
    try:
        mathutils.noise.seed_set(seed)
    except Exception:
        pass
    try:
        import numpy as _np
        _np.random.seed(seed)
    except ImportError:
        pass


class BlenderEngine:
    """What the core's Plug serves: Blender's hello, its methods, and the timeline's clock at every update()."""

    def __init__(self):
        sys.dont_write_bytecode = True
        self._play = Playback()
        blend_base = os.environ.get("AKER_MCP_BLEND_BASE") or (bpy.data.filepath or None)
        self._recorder = SessionRecorder(blend_base=blend_base)
        _seed_rngs(self._recorder.seed)

    def hello(self):
        project = os.path.dirname(bpy.data.filepath) if bpy.data.filepath else None
        return {
            "engine": "Blender", "version": bpy.app.version_string, "language": "python",
            "capabilities": ["execute", "capture", "capture_options", "play", "selection", "scene_files"],
            "project": project, "window": "Blender", "pid": os.getpid(),
        }

    def tick(self):
        self._play.tick()

    def dispatch(self, method, p):
        if method == "scene.roots":
            return [node_info(o) for o in _scene().objects if o.parent is None]
        if method == "scene.node":
            path = p.get("path")
            if _is_virtual_scene(path):
                return {"path": "/Scene", "name": "Scene", "type": "Scene"}
            obj = object_at(path, required=False)
            return node_info(obj) if obj is not None else None
        if method == "scene.children":
            if _is_virtual_scene(p.get("path")):
                return [node_info(o) for o in _scene().objects if o.parent is None]
            return [node_info(c) for c in object_at(p.get("path")).children if _in_scene(c)]
        if method == "scene.query":
            return query(p.get("type"), p.get("name"), p.get("tag"), p.get("max"), bool(p.get("includeInactive")))
        if method == "scene.create":
            node = create(p.get("type"), p.get("name"), p.get("parent"))
            self._recorder.record_create(p.get("type"), p.get("name"), p.get("parent"))
            self._undo_step(f"AkerMCP: create {node['path']}")
            return node
        if method == "scene.delete":
            recursive = p.get("recursive") is not False
            deleted = delete(object_at(p.get("path")), recursive)
            self._recorder.record_delete(p.get("path"), recursive)
            self._undo_step(f"AkerMCP: delete {p.get('path')}")
            return deleted
        if method == "scene.count":
            return len(_scene().objects)
        if method == "scene.current":
            return bpy.data.filepath or None
        if method == "scene.new":
            bpy.ops.wm.read_factory_settings(use_empty=False)
            self._recorder.reset_clean(empty=False)
            _seed_rngs(self._recorder.seed)
            save_path = p.get("savePath")
            if save_path:
                full = exporters._export_path(save_path, ".blend")
                bpy.ops.wm.save_as_mainfile(filepath=full)
                return {"scenePath": full, "message": f"Created clean Blender scene and saved to {full}"}
            return {"scenePath": "", "message": "Created clean factory-startup Blender scene (session recorder reset)"}
        if method == "scene.open":
            target = str(p.get("path") or "").strip()
            if not target:
                raise RequestError("open_scene needs a .blend file path")
            full = os.path.abspath(target)
            if not os.path.exists(full):
                raise RequestError(f"Blend file not found: {full}")
            bpy.ops.wm.open_mainfile(filepath=full)
            self._recorder.mark_blend_base(full)
            return {"scenePath": full, "message": f"Opened {full}"}
        if method == "scene.save":
            target = str(p.get("path") or "").strip()
            if target:
                full = exporters._export_path(target, ".blend")
                bpy.ops.wm.save_as_mainfile(filepath=full)
                return {"scenePath": full, "message": f"Saved {full}"}
            if not bpy.data.filepath:
                raise RequestError("save_scene needs a path because this .blend has not been saved yet")
            bpy.ops.wm.save_mainfile()
            return {"scenePath": bpy.data.filepath, "message": f"Saved {bpy.data.filepath}"}
        if method == "node.properties":
            if _is_virtual_scene(p.get("path")):
                return _scene_properties()
            return properties_of(object_at(p.get("path")))
        if method == "node.methods":
            if _is_virtual_scene(p.get("path")):
                return _SCENE_METHODS
            object_at(p.get("path"))
            return _METHODS
        if method == "node.components":
            if _is_virtual_scene(p.get("path")):
                return []
            return components_of(object_at(p.get("path")))
        if method == "node.get":
            if _is_virtual_scene(p.get("path")):
                return to_json(read(_scene(), p.get("property")))
            return to_json(read(object_at(p.get("path")), p.get("property")))
        if method == "node.set":
            if _is_virtual_scene(p.get("path")):
                write(_scene(), p.get("property"), p.get("value"))
                self._recorder.record_set("/Scene", p.get("property"), p.get("value"))
                self._undo_step(f"AkerMCP: /Scene {p.get('property')}")
                return None
            write(object_at(p.get("path")), p.get("property"), p.get("value"))
            self._recorder.record_set(p.get("path"), p.get("property"), p.get("value"))
            self._undo_step(f"AkerMCP: {p.get('path')} {p.get('property')}")
            return None
        if method == "node.call":
            if _is_virtual_scene(p.get("path")):
                result = _call_scene(p.get("method"), p.get("args"), self._recorder)
                if p.get("method") == "export_batch":
                    self._recorder.record_call("/Scene", p.get("method"), p.get("args"))
                return to_json(result)
            result = call(object_at(p.get("path")), p.get("method"), p.get("args"), self._recorder)
            self._recorder.record_call(p.get("path"), p.get("method"), p.get("args"))
            self._undo_step(f"AkerMCP: {p.get('method')}")
            return to_json(result)
        if method == "execute":
            code = str(p.get("code") or "")
            result = execute(code, script.timeout_of(p))
            if isinstance(result, dict) and result.get("success") is True:
                self._recorder.record_execute(code)
            self._undo_step("AkerMCP: execute")
            return result
        if method == "evaluate":
            return evaluate(list(p.get("expressions") or []), script.timeout_of(p))
        if method == "capture":
            return capture(p)
        if method == "play.state":
            return self._play.state()
        if method == "play.enter":
            return self._play.enter()
        if method == "play.exit":
            return self._play.exit()
        if method == "play.pause":
            return self._play.pause(p.get("paused") is not False)
        if method == "play.step":
            return self._play.step(p.get("frames") or 1)
        if method == "editor.selection.get":
            active = bpy.context.view_layer.objects.active
            return path_of(active) if active is not None and _in_scene(active) else None
        if method == "editor.selection.set":
            obj = object_at(p.get("path"))
            for o in _scene().objects:
                o.select_set(False)
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            return None
        raise RequestError(f"Blender's plug does not serve '{method}'")

    @staticmethod
    def _undo_step(message):
        # Each change the AI makes is one step of Blender's undo, as an edit by hand is. Without a window there is no
        # undo history, and the operator says so: nothing to do then.
        if bpy.app.background:
            return
        try:
            bpy.ops.ed.undo_push(message=message)
        except RuntimeError:
            pass



def Plug(url, on_status=None):
    """The plug for Blender: the core's, serving Blender."""
    return rpc.Plug(url, BlenderEngine(), on_status)
