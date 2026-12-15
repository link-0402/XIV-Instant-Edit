"""Export-time vertex data rules: joined-part repair, hair and scroll UV2, empty UV2, iris colours, hair flow."""

import importlib
import sys
import tempfile
from contextlib import contextmanager
from pathlib import Path

import bpy
import numpy as np
from mathutils import Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from blender_fixtures import addon_session, temporary_scene_data


PACKAGE = "_xiv_instant_edit_vertex_rules"
GEAR = "/chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl"
HAIR = "/chara/human/c0101/obj/hair/h0001/material/v0001/mt_c0101h0001_hir_a.mtrl"


def require(condition, message: str) -> None:
    if not condition:
        print(f"[FAIL] {message}")
        raise AssertionError(message)
    print(f"[PASS] {message}")


def module(name: str):
    return importlib.import_module(f"{PACKAGE}.{name}")


def rig(name: str = "Rig", bones=("j_kosi",)):
    data = bpy.data.armatures.new(name)
    obj = bpy.data.objects.new(name, data)
    bpy.context.scene.collection.objects.link(obj)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.object.mode_set(mode="EDIT")
    for bone_name in bones:
        bone = data.edit_bones.new(bone_name)
        bone.tail = (0.0, 0.0, 1.0)
    bpy.ops.object.mode_set(mode="OBJECT")
    return obj


def quad(name: str, armature, x: float = 0.0, *, uv_names=("uv0",), material: str = GEAR, size: float = 1.0):
    """A one-face quad at ``x`` whose uv0 runs U along +X and V along +Y, weighted to j_kosi."""
    points = [(x, 0.0, 0.0), (x + size, 0.0, 0.0), (x + size, size, 0.0), (x, size, 0.0)]
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(points, [], [(0, 1, 2, 3)])
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    obj.parent = armature
    obj.modifiers.new(name="Armature", type="ARMATURE").object = armature
    obj.vertex_groups.new(name="j_kosi").add(list(range(4)), 1.0, "REPLACE")
    for uv_name in uv_names:
        layer = mesh.uv_layers.new(name=uv_name)
        for loop in mesh.loops:
            co = mesh.vertices[loop.vertex_index].co
            layer.uv[loop.index].vector = ((co.x - x) / size, co.y / size)
    obj["xiv_material"] = material
    return obj


def colour_layer(obj, name: str, rgba, domain: str = "CORNER"):
    layer = obj.data.color_attributes.new(name, type="FLOAT_COLOR", domain=domain)
    values = np.tile(np.asarray(rgba, dtype=np.float32), len(layer.data))
    layer.data.foreach_set("color", values)
    return layer


def shader(obj, package: str, game_path: str = "") -> None:
    material = bpy.data.materials.new(f"{obj.name} material")
    material["xiv_shader_package"] = package
    if game_path:
        material["xiv_mtrl_game_path"] = game_path
    obj.data.materials.append(material)


def select_only(*objects) -> None:
    for obj in bpy.context.selected_objects:
        obj.select_set(False)
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]


def joined(target, other):
    select_only(target, other)
    bpy.ops.object.join()
    return target


def export(objects, folder, name: str):
    """Export ``objects`` to an MDL; return the model, each LOD 0 mesh's fields and the report lines."""
    bpy.context.scene.xiv_ie_settings.model_format = "MDL"
    target = Path(folder) / name
    export_module = module("mesh.export")
    export_module.export_result(target, "MDL", export_objects=list(objects))
    model = module("xivpy.model").XIVModel.from_file(str(target) + ".mdl")
    buffer = model.buffers[model.header.vert_offset[0]:]
    create = module("io.model.imp.streams").create_stream_arrays
    meshes = []
    for index, mesh in enumerate(model.meshes[:model.lods[0].mesh_count]):
        streams = create(buffer, mesh, model.vertex_declarations[index], index)
        meshes.append({field: array[field] for array in streams.values() for field in array.dtype.names})
    notes = [line for lines in (export_module._export_stats or {}).values() for line in lines]
    return model, meshes, notes


