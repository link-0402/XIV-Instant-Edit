"""Exports at Magic Fit's sizes (instant_edit/sizes.py).

Quick Export's request with an option per size, Simple Export's file per size and the refusals,
against a stand-in for Magic Fit's API; then against Magic Fit itself, when its repository is found
(MAGIC_FIT_ROOT, else a "Magic Fit" folder beside this repository): exported models checked against
the clothing's shapes, the size the body shows included while the clothing shows another size.
"""

import importlib
import json
import os
import shutil
import sys
import tempfile
import types
from contextlib import contextmanager
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import bmesh
import bpy
import numpy as np
from mathutils.kdtree import KDTree

sys.path.insert(0, str(Path(__file__).resolve().parent))

from blender_fixtures import addon_session, temporary_scene_data  # noqa: E402

GAME_PATH = "chara/equipment/e0001/model/c0101e0001_top.mdl"
MATERIAL = "/mt_c0101e0001_top_a.mtrl"
FAKE_PACKAGE = "xiv_ie_fake_addons"
GROUP_ID = "group:11111111-1111-1111-1111-111111111111"


def _require(condition: bool, message: str, detail: str = "") -> None:
    if not condition:
        raise AssertionError(f"{message} ({detail})" if detail else message)
    print(f"[PASS] {message}")


@contextmanager
def _addon_entry(module_name: str):
    """List a module among the enabled add-ons, as installing Magic Fit does, for the block."""
    entry = bpy.context.preferences.addons.new()
    entry.module = module_name
    try:
        yield entry
    finally:
        bpy.context.preferences.addons.remove(entry)


def _positions(obj, key=None) -> np.ndarray:
    data = obj.data.shape_keys.key_blocks[key].data if key else obj.data.vertices
    co = np.empty(len(data) * 3)
    data.foreach_get("co", co)
    return co.reshape(-1, 3)


def _rig(name: str = "SizesSkeleton", bones=("root",)):
    armature = bpy.data.objects.new(name, bpy.data.armatures.new(name + "Data"))
    bpy.context.scene.collection.objects.link(armature)
    bpy.context.view_layer.objects.active = armature
    bpy.ops.object.mode_set(mode="EDIT")
    for index, bone_name in enumerate(bones):
        bone = armature.data.edit_bones.new(bone_name)
        bone.head, bone.tail = (0, 0, index), (0, 0, index + 1)
    bpy.ops.object.mode_set(mode="OBJECT")
    return armature


def _make_exportable(obj, armature, name: str) -> None:
    """Make ``obj`` a part Quick Export takes: named like one, triangles, weighted, a UV map, a material."""
    mesh = bmesh.new()
    mesh.from_mesh(obj.data)
    bmesh.ops.triangulate(mesh, faces=mesh.faces[:])
    mesh.to_mesh(obj.data)
    mesh.free()
    obj.name = name
    obj.parent = armature
    obj.modifiers.new(name="Armature", type="ARMATURE").object = armature
    obj.vertex_groups.new(name="root").add(list(range(len(obj.data.vertices))), 1.0, "REPLACE")
    if not obj.data.uv_layers:
        obj.data.uv_layers.new(name="uv0")
    obj.data.materials.append(bpy.data.materials.new("SizesMaterial"))
    obj["xiv_material"] = MATERIAL


def _context(addon, objects, context_id: str = "sizes-context"):
    context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
    collection = context_module.create_collection(bpy.context.scene, {
        "context_id": context_id,
        "schema": context_module.SCHEMA,
        "version": context_module.VERSION,
        "plugin_instance_id": "sizes-plugin",
        "capability": "sizes-capability",
        "source_game_path": GAME_PATH,
        "managed_destination": "C:/Penumbra/Sizes",
        "target_file_path": "C:/Penumbra/Sizes/model.mdl",
        "source_mod_directory": "SizesMod",
        "source_mod_name": "Sizes Mod",
        "backup_target_id": "a" * 64,
        "backup_directory": "C:/Cache/Backups/" + "a" * 64,
        "resource_manifest_version": 2,
        "resource_manifest_status": "ready",
        "callback_port": 42428,
    })
    for index, obj in enumerate(objects):
        for parent in tuple(obj.users_collection):
            parent.objects.unlink(obj)
        collection.objects.link(obj)
        context_module.tag_object(obj, {
            "context_id": context_id,
            "schema": context_module.SCHEMA,
            "version": context_module.VERSION,
            "xiv_material": MATERIAL,
            "original_material": "SizesMaterial",
            "material_index": 0,
            "mesh_index": 0,
            "submesh_index": index,
        })
    props = bpy.context.scene.xiv_ie_instant_edit_props
    props.context_id = context_id
    props.export_destination = context_id
    return collection


class FakePlugin:
    """The plugin's /export/sizes and /variant-targets, through the add-on's HTTP client: keeps each
    request and a copy of its files, and answers like the plugin."""

    def __init__(self, addon, capture: Path):
        self.http = importlib.import_module(f"{addon.__name__}.instant_edit.plugin_http")
        self.capture = capture
        self.payloads = []
        self.files = []
        self.groups = []
        self._original = None

    def __enter__(self):
        self._original = self.http.urlopen
        self.http.urlopen = self._urlopen
        return self

    def __exit__(self, *_exc):
        self.http.urlopen = self._original
        return False

    def _urlopen(self, request, timeout=0):
        payload = json.loads(request.data.decode("utf-8"))
        if request.full_url.endswith("/variant-targets"):
            return _Response({"ok": True, "groups": self.groups})
        if not request.full_url.endswith("/export/sizes"):
            raise OSError(f"unexpected request {request.full_url}")
        self.payloads.append(payload)
        copies = {}
        for index, size in enumerate(payload["sizes"]):
            copy = self.capture / f"{len(self.payloads)}_{index}.mdl"
            shutil.copyfile(size["filePath"], copy)
            copies[size["name"]] = copy
        self.files.append(copies)
        group = payload.get("variantGroupName") or next(
            item["name"] for item in self.groups if item["id"] == payload["variantTargetId"])
        options = [{"id": f"option:11111111-1111-1111-1111-111111111111:{index:08d}-0000-0000-0000-000000000000",
                    "name": size["name"], "modelPath": f"Files/top {size['name']}.mdl"}
                   for index, size in enumerate(payload["sizes"])]
        self.groups = [{"id": GROUP_ID, "name": group, "options": options}]
        return _Response({
            "ok": True, "code": "sizes_exported", "message": "done", "warnings": [],
            "targetFilePath": f"C:/Penumbra/Sizes/Files/top {payload['defaultSize']}.mdl",
            "destinationName": group,
        })


class _Response:
    status = 200

    def __init__(self, body: dict):
        self.body = json.dumps(body).encode("utf-8")

    def __enter__(self):
        return self

    def __exit__(self, *_exc):
        return False

    def getcode(self):
        return self.status

    def read(self, _size=-1):
        return self.body


def _model_positions(addon, path: Path) -> np.ndarray:
    """The vertex positions of an exported model, imported back."""
    importer = importlib.import_module(f"{addon.__name__}.io.model.importer")
    created = []
    importer.ModelImport.from_file(str(path), "sizes-roundtrip", select_objects=False, created_objects=created)
    meshes = [obj for obj in created if obj.type == "MESH"]
    positions = np.concatenate([
        np.array([tuple(obj.matrix_world @ vertex.co) for vertex in obj.data.vertices]) for obj in meshes])
    for obj in created:
        bpy.data.objects.remove(obj, do_unlink=True)
    return positions


