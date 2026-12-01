# The plug: Blender's side of the `aker-mcp remote` protocol (docs/remote.md). It connects to the bridge over a local
# WebSocket on a thread of its own, and every request runs on Blender's main thread, in update(): the addon calls it
# from a timer, a background script from its own loop. bpy is never touched from another thread.
import ast
import base64
import contextlib
import fnmatch
import io
import json
import math
import os
import queue
import sys
import tempfile
import threading
import time
import traceback

import bpy
import mathutils

from .ws import Refused, WebSocket, WebSocketError

PROTOCOL = 1
_OUTPUT_LIMIT = 64 * 1024


class RequestError(Exception):
    """A request the plug refuses: its message is the tool's error, as the AI reads it."""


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
    if hasattr(value, "__len__") and not isinstance(value, dict) and depth < 3:
        try:
            return [to_json(v, depth + 1) for v in value]
        except TypeError:
            pass
    if isinstance(value, dict) and depth < 3:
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
            return [float(lowered[c]) if c in lowered else float(current[i]) for i, c in enumerate(components)]
        if isinstance(value, (list, tuple)):
            if len(value) != len(current):
                raise RequestError(f"'{name}' has {len(current)} components, not {len(value)}")
            return [float(v) for v in value]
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

_ALIASES = {"position": "location", "rotation": "rotation_euler", "material": "active_material", "visible": "hide"}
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


class _Hidden:
    """'hide' on an object: what the eye in the outliner sets (hide_get/hide_set), as a property."""

    def __init__(self, obj):
        self.obj = obj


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
    if owner is obj and name == "hide":
        return obj.hide_get()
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
    if owner is obj and name == "hide":
        obj.hide_set(bool(value))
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
        out.append({"name": "data.vertices", "type": "count", "canRead": True, "canWrite": False, "value": len(obj.data.vertices)})
        out.append({"name": "data.polygons", "type": "count", "canRead": True, "canWrite": False, "value": len(obj.data.polygons)})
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
    {"name": "export_glb", "returnType": "string", "parameters": [_p("path", "string"), _p("include_children", "bool", True)]},
    {"name": "export_fbx", "returnType": "string", "parameters": [_p("path", "string"), _p("include_children", "bool", True)]},
    {"name": "add_modifier", "returnType": "string", "parameters": [_p("type", "string"), _p("name", "string", True)]},
    {"name": "apply_modifier", "returnType": "void", "parameters": [_p("name", "string")]},
    {"name": "assign_material", "returnType": "string", "parameters": [_p("name", "string"), _p("create", "bool", True)]},
    {"name": "shade_smooth", "returnType": "void", "parameters": []},
    {"name": "shade_flat", "returnType": "void", "parameters": []},
    {"name": "look_at", "returnType": "void", "parameters": [_p("target", "vector3")]},
    {"name": "duplicate", "returnType": "string", "parameters": [_p("name", "string", True)]},
]


def _export_path(path, extension):
    if not isinstance(path, str) or not path.strip():
        raise RequestError("export needs a file path")
    if not os.path.isabs(path):
        if not bpy.data.filepath:
            raise RequestError("a relative path is relative to the .blend file, and this one is not saved: give an absolute path")
        path = bpy.path.abspath("//" + path)
    if not path.lower().endswith(extension):
        path += extension
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    return path


@contextlib.contextmanager
def _selected_only(objects):
    """The objects selected (and the first active) for an exporter's use_selection, the user's selection put back."""
    layer = bpy.context.view_layer
    before = [o for o in _scene().objects if o.select_get()]
    active = layer.objects.active
    try:
        for o in before:
            o.select_set(False)
        for o in objects:
            o.select_set(True)
        layer.objects.active = objects[0]
        yield
    finally:
        for o in objects:
            if o.name in _scene().objects:
                o.select_set(False)
        for o in before:
            if o.name in _scene().objects:
                o.select_set(True)
        layer.objects.active = active


def _subtree(obj, include_children):
    out = [obj]
    if include_children:
        out += [c for c in obj.children_recursive if _in_scene(c)]
    return out


def call(obj, method, args):
    args = list(args or [])
    if method == "export_glb":
        path = _export_path(args[0] if args else None, ".glb")
        with _selected_only(_subtree(obj, args[1] if len(args) > 1 else True)):
            bpy.ops.export_scene.gltf(filepath=path, export_format="GLB", use_selection=True)
        return path
    if method == "export_fbx":
        path = _export_path(args[0] if args else None, ".fbx")
        with _selected_only(_subtree(obj, args[1] if len(args) > 1 else True)):
            bpy.ops.export_scene.fbx(filepath=path, use_selection=True)
        return path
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
        with _selected_only([obj]):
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


