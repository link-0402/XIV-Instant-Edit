"""Whole-character sends from the plugin: the character entry of an import, the send's shared
armature (built by its first import from the character's skeleton, extended by later models), a
weapon's own armature hung from the bone that holds it and exported at the origin, a new send of
the same character replacing the previous one, poses keyed onto the send's armature, the import
queue running imports before animations, and models shown as the game draws them (hidden parts
hidden but exported, the game's shape keys on but not exported). Run through run_blender_suites.py."""

import contextlib
import importlib
import json
import math
from pathlib import Path
import sys
import tempfile
import threading
from types import SimpleNamespace
from unittest.mock import patch

import bmesh
import bpy
import numpy as np
from mathutils import Matrix, Quaternion, Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from blender_fixtures import addon_session, temporary_scene_data


PACKAGE = "_xiv_instant_edit_character_regression"
K = Matrix(((1, 0, 0, 0), (0, 0, -1, 0), (0, 1, 0, 0), (0, 0, 0, 1)))
SEND_A = "a" * 32
SEND_B = "b" * 32
SEND_C = "c" * 32
KEY = "Firstname Lastname@73"


def require(condition, message):
    if not condition:
        raise AssertionError(message)
    print(f"[PASS] {message}")


def module(name):
    return importlib.import_module(f"{PACKAGE}.{name}")


def quat(axis, degrees):
    """A game rotation as (x, y, z, w)."""
    q = Quaternion(Vector(axis).normalized(), math.radians(degrees))
    return (q.x, q.y, q.z, q.w)


def transform(t=(0, 0, 0), q=(0, 0, 0, 1), s=(1, 1, 1)):
    return list(t) + list(q) + list(s)


# The character's whole skeleton, as the plugin merges it: body bones, a hair bone from the hair
# skeleton, and the right-hand weapon bone.
CHARACTER = [
    ("n_root", -1, transform()),
    ("j_kosi", 0, transform((0.0, 1.02, 0.03), quat((0, 0, 1), 12))),
    ("j_sebo_a", 1, transform((0.08, 0.04, 0.0), quat((1, 0, 0), 21))),
    ("j_kao", 2, transform((0.1, 0.5, 0.02), quat((0.3, 1, 0.2), 35))),
    ("j_ex_h0114_ke_f", 3, transform((0.02, 0.1, 0.08), quat((1, 0, 0), 40))),
    ("j_ude_a_r", 2, transform((-0.2, 0.3, 0.0), quat((0, 0, 1), -70))),
    ("n_buki_r", 5, transform((0.0, 0.35, 0.02), quat((0, 1, 0), 25))),
]
# A weapon's own skeleton: its root repeats the body's n_root.
WEAPON = [
    ("n_root", -1, transform()),
    ("j_buki", 0, transform((0.0, 0.3, 0.0), quat((1, 0, 0), 10))),
]
# Where the weapon sits on n_buki_r, in the game's space.
WEAPON_OFFSET = transform((0.01, 0.12, -0.03), quat((0.2, 1, 0.1), 60))


def payload(bones, race="c0801"):
    return {
        "schema": "instant-edit.skeleton", "version": 1, "source": "character", "race": race,
        "skeletons": ["chara/human/c0801/skeleton/base/b0001/skl_c0801b0001.sklb"], "warnings": [],
        "bones": [{"name": name, "parent": parent, "reference": list(values)} for name, parent, values in bones],
    }


def rigid_model(bones):
    """Blender-space rest matrices: rotations and positions composed along the parents."""
    model = []
    for _name, parent, values in bones:
        x, y, z, w = values[3:7]
        local = Matrix.Translation(Vector(values[0:3])) @ Quaternion((w, x, y, z)).to_matrix().to_4x4()
        model.append(local if parent < 0 else model[parent] @ local)
    return {name: K @ matrix for (name, _, _), matrix in zip(bones, model)}


def game_matrix(values):
    x, y, z, w = values[3:7]
    return Matrix.Translation(Vector(values[0:3])) @ Quaternion((w, x, y, z)).to_matrix().to_4x4()


def max_difference(a, b):
    return max(abs(a[i][j] - b[i][j]) for i in range(4) for j in range(4))


def entry(send_id=SEND_A, role="body", key=KEY, name="Firstname Lastname", armature="Skeleton", attach=None,
          attributes=None, shapes=None):
    value = {"sendId": send_id, "key": key, "name": name, "role": role, "armatureName": armature}
    if attach is not None:
        value["attach"] = attach
    if attributes is not None:
        value["enabledAttributes"] = attributes
    if shapes is not None:
        value["enabledShapes"] = shapes
    return value


def mesh_object(name, vertices, groups, collection=None):
    """A triangle strip over ``vertices`` with {group: [(vertex, weight)]}, carrying the material
    metadata an imported mesh has."""
    mesh = bpy.data.meshes.new(name)
    faces = [(i, i + 1, i + 2) for i in range(len(vertices) - 2)]
    mesh.from_pydata([tuple(v) for v in vertices], [], faces)
    mesh.update()
    obj = bpy.data.objects.new(name, mesh)
    (collection or bpy.context.scene.collection).objects.link(obj)
    for group_name, weights in groups.items():
        group = obj.vertex_groups.new(name=group_name)
        for index, weight in weights:
            group.add([index], weight, "REPLACE")
    for field, value in (("xiv_material", "/mt_c0801e0001_top_a.mtrl"), ("original_material", "/mt_c0801e0001_top_a.mtrl"),
                         ("material_index", 0), ("mesh_index", 0), ("submesh_index", 0)):
        obj[field] = value
    return obj


def evaluated_positions(obj):
    depsgraph = bpy.context.evaluated_depsgraph_get()
    evaluated = obj.evaluated_get(depsgraph)
    mesh = evaluated.to_mesh()
    try:
        return [evaluated.matrix_world @ vertex.co for vertex in mesh.vertices]
    finally:
        evaluated.to_mesh_clear()


class Importer:
    """Runs Instant Import the way the queue does, with the model file and its meshes faked."""

    def __init__(self, folder):
        self.folder = Path(folder)
        self.count = 0

    def run(self, context_id, character=None, bones=(), vertices=(), groups=None, skeleton=None, name=None,
            fail_armature=False, parts=None, attributes=(), shapes=(), mod_id="", refresh=False,
            game_path="chara/equipment/e0001/model/c0801e0001_top.mdl"):
        """``parts``: (part name, its attributes, its shape keys as {name: vertex offset}) for a model
        of several parts; one part without attributes otherwise. ``attributes`` and ``shapes`` are the
        model's own, in the order the game's masks follow. ``refresh`` lets the import load the
        selected Context's Penumbra targets."""
        ops = module("instant_edit.ops")
        skeleton_module = module("instant_edit.skeleton")
        character_module = module("instant_edit.character")
        self.count += 1
        job = self.folder / f"job{self.count}"
        job.mkdir()
        model_file = job / "model.mdl"
        model_file.write_bytes(b"model")
        skeleton_path = ""
        if skeleton is not None:
            skeleton_path = skeleton_module.stage_skeleton({"skeleton": skeleton, "cacheJobDirectory": str(job)})["skeletonPath"]
        label = name or f"Model {self.count}"

        def fake_import(file_path, import_name, collection=None, context_metadata=None, **kwargs):
            created = []
            for part_name, part_attributes, part_shapes in parts or [(f"0.0 {import_name}", (), {})]:
                obj = mesh_object(part_name, vertices, groups or {}, collection)
                for attribute in part_attributes:
                    obj[attribute] = True
                if part_shapes:
                    obj.shape_key_add(name="Basis")
                    for shape_name, offset in part_shapes.items():
                        key = obj.shape_key_add(name=shape_name)
                        for point in key.data:
                            point.co = point.co + Vector(offset)
                        key.value = 0.0
                kwargs["created_objects"].append(obj)
                created.append(obj)
            return tuple(created)

        def broken_armature(*_args, **_kwargs):
            raise RuntimeError("armature failure")

        model = SimpleNamespace(bones=list(bones), attributes=list(attributes),
                                shapes=[SimpleNamespace(name=shape) for shape in shapes])
        with patch.object(ops.ModelImport, "from_file", staticmethod(fake_import)), \
                patch.object(ops.XIVModel, "from_file", staticmethod(lambda _path: model)), \
                patch.object(ops, "refresh_variant_targets_after_operation",
                             ops.refresh_variant_targets_after_operation if refresh else lambda _context: None), \
                patch.object(ops, "_request_variant_targets",
                             ops._request_variant_targets if refresh else lambda _ref: []), \
                patch.object(skeleton_module, "create_armature",
                             broken_armature if fail_armature else skeleton_module.create_armature):
            call = lambda **kwargs: bpy.ops.xiv_ie.instant_import("EXEC_DEFAULT", **kwargs)
            if fail_armature:
                # Blender turns an operator's error report into an exception.
                def call(**kwargs):
                    try:
                        return bpy.ops.xiv_ie.instant_import("EXEC_DEFAULT", **kwargs)
                    except RuntimeError:
                        return {"CANCELLED"}
            result = call(
                file_path=str(model_file), import_name=label,
                schema="instant-edit.context", version=1, plugin_instance_id="plugin-instance",
                context_id=context_id, import_id=f"import-{context_id}", capability="capability",
                source_game_path=game_path, resolved_game_path=game_path, object_index=0, source_mod_stable_id=mod_id,
                callback_port=42428, managed_destination=r"D:\Penumbra\SourceMod\models",
                target_file_path=r"D:\Penumbra\SourceMod\models\original.mdl",
                source_mod_directory="SourceModDirectory", source_mod_name="Source Mod",
                source_mod_root_path=r"D:\Penumbra\SourceMod", target_relative_path="Files/models/original.mdl",
                resource_manifest_version=0, resource_manifest_status="capture_failed",
                skeleton_path=skeleton_path,
                character=character_module.to_property(character_module.parse_request(character)) if character else "")
        if parts:
            names = {part_name for part_name, _attributes, _shapes in parts}
            return result, sorted((obj for obj in bpy.data.objects if obj.name in names), key=lambda obj: obj.name)
        mesh = next((obj for obj in bpy.data.objects if obj.name.startswith(f"0.0 {label}")), None)
        return result, mesh