def usages(model, mesh_index: int = 0) -> list[str]:
    return [element.usage.name for element in model.vertex_declarations[mesh_index].vertex_elements]


def far_side(fields) -> np.ndarray:
    """Corners of the part joined in at x = 3."""
    return fields["position"][:, 0] > 2.0


def near(values, expected, tolerance=1) -> bool:
    return bool(np.all(np.abs(np.asarray(values, dtype=np.int32) - np.asarray(expected, dtype=np.int32)) <= tolerance))


def check_vc0_fill() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        colour_layer(a, "vc0", (0.2, 0.4, 0.6, 0.8))
        b = quad("Joined", armature, 3.0)
        colour_layer(b, "vc0", (0.0, 0.0, 0.0, 0.0))  # Blender 5.2's join fill; 4.5 fills white, which is harmless
        joined(a, b)
        _model, meshes, notes = export([a], folder, "vc0")
        side = far_side(meshes[0])
        require(side.any() and near(meshes[0]["colour0"][side], (51, 102, 153, 204)),
                f"a joined part takes its neighbour's vc0, not Blender's join fill ({meshes[0]['colour0'][side][:1]})")
        require(any("Repaired joined vertex colours" in line for line in notes),
                f"the report says the joined colours were repaired ({notes})")


def check_vc1_fill() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(a, "vc1", (0.05, 0.0, 0.0, 1.0))
        b = quad("Joined", armature, 3.0)
        colour_layer(b, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(b, "vc1", (1.0, 1.0, 1.0, 1.0))  # Blender 4.5's join fill (full wind); 5.2 fills no wind
        joined(a, b)
        _model, meshes, _notes = export([a], folder, "vc1")
        side = far_side(meshes[0])
        require(near(meshes[0]["colour1"][side], (13, 0, 0, 255)) and near(meshes[0]["colour0"][side], (255,) * 4),
                f"a joined part takes its neighbour's wind, not full wind or black ({meshes[0]['colour1'][side][:1]})")


def check_flow_fill() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        colour_layer(a, "xiv_flow", (1.0, 0.5, 0.0, 1.0))
        joined(a, quad("Joined", armature, 3.0))
        _model, meshes, notes = export([a], folder, "flow")
        flow, side = meshes[0]["flow"], far_side(meshes[0])
        require(near(flow[side], flow[~side][0], 2),
                f"a joined part takes its neighbour's flow ({flow[side][:1]} vs {flow[~side][:1]})")
        require(any("Repaired joined flow" in line for line in notes), f"the report says the flow was repaired ({notes})")


def check_fill_object() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(a, "vc1", (1.0, 1.0, 1.0, 1.0))
        _model, meshes, _notes = export([a], folder, "fill")
        require(near(meshes[0]["colour1"], (0, 0, 0, 255), 0) and near(meshes[0]["colour0"], (255,) * 4, 0),
                f"an all-white vc1 exports as no wind and an all-white vc0 stays white ({meshes[0]['colour1'][:1]})")


def check_point_domain() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        colour_layer(a, "vc0", (0.2, 0.4, 0.6, 0.8), domain="POINT")
        b = quad("Joined", armature, 3.0)
        colour_layer(b, "vc0", (0.0, 0.0, 0.0, 0.0), domain="POINT")
        joined(a, b)
        _model, meshes, _notes = export([a], folder, "point")
        side = far_side(meshes[0])
        require(near(meshes[0]["colour0"][side], (51, 102, 153, 204)),
                f"a joined part of a vertex-domain vc0 takes its neighbour's colour ({meshes[0]['colour0'][side][:1]})")


def check_authored_parts_untouched() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = hair("0.0 Hair", armature)
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 193 / 255))
        colour_layer(a, "vc1", (0.1, 0.16, 0.0, 1.0))
        b = quad("White", armature, 3.0)
        colour_layer(b, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(b, "vc1", (0.0, 0.0, 0.0, 0.0))
        joined(a, b)
        _model, meshes, notes = export([a], folder, "authored_parts")
        side = far_side(meshes[0])
        require(near(meshes[0]["colour0"][side], (255,) * 4, 0) and near(meshes[0]["colour1"][side], (0,) * 4, 0)
                and not any("Repaired" in line for line in notes),
                f"an imported white vc0 part and no-wind vc1 part stay as they are "
                f"({meshes[0]['colour0'][side][:1]}, {meshes[0]['colour1'][side][:1]}, {notes})")


def check_unknown_shader() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        model, meshes, _notes = export([a], folder, "unknown")
        uv = [e for e in model.vertex_declarations[0].vertex_elements if e.usage.name == "UV"]
        require(len(uv) == 1 and uv[0].type.name.endswith("2") and "FLOW" not in usages(model),
                f"a gear object without UV2 or flow gains neither ({[e.type.name for e in uv]}, {usages(model)})")


def check_blend_untouched() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature)
        colour_layer(a, "vc0", (0.2, 0.4, 0.6, 0.8))
        colour_layer(a, "vc1", (0.05, 0.0, 0.0, 1.0))
        colour_layer(a, "xiv_flow", (1.0, 0.5, 0.0, 1.0))
        joined(a, quad("Joined", armature, 3.0))

        def snapshot():
            data = {}
            for layer in a.data.color_attributes:
                values = np.empty(len(layer.data) * 4, np.float32)
                layer.data.foreach_get("color", values)
                data[layer.name] = values
            for layer in a.data.uv_layers:
                values = np.empty(len(layer.uv) * 2, np.float32)
                layer.uv.foreach_get("vector", values)
                data[layer.name] = values
            return data

        before = snapshot()
        export([a], folder, "untouched")
        after = snapshot()
        require(before.keys() == after.keys() and all(np.array_equal(before[k], after[k]) for k in before),
                "exporting leaves the object's colours and UV maps as they were")


