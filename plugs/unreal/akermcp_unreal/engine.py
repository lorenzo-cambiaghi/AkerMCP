# Unreal Editor's side of the `aker-mcp remote` protocol (docs/remote.md): the level's actors, their properties and
# components, execute in Python with `unreal`, the level viewport's screenshot and Play In Editor, as an engine for the
# shared core (core/rpc.py). Every request runs on the editor's game thread, from a Slate post-tick callback.
import base64
import fnmatch
import os
import re
import tempfile
import time

import unreal

from .core import script
from .core.rpc import Deferred, RequestError

# ---------------------------------------------------------------------------------------------------------------------
# Subsystems and worlds
# ---------------------------------------------------------------------------------------------------------------------


def _actors_subsystem():
    return unreal.get_editor_subsystem(unreal.EditorActorSubsystem)


def _level_editor():
    return unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)


def editor_world():
    return unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_editor_world()


def game_world():
    """The Play In Editor world while a game runs, else None."""
    return unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_game_world()


def all_actors():
    return list(_actors_subsystem().get_all_level_actors())


# ---------------------------------------------------------------------------------------------------------------------
# Paths: actor labels by their attach parent chain, "Label[i]" for the i-th of several siblings with the same label, as
# every AkerMCP engine writes them (Shared/Abstraction/ScenePaths.cs). A bare label finds the first of its siblings.
# ---------------------------------------------------------------------------------------------------------------------

_INDEXED = re.compile(r"^(.*)\[([0-9]+)\]$")


def _label(actor):
    return actor.get_actor_label()


class _Tree:
    """The level's actors, children by parent, in the order the editor lists them. Built per request."""

    def __init__(self):
        self.children = {}
        for actor in all_actors():
            parent = actor.get_attach_parent_actor()
            self.children.setdefault(_key(parent), []).append(actor)

    def kids(self, actor):
        return self.children.get(_key(actor), [])

    def segment(self, actor):
        siblings = self.kids(actor.get_attach_parent_actor())
        name = _label(actor)
        same = [s for s in siblings if _label(s) == name]
        index = next((i for i, s in enumerate(same) if s == actor), 0)
        return f"{name}[{index}]" if len(same) > 1 or _needs_index(name) else name

    def path_of(self, actor):
        parts = []
        while actor is not None:
            parts.append(self.segment(actor))
            actor = actor.get_attach_parent_actor()
        return "/" + "/".join(reversed(parts))

    def resolve(self, path):
        if not isinstance(path, str) or not path.startswith("/") or path == "/":
            return None
        current = None
        for segment in path[1:].split("/"):
            siblings = self.kids(current)
            found = _find_segment(segment, siblings)
            if found is None:
                return None
            current = found
        return current


def _key(actor):
    return None if actor is None else actor.get_path_name()


def _needs_index(name):
    return name == "" or _INDEXED.match(name) is not None


def _find_segment(segment, siblings):
    match = _INDEXED.match(segment)
    if match is not None:
        same = [s for s in siblings if _label(s) == match.group(1)]
        index = int(match.group(2))
        if index < len(same):
            return same[index]
    return next((s for s in siblings if _label(s) == segment), None)


def path_of(actor):
    return _Tree().path_of(actor)


def actor_at(path, required=True, tree=None):
    actor = (tree or _Tree()).resolve(path)
    if actor is None and required:
        raise RequestError(f"No actor at '{path}' in the level: paths are actor labels from the root, '/Cube' or '/Rig/Arm'")
    return actor


def node_info(actor, tree):
    return {"path": tree.path_of(actor), "name": _label(actor), "type": actor.get_class().get_name()}


# ---------------------------------------------------------------------------------------------------------------------
# Values: Unreal's to JSON and back. Vectors {x, y, z}, rotators {roll, pitch, yaw}, colours {r, g, b, a}, an object its
# path, an enum its name, any other struct its text form.
# ---------------------------------------------------------------------------------------------------------------------

_FIELDS = (
    (unreal.Vector, ("x", "y", "z")),
    (unreal.Vector2D, ("x", "y")),
    (unreal.Vector4, ("x", "y", "z", "w")),
    (unreal.Rotator, ("roll", "pitch", "yaw")),
    (unreal.Quat, ("x", "y", "z", "w")),
    (unreal.LinearColor, ("r", "g", "b", "a")),
    (unreal.Color, ("r", "g", "b", "a")),
    (unreal.IntPoint, ("x", "y")),
)