# ----------------------------------------------------------------------


def rejects(value, message):
    character = module("instant_edit.character")
    try:
        character.parse_request(value)
    except ValueError:
        print(f"[PASS] {message}")
        return
    raise AssertionError(f"Expected rejection: {message}")


def check_parsing():
    character = module("instant_edit.character")
    require(character.parse_request(None) is None, "an import without a character entry is a single import")
    parsed = character.parse_request(entry(role="weapon", attach={"bone": "n_buki_r", "offset": WEAPON_OFFSET}))
    require(parsed["sendId"] == SEND_A and parsed["role"] == "weapon" and parsed["attach"]["bone"] == "n_buki_r"
            and len(parsed["attach"]["offset"]) == 10 and parsed["armatureName"] == "Skeleton",
            "a weapon's character entry keeps its send, role, bone and place")
    restored = character.from_property(character.to_property(parsed))
    require(restored.send_id == SEND_A and restored.attach_bone == "n_buki_r" and restored.key == KEY
            and len(restored.attach_offset) == 10 and character.from_property("") is None,
            "the entry survives the operator property")
    rejects([], "a character entry that is not an object is refused")
    rejects(entry(send_id="A" * 32), "a send id that is not lowercase hex is refused")
    rejects(entry(send_id="a" * 31), "a short send id is refused")
    rejects(entry(role="minion"), "an unknown role is refused")
    rejects(entry(key=""), "an empty key is refused")
    rejects(entry(name="x" * 129), "an overlong name is refused")
    rejects(entry(armature="x" * 64), "an armature name Blender would cut is refused")
    rejects(entry(armature="骨" * 30), "an armature name over Blender's 63 bytes is refused, however few characters it has")
    rejects(entry(armature="x" * 10 + "\ud83d"), "an armature name with half a character is refused")
    rejects(entry(attach={"bone": "n_buki_r", "offset": WEAPON_OFFSET}), "a body model hanging from a bone is refused")
    rejects(entry(role="weapon", attach={"bone": "", "offset": WEAPON_OFFSET}), "a weapon without a bone name is refused")
    rejects(entry(role="weapon", attach={"bone": "n_buki_r", "offset": WEAPON_OFFSET[:9]}),
            "a weapon place of the wrong length is refused")
    rejects(entry(role="weapon", attach={"bone": "n_buki_r", "offset": [float("nan")] + WEAPON_OFFSET[1:]}),
            "a weapon place that is not finite is refused")
    rejects(entry(role="weapon", attach={"bone": "n_buki_r", "offset": transform(q=(0, 0, 0, 2))}),
            "a weapon rotation that is not a unit quaternion is refused")
    rejects(entry(role="weapon", attach={"bone": "n_buki_r", "offset": transform(s=(1, 0, 1))}),
            "a weapon scaled to nothing is refused")
    rejects(entry(role="weapon", attach={"bone": "n_buki_r", "offset": [True] + WEAPON_OFFSET[1:]}),
            "a weapon place holding booleans is refused")

    drawn = character.from_property(character.to_property(character.parse_request(
        entry(attributes=[0xFFFFFFF2, 7], shapes=5))))
    require(drawn.enabled_attributes == (0xFFFFFFF2, 7) and drawn.enabled_shapes == 5,
            "a model's draw state, the masks of each drawn copy and its shape keys, survives the operator property")
    unknown = character.from_property(character.to_property(character.parse_request(entry(attributes=None, shapes=None))))
    require(unknown.enabled_attributes == () and unknown.enabled_shapes is None and restored.enabled_attributes == (),
            "an entry without a draw state draws every part and turns no shape key on")
    rejects(entry(attributes=5), "enabled attributes that are not a list are refused")
    rejects(entry(attributes=[-1]), "a negative attribute mask is refused")
    rejects(entry(attributes=[1 << 32]), "an attribute mask wider than the game's 32 bits is refused")
    rejects(entry(attributes=[True]), "an attribute mask that is a boolean is refused")
    rejects(entry(attributes=[1] * 17), "more attribute masks than a model has copies is refused")
    rejects(entry(shapes="5"), "enabled shapes that are not a number are refused")
    rejects(entry(shapes=1 << 32), "a shape mask wider than the game's 32 bits is refused")


def check_queue(context):
    server = module("instant_edit.server")
    status = server._status_payload()
    require(server.CHARACTER_IMPORT_CAPABILITY in status["capabilities"] and status["pendingImports"] == 0,
            "the add-on tells the plugin it takes character sends, and how many imports are pending")
    base = {
        "schema": "instant-edit.context", "version": 1, "pluginInstanceId": "plugin-instance",
        "contextId": "queue-context", "importId": "queue-import", "capability": "capability",
        "filePath": r"C:\Temp\instant-edit-import.mdl", "sourceGamePath": "chara/equipment/e0001/model/c0801e0001_top.mdl",
        "objectIndex": 0, "displayName": "Queue Model", "callbackPort": 42428,
        "targetFilePath": r"D:\Penumbra\SourceMod\models\original.mdl", "managedDestination": r"D:\Penumbra\SourceMod\models",
        "sourceModDirectory": "SourceModDirectory", "sourceModName": "Source Mod", "sourceModRootPath": r"D:\Penumbra\SourceMod",
        "targetRelativePath": "Files/models/original.mdl", "resourceManifestVersion": 0, "resourceManifestStatus": "capture_failed",
    }
    validated = server._ImportHandler._validate_import({**base, "character": entry()})
    require(validated["character"]["sendId"] == SEND_A and server._ImportHandler._validate_import(base)["character"] is None,
            "an import's character entry is validated and kept")
    diagnostics = module("instant_edit.diagnostics")
    try:
        server._ImportHandler._validate_import({**base, "character": entry(role="pet")})
    except diagnostics.BridgeRequestError as error:
        require(error.code == "invalid_character", "an import with an invalid character entry is refused")
    else:
        raise AssertionError("an invalid character entry was accepted")

    calls = []
    fake_ops = SimpleNamespace(
        xiv_ie=SimpleNamespace(instant_import=lambda *args, **kwargs: calls.append(kwargs) or {"FINISHED"}),
        object=bpy.ops.object)
    animation = module("instant_edit.animation")
    take = animation.Take(
        kind="recording", name="Queued pose", target_object="Missing", key_scale=False, loop=False, plugin_version="2.0.0",
        bones=("n_root",), parents=np.array([-1]), reference=np.array([transform()], dtype=np.float64),
        times=np.array([0.0]), samples=np.array([[transform()]], dtype=np.float64))
    job = {"take": take, "done": threading.Event(), "result": None, "failure": None}
    with patch.object(server, "bpy", SimpleNamespace(context=bpy.context, ops=fake_ops, app=bpy.app)):
        server._import_queue.put_nowait({**validated, "cacheJobDirectory": ""})
        server._import_queue.put_nowait({**validated, "contextId": "queue-context-2", "cacheJobDirectory": ""})
        server._animation_queue.put_nowait(job)
        require(server._status_payload()["pendingImports"] == 2, "queued imports are counted as pending")
        server.poll_import_queue()
        require(len(calls) == 1 and not job["done"].is_set() and server._status_payload()["pendingImports"] == 1,
                "each poll runs one import, and animations wait while imports are pending")
        server.poll_import_queue()
        require(len(calls) == 2 and not job["done"].is_set() and server._status_payload()["pendingImports"] == 0,
                "the next import runs on the next poll")
        server.poll_import_queue()
    require(job["done"].is_set() and job["failure"] is not None,
            "an animation queued after imports is keyed once they are done")
    require(json.loads(calls[0]["character"])["sendId"] == SEND_A,
            "the queued import hands its character entry to the import operator")

    # An export taking its steps holds on to the scene: the queue leaves everything until it ends.
    steps = module("instant_edit.steps")
    calls.clear()
    job["done"].clear()
    with patch.object(server, "bpy", SimpleNamespace(context=bpy.context, ops=fake_ops, app=bpy.app)):
        with patch.object(steps, "_running", True):
            server._animation_queue.put_nowait(job)
            server.poll_import_queue()
            server._import_queue.put_nowait({**validated, "cacheJobDirectory": ""})
            server.poll_import_queue()
            require(not calls and not job["done"].is_set() and server._status_payload()["pendingImports"] == 1,
                    "imports and animations wait while an export takes its steps")
            steps.RunExportSteps.cancel(SimpleNamespace(), None)
            require(not steps.running(), "a run Blender ended itself, by opening another file, no longer counts as one")
        server.poll_import_queue()
        server.poll_import_queue()
    require(len(calls) == 1 and job["done"].is_set(), "and run once the export has ended")