def _distance(found: np.ndarray, expected: np.ndarray) -> float:
    """How far the farthest of ``expected`` is from the closest of ``found``."""
    tree = KDTree(len(found))
    for index, co in enumerate(found):
        tree.insert(co, index)
    tree.balance()
    return max(tree.find(co)[2] for co in expected)


# ---- A stand-in for Magic Fit's API -----------------------------------------------------------


class FakeSize:
    def __init__(self, name, now=False):
        self.name, self.values, self.now = name, {}, now


class FakeSized:
    """Magic Fit's SizedMeshes: shows its key on each mesh for the block."""

    def __init__(self, name, size, keys, notes):
        self.name, self.size, self.keys, self.parts, self.notes, self.own = name, size, keys, {}, notes, {}

    @contextmanager
    def shown(self):
        undo = []
        try:
            for obj, key in self.keys.items():
                if key is not None:
                    block = obj.data.shape_keys.key_blocks[key]
                    undo.append((block, block.value))
                    block.value = 1.0
            yield self
        finally:
            for block, value in reversed(undo):
                block.value = value


def fake_api(version: int = 1):
    api = types.ModuleType(f"{FAKE_PACKAGE}.magic_fit.api")
    api.VERSION = version
    api.picks = [("Large", True), ("Medium", False)]
    api.calls = []
    api.failure = None
    api.too_many = False

    class ResizeError(Exception):
        pass

    api.ResizeError = ResizeError

    def picked_sizes(scene=None):
        # As Magic Fit: picks making more than its 64 sizes are refused.
        if api.too_many:
            raise ResizeError("The sizes picked make more than 64 sizes: pick fewer")
        return [FakeSize(name, now) for name, now in api.picks]

    def resize_collection(target, sizes=None, *, scene=None, body=None, progress=None):
        api.calls.append(list(target))
        if api.failure:
            raise ResizeError(api.failure)
        if progress is not None:
            progress(0.5)
            progress(1.0)
        picks = api.picks if sizes is None else [(size.name, size.now) for size in sizes]
        # Every size but the body's own shows the mesh's Medium key.
        return [FakeSized(name, FakeSize(name, now), {obj: None if now else "Medium" for obj in target},
                          ["Resized in 0.1 s"] if index == 0 else [])
                for index, (name, now) in enumerate(picks)]

    api.picked_sizes = picked_sizes
    api.resize_collection = resize_collection
    # VERSION 3: a size at a time, the meshes in ``api.substitutes`` exported as the parts they map to.
    api.substitutes = {}
    api.resizers = []

    class Resizer:
        def __init__(self, target, sizes=None, *, scene=None, body=None, substitute=False):
            if api.failure:
                raise ResizeError(api.failure)
            self.target, self.sizes, self.substitute = list(target), list(sizes), substitute
            self.substitutes = dict(api.substitutes) if substitute else {}
            self.materials = {obj: obj.get("xiv_material") for obj in self.target}
            api.resizers.append(self)

        def resize(self, size, progress=None):
            keys = {obj: None if size.now else "Medium" for obj in self.target if obj not in self.substitutes}
            return FakeSized(size.name, size, keys, ["Resized in 0.1 s"] if size is self.sizes[0] else [])

    if version >= 3:
        api.Resizer = Resizer
    return api


@contextmanager
def installed(api):
    """``api`` as the api module of an enabled add-on named like Magic Fit, under another package."""
    package = types.ModuleType(FAKE_PACKAGE)
    package.__path__ = []
    magic_fit = types.ModuleType(f"{FAKE_PACKAGE}.magic_fit")
    magic_fit.__path__ = []
    modules = {FAKE_PACKAGE: package, f"{FAKE_PACKAGE}.magic_fit": magic_fit, api.__name__: api}
    sys.modules.update(modules)
    try:
        with _addon_entry(f"{FAKE_PACKAGE}.magic_fit"):
            yield api
    finally:
        for name in modules:
            sys.modules.pop(name, None)


def run_stand_in(addon) -> None:
    # The plugin is faked from the start: choosing the Context loads its targets.
    with tempfile.TemporaryDirectory(prefix="xiv-ie-sizes-") as capture, FakePlugin(addon, Path(capture)) as plugin:
        _run_stand_in(addon, plugin)