def hair(name: str, armature, x: float = 0.0, *, uv_names=("uv0",), package: str = "hair.shpk", game_path: str = ""):
    obj = quad(name, armature, x, uv_names=uv_names, material=HAIR)
    shader(obj, package, game_path or "chara/human/c0101/obj/hair/h0001/material/v0001/mt_c0101h0001_hir_a.mtrl")
    return obj


def uv_pairs(fields) -> tuple[np.ndarray, np.ndarray]:
    uv = fields["uv0"]
    return uv[:, 0:2], (uv[:, 2:4] if uv.shape[1] == 4 else None)


def check_hair_uv2_missing() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        _model, meshes, notes = export([hair("0.0 Hair", rig())], folder, "hair_missing")
        uv1, uv2 = uv_pairs(meshes[0])
        require(uv2 is not None and np.allclose(uv2, uv1), f"a hair without uv1 exports UV2 = UV1 ({uv2 is not None})")
        require("Hair UV2 copied from UV1." in notes, f"the report says UV2 was copied ({notes})")


def check_hair_uv2_fill() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = hair("0.0 Hair", armature, uv_names=("uv0", "uv1"))
        joined(a, quad("Joined", armature, 3.0))
        _model, meshes, _notes = export([a], folder, "hair_fill")
        uv1, uv2 = uv_pairs(meshes[0])
        require(uv2 is not None and np.allclose(uv2, uv1),
                f"a part joined into a hair exports UV2 = UV1, not (0, 1) ({uv2[far_side(meshes[0])][:1]})")


def check_hair_uv2_near_copy() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = hair("0.0 Hair", rig(), uv_names=("uv0", "uv1"))
        a.data.uv_layers["uv1"].uv[0].vector = a.data.uv_layers["uv1"].uv[0].vector + Vector((0.05, 0.05))
        _model, meshes, _notes = export([a], folder, "hair_near")
        uv1, uv2 = uv_pairs(meshes[0])
        require(uv2 is not None and not np.allclose(uv2, uv1), "a hair's own near-copy UV2 stays as authored")