def check_mode_kept(context):
    """A send leaves the user where they were: on the same object, in its mode, with an undo step for
    the import; an object the import removed is left alone."""
    server = module("instant_edit.server")
    operators = module("operators")
    triangle = [Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))]
    mesh = mesh_object("Being Edited", triangle, {})
    armature = bpy.data.objects.new("Being Posed", bpy.data.armatures.new("Being Posed"))
    context.scene.collection.objects.link(armature)
    outcome = {"result": {"FINISHED"}, "removes": None}
    modes, undo_steps, failures = [], [], []

    def fake_import(*_args, **_kwargs):
        modes.append(context.mode)
        if outcome["removes"] is not None:
            bpy.data.objects.remove(outcome["removes"], do_unlink=True)
        return outcome["result"]

    def fake_files(*_args, **_kwargs):
        operators.XIVIE_OT_simple_import.last_report = ("INFO", "Imported")
        return fake_import()

    fake_ops = SimpleNamespace(
        xiv_ie=SimpleNamespace(instant_import=fake_import, simple_import=fake_files), object=bpy.ops.object,
        ed=SimpleNamespace(undo_push=lambda message: undo_steps.append((message, context.mode))))

    def send(obj, mode, *, background=False, files=False):
        """Import with ``obj`` active in ``mode``; returns (the mode and object afterwards, the undo steps)."""
        for other in tuple(context.selected_objects):
            other.select_set(False)
        obj.select_set(True)
        context.view_layer.objects.active = obj
        bpy.ops.object.mode_set(mode=mode)
        modes.clear()
        undo_steps.clear()
        with patch.object(server, "bpy", SimpleNamespace(
                context=context, ops=fake_ops, app=SimpleNamespace(background=background), data=bpy.data)), \
                patch.object(server, "_notify_import_failure", lambda _data, failure: failures.append(failure)):
            if files:
                server._process_import_files({"files": [Path("C:/Models/ring.mdl")], "done": threading.Event()})
            else:
                server._import_queue.put_nowait({"cacheJobDirectory": ""})
                server._run_queued_import(server._import_queue.get_nowait())
        active = context.view_layer.objects.active
        after = (context.mode, active.name if active is not None else "")
        if context.mode != "OBJECT":
            bpy.ops.object.mode_set(mode="OBJECT")
        return after, list(undo_steps)

    step = server.IMPORT_UNDO_MESSAGE
    for obj, mode, shown in ((mesh, "EDIT", "EDIT_MESH"), (mesh, "SCULPT", "SCULPT"), (armature, "POSE", "POSE")):
        for files in (False, True):
            after, recorded = send(obj, mode, files=files)
            require(modes == ["OBJECT"] and after == (shown, obj.name) and not failures,
                    f"{'files' if files else 'a model'} sent in {shown} import in Object Mode, then the user is back in {shown}")
            require(recorded == [(step, "OBJECT"), ("Return to Mode", shown)],
                    f"and the import and the return each have an undo step {recorded}")
    require(send(mesh, "OBJECT") == (("OBJECT", mesh.name), [(step, "OBJECT")]),
            "a model sent in Object Mode gets one undo step")
    require(send(mesh, "EDIT", background=True) == (("EDIT_MESH", mesh.name), []),
            "without a window no undo step is recorded")
    outcome["result"] = {"CANCELLED"}
    require(send(mesh, "EDIT") == (("EDIT_MESH", mesh.name), []) and len(failures) == 1,
            "a refused import goes back to the mode too, and records no undo step")
    failures.clear()
    outcome.update(result={"FINISHED"}, removes=mesh)
    require(send(mesh, "EDIT") == (("OBJECT", ""), [(step, "OBJECT")]) and not failures,
            "an import that replaced the edited object stays in Object Mode")


def check_replaced_previews(context, importer, folder):
    """A new send frees the preview materials and images of the send it replaces, and nothing the user
    made, renamed, gave a fake user, painted on or uses elsewhere; paint counts as an edit."""
    preview = module("instant_edit.material_preview")
    character = module("instant_edit.character")
    triangle = [Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))]
    pixels = Path(folder) / "texture.rgba"
    pixels.write_bytes(bytes(range(64)))
    own_mesh = mesh_object("User Mesh", triangle, {})

    def send(send_id, context_id):
        return importer.run(
            context_id, entry(send_id=send_id, key="Previewed@73", name="Previewed"), bones=["j_kao"],
            skeleton=payload(CHARACTER), vertices=triangle, groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]},
            name=context_id)

    def previewed(name):
        texture = preview.PreviewTexture("diffuse", 0, 0, f"{name}.tex", pixels, 4, 4, 0, "sRGB")
        material = preview.PreviewMaterial(name, name, "skin.shpk", "", [], [], None, [texture])
        package = preview.PreviewPackage(Path(folder), Path(folder), {preview._material_key(name): material})
        created = preview.create_preview_material(name, (1, 1, 1, 1), package, "Ring Mod")
        return created, package.created_images[0]

    result, mesh = send("8" * 32, "Preview One")
    kinds = ("replaced", "renamed", "fake", "elsewhere", "image")
    made = {kind: previewed(f"mt_{kind}.mtrl") for kind in kinds}
    own_material, own_image = bpy.data.materials.new("User Material"), bpy.data.images.new("User Image", 4, 4)
    own_material.use_nodes = True
    copied = made["replaced"][0].copy()
    for material in (*(pair[0] for pair in made.values()), own_material, copied):
        mesh.data.materials.append(material)
    made["renamed"][0].name = "Keep This"
    made["fake"][0].use_fake_user = True
    own_mesh.data.materials.append(made["elsewhere"][0])
    # The user's own material shows a preview's image and one of their own.
    for image in (made["image"][1], own_image):
        own_material.node_tree.nodes.new("ShaderNodeTexImage").image = image
    names = {kind: tuple(item.name for item in pair) for kind, pair in made.items()}
    copied_name = copied.name
    # Material slots count as an edit; the scripted import replaces without asking.
    result, _mesh = send("9" * 32, "Preview Two")
    materials, images = bpy.data.materials, bpy.data.images
    require(result == {"FINISHED"} and names["replaced"][0] not in materials and names["image"][0] not in materials,
            "replacing a send removes its preview materials")
    require(all(names[kind][0] in materials for kind in ("renamed", "fake", "elsewhere")) and copied_name in materials
            and "User Material" in materials,
            "but keeps one the user renamed, copied, gave a fake user or uses elsewhere, and their own")
    require(all(names[kind][1] in images for kind in ("renamed", "fake", "elsewhere", "image")) and "User Image" in images,
            "and every image a kept material shows")
    copied = materials[copied_name]
    materials.remove(copied)
    require(images[names["replaced"][1]].users == 0, "the copy was the last user of its preview's image")

    _result, mesh = send("a1" * 16, "Preview Three")
    material, image = previewed("mt_alone.mtrl")
    mesh.data.materials.append(material)
    material_name, image_name = material.name, image.name
    send("b1" * 16, "Preview Four")
    require(material_name not in materials and image_name not in images,
            "the images only a removed preview material showed go with it")

    _result, mesh = send("c1" * 16, "Preview Five")
    painted, packed = previewed("mt_painted.mtrl"), previewed("mt_packed.mtrl")
    for material, _image in (painted, packed):
        mesh.data.materials.append(material)
    character.stamp_fingerprints([mesh])

    def edited():
        return character.edited_in_previous(
            context.scene, character.CharacterImport("d1" * 16, "Previewed@73", "", "body", "Skeleton"))

    def paint(image):
        image.pixels.foreach_set([(index * 37 % 101) / 100 for index in range(64)])
        image.update()

    require(not edited(), "a mesh with untouched preview images is no edit")
    paint(packed[1])
    packed[1].pack()
    require(edited() == [mesh.name], "a preview image painted on and packed counts as an edit")
    character.stamp_fingerprints([mesh])
    paint(painted[1])
    require(edited() == [mesh.name], "and so does one painted on and not packed")
    names = [item.name for pair in (painted, packed) for item in pair]
    send("d1" * 16, "Preview Six")
    require(names[0] in materials and names[1] in images, "a preview image the user painted on stays, with its material")
    require(names[2] in materials and names[3] in images, "and one painted on and packed")
    require(materials[names[0]].use_fake_user and materials[names[2]].use_fake_user,
            "both with a fake user, so saving the file keeps them")


