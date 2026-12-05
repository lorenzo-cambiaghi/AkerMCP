# Game-ready asset helpers for AkerMCP Blender: mesh diagnostics, GLB/FBX export with explicit color-space reporting,
# batch kit export (one file per object), transform application, LOD generation, and Cycles texture baking.
import contextlib
import fnmatch
import json
import os
import re

import bpy
import mathutils

from .core.rpc import RequestError


# ---------------------------------------------------------------------------------------------------------------------
# Helpers & mesh QA diagnostics
# ---------------------------------------------------------------------------------------------------------------------

def _scene():
    return bpy.context.scene


def _in_scene(obj):
    return _scene().objects.get(obj.name) is not None


def _subtree(obj, include_children):
    out = [obj]
    if include_children:
        out += [c for c in obj.children_recursive if _in_scene(c)]
    return out


def _export_path(path, extension):
    if not isinstance(path, str) or not path.strip():
        raise RequestError("export needs a file path")
    path = path.strip()
    if path.startswith("//"):
        path = path[2:]
    if not os.path.isabs(path):
        if not bpy.data.filepath:
            raise RequestError("a relative path is relative to the .blend file, and this one is not saved: give an absolute path")
        path = bpy.path.abspath("//" + path)
    if not path.lower().endswith(extension):
        path += extension
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    return path


def _resolve_dir(folder):
    if not isinstance(folder, str) or not folder.strip():
        raise RequestError("output directory path is required")
    folder = folder.strip()
    if folder.startswith("//"):
        folder = folder[2:]
    if not os.path.isabs(folder):
        if not bpy.data.filepath:
            raise RequestError("a relative output directory requires a saved .blend file: give an absolute path")
        folder = bpy.path.abspath("//" + folder)
    os.makedirs(folder, exist_ok=True)
    return folder


def _safe_filename(name):
    safe = re.sub(r"[^A-Za-z0-9._-]", "_", str(name or "object")).strip("._")
    return safe or "object"


@contextlib.contextmanager
def selected_only(objects):
    """Selects only `objects` (making the first active) and restores the previous selection on exit."""
    layer = bpy.context.view_layer
    before = [o for o in _scene().objects if o.select_get()]
    active = layer.objects.active
    try:
        for o in before:
            o.select_set(False)
        for o in objects:
            o.select_set(True)
        layer.objects.active = objects[0] if objects else None
        yield
    finally:
        for o in objects:
            if o.name in _scene().objects:
                o.select_set(False)
        for o in before:
            if o.name in _scene().objects:
                o.select_set(True)
        if active is not None and active.name in _scene().objects:
            layer.objects.active = active


@contextlib.contextmanager
def _temporarily_centered(obj, enabled):
    """Temporarily moves `obj` to world origin (0, 0, 0) during export so grid-laid-out kit pieces export centered."""
    if not enabled:
        yield
        return
    saved = obj.location.copy()
    try:
        obj.location = (0.0, 0.0, 0.0)
        bpy.context.view_layer.update()
        yield
    finally:
        obj.location = saved
        bpy.context.view_layer.update()


def _filter_op_kwargs(op, kwargs):
    """Drops kwargs unsupported by this Blender version's operator RNA so exports work cleanly across 4.2/4.3/4.5+."""
    try:
        valid = set(op.get_rna_type().properties.keys())
        return {k: v for k, v in kwargs.items() if k in valid}
    except Exception:
        return kwargs


def world_bounds(obj):
    """World-space axis-aligned bounding box (min, max) as {x, y, z} dicts, or None if unavailable."""
    if not hasattr(obj, "bound_box") or not obj.bound_box:
        return None
    pts = [obj.matrix_world @ mathutils.Vector(corner) for corner in obj.bound_box]
    mn = mathutils.Vector((min(p.x for p in pts), min(p.y for p in pts), min(p.z for p in pts)))
    mx = mathutils.Vector((max(p.x for p in pts), max(p.y for p in pts), max(p.z for p in pts)))
    return (
        {"x": round(mn.x, 5), "y": round(mn.y, 5), "z": round(mn.z, 5)},
        {"x": round(mx.x, 5), "y": round(mx.y, 5), "z": round(mx.z, 5)},
    )