def check_face_hair_untouched() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = hair("0.0 Brows", rig(), game_path="chara/human/c0101/obj/face/f0001/material/mt_c0101f0001_fac_b.mtrl")
        _model, meshes, _notes = export([a], folder, "face_hair")
        require(uv_pairs(meshes[0])[1] is None, "a face hair.shpk material (brows, lashes) gains no UV2")


def check_scroll_uv2() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = quad("0.0 Scroll", rig())
        shader(a, "characterscroll.shpk")
        _model, meshes, notes = export([a], folder, "scroll")
        uv1, uv2 = uv_pairs(meshes[0])
        require(uv2 is not None and np.allclose(uv2, uv1) and "UV2 copied from UV1." in notes,
                f"a characterscroll object without uv1 exports UV2 = UV1 ({notes})")


def check_empty_uv2() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = quad("0.0 Gear", armature, uv_names=("uv0", "uv1"))
        b = quad("0.1 Gear", armature, 3.0)
        _model, meshes, _notes = export([a, b], folder, "empty")
        _uv1, uv2 = uv_pairs(meshes[0])
        side = far_side(meshes[0])
        require(uv2 is not None and np.allclose(uv2[side], (-1.0, 2.0)) and np.allclose(uv2[~side], uv_pairs(meshes[0])[0][~side]),
                f"a part without uv1 in a mesh with UV2 writes vanilla's empty (-1, 2) ({uv2[side][:1] if uv2 is not None else None})")


def check_constant_gear_uv1() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = quad("0.0 Gear", rig(), uv_names=("uv0", "uv1"))
        a.data.uv_layers["uv1"].uv.foreach_set("vector", np.zeros(len(a.data.loops) * 2, np.float32))
        _model, meshes, _notes = export([a], folder, "constant")
        uv2 = uv_pairs(meshes[0])[1]
        require(uv2 is not None and np.allclose(uv2, (0.0, 1.0)), "a gear's authored constant uv1 keeps file (0, 1)")


IRIS = "chara/human/c0101/obj/face/f0001/material/mt_c0101f0001_iri_a.mtrl"


def irises(armature, *, package: str = "iris.shpk", vc0=None):
    """Two small iris quads, one on each side of X = 0, as one object."""
    right = quad("0.0 Iris", armature, 0.03, material="/" + IRIS, size=0.01)
    left = quad("Left", armature, -0.04, material="/" + IRIS, size=0.01)
    if package:
        shader(right, package, IRIS)
    if vc0 is not None:
        for obj in (right, left):
            colour_layer(obj, "vc0", vc0)
    return joined(right, left)


def side_colours_set(fields) -> bool:
    x, colour = fields["position"][:, 0], fields["colour0"]
    return near(colour[x > 0], (255, 0, 0, 255), 0) and near(colour[x < 0], (0, 255, 0, 255), 0)


def check_iris_missing() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        _model, meshes, notes = export([irises(rig())], folder, "iris_missing")
        require(side_colours_set(meshes[0]) and "Set iris side colours." in notes,
                f"an iris without vc0 exports red on +X and green on -X ({meshes[0]['colour0'][:2]}, {notes})")


def check_iris_white() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        _model, meshes, _notes = export([irises(rig(), vc0=(1.0, 1.0, 1.0, 1.0))], folder, "iris_white")
        require(side_colours_set(meshes[0]), f"an all-white iris vc0 exports the side colours ({meshes[0]['colour0'][:2]})")


def check_iris_authored() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        _model, meshes, _notes = export([irises(rig(), vc0=(0.0, 1.0, 0.0, 1.0))], folder, "iris_authored")
        require(near(meshes[0]["colour0"], (0, 255, 0, 255), 0), "an iris's authored vc0 stays as it is")