def check_send(context, importer):
    """Send A: two body models and a weapon; returns the send's armature and meshes."""
    character = module("instant_edit.character")
    ops = module("instant_edit.ops")
    expected = rigid_model(CHARACTER)
    kao = expected["j_kao"].translation
    skeleton = payload(CHARACTER)
    decoy = bpy.data.objects.new("Skeleton", bpy.data.armatures.new("Skeleton"))
    context.scene.collection.objects.link(decoy)

    result, top = importer.run(
        "context-top", entry(), bones=["j_kao", "j_sebo_a"], skeleton=skeleton, name="Top",
        vertices=[kao + Vector((0.02, 0, 0)), kao + Vector((0, 0.03, 0.01)), kao + Vector((0, 0, 0.05))],
        groups={"j_kao": [(0, 1.0), (1, 0.5)], "j_sebo_a": [(1, 0.5), (2, 1.0)]})
    armature = character.body_armature(context.scene, SEND_A)
    require(result == {"FINISHED"} and armature is not None and armature.name == "Skeleton.001",
            "the send's first import builds its armature, named as the plugin asks when the name is free")
    require(set(armature.data.bones.keys()) == {name for name, _, _ in CHARACTER}
            and max(max_difference(armature.data.bones[name].matrix_local, expected[name]) for name, _, _ in CHARACTER) < 1e-5,
            "the armature has every bone of the character's skeleton at its rest pose, hair bones included")
    require(top.parent == armature and any(m.type == "ARMATURE" and m.object == armature for m in top.modifiers)
            and armature.hide_get(), "the first model is bound to the send's hidden armature")

    extra_vertices = [kao + Vector((0.1, 0.1, 0.0)), kao + Vector((0.12, 0.1, 0.02)), kao + Vector((0.1, 0.14, 0.0))]
    result, hair = importer.run(
        "context-hair", entry(), bones=["j_ex_h0114_ke_f", "iv_hair_extra", "j_kao"], skeleton=skeleton, name="Hair",
        vertices=extra_vertices, groups={"j_ex_h0114_ke_f": [(0, 1.0)], "iv_hair_extra": [(1, 1.0), (2, 1.0)], "j_kao": [(2, 0.2)]})
    armatures = [obj for obj in context.scene.objects if obj.type == "ARMATURE" and obj.get(character.SEND_PROPERTY) == SEND_A]
    added = armature.data.bones.get("iv_hair_extra")
    centre = (extra_vertices[1] + extra_vertices[2]) / 2
    require(result == {"FINISHED"} and armatures == [armature] and hair.parent == armature,
            "later models of the send bind to the same armature")
    require(added is not None and (added.head_local - centre).length < 1e-5 and added.parent.name == "j_kao"
            and armature.hide_get(),
            "a bone a later model weights that the armature lacks is added at its vertices, and the armature stays hidden")

    weapon_vertices = [Vector((0.0, 0.0, 0.1)), Vector((0.02, 0.0, 0.3)), Vector((0.0, 0.03, 0.5))]
    result, weapon = importer.run(
        "context-weapon", entry(role="weapon", attach={"bone": "n_buki_r", "offset": WEAPON_OFFSET}),
        bones=["n_root", "j_buki"], skeleton=payload(WEAPON), name="Weapon",
        vertices=weapon_vertices, groups={"n_root": [(0, 1.0)], "j_buki": [(1, 1.0), (2, 1.0)]})
    weapon_armature = weapon.parent
    require(result == {"FINISHED"} and weapon_armature is not None and weapon_armature != armature
            and weapon_armature.get(character.ROLE_PROPERTY) == "weapon"
            and weapon_armature.parent == armature and weapon_armature.parent_type == "BONE"
            and weapon_armature.parent_bone == "n_buki_r",
            "a weapon gets an armature of its own, hung from the bone that holds it")
    rest_place = armature.matrix_world @ armature.data.bones["n_buki_r"].matrix_local @ game_matrix(WEAPON_OFFSET) @ K.inverted()
    require(max_difference(weapon_armature.matrix_world, rest_place) < 1e-5,
            "the weapon sits where the game shows it on that bone")
    holder = character.character_collection(context.scene, character.CharacterImport(SEND_A, KEY, "", "body", "Skeleton"),
                                            create=False)
    require(holder is not None and {child.name for child in holder.children} >= {
        c.name for c in bpy.data.collections if c.get("context_id") in ("context-top", "context-hair", "context-weapon")}
        and len(holder.children) == 3 and armature.name in holder.objects,
        "the send's model collections and armature live in one collection for the character")
    refs = {ref.context_id for ref in ops._valid_export_contexts(context)}
    problems = []
    for context_id in ("context-top", "context-hair", "context-weapon"):
        try:
            module("instant_edit.context").validate_context(context_id, context.scene)
        except Exception as error:
            problems.append(f"{context_id}: {error}")
    require({"context-top", "context-hair", "context-weapon"} <= refs,
            f"each model keeps its own Instant Edit context, valid for Quick Export {problems or ''}")
    return armature, top, hair, weapon, weapon_vertices


def check_weapon_follows(context, armature, weapon, weapon_vertices):
    pose_bone = armature.pose.bones["n_buki_r"]
    pose_bone.rotation_mode = "QUATERNION"
    pose_bone.rotation_quaternion = Quaternion((1, 0, 0), math.radians(30))
    context.view_layer.update()
    placed = armature.matrix_world @ pose_bone.matrix @ game_matrix(WEAPON_OFFSET) @ K.inverted()
    positions = evaluated_positions(weapon)
    require(max((positions[i] - placed @ weapon_vertices[i]).length for i in range(len(weapon_vertices))) < 1e-5,
            "the weapon follows its bone when the character is posed")
    return pose_bone


def check_weapon_export(addon, context, weapon, weapon_armature, weapon_vertices):
    """A hung weapon exports its own vertex positions, not its place in the character's hand."""
    export_module = importlib.import_module(f"{addon.__name__}.mesh.export")
    model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
    importer = importlib.import_module(f"{addon.__name__}.io.model")
    mesh = weapon.data
    uv = mesh.uv_layers.new(name="uv0")
    uv.uv.foreach_set("vector", [0.5] * (2 * len(mesh.loops)))
    colour = mesh.color_attributes.new(name="vc0", type="FLOAT_COLOR", domain="CORNER")
    colour.data.foreach_set("color", [1.0] * (4 * len(mesh.loops)))
    mesh.materials.append(bpy.data.materials.new("WeaponMaterial"))
    context.scene.xiv_ie_settings.model_format = "MDL"
    hung = weapon_armature.matrix_world.copy()
    with tempfile.TemporaryDirectory(prefix="xiv-ie-character-") as folder:
        target = Path(folder) / "weapon"
        export_module.export_result(target, "MDL", export_objects=[weapon])
        model = model_module.XIVModel.from_file(str(target) + ".mdl")
        imported = importer.ModelImport.from_file(str(target) + ".mdl", "Weapon Roundtrip", select_objects=False)
        positions = sorted({tuple(round(c, 5) for c in v.co) for obj in imported for v in obj.data.vertices})
        for obj in imported:
            bpy.data.objects.remove(obj, do_unlink=True)
    original = sorted({tuple(round(c, 5) for c in co) for co in weapon_vertices})
    require(set(model.bones) == {"n_root", "j_buki"} and len(positions) == len(original) and
            max((Vector(a) - Vector(b)).length for a, b in zip(positions, original)) < 1e-4,
            "a weapon hung from a character bone exports at the origin, where its own skeleton puts it")
    require(max_difference(weapon_armature.matrix_world, hung) < 1e-6 and weapon_armature.parent_bone == "n_buki_r",
            "the export hangs the weapon back on its bone afterwards")


def check_pose(context, armature):
    animation = module("instant_edit.animation")
    bones = CHARACTER[:4]
    frame = [transform(values[0:3], quat((1, 0.2, 0), 25) if name == "j_sebo_a" else values[3:7])
             for name, _parent, values in bones]
    header = {
        "schema": "instant-edit.animation", "version": 1, "pluginVersion": "2.0.0", "kind": "recording",
        "name": "Pose", "targetObject": "Skeleton", "targetCharacter": SEND_A, "keyScale": False, "loop": False,
        "source": {}, "bones": [{"name": name, "parent": parent, "reference": values} for name, parent, values in bones],
        "times": [0.0],
    }
    encoded = json.dumps(header).encode("utf-8")
    body = bytearray(b"XIEA") + (1).to_bytes(4, "little") + len(encoded).to_bytes(4, "little") + encoded
    body += bytes((-len(body)) % 4)
    body += np.asarray([frame], dtype="<f4").tobytes()
    scene = context.scene
    scene.frame_start, scene.frame_end, scene.frame_current = 1, 120, 40
    decoy = bpy.data.objects["Skeleton"]
    context.view_layer.objects.active = decoy
    take = animation.parse_take(bytes(body))
    result = animation.apply_take(take, context)
    require(take.target_character == SEND_A and result["armature"] == armature.name,
            "a pose sent for a character send is keyed on its armature, not the object named Skeleton or the active one")
    require(scene.frame_end == 120 and armature.animation_data.action is not None,
            "a single-frame pose keeps the scene's frame range")
    expected = rigid_model([(name, parent, values) for (name, parent, _), values in zip(bones, frame)])
    context.view_layer.update()
    require(max_difference(armature.pose.bones["j_sebo_a"].matrix, expected["j_sebo_a"]) < 1e-4,
            "the pose moves the character's bones")
    header["targetCharacter"] = "d" * 32
    encoded = json.dumps(header).encode("utf-8")
    body = bytearray(b"XIEA") + (1).to_bytes(4, "little") + len(encoded).to_bytes(4, "little") + encoded
    body += bytes((-len(body)) % 4)
    body += np.asarray([frame], dtype="<f4").tobytes()
    try:
        animation.apply_take(animation.parse_take(bytes(body)), context)
    except animation.AnimationApplyError as error:
        require(error.code == "animation_character_missing",
                "a pose for a send that is not in the scene is refused instead of keyed elsewhere")
    else:
        raise AssertionError("a pose for a missing send was keyed")