def color_attributes_of(mesh):
    out = []
    attrs = getattr(mesh, "color_attributes", None)
    if attrs is not None:
        active_name = attrs.active_color.name if attrs.active_color else None
        for attr in attrs:
            # FLOAT_COLOR is stored linear in Blender; BYTE_COLOR is stored sRGB and linearized on glTF export.
            out.append({
                "name": attr.name,
                "domain": attr.domain,
                "data_type": attr.data_type,
                "blender_space": "linear" if attr.data_type == "FLOAT_COLOR" else "sRGB",
                "active": attr.name == active_name,
            })
    return out


def mesh_stats(obj):
    """Game-asset QA summary for a mesh object (triangle count, UVs, color attributes, world AABB, scale check)."""
    if obj.type != "MESH" or obj.data is None:
        return None
    mesh = obj.data
    tris = sum(max(0, len(p.vertices) - 2) for p in mesh.polygons)
    uvs = [uv.name for uv in mesh.uv_layers]
    colors = color_attributes_of(mesh)
    bounds = world_bounds(obj)
    scale = obj.scale
    unapplied_scale = any(abs(c - 1.0) > 1e-4 for c in (scale.x, scale.y, scale.z))
    return {
        "vertices": len(mesh.vertices),
        "polygons": len(mesh.polygons),
        "triangles": tris,
        "uv_layers": uvs,
        "color_attributes": colors,
        "bounds_min": bounds[0] if bounds else None,
        "bounds_max": bounds[1] if bounds else None,
        "has_unapplied_scale": unapplied_scale,
    }


def _parse_export_options(raw_second_arg, extra_dict=None):
    """Backward-compatible parser: second arg may be bool `include_children` or an options dict."""
    opts = {}
    if isinstance(raw_second_arg, bool):
        opts["include_children"] = raw_second_arg
    elif isinstance(raw_second_arg, dict):
        opts.update(raw_second_arg)
    if isinstance(extra_dict, dict):
        opts.update(extra_dict)
    return opts


# ---------------------------------------------------------------------------------------------------------------------
# GLB & FBX export (single object + batch kit)
# ---------------------------------------------------------------------------------------------------------------------