def _run_stand_in(addon, plugin) -> None:
    sizes = importlib.import_module(f"{addon.__name__}.instant_edit.sizes")
    ops = importlib.import_module(f"{addon.__name__}.instant_edit.ops")
    props_module = importlib.import_module(f"{addon.__name__}.instant_edit.props")
    props = bpy.context.scene.xiv_ie_instant_edit_props

    _require(sizes.file_part('Rue/Buff: "Big"') == "Rue-Buff- -Big-" and sizes.file_part("Large.") == "Large",
             "size names become file names without characters files can't have")
    _require(sizes.option_name_issue(["Large", "Medium"]) == "" and sizes.option_name_issue(["Large", "large"]) and
             sizes.option_name_issue([" Large"]) and sizes.option_name_issue(["..."]),
             "size names that can't be options are found")
    many = [f"Size {index}" for index in range(sizes.MAX_SIZES + 1)]
    _require(sizes.option_name_issue(many[:-1]) == "" and sizes.option_name_issue(many) != "",
             "more sizes than Instant Edit takes are found before the export")

    def yab(name, **values):
        size = FakeSize(name)
        size.values = {"chest_size": 1.0, "leg_size": 0.0, "lavabod": 0.0, "rue": 0.0, **values}
        return size

    _require(sizes.option_names([yab("Large", chest_size=0.0), yab("Medium"), yab("Large Rue", chest_size=0.0, rue=1.0),
                                 yab("Omoi Lavabod", chest_size=0.0, lavabod=1.0),
                                 yab("Omoi LaRue", chest_size=0.0, lavabod=1.0, rue=1.0)])
             == ["YAB Large", "YAB Medium", "Rue Large", "Lava Omoi", "LaRue Omoi"],
             "YAB sizes are named by body, then chest size")
    _require(sizes.option_names([yab("Large", chest_size=0.0), yab("Large Skull", chest_size=0.0, leg_size=1.0),
                                 yab("Teardrop Lavabod Skull", leg_size=1.0, lavabod=1.0)])
             == ["YAB Large - Melon", "YAB Large - Skull", "Lava Teardrop - Skull"],
             "chest and legs are both named when both vary")
    _require(sizes.option_names([yab("Base"), yab("Skull", leg_size=1.0), yab("Masc Legs Rue", leg_size=3.0, rue=1.0)])
             == ["YAB Melon", "YAB Skull", "Rue Masc Legs"], "only the legs are named when only they vary")
    _require(sizes.option_names([yab("Rue", rue=1.0), yab("Base")]) == ["Rue Medium", "YAB Medium"],
             "a body change alone still names the chest size")
    _require(sizes.option_names([yab("Base"), yab("Buff", buff=1.0)]) == ["YAB Medium", "YAB Medium Buff"],
             "sizes alike but for unnamed settings take Magic Fit's other words")
    _require(sizes.option_names([FakeSize("Large"), FakeSize("Medium")]) == ["Large", "Medium"],
             "sizes of other bodies keep Magic Fit's names")
    listed = sizes.ordered([yab("Large", chest_size=0.0), yab("Small Buff", chest_size=2.0, buff=1.0),
                            yab("Omoi LaRue", chest_size=0.0, lavabod=1.0, rue=1.0), yab("Medium"),
                            yab("Teardrop Lavabod", lavabod=1.0), yab("Medium Rue", rue=1.0),
                            yab("Large Rue", chest_size=0.0, rue=1.0), yab("Large Buff", chest_size=0.0, buff=1.0)])
    _require([size.name for size in listed] == ["Large Rue", "Medium Rue", "Large", "Medium", "Large Buff", "Small Buff",
                                                "Teardrop Lavabod", "Omoi LaRue"] and
             [sizes.section(size) for size in listed] == ["Rue", "Rue", "YAB", "YAB", "YAB", "YAB", "Lava", "LaRue"],
             "YAB sizes are listed by body (Rue, YAB, Lava, LaRue), then without Buff first, then biggest chest first")
    _require([size.name for size in sizes.ordered([yab("Yanilla", leg_size=2.0), yab("Base"), yab("Skull", leg_size=1.0)])]
             == ["Base", "Skull", "Yanilla"], "leg sizes are listed biggest first")
    _require([size.name for size in sizes.ordered([FakeSize("B"), FakeSize("A")])] == ["B", "A"] and
             sizes.section(FakeSize("B")) is None and sizes.section(None) is None,
             "sizes of other bodies keep Magic Fit's order and have no body")

    armature = _rig()
    mesh = bpy.data.meshes.new("SizesTop")
    mesh.from_pydata([(x * 0.1, 0.0, z * 0.1) for x in range(4) for z in range(4)], [],
                     [(x * 4 + z, (x + 1) * 4 + z, (x + 1) * 4 + z + 1, x * 4 + z + 1)
                      for x in range(3) for z in range(3)])
    top = bpy.data.objects.new("SizesTop", mesh)
    bpy.context.scene.collection.objects.link(top)
    _make_exportable(top, armature, "0.0 Top")
    top.shape_key_add(name="Basis", from_mix=False)
    medium = top.shape_key_add(name="Medium", from_mix=False)
    medium.value = 0.0  # New keys start on.
    own = _positions(top)
    medium.data.foreach_set("co", (own + (0.0, -0.02, 0.01)).astype(np.float32).ravel())
    _context(addon, [top])
    props.export_scope = "CURRENT_COLLECTION"
    props.variant_target = "NEW_GROUP"
    props.variant_group_name = "Size"
    props.variant_name = ""
    props.export_sizes = True

    # Without Magic Fit, or with an older one, the option does nothing.
    _require(sizes.magic_fit_api() is None and not sizes.wanted(props) and sizes.export_names(props) is None,
             "without Magic Fit, exports go out as they are")
    with installed(fake_api(version=0)):
        _require(sizes.magic_fit_api() is None, "a Magic Fit without the API version is left alone")

    with installed(fake_api()) as api:
        _require(sizes.magic_fit_api() is api and sizes.wanted(props) and
                 sizes.export_names(props) == ["Large", "Medium"],
                 "Magic Fit is found by its add-on name, whichever package installed it")
        ref = ops.export_destination_context(bpy.context)

        # Readiness: sizes go into a group, need picks, and need no option name.
        issues = [message for severity, message in ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False) if severity == "ERROR"]
        _require(not issues, "sizes to New Group need no option name", str(issues))
        props.variant_target = props_module.IN_PLACE_TARGET
        issues = [message for _severity, message in ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False)]
        refusal = ops.sizes_export_issue(props, ref)
        _require(refusal != "" and refusal in issues, "In Place can't take sizes")
        try:
            ops.perform_instant_export(bpy.context)
        except ValueError as error:
            _require(str(error) == refusal and not plugin.payloads and not api.calls,
                     "an export In Place with sizes is refused before resizing")
        else:
            raise AssertionError("Sizes were exported In Place")
        for selection in (ops.MASHUP_TARGET, ops.SAVE_NEW_MOD_TARGET):
            props.variant_target = selection
            _require(ops.sizes_export_issue(props, ref) != "", f"{selection} can't take sizes")
        _require(ops.sizes_export_issue(
            SimpleNamespace(variant_target="NEW_GROUP"), SimpleNamespace(destination_state="new_mod_required")) != "",
            "a game model's first export can't take sizes")
        try:
            ops.perform_mashup_export(bpy.context, "NEW_MOD", "Sized Mod", allow_single_context=True)
        except ValueError:
            _require(not plugin.payloads, "mashups refuse sizes")
        else:
            raise AssertionError("A mashup took sizes")
        props.variant_target = "NEW_GROUP"
        api.picks = []
        issues = [message for _severity, message in ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False)]
        _require(sizes.NO_SIZES in issues, "with no sizes picked, readiness says to pick them")
        api.picks = [("Large", True), ("Medium", False)]
        # Magic Fit refuses picks making more than 64 sizes: readiness and Quick Export say so (bridge test 10).
        api.too_many = True
        issues = [message for _severity, message in ops.export_target_issues(
            bpy.context, ref, material_coverage_warning=False)]
        try:
            list(sizes.export_steps([], lambda *_: None))
            refusal = ""
        except ValueError as error:
            refusal = str(error)
        _require(sizes.picked_names() == [] and sizes.TOO_MANY in issues and sizes.NO_SIZES not in issues and
                 refusal == sizes.TOO_MANY, "more than 64 picked sizes read as too many, not as none, and the export refuses")
        api.too_many = False

        # Quick Export to a new group.
        values = [block.value for block in top.data.shape_keys.key_blocks]
        ops.perform_instant_export(bpy.context)
        payload = plugin.payloads[-1]
        _require(payload["schema"] == "instant-edit.export-sizes" and payload["version"] == 1 and
                 payload["variantTarget"] == "new_group" and payload["variantGroupName"] == "Size" and
                 "variantTargetId" not in payload and payload["defaultSize"] == "Large" and
                 [size["name"] for size in payload["sizes"]] == ["Large", "Medium"] and
                 payload["contextId"] == "sizes-context" and payload["capability"] == "sizes-capability" and
                 "backupExisting" not in payload and payload["estEntries"] == [],
                 "Quick Export sends every size for an option of the new group, the size the body shows on",
                 str({name: value for name, value in payload.items() if name != "sizes"}))
        _require(all(len(size["sha256"]) == 64 and size["size"] > 0 for size in payload["sizes"]) and
                 api.calls[-1] == [top],
                 "each size's model goes with its size and hash; Magic Fit resizes the meshes the export writes")
        large_co = _model_positions(addon, plugin.files[-1]["Large"])
        medium_co = _model_positions(addon, plugin.files[-1]["Medium"])
        off = (_distance(large_co, own), _distance(medium_co, own + (0.0, -0.02, 0.01)),
               _distance(large_co, own + (0.0, -0.02, 0.01)))
        _require(off[0] < 1e-4 and off[1] < 1e-4 and off[2] > 0.01, "each model has its size's shape",
                 f"off by {off[0]:.2g} and {off[1]:.2g} m, Large and Medium {off[2]:.2g} m apart")
        _require([block.value for block in top.data.shape_keys.key_blocks] == values and
                 not any(Path(size["filePath"]).exists() for size in payload["sizes"]),
                 "the keys are as they were and the exported files are cleaned up")
        _require(props.variant_target.startswith("option:11111111-1111-1111-1111-111111111111:00000000"),
                 "the size the body shows is selected after the export")

        # An option of a group stands for the group; a group target is taken as it is.
        props.variant_target = plugin.groups[0]["options"][1]["id"]
        _require(ops._sizes_target(props, ref) == ("Size", GROUP_ID), "an option's group takes the sizes")
        ops.perform_instant_export(bpy.context)
        _require(plugin.payloads[-1]["variantTarget"] == "group" and
                 plugin.payloads[-1]["variantTargetId"] == GROUP_ID and
                 "variantGroupName" not in plugin.payloads[-1],
                 "sizes go into the selected option's group")
        props.variant_target = GROUP_ID
        _require(ops._sizes_target(props, ref) == ("Size", GROUP_ID), "a selected group takes the sizes")
        refusal = ops.readiness_refusal(bpy.context, ref)
        _require(refusal == "", "and Quick Export's readiness check lets it through", refusal)
        with patch.object(sizes, "section", return_value="YAB"):
            ops.perform_instant_export(bpy.context)
        listed = json.loads(
            (Path(__file__).resolve().parents[2] / "Tests" / "TestSupport" / "context-protocol.json")
            .read_text(encoding="utf-8"))["messages"]["sizeFile"]
        _require(all("section" in size and set(size) <= set(listed) for size in plugin.payloads[-1]["sizes"]),
                 "each size's file only has fields the plugin reads", str(plugin.payloads[-1]["sizes"]))

        # From Edit Mode, each model still has its size.
        props.variant_target = "NEW_GROUP"
        bpy.context.view_layer.objects.active = top
        top.select_set(True)
        bpy.ops.object.mode_set(mode="EDIT")
        try:
            ops.perform_instant_export(bpy.context)
            mode = bpy.context.mode
        finally:
            bpy.ops.object.mode_set(mode="OBJECT")
        medium_co = _model_positions(addon, plugin.files[-1]["Medium"])
        _require(mode == "EDIT_MESH" and _distance(medium_co, own + (0.0, -0.02, 0.01)) < 1e-4,
                 "exports from Edit Mode have their sizes and stay in Edit Mode")

        # Magic Fit's refusal reaches the user; nothing is sent.
        sent = len(plugin.payloads)
        api.failure = "Pick the From Body in Magic Fit's Resize panel"
        try:
            ops.perform_instant_export(bpy.context)
        except ValueError as error:
            _require(str(error) == api.failure and len(plugin.payloads) == sent,
                     "Magic Fit's error is the export's error, and nothing is sent")
        else:
            raise AssertionError("A failed resize was exported")
        api.failure = None

        # Simple Export: a file per size.
        settings = bpy.context.scene.xiv_ie_settings
        with tempfile.TemporaryDirectory(prefix="xiv-ie-sizes-simple-") as folder:
            settings.export_directory = folder
            settings.export_name = "Top"
            api.picks = [("Large", True), ("Rue/Buff", False)]
            result = bpy.ops.xiv_ie.simple_export()
            written = sorted(path.name for path in Path(folder).iterdir())
            _require(result == {"FINISHED"} and written == ["Top Large.mdl", "Top Rue-Buff.mdl"],
                     "Simple Export writes a file per size, named after it", str(written))
            props.export_sizes = False
            for path in Path(folder).iterdir():
                path.unlink()
            bpy.ops.xiv_ie.simple_export()
            _require(sorted(path.name for path in Path(folder).iterdir()) == ["Top.mdl"],
                     "with the option off, Simple Export writes one file")
            props.export_sizes = True
            api.picks = []
            top.location.x = 0.5
            try:
                result = bpy.ops.xiv_ie.simple_export()
            except RuntimeError:
                result = {"CANCELLED"}
            _require(result == {"CANCELLED"} and top.location.x == 0.5,
                     "Simple Export with no sizes picked is refused before it changes the meshes")
            top.location.x = 0.0
            api.picks = [("Large", True), ("Medium", False)]

        # An empty Export Folder is not the folder Blender was started from.
        started_in = os.getcwd()
        with tempfile.TemporaryDirectory(prefix="xiv-ie-empty-export-folder-") as elsewhere:
            os.chdir(elsewhere)
            try:
                settings.export_directory = ""
                settings.export_name = "Top"
                props.export_sizes = False
                try:
                    result = bpy.ops.xiv_ie.simple_export()
                except RuntimeError:
                    result = {"CANCELLED"}
                _require(result == {"CANCELLED"} and not any(Path(elsewhere).iterdir()),
                         "Simple Export with no Export Folder writes nothing into the working directory")
            finally:
                os.chdir(started_in)
        props.export_sizes = True
        api.picks = [("Large", True), ("Medium", False)]

    props.export_sizes = False


