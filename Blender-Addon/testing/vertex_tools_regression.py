"""Vertex data on export, hidden vertex removal, export requirements, Pose tools, shortcuts and the listener retry."""

import importlib
import json
import re
import socket
import sys
import tempfile
from pathlib import Path

import bpy
import numpy as np
from mathutils import Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from blender_fixtures import addon_session, temporary_scene_data


PACKAGE = "_xiv_instant_edit_vertex_tools"
MATERIAL = "/chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl"


def require(condition, message: str) -> None:
    if not condition:
        print(f"[FAIL] {message}")
        raise AssertionError(message)
    print(f"[PASS] {message}")


def module(name: str):
    return importlib.import_module(f"{PACKAGE}.{name}")


def rig(name: str = "Rig", bones=("j_kosi", "j_sebo_a")):
    data = bpy.data.armatures.new(name)
    obj = bpy.data.objects.new(name, data)
    bpy.context.scene.collection.objects.link(obj)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.object.mode_set(mode="EDIT")
    for index, bone_name in enumerate(bones):
        bone = data.edit_bones.new(bone_name)
        bone.head = (0.0, 0.0, float(index))
        bone.tail = (0.0, 0.0, float(index) + 1.0)
    bpy.ops.object.mode_set(mode="OBJECT")
    return obj


def part(name: str, armature, *, faces=((0, 1, 2),), groups=None, parent_bone: str = "",
         uv_names=("uv0",)):
    """A small mesh named like an Instant Edit part, weighted to ``armature`` by ``groups``."""
    points = [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0), (1.0, 1.0, 0.0)]
    count = max(index for face in faces for index in face) + 1
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(points[:count], [], [tuple(face) for face in faces])
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    obj.parent = armature
    if parent_bone:
        obj.parent_type = "BONE"
        obj.parent_bone = parent_bone
    else:
        obj.modifiers.new(name="Armature", type="ARMATURE").object = armature
    groups = {"j_kosi": (range(count), 1.0)} if groups is None else groups
    for group, (indices, weight) in groups.items():
        obj.vertex_groups.new(name=group).add(list(indices), weight, "REPLACE")
    for layer_index, uv_name in enumerate(uv_names):
        layer = mesh.uv_layers.new(name=uv_name)
        values = np.linspace(0.1, 0.9, len(mesh.loops) * 2, dtype=np.float32) + 0.01 * layer_index
        layer.uv.foreach_set("vector", values)
    obj["xiv_material"] = MATERIAL
    return obj


def colour_layer(obj, name: str, rgba, data_type: str = "FLOAT_COLOR"):
    layer = obj.data.color_attributes.new(name, type=data_type, domain="CORNER")
    values = np.tile(np.asarray(rgba, dtype=np.float32), len(obj.data.loops))
    layer.data.foreach_set("color" if data_type == "FLOAT_COLOR" else "color_srgb", values)
    return layer


def layer_values(layer, attribute: str = "color") -> np.ndarray:
    size = 2 if attribute == "vector" else 4
    values = np.empty(len(layer.data if attribute != "vector" else layer.uv) * size, dtype=np.float32)
    (layer.uv if attribute == "vector" else layer.data).foreach_get(attribute, values)
    return values.reshape(-1, size)


def select_only(*objects) -> None:
    for obj in bpy.context.selected_objects:
        obj.select_set(False)
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]


def export(objects, folder, name: str):
    """Export ``objects`` to an MDL and read back its model and LOD 0 vertex streams."""
    settings = bpy.context.scene.xiv_ie_settings
    settings.model_format = "MDL"
    target = Path(folder) / name
    module("mesh.export").export_result(target, "MDL", export_objects=list(objects))
    model = module("xivpy.model").XIVModel.from_file(str(target) + ".mdl")
    buffer = model.buffers[model.header.vert_offset[0]:]
    create = module("io.model.imp.streams").create_stream_arrays
    streams = [
        create(buffer, mesh, model.vertex_declarations[index], index)
        for index, mesh in enumerate(model.meshes[:model.lods[0].mesh_count])
    ]
    return model, streams, str(target) + ".mdl"


def check_vertex_data_removed() -> None:
    import importlib.util
    require(not hasattr(bpy.types, "XIVIE_PT_vertex_data_popover") and not hasattr(bpy.types, "XIVIE_OT_vertex_data")
            and importlib.util.find_spec(f"{PACKAGE}.mesh.vertex_data") is None,
            "the Vertex Data popover and its operator are gone; exports fix vertex data instead")