def export_glb(obj, path, options=None):
    """Exports `obj` (and optionally its children) to GLB with game-ready defaults and explicit color-space reporting."""
    opts = options if isinstance(options, dict) else {}
    target = _export_path(path, ".glb")
    include_children = bool(opts.get("include_children", True))
    apply_modifiers = bool(opts.get("apply_modifiers", True))
    yup = bool(opts.get("yup", True))
    normals = bool(opts.get("normals", True))
    texcoords = bool(opts.get("texcoords", True))
    tangents = bool(opts.get("tangents", False))
    draco = bool(opts.get("draco", False))
    center_origin = bool(opts.get("center_origin", False))

    vertex_color = str(opts.get("vertex_color", "ACTIVE")).upper()
    if vertex_color not in ("ACTIVE", "MATERIAL", "NAME", "NONE"):
        raise RequestError(f"vertex_color must be ACTIVE, MATERIAL, NAME or NONE (got '{vertex_color}')")

    materials = str(opts.get("materials", "EXPORT")).upper()
    if materials not in ("EXPORT", "PLACEHOLDER", "VIEWPORT", "NONE"):
        raise RequestError(f"materials must be EXPORT, PLACEHOLDER, VIEWPORT or NONE (got '{materials}')")

    objects = _subtree(obj, include_children)
    meshes = [o for o in objects if o.type == "MESH" and o.data is not None]
    all_color_attrs = []
    warnings = []
    for m in meshes:
        attrs = color_attributes_of(m.data)
        all_color_attrs.extend({"object": m.name, **a} for a in attrs)
        if vertex_color in ("ACTIVE", "NAME") and not attrs:
            warnings.append(f"Mesh '{m.name}' has no color attributes; COLOR_0 will not be written.")

    kwargs = {
        "filepath": target,
        "export_format": "GLB",
        "use_selection": True,
        "export_apply": apply_modifiers,
        "export_yup": yup,
        "export_normals": normals,
        "export_texcoords": texcoords,
        "export_tangents": tangents,
        "export_materials": materials,
        "export_vertex_color": vertex_color,
        "export_all_vertex_colors": vertex_color != "NONE",
        "export_active_vertex_color_when_no_material": vertex_color == "ACTIVE",
        "export_draco_mesh_compression_enable": draco,
    }
    if vertex_color == "NAME" and opts.get("vertex_color_name"):
        kwargs["export_vertex_color_name"] = str(opts["vertex_color_name"])

    filtered = _filter_op_kwargs(bpy.ops.export_scene.gltf, kwargs)
    with _temporarily_centered(obj, center_origin):
        with selected_only(objects):
            bpy.ops.export_scene.gltf(**filtered)

    # Compute summary stats across exported meshes.
    stats = [mesh_stats(m) for m in meshes]
    total_verts = sum(s["vertices"] for s in stats if s)
    total_tris = sum(s["triangles"] for s in stats if s)
    bounds = world_bounds(obj)

    return {
        "path": target,
        "format": "GLB",
        "objects": [o.name for o in objects],
        "applied_modifiers": apply_modifiers,
        "yup": yup,
        "normals": normals,
        "texcoords": texcoords,
        "tangents": tangents,
        "materials": materials,
        "vertex_color": vertex_color,
        # glTF 2.0 specification: COLOR_0 is ALWAYS linear RGBA (Blender converts BYTE_COLOR sRGB -> linear on export).
        "vertex_color_space": "linear" if vertex_color != "NONE" else "none",
        "color_attributes": all_color_attrs,
        "centered_origin": center_origin,
        "vertices": total_verts,
        "triangles": total_tris,
        "bounds_min": bounds[0] if bounds else None,
        "bounds_max": bounds[1] if bounds else None,
        "warnings": warnings,
    }


def export_fbx(obj, path, options=None):
    """Exports `obj` (and optionally its children) to FBX with game-ready defaults."""
    opts = options if isinstance(options, dict) else {}
    target = _export_path(path, ".fbx")
    include_children = bool(opts.get("include_children", True))
    apply_modifiers = bool(opts.get("apply_modifiers", True))
    center_origin = bool(opts.get("center_origin", False))
    yup = bool(opts.get("yup", True))

    objects = _subtree(obj, include_children)
    kwargs = {
        "filepath": target,
        "use_selection": True,
        "use_mesh_modifiers": apply_modifiers,
        "axis_forward": str(opts.get("axis_forward", "-Z")),
        "axis_up": str(opts.get("axis_up", "Y" if yup else "Z")),
        "mesh_smooth_type": str(opts.get("mesh_smooth_type", "FACE")),
        "apply_scale_options": str(opts.get("apply_scale_options", "FBX_SCALE_ALL")),
        "bake_space_transform": bool(opts.get("bake_space_transform", False)),
    }
    if "vertex_color" in opts:
        vc = str(opts["vertex_color"]).upper()
        kwargs["colors_type"] = "NONE" if vc == "NONE" else ("LINEAR" if vc == "LINEAR" else "SRGB")

    filtered = _filter_op_kwargs(bpy.ops.export_scene.fbx, kwargs)
    with _temporarily_centered(obj, center_origin):
        with selected_only(objects):
            bpy.ops.export_scene.fbx(**filtered)

    meshes = [o for o in objects if o.type == "MESH" and o.data is not None]
    stats = [mesh_stats(m) for m in meshes]
    return {
        "path": target,
        "format": "FBX",
        "objects": [o.name for o in objects],
        "applied_modifiers": apply_modifiers,
        "centered_origin": center_origin,
        "vertices": sum(s["vertices"] for s in stats if s),
        "triangles": sum(s["triangles"] for s in stats if s),
    }


