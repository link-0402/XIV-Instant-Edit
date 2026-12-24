"""Headless Blender smoke test for standalone Simple Export."""

import contextlib
import dataclasses
import hashlib
import importlib
import json
import os
import re
import sys
import tempfile
import threading
import time
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
import bpy

sys.path.insert(0, str(Path(__file__).resolve().parent))
from blender_fixtures import addon_session, temporary_scene_data
from armature_regression import assert_combination, assert_combination_export


def require_refusal(error):
    """An operator's own refusal and a crash inside it both raise a RuntimeError; only the crash has a traceback."""
    if "Traceback" in str(error):
        raise error


def assert_corner_aware_uv_export(addon) -> None:
    mesh = bpy.data.meshes.new("UVSeamRegressionData")
    mesh.from_pydata(
        [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)],
        [],
        [(0, 1, 2), (0, 2, 3)],
    )
    mesh.update()
    obj = bpy.data.objects.new("UV Seam Regression", mesh)
    bpy.context.collection.objects.link(obj)

    # A non-export layer before uv0 used to make physical-layer slicing select
    # the wrong data. uv0 also has a discontinuity at shared vertex 0.
    ignored = mesh.uv_layers.new(name="Lightmap")
    ignored.uv.foreach_set("vector", [0.5, 0.5] * 6)
    uv0_values = [
        0.0, 0.0,
        1.0, 0.0,
        1.0, 1.0,
        0.75, 0.75,
        0.25, 0.75,
        0.0, 1.0,
    ]
    uv1_values = [
        0.1, 0.1,
        0.9, 0.1,
        0.9, 0.9,
        0.2, 0.8,
        0.8, 0.2,
        0.1, 0.9,
    ]
    uv0 = mesh.uv_layers.new(name="uv0")
    uv1 = mesh.uv_layers.new(name="uv1")
    uv0.uv.foreach_set("vector", uv0_values)
    uv1.uv.foreach_set("vector", uv1_values)

    constructor = importlib.import_module(f"{addon.__name__}.io.model.exp.constructor")
    streams_module = importlib.import_module(f"{addon.__name__}.io.model.exp.streams")
    declaration = constructor.decl_from_blend_mesh([obj])
    indices, streams, _shapes, source_vertices = streams_module.get_submesh_streams(
        obj, declaration, False
    )

    if len(source_vertices) <= len(mesh.vertices):
        raise AssertionError("A UV seam did not expand the shared Blender vertex")

    packed_uvs = streams[1]["uv0"]
    loop_vertices = [loop.vertex_index for loop in mesh.loops]
    for loop_idx, source_vertex in enumerate(loop_vertices):
        export_vertex = int(indices[loop_idx])
        if int(source_vertices[export_vertex]) != source_vertex:
            raise AssertionError("Corner mapping changed a loop's source vertex")

        expected = (
            uv0_values[loop_idx * 2],
            1.0 - uv0_values[loop_idx * 2 + 1],
            uv1_values[loop_idx * 2],
            1.0 - uv1_values[loop_idx * 2 + 1],
        )
        actual = tuple(float(value) for value in packed_uvs[export_vertex])
        if any(abs(got - want) > 1e-6 for got, want in zip(actual, expected)):
            raise AssertionError(
                f"Loop {loop_idx} UVs were reassociated: actual={actual}, expected={expected}"
            )

    print("[PASS] Corner-aware export preserves UV seams and logical layer order")
    bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.meshes.remove(mesh)


def assert_export_vertex_count(addon) -> None:
    constructor = importlib.import_module(f"{addon.__name__}.io.model.exp.constructor")
    streams_module = importlib.import_module(f"{addon.__name__}.io.model.exp.streams")
    scene_module = importlib.import_module(f"{addon.__name__}.io.model.exp.scene")
    ui = importlib.import_module(f"{addon.__name__}.ui")
    # About 100,000 triangles, a UV seam where the sphere's map wraps, and one sharp edge.
    bpy.ops.mesh.primitive_uv_sphere_add(segments=256, ring_count=200)
    obj = bpy.context.active_object
    obj.name = "0.0 Vertex Count"
    obj.data.shade_smooth()
    obj.data.edges[300].use_edge_sharp = True
    copy = obj.copy()
    copy.data = obj.data.copy()
    bpy.context.collection.objects.link(copy)
    try:
        started = time.perf_counter()
        count, no_shapes, _estimated = constructor.export_vertex_count([obj])
        elapsed = time.perf_counter() - started
        if no_shapes:
            raise AssertionError(f"A mesh without shape keys counted {no_shapes} shape vertices")
        # The exporter splits seams and sharp edges first; that must not change the count.
        scene_module.prepare_export_mesh(copy)
        declaration = constructor.decl_from_blend_mesh([copy])
        source_vertices = streams_module.get_submesh_streams(copy, declaration, False)[3]
        if count != len(source_vertices):
            raise AssertionError(f"Counted {count} vertices, the exporter writes {len(source_vertices)}")
        if count <= len(obj.data.vertices):
            raise AssertionError(f"The seam did not split vertices: {count} of {len(obj.data.vertices)}")

        # Each exported shape key adds a copy of every split vertex it moves. Keys the export
        # drops (not shp, or rue ones) add nothing.
        obj.shape_key_add(name="Basis")
        lifted = obj.shape_key_add(name="shp_lift")
        moved = {vertex.index for vertex in obj.data.vertices if vertex.co.z > 0.5}
        for index in moved:
            lifted.data[index].co.z += 0.01
        for name in ("Size", "shpx_rue_lift"):
            dropped = obj.shape_key_add(name=name, from_mix=False)
            for point in dropped.data:
                point.co.x += 0.01
        split = streams_module.get_corner_vertices(obj, constructor.decl_from_blend_mesh([obj]), False)[1]
        expected = sum(1 for vertex in split if vertex in moved)
        vertices, shape_vertices, estimated = constructor.export_vertex_count([obj])
        if vertices != count or shape_vertices != expected or not shape_vertices or estimated:
            raise AssertionError(f"Counted {vertices} + {shape_vertices} vertices with shape keys, "
                                 f"expected {count} + {expected} (estimated: {estimated})")
        # A modifier that changes the vertex count leaves the keys on the mesh before it; the export
        # still writes them, so the count estimates them from each key's share of moved vertices.
        mirror = obj.modifiers.new("Mirror", "MIRROR")
        mirror.use_mirror_merge = False
        bpy.context.view_layer.update()
        evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
        try:
            mirrored, mirrored_shapes, estimated = constructor.export_vertex_count([evaluated])
        finally:
            evaluated.data.free_tangents()
        if not count < mirrored <= 2 * count or not estimated or not expected <= mirrored_shapes <= 3 * expected:
            raise AssertionError(f"With a mirror, counted {mirrored} + {mirrored_shapes} (estimated: {estimated}), "
                                 f"expected up to {2 * count} + about {2 * expected}, estimated")
        settings = bpy.context.scene.xiv_ie_settings
        keep = settings.keep_shapekeys
        ui._vertex_counts.clear()
        ui._stale_vertex_counts.clear()
        try:
            ui._vertex_count([obj])
            ui.count_stale_vertices()
            settings.keep_shapekeys = True
            marked = ui._vertex_count_estimated([obj])
            settings.keep_shapekeys = False
            unmarked = ui._vertex_count_estimated([obj])
        finally:
            settings.keep_shapekeys = keep
        if not marked or unmarked:
            raise AssertionError(f"The panel marks the estimate {marked} with and {unmarked} without Keep Shape Keys")
        obj.modifiers.remove(mirror)
        bpy.context.view_layer.update()
        # The panel adds the shape vertices only when Keep Shape Keys exports them.
        settings = bpy.context.scene.xiv_ie_settings
        keep = settings.keep_shapekeys
        ui._vertex_counts.clear()
        ui._stale_vertex_counts.clear()
        try:
            ui._vertex_count([obj])
            ui.count_stale_vertices()
            settings.keep_shapekeys = False
            shown_off = ui._vertex_count([obj])
            settings.keep_shapekeys = True
            shown_on = ui._vertex_count([obj])
        finally:
            settings.keep_shapekeys = keep
        if shown_off != count or shown_on != count + expected:
            raise AssertionError(f"The panel shows {shown_off} without and {shown_on} with Keep Shape Keys, "
                                 f"expected {count} and {count + expected}")
        obj.shape_key_clear()
        ui._vertex_counts.clear()
        ui._stale_vertex_counts.clear()

        # The panel counts the evaluated mesh, shows the Blender count until counted, and settles.
        decimate = obj.modifiers.new("Decimate", "DECIMATE")
        decimate.ratio = 0.5
        bpy.context.view_layer.update()
        key = (obj.session_uid,)
        if ui._vertex_count([obj]) != len(obj.data.vertices) or key not in ui._stale_vertex_counts:
            raise AssertionError("An uncounted group did not show its Blender vertex count")
        ui.count_stale_vertices()
        decimated = constructor.export_vertex_count([obj.evaluated_get(bpy.context.evaluated_depsgraph_get())])[0]
        obj.evaluated_get(bpy.context.evaluated_depsgraph_get()).data.free_tangents()
        if ui._vertex_count([obj]) != decimated or decimated >= count:
            raise AssertionError(f"The panel shows {ui._vertex_count([obj])}, the decimated mesh exports {decimated}")
        bpy.context.view_layer.update()
        if ui._stale_vertex_counts:
            raise AssertionError("Counting vertices updated the scene and counted again")
        decimate.ratio = 0.25
        bpy.context.view_layer.update()
        if key not in ui._stale_vertex_counts or ui._vertex_count([obj]) != decimated:
            raise AssertionError("A changed modifier did not mark the count stale, keeping the last count")
        # Posing the armature that deforms the mesh leaves the count alone.
        rig_data = bpy.data.armatures.new("Vertex Count Rig")
        rig = bpy.data.objects.new("Vertex Count Rig", rig_data)
        bpy.context.collection.objects.link(rig)
        bpy.context.view_layer.objects.active = rig
        bpy.ops.object.mode_set(mode="EDIT")
        rig_data.edit_bones.new("Bone").tail = (0, 0, 1)
        bpy.ops.object.mode_set(mode="OBJECT")
        obj.modifiers.new("Armature", "ARMATURE").object = rig
        obj.vertex_groups.new(name="Bone").add(list(range(len(obj.data.vertices))), 1.0, "REPLACE")
        bpy.context.view_layer.update()
        ui.count_stale_vertices()
        bpy.context.view_layer.update()
        ui._stale_vertex_counts.clear()
        rig.pose.bones["Bone"].rotation_mode = "XYZ"
        rig.pose.bones["Bone"].rotation_euler.x = 0.5
        bpy.context.view_layer.update()
        posed_stale = key in ui._stale_vertex_counts
        # Picking another bone or painting weights in Weight Paint leaves the count alone too.
        obj.vertex_groups.new(name="Other")
        bpy.context.view_layer.objects.active = obj
        bpy.ops.object.mode_set(mode="WEIGHT_PAINT")
        try:
            bpy.context.view_layer.update()
            ui._stale_vertex_counts.clear()
            obj.vertex_groups.active_index = 0
            bpy.context.view_layer.update()
            obj.vertex_groups["Bone"].add([0], 0.5, "REPLACE")
            obj.data.update()
            bpy.context.view_layer.update()
            painted_stale = key in ui._stale_vertex_counts
            # An edit counts once Edit Mode is left, also when it is left straight for Weight Paint.
            bpy.ops.object.mode_set(mode="EDIT")
            bpy.ops.mesh.select_all(action="SELECT")
            bpy.ops.mesh.subdivide()
            bpy.context.view_layer.update()
            ui.count_stale_vertices()
            if bpy.app.timers.is_registered(ui.count_stale_vertices):
                bpy.app.timers.unregister(ui.count_stale_vertices)
            bpy.ops.object.mode_set(mode="WEIGHT_PAINT")
            bpy.context.view_layer.update()
            recount_scheduled = bpy.app.timers.is_registered(ui.count_stale_vertices)
            ui.count_stale_vertices()
            shown_edited = ui._vertex_count([obj])
            evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
            try:
                edited = constructor.export_vertex_count([evaluated])[0]
            finally:
                evaluated.data.free_tangents()
        finally:
            bpy.ops.object.mode_set(mode="OBJECT")
        bpy.data.objects.remove(rig, do_unlink=True)
        bpy.data.armatures.remove(rig_data)
        if posed_stale:
            raise AssertionError("Posing the armature marked the vertex count stale")
        if painted_stale:
            raise AssertionError("Switching the active group or painting weights marked the vertex count stale")
        if not recount_scheduled or shown_edited != edited:
            raise AssertionError(f"After Edit Mode, Weight Paint shows {shown_edited} (recount scheduled: "
                                 f"{recount_scheduled}), the edited mesh exports {edited}")
        print(
            f"[PASS] Export vertex count matches the exporter: {len(obj.data.vertices)} Blender vertices "
            f"export as {count}, counted in {elapsed:.2f}s for {len(obj.data.polygons)} faces"
        )
    finally:
        for item in (obj, copy):
            mesh = item.data
            bpy.data.objects.remove(item, do_unlink=True)
            bpy.data.meshes.remove(mesh)
        ui._vertex_counts.clear()
        ui._vertex_parts.clear()
        ui._stale_vertex_counts.clear()


def assert_mesh_group_conflict_resolution(addon) -> None:
    importer = importlib.import_module(f"{addon.__name__}.io.model.importer")
    visible = []
    hidden = []
    try:
        for name in ("0.0 Visible A", "1.0 Visible B"):
            mesh = bpy.data.meshes.new(f"{name} Data")
            obj = bpy.data.objects.new(name, mesh)
            bpy.context.collection.objects.link(obj)
            visible.append(obj)
        hidden_mesh = bpy.data.meshes.new("9.0 Hidden Data")
        hidden_obj = bpy.data.objects.new("9.0 Hidden", hidden_mesh)
        bpy.context.collection.objects.link(hidden_obj)
        hidden_obj.hide_set(True)
        hidden.append(hidden_obj)

        _visible_groups = importer.visible_mesh_group_ids()
        if _visible_groups != {0, 1}:
            raise AssertionError(f"hidden mesh groups leaked into visibility scan: {_visible_groups}")
        if importer.mesh_group_conflict_offset((0, 1, 2), _visible_groups) != 2:
            raise AssertionError("incoming groups 0,1,2 were not shifted to 2,3,4")
        if importer.mesh_group_conflict_offset((3, 4), _visible_groups) != 0:
            raise AssertionError("non-conflicting incoming groups were shifted")
        print("[PASS] MDL imports resolve visible mesh-group conflicts while ignoring hidden groups")
    finally:
        for obj in visible + hidden:
            mesh = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            if mesh.users == 0:
                bpy.data.meshes.remove(mesh)


def assert_dropped_shape_keys_warning(addon) -> None:
    export = importlib.import_module(f"{addon.__name__}.mesh.export")
    settings = bpy.context.scene.xiv_ie_settings
    objects = []

    def create(name: str, material: str, keys=()):
        mesh = bpy.data.meshes.new(f"{name} Data")
        mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        obj["xiv_material"] = material
        for key in keys:
            obj.shape_key_add(name=key)
        objects.append(obj)
        return obj

    try:
        gear = create("0.0 Gear", "/mt_c0201e6023_top_a.mtrl", ("Basis", "shp_wa_"))
        body = create("1.0 Body", "/mt_c0201b0001_bibo.mtrl", ("Basis", "shp_yab_c"))
        nails = create("2.0 Nails", "mt_c0201b0001_yafinger.mtrl", ("Basis", "shp_yab_c"))
        unexported = create("3.0 Sculpt", "/mt_c0201e6023_top_a.mtrl", ("Basis", "Sculpt"))
        plain = create("4.0 Plain", "/mt_c0201e6023_top_a.mtrl")

        settings.keep_shapekeys = False
        dropped = export.check_dropped_shape_keys(objects)
        if dropped != [gear.name]:
            raise AssertionError(
                f"Only the gear's shp keys should warn; body-material meshes and non-shp keys don't: {dropped}")
        if gear.name not in export.dropped_shape_keys_warning(objects):
            raise AssertionError("The warning sentence does not name the mesh losing its shape keys")
        if export.check_dropped_shape_keys([body, nails, unexported, plain]):
            raise AssertionError("Meshes without exportable shape keys or on the body material warned")
        settings.keep_shapekeys = True
        if export.check_dropped_shape_keys(objects) or export.dropped_shape_keys_warning(objects):
            raise AssertionError("Keep Shape Keys on still warns about dropped shape keys")
    finally:
        settings.keep_shapekeys = False
        for obj in objects:
            mesh = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            bpy.data.meshes.remove(mesh)
    print("[PASS] Exports without Keep Shape Keys warn about shp keys, except on the body material")


def assert_mesh_name_conversion(addon) -> None:
    objects = []

    def create(name: str, hidden: bool = False):
        mesh = bpy.data.meshes.new(f"{name} Data")
        mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        if hidden:
            obj.hide_set(True)
        objects.append(obj)
        return obj

    try:
        body = create("Body 0.0")
        lod = create("Body 1.0 LOD1")
        hidden = create("Hidden 2.0", hidden=True)
        prefix = create("3.0 Already Prefix LOD2")
        unrelated = create("Unrelated Mesh")

        if bpy.ops.xiv_ie.convert_mesh_names() != {"FINISHED"}:
            raise AssertionError("Mesh-name conversion operator did not finish")
        expected = {
            body: "0.0 Body",
            lod: "1.0 Body LOD1",
            hidden: "2.0 Hidden",
            prefix: "3.0 Already Prefix LOD2",
            unrelated: "Unrelated Mesh",
        }
        for obj, name in expected.items():
            if obj.name != name:
                raise AssertionError(f"Mesh-name conversion produced {obj.name!r}, expected {name!r}")

        context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
        if context_module.mesh_ids_from_name(lod) != (1, 0, 1):
            raise AssertionError("Suffix-form LOD mesh name was not parsed consistently")
        print("[PASS] Toolbox mesh-name conversion handles suffix IDs, LODs, hidden meshes, and prefixes")
    finally:
        for obj in objects:
            mesh = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            if mesh.users == 0:
                bpy.data.meshes.remove(mesh)

    collision_objects = []
    try:
        existing = create("4.0 Existing")
        suffix = create("Existing 4.0")
        collision_objects = [existing, suffix]
        before = {obj.as_pointer(): obj.name for obj in collision_objects}
        try:
            bpy.ops.xiv_ie.convert_mesh_names()
        except RuntimeError as error:
            require_refusal(error)
        else:
            raise AssertionError("Mesh-name conversion did not abort on a target collision")
        if any(obj.name != before[obj.as_pointer()] for obj in collision_objects):
            raise AssertionError("Mesh-name conversion partially renamed objects after a collision")
        print("[PASS] Toolbox mesh-name conversion aborts without changes on collisions")
    finally:
        for obj in collision_objects:
            if obj.name not in bpy.data.objects:
                continue
            mesh = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            if mesh.users == 0:
                bpy.data.meshes.remove(mesh)


@contextlib.contextmanager
def mesh_ids_at_end(addon):
    prefs = importlib.import_module(f"{addon.__name__}.preferences").get_prefs()
    prefs.mesh_ids_at_end = True
    try:
        yield
    finally:
        prefs.mesh_ids_at_end = False


def assert_mesh_ids_at_end(addon) -> None:
    """With Mesh IDs at End on, every name the add-on gives reads back as the IDs it stands for."""
    context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
    materials = importlib.import_module(f"{addon.__name__}.materials")
    preferences = importlib.import_module(f"{addon.__name__}.preferences")
    ids_of = context_module.mesh_ids_from_name
    collection = bpy.context.scene.collection

    def create(name, hidden=False):
        mesh = bpy.data.meshes.new(f"{name} Data")
        mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        obj = bpy.data.objects.new(name, mesh)
        collection.objects.link(obj)
        if hidden:
            obj.hide_set(True)
        return obj

    def require(actual, expected, what):
        if actual != expected:
            raise AssertionError(f"{what}: {actual!r}, expected {expected!r}")

    require(preferences.XIVIEPreferences.bl_rna.properties["mesh_ids_at_end"].default, False,
            "Mesh IDs at End default")
    require(context_module.free_mesh_object_name(1, 2, "Top", 1), "1.2 Top LOD1", "Name with the switch off")

    with mesh_ids_at_end(addon), temporary_scene_data():
        body, lod = create("80.0 Body"), create("80.0 Body LOD1")
        copied, bare = create("80.1 Body.001"), create("80.2")
        like_an_id, already = create("80.3 9.9 Odd"), create("Kept 80.4")
        long = create("80.5 " + "\u00e9" * 200)
        long_ids = ids_of(long)
        require(bpy.ops.xiv_ie.convert_mesh_names(), {"FINISHED"}, "Conversion to the end")
        require([obj.name for obj in (body, lod, copied, bare, like_an_id, already)],
                ["Body 80.0", "Body 80.0 LOD1", "Body.001 80.1", "80.2", "80.3 9.9 Odd", "Kept 80.4"],
                "Names converted to the end")
        require((ids_of(long), long.name.endswith(" 80.5")), (long_ids, True), "IDs of a name at Blender's limit")
        require(ids_of(like_an_id), (80, 3, 0), "IDs of a label that reads as an ID")
        require(materials.convert_mesh_names(bpy.context.scene.objects), 0, "A second conversion")

    # Blender would count "Shown 81.1" up to "Shown 81.001" where a hidden mesh has the name.
    with mesh_ids_at_end(addon), temporary_scene_data():
        create("Shown 81.1", hidden=True)
        moved, moved_lod = create("81.0 Shown"), create("81.0 Shown LOD1")
        visible = [moved, moved_lod]
        materials.commit_mesh_id_plan({obj.as_pointer(): (81, 1) for obj in visible}, visible)
        require([obj.name for obj in visible], ["Shown.001 81.1", "Shown 81.1 LOD1"], "Renumbered names")
        require([ids_of(obj) for obj in visible], [(81, 1, 0), (81, 1, 1)], "Renumbered IDs")

    with mesh_ids_at_end(addon), temporary_scene_data():
        front, after = create("Front 82.0"), create("After 82.1")
        require(bpy.ops.xiv_ie.duplicate_backfaces(mesh_group=82, mesh_part=0), {"FINISHED"}, "Backfaces")
        require(sorted(obj.name for obj in bpy.context.scene.objects if ids_or_none(context_module, obj, 82)),
                ["After 82.2", "Front 82.0", "Front Backfaces 82.1"], "Names after Duplicate with Backfaces")

    # The copy takes its original's place in the model, so it needs its IDs whatever the switch says.
    with temporary_scene_data():
        original = create("Baked 83.2")
        require(bpy.ops.xiv_ie.bake_mesh_copy(mesh_group=83, mesh_part=2), {"FINISHED"}, "Bake to Copy")
        copy = bpy.context.view_layer.objects.active
        require((copy.name, original.hide_get()), ("Baked.001 83.2", True), "Baked copy")
        require(ids_of(copy), (83, 2, 0), "Baked copy's IDs")
    print("[PASS] Mesh IDs at End names converted, renumbered and duplicated parts so their IDs read back")


def ids_or_none(context_module, obj, group):
    ids = context_module.try_mesh_ids_from_name(obj) if obj.type == "MESH" else None
    return ids is not None and ids[0] == group


def assert_simple_import_folder(addon):
    operators = importlib.import_module(f"{addon.__name__}.operators")
    settings = bpy.context.scene.xiv_ie_settings
    saved = {name: getattr(settings, name) for name in (
        "simple_import_set_export_directory", "simple_import_use_existing_skeleton", "export_directory")}
    try:
        with temporary_scene_data():
            simple_import_module = importlib.import_module(f"{addon.__name__}.io.model")
            original_simple_import = simple_import_module.ModelImport.from_file
            original_simple_import_model = operators.XIVModel.from_file
            before_simple_import = {item.as_pointer() for item in bpy.data.objects}

            class FakeSimpleImportModel:
                bones = ()

            def fake_simple_import(_file_path, _import_name, **_kwargs):
                mesh = bpy.data.meshes.new("SimpleImportFolderMeshData")
                mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
                imported = bpy.data.objects.new("SimpleImportFolderMesh", mesh)
                bpy.context.collection.objects.link(imported)
                return (imported,)

            simple_import_module.ModelImport.from_file = staticmethod(fake_simple_import)
            operators.XIVModel.from_file = staticmethod(lambda _path: FakeSimpleImportModel())
            try:
                with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-import-folder-") as import_root:
                    source_folder = Path(import_root) / "source"
                    source_folder.mkdir()
                    source_file = source_folder / "simple-import.mdl"
                    source_file.write_bytes(b"placeholder")
                    settings.simple_import_set_export_directory = True
                    settings.simple_import_use_existing_skeleton = False
                    settings.export_directory = str(Path(import_root) / "before-success")
                    if bpy.ops.xiv_ie.simple_import(
                        "EXEC_DEFAULT", filepath=str(source_file), import_format="MDL"
                    ) != {"FINISHED"}:
                        raise AssertionError("Simple Import folder-setting regression import failed")
                    if Path(settings.export_directory).resolve() != source_folder.resolve():
                        raise AssertionError("Simple Import did not set the export folder to its source folder")
                    recorded = [item.get("instant_edit_source_file")
                                for item in bpy.context.selected_objects if item.type == "MESH"]
                    if recorded != [str(source_file.resolve())]:
                        raise AssertionError(f"Simple Import did not record the MDL it came from: {recorded}")

                    # Several files picked at once: each is imported, all end up selected, and a
                    # failing file is skipped without undoing the others.
                    second_file = source_folder / "simple-import-second.mdl"
                    second_file.write_bytes(b"placeholder")
                    broken_file = source_folder / "simple-import-broken.mdl"
                    broken_file.write_bytes(b"placeholder")

                    def fake_or_fail_import(file_path, import_name, **kwargs):
                        if Path(file_path).name == broken_file.name:
                            raise RuntimeError("forced import failure")
                        return fake_simple_import(file_path, import_name, **kwargs)

                    simple_import_module.ModelImport.from_file = staticmethod(fake_or_fail_import)
                    before_multi = set(bpy.data.objects)
                    if bpy.ops.xiv_ie.simple_import(
                        "EXEC_DEFAULT", directory=str(source_folder), import_format="MDL",
                        files=[{"name": source_file.name}, {"name": second_file.name}],
                    ) != {"FINISHED"}:
                        raise AssertionError("Simple Import of two files failed")
                    multi_new = [item for item in bpy.data.objects if item not in before_multi]
                    # Each MDL brings its own armature.
                    if (sum(item.type == "MESH" for item in multi_new) != 2
                            or set(bpy.context.selected_objects) != set(multi_new)):
                        raise AssertionError("Simple Import of two files did not import and select both")
                    before_mixed = set(bpy.data.objects)
                    if bpy.ops.xiv_ie.simple_import(
                        "EXEC_DEFAULT", directory=str(source_folder), import_format="MDL",
                        files=[{"name": broken_file.name}, {"name": second_file.name}],
                    ) != {"FINISHED"}:
                        raise AssertionError("Simple Import cancelled when only one of two files failed")
                    if sum(item.type == "MESH" for item in bpy.data.objects if item not in before_mixed) != 1:
                        raise AssertionError("Simple Import did not keep the file that imported")
                    simple_import_module.ModelImport.from_file = staticmethod(fake_simple_import)

                    def fail_simple_import(*_args, **_kwargs):
                        raise RuntimeError("forced import failure")

                    simple_import_module.ModelImport.from_file = staticmethod(fail_simple_import)
                    retained_directory = Path(import_root) / "unchanged-after-failure"
                    settings.export_directory = str(retained_directory)
                    try:
                        bpy.ops.xiv_ie.simple_import(
                            "EXEC_DEFAULT", filepath=str(source_file), import_format="MDL"
                        )
                    except RuntimeError as error:
                        if "forced import failure" not in str(error):
                            raise
                    else:
                        raise AssertionError("Forced Simple Import failure did not cancel")
                    if Path(settings.export_directory) != retained_directory:
                        raise AssertionError("Failed Simple Import changed the export folder")
            finally:
                simple_import_module.ModelImport.from_file = original_simple_import
                operators.XIVModel.from_file = original_simple_import_model
                for item in tuple(bpy.data.objects):
                    if item.as_pointer() not in before_simple_import:
                        bpy.data.objects.remove(item, do_unlink=True)
            print("[PASS] Simple Import updates its export folder only after success")
            print("[PASS] Simple Import takes several files and skips the ones that fail")

    finally:
        for name, value in saved.items():
            setattr(settings, name, value)


def _write_skinned_glb(path, bones, offset=0.0):
    """Write a .glb with one triangle skinned to bones [(name, head)], like a Sims part."""
    data = bpy.data.armatures.new("PartRig")
    rig = bpy.data.objects.new("Sims_Armature", data)
    bpy.context.collection.objects.link(rig)
    bpy.context.view_layer.objects.active = rig
    bpy.ops.object.mode_set(mode="EDIT")
    for name, head in bones:
        bone = data.edit_bones.new(name)
        bone.head = (head[0] + offset, head[1], head[2])
        bone.tail = (head[0] + offset, head[1], head[2] + 0.1)
    bpy.ops.object.mode_set(mode="OBJECT")
    mesh = bpy.data.meshes.new("PartMesh")
    mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
    part = bpy.data.objects.new(path.stem, mesh)
    bpy.context.collection.objects.link(part)
    for name, _head in bones:
        part.vertex_groups.new(name=name).add([0, 1, 2], 1.0 / len(bones), "REPLACE")
    part.parent = rig
    part.modifiers.new("Armature", "ARMATURE").object = rig
    for item in tuple(bpy.context.selected_objects):
        item.select_set(False)
    rig.select_set(True)
    part.select_set(True)
    try:
        bpy.ops.export_scene.gltf(filepath=str(path), export_format="GLB", use_selection=True)
    finally:
        bpy.data.objects.remove(part, do_unlink=True)
        bpy.data.meshes.remove(mesh)
        bpy.data.objects.remove(rig, do_unlink=True)
        bpy.data.armatures.remove(data)