def check_flow_export() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-vertex-") as folder:
        armature = rig()
        obj = part("0.0 Vertex Part", armature)
        colour_layer(obj, "xiv_flow", (0.5, 0.5, 1.0, 1.0))
        _model, streams, cleared_path = export([obj], folder, "cleared")
        require(np.all(streams[0][1]["flow"].view(np.uint8) == np.array((127, 127, 127, 255), np.uint8)),
                "centred flow exports as the zero vector vanilla models use")

        imported = module("io.model.importer").ModelImport.from_file(
            cleared_path, "Flow Roundtrip", select_objects=False)
        imported_flow = imported[0].data.color_attributes["xiv_flow"]
        require(np.allclose(layer_values(imported_flow)[:, :2], 0.5),
                "importing zero flow keeps it at the centre instead of inventing a direction")
        imported[0].name = "0.0 Reimported"
        imported[0]["xiv_material"] = MATERIAL
        imported[0].parent = armature
        imported[0].modifiers.new(name="Armature", type="ARMATURE").object = armature
        imported[0].vertex_groups.new(name="j_kosi").add(list(range(len(imported[0].data.vertices))), 1.0, "REPLACE")
        _model, streams, _path = export([imported[0]], folder, "reexported")
        require(np.all(streams[0][1]["flow"].view(np.uint8) == np.array((127, 127, 127, 255), np.uint8)),
                "zero flow survives an import and export round trip")

        directed = part("0.0 Directed Flow", armature)
        colour_layer(directed, "xiv_flow", (1.0, 0.5, 1.0, 1.0))
        _model, streams, _path = export([directed], folder, "directed")
        flow_bytes = streams[0][1]["flow"].view(np.uint8)
        require(not np.any(np.all(flow_bytes == np.array((127, 127, 127, 255), np.uint8), axis=1)),
                "a flow direction still exports as a direction")
        plain = part("0.0 No Flow", armature)
        second = part("0.1 Second Flow", armature)
        colour_layer(second, "xiv_flow", (1.0, 0.5, 1.0, 1.0))
        _model, streams, _path = export([plain, second], folder, "mixed")
        zero_rows = np.all(streams[0][1]["flow"].view(np.uint8) == np.array((127, 127, 127, 255), np.uint8), axis=1)
        require(zero_rows.any() and not zero_rows.all(),
                "a later part's flow exports even when the mesh's first part has none")

        legacy = part("0.0 Legacy", armature, uv_names=("UVMap",))
        byte_colour = colour_layer(legacy, "vc0", (0.25, 0.5, 0.75, 0.5), data_type="BYTE_COLOR")
        _model, streams, _path = export([legacy], folder, "legacy")
        require(np.all(np.abs(streams[0][1]["colour0"].view(np.uint8)[:, 3].astype(int) - 128) <= 1),
                "a byte color's alpha exports unchanged instead of gamma-converted")
        require(np.allclose(layer_values(byte_colour, "color_srgb")[:, 3], 0.5, atol=0.01),
                "exporting leaves the byte color itself alone")