def check_replace(context, importer):
    character = module("instant_edit.character")
    revocation = module("instant_edit.revocation")
    single_result, single = importer.run(
        "context-single", None, bones=["j_kao"], skeleton=payload(CHARACTER), name="Single",
        vertices=[Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))], groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]})
    holder_a = next(c for c in bpy.data.collections if c.get(character.SEND_PROPERTY) == SEND_A
                    and c.get(character.KIND_PROPERTY) == "character")
    keepsake = bpy.data.objects.new("User Keepsake", None)
    holder_a.objects.link(keepsake)
    other_result, _other = importer.run(
        "context-other", entry(send_id=SEND_C, key="Someone Else@73", name="Someone Else"), bones=["j_kao"],
        skeleton=payload(CHARACTER), name="Other", vertices=[Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))],
        groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]})
    other_armature = character.body_armature(context.scene, SEND_C)
    require(other_armature.name != "Skeleton", "another character's armature doesn't take a name that is in use")
    # Part of the previous send is selected and active, as after clicking it to look at it; the
    # replacement removes it while the import runs.
    previous = next(obj for obj in context.view_layer.objects if obj.get(character.SEND_PROPERTY) == SEND_A)
    for obj in tuple(context.selected_objects):
        obj.select_set(False)
    previous.select_set(True)
    context.view_layer.objects.active = previous
    queued, scheduled = [], []
    previous_objects = {obj.name for obj in bpy.data.objects if obj.get(character.SEND_PROPERTY) == SEND_A}
    previous_collections = {c.name for c in bpy.data.collections if c.get(character.SEND_PROPERTY) == SEND_A}
    with patch.object(revocation, "revocation_records", lambda collections: [
            {"contextId": c.get("context_id")} for c in collections]), \
            patch.object(revocation, "queue_revocation_records", lambda records: queued.extend(
                r["contextId"] for r in records) or len(records)), \
            patch.object(revocation, "schedule_revocations", lambda: scheduled.append(True)):
        failed, _failed_mesh = importer.run(
            "context-top-b-failed", entry(send_id=SEND_B), bones=["j_kao"], skeleton=payload(CHARACTER),
            name="Top B Failed", vertices=[Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))],
            groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]}, fail_armature=True)
        require(failed == {"CANCELLED"} and not queued and not scheduled
                and {obj.name for obj in bpy.data.objects if obj.get(character.SEND_PROPERTY) == SEND_A} == previous_objects
                and {c.name for c in bpy.data.collections if c.get(character.SEND_PROPERTY) == SEND_A} == previous_collections
                and {"context-top", "context-hair", "context-weapon"} <= {c.get("context_id") for c in bpy.data.collections}
                and "User Keepsake" in holder_a.objects
                and not any(c.get(character.SEND_PROPERTY) == SEND_B for c in bpy.data.collections),
                "a new send whose model fails to bind leaves the previous send and its contexts as they were")
        result, new_top = importer.run(
            "context-top-b", entry(send_id=SEND_B), bones=["j_kao"], skeleton=payload(CHARACTER), name="Top B",
            vertices=[Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))], groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]})
    names = {obj.name for obj in bpy.data.objects}
    require(result == {"FINISHED"} and single_result == {"FINISHED"} and other_result == {"FINISHED"},
            "the imports around the replacement succeed")
    require(context.view_layer.objects.active is None and not context.selected_objects,
            "a replaced object that was selected doesn't fail the import; nothing removed stays selected")
    require(not any(obj.get(character.SEND_PROPERTY) == SEND_A for obj in bpy.data.objects)
            and not any(c.get("context_id") in ("context-top", "context-hair", "context-weapon") for c in bpy.data.collections),
            "a new send of the character removes the previous send's armatures, models and model collections")
    require(not any(c.get(character.SEND_PROPERTY) == SEND_A for c in bpy.data.collections),
            "and the previous send's character collection")
    require(sorted(queued) == ["context-hair", "context-top", "context-weapon"] and scheduled,
            "the plugin is told to forget the replaced contexts")
    require("User Keepsake" in names and bpy.data.objects["User Keepsake"].name in context.scene.collection.objects,
            "an object someone put into the replaced send's collection moves to the scene instead")
    require(single.name in names and any(c.get("context_id") == "context-single" for c in bpy.data.collections)
            and character.body_armature(context.scene, SEND_C) is not None,
            "single imports and other characters' sends stay")
    new_armature = character.body_armature(context.scene, SEND_B)
    require(new_top.parent is not None and new_top.parent == new_armature,
            "the new send builds its own armature")
    holder_b = character.character_collection(context.scene, character.CharacterImport(SEND_B, KEY, "", "body", "Skeleton"),
                                              create=False)
    require(new_armature.name == "Skeleton.001" and holder_b.name == "XIV Instant Edit Character [Firstname Lastname]",
            "the new send takes the names the previous one held while it was built")


SEND_G = "1" * 32
SEND_H = "2" * 32
SEND_I = "3" * 32
EDIT_KEY = "Edited Person@73"