def _as_function(code):
    """The code as the body of a function: 'return x' works, and a last bare expression is returned too."""
    tree = ast.parse(code, "<execute>", "exec")
    body = tree.body or [ast.Pass()]
    last = body[-1]
    if isinstance(last, ast.Expr):
        body[-1] = ast.copy_location(ast.Return(value=last.value), last)
    extra = {"type_params": []} if "type_params" in ast.FunctionDef._fields else {}
    func = ast.FunctionDef(name="__aker_execute__", args=ast.arguments(posonlyargs=[], args=[], vararg=None, kwonlyargs=[],
                                                                       kw_defaults=[], kwarg=None, defaults=[]),
                           body=body, decorator_list=[], returns=None, **extra)
    module = ast.Module(body=[func], type_ignores=[])
    ast.fix_missing_locations(module)
    return compile(module, "<execute>", "exec")


@contextlib.contextmanager
def _deadline(timeout_ms):
    """Python has no way to stop a thread: a trace function checks the time at every line and raises past it. A call
    into Blender's C code (a render) runs to its end; the line after it stops."""
    if not timeout_ms or timeout_ms <= 0:
        yield
        return
    until = time.monotonic() + timeout_ms / 1000.0
    previous = sys.gettrace()

    def tracer(frame, event, arg):
        if time.monotonic() > until:
            raise TimeoutError(f"the script ran past its {timeout_ms} ms (timeout_ms)")
        return tracer

    sys.settrace(tracer)
    try:
        yield
    finally:
        sys.settrace(previous)


def execute(code, timeout_ms):
    output = io.StringIO()

    def log(*parts):
        print(*parts, file=output)

    started = time.monotonic()
    try:
        compiled = _as_function(code)
    except SyntaxError as e:
        return {"success": False, "returnValue": None, "output": "", "error": f"SyntaxError: {e.msg} (line {e.lineno})"}
    scope = _globals(log)
    try:
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(output), _deadline(timeout_ms):
            exec(compiled, scope)
            value = scope["__aker_execute__"]()
        result = {"success": True, "returnValue": to_json(value), "error": None}
    except Exception as e:  # the script's own error is the answer, not the plug's
        frames = [f for f in traceback.extract_tb(e.__traceback__) if f.filename == "<execute>"]
        where = f" (line {frames[-1].lineno})" if frames else ""
        result = {"success": False, "returnValue": None, "error": f"{type(e).__name__}: {e}{where}"}
    text = output.getvalue()
    if len(text) > _OUTPUT_LIMIT:
        text = text[:_OUTPUT_LIMIT] + f"\n... ({len(text) - _OUTPUT_LIMIT} more characters)"
    result["output"] = text
    result["elapsedMs"] = int((time.monotonic() - started) * 1000)
    return result


def evaluate(expressions, timeout_ms):
    """Every expression in the same frame, each its own error."""
    scope = _globals(lambda *a: None)
    out = []
    with _deadline(timeout_ms):
        for expression in expressions:
            try:
                out.append({"value": to_json(eval(compile(str(expression), "<probe>", "eval"), scope))})
            except Exception as e:
                out.append({"error": f"{type(e).__name__}: {e}"})
    return out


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


def _read_and_remove(path):
    try:
        with open(path, "rb") as f:
            return f.read()
    finally:
        try:
            os.remove(path)
        except OSError:
            pass


def capture(view):
    fd, path = tempfile.mkstemp(prefix="akermcp-", suffix=".png")
    os.close(fd)
    target = _view3d() if view == "scene" else None
    if target is not None:
        window, area, region = target
        with bpy.context.temp_override(window=window, area=area, region=region):
            bpy.ops.render.opengl(write_still=False, view_context=True)
    else:
        if _scene().camera is None:
            os.remove(path)
            raise RequestError("The scene has no camera to render the game view from: add one, or set scene.camera")
        _render_camera()
    image = bpy.data.images.get("Render Result")
    if image is None:
        os.remove(path)
        raise RequestError("Blender rendered no image")
    image.save_render(path)
    return {"mime": "image/png", "data": base64.b64encode(_read_and_remove(path)).decode("ascii")}