def material(name: str, *, culled: bool = True, alpha: float = 1.0):
    result = bpy.data.materials.new(name)
    if result.node_tree is None:
        result.use_nodes = True
    result.use_backface_culling = culled
    principled = next(node for node in result.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
    principled.inputs["Alpha"].default_value = alpha
    return result


def opacity_material(name: str, alphas, *, operation: str = "", value: float = 0.5):
    """A blended material whose image alpha, in bands across U, drives Alpha,
    through a clamped Math node when ``operation`` names one."""
    result = material(name)
    result.surface_render_method = "BLENDED"
    width = 8 * len(alphas)
    pixels = np.ones((4, width, 4), dtype=np.float32)
    for band, alpha in enumerate(alphas):
        pixels[:, band * 8:(band + 1) * 8, 3] = alpha
    image = bpy.data.images.new(name, width, 4, alpha=True)
    image.pixels.foreach_set(pixels.ravel())
    tree = result.node_tree
    texture = tree.nodes.new("ShaderNodeTexImage")
    texture.image = image
    opacity = texture.outputs["Alpha"]
    if operation:
        node = tree.nodes.new("ShaderNodeMath")
        node.operation = operation
        node.use_clamp = True
        node.inputs[1].default_value = value
        tree.links.new(opacity, node.inputs[0])
        opacity = node.outputs["Value"]
    principled = next(node for node in tree.nodes if node.type == "BSDF_PRINCIPLED")
    tree.links.new(opacity, principled.inputs["Alpha"])
    return result


def band_uvs(obj, band_of_polygon, bands: int) -> None:
    """Map each polygon of ``obj`` onto the middle of one band of an opacity_material."""
    layer = obj.data.uv_layers.new(name="uv0")
    for polygon in obj.data.polygons:
        u = (band_of_polygon(polygon) + 0.5) / bands
        for loop in polygon.loop_indices:
            layer.uv[loop].vector = (u, 0.5)


def box(centre, half, *, open_top: bool = False):
    """A box's vertices and outward-facing quads; ``half`` is a size or a size per axis."""
    half = (half, half, half) if isinstance(half, (int, float)) else half
    points = [
        tuple(c + s * h for c, s, h in zip(centre, (sx, sy, sz), half))
        for sz in (-1, 1) for sy in (-1, 1) for sx in (-1, 1)
    ]
    faces = [(0, 2, 3, 1), (0, 1, 5, 4), (2, 6, 7, 3), (0, 4, 6, 2), (1, 3, 7, 5)]
    if not open_top:
        faces.append((4, 5, 7, 6))
    return points, faces


def grid(z: float, half: float = 1.0, cells: int = 10, *, up: bool = True):
    """A square grid at height ``z`` facing up or down."""
    coords = np.linspace(-half, half, cells + 1).tolist()
    points = [(x, y, z) for y in coords for x in coords]
    faces = []
    for row in range(cells):
        for column in range(cells):
            corner = row * (cells + 1) + column
            quad = (corner, corner + 1, corner + cells + 2, corner + cells + 1)
            faces.append(quad if up else quad[::-1])
    return points, faces


def mesh_object(name: str, *pieces, surface=None, location=(0.0, 0.0, 0.0)):
    points, faces = [], []
    for piece_points, piece_faces in pieces:
        faces += [tuple(index + len(points) for index in face) for face in piece_faces]
        points += piece_points
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(points, [], faces)
    mesh.update()
    if surface is not None:
        mesh.materials.append(surface)
    obj = bpy.data.objects.new(name, mesh)
    obj.location = location
    bpy.context.scene.collection.objects.link(obj)
    bpy.context.view_layer.update()
    return obj


def remove_hidden(*objects, **options) -> set:
    select_only(*objects)
    options.setdefault("margin", 0.0)
    return bpy.ops.xiv_ie.remove_hidden_vertices(**options)


def check_remove_hidden_vertices() -> None:
    with temporary_scene_data():
        opaque = material("Opaque")
        # Covers need a material of their own: faces never cover vertices of their own material.
        gear = material("Gear")
        two_sided = material("Two Sided", culled=False)
        sheer = material("Sheer", alpha=0.5)
        # Older imports drew the eye occlusion shell opaque; its shader still tells.
        eye_occlusion = material("Eye Occlusion")
        eye_occlusion["xiv_shader_package"] = "characterocclusion.shpk"

        with temporary_scene_data():
            nested = mesh_object("0.0 Nested", box((0, 0, 0), 1.0), box((0, 0, 0), 0.3), surface=opaque)
            require(remove_hidden(nested, hidden_by="SELF") == {"FINISHED"}
                    and len(nested.data.vertices) == 8 and len(nested.data.polygons) == 6
                    and all(max(abs(value) for value in vertex.co) == 1.0 for vertex in nested.data.vertices),
                    "a box sealed inside the same mesh is removed and the shell stays")
            nested = mesh_object("0.1 Nested", box((0, 0, 0), 1.0), box((0, 0, 0), 0.3), surface=opaque)
            require(remove_hidden(nested) == {"FINISHED"} and len(nested.data.vertices) == 16,
                    "Visible Meshes leaves a mesh's own folds alone")

        with temporary_scene_data():
            mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=material("Opaque"))
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            remove_hidden(inner)
            require(len(inner.data.vertices) == 8,
                    "faces with the vertex's own material, a second import of it included, never cover it")

        with temporary_scene_data():
            # A pocket in the body (its floor faces up at a roof of the same mesh) under a
            # cover with an open side: gear leaves little open and the body blocks that.
            for covered, kept in ((True, 25), (False, 50)):
                with temporary_scene_data():
                    body = mesh_object("0.0 Body", grid(0.0, 0.5, 4), grid(0.05, 0.5, 4), surface=opaque)
                    if covered:
                        mesh_object("0.1 Cover", box((0.0, 0.0, 1.0), (4.0, 4.0, 0.5)), surface=gear)
                        body.location.z = 0.449
                        bpy.context.view_layer.update()
                    remove_hidden(body)
                    require(len(body.data.vertices) <= kept if covered else len(body.data.vertices) == kept,
                            "a fold that gear nearly covers goes" if covered else "a bare fold stays")

        with temporary_scene_data():
            # A slit over the middle column through thin slabs: the next
            # columns see it from 45 degrees off their normal, the columns
            # after those only from more than 71.
            plane = mesh_object("0.1 Plane", grid(0.0), surface=opaque)
            mesh_object("0.0 Slabs", box((-1.1, 0.0, 0.1), (1.0, 1.5, 0.001)),
                        box((1.1, 0.0, 0.1), (1.0, 1.5, 0.001)), surface=gear)
            remove_hidden(plane)
            # The slabs end past the grid, so its outer rows see a little more.
            edge = [abs(vertex.co.x) for vertex in plane.data.vertices if abs(vertex.co.x) > 0.21 and abs(vertex.co.y) < 0.5]
            require(edge and max(edge) < 0.41 and max(edge) - min(edge) < 1e-3,
                    f"what shows only at a grazing angle counts as covered, and the cut is straight and the same on both sides: {edge}")

        with temporary_scene_data():
            # A plane under a slab, with shape keys that lift it above the slab.
            plane = mesh_object("0.1 Plane", grid(0.0), surface=opaque)
            mesh_object("0.0 Slab", box((0.0, 0.0, 0.1), (1.5, 1.5, 0.001)), surface=gear)
            plane.shape_key_add(name="Basis")
            medium = plane.shape_key_add(name="Medium", from_mix=False)
            for point in medium.data:
                point.co.z += 0.2
            medium.value = 1.0
            remove_hidden(plane)
            require(len(plane.data.vertices) == 121, "the test sees the shape keys at their current values")
            medium.value = 0.0
            state = plane.shape_key_add(name="shp_lift", from_mix=False)
            for point in state.data:
                point.co.z += 0.2
            remove_hidden(plane)
            require(len(plane.data.vertices) == 121, "a shp_ key at zero is still a state the game can show")
            # A shp_ key relative to another key: its state is the current mix
            # plus what the key changes, not the key's stored positions.
            state.relative_key = medium
            remove_hidden(plane)
            require(len(plane.data.vertices) == 0,
                    "a shp_ key that changes nothing against its relative key adds no state")

        with temporary_scene_data():
            # A plane above a slab, with a kept shp_ key previewed at 1.0 that
            # lowers it under the slab: the export writes the key off, so the
            # default shape shows the plane and nothing is deleted.
            settings = bpy.context.scene.xiv_ie_settings
            keep = settings.keep_shapekeys
            settings.keep_shapekeys = True
            try:
                plane = mesh_object("0.1 Plane", grid(0.2), surface=opaque)
                mesh_object("0.0 Slab", box((0.0, 0.0, 0.1), (1.5, 1.5, 0.001)), surface=gear)
                plane.shape_key_add(name="Basis")
                lowered = plane.shape_key_add(name="shp_low_", from_mix=False)
                for point in lowered.data:
                    point.co.z -= 0.2
                lowered.value = 1.0
                remove_hidden(plane)
                require(len(plane.data.vertices) == 121,
                        "a kept shp_ key previewed at 1.0 is tested off, as the export writes it")
            finally:
                settings.keep_shapekeys = keep

        with temporary_scene_data():
            shell = mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            require(remove_hidden(inner, hidden_by="SELF") == {"FINISHED"} and len(inner.data.vertices) == 8,
                    "Self Only ignores the other meshes")
            require(remove_hidden(inner, hidden_by="VISIBLE") == {"FINISHED"} and len(inner.data.vertices) == 0,
                    "Visible Meshes removes a mesh another mesh encloses")
            shell.hide_set(True)
            other = mesh_object("0.2 Other", box((0, 0, 0), 0.2), surface=opaque)
            remove_hidden(other)
            require(len(other.data.vertices) == 8, "a mesh hidden in the viewport hides nothing")

        for label, up, surface, kept in (
            ("a face turned towards an opening", True, opaque, 25),
            ("a face whose culled back is all that the opening shows", False, opaque, 0),
            ("a two-sided face whose back the opening shows", False, two_sided, 25),
        ):
            with temporary_scene_data():
                mesh_object("0.0 Cup", box((0, 0, 0), 1.0, open_top=True), surface=gear)
                plane = mesh_object("0.1 Plane", grid(-0.5, 0.5, 4, up=up), surface=surface)
                remove_hidden(plane)
                require(len(plane.data.vertices) == kept, f"{label} keeps {kept} of 25 vertices")

        for label, surface, transparent in (("a see-through material", sheer, False),
                                            ("an eye occlusion shell", eye_occlusion, False),
                                            ("a mesh sorted for transparency", gear, True)):
            with temporary_scene_data():
                shell = mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=surface)
                shell["xiv_transparency"] = transparent
                inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
                remove_hidden(inner)
                require(len(inner.data.vertices) == 8, f"{label} hides nothing")

        sheer_band, middle_band, opaque_band = 0, 1, 2
        for label, operation, value, band_of, kept in (
            ("the opaque part of an opacity texture hides what lies behind it", "", 0.5, lambda _p: opaque_band, 0),
            ("the sheer part of an opacity texture hides nothing", "", 0.5, lambda _p: sheer_band, 8),
            ("one sheer side of a cover shows what lies behind it", "", 0.5,
             lambda polygon: sheer_band if polygon.normal.x < -0.5 else opaque_band, 8),
            ("a cut-out hides where its texture passes the alpha test", "GREATER_THAN", 0.5, lambda _p: middle_band, 0),
            ("a blend hides only where it is nearly solid", "DIVIDE", 0.7, lambda _p: middle_band, 8),
        ):
            with temporary_scene_data():
                cover = opacity_material("Cover", (0.25, 0.6, 1.0), operation=operation, value=value)
                band_uvs(mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=cover), band_of, 3)
                inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
                remove_hidden(inner)
                require(len(inner.data.vertices) == kept, label)

        threshold = [{"id": 0x29AC0223, "values": [0.5]}]
        for label, package, constants, kept in (
            ("gear without an alpha threshold hides what it covers, whatever an older import drew",
             "character.shpk", [], 0),
            ("gear with an alpha threshold shows what lies behind its sheer parts", "character.shpk", threshold, 8),
            ("a tattoo without an alpha threshold stays see-through", "charactertattoo.shpk", [], 8),
        ):
            with temporary_scene_data():
                cover = opacity_material("Older Import", (0.25,))
                cover["xiv_shader_package"] = package
                cover["xiv_shader_constants"] = json.dumps(constants)
                band_uvs(mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=cover), lambda _p: 0, 1)
                inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
                remove_hidden(inner)
                require(len(inner.data.vertices) == kept, label)

        for label, flip in (("a mannequin on the same spot", False), ("a Backfaces copy", True)):
            with temporary_scene_data():
                body = mesh_object("0.0 Body", box((0, 0, 0), 0.5), surface=opaque)
                copy = mesh_object("Mannequin", box((0, 0, 0), 0.5), surface=gear)
                if flip:
                    copy.data.flip_normals()
                remove_hidden(body)
                require(len(body.data.vertices) == 8, f"{label} does not hide a mesh")

        with temporary_scene_data():
            skin = mesh_object("0.0 Skin", grid(0.0), surface=opaque)
            mesh_object("0.1 Cover", box((-0.7, 0.0, 0.2), (0.8, 1.5, 0.3)), surface=gear)
            data = skin.data
            normals = [Vector((vertex.co.x * 0.3, vertex.co.y * 0.3, 1.0)).normalized() for vertex in data.vertices]
            data.normals_split_custom_set_from_vertices(normals)
            uv = data.uv_layers.new(name="uv0")
            for loop in data.loops:
                uv.uv[loop.index].vector = data.vertices[loop.vertex_index].co.xy
            group = skin.vertex_groups.new(name="j_kosi")
            for vertex in data.vertices:
                group.add([vertex.index], (vertex.co.x + 1.0) / 2.0, "REPLACE")
            skin.shape_key_add(name="Basis")
            lowered = skin.shape_key_add(name="shp_low")
            for point in lowered.data:
                point.co.z -= 0.05

            def cut_line() -> list[float]:
                """Where the mesh now ends on the covered side, per row."""
                rows = {}
                for vertex in data.vertices:
                    row = round(vertex.co.y, 3)
                    rows[row] = min(rows.get(row, 9.0), vertex.co.x)
                return list(rows.values())

            require(remove_hidden(skin, margin=0.33) == {"FINISHED"} and all(abs(x + 0.23) < 0.03 for x in cut_line()),
                    f"the cut runs a margin of 33 cm under the cover's edge at 10 cm: {cut_line()}")
            require(remove_hidden(skin, margin=0.0) == {"FINISHED"} and all(abs(x - 0.1) < 0.03 for x in cut_line()),
                    f"without a margin the cut runs along the cover's edge, through the faces it crosses: {cut_line()}")
            require(all(polygon.area > 1e-4 for polygon in data.polygons) and len(cut_line()) == 11,
                    "the cut leaves no slivers and no loose vertices")
            corner_normals = [Vector(normal.vector) for normal in data.corner_normals]
            require(all(
                (corner_normals[loop.index]
                 - Vector((data.vertices[loop.vertex_index].co.x * 0.3,
                           data.vertices[loop.vertex_index].co.y * 0.3, 1.0)).normalized()).length < 2e-3
                for loop in data.loops), "custom normals stay, and follow the surface along the cut")
            uv = data.uv_layers["uv0"]
            require(all((Vector(uv.uv[loop.index].vector) - data.vertices[loop.vertex_index].co.xy).length < 1e-6
                        for loop in data.loops), "UVs stay, and follow the surface along the cut")
            require(all(abs(group.weight(vertex.index) - (vertex.co.x + 1.0) / 2.0) < 1e-6 for vertex in data.vertices),
                    "weights stay, and follow the surface along the cut")
            require(all(abs(point.co.z - (vertex.co.z - 0.05)) < 1e-6
                        for point, vertex in zip(data.shape_keys.key_blocks["shp_low"].data, data.vertices)),
                    "shape keys stay, and follow the surface along the cut")

        with temporary_scene_data():
            mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            inner.shape_key_add(name="Basis")
            outside = inner.shape_key_add(name="shp_out")
            for point in outside.data:
                point.co.x += 3.0
            remove_hidden(inner)
            require(len(inner.data.vertices) == 8, "a shp_ shape key that brings vertices into view keeps them")
            outside.name = "Sculpt Helper"
            outside.value = 0.0
            remove_hidden(inner)
            require(len(inner.data.vertices) == 0, "other shape keys count only at their current value")

        with temporary_scene_data():
            # A pinned key is shown as Blender's shape lock shows it: limited by its vertex group, the basis while muted.
            hidden = module("mesh.hidden")
            pinned_object = mesh_object("0.0 Pinned", box((0, 0, 0), 1.0), surface=opaque)
            pinned_object.shape_key_add(name="Basis")
            pushed = pinned_object.shape_key_add(name="Push")
            for point in pushed.data:
                point.co.x += 1.0
            half = pinned_object.vertex_groups.new(name="Half")
            half.add(list(range(len(pinned_object.data.vertices))), 0.5, "REPLACE")
            pushed.vertex_group = "Half"
            pinned_object.active_shape_key_index = 1
            pinned_object.show_only_shape_key = True
            stored = np.array([vertex.co.x for vertex in pinned_object.data.vertices])
            require(np.allclose(hidden.shape_positions(pinned_object)[:, 0], stored + 0.5),
                    "a pinned shape key limited by a vertex group moves vertices by the group's weight")
            pushed.mute = True
            require(np.allclose(hidden.shape_positions(pinned_object)[:, 0], stored),
                    "a muted pinned shape key shows the basis")
            pushed.mute, pushed.value = False, 0.5
            require(np.allclose(hidden.shape_positions(pinned_object, off=frozenset({"shp_other"}))[:, 0], stored + 0.25),
                    "a mesh with keys an export turns off is tested without the pin, as it is exported")

        with temporary_scene_data():
            shell = mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            shell.shape_key_add(name="Basis")
            away = shell.shape_key_add(name="shp_open")
            for point in away.data:
                point.co.z += 5.0
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            remove_hidden(inner)
            require(len(inner.data.vertices) == 8, "a shp_ shape key that moves the cover away keeps what it covers")

        with temporary_scene_data():
            mesh_object("0.0 Shell LOD1", box((0, 0, 0), 1.0), surface=gear)
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            remove_hidden(inner)
            require(len(inner.data.vertices) == 8, "another LOD's meshes do not hide a part")

        with temporary_scene_data():
            shell = mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            shell.scale = (-1.0, 1.0, 1.0)
            bpy.context.view_layer.update()
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            remove_hidden(inner)
            require(len(inner.data.vertices) == 0, "a mirrored mesh still hides what it encloses")

        with temporary_scene_data():
            mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            flat = mesh_object("0.2 Flat", box((3.0, 0, 0), 0.3), surface=gear)
            flat.scale = (1.0, 1.0, 0.0)
            bpy.context.view_layer.update()
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            require(remove_hidden(inner) == {"FINISHED"} and len(inner.data.vertices) == 0,
                    "a visible mesh scaled flat to zero doesn't stop the test")

        with temporary_scene_data():
            mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            inner = mesh_object("0.1 Inner", box((0, 0, 0), 0.3), surface=opaque)
            twin = bpy.data.objects.new("0.2 Twin", inner.data)
            twin.location = (5.0, 0.0, 0.0)
            bpy.context.scene.collection.objects.link(twin)
            bpy.context.view_layer.update()
            remove_hidden(inner)
            require(len(inner.data.vertices) == 8, "a mesh another object shows in the open keeps its vertices")

        with temporary_scene_data():
            mesh_object("0.0 Shell", box((0, 0, 0), 1.0), surface=gear)
            first = mesh_object("0.1 Inner A", box((-0.5, 0, 0), 0.2), surface=opaque)
            second = mesh_object("0.2 Inner B", box((0.5, 0, 0), 0.2), surface=opaque)
            select_only(first, second)
            require(bpy.ops.xiv_ie.remove_hidden_vertices(
                part_only=True, mesh_group=0, mesh_part=1, margin=0.0) == {"FINISHED"}
                and len(first.data.vertices) == 0 and len(second.data.vertices) == 8,
                "the right-click entry cleans only its own part")
            require(remove_hidden(first, second) == {"FINISHED"} and len(second.data.vertices) == 0,
                    "the Tools button cleans every selected mesh")
            first.select_set(False)
            second.select_set(False)
            try:
                outcome = str(bpy.ops.xiv_ie.remove_hidden_vertices())
            except RuntimeError as error:
                outcome = str(error)
            require("Select the meshes" in outcome, "the Tools button asks for a selection when there is none")

        with temporary_scene_data():
            obj = mesh_object("0.0 Edited", box((0, 0, 0), 0.3), surface=opaque)
            select_only(obj)
            bpy.ops.object.mode_set(mode="EDIT")
            try:
                require(not bpy.ops.xiv_ie.remove_hidden_vertices.poll(), "removing hidden vertices waits for Object Mode")
            finally:
                bpy.ops.object.mode_set(mode="OBJECT")