def check_iris_joined_eye() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        right = quad("0.0 Iris", armature, 0.03, material="/" + IRIS, size=0.01)
        shader(right, "iris.shpk", IRIS)
        colour_layer(right, "vc0", (1.0, 0.0, 0.0, 1.0))
        joined(right, quad("Left", armature, -0.04, material="/" + IRIS, size=0.01))
        _model, meshes, _notes = export([right], folder, "iris_joined")
        require(side_colours_set(meshes[0]),
                f"an eye joined into a painted iris gets its own side colour ({meshes[0]['colour0'][:8:4]})")


def check_iris_name_fallback() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        _model, meshes, _notes = export([irises(rig(), package="")], folder, "iris_name")
        require(side_colours_set(meshes[0]), "an _iri_ material without shader data still gets the side colours")


def along_binormal(fields) -> np.ndarray:
    """Cosine between each vertex's exported flow and its exported binormal (the MDL tangent element)."""
    flow = fields["flow"][:, :3].astype(np.float64) / 255 * 2 - 1
    binormal = fields["tangent"][:, :3].astype(np.float64) / 255 * 2 - 1
    flow /= np.maximum(np.linalg.norm(flow, axis=1, keepdims=True), 1e-9)
    binormal /= np.maximum(np.linalg.norm(binormal, axis=1, keepdims=True), 1e-9)
    return np.sum(flow * binormal, axis=1)


COS_10 = float(np.cos(np.radians(10.0)))


def check_flow_generated() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        model, meshes, notes = export([hair("0.0 Hair", rig())], folder, "flow_generated")
        require("FLOW" in usages(model) and np.all(along_binormal(meshes[0]) > COS_10) and "Added hair flow." in notes,
                f"a hair without flow exports flow along V ({usages(model)}, {notes})")


def check_flow_zero_replaced() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = hair("0.0 Hair", rig())
        colour_layer(a, "xiv_flow", (0.5, 0.5, 0.0, 1.0))
        model, meshes, _notes = export([a], folder, "flow_zero")
        require("FLOW" in usages(model) and np.all(along_binormal(meshes[0]) > COS_10),
                "a hair whose flow is all 'no direction' exports flow along V")


def check_flow_authored() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = hair("0.0 Hair", rig())
        colour_layer(a, "xiv_flow", (1.0, 0.5, 0.0, 1.0))
        _model, meshes, _notes = export([a], folder, "flow_authored")
        require(np.all(np.abs(along_binormal(meshes[0])) < 0.2), "a hair's authored flow (along U) stays as it is")


def check_flow_name_fallback() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        model, _meshes, _notes = export([quad("0.0 Hair", rig(), material=HAIR)], folder, "flow_name")
        require("FLOW" not in usages(model), "an _hir_ material without shader data gets no generated flow")


def check_flow_switched_off() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = hair("0.0 Hair", rig())
        a["xiv_flow"] = False
        model, _meshes, _notes = export([a], folder, "flow_off")
        require("FLOW" not in usages(model), "a hair with flow switched off gets no generated flow")


def check_flow_mixed_parts() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        a = hair("0.0 Hair", armature)
        colour_layer(a, "xiv_flow", (1.0, 0.5, 0.0, 1.0))
        b = hair("0.1 Hair", armature, 3.0)
        _model, meshes, _notes = export([a, b], folder, "flow_mixed")
        cosine, side = along_binormal(meshes[0]), far_side(meshes[0])
        require(np.all(cosine[side] > COS_10) and np.all(np.abs(cosine[~side]) < 0.2),
                "in one mesh, the part without flow gets flow along V and the authored part keeps its own")


def check_flow_half_precision() -> None:
    model_class = module("xivpy.model").XIVModel
    limit = model_class.VERTEX_BUFFER_LIMIT
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = hair("0.0 Hair", rig())
        full, _meshes, _notes = export([a], folder, "full")
        try:
            model_class.VERTEX_BUFFER_LIMIT = full.header.vert_buffer_size[0] - 1
            half, _meshes, notes = export([a], folder, "half")
        finally:
            model_class.VERTEX_BUFFER_LIMIT = limit
        require("FLOW" in usages(full) and "FLOW" not in usages(half) and any("half precision" in n for n in notes),
                f"generated flow is dropped with the rest when a model saves at half precision ({notes})")