SKIN_MATERIAL = "/mt_c0201b0001_bibo.mtrl"


def _grid(armature, name: str, offset) -> bpy.types.Object:
    """A small exportable grid of quads, moved by ``offset``."""
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata([(x * 0.1 + offset[0], offset[1], z * 0.1 + offset[2]) for x in range(4) for z in range(4)], [],
                     [(x * 4 + z, (x + 1) * 4 + z, (x + 1) * 4 + z + 1, x * 4 + z + 1)
                      for x in range(3) for z in range(3)])
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    _make_exportable(obj, armature, name)
    return obj


def run_substitutes(addon) -> None:
    """Magic Fit's api.VERSION 3: a model's copy of a devkit part is exported as the part, shown for the
    export from an excluded collection, with the copy's material; an older Magic Fit exports the copy."""
    sizes = importlib.import_module(f"{addon.__name__}.instant_edit.sizes")
    export = importlib.import_module(f"{addon.__name__}.mesh.export")
    model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
    context_module = importlib.import_module(f"{addon.__name__}.instant_edit.context")
    bpy.context.scene.xiv_ie_settings.model_format = "MDL"
    armature = _rig("SubstituteSkeleton")
    top = _grid(armature, "0.0 Top", (0.0, 0.0, 0.0))
    top.shape_key_add(name="Basis", from_mix=False)
    medium = top.shape_key_add(name="Medium", from_mix=False)
    medium.value = 0.0
    medium.data.foreach_set("co", (_positions(top) + (0.0, -0.02, 0.0)).astype(np.float32).ravel())
    skin = _grid(armature, "1.0 Skin", (0.0, 0.05, 0.0))
    skin["xiv_material"] = SKIN_MATERIAL
    skin["atr_tv_a"] = True
    # Resized as clothing by an older Magic Fit.
    skin.shape_key_add(name="Basis", from_mix=False)
    skin.shape_key_add(name="Medium", from_mix=False).value = 0.0
    devkit = bpy.data.collections.new("Devkit")
    bpy.context.scene.collection.children.link(devkit)
    # A devkit name the writer can't read a group and part from: the part takes the copy's name.
    part = _grid(armature, "Torso", (0.0, 0.3, 0.0))
    del part["xiv_material"]
    part["atr_devkit"] = True
    bpy.context.scene.collection.objects.unlink(part)
    devkit.objects.link(part)
    layer = next(layer for layer in bpy.context.view_layer.layer_collection.children if layer.collection == devkit)
    layer.exclude = True
    part_co, skin_co = _positions(part), _positions(skin)

    def run(api, folder: Path) -> dict:
        seen = {"shown": []}
        exports = None

        def session(objects):
            nonlocal exports
            seen["objects"] = list(objects)
            exports = export.ShapeExports(objects, "MDL")
            return exports

        def write(_sized, _index, name):
            seen["shown"].append(part.visible_get() and part.get("xiv_material") == SKIN_MATERIAL)
            seen.setdefault("named", []).append(part.name == "1.0 Skin" and part.get("atr_tv_a") is not None
                                                and "atr_devkit" not in part)
            # The panel redraws mid-export: the model's mesh still reads by its own name.
            info = context_module.mesh_name_info(skin)
            seen.setdefault("read", []).append(skin.name != "1.0 Skin" and
                                               (info.mesh_group, info.mesh_part, info.label) == (1, 0, "Skin"))
            exports.write(folder / name)

        sizes.export_each(objects, write, session)
        return seen

    objects = [top, skin]

    with tempfile.TemporaryDirectory(prefix="xiv-ie-substitutes-") as folder, installed(fake_api(version=3)) as api:
        folder = Path(folder)
        api.substitutes = {skin: part}
        seen = run(api, folder)
        resizer = api.resizers[-1]
        _require(resizer.substitute and resizer.target == [top, skin] and
                 [size.name for size in resizer.sizes] == ["Large", "Medium"] and not api.calls,
                 "with Magic Fit's api.VERSION 3, one Resizer resizes every size, finding the devkit's parts")
        _require(seen["objects"] == [top, part] and seen["shown"] == [True, True],
                 "the devkit part is exported in place of the model's copy, shown and with the copy's material",
                 str(seen))
        _require(seen["named"] == [True, True],
                 "the devkit part is written under the copy's name with the copy's attributes", str(seen))
        _require(seen["read"] == [True, True] and not context_module.stepped_aside_names,
                 "the stepped-aside copy keeps its own name for the panel, only during the export", str(seen))
        _require(layer.exclude and "xiv_material" not in part and not part.hide_viewport and
                 part.name == "Torso" and skin.name == "1.0 Skin" and "atr_tv_a" not in part and
                 part.get("atr_devkit") is not None,
                 "afterwards the devkit part is as it was")
        model = model_module.XIVModel.from_file(str(folder / "Medium.mdl"))
        _require(any("tv_a" in str(attribute) for attribute in getattr(model, "attributes", [])),
                 "the size's model keeps the copy's attribute", str(getattr(model, "attributes", None)))
        found = _model_positions(addon, folder / "Medium.mdl")
        materials = model_module.XIVModel.from_file(str(folder / "Medium.mdl")).materials
        _require(_distance(found, part_co) < 1e-4 and _distance(found, skin_co) > 0.01 and
                 any("c0201b0001_bibo" in material for material in materials) and
                 not any("SizesMaterial" in material for material in materials),
                 "the model has the devkit part's shape with the copy's material", str(materials))

    with tempfile.TemporaryDirectory(prefix="xiv-ie-substitutes-old-") as folder, installed(fake_api(version=2)) as api:
        api.substitutes = {skin: part}
        seen = run(api, Path(folder))
        _require(seen["objects"] == [top, skin] and len(api.calls) == 2 and not api.resizers,
                 "an older Magic Fit resizes a size at a time as before, the copy exported as it is")

    other = _grid(armature, "1.1 Skin", (0.0, 0.1, 0.0))
    other["xiv_material"] = SKIN_MATERIAL
    other.shape_key_add(name="Basis", from_mix=False)
    other.shape_key_add(name="Medium", from_mix=False).value = 0.0
    objects = [top, skin, other]
    with tempfile.TemporaryDirectory(prefix="xiv-ie-substitutes-twice-") as folder, installed(fake_api(version=3)) as api:
        api.substitutes = {skin: part, other: part}
        seen = run(api, Path(folder))
        _require(seen["objects"] == [top, skin, other] and not api.resizers[-1].substitute,
                 "two meshes standing for one devkit part are resized themselves", str(seen))