def check_export_requirements() -> None:
    export_module = module("mesh.export")
    exceptions = module("io.model.com.exceptions")
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-weights-") as folder:
        armature = rig()
        unweighted = part("0.0 No Weights", armature, groups={})
        partial = part("0.1 Partial", armature, groups={"j_kosi": ((0, 1), 1.0)})
        stray = part("0.2 Stray Group", armature, groups={"Group": ((0, 1, 2), 1.0)})
        mixed = part("0.3 Mixed", armature, groups={
            "Helper A": ((0, 1, 2), 0.5), "Helper B": ((0, 1, 2), 0.5), "j_kosi": ((0, 1, 2), 1.0)})
        follower = part("0.4 Follower", armature, groups={}, parent_bone="j_sebo_a")

        require(export_module.check_weights([unweighted, partial, stray, mixed, follower])
                == ["0.0 No Weights", "0.2 Stray Group"],
                "the quick weight check names meshes without any bone group")
        loose = part("1.0 No Armature", None, groups={"j_kosi": ((0, 1, 2), 1.0)})
        loose_partial = part("1.1 No Armature Partial", None, groups={"j_kosi": ((0, 1), 1.0)})
        require(export_module.check_armatures([loose, loose_partial, mixed]) == ["1.0 No Armature"]
                and export_module.check_weights([loose, loose_partial]) == ["1.1 No Armature Partial"],
                "a fully weighted mesh without an armature is named for the armature, not its weights")
        hollow = bpy.data.objects.new("1.2 Empty", bpy.data.meshes.new("1.2 Empty"))
        bpy.context.scene.collection.objects.link(hollow)
        hollow.vertex_groups.new(name="j_kosi")
        require(export_module.check_armatures([hollow]) == [] and export_module.check_weights([hollow]) == [],
                "an empty mesh with groups is named only as empty, not for its armature or weights")
        bpy.data.objects.remove(hollow)
        for obj in (loose, loose_partial):
            bpy.data.objects.remove(obj)
        for obj in (unweighted, partial, stray):
            try:
                export([obj], folder, "refused")
            except exceptions.XIVMeshError as error:
                require(obj.name in str(error), f"export refuses {obj.name}")
            else:
                raise AssertionError(f"{obj.name} exported without bone weights")
        model, _streams, _path = export([mixed, follower], folder, "accepted")
        require(model.bones == ["j_kosi", "j_sebo_a"],
                "every non-bone group is dropped and a bone-parented mesh follows its bone")

        lone = part("0.5 Lone UV", armature, uv_names=("VTXW0000",))
        lone_uvs = layer_values(lone.data.uv_layers[0], "vector")
        many = part("0.6 Many UVs", armature, uv_names=("VTXW0000", "EXTRAUV0"))
        extra = part("0.7 Extra UV", armature, uv_names=("uv0", "UVMap"))
        lightmap = part("0.8 Lightmap", armature, uv_names=("uv0", "Lightmap"))
        padded = part("0.9 Empty Extras", armature, uv_names=("EXTRAUV0", "VTXW0000", "EXTRAUV1"))
        for name in ("EXTRAUV0", "EXTRAUV1"):
            padded.data.uv_layers[name].uv.foreach_set("vector", np.zeros(len(padded.data.loops) * 2, np.float32))
        require([layer.name for layer in module("io.model.exp.accessors").get_xiv_uv_layers(padded)] == ["VTXW0000"],
                "empty extra UV maps are skipped and the one with content exports as uv0")
        padded.hide_set(True)
        problems = export_module.check_uv_layers([lone, many, extra, lightmap])
        require(len(problems) == 2 and "0.6 Many UVs" in problems[0] and "0.7 Extra UV" in problems[1],
                "several UV maps without uv0 naming are ambiguous; a lone map or uv0 with extras is not")
        _model, streams, _path = export([lone], folder, "lone_uv")
        require(np.allclose(streams[0][1]["uv0"][:, 0:2], np.column_stack((lone_uvs[:, 0], 1 - lone_uvs[:, 1]))[
                    :len(streams[0][1]["uv0"])], atol=1e-3)
                and [layer.name for layer in lone.data.uv_layers] == ["VTXW0000"],
                "a mesh's only UV map exports as uv0 whatever its name, without renaming it")
        try:
            export([many], folder, "many_uv")
        except exceptions.XIVMeshError:
            print("[PASS] export refuses ambiguous UV maps")
        else:
            raise AssertionError("ambiguous UV maps exported")
        for obj in (lone, many, extra, lightmap):
            obj.hide_set(True)

        quad = part("0.0 Quad", armature, faces=((0, 1, 3, 2),))
        require(export_module.check_triangulation([quad, mixed]) == ["0.0 Quad"], "quads are found")
        for obj in (unweighted, partial, stray, mixed, follower):
            obj.hide_set(True)
        settings = bpy.context.scene.xiv_ie_settings
        settings.export_directory = folder
        settings.export_name = "quad"
        settings.model_format = "FBX"
        try:
            select_only(quad)
            # Background Blender raises an operator's error report.
            try:
                bpy.ops.xiv_ie.simple_export()
            except RuntimeError as error:
                message = str(error)
            else:
                message = ""
            require("0.0 Quad" in message and not (Path(folder) / "quad.fbx").exists(),
                    "Simple Export refuses untriangulated meshes in every format")
            require(all(m.type != "TRIANGULATE" for m in quad.modifiers), "Auto Triangulate is off by default")
            settings.auto_triangulate = True
            require(export_module.triangulation_refusals([quad]) == [], "Auto Triangulate clears the readiness error")
            bpy.ops.xiv_ie.simple_export()
            modifier = quad.modifiers[-1]
            require(modifier.type == "TRIANGULATE" and modifier.quad_method == "FIXED"
                    and modifier.ngon_method == "BEAUTY" and modifier.min_vertices == 4
                    and modifier.keep_custom_normals and (Path(folder) / "quad.fbx").exists(),
                    "Auto Triangulate adds the modifier on export and the export goes through")
            bpy.ops.xiv_ie.simple_export()
            require(len([m for m in quad.modifiers if m.type == "TRIANGULATE"]) == 1,
                    "Auto Triangulate adds no second modifier")

            # A refusal leaves no undo step, so it must come before the export sets the meshes up.
            moved = part("1.0 Moved Quad", None, faces=((0, 1, 3, 2),))
            moved.location = (0.5, 0.0, 0.0)
            unweighted.hide_set(False)
            settings.export_name = "refused"
            try:
                bpy.ops.xiv_ie.simple_export()
            except RuntimeError as error:
                message = str(error)
            else:
                message = ""
            require("0.0 No Weights" in message and not (Path(folder) / "refused.fbx").exists(),
                    "Simple Export refuses a mesh without weights")
            require(moved.location.x == 0.5 and moved.data.vertices[0].co.x == 0.0
                    and [(m.type, m.object) for m in moved.modifiers] == [("ARMATURE", None)],
                    "and leaves the other meshes' transforms and modifiers as they were")
            unweighted.hide_set(True)
            bpy.ops.xiv_ie.simple_export()
            require(moved.location.x == 0.0 and moved.data.vertices[0].co.x == 0.5
                    and [m.type for m in moved.modifiers] == ["ARMATURE", "TRIANGULATE"]
                    and moved.modifiers[0].object == armature and (Path(folder) / "refused.fbx").exists(),
                    "an export that goes through gives them an armature, triangles and applied transforms")
        finally:
            settings.model_format = "MDL"
            settings.auto_triangulate = False