def assert_simple_import_shares_armatures():
    settings = bpy.context.scene.xiv_ie_settings
    saved = {name: getattr(settings, name) for name in (
        "simple_import_set_export_directory", "simple_import_use_existing_skeleton", "export_directory")}
    try:
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-instant-edit-parts-") as root:
            folder = Path(root)
            # Hair parts split into files: overlapping bone lists on the same rest layout,
            # and one file whose shared bone sits elsewhere.
            _write_skinned_glb(folder / "hair_a.glb", [("bone_root", (0, 0, 0)), ("bone_a", (0, 0, 1))])
            _write_skinned_glb(folder / "hair_b.glb", [("bone_root", (0, 0, 0)), ("bone_b", (0, 1, 1))])
            _write_skinned_glb(folder / "other.glb", [("bone_root", (0, 0, 0))], offset=2.0)
            settings.simple_import_set_export_directory = False
            settings.simple_import_use_existing_skeleton = False
            before = set(bpy.data.objects)
            if bpy.ops.xiv_ie.simple_import(
                "EXEC_DEFAULT", directory=str(folder),
                files=[{"name": "hair_a.glb"}, {"name": "hair_b.glb"}, {"name": "other.glb"}],
            ) != {"FINISHED"}:
                raise AssertionError("Simple Import of three glTF parts failed")
            new = [item for item in bpy.data.objects if item not in before]
            armatures = [item for item in new if item.type == "ARMATURE"]
            meshes = {item.name.split(".")[0]: item for item in new if item.type == "MESH"}
            if len(armatures) != 2 or set(meshes) != {"hair_a", "hair_b", "other"}:
                raise AssertionError(
                    f"Matching parts did not share one armature: {[(i.name, i.type) for i in new]}")

            def rig_of(mesh):
                return next(m.object for m in mesh.modifiers if m.type == "ARMATURE")

            shared = rig_of(meshes["hair_a"])
            if (rig_of(meshes["hair_b"]) is not shared or meshes["hair_b"].parent is not shared
                    or rig_of(meshes["other"]) is shared):
                raise AssertionError("Simple Import bound the parts to the wrong armatures")
            if {bone.name for bone in shared.data.bones} != {"bone_root", "bone_a", "bone_b"}:
                raise AssertionError("The shared armature did not take the second part's bones")
            if set(bpy.context.selected_objects) != set(new):
                raise AssertionError("Simple Import selected a removed armature or missed an object")
            for name, mesh in meshes.items():
                if mesh.get("instant_edit_source_file") != str((folder / f"{name}.glb").resolve()):
                    raise AssertionError(f"{name} did not record the glTF it came from: "
                                         f"{mesh.get('instant_edit_source_file')}")
        print("[PASS] Simple Import puts parts with a matching layout on one armature")
        print("[PASS] Simple Import records each mesh's source file")
    finally:
        for name, value in saved.items():
            setattr(settings, name, value)


_TRIANGLE_DAE = """<?xml version="1.0" encoding="utf-8"?>
<COLLADA xmlns="http://www.collada.org/2005/11/COLLADASchema" version="1.4.1">
  <asset><unit name="meter" meter="1"/><up_axis>Z_UP</up_axis></asset>
  <library_geometries>
    <geometry id="tri-mesh" name="tri">
      <mesh>
        <source id="tri-positions">
          <float_array id="tri-positions-array" count="9">0 0 0 1 0 0 0 1 0</float_array>
          <technique_common>
            <accessor source="#tri-positions-array" count="3" stride="3">
              <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/>
            </accessor>
          </technique_common>
        </source>
        <vertices id="tri-vertices"><input semantic="POSITION" source="#tri-positions"/></vertices>
        <triangles count="1"><input semantic="VERTEX" source="#tri-vertices" offset="0"/><p>0 1 2</p></triangles>
      </mesh>
    </geometry>
  </library_geometries>
  <library_visual_scenes>
    <visual_scene id="Scene" name="Scene">
      <node id="tri" name="tri" type="NODE"><instance_geometry url="#tri-mesh"/></node>
    </visual_scene>
  </library_visual_scenes>
  <scene><instance_visual_scene url="#Scene"/></scene>
</COLLADA>
"""


class _StubColladaImport(bpy.types.Operator):
    """Stands in for a COLLADA add-on on Blender 5: makes one triangle mesh."""
    bl_idname = "import_scene.collada"
    bl_label = "Stub COLLADA Import"

    filepath: bpy.props.StringProperty()  # type: ignore

    def execute(self, context):
        mesh = bpy.data.meshes.new("stub_dae")
        mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        context.scene.collection.objects.link(bpy.data.objects.new("stub_dae", mesh))
        return {"FINISHED"}


def assert_import_files_dae(addon, folder, post):
    """A .dae imports with Blender 4.5's own COLLADA importer or a COLLADA add-on's; without
    either (Blender 5 with no add-on) it fails with a reason and the rest of the batch still imports."""
    operators = importlib.import_module(f"{addon.__name__}.operators")
    dae = folder / "tri.dae"
    dae.write_text(_TRIANGLE_DAE, encoding="utf-8")

    def import_dae():
        before = set(bpy.data.objects)
        done = post([str(dae)])
        new = [item for item in bpy.data.objects if item not in before]
        meshes = [item for item in new if item.type == "MESH"]
        if (done.get("status") != 200 or len(meshes) != 1
                or meshes[0].get("instant_edit_source_file") != str(dae.resolve())):
            raise AssertionError(f"/import/files did not import the .dae: {done} {[item.name for item in new]}")

    if operators._collada_importer() is not None:
        import_dae()
        return
    before = set(bpy.data.objects)
    mixed = post([str(dae), str(folder / "hair_a.glb")])
    new = [item for item in bpy.data.objects if item not in before]
    if (mixed.get("status") != 200 or not mixed["body"]["warning"] or sum(item.type == "MESH" for item in new) != 1):
        raise AssertionError(f"/import/files without a COLLADA importer did not skip the .dae with a reason: {mixed}")
    alone = post([str(dae)])
    if alone.get("status") != 422 or not alone["body"]["cause"]:
        raise AssertionError(f"/import/files without a COLLADA importer did not say why: {alone}")
    bpy.utils.register_class(_StubColladaImport)
    try:
        import_dae()
    finally:
        bpy.utils.unregister_class(_StubColladaImport)


def assert_import_files_endpoint(addon):
    """The plugin's Send to Blender: /import/files runs Simple Import on Blender's main thread."""
    import urllib.error
    import urllib.request
    from http.server import ThreadingHTTPServer

    server = importlib.import_module(f"{addon.__name__}.instant_edit.server")
    if server.IMPORT_FILES_CAPABILITY not in server._status_payload()["capabilities"]:
        raise AssertionError("The add-on does not advertise file imports")
    settings = bpy.context.scene.xiv_ie_settings
    saved = {name: getattr(settings, name) for name in (
        "simple_import_set_export_directory", "simple_import_use_existing_skeleton", "export_directory")}
    listener = ThreadingHTTPServer(("127.0.0.1", 0), server._ImportHandler)
    threading.Thread(target=listener.serve_forever, daemon=True).start()

    def post(files, stash_folders=None):
        outcome = {}
        request_data = {"schema": "instant-edit.import-files", "version": 1, "files": files}
        if stash_folders is not None:
            request_data["stashFolders"] = stash_folders
        body = json.dumps(request_data).encode()

        def send():
            request = urllib.request.Request(
                f"http://127.0.0.1:{listener.server_address[1]}/import/files", data=body, method="POST",
                headers={"Content-Type": "application/json"})
            try:
                with urllib.request.urlopen(request, timeout=30) as response:
                    outcome["status"], outcome["body"] = response.status, json.loads(response.read())
            except urllib.error.HTTPError as error:
                outcome["status"], outcome["body"] = error.code, json.loads(error.read())

        sender = threading.Thread(target=send, daemon=True)
        sender.start()
        deadline = time.monotonic() + 30
        while sender.is_alive() and time.monotonic() < deadline:
            server.process_animation_queue()
            time.sleep(0.01)
        sender.join(1)
        return outcome

    try:
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-instant-edit-send-") as root:
            folder = Path(root)
            (folder / "parts").mkdir()
            _write_skinned_glb(folder / "hair_a.glb", [("bone_root", (0, 0, 0)), ("bone_a", (0, 0, 1))])
            _write_skinned_glb(folder / "parts" / "hair_b.glb", [("bone_root", (0, 0, 0)), ("bone_b", (0, 1, 1))])
            (folder / "notes.txt").write_text("not a model")
            settings.simple_import_set_export_directory = False
            settings.simple_import_use_existing_skeleton = False
            before = set(bpy.data.objects)
            done = post([str(folder / "hair_a.glb"), str(folder / "parts" / "hair_b.glb")])
            new = [item for item in bpy.data.objects if item not in before]
            if (done.get("status") != 200 or not done["body"]["imported"]
                    or sum(item.type == "ARMATURE" for item in new) != 1
                    or sum(item.type == "MESH" for item in new) != 2):
                raise AssertionError(f"/import/files did not import both parts onto one armature: {done}")
            recorded = {item.get("instant_edit_source_file") for item in new if item.type == "MESH"}
            if recorded != {str((folder / "hair_a.glb").resolve()), str((folder / "parts" / "hair_b.glb").resolve())}:
                raise AssertionError(f"/import/files did not record each mesh's source file: {recorded}")
            if any("instant_edit_stash_folder" in item for item in new):
                raise AssertionError("/import/files without stash folders recorded one")
            # Each file's stash folder, where Save to Stash saves it back; one that doesn't hold the file is dropped.
            before = set(bpy.data.objects)
            done = post([str(folder / "hair_a.glb"), str(folder / "parts" / "hair_b.glb")],
                        [str(folder), str(folder / "elsewhere")])
            new = [item for item in bpy.data.objects if item not in before and item.type == "MESH"]
            stamped = {Path(item["instant_edit_source_file"]).name: item.get("instant_edit_stash_folder") for item in new}
            if done.get("status") != 200 or stamped != {"hair_a.glb": str(folder.resolve()), "hair_b.glb": None}:
                raise AssertionError(f"/import/files did not record each mesh's stash folder: {done} {stamped}")
            for bad in (["one", "two"], "folder", [7]):
                refused = post([str(folder / "hair_a.glb")], bad)
                if refused.get("status") != 400 or refused["body"]["code"] != "invalid_stash_folders":
                    raise AssertionError(f"/import/files accepted stashFolders {bad!r}: {refused}")
            relative = post(["hair_a.glb"])
            unsupported = post([str(folder / "notes.txt")])
            missing = post([str(folder / "gone.glb")])
            # Windows reads "/\host\share" as the network path \\host\share, so it is refused like "\\host\share".
            mixed_network = post(["/\\host\\share\\hair.glb"])
            if mixed_network.get("status") != 400 or mixed_network["body"]["code"] != "invalid_file_path":
                raise AssertionError(f"/import/files accepted a network path written with mixed slashes: {mixed_network}")
            diagnostics = importlib.import_module(f"{addon.__name__}.instant_edit.diagnostics")
            try:
                server.parse_import_files(b"[" * 20000 + b"]" * 20000)
            except diagnostics.BridgeRequestError as error:
                if error.code != "invalid_json":
                    raise AssertionError(f"a deeply nested /import/files body was refused as {error.code}") from error
            else:
                raise AssertionError("a deeply nested /import/files body was accepted")
            if (relative.get("status") != 400 or relative["body"]["code"] != "invalid_file_path"
                    or unsupported.get("status") != 400 or unsupported["body"]["code"] != "unsupported_file_type"
                    or missing.get("status") != 400 or missing["body"]["code"] != "file_not_found"):
                raise AssertionError(f"/import/files accepted a bad path: {relative} {unsupported} {missing}")
            assert_import_files_dae(addon, folder, post)
        print("[PASS] /import/files imports the plugin's model files and refuses bad paths")
    finally:
        listener.shutdown()
        listener.server_close()
        for name, value in saved.items():
            setattr(settings, name, value)


def assert_mesh_studio(addon, obj, second, added_group):
    materials = importlib.import_module(f"{addon.__name__}.materials")
    with temporary_scene_data():
        # Clicking a part's name selects its objects; Shift-click adds or removes them.
        if bpy.ops.xiv_ie.select_mesh_part(mesh_group=0, mesh_part=1) != {"FINISHED"} or (
            set(bpy.context.selected_objects) != {second}
            or bpy.context.view_layer.objects.active is not second
        ):
            raise AssertionError("Clicking a mesh part did not select only that part")
        bpy.ops.xiv_ie.select_mesh_part(mesh_group=0, mesh_part=0, extend=True)
        if set(bpy.context.selected_objects) != {obj, second}:
            raise AssertionError("Shift-clicking a mesh part did not add it to the selection")
        bpy.ops.xiv_ie.select_mesh_part(mesh_group=0, mesh_part=0, extend=True)
        if set(bpy.context.selected_objects) != {second}:
            raise AssertionError("Shift-clicking a selected mesh part did not remove it")
        attribute = materials.set_mesh_part_attribute(
            [obj, second, added_group], 0, 1, "atr_nek", True
        )
        if attribute != "atr_nek" or not second.get(attribute):
            raise AssertionError("Mesh Studio attribute was not applied to the mesh part")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0, mesh_part=1, attribute="atr_nek"
        ) != {"FINISHED"} or second.get("atr_nek"):
            raise AssertionError("Mesh Studio attribute operator did not remove the attribute")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0, mesh_part=1, attribute="NEW", category="BODY_PARTS", selection="atr_nek"
        ) != {"FINISHED"} or not second.get("atr_nek"):
            raise AssertionError("Mesh Studio attribute operator did not add the attribute")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0, mesh_part=1, attribute="NEW", category="TV", selection="atr_tv_a"
        ) != {"FINISHED"} or not second.get("atr_tv_a"):
            raise AssertionError("Gear attribute preset was not added by the Mesh Studio operator")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0, mesh_part=1, attribute="atr_tv_a"
        ) != {"FINISHED"} or second.get("atr_tv_a"):
            raise AssertionError("Gear attribute preset could not be removed by the Mesh Studio operator")
        custom_attribute = "atrx_custom_mesh_tag"
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0,
            mesh_part=1,
            attribute="NEW",
            custom=True,
            custom_attribute=custom_attribute,
        ) != {"FINISHED"}:
            raise AssertionError("Custom mesh attribute operator failed")
        if (
            not second.get(custom_attribute)
            or custom_attribute not in materials.mesh_part_attributes([second])
        ):
            raise AssertionError("Custom mesh attribute did not preserve its input value")
        scene = importlib.import_module(f"{addon.__name__}.io.model.exp.scene")
        if custom_attribute not in scene.get_attributes(second):
            raise AssertionError("Custom mesh attribute was not collected for export")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0, mesh_part=1, attribute=custom_attribute
        ) != {"FINISHED"}:
            raise AssertionError("Custom mesh attribute removal operator failed")
        if second.get(custom_attribute):
            raise AssertionError("Custom mesh attribute could not be removed")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0,
            mesh_part=1,
            attribute="NEW",
            custom=True,
            custom_attribute=" Heels_Offset = 0,15 ",
        ) != {"FINISHED"} or not second.get("heels_offset=0.15"):
            raise AssertionError("A typed heels_offset=<number> attribute was rejected or not normalized")
        if "heels_offset=0.15" not in scene.get_attributes(second):
            raise AssertionError("The heels offset attribute was not collected for export")
        materials.set_mesh_part_attribute(
            [obj, second, added_group], 0, 1, "heels_offset=-0.123456", True
        )
        heels_keys = [key for key in second.keys() if key.startswith("heels_offset")]
        if heels_keys != ["heels_offset=-0.1235"]:
            raise AssertionError(f"A new heels offset did not replace the old one: {heels_keys}")
        for invalid in ("heels_offset=", "heels_offset=abc", "heels_offset=nan", "heels_offsetx=1"):
            try:
                materials.normalize_mesh_attribute(invalid)
            except ValueError:
                continue
            raise AssertionError(f"Invalid heels offset was accepted: {invalid!r}")
        if bpy.ops.xiv_ie.mesh_attribute(
            mesh_group=0, mesh_part=1, attribute="heels_offset=-0.1235"
        ) != {"FINISHED"} or any(key.startswith("heels_offset") for key in second.keys()):
            raise AssertionError("The heels offset attribute could not be removed")
        print("[PASS] Mesh Studio accepts, replaces, and removes typed heels offsets")
        second["yas"] = True
        second["yakit"] = True
        try:
            if "yas" in materials.mesh_part_attributes([second]):
                raise AssertionError("Unrelated devkit property 'yas' leaked into mesh part attributes")
            if "yakit" in materials.mesh_part_attributes([second]):
                raise AssertionError("Unrelated devkit property 'yakit' leaked into mesh part attributes")
            if "yas" in scene.get_attributes(second) or "yakit" in scene.get_attributes(second):
                raise AssertionError("Unrelated devkit property leaked into the exported attribute list")
        finally:
            del second["yas"]
            del second["yakit"]
        mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
        visible_meshobj = importlib.import_module(f"{addon.__name__}.mesh.objects").visible_meshobj
        _drop_part(addon, visible_meshobj(), second, 0, 0)
        if not second.name.startswith("0.0 ") or not obj.name.startswith("0.1 "):
            raise AssertionError("Mesh Studio part drag did not move the part upward")
        _drop_part(addon, visible_meshobj(), second, 0, 1)
        if not second.name.startswith("0.1 ") or not obj.name.startswith("0.0 "):
            raise AssertionError("Mesh Studio part drag did not restore the part order")
        _drop_group(addon, visible_meshobj(), 0, 1)
        if not obj.name.startswith("1.0 ") or not added_group.name.startswith("0.0 "):
            raise AssertionError("Mesh Studio group drag did not preserve part IDs")
        if mesh_list.group_slots({0, 1}) != [0, 1, 2]:
            raise AssertionError("Mesh Studio did not expose one trailing empty group")
        _drop_group(addon, visible_meshobj(), 1, 2)
        if not obj.name.startswith("2.0 ") or not second.name.startswith("2.1 "):
            raise AssertionError("Mesh Studio group drag did not move into a new higher group")
        if mesh_list.group_slots({0, 2}) != [0, 1, 2, 3]:
            raise AssertionError("Mesh Studio did not retain the empty group gap")
        if mesh_list.group_slots({0, 2}, maximum_group=2) != [0, 1, 2]:
            raise AssertionError("Mesh Studio drag preview extended beyond its fixed ceiling")
        group_drag = mesh_list.DragSession(
            mesh_list.scene_parts(), mesh_list.ListMetrics(20, 17, 19, 18), "GROUP", 2)
        group_drag.update(10_000)
        if group_drag.drag_state()[1] != group_drag.maximum_group or group_drag.maximum_group != 3:
            raise AssertionError("Mesh Studio group drag moved beyond its fixed ceiling")
        _drop_group(addon, visible_meshobj(), 2, 1)
        if not obj.name.startswith("1.0 ") or not second.name.startswith("1.1 "):
            raise AssertionError("Mesh Studio group drag did not fill an empty group gap")

        second_lod = second.copy()
        second_lod.data = second.data.copy()
        second_lod.name = f"{second.name} LOD1"
        bpy.context.scene.collection.objects.link(second_lod)
        _drop_part(addon, visible_meshobj(), second, 2, 0)
        if not second.name.startswith("2.0 ") or not second_lod.name.startswith("2.0 "):
            raise AssertionError("Mesh Studio cross-group drag did not move every part LOD")
        cross_anchor = obj.copy()
        cross_anchor.data = obj.data.copy()
        cross_anchor.name = "2.1 Cross Group Anchor"
        bpy.context.scene.collection.objects.link(cross_anchor)
        try:
            _drop_part(addon, visible_meshobj(), second, 3, 0)
            if (
                not second.name.startswith("3.0 ")
                or not second_lod.name.startswith("3.0 ")
                or not cross_anchor.name.startswith("2.1 ")
            ):
                raise AssertionError("A part leaving its group renamed the parts it left behind")
            _drop_part(addon, visible_meshobj(), second, 2, 0)
            if (
                not second.name.startswith("2.0 ")
                or not second_lod.name.startswith("2.0 ")
                or not cross_anchor.name.startswith("2.1 ")
            ):
                raise AssertionError("Dropping a part into a free index shifted the destination group")
        finally:
            cross_anchor_data = cross_anchor.data
            bpy.data.objects.remove(cross_anchor, do_unlink=True)
            if cross_anchor_data.users == 0:
                bpy.data.meshes.remove(cross_anchor_data)
        parts = mesh_list.scene_parts()
        part_drag = mesh_list.DragSession(
            parts,
            mesh_list.ListMetrics(20, 17, 19, 18),
            "PART",
            2,
            0,
            next(part.instance_key for part in parts if second in part.objects),
        )
        part_drag.update(10_000)
        if part_drag.drag_state()[1] != part_drag.maximum_group or part_drag.plan() and bpy.data.objects.get(second.name) is not second:
            raise AssertionError("Mesh Studio part drag moved beyond its fixed ceiling")
        _drop_part(addon, visible_meshobj(), second, 1, 1)
        if not second.name.startswith("1.1 ") or not second_lod.name.startswith("1.1 "):
            raise AssertionError("Mesh Studio cross-group drag did not restore the destination IDs")
        second_lod_data = second_lod.data
        bpy.data.objects.remove(second_lod, do_unlink=True)
        if second_lod_data.users == 0:
            bpy.data.meshes.remove(second_lod_data)

        duplicate_a = obj.copy()
        duplicate_a.data = obj.data.copy()
        duplicate_a.name = "0.0 Duplicate A"
        duplicate_a["instant_edit_import_instance_id"] = "duplicate-a"
        bpy.context.collection.objects.link(duplicate_a)
        duplicate_b = obj.copy()
        duplicate_b.data = obj.data.copy()
        duplicate_b.name = "0.0 Duplicate B"
        duplicate_b["instant_edit_import_instance_id"] = "duplicate-b"
        bpy.context.collection.objects.link(duplicate_b)
        duplicate_target = obj.copy()
        duplicate_target.data = obj.data.copy()
        duplicate_target.name = "0.1 Duplicate Target"
        duplicate_target["instant_edit_import_instance_id"] = "duplicate-target"
        bpy.context.collection.objects.link(duplicate_target)
        try:
            duplicate_instances = materials.mesh_part_instances(
                [duplicate_a, duplicate_b, duplicate_target], 0
            )
            if [item.part_index for item in duplicate_instances] != [0, 0, 1]:
                raise AssertionError("Duplicate mesh IDs were collapsed into one Mesh Studio row")
            _drop_part(addon, [duplicate_a, duplicate_b, duplicate_target], duplicate_a, 1, 0)
            if (
                not duplicate_a.name.startswith("1.0 ")
                or not duplicate_b.name.startswith("0.0 ")
                or not duplicate_target.name.startswith("0.1 ")
            ):
                raise AssertionError("Moving one duplicate mesh part changed its sibling")
            _drop_part(addon, [duplicate_b, duplicate_target], duplicate_target, 0, 0)
            if (
                not duplicate_b.name.startswith("0.1 ")
                or not duplicate_target.name.startswith("0.0 ")
            ):
                raise AssertionError("Duplicate-safe part ID swapping did not target one instance")
        finally:
            for duplicate in (duplicate_a, duplicate_b, duplicate_target):
                duplicate_data = duplicate.data
                bpy.data.objects.remove(duplicate, do_unlink=True)
                if duplicate_data.users == 0:
                    bpy.data.meshes.remove(duplicate_data)
        print("[PASS] Mesh Studio selection, attributes, and drag reordering")