def run_mashup_substitutes(addon) -> None:
    """Quick Export at sizes to a new mod's mashup Context: every model has the mashup's aliases, a devkit
    part standing in for a mesh included, and Magic Fit matches the meshes with them; the meshes keep their
    own materials."""
    ops = importlib.import_module(f"{addon.__name__}.instant_edit.ops")
    model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
    props = bpy.context.scene.xiv_ie_instant_edit_props
    armature = _rig("MashupSkeleton")
    top = _grid(armature, "0.0 Top", (0.0, 0.0, 0.0))
    skin = _grid(armature, "1.0 Skin", (0.0, 0.05, 0.0))
    for obj in (top, skin):
        obj.shape_key_add(name="Basis", from_mix=False)
        obj.shape_key_add(name="Medium", from_mix=False).value = 0.0
    part = _grid(armature, "Torso", (0.0, 0.3, 0.0))
    part["xiv_material"] = SKIN_MATERIAL
    objects = (top, skin)
    with tempfile.TemporaryDirectory(prefix="xiv-ie-mashup-sizes-") as capture, \
            FakePlugin(addon, Path(capture)) as plugin, installed(fake_api(version=3)) as api:
        _context(addon, objects, "mashup-source")
        part.hide_set(True)
        own = {top: MATERIAL, skin: SKIN_MATERIAL}
        aliases = {top: "/mt_c0101e0001_top_b.mtrl", skin: "/mt_c0101e0001_top_c.mtrl"}
        for obj in objects:
            obj["xiv_material"] = own[obj]
        kept = [dict(obj.items()) for obj in (*objects, part)]
        ref = ops._create_mashup_output_context(bpy.context, {
            "schema": "instant-edit.context", "version": 3, "pluginInstanceId": "sizes-plugin",
            "contextId": "mashup-sizes", "importId": "mashup-sizes-import", "capability": "sizes-capability",
            "sourceGamePath": GAME_PATH, "sourceKind": "mod", "resolvedGamePath": GAME_PATH,
            "destinationState": "ready", "objectIndex": 0, "managedDestination": "C:/Penumbra/Mashup/Files",
            "targetFilePath": "C:/Penumbra/Mashup/Files/model.mdl", "sourceModDirectory": "Mashup",
            "sourceModName": "Mashup", "sourceModRootPath": "C:/Penumbra/Mashup",
            "targetRelativePath": "Files/model.mdl", "resourceManifestVersion": 0,
            "resourceManifestStatus": "capture_failed", "backupTargetId": "b" * 64,
            "backupDirectory": "C:/Cache/Backups/" + "b" * 64, "callbackPort": 42428,
        }, "", ops._mashup_output_alias_map(
            objects, {obj.as_pointer(): ("mashup-source", own[obj]) for obj in objects},
            {("mashup-source", own[obj].casefold()): aliases[obj] for obj in objects}))
        props.export_destination = ref.context_id
        props.export_scope = "VISIBLE"
        props.variant_target = "NEW_GROUP"
        props.variant_group_name = "Size"
        props.export_sizes = True
        api.substitutes = {skin: part}
        try:
            ops.perform_instant_export(bpy.context)
        finally:
            props.export_sizes = False
        _require(api.resizers[-1].substitute and api.resizers[-1].materials == aliases,
                 "Magic Fit matches the meshes to the devkit's parts by the materials they export with",
                 str(api.resizers[-1].materials))
        for name, path in plugin.files[-1].items():
            _require(set(model_module.XIVModel.from_file(str(path)).materials) == set(aliases.values()),
                     f"at {name}, the devkit part has the mashup's alias of the mesh it stands in for")
        _require([dict(obj.items()) for obj in (*objects, part)] == kept and
                 [obj.name for obj in (*objects, part)] == ["0.0 Top", "1.0 Skin", "Torso"] and part.hide_get(),
                 "afterwards the meshes and the devkit part have their own materials and names")