def check_pose_tools() -> None:
    pose = module("pose")
    with temporary_scene_data():
        armature = rig("Pose Rig")
        other = rig("Other Rig", bones=("j_other",))
        body = part("0.0 Posed Body", armature)
        walk = bpy.data.actions.new("Walk")
        unrelated = bpy.data.actions.new("Unrelated")
        imported = bpy.data.actions.new("Imported Walk")
        fbx = bpy.data.actions.new("GameSkeleton|GameSkeleton.001|GameSkeleton|FF Walk")
        try:
            data = armature.animation_data_create()
            for action in (walk, imported, fbx):
                data.action = action
                curve = action.fcurve_ensure_for_datablock(armature, 'pose.bones["j_kosi"].location', index=0)
                curve.keyframe_points.insert(1, 0.0)
                curve.keyframe_points.insert(20, 1.0)
            data.action = None
            other_data = other.animation_data_create()
            other_data.action = unrelated
            other_curve = unrelated.fcurve_ensure_for_datablock(other, 'pose.bones["j_other"].location', index=0)
            other_curve.keyframe_points.insert(1, 0.0)
            other_data.action = None
            # Like MagicFit's Customize+ rig: a hidden copy whose Action constraints play fixed values.
            rig_bone = rig("C+ Pose Rig").pose.bones["j_kosi"]
            carry = rig_bone.constraints.new("ACTION")
            carry.action = imported

            select_only(body)
            context = bpy.context
            require(pose.pose_armature(context) == armature, "the Pose section finds the active mesh's armature")
            require(pose.pose_actions(armature) == [walk],
                    "only actions that key the armature's bones are offered, and not those a rig's constraints play")
            rig_bone.constraints.remove(carry)
            require(pose.pose_actions(armature) == [imported, walk],
                    "actions made outside the plugin, such as static poses, are offered too, but not FBX imports")
            context.scene.frame_set(50)
            require(bpy.ops.xiv_ie.show_pose_action(action="Walk") == {"FINISHED"}
                    and armature.animation_data.action == walk
                    and armature.animation_data.action_slot is not None
                    and armature.data.pose_position == "POSE"
                    and 1 <= context.scene.frame_current <= 20,
                    "showing an action assigns it, poses the armature and moves into its frames")
            require(bpy.ops.xiv_ie.toggle_rest_pose() == {"FINISHED"} and armature.data.pose_position == "REST",
                    "the toggle switches to the rest pose")
            require(bpy.ops.xiv_ie.toggle_rest_pose() == {"FINISHED"} and armature.data.pose_position == "POSE",
                    "the toggle switches back to the action")
            walk.use_fake_user = False
            require(bpy.ops.xiv_ie.show_pose_action(action="") == {"FINISHED"}
                    and armature.animation_data.action is None and walk.use_fake_user,
                    "taking an action off keeps it from being discarded on save")

            require(not bpy.ops.xiv_ie.delete_pose_action.poll(), "there is nothing to delete without a shown action")
            require(bpy.ops.xiv_ie.show_pose_action(action="Walk") == {"FINISHED"}, "the action is shown again")
            context.scene.frame_set(20)
            require(armature.pose.bones["j_kosi"].location.x > 0.5, "the shown action poses the bone")
            require(bpy.ops.xiv_ie.delete_pose_action() == {"FINISHED"}
                    and "Walk" not in bpy.data.actions and armature.animation_data.action is None
                    and tuple(armature.pose.bones["j_kosi"].location) == (0.0, 0.0, 0.0)
                    and "Imported Walk" in bpy.data.actions,
                    "deleting removes the shown action despite its fake user and puts its bones back at rest")

            context.scene.xiv_ie_settings.pose_armature = other
            require(pose.pose_armature(context) == other, "a chosen armature wins over the detected one")
            context.scene.xiv_ie_settings.pose_armature = None
        finally:
            for name in ("Walk", "Unrelated", "Imported Walk", fbx.name):
                action = bpy.data.actions.get(name)
                if action is not None:
                    bpy.data.actions.remove(action)