def check_edited_send(context, importer):
    """A new send asks before it replaces a send whose meshes were edited (positions, weights, Edit
    Mode edits, UVs, colours, shape keys, materials), keeps the old send when nobody answers, and
    revokes the old contexts once the new import has gone through, or when it fails after removing
    them."""
    character = module("instant_edit.character")
    server = module("instant_edit.server")
    ops = module("instant_edit.ops")
    revocation = module("instant_edit.revocation")
    triangle = [Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))]
    weights = {"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]}

    def send(send_id, context_id, name):
        return importer.run(context_id, entry(send_id=send_id, key=EDIT_KEY, name="Edited Person"), bones=["j_kao"],
                            skeleton=payload(CHARACTER), name=name, vertices=triangle, groups=weights)

    def asked(send_id):
        return character.from_property(character.to_property(character.parse_request(
            entry(send_id=send_id, key=EDIT_KEY, name="Edited Person"))))

    _result, mesh = send(SEND_G, "context-edit-g", "Edit G")
    new_character = asked(SEND_H)
    require(bool(mesh.get(character.FINGERPRINT_PROPERTY)) and not character.edited_in_previous(context.scene, new_character),
            "an imported mesh carries its fingerprint, and an untouched send asks nothing")
    mesh.data.vertices[0].co.z += 0.5
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name], "a moved vertex counts as an edit")
    mesh.data.vertices[0].co.z -= 0.5
    require(not character.edited_in_previous(context.scene, new_character), "putting the vertex back is no edit")
    mesh.vertex_groups["j_kao"].add([0], 0.5, "REPLACE")
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name], "a changed weight counts as an edit")
    mesh.vertex_groups["j_kao"].add([0], 1.0, "REPLACE")
    require(not character.edited_in_previous(context.scene, new_character), "putting the weight back is no edit")

    # A mesh in Edit Mode counts as edited, since Edit Mode holds its edits until it is left.
    for obj in tuple(context.selected_objects):
        obj.select_set(False)
    mesh.select_set(True)
    context.view_layer.objects.active = mesh
    bpy.ops.object.mode_set(mode="EDIT")
    try:
        edit_mesh = bmesh.from_edit_mesh(mesh.data)
        edit_mesh.verts.ensure_lookup_table()
        edit_mesh.verts[0].co.z += 0.5
        bmesh.update_edit_mesh(mesh.data)
        require(character.edited_in_previous(context.scene, new_character) == [mesh.name],
                "a vertex moved in Edit Mode counts as an edit before Edit Mode is left")
    finally:
        bpy.ops.object.mode_set(mode="OBJECT")
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name],
            "and after it is left")
    mesh.data.vertices[0].co.z -= 0.5
    require(not character.edited_in_previous(context.scene, new_character), "putting that vertex back is no edit")

    # UVs, colours, shape keys and materials count too; turning a shape key on doesn't.
    mesh.data.uv_layers.new(name="uv0")
    mesh.data.color_attributes.new(name="vc0", type="FLOAT_COLOR", domain="CORNER")
    mesh.shape_key_add(name="Basis")
    mesh.shape_key_add(name="shp_edit")
    mesh.data.normals_split_custom_set([(0.0, 0.6, 0.8)] * 3)
    mesh.data.materials.append(bpy.data.materials.new("Edited Send Material"))
    other_material = bpy.data.materials.new("Edited Send Other Material")
    character.stamp_fingerprints([mesh])
    require(not character.edited_in_previous(context.scene, new_character), "a restamped mesh counts as unedited")

    def uv_point():
        return mesh.data.uv_layers["uv0"].uv[0]

    def colour_point():
        return mesh.data.color_attributes["vc0"].data[0]

    def shape_point():
        return mesh.data.shape_keys.key_blocks["shp_edit"].data[0]

    def slot():
        return mesh.material_slots[0]

    for label, read, write, value in (
            ("a moved UV", lambda: tuple(uv_point().vector), lambda v: setattr(uv_point(), "vector", v), (0.25, 0.75)),
            ("a painted colour", lambda: tuple(colour_point().color), lambda v: setattr(colour_point(), "color", v),
             (0.2, 0.4, 0.6, 1.0)),
            ("a sculpted shape key", lambda: tuple(shape_point().co), lambda v: setattr(shape_point(), "co", v),
             (0.3, 0.3, 1.3)),
            ("a swapped material", lambda: slot().material, lambda v: setattr(slot(), "material", v), other_material)):
        was = read()
        write(value)
        require(character.edited_in_previous(context.scene, new_character) == [mesh.name], f"{label} counts as an edit")
        write(was)
        require(not character.edited_in_previous(context.scene, new_character), f"undoing {label} is no edit")

    # What the object itself holds: its attributes, its transform and the IDs in its name.
    stamp, name = mesh.get(character.FINGERPRINT_PROPERTY), mesh.name

    def attribute(value):
        if value:
            mesh["atr_tv_a"] = True
        else:
            del mesh["atr_tv_a"]

    changes = (
        ("an added attribute", attribute, True, False),
        ("a mesh moved in Object Mode", lambda x: setattr(mesh, "location", (x, 0.0, 0.0)), 0.25, -0.0),
        ("another part number", lambda text: setattr(mesh, "name", text), "0.1 Edit G", name),
        ("another part number at the end", lambda text: setattr(mesh, "name", text), "Edit G 0.1", name))
    for label, write, value, was in changes:
        write(value)
        require(character.edited_in_previous(context.scene, new_character) == [mesh.name], f"{label} counts as an edit")
        mesh[character.FINGERPRINT_PROPERTY] = character.mesh_fingerprint(mesh, "2:")
        write(was)
        require(not character.edited_in_previous(context.scene, new_character),
                f"a mesh the add-on before stamped is compared without {label}")
        mesh[character.FINGERPRINT_PROPERTY] = stamp
        require(not character.edited_in_previous(context.scene, new_character), f"undoing {label} is no edit")
    for same_ids in ("0.0 Edit G.001", "Edit G 0.0", "Edit G.001 0.0", "0.0 Another Name"):
        mesh.name = same_ids
        require(mesh.name == same_ids and not character.edited_in_previous(context.scene, new_character),
                f"the same part number in another name is no edit ({same_ids})")
    mesh.name = name

    # Custom normals, sharp edges and modifiers count, and so does the armature the mesh follows.
    normals = [tuple(normal.vector) for normal in mesh.data.corner_normals]
    mesh.data.normals_split_custom_set([(0.6, 0.0, 0.8), *normals[1:]])
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name], "a changed normal counts as an edit")
    mesh[character.FINGERPRINT_PROPERTY] = character.mesh_fingerprint(mesh, "")
    mesh.data.normals_split_custom_set([(0.0, 0.6, 0.8)] * 3)
    bevel = mesh.modifiers.new("Bevel", "BEVEL")
    require(not character.edited_in_previous(context.scene, new_character),
            "a mesh an older add-on stamped is compared by that add-on's rule")
    mesh.data.vertices[0].co.z += 0.5
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name],
            "which still sees a moved vertex")
    mesh.data.vertices[0].co.z -= 0.5
    mesh[character.FINGERPRINT_PROPERTY] = stamp
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name], "an added modifier counts as an edit")
    mesh.modifiers.remove(bevel)
    require(not character.edited_in_previous(context.scene, new_character), "removing it is no edit")
    mesh.data.edges[0].use_edge_sharp = not mesh.data.edges[0].use_edge_sharp
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name], "a marked edge counts as an edit")
    mesh.data.edges[0].use_edge_sharp = not mesh.data.edges[0].use_edge_sharp
    armature, other_armature = mesh.parent, bpy.data.objects.new("Other Rig", bpy.data.armatures.new("Other Rig"))
    mesh.modifiers[0].object = other_armature
    require(character.edited_in_previous(context.scene, new_character) == [mesh.name], "another armature counts as an edit")
    mesh.modifiers[0].object = armature

    # The armature's rest pose counts; its name, its pose and a look into Edit Mode don't.
    armature_name = armature.name
    armature.name = "Renamed Rig"
    armature.pose.bones["j_kao"].location = (0.1, 0.2, 0.3)

    def edit_bones(change=None):
        context.view_layer.objects.active = armature
        armature.hide_set(False)
        bpy.ops.object.mode_set(mode="EDIT")
        if change is not None:
            change(armature.data.edit_bones)
        inside = character.edited_in_previous(context.scene, new_character)
        bpy.ops.object.mode_set(mode="OBJECT")
        armature.hide_set(True)
        return inside, character.edited_in_previous(context.scene, new_character)

    require(not character.edited_in_previous(context.scene, new_character), "a renamed and posed armature is no edit")
    require(edit_bones() == ([armature.name], []), "an armature counts as edited while in Edit Mode, not after a mere look")

    def move(offset):
        def change(bones):
            bones["j_kao"].head.x += offset
            bones["j_kao"].tail.x += offset
        return change

    require(edit_bones(move(0.05))[1] == [armature.name], "a moved bone counts as an edit")
    character.stamp_fingerprints([mesh])
    require(character.edited_in_previous(context.scene, new_character) == [armature.name],
            "a later model of the send doesn't hide the edit")
    require(edit_bones(move(-0.05))[1] == [], "putting the bone back is no edit")
    require(edit_bones(lambda bones: setattr(bones.new("j_ex_hair_a"), "tail", (0, 0, 1)))[1] == [armature.name],
            "an added bone counts as an edit")
    require(edit_bones(lambda bones: bones.remove(bones["j_ex_hair_a"]))[1] == [], "removing it is no edit")
    armature.name = armature_name
    armature.pose.bones["j_kao"].location = (0, 0, 0)
    mesh.data.shape_keys.key_blocks["shp_edit"].value = 0.7
    require(not character.edited_in_previous(context.scene, new_character), "turning a shape key on is no edit")
    for active_key in (0, 1):
        mesh.active_shape_key_index = active_key
        bpy.ops.object.mode_set(mode="EDIT")
        bpy.ops.object.mode_set(mode="OBJECT")
        require(not character.edited_in_previous(context.scene, new_character),
                f"leaving Edit Mode on shape key {active_key} without a change is no edit")
    mesh.active_shape_key_index = 0
    mesh.data.vertices[0].co.z += 0.5

    # The queue asks once, waits for the answer, then runs or refuses the import.
    data = {"character": character.parse_request(entry(send_id=SEND_H, key=EDIT_KEY, name="Edited Person"))}
    questions, ran, refused = [], [], []
    with patch.object(server, "_ask_replace", lambda send_id: questions.append(send_id) or True), \
            patch.object(server, "_run_queued_import", ran.append), \
            patch.object(server, "_refuse_queued_import", refused.append):
        server._import_queue.put_nowait(data)
        server.poll_import_queue()
        server.poll_import_queue()
        require(questions == [SEND_H] and not ran and not refused and server._held_import is not None,
                "a send over edited meshes is asked about once, and the import waits for the answer")
        require(server._status_payload()["waitingForAnswer"] is True, "and the status tells the plugin Blender waits for it")
        ops.ConfirmReplaceSend.cancel(SimpleNamespace(send_id=SEND_H), None)
        server.poll_import_queue()
        require(server._status_payload()["waitingForAnswer"] is False, "until the question is answered")
        require(refused == [data] and not ran and server._held_import is None,
                "declining refuses the import and leaves the previous send")
        require(any(obj.get(character.SEND_PROPERTY) == SEND_G for obj in bpy.data.objects),
                "and the edited meshes are still there")
        data = {"character": character.parse_request(entry(send_id=SEND_I, key=EDIT_KEY, name="Edited Person"))}
        server._import_queue.put_nowait(data)
        server.poll_import_queue()
        bpy.ops.xiv_ie.confirm_replace_send("EXEC_DEFAULT", send_id=SEND_I)
        server.poll_import_queue()
        require(ran == [data] and questions == [SEND_H, SEND_I], "confirming runs the import")
        # No answer in time keeps the previous send: every model of the new send is refused, and
        # a late answer changes nothing.
        unanswered = "5" * 32
        first_model, second_model = (
            {"character": character.parse_request(entry(send_id=unanswered, key=EDIT_KEY, name="Edited Person"))}
            for _ in range(2))
        server._import_queue.put_nowait(first_model)
        server._import_queue.put_nowait(second_model)
        server.poll_import_queue()
        require(server._held_import is not None and server._held_import[0] is first_model and not ran[1:],
                "the unanswered send waits for the answer")
        server._held_import = (first_model, server._held_import[1] - server.REPLACE_ANSWER_SECONDS - 1)
        server.poll_import_queue()
        bpy.ops.xiv_ie.confirm_replace_send("EXEC_DEFAULT", send_id=unanswered)
        server.poll_import_queue()
        require(refused[1:] == [first_model, second_model] and ran == [data] and server._held_import is None,
                "an unanswered question keeps the previous send and refuses every model of the new one, "
                "even after a late Replace")
        require(any(obj.get(character.SEND_PROPERTY) == SEND_G for obj in bpy.data.objects),
                "the edited meshes are kept when the question goes unanswered")
    with patch.object(server, "_ask_replace", lambda send_id: False), \
            patch.object(server, "_run_queued_import", ran.append):
        other = {"character": character.parse_request(entry(send_id="4" * 32, key=EDIT_KEY, name="Edited Person"))}
        require(server._replace_answer(other) is True, "without a window to ask in the send replaces as it always did")
    require(server._replace_answer({"character": None}) is True, "an import without a character asks nothing")

    # The scripted import (EXEC_DEFAULT) replaces without asking, and revokes after the import.
    queued, order = [], []
    real_replace = character.replace_previous
    real_preselect = ops._preselect_sole_export_context

    def replacing(*args, **kwargs):
        removed = real_replace(*args, **kwargs)
        order.append(("replaced", list(queued)))
        return removed

    def committing(*args, **kwargs):
        order.append(("committed", list(queued)))
        return real_preselect(*args, **kwargs)

    @contextlib.contextmanager
    def revocations():
        with patch.object(revocation, "revocation_records", lambda collections: [
                {"contextId": c.get("context_id")} for c in collections]), \
                patch.object(revocation, "queue_revocation_records", lambda records: order.append(("revoked", None))
                             or queued.extend(r["contextId"] for r in records) or len(records)), \
                patch.object(revocation, "schedule_revocations", lambda: None):
            yield

    with revocations(), patch.object(character, "replace_previous", replacing), \
            patch.object(ops, "_preselect_sole_export_context", committing):
        result, new_mesh = send(SEND_I, "context-edit-i", "Edit I")
    require(result == {"FINISHED"} and not any(obj.get(character.SEND_PROPERTY) == SEND_G for obj in bpy.data.objects),
            "a scripted import replaces the edited send without asking")
    require(order == [("replaced", []), ("committed", []), ("revoked", None)] and queued == ["context-edit-g"],
            f"the replaced contexts stay valid until the new import went through, then are revoked {order}")
    require(not character.edited_in_previous(context.scene, asked("6" * 32)),
            "the send that replaced another counts as unedited")

    # A failure after the previous send was removed still revokes its contexts.
    queued.clear()
    racial_scaling = module("instant_edit.racial_scaling")

    def failing_mark(*_args, **_kwargs):
        raise RuntimeError("late failure")

    with revocations(), patch.object(racial_scaling, "mark", failing_mark):
        try:
            failed = send("7" * 32, "context-edit-late", "Edit Late")[0]
        except RuntimeError:
            failed = {"CANCELLED"}
    require(failed == {"CANCELLED"} and not any(obj.get(character.SEND_PROPERTY) == SEND_I for obj in bpy.data.objects)
            and queued == ["context-edit-i"],
            "an import that fails after removing the previous send still revokes that send's contexts")