def check_flow_timing() -> None:
    import time
    rules = module("io.model.exp.vertex_rules")
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        armature = rig()
        bpy.ops.mesh.primitive_grid_add(x_subdivisions=220, y_subdivisions=220, size=1.0, location=(0.5, 0.5, 0.0))
        grid = bpy.context.active_object
        grid.name = "0.0 Hair"
        grid.data.uv_layers[0].name = "uv0"
        grid.parent = armature
        grid.modifiers.new(name="Armature", type="ARMATURE").object = armature
        grid.vertex_groups.new(name="j_kosi").add(list(range(len(grid.data.vertices))), 1.0, "REPLACE")
        grid["xiv_material"] = HAIR
        shader(grid, "hair.shpk")
        colour_layer(grid, "vc0", (0.2, 0.4, 0.6, 0.8))
        joining = quad("Joined", armature, 3.0)
        colour_layer(joining, "vc0", (0.0, 0.0, 0.0, 0.0))
        joined(grid, joining)

        def timed(name):
            start = time.perf_counter()
            export([grid], folder, name)
            return time.perf_counter() - start

        original = rules.apply
        try:
            rules.apply = lambda _obj, _verts, uvs, colours, flow, _count, _needs: (uvs, colours, flow, [])
            plain = timed("plain")
        finally:
            rules.apply = original
        ruled = timed("ruled")
        require(len(grid.data.loops) > 190000 and ruled - plain < 1.0,
                f"the rules add under 1 s to a {len(grid.data.loops):,}-corner hair export ({ruled:.2f} s vs {plain:.2f} s)")


WIND_BONES = ("j_kosi", "j_kao", "j_kami_a", "j_ex_hair_01_a")
# Per vertex of the quad (0: x, y = 0; 1: x + 1, 0; 2: x + 1, 1; 3: x, 1): scalp, hanging, half and half, custom rig.
WIND_WEIGHTS = {"j_kao": (1.0, 0.0, 0.5, 0.0), "j_kami_a": (0.0, 1.0, 0.5, 0.0), "j_ex_hair_01_a": (0.0, 0.0, 0.0, 1.0)}
HALF_WIND = int(np.round(255 * 0.5))


@contextmanager
def wind_setting(on: bool = True, strength: float = 1.0):
    settings = bpy.context.scene.xiv_ie_settings
    previous = settings.hair_wind, settings.hair_wind_strength
    settings.hair_wind, settings.hair_wind_strength = on, strength
    try:
        yield
    finally:
        settings.hair_wind, settings.hair_wind_strength = previous


def weighted(obj, weights=None):
    """Swap the quad's j_kosi weight for per-vertex ``weights`` (group name to four weights)."""
    obj.vertex_groups.remove(obj.vertex_groups["j_kosi"])
    for name, values in (weights or WIND_WEIGHTS).items():
        group = obj.vertex_groups.new(name=name)
        for index, value in enumerate(values):
            if value:
                group.add([index], value, "REPLACE")
    return obj


def wind_hair(name: str, armature, x: float = 0.0, weights=None, **kwargs):
    return weighted(hair(name, armature, x, **kwargs), weights)


def colour_count(model, mesh_index: int = 0) -> int:
    return usages(model, mesh_index).count("COLOUR")


def wind_by_vertex(fields, x: float = 0.0) -> list[int]:
    """colour1 R of each quad vertex in WIND_WEIGHTS order, found by position (x along X, y by distance off the X axis)."""
    position = fields["position"]
    across = np.linalg.norm(position[:, 1:3], axis=1)
    result = []
    for dx, dy in ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)):
        match = np.flatnonzero((np.abs(position[:, 0] - (x + dx)) < 1e-4) & (np.abs(across - dy) < 1e-4))
        result.append(sorted({int(value) for value in fields["colour1"][match, 0]}))
    return result