def assert_mesh_part_gap_handling(addon):
    with temporary_scene_data():
        def create(name):
            mesh = bpy.data.meshes.new(f"{name} Data")
            mesh.from_pydata(
                [(0, 0, 0), (1, 0, 0), (0, 1, 0)],
                [],
                [(0, 1, 2)],
            )
            mesh.update()
            obj = bpy.data.objects.new(name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            return obj

        mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")

        def slot_shape(objects, mesh_index):
            parts = [part for part in mesh_list.list_parts(objects) if part.group == mesh_index]
            return [
                (row.part.part if row.kind == "part" else row.part_index, row.kind == "gap")
                for row in mesh_list.layout_rows(parts)
                if row.kind in {"part", "gap"}
            ]

        gap_zero = create("30.0 Gap Zero")
        gap_two = create("30.2 Gap Two")
        gap_five = create("30.5 Gap Five")
        if slot_shape((gap_zero, gap_two), 30) != [
            (0, False), (1, True), (2, False)
        ]:
            raise AssertionError("A single internal part gap did not render one placeholder")
        if slot_shape((gap_zero, gap_five), 30) != [
            (0, False), (1, True), (5, False)
        ]:
            raise AssertionError("A large part gap rendered more than its smallest placeholder")
        if slot_shape((gap_two, gap_five), 30) != [
            (0, True), (2, False), (3, True), (5, False)
        ]:
            raise AssertionError("Missing leading parts did not render one placeholder, or a trailing one was added")

        # A group whose lowest part is x.1 can be reordered to start at x.0.
        lead_one = create("35.1 Lead One")
        lead_two = create("35.2 Lead Two")
        parts = mesh_list.list_parts((lead_one, lead_two))
        moving = next(part for part in parts if lead_two in part.objects)
        if (35, 0) not in mesh_list.part_targets(parts, moving.ident, 36):
            raise AssertionError("The leading empty slot is not a drop target")
        _drop_part(addon, (lead_one, lead_two), lead_two, 35, 0)
        if not lead_two.name.startswith("35.0 ") or not lead_one.name.startswith("35.1 "):
            raise AssertionError("Dragging a part into the leading empty slot changed the wrong part")
        other = create("36.3 Other Group")
        _drop_part(addon, (lead_one, lead_two, other), other, 35, 0)
        if not other.name.startswith("35.0 ") or not lead_two.name.startswith("35.1 ") or not lead_one.name.startswith("35.2 "):
            raise AssertionError("A part entering a group at its first slot did not shift the group's parts")

        moved_zero = create("31.0 Drag Zero")
        moved_two = create("31.2 Drag Two")
        _drop_part(addon, (moved_zero, moved_two), moved_two, 31, 1)
        if not moved_zero.name.startswith("31.0 ") or not moved_two.name.startswith("31.1 "):
            raise AssertionError("Dragging a part into an empty placeholder changed the wrong part")

        swap_zero = create("32.0 Swap Zero")
        swap_one = create("32.1 Swap One")
        _drop_part(addon, (swap_zero, swap_one), swap_one, 32, 0)
        if not swap_zero.name.startswith("32.1 ") or not swap_one.name.startswith("32.0 "):
            raise AssertionError("Occupied part drag did not preserve swap behavior")

        lod_anchor = create("33.0 LOD Anchor")
        lod_part = create("33.2 LOD Part")
        lod_part_lod1 = create("33.2 LOD Part LOD1")
        _drop_part(addon, (lod_anchor, lod_part, lod_part_lod1), lod_part, 33, 1)
        if not lod_part.name.startswith("33.1 ") or not lod_part_lod1.name.startswith("33.1 "):
            raise AssertionError("Moving a part into a placeholder split its LOD objects")

        duplicate_zero = create("34.0 Duplicate Zero")
        duplicate_a = create("34.2 Duplicate A")
        duplicate_a["instant_edit_import_instance_id"] = "gap-duplicate-a"
        duplicate_b = create("34.2 Duplicate B")
        duplicate_b["instant_edit_import_instance_id"] = "gap-duplicate-b"
        _drop_part(addon, (duplicate_zero, duplicate_a, duplicate_b), duplicate_a, 34, 1)
        if not duplicate_a.name.startswith("34.1 ") or not duplicate_b.name.startswith("34.2 "):
            raise AssertionError("Moving one duplicate instance changed its sibling")
        print("[PASS] Mesh Studio placeholders and drags into part gaps")


def assert_untangle_mesh_groups(addon):
    """Untangle Mesh Groups pulls apart parts that share a number or a group with another material."""
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
    character = importlib.import_module(f"{addon.__name__}.instant_edit.character")

    # Parts stay in list order; a part without a material stays, others move to a
    # new group per (group, material) after every listed and hidden group.
    part = mesh_list.ListPart
    parts = [
        part(0, 0, 0, "Top", "top"), part(1, 0, 0, "Neck", "neck"), part(2, 0, 1, "Top", "top"),
        part(3, 0, 3, "Waist", "waist"), part(4, 1, 0, "Body", "body"),
        part(5, 1, 0, "Piercing", "piercing"), part(6, 1, 2, "Nail", "nail"),
    ]
    placement = mesh_list.untangled(
        parts,
        {0: "top", 1: "skin", 2: "top", 3: None, 4: "skin", 5: "metal", 6: "skin"},
        {0: "top", 1: "skin"},
        {(1, 1)},
    )
    expected = {0: (0, 0), 1: (2, 0), 2: (0, 1), 3: (0, 2), 4: (1, 0), 5: (3, 0), 6: (1, 2)}
    if placement != expected:
        raise AssertionError(f"Untangled placement {placement}, expected {expected}")
    if mesh_list.untangled([], {}, {}) != {}:
        raise AssertionError("Untangling an empty list placed parts")

    # Where parts share numbers, each collection's parts stay together in their
    # order, the collection with the lowest number first (Outliner order on a tie).
    # Group 1 shares no numbers, so its collections stay interleaved.
    chest, legs = 1, 3
    parts = [
        part(0, 0, 0, "Neck", "neck"), part(1, 0, 0, "Waist", "waist"), part(2, 0, 1, "Knees", "knees"),
        part(3, 0, 1, "Torso", "torso"), part(4, 0, 2, "Elbows", "elbows"), part(5, 0, 2, "Shins", "shins"),
        part(6, 0, 3, "Wrists", "wrists"),
        part(7, 1, 0, "A", "a"), part(8, 1, 2, "B", "b"), part(9, 1, 3, "C", "c"),
        part(10, 2, 2, "X1", "x1"), part(11, 2, 3, "X2", "x2"),
        part(12, 2, 0, "Y0", "y0"), part(13, 2, 1, "Y1", "y1"), part(14, 2, 2, "Y2", "y2"),
    ]
    collections = {
        0: chest, 1: legs, 2: legs, 3: chest, 4: chest, 5: legs, 6: chest,
        7: legs, 8: chest, 9: legs, 10: chest, 11: chest, 12: legs, 13: legs, 14: legs,
    }
    placement = mesh_list.untangled(parts, {}, {}, collections=collections)
    expected = {
        0: (0, 0), 3: (0, 1), 4: (0, 2), 6: (0, 3), 1: (0, 4), 2: (0, 5), 5: (0, 6),
        7: (1, 0), 8: (1, 1), 9: (1, 2),
        12: (2, 0), 13: (2, 1), 14: (2, 2), 10: (2, 3), 11: (2, 4),
    }
    if placement != expected:
        raise AssertionError(f"Collection-ordered placement {placement}, expected {expected}")

    with temporary_scene_data():
        # The list shows every visible mesh; keep the earlier scenarios' meshes out of it.
        earlier = [obj for obj in bpy.context.visible_objects if obj.type == "MESH"]
        for obj in earlier:
            obj.hide_set(True)
        try:
            def create(name, material=None, import_id=None, collection=None, vertices=True):
                mesh = bpy.data.meshes.new(f"{name} Data")
                if vertices:
                    mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
                obj = bpy.data.objects.new(name, mesh)
                (collection or bpy.context.scene.collection).objects.link(obj)
                if material:
                    obj["xiv_material"] = material
                if import_id:
                    obj["instant_edit_import_instance_id"] = import_id
                return obj

            top = "/mt_c0201e0593_top_a.mtrl"
            skin = "/mt_c0201b0001_b.mtrl"
            piercing = "/mt_c0201b0001_piercings.mtrl"
            robe = "/mt_c0201e0100_top_a.mtrl"
            # The reported layout: a body's parts imported on top of a gear model's IDs.
            # A group keeps the material of its first part, lowest number then name,
            # as the exporter and the red rows have it.
            objects = [
                create("0.0 c0201e0593_top", top, "gear"), create("0.0 Neck", skin, "neck"),
                create("0.0 Waist", skin, "waist"), create("0.1 c0201e0593_top", top, "gear"),
                create("0.1 Knees", skin, "knees"), create("0.3 c0201e0593_top", top, "gear"),
                create("0.3 c0201e0593_top LOD1", top, "gear"), create("0.5 Strap", None, "strap"),
                create("1.0 Body", skin, "body"), create("1.0 Piercing B", piercing, "piercing-b"),
                create("1.1 Piercing R", piercing, "piercing-r"),
                # Bibo bodies of different races share one material.
                create("2.0 Bibo Body", "/mt_c0101b0001_bibo.mtrl", "bibo-body"),
                create("2.0 Pubes", "/mt_c0201b0001_bibopube.mtrl", "pubes"),
                create("2.1 Bibo Hands", "/mt_c1401b0001_bibo.mtrl", "bibo-hands"),
            ]
            # A sent character's model: its hidden parts keep their numbers, and the
            # hidden 3.0 decides group 3's material although Amulet sorts first.
            send = context_module.create_collection(bpy.context.scene, {"context_id": "untangle-send"})
            game_hidden = [create("3.0 Robe Lining", robe, "robe", send), create("4.0 Robe Tail", robe, "robe", send)]
            for obj in game_hidden:
                obj[character.GAME_HIDDEN_PROPERTY] = True
                obj.hide_set(True)
            objects += [
                create("3.1 Amulet", piercing, "amulet", send), create("3.1 Robe Body", robe, "robe", send),
                create("3.2 Robe Belt", robe, "robe-belt", send), create("3.2 Robe Sash", robe, "robe-sash", send),
            ]
            by_hand = create("0.2 Hidden By Hand", top, "by-hand")
            by_hand.hide_set(True)
            unrelated = create("Not A Mesh Part", top)

            if bpy.ops.xiv_ie.untangle_mesh_groups() != {"FINISHED"}:
                raise AssertionError("Untangle Mesh Groups did not finish")
            names = [obj.name for obj in objects]
            expected_names = [
                "0.0 c0201e0593_top", "5.0 Neck", "5.1 Waist", "0.1 c0201e0593_top", "5.2 Knees",
                "0.2 c0201e0593_top", "0.2 c0201e0593_top LOD1", "0.3 Strap", "1.0 Body", "6.0 Piercing B", "6.1 Piercing R",
                "2.0 Bibo Body", "7.0 Pubes", "2.1 Bibo Hands",
                "8.0 Amulet", "3.1 Robe Body", "3.2 Robe Belt", "3.3 Robe Sash",
            ]
            if names != expected_names:
                raise AssertionError(f"Untangled names {names}, expected {expected_names}")
            untouched = [obj.name for obj in (*game_hidden, by_hand, unrelated)]
            if untouched != ["3.0 Robe Lining", "4.0 Robe Tail", "0.2 Hidden By Hand", "Not A Mesh Part"]:
                raise AssertionError(f"Untangling renamed meshes the list doesn't show: {untouched}")

            if bpy.ops.xiv_ie.untangle_mesh_groups() != {"CANCELLED"}:
                raise AssertionError("Untangling untangled groups changed something")
            if [obj.name for obj in objects] != expected_names:
                raise AssertionError("Untangling untangled groups renamed parts")
            for obj in objects:
                obj.hide_set(True)

            # The reported Outliner: a top and legs, each numbered from 0 in one group,
            # with their piercings and pubes in child collections.
            def collection(name, parent=None):
                created = bpy.data.collections.new(name)
                (parent or bpy.context.scene.collection).children.link(created)
                return created

            bibo = "/mt_c0201b0001_bibo.mtrl"
            chest = collection("Untangle Chest")
            nipple = collection("Untangle Nipple Piercings", chest)
            legs = collection("Untangle Legs")
            pubes = collection("Untangle Pubes", legs)
            layout = [
                create("0.0 Neck", bibo, "neck", chest), create("0.1 Torso", bibo, "torso", chest),
                create("0.2 Elbows", bibo, "elbows", chest), create("0.3 Wrists", bibo, "wrists", chest),
                create("1.0 Piercing B", piercing, "piercing-b", chest),
                create("1.1 Piercing R", piercing, "piercing-r", nipple),
                create("1.2 Piercing L", piercing, "piercing-l", nipple),
                create("1.3 Chains L", piercing, "chains-l", nipple),
                create("0.0 Waist", bibo, "waist", legs), create("0.1 Knees", bibo, "knees", legs),
                create("0.2 Shins", bibo, "shins", legs),
                create("1.0 Pubes", "/mt_c0201b0001_bibopube.mtrl", "pubes", pubes),
            ]
            switched_off = [
                create("1.3 Chains S", piercing, "chains-s", nipple),
                create("2.0 BPF", "/mt_c0201b0001_bibopube.mtrl", "bpf", pubes),
                create("2.1 BPF", "/mt_c0201b0001_bibopube.mtrl", "bpf", pubes),
            ]
            for obj in switched_off:
                obj.hide_set(True)
            if bpy.ops.xiv_ie.untangle_mesh_groups() != {"FINISHED"}:
                raise AssertionError("Untangle Mesh Groups did not finish on the reported layout")
            names = [obj.name for obj in layout]
            expected_names = [
                "0.0 Neck", "0.1 Torso", "0.2 Elbows", "0.3 Wrists",
                "1.0 Piercing B", "1.1 Piercing R", "1.2 Piercing L", "1.3 Chains L",
                "0.4 Waist", "0.5 Knees", "0.6 Shins", "2.0 Pubes",
            ]
            if names != expected_names:
                raise AssertionError(f"Untangled reported layout {names}, expected {expected_names}")
            if [obj.name for obj in switched_off] != ["1.3 Chains S", "2.0 BPF", "2.1 BPF"]:
                raise AssertionError("Untangling renamed parts hidden by hand")
            for obj in layout:
                obj.hide_set(True)

            # A rename onto an unlisted visible mesh (here an empty one) cancels the whole untangle.
            anchor = create("10.0 Anchor", top)
            mover = create("10.2 Mover", top)
            create("10.1 Mover", vertices=False)
            try:
                result = bpy.ops.xiv_ie.untangle_mesh_groups()
            except RuntimeError as error:
                require_refusal(error)
                result = {"CANCELLED"}
            if result != {"CANCELLED"} or (anchor.name, mover.name) != ("10.0 Anchor", "10.2 Mover"):
                raise AssertionError("A rename collision did not cancel the whole untangle")
        finally:
            for obj in earlier:
                obj.hide_set(False)
    print("[PASS] Untangle Mesh Groups pulls apart overlapping parts and closes part gaps")


def assert_copied_parts_follow_their_slots(addon):
    """Copies of an imported part are parts of their own, and a material slot changed by hand is exported."""
    materials = importlib.import_module(f"{addon.__name__}.materials")
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")

    with temporary_scene_data():
        earlier = [obj for obj in bpy.context.visible_objects if obj.type == "MESH"]
        for obj in earlier:
            obj.hide_set(True)
        try:
            def material(name):
                return bpy.data.materials.new(name)

            path = {letter: f"/mt_c0201e0999_dwn_{letter}.mtrl" for letter in "abcde"}
            preview = {letter: material(f"mt_c0201e0999_dwn_{letter}.mtrl [Legs Mod]") for letter in "abcd"}

            def create(name, slot, import_id="legs-import", imported="d"):
                mesh = bpy.data.meshes.new(f"{name} Data")
                mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
                mesh.materials.append(slot)
                obj = bpy.data.objects.new(name, mesh)
                bpy.context.scene.collection.objects.link(obj)
                obj["xiv_material"] = path[imported]
                obj["original_material"] = preview[imported].name
                obj["instant_edit_import_instance_id"] = import_id
                return obj

            # The reported layout: four imported parts joined, weighted, then separated by
            # material, so every piece keeps the joined part's IDs, import and material path.
            first = create("4.0 c0201e0999_dwn_d", preview["c"])
            first_lod = create("4.0 c0201e0999_dwn_d LOD1", preview["c"])
            same = create("4.0 c0201e0999_dwn_d.001", preview["d"])
            second = create("4.0 c0201e0999_dwn_d.002", preview["a"])
            third = create("4.0 c0201e0999_dwn_d.003", preview["b"])
            pieces = (first, first_lod, same, second, third)
            # Another import's part 0 and its LOD stay one part with their usual key.
            other = create("5.0 Other", preview["d"], "other-import")
            other_lod = create("5.0 Other LOD1", preview["d"], "other-import")

            parts = {part.group: [] for part in mesh_list.list_parts(pieces + (other, other_lod))}
            for part in mesh_list.list_parts(pieces + (other, other_lod)):
                parts[part.group].append(part)
            rows = [sorted(obj.name for obj in part.objects) for part in parts[4]]
            expected_rows = [
                ["4.0 c0201e0999_dwn_d", "4.0 c0201e0999_dwn_d LOD1"], ["4.0 c0201e0999_dwn_d.001"],
                ["4.0 c0201e0999_dwn_d.002"], ["4.0 c0201e0999_dwn_d.003"],
            ]
            if sorted(rows) != expected_rows:
                raise AssertionError(f"Copied parts listed as {rows}, expected {expected_rows}")
            if len(parts[5]) != 1 or parts[5][0].instance_key != "import:other-import" or len(parts[5][0].objects) != 2:
                raise AssertionError(f"An import's part and its LOD were split: {parts[5]}")

            # A drag's planned IDs don't change the copies' keys.
            keys = {part.objects[0].name: part.instance_key for part in parts[4]}
            with context_module.planned_mesh_ids({second.as_pointer(): (9, 0)}):
                planned = {part.objects[0].name: part.instance_key for part in mesh_list.list_parts(pieces)}
            if planned != keys:
                raise AssertionError(f"A drag changed the copies' keys: {planned}, expected {keys}")

            # A mashup's alias and a slot that names no FFXIV material stay as they are.
            aliased = create("6.0 Aliased", preview["a"])
            aliased[context_module.MASHUP_SOURCE_MATERIAL_PROPERTY] = path["d"]
            painted = create("7.0 Painted", material("Paint"))
            unchanged = materials.follow_hand_changed_slots((aliased, painted))
            if unchanged or (aliased["xiv_material"], painted["xiv_material"]) != (path["d"], path["d"]):
                raise AssertionError("A mashup alias or a plain Blender material changed the export material")
            for obj in (aliased, painted, other, other_lod):
                obj.hide_set(True)

            if bpy.ops.xiv_ie.untangle_mesh_groups() != {"FINISHED"}:
                raise AssertionError("Untangle Mesh Groups did not finish on copied parts")
            exported = [(obj.name, obj["xiv_material"]) for obj in pieces]
            expected = [
                ("4.0 c0201e0999_dwn_d", path["c"]), ("4.0 c0201e0999_dwn_d LOD1", path["c"]),
                ("5.0 c0201e0999_dwn_d.001", path["d"]), ("6.0 c0201e0999_dwn_d.002", path["a"]),
                ("7.0 c0201e0999_dwn_d.003", path["b"]),
            ]
            if exported != expected:
                raise AssertionError(f"Untangled copies {exported}, expected {expected}")
            if first.get(materials.IMPORTED_PREVIEW_PROPERTY) != preview["d"]:
                raise AssertionError("Following the slot lost the imported preview")

            # A later change by hand is followed too, and so is one after the Material field.
            second.material_slots[0].material = preview["c"]
            third.material_slots[0].material = preview["c"]
            materials.assign_material_path((third,), path["e"])
            if materials.follow_hand_changed_slots((second, third)) != [second]:
                raise AssertionError("The Material field's own preview counted as a change by hand")
            third.material_slots[0].material = preview["b"]
            materials.follow_hand_changed_slots((third,))
            if (second["xiv_material"], third["xiv_material"]) != (path["c"], path["b"]):
                raise AssertionError(
                    f"Later slot changes gave {second['xiv_material']} and {third['xiv_material']}")
        finally:
            for obj in earlier:
                obj.hide_set(False)
    print("[PASS] Copied parts are their own parts and follow a material slot changed by hand")


def assert_mesh_material_quick_selectors(addon):
    materials = importlib.import_module(f"{addon.__name__}.materials")
    operators = importlib.import_module(f"{addon.__name__}.operators")
    props = bpy.context.scene.xiv_ie_instant_edit_props

    with temporary_scene_data():
        def create(name, material=None):
            mesh = bpy.data.meshes.new(f"{name} Data")
            mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
            mesh.update()
            obj = bpy.data.objects.new(name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            if material:
                obj["xiv_material"] = material
            return obj

        top_a = "/mt_c0201e0501_top_a.mtrl"
        top_b = "/mt_c0201e0501_top_b.mtrl"
        skin = "/mt_c0201b0001_a.mtrl"
        new_part = create("53.0 Quick New")
        objects = (
            create("50.0 Quick Top", top_a),
            create("51.0 Quick Sleeve", top_b),
            create("51.1 Quick Cuff", top_b),
            create("52.0 Quick Belt", top_a),
            new_part,
        )
        mannequin = create("54.0 Quick Mannequin", skin)

        if materials.other_group_materials(objects, 50) != [(top_b, (51,)), (top_a, (52,))]:
            raise AssertionError("Quick selectors did not list the other groups' materials in group order")
        if materials.other_group_materials(objects, 53) != [(top_a, (50, 52)), (top_b, (51,))]:
            raise AssertionError("Quick selectors did not merge a material shared by several groups")
        bibo_groups = (
            create("55.0 Quick Bibo", "/mt_c0201b0001_bibo.mtrl"),
            create("56.0 Quick Other Bibo", "/mt_c1401b0001_bibo.mtrl"),
        )
        if materials.other_group_materials(bibo_groups, 57) != [
            ("/mt_c0201b0001_bibo.mtrl", (55, 56))
        ]:
            raise AssertionError("Quick selectors listed one Bibo material identity twice")
        if (
            materials.matching_material_path("mt_c0201e0501_top_b", (top_a, top_b)) != top_b
            or materials.matching_material_path("bibo", ("/mt_c1401b0001_bibo.mtrl",))
            != "/mt_c1401b0001_bibo.mtrl"
            or materials.matching_material_path("", (top_a,)) is not None
            or materials.matching_material_path("/mt_c0201e0501_top_c.mtrl", (top_a, top_b))
            is not None
        ):
            raise AssertionError("Typed material paths did not match their quick selectors")

        saved_scope = props.export_scope
        saved_excluded = props.export_excluded_mesh
        try:
            # The dialog offers the model Quick Export would write, so a mesh
            # excluded from the export scope does not contribute its material.
            props.export_scope = "VISIBLE_NO_MANNEQUIN"
            props.export_excluded_mesh = mannequin
            offered = dict(operators._prepare_quick_materials(bpy.context, 53))
        finally:
            props.export_scope = saved_scope
            props.export_excluded_mesh = saved_excluded
        if offered.get(top_a) != (50, 52) or offered.get(top_b) != (51,):
            raise AssertionError("The material dialog did not offer the other mesh groups' materials")
        if skin in offered:
            raise AssertionError("The material dialog offered a mesh excluded from the export")

        if bpy.ops.xiv_ie.mesh_material(
            "EXEC_DEFAULT", mesh_group=53, material="mt_c0201e0501_top_b"
        ) != {"FINISHED"} or new_part.get("xiv_material") != top_b:
            raise AssertionError("A material from another mesh group was not assigned")
        dialog = bpy.context.window_manager.operator_properties_last("xiv_ie.mesh_material")
        dialog.mesh_group = 53
        dialog.material = ""
        dialog.quick_material = top_a
        if dialog.material != top_a:
            raise AssertionError("Choosing a quick selector did not fill in its material path")
        dialog.material = "mt_c0201e0501_top_b"
        if dialog.quick_material != top_b or dialog.material != "mt_c0201e0501_top_b":
            raise AssertionError("Typing another group's material did not select its quick selector")
        dialog.material = "/mt_c0201e0501_custom.mtrl"
        if dialog.quick_material != "NONE":
            raise AssertionError("A custom material path left a quick selector selected")
        suggested = [
            path for path, _usage in operators.XIVIE_OT_mesh_material._material_search(
                dialog, bpy.context, ""
            )
        ]
        if suggested.count(top_b) != 1 or top_a not in suggested:
            raise AssertionError("Material search did not include each other group's material once")

        # A group retargeted to another Context's material still offers the one it was
        # imported with first, and never another Context's materials.
        top_c = "/mt_c0201e0501_top_c.mtrl"
        foreign = "/mt_c0201e0501_foreign.mtrl"
        for obj in objects:
            obj["context_id"] = "a" * 32
        # Imported parts keep their Blender material's name, Context tag included.
        new_part["original_material"] = top_c.lstrip("/") + " [aaaaaaaa]"
        if materials.clean_material_path(top_c + " [aaaaaaaa].mtrl") != top_c or \
                materials.clean_material_path(top_c.lstrip("/") + " [aaaaaaaa].001") != top_c or \
                materials.clean_material_path(top_c.lstrip("/") + " [[Bibo] Some Mod]") != top_c or \
                materials.clean_material_path(top_c.lstrip("/") + " [A Mod Name Cut Sh") != top_c:
            raise AssertionError("A material name's Context tag was kept in its path")
        context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
        face = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl"
        taken = bpy.data.collections.new("Quick Mod")
        try:
            names = [context_module.context_collection_name(metadata) for metadata in (
                {"source_mod_name": "Other Mod", "source_game_path": face},
                {"source_mod_name": "Quick Mod", "source_game_path": face},
                {"source_mod_name": "", "source_game_path": face},
            )]
        finally:
            bpy.data.collections.remove(taken)
        if names != ["Other Mod", "Quick Mod (c0801f0002_fac)", "c0801f0002_fac"]:
            raise AssertionError(f"Context collections were not named after their mods: {names}")
        other_context = create("58.0 Quick Other Context", foreign)
        other_context["context_id"] = "b" * 32
        dialog.mesh_group = 53
        operators._prepare_quick_materials(bpy.context, 53)
        offered = operators.XIVIE_OT_mesh_material._material_search(dialog, bpy.context, "")
        if offered[0][0] != top_c:
            raise AssertionError(f"The imported material was not offered first: {offered}")
        if any(path == foreign for path, _usage in offered) or any(
                path == foreign for path, _groups in operators._QUICK_MATERIALS):
            raise AssertionError("The material dialog offered another Context's material")
        new_part["xiv_material"] = top_c
        offered = operators.XIVIE_OT_mesh_material._material_search(dialog, bpy.context, "")
        if offered[0][0] != top_c or [path for path, _ in offered].count(top_c) != 1:
            raise AssertionError(f"An imported material in use was not listed once: {offered}")

        # Two Contexts from one base model name the mod each material comes from.
        context_collections = []
        for context_id, mod_name, imported_part in (("a" * 32, "Luci Sculpt", new_part),
                                                     ("b" * 32, "Cinder Sculpt", other_context)):
            collection = bpy.data.collections.new(mod_name)
            collection["context_id"] = context_id
            collection["source_game_path"] = "chara/human/c0201/obj/body/b0001/model/c0201b0001_top.mdl"
            collection["source_mod_name"] = mod_name
            collection.objects.link(imported_part)
            bpy.context.scene.collection.children.link(collection)
            context_collections.append(collection)
        other_context["original_material"] = foreign.lstrip("/") + " [bbbbbbbb]"
        try:
            group = materials.find_material_group(bpy.context, 53)
            shared = materials.shared_base_contexts(bpy.context.visible_objects)
            if materials.material_sources(group.objects, (), shared) != [(top_c, "Luci Sculpt")]:
                raise AssertionError("A group's material did not name its own Context's mod")
            new_part["xiv_material"] = foreign
            if materials.material_sources(group.objects, (), shared) != [(foreign, "Cinder Sculpt")]:
                raise AssertionError("Another Context's material did not name the mod that has it")
        finally:
            new_part["xiv_material"] = top_c
            for collection in context_collections:
                bpy.data.collections.remove(collection)
        print("[PASS] Mesh material dialog offers the model's other group materials")


def _drop_part(addon, objects, item, group, index):
    """Commit a Mesh Groups drop of `item` at `index` of `group` among `objects`."""
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    materials = importlib.import_module(f"{addon.__name__}.materials")
    parts = mesh_list.list_parts(objects)
    moving = next(part for part in parts if item in part.objects)
    placement = mesh_list.moved_part(parts, moving.ident, group, index)
    materials.commit_mesh_id_plan(mesh_list.placement_plan(parts, placement), objects)


def _drop_group(addon, objects, group, index):
    """Commit a Mesh Groups drop of a whole group at slot `index`."""
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    materials = importlib.import_module(f"{addon.__name__}.materials")
    parts = mesh_list.list_parts(objects)
    placement = mesh_list.moved_group(parts, group, index)
    materials.commit_mesh_id_plan(mesh_list.placement_plan(parts, placement), objects)


def assert_mesh_list_geometry(addon):
    """The list's row positions, and a drag that keeps the dragged row under the pointer."""
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    part = mesh_list.ListPart

    # Row height, header/material gaps and group box gap, measured on screen in
    # Blender 4.5.13 and 5.2.1. Scale 82/72 is where Blender's single-precision
    # rounding of the row height differs from double precision.
    for scale, pixel_size, expected in (
        (1.0, 1.0, (20, 17, 19, 18)),
        (1.25, 1.0, (25, 21, 23, 22)),
        (1.5, 1.0, (29, 25, 28, 26)),
        (1.75, 1.0, (34, 30, 33, 30)),
        (2.0, 2.0, (40, 34, 38, 36)),
        (1.0, 2.0, (22, 17, 19, 18)),
        (1.1388888359069824, 1.0, (23, 19, 21, 19)),
    ):
        preferences = SimpleNamespace(system=SimpleNamespace(ui_scale=scale, pixel_size=pixel_size))
        metrics = mesh_list.ListMetrics.from_preferences(preferences)
        if (metrics.unit, metrics.header_gap, metrics.material_gap, metrics.group_gap) != expected:
            raise AssertionError(f"List metrics at scale {scale}: {metrics}, expected {expected}")

    metrics = mesh_list.ListMetrics(20, 17, 19, 18)
    parts = [
        part(0, 0, 0, "A", "a"),
        part(1, 0, 1, "B", "b"),
        part(2, 0, 3, "C", "c"),
        part(3, 2, 0, "D", "d"),
    ]
    rows = [(row.kind, row.group, row.top) for row in mesh_list.layout_rows(parts, metrics)]
    if rows != [
        ("header", 0, 0), ("part", 0, 37), ("part", 0, 57), ("gap", 0, 77), ("part", 0, 97),
        ("material", 0, 136),
        ("empty", 1, 174),
        ("header", 2, 212), ("part", 2, 249), ("material", 2, 288),
        ("empty", 3, 326),
    ]:
        raise AssertionError(f"Unexpected Mesh Groups row layout: {rows}")
    if [row.group for row in mesh_list.layout_rows(parts, metrics, maximum_group=2) if row.kind == "empty"] != [1]:
        raise AssertionError("The trailing empty group passed a drag's fixed ceiling")

    # B's row is drawn at 57. Once B has left the first group, the second
    # group's rows start at 151 (the first group lost a row).
    parts = [
        part(0, 0, 0, "A", "a"),
        part(1, 0, 1, "B", "b"),
        part(2, 1, 0, "C", "c"),
        part(3, 1, 1, "D", "d"),
        part(4, 1, 2, "E", "e"),
    ]
    drag = mesh_list.DragSession(parts, metrics, "PART", 0, 1, "b")
    for offset, expected in (
        (-20, {1: (0, 0), 0: (0, 1)}),
        (94, {1: (1, 0), 2: (1, 1), 3: (1, 2), 4: (1, 3)}),
        (114, {1: (1, 1), 2: (1, 0), 3: (1, 2), 4: (1, 3)}),
        (154, {1: (1, 3), 2: (1, 0), 3: (1, 1), 4: (1, 2)}),
        (248, {1: (2, 0), 2: (1, 0), 3: (1, 1), 4: (1, 2)}),
    ):
        drag.update(offset)
        placement = drag.placement
        if any(placement[ident] != target for ident, target in expected.items()):
            raise AssertionError(f"Part drag to {offset} px placed {placement}, expected {expected}")
        if placement[0] != (0, 0) and offset > 0:
            raise AssertionError("A part leaving its group moved the parts it left behind")

    # Group 1's header is drawn at 134; whole groups follow the pointer too.
    parts = [
        part(0, 0, 0, "A", "a"),
        part(1, 0, 1, "B", "b"),
        part(2, 1, 0, "C", "c"),
        part(3, 2, 0, "D", "d"),
        part(4, 2, 1, "E", "e"),
        part(5, 2, 2, "F", "f"),
    ]
    drag = mesh_list.DragSession(parts, metrics, "GROUP", 1)
    for offset, expected in ((-134, 0), (0, 1), (154, 2), (192, 3)):
        drag.update(offset)
        if drag.drag_state()[1] != expected:
            raise AssertionError(f"Group drag to {offset} px went to group {drag.drag_state()[1]}, expected {expected}")
    if drag.placement[3] != (1, 0) or drag.placement[0] != (0, 0):
        raise AssertionError("A group drag did not shift only the groups it passed")

    # A group starting at x.1 shows its empty x.0 slot above the part, and the
    # part's row moves up into it.
    parts = [part(0, 0, 1, "A", "a")]
    rows = [(row.kind, row.top, row.part_index) for row in mesh_list.layout_rows(parts, metrics)][:3]
    if rows != [("header", 0, -1), ("gap", 37, 0), ("part", 57, -1)]:
        raise AssertionError(f"Unexpected rows for a group starting at x.1: {rows}")
    drag = mesh_list.DragSession(parts, metrics, "PART", 0, 1, "a")
    drag.update(-20)
    if drag.placement[0] != (0, 0):
        raise AssertionError(f"Dragging x.1 up into the empty x.0 slot placed {drag.placement}")
    print("[PASS] Mesh Groups rows follow the measured layout and drags follow the pointer")


def assert_backface_duplicate(addon):
    """Duplicate with Backfaces: a flipped copy as the next part, pushing parts in the way."""
    ui = importlib.import_module(f"{addon.__name__}.ui")

    def corner_normals(obj):
        """(face, vertex) -> corner normal."""
        mesh = obj.data
        normals = [tuple(item.vector) for item in mesh.corner_normals]
        return {
            (face.index, mesh.loops[corner].vertex_index): normals[corner]
            for face in mesh.polygons
            for corner in face.loop_indices
        }

    def differs(first, second, sign=1.0):
        return any(
            max(abs(a - sign * b) for a, b in zip(first[key], second[key])) > 1e-3 for key in second
        )

    with temporary_scene_data():
        def create(name, import_id=None):
            mesh = bpy.data.meshes.new(f"{name} Data")
            mesh.from_pydata([(0, 0, 0), (1, 0, 0.2), (1, 1, 0), (0, 1, 0.3)], [], [(0, 1, 2), (0, 2, 3)])
            # Imported meshes carry custom normals; only Edit Mode's Flip reverses them.
            mesh.normals_split_custom_set_from_vertices(
                [(0.3, 0.1, 0.95), (0.0, 0.3, 0.95), (-0.2, 0.0, 0.98), (0.1, -0.1, 0.99)]
            )
            obj = bpy.data.objects.new(name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            if import_id:
                obj["instant_edit_import_instance_id"] = import_id
            return obj

        front = create("70.0 Front", "front")
        front_lod = create("70.0 Front LOD1", "front")
        front["xiv_material"] = "/mt_c0201e0903_top_b.mtrl"
        front["atr_nek"] = True
        pushed = create("70.1 Pushed")
        chained = create("70.2 Chained")
        after_gap = create("70.4 After Gap")
        other_group = create("71.0 Other Group")
        before = corner_normals(front)
        faces_before = [tuple(face.normal) for face in front.data.polygons]

        if bpy.ops.xiv_ie.duplicate_backfaces(mesh_group=70, mesh_part=0) != {"FINISHED"}:
            raise AssertionError("Duplicate with Backfaces did not finish")
        copies = sorted((obj for obj in bpy.context.scene.objects if "Backfaces" in obj.name), key=lambda obj: obj.name)
        names = [obj.name for obj in (front, front_lod, pushed, chained, after_gap, other_group, *copies)]
        if names != [
            "70.0 Front", "70.0 Front LOD1", "70.2 Pushed", "70.3 Chained", "70.4 After Gap",
            "71.0 Other Group", "70.1 Front Backfaces", "70.1 Front Backfaces LOD1",
        ]:
            raise AssertionError(f"Backface duplicate numbering: {names}")
        copy = copies[0]
        if copy.get("xiv_material") != front["xiv_material"] or not copy.get("atr_nek"):
            raise AssertionError("The backface duplicate lost the part's material or attributes")
        instance_ids = {obj.get("instant_edit_import_instance_id") for obj in copies}
        if len(instance_ids) != 1 or "front" in instance_ids:
            raise AssertionError("The backface duplicate is not one part of its own")
        if set(corner_normals(copy)) != set(before) or differs(corner_normals(copy), before, sign=-1.0):
            raise AssertionError("The backface duplicate's custom normals were not flipped")
        if any(
            max(abs(a + b) for a, b in zip(face.normal, face_before)) > 1e-4
            for face, face_before in zip(copy.data.polygons, faces_before)
        ):
            raise AssertionError("The backface duplicate's faces were not flipped")
        if differs(corner_normals(front), before):
            raise AssertionError("Flipping the duplicate changed the original's normals")
        if (
            set(bpy.context.selected_objects) != set(copies)
            or bpy.context.view_layer.objects.active is not copy
            or bpy.context.mode != "OBJECT"
        ):
            raise AssertionError("The backface duplicate was not left selected in Object Mode")

    # The entry joins Blender's right-click menu, and only on part names.
    menu_draw = bpy.types.UI_MT_button_context_menu.draw
    if ui.draw_mesh_part_context_menu not in getattr(menu_draw, "_draw_funcs", ()):
        raise AssertionError("The part entries were not added to Blender's button context menu")
    if not hasattr(bpy.types, ui._PART_NAME_OPERATOR):
        raise AssertionError("The part name operator's RNA name changed")

    class Layout:
        def __init__(self):
            self.items = []

        def separator(self):
            pass

        def operator(self, idname, **_options):
            properties = SimpleNamespace()
            self.items.append((idname, properties))
            return properties

    def menu(identifier):
        button = SimpleNamespace(
            rna_type=SimpleNamespace(identifier=identifier),
            mesh_group=70, mesh_part=0, mesh_part_instance="front",
        )
        owner = SimpleNamespace(layout=Layout())
        ui.draw_mesh_part_context_menu(owner, SimpleNamespace(button_operator=button))
        return owner.layout.items

    # Each entry works on the clicked part only.
    items = {idname: vars(properties) for idname, properties in menu(ui._PART_NAME_OPERATOR)}
    part = {"mesh_group": 70, "mesh_part": 0, "mesh_part_instance": "front"}
    if (
        items.get("xiv_ie.duplicate_backfaces") != part or items.get("xiv_ie.bake_mesh_copy") != part
        or items.get("xiv_ie.remove_hidden_vertices") != {"part_only": True, **part}
    ):
        raise AssertionError(f"Unexpected part name context menu: {items}")
    owner = SimpleNamespace(layout=Layout())
    ui.draw_mesh_part_context_menu(owner, SimpleNamespace())
    if menu("XIV_IE_OT_drag_mesh_order") or owner.layout.items:
        raise AssertionError("The backface entry showed on a button other than a part name")
    print("[PASS] Duplicate with Backfaces adds a flipped copy as the next part")


def assert_bake_mesh_copy(_addon):
    """Bake to Copy: shape keys and modifiers applied but Armature, which the copy keeps; original hidden."""
    with temporary_scene_data():
        scene = bpy.context.scene
        rig_data = bpy.data.armatures.new("Bake Rig Data")
        rig = bpy.data.objects.new("Bake Rig", rig_data)
        scene.collection.objects.link(rig)
        bpy.context.view_layer.objects.active = rig
        bpy.ops.object.mode_set(mode="EDIT")
        bone = rig_data.edit_bones.new("j_kosi")
        bone.head, bone.tail = (0, 0, 0), (0, 0, 1)
        bpy.ops.object.mode_set(mode="OBJECT")
        # A posed rig: the copy must still be made from the unposed mesh.
        rig.pose.bones["j_kosi"].location = (5.0, 0.0, 0.0)

        def create(name):
            mesh = bpy.data.meshes.new(f"{name} Data")
            mesh.from_pydata([(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)], [], [(0, 1, 2, 3)])
            obj = bpy.data.objects.new(name, mesh)
            scene.collection.objects.link(obj)
            obj.vertex_groups.new(name="j_kosi").add([0, 1, 2, 3], 1.0, "REPLACE")
            obj["xiv_material"] = "/mt_c0201e0903_top_b.mtrl"
            obj.shape_key_add(name="Basis")
            raise_key = obj.shape_key_add(name="Raise")
            for point in raise_key.data:
                point.co.z += 1.0
            raise_key.value = 0.5
            obj.shape_key_add(name="shp_wa_").value = 0.0
            return obj

        modded = create("70.0 Modded")
        modded.parent = rig
        armature = modded.modifiers.new("Armature", "ARMATURE")
        armature.object = rig
        armature.use_deform_preserve_volume = True
        displace = modded.modifiers.new("Displace", "DISPLACE")
        displace.strength = 0.2  # No texture: every vertex moves 0.1 along its normal (+Z).
        hidden_modifier = modded.modifiers.new("Off", "DISPLACE")
        hidden_modifier.strength = 10.0
        hidden_modifier.show_viewport = False
        parented = create("70.1 Parented")
        parented.parent = rig
        parented.parent_type = "ARMATURE"
        empty = bpy.data.objects.new("Bake Empty", None)
        scene.collection.objects.link(empty)

        empty.select_set(True)
        copies = {}
        for part in (0, 1):
            before = set(scene.objects)
            if bpy.ops.xiv_ie.bake_mesh_copy(mesh_group=70, mesh_part=part) != {"FINISHED"}:
                raise AssertionError(f"Bake to Copy did not finish on part 70.{part}")
            made = set(scene.objects) - before
            if len(made) != 1:
                raise AssertionError(f"Bake to Copy of part 70.{part} made {sorted(o.name for o in made)}")
            copy = made.pop()
            if set(bpy.context.selected_objects) != {copy} or bpy.context.view_layer.objects.active is not copy:
                raise AssertionError("The baked copy was not left selected on its own")
            copies[copy.name.rsplit(".", 1)[0]] = copy
        if sorted(copies) != ["70.0 Modded", "70.1 Parented"]:
            raise AssertionError(f"Bake to Copy made unexpected objects: {sorted(copies)}")
        modded_copy, parented_copy = copies["70.0 Modded"], copies["70.1 Parented"]
        try:
            bpy.ops.xiv_ie.bake_mesh_copy(mesh_group=70, mesh_part=5)
        except RuntimeError as error:
            require_refusal(error)
        else:
            raise AssertionError("Bake to Copy did not cancel on a missing part")

        for copy in (modded_copy, parented_copy):
            if copy.data.shape_keys is not None:
                raise AssertionError(f"{copy.name} kept shape keys")
            if copy.parent is not rig or copy.get("xiv_material") != "/mt_c0201e0903_top_b.mtrl":
                raise AssertionError(f"{copy.name} lost its parent or properties")
            group = copy.vertex_groups.get("j_kosi")
            if group is None or any(
                    [element.weight for element in vertex.groups] != [1.0] for vertex in copy.data.vertices):
                raise AssertionError(f"{copy.name} lost its weights")
        if [(modifier.type, modifier.name) for modifier in modded_copy.modifiers] != [("ARMATURE", "Armature")]:
            raise AssertionError(f"Baked modifiers: {[modifier.name for modifier in modded_copy.modifiers]}")
        kept = modded_copy.modifiers[0]
        if kept.object is not rig or not kept.use_deform_preserve_volume or not kept.show_viewport:
            raise AssertionError("The copy's Armature modifier lost its settings")
        if parented_copy.modifiers or parented_copy.parent_type != "ARMATURE":
            raise AssertionError("The armature-parented copy is no longer deformed by its parent")
        for copy, height in ((modded_copy, 0.6), (parented_copy, 0.5)):
            heights = [round(vertex.co.z, 4) for vertex in copy.data.vertices]
            xs = sorted(round(vertex.co.x, 4) for vertex in copy.data.vertices)
            if heights != [height] * 4 or xs != [0.0, 0.0, 1.0, 1.0]:
                raise AssertionError(f"{copy.name} was not baked unposed with its shape mix: {heights}, {xs}")

        if not modded.hide_get() or not parented.hide_get() or empty.hide_get():
            raise AssertionError("Bake to Copy did not hide just the originals")
        if (not armature.show_viewport or parented.parent_type != "ARMATURE"
                or modded.data.shape_keys.key_blocks["Raise"].value != 0.5):
            raise AssertionError("Bake to Copy changed the originals")
    print("[PASS] Bake to Copy applies shape keys and modifiers but Armature, and hides the original")


def assert_mesh_drag_plan(addon):
    """Drive drags by pointer offset: nothing is renamed until the drop commits."""
    materials = importlib.import_module(f"{addon.__name__}.materials")
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
    metrics = mesh_list.ListMetrics(20, 17, 19, 18)

    def session(objects, item):
        parts = mesh_list.list_parts(objects)
        moving = next(part for part in parts if item in part.objects)
        return mesh_list.DragSession(parts, metrics, "PART", moving.group, moving.part, moving.instance_key)

    def planned(drag, objects):
        with context_module.planned_mesh_ids(drag.plan()):
            return [context_module.mesh_ids_from_name(obj)[:2] for obj in objects]

    with temporary_scene_data():
        def create(name, import_id=None):
            mesh = bpy.data.meshes.new(f"{name} Data")
            mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
            obj = bpy.data.objects.new(name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            if import_id:
                obj["instant_edit_import_instance_id"] = import_id
            return obj

        # The reported layout: Pubes duplicates Piercing B's ID 60.0. Part rows
        # are 20 px apart; after Pubes leaves, the empty group 61 below takes
        # it 134 px under its old row.
        piercing_b = create("60.0 Piercing B", "piercing-b")
        pubes = create("60.0 Pubes", "pubes")
        piercing_r = create("60.1 Piercing R", "piercing-r")
        piercing_l = create("60.2 Piercing L", "piercing-l")
        rows = (piercing_b, pubes, piercing_r, piercing_l)
        original_names = [obj.name for obj in rows]

        drag = session(rows, pubes)
        if drag.update(8) or drag.plan():
            raise AssertionError("Moving less than half a row moved the dragged part")
        expected_steps = (
            # One row down: inserted after Piercing R; Piercing L shifts to make room.
            (20, [(60, 0), (60, 2), (60, 1), (60, 3)]),
            (40, [(60, 0), (60, 3), (60, 1), (60, 2)]),
            # Leaving the group returns every passed part to its own ID.
            (134, [(60, 0), (61, 0), (60, 1), (60, 2)]),
        )
        for offset, expected in expected_steps:
            drag.update(offset)
            if [obj.name for obj in rows] != original_names:
                raise AssertionError(f"Dragging {offset} px renamed objects before the drop")
            if planned(drag, rows) != expected:
                raise AssertionError(f"Dragging {offset} px planned {planned(drag, rows)}, expected {expected}")
        if set(drag.plan()) != {pubes.as_pointer()}:
            raise AssertionError("Leaving the source group kept plans for the parts it passed")
        drag.update(0)
        if drag.plan():
            raise AssertionError("Returning to the start of the drag did not restore the original order")
        drag.update(134)
        materials.commit_mesh_id_plan(drag.plan(), rows)
        if [obj.name for obj in rows] != [
            "60.0 Piercing B", "61.0 Pubes", "60.1 Piercing R", "60.2 Piercing L"
        ]:
            raise AssertionError(f"Moving a duplicate to another group renamed other parts: {[obj.name for obj in rows]}")

        # Dropped inside its group, the duplicate is resolved by insertion.
        pubes.name = "60.0 Pubes"
        drag = session(rows, pubes)
        drag.update(20)
        materials.commit_mesh_id_plan(drag.plan(), rows)
        if [obj.name for obj in rows] != [
            "60.0 Piercing B", "60.2 Pubes", "60.1 Piercing R", "60.3 Piercing L"
        ]:
            raise AssertionError(f"Dropping a duplicate inside its group: {[obj.name for obj in rows]}")

        # A unique part swaps while it passes, but only the part itself leaves.
        first = create("62.0 First")
        middle = create("62.1 Middle")
        last = create("62.2 Last")
        drag = session((first, middle, last), middle)
        drag.update(20)
        if planned(drag, (first, middle, last)) != [(62, 0), (62, 2), (62, 1)]:
            raise AssertionError("A unique part did not preview a swap inside its group")
        drag.update(134)
        materials.commit_mesh_id_plan(drag.plan(), (first, middle, last))
        if [obj.name for obj in (first, middle, last)] != ["62.0 First", "63.0 Middle", "62.2 Last"]:
            raise AssertionError(f"A part leaving its group renamed the parts it passed: {[obj.name for obj in (first, middle, last)]}")
        print("[PASS] Mesh part drags rename only on drop and never pass on duplicate IDs")


def assert_split_by_material(addon):
    """Split by Material: one mesh per material, numbered after the visible meshes.

    Run it last. Its undo reloads every datablock, so any bpy reference held from before the
    undo, here or in the caller, points into freed memory. That is also why it isn't inside
    temporary_scene_data and cleans up by name.
    """
    materials = importlib.import_module(f"{addon.__name__}.materials")
    ui = importlib.import_module(f"{addon.__name__}.ui")

    # Numbers skip the taken 0 and 2 and follow first appearance: names, then slot order.
    # A LOD joins the part of the same label; a split mesh's label adds the material.
    plan = materials.split_mesh_plan(
        [
            ("Top", "Top", 0, ("Skin", "Cloth")),
            ("Skirt", "Skirt", 0, ("Cloth",)),
            ("Belt", "Belt", 0, ("Metal", "Cloth")),
            ("3.0 Belt LOD1", "Belt", 1, ("Metal", "Cloth")),
        ],
        {0, 2},
    )
    expected = {
        ("3.0 Belt LOD1", "Metal"): (1, 0, 1, "Belt Metal"),
        ("3.0 Belt LOD1", "Cloth"): (3, 0, 1, "Belt Cloth"),
        ("Belt", "Metal"): (1, 0, 0, "Belt Metal"),
        ("Belt", "Cloth"): (3, 0, 0, "Belt Cloth"),
        ("Skirt", "Cloth"): (3, 1, 0, "Skirt"),
        ("Top", "Skin"): (4, 0, 0, "Top Skin"),
        ("Top", "Cloth"): (3, 2, 0, "Top Cloth"),
    }
    if plan != expected:
        raise AssertionError(f"Split plan {plan}, expected {expected}")
    # Hands has no LOD1, so Top's LOD1 still joins Top's part 1; a second Top gets a part of its own.
    plan = materials.split_mesh_plan(
        [
            ("0.2 Top", "Top", 0, ("Cloth",)),
            ("0.1 Top LOD1", "Top", 1, ("Cloth",)),
            ("0.1 Top", "Top", 0, ("Cloth",)),
            ("0.0 Hands", "Hands", 0, ("Cloth",)),
        ],
        set(),
    )
    expected = {
        ("0.0 Hands", "Cloth"): (0, 0, 0, "Hands"),
        ("0.1 Top", "Cloth"): (0, 1, 0, "Top"),
        ("0.1 Top LOD1", "Cloth"): (0, 1, 1, "Top"),
        ("0.2 Top", "Cloth"): (0, 2, 0, "Top"),
    }
    if plan != expected:
        raise AssertionError(f"Split plan with an incomplete LOD set {plan}, expected {expected}")
    if materials.split_mesh_plan([], {0}) != {}:
        raise AssertionError("Planning no meshes numbered something")
    # Plain names keep their LOD suffix as the LOD, up to LOD2 as mesh names allow.
    labels = {
        name: materials.split_mesh_label(SimpleNamespace(name=name))
        for name in ("Top LOD1", "Top LOD2.001", "0.0 Top LOD2", "Top LOD3", "Top")
    }
    if labels != {
        "Top LOD1": ("Top", 1), "Top LOD2.001": ("Top", 2), "0.0 Top LOD2": ("Top", 2),
        "Top LOD3": ("Top LOD3", 0), "Top": ("Top", 0),
    }:
        raise AssertionError(f"Split labels {labels}")

    # The entry joins the Material Properties specials menu.
    menu_draw = bpy.types.MATERIAL_MT_context_menu.draw
    if ui.draw_material_context_menu not in getattr(menu_draw, "_draw_funcs", ()):
        raise AssertionError("Split by Material was not added to the material specials menu")

    def stores():
        # Fetched fresh each time: after the undo, wrappers taken before it point into freed memory.
        return (bpy.data.objects, bpy.data.meshes, bpy.data.materials, bpy.data.collections)

    existing = [{item.name for item in store} for store in stores()]
    # The list shows every visible mesh; keep the earlier scenarios' meshes out of it.
    earlier = [obj.name for obj in bpy.context.visible_objects if obj.type == "MESH"]
    for name in earlier:
        bpy.data.objects[name].hide_set(True)
    try:
        skin, cloth, lace, silk, unused = (
            bpy.data.materials.new(name) for name in ("Split Skin", "Split Cloth", "Split Lace", "Split Silk", "Split Unused"))
        outfit = bpy.data.collections.new("Split Outfit")
        bpy.context.scene.collection.children.link(outfit)

        def create(name, slots, face_slots, collection=None):
            mesh = bpy.data.meshes.new(f"{name} Data")
            vertices, faces = [], []
            for index in range(len(face_slots)):
                start = len(vertices)
                vertices += [(index * 2, 0, 0), (index * 2 + 1, 0, 0), (index * 2 + 1, 1, 0.2), (index * 2, 1, 0)]
                faces.append((start, start + 1, start + 2, start + 3))
            mesh.from_pydata(vertices, [], faces)
            for material in slots:
                mesh.materials.append(material)
            mesh.polygons.foreach_set("material_index", face_slots)
            obj = bpy.data.objects.new(name, mesh)
            (collection or bpy.context.scene.collection).objects.link(obj)
            return obj

        body = create("0.0 Body", (skin,), (0,))
        # Top's third slot repeats Cloth: those faces join the first Cloth piece.
        top = create("Top", (cloth, lace, cloth), (0, 1, 2), outfit)
        top.data.normals_split_custom_set_from_vertices([(0.0, 0.3, 0.95)] * len(top.data.vertices))
        top.vertex_groups.new(name="j_kosi").add(list(range(len(top.data.vertices))), 1.0, "REPLACE")
        top.modifiers.new("Displace", "DISPLACE")
        top.shape_key_add(name="Basis")
        for point in top.shape_key_add(name="shp_wa_").data:
            point.co.z += 0.5
        top.active_shape_key_index = 1
        top["xiv_material"] = "/mt_c0201e0001_top_a.mtrl"
        top["instant_edit_xiv_material"] = "/mt_c0201e0001_top_a.mtrl"
        top["instant_edit_source_file"] = "C:/Outfit/Outfit.fbx"
        # A hidden copy shares Top's mesh data and must keep it whole.
        instance = bpy.data.objects.new("Top Instance", top.data)
        bpy.context.scene.collection.objects.link(instance)
        instance.hide_set(True)
        skirt = create("Skirt", (silk, lace, unused), (0, 1), outfit)
        # One material, in its second slot: it moves to slot 0 without a split.
        belt = create("Belt", (unused, silk), (1,), outfit)
        # A plain name's LOD suffix stays the LOD: its pieces join Top's parts at LOD1.
        top_lod = create("Top LOD1", (cloth, lace), (0, 1), outfit)

        def select(*objects):
            for obj in bpy.context.view_layer.objects:
                obj.select_set(obj in objects)
            bpy.context.view_layer.objects.active = objects[0] if objects else None

        select()
        if bpy.ops.xiv_ie.split_by_material.poll():
            raise AssertionError("Split by Material is available with no mesh selected")
        select(belt)
        if bpy.ops.xiv_ie.split_by_material() != {"CANCELLED"} or belt.name != "Belt" or len(belt.material_slots) != 2:
            raise AssertionError("Split by Material changed meshes that use one material each")

        select(top, skirt, belt, top_lod)
        bpy.ops.ed.undo_push(message="before split by material")
        if bpy.ops.xiv_ie.split_by_material("EXEC_DEFAULT", True) != {"FINISHED"}:
            raise AssertionError("Split by Material did not finish")

        # Body keeps 0. Silk is 1 (Belt first by name), Lace 2 (Skirt), Cloth 3 (Top).
        pieces = {obj.name: obj for obj in outfit.objects}
        names = sorted(pieces)
        if names != [
            "1.0 Belt", "1.1 Skirt Split Silk", "2.0 Skirt Split Lace", "2.1 Top Split Lace",
            "2.1 Top Split Lace LOD1", "3.0 Top Split Cloth", "3.0 Top Split Cloth LOD1",
        ]:
            raise AssertionError(f"Split names {names}")
        if body.name != "0.0 Body" or body.select_get():
            raise AssertionError("Splitting changed an unselected mesh")
        for name, material, faces in (
            ("1.0 Belt", silk, 1), ("1.1 Skirt Split Silk", silk, 1), ("2.0 Skirt Split Lace", lace, 1),
            ("2.1 Top Split Lace", lace, 1), ("3.0 Top Split Cloth", cloth, 2),
            ("2.1 Top Split Lace LOD1", lace, 1), ("3.0 Top Split Cloth LOD1", cloth, 1),
        ):
            piece = pieces[name]
            slots = [slot.material for slot in piece.material_slots]
            if slots != [material] or any(face.material_index for face in piece.data.polygons):
                raise AssertionError(f"{name} kept slots {[getattr(m, 'name', None) for m in slots]}")
            if len(piece.data.polygons) != faces or not piece.select_get():
                raise AssertionError(f"{name} has {len(piece.data.polygons)} faces or was not left selected")
        for name in ("2.1 Top Split Lace", "3.0 Top Split Cloth"):
            piece = pieces[name]
            keys = piece.data.shape_keys
            if keys is None or [key.name for key in keys.key_blocks] != ["Basis", "shp_wa_"]:
                raise AssertionError(f"{name} lost its shape keys")
            if any(abs(point.co.z - basis.co.z - 0.5) > 1e-6
                   for point, basis in zip(keys.key_blocks["shp_wa_"].data, keys.key_blocks["Basis"].data)):
                raise AssertionError(f"{name} changed its shape key")
            if piece.active_shape_key_index != 1:
                raise AssertionError(f"{name} did not keep its active shape key")
            if not piece.data.has_custom_normals or "j_kosi" not in piece.vertex_groups \
                    or [modifier.name for modifier in piece.modifiers] != ["Displace"]:
                raise AssertionError(f"{name} lost its custom normals, vertex groups or modifiers")
            if "xiv_material" in piece or "instant_edit_xiv_material" in piece \
                    or piece.get("instant_edit_source_file") != "C:/Outfit/Outfit.fbx":
                raise AssertionError(f"{name} kept the inherited material path or lost its other properties")
        if instance.data is top.data or len(instance.data.polygons) != 3 or len(instance.data.materials) != 3:
            raise AssertionError("Splitting changed mesh data another object shares")
        if bpy.context.view_layer.objects.active is not top or bpy.context.mode != "OBJECT":
            raise AssertionError("Split by Material did not keep the active object in Object Mode")

        bpy.ops.ed.undo()
        # Every reference above now points into freed memory: re-fetch by name.
        restored = {obj.name for obj in bpy.data.objects["Top"].users_collection[0].objects}
        if restored != {"Top", "Skirt", "Belt", "Top LOD1"}:
            raise AssertionError(f"One undo did not restore the meshes: {sorted(restored)}")
        top, skirt, belt, top_lod = (bpy.data.objects[name] for name in ("Top", "Skirt", "Belt", "Top LOD1"))
        if (len(top.data.polygons), len(top.material_slots), len(skirt.material_slots), len(belt.material_slots),
                len(top_lod.material_slots)) != (3, 3, 3, 2, 2) \
                or top.get("xiv_material") != "/mt_c0201e0001_top_a.mtrl" or "0.0 Body" not in bpy.data.objects:
            raise AssertionError("One undo did not restore the split meshes")
    finally:
        for store, names in zip(stores(), existing):
            for item in tuple(store):
                if item.name not in names:
                    store.remove(item, do_unlink=True)
        for name in earlier:
            obj = bpy.data.objects.get(name)
            if obj is not None:
                obj.hide_set(False)
    print("[PASS] Split by Material gives each material a free mesh number, and one undo restores the meshes")


def assert_save_to_stash(addon, meshes):
    """Save to Stash: Simple Export writes an MDL into the plugin's stash, beside the package the
    model came from, and lists it in that folder's blender-exports.json for the plugin."""
    from sizes_regression import fake_api, installed

    cache = importlib.import_module(f"{addon.__name__}.instant_edit.cache")
    stash = importlib.import_module(f"{addon.__name__}.instant_edit.stash")
    operators = importlib.import_module(f"{addon.__name__}.operators")
    model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
    settings = bpy.context.scene.xiv_ie_settings
    props = bpy.context.scene.xiv_ie_instant_edit_props
    saved = {name: getattr(settings, name) for name in (
        "simple_io_tab", "export_destination", "export_stash_folder", "export_name", "export_directory",
        "model_format")}
    saved_props = {name: getattr(props, name) for name in ("export_scope", "export_sizes")}
    cache_before = (cache.cache_base_directory(), cache.automatic_cleanup_enabled())
    # SceneHandler reads the format from the scene's setting, which stays FBX below: each save must
    # still prepare its meshes as an MDL export does (its weight check, no FBX renaming).
    scene_handler = importlib.import_module(f"{addon.__name__}.io.model").SceneHandler
    own_init = scene_handler.__init__
    handled_as_mdl = []

    def recording_init(handler, *args, **kwargs):
        own_init(handler, *args, **kwargs)
        handled_as_mdl.append(handler.xiv_mdl)

    def export():
        handled_as_mdl.clear()
        if bpy.ops.xiv_ie.simple_export() != {"FINISHED"}:
            raise AssertionError("Save to Stash did not finish")
        if not handled_as_mdl or not all(handled_as_mdl) or settings.model_format != "FBX":
            raise AssertionError(f"Save to Stash did not export as an MDL: handlers {handled_as_mdl}, "
                                 f"format {settings.model_format}")

    def refused(reason):
        try:
            bpy.ops.xiv_ie.simple_export()
        except RuntimeError as error:
            require_refusal(error)
        else:
            raise AssertionError(f"Save to Stash did not refuse {reason}")

    def listed(folder):
        payload = json.loads((folder / "blender-exports.json").read_text("utf-8"))
        if payload["schema"] != "instant-edit.blender-exports" or payload["version"] != 1:
            raise AssertionError(f"Unexpected stash list: {payload}")
        for model in payload["models"]:
            if set(model) - {"hairSkeleton"} != {"file", "exportedUtc", "sources"} or not re.fullmatch(
                    r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", model["exportedUtc"]):
                raise AssertionError(f"Unexpected stash entry: {model}")
        return [(model["file"], model["sources"]) for model in payload["models"]]

    with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-stash-") as base, \
            patch.dict(os.environ, {"APPDATA": str(Path(base) / "appdata")}):
        scene_handler.__init__ = recording_init
        try:
            cache.configure_cache(base, False)
            root = stash.stash_root()
            earring = root / "Earring Mod"
            (earring / "Models").mkdir(parents=True)
            (earring / "stash.json").write_text("{}", encoding="utf-8")
            fbx = earring / "Models" / "Earring Mod.fbx"
            fbx.write_bytes(b"fbx")
            elsewhere = Path(base) / "elsewhere" / "Extra.fbx"
            for mesh in meshes:
                mesh["instant_edit_source_file"] = str(fbx)
            meshes[-1]["instant_edit_source_file"] = str(elsewhere)
            settings.simple_io_tab = "EXPORT"
            settings.export_destination = "STASH"
            settings.export_stash_folder = ""
            settings.export_name = "Top.mdl"
            # Neither is used: the stash takes MDLs, and the export folder doesn't matter.
            settings.model_format = "FBX"
            settings.export_directory = str(Path(base) / "missing")
            props.export_scope = "VISIBLE"
            props.export_sizes = False
            exported = operators.XIVIE_OT_simple_export._objects(bpy.context)
            sources = list(dict.fromkeys(Path(mesh["instant_edit_source_file"]).resolve().as_posix()
                                         for mesh in exported))
            if set(sources) != {fbx.resolve().as_posix(), elsewhere.resolve().as_posix()}:
                raise AssertionError(f"The meshes Save to Stash exports have other sources: {sources}")

            # Into the stash folder holding the model's source, as an MDL, listed with its sources.
            export()
            top = earring / "Blender" / "Top.mdl"
            model = model_module.XIVModel.from_file(top)
            if not {mesh.get("xiv_material") for mesh in meshes}.issubset(set(model.materials)):
                raise AssertionError(f"Save to Stash did not write the model: {model.materials}")
            if sorted(path.name for path in (earring / "Blender").iterdir()) != ["Top.mdl"]:
                raise AssertionError(f"Save to Stash wrote other files: {list((earring / 'Blender').iterdir())}")
            if listed(earring) != [("Blender/Top.mdl", sources)]:
                raise AssertionError(f"Save to Stash did not list the model: {listed(earring)}")
            print("[PASS] Save to Stash writes an MDL into the stash folder of the model's source and lists it")

            # Again: the model and its entry are replaced. A stash save refreshes no Penumbra targets,
            # so one that can't (the plugin not running) never turns it into a warning.
            top.write_bytes(b"old")
            ops = importlib.import_module(f"{addon.__name__}.instant_edit.ops")
            with patch.object(ops, "refresh_variant_targets_after_operation", return_value="plugin not running") as refresh:
                export()
            if refresh.called:
                raise AssertionError("Save to Stash refreshed the Penumbra targets")
            if top.read_bytes() == b"old" or listed(earring) != [("Blender/Top.mdl", sources)]:
                raise AssertionError(f"Saving again did not replace the model and its entry: {listed(earring)}")
            print("[PASS] Saving to the stash again replaces the model and its entry")

            # The saved model imported back and saved again: same folder, the package's files as sources.
            for mesh in meshes:
                mesh["instant_edit_source_file"] = str(top)
            settings.export_name = "Top Again"
            export()
            if listed(earring) != [("Blender/Top.mdl", sources), ("Blender/Top Again.mdl", sources)]:
                raise AssertionError(f"A saved model saved again lost its sources: {listed(earring)}")
            print("[PASS] A model saved to the stash and saved again keeps the package's files as its sources")

            # A folder chosen in the Stash menu.
            unity = root / "Unity"
            unity.mkdir()
            (unity / "stash.json").write_text("{}", encoding="utf-8")
            if bpy.ops.xiv_ie.select_stash_folder(folder="Unity") != {"FINISHED"} or \
                    settings.export_stash_folder != "Unity":
                raise AssertionError("Choosing a stash folder did not set it")
            settings.export_name = "Top"
            export()
            if not (unity / "Blender" / "Top.mdl").is_file() or listed(unity) != [("Blender/Top.mdl", sources)]:
                raise AssertionError("Save to Stash did not write into the chosen folder")
            bpy.ops.xiv_ie.select_stash_folder(folder="")
            print("[PASS] Save to Stash writes into the folder chosen in the Stash menu")

            # Without a source in the stash: a folder named after the file, which the next save reuses.
            for mesh in meshes:
                del mesh["instant_edit_source_file"]
            settings.export_name = "Loose Top"
            if operators.automatic_stash_folder(bpy.context) != "Loose Top":
                raise AssertionError(f"From Model named {operators.automatic_stash_folder(bpy.context)!r}")
            export()
            export()
            loose = root / "Loose Top"
            if listed(loose) != [("Blender/Loose Top.mdl", [])] or "Loose Top" not in [
                    folder.name for folder in stash.stash_folders()]:
                raise AssertionError(f"A model without sources was not saved into its own folder: {listed(loose)}")
            print("[PASS] A model from outside the stash gets a stash folder named after it")

            # A hair with its own rig: the rig is listed with the model, read with Reset Armature
            # Scaling as set; a rig that can't be sent refuses the save. Other models list none.
            hair_rig = importlib.import_module(f"{addon.__name__}.instant_edit.hair_rig")
            rig = {"race": "c0801", "bones": [], "chains": []}
            with patch.object(hair_rig, "hair_skeleton_payload", return_value=(rig, "")) as payload:
                export()
            entry = json.loads((loose / "blender-exports.json").read_text("utf-8"))["models"][0]
            if entry.get("hairSkeleton") != rig or payload.call_args.kwargs.get("reset_scaling") != \
                    settings.reset_scaling_on_export:
                raise AssertionError(f"Save to Stash did not list the hair's rig: {entry}, {payload.call_args}")
            written = sorted(root.rglob("*"))
            with patch.object(hair_rig, "hair_skeleton_payload", return_value=(None, "The hair rig is broken.")):
                refused("a hair rig it can't send")
            if sorted(root.rglob("*")) != written:
                raise AssertionError("A Save to Stash refused for its hair rig wrote into the stash")
            export()
            if "hairSkeleton" in json.loads((loose / "blender-exports.json").read_text("utf-8"))["models"][0]:
                raise AssertionError("A model without a hair rig kept the rig listed")
            print("[PASS] Save to Stash lists a hair's own rig and refuses one it can't send")

            # Refusals, writing nothing: a name a folder can't have, and no cache to save into.
            written = sorted(root.rglob("*"))
            settings.export_name = "Top?"
            refused("a name a folder can't have")
            settings.export_name = "Top"
            with patch.object(cache, "ensure_cache_root",
                              side_effect=ValueError("cache directory is not empty and has no XIV Instant Edit ownership marker")):
                refused("a cache it can't use")
            if sorted(root.rglob("*")) != written:
                raise AssertionError("A refused Save to Stash wrote into the stash")
            print("[PASS] Save to Stash refuses names folders can't have, and a cache it can't use")

            # Magic Fit's sizes: a file each, each listed.
            for mesh in meshes:
                mesh["instant_edit_source_file"] = str(fbx)
            with installed(fake_api()) as api:
                api.picks = [("Large", True), ("Rue/Buff", True)]
                props.export_sizes = True
                settings.export_name = "Sized"
                try:
                    export()
                finally:
                    props.export_sizes = False
            sized = [entry for entry in listed(earring) if entry[0].startswith("Blender/Sized")]
            expected = [fbx.resolve().as_posix()]
            if sized != [("Blender/Sized Large.mdl", expected), ("Blender/Sized Rue-Buff.mdl", expected)] or \
                    not all((earring / file).is_file() for file, _sources in sized):
                raise AssertionError(f"Sizes saved to the stash were not listed one each: {listed(earring)}")
            print("[PASS] Magic Fit sizes saved to the stash are written and listed one each")

            # Sent from a stash folder outside the cache (a picked output folder, an opened folder):
            # saved back into it, not into a new folder in the cache.
            avatar = Path(base) / "picked output" / "Avatar"
            avatar.mkdir(parents=True)
            shirt = avatar / "Shirt.fbx"
            shirt.write_bytes(b"fbx")
            for mesh in meshes:
                mesh["instant_edit_source_file"] = str(shirt)
                mesh["instant_edit_stash_folder"] = str(avatar)
            settings.export_name = "Shirt"
            if operators.automatic_stash_folder(bpy.context) != "Avatar":
                raise AssertionError(f"From Model named {operators.automatic_stash_folder(bpy.context)!r}")
            export()
            if listed(avatar) != [("Blender/Shirt.mdl", [shirt.resolve().as_posix()])] or \
                    not (avatar / "Blender" / "Shirt.mdl").is_file() or (root / "Shirt").exists():
                raise AssertionError(f"A model sent from outside the cache was not saved back: {listed(avatar)}")
            print("[PASS] A model sent from a stash folder outside the cache is saved back into it")
        finally:
            scene_handler.__init__ = own_init
            for name, value in saved.items():
                setattr(settings, name, value)
            for name, value in saved_props.items():
                setattr(props, name, value)
            for mesh in meshes:
                mesh.pop("instant_edit_source_file", None)
                mesh.pop("instant_edit_stash_folder", None)
            cache.configure_cache(*cache_before)


def run() -> None:
    with addon_session("_xiv_instant_edit_export_smoke") as addon:
        assert_combination(addon)
        assert_combination_export(addon)
        assert_corner_aware_uv_export(addon)
        assert_export_vertex_count(addon)
        assert_mesh_group_conflict_resolution(addon)
        assert_mesh_name_conversion(addon)
        assert_mesh_ids_at_end(addon)
        assert_dropped_shape_keys_warning(addon)

        bpy.context.scene.xiv_ie_settings.keep_shapekeys = True
        settings = bpy.context.scene.xiv_ie_settings
        settings.simple_import_armature = "EXISTING"
        if not settings.simple_import_use_existing_skeleton:
            raise AssertionError("The Existing armature choice did not enable the existing skeleton")
        settings.simple_import_armature = "GENERATED"
        if settings.simple_import_use_existing_skeleton:
            raise AssertionError("The Generated armature choice did not disable the existing skeleton")
        print("[PASS] The armature choice maps onto its flag")

        armature_data = bpy.data.armatures.new("SmokeSkeletonData")
        armature = bpy.data.objects.new("SmokeSkeleton", armature_data)
        bpy.context.collection.objects.link(armature)
        bpy.context.view_layer.objects.active = armature
        armature.select_set(True)
        bpy.ops.object.mode_set(mode="EDIT")
        bone = armature_data.edit_bones.new("root")
        bone.head = (0, 0, 0)
        bone.tail = (0, 0, 1)
        bpy.ops.object.mode_set(mode="OBJECT")

        mesh = bpy.data.meshes.new("SmokeMeshData")
        mesh.from_pydata(
            [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)],
            [],
            [(0, 1, 2), (0, 2, 3)],
        )
        mesh.update()
        obj = bpy.data.objects.new("0.0 Smoke", mesh)
        bpy.context.collection.objects.link(obj)
        obj.parent = armature
        modifier = obj.modifiers.new(name="Armature", type="ARMATURE")
        modifier.object = armature
        group = obj.vertex_groups.new(name="root")
        group.add([0, 1, 2, 3], 1.0, "REPLACE")
        uv = mesh.uv_layers.new(name="uv0")
        uv.uv.foreach_set(
            "vector",
            [0, 0, 1, 0, 1, 1, 0.75, 0.75, 0.25, 0.75, 0, 1],
        )
        colour = mesh.color_attributes.new(name="vc0", type="FLOAT_COLOR", domain="CORNER")
        colour.data.foreach_set("color", [1, 1, 1, 1] * 6)
        material = bpy.data.materials.new("SmokeMaterial")
        mesh.materials.append(material)
        obj["xiv_material"] = "/mt_c0101e0001_top_a.mtrl"
        obj["instant_edit_xiv_material"] = obj["xiv_material"]

        second = obj.copy()
        second.data = obj.data.copy()
        second.name = "0.1 Smoke"
        bpy.context.collection.objects.link(second)

        added_group = obj.copy()
        added_group.data = obj.data.copy()
        added_group.name = "1.0 Added Group"
        for key in tuple(added_group.keys()):
            del added_group[key]
        bpy.context.collection.objects.link(added_group)

        materials = importlib.import_module(f"{addon.__name__}.materials")
        operators = importlib.import_module(f"{addon.__name__}.operators")
        groups = materials.group_mesh_objects([obj, second])
        if len(groups) != 1 or groups[0].mesh_index != 0 or len(groups[0].objects) != 2:
            raise AssertionError("Mesh material grouping did not collect both submeshes")
        assigned = materials.assign_material_path(groups[0].objects, "Bibo")
        if assigned != "/mt_c0101b0001_bibo.mtrl":
            raise AssertionError(f"Material preset was not normalized: {assigned}")
        if any(item["xiv_material"] != assigned for item in groups[0].objects):
            raise AssertionError("Material path was not assigned to every submesh")
        if obj["instant_edit_xiv_material"] != assigned:
            raise AssertionError("XIV Instant Edit material alias was not kept in sync")
        if materials.material_mismatch_parts(groups[0].objects):
            raise AssertionError("Matching mesh parts were incorrectly marked as material mismatches")
        second["xiv_material"] = "/mt_c0101b0001_other.mtrl"
        if materials.material_mismatch_parts(groups[0].objects) != {1}:
            raise AssertionError("Only the divergent mesh part should be marked as a material mismatch")
        second["xiv_material"] = assigned
        lod_object = obj.copy()
        lod_object.data = obj.data.copy()
        lod_object.name = "0.0 Smoke LOD1"
        lod_object["xiv_material"] = "/mt_c0101b0001_lod.mtrl"
        bpy.context.collection.objects.link(lod_object)
        if materials.material_mismatch_parts([obj, second, lod_object]) != {0}:
            raise AssertionError("Cross-LOD material divergence did not mark its part row")

        bpy.data.objects.remove(lod_object, do_unlink=True)
        second.data.materials.clear()
        del second["xiv_material"]
        second.pop("instant_edit_xiv_material", None)
        if materials.material_mismatch_parts(groups[0].objects) != {1}:
            raise AssertionError("A missing export material did not mark only its part row")
        materials.assign_material_path([second], assigned)
        print("[PASS] Per-group material assignment updates every submesh")

        added_material = materials.assign_material_path(
            [added_group],
            "/mt_c0101e0001_top_added.mtrl",
        )

        preview_meshes = []
        for name, path in (("8.0 Preview Source", "/mt_c0101e0001_top_shown.mtrl"),
                           ("9.0 Preview Target", "/mt_c0101e0001_top_own.mtrl")):
            preview_mesh = obj.copy()
            preview_mesh.data = obj.data.copy()
            preview_mesh.name = name
            preview_mesh.data.materials.clear()
            preview_mesh.data.materials.append(bpy.data.materials.new(f"{name} preview"))
            preview_mesh["xiv_material"] = preview_mesh["original_material"] = path
            bpy.context.collection.objects.link(preview_mesh)
            preview_meshes.append(preview_mesh)
        preview_source, preview_target = preview_meshes
        shown_preview = preview_source.material_slots[0].material
        own_preview = preview_target.material_slots[0].material
        materials.assign_material_path([preview_target], "/mt_c0101e0001_top_shown.mtrl")
        if preview_target.material_slots[0].material != shown_preview:
            raise AssertionError("A swapped material did not take the preview of the mesh using it")
        materials.assign_material_path([preview_target], "/mt_c0101e0001_top_unknown.mtrl")
        if preview_target.material_slots[0].material.name != "/mt_c0101e0001_top_unknown.mtrl":
            raise AssertionError("A material without a preview did not get a plain material")
        materials.assign_material_path([preview_target], "/mt_c0101e0001_top_own.mtrl")
        if preview_target.material_slots[0].material != own_preview:
            raise AssertionError("Choosing the imported material again did not restore its preview")
        for preview_mesh in preview_meshes:
            bpy.data.objects.remove(preview_mesh, do_unlink=True)
        print("[PASS] Material assignment swaps the mesh's preview material")

        initial_instant_props = bpy.context.scene.xiv_ie_instant_edit_props
        initial_settings = bpy.context.scene.xiv_ie_settings
        initial_scope = initial_instant_props.export_scope
        initial_excluded_mesh = initial_instant_props.export_excluded_mesh
        initial_export_directory = initial_settings.export_directory
        initial_export_name = initial_settings.export_name
        try:
            with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-no-context-") as no_context_dir:
                initial_settings.export_directory = no_context_dir
                initial_settings.export_name = "no-context"
                initial_instant_props.export_scope = "CURRENT_COLLECTION"
                try:
                    bpy.ops.xiv_ie.simple_export()
                except RuntimeError as error:
                    require_refusal(error)
                else:
                    raise AssertionError("Simple Export accepted XIV Instant Edit Collection without a Context")
                if any(Path(no_context_dir).iterdir()):
                    raise AssertionError("A refused Simple Export wrote a file")
        finally:
            initial_instant_props.export_scope = initial_scope
            initial_settings.export_directory = initial_export_directory
            initial_settings.export_name = initial_export_name
        print("[PASS] Simple Export rejects XIV Instant Edit Collection without a Context")

        instant_module = importlib.import_module(f"{addon.__name__}.instant_edit")
        instant_module._switch_hidden_export_context()
        if initial_instant_props.export_destination != "NONE":
            raise AssertionError("An empty scene unexpectedly selected an export Context")

        context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
        context_id = "smoke-context"
        context_collection = context_module.create_collection(bpy.context.scene, {
            "context_id": context_id,
            "schema": context_module.SCHEMA,
            "version": context_module.VERSION,
            "plugin_instance_id": "smoke-plugin",
            "capability": "smoke-capability",
            "source_game_path": "chara/equipment/e0001/model/c0101e0001_top.mdl",
            "managed_destination": "C:/Penumbra/Smoke",
            "target_file_path": "C:/Penumbra/Smoke/model.mdl",
            "source_mod_directory": "SmokeMod",
            "source_mod_name": "Smoke Mod",
            "backup_target_id": "a" * 64,
            "backup_directory": "C:/Cache/Backups/" + "a" * 64,
            "resource_manifest_version": 2,
            "resource_manifest_status": "ready",
            "callback_port": 42428,
        })
        context_collection.objects.link(obj)

        imported_metadata = {
            "context_id": context_id,
            "schema": context_module.SCHEMA,
            "version": context_module.VERSION,
            "xiv_material": assigned,
            "original_material": "SmokeMaterial",
            "material_index": 0,
            "mesh_index": 0,
            "submesh_index": 0,
        }
        context_module.tag_object(obj, imported_metadata)
        context_module.tag_object(second, imported_metadata)
        context_module.tag_object(added_group, {
            **imported_metadata,
            "xiv_material": added_material,
        })
        bpy.context.scene.xiv_ie_instant_edit_props.context_id = context_id

        for selected in bpy.context.selected_objects:
            selected.select_set(False)
        added_group.select_set(True)
        bpy.context.view_layer.objects.active = added_group
        ref = context_module.active_context(bpy.context)
        if len(ref.mesh_objects) != 1:
            raise AssertionError("XIV Instant Edit destination context was not preserved")
        visible_groups = materials.visible_material_groups()
        if [group.mesh_index for group in visible_groups] != [0, 1]:
            raise AssertionError("New mesh group was not discovered from object names")
        if len(visible_groups[0].objects) != 2:
            raise AssertionError("New visible mesh part was not grouped with the source mesh")
        if materials.material_paths(visible_groups[1].objects) != [added_material]:
            raise AssertionError("New mesh group material was not retained")
        print("[PASS] XIV Instant Edit discovers new visible parts and groups outside its collection")

        instant_ops = importlib.import_module(f"{addon.__name__}.instant_edit.ops")
        plugin_http = importlib.import_module(f"{addon.__name__}.instant_edit.plugin_http")
        export_module = importlib.import_module(f"{addon.__name__}.mesh.export")

        class FakeResponse:
            status = 200

            def __init__(self, body=b'{"ok":true}'):
                self.body = body

            def __enter__(self):
                return self

            def __exit__(self, exc_type, exc_value, traceback):
                return False

            def getcode(self):
                return self.status

            def read(self, _size=-1):
                return self.body

        original_urlopen = plugin_http.urlopen

        coverage_material = "/mt_c0101e0002_top_c.mtrl"
        planned_aliases = {
            (context_id, assigned.casefold()): "/mt_c0101e0001_top_a.mtrl",
            (context_id, added_material.casefold()): "/mt_c0101e0001_top_b.mtrl",
        }
        mashup_plan_payloads = []
        mashup_export_payloads = []
        export_payloads = []
        race_payloads = []
        material_coverage_payloads = []
        material_coverage_warning = True
        material_coverage_delay = 0.2
        variant_target_failure = False
        # The plugin restarted: the next export is refused once and the context reattached.
        export_instance_mismatch = 0
        reattach_requests = []
        reattached_context = None
        # An undo took back that the game model has its mod: the plugin refuses this many exports with a mod name.
        unexpected_name = 0

        def fake_urlopen(request, timeout=0):
            nonlocal material_coverage_warning, export_instance_mismatch, unexpected_name
            if request.full_url.endswith("/context/reattach"):
                reattach_requests.append((
                    json.loads(request.data.decode("utf-8")),
                    threading.current_thread() is threading.main_thread(),
                ))
                return FakeResponse(json.dumps({
                    "ok": True, "code": "context_reattached", "context": reattached_context,
                }).encode("utf-8"))
            if request.full_url.endswith(("/export", "/export/race")) and unexpected_name:
                unexpected_name -= 1
                (race_payloads if request.full_url.endswith("/race") else export_payloads).append(
                    json.loads(request.data.decode("utf-8")))
                refused = FakeResponse(json.dumps({
                    "ok": False, "code": "unexpected_new_mod_name", "error": "this import already has a Penumbra destination",
                }).encode("utf-8"))
                refused.status = 400
                return refused
            if request.full_url.endswith("/export") and export_instance_mismatch:
                export_instance_mismatch -= 1
                export_payloads.append(json.loads(request.data.decode("utf-8")))
                refused = FakeResponse(json.dumps({
                    "ok": False, "code": "plugin_instance_mismatch", "error": "export context was rejected",
                }).encode("utf-8"))
                refused.status = 401
                return refused
            if request.full_url.endswith("/material-coverage"):
                time.sleep(material_coverage_delay)
                payload = json.loads(request.data.decode("utf-8"))
                material_coverage_payloads.append(payload)
                body = json.dumps({
                    "ok": True,
                    "code": "material_coverage_missing" if material_coverage_warning else "material_coverage_complete",
                    "available": True,
                    "covered": not material_coverage_warning,
                    "missing": [] if not material_coverage_warning else [{
                        "contextId": "smoke-mashup-context",
                        "sourceModName": "Other Smoke Mod",
                        "modelMaterial": coverage_material,
                        "gamePath": "chara/equipment/e0001/texture/missing_d.tex",
                        "resourceType": "texture",
                    }],
                }).encode("utf-8")
                return FakeResponse(body)
            if request.full_url.endswith("/mashup/plan"):
                payload = json.loads(request.data.decode("utf-8"))
                mashup_plan_payloads.append(payload)
                assignments = []
                incoming_slot = "c"
                for contributor in payload["contributors"]:
                    for material_path in contributor["materials"]:
                        key = (contributor["contextId"], material_path.casefold())
                        alias = planned_aliases.get(key)
                        if alias is None:
                            alias = f"/mt_c0101e0001_top_{incoming_slot}.mtrl"
                            incoming_slot = chr(ord(incoming_slot) + 1)
                        assignments.append({
                            "contextId": contributor["contextId"],
                            "modelMaterial": material_path,
                            "alias": alias,
                            "gamePath": "chara/equipment/e0001/material/v0001" + alias,
                            "slot": alias[-6],
                        })
                body = json.dumps({
                    "ok": True,
                    "planFingerprint": "a" * 64,
                    "assignments": assignments,
                }).encode("utf-8")
                return FakeResponse(body)
            if request.full_url.endswith("/variant-targets"):
                if variant_target_failure:
                    raise OSError("forced target refresh failure")
                request_payload = json.loads(request.data.decode("utf-8"))
                if request_payload.get("contextId") == "smoke-output-context":
                    groups = []
                else:
                    groups = [{
                        "id": "smoke-mashup-group",
                        "name": "Smoke Mashup",
                        "options": [{
                            "id": "smoke-mashup-option",
                            "name": "Smoke Mashup",
                            "modelPath": "Files/xiv-instant-edit/mashups/smoke/model.mdl",
                        }],
                    }]
                return FakeResponse(json.dumps({"ok": True, "groups": groups}).encode("utf-8"))
            if request.full_url.endswith("/mashup/export"):
                payload = json.loads(request.data.decode("utf-8"))
                mashup_export_payloads.append(payload)
                response = {
                    "ok": True,
                    "code": "mashup_applied_with_warnings",
                    "message": "created",
                    "warnings": ["Keep these external mods enabled: External Smoke Skin."],
                    "requiredExternalMods": ["External Smoke Skin"],
                    "targetFilePath": "C:/Penumbra/SmokeMod/Files/mashup.mdl",
                    "destinationName": "Smoke Mashup",
                }
                if payload.get("destination") == "new_mod":
                    response.update({
                        "targetFilePath": "C:/Penumbra/Smoke Single Mod/Files/xiv-instant-edit/mashups/single/model.mdl",
                        "destinationName": "Smoke Single Mod",
                        "context": {
                            "schema": "instant-edit.context",
                            "version": 3,
                            "pluginInstanceId": "smoke-plugin",
                            "contextId": "smoke-output-context",
                            "importId": "smoke-output-import",
                            "capability": "smoke-output-capability",
                            "sourceGamePath": "chara/equipment/e0001/model/c0101e0001_top.mdl",
                            "sourceKind": "mod",
                            "resolvedGamePath": "chara/equipment/e0001/model/c0101e0001_top.mdl",
                            "destinationState": "ready",
                            "objectIndex": 0,
                            "managedDestination": "C:/Penumbra/Smoke Single Mod/Files/xiv-instant-edit/mashups/single",
                            "targetFilePath": "C:/Penumbra/Smoke Single Mod/Files/xiv-instant-edit/mashups/single/model.mdl",
                            "sourceModDirectory": "Smoke Single Mod",
                            "sourceModName": "Smoke Single Mod",
                            "sourceModRootPath": "C:/Penumbra/Smoke Single Mod",
                            "targetRelativePath": "Files/xiv-instant-edit/mashups/single/model.mdl",
                            "resourceManifestVersion": 0,
                            "resourceManifestStatus": "capture_failed",
                            "backupTargetId": "c" * 64,
                            "backupDirectory": "C:/Cache/Backups/" + "c" * 64,
                            "callbackPort": 42428,
                        },
                    })
                return FakeResponse(json.dumps(response).encode("utf-8"))
            if request.full_url.endswith("/export"):
                export_payloads.append(json.loads(request.data.decode("utf-8")))
            if request.full_url.endswith("/export/race"):
                race_payloads.append(json.loads(request.data.decode("utf-8")))
                return FakeResponse(json.dumps({
                    "ok": True, "code": "race_model_exported", "message": "exported",
                    "targetFilePath": "C:/Penumbra/SmokeMod/Files/c0801e0001_top.mdl",
                }).encode("utf-8"))
            return FakeResponse()

        plugin_http.urlopen = fake_urlopen
        instant_props = bpy.context.scene.xiv_ie_instant_edit_props
        instant_module._switch_hidden_export_context()
        if instant_props.export_destination != context_id:
            raise AssertionError("A newly available Context was not selected automatically")
        instant_props.export_destination = context_id
        instant_props.variant_target = "NEW_GROUP"
        instant_props.variant_group_name = "Smoke Group"
        instant_props.variant_name = "smoke-quick"

        mashup_context_id = "smoke-mashup-context"
        mashup_collection = context_module.create_collection(bpy.context.scene, {
            "context_id": mashup_context_id,
            "schema": context_module.SCHEMA,
            "version": context_module.VERSION,
            "plugin_instance_id": "smoke-plugin",
            "capability": "smoke-mashup-capability",
            "source_game_path": "chara/equipment/e0002/model/c0101e0002_top.mdl",
            "managed_destination": "C:/Penumbra/OtherSmoke",
            "target_file_path": "C:/Penumbra/OtherSmoke/model.mdl",
            "source_mod_directory": "OtherSmokeMod",
            "source_mod_name": "Other Smoke Mod",
            "backup_target_id": "b" * 64,
            "backup_directory": "C:/Cache/Backups/" + "b" * 64,
            "resource_manifest_version": 0,
            "resource_manifest_status": "capture_failed",
            "callback_port": 42428,
        })
        mashup_obj = added_group.copy()
        mashup_obj.data = added_group.data.copy()
        mashup_obj.name = "3.0 Mashup"
        mashup_collection.objects.link(mashup_obj)
        context_module.tag_object(mashup_obj, {
            **imported_metadata,
            "context_id": mashup_context_id,
            "xiv_material": coverage_material,
            "mesh_index": 2,
        })
        def layer_for(collection):
            def walk(layer_collection):
                if layer_collection.collection == collection:
                    return layer_collection
                for child in layer_collection.children:
                    found = walk(child)
                    if found is not None:
                        return found
                return None
            return walk(bpy.context.view_layer.layer_collection)

        context_layer = layer_for(context_collection)
        if context_layer is None:
            raise AssertionError("Context collection was missing from the active view layer")
        context_layer.hide_viewport = True
        if context_module.collection_visible_in_view_layer(context_collection):
            raise AssertionError("Layer-hidden Context was still reported visible")
        context_layer.hide_viewport = False
        context_layer.exclude = True
        if context_module.collection_visible_in_view_layer(context_collection):
            raise AssertionError("Excluded Context was still reported visible")
        context_layer.exclude = False

        for selected in bpy.context.selected_objects:
            selected.select_set(False)
        mashup_obj.select_set(True)
        bpy.context.view_layer.objects.active = mashup_obj
        instant_props.variant_targets.add().selection_id = "stale-target"
        instant_props.variant_targets_context_id = context_id
        context_collection.hide_viewport = True
        instant_module._switch_hidden_export_context()
        if instant_props.export_destination != mashup_context_id or \
                instant_props.variant_targets_context_id != mashup_context_id:
            raise AssertionError(
                "Hidden Context did not switch to the selected object's visible Context: "
                f"destination={instant_props.export_destination!r}, "
                f"target_context={instant_props.variant_targets_context_id!r}"
            )
        context_collection.hide_viewport = False

        for selected in bpy.context.selected_objects:
            selected.select_set(False)
        bpy.context.view_layer.objects.active = None
        mashup_collection.hide_viewport = True
        instant_module._switch_hidden_export_context()
        if instant_props.export_destination != context_id:
            raise AssertionError("Hidden Context did not use the deterministic next visible fallback")
        context_collection.hide_viewport = True
        instant_module._switch_hidden_export_context()
        if instant_props.export_destination != context_id:
            raise AssertionError("Hiding every Context changed or cleared the selection")
        context_collection.hide_viewport = False
        instant_module._switch_hidden_export_context()
        if instant_props.export_destination != context_id:
            raise AssertionError("Showing the selected Context again changed the selection")
        mashup_collection.hide_viewport = False

        context_parts = [item for item in context_collection.objects if item.type == "MESH"]
        hidden_before = {item.as_pointer(): item.hide_get() for item in context_parts}
        try:
            for item in context_parts:
                item.hide_set(True)
            instant_module._switch_hidden_export_context()
            if instant_props.export_destination != mashup_context_id:
                raise AssertionError("Hiding every part of a Context did not switch to the Context still showing parts")
            mashup_obj.hide_set(True)
            instant_module._switch_hidden_export_context()
            if instant_props.export_destination != mashup_context_id:
                raise AssertionError("Hiding every part changed the selection with no other Context showing parts")
            mashup_obj.hide_set(False)

            # A new mod's mashup Context has no meshes: it stays selected and is never switched to.
            meshless = context_module.create_collection(bpy.context.scene, {
                "context_id": "smoke-meshless-context",
                "source_game_path": "chara/equipment/e0003/model/c0101e0003_top.mdl",
            })
            try:
                instant_props.export_destination = "smoke-meshless-context"
                instant_module._switch_hidden_export_context()
                if instant_props.export_destination != "smoke-meshless-context":
                    raise AssertionError("A Context without meshes was switched away from")
                instant_props.export_destination = mashup_context_id
                mashup_obj.hide_set(True)
                instant_module._switch_hidden_export_context()
                if instant_props.export_destination != mashup_context_id:
                    raise AssertionError("A Context without meshes was picked as a switch target")
            finally:
                mashup_obj.hide_set(False)
                bpy.data.collections.remove(meshless)
        finally:
            for item in context_parts:
                item.hide_set(hidden_before[item.as_pointer()])
        instant_props.export_destination = context_id

        # Showing the picked Context's parts again goes back to it with its Penumbra target,
        # unless another Context was picked in between.
        try:
            instant_props.variant_target = "RACE_MODEL"
            for item in context_parts:
                item.hide_set(True)
            instant_module._switch_hidden_export_context()
            if instant_props.export_destination != mashup_context_id:
                raise AssertionError("Hiding every part of the picked Context did not switch")
            for item in context_parts:
                item.hide_set(False)
            instant_module._switch_hidden_export_context()
            if instant_props.export_destination != context_id or instant_props.variant_target != "RACE_MODEL":
                raise AssertionError(
                    "Showing the picked Context's parts did not go back to it with its target: "
                    f"destination={instant_props.export_destination!r}, target={instant_props.variant_target!r}"
                )
            instant_module._switch_hidden_export_context()
            if instant_props.export_destination != context_id:
                raise AssertionError("Going back to the picked Context did not stay there")
            for item in context_parts:
                item.hide_set(True)
            instant_module._switch_hidden_export_context()
            instant_props.export_destination = "NONE"
            for item in context_parts:
                item.hide_set(False)
            instant_module._switch_hidden_export_context()
            if instant_props.export_destination != "NONE":
                raise AssertionError("A pick made after the switch was replaced by the earlier Context")
        finally:
            for item in context_parts:
                item.hide_set(hidden_before[item.as_pointer()])
        instant_props.export_destination = context_id
        print("[PASS] Context visibility switching handles layer state, hidden parts, selection, fallback, and recovery")

        original_scope_for_mashup = instant_props.export_scope
        instant_props.export_scope = "VISIBLE"
        show, enabled, message = instant_ops.mashup_target_state(bpy.context)
        if not show or enabled or not message:
            raise AssertionError("Failed mashup capture did not request a re-import")

        context_module._set(mashup_collection, "resource_manifest_version", 2)
        context_module._set(mashup_collection, "resource_manifest_status", "ready")
        context_module._set(mashup_collection, "source_mod_directory", "SmokeMod")
        show, enabled, message = instant_ops.mashup_target_state(bpy.context)
        if not show or not enabled or message:
            raise AssertionError(f"Same-mod Contexts did not enable Create Mashup: {message}")
        context_module._set(mashup_collection, "source_mod_directory", "OtherSmokeMod")
        show, enabled, message = instant_ops.mashup_target_state(bpy.context)
        if not show or not enabled or message:
            raise AssertionError(f"Valid multi-mod Contexts did not enable Create Mashup: {message}")
        mashup_obj.name = "1.9 Mashup"
        try:
            show, enabled, message = instant_ops.mashup_target_state(bpy.context)
            _objects, _refs, _materials, shared_contexts = instant_ops.mashup_export_selection(bpy.context)
        finally:
            mashup_obj.name = "3.0 Mashup"
        if not show or not enabled or message:
            raise AssertionError(f"A mesh group shared by two Contexts blocked Create Mashup: {message}")
        if shared_contexts[mashup_obj.as_pointer()] != shared_contexts[added_group.as_pointer()]:
            raise AssertionError("A part in another Context's mesh group did not take that group's material")

        # The group's material comes from the Context that imported it, even when
        # the first part belongs to another Context.
        first_part = added_group.copy()
        first_part.data = added_group.data.copy()
        first_part.name = "20.0 First Part"
        later_part = added_group.copy()
        later_part.data = added_group.data.copy()
        later_part.name = "20.5 Later Part"
        for part, imported in ((first_part, "mt_c0801f0002_fac_c.mtrl [aaaaaaaa]"),
                               (later_part, "mt_c0801f0002_etc_d.mtrl [bbbbbbbb]")):
            bpy.context.scene.collection.objects.link(part)
            part["original_material"] = imported
        metal = "/mt_c0801f0002_etc_d.mtrl"
        try:
            sources = instant_ops._group_material_sources(
                (first_part, later_part),
                (SimpleNamespace(context_id="A", mesh_objects=(first_part,)),
                 SimpleNamespace(context_id="B", mesh_objects=(later_part,))),
                {first_part.as_pointer(): ("A", metal), later_part.as_pointer(): ("B", metal)})
        finally:
            for part in (first_part, later_part):
                bpy.data.objects.remove(part, do_unlink=True)
        if set(sources.values()) != {("B", metal)}:
            raise AssertionError(f"The group's material did not come from the Context that has it: {sources}")

        readiness_clean = instant_ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False
        )
        if readiness_clean:
            raise AssertionError(f"Valid export selection was not reported clean: {readiness_clean}")

        # A game model's first export creates its mod, so no option or group name is asked for:
        # readiness mustn't refuse it on the (hidden, empty) variant fields.
        pending_ref = dataclasses.replace(ref, destination_state="new_mod_required")
        pending_names = (instant_props.variant_name, instant_props.variant_group_name)
        instant_props.variant_name = ""
        instant_props.variant_group_name = ""
        try:
            pending_issues = [
                message for severity, message in instant_ops.export_target_issues(
                    bpy.context, pending_ref, material_coverage_warning=False)
                if severity == "ERROR"]
            if pending_issues:
                raise AssertionError(f"A not-yet-created mod's export was not reported ready: {pending_issues}")
            pending_started = []
            with patch.object(instant_ops, "export_destination_context", lambda *_args, **_kwargs: pending_ref), \
                    patch.object(instant_ops.steps, "start",
                                 lambda *args, **kwargs: pending_started.append(args) or {"FINISHED"}):
                try:
                    pending_result = bpy.ops.xiv_ie.instant_export("EXEC_DEFAULT")
                except RuntimeError as pending_error:
                    raise AssertionError(
                        f"Quick Export refused a not-yet-created mod's export: {pending_error}") from None
            if pending_result != {"FINISHED"} or len(pending_started) != 1:
                raise AssertionError(
                    f"Quick Export did not start a not-yet-created mod's export: {pending_result} {pending_started}")
        finally:
            instant_props.variant_name, instant_props.variant_group_name = pending_names
        print("[PASS] Quick Export of a not-yet-created mod gets past readiness without a variant name")

        readiness_objects = []
        readiness_original_scope = instant_props.export_scope
        try:
            missing_material = added_group.copy()
            missing_material.data = added_group.data.copy()
            missing_material.name = "6.0 Missing Material"
            missing_material.pop("xiv_material", None)
            missing_material.pop("instant_edit_xiv_material", None)
            missing_material.data.materials.clear()
            bpy.context.scene.collection.objects.link(missing_material)
            readiness_objects.append(missing_material)

            invalid_name = added_group.copy()
            invalid_name.data = added_group.data.copy()
            invalid_name.name = "Readiness Invalid Name"
            bpy.context.scene.collection.objects.link(invalid_name)
            readiness_objects.append(invalid_name)

            duplicate_id = added_group.copy()
            duplicate_id.data = added_group.data.copy()
            duplicate_id.name = "1.0 Duplicate Readiness"
            bpy.context.scene.collection.objects.link(duplicate_id)
            readiness_objects.append(duplicate_id)

            quad_mesh = bpy.data.meshes.new("ReadinessQuadData")
            quad_mesh.from_pydata(
                [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)],
                [],
                [(0, 1, 2, 3)],
            )
            quad_mesh.update()
            quad_object = bpy.data.objects.new("5.0 Quad Readiness", quad_mesh)
            quad_object["xiv_material"] = added_material
            bpy.context.scene.collection.objects.link(quad_object)
            readiness_objects.append(quad_object)

            readiness_issues = instant_ops.export_target_issues(
                bpy.context, ref, material_coverage_warning=False
            )
            if not readiness_issues or any(
                severity != "ERROR" for severity, _message in readiness_issues
            ):
                raise AssertionError(
                    f"Malformed export selection did not produce only errors: {readiness_issues}"
                )

            # Quick Export refuses with the same errors and sends nothing.
            readiness_started = []
            with patch.object(instant_ops.steps, "start", lambda *args, **kwargs: readiness_started.append(args)):
                for readiness_mode in ("INVOKE_DEFAULT", "EXEC_DEFAULT"):
                    try:
                        readiness_result = bpy.ops.xiv_ie.instant_export(readiness_mode)
                        readiness_text = ""
                    except RuntimeError as readiness_error:
                        readiness_result, readiness_text = {"CANCELLED"}, str(readiness_error)
                    if (readiness_result != {"CANCELLED"} or readiness_started
                            or not all(message in readiness_text for _severity, message in readiness_issues)):
                        raise AssertionError(
                            f"Quick Export ({readiness_mode}) did not refuse on the readiness errors: "
                            f"{readiness_result} {readiness_text!r} {readiness_started}")
            print("[PASS] Quick Export refuses with the readiness errors and sends nothing")

            instant_props.export_scope = "CURRENT_COLLECTION"
            scoped_issues = instant_ops.export_target_issues(
                bpy.context, ref, material_coverage_warning=False
            )
            if scoped_issues:
                raise AssertionError(
                    f"Export Parts scope did not remove excluded readiness issues: {scoped_issues}"
                )

            hidden_states = [
                (context_object, context_object.hide_viewport)
                for context_object in ref.collection.objects
            ]
            try:
                for context_object, _hidden in hidden_states:
                    context_object.hide_viewport = True
                empty_scope_issues = instant_ops.export_target_issues(
                    bpy.context, ref, material_coverage_warning=False
                )
                if not empty_scope_issues or any(
                    severity != "ERROR" for severity, _message in empty_scope_issues
                ):
                    raise AssertionError(
                        f"Empty export scope did not produce an error: {empty_scope_issues}"
                    )
            finally:
                for context_object, hidden in hidden_states:
                    context_object.hide_viewport = hidden
        finally:
            instant_props.export_scope = readiness_original_scope
            for readiness_object in readiness_objects:
                bpy.data.objects.remove(readiness_object, do_unlink=True)

        def await_material_coverage(expected_requests: int, expected_warning: bool) -> None:
            deadline = time.monotonic() + 2.0
            while time.monotonic() < deadline:
                instant_ops.poll_material_coverage_results()
                warning = instant_ops.material_coverage_warning_state(
                    bpy.context, cache_only=True)
                if len(material_coverage_payloads) >= expected_requests and \
                        not instant_ops.material_coverage_probe_pending():
                    if warning != expected_warning:
                        raise AssertionError(
                            f"Material coverage warning was {warning}, expected {expected_warning}")
                    return
                time.sleep(0.01)
            raise AssertionError("Timed out waiting for the background material coverage probe")

        instant_props.export_scope = "VISIBLE"
        instant_ops.reset_material_coverage_state()
        coverage_started = time.monotonic()
        if instant_ops.material_coverage_warning_state(bpy.context):
            raise AssertionError("Material coverage blocked while starting its background probe")
        if time.monotonic() - coverage_started >= material_coverage_delay / 2:
            raise AssertionError("Material coverage performed network work on Blender's main thread")
        await_material_coverage(1, True)
        material_coverage_delay = 0.0
        coverage_payload = material_coverage_payloads[-1]
        if coverage_payload.get("schema") != "instant-edit.material-coverage" or \
                coverage_payload.get("version") != 1 or \
                coverage_payload.get("pluginInstanceId") != "smoke-plugin" or \
                coverage_payload.get("contextId") != context_id or \
                coverage_payload.get("capability") != "smoke-capability" or \
                {item.get("contextId") for item in coverage_payload.get("contributors", [])} != {
                    mashup_context_id
                } or any(
                    not isinstance(item.get("materials"), list) or not item.get("materials")
                    or not isinstance(item.get("capability"), str)
                    for item in coverage_payload.get("contributors", [])
                ):
            raise AssertionError(f"Material coverage request payload was incomplete: {coverage_payload}")
        mashup_ref = context_module.validate_context(mashup_context_id, bpy.context.scene)
        shared_material_payload = instant_ops._material_coverage_contributor_payload(
            ref,
            [ref, mashup_ref],
            {context_id: [assigned], mashup_context_id: [assigned]},
        )
        if shared_material_payload:
            raise AssertionError(
                f"Shared active material was not removed from coverage payload: {shared_material_payload}")
        general_material_payload = instant_ops._material_coverage_contributor_payload(
            ref,
            [ref, mashup_ref],
            {
                context_id: [
                    "/mt_c0201b0001_bibo.mtrl",
                    "/mt_c0201b0001_yatoe.mtrl",
                    "/mt_c0201e0788_sho_a.mtrl",
                ],
                mashup_context_id: [
                    "/mt_c0201b0001_bibo.mtrl",
                    "/mt_c0201b0001_bibopube.mtrl",
                    "/mt_c0201b0001_piercings.mtrl",
                ],
            },
        )
        if general_material_payload:
            raise AssertionError(
                f"General materials were not removed from coverage payload: {general_material_payload}")
        shared_body_materials = (
            "/mt_c0201b0001_yatoe.mtrl",
            "/mt_c1301b0001_unlisted_body_variant.mtrl",
            "/mt_c0101b0001.mtrl",
        )
        if not all(instant_ops._is_general_material(material) for material in shared_body_materials):
            raise AssertionError("The complete race b0001 material family was not treated as shared")
        if instant_ops._is_general_material("/mt_c0201b0002_yatoe.mtrl"):
            raise AssertionError("A non-b0001 body material was incorrectly treated as shared")
        if not instant_ops.material_coverage_warning_state(bpy.context) or len(material_coverage_payloads) != 1:
            raise AssertionError("Material coverage did not use its ten-second composition cache")
        coverage_issues = instant_ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=True
        )
        if not any(
            severity == "WARNING" and coverage_material in message
            for severity, message in coverage_issues
        ) or any(severity == "ERROR" for severity, _message in coverage_issues):
            raise AssertionError(
                f"Material coverage did not name the missing material: {coverage_issues}")
        with instant_ops._material_coverage_lock:
            for coverage_key, (_expires, coverage_missing) in list(instant_ops._material_coverage_cache.items()):
                instant_ops._material_coverage_cache[coverage_key] = (0.0, coverage_missing)
        if not instant_ops.material_coverage_warning_state(bpy.context):
            raise AssertionError("An expired material coverage warning disappeared during its re-check")
        if not instant_ops.material_coverage_probe_pending():
            raise AssertionError("An expired material coverage answer was not re-checked")
        if not instant_ops._material_coverage_answer_known(bpy.context, ref):
            raise AssertionError("An expired material coverage answer showed the checking notice again")
        # A fresh answer drops answers expired more than one cache period ago and keeps recent ones.
        with instant_ops._material_coverage_lock:
            coverage_period = instant_ops.MATERIAL_COVERAGE_CACHE_SECONDS
            instant_ops._material_coverage_cache["smoke-long-expired"] = (
                time.monotonic() - 2 * coverage_period, ())
            instant_ops._material_coverage_cache["smoke-just-expired"] = (
                time.monotonic() - coverage_period / 2, ())
        await_material_coverage(2, True)
        with instant_ops._material_coverage_lock:
            coverage_keys = set(instant_ops._material_coverage_cache)
        if "smoke-long-expired" in coverage_keys or "smoke-just-expired" not in coverage_keys:
            raise AssertionError(f"A fresh coverage answer did not drop only long-expired answers: {coverage_keys}")
        instant_props.variant_target = instant_ops.MASHUP_TARGET
        mashup_readiness = instant_ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=True
        )
        if any(severity == "WARNING" for severity, _message in mashup_readiness):
            raise AssertionError("Create Mashup retained the external coverage warning")
        instant_props.variant_target = "NEW_GROUP"
        if not instant_ops.unsafe_export_warning_state(bpy.context, ref):
            raise AssertionError("A non-mashup export did not require confirmation after a coverage miss")
        instant_props.variant_target = instant_ops.MASHUP_TARGET
        if instant_ops.unsafe_export_warning_state(bpy.context, ref):
            raise AssertionError("Create Mashup incorrectly required the non-mashup confirmation")
        instant_props.variant_target = "NEW_GROUP"
        material_coverage_warning = False
        instant_props.export_scope = "VISIBLE_NO_MANNEQUIN"
        if instant_ops.material_coverage_warning_state(bpy.context):
            raise AssertionError("Material coverage cache was not invalidated when Export Parts changed")
        await_material_coverage(3, False)
        instant_props.export_scope = "VISIBLE"
        material_coverage_warning = True
        instant_ops.reset_material_coverage_state()
        if instant_ops.material_coverage_warning_state(bpy.context):
            raise AssertionError("Reset material coverage reused a stale warning")
        await_material_coverage(4, True)
        instant_props.variant_targets.clear()
        smoke_group_target = instant_props.variant_targets.add()
        smoke_group_target.selection_id = "smoke-group-target"
        smoke_group_target.kind = "GROUP"
        smoke_group_target.group_name = "Smoke Group"
        smoke_option_target = instant_props.variant_targets.add()
        smoke_option_target.selection_id = "smoke-option-target"
        smoke_option_target.kind = "OPTION"
        smoke_option_target.group_name = "Smoke Group"
        smoke_option_target.option_name = "Smoke Option"
        instant_props.variant_target = smoke_group_target.selection_id
        instant_props.variant_targets_context_id = context_id
        instant_props.variant_name = ""
        invalid_target_name_issues = instant_ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False
        )
        if not any(severity == "ERROR" for severity, _message in invalid_target_name_issues):
            raise AssertionError(
                f"Invalid new option name was not reported: {invalid_target_name_issues}"
            )
        instant_props.variant_name = "smoke-quick"
        instant_props.variant_targets_context_id = "stale-target-context"
        stale_target_issues = instant_ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False
        )
        if not any(severity == "ERROR" for severity, _message in stale_target_issues):
            raise AssertionError(f"Stale target data was not reported: {stale_target_issues}")
        instant_props.variant_targets_context_id = context_id
        instant_props.variant_target = "NEW_GROUP"
        print("[PASS] Material coverage requests and cache invalidation")
        instant_props.export_scope = "CURRENT_COLLECTION"
        if instant_ops.mashup_target_state(bpy.context)[0]:
            raise AssertionError("Current-collection Export Parts incorrectly admitted another Context")
        instant_props.export_scope = "VISIBLE"

        untagged_obj = added_group.copy()
        untagged_obj.data = added_group.data.copy()
        untagged_obj.name = "4.0 Untagged"
        bpy.context.scene.collection.objects.link(untagged_obj)
        selection = instant_ops.mashup_export_selection(bpy.context)
        if selection[3][untagged_obj.as_pointer()][0] != context_id:
            raise AssertionError("Untagged mashup mesh did not inherit the active Context")
        bpy.data.objects.remove(untagged_obj, do_unlink=True)

        original_material_properties = {
            item.as_pointer(): (
                item.get("xiv_material"), item.get("instant_edit_xiv_material"))
            for item in (obj, second, added_group, mashup_obj)
        }
        original_finish_job = instant_ops.finish_job
        instant_ops.finish_job = lambda _job: None
        mashup_properties = bpy.ops.xiv_ie.mashup_destination.get_rna_type().properties
        if mashup_properties["bundle_external_dependencies"].default:
            raise AssertionError("Mashup external dependency bundling did not default off")
        if (
            mashup_properties["destination"].default != "ACTIVE_MOD"
            or mashup_properties["name"].default != "Mashup"
        ):
            raise AssertionError("The Create Mashup dialog did not default to a named group in the active mod")
        format_settings = bpy.context.scene.xiv_ie_settings
        mashup_original_format = format_settings.model_format
        format_settings.model_format = "FBX"
        try:
            mashup_target = instant_ops.perform_mashup_export(
                bpy.context, "ACTIVE_MOD", "Smoke Mashup",
                bundle_external_dependencies=True)
            format_after_mashup = format_settings.model_format
        finally:
            instant_ops.finish_job = original_finish_job
            format_settings.model_format = mashup_original_format
        if format_after_mashup != "FBX":
            raise AssertionError(
                f"Mashup export overwrote the Simple Export format: {format_after_mashup}")
        mashup_model = instant_ops.XIVModel.from_file(mashup_target)
        expected_aliases = {
            "/mt_c0101e0001_top_a.mtrl",
            "/mt_c0101e0001_top_b.mtrl",
            "/mt_c0101e0001_top_c.mtrl",
        }
        if set(mashup_model.materials) != expected_aliases:
            raise AssertionError(
                f"Mashup MDL aliases differ: actual={set(mashup_model.materials)} "
                f"expected={expected_aliases}"
            )
        if mashup_plan_payloads[-1].get("destination") != "active_mod":
            raise AssertionError("Active mashup plan did not include its destination")
        if mashup_plan_payloads[-1].get("bundleExternalDependencies") is not True:
            raise AssertionError("Active mashup plan did not include external dependency bundling")
        if mashup_export_payloads[-1].get("bundleExternalDependencies") is not True:
            raise AssertionError("Active mashup export did not preserve external dependency bundling")
        if mashup_export_payloads[-1].get("estEntries") != []:
            raise AssertionError("Mashup export of untagged meshes did not ask to take back a managed EST entry")
        active_assignments = {}
        incoming_slot = "c"
        for contributor in mashup_plan_payloads[-1]["contributors"]:
            for material_path in contributor["materials"]:
                key = (contributor["contextId"], material_path.casefold())
                alias = planned_aliases.get(key)
                if alias is None:
                    alias = f"/mt_c0101e0001_top_{incoming_slot}.mtrl"
                    incoming_slot = chr(ord(incoming_slot) + 1)
                active_assignments[key] = alias
        for item in (obj, second, added_group, mashup_obj):
            source_material = original_material_properties[item.as_pointer()][0]
            source_context = context_module.context_id_for_object(item)
            expected_alias = active_assignments[(source_context, source_material.casefold())]
            if item.get("xiv_material") != expected_alias or \
                    item.get("instant_edit_xiv_material") != expected_alias or \
                    item.get(instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY) != source_material:
                raise AssertionError("Successful active-mod mashup did not persist aliases and source materials")
        if instant_props.variant_target != "smoke-mashup-option" or \
                instant_props.variant_targets_context_id != context_id:
            raise AssertionError("Active-mod mashup did not select the newly-created Penumbra option")
        importlib.import_module(f"{addon.__name__}.instant_edit.cache").remove_job(
            Path(mashup_target).parent)

        original_mashup_export_result = instant_ops.export_result
        instant_ops.export_result = lambda *_args, **_kwargs: (_ for _ in ()).throw(
            RuntimeError("forced mashup failure"))
        try:
            try:
                instant_ops.perform_mashup_export(bpy.context, "ACTIVE_MOD", "Failed Mashup")
            except RuntimeError as error:
                if str(error) != "forced mashup failure":
                    raise
            else:
                raise AssertionError("Forced mashup export failure did not occur")
        finally:
            instant_ops.export_result = original_mashup_export_result
        for item in (obj, second, added_group, mashup_obj):
            source_material = original_material_properties[item.as_pointer()][0]
            source_context = context_module.context_id_for_object(item)
            expected_alias = active_assignments[(source_context, source_material.casefold())]
            if item.get("xiv_material") != expected_alias or \
                    item.get("instant_edit_xiv_material") != expected_alias or \
                    item.get(instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY) != source_material:
                    raise AssertionError("Failed mashup export did not preserve the prior active-mod assignments")
        variant_target_failure = True
        try:
            instant_ops.perform_mashup_export(bpy.context, "ACTIVE_MOD", "Refresh Warning Mashup")
        finally:
            variant_target_failure = False
        if obj.get("xiv_material") != active_assignments[
                (context_id, original_material_properties[obj.as_pointer()][0].casefold())] or \
                obj.get(instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY) != original_material_properties[
                    obj.as_pointer()][0]:
            raise AssertionError("Failed target refresh did not preserve active-mod mashup assignments")

        # A plugin restart refuses a first mashup's export once: the retry plans again with the parts'
        # own materials, not the aliases the first export gave them.
        for item in (obj, second, added_group, mashup_obj):
            source_material = original_material_properties[item.as_pointer()][0]
            item["xiv_material"] = source_material
            if "instant_edit_xiv_material" in item:
                item["instant_edit_xiv_material"] = source_material
            item.pop(instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY, None)
            item.pop(instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY, None)
        original_send_export = instant_ops._send_plugin_export_to
        export_refusals = [instant_ops.PluginResponseError(
            401, "plugin_instance_mismatch", "export context was rejected")]

        def refuse_mashup_export_once(ref, payload, endpoint, **kwargs):
            if endpoint == "/mashup/export" and export_refusals:
                raise export_refusals.pop()
            return original_send_export(ref, payload, endpoint, **kwargs)

        plans_before = len(mashup_plan_payloads)
        instant_ops._send_plugin_export_to = refuse_mashup_export_once
        try:
            with patch(f"{addon.__name__}.instant_edit.recovery.request_reattach", return_value={}), \
                    patch(f"{addon.__name__}.instant_edit.recovery.apply_reattach", return_value=True):
                instant_ops.perform_mashup_export(bpy.context, "ACTIVE_MOD", "Retried Mashup")
        finally:
            instant_ops._send_plugin_export_to = original_send_export
        retry_plans = mashup_plan_payloads[plans_before:]
        if export_refusals or len(retry_plans) != 2 or \
                retry_plans[0]["contributors"] != retry_plans[1]["contributors"]:
            raise AssertionError(f"Mashup export retry planned with other materials: {retry_plans}")
        for item in (obj, second, added_group, mashup_obj):
            source_material = original_material_properties[item.as_pointer()][0]
            if item.get(instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY) != source_material:
                raise AssertionError("Retried mashup did not keep the parts' source materials")

        def mashup_losing_a_part(destination, name, **options):
            """Run a mashup with one more part, deleted while Penumbra works, as a new send from the game does."""
            gone = added_group.copy()
            gone.data = added_group.data.copy()
            gone.name = "7.0 Gone Part"
            for collection in added_group.users_collection:
                collection.objects.link(gone)
            running, lost = instant_ops.mashup_export_steps(bpy.context, destination, name, **options), False
            while True:
                try:
                    step = next(running)
                except StopIteration as stop:
                    if not lost:
                        raise AssertionError("The mashup sent nothing to lose a part during")
                    return stop.value
                if step.text == "Sending to Penumbra.":
                    bpy.data.objects.remove(gone, do_unlink=True)
                    lost = True

        for item in (obj, second, added_group, mashup_obj):
            item.pop(instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY, None)
        job_folder = Path(mashup_losing_a_part("ACTIVE_MOD", "Lost Part Mashup")).parent
        if job_folder.exists():
            raise AssertionError("A part deleted during the send left the mashup's job folder behind")
        if any(item.get(instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY) != context_id
               for item in (obj, second, added_group, mashup_obj)):
            raise AssertionError("A part deleted during the send kept the other parts from their aliases")
        print("[PASS] A mashup finishes for the parts still there when one is deleted during the send")

        # However a mashup ends without a model in Penumbra, the scene is as it was and its job folder gone.
        scene_tags = ("xiv_material", "instant_edit_xiv_material", instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY,
                      instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY)

        def scene_state():
            return (
                sorted((item.name, item.hide_get(), item.select_get(), tuple(item.get(tag) for tag in scene_tags),
                        tuple((key.name, key.value) for key in item.data.shape_keys.key_blocks)
                        if item.type == "MESH" and item.data.shape_keys else ())
                       for item in bpy.context.view_layer.objects),
                len(bpy.data.objects), len(bpy.data.meshes), len(bpy.data.collections),
                bpy.context.scene.xiv_ie_settings.model_format, instant_props.export_destination,
                instant_props.variant_target)

        original_send_plan = instant_ops._send_plugin_mashup_plan
        original_create_job = instant_ops.create_job
        export_module = importlib.import_module(f"{addon.__name__}.mesh.export")
        recovery_name = f"{addon.__name__}.instant_edit.recovery"

        def refusal(status, code):
            return instant_ops.PluginResponseError(status, code, "refused for the test")

        def ended_mashup(run, *, plans=(), sends=(), reattached=True, write_error=None):
            """Run a mashup whose plan and send requests are answered by ``plans`` and ``sends``: an error to
            raise, or for a plan the slot letter its last alias takes. Returns (what ended it, the requests
            sent, each with its model's materials)."""
            plans, sends, jobs, sent = list(plans), list(sends), [], []

            def plan(*args, **kwargs):
                answer = plans.pop(0) if plans else None
                if isinstance(answer, Exception):
                    raise answer
                result = original_send_plan(*args, **kwargs)
                if answer:
                    result["assignments"][-1]["alias"] = f"/mt_c0101e0001_top_{answer}.mtrl"
                return result

            def send(ref, payload, endpoint, **kwargs):
                if endpoint != "/mashup/export":
                    return original_send_export(ref, payload, endpoint, **kwargs)
                data = Path(payload["filePath"]).read_bytes()
                if (len(data), hashlib.sha256(data).hexdigest()) != (payload["size"], payload["sha256"]):
                    raise AssertionError("A mashup was sent with another model's size or hash")
                sent.append((dict(payload), set(instant_ops.XIVModel.from_file(payload["filePath"]).materials)))
                raise sends.pop(0)

            def job(*args):
                jobs.append(original_create_job(*args))
                return jobs[-1]

            def fail_write(*_args, **_kwargs):
                raise write_error

            before = scene_state()
            write = (patch.object(export_module.ModelExport, "export_scene", fail_write) if write_error is not None
                     else contextlib.nullcontext())
            with patch.object(instant_ops, "_send_plugin_mashup_plan", plan), \
                    patch.object(instant_ops, "_send_plugin_export_to", send), \
                    patch.object(instant_ops, "create_job", job), write, \
                    patch(f"{recovery_name}.request_reattach", return_value={}), \
                    patch(f"{recovery_name}.apply_reattach", return_value=reattached), \
                    patch(f"{recovery_name}.reattach_collection", return_value=reattached):
                ended = run()
            if scene_state() != before:
                raise AssertionError(f"A mashup ended by {ended!r} changed the scene: {before} {scene_state()}")
            if any(folder.exists() for folder in jobs):
                raise AssertionError(f"A mashup ended by {ended!r} left its job folder")
            if plans or sends:
                raise AssertionError(f"A mashup ended by {ended!r} before asking the plugin {plans} {sends}")
            return ended, sent

        def failed_mashup():
            try:
                instant_ops.perform_mashup_export(bpy.context, "ACTIVE_MOD", "Failed Mashup")
            except Exception as error:
                return error
            raise AssertionError("A mashup that should have failed didn't")

        ended, sent = ended_mashup(failed_mashup, plans=[refusal(500, "plan_failed")])
        if getattr(ended, "code", "") != "plan_failed" or sent:
            raise AssertionError(f"A refused plan ended the mashup with {ended!r}")
        ended, sent = ended_mashup(failed_mashup, plans=[refusal(410, "context_expired")], reattached=False)
        if "failed to reconnect the mashup Context" not in str(ended) or sent:
            raise AssertionError(f"A plan without a reconnect ended the mashup with {ended!r}")
        ended, sent = ended_mashup(failed_mashup, write_error=RuntimeError("the disk is full"))
        if str(ended) != "the disk is full" or sent:
            raise AssertionError(f"A failed write ended the mashup with {ended!r}")
        ended, sent = ended_mashup(failed_mashup, sends=[refusal(None, "plugin_connection_failed")])
        if getattr(ended, "code", "") != "plugin_connection_failed" or len(sent) != 1:
            raise AssertionError(f"A lost connection ended the mashup with {ended!r} after {len(sent)} requests")
        # Refused, planned again with the same aliases: the same model goes out again, once.
        ended, sent = ended_mashup(
            failed_mashup, sends=[refusal(410, "context_expired"), refusal(410, "context_expired")])
        if getattr(ended, "status", 0) != 410 or len(sent) != 2 or sent[0][0]["sha256"] != sent[1][0]["sha256"]:
            raise AssertionError(f"A mashup refused twice ended with {ended!r} after {len(sent)} requests")
        # Planned again with another alias: the second request has a model with it.
        ended, sent = ended_mashup(
            failed_mashup, plans=[None, "z"], sends=[refusal(410, "context_expired"), refusal(500, "write_failed")])
        if getattr(ended, "code", "") != "write_failed" or len(sent) != 2 or \
                sent[0][0]["exportId"] != sent[1][0]["exportId"] or \
                "/mt_c0101e0001_top_z.mtrl" in sent[0][1] or "/mt_c0101e0001_top_z.mtrl" not in sent[1][1]:
            raise AssertionError(f"A mashup planned anew ended with {ended!r}, its models with {[m for _p, m in sent]}")
        print("[PASS] A mashup that fails to plan, write, send or reconnect leaves the scene as it was")
        # What Create Mashup sends, with every optional field, are fields the plugin reads.
        message_fields = json.loads(
            (Path(__file__).resolve().parents[2] / "Tests" / "TestSupport" / "context-protocol.json")
            .read_text(encoding="utf-8"))["messages"]

        def require_mashup_fields(payload, *optional):
            unread = set(payload) - set(message_fields["mashupExport"])
            for contributor in payload["contributors"]:
                unread |= set(contributor) - set(message_fields["mashupContributor"])
            if unread or not set(optional) <= set(payload):
                raise AssertionError(f"The mashup message differs from context-protocol.json: {unread} {sorted(payload)}")

        instant_props.create_attribute_groups = True
        try:
            _ended, sent = ended_mashup(failed_mashup, sends=[refusal(500, "write_failed")])
        finally:
            instant_props.create_attribute_groups = False
        require_mashup_fields(sent[0][0], "createAttributeGroups", "attributeTags", "attributeMasks", "estEntries")

        # The plugin may refuse the plan itself: the mashup reconnects every Context and asks again.
        plan_refusals = [instant_ops.PluginResponseError(410, "context_expired", "context expired")]

        def refuse_mashup_plan_once(*args, **kwargs):
            if plan_refusals:
                raise plan_refusals.pop()
            return original_send_plan(*args, **kwargs)

        instant_ops._send_plugin_mashup_plan = refuse_mashup_plan_once
        try:
            with patch(f"{addon.__name__}.instant_edit.recovery.request_reattach", return_value={}) as asked, \
                    patch(f"{addon.__name__}.instant_edit.recovery.apply_reattach", return_value=True):
                instant_ops.perform_mashup_export(bpy.context, "ACTIVE_MOD", "Replanned Mashup")
            if plan_refusals or asked.call_count != 2:
                raise AssertionError(f"A refused mashup plan reconnected {asked.call_count} Contexts, not 2")
        finally:
            instant_ops._send_plugin_mashup_plan = original_send_plan

        # Esc closes the steps where nothing was written yet: the meshes keep their materials, no model is
        # sent and the job folder is gone.
        def stopped_at(text, times=1):
            def run():
                running, seen = instant_ops.mashup_export_steps(bpy.context, "ACTIVE_MOD", "Cancelled Mashup"), 0
                for step in running:
                    while step.wait is not None and not step.wait.done():
                        time.sleep(0.01)
                    if step.wait is not None and step.cancellable == (step.text == "Sending to Penumbra."):
                        raise AssertionError(f"Esc at {step.text!r} would {'' if step.cancellable else 'not '}cancel")
                    seen += step.text == text
                    if seen == times:
                        running.close()
                        return text
                raise AssertionError(f"The mashup never got to {text!r}")
            return run

        for stop, answers, requests in (
                (stopped_at("Planning materials."), {}, 0),
                (stopped_at("Exporting model."), {}, 0),
                (stopped_at("Reconnecting to the plugin."), {"plans": [refusal(410, "context_expired")]}, 0),
                (stopped_at("Planning materials.", 2), {"sends": [refusal(410, "context_expired")]}, 1),
                (stopped_at("Exporting model.", 2),
                 {"plans": [None, "z"], "sends": [refusal(410, "context_expired")]}, 1)):
            ended, sent = ended_mashup(stop, **answers)
            if len(sent) != requests:
                raise AssertionError(f"A mashup stopped at {ended!r} sent {len(sent)} requests, not {requests}")
        print("[PASS] A mashup reconnects for a refused plan and leaves nothing behind when cancelled")
        print("[PASS] Create Mashup eligibility, attribution, aliases, and restoration")

        mashup_obj.hide_set(True)
        if instant_ops.mashup_target_state(bpy.context)[0]:
            raise AssertionError("Hidden second Context did not remove Create Mashup")
        show, enabled, message = instant_ops.save_new_mod_target_state(bpy.context)
        if not show or not enabled or message:
            raise AssertionError(f"Single visible Context did not enable Save to new mod: {message}")
        if bpy.ops.xiv_ie.select_variant_target(
                selection_id=instant_ops.SAVE_NEW_MOD_TARGET) != {"FINISHED"} or \
                instant_props.variant_target != instant_ops.SAVE_NEW_MOD_TARGET:
            raise AssertionError("Save to new mod target could not be selected")
        context_module._set(context_collection, "resource_manifest_version", 0)
        context_module._set(context_collection, "resource_manifest_status", "capture_failed")
        show, enabled, message = instant_ops.save_new_mod_target_state(bpy.context)
        if not show or enabled or not message:
            raise AssertionError("Missing single-context dependency capture did not disable Save to new mod")
        context_module._set(context_collection, "resource_manifest_version", 2)
        context_module._set(context_collection, "resource_manifest_status", "ready")
        bpy.data.objects.remove(mashup_obj, do_unlink=True)
        bpy.data.collections.remove(mashup_collection)
        original_model_import = instant_ops.ModelImport.from_file
        instant_ops.ModelImport.from_file = staticmethod(
            lambda *_args, **_kwargs: (_ for _ in ()).throw(
                AssertionError("mashup output unexpectedly re-imported its model")))
        original_finish_job = instant_ops.finish_job
        instant_ops.finish_job = lambda _job: None
        scope_before_new_mod = instant_props.export_scope
        source_tags = ("xiv_material", "instant_edit_xiv_material",
                       instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY, instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY)
        tags_before_new_mod = {item.as_pointer(): tuple(item.get(name) for name in source_tags)
                               for item in (obj, second, added_group)}
        # A hair rig goes out built fresh, whatever the keep boxes say, in place of the EST entries.
        new_mod_rig = {"race": "c0801", "bones": [], "chains": []}
        build_skeleton_before = instant_props.build_hair_skeleton
        instant_props.build_hair_skeleton = False
        try:
            with patch.object(instant_ops, "hair_skeleton_payload", return_value=(new_mod_rig, "")):
                # One part is deleted during the send: the new mod's Context is still created.
                single_mod_target = mashup_losing_a_part("NEW_MOD", "Smoke Single Mod", allow_single_context=True)
        finally:
            instant_props.build_hair_skeleton = build_skeleton_before
            instant_ops.finish_job = original_finish_job
            instant_ops.ModelImport.from_file = original_model_import
        if mashup_export_payloads[-1].get("hairSkeleton") != new_mod_rig or "estEntries" in mashup_export_payloads[-1]:
            raise AssertionError("Save to new mod did not send the hair rig as built, without EST entries")
        require_mashup_fields(mashup_export_payloads[-1], "hairSkeleton")
        if not mashup_plan_payloads or len(mashup_plan_payloads[-1]["contributors"]) != 1:
            raise AssertionError("Save to new mod did not submit one contributor")
        if mashup_plan_payloads[-1].get("destination") != "new_mod":
            raise AssertionError("Save to new mod plan did not include its destination")
        if mashup_plan_payloads[-1].get("bundleExternalDependencies") is not False:
            raise AssertionError("Save to new mod did not preserve the default external dependency behavior")
        if not mashup_export_payloads or mashup_export_payloads[-1]["destination"] != "new_mod":
            raise AssertionError("Save to new mod did not submit a new-mod export")
        if mashup_export_payloads[-1].get("bundleExternalDependencies") is not False:
            raise AssertionError("Save to new mod unexpectedly enabled external dependency bundling")
        output_ref = context_module.validate_context("smoke-output-context", bpy.context.scene)
        if instant_props.export_destination != "smoke-output-context":
            raise AssertionError("New-mod mashup did not select its output context")
        if instant_props.export_scope != scope_before_new_mod:
            raise AssertionError("New-mod mashup changed Export Parts")
        if output_ref.mesh_objects:
            raise AssertionError("New-mod mashup copied meshes into its output context")
        if not all(item.name in bpy.data.objects for item in (obj, second, added_group)) or any(
                context_module.context_id_for_object(item) != context_id for item in (obj, second, added_group)):
            raise AssertionError("New-mod mashup handoff moved or removed source contributor objects")
        if {item.as_pointer(): tuple(item.get(name) for name in source_tags)
                for item in (obj, second, added_group)} != tags_before_new_mod:
            raise AssertionError("New-mod mashup changed the source meshes' materials")
        mashup_materials = instant_ops._mashup_source_materials((obj, second, added_group), "smoke-output-context")
        for item in (obj, second, added_group):
            source_material = original_material_properties[item.as_pointer()][0]
            if mashup_materials[item] != active_assignments[(context_id, source_material.casefold())]:
                raise AssertionError("An export to the new mod's Context did not use its aliases")
        if instant_ops._mashup_source_materials((obj,), context_id):
            raise AssertionError("The new mod's aliases reached an export to the source Context")
        # A mesh the mashup didn't include has no material in the new mod: readiness names it and the export refuses it.
        source_before = obj.get(instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY)
        materials_before = (obj.get("xiv_material"), obj.get("instant_edit_xiv_material"))
        original_scope_objects = instant_ops.export_objects_for_scope
        obj[instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY] = "/mt_c0101e0001_top_z.mtrl"
        try:
            try:
                instant_ops._mashup_source_materials((obj, second), "smoke-output-context")
            except ValueError as error:
                if obj.name not in str(error) or second.name in str(error):
                    raise AssertionError(f"The unaliased-mesh refusal named the wrong meshes: {error}")
            else:
                raise AssertionError("An export to the new mod's Context took a mesh without an alias")
            if (obj.get("xiv_material"), obj.get("instant_edit_xiv_material")) != materials_before:
                raise AssertionError("A refused new-mod export changed a mesh's material")
            instant_ops.export_objects_for_scope = lambda _ref, _scope: [obj, second]
            alias_issues = [message for severity, message in instant_ops.export_target_issues(
                bpy.context, output_ref, material_coverage_warning=False) if severity == "ERROR"]
            if not any(message.startswith(instant_ops.MASHUP_MISSING_ALIAS) and obj.name in message
                       and second.name not in message for message in alias_issues):
                raise AssertionError(f"Readiness did not name the mesh without an alias: {alias_issues}")
        finally:
            instant_ops.export_objects_for_scope = original_scope_objects
            if source_before is None:
                del obj[instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY]
            else:
                obj[instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY] = source_before
        instant_ops.export_objects_for_scope = lambda _ref, _scope: [obj, second]
        try:
            if any(message.startswith(instant_ops.MASHUP_MISSING_ALIAS) for _severity, message in instant_ops.export_target_issues(
                    bpy.context, output_ref, material_coverage_warning=False)):
                raise AssertionError("Readiness flagged meshes the new mod's Context has aliases for")
        finally:
            instant_ops.export_objects_for_scope = original_scope_objects
        # Quick Export to the new mod's Context writes the meshes with its aliases and puts theirs back.
        alias_writes = []
        original_alias_export_result = instant_ops.export_result

        def capture_alias_export(path, file_format, export_objects=None, materials=None):
            alias_writes.append({item.name: materials[item] for item in export_objects or ()})
            return original_alias_export_result(
                path, file_format, export_objects=export_objects, materials=materials)

        target_before_alias_export = instant_props.variant_target
        payloads_before = len(export_payloads)
        instant_ops.export_result = capture_alias_export
        instant_props.variant_target = instant_ops.IN_PLACE_TARGET
        try:
            instant_ops.perform_instant_export(bpy.context)
        finally:
            instant_ops.export_result = original_alias_export_result
            instant_props.variant_target = target_before_alias_export
        expected_alias_writes = {
            item.name: active_assignments[(context_id, original_material_properties[item.as_pointer()][0].casefold())]
            for item in (obj, second, added_group)}
        if alias_writes != [expected_alias_writes]:
            raise AssertionError(f"Quick Export to the new mod's Context wrote other materials: {alias_writes}")
        if [payload.get("contextId") for payload in export_payloads[payloads_before:]] != ["smoke-output-context"]:
            raise AssertionError("Quick Export to the new mod's Context did not send to that Context")
        if {item.as_pointer(): tuple(item.get(name) for name in source_tags)
                for item in (obj, second, added_group)} != tags_before_new_mod:
            raise AssertionError("Quick Export to the new mod's Context left its aliases on the meshes")
        print("[PASS] Quick Export to a new mod's mashup Context writes the meshes with its aliases")

        # New Group on the new mod's Context: a part from another Context joins the mashup as a new
        # option group, and the Context keeps its aliases and adds the new part's.
        extra_context_id = "smoke-extra-context"
        extra_collection = context_module.create_collection(bpy.context.scene, {
            "context_id": extra_context_id,
            "schema": context_module.SCHEMA,
            "version": context_module.VERSION,
            "plugin_instance_id": "smoke-plugin",
            "capability": "smoke-extra-capability",
            "source_game_path": "chara/equipment/e0003/model/c0101e0003_top.mdl",
            "managed_destination": "C:/Penumbra/ExtraSmoke",
            "target_file_path": "C:/Penumbra/ExtraSmoke/model.mdl",
            "source_mod_directory": "ExtraSmokeMod",
            "source_mod_name": "Extra Smoke Mod",
            "backup_target_id": "d" * 64,
            "backup_directory": "C:/Cache/Backups/" + "d" * 64,
            "resource_manifest_version": 2,
            "resource_manifest_status": "ready",
            "callback_port": 42428,
        })
        extra_material = "/mt_c0101e0003_top_a.mtrl"
        extra_part = added_group.copy()
        extra_part.data = added_group.data.copy()
        extra_part.name = "4.0 Extra Part"
        extra_collection.objects.link(extra_part)
        context_module.tag_object(extra_part, {
            **imported_metadata,
            "context_id": extra_context_id,
            "xiv_material": extra_material,
            "mesh_index": 4,
        })
        for name in (instant_ops.MASHUP_SOURCE_MATERIAL_PROPERTY, instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY):
            extra_part.pop(name, None)
        output_collection = output_ref.collection
        aliases_before = context_module._value(output_collection, context_module.MASHUP_ALIASES_FIELD, "")
        manifest_before = (context_module._value(output_collection, "resource_manifest_version"),
                           context_module._value(output_collection, "resource_manifest_status"))
        context_module._set(output_collection, "resource_manifest_version", 2)
        context_module._set(output_collection, "resource_manifest_status", "ready")
        scope_before_alias_mashup = instant_props.export_scope
        target_before_alias_mashup = instant_props.variant_target
        instant_props.export_destination = "smoke-output-context"
        instant_props.export_scope = "VISIBLE"
        try:
            show, enabled, message = instant_ops.mashup_target_state(bpy.context)
            if not show or not enabled or message:
                raise AssertionError(f"Create Mashup wasn't offered on a new mod's Context with a new part: {message}")
            extra_part.hide_set(True)
            if instant_ops.mashup_target_state(bpy.context)[0]:
                raise AssertionError("Create Mashup was offered on a new mod's Context without a new part")
            extra_part.hide_set(False)
            current_ref = context_module.validate_context("smoke-output-context", bpy.context.scene)
            instant_props.variant_target = "NEW_GROUP"
            if not any(message.startswith(instant_ops.MASHUP_MISSING_ALIAS) and extra_part.name in message
                       for _severity, message in instant_ops.export_target_issues(
                           bpy.context, current_ref, material_coverage_warning=False)):
                raise AssertionError("Quick Export to a new mod's Context took a part it has no alias for")
            instant_props.variant_target = instant_ops.MASHUP_TARGET
            if any(message.startswith(instant_ops.MASHUP_MISSING_ALIAS) for _severity, message in
                   instant_ops.export_target_issues(bpy.context, current_ref, material_coverage_warning=False)):
                raise AssertionError("Create Mashup readiness refused the part it adds to a new mod's Context")
            instant_props.variant_target = target_before_alias_mashup
            # Export Parts' Context Collection on the new mod's Context means the meshes it has aliases for.
            if set(instant_ops.export_objects_for_scope(current_ref, "CURRENT_COLLECTION")) != {obj, second, added_group}:
                raise AssertionError("Context Collection on a new mod's Context wasn't its aliased meshes")

            plans_before = len(mashup_plan_payloads)
            exports_before = len(mashup_export_payloads)
            instant_ops.perform_mashup_export(bpy.context, "ACTIVE_MOD", "Smoke Alias Group")
            plan = mashup_plan_payloads[plans_before]
            contributors = {item["contextId"]: item["materials"] for item in plan["contributors"]}
            kept = json.loads(aliases_before)
            if plan["contextId"] != "smoke-output-context" or plan["destination"] != "active_mod" or \
                    sorted(contributors) != sorted(["smoke-output-context", extra_context_id]) or \
                    {item.casefold() for item in contributors["smoke-output-context"]} != \
                    {alias.casefold() for alias in kept.values()} or contributors[extra_context_id] != [extra_material]:
                raise AssertionError(f"New Group on a new mod's Context planned the wrong contributors: {plan}")
            if len(mashup_export_payloads) != exports_before + 1 or \
                    mashup_export_payloads[-1]["destination"] != "active_mod":
                raise AssertionError("New Group on a new mod's Context didn't export into its mod")
            stored = json.loads(context_module._value(output_collection, context_module.MASHUP_ALIASES_FIELD, ""))
            added = {key: value for key, value in stored.items() if key not in kept}
            if any(stored[key] != value for key, value in kept.items()) or not added or \
                    not all(key.startswith(extra_context_id + "|") for key in added):
                raise AssertionError(f"New Group on a new mod's Context didn't keep its aliases and add the new part's: {stored}")
            if {item.as_pointer(): tuple(item.get(name) for name in source_tags)
                    for item in (obj, second, added_group)} != tags_before_new_mod or \
                    instant_ops.MASHUP_ALIAS_CONTEXT_PROPERTY in extra_part or \
                    extra_part.get("xiv_material") != extra_material:
                raise AssertionError("New Group on a new mod's Context changed the meshes' materials")
            if instant_ops._mashup_source_materials((extra_part,), "smoke-output-context")[extra_part] != \
                    next(iter(added.values())):
                raise AssertionError("An export to the new mod's Context didn't give the new part its alias")
            if set(instant_ops.export_objects_for_scope(current_ref, "CURRENT_COLLECTION")) != \
                    {obj, second, added_group, extra_part}:
                raise AssertionError("Context Collection on a new mod's Context left out the part New Group added")
        finally:
            instant_props.variant_target = target_before_alias_mashup
            instant_props.export_scope = scope_before_alias_mashup
            for name, value in ((context_module.MASHUP_ALIASES_FIELD, aliases_before),
                                ("resource_manifest_version", manifest_before[0]),
                                ("resource_manifest_status", manifest_before[1])):
                context_module._set(output_collection, name, value)
            bpy.data.objects.remove(extra_part, do_unlink=True)
            bpy.data.collections.remove(extra_collection)
        print("[PASS] New Group on a new mod's mashup Context adds a part and keeps its aliases")
        importlib.import_module(f"{addon.__name__}.instant_edit.cache").remove_job(
            Path(single_mod_target).parent)
        output_ref.collection.hide_viewport = True
        instant_props.export_scope = original_scope_for_mashup
        instant_props.export_destination = context_id

        scope_capture = []
        original_simple_export_result = operators.export_result
        mannequin_mesh = bpy.data.meshes.new("SmokeMannequinData")
        mannequin_mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        mannequin = bpy.data.objects.new("Mannequin", mannequin_mesh)
        bpy.context.collection.objects.link(mannequin)
        # Exports refuse meshes without bone weights, so weight it like the model.
        mannequin_rig = importlib.import_module(f"{addon.__name__}.mesh.export").armature_for_object(obj)
        mannequin.parent = mannequin_rig
        mannequin.vertex_groups.new(name=mannequin_rig.data.bones[0].name).add([0, 1, 2], 1.0, "REPLACE")

        def capture_simple_export(_path, _format, export_objects=None):
            scope_capture.append(tuple(export_objects or ()))

        settings = bpy.context.scene.xiv_ie_settings
        original_model_format = settings.model_format
        original_export_scope = instant_props.export_scope
        operators.export_result = capture_simple_export
        try:
            with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-scope-") as scope_dir:
                settings.export_directory = scope_dir
                settings.export_name = "scope"
                settings.model_format = "FBX"

                instant_props.export_scope = "VISIBLE"
                if bpy.ops.xiv_ie.simple_export() != {"FINISHED"} or set(scope_capture[-1]) != set(operators.visible_meshobj()):
                    raise AssertionError("Simple Export All Visible did not use every visible mesh")

                instant_props.export_scope = "VISIBLE_NO_MANNEQUIN"
                instant_props.export_excluded_mesh = mannequin
                if bpy.ops.xiv_ie.simple_export() != {"FINISHED"} or mannequin in scope_capture[-1]:
                    raise AssertionError("Simple Export did not exclude the explicitly selected mesh")

                instant_props.export_scope = "VISIBLE"
                if bpy.ops.xiv_ie.simple_export() != {"FINISHED"} or mannequin not in scope_capture[-1]:
                    raise AssertionError("Simple Export incorrectly applied the exclusion outside All except...")

                instant_props.export_scope = "VISIBLE_NO_MANNEQUIN"
                instant_props.export_excluded_mesh = None
                if bpy.ops.xiv_ie.simple_export() != {"FINISHED"} or mannequin not in scope_capture[-1]:
                    raise AssertionError("Simple Export retained the removed Mannequin name fallback")

                instant_props.export_scope = "CURRENT_COLLECTION"
                if bpy.ops.xiv_ie.simple_export() != {"FINISHED"} or scope_capture[-1] != (obj,):
                    raise AssertionError("Simple Export XIV Instant Edit Collection ignored the selected Context")

                # Racially scaled meshes are previews, but Simple Export still writes them (after a warning).
                scaling_property = importlib.import_module(f"{addon.__name__}.instant_edit.racial_scaling").PROPERTY
                obj[scaling_property] = "c0201 to c0801"
                try:
                    if bpy.ops.xiv_ie.simple_export() != {"FINISHED"} or scope_capture[-1] != (obj,):
                        raise AssertionError("Simple Export refused a racially scaled mesh")
                finally:
                    del obj[scaling_property]
                print("[PASS] Simple Export still writes racially scaled meshes")
        finally:
            operators.export_result = original_simple_export_result
            settings.model_format = original_model_format
            instant_props.export_scope = original_export_scope
            instant_props.export_excluded_mesh = initial_excluded_mesh
            bpy.data.objects.remove(mannequin, do_unlink=True)
        print("[PASS] Simple Export honors every Export Parts mode and requires Context for its collection")

        assert_simple_import_folder(addon)
        assert_simple_import_shares_armatures()
        assert_import_files_endpoint(addon)

        cache_module = importlib.import_module(f"{addon.__name__}.instant_edit.cache")
        original_auto_cleanup = cache_module.automatic_cleanup_enabled()
        cache_module.configure_cache(cache_module.cache_root().parent, False)
        armature.data.pose_position = "POSE"
        pose_bone = armature.pose.bones["root"]
        pose_bone.rotation_mode = "XYZ"
        pose_bone.rotation_euler = (0.2, -0.1, 0.3)
        original_pose = pose_bone.matrix_basis.copy()
        armature.scale = (2.0, 2.0, 2.0)
        obj.scale = (0.5, 0.75, 1.25)
        second.scale = (1.25, 0.75, 0.5)
        added_group.scale = (0.8, 1.1, 1.4)
        original_armature_scale = armature.scale.copy()
        original_mesh_scales = {
            mesh_obj: mesh_obj.scale.copy()
            for mesh_obj in (obj, second, added_group)
        }
        if obj.data.shape_keys is None:
            obj.shape_key_add(name="Basis")
        smoke_shape = obj.shape_key_add(name="shp_smoke")
        smoke_shape.data[0].co.z += 0.25
        smoke_shape.value = 0.65
        expected_shape_delta = tuple(
            smoke_shape.data[0].co[index] - obj.data.shape_keys.key_blocks[0].data[0].co[index]
            for index in range(3)
        )
        if export_module.armature_for_object(obj) is not armature:
            raise AssertionError("Smoke mesh is not associated with the expected armature")
        modifier_armature = armature.copy()
        modifier_armature.data = armature.data.copy()
        modifier_armature.name = "ModifierOnlySkeleton"
        bpy.context.collection.objects.link(modifier_armature)
        modifier_mesh = obj.copy()
        modifier_mesh.data = obj.data.copy()
        modifier_mesh.name = "2.0 Modifier Armature"
        modifier_mesh.parent = None
        for copied_modifier in modifier_mesh.modifiers:
            if copied_modifier.type == "ARMATURE":
                copied_modifier.object = modifier_armature
        bpy.context.collection.objects.link(modifier_mesh)
        if export_module.armature_for_object(modifier_mesh) is not modifier_armature:
            raise AssertionError("Modifier-only mesh did not resolve its first valid armature")
        with export_module._clean_export_state(
            [obj, modifier_mesh], reset_scaling=True
        ):
            if armature.data.pose_position != "REST" or \
                    modifier_armature.data.pose_position != "REST":
                raise AssertionError("Multiple resolved armatures were not both put in rest pose")
        bpy.data.objects.remove(modifier_mesh, do_unlink=True)
        bpy.data.objects.remove(modifier_armature, do_unlink=True)
        with export_module._clean_export_state([obj, second, added_group]):
            if tuple(armature.scale) != tuple(original_armature_scale):
                raise AssertionError("Export guard reset scale while the option was disabled")
            if armature.data.pose_position != "REST":
                raise AssertionError("Export guard did not enforce rest pose with scale reset disabled")
        with export_module._clean_export_state(
            [obj, second, added_group], reset_scaling=True
        ):
            if tuple(armature.scale) != (1.0, 1.0, 1.0):
                raise AssertionError(f"Export guard did not neutralize armature scale: {tuple(armature.scale)}")
        try:
            with export_module._clean_export_state(
                [obj, second, added_group], reset_scaling=True
            ):
                raise RuntimeError("forced export-state failure")
        except RuntimeError as error:
            if str(error) != "forced export-state failure":
                raise
        if tuple(armature.scale) != (2.0, 2.0, 2.0):
            raise AssertionError(f"Export guard did not restore direct state: {tuple(armature.scale)}")
        if any(
            abs(actual - expected) > 1e-5
            for actual_row, expected_row in zip(pose_bone.matrix_basis, original_pose)
            for actual, expected in zip(actual_row, expected_row)
        ):
            raise AssertionError(
                f"Export guard did not restore direct pose state: "
                f"actual={tuple(tuple(row) for row in pose_bone.matrix_basis)} "
                f"expected={tuple(tuple(row) for row in original_pose)}"
            )
        bpy.context.scene.xiv_ie_settings.reset_scaling_on_export = True
        # Racially scaled meshes are shaped for their race: Quick Export refuses to write them into the
        # c0101 model they came from and offers that race's own model instead.
        scaling_property = importlib.import_module(f"{addon.__name__}.instant_edit.racial_scaling").PROPERTY
        obj[scaling_property] = "c0101 to c0801"
        payloads_before = len(export_payloads)
        try:
            scaled_issues = instant_ops.export_target_issues(bpy.context, ref, material_coverage_warning=False)
            if not any(severity == "ERROR" and obj.name in message for severity, message in scaled_issues):
                raise AssertionError(f"Export readiness did not report the racially scaled mesh: {scaled_issues}")
            try:
                instant_ops.perform_instant_export(bpy.context)
            except ValueError:
                pass
            else:
                raise AssertionError("Quick Export wrote a racially scaled mesh into another race's model")
            if len(export_payloads) != payloads_before:
                raise AssertionError("Quick Export sent a racially scaled mesh to the plugin")
            print("[PASS] Quick Export refuses racially scaled meshes for another race's model and readiness reports them")

            instant_props.variant_target = instant_ops.RACE_TARGET
            shown, race, problem = instant_ops.race_target_state(bpy.context, ref)
            if not shown or race != 801 or second.name not in problem:
                raise AssertionError(f"Save as c0801 Model took unscaled meshes: {(shown, race, problem)}")
            for tagged in (second, added_group):
                tagged[scaling_property] = "c0101 to c0801"
            shown, race, problem = instant_ops.race_target_state(bpy.context, ref)
            race_issues = instant_ops.export_target_issues(bpy.context, ref, material_coverage_warning=False)
            if (shown, race, problem) != (True, 801, "") or any("c0801" in message for _severity, message in race_issues):
                raise AssertionError(f"Save as c0801 Model was not offered: {(shown, race, problem)} {race_issues}")
            instant_ops.perform_instant_export(bpy.context)
            race_payload = race_payloads[-1] if race_payloads else {}
            if (race_payload.get("schema") != "instant-edit.export-race" or race_payload.get("version") != 1 or
                    race_payload.get("race") != "c0801" or race_payload.get("contextId") != ref.context_id or
                    "newModName" in race_payload or "variantTarget" in race_payload or
                    len(export_payloads) != payloads_before):
                raise AssertionError(f"Save as c0801 Model did not send a race export: {race_payload}")
        finally:
            instant_props.variant_target = "NEW_GROUP"
            for tagged in (obj, second, added_group):
                tagged.pop(scaling_property, None)
        print("[PASS] Save as c0801 Model sends the scaled meshes as the race's own model")

        # A plugin restart refuses the saved scene's export once; Quick Export reattaches on its
        # worker thread and sends again with the plugin's new instance id.
        context_module._set(context_collection, "import_id", "smoke-import")
        reattached_context = {
            field.wire: context_module._value(context_collection, field.name, field.default)
            for field in context_module.CONTEXT_FIELDS
        }
        reattached_context["pluginInstanceId"] = "smoke-plugin-restarted"
        export_instance_mismatch = 1
        payloads_before = len(export_payloads)
        try:
            instant_ops.perform_instant_export(bpy.context)
            sent = [payload["pluginInstanceId"] for payload in export_payloads[payloads_before:]]
            if sent != ["smoke-plugin", "smoke-plugin-restarted"]:
                raise AssertionError(f"Quick Export did not resend after reattaching: {sent}")
            if [(request["contextId"], on_main) for request, on_main in reattach_requests] != [(context_id, False)]:
                raise AssertionError(f"Quick Export reattached on Blender's main thread: {reattach_requests}")
            if context_module._value(context_collection, "plugin_instance_id") != "smoke-plugin-restarted":
                raise AssertionError("The reattached context was not stored on the collection")
        finally:
            export_instance_mismatch = 0
            context_module._set(context_collection, "plugin_instance_id", "smoke-plugin")
            context_module._remove_metadata(context_collection, ("import_id",))
        print("[PASS] Quick Export reattaches a restarted plugin's context off the main thread and resends")

        # Ctrl+Z past a game model's first export puts back that it needs a new mod, while the plugin knows
        # the mod: Quick Export reattaches once and sends again into that mod, without the name.
        context_module._set(context_collection, "import_id", "smoke-import")
        context_module._set(context_collection, "source_kind", "game")
        reattached_context = {
            field.wire: context_module._value(context_collection, field.name, field.default)
            for field in context_module.CONTEXT_FIELDS
        }
        after_export = {field.name: context_module._value(context_collection, field.name, field.default)
                        for field in context_module.CONTEXT_FIELDS}
        cleared_fields = ("managed_destination", "target_file_path", "source_mod_directory", "source_mod_name",
                          "source_mod_stable_id", "source_mod_root_path", "target_relative_path")
        reattach_requests.clear()

        def undo_first_export():
            context_module._set(context_collection, "destination_state", "new_mod_required")
            for field in cleared_fields:
                context_module._set(context_collection, field, "")

        try:
            for race, payloads in ((False, export_payloads), (True, race_payloads)):
                undo_first_export()
                if race:
                    instant_props.variant_target = instant_ops.RACE_TARGET
                    for tagged in (obj, second, added_group):
                        tagged[scaling_property] = "c0101 to c0801"
                unexpected_name = 1
                sent_before = len(payloads)
                instant_ops.perform_instant_export(bpy.context, new_mod_name="Smoke Undone Mod")
                sent = payloads[sent_before:]
                if [payload.get("newModName") for payload in sent] != ["Smoke Undone Mod", None] or \
                        sent[1].get("setupInPenumbra", False) or len(reattach_requests) != 1 + race:
                    raise AssertionError(f"An export after an undone first export did not resend without the mod name: {sent}")
                if context_module._value(context_collection, "destination_state") != "ready":
                    raise AssertionError("The undone first export was not taken back in")
            instant_props.variant_target = "NEW_GROUP"
            for tagged in (obj, second, added_group):
                tagged.pop(scaling_property, None)

            undo_first_export()
            unexpected_name = 5
            sent_before = len(export_payloads)
            try:
                instant_ops.perform_instant_export(bpy.context, new_mod_name="Smoke Undone Mod")
            except instant_ops.PluginResponseError as error:
                if error.code != "unexpected_new_mod_name" or len(export_payloads) - sent_before != 2:
                    raise AssertionError(f"A second refusal was not the end: {error} {len(export_payloads) - sent_before}")
            else:
                raise AssertionError("An export refused twice went through")
        finally:
            unexpected_name = 0
            instant_props.variant_target = "NEW_GROUP"
            for tagged in (obj, second, added_group):
                tagged.pop(scaling_property, None)
            for field, value in after_export.items():
                context_module._set(context_collection, field, value)
            context_module._set(context_collection, "source_kind", "mod")
            context_module._remove_metadata(context_collection, ("import_id",))
        print("[PASS] An export after an undone first export reattaches once and goes into the mod that export made")
        # A mesh added without an armature exports with the Context's, its own transforms applied.
        unrigged = second.copy()
        unrigged.data = second.data.copy()
        unrigged.name = "0.2 Smoke Unrigged"
        unrigged.parent = None
        unrigged.modifiers.clear()
        bpy.context.collection.objects.link(unrigged)
        unrigged.location = (0.2, -0.1, 0.3)
        unrigged.rotation_euler = (0.1, 0.2, -0.3)
        unrigged.scale = (1.3, 0.9, 1.1)
        bpy.context.view_layer.update()
        unrigged_world = [unrigged.matrix_world @ vertex.co for vertex in unrigged.data.vertices]
        unrigged_issues = instant_ops.export_target_issues(bpy.context, ref, material_coverage_warning=False)
        if any(severity == "ERROR" and unrigged.name in message for severity, message in unrigged_issues):
            raise AssertionError(f"Readiness refused a mesh export gives the Context's armature: {unrigged_issues}")
        payloads_before = len(export_payloads)
        try:
            instant_ops.perform_instant_export(bpy.context)
            if len(export_payloads) != payloads_before + 1:
                raise AssertionError("Quick Export did not send the model with the unrigged mesh")
            if [(modifier.type, modifier.object) for modifier in unrigged.modifiers] != [("ARMATURE", armature)]:
                raise AssertionError(f"The unrigged mesh did not get the Context's armature: {list(unrigged.modifiers)}")
            if tuple(unrigged.scale) != (1.0, 1.0, 1.0) or tuple(unrigged.location) != (0.0, 0.0, 0.0) or any(
                    (unrigged.matrix_world @ vertex.co - point).length > 1e-5
                    for vertex, point in zip(unrigged.data.vertices, unrigged_world)):
                raise AssertionError("Quick Export did not apply the unrigged mesh's transforms in place")
        finally:
            bpy.data.objects.remove(unrigged, do_unlink=True)
        print("[PASS] Quick Export gives a mesh without an armature the Context's and applies its transforms")
        # Magic Fit's Customize+ preview: the mesh follows a marked copy of its armature instead,
        # whose constraints hold at rest pose too, so the export would write the template's shape.
        preview_rig = bpy.data.objects.new("C+ SmokeSkeleton", armature.data.copy())
        bpy.context.collection.objects.link(preview_rig)
        preview_rig.parent = armature
        preview_rig["mf_cplus"] = "{}"
        followed = next(modifier for modifier in second.modifiers if modifier.type == "ARMATURE")
        followed.show_viewport = False
        preview = second.modifiers.new("C+ Armature", "ARMATURE")
        preview.object = preview_rig
        bpy.context.view_layer.update()
        customize_plus = importlib.import_module(f"{addon.__name__}.mesh.objects").customize_plus_refusal([second])
        if armature.name not in customize_plus:
            raise AssertionError(f"The Customize+ refusal does not name the armature: {customize_plus!r}")
        payloads_before = len(export_payloads)
        original_location = second.location.copy()
        try:
            issues = instant_ops.export_target_issues(bpy.context, ref, material_coverage_warning=False)
            if ("ERROR", customize_plus) not in issues:
                raise AssertionError(f"Readiness did not list the Customize+ preview: {issues}")
            second.location.x += 0.25
            with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-cplus-") as preview_dir:
                settings.export_directory = preview_dir
                settings.export_name = "preview"
                for label, attempt in (("Quick Export", lambda: instant_ops.perform_instant_export(bpy.context)),
                                       ("Simple Export", bpy.ops.xiv_ie.simple_export)):
                    try:
                        attempt()
                    except (ValueError, RuntimeError) as error:
                        if customize_plus not in str(error):
                            raise AssertionError(f"{label} failed for another reason: {error}") from error
                    else:
                        raise AssertionError(f"{label} wrote the Customize+ preview's shape")
                if list(Path(preview_dir).iterdir()) or len(export_payloads) != payloads_before:
                    raise AssertionError("A refused export still wrote or sent a model")
            if second.location == original_location:
                raise AssertionError("A refused export applied the mesh's transforms")
            # Turned off: the copy is gone and the rig stays, hidden, for the next time.
            second.modifiers.remove(preview)
            followed.show_viewport = True
            issues = instant_ops.export_target_issues(bpy.context, ref, material_coverage_warning=False)
            if ("ERROR", customize_plus) in issues:
                raise AssertionError(f"Readiness refused a Customize+ preview that is off: {issues}")
        finally:
            if "C+ Armature" in second.modifiers:
                second.modifiers.remove(second.modifiers["C+ Armature"])
            followed.show_viewport = True
            second.location = original_location
            preview_data = preview_rig.data
            bpy.data.objects.remove(preview_rig, do_unlink=True)
            bpy.data.armatures.remove(preview_data)
            bpy.context.view_layer.update()
        print("[PASS] Exports refuse meshes showing Magic Fit's Customize+ preview and name the armature")
        # Magic Fit's Hair Weights tags: every part agrees on one hair skeleton.
        for tagged in (obj, second, added_group):
            tagged["xiv_est_hair"] = 160
            tagged["xiv_est_race"] = "c0101"
        tagged_issues = instant_ops.export_target_issues(bpy.context, ref, material_coverage_warning=False)
        if not any(severity == "WARNING" and (severity, message) not in issues for severity, message in tagged_issues):
            raise AssertionError(f"A hair skeleton tag on a gear model was not warned about: {tagged_issues}")
        quick_format_settings = bpy.context.scene.xiv_ie_settings
        quick_original_format = quick_format_settings.model_format
        quick_format_settings.model_format = "GLTF"
        try:
            quick_target = instant_ops.perform_instant_export(bpy.context)
            format_after_quick_export = quick_format_settings.model_format
        finally:
            instant_ops.reset_material_coverage_state()
            plugin_http.urlopen = original_urlopen
            bpy.context.scene.xiv_ie_settings.reset_scaling_on_export = False
            for tagged in (obj, second, added_group):
                tagged.pop("xiv_est_hair", None)
                tagged.pop("xiv_est_race", None)
            quick_format_settings.model_format = quick_original_format
        if export_payloads[-1].get("estEntries") != [{"slot": "Hair", "entry": 160, "race": "c0101"}]:
            raise AssertionError(f"Quick Export did not send the meshes' hair EST entry: {export_payloads[-1]}")
        print("[PASS] Quick Export sends the hair EST entry of Magic Fit's tags and warns when the model is not hair")
        if format_after_quick_export != "GLTF":
            raise AssertionError(
                f"Quick Export overwrote the Simple Export format: {format_after_quick_export}")

        if tuple(armature.scale) != tuple(original_armature_scale):
            raise AssertionError(
                f"Quick Export did not restore armature scale: "
                f"actual={tuple(armature.scale)} expected={tuple(original_armature_scale)}"
            )
        # Quick Export applies the meshes' own transforms: their scale is in their vertices now.
        if any(tuple(mesh_obj.scale) != (1.0, 1.0, 1.0) for mesh_obj in original_mesh_scales):
            raise AssertionError("Quick Export did not apply the mesh scales")
        expected_shape_delta = tuple(
            delta * scale for delta, scale in zip(expected_shape_delta, original_mesh_scales[obj]))
        if armature.data.pose_position != "POSE" or any(
            abs(actual - expected) > 1e-5
            for actual_row, expected_row in zip(pose_bone.matrix_basis, original_pose)
            for actual, expected in zip(actual_row, expected_row)
        ):
            raise AssertionError("Quick Export did not restore armature pose")
        if abs(smoke_shape.value - 0.65) > 1e-6:
            raise AssertionError(f"Quick Export did not restore shape-key value: {smoke_shape.value}")
        print("[PASS] Quick Export temporarily resets and restores pose, armature scale, and shape keys; applies mesh scale")

        model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
        quick_model = model_module.XIVModel.from_file(quick_target)
        exported_shapes = {shape.name for shape in quick_model.shapes}
        if "shp_smoke" not in exported_shapes or quick_model.mesh_header.shape_value_count == 0:
            raise AssertionError("Quick Export did not serialize the shape key")
        importer_module = importlib.import_module(f"{addon.__name__}.io.model.importer")
        roundtrip_objects = []
        importer_module.ModelImport.from_file(
            str(quick_target),
            "shape-roundtrip",
            select_objects=False,
            created_objects=roundtrip_objects,
        )
        roundtrip_shape = next(
            (
                obj.data.shape_keys.key_blocks.get("shp_smoke")
                for obj in roundtrip_objects
                if obj.data.shape_keys and obj.data.shape_keys.key_blocks.get("shp_smoke")
            ),
            None,
        )
        if roundtrip_shape is None:
            raise AssertionError("Quick Export shape key was not reconstructed on import")
        if abs(roundtrip_shape.value) > 1e-6:
            raise AssertionError(f"Reimported shape key was not initialized to zero: {roundtrip_shape.value}")
        roundtrip_basis = roundtrip_shape.relative_key.data[0].co
        roundtrip_delta = tuple(roundtrip_shape.data[0].co[index] - roundtrip_basis[index] for index in range(3))
        if any(abs(actual - expected) > 1e-5 for actual, expected in zip(roundtrip_delta, expected_shape_delta)):
            raise AssertionError(
                f"Shape-key delta changed during export/import: actual={roundtrip_delta} expected={expected_shape_delta}"
            )
        for roundtrip_obj in roundtrip_objects:
            bpy.data.objects.remove(roundtrip_obj, do_unlink=True)
        print("[PASS] Quick Export round-trips shape-key geometry")
        # The same model twice: the second import's names are taken.
        with mesh_ids_at_end(addon):
            id_reader = importlib.import_module(f"{addon.__name__}.instant_edit.context")
            imports = [importer_module.ModelImport.from_file(str(quick_target), "ids-at-end", select_objects=False)
                       for _ in range(2)]
            for imported in imports:
                infos = [id_reader.mesh_name_info(item) for item in imported]
                if any(info.prefix for info in infos):
                    raise AssertionError(f"Imported names keep the IDs in front: {[item.name for item in imported]}")
                if [(info.mesh_group, info.mesh_part) for info in infos] != [
                        (item["mesh_index"], item["submesh_index"]) for item in imported]:
                    raise AssertionError(f"Imported names lost their IDs: {[item.name for item in imported]}")
            for item in [item for imported in imports for item in imported]:
                bpy.data.objects.remove(item, do_unlink=True)
        print("[PASS] Mesh IDs at End keeps the IDs of a model imported twice")
        if quick_model.lods[0].mesh_count != 2:
            raise AssertionError("Quick Export did not include the added mesh group")
        if [mesh.submesh_count for mesh in quick_model.meshes[:2]] != [2, 1]:
            raise AssertionError("Quick Export did not include the added mesh parts")
        expected_quick_materials = {
            item.get("xiv_material") for item in (obj, second, added_group)
        }
        if not expected_quick_materials.issubset(set(quick_model.materials)):
            raise AssertionError("Quick Export did not include every exported material")
        print("[PASS] Actual Quick Export contains all visible parts, groups, and materials")
        cache_module.remove_job(Path(quick_target).parent)
        cache_module.configure_cache(cache_module.cache_root().parent, original_auto_cleanup)

        original_export_scene = export_module.ModelExport.__dict__["export_scene"]
        def fail_after_scene_preparation(_cls, *_args, **_kwargs):
            raise RuntimeError("forced exporter failure")
        export_module.ModelExport.export_scene = classmethod(fail_after_scene_preparation)
        try:
            with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-failure-") as failure_dir:
                try:
                    export_module.export_result(
                        Path(failure_dir) / "forced_failure",
                        "MDL",
                        export_objects=[obj, second, added_group],
                    )
                except RuntimeError as error:
                    if str(error) != "forced exporter failure":
                        raise
                else:
                    raise AssertionError("Forced exporter failure did not occur")
        finally:
            export_module.ModelExport.export_scene = original_export_scene
        if abs(smoke_shape.value - 0.65) > 1e-6:
            raise AssertionError("Shape-key value was not restored after a failed export")
        print("[PASS] Failed export restores shape-key values")

        # An export needs a mesh for LOD 0, and a submesh holds its attributes in a 32-bit mask.
        with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-limits-") as limits_dir:
            for case, expected in (("lod1", "No mesh could be exported"), ("attributes", "at most 32")):
                probe = obj.copy()
                probe.data = obj.data.copy()
                bpy.context.scene.collection.objects.link(probe)
                try:
                    if case == "lod1":
                        probe.name = "0.0 Smoke LOD1"
                    else:
                        for index in range(33):
                            probe[f"atrx_limit{index}"] = True
                    try:
                        export_module.export_result(Path(limits_dir) / case, "MDL", export_objects=[probe])
                    except Exception as error:
                        if expected not in str(error):
                            raise
                    else:
                        raise AssertionError(f"An export with {case} was not refused")
                finally:
                    probe_mesh = probe.data
                    bpy.data.objects.remove(probe, do_unlink=True)
                    bpy.data.meshes.remove(probe_mesh)
            if any(Path(limits_dir).iterdir()):
                raise AssertionError("A refused export left a file behind")
        print("[PASS] A model with no LOD 0 mesh, or more than 32 attributes, is refused instead of written broken")

        # FBX and glTF are written by Blender's scene exporters, which take every visible object: the meshes
        # left out of the export's scope (second, added_group) must stay out of the file and come back visible.
        with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-scope-") as scope_dir:
            visible_before = [item.name for item in (second, added_group) if item.visible_get()]
            export_module.export_result(Path(scope_dir) / "scoped", "FBX", export_objects=[obj])
            before_import = set(bpy.data.objects)
            bpy.ops.import_scene.fbx(filepath=str(Path(scope_dir) / "scoped.fbx"))
            in_file = [item for item in bpy.data.objects if item not in before_import]
            file_meshes = [item for item in in_file if item.type == "MESH"]
            for item in in_file:
                item_data = item.data
                bpy.data.objects.remove(item, do_unlink=True)
                if item_data is not None and item_data.users == 0 and isinstance(item_data, bpy.types.Mesh):
                    bpy.data.meshes.remove(item_data)
            if len(file_meshes) != 1:
                raise AssertionError(f"The FBX holds {len(file_meshes)} meshes, not the one exported: {[m.name for m in file_meshes]}")
            if [item.name for item in (second, added_group) if item.visible_get()] != visible_before:
                raise AssertionError("A mesh hidden for the FBX export did not come back visible")
        print("[PASS] An FBX export holds only the meshes of its scope, and the others stay visible afterwards")

        for selected in bpy.context.selected_objects:
            selected.select_set(False)
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj

        with tempfile.TemporaryDirectory(prefix="xiv-instant-edit-smoke-") as temp_dir:
            settings = bpy.context.scene.xiv_ie_settings
            settings.export_directory = temp_dir
            settings.export_name = "smoke"
            settings.model_format = "MDL"
            result = bpy.ops.xiv_ie.simple_export()
            target = Path(temp_dir) / "smoke.mdl"
            if result != {"FINISHED"} or not target.is_file() or target.stat().st_size == 0:
                raise AssertionError(f"Simple Export failed: result={result}, target={target}")
            exported_model = model_module.XIVModel.from_file(target)
            if exported_model.lods[0].mesh_count != 2:
                raise AssertionError("Export did not contain the newly added mesh group")
            if [mesh.submesh_count for mesh in exported_model.meshes[:2]] != [2, 1]:
                raise AssertionError("Export did not contain all new mesh parts")
            expected_simple_materials = {
                item.get("xiv_material") for item in (obj, second, added_group)
            }
            if not expected_simple_materials.issubset(set(exported_model.materials)):
                raise AssertionError("Export did not contain every exported material")
            print("[PASS] Exported MDL contains added parts, groups, and material")
            print(f"[PASS] Simple Export produced {target.stat().st_size} bytes")

            result = bpy.ops.xiv_ie.simple_export()
            backup_module = importlib.import_module(f"{addon.__name__}.backups")
            cache_module = importlib.import_module(f"{addon.__name__}.instant_edit.cache")
            backup_folder = cache_module.backup_directory(target)
            backups = backup_module.list_backups(backup_folder)
            if result != {"FINISHED"} or len(backups) != 1:
                raise AssertionError("Replacing an MDL did not create one timestamped backup")
            result = bpy.ops.xiv_ie.simple_export()
            backups = backup_module.list_backups(backup_folder)
            if result != {"FINISHED"} or len(backups) != 2 or backups[0].created < backups[1].created:
                raise AssertionError("Repeated MDL exports did not retain backups newest first")
            print("[PASS] Simple Export retains timestamped backups in newest-first order")
            selected_backup = backups[-1]
            adjacent_backup = target.with_name(target.name + ".bak")
            adjacent_backup.write_bytes(b"existing adjacent backup")
            backup_module.restore_local(backup_folder, selected_backup)
            if target.read_bytes() != selected_backup.path.read_bytes():
                raise AssertionError("Restoring an MDL backup did not replace the target model")
            if backup_module.clear_backups(backup_folder) < 3 or backup_module.list_backups(backup_folder):
                raise AssertionError("Clearing backups did not remove the recognized model backups")
            if not adjacent_backup.exists():
                raise AssertionError("Managed backup clearing removed an existing adjacent backup")
            print("[PASS] Backup restore preserves the selected history and clear removes backups")

            heels_objects = [obj, second, added_group]
            settings.calculate_heels_offset = True
            second["heels_offset=0.5"] = True
            try:
                export_module._export_stats = {}
                export_module.export_result(
                    Path(temp_dir) / "heels_flat", "MDL", export_objects=heels_objects)
                flat_model = model_module.XIVModel.from_file(Path(temp_dir) / "heels_flat.mdl")
                if [a for a in flat_model.attributes if a.startswith("heels")] != ["heels_offset=0.5"]:
                    raise AssertionError(
                        f"A model without geometry below the floor lost its manual heels offset: "
                        f"{flat_model.attributes}")

                # The second part dips below the floor, but the offset belongs
                # on the first part and replaces the manual attribute. The rig
                # is scaled 2x here, so the offset must follow the same
                # transforms as the exported vertices.
                second.location.z = -0.1234
                for reset_scaling, expected in ((True, "heels_offset=0.1234"), (False, "heels_offset=0.2468")):
                    settings.reset_scaling_on_export = reset_scaling
                    export_module._export_stats = {}
                    export_module.export_result(
                        Path(temp_dir) / "heels", "MDL", export_objects=heels_objects)
                    heels_model = model_module.XIVModel.from_file(Path(temp_dir) / "heels.mdl")
                    heels_attributes = [a for a in heels_model.attributes if a.startswith("heels")]
                    if heels_attributes != [expected]:
                        raise AssertionError(
                            f"Calculated heels offset was not exported as {expected} "
                            f"(reset scaling {reset_scaling}): {heels_model.attributes}")
                    heels_bit = 1 << heels_model.attributes.index(expected)
                    if not heels_model.submeshes[0].attribute_idx_mask & heels_bit:
                        raise AssertionError("Calculated heels offset was not set on the first mesh part")
                    if f"Calculated {expected}." not in export_module._export_stats.get(obj.name, ()):
                        raise AssertionError(f"Heels offset was not reported: {export_module._export_stats}")
                if (
                    not second.get("heels_offset=0.5")
                    or any(key.startswith("heels_offset") for key in obj.keys())
                ):
                    raise AssertionError("Calculating the heels offset changed the scene's objects")
                print("[PASS] Calculated heels offset is exported on the first mesh part")
            finally:
                export_module._export_stats = {}
                settings.calculate_heels_offset = False
                settings.reset_scaling_on_export = False
                second.location.z = 0.0
                del second["heels_offset=0.5"]

            obj.parent = None
            settings.export_name = "smoke_modifier_only"
            result = bpy.ops.xiv_ie.simple_export()
            modifier_target = Path(temp_dir) / "smoke_modifier_only.mdl"
            if result != {"FINISHED"} or not modifier_target.is_file() or modifier_target.stat().st_size == 0:
                raise AssertionError(
                    f"Modifier-only export failed: result={result}, target={modifier_target}"
                )
            print(f"[PASS] Modifier-only skeleton export produced {modifier_target.stat().st_size} bytes")

        assert_save_to_stash(addon, (obj, second, added_group))
        assert_mesh_studio(addon, obj, second, added_group)
        assert_mesh_part_gap_handling(addon)
        assert_untangle_mesh_groups(addon)
        assert_copied_parts_follow_their_slots(addon)
        assert_mesh_drag_plan(addon)
        assert_mesh_list_geometry(addon)
        assert_backface_duplicate(addon)
        assert_bake_mesh_copy(addon)
        assert_mesh_material_quick_selectors(addon)

        instant_props.export_destination = context_id
        instant_props.variant_targets.add().selection_id = "stale-after-delete"
        context_module.clear_context_metadata(bpy.context.scene)
        instant_module._switch_hidden_export_context()
        if instant_props.export_destination != "NONE" or instant_props.variant_targets:
            raise AssertionError("Externally deleted Context left an invalid UI selector")
        props_module = importlib.import_module(f"{addon.__name__}.instant_edit.props")
        if props_module._export_destination_items(None, bpy.context)[0][0] != "NONE":
            raise AssertionError("Context deletion removed the permanent selector sentinel")
        print("[PASS] Context deletion keeps the Blender panel selector valid")
        # Last: its undo reloads every datablock, which the references above would not survive.
        assert_split_by_material(addon)


if __name__ == "__main__":
    run()