# ---- Magic Fit itself ---------------------------------------------------------------------------


def _magic_fit_root() -> Path | None:
    configured = os.environ.get("MAGIC_FIT_ROOT")
    candidates = [Path(configured)] if configured else [Path(__file__).resolve().parents[2].parent / "Magic Fit"]
    return next((path for path in candidates if (path / "magic_fit" / "api.py").is_file()), None)


def run_magic_fit(addon, root: Path) -> None:
    sys.path[:0] = [str(root), str(root / "tests")]
    import magic_fit  # noqa: PLC0415
    import resize  # noqa: PLC0415  (Magic Fit's test fixtures)

    magic_fit.register()
    try:
        with _addon_entry("magic_fit"), \
                tempfile.TemporaryDirectory(prefix="xiv-ie-sizes-mf-") as capture, \
                FakePlugin(addon, Path(capture)) as plugin:
            ops = importlib.import_module(f"{addon.__name__}.instant_edit.ops")
            sizes = importlib.import_module(f"{addon.__name__}.instant_edit.sizes")
            # Magic Fit's devkit: a body whose keys its settings drive, and clothing that fits it as Large.
            body, garments = resize.devkit_body()
            brush = bpy.context.scene.body_fit_brush
            brush.resize_from_object = body
            brush.resize_use_sizes = True
            bpy.ops.magic_fit.resize_pick(setting="chest_size", option=0)
            bpy.ops.magic_fit.resize_pick(setting="chest_size", option=1, extend=True)
            suit = garments["Suit"]
            armature = _rig("MagicFitSkeleton")
            _make_exportable(suit, armature, "0.0 Suit")
            own = _positions(suit)
            _context(addon, [suit], "magic-fit-context")
            props = bpy.context.scene.xiv_ie_instant_edit_props
            props.export_scope = "CURRENT_COLLECTION"
            props.variant_target = "NEW_GROUP"
            props.variant_group_name = "Size"
            props.export_sizes = True
            _require(sizes.export_names(props) == ["YAB Large", "YAB Medium"], "Magic Fit's picked sizes are listed")

            ops.perform_instant_export(bpy.context)
            payload = plugin.payloads[-1]
            _require([size["name"] for size in payload["sizes"]] == ["YAB Large", "YAB Medium"] and
                     payload["defaultSize"] == "YAB Large", "Magic Fit's sizes are exported, the body's own on")
            key = suit.data.shape_keys.key_blocks["Medium"]
            resized = _positions(suit, "Medium")
            large_co = _model_positions(addon, plugin.files[-1]["YAB Large"])
            medium_co = _model_positions(addon, plugin.files[-1]["YAB Medium"])
            _require(_distance(large_co, own) < 1e-4 and _distance(medium_co, resized) < 1e-4 and
                     np.abs(resized - own).max() > 0.005,
                     "Magic Fit's sizes: the clothing as it is and resized to Medium")

            # Looking at Medium, the size the body shows still exports the clothing as it fits the body.
            key.value = 1.0
            ops.perform_instant_export(bpy.context)
            large_co = _model_positions(addon, plugin.files[-1]["YAB Large"])
            _require(_distance(large_co, own) < 1e-4 and key.value == 1.0,
                     "the size the body shows exports as the clothing fits it, also while it shows Medium")
    finally:
        magic_fit.unregister()
        for name in [name for name in sys.modules if name == "magic_fit" or name.startswith("magic_fit.")]:
            sys.modules.pop(name)
        sys.modules.pop("resize", None)
        sys.path[:] = [path for path in sys.path if path not in (str(root), str(root / "tests"))]


# ---- Exports from the same copies ---------------------------------------------------------------


def _vertex_streams(addon, path: Path) -> list[dict]:
    """Each LOD 0 mesh's vertex streams of an exported model: {stream: structured array}."""
    model_module = importlib.import_module(f"{addon.__name__}.xivpy.model")
    schema = importlib.import_module(f"{addon.__name__}.io.model.com.schema")
    model = model_module.XIVModel.from_file(str(path))
    meshes = []
    for index, mesh in enumerate(model.meshes[:model.lods[0].mesh_count]):
        types = schema.get_array_type(model.vertex_declarations[index])
        meshes.append({stream: np.frombuffer(model.buffers, array_type, mesh.vertex_count,
                                             mesh.vertex_buffer_offset[stream])
                       for stream, array_type in types.items()})
    return meshes


def _sphere(armature, name: str):
    """A UV sphere to export: UV seams, a sharp ring, a size key and a kept shp key, moved and turned."""
    mesh = bpy.data.meshes.new(name)
    work = bmesh.new()
    work.loops.layers.uv.new("uv0")
    bmesh.ops.create_uvsphere(work, u_segments=16, v_segments=8, radius=0.3, calc_uvs=True)
    work.to_mesh(mesh)
    work.free()
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    _make_exportable(obj, armature, name)
    obj.data.shade_smooth()
    for edge in obj.data.edges:
        co = (obj.data.vertices[edge.vertices[0]].co + obj.data.vertices[edge.vertices[1]].co) / 2
        edge.use_edge_sharp = abs(co.z) < 1e-4
    obj.location = (0.1, 0.2, 0.05)
    obj.rotation_euler = (0.0, 0.0, 0.5)
    obj.shape_key_add(name="Basis", from_mix=False)
    co = _positions(obj)
    for key_name, offset in (("Size", co * (0.15, 0.05, 0.1)), ("shp_test", co * (0.0, 0.0, 0.2))):
        key = obj.shape_key_add(name=key_name, from_mix=False)
        key.value = 0.0
        key.data.foreach_set("co", (co + offset).astype(np.float32).ravel())
    return obj