def check_resent_names(addon, context, importer):
    """An untouched character sent again and again never asks, although its parts are named while the
    previous send still holds their names; reordering them does ask. With the mesh IDs on both sides."""
    character = module("instant_edit.character")
    names = module("instant_edit.context")
    materials = importlib.import_module(f"{addon.__name__}.materials")
    prefs = importlib.import_module(f"{addon.__name__}.preferences").get_prefs()
    triangle = [Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))]

    def edited():
        return character.edited_in_previous(
            context.scene, character.CharacterImport("0" * 32, "Twin@73", "", "body", "Skeleton"))

    try:
        for at_end in (False, True):
            prefs.mesh_ids_at_end = at_end
            side = "end" if at_end else "front"
            seen = set()
            for index in range(3):
                send_id = f"{index + 1 + 3 * at_end:x}" * 32
                importer.run(
                    f"twin-{side}-{index}", entry(send_id=send_id, key="Twin@73", name="Twin"), bones=["j_kao"],
                    skeleton=payload(CHARACTER), vertices=triangle, groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]},
                    parts=[(names.free_mesh_object_name(0, part, "Twin"), ("atr_tv_a",), {}) for part in (0, 1)])
                meshes = sorted((obj for obj in context.scene.objects if obj.type == "MESH"
                                 and obj.get(character.SEND_PROPERTY) == send_id), key=names.mesh_ids_from_name)
                seen.update(obj.name for obj in meshes)
                require(len(meshes) == 2 and not edited(), f"IDs at the {side}: untouched send {index + 1} asks nothing")
            require(any(".001" in name for name in seen), f"IDs at the {side}: a send's parts had .001 names {sorted(seen)}")
            first, second = (obj.as_pointer() for obj in meshes)
            materials.commit_mesh_id_plan({first: (0, 1), second: (0, 0)}, meshes)
            require(sorted(edited()) == sorted(obj.name for obj in meshes),
                    f"IDs at the {side}: reordered parts count as an edit")
            materials.commit_mesh_id_plan({first: (0, 0), second: (0, 1)}, meshes)
            require(not edited(), f"IDs at the {side}: putting the order back is no edit")
            prefs.mesh_ids_at_end = not at_end
            require(materials.convert_mesh_names(meshes) == 2 and not edited(),
                    f"IDs at the {side}: moving them to the other side is no edit")
    finally:
        prefs.mesh_ids_at_end = False


def check_replaced_pick(context, importer):
    """The picked Context and its Penumbra target survive sending the character again, unless another
    Context was picked meanwhile, and only the selected Context's targets are loaded."""
    ops = module("instant_edit.ops")
    props = context.scene.xiv_ie_instant_edit_props
    triangle = [Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))]
    option = "option:11111111-1111-1111-1111-111111111111:22222222-2222-2222-2222-222222222222"
    offered = [{"id": "group:11111111-1111-1111-1111-111111111111", "name": "Size",
                "options": [{"id": option, "name": "Large", "modelPath": "Files/models/large.mdl"}]}]
    requests = []

    def send(letter, model, mod_id="33333333-3333-3333-3333-333333333333"):
        result, _mesh = importer.run(
            f"{letter}-{model}", entry(send_id=letter * 32, key="Picked@73", name="Picked"), bones=["j_kao"],
            skeleton=payload(CHARACTER), vertices=triangle, groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]},
            name=f"{letter} {model}", mod_id=mod_id, refresh=True,
            game_path=f"chara/equipment/e0001/model/c0801e0001_{model}.mdl")
        require(result == {"FINISHED"}, f"send {letter} imports its {model}")

    with patch.object(ops, "_request_variant_targets", lambda ref: requests.append(ref.context_id) or offered):
        for model in ("met", "top", "dwn"):
            send("a", model)
        require(props.export_destination == "a-met" and requests == ["a-met"],
                f"a first send selects its first model, whose targets are loaded once {requests}")

        props.export_destination = "a-top"
        props.variant_target = option
        requests.clear()
        send("b", "met")
        require(props.export_destination == "NONE", "no other model is selected while the picked one hasn't arrived")
        send("b", "top")
        send("b", "dwn")
        require(props.export_destination == "b-top" and props.variant_target == option and requests == ["b-top"],
                f"sending again selects the picked model's new Context and its target {requests}")

        props.variant_target = "IN_PLACE"
        send("c", "top")
        require(props.export_destination == "c-top" and props.variant_target == "IN_PLACE",
                "also when the picked model arrives first")
        send("c", "met")

        send("d", "met")
        props.export_destination = "d-met"
        send("d", "top")
        require(props.export_destination == "d-met", "a Context picked meanwhile stays selected")

        props.export_destination = "d-top"
        send("e", "met")
        send("e", "top", mod_id="44444444-4444-4444-4444-444444444444")
        require(props.export_destination == "NONE", "the same model from another mod isn't selected in its place")
        require(ops._replaced_pick is not None, "the pick is remembered until its model arrives")
        module("instant_edit")._prepare_for_scene_load(None)
        require(ops._replaced_pick is None, "and forgotten when another file is opened")


def check_failure_cleanup(context, importer):
    character = module("instant_edit.character")
    result, _mesh = importer.run(
        "context-broken", entry(send_id="e" * 32, key="Broken@1", name="Broken"), bones=["j_kao"],
        skeleton=payload(CHARACTER), name="Broken", vertices=[Vector((0, 0, 1)), Vector((0.1, 0, 1)), Vector((0, 0.1, 1))],
        groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]}, fail_armature=True)
    require(result == {"CANCELLED"} and not any(c.get(character.SEND_PROPERTY) == "e" * 32 for c in bpy.data.collections)
            and not any(c.get("context_id") == "context-broken" for c in bpy.data.collections),
            "a failed first import of a send leaves no empty character collection behind")


SEND_F = "f" * 32
# A model's attributes and shapes, in the order the game's masks follow.
DRAW_ATTRIBUTES = ["atr_nek", "atr_tv_a", "atr_tv_b", "atr_gv_a", "atr_gv_e"]
DRAW_SHAPES = ["shp_brw_a", "shpx_wr_yab"]
DRAW_PARTS = [
    ("0.0 Body", (), {"shp_brw_a": (0.0, 0.0, 0.01), "shpx_wr_yab": (0.02, 0.0, 0.0)}),
    ("0.1 Neck", ("atr_nek",), {}),
    ("1.0 Robe A", ("atr_tv_a",), {}),
    ("2.0 Robe B", ("atr_tv_b",), {}),
    ("3.0 Long Nails", ("atr_gv_a", "atr_gv_e"), {}),
    ("4.0 Fingertips", ("atr_gv_e",), {}),
]


def _exportable(obj):
    """Give a test mesh what an MDL export needs besides triangles and weights."""
    mesh = obj.data
    uv = mesh.uv_layers.new(name="uv0")
    uv.uv.foreach_set("vector", [0.5] * (2 * len(mesh.loops)))
    colour = mesh.color_attributes.new(name="vc0", type="FLOAT_COLOR", domain="CORNER")
    colour.data.foreach_set("color", [1.0] * (4 * len(mesh.loops)))
    mesh.materials.append(bpy.data.materials.get("DrawnMaterial") or bpy.data.materials.new("DrawnMaterial"))


