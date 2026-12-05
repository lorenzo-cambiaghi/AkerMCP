# Session-to-script recorder for AkerMCP Blender: captures every mutating operation (create, delete, set_property,
# call_method, execute) and writes a standalone, deterministic `bpy` Python script that rebuilds the entire scene
# from `--factory-startup` with fixed RNG seeds.
import os
import textwrap

from .core.rpc import RequestError

# Methods that produce output artifacts (included in exported scripts when `include_exports=True`).
_EXPORT_METHODS = {"export_glb", "export_fbx", "export_batch", "bake_textures"}
# Meta-methods that inspect or export the recording itself and must never be recorded.
_UNRECORDED_METHODS = {"export_script", "clear_history", "get_history"}


class SessionRecorder:
    """Tracks mutating calls made in a Blender session and emits a self-contained headless rebuild script."""

    def __init__(self, blend_base=None, empty_base=False, seed=42):
        self.blend_base = blend_base or None
        self.empty_base = bool(empty_base)
        self.seed = int(seed)
        self.steps = []

    def reset_clean(self, empty=False):
        """Called on `new_scene`: clears history and marks the baseline as clean `--factory-startup`."""
        self.blend_base = None
        self.empty_base = bool(empty)
        self.steps.clear()

    def mark_blend_base(self, blend_path):
        """Called on `open_scene`: records that subsequent edits sit on top of an existing .blend file."""
        self.blend_base = blend_path
        self.empty_base = False
        self.steps.clear()

    def clear(self):
        self.steps.clear()

    def record_create(self, kind, name, parent):
        self.steps.append(("create", {"type": kind, "name": name, "parent": parent}))

    def record_delete(self, path, recursive):
        self.steps.append(("delete", {"path": path, "recursive": bool(recursive)}))

    def record_set(self, path, prop, value):
        self.steps.append(("set", {"path": path, "property": prop, "value": value}))

    def record_call(self, path, method, args):
        if method in _UNRECORDED_METHODS:
            return
        self.steps.append(("call", {"path": path, "method": method, "args": list(args or [])}))

    def record_execute(self, code):
        self.steps.append(("execute", {"code": str(code or "")}))

    def summary(self):
        return {
            "step_count": len(self.steps),
            "self_contained": self.blend_base is None,
            "blend_base": self.blend_base,
            "empty_base": self.empty_base,
            "seed": self.seed,
            "steps": [{"index": i + 1, "kind": kind} for i, (kind, _) in enumerate(self.steps)],
        }

    def export(self, path, options=None):
        opts = options if isinstance(options, dict) else {}
        if not isinstance(path, str) or not path.strip():
            raise RequestError("export_script needs an output file path (e.g. 'C:/proj/Tools/kit.py')")

        allow_blend_base = bool(opts.get("allow_blend_base", False))
        include_exports = bool(opts.get("include_exports", True))
        seed = int(opts.get("seed", self.seed))
        if seed == 0:
            # mathutils.noise.seed_set(0) does not seed with 0: Blender takes it as "seed from the clock".
            raise RequestError(
                "seed 0 is not a fixed seed in Blender: mathutils.noise.seed_set(0) seeds from the clock, so the script "
                f"would not rebuild the same scene twice. Pass another seed; the session's is {self.seed}."
            )

        if self.blend_base and not allow_blend_base:
            raise RequestError(
                f"This session started from '{self.blend_base}', so the recorded steps alone cannot rebuild the scene "
                "from --factory-startup. Start a fresh session without --blend (or call new_scene first) for a "
                "self-contained script, or pass allow_blend_base=true to emit bpy.ops.wm.open_mainfile()."
            )

        target = path.strip()
        if not target.lower().endswith(".py"):
            target += ".py"
        if not os.path.isabs(target):
            target = os.path.abspath(target)
        os.makedirs(os.path.dirname(target) or ".", exist_ok=True)

        source = self._render_source(target, seed, include_exports)
        with open(target, "w", encoding="utf-8", newline="\n") as f:
            f.write(source)

        emitted = sum(
            1 for kind, data in self.steps
            if include_exports or not (kind == "call" and data["method"] in _EXPORT_METHODS)
        )
        return {
            "path": target,
            "steps_written": emitted,
            "seed": seed,
            "self_contained": self.blend_base is None,
            "blend_base": self.blend_base,
            "include_exports": include_exports,
            "run_command": f'blender --background --factory-startup --python "{target}"',
        }

    def _render_source(self, target_path, seed, include_exports):
        filename = os.path.basename(target_path)
        lines = [
            f"# Generated by AkerMCP Blender session recorder.",
            f"# Rebuild headless: blender --background --factory-startup --python {filename} -- [out_dir]",
            "import fnmatch",
            "import json",
            "import math",
            "import os",
            "import random",
            "import re",
            "import sys",
            "",
            "sys.dont_write_bytecode = True",
            "",
            "import bmesh",
            "import bpy",
            "import mathutils",
            "import mathutils.noise",
            "from mathutils import Color, Euler, Matrix, Quaternion, Vector",
            "",
            f"SEED = {seed}",
            "random.seed(SEED)",
            "mathutils.noise.seed_set(SEED)",
            "try:",
            "    import numpy as _np",
            "    _np.random.seed(SEED)",
            "except ImportError:",
            "    pass",
            "",
            "OUT_DIR = sys.argv[sys.argv.index('--') + 1] if '--' in sys.argv and len(sys.argv) > sys.argv.index('--') + 1 else None",
            "",
        ]

        if self.blend_base:
            lines.append(f"bpy.ops.wm.open_mainfile(filepath={self.blend_base!r})")
        else:
            lines.append(f"bpy.ops.wm.read_factory_settings(use_empty={self.empty_base!r})")

        lines += [
            "",
            "C = bpy.context",
            "D = bpy.data",
            "",
            "",
            "def path_of(obj):",
            "    names = []",
            "    while obj is not None:",
            "        names.append(obj.name)",
            "        obj = obj.parent",
            "    return '/' + '/'.join(reversed(names))",
            "",
            "",
            "def find(path):",
            "    if not isinstance(path, str) or not path.startswith('/') or path == '/':",
            "        return None",
            "    obj = bpy.data.objects.get(path.rsplit('/', 1)[1])",
            "    if obj is None or path_of(obj) != path or bpy.context.scene.objects.get(obj.name) is None:",
            "        return None",
            "    return obj",
            "",
            "",
            "def log(*args):",
            "    print(*args, flush=True)",
            "",
            "",
            "_ALIASES = {'position': 'location', 'rotation': 'rotation_euler', 'material': 'active_material'}",
            "_PRINCIPLED = {",
            "    'base_color': 'Base Color', 'metallic': 'Metallic', 'roughness': 'Roughness', 'alpha': 'Alpha',",
            "    'emission_color': 'Emission Color', 'emission_strength': 'Emission Strength', 'ior': 'IOR',",
            "}",
            "_LIGHTS = {'light': 'POINT', 'pointlight': 'POINT', 'sunlight': 'SUN', 'sun': 'SUN', 'spotlight': 'SPOT', 'spot': 'SPOT', 'arealight': 'AREA', 'area': 'AREA'}",
            "_ID_COLLECTIONS = {'Object': 'objects', 'Material': 'materials', 'Mesh': 'meshes', 'Image': 'images', 'Collection': 'collections', 'World': 'worlds', 'Camera': 'cameras', 'Light': 'lights'}",
            "",
            "",
            "def _create_obj(kind, name, parent_path):",
            "    key = (kind or 'empty').replace('_', '').replace(' ', '').lower()",
            "    name = name or (kind or 'Empty').title()",
            "    parent = find(parent_path) if parent_path not in (None, '', '/') else None",
            "    if key in ('empty', 'object', 'node'):",
            "        data = None",
            "    elif key == 'camera':",
            "        data = bpy.data.cameras.new(name)",
            "    elif key in _LIGHTS:",
            "        data = bpy.data.lights.new(name, _LIGHTS[key])",
            "    else:",
            "        bm = bmesh.new()",
            "        try:",
            "            if key == 'cube': bmesh.ops.create_cube(bm, size=2.0)",
            "            elif key in ('sphere', 'uvsphere'): bmesh.ops.create_uvsphere(bm, u_segments=32, v_segments=16, radius=1.0)",
            "            elif key == 'icosphere': bmesh.ops.create_icosphere(bm, subdivisions=2, radius=1.0)",
            "            elif key == 'plane': bmesh.ops.create_grid(bm, x_segments=1, y_segments=1, size=1.0)",
            "            elif key == 'cylinder': bmesh.ops.create_cone(bm, cap_ends=True, segments=32, radius1=1.0, radius2=1.0, depth=2.0)",
            "            elif key == 'cone': bmesh.ops.create_cone(bm, cap_ends=True, segments=32, radius1=1.0, radius2=0.0, depth=2.0)",
            "            elif key in ('monkey', 'suzanne'): bmesh.ops.create_monkey(bm)",
            "            else: raise ValueError(f'Unsupported create type: {kind}')",
            "            data = bpy.data.meshes.new(name)",
            "            bm.to_mesh(data)",
            "        finally:",
            "            bm.free()",
            "    obj = bpy.data.objects.new(name, data)",
            "    col = parent.users_collection[0] if parent is not None and parent.users_collection else bpy.context.scene.collection",
            "    col.objects.link(obj)",
            "    if parent is not None:",
            "        obj.parent = parent",
            "    return obj",
            "",
            "",
            "def _delete_obj(path, recursive=True):",
            "    obj = find(path)",
            "    if obj is None:",
            "        return",
            "    doomed = [obj] + (list(obj.children_recursive) if recursive else [])",
            "    if not recursive:",
            "        for child in obj.children:",
            "            w = child.matrix_world.copy()",
            "            child.parent = obj.parent",
            "            child.matrix_world = w",
            "    for o in reversed(doomed):",
            "        bpy.data.objects.remove(o, do_unlink=True)",
            "",
            "",
            "def _principled(mat):",
            "    if mat is None or not mat.use_nodes or mat.node_tree is None:",
            "        return None",
            "    return next((n for n in mat.node_tree.nodes if n.type == 'BSDF_PRINCIPLED'), None)",
            "",
            "",
            "def _set_prop(path, dotted, value):",
            "    obj = bpy.context.scene if path == '/Scene' else find(path)",
            "    if obj is None:",
            "        raise RuntimeError(f'Object not found: {path}')",
            "    parts = dotted.split('.')",
            "    target = obj",
            "    for seg in parts[:-1]:",
            "        if target is obj and seg in _ALIASES: seg = _ALIASES[seg]",
            "        if isinstance(target, bpy.types.bpy_prop_collection):",
            "            target = target.get(seg) if target.get(seg) is not None else target[int(seg)]",
            "        elif isinstance(target, bpy.types.Material) and seg in _PRINCIPLED:",
            "            target = _principled(target).inputs[_PRINCIPLED[seg]]",
            "        else:",
            "            target = getattr(target, seg)",
            "    last = _ALIASES.get(parts[-1], parts[-1]) if target is obj else parts[-1]",
            "    if target is obj and last in ('hide', 'visible'):",
            "        obj.hide_set(bool(value) if last == 'hide' else not bool(value))",
            "        return",
            "    if isinstance(target, bpy.types.Material) and last in _PRINCIPLED and _principled(target) is not None:",
            "        target, last = _principled(target).inputs[_PRINCIPLED[last]], 'default_value'",
            "    if isinstance(target, (Vector, Euler, Color, Quaternion)):",
            "        setattr(target, last, float(value))",
            "        return",
            "    if type(target).__name__ == 'bpy_prop_array' and last in ('r', 'g', 'b', 'a', 'x', 'y', 'z', 'w'):",
            "        idx = ('r', 'g', 'b', 'a').index(last) if last in ('r', 'g', 'b', 'a') else ('x', 'y', 'z', 'w').index(last)",
            "        target[idx] = float(value)",
            "        return",
            "    cur = getattr(target, last)",
            "    if isinstance(value, dict):",
            "        keys = ('r', 'g', 'b', 'a') if len(cur) in (3, 4) and any(k in value for k in ('r', 'g', 'b', 'a')) else (('w', 'x', 'y', 'z') if isinstance(cur, Quaternion) else ('x', 'y', 'z', 'w'))",
            "        low = {k.lower(): v for k, v in value.items()}",
            "        value = [type(cur[i])(low[k]) if k in low else cur[i] for i, k in enumerate(keys[:len(cur)])]",
            "    elif isinstance(value, str) and hasattr(target, 'bl_rna'):",
            "        prop = target.bl_rna.properties.get(last)",
            "        if prop is not None and prop.type == 'POINTER':",
            "            col = getattr(bpy.data, _ID_COLLECTIONS.get(prop.fixed_type.bl_rna.identifier, ''), None)",
            "            if col is not None: value = col.get(value)",
            "    setattr(target, last, value)",
            "",
            "",
            "def _select_only(objs):",
            "    for o in bpy.context.scene.objects:",
            "        o.select_set(False)",
            "    for o in objs:",
            "        o.select_set(True)",
            "    if objs:",
            "        bpy.context.view_layer.objects.active = objs[0]",
            "",
            "",
            "def _filter_kwargs(op, kw):",
            "    valid = set(op.get_rna_type().properties.keys())",
            "    return {k: v for k, v in kw.items() if k in valid}",
            "",
            "",
            "def _redirect_out(path):",
            "    if OUT_DIR:",
            "        os.makedirs(OUT_DIR, exist_ok=True)",
            "        return os.path.join(OUT_DIR, os.path.basename(path))",
            "    os.makedirs(os.path.dirname(path) or '.', exist_ok=True)",
            "    return path",
            "",
            "",
            "def _call_obj(path, method, args):",
            "    if method == 'export_batch':",
            "        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else {}",
            "        out_dir = OUT_DIR or str(args[0])",
            "        os.makedirs(out_dir, exist_ok=True)",
            "        fmt = str(opts.get('format', 'glb')).lower().lstrip('.')",
            "        pat = opts.get('pattern')",
            "        col = bpy.data.collections.get(str(opts['collection'])) if opts.get('collection') else None",
            "        pool = list(col.all_objects) if col else list(bpy.context.scene.objects)",
            "        for item in sorted(pool, key=lambda o: o.name.lower()):",
            "            if item.type != 'MESH': continue",
            "            if pat and not fnmatch.fnmatchcase(item.name.lower(), str(pat).lower()): continue",
            "            per = dict(opts); per.setdefault('center_origin', True); per.setdefault('include_children', False)",
            "            safe = re.sub(r'[^A-Za-z0-9._-]', '_', item.name).strip('._') or 'object'",
            "            _call_obj(path_of(item), 'export_glb' if fmt == 'glb' else 'export_fbx', [os.path.join(out_dir, f'{safe}.{fmt}'), per])",
            "        return",
            "    obj = find(path)",
            "    if obj is None:",
            "        raise RuntimeError(f'Object not found: {path}')",
            "    if method == 'add_modifier':",
            "        kind = str(args[0]).upper()",
            "        obj.modifiers.new(name=str(args[1]) if len(args) > 1 and args[1] else kind.title(), type=kind)",
            "    elif method == 'apply_modifier':",
            "        _select_only([obj])",
            "        bpy.ops.object.modifier_apply(modifier=str(args[0]))",
            "    elif method == 'assign_material':",
            "        mat = bpy.data.materials.get(str(args[0]))",
            "        if mat is None and len(args) > 1 and args[1]:",
            "            mat = bpy.data.materials.new(str(args[0]))",
            "            mat.use_nodes = True",
            "        if len(obj.material_slots) == 0: obj.data.materials.append(mat)",
            "        else: obj.active_material = mat",
            "    elif method in ('shade_smooth', 'shade_flat'):",
            "        for poly in obj.data.polygons: poly.use_smooth = (method == 'shade_smooth')",
            "        obj.data.update()",
            "    elif method == 'look_at':",
            "        t = args[0]",
            "        pt = Vector((t['x'], t['y'], t['z'])) if isinstance(t, dict) else Vector(t)",
            "        obj.rotation_euler = (pt - obj.matrix_world.translation).to_track_quat('-Z', 'Y').to_euler()",
            "    elif method == 'duplicate':",
            "        copy = obj.copy()",
            "        if obj.data is not None: copy.data = obj.data.copy()",
            "        if args and args[0]: copy.name = str(args[0])",
            "        for col in obj.users_collection: col.objects.link(copy)",
            "    elif method == 'apply_transforms':",
            "        _select_only([obj])",
            "        loc = bool(args[0]) if len(args) > 0 else False",
            "        rot = bool(args[1]) if len(args) > 1 else True",
            "        scl = bool(args[2]) if len(args) > 2 else True",
            "        bpy.ops.object.transform_apply(location=loc, rotation=rot, scale=scl)",
            "    elif method == 'create_lod':",
            "        ratio = float(args[0]) if len(args) > 0 else 0.4",
            "        name = str(args[1]) if len(args) > 1 and args[1] else f'{obj.name}-lod1'",
            "        copy = obj.copy(); copy.data = obj.data.copy(); copy.name = name",
            "        for col in obj.users_collection: col.objects.link(copy)",
            "        _select_only([copy])",
            "        for m in list(copy.modifiers): bpy.ops.object.modifier_apply(modifier=m.name)",
            "        dec = copy.modifiers.new('AkerLOD', 'DECIMATE'); dec.ratio = ratio",
            "        bpy.ops.object.modifier_apply(modifier=dec.name)",
            "    elif method == 'export_glb':",
            "        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else ({'include_children': args[1]} if len(args) > 1 and isinstance(args[1], bool) else {})",
            "        out = _redirect_out(str(args[0]))",
            "        objs = [obj] + (list(obj.children_recursive) if opts.get('include_children', True) else [])",
            "        vc = str(opts.get('vertex_color', 'ACTIVE')).upper()",
            "        saved = obj.location.copy()",
            "        if opts.get('center_origin', False): obj.location = (0.0, 0.0, 0.0)",
            "        try:",
            "            _select_only(objs)",
            "            bpy.ops.export_scene.gltf(**_filter_kwargs(bpy.ops.export_scene.gltf, {",
            "                'filepath': out, 'export_format': 'GLB', 'use_selection': True,",
            "                'export_apply': bool(opts.get('apply_modifiers', True)), 'export_yup': bool(opts.get('yup', True)),",
            "                'export_normals': bool(opts.get('normals', True)), 'export_texcoords': bool(opts.get('texcoords', True)),",
            "                'export_tangents': bool(opts.get('tangents', False)), 'export_materials': str(opts.get('materials', 'EXPORT')).upper(),",
            "                'export_vertex_color': vc, 'export_all_vertex_colors': vc != 'NONE',",
            "                'export_active_vertex_color_when_no_material': vc == 'ACTIVE',",
            "            }))",
            "        finally:",
            "            obj.location = saved",
            "    elif method == 'export_fbx':",
            "        opts = args[1] if len(args) > 1 and isinstance(args[1], dict) else ({'include_children': args[1]} if len(args) > 1 and isinstance(args[1], bool) else {})",
            "        out = _redirect_out(str(args[0]))",
            "        objs = [obj] + (list(obj.children_recursive) if opts.get('include_children', True) else [])",
            "        saved = obj.location.copy()",
            "        if opts.get('center_origin', False): obj.location = (0.0, 0.0, 0.0)",
            "        try:",
            "            _select_only(objs)",
            "            bpy.ops.export_scene.fbx(**_filter_kwargs(bpy.ops.export_scene.fbx, {",
            "                'filepath': out, 'use_selection': True, 'use_mesh_modifiers': bool(opts.get('apply_modifiers', True)),",
            "            }))",
            "        finally:",
            "            obj.location = saved",
            "",
            "",
            "# -----------------------------------------------------------------------------",
            "# Recorded session steps",
            "# -----------------------------------------------------------------------------",
            "",
        ]

        step_num = 0
        for kind, data in self.steps:
            if not include_exports and kind == "call" and data["method"] in _EXPORT_METHODS:
                continue
            step_num += 1
            if kind == "create":
                lines.append(f"_create_obj({data['type']!r}, {data['name']!r}, {data['parent']!r})")
            elif kind == "delete":
                lines.append(f"_delete_obj({data['path']!r}, recursive={data['recursive']!r})")
            elif kind == "set":
                lines.append(f"_set_prop({data['path']!r}, {data['property']!r}, {data['value']!r})")
            elif kind == "call":
                lines.append(f"_call_obj({data['path']!r}, {data['method']!r}, {data['args']!r})")
            elif kind == "execute":
                # Wrapped in a function so `return` statements from interactive `execute` calls remain valid Python.
                lines.append(f"def _step_{step_num}():")
                lines.append("    scene = bpy.context.scene")
                body = textwrap.dedent(data["code"]).strip("\n")
                if not body.strip():
                    lines.append("    pass")
                else:
                    for raw in body.splitlines():
                        lines.append("    " + raw if raw.strip() else "")
                lines.append(f"_step_{step_num}()")
                lines.append("")

        lines.append("print('AkerMCP script rebuild complete.', flush=True)")
        return "\n".join(lines) + "\n"