def _render_camera():
    """The scene's own engine, at most 1280 pixels wide and 16 samples, its settings put back after."""
    render = _scene().render
    saved = {"resolution_percentage": render.resolution_percentage}
    width = render.resolution_x * render.resolution_percentage / 100
    if width > 1280:
        render.resolution_percentage = max(1, int(100 * 1280 / render.resolution_x))
    samples = None
    if render.engine.startswith("BLENDER_EEVEE") and hasattr(_scene(), "eevee"):
        samples = (_scene().eevee, "taa_render_samples")
    elif render.engine == "CYCLES" and hasattr(_scene(), "cycles"):
        samples = (_scene().cycles, "samples")
    if samples is not None:
        saved_samples = getattr(*samples)
        setattr(samples[0], samples[1], min(saved_samples, 16))
    try:
        bpy.ops.render.render(write_still=False)
    finally:
        render.resolution_percentage = saved["resolution_percentage"]
        if samples is not None:
            setattr(samples[0], samples[1], saved_samples)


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
# The plug
# ---------------------------------------------------------------------------------------------------------------------

class Plug:
    """Connects to the bridge at `url` and serves it. start() opens the connection on a thread of its own (retrying
    while the bridge is away); update(), on Blender's main thread, runs what arrived."""

    def __init__(self, url, on_status=None):
        self.url = url
        self.status = "disconnected"
        self.error = None
        self._on_status = on_status
        self._socket = None
        self._thread = None
        self._stop = threading.Event()
        self._inbox = queue.Queue()
        self._hello = None
        self._next_id = 1
        self._play = Playback()
        self._stderr = None
        self._logs_this_second = (0.0, 0, 0)

    # ---- life ----------------------------------------------------------------------------------------------------

    def start(self):
        if self._thread is not None and self._thread.is_alive():
            return
        self._hello = self._hello_params()  # read here, on the main thread: bpy is not for the socket's thread
        self._stop.clear()
        self._thread = threading.Thread(target=self._run, name="AkerMCP plug", daemon=True)
        self._thread.start()

    def stop(self):
        self._stop.set()
        ws = self._socket
        if ws is not None:
            ws.close()
        if self._thread is not None:
            self._thread.join(timeout=2.0)
        self._thread = None
        self._uninstall_stderr()
        self._set_status("disconnected")

    @property
    def stopped(self):
        return self._stop.is_set()

    def _hello_params(self):
        project = os.path.dirname(bpy.data.filepath) if bpy.data.filepath else None
        return {
            "protocol": PROTOCOL, "engine": "Blender", "version": bpy.app.version_string, "language": "python",
            "capabilities": ["execute", "capture", "play", "selection"],
            "project": project, "window": "Blender", "pid": os.getpid(),
        }

    def _set_status(self, status, error=None):
        self.status, self.error = status, error
        if self._on_status is not None:
            self._inbox.put(("status", None))

    # ---- the socket's thread ---------------------------------------------------------------------------------------

    def _run(self):
        delay = 1.0
        while not self._stop.is_set():
            try:
                self._set_status("connecting")
                ws = WebSocket(self.url)
                self._socket = ws
                ws.send_text(json.dumps({"jsonrpc": "2.0", "id": "hello", "method": "hello", "params": self._hello}))
                answer = json.loads(ws.recv() or "null")
                if not isinstance(answer, dict) or answer.get("error") is not None:
                    raise WebSocketError(f"the bridge refused the hello: {(answer or {}).get('error')}")
                self._set_status("connected")
                self._inbox.put(("connected", None))
                delay = 1.0
                while not self._stop.is_set():
                    text = ws.recv()
                    if text is None:
                        break
                    try:
                        self._inbox.put(("message", json.loads(text)))
                    except ValueError:
                        pass  # not JSON: nothing to answer
            except Refused as e:
                # A wrong token or origin will not get better by itself; another plug on the bridge may go away.
                self._set_status("refused", str(e))
                if e.status in (401, 403):
                    self._stop.set()
                    break
            except (OSError, WebSocketError, ValueError) as e:
                self._set_status("disconnected", str(e))
            finally:
                if self._socket is not None:
                    self._socket.close()
                    self._socket = None
                self._inbox.put(("disconnected", None))
            if self._stop.wait(delay):
                break
            delay = min(delay * 2, 10.0)

    # ---- the main thread -------------------------------------------------------------------------------------------

    def update(self, budget_s=0.05):
        """Runs what the bridge asked, on the calling (main) thread. Returns how many requests ran."""
        self._play.tick()
        ran = 0
        until = time.monotonic() + budget_s
        while time.monotonic() < until or ran == 0:
            try:
                kind, message = self._inbox.get_nowait()
            except queue.Empty:
                break
            if kind == "connected":
                self._install_stderr()
            elif kind == "disconnected":
                self._uninstall_stderr()
            elif kind == "status" and self._on_status is not None:
                self._on_status(self.status, self.error)
            elif kind == "message":
                self._serve(message)
                ran += 1
        return ran

    def _serve(self, message):
        if not isinstance(message, dict) or "method" not in message or "id" not in message:
            return  # an answer or a notification: the bridge sends neither, after the hello
        try:
            result = self._dispatch(message["method"], message.get("params") or {})
            reply = {"jsonrpc": "2.0", "id": message["id"], "result": result}
        except RequestError as e:
            reply = {"jsonrpc": "2.0", "id": message["id"], "error": {"code": -32000, "message": str(e)}}
        except Exception as e:  # Blender's own error, said as it is
            reply = {"jsonrpc": "2.0", "id": message["id"], "error": {"code": -32000, "message": f"{type(e).__name__}: {e}"}}
        self._send(reply)

    def _send(self, payload):
        ws = self._socket
        if ws is None:
            return
        try:
            ws.send_text(json.dumps(payload, allow_nan=False, default=repr))
        except (OSError, ConnectionError, ValueError):
            pass  # the connection is gone; the socket's thread reconnects

    def log(self, level, text):
        """A line for get_console_logs. Past 100 a second, the rest are counted."""
        now = time.monotonic()
        start, sent, dropped = self._logs_this_second
        if now - start >= 1.0:
            if dropped:
                self._send({"jsonrpc": "2.0", "method": "log", "params": {"level": "warning", "message": f"({dropped} more lines dropped)"}})
            start, sent, dropped = now, 0, 0
        if sent >= 100:
            self._logs_this_second = (start, sent, dropped + 1)
            return
        self._logs_this_second = (start, sent + 1, dropped)
        self._send({"jsonrpc": "2.0", "method": "log", "params": {"level": level, "message": text}})

    # Blender prints a script's errors (a driver's, an addon's, an operator's) to stderr: they are sent as errors too.
    def _install_stderr(self):
        if self._stderr is not None:
            return
        plug = self

        class Tee(io.TextIOBase):
            def __init__(self, inner):
                self.inner = inner
                self.line = ""
                self.busy = threading.local()

            def write(self, text):
                self.inner.write(text)
                if getattr(self.busy, "on", False):
                    return len(text)
                self.busy.on = True
                try:
                    self.line += text
                    while "\n" in self.line:
                        line, self.line = self.line.split("\n", 1)
                        if line.strip():
                            plug.log("error", line)
                finally:
                    self.busy.on = False
                return len(text)

            def flush(self):
                self.inner.flush()

        self._stderr = sys.stderr
        sys.stderr = Tee(sys.stderr)

    def _uninstall_stderr(self):
        if self._stderr is not None:
            sys.stderr = self._stderr
            self._stderr = None

    # ---- the methods -----------------------------------------------------------------------------------------------

    def _dispatch(self, method, p):
        if method == "scene.roots":
            return [node_info(o) for o in _scene().objects if o.parent is None]
        if method == "scene.node":
            obj = object_at(p.get("path"), required=False)
            return node_info(obj) if obj is not None else None
        if method == "scene.children":
            return [node_info(c) for c in object_at(p.get("path")).children if _in_scene(c)]
        if method == "scene.query":
            return query(p.get("type"), p.get("name"), p.get("tag"), p.get("max"), bool(p.get("includeInactive")))
        if method == "scene.create":
            return create(p.get("type"), p.get("name"), p.get("parent"))
        if method == "scene.delete":
            return delete(object_at(p.get("path")), p.get("recursive") is not False)
        if method == "scene.count":
            return len(_scene().objects)
        if method == "node.properties":
            return properties_of(object_at(p.get("path")))
        if method == "node.methods":
            object_at(p.get("path"))
            return _METHODS
        if method == "node.components":
            return components_of(object_at(p.get("path")))
        if method == "node.get":
            return to_json(read(object_at(p.get("path")), p.get("property")))
        if method == "node.set":
            write(object_at(p.get("path")), p.get("property"), p.get("value"))
            self._undo_step(f"AkerMCP: {p.get('path')} {p.get('property')}")
            return None
        if method == "node.call":
            result = call(object_at(p.get("path")), p.get("method"), p.get("args"))
            self._undo_step(f"AkerMCP: {p.get('method')}")
            return to_json(result)
        if method == "execute":
            result = execute(str(p.get("code") or ""), _timeout(p))
            self._undo_step("AkerMCP: execute")
            return result
        if method == "evaluate":
            return evaluate(list(p.get("expressions") or []), _timeout(p))
        if method == "capture":
            return capture(p.get("view") or "game")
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


def _timeout(p):
    try:
        return max(0, int(float(p.get("timeoutMs") or 5000)))
    except (TypeError, ValueError):
        return 5000