def run_shape_exports(addon) -> None:
    export = importlib.import_module(f"{addon.__name__}.mesh.export")
    settings = bpy.context.scene.xiv_ie_settings
    settings.model_format = "MDL"
    settings.keep_shapekeys = True
    armature = _rig("ShapesSkeleton")
    obj = _sphere(armature, "0.0 Sphere")
    size = obj.data.shape_keys.key_blocks["Size"]
    kept = obj.data.shape_keys.key_blocks["shp_test"]
    kept.value = 0.4

    def both(folder: Path, label: str) -> list[tuple[Path, Path]]:
        """Each shape written through ShapeExports and by a fresh export."""
        pairs = []
        with export.ShapeExports([obj], "MDL") as exports:
            _require(exports.copies is not None and obj.name == "0.0 Sphere" and not obj.hide_get() and
                     abs(kept.value - 0.4) < 1e-6,
                     f"{label}: the copies are made once and the mesh keeps its name, visibility and keys",
                     f"{exports.copies is not None}, {obj.name}, {obj.hide_get()}, {kept.value}")
            for value in (0.0, 1.0, 0.5):
                size.value = value
                exports.write(folder / f"fast {label} {value}")
        for value in (0.0, 1.0, 0.5):
            size.value = value
            export.export_result(folder / f"full {label} {value}", "MDL", export_objects=[obj])
            pairs.append((folder / f"full {label} {value}.mdl", folder / f"fast {label} {value}.mdl"))
        size.value = 0.0
        return pairs

    with tempfile.TemporaryDirectory(prefix="xiv-ie-shape-exports-") as folder:
        folder = Path(folder)
        pairs = both(folder, "plain")
        _require(all(full.read_bytes() == fast.read_bytes() for full, fast in pairs),
                 "exports from the same copies are byte for byte fresh exports of each shape")
        _require(obj.name == "0.0 Sphere" and abs(kept.value - 0.4) < 1e-6 and size.value == 0.0 and
                 not [item.name for item in bpy.data.objects if item.name.startswith(("xiv_ie_size_copy",
                                                                                      "temp_export"))],
                 "afterwards the copies are gone and the mesh is as it was")

        # A heels offset calculated for one shape doesn't stay on the copies for a shape with nothing
        # below the floor.
        heels = settings.calculate_heels_offset
        settings.calculate_heels_offset = True
        lift = obj.shape_key_add(name="Lift", from_mix=False)
        lift.data.foreach_set("co", (_positions(obj) + (0.0, 0.0, 0.5)).astype(np.float32).ravel())
        lift.value = 0.0
        with export.ShapeExports([obj], "MDL") as exports:
            exports.write(folder / "fast heels low")
            calculated = any(note.startswith("Calculated heels_offset")
                             for notes in export._export_stats.values() for note in notes)
            lift.value = 1.0
            exports.write(folder / "fast heels high")
        export.export_result(folder / "full heels high", "MDL", export_objects=[obj])
        lift.value = 0.0
        export.export_result(folder / "full heels low", "MDL", export_objects=[obj])
        obj.shape_key_remove(lift)
        settings.calculate_heels_offset = heels
        _require(calculated and all((folder / f"full heels {shape}.mdl").read_bytes() ==
                                    (folder / f"fast heels {shape}.mdl").read_bytes() for shape in ("low", "high")),
                 "a heels offset is calculated for each shape on its own, none for a shape above the floor")

        # Custom normals are set again on the split copies: the normals come out within 0.001.
        normals = np.empty(len(obj.data.loops) * 3, dtype=np.float32)
        obj.data.corner_normals.foreach_get("vector", normals)
        normals = normals.reshape(-1, 3) + (0.05, 0.0, 0.0)
        obj.data.normals_split_custom_set(normals / np.linalg.norm(normals, axis=1)[:, None])
        worst = {}
        for full, fast in both(folder, "custom"):
            for a, b in zip(_vertex_streams(addon, full), _vertex_streams(addon, fast)):
                for stream in a:
                    for field in a[stream].dtype.names:
                        difference = np.abs(a[stream][field].astype(np.float64) -
                                            b[stream][field].astype(np.float64)).max()
                        worst[field] = max(worst.get(field, 0.0), float(difference))
        _require(worst["position"] == 0.0 and worst["normal"] < 1e-3 and worst["tangent"] <= 1 and
                 all(value == 0.0 for field, value in worst.items()
                     if field not in ("position", "normal", "tangent")),
                 "with custom normals, only normals and tangents differ, and barely", str(worst))

        # Weights a modifier switches between writes (a devkit's Rue weights, per size) are read
        # again for each write.
        rig = _rig("WeightsSkeleton", ("root", "spine"))
        weighted = _sphere(rig, "0.0 Weighted")
        weighted.vertex_groups.new(name="spine")
        source = _sphere(rig, "Weight Source")
        source.vertex_groups["root"].add(list(range(len(source.data.vertices))), 0.3, "REPLACE")
        source.vertex_groups.new(name="spine").add(list(range(len(source.data.vertices))), 0.7, "REPLACE")
        source.hide_set(True)
        transfer = weighted.modifiers.new(name="Other Weights", type="DATA_TRANSFER")
        weighted.modifiers.move(len(weighted.modifiers) - 1, 0)
        transfer.object = source
        transfer.use_vert_data = True
        transfer.data_types_verts = {"VGROUP_WEIGHTS"}
        transfer.vert_mapping = "TOPOLOGY"
        transfer.layers_vgroup_select_src = "ALL"
        transfer.layers_vgroup_select_dst = "NAME"
        # The shape stays: the models differ by their weights alone.
        with export.ShapeExports([weighted], "MDL") as exports:
            copied = exports.copies is not None
            for index, on in enumerate((False, True, False)):
                transfer.show_viewport = on
                exports.write(folder / f"fast weights {index}")
        for on in (False, True):
            transfer.show_viewport = on
            export.export_result(folder / f"full weights {on}", "MDL", export_objects=[weighted])
        fast = [(folder / f"fast weights {index}.mdl").read_bytes() for index in range(3)]
        full = {on: (folder / f"full weights {on}.mdl").read_bytes() for on in (False, True)}
        _require(copied and full[False] != full[True] and
                 fast == [full[False], full[True], full[False]],
                 "weights a modifier changes between writes are written as a fresh export has them")
    settings.keep_shapekeys = False


def _evaluated_positions(obj) -> np.ndarray:
    mesh = obj.evaluated_get(bpy.context.evaluated_depsgraph_get()).data
    return np.array([tuple(obj.matrix_world @ vertex.co) for vertex in mesh.vertices])


def _model_shape(addon, path: Path, key: str) -> np.ndarray:
    """The vertex positions of an exported model with its shape ``key`` on, imported back."""
    importer = importlib.import_module(f"{addon.__name__}.io.model.importer")
    created = []
    importer.ModelImport.from_file(str(path), "shape-roundtrip", select_objects=False, created_objects=created)
    mesh = next(obj for obj in created if obj.type == "MESH")
    positions = np.array([tuple(mesh.matrix_world @ point.co) for point in mesh.data.shape_keys.key_blocks[key].data])
    for obj in created:
        bpy.data.objects.remove(obj, do_unlink=True)
    return positions