def check_shortcuts() -> None:
    keymaps = module("keymaps")
    keyconfigs = bpy.context.window_manager.keyconfigs
    keyconfigs.update()
    for idname, label in keymaps.SHORTCUTS:
        _keymap, item = keymaps.user_shortcut(bpy.context, idname)
        require(item is not None and item.type == "NONE",
                f"{label} has an assignable shortcut that starts without a key")


def check_listener_retry() -> None:
    server = module("instant_edit.server")
    props = bpy.context.scene.xiv_ie_instant_edit_props
    blocker = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    blocker.bind(("127.0.0.1", 0))
    blocker.listen(1)
    port = blocker.getsockname()[1]
    try:
        require(not server.start_server(port) and not server.server_status()[0],
                "the listener cannot start while another program holds the port")
        require(not server.retry_server(), "retrying while the port is taken fails quietly")
        props.last_status = f"{server.LISTENER_UNAVAILABLE} on port {port}: in use"
        blocker.close()
        require(server.poll_listener() == server.LISTENER_RETRY_SECONDS and server.server_status()[:2] == (True, port),
                "the listener takes over the port once it is free")
        require(not props.last_status.startswith(server.LISTENER_UNAVAILABLE),
                "the status no longer says the listener is unavailable")
        server.stop_server()
        require(not server.retry_server(), "a stopped listener stays stopped")
    finally:
        blocker.close()
        server.stop_server()