def check_wind_off() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder, wind_setting(False):
        a = wind_hair("0.0 Hair", rig(bones=WIND_BONES))
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 1.0))
        model, _meshes, notes = export([a], folder, "wind_off")
        require(colour_count(model) == 1 and not any("hair wind" in line for line in notes),
                f"with Hair Wind off, a hair without vc1 exports one colour as before ({usages(model)}, {notes})")


def check_wind_ramp() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder:
        a = wind_hair("0.0 Hair", rig(bones=WIND_BONES))
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 193 / 255))
        with wind_setting(False):
            _plain, plain_meshes, _notes = export([a], folder, "wind_plain")
        with wind_setting(True):
            model, meshes, notes = export([a], folder, "wind_ramp")
        fields = meshes[0]
        rgb = fields["colour1"] if "colour1" in fields else np.zeros((0, 4))
        require(colour_count(model) == 2 and "Added hair wind." in notes,
                f"with Hair Wind on, a hair without vc1 gains a second colour ({usages(model)}, {notes})")
        require(wind_by_vertex(fields) == [[0], [255], [HALF_WIND], [255]],
                f"wind R follows the share of hair bone weight: j_kao 0, j_kami 255, half {HALF_WIND}, j_ex_hair 255 "
                f"({wind_by_vertex(fields)})")
        require(near(rgb[:, 1:3], 0, 0) and near(rgb[:, 3], 255, 0), f"wind G and B are 0 and A 255 ({rgb[:4]})")
        require(len(fields["position"]) == len(plain_meshes[0]["position"]) and near(fields["colour0"], (255, 255, 255, 193), 0),
                f"the ramp adds no vertices and leaves vc0 alone ({len(fields['position'])} vs "
                f"{len(plain_meshes[0]['position'])})")


def check_wind_without_vc0() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder, wind_setting():
        model, meshes, _notes = export([wind_hair("0.0 Hair", rig(bones=WIND_BONES))], folder, "wind_no_vc0")
        require(colour_count(model) == 2 and near(meshes[0]["colour0"], (255,) * 4, 0)
                and wind_by_vertex(meshes[0]) == [[0], [255], [HALF_WIND], [255]],
                f"a hair without any colour layer keeps a white vc0 and gets the ramp as vc1 ({meshes[0]['colour0'][:1]})")


def check_wind_strength() -> None:
    default = bpy.context.scene.xiv_ie_settings.bl_rna.properties["hair_wind_strength"].default
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder, wind_setting(strength=default):
        _model, meshes, _notes = export([wind_hair("0.0 Hair", rig(bones=WIND_BONES))], folder, "wind_strength")
        full, half = int(np.round(255 * default)), int(np.round(255 * default * 0.5))
        require(default == 0.25 and wind_by_vertex(meshes[0]) == [[0], [full], [half], [full]],
                f"Wind Strength scales R: default {default} gives hair-bone vertices {full}, half {half} "
                f"({wind_by_vertex(meshes[0])})")