def export_batch(output_dir, options=None, fallback_parent=None):
    """Exports many objects in one call, one file per object named after it (`<output_dir>/<name>.glb|fbx`)."""
    opts = dict(options) if isinstance(options, dict) else {}
    out_dir = _resolve_dir(output_dir)
    fmt = str(opts.get("format", "glb")).lower().lstrip(".")
    if fmt not in ("glb", "fbx"):
        raise RequestError(f"export_batch format must be 'glb' or 'fbx' (got '{fmt}')")

    # Select candidate objects: explicit list > collection > parent > pattern > all visible meshes in scene.
    explicit = opts.get("objects")
    collection_name = opts.get("collection")
    pattern = opts.get("pattern")
    include_hidden = bool(opts.get("include_hidden", False))
    mesh_only = bool(opts.get("mesh_only", True))
    use_parent = opts.get("from_children", False)

    if isinstance(explicit, list) and explicit:
        candidates = []
        for entry in explicit:
            name = str(entry).rsplit("/", 1)[-1]
            obj = bpy.data.objects.get(name)
            if obj is None or not _in_scene(obj):
                raise RequestError(f"export_batch: object '{entry}' not found in scene")
            candidates.append(obj)
    elif collection_name:
        col = bpy.data.collections.get(str(collection_name))
        if col is None:
            raise RequestError(f"export_batch: no collection named '{collection_name}'")
        candidates = [o for o in col.all_objects if _in_scene(o)]
    elif use_parent and fallback_parent is not None:
        candidates = [c for c in fallback_parent.children if _in_scene(c)]
    else:
        candidates = list(_scene().objects)

    selected = []
    for o in candidates:
        if mesh_only and o.type != "MESH":
            continue
        if not include_hidden and (o.hide_viewport or o.hide_get()):
            continue
        if pattern and not fnmatch.fnmatchcase(o.name.lower(), str(pattern).lower()):
            continue
        selected.append(o)

    if not selected:
        raise RequestError("export_batch matched 0 objects (check collection, pattern, or mesh_only/include_hidden).")

    # Default center_origin=True for batch kits (so pieces laid out on a grid export centered at origin),
    # and include_children=False so each object exports cleanly as its own file unless asked otherwise.
    per_opts = dict(opts)
    per_opts.setdefault("center_origin", True)
    per_opts.setdefault("include_children", False)

    exported = []
    failed = []
    for o in sorted(selected, key=lambda item: item.name.lower()):
        file_path = os.path.join(out_dir, f"{_safe_filename(o.name)}.{fmt}")
        try:
            info = export_glb(o, file_path, per_opts) if fmt == "glb" else export_fbx(o, file_path, per_opts)
            exported.append({"name": o.name, **info})
        except Exception as e:
            failed.append({"name": o.name, "error": str(e)})

    manifest_path = None
    if opts.get("manifest"):
        mp = opts["manifest"]
        manifest_path = mp if isinstance(mp, str) else os.path.join(out_dir, "manifest.json")
        if not os.path.isabs(manifest_path):
            manifest_path = os.path.join(out_dir, manifest_path)
        with open(manifest_path, "w", encoding="utf-8", newline="\n") as f:
            json.dump({"format": fmt.upper(), "count": len(exported), "exported": exported, "failed": failed}, f, indent=2)

    vc = str(per_opts.get("vertex_color", "ACTIVE")).upper()
    return {
        "output_dir": out_dir,
        "format": fmt.upper(),
        "count": len(exported),
        "failed_count": len(failed),
        "vertex_color_space": "linear" if fmt == "glb" and vc != "NONE" else "none",
        "manifest_path": manifest_path,
        "exported": exported,
        "failed": failed,
    }