def check_ui_icons() -> None:
    """An unknown icon name aborts a panel's whole draw (STATUS_WARNING did on Blender 4.5)."""
    ui = module("ui")
    source = (Path(__file__).resolve().parents[1] / "ui.py").read_text(encoding="utf-8")
    icons = set(re.findall(r'icon="([A-Z0-9_]+)"', source))
    icons |= set(re.findall(r'"([A-Z][A-Z0-9_]+)" if ', source)) | set(re.findall(r' else "([A-Z][A-Z0-9_]+)"', source))
    icons |= set(ui._SEVERITY_ICONS.values())
    known = set(bpy.types.UILayout.bl_rna.functions["prop"].parameters["icon"].enum_items.keys())
    unknown = sorted(icons - known)
    require(not unknown, f"every sidebar icon exists in Blender {bpy.app.version_string} (unknown: {unknown})")


def check_shape_key_groups() -> None:
    """An exported shape key moves each vertex by its weight in the key's vertex group, as the
    viewport shows it; keys without a group are mixed exactly as before."""
    shapes, hidden = module("mesh.shapes"), module("mesh.hidden")
    settings = bpy.context.scene.xiv_ie_settings
    kept = settings.keep_shapekeys
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-shapes-") as folder:
        obj = part("0.0 Shaped", rig(), faces=((0, 1, 2), (1, 3, 2)))
        obj.shape_key_add(name="Basis")
        rng = np.random.default_rng(3)
        blocks = [obj.shape_key_add(name=name, from_mix=False) for name in ("shp_out", "Fit", "Chained")]
        coordinates = {}
        for block in obj.data.shape_keys.key_blocks:
            co = np.empty(12, dtype=np.float32)
            block.data.foreach_get("co", co)
            if block.name != "Basis":
                co += rng.normal(size=12).astype(np.float32)
                block.data.foreach_set("co", co)
            coordinates[block.name] = co.astype(np.float64)
        out, fit, chained = blocks
        out.value, fit.value, chained.value = 0.0, 0.3, 0.7
        chained.relative_key = fit

        # The mix as it was before vertex groups counted.
        plain = coordinates["Basis"].copy()
        plain += (coordinates["shp_out"] - coordinates["Basis"]) * 1
        plain += (coordinates["Fit"] - coordinates["Basis"]) * fit.value
        plain += (coordinates["Chained"] - coordinates["Fit"]) * chained.value
        mix = shapes.get_shape_mix(obj, "shp_out")
        require(mix.tobytes() == plain.astype(np.float32).tobytes(), "shape keys without a vertex group mix as before, to the byte")
        out.vertex_group = "No Such Group"
        require(shapes.get_shape_mix(obj, "shp_out").tobytes() == mix.tobytes(), "a key naming a missing group moves every vertex")

        obj.vertex_groups.new(name="Part Of It").add([1], 0.25, "REPLACE")
        obj.vertex_groups["Part Of It"].add([2], 1.0, "REPLACE")
        out.vertex_group = fit.vertex_group = "Part Of It"
        limited = shapes.get_shape_mix(obj, "shp_out").reshape(-1, 3)
        require(np.allclose(limited, hidden.shape_positions(obj, "shp_out"), atol=1e-6)
                and not np.allclose(limited, mix.reshape(-1, 3)),
                "a key's vertex group limits it in the exported mix as Remove Hidden Vertices sees it")
        fit.value = chained.value = 0.0
        out.value = 1.0
        shown = obj.evaluated_get(bpy.context.evaluated_depsgraph_get()).data
        viewport = np.array([tuple(vertex.co) for vertex in shown.vertices])
        out.value = 0.0
        require(np.allclose(shapes.get_shape_mix(obj, "shp_out").reshape(-1, 3), viewport, atol=1e-6),
                "and as the viewport shows it")
        settings.keep_shapekeys = True
        try:
            _model, _streams, path = export([obj], folder, "limited")
        finally:
            settings.keep_shapekeys = kept
        imported = module("io.model.importer").ModelImport.from_file(path, "Shape Roundtrip", select_objects=False)[0]
        written = np.array([tuple(point.co) for point in imported.data.shape_keys.key_blocks["shp_out"].data])
        require(all(np.min(np.linalg.norm(written - point, axis=1)) < 1e-3 for point in viewport),
                "the exported model holds the limited shape")


def check_lod_offsets() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-lods-") as folder:
        armature = rig()
        parts = [part(f"0.0 Lod Part{suffix}", armature) for suffix in ("", " LOD1", " LOD2")]
        bpy.context.scene.xiv_ie_settings.use_lods = True
        model, _streams, _path = export(parts, folder, "lods")
        offsets = [(model.lods[i].vertex_data_offset, model.header.vert_offset[i]) for i in range(model.header.lod_count)]
        require(model.header.lod_count == 3 and offsets[2][1] > 0 and all(lod == header for lod, header in offsets),
                f"every LOD's own vertex offset matches the file header's ({offsets})")


def run() -> None:
    with addon_session(PACKAGE):
        check_lod_offsets()
        check_shape_key_groups()
        check_vertex_data_removed()
        check_flow_export()
        check_remove_hidden_vertices()
        check_export_requirements()
        check_pose_tools()
        check_shortcuts()
        check_listener_retry()
        check_ui_icons()


if __name__ == "__main__":
    try:
        run()
    except Exception as error:
        detail = str(error).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        print(f"::error file=Blender-Addon/testing/vertex_tools_regression.py::Vertex tools regression failed: {detail}",
              flush=True)
        raise