def _fields_of(value):
    for kind, fields in _FIELDS:
        if isinstance(value, kind):
            return fields
    return None


def to_json(value, depth=0):
    if value is None or isinstance(value, (bool, int, str)):
        return value
    if isinstance(value, float):
        return value if value == value and abs(value) != float("inf") else str(value)
    if isinstance(value, (unreal.Name, unreal.Text)):
        return str(value)
    if isinstance(value, unreal.EnumBase):
        return value.name
    fields = _fields_of(value)
    if fields is not None:
        return {f: to_json(getattr(value, f), depth + 1) for f in fields}
    if isinstance(value, unreal.Transform):
        return {"translation": to_json(value.translation), "rotation": to_json(value.rotation.rotator()), "scale3d": to_json(value.scale3d)}
    if isinstance(value, unreal.Object):
        return value.get_path_name()
    if isinstance(value, (unreal.Array, list, tuple, set, unreal.Set)) and depth < 3:
        return [to_json(v, depth + 1) for v in list(value)[:100]]
    if isinstance(value, (unreal.Map, dict)) and depth < 3:
        return {str(k): to_json(v, depth + 1) for k, v in list(value.items())[:100]}
    if isinstance(value, unreal.StructBase):
        return value.export_text()
    return repr(value)


def _member(value, current, name):
    """A struct's member as the struct holds it: whole numbers for an integer one (a Color's channels), else a float."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise RequestError(f"'{name}' is a number, not {value!r}")
    if isinstance(current, int):
        if float(value) != int(value):
            raise RequestError(f"'{name}' is a whole number, not {value!r}")
        return int(value)
    return float(value)


def from_json(value, current, name):
    """A JSON value as the property it is written into would take it; a partial object keeps the other components."""
    fields = _fields_of(current)
    if fields is not None:
        if isinstance(value, dict):
            given = {k.lower(): v for k, v in value.items()}
            unknown = [k for k in given if k not in fields]
            if unknown:
                raise RequestError(f"'{name}' takes {', '.join(fields)}; not {', '.join(unknown)}")
        elif isinstance(value, (list, tuple)) and len(value) == len(fields):
            given = dict(zip(fields, value))
        else:
            raise RequestError(f"'{name}' is written as an object ({', '.join(fields)}) or a list of {len(fields)}")
        # Member by member, by name. A struct's constructor takes its members in the struct's own order, which is not
        # always the order they are named in: unreal.Color is (b, g, r, a), and a list given to it wrote red into blue.
        result = type(current)()
        for f in fields:
            setattr(result, f, _member(given[f], getattr(current, f), f"{name}.{f}") if f in given else getattr(current, f))
        return result
    if isinstance(current, unreal.EnumBase) and isinstance(value, str):
        member = getattr(type(current), value.upper(), None)
        if member is None:
            raise RequestError(f"'{value}' is not one of {type(current).__name__}'s values")
        return member
    if isinstance(current, unreal.Name) and isinstance(value, str):
        return unreal.Name(value)
    if isinstance(current, unreal.Text) and isinstance(value, str):
        return unreal.Text(value)
    if isinstance(current, bool) and not isinstance(value, bool):
        raise RequestError(f"'{name}' is true or false")
    if isinstance(current, float) and isinstance(value, (int, float)) and not isinstance(value, bool):
        return float(value)
    if isinstance(value, str) and (current is None or isinstance(current, unreal.Object)):
        loaded = unreal.load_object(None, value) if value else None
        if value and loaded is None:
            raise RequestError(f"Nothing to load at '{value}': give an asset's path, '/Engine/BasicShapes/Cube.Cube'")
        return loaded
    if isinstance(current, unreal.StructBase) and isinstance(value, str):
        copy = type(current)()
        if not copy.import_text(value):
            raise RequestError(f"'{value}' is not a {type(current).__name__} in text form")
        return copy
    return value


# ---------------------------------------------------------------------------------------------------------------------
# Property paths: transform first ('location', 'rotation', 'scale', with 'position' for location), then 'label', 'hidden',
# 'tags', then a component by name or class ('StaticMeshComponent.static_mesh', 'LightComponent0.intensity'), then the
# actor's own editor properties. A struct's member is written by writing the struct back: Python holds copies.
# ---------------------------------------------------------------------------------------------------------------------

_TRANSFORM = {
    "location": ("get_actor_location", lambda a, v: a.set_actor_location(v, False, True)),
    "rotation": ("get_actor_rotation", lambda a, v: a.set_actor_rotation(v, True)),
    "scale": ("get_actor_scale3d", lambda a, v: a.set_actor_scale3d(v)),
}
_ALIASES = {"position": "location", "scale3d": "scale"}


def _components(actor):
    return list(actor.get_components_by_class(unreal.ActorComponent))


def _component(actor, name):
    lowered = name.lower()
    for component in _components(actor):
        if component.get_name().lower() == lowered:
            return component
    for component in _components(actor):
        if component.get_class().get_name().lower() == lowered:
            return component
    return None


def _split(dotted):
    if not isinstance(dotted, str) or not dotted or any(part == "" for part in dotted.split(".")):
        raise RequestError(f"'{dotted}' is not a property path: dot-separated names, 'location.z'")
    return dotted.split(".")


def _root(actor, parts):
    """(owner, property, rest): the object the first property is read from, its name, and the members after it."""
    first = _ALIASES.get(parts[0].lower(), parts[0])
    if first.lower() in _TRANSFORM or first.lower() in ("label", "hidden", "tags"):
        return actor, first.lower(), parts[1:]
    component = _component(actor, parts[0])
    if component is not None:
        if len(parts) == 1:
            raise RequestError(f"'{parts[0]}' is a component: name one of its properties, '{parts[0]}.<property>'")
        return component, parts[1], parts[2:]
    return actor, parts[0], parts[1:]


def _get(owner, prop):
    if isinstance(owner, unreal.Actor):
        if prop in _TRANSFORM:
            return getattr(owner, _TRANSFORM[prop][0])()
        if prop == "label":
            return owner.get_actor_label()
        if prop == "hidden":
            return owner.is_temporarily_hidden_in_editor()
    try:
        return owner.get_editor_property(prop)
    except Exception as e:
        raise RequestError(f"{_describe(owner)} has no property '{prop}' ({e})") from None


def _set(owner, prop, value):
    if isinstance(owner, unreal.Actor):
        if prop in _TRANSFORM:
            _TRANSFORM[prop][1](owner, value)
            return
        if prop == "label":
            owner.set_actor_label(str(value))
            return
        if prop == "hidden":
            owner.set_is_temporarily_hidden_in_editor(bool(value))
            return
    # Always notified: the editor updates what depends on the property (a component's transform) only on a notified
    # change, and a value equal to the current one (see write) would otherwise not be.
    owner.set_editor_property(prop, value, unreal.PropertyAccessChangeNotifyMode.ALWAYS)


def _describe(owner):
    if isinstance(owner, unreal.Actor):
        return f"'{owner.get_actor_label()}' ({owner.get_class().get_name()})"
    return f"{owner.get_class().get_name()} '{owner.get_name()}'"


def read(actor, dotted):
    owner, prop, rest = _root(actor, _split(dotted))
    value = _get(owner, prop)
    for member in rest:
        if not hasattr(value, member):
            raise RequestError(f"'{dotted}': {type(value).__name__} has no '{member}'")
        value = getattr(value, member)
    return value


def _copy(value):
    """A struct of its own. What get_editor_property returns can be the property's own memory: a member changed on it is
    changed in the object already, before the undo snapshot and with no notification."""
    if not isinstance(value, unreal.StructBase):
        return value
    clone = type(value)()
    if not clone.import_text(value.export_text()):
        raise RequestError(f"a {type(value).__name__} could not be copied to be written")
    return clone


def write(actor, dotted, json_value):
    owner, prop, rest = _root(actor, _split(dotted))
    # Before anything changes: the transaction keeps the value as it was. The actor's own modify() takes its root
    # component, and the transform with it, into the transaction (an undo of a move is checked by the e2e).
    owner.modify()
    current = _copy(_get(owner, prop))
    if not rest:
        new = from_json(json_value, current, dotted)
    else:
        # Down to the member on copies, then the copies written back up.
        chain = [current]
        for member in rest[:-1]:
            if not hasattr(chain[-1], member):
                raise RequestError(f"'{dotted}': {type(chain[-1]).__name__} has no '{member}'")
            chain.append(_copy(getattr(chain[-1], member)))
        last = rest[-1]
        if not hasattr(chain[-1], last):
            raise RequestError(f"'{dotted}': {type(chain[-1]).__name__} has no '{last}'")
        setattr(chain[-1], last, from_json(json_value, getattr(chain[-1], last), dotted))
        for i in range(len(rest) - 2, -1, -1):
            setattr(chain[i], rest[i], chain[i + 1])
        new = chain[0]
    try:
        _set(owner, prop, new)
    except Exception as e:
        raise RequestError(f"'{dotted}' was not written: {e}") from None


# What inspect lists: the transform and a few of the actor's own, then each component's editor properties, read from its
# class's documentation (the only list of them Unreal's Python gives). A class's documentation lists its inherited ones
# too, alphabetically, hundreds for a mesh component: its own come first (static_mesh before PrimitiveComponent's), then
# each parent's, at most 60 a component.
_DOC_PROPERTY = re.compile(r"^\s*-\s*``(\w+)``\s*\(([^)]*)\):\s*\[(Read-Write|Read-Only)\]", re.MULTILINE)
_DOCUMENTED = {}


def _documented_class(cls):
    if cls not in _DOCUMENTED:
        _DOCUMENTED[cls] = [(m.group(1), m.group(2), m.group(3) == "Read-Write") for m in _DOC_PROPERTY.finditer(cls.__doc__ or "")]
    return _DOCUMENTED[cls]


def _documented(owner):
    classes = [c for c in type(owner).__mro__ if isinstance(c, type) and issubclass(c, unreal.ActorComponent)]
    out = []
    for i, cls in enumerate(classes):
        inherited = {name for name, _, _ in _documented_class(classes[i + 1])} if i + 1 < len(classes) else set()
        out += [entry for entry in _documented_class(cls) if entry[0] not in inherited]
    return out


def properties_of(actor):
    out = []
    for name in ("label", "location", "rotation", "scale", "hidden"):
        value = _get(actor, name)
        out.append({"name": name, "type": type(value).__name__, "canRead": True, "canWrite": True, "value": to_json(value)})
    out.append({"name": "tags", "type": "Array", "canRead": True, "canWrite": True, "value": to_json(actor.get_editor_property("tags"))})
    for component in _components(actor):
        prefix = component.get_name() + "."
        for name, kind, writable in _documented(component)[:60]:
            try:
                value = to_json(component.get_editor_property(name))
            except Exception:
                continue
            out.append({"name": prefix + name, "type": kind, "canRead": True, "canWrite": writable, "value": value})
    return out


def components_of(actor):
    return [{"name": c.get_name(), "type": c.get_class().get_name(), "enabled": bool(getattr(c, "is_active", lambda: True)())}
            for c in _components(actor)]


# ---------------------------------------------------------------------------------------------------------------------
# Methods: a few the plug adds, then any method Unreal's Python gives the actor (set_actor_hidden_in_game, ...).
# ---------------------------------------------------------------------------------------------------------------------

def _p(name, kind, optional=False):
    return {"name": name, "type": kind, "optional": optional}


_METHODS = [
    {"name": "set_mesh", "returnType": "string", "parameters": [_p("asset_path", "string")]},
    {"name": "set_material", "returnType": "string", "parameters": [_p("asset_path", "string"), _p("index", "int", True)]},
    {"name": "look_at", "returnType": "void", "parameters": [_p("target", "vector3")]},
    {"name": "add_tag", "returnType": "void", "parameters": [_p("tag", "string")]},
]


def _mesh_component(actor):
    found = actor.get_components_by_class(unreal.StaticMeshComponent)
    if not found:
        raise RequestError(f"{_describe(actor)} has no StaticMeshComponent")
    return found[0]


def call(actor, method, args):
    args = list(args or [])
    if method == "set_mesh":
        mesh = unreal.load_asset(str(args[0])) if args else None
        if not isinstance(mesh, unreal.StaticMesh):
            raise RequestError(f"No static mesh at '{args[0] if args else ''}'")
        component = _mesh_component(actor)
        component.modify()
        component.set_static_mesh(mesh)
        return mesh.get_path_name()
    if method == "set_material":
        material = unreal.load_asset(str(args[0])) if args else None
        if not isinstance(material, unreal.MaterialInterface):
            raise RequestError(f"No material at '{args[0] if args else ''}'")
        index = args[1] if len(args) > 1 else 0
        if isinstance(index, bool) or not isinstance(index, int) or index < 0:
            raise RequestError(f"set_material's index is a material slot, 0 or more; not {index!r}")
        component = _mesh_component(actor)
        component.modify()
        component.set_material(index, material)
        return material.get_path_name()
    if method == "look_at":
        target = from_json(args[0] if args else None, unreal.Vector(), "target")
        rotation = unreal.MathLibrary.find_look_at_rotation(actor.get_actor_location(), target)
        actor.modify()
        actor.set_actor_rotation(rotation, True)
        return None
    if method == "add_tag":
        if not args or not isinstance(args[0], str) or not args[0].strip():
            raise RequestError("add_tag takes the tag, a non-empty string")
        actor.modify()
        tags = list(actor.get_editor_property("tags"))
        tags.append(unreal.Name(args[0].strip()))
        actor.set_editor_property("tags", tags)
        return None
    if method.startswith("_") or not callable(getattr(actor, method, None)):
        raise RequestError(f"{_describe(actor)} has no method '{method}'; inspect with include_methods lists the plug's own, "
                           "and any method of the actor's Python class can be called by name")
    actor.modify()
    return getattr(actor, method)(*args)


# ---------------------------------------------------------------------------------------------------------------------
# Creating and deleting actors
# ---------------------------------------------------------------------------------------------------------------------

_SHAPES = {"cube": "Cube", "sphere": "Sphere", "cylinder": "Cylinder", "cone": "Cone", "plane": "Plane"}
_CLASSES = {"camera": "CameraActor", "light": "PointLight", "empty": "Note"}


def create(kind, name, parent_path):
    tree = _Tree()
    parent = actor_at(parent_path, tree=tree) if parent_path not in (None, "", "/") else None
    key = (kind or "empty").replace(" ", "").replace("_", "").lower()
    actors = _actors_subsystem()
    if key in _SHAPES:
        mesh = unreal.load_asset(f"/Engine/BasicShapes/{_SHAPES[key]}.{_SHAPES[key]}")
        actor = actors.spawn_actor_from_object(mesh, unreal.Vector(0, 0, 0), unreal.Rotator(0, 0, 0))
    else:
        cls = getattr(unreal, _CLASSES.get(key, kind or ""), None)
        if cls is None or not isinstance(cls, type) or not issubclass(cls, unreal.Actor):
            raise RequestError(f"'{kind}' is not something the plug creates: Cube, Sphere, Cylinder, Cone, Plane, Camera, "
                               "Light, Empty, or an actor class of Unreal's Python (PointLight, SpotLight, DirectionalLight...)")
        actor = actors.spawn_actor_from_class(cls, unreal.Vector(0, 0, 0), unreal.Rotator(0, 0, 0))
    if actor is None:
        raise RequestError(f"Unreal spawned no '{kind}'")
    if name:
        actor.set_actor_label(str(name))
    if parent is not None:
        rule = unreal.AttachmentRule.SNAP_TO_TARGET
        actor.attach_to_actor(parent, "", rule, rule, unreal.AttachmentRule.KEEP_WORLD, False)
    return node_info(actor, _Tree())


def delete(actor, recursive):
    actors = _actors_subsystem()
    children = list(actor.get_attached_actors(True, True)) if recursive else list(actor.get_attached_actors())
    if not recursive:
        rule = unreal.DetachmentRule.KEEP_WORLD
        for child in children:
            child.detach_from_actor(rule, rule, rule)
        children = []
    for doomed in children + [actor]:
        actors.destroy_actor(doomed)
    return True


def query(kind, name, tag, limit, include_inactive):
    tree = _Tree()
    pattern = name.lower() if isinstance(name, str) and name else None
    kind_l = kind.lower() if isinstance(kind, str) and kind else None
    limit = limit if isinstance(limit, int) and limit > 0 else 50
    out = []
    for actor in all_actors():
        if not include_inactive and actor.is_temporarily_hidden_in_editor(True):
            continue
        if pattern and not fnmatch.fnmatchcase(_label(actor).lower(), pattern):
            continue
        if kind_l and actor.get_class().get_name().lower() != kind_l and \
                not any(c.get_class().get_name().lower() == kind_l for c in _components(actor)):
            continue
        if tag and not any(str(t) == tag for t in actor.get_editor_property("tags")):
            continue
        out.append(node_info(actor, tree))
        if len(out) >= limit:
            break
    return out


# ---------------------------------------------------------------------------------------------------------------------
# execute and evaluate: Python, with `unreal` at hand.
# ---------------------------------------------------------------------------------------------------------------------

def _globals(log):
    return {
        "__name__": "__aker__", "unreal": unreal, "actors": all_actors, "find": lambda path: actor_at(path, required=False),
        "path_of": path_of, "editor_world": editor_world, "game_world": game_world,
        "selected": lambda: list(_actors_subsystem().get_selected_level_actors()), "log": log,
    }


# ---------------------------------------------------------------------------------------------------------------------
# Capture: the first level viewport, as the editor's high-resolution screenshot takes it, a frame or two later.
# ---------------------------------------------------------------------------------------------------------------------

def capture(view):
    folder = tempfile.mkdtemp(prefix="akermcp-unreal-")
    path = os.path.join(folder, "shot.png")
    # 'game' hides the editor's gizmos (the game view of the viewport; in Play In Editor, the game itself); 'scene' keeps them.
    try:
        task = unreal.AutomationLibrary.take_high_res_screenshot(1280, 720, path, None, False, False,
                                                                 unreal.ComparisonTolerance.LOW, "", 0.0, view == "game")
    except Exception:
        _remove(folder)
        raise
    if task is None or not task.is_valid_task():
        _remove(folder)
        raise RequestError("The editor took no screenshot: no level viewport is open")
    last_size = [-1]

    def poll():
        if not task.is_task_done() or not os.path.exists(path):
            return Deferred.PENDING
        size = os.path.getsize(path)
        if size == 0 or size != last_size[0]:
            last_size[0] = size  # written in pieces: the file is read once two polls agree on its size
            return Deferred.PENDING
        with open(path, "rb") as f:
            data = f.read()
        return {"mime": "image/png", "data": base64.b64encode(data).decode("ascii")}

    # The folder goes with the request, whatever its end: answered, failed, timed out, or its connection gone.
    return Deferred(poll, timeout_s=18.0, timeout_message="the level viewport's screenshot did not come within 18 s",
                    cleanup=lambda: _remove(folder))


def _remove(folder):
    if not os.path.isdir(folder):
        return
    for name in os.listdir(folder):
        try:
            os.remove(os.path.join(folder, name))
        except OSError:
            pass
    try:
        os.rmdir(folder)
    except OSError:
        pass


# ---------------------------------------------------------------------------------------------------------------------
# Play: Play In Editor. Pause is the game's own (the world's pause); a step lets exactly that many engine frames through.
# ---------------------------------------------------------------------------------------------------------------------

class Playback:
    """frameCount counts the game's frames: the editor's frames in which the Play In Editor world ran, unpaused. The
    engine's own frame counter goes on while the game is paused, so it could not tell a pause from a running game.
    tick() runs in the editor's post-tick, after the worlds ticked: a frame is counted when the game was unpaused then."""

    def __init__(self):
        self.frames = 0
        self.session = 0  # one more at each Play In Editor that starts, from enter_play or the editor's own Play button
        self._was_playing = False
        self.last_tick = time.monotonic()
        self.fps = 0.0

    def tick(self):
        now = time.monotonic()
        delta = now - self.last_tick
        self.last_tick = now
        if delta > 0:
            self.fps = 0.9 * self.fps + 0.1 / delta if self.fps else 1.0 / delta
        world = game_world()
        if (world is not None) != self._was_playing:
            self._was_playing = world is not None
            if world is not None:
                # A new game: its frames from zero. Only enter_play used to reset them, and a Play In Editor started from
                # the editor's toolbar counted on from the last one.
                self.frames = 0
                self.session += 1
        if world is not None and not unreal.GameplayStatics.is_game_paused(world):
            self.frames += 1

    def state(self):
        world = game_world()
        playing = _level_editor().is_in_play_in_editor()
        return {
            "isPlaying": playing,
            "isPaused": bool(world is not None and unreal.GameplayStatics.is_game_paused(world)),
            "time": unreal.GameplayStatics.get_time_seconds(world) if world is not None else 0.0,
            "frameCount": self.frames if playing else 0,
            "fps": round(self.fps, 1),
        }

    def enter(self):
        if not _level_editor().is_in_play_in_editor():
            self.frames = 0
            _level_editor().editor_request_begin_play()
        return self.state()  # Play In Editor starts on the next frame: the server polls play.state until it runs

    def exit(self):
        if _level_editor().is_in_play_in_editor():
            _level_editor().editor_request_end_play()
        return self.state()

    def pause(self, paused):
        world = self._world()
        unreal.GameplayStatics.set_game_paused(world, bool(paused))
        return self.state()

    def step(self, frames):
        """Unpaused here, in the editor's post-tick; paused again in the post-tick of the frame that brings the count:
        the game ran exactly that many frames between."""
        world = self._world()
        frames = max(1, int(frames))
        until = self.frames + frames
        session = self.session
        unreal.GameplayStatics.set_game_paused(world, False)

        def poll():
            # The game ended (or ended and started again) before the count: its world is gone, and the answer is now,
            # not at the timeout, with the dead world left alone.
            if self.session != session or game_world() is None:
                raise RequestError(f"Play In Editor ended before the game ran {frames} frames")
            if self.frames < until:
                return Deferred.PENDING
            unreal.GameplayStatics.set_game_paused(world, True)
            return self.state()

        return Deferred(poll, timeout_s=10.0 + frames * 0.1, timeout_message=f"the game did not run {frames} frames in time")

    @staticmethod
    def _world():
        world = game_world()
        if world is None:
            raise RequestError("No game is running: enter_play first")
        return world