def check_draw_state(addon, context, importer):
    """A model sent as the game draws it: the parts it hides are imported hidden and marked, the
    shape keys it has on are on, and exports still write the whole model with those keys off."""
    character = module("instant_edit.character")
    ops = module("instant_edit.ops")
    io_model = importlib.import_module(f"{addon.__name__}.io.model")
    model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
    export_module = importlib.import_module(f"{addon.__name__}.mesh.export")
    importer_module = importlib.import_module(f"{addon.__name__}.io.model.importer")
    kao = rigid_model(CHARACTER)["j_kao"].translation
    vertices = [kao + Vector((0.02, 0, 0)), kao + Vector((0, 0.03, 0.01)), kao + Vector((0, 0, 0.05))]
    # The send's first model, without a draw state: every part is drawn.
    _result, first = importer.run(
        "context-drawn-first", entry(send_id=SEND_F, key="Drawn@73", name="Drawn"), bones=["j_kao"],
        skeleton=payload(CHARACTER), name="First", vertices=vertices, groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]})
    require(first is not None and not character.is_game_hidden(first) and not first.hide_get(),
            "a model sent without a draw state shows every part")
    # Two copies of the model are drawn, one with nail option a and one with e; none has both.
    result, objects = importer.run(
        "context-drawn", entry(send_id=SEND_F, key="Drawn@73", name="Drawn", attributes=[0b01101, 0b10101], shapes=0b10),
        bones=["j_kao"], skeleton=payload(CHARACTER), vertices=vertices, groups={"j_kao": [(0, 1.0), (1, 1.0), (2, 1.0)]},
        parts=DRAW_PARTS, attributes=DRAW_ATTRIBUTES, shapes=DRAW_SHAPES)
    by_name = {obj.name: obj for obj in objects}
    hidden = {name for name, obj in by_name.items() if character.is_game_hidden(obj)}
    require(result == {"FINISHED"} and len(by_name) == 6 and hidden == {"1.0 Robe A", "3.0 Long Nails"}
            and all(obj.hide_get() == (name in hidden) for name, obj in by_name.items()),
            "parts the game doesn't draw are imported hidden and marked; a part is drawn when one drawn copy enables all of its attributes")
    body = by_name["0.0 Body"]
    keys = body.data.shape_keys.key_blocks
    require(keys["shpx_wr_yab"].value == 1.0 and keys["shp_brw_a"].value == 0.0
            and body.get(character.GAME_SHAPES_PROPERTY) == "shpx_wr_yab",
            "the shape keys the game has on are turned on and remembered")
    require(not character.edited_in_previous(context.scene, character.CharacterImport("9" * 32, "Drawn@73", "", "body", "Skeleton")),
            "a send shown as the game draws it, parts hidden and shape keys on, counts as unedited")
    require(importer_module.occupied_mesh_group_ids(context) == {0, 1, 2, 3, 4}
            and importer_module.visible_mesh_group_ids() == {0, 2, 4},
            "later imports keep clear of the groups of hidden parts too, which export with their model")

    ref = module("instant_edit.context").validate_context("context-drawn", context.scene)
    require({obj.name for obj in ops.export_objects_for_scope(ref, "VISIBLE")} == set(by_name) | {first.name}
            and {obj.name for obj in ops.export_objects_for_scope(ref, "CURRENT_COLLECTION")} == set(by_name),
            "every export scope takes a model's hidden parts with its visible ones")
    shown = [obj for obj in objects if obj.name not in hidden]
    for obj in shown:
        obj.hide_set(True)
    require({obj.name for obj in ops.export_objects_for_scope(ref, "VISIBLE")} == {first.name},
            "a model with every visible part hidden by hand exports nothing, not its hidden parts either")
    for obj in shown:
        obj.hide_set(False)

    # The Mesh Groups list shows the visible parts only, but the hidden ones export with them, so a
    # reorder keeps their IDs apart: a part can't take a hidden part's number, and moving a group
    # renumbers the groups of hidden parts too.
    materials = importlib.import_module(f"{addon.__name__}.materials")
    mesh_list = importlib.import_module(f"{addon.__name__}.mesh_list")
    ids = module("instant_edit.context").mesh_ids_from_name
    parts = mesh_list.list_parts(shown)
    fingertips = next(part for part in parts if by_name["4.0 Fingertips"] in part.objects)
    placement = mesh_list.moved_part(parts, fingertips.ident, 3, 0)
    try:
        materials.commit_mesh_id_plan(mesh_list.placement_plan(parts, placement), shown)
        refused = ""
    except ValueError as error:
        refused = str(error)
    require("3.0 Long Nails" in refused and ids(by_name["4.0 Fingertips"])[:2] == (4, 0),
            "a part dropped on the number of a part the game hides is refused, and nothing is renamed")
    placement = mesh_list.moved_group(parts, 2, 0)
    materials.commit_mesh_id_plan(mesh_list.placement_plan(parts, placement), shown, (2, 0))
    require(ids(by_name["2.0 Robe B"])[:2] == (0, 0) and ids(by_name["0.0 Body"])[:2] == (1, 0)
            and ids(by_name["1.0 Robe A"])[:2] == (2, 0) and ids(by_name["3.0 Long Nails"])[:2] == (3, 0),
            "moving a group renumbers the groups of hidden parts the way it does the listed ones")
    parts = mesh_list.list_parts(shown)
    placement = mesh_list.moved_group(parts, 0, 2)
    materials.commit_mesh_id_plan(mesh_list.placement_plan(parts, placement), shown, (0, 2))
    require(all(obj.name == name for name, obj in by_name.items()), "moving the group back restores every name")

    for obj in objects:
        _exportable(obj)
    # As if the import had given them their UVs, colours and material.
    character.stamp_fingerprints(objects)
    settings = context.scene.xiv_ie_settings
    settings.model_format = "MDL"
    original = {tuple(round(c, 4) for c in co) for co in vertices}
    for keep in (False, True):
        settings.keep_shapekeys = keep
        with tempfile.TemporaryDirectory(prefix="xiv-ie-character-") as folder:
            target = Path(folder) / "drawn"
            export_module.export_result(target, "MDL", export_objects=ops.export_objects_for_scope(ref, "CURRENT_COLLECTION"))
            model = model_module.XIVModel.from_file(str(target) + ".mdl")
            imported = io_model.ModelImport.from_file(str(target) + ".mdl", "Drawn Roundtrip", select_objects=False)
            positions = {tuple(round(c, 4) for c in v.co) for obj in imported for v in obj.data.vertices}
            for obj in imported:
                bpy.data.objects.remove(obj, do_unlink=True)
        require(len(model.submeshes) == 6 and set(DRAW_ATTRIBUTES) <= set(model.attributes),
                f"keep shape keys {keep}: the export writes the whole model, its hidden parts and their attributes too")
        require(positions == original and ({shape.name for shape in model.shapes} == set(DRAW_SHAPES)) == keep,
                f"keep shape keys {keep}: the model's basis is written without the shape keys the game turns on")
        require(all(obj.hide_get() == (obj.name in hidden) for obj in objects) and keys["shpx_wr_yab"].value == 1.0,
                f"keep shape keys {keep}: afterwards the hidden parts are hidden again and the game's shape keys on again")
    settings.keep_shapekeys = False
    require(not character.edited_in_previous(context.scene, character.CharacterImport("9" * 32, "Drawn@73", "", "body", "Skeleton")),
            "exporting a send's meshes doesn't count as an edit")


def check_add_bones_outside_view_layer(context):
    skeleton = module("instant_edit.skeleton")
    game = skeleton.parse_skeleton(payload(CHARACTER))
    collection = bpy.data.collections.new("Excluded Rig")
    context.scene.collection.children.link(collection)
    armature, _report = skeleton.create_armature(context, collection, "Excluded", [], [], game)
    context.view_layer.layer_collection.children[collection.name].exclude = True
    report = skeleton.add_bones(context, armature, ["j_kao", "iv_new"], [], game)
    require(report.blocked == ["iv_new"] and "iv_new" not in armature.data.bones,
            "an armature outside the view layer reports the bones it could not take")


def run():
    with addon_session(PACKAGE) as addon:
        context = bpy.context
        check_parsing()
        with temporary_scene_data():
            check_queue(context)
        with temporary_scene_data():
            check_mode_kept(context)
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-character-jobs-") as folder:
            check_replaced_previews(context, Importer(folder), folder)
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-character-jobs-") as folder:
            importer = Importer(folder)
            armature, _top, _hair, weapon, weapon_vertices = check_send(context, importer)
            check_weapon_follows(context, armature, weapon, weapon_vertices)
            check_weapon_export(addon, context, weapon, weapon.parent, weapon_vertices)
            check_pose(context, armature)
            check_replace(context, importer)
            check_failure_cleanup(context, importer)
            check_edited_send(context, importer)
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-character-jobs-") as folder:
            check_resent_names(addon, context, Importer(folder))
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-character-jobs-") as folder:
            check_replaced_pick(context, Importer(folder))
        with temporary_scene_data(), tempfile.TemporaryDirectory(prefix="xiv-ie-character-jobs-") as folder:
            check_draw_state(addon, context, Importer(folder))
        with temporary_scene_data():
            check_add_bones_outside_view_layer(context)
    print("[RESULT] character regression PASSED")


if __name__ == "__main__":
    try:
        run()
    except Exception as error:
        detail = str(error).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        print(f"::error file=Blender-Addon/testing/character_regression.py::Character regression failed: {detail}", flush=True)
        raise