# ---------------------------------------------------------------------------------------------------------------------
# Asset pipeline helpers: apply_transforms, create_lod, bake_textures
# ---------------------------------------------------------------------------------------------------------------------

def apply_transforms(obj, location=False, rotation=True, scale=True):
    with selected_only([obj]):
        bpy.ops.object.transform_apply(location=bool(location), rotation=bool(rotation), scale=bool(scale))
    return {"object": obj.name, "location": bool(location), "rotation": bool(rotation), "scale": bool(scale)}


def create_lod(obj, ratio=0.4, name=None, apply_existing=True):
    """Creates a decimated LOD duplicate (e.g. `<name>-lod1`) ready for game shadow/distance LOD export."""
    if obj.type != "MESH" or obj.data is None:
        raise RequestError(f"create_lod requires a mesh object ('{obj.name}' is {obj.type})")
    ratio = float(ratio)
    if not (0.01 <= ratio <= 1.0):
        raise RequestError(f"create_lod ratio must be between 0.01 and 1.0 (got {ratio})")

    copy = obj.copy()
    copy.data = obj.data.copy()
    copy.name = str(name) if name else f"{obj.name}-lod1"
    for col in obj.users_collection:
        col.objects.link(copy)

    with selected_only([copy]):
        if apply_existing:
            for mod in list(copy.modifiers):
                try:
                    bpy.ops.object.modifier_apply(modifier=mod.name)
                except RuntimeError:
                    pass
        src_stats = mesh_stats(copy)
        dec = copy.modifiers.new(name="AkerLOD", type="DECIMATE")
        dec.decimate_type = "COLLAPSE"
        dec.ratio = ratio
        bpy.ops.object.modifier_apply(modifier=dec.name)

    lod_stats = mesh_stats(copy)
    return {
        "name": copy.name,
        "source_triangles": src_stats["triangles"] if src_stats else 0,
        "lod_triangles": lod_stats["triangles"] if lod_stats else 0,
        "ratio": ratio,
    }