# ---------------------------------------------------------------------------------------------------------------------
# The engine, for the core
# ---------------------------------------------------------------------------------------------------------------------

class UnrealEngine:
    """What the core's Plug serves: the editor's hello, its methods, and the frame rate at every update()."""

    def __init__(self):
        self._play = Playback()

    def hello(self):
        project = unreal.Paths.convert_relative_path_to_full(unreal.Paths.project_dir())
        return {
            "engine": "Unreal", "version": unreal.SystemLibrary.get_engine_version(), "language": "python",
            "capabilities": ["execute", "capture", "play", "selection"],
            "project": project.rstrip("/\\") or None, "window": "Unreal Editor", "pid": os.getpid(),
        }

    def tick(self):
        self._play.tick()

    def dispatch(self, method, p):
        if method == "scene.roots":
            tree = _Tree()
            return [node_info(a, tree) for a in tree.kids(None)]
        if method == "scene.node":
            tree = _Tree()
            actor = actor_at(p.get("path"), required=False, tree=tree)
            return node_info(actor, tree) if actor is not None else None
        if method == "scene.children":
            tree = _Tree()
            return [node_info(a, tree) for a in tree.kids(actor_at(p.get("path"), tree=tree))]
        if method == "scene.query":
            return query(p.get("type"), p.get("name"), p.get("tag"), p.get("max"), bool(p.get("includeInactive")))
        if method == "scene.create":
            with unreal.ScopedEditorTransaction("AkerMCP: create"):
                return create(p.get("type"), p.get("name"), p.get("parent"))
        if method == "scene.delete":
            with unreal.ScopedEditorTransaction("AkerMCP: delete"):
                return delete(actor_at(p.get("path")), p.get("recursive") is not False)
        if method == "scene.count":
            return len(all_actors())
        if method == "node.properties":
            return properties_of(actor_at(p.get("path")))
        if method == "node.methods":
            actor_at(p.get("path"))
            return _METHODS
        if method == "node.components":
            return components_of(actor_at(p.get("path")))
        if method == "node.get":
            return to_json(read(actor_at(p.get("path")), p.get("property")))
        if method == "node.set":
            with unreal.ScopedEditorTransaction(f"AkerMCP: {p.get('property')}"):
                write(actor_at(p.get("path")), p.get("property"), p.get("value"))
            return None
        if method == "node.call":
            with unreal.ScopedEditorTransaction(f"AkerMCP: {p.get('method')}"):
                return to_json(call(actor_at(p.get("path")), p.get("method"), p.get("args")))
        if method == "execute":
            with unreal.ScopedEditorTransaction("AkerMCP: execute"):
                return script.execute(str(p.get("code") or ""), script.timeout_of(p), _globals, to_json)
        if method == "evaluate":
            return script.evaluate(list(p.get("expressions") or []), script.timeout_of(p), _globals(lambda *a: None), to_json)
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
            selected = list(_actors_subsystem().get_selected_level_actors())
            return path_of(selected[0]) if selected else None
        if method == "editor.selection.set":
            _actors_subsystem().set_selected_level_actors([actor_at(p.get("path"))])
            return None
        raise RequestError(f"Unreal's plug does not serve '{method}'")