def check_wind_left_alone() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder, wind_setting():
        armature = rig(bones=WIND_BONES)
        authored = wind_hair("0.0 Hair", armature)
        colour_layer(authored, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(authored, "VC1", (0.05, 0.0, 0.0, 1.0))
        _model, meshes, notes = export([authored], folder, "wind_authored")
        require(near(meshes[0]["colour1"], (13, 0, 0, 255), 0) and "Hair has its own wind colours: Hair Wind skipped." in notes
                and "Added hair wind." not in notes,
                f"a hair's authored vc1 stays as it is and the report says so ({meshes[0]['colour1'][:1]}, {notes})")

        face = wind_hair("0.0 Brows", armature, game_path="chara/human/c0101/obj/face/f0001/material/mt_c0101f0001_fac_b.mtrl")
        model, _meshes, _notes = export([face], folder, "wind_face")
        require(colour_count(model) == 1, f"a face hair.shpk object gets no wind ({usages(model)})")

        gear = weighted(quad("0.0 Gear", armature))
        shader(gear, "character.shpk")
        model, _meshes, _notes = export([gear], folder, "wind_gear")
        require(colour_count(model) == 1, f"a character.shpk object gets no wind ({usages(model)})")

        scalp = wind_hair("0.0 Scalp", armature, weights={"j_kao": (1.0, 1.0, 1.0, 1.0)})
        model, _meshes, notes = export([scalp], folder, "wind_scalp")
        require(colour_count(model) == 1 and "No hair bone weights: hair wind skipped." in notes,
                f"a hair with no hair bone weights gets no wind and the report says so ({usages(model)}, {notes})")


def check_wind_replaces_windless_vc1() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder, wind_setting():
        a = wind_hair("0.0 Hair", rig(bones=WIND_BONES))
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(a, "vc1", (0.0, 0.0, 0.0, 1.0))  # an imported mod hair's vc1: no wind anywhere
        model, meshes, notes = export([a], folder, "wind_windless")
        require(colour_count(model) == 2 and "Added hair wind." in notes
                and wind_by_vertex(meshes[0]) == [[0], [255], [HALF_WIND], [255]],
                f"a hair whose vc1 has no wind gets the ramp ({wind_by_vertex(meshes[0])}, {notes})")


def check_wind_mixed_parts() -> None:
    with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-rules-") as folder, wind_setting():
        armature = rig(bones=WIND_BONES)
        a = hair("0.0 Hair", armature)
        colour_layer(a, "vc0", (1.0, 1.0, 1.0, 1.0))
        colour_layer(a, "vc1", (0.05, 0.0, 0.0, 1.0))
        b = wind_hair("0.1 Hair", armature, 3.0)
        model, meshes, _notes = export([a, b], folder, "wind_mixed")
        side = far_side(meshes[0])
        require(len(model.meshes) >= 1 and near(meshes[0]["colour1"][~side], (13, 0, 0, 255), 0)
                and wind_by_vertex(meshes[0], 3.0) == [[0], [255], [HALF_WIND], [255]],
                f"in one mesh, the authored part keeps its vc1 and the part without one gets the ramp "
                f"({meshes[0]['colour1'][~side][:1]}, {wind_by_vertex(meshes[0], 3.0)})")


CHECKS = (check_wind_off, check_wind_ramp, check_wind_without_vc0, check_wind_strength, check_wind_left_alone,
          check_wind_replaces_windless_vc1, check_wind_mixed_parts,
          check_flow_generated, check_flow_zero_replaced, check_flow_authored, check_flow_name_fallback,
          check_flow_switched_off, check_flow_mixed_parts, check_flow_half_precision, check_flow_timing,
          check_iris_missing, check_iris_white, check_iris_authored, check_iris_joined_eye, check_iris_name_fallback,
          check_vc0_fill, check_vc1_fill, check_flow_fill, check_fill_object, check_point_domain, check_authored_parts_untouched,
          check_unknown_shader, check_blend_untouched, check_hair_uv2_missing, check_hair_uv2_fill,
          check_hair_uv2_near_copy, check_face_hair_untouched, check_scroll_uv2, check_empty_uv2,
          check_constant_gear_uv1)


def run() -> None:
    failed = []
    with addon_session(PACKAGE):
        for check in CHECKS:
            try:
                check()
            except AssertionError:
                failed.append(check.__name__)
    if failed:
        raise AssertionError(f"failed checks: {', '.join(failed)}")


if __name__ == "__main__":
    try:
        run()
    except Exception as error:
        detail = str(error).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        print(f"::error file=Blender-Addon/testing/vertex_rules_regression.py::Vertex rules regression failed: {detail}",
              flush=True)
        raise