def run_modified_shapes(addon) -> None:
    """A kept shape key of a mesh whose modifiers move vertices without adding any goes through them too."""
    export = importlib.import_module(f"{addon.__name__}.mesh.export")
    settings = bpy.context.scene.xiv_ie_settings
    settings.model_format = "MDL"
    settings.keep_shapekeys = True
    obj = _sphere(_rig("ModifiedSkeleton"), "0.0 Modified")
    keys = obj.data.shape_keys.key_blocks
    # Only the top half moves, with a slider that ends below 1.
    co = _positions(obj)
    keys["shp_test"].data.foreach_set(
        "co", (co + np.where(co[:, 2:] > 0.1, (0.0, 0.0, 0.1), 0.0)).astype(np.float32).ravel())
    keys["shp_test"].slider_max = 0.5
    smooth = obj.modifiers.new(name="Smooth", type="SMOOTH")
    smooth.iterations = 5
    bpy.context.view_layer.update()
    base = _evaluated_positions(obj)
    keys["shp_test"].slider_max = 1.0
    keys["shp_test"].value = 1.0
    shaped = _evaluated_positions(obj)
    keys["shp_test"].value = 0.0
    keys["shp_test"].slider_max = 0.5

    with tempfile.TemporaryDirectory(prefix="xiv-ie-modified-shapes-") as folder:
        folder = Path(folder)
        export.export_result(folder / "smooth", "MDL", export_objects=[obj])
        found = _model_shape(addon, folder / "smooth.mdl", "shp_test")
        _require(np.abs(base - (co @ np.array(obj.matrix_world.to_3x3()).T + obj.matrix_world.translation)).max() > 0.005 and
                 max(_distance(found, shaped), _distance(shaped, found)) < 1e-4,
                 "a kept shape key is exported with the modifiers that move the mesh",
                 f"{_distance(found, shaped)}, {_distance(shaped, found)}")

        with export.ShapeExports([obj], "MDL") as exports:
            afresh = exports.copies is None
            for value in (0.0, 1.0):
                keys["Size"].value = value
                exports.write(folder / f"fast {value}")
        # A devkit's modifiers follow its size: this one is on for the second size only.
        smooth.show_viewport = False
        with export.ShapeExports([obj], "MDL") as exports:
            copied = exports.copies is not None
            for value in (0.0, 1.0):
                keys["Size"].value = value
                smooth.show_viewport = value == 1.0
                exports.write(folder / f"switched {value}")
        smooth.show_viewport = False
        keys["Size"].value = 0.0
        export.export_result(folder / "full off", "MDL", export_objects=[obj])
        smooth.show_viewport = True
        for value in (0.0, 1.0):
            keys["Size"].value = value
            export.export_result(folder / f"full {value}", "MDL", export_objects=[obj])

        def data(name: str) -> bytes:
            return (folder / f"{name}.mdl").read_bytes()
        _require(afresh and all(data(f"fast {value}") == data(f"full {value}") for value in (0.0, 1.0)),
                 "at each size, a kept shape key is exported with the modifiers that move the mesh")
        _require(copied and data("switched 0.0") == data("full off") and data("switched 1.0") == data("full 1.0"),
                 "also when a size switches such a modifier on")
    settings.keep_shapekeys = False


def run_shared_mesh_keys(addon) -> None:
    """Two objects of one mesh get its shape key's value back after an export, at sizes too."""
    export = importlib.import_module(f"{addon.__name__}.mesh.export")
    settings = bpy.context.scene.xiv_ie_settings
    settings.model_format = "MDL"
    settings.keep_shapekeys = True
    obj = _sphere(_rig("SharedSkeleton"), "0.0 Shared")
    twin = obj.copy()
    twin.name = "0.1 Twin"
    bpy.context.scene.collection.objects.link(twin)
    key = obj.data.shape_keys.key_blocks["shp_test"]
    key.value = 1.0
    with tempfile.TemporaryDirectory(prefix="xiv-ie-shared-keys-") as folder:
        export.export_result(Path(folder) / "shared", "MDL", export_objects=[obj, twin])
        _require(key.value == 1.0 and (obj.name, twin.name) == ("0.0 Shared", "0.1 Twin"),
                 f"objects sharing a mesh keep its shape key's value after an export ({key.value})")
        with export.ShapeExports([obj, twin], "MDL") as exports:
            exports.write(Path(folder) / "size")
        _require(key.value == 1.0, f"and after an export at sizes ({key.value})")


def run_pinned_shapes(addon) -> None:
    """Blender's Shape Key Lock shows the active key fully on: no export writes that, and it is locked again after."""
    export = importlib.import_module(f"{addon.__name__}.mesh.export")
    settings = bpy.context.scene.xiv_ie_settings
    settings.model_format = "MDL"
    settings.keep_shapekeys = True
    obj = _sphere(_rig("PinnedSkeleton"), "0.0 Pinned")
    keys = obj.data.shape_keys.key_blocks

    def pin(name: str) -> None:
        obj.active_shape_key_index = keys.find(name)
        obj.show_only_shape_key = True

    with tempfile.TemporaryDirectory(prefix="xiv-ie-pinned-shapes-") as folder:
        folder = Path(folder)
        for value in (0.0, 1.0):
            keys["Size"].value = value
            export.export_result(folder / f"free {value}", "MDL", export_objects=[obj])
        free = [(folder / f"free {value}.mdl").read_bytes() for value in (0.0, 1.0)]
        keys["Size"].value = 0.0
        pin("shp_test")
        export.export_result(folder / "pinned", "MDL", export_objects=[obj])
        _require((folder / "pinned.mdl").read_bytes() == free[0] and obj.show_only_shape_key,
                 "a pinned shape key is exported as a key, not in the mesh, and stays pinned")

        for keep in (True, False):
            settings.keep_shapekeys = keep
            for name in ("shp_test", "Size"):
                obj.show_only_shape_key = False
                keys["Size"].value = 1.0
                export.export_result(folder / "free size", "MDL", export_objects=[obj])
                pin(name)
                with export.ShapeExports([obj], "MDL") as exports:
                    for value in (0.0, 1.0):
                        keys["Size"].value = value
                        exports.write(folder / f"size {value}")
                written = [(folder / f"size {value}.mdl").read_bytes() for value in (0.0, 1.0)]
                _require(written[1] == (folder / "free size.mdl").read_bytes() and written[0] != written[1] and
                         obj.show_only_shape_key,
                         f"a mesh with {name} pinned exports each size, shape keys {'kept' if keep else 'left out'}")
        settings.keep_shapekeys = True

        def fails(*_args, **_kwargs):
            raise RuntimeError("injected export failure")

        for label, attempt in (
                ("an export", lambda: export.export_result(folder / "failed", "MDL", export_objects=[obj])),
                ("an export at sizes", lambda: export.ShapeExports([obj], "MDL").__enter__())):
            with patch.object(export.SceneHandler, "process_scene", fails):
                try:
                    attempt()
                except RuntimeError as error:
                    _require("injected" in str(error) and obj.show_only_shape_key, f"{label} that fails pins the key again")
                else:
                    raise AssertionError(f"{label}: the injected failure did not surface")
        with export.ShapeExports([obj], "FBX"):
            off = not obj.show_only_shape_key
        _require(off and obj.show_only_shape_key, "other formats at sizes take the pin off for the exports only")
    settings.keep_shapekeys = False


def run() -> None:
    with addon_session("_xiv_instant_edit_sizes") as addon:
        with temporary_scene_data():
            run_shape_exports(addon)
        with temporary_scene_data():
            run_modified_shapes(addon)
        with temporary_scene_data():
            run_pinned_shapes(addon)
            run_shared_mesh_keys(addon)
        with temporary_scene_data():
            run_stand_in(addon)
        with temporary_scene_data():
            run_substitutes(addon)
        with temporary_scene_data():
            run_mashup_substitutes(addon)
        root = _magic_fit_root()
        if root is None:
            print("[SKIP] Magic Fit's repository wasn't found: set MAGIC_FIT_ROOT to test with it")
            return
        with temporary_scene_data():
            run_magic_fit(addon, root)


if __name__ == "__main__":
    run()