def bake_textures(obj, output_dir, options=None):
    """Bakes albedo (DIFFUSE color-only, sRGB) and/or tangent-space NORMAL (Non-Color) PNG textures using Cycles CPU.
    Supports self-baking procedural shaders or baking from `source_object` (high-poly -> low-poly). Restores all scene
    render/color settings afterwards."""
    if obj.type != "MESH" or obj.data is None:
        raise RequestError(f"bake_textures requires a mesh object ('{obj.name}' is {obj.type})")
    if not obj.data.uv_layers:
        raise RequestError(f"Mesh '{obj.name}' has no UV layer to bake into; unwrap it first.")

    opts = options if isinstance(options, dict) else {}
    out_dir = _resolve_dir(output_dir)
    maps = [str(m).upper() for m in (opts.get("maps") or ["DIFFUSE", "NORMAL"])]
    resolution = max(32, min(4096, int(opts.get("resolution", 512))))
    margin = max(0, min(64, int(opts.get("margin", 8))))
    samples = max(1, min(128, int(opts.get("samples", 16))))
    prefix = _safe_filename(opts.get("prefix") or obj.name)
    cage_extrusion = float(opts.get("cage_extrusion", 0.05))
    source_name = opts.get("source_object")
    source_obj = None
    if source_name:
        source_obj = bpy.data.objects.get(str(source_name).rsplit("/", 1)[-1])
        if source_obj is None:
            raise RequestError(f"bake_textures: source_object '{source_name}' not found")

    scene = _scene()
    saved_engine = scene.render.engine
    saved_device = scene.cycles.device if hasattr(scene, "cycles") else None
    saved_samples = scene.cycles.samples if hasattr(scene, "cycles") else None
    saved_vt = scene.view_settings.view_transform
    saved_img_fmt = (
        scene.render.image_settings.file_format,
        scene.render.image_settings.color_mode,
        scene.render.image_settings.color_depth,
    )

    # Ensure target has a node material so Cycles knows which Image Texture node to bake into.
    created_mat = None
    if obj.active_material is None:
        created_mat = bpy.data.materials.new(f"__aker_bake_{obj.name}")
        created_mat.use_nodes = True
        obj.data.materials.append(created_mat)
    mat = obj.active_material
    mat.use_nodes = True
    nodes = mat.node_tree.nodes

    results = {}
    temp_images = []
    temp_node = None
    try:
        scene.render.engine = "CYCLES"
        if hasattr(scene, "cycles"):
            scene.cycles.device = "CPU"
            scene.cycles.samples = samples
        # Standard view transform guarantees true sRGB albedo output without AgX/Filmic tone-mapping drift.
        scene.view_settings.view_transform = "Standard"
        scene.render.image_settings.file_format = "PNG"
        scene.render.image_settings.color_mode = "RGBA"
        scene.render.image_settings.color_depth = "8"

        temp_node = nodes.new("ShaderNodeTexImage")
        temp_node.name = "__aker_bake_target"
        for n in nodes:
            n.select = False
        temp_node.select = True
        nodes.active = temp_node

        sel_objects = [obj] if source_obj is None else [source_obj, obj]
        with selected_only(sel_objects):
            # Active object MUST be the low-poly target `obj` when using selected_to_active.
            bpy.context.view_layer.objects.active = obj
            for kind in maps:
                if kind not in ("DIFFUSE", "NORMAL", "ROUGHNESS", "AO", "EMIT"):
                    raise RequestError(f"Unsupported bake map '{kind}' (use DIFFUSE, NORMAL, ROUGHNESS, AO, or EMIT)")
                is_color = kind in ("DIFFUSE", "EMIT")
                suffix = {"DIFFUSE": "albedo", "NORMAL": "normal", "ROUGHNESS": "roughness", "AO": "ao", "EMIT": "emit"}[kind]
                img = bpy.data.images.new(f"__aker_bake_{prefix}_{suffix}", width=resolution, height=resolution, alpha=False)
                img.colorspace_settings.name = "sRGB" if is_color else "Non-Color"
                temp_images.append(img)
                temp_node.image = img

                bake_kwargs = {
                    "type": kind,
                    "margin": margin,
                    "use_clear": True,
                    "use_selected_to_active": source_obj is not None,
                    "cage_extrusion": cage_extrusion,
                }
                if kind == "DIFFUSE":
                    bake_kwargs["pass_filter"] = {"COLOR"}
                elif kind == "NORMAL":
                    bake_kwargs["normal_space"] = "TANGENT"
                bpy.ops.object.bake(**_filter_op_kwargs(bpy.ops.object.bake, bake_kwargs))

                out_file = os.path.join(out_dir, f"{prefix}-{suffix}.png")
                img.filepath_raw = out_file
                img.file_format = "PNG"
                img.save()
                results[kind.lower()] = {
                    "path": out_file,
                    "color_space": "sRGB" if is_color else "Non-Color",
                    "resolution": resolution,
                }
    finally:
        if temp_node is not None and temp_node.name in nodes:
            nodes.remove(temp_node)
        for img in temp_images:
            try:
                bpy.data.images.remove(img)
            except Exception:
                pass
        if created_mat is not None:
            try:
                obj.data.materials.clear()
                bpy.data.materials.remove(created_mat)
            except Exception:
                pass
        scene.render.engine = saved_engine
        if saved_device is not None and hasattr(scene, "cycles"):
            scene.cycles.device = saved_device
        if saved_samples is not None and hasattr(scene, "cycles"):
            scene.cycles.samples = saved_samples
        scene.view_settings.view_transform = saved_vt
        scene.render.image_settings.file_format, scene.render.image_settings.color_mode, scene.render.image_settings.color_depth = saved_img_fmt

    return {
        "object": obj.name,
        "source_object": source_obj.name if source_obj else None,
        "output_dir": out_dir,
        "maps": results,
    }
