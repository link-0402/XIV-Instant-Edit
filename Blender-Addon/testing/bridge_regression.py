"""Blender checks for XIV Instant Edit staging isolation.

Call ``assert_staging_isolated(collection, created_objects, sentinels)`` after a
test import, where ``sentinels`` are user objects captured before the import.
"""
# Modified for XIV Instant Edit, 2026.

import http.client
import importlib
import json
import ntpath
import os
import socket
import struct
import sys
import tempfile
import types
from pathlib import Path
from types import SimpleNamespace
from urllib.error import URLError

import bpy
import numpy as np
from mathutils import Quaternion, Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from blender_fixtures import addon_session, temporary_scene_data


def _same_object(left, right) -> bool:
    """Compare Blender IDs without bpy_prop_collection object containment."""
    return left is right or (
        left is not None
        and right is not None
        and left.name == right.name
        and left.as_pointer() == right.as_pointer()
    )


def _require(condition: bool, message: str) -> None:
    if condition:
        print(f"[PASS] {message}")
    else:
        print(f"[FAIL] {message}")
        raise AssertionError(message)


def assert_staging_isolated(collection, created_objects, sentinels=()) -> None:
    """Assert that an XIV Instant Edit import stayed in its dedicated collection."""
    _require(
        not _same_object(collection, bpy.context.collection),
        "staging collection is not the ambient context collection",
    )
    _require(
        any(_same_object(item, collection) for item in bpy.data.collections),
        "staging collection is present in bpy.data.collections",
    )
    _require(
        collection.get("instant_edit_collection_kind") == "instant_edit",
        "staging collection has the XIV Instant Edit collection tag",
    )

    created_objects = tuple(created_objects)
    _require(
        all(
            any(_same_object(item, obj) for item in collection.objects)
            for obj in created_objects
        ),
        "every created object is linked to the staging collection",
    )
    _require(
        not any(
            _same_object(created, sentinel)
            for created in created_objects
            for sentinel in sentinels
        ),
        "created objects do not include user sentinel objects",
    )
    _require(
        all(obj.get("instant_edit_context_id") for obj in created_objects),
        "every created object has an XIV Instant Edit context tag",
    )


def assert_manifest_status(server, addon_root):
    manifest_path = addon_root / "blender_manifest.toml"
    manifest_version = server._load_addon_version(manifest_path)
    expected_version = next(
        line.split("=", 1)[1].strip().strip('"')
        for line in manifest_path.read_text(encoding="utf-8").splitlines()
        if line.startswith("version =")
    )
    _require(
        manifest_version == expected_version,
        "the Blender add-on manifest reports the current release version",
    )
    status_payload = server._status_payload()
    _require(
        manifest_version is not None and
        status_payload["addonVersion"] == manifest_version and
        status_payload["ok"] and
        status_payload["ready"] and
        status_payload["addonId"] == "xiv_instant_edit" and
        isinstance(status_payload["capabilities"], list),
        "the Blender status response reports the manifest version and existing readiness data",
    )
    with tempfile.TemporaryDirectory() as version_temp:
        version_root = Path(version_temp)
        _require(
            server._load_addon_version(version_root / "missing.toml") is None,
            "a missing Blender manifest produces an unknown add-on version",
        )
        invalid_manifest = version_root / "invalid.toml"
        invalid_manifest.write_text("version = [", encoding="utf-8")
        _require(
            server._load_addon_version(invalid_manifest) is None,
            "an invalid Blender manifest produces an unknown add-on version",
        )


def assert_model_file_safety(package_name):
    validators = importlib.import_module(f"{package_name}.io.model.exp.validators")
    model_file = importlib.import_module(f"{package_name}.xivpy.model.file")

    clean = validators.clean_material_path
    _require(
        clean("mt_c0101e0001_top_a") == "/mt_c0101e0001_top_a.mtrl" and clean("/mt_a.mtrl") == "/mt_a.mtrl" and
        clean("mt_a.mtrl.001") == "/mt_a.mtrl" and clean("mt_a.mtrl [Some Mod]") == "/mt_a.mtrl",
        "a bare material name is relative to the model's material folder: it gets the leading slash",
    )
    full = "chara/monster/m0001/obj/body/b0001/material/v0001/mt_m0001b0001_a.mtrl"
    _require(
        clean(full) == full and clean(full + ".001") == full and clean("bgcommon/hou/indoor/mt_x.mtrl") == "bgcommon/hou/indoor/mt_x.mtrl",
        "a full game material path is left as the model had it, not turned into a path under the model's folder",
    )

    # A model written over an existing one is written beside it and swapped in: a failure leaves the old file.
    with tempfile.TemporaryDirectory(prefix="xiv-ie-model-write-") as folder:
        target = Path(folder) / "model.mdl"
        target.write_bytes(b"old model")
        stub = types.SimpleNamespace(to_bytes=lambda: b"new model")
        model_file.XIVModel.to_file(stub, str(target))
        _require(target.read_bytes() == b"new model" and [path.name for path in Path(folder).iterdir()] == ["model.mdl"],
                 "writing a model replaces the file and leaves nothing beside it")
        original_replace = os.replace

        def failing_replace(*_args, **_kwargs):
            raise OSError("disk full")

        os.replace = failing_replace
        try:
            try:
                model_file.XIVModel.to_file(stub, str(target))
            except OSError:
                pass
            else:
                raise AssertionError("a failed replace did not surface")
        finally:
            os.replace = original_replace
        _require(target.read_bytes() == b"new model" and [path.name for path in Path(folder).iterdir()] == ["model.mdl"],
                 "a write that fails leaves the existing model as it was and removes its temporary file")


def assert_ambiguous_context_panels(package_name):
    """An object linked to two Instant Edit collections must not stop the Mesh Groups panel or the Material dialog from drawing."""
    materials_module = importlib.import_module(f"{package_name}.materials")
    mesh = bpy.data.meshes.new("Ambiguous mesh")
    obj = bpy.data.objects.new("0.0 Ambiguous", mesh)
    collections = [bpy.data.collections.new(f"Context {name}") for name in "AB"]
    try:
        for index, collection in enumerate(collections):
            collection["collection_kind"] = "instant_edit"
            collection["context_id"] = f"ambiguous-context-{index}"
            bpy.context.scene.collection.children.link(collection)
            collection.objects.link(obj)
        _require(
            materials_module._context_of(obj) == "" and materials_module.shared_base_contexts([obj]) == {},
            "an object in two Instant Edit collections is ambiguous to the panels without stopping them",
        )
    finally:
        bpy.data.objects.remove(obj, do_unlink=True)
        bpy.data.meshes.remove(mesh)
        for collection in collections:
            bpy.data.collections.remove(collection)


def assert_model_stream_options(package_name):
    helpers = importlib.import_module(f"{package_name}.io.model.com.helpers")
    model_file = importlib.import_module(f"{package_name}.xivpy.model.file")

    material_model = model_file.XIVModel()
    material_model.materials = [
        f"/mt_test_{index}.mtrl" for index in range(model_file.XIVModel.MATERIAL_LIMIT)
    ]
    material_model.validate()
    material_model.materials.append("/mt_test_over_limit.mtrl")
    try:
        material_model.validate()
    except ValueError:
        print("[PASS] a model over the material limit is refused")
    else:
        raise AssertionError("a model over the material limit was accepted")

    for version, expected in (
        (model_file.XIVModel.V5, "Pre-Dawntrail MDL version"),
        (0xDEADBEEF, "Unsupported MDL version 0xDEADBEEF"),
    ):
        try:
            model_file.XIVModel.from_bytes(struct.pack("<I", version))
        except ValueError as error:
            _require(expected in str(error), f"MDL version 0x{version:08X} is rejected clearly")
        else:
            raise AssertionError(f"unsupported MDL version 0x{version:08X} was accepted")

    # Vanilla hair stores vertices without a flow as the zero vector (127, 127, 127);
    # a flow colour at the centre is that vector's counterpart in Blender.
    flow_bytes = np.array(
        [[127, 127, 127, 255], [128, 128, 128, 0], [127, 254, 127, 255], [0, 0, 255, 255]], dtype=np.uint8)
    _require(
        helpers.zero_flow_bytes(flow_bytes).tolist() == [True, True, False, False],
        "zero flow vectors are told apart from flow directions",
    )
    flow_colours = np.array([[0.5, 0.5], [0.55, 0.45], [1.0, 0.5], [0.5, 0.0]], dtype=np.float32)
    _require(
        helpers.zero_flow_colours(flow_colours).tolist() == [True, True, False, False],
        "centre flow colours carry no direction",
    )
    _require(helpers.ZERO_FLOW_BYTES == (127, 127, 127, 255), "zero flow is written the way vanilla models store it")



def assert_material_previews(material_preview):
    with temporary_scene_data():
        with tempfile.TemporaryDirectory() as preview_temp:
            import_directory = Path(preview_temp) / ("a" * 32)
            preview_directory = import_directory / "preview"
            preview_directory.mkdir(parents=True)
            model_path = import_directory / "model.mdl"
            model_path.write_bytes(b"synthetic model")
            diffuse_bytes = bytes((255, 0, 0, 255, 0, 255, 0, 128))
            normal_bytes = bytes((128, 128, 255, 255))
            index_bytes = bytes((0, 255, 0, 255, 0, 0, 0, 255))
            (preview_directory / "diffuse.rgba").write_bytes(diffuse_bytes)
            (preview_directory / "normal.rgba").write_bytes(normal_bytes)
            (preview_directory / "index.rgba").write_bytes(index_bytes)
            # Normal B is character.shpk opacity; the 4x2 diffuse is larger
            # than the 2x1 index and must keep its own resolution.
            (preview_directory / "normal_opacity.rgba").write_bytes(bytes((128, 128, 128, 255)))
            (preview_directory / "diffuse_wide.rgba").write_bytes(bytes(range(32)))

            def colorset_row(diffuse, roughness=0.0, metalness=0.0, emissive=(0.0, 0.0, 0.0)):
                row = [0.0] * 32
                row[0:3] = diffuse
                row[8:11] = emissive
                row[16] = roughness
                row[18] = metalness
                return row

            def character_textures(diffuse_file):
                return [{
                    "usage": "index", "samplerId": 0x565F8FD8, "samplerFlags": 0,
                    "gamePath": "chara/equipment/e0001/texture/sheer_id.tex", "file": "index.rgba",
                    "width": 2, "height": 1, "uvSet": 0, "colorSpace": "Non-Color",
                }, {
                    "usage": "normal", "samplerId": 0x0C5EC1F1, "samplerFlags": 0,
                    "gamePath": "chara/equipment/e0001/texture/sheer_n.tex", "file": "normal_opacity.rgba",
                    "width": 1, "height": 1, "uvSet": 0, "colorSpace": "Non-Color",
                }, {
                    "usage": "diffuse", "samplerId": 0x115306BE, "samplerFlags": 0,
                    "gamePath": "chara/equipment/e0001/texture/sheer_base.tex", "file": diffuse_file,
                    "width": 4, "height": 2, "uvSet": 0, "colorSpace": "sRGB",
                }]

            sheer_colorset = {
                "width": 8,
                "height": 2,
                "values": colorset_row((1.0, 0.0, 0.0), 0.25, 0.75, (2.0, 0.0, 0.0)) + colorset_row((0.0, 0.0, 1.0)),
            }
            alpha_threshold = {"id": 0x29AC0223, "values": [0.5]}
            preview_manifest = {
                "schema": "instant-edit.material-preview",
                "version": 1,
                "warnings": ["One optional sampler was unavailable"],
                "excludedMaterials": ["/mt_c0201b0001_bibo.mtrl"],
                "materials": [{
                    "modelMaterial": "/mt_c0101e0001_top_a.mtrl",
                    "gamePath": "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl",
                    "shaderPackage": "character.shpk",
                    "additionalData": "01020304",
                    "shaderKeys": [{"category": 1, "value": 2}],
                    "shaderConstants": [{"id": 3, "values": [0.5]}],
                    "colorSet": {
                        "width": 1,
                        "height": 1,
                        "values": [1.0, 0.5, 0.25, 1.0],
                    },
                    "textures": [{
                        "usage": "diffuse",
                        "samplerId": 0x115306BE,
                        "samplerFlags": 0,
                        "gamePath": "chara/common/texture/test_d.tex",
                        "file": "diffuse.rgba",
                        "width": 2,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "sRGB",
                    }, {
                        "usage": "normal",
                        "samplerId": 0x0C5EC1F1,
                        "samplerFlags": 0,
                        "gamePath": "chara/common/texture/test_n.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 1,
                        "colorSpace": "Non-Color",
                    }, {
                        "usage": "mask",
                        "samplerId": 0x8A4E82B6,
                        "samplerFlags": 0,
                        "gamePath": "chara/common/texture/test_m.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }],
                }, {
                    "modelMaterial": "/mt_gear.mtrl",
                    "gamePath": "chara/equipment/e0001/material/v0001/mt_gear.mtrl",
                    "shaderPackage": "character.shpk",
                    "additionalData": "",
                    "shaderKeys": [],
                    "shaderConstants": [],
                    "colorSet": {
                        "width": 8,
                        "height": 2,
                        "values": (
                            [1.0, 0.0, 0.0] + [0.0] * 29
                            + [0.0, 0.0, 1.0] + [0.0] * 29
                        ),
                    },
                    "textures": [{
                        "usage": "index",
                        "samplerId": 0x565F8FD8,
                        "samplerFlags": 0,
                        "gamePath": "chara/equipment/e0001/texture/test_id.tex",
                        "file": "index.rgba",
                        "width": 2,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }, {
                        "usage": "normal",
                        "samplerId": 0x0C5EC1F1,
                        "samplerFlags": 0,
                        "gamePath": "chara/equipment/e0001/texture/test_n.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }],
                }, {
                    "modelMaterial": "/mt_empty.mtrl",
                    "gamePath": "chara/equipment/e0001/material/v0001/mt_empty.mtrl",
                    "shaderPackage": "character.shpk",
                    "additionalData": "",
                    "shaderKeys": [],
                    "shaderConstants": [],
                    "colorSet": None,
                    "textures": [],
                }, {
                    "modelMaterial": "/mt_c0101h0001_hir_a.mtrl",
                    "gamePath": "chara/human/c0101/obj/hair/h0001/material/v0001/mt_c0101h0001_hir_a.mtrl",
                    "shaderPackage": "hair.shpk",
                    "materialFlags": 0x10,
                    "additionalData": "",
                    "shaderKeys": [],
                    "shaderConstants": [],
                    "colorSet": None,
                    "textures": [{
                        "usage": "normal",
                        "samplerId": 0x0C5EC1F1,
                        "samplerFlags": 0,
                        "gamePath": "chara/human/c0101/obj/hair/h0001/texture/c0101h0001_hir_n.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }, {
                        "usage": "mask",
                        "samplerId": 0x8A4E82B6,
                        "samplerFlags": 0,
                        "gamePath": "chara/human/c0101/obj/hair/h0001/texture/c0101h0001_hir_m.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }],
                }, {
                    "modelMaterial": "/mt_c0101f0001_etc_a.mtrl",
                    "gamePath": "chara/human/c0101/obj/face/f0001/material/mt_c0101f0001_etc_a.mtrl",
                    "shaderPackage": "hair.shpk",
                    "materialFlags": 0x1D,
                    "additionalData": "",
                    "shaderKeys": [],
                    "shaderConstants": [],
                    "colorSet": None,
                    "textures": [{
                        "usage": "normal",
                        "samplerId": 0x0C5EC1F1,
                        "samplerFlags": 0,
                        "gamePath": "chara/human/c0101/obj/face/f0001/texture/c0101f0001_etc_n.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }],
                }, {
                    "modelMaterial": "/mt_sheer.mtrl",
                    "gamePath": "chara/equipment/e0001/material/v0001/mt_sheer.mtrl",
                    "shaderPackage": "character.shpk",
                    "materialFlags": 0x10,
                    "additionalData": "",
                    "shaderKeys": [{"category": 0xB616DC5A, "value": 0x600EF9DF}],
                    "shaderConstants": [alpha_threshold],
                    "colorSet": sheer_colorset,
                    "textures": character_textures("diffuse_wide.rgba"),
                }, {
                    "modelMaterial": "/mt_cutout.mtrl",
                    "gamePath": "chara/equipment/e0001/material/v0001/mt_cutout.mtrl",
                    "shaderPackage": "character.shpk",
                    "materialFlags": 0x01,
                    "additionalData": "",
                    "shaderKeys": [],
                    "shaderConstants": [alpha_threshold],
                    "colorSet": sheer_colorset,
                    "textures": character_textures("diffuse_wide.rgba"),
                }, {
                    "modelMaterial": "/mt_solid.mtrl",
                    "gamePath": "chara/equipment/e0001/material/v0001/mt_solid.mtrl",
                    "shaderPackage": "character.shpk",
                    "materialFlags": 0x10,
                    "additionalData": "",
                    "shaderKeys": [],
                    "shaderConstants": [],
                    "colorSet": sheer_colorset,
                    "textures": character_textures("diffuse_wide.rgba"),
                }, {
                    "modelMaterial": "/mt_c0101f0001_etc_c.mtrl",
                    "gamePath": "chara/human/c0101/obj/face/f0001/material/mt_c0101f0001_etc_c.mtrl",
                    "shaderPackage": "characterocclusion.shpk",
                    "materialFlags": 0x1D,
                    "additionalData": "02000000",
                    "shaderKeys": [],
                    "shaderConstants": [],
                    "colorSet": None,
                    "textures": [{
                        "usage": "normal",
                        "samplerId": 0x0C5EC1F1,
                        "samplerFlags": 0,
                        "gamePath": "chara/common/texture/eye/eyelids_shadow.tex",
                        "file": "normal.rgba",
                        "width": 1,
                        "height": 1,
                        "uvSet": 0,
                        "colorSpace": "Non-Color",
                    }],
                }],
            }
            manifest_path = preview_directory / "materials.json"
            manifest_path.write_text(json.dumps(preview_manifest), encoding="utf-8")
            preview_package = material_preview.load_preview_manifest(
                str(manifest_path),
                str(model_path),
            )
            _require(
                len(preview_package.materials) == 9,
                "a bounded synthetic material-preview manifest is accepted",
            )
            warning_count = len(preview_package.warnings)
            _require(
                material_preview.create_preview_material(
                    "/mt_c0201b0001_bibo.mtrl",
                    (0.8, 0.1, 0.8, 1.0),
                    preview_package,
                    "excluded-context",
                ) is None and len(preview_package.warnings) == warning_count,
                "intentionally excluded body materials retain placeholders without warnings",
            )
            preview_material_one = material_preview.create_preview_material(
                "/mt_c0101e0001_top_a.mtrl",
                (0.2, 0.3, 0.4, 1.0),
                preview_package,
                "context-one",
            )
            preview_material_two = material_preview.create_preview_material(
                "/mt_c0101e0001_top_a.mtrl",
                (0.2, 0.3, 0.4, 1.0),
                preview_package,
                "context-two",
            )
            _require(
                preview_material_one is not None and preview_material_two is not None,
                "synthetic preview materials are created",
            )
            _require(
                preview_material_one.as_pointer() != preview_material_two.as_pointer(),
                "preview materials remain local to each import context",
            )
            _require(
                preview_material_one["xiv_shader_package"] == "character.shpk"
                and "xiv_colorset" in preview_material_one,
                "shader and colorset metadata are retained on the Blender material",
            )
            principled = next(
                node for node in preview_material_one.node_tree.nodes
                if node.bl_idname == "ShaderNodeBsdfPrincipled"
            )
            _require(
                principled.inputs["Base Color"].is_linked,
                "the diffuse image drives Principled base color",
            )
            _require(
                principled.inputs["Normal"].is_linked,
                "the tangent normal map drives the Principled normal input",
            )
            gear_material = material_preview.create_preview_material(
                "/mt_gear.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "gear-context",
            )
            _require(
                gear_material is not None,
                "character gear can build a preview without a diffuse texture",
            )
            gear_principled = next(
                node for node in gear_material.node_tree.nodes
                if node.bl_idname == "ShaderNodeBsdfPrincipled"
            )
            gear_base_node = gear_principled.inputs["Base Color"].links[0].from_node
            _require(
                gear_base_node.image.get("instant_edit_preview_usage") == "colorset-base",
                "gear base color is synthesized from its colorset and index texture",
            )
            hair_material = material_preview.create_preview_material(
                "/mt_c0101h0001_hir_a.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "hair-context",
            )
            hair_principled = next(
                node for node in hair_material.node_tree.nodes
                if node.bl_idname == "ShaderNodeBsdfPrincipled"
            )
            _require(
                hair_principled.inputs["Base Color"].links[0].from_node.image.get("instant_edit_preview_usage")
                == "hair-base",
                "hair.shpk materials without a diffuse build the approximate hair preview",
            )
            _require(
                all(material.surface_render_method == "DITHERED"
                    for material in (preview_material_one, gear_material, hair_material)),
                "gear and hair previews both use the Dithered render method",
            )
            gear_pixels = np.asarray(gear_base_node.image.pixels[:], dtype=np.float32).reshape((1, 2, 4))
            _require(
                gear_pixels[0, 0, 0] > 0.99 and gear_pixels[0, 0, 2] < 0.01
                and gear_pixels[0, 1, 2] > 0.99 and gear_pixels[0, 1, 0] < 0.01,
                "colorset row selection and interpolation produce the expected gear colors",
            )

            def linked_from(socket):
                return socket.links[0].from_node if socket.is_linked else None

            def principled_of(material):
                return next(
                    node for node in material.node_tree.nodes
                    if node.bl_idname == "ShaderNodeBsdfPrincipled"
                )

            sheer_material = material_preview.create_preview_material(
                "/mt_sheer.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "sheer-context",
            )
            sheer_principled = principled_of(sheer_material)
            _require(
                sheer_material.surface_render_method == "BLENDED"
                and not sheer_material.use_transparency_overlap
                and not sheer_material.use_backface_culling,
                "translucent gear blends its nearest layer and shows the backfaces its material keeps",
            )
            sheer_alpha = linked_from(sheer_principled.inputs["Alpha"])
            sheer_normal_image = linked_from(sheer_alpha.inputs[0]).image
            _require(
                sheer_alpha.operation == "DIVIDE"
                and abs(sheer_alpha.inputs[1].default_value - 0.5) < 1e-6
                and sheer_normal_image["instant_edit_preview_usage"] == "normal",
                "translucent opacity is normal B divided by the alpha threshold",
            )
            normal_pixels = np.asarray(sheer_normal_image.pixels[:], dtype=np.float32)
            _require(
                normal_pixels[2] > 0.99 and abs(normal_pixels[3] - 128 / 255) < 0.01,
                "normal previews rebuild Z and carry normal B opacity in alpha",
            )
            sheer_base = linked_from(sheer_principled.inputs["Base Color"])
            base_sources = {
                linked_from(socket).image.get("instant_edit_preview_usage"): linked_from(socket).image
                for socket in sheer_base.inputs
                if socket.is_linked
            }
            _require(
                sheer_base.blend_type == "MULTIPLY"
                and set(base_sources) == {"colorset-base", "diffuse"}
                and tuple(base_sources["diffuse"].size) == (4, 2),
                "compatibility-mode diffuse multiplies the colorset at the diffuse's own resolution",
            )
            surface_image = linked_from(
                linked_from(sheer_principled.inputs["Metallic"]).inputs["Color"]
            ).image
            surface_pixels = np.asarray(surface_image.pixels[:], dtype=np.float32).reshape((1, 2, 4))
            _require(
                surface_image["instant_edit_preview_usage"] == "colorset-surface"
                and abs(surface_pixels[0, 0, 0] - 0.25) < 0.01
                and abs(surface_pixels[0, 0, 1] - 0.75) < 0.01,
                "colorset roughness and metalness drive the Principled material",
            )
            _require(
                sheer_principled.inputs["Emission Color"].is_linked
                and abs(sheer_principled.inputs["Emission Strength"].default_value - 2.0) < 1e-6,
                "HDR colorset emission keeps its strength",
            )

            cutout_material = material_preview.create_preview_material(
                "/mt_cutout.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "cutout-context",
            )
            cutout_principled = principled_of(cutout_material)
            cutout_alpha = linked_from(cutout_principled.inputs["Alpha"])
            _require(
                cutout_material.surface_render_method == "DITHERED"
                and cutout_material.use_backface_culling
                and cutout_alpha.operation == "GREATER_THAN"
                and abs(cutout_alpha.inputs[1].default_value - 0.5) < 1e-4,
                "opaque gear cuts opacity at the alpha threshold instead of dithering it",
            )
            solid_material = material_preview.create_preview_material(
                "/mt_solid.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "solid-context",
            )
            _require(
                solid_material.surface_render_method == "DITHERED"
                and not principled_of(solid_material).inputs["Alpha"].is_linked,
                "translucent gear without an alpha threshold draws solid, as the game draws it",
            )
            _require(
                linked_from(cutout_principled.inputs["Base Color"]).image.get("instant_edit_preview_usage")
                == "colorset-base",
                "the default multi-material mode takes its color from the colorset alone",
            )
            _require(
                hair_material.surface_render_method == "DITHERED"
                and not hair_material.use_backface_culling,
                "translucent hair cards stay dithered",
            )
            lash_material = material_preview.create_preview_material(
                "/mt_c0101f0001_etc_a.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "lash-context",
            )
            _require(
                lash_material.surface_render_method == "BLENDED"
                and not lash_material.use_transparency_overlap
                and lash_material.use_backface_culling,
                "hair.shpk lashes on a face blend instead of dithering",
            )
            occlusion_material = material_preview.create_preview_material(
                "/mt_c0101f0001_etc_c.mtrl",
                (0.8, 0.1, 0.8, 1.0),
                preview_package,
                "occlusion-context",
            )
            occlusion_output = next(
                node for node in occlusion_material.node_tree.nodes
                if node.bl_idname == "ShaderNodeOutputMaterial"
            )
            _require(
                linked_from(occlusion_output.inputs["Surface"]).bl_idname == "ShaderNodeBsdfTransparent"
                and not any(node.bl_idname == "ShaderNodeTexImage" for node in occlusion_material.node_tree.nodes)
                and occlusion_material.use_transparent_shadow
                and occlusion_material.diffuse_color[3] == 0.0
                and occlusion_material["xiv_shader_package"] == "characterocclusion.shpk",
                "the eye occlusion shell draws fully transparent instead of an opaque card over the eyes",
            )
            preview_images = list(preview_package.created_images)
            _require(
                {image.colorspace_settings.name for image in preview_images} == {"sRGB", "Non-Color"},
                "diffuse and data images use the expected Blender color spaces",
            )
            mask_image = next(
                image for image in preview_images
                if image.get("instant_edit_preview_usage") == "mask"
            )
            _require(
                mask_image["xiv_sampler_id"] == "0x8A4E82B6",
                "unsigned FFXIV sampler IDs are retained without overflowing Blender properties",
            )
            _require(
                all(image.packed_file is not None or image.source == "GENERATED" for image in preview_images),
                "all preview images are packed or blend-resident generated images",
            )
            _require(
                material_preview.create_preview_material(
                    "/mt_empty.mtrl",
                    (0.8, 0.1, 0.8, 1.0),
                    preview_package,
                    "context-missing",
                ) is None,
                "a material without usable textures retains the importer placeholder fallback",
            )

            escaped_file = import_directory / "escape.rgba"
            escaped_file.write_bytes(normal_bytes)
            wrong_size_manifest = json.loads(json.dumps(preview_manifest))
            wrong_size_manifest["materials"][0]["textures"][0].update({
                "file": "normal.rgba",
                "width": 2,
                "height": 2,
            })
            wrong_size_manifest["materials"][0]["textures"] = [
                wrong_size_manifest["materials"][0]["textures"][0]
            ]
            manifest_path.write_text(json.dumps(wrong_size_manifest), encoding="utf-8")
            try:
                material_preview.load_preview_manifest(str(manifest_path), str(model_path))
            except material_preview.PreviewValidationError:
                print("[PASS] preview texture byte-count mismatches are rejected")
            else:
                raise AssertionError("a preview texture byte-count mismatch was accepted")

            traversal_manifest = json.loads(json.dumps(preview_manifest))
            traversal_manifest["materials"][0]["textures"][0].update({
                "file": "../escape.rgba",
                "width": 1,
                "height": 1,
            })
            traversal_manifest["materials"][0]["textures"] = [
                traversal_manifest["materials"][0]["textures"][0]
            ]
            manifest_path.write_text(json.dumps(traversal_manifest), encoding="utf-8")
            try:
                material_preview.load_preview_manifest(str(manifest_path), str(model_path))
            except material_preview.PreviewValidationError:
                print("[PASS] preview manifest path traversal is rejected")
            else:
                raise AssertionError("preview manifest path traversal was accepted")

            invalid_flags_manifest = json.loads(json.dumps(preview_manifest))
            invalid_flags_manifest["materials"][0]["materialFlags"] = -1
            manifest_path.write_text(json.dumps(invalid_flags_manifest), encoding="utf-8")
            try:
                material_preview.load_preview_manifest(str(manifest_path), str(model_path))
            except material_preview.PreviewValidationError:
                print("[PASS] invalid material flags are rejected")
            else:
                raise AssertionError("invalid material flags were accepted")
            material_preview.discard_preview_data(preview_package)



def run_staging_isolation_regression(addon) -> None:
    """Run the context-isolation regression in headless Blender."""
    addon_root = Path(__file__).resolve().parents[1]
    package_name = addon.__name__
    temp_path = None
    staging = None
    created_objects = ()
    existing_collection = None
    existing_mesh = None
    explicit_context_collection = None
    explicit_context_mesh = None
    skeleton = None
    sentinel = None

    try:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        ambient = bpy.context.collection

        sentinel_mesh = bpy.data.meshes.new("InstantEditRegressionSentinelMesh")
        sentinel = bpy.data.objects.new("InstantEditRegressionSentinel", sentinel_mesh)
        ambient.objects.link(sentinel)

        bpy.ops.object.select_all(action="DESELECT")
        sentinel.select_set(True)
        bpy.context.view_layer.objects.active = sentinel
        before_selected = tuple(bpy.context.selected_objects)
        before_active = bpy.context.view_layer.objects.active

        with tempfile.NamedTemporaryFile(suffix=".mdl", delete=False) as mdl_file:
            temp_path = Path(mdl_file.name)
            mdl_file.write(b"regression placeholder")

        ops = importlib.import_module(f"{package_name}.instant_edit.ops")
        props = importlib.import_module(f"{package_name}.instant_edit.props")
        context_module = importlib.import_module(f"{package_name}.instant_edit.context")
        server = importlib.import_module(f"{package_name}.instant_edit.server")
        plugin_http = importlib.import_module(f"{package_name}.instant_edit.plugin_http")
        material_preview = importlib.import_module(
            f"{package_name}.instant_edit.material_preview"
        )
        assert_manifest_status(server, addon_root)

        _require(
            [item[0] for item in props._export_destination_items(None, bpy.context)] == [props.NO_EXPORT_CONTEXT],
            "an empty scene retains the permanent Context sentinel",
        )
        assert_model_stream_options(package_name)
        assert_model_file_safety(package_name)
        assert_ambiguous_context_panels(package_name)

        base_import = {
            "schema": "instant-edit.context",
            "version": 1,
            "pluginInstanceId": "plugin-instance",
            "contextId": "context-id",
            "importId": "import-id",
            "capability": "capability",
            "filePath": r"C:\Temp\instant-edit-import.mdl",
            "sourceGamePath": "chara/equipment/e0001/model/c0101e0001_top.mdl",
            "objectIndex": 0,
            "displayName": "Regression Model",
            "callbackPort": 42428,
            "targetFilePath": r"D:\Penumbra\SourceMod\models\original.mdl",
            "managedDestination": r"D:\Penumbra\SourceMod\models",
            "sourceModDirectory": "SourceModDirectory",
            "sourceModName": "Source Mod",
            "sourceModRootPath": r"D:\Penumbra\SourceMod",
            "targetRelativePath": "Files/models/original.mdl",
            "resourceManifestVersion": 0,
            "resourceManifestStatus": "capture_failed",
        }
        validated = server._ImportHandler._validate_import(base_import)
        _require(
            "skeletonPath" not in server._ImportHandler._validate_import(
                {**base_import, "skeletonPath": "/etc/passwd"}),
            "a skeletonPath sent with an import is dropped: only the staging step may name the skeleton file",
        )
        with tempfile.TemporaryDirectory(prefix="xiv-ie-open-folder-") as mod_root:
            a_file = Path(mod_root) / "payload.exe"
            a_file.write_bytes(b"")
            _require(
                ops.mod_folder_to_open(mod_root) == Path(mod_root)
                and all(ops.mod_folder_to_open(bad) is None
                        for bad in ("", str(a_file), str(Path(mod_root) / "missing"), "relative/folder",
                                    "\\\\host\\share\\mod", "//host/share/mod", "/\\host\\share\\mod", r"D:\Penumbra\Not\Here")),
                "Open Mod Folder only opens an existing local folder, never a file or a network path stored in a .blend",
            )
        try:
            server._ImportHandler._validate_import({**base_import, "schema": "instant-edit.import"})
        except ValueError:
            print("[PASS] transitional import envelopes are rejected")
        else:
            raise AssertionError("a transitional import envelope was accepted")
        scaled_import = server._ImportHandler._validate_import(
            {**base_import, "racialScaling": {"modelRace": "c0201", "race": "c0801"}})
        _require(
            validated["racialScaling"] == "" and
            server._ImportHandler._validate_import({**base_import, "racialScaling": None})["racialScaling"] == "" and
            scaled_import["racialScaling"] == "c0201 to c0801",
            "a racially scaled import request becomes the mesh tag \"c0201 to c0801\"; others have none",
        )
        for bad_scaling in ("c0201 to c0801", {"modelRace": "c0201"}, {"modelRace": "c0801", "race": "c0801"},
                            {"modelRace": "0201", "race": "c0801"}, {"modelRace": "c0201", "race": 801}):
            try:
                server._ImportHandler._validate_import({**base_import, "racialScaling": bad_scaling})
            except ValueError as error:
                _require(getattr(error, "code", "") == "invalid_racial_scaling",
                         f"a malformed racial scaling {bad_scaling!r} is refused")
            else:
                raise AssertionError(f"a malformed racial scaling was accepted: {bad_scaling!r}")
        _require(
            validated["targetFilePath"] == r"D:\Penumbra\SourceMod\models\original.mdl",
            "the original physical model target is preserved in Blender's import context",
        )
        _require(
            validated["managedDestination"] == r"D:\Penumbra\SourceMod\models",
            "the original target folder is preserved",
        )
        _require(
            validated["targetRelativePath"] == "Files/models/original.mdl",
            "the durable target-relative path survives the import envelope",
        )
        pending_import = server._ImportHandler._validate_import({
            **base_import,
            "version": 2,
            "contextId": "vanilla-context",
            "importId": "vanilla-import",
            "sourceKind": "game",
            "sourceGamePath": "chara/equipment/e0002/model/c0101e0002_top.mdl",
            "resolvedGamePath": "chara/equipment/e0003/model/c0101e0003_top.mdl",
            "destinationState": "new_mod_required",
            "targetFilePath": None,
            "managedDestination": None,
            "sourceModDirectory": None,
            "sourceModName": None,
            "sourceModRootPath": None,
            "targetRelativePath": None,
            "targetCollectionId": "11111111-1111-1111-1111-111111111111",
            "targetCollectionName": "Player Collection",
        })
        _require(
            pending_import["destinationState"] == "new_mod_required" and
            pending_import["managedDestination"] == "" and
            pending_import["sourceGamePath"].endswith("e0002_top.mdl") and
            pending_import["resolvedGamePath"].endswith("e0003_top.mdl"),
            "v2 pending game contexts accept empty destinations and retain consumer and resolved paths",
        )
        try:
            server._ImportHandler._validate_import({
                **pending_import,
                "resolvedGamePath": r"C:\Game\rooted.mdl",
            })
        except ValueError:
            print("[PASS] pending game contexts reject rooted resolved paths")
        else:
            raise AssertionError("a pending game context accepted a rooted resolved path")
        pending_collection = context_module.create_collection(
            bpy.context.scene,
            {
                "context_id": "pending-collection-context",
                "schema": context_module.SCHEMA,
                "version": 2,
                "plugin_instance_id": "plugin-instance",
                "capability": "capability",
                "source_game_path": pending_import["sourceGamePath"],
                "source_kind": "game",
                "resolved_game_path": pending_import["resolvedGamePath"],
                "destination_state": "new_mod_required",
                "managed_destination": "",
                "target_file_path": "",
                "source_mod_directory": "",
                "source_mod_name": "",
                "source_mod_root_path": "",
                "target_relative_path": "",
                "target_collection_id": pending_import["targetCollectionId"],
                "target_collection_name": pending_import["targetCollectionName"],
                "resource_manifest_version": 0,
                "resource_manifest_status": "capture_failed",
                "import_id": "pending-collection-import",
                "callback_port": 42428,
                "import_file_name": "vanilla.mdl",
            },
        )
        pending_mesh_data = bpy.data.meshes.new("PendingContextMeshData")
        pending_mesh_data.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        pending_mesh = bpy.data.objects.new("0.0 Pending Context", pending_mesh_data)
        pending_collection.objects.link(pending_mesh)
        pending_ref = context_module.validate_context("pending-collection-context", bpy.context.scene)
        _require(
            pending_ref.destination_state == "new_mod_required",
            "pending collection validates as a pending game context",
        )
        context_module.apply_authoritative_context(pending_collection, {
            "schema": context_module.SCHEMA,
            "version": 2,
            "pluginInstanceId": "plugin-instance",
            "contextId": "pending-collection-context",
            "importId": "pending-collection-import",
            "capability": "promoted-capability",
            "sourceGamePath": pending_import["sourceGamePath"],
            "sourceKind": "game",
            "resolvedGamePath": pending_import["resolvedGamePath"],
            "destinationState": "ready",
            "managedDestination": r"D:\Penumbra\Vanilla Edit\Files\chara\equipment\e0002\model",
            "targetFilePath": r"D:\Penumbra\Vanilla Edit\Files\chara\equipment\e0002\model\c0101e0002_top.mdl",
            "sourceModDirectory": "Vanilla Edit",
            "sourceModStableId": "22222222-2222-2222-2222-222222222222",
            "sourceModName": "Vanilla Edit",
            "sourceModRootPath": r"D:\Penumbra\Vanilla Edit",
            "targetRelativePath": "Files/chara/equipment/e0002/model/c0101e0002_top.mdl",
            "targetCollectionId": pending_import["targetCollectionId"],
            "targetCollectionName": pending_import["targetCollectionName"],
            "resourceManifestVersion": 0,
            "resourceManifestStatus": "capture_failed",
            "callbackPort": 42428,
        })
        promoted_ref = context_module.validate_context("pending-collection-context", bpy.context.scene)
        _require(
            promoted_ref.destination_state == "ready" and
            promoted_ref.source_mod_directory == "Vanilla Edit" and
            promoted_ref.source_mod_stable_id == "22222222-2222-2222-2222-222222222222" and
            promoted_ref.target_relative_path.startswith("Files/chara/"),
            "an authoritative export receipt promotes pending collection metadata, including the new mod's "
            "stable id, to a normal destination",
        )

        # A reattach answer that would not validate leaves the collection's metadata as it was.
        bad_answer = {
            field.wire: context_module._value(pending_collection, field.name, field.default)
            for field in context_module.CONTEXT_FIELDS
        }
        bad_answer.update(capability="replaced-capability", destinationState="bogus")
        try:
            context_module.reattach_context(pending_collection, bad_answer, bpy.context.scene)
        except context_module.ContextValidationError:
            pass
        else:
            raise AssertionError("a reattach answer with an invalid destination state was taken on")
        _require(
            pending_collection.get("capability") == "promoted-capability" and
            pending_collection.get("instant_edit_capability") == "promoted-capability" and
            context_module._value(pending_collection, "destination_state") == "ready" and
            context_module.validate_context("pending-collection-context", bpy.context.scene) is not None,
            "a reattach answer that doesn't validate is rolled back instead of breaking the context",
        )

        # A scene-side problem (a mesh renamed outside "1.2 Name") is the scene's to fix: the answer stays.
        good_answer = {
            field.wire: context_module._value(pending_collection, field.name, field.default)
            for field in context_module.CONTEXT_FIELDS
        }
        good_answer.update(capability="reattached-capability")
        renamed = next(obj for obj in pending_collection.objects if obj.type == "MESH")
        kept_name = renamed.name
        renamed.name = "Body"
        try:
            context_module.reattach_context(pending_collection, good_answer, bpy.context.scene)
        except context_module.ContextSceneError:
            pass
        else:
            raise AssertionError("a mesh named outside the pattern validated")
        finally:
            renamed.name = kept_name
        _require(
            context_module._value(pending_collection, "capability") == "reattached-capability" and
            context_module.validate_context("pending-collection-context", bpy.context.scene) is not None,
            "a reattach the scene's objects fail keeps the plugin's answer instead of asking to re-import",
        )
        context_module.reattach_context(
            pending_collection, {**good_answer, "capability": "promoted-capability"}, bpy.context.scene)

        # One field table drives the add-on's side of the protocol, and it matches the plugin's.
        protocol = json.loads(
            (Path(__file__).resolve().parents[2] / "Tests" / "TestSupport" / "context-protocol.json")
            .read_text(encoding="utf-8"))
        fields = context_module.CONTEXT_FIELDS
        _require(
            [field.wire for field in fields] == protocol["fields"] and
            context_module.SCHEMA == protocol["schema"] and
            context_module.VERSION == protocol["currentVersion"] and
            context_module.SUPPORTED_VERSIONS == set(protocol["supportedVersions"]),
            "the add-on's context fields, schema and versions match Tests/TestSupport/context-protocol.json",
        )
        _require(
            server.MAX_IMPORT_FILES == protocol["importFilesLimit"],
            "the add-on's /import/files limit matches the plugin's (Tests/TestSupport/context-protocol.json)",
        )
        # The plugin ignores fields it doesn't know: the export messages, with everything optional in
        # them, only use the listed ones (ExportContextRegression checks the plugin's side).
        message_ref = SimpleNamespace(plugin_instance_id="plugin", context_id="context", capability="capability")
        message_props = SimpleNamespace(create_attribute_groups=True)
        message_target = SimpleNamespace(kind="GROUP", selection_id="group:1")
        message_file = (message_ref, "export-id", Path("model.mdl"), 1, "0" * 64, message_props)
        messages = {
            "export": ops.build_export_payload(
                *message_file, "Name", "Group", message_target, new_mod_name="Mod", est_entries=[],
                racial_scaling_race=801, hair_skeleton={}),
            "raceExport": ops.build_race_payload(*message_file, 801, new_mod_name="Mod", est_entries=[]),
            "sizesExport": {
                **ops.build_sizes_payload(message_ref, "export-id", [], "Large", message_props, "Group", None,
                                          est_entries=[], racial_scaling_race=801),
                **ops.build_sizes_payload(message_ref, "export-id", [], "Large", message_props, "Group", "group:1")},
        }
        for name, message in messages.items():
            unread = sorted(set(message) - set(protocol["messages"][name]))
            _require(not unread and "createAttributeGroups" in message and "estEntries" in message,
                     f"the {name} message only has fields the plugin reads: {unread}")
        operator = bpy.ops.xiv_ie.instant_import.get_rna_type().properties
        mismatched = [
            field.name for field in fields
            if field.name not in operator
            or operator[field.name].type != ("INT" if field.kind is int else "STRING")
            or operator[field.name].default != field.default
        ]
        _require(not mismatched, f"the import operator has a property for every context field: {mismatched}")
        server_module = importlib.import_module(f"{addon.__name__}.instant_edit.server")
        operator_values = server_module._import_operator_context({
            **{field.wire: field.default for field in fields},
            "sourceGamePath": "chara/x.mdl", "version": 3, "callbackPort": 42428,
        })
        _require(
            list(operator_values) == list(context_module.CONTEXT_FIELD_NAMES) and
            operator_values["resolved_game_path"] == "chara/x.mdl" and
            operator_values["callback_port"] == 42428,
            "a queued import hands the operator every context field, with the resolved path defaulted",
        )
        ref_fields = set(context_module.ContextRef.__dataclass_fields__)
        _require(
            set(context_module.CONTEXT_FIELD_NAMES) - {"schema", "version"} <= ref_fields,
            "a validated context reference carries every routing field",
        )
        context_module._set(pending_collection, "source_mod_stable_id", "22222222-2222-2222-2222-222222222222")
        context_module._set(pending_collection, "destination_state", "new_mod_required")
        try:
            context_module.validate_context("pending-collection-context", bpy.context.scene)
        except context_module.ContextValidationError:
            print("[PASS] a still-pending game context rejects a stray Penumbra mod identity")
        else:
            raise AssertionError("a still-pending game context accepted a stray Penumbra mod identity")
        bpy.data.objects.remove(pending_mesh, do_unlink=True)
        bpy.data.collections.remove(pending_collection, do_unlink=True)

        rerouted_collection = context_module.create_collection(
            bpy.context.scene,
            {
                "context_id": "rerouted-context",
                "schema": context_module.SCHEMA,
                "version": 2,
                "plugin_instance_id": "plugin-instance",
                "capability": "capability",
                "source_game_path": base_import["sourceGamePath"],
                "managed_destination": base_import["managedDestination"],
                "target_file_path": base_import["targetFilePath"],
                "source_mod_directory": base_import["sourceModDirectory"],
                "source_mod_name": base_import["sourceModName"],
                "source_mod_root_path": base_import["sourceModRootPath"],
                "target_relative_path": base_import["targetRelativePath"],
                "callback_port": base_import["callbackPort"],
            },
        )
        rerouted_mesh_data = bpy.data.meshes.new("ReroutedContextMeshData")
        rerouted_mesh_data.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
        rerouted_mesh = bpy.data.objects.new("0.0 Rerouted Context", rerouted_mesh_data)
        rerouted_collection.objects.link(rerouted_mesh)
        context_module.tag_object(rerouted_mesh, {
            "context_id": "original-context",
            "schema": context_module.SCHEMA,
            "version": 2,
            "xiv_material": "/mt_rerouted.mtrl",
            "original_material": "ReroutedMaterial",
            "material_index": 0,
            "mesh_index": 0,
            "submesh_index": 0,
        })
        _require(
            context_module.context_id_for_object(rerouted_mesh) == "rerouted-context" and
            context_module.validate_context("rerouted-context").context_id == "rerouted-context",
            "moving a tagged model into one Context collection keeps Quick Export available",
        )
        bpy.data.objects.remove(rerouted_mesh, do_unlink=True)
        bpy.data.collections.remove(rerouted_collection, do_unlink=True)
        validated_options = server._ImportHandler._validate_import({
            **base_import,
            "contextId": "context-id-options",
            "importId": "import-id-options",
            "importOptions": {
                "armatureMode": "existing",
                "targetObject": "  Skeleton  ",
                "applyTexturesAndMaterials": True,
                "excludeBodyAndGeneralMaterials": True,
            },
            "previewManifestPath": r"C:\Temp\preview\materials.json",
        })
        _require(
            validated_options["importOptions"] == {
                "armatureMode": "existing",
                "targetObject": "Skeleton",
                "applyTexturesAndMaterials": True,
                "excludeBodyAndGeneralMaterials": True,
            },
            "existing-skeleton import options are normalized",
        )
        _require(
            validated_options["previewManifestPath"] == r"C:\Temp\preview\materials.json",
            "the material-preview manifest path is preserved in the import envelope",
        )
        _require(
            server._ImportHandler._validate_import({**base_import})["importOptions"] == {
                "armatureMode": "generated",
                "targetObject": "Skeleton",
                "applyTexturesAndMaterials": False,
                "excludeBodyAndGeneralMaterials": False,
            },
            "material previews default to disabled",
        )
        try:
            server._ImportHandler._validate_import({**base_import, "importOptions": {"armatureMode": "unknown"}})
        except ValueError:
            print("[PASS] invalid import options are rejected")
        else:
            raise AssertionError("invalid import options were accepted")
        try:
            server._ImportHandler._validate_import({
                **base_import,
                "importOptions": {"applyTexturesAndMaterials": "yes"},
            })
        except ValueError:
            print("[PASS] non-boolean material-preview options are rejected")
        else:
            raise AssertionError("a non-boolean material-preview option was accepted")
        try:
            server._ImportHandler._validate_import({
                **base_import,
                "importOptions": {"excludeBodyAndGeneralMaterials": True},
            })
        except ValueError:
            print("[PASS] body/general exclusion requires material previews")
        else:
            raise AssertionError("body/general exclusion was accepted without material previews")

        assert_material_previews(material_preview)

        instant_props = bpy.context.scene.xiv_ie_instant_edit_props
        redraw_payload = ops.build_export_payload(
            SimpleNamespace(
                plugin_instance_id="plugin-instance",
                context_id="context-id",
                capability="capability",
            ),
            "export-id",
            Path(tempfile.gettempdir()) / "redraw-test.mdl",
            1,
            "0" * 64,
            instant_props,
            None,
        )
        _require(
            "redrawMode" not in redraw_payload,
            "export envelope leaves redraw targeting to the Dalamud plugin",
        )
        instant_props.create_attribute_groups = True
        attribute_payload = ops.build_export_payload(
            SimpleNamespace(
                plugin_instance_id="plugin-instance",
                context_id="context-id",
                capability="capability",
            ),
            "attribute-export-id",
            Path(tempfile.gettempdir()) / "attribute-groups-test.mdl",
            1,
            "0" * 64,
            instant_props,
            None,
            attribute_tags=("atr_tv_a", "atrx_cape"),
            attribute_masks={"atr_tv_a": 1},
        )
        instant_props.create_attribute_groups = False
        _require(
            attribute_payload["createAttributeGroups"] and
            attribute_payload["attributeTags"] == ["atr_tv_a", "atrx_cape"] and
            attribute_payload["attributeMasks"] == {"atr_tv_a": 1},
            "attribute group settings are carried in the export envelope",
        )
        est_ref = SimpleNamespace(
            plugin_instance_id="plugin-instance",
            context_id="context-id",
            capability="capability",
        )
        est_payload = ops.build_export_payload(
            est_ref, "est-export-id", Path(tempfile.gettempdir()) / "est-test.mdl", 1, "0" * 64,
            instant_props, None, est_entries=[{"slot": "Hair", "entry": 160, "race": "c0801"}])
        untagged_payload = ops.build_export_payload(
            est_ref, "est-export-id", Path(tempfile.gettempdir()) / "est-test.mdl", 1, "0" * 64,
            instant_props, None, est_entries=[])
        _require(
            est_payload["estEntries"] == [{"slot": "Hair", "entry": 160, "race": "c0801"}] and
            untagged_payload["estEntries"] == [] and "estEntries" not in redraw_payload,
            "the hair EST entry is sent when tagged, empty when untagged, and absent when unknown",
        )
        scaling_module = importlib.import_module(f"{package_name}.instant_edit.racial_scaling")
        with temporary_scene_data():
            tagged = [bpy.data.objects.new(name, None) for name in ("Tagged A", "Tagged B", "Plain")]
            tagged[0][scaling_module.PROPERTY] = "c0201 to c0801"
            tagged[1][scaling_module.PROPERTY] = "c0101 to c0801"
            top = "chara/equipment/e6000/model/c0201e6000_top.mdl"
            refusal = scaling_module.mismatch_refusal(tagged, top)
            warning = scaling_module.simple_export_warning(tagged)
            _require(
                scaling_module.marks(tagged) == {"c0201 to c0801": ["Tagged A"], "c0101 to c0801": ["Tagged B"]} and
                scaling_module.shaped_races(tagged) == {801: ["Tagged A", "Tagged B"]} and
                scaling_module.mismatch_refusal(tagged[2:], top) == "" and scaling_module.simple_export_warning(tagged[2:]) == "" and
                "Tagged A" in refusal and "Tagged B" in refusal and "c0801" in refusal and
                "Tagged A" in warning and "Tagged B" in warning,
                "Quick Export's refusal and Simple Export's warning name the scaled meshes and their race",
            )
            hair = "chara/human/c0201/obj/hair/h0101/model/c0201h0101_hir.mdl"
            _require(
                scaling_module.mismatch_refusal(tagged, "chara/equipment/e6000/model/c0801e6000_top.mdl") == "" and
                scaling_module.mismatch_refusal(tagged[:2], top) != "" and
                scaling_module.mismatch_refusal(tagged[:1], hair) != "" and
                scaling_module.path_race(top) == 201 and scaling_module.path_race(hair) == 201 and
                scaling_module.path_race("chara/weapon/w0101/obj/body/b0001/model/w0101b0001.mdl") is None,
                "meshes scaled for a race go into that race's models only",
            )
            _require(
                scaling_module.race_model_path(top, 801) == "chara/equipment/e6000/model/c0801e6000_top.mdl" and
                scaling_module.race_model_path("chara/accessory/a0001/model/c0201a0001_rir.mdl", 1401) ==
                "chara/accessory/a0001/model/c1401a0001_rir.mdl" and
                scaling_module.race_model_path(top, 201) == "" and scaling_module.race_model_path(hair, 801) == "" and
                scaling_module.race_model_path(top, 804) == "",
                "a race's own gear or accessory model sits at the same path with its race code",
            )
            _require(
                scaling_module.race_model(tagged[:2], top) == (801, "") and
                scaling_module.race_model(tagged, top)[0] == 801 and "Plain" in scaling_module.race_model(tagged, top)[1] and
                scaling_module.race_model(tagged[2:], top)[0] is None and scaling_module.race_model(tagged[2:], top)[1] != "" and
                scaling_module.race_model(tagged[:2], hair)[1] != "" and
                scaling_module.race_model(tagged[:2], "chara/equipment/e6000/model/c0801e6000_top.mdl")[1] != "",
                "Save as Race Model takes meshes all shaped for one race, for gear and accessories only",
            )
            tagged[1][scaling_module.PROPERTY] = "c0101 to c1401"
            _require(
                scaling_module.race_model(tagged[:2], top)[0] is None and
                scaling_module.race_model(tagged[:2], top)[1] != "" and
                "c0801" in scaling_module.mismatch_refusal(tagged, top) and
                "c1401" in scaling_module.mismatch_refusal(tagged, top),
                "meshes shaped for different races go into no race model",
            )
            for obj in tagged:
                bpy.data.objects.remove(obj, do_unlink=True)

        materials_module = importlib.import_module(f"{package_name}.materials")
        with temporary_scene_data():
            def tagged_mesh(name, entry=None, race=None):
                data = bpy.data.meshes.new(f"{name}Data")
                data.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
                mesh = bpy.data.objects.new(name, data)
                bpy.context.collection.objects.link(mesh)
                if entry is not None:
                    mesh["xiv_est_hair"] = entry
                if race is not None:
                    mesh["xiv_est_race"] = race
                return mesh

            hair_b = tagged_mesh("0.0 Maeve _hir_b", 160, "c0801")
            hair_c = tagged_mesh("0.1 Maeve _hir_c", 160, "c0801")
            untagged = tagged_mesh("1.0 Maeve ribbon")
            armature = bpy.data.objects.new("Tagged Armature", bpy.data.armatures.new("TaggedArmatureData"))
            armature["xiv_est_hair"] = 999
            _require(
                materials_module.hair_skeleton_tags([untagged]) == ([], "") and
                materials_module.hair_skeleton_tags([hair_b, hair_c, untagged, armature]) == (
                    [{"slot": "Hair", "entry": 160, "race": "c0801"}], ""),
                "hair skeleton tags: untagged meshes ask for none, and agreeing parts for one entry",
            )
            hair_c["xiv_est_hair"] = 160.0
            _require(
                materials_module.hair_skeleton_tags([hair_b, hair_c])[0] == [
                    {"slot": "Hair", "entry": 160, "race": "c0801"}],
                "hair skeleton tags: a whole-number float entry is read as its integer",
            )
            hair_c["xiv_est_hair"] = 150
            entries, issue = materials_module.hair_skeleton_tags([hair_b, hair_c])
            _require(
                entries is None and "150 (c0801)" in issue and "160 (c0801)" in issue,
                "hair skeleton tags: disagreeing parts send nothing and name both skeletons",
            )
            del hair_c["xiv_est_hair"]
            entries, issue = materials_module.hair_skeleton_tags([hair_b, hair_c])
            _require(
                entries is None and hair_c.name in issue,
                "hair skeleton tags: a race without an entry is reported as invalid",
            )
            for bad_entry, bad_race in ((0, "c0801"), (10000, "c0801"), (160.5, "c0801"), (160, "c0804"), (160, 801)):
                hair_c["xiv_est_hair"] = bad_entry
                hair_c["xiv_est_race"] = bad_race
                _require(
                    materials_module.hair_skeleton_tags([hair_c])[0] is None,
                    f"hair skeleton tags: entry {bad_entry!r} with race {bad_race!r} is refused",
                )

        maeve = "chara/human/c0801/obj/hair/h0108/model/c0801h0108_hir.mdl"
        tag = {"slot": "Hair", "entry": 160, "race": "c0801"}
        _require(
            ops.hair_skeleton_target_issue(maeve, tag) == "" and
            "c1401" in ops.hair_skeleton_target_issue(maeve.replace("c0801", "c1401"), tag) and
            ops.hair_skeleton_target_issue(
                "chara/equipment/e0001/model/c0801e0001_top.mdl", tag) != "",
            "hair skeleton tags: the Context's path warns about another race or a model that is not hair",
        )

        hair_rig = importlib.import_module(f"{package_name}.instant_edit.hair_rig")
        previous_active = bpy.context.view_layer.objects.active
        with temporary_scene_data():
            def rig_armature(name, rig_property, extra_bones=()):
                data = bpy.data.armatures.new(f"{name} Data")
                armature = bpy.data.objects.new(name, data)
                bpy.context.collection.objects.link(armature)
                bpy.context.view_layer.objects.active = armature
                bpy.ops.object.mode_set(mode="EDIT")
                kao = data.edit_bones.new("j_kao")
                kao.head, kao.tail = (0, 0, 0), (0, 0, 0.1)
                bone_a = data.edit_bones.new("j_ex_hair_01_a")
                bone_a.head, bone_a.tail = (0, 0.08, 1.45), (0, 0.08, 1.35)
                bone_a.parent = kao
                bone_b = data.edit_bones.new("j_ex_hair_01_b")
                bone_b.head, bone_b.tail = (0, 0.08, 1.35), (0, 0.08, 1.25)
                bone_b.parent = bone_a
                for extra in extra_bones:
                    bone = data.edit_bones.new(extra)
                    bone.head, bone.tail = (0, 0.1, 1.4), (0, 0.1, 1.3)
                    bone.parent = kao
                bpy.ops.object.mode_set(mode="OBJECT")
                bpy.context.view_layer.objects.active = previous_active
                if rig_property is not None:
                    armature[hair_rig.RIG_PROPERTY] = rig_property
                return armature

            def weighted_mesh(name, groups, armature=None):
                data = bpy.data.meshes.new(f"{name} Data")
                data.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
                mesh = bpy.data.objects.new(name, data)
                bpy.context.collection.objects.link(mesh)
                for group in groups:
                    mesh.vertex_groups.new(name=group).add([0, 1, 2], 1.0 / len(groups), "REPLACE")
                if armature is not None:
                    mesh.modifiers.new("Armature", "ARMATURE").object = armature
                return mesh

            rig_json = json.dumps({"race": "c0801", "chains": [
                {"kind": "back", "bones": ["j_ex_hair_01_a", "j_ex_hair_01_b"]}]})
            rig = rig_armature("Hair Rig", rig_json)
            hair = weighted_mesh("0.0 Hair", ["j_kao", "j_ex_hair_01_a", "j_ex_hair_01_b"], rig)
            payload, issue = hair_rig.hair_skeleton_payload([hair])
            _require(
                issue == "" and payload is not None and payload["race"] == "c0801" and
                [bone["name"] for bone in payload["bones"]] == ["j_ex_hair_01_a", "j_ex_hair_01_b"] and
                [bone["parent"] for bone in payload["bones"]] == ["j_kao", "j_ex_hair_01_a"] and
                [(chain["kind"], chain["bones"]) for chain in payload["chains"]] ==
                [("back", ["j_ex_hair_01_a", "j_ex_hair_01_b"])],
                "hair rig: the rig's j_ex_hair_ bones are sent parents first, under j_kao or a rig bone",
            )
            tip = payload["chains"][0].get("tip") or ()
            _require(
                len(tip) == 3 and all(abs(got - want) < 1e-5 for got, want in zip(tip, (0.0, 1.25, -0.08))),
                "hair rig: a chain sends its last bone's tail as its tip, in the game's model space",
            )
            model_a = payload["bones"][0]["model"]
            _require(
                len(model_a) == 10 and
                all(abs(got - want) < 1e-5 for got, want in zip(model_a[:3], (0.0, 1.45, -0.08))) and
                abs(sum(value * value for value in model_a[3:7]) - 1.0) < 1e-5 and
                model_a[7:] == [1.0, 1.0, 1.0],
                "hair rig: bone transforms are sent in the game's Y-up model space with unit scale",
            )
            rotation = Quaternion((model_a[6], model_a[3], model_a[4], model_a[5]))
            along = rotation @ Vector((1.0, 0.0, 0.0))
            _require(
                (along - Vector((0.0, -1.0, 0.0))).length < 1e-5,
                "hair rig: a rig bone's game X axis runs along the bone, like vanilla hair chains",
            )
            _require(
                ops.build_export_payload(
                    est_ref, "rig-export-id", Path(tempfile.gettempdir()) / "rig-test.mdl", 1, "0" * 64,
                    instant_props, None, hair_skeleton=payload)["hairSkeleton"] == payload and
                "hairSkeleton" not in redraw_payload,
                "hair rig: the export envelope carries the rig as hairSkeleton",
            )
            kept_skeleton = hair_rig.with_keep_flags(payload, [hair], False, True)
            _require(
                hair_rig.with_keep_flags(payload, [hair], True, True) == payload and
                kept_skeleton == {**payload, "keepSkeleton": True, "weightedBones": ["j_ex_hair_01_a", "j_ex_hair_01_b"]} and
                hair_rig.with_keep_flags(payload, [hair], False, False) == kept_skeleton and
                hair_rig.with_keep_flags(payload, [hair], True, False) == {**payload, "keepPhysics": True} and
                "keepSkeleton" not in payload,
                "hair rig: the keep flags ride on the rig only when a hair box is off, with the weighted rig bones",
            )
            stray = weighted_mesh("0.1 Hair Stray", ["j_ex_hair_02_a"], rig)
            payload, issue = hair_rig.hair_skeleton_payload([hair, stray])
            _require(
                payload is None and "j_ex_hair_02_a" in issue,
                "hair rig: a j_ex_hair_ group the rig lacks is named",
            )
            bpy.data.objects.remove(stray, do_unlink=True)
            crowded = weighted_mesh(
                "0.1 Hair Crowded", [f"j_ex_bone_{index:02d}" for index in range(64)], rig)
            payload, issue = hair_rig.hair_skeleton_payload([hair, crowded])
            _require(
                payload is None and "64" in issue,
                "hair rig: a mesh group weighting more than 64 bones is refused",
            )
            bpy.data.objects.remove(crowded, do_unlink=True)
            unweighted = weighted_mesh("0.1 Hair Unweighted", ["j_kao"], rig)
            for index in range(64):
                unweighted.vertex_groups.new(name=f"j_ex_bone_{index:02d}")
            _require(
                hair_rig.hair_skeleton_payload([hair, unweighted])[1] == "",
                "hair rig: vertex groups that weight nothing don't count toward the 64 bones",
            )
            bpy.data.objects.remove(unweighted, do_unlink=True)
            # A mesh without an armature is read with the one the export will give it.
            bare = weighted_mesh("0.5 Bare Hair", ["j_ex_hair_01_a"])
            _require(
                hair_rig.hair_skeleton_payload([bare])[1] != "" and
                hair_rig.hair_skeleton_payload([bare], fallback=rig) == hair_rig.hair_skeleton_payload([hair]),
                "hair rig: a mesh without an armature uses the rig the export gives it",
            )
            bpy.data.objects.remove(bare, do_unlink=True)

            second = rig_armature("Second Rig", rig_json)
            other = weighted_mesh("1.0 Other Hair", ["j_ex_hair_01_a"], second)
            payload, issue = hair_rig.hair_skeleton_payload([hair, other])
            _require(payload is None and "Second Rig" in issue, "hair rig: two rigs are refused, named")
            bpy.data.objects.remove(other, do_unlink=True)

            # A rig comes from the hair groups: a body bound to the rig armature sends none.
            body = weighted_mesh("3.0 Body", ["j_kosi", "j_kao"], rig)
            body.vertex_groups.new(name="j_ex_hair_01_a")
            _require(
                hair_rig.hair_skeleton_payload([body]) == (None, ""),
                "hair rig: meshes on the rig armature without weighted j_ex_hair_ groups send none",
            )
            _require(
                hair_rig.hair_skeleton_payload([hair, body])[1] == "",
                "hair rig: a body exported with the hair keeps the rig",
            )
            bpy.data.objects.remove(body, do_unlink=True)

            def rig_issue(rig_property=rig_json, extra_bones=(), groups=("j_ex_hair_01_a",)):
                armature = rig_armature("Checked Rig", rig_property, extra_bones)
                mesh = weighted_mesh("4.0 Checked Hair", list(groups), armature)
                try:
                    return hair_rig.hair_skeleton_payload([mesh])
                finally:
                    bpy.data.objects.remove(mesh, do_unlink=True)
                    bpy.data.objects.remove(armature, do_unlink=True)

            def rig_with(race="c0801", chains=None):
                return json.dumps({"race": race, "chains": chains if chains is not None else []})

            payload, issue = rig_issue(extra_bones=("j_ex_hair_01_a.001",))
            _require(payload is None and "j_ex_hair_01_a.001" in issue,
                     "hair rig: a j_ex_hair_ bone off the name pattern is named")
            payload, issue = rig_issue(rig_with(race="c0804"))
            _require(payload is None and "c0804" in issue, "hair rig: a race that is no player race is named")
            payload, issue = rig_issue(
                extra_bones=[f"j_ex_hair_{index:02d}_c" for index in range(63)])
            _require(payload is None and "65" in issue and "64" in issue,
                     "hair rig: more than 64 rig bones are refused with the count")
            payload, issue = rig_issue(rig_with(chains=[{"kind": "tail", "bones": ["j_ex_hair_01_a"]}]))
            _require(payload is None and "tail" in issue,
                     "hair rig: an unknown chain kind is named")
            payload, issue = rig_issue(rig_with(chains=[{"kind": "bun", "bones": ["j_ex_hair_01_a", "j_ex_hair_01_b"]}]))
            _require(issue == "" and payload is not None and
                     [(chain["kind"], chain["bones"]) for chain in payload["chains"]] ==
                     [("bun", ["j_ex_hair_01_a", "j_ex_hair_01_b"])],
                     "hair rig: a two-bone bun chain is sent")
            payload, issue = rig_issue(rig_with(chains=[{"kind": "back", "bones": ["j_ex_hair_09_z"]}]))
            _require(payload is None and "j_ex_hair_09_z" in issue,
                     "hair rig: a chain bone the rig lacks is named")
            payload, issue = rig_issue(rig_with(chains=[
                {"kind": "back", "bones": ["j_ex_hair_01_a"]},
                {"kind": "side", "bones": ["j_ex_hair_01_a", "j_ex_hair_01_b"]}]))
            _require(payload is None and "j_ex_hair_01_a" in issue,
                     "hair rig: a bone in two chains is named")
            payload, issue = rig_issue(rig_with(chains=[{"kind": "side", "bones": []}]))
            _require(payload is None and "side" in issue,
                     "hair rig: an empty chain is refused")
            payload, issue = rig_issue(rig_with(chains=[
                {"kind": "back", "bones": ["j_ex_hair_01_b", "j_ex_hair_01_a"]}]))
            _require(payload is None and issue != "",
                     "hair rig: a chain listed tip first is refused")
            # An unconnected child can start at its parent's head; the plugin refuses chain bones under 1 mm apart.
            coincident = rig_armature("Coincident Rig", rig_json)
            bpy.context.view_layer.objects.active = coincident
            bpy.ops.object.mode_set(mode="EDIT")
            coincident.data.edit_bones["j_ex_hair_01_b"].head = (0, 0.08, 1.45)
            bpy.ops.object.mode_set(mode="OBJECT")
            bpy.context.view_layer.objects.active = previous_active
            coincident_hair = weighted_mesh("4.0 Coincident Hair", ["j_ex_hair_01_a"], coincident)
            payload, issue = hair_rig.hair_skeleton_payload([coincident_hair])
            _require(payload is None and "j_ex_hair_01_b" in issue and "j_ex_hair_01_a" in issue,
                     "hair rig: a chain bone on the one before is named with the one it sits on")
            bpy.data.objects.remove(coincident_hair, do_unlink=True)
            bpy.data.objects.remove(coincident, do_unlink=True)
            payload, issue = rig_issue(groups=("j_ex_hair_01_a", "j_ex_h0108_01"))
            _require(payload is None and "j_ex_h0108_01" in issue and "4.0 Checked Hair" in issue,
                     "hair rig: weights left on the vanilla hair skeleton's bones are named with their mesh")

            # Reset Armature Scaling exports the mesh at scale 1, so the bones lose the armature's scale too.
            rig.scale = (2.0, 2.0, 2.0)
            bpy.context.view_layer.update()
            scaled_payload = hair_rig.hair_skeleton_payload([hair])[0]
            reset_payload = hair_rig.hair_skeleton_payload([hair], reset_scaling=True)[0]
            scaled = scaled_payload["bones"][0]["model"]
            reset = reset_payload["bones"][0]["model"]
            _require(
                all(abs(got - want) < 1e-5 for got, want in zip(scaled[:3], (0.0, 2.9, -0.16))) and
                all(abs(got - want) < 1e-5 for got, want in zip(reset[:3], (0.0, 1.45, -0.08))),
                "hair rig: Reset Armature Scaling divides the armature's scale out of the bones",
            )
            scaled_tip = scaled_payload["chains"][0].get("tip") or ()
            reset_tip = reset_payload["chains"][0].get("tip") or ()
            _require(
                len(scaled_tip) == 3 and len(reset_tip) == 3 and
                all(abs(got - want) < 1e-5 for got, want in zip(scaled_tip, (0.0, 2.5, -0.16))) and
                all(abs(got - want) < 1e-5 for got, want in zip(reset_tip, (0.0, 1.25, -0.08))),
                "hair rig: Reset Armature Scaling divides the armature's scale out of the tips too",
            )
            # How far the hair reaches past its chain toward the head's axis, at each bone and the tip. The chain hangs
            # 8 cm behind the axis, from 1.45 m to 1.25 m; the mesh sits 1 m up.
            rig.scale = (1.0, 1.0, 1.0)
            thick = bpy.data.objects.new("4.0 Thick Hair", bpy.data.meshes.new("Thick Hair Data"))
            bpy.context.collection.objects.link(thick)
            thick.location.z = 1.0
            strands = (
                ((0, 0.06, 0.44), 1.0),     # 2 cm inside, at the first bone
                ((0.01, 0.065, 0.35), 0.5),  # 1.5 cm inside, at the second, half its weight on the chain
                ((0, 0.1, 0.26), 1.0),      # outside, at the tip
                ((0, 0.02, 0.35), 0.2),     # another chain's hair
                ((0.05, 0.05, 0.35), 1.0),  # too far beside the chain
            )
            thick.data.from_pydata([co for co, _weight in strands], [], [(0, 1, 2)])
            for name in ("j_kao", "j_ex_hair_01_a", "j_ex_hair_01_b"):
                thick.vertex_groups.new(name=name)
            for index, (_co, weight) in enumerate(strands):
                thick.vertex_groups["j_ex_hair_01_a"].add([index], weight, "REPLACE")
                thick.vertex_groups["j_kao"].add([index], 1.0 - weight, "REPLACE")
            thick.modifiers.new("Armature", "ARMATURE").object = rig

            def reach_of(**options):
                bpy.context.view_layer.update()
                payload, issue = hair_rig.hair_skeleton_payload([thick], **options)
                _require(issue == "", f"hair rig: the thick hair's rig is sent, not {issue!r}")
                return payload["chains"][0].get("reach")

            def close(got, want):
                return got is not None and len(got) == len(want) and all(abs(a - b) < 1e-5 for a, b in zip(got, want))
            _require(close(reach_of(reach=True), (0.02, 0.015, 0.0)) and reach_of() is None,
                     "hair rig: an export measures how far each chain's own hair reaches past it toward the head's axis")
            rig.scale = (2.0, 2.0, 2.0)
            thick.parent = rig
            _require(close(reach_of(reach=True), (0.04, 0.03, 0.0)) and
                     close(reach_of(reach=True, reset_scaling=True), (0.02, 0.015, 0.0)),
                     "hair rig: the reach follows the armature's scale, which Reset Armature Scaling divides out")
            rig[hair_rig.RIG_PROPERTY] = rig_with(chains=[
                {"kind": "bangs", "bones": ["j_ex_hair_01_a", "j_ex_hair_01_b"]}])
            _require(reach_of(reach=True) is None, "hair rig: a chain whose physics collides with nothing sends no reach")
            rig[hair_rig.RIG_PROPERTY] = rig_json
            bpy.data.objects.remove(thick, do_unlink=True)
            # The plugin measures a chain's last bone in the game's model space, scale included.
            rig.scale = (0.001, 0.001, 0.001)
            bpy.context.view_layer.update()
            payload, issue = hair_rig.hair_skeleton_payload([hair])
            _require(payload is None and "j_ex_hair_01_b" in issue,
                     "hair rig: a chain whose last bone is under 1 mm long is refused")
            for bad_scale in ((1.0, 2.0, 1.0), (-1.0, -1.0, -1.0)):
                rig.scale = bad_scale
                bpy.context.view_layer.update()
                payload, issue = hair_rig.hair_skeleton_payload([hair], reset_scaling=True)
                _require(payload is None and "Hair Rig" in issue,
                         f"hair rig: an armature scale of {bad_scale} is refused")
            rig.scale = (1.0, 1.0, 1.0)
            bpy.context.view_layer.update()

            # Exports that can't carry a rig say what is wrong with it before saying so.
            try:
                ops._refuse_hair_rig([hair])
                refused = ""
            except ValueError as error:
                refused = str(error)
            _require(refused == ops.HAIR_RIG_QUICK_EXPORT_ONLY,
                     "hair rig: a valid rig is refused outside Quick Export")
            rig[hair_rig.RIG_PROPERTY] = rig_with(race="c0804")
            try:
                ops._refuse_hair_rig([hair])
                refused = ""
            except ValueError as error:
                refused = str(error)
            _require("c0804" in refused, "hair rig: an invalid rig's own issue is raised first")

            rig[hair_rig.RIG_PROPERTY] = "{not json"
            payload, issue = hair_rig.hair_skeleton_payload([hair])
            _require(payload is None and issue != "", "hair rig: a rig property that is not JSON is refused")
            del rig[hair_rig.RIG_PROPERTY]
            payload, issue = hair_rig.hair_skeleton_payload([hair])
            _require(
                payload is None and issue != "",
                "hair rig: j_ex_hair_ groups without a rig armature are refused",
            )
            plain = weighted_mesh("2.0 Plain", ["j_kao"], rig)
            _require(
                hair_rig.hair_skeleton_payload([plain]) == (None, ""),
                "hair rig: meshes without hair groups or a rig send none",
            )

        with temporary_scene_data():
            detection_mesh_data = bpy.data.meshes.new("AttributeDetectionMeshData")
            detection_mesh_data.from_pydata(
                [(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
            detection_mesh = bpy.data.objects.new(
                "0.0 Attribute Detection", detection_mesh_data)
            bpy.context.collection.objects.link(detection_mesh)
            detection_mesh["atr_nek"] = True
            detection_mesh["atr_ude"] = True
            detection_mesh["atr_hij"] = True
            detection_mesh["atr_tv_a"] = True
            detection_mesh["atr_tv_b"] = True
            detection_mesh["atr_tv_c"] = True
            original_export_destination = ops.export_destination_context
            original_export_objects = ops.export_objects_for_scope
            try:
                ops.export_destination_context = lambda *_args, **_kwargs: object()
                ops.export_objects_for_scope = lambda *_args, **_kwargs: [detection_mesh]
                detected_tags = ops.detected_attribute_group_tags(bpy.context)
                _tags, detected_masks = importlib.import_module(
                    f"{package_name}.materials").attribute_group_data([detection_mesh])
            finally:
                ops.export_destination_context = original_export_destination
                ops.export_objects_for_scope = original_export_objects
            _require(
                detected_tags == ("atr_tv_a", "atr_tv_b", "atr_tv_c") and
                detected_masks == {
                    "atr_tv_a": 1,
                    "atr_tv_b": 2,
                    "atr_tv_c": 4,
                },
                "Quick Export maps A/B/C by suffix despite preceding built-in attributes",
            )

            hair_mesh = bpy.data.objects.new("0.1 Hair Variants", detection_mesh_data)
            bpy.context.collection.objects.link(hair_mesh)
            for attribute in ("atr_hv_a", "atr_fv_b", "atr_kam", "atr_bak", "atr_lod", "atrx_bangs"):
                hair_mesh[attribute] = True
            materials_module = importlib.import_module(f"{package_name}.materials")
            hair_tags, hair_masks = materials_module.attribute_group_data([hair_mesh])
            _require(
                hair_tags == ("atrx_bangs",) and hair_masks == {},
                "hair, face and other game attributes are accepted but never get a Penumbra group",
            )
            gear_mesh = bpy.data.objects.new("0.2 Ten Suffixes", detection_mesh_data)
            bpy.context.collection.objects.link(gear_mesh)
            for attribute in ("atr_tv_a", "atr_tv_j", "atr_vsr", "atr_lod117"):
                gear_mesh[attribute] = True
            gear_tags, gear_masks = materials_module.attribute_group_data([gear_mesh])
            _require(
                gear_tags == ("atr_tv_a", "atr_tv_j") and
                gear_masks == {"atr_tv_a": 1, "atr_tv_j": 512},
                "Quick Export groups _i and _j variants with IMC bits 8 and 9",
            )

            gear_mesh["atr_cape"] = True
            try:
                materials_module.attribute_group_data([gear_mesh])
                refused = False
            except ValueError as error:
                refused = "atr_cape" in str(error)
            _require(refused, "Quick Export still refuses custom attributes without the atrx_ prefix")

        class ReceiptResponse:
            def __init__(self, status, payload):
                self.status = status
                self.payload = json.dumps(payload).encode("utf-8")

            def __enter__(self):
                return self

            def __exit__(self, exc_type, exc_value, traceback):
                return False

            def getcode(self):
                return self.status

            def read(self, _size=-1):
                return self.payload

        request_counts = {"export": 0, "status": 0}
        original_urlopen = plugin_http.urlopen

        def timed_out_then_receipt(request, timeout=0):
            if request.full_url.endswith("/export"):
                request_counts["export"] += 1
                raise TimeoutError("response was lost")
            if request.full_url.endswith("/export/status"):
                request_counts["status"] += 1
                return ReceiptResponse(200, {
                    "ok": True,
                    "code": "export_applied_with_warnings",
                    "message": "written",
                    "warnings": ["Player-owned redraw warning"],
                    "targetFilePath": r"D:\MovedMod\Files\models\original.mdl",
                })
            raise AssertionError(f"unexpected request: {request.full_url}")

        plugin_http.urlopen = timed_out_then_receipt
        try:
            receipt = ops._send_plugin_export_to(
                SimpleNamespace(
                    plugin_instance_id="plugin-instance",
                    context_id="context-id",
                    capability="capability",
                    callback_port=42428,
                ),
                redraw_payload,
                "/export",
            )
        finally:
            plugin_http.urlopen = original_urlopen
        _require(
            receipt["warnings"] == ["Player-owned redraw warning"] and
            receipt["targetFilePath"].endswith("original.mdl"),
            "warning receipts preserve the committed target and follow-up warnings",
        )
        _require(
            request_counts == {"export": 1, "status": 1},
            "a lost export response is recovered by status lookup without a second write",
        )

        # A reply that is not valid HTTP (for example another service answering
        # on the plugin port) is a lost response too, not a raw http.client error.
        request_counts.update(export=0, status=0)

        def garbled_then_receipt(request, timeout=0):
            if request.full_url.endswith("/export"):
                request_counts["export"] += 1
                raise http.client.BadStatusLine("NOT HTTP\r\n")
            return timed_out_then_receipt(request, timeout)

        plugin_http.urlopen = garbled_then_receipt
        try:
            receipt = ops._send_plugin_export_to(
                SimpleNamespace(
                    plugin_instance_id="plugin-instance",
                    context_id="context-id",
                    capability="capability",
                    callback_port=42428,
                ),
                redraw_payload,
                "/export",
            )
        finally:
            plugin_http.urlopen = original_urlopen
        _require(
            receipt["targetFilePath"].endswith("original.mdl") and
            request_counts == {"export": 1, "status": 1},
            "a reply that is not valid HTTP is recovered by status lookup like a lost response",
        )

        # An export the plugin is still writing is waited for, not reported lost; past the wait
        # the error says it is still running, so nobody exports (and writes) it a second time.
        export_ref = SimpleNamespace(
            plugin_instance_id="plugin-instance", context_id="context-id",
            capability="capability", callback_port=42428)
        pending_replies = {"left": 0}

        def timed_out_then_pending(request, timeout=0):
            if request.full_url.endswith("/export/status") and pending_replies["left"] > 0:
                pending_replies["left"] -= 1
                request_counts["status"] += 1
                return ReceiptResponse(202, {"ok": True, "code": "export_pending", "complete": False})
            return timed_out_then_receipt(request, timeout)

        original_poll = ops.EXPORT_STATUS_POLL_SECONDS
        ops.EXPORT_STATUS_POLL_SECONDS = 0
        plugin_http.urlopen = timed_out_then_pending
        try:
            request_counts.update(export=0, status=0)
            pending_replies["left"] = 40
            receipt = ops._send_plugin_export_to(export_ref, redraw_payload, "/export")
            _require(
                receipt["targetFilePath"].endswith("original.mdl") and
                request_counts == {"export": 1, "status": 41},
                "a lost export reply waits for a plugin that is still writing past the old 30 polls",
            )
            request_counts.update(export=0, status=0)
            pending_replies["left"] = 10 ** 9
            try:
                ops._send_plugin_export_to(export_ref, redraw_payload, "/export", receipt_wait=0.05)
            except ops.PluginResponseError as error:
                _require(
                    error.code == "export_still_pending" and
                    request_counts["export"] == 1,
                    "an export still being written after the wait says so instead of calling the reply lost",
                )
            else:
                raise AssertionError("an export that never finished returned a receipt")

            # Esc stops the wait (steps.stop_waiting): the same still-pending answer, at once.
            request_counts.update(export=0, status=0)
            ops.steps.stop_waiting.set()
            try:
                ops._send_plugin_export_to(export_ref, redraw_payload, "/export")
            except ops.PluginResponseError as error:
                _require(
                    error.code == "export_still_pending" and request_counts["export"] == 1 and
                    request_counts["status"] == 1,
                    "Esc stops waiting for a lost export's receipt and says it may still be written",
                )
            else:
                raise AssertionError("a stopped wait returned a receipt")
            finally:
                ops.steps.stop_waiting.clear()

            # A poll without an answer says nothing about the export: the wait goes on, and past it the
            # error doesn't call for another try. Only the plugin not knowing the export does.
            unanswered = {"left": 0}

            def timed_out_then_unanswered(request, timeout=0):
                if request.full_url.endswith("/export/status") and unanswered["left"] > 0:
                    unanswered["left"] -= 1
                    request_counts["status"] += 1
                    raise TimeoutError("poll timed out")
                return timed_out_then_receipt(request, timeout)

            plugin_http.urlopen = timed_out_then_unanswered
            request_counts.update(export=0, status=0)
            unanswered["left"] = 5
            receipt = ops._send_plugin_export_to(export_ref, redraw_payload, "/export")
            _require(
                receipt["targetFilePath"].endswith("original.mdl") and request_counts == {"export": 1, "status": 6},
                "a receipt poll the plugin doesn't answer is asked again",
            )
            for stopped in (False, True):
                unanswered["left"] = 10 ** 9
                request_counts.update(export=0, status=0)
                if stopped:
                    ops.steps.stop_waiting.set()
                try:
                    ops._send_plugin_export_to(
                        export_ref, redraw_payload, "/export", **({} if stopped else {"receipt_wait": 0.05}))
                except ops.PluginResponseError as error:
                    _require(
                        error.code == "export_receipt_unavailable" and
                        request_counts["export"] == 1,
                        "polls without an answer never tell the user to export again"
                        + (", nor after Esc" if stopped else ""),
                    )
                else:
                    raise AssertionError("an export without a receipt returned one")
                finally:
                    ops.steps.stop_waiting.clear()

            # A port nothing listens on any more ends the wait early, once it refused every poll for a
            # while: a listener restart, or a poll that timed out in between, starts that over.
            refused_for = ops.EXPORT_STATUS_REFUSED_SECONDS
            polls = []

            def timed_out_then_refused(answers):
                def answer(request, timeout=0):
                    if not request.full_url.endswith("/export/status"):
                        return timed_out_then_receipt(request, timeout)
                    polls.append(ops.time.monotonic())
                    failure = answers[min(len(polls), len(answers)) - 1]
                    raise URLError(ConnectionRefusedError("refused")) if failure == "refused" else TimeoutError("poll timed out")
                return answer

            def give_up(answers, wait):
                polls.clear()
                plugin_http.urlopen = timed_out_then_refused(answers)
                began = ops.time.monotonic()
                try:
                    ops._send_plugin_export_to(export_ref, redraw_payload, "/export", receipt_wait=wait)
                except ops.PluginResponseError as error:
                    return error.code, ops.time.monotonic() - began
                raise AssertionError("an export without a receipt returned one")

            ops.EXPORT_STATUS_REFUSED_SECONDS = 0.05
            try:
                code, took = give_up(["refused"], 20)
                _require(code == "export_receipt_unavailable" and took < 10 and polls[-1] - polls[0] >= 0.05,
                         "refused polls end the wait for a receipt once the game is gone")
                code, took = give_up(["timeout"], 0.5)
                _require(code == "export_receipt_unavailable" and took >= 0.4, "polls that time out wait until the deadline")
                code, took = give_up(["refused", "timeout"] * 100000, 0.5)
                _require(code == "export_receipt_unavailable" and took >= 0.4,
                         "and so do refused polls with others in between")
            finally:
                ops.EXPORT_STATUS_REFUSED_SECONDS = refused_for
            # Windows takes about 2 s to refuse; a poll that gave up before that would only ever time out.
            plugin_http.urlopen = original_urlopen
            with socket.socket() as probe:
                probe.bind(("127.0.0.1", 0))
                closed_port = probe.getsockname()[1]
            try:
                ops._request_export_status(
                    SimpleNamespace(plugin_instance_id="plugin", context_id="context", capability="capability",
                                    callback_port=closed_port), "export")
            except OSError as error:
                _require(plugin_http.connection_refused(error), "a poll of a closed port waits long enough to be refused")
            else:
                raise AssertionError("a closed port answered a status poll")

            def timed_out_then_unknown(request, timeout=0):
                if request.full_url.endswith("/export/status"):
                    return ReceiptResponse(404, {"ok": False, "code": "export_not_found", "error": "unknown"})
                return timed_out_then_receipt(request, timeout)

            plugin_http.urlopen = timed_out_then_unknown
            try:
                ops._send_plugin_export_to(export_ref, redraw_payload, "/export")
            except ops.PluginResponseError as error:
                _require(
                    error.code == "plugin_connection_failed",
                    "an export the plugin never got can be sent again",
                )
            else:
                raise AssertionError("an unknown export returned a receipt")

            # A mod with several groups of sizes answers with more targets than other endpoints may send.
            many_groups = [{"id": f"group:{index}", "name": f"Sizes {index}", "options": [
                {"id": f"option:{index}:{option}", "name": f"Size {option}", "modelPath": "Files/model.mdl",
                 "backupTargetId": "a" * 64, "backupDirectory": "C:/Cache/Backups/" + "a" * 64}
                for option in range(64)]} for index in range(6)]
            plugin_http.urlopen = lambda _request, timeout=0: ReceiptResponse(200, {"ok": True, "groups": many_groups})
            _require(
                len(json.dumps(many_groups)) > ops.MAX_PLUGIN_RESPONSE_SIZE and
                ops._request_variant_targets(export_ref) == many_groups,
                "a mod's Penumbra targets load past the size limit of the plugin's other answers",
            )
            try:
                ops._send_plugin_export_to(export_ref, {}, "/restore")
            except ops.PluginResponseError as error:
                _require(error.code == "response_too_large", "which still holds for those")
            else:
                raise AssertionError("an oversized answer was accepted")
            plugin_http.urlopen = timed_out_then_pending

            # The plugin restarting mid-wait answers 401/410: never a context to reattach and send again for.
            original_status = ops._request_export_status

            def restarted(_ref, _export_id):
                raise ops.PluginResponseError(401, "plugin_instance_mismatch", "The plugin restarted.")

            ops._request_export_status = restarted
            request_counts.update(export=0, status=0)
            try:
                ops._send_plugin_export_to(export_ref, redraw_payload, "/export")
            except ops.PluginResponseError as error:
                _require(
                    error.status is None and error.code == "export_receipt_unavailable" and
                    request_counts["export"] == 1,
                    "a receipt poll the restarted plugin refuses is not taken for an expired context to send again for",
                )
            else:
                raise AssertionError("a refused receipt poll returned a receipt")
            finally:
                ops._request_export_status = original_status

            def refused(request, timeout=0):
                request_counts["export" if request.full_url.endswith("/export") else "status"] += 1
                raise URLError(ConnectionRefusedError(10061, "refused"))

            request_counts.update(export=0, status=0)
            plugin_http.urlopen = refused
            try:
                ops._send_plugin_export_to(export_ref, redraw_payload, "/export")
            except ops.PluginResponseError as error:
                _require(
                    error.code == "plugin_connection_failed" and
                    request_counts == {"export": 1, "status": 0},
                    "a closed plugin port is a failed connection and asks for no receipt",
                )
            else:
                raise AssertionError("a refused export returned a receipt")
        finally:
            ops.EXPORT_STATUS_POLL_SECONDS = original_poll
            plugin_http.urlopen = original_urlopen

        _require(
            ops.normalise_variant_name("  alternate.mdl ") == "alternate",
            "variant names are normalized without duplicating the .mdl extension",
        )
        try:
            ops.validate_variant_name(
                "chara/equipment/e0001/model/c0101e0001_top.mdl",
                "c0101e0001_top",
            )
        except ValueError:
            pass
        else:
            raise AssertionError("variant name matched the originally imported model")
        print("[PASS] variant names cannot overwrite the imported model")
        _require(
            ops.variant_game_path(
                "chara/equipment/e0001/model/c0101e0001_top.mdl",
                "alternate",
            ) == "chara/equipment/e0001/model/alternate.mdl",
            "variant export stays beside the authorized source model",
        )
        try:
            ops.normalise_variant_name("../outside")
        except ValueError:
            pass
        else:
            raise AssertionError("variant name accepted a path traversal")
        print("[PASS] variant names cannot select another directory")

        instant_props.variant_targets.clear()
        variant_group = instant_props.variant_targets.add()
        variant_group.selection_id = "group:11111111-1111-1111-1111-111111111111"
        variant_group.kind = "GROUP"
        variant_group.group_name = "Group A"
        variant_option = instant_props.variant_targets.add()
        variant_option.selection_id = "option:11111111-1111-1111-1111-111111111111:22222222-2222-2222-2222-222222222222"
        variant_option.kind = "OPTION"
        variant_option.group_name = "Group A"
        variant_option.option_name = "Option a"
        variant_option.model_path = "Files/chara/equipment/e0001/model/alternate.mdl"
        instant_props.variant_target = variant_group.selection_id
        _require(
            ops.selected_variant_target(instant_props).group_name == "Group A",
            "a compatible Penumbra group can be selected from the cached tree",
        )
        group_payload = ops.build_export_payload(
            SimpleNamespace(plugin_instance_id="plugin-instance", context_id="context-id", capability="capability"),
            "export-id", Path(tempfile.gettempdir()) / "variant-tree-test.mdl", 1, "0" * 64,
            instant_props, "new-option", "Group A", variant_group,
        )
        _require(
            group_payload["setupInPenumbra"] and group_payload["variantTarget"] == "group" and
            group_payload["variantTargetId"] == variant_group.selection_id,
            "group selection always configures an authenticated Penumbra export target",
        )
        instant_props.variant_targets_context_id = "context-id"
        instant_props.variant_name = "new-option"
        instant_props.variant_target = variant_option.selection_id
        option_payload = ops.build_export_payload(
            SimpleNamespace(plugin_instance_id="plugin-instance", context_id="context-id", capability="capability"),
            "export-id", Path(tempfile.gettempdir()) / "variant-tree-test.mdl", 1, "0" * 64,
            instant_props, None, None, variant_option,
        )
        _require(
            option_payload["setupInPenumbra"] and option_payload["variantTarget"] == "option" and
            "variantName" not in option_payload,
            "option selection overwrites its mapped model without creating a sibling name",
        )
        instant_props.variant_target = props.IN_PLACE_TARGET
        instant_props.variant_name = "stale-variant-name"
        in_place_payload = ops.build_export_payload(
            SimpleNamespace(plugin_instance_id="plugin-instance", context_id="context-id", capability="capability"),
            "export-id", Path(tempfile.gettempdir()) / "in-place-test.mdl", 1, "0" * 64,
            instant_props, "stale-variant-name", "stale-group-name", None, setup_in_penumbra=False,
        )
        _require(
            not in_place_payload["setupInPenumbra"] and
            all(field not in in_place_payload for field in (
                "variantName", "variantGroupName", "variantTarget", "variantTargetId"
            )),
            "In-place export disables Penumbra setup and omits variant metadata",
        )
        pending_payload = ops.build_export_payload(
            SimpleNamespace(plugin_instance_id="plugin-instance", context_id="vanilla-context", capability="capability"),
            "vanilla-export-id", Path(tempfile.gettempdir()) / "vanilla-test.mdl", 1, "0" * 64,
            instant_props, None, None, None,
            setup_in_penumbra=False,
            new_mod_name="Vanilla Edit",
        )
        _require(
            pending_payload["version"] == 3 and
            pending_payload["newModName"] == "Vanilla Edit" and
            "backupExisting" not in pending_payload and
            all(field not in pending_payload for field in (
                "variantName", "variantGroupName", "variantTarget", "variantTargetId"
            )),
            "pending Quick Export sends only the create-mod v3 envelope",
        )
        variant_group_id = variant_group.selection_id
        variant_option_id = variant_option.selection_id
        variant_option_path = variant_option.model_path
        props._export_destination_changed(instant_props, None)
        _require(
            instant_props.variant_target == "NEW_GROUP" and not instant_props.variant_targets and
            not instant_props.variant_targets_context_id,
            "changing Context clears the previous context's Penumbra target tree",
        )
        try:
            ops.export_destination_context(bpy.context)
        except context_module.ContextValidationError:
            print("[PASS] Quick Export requires an explicit Context")
        else:
            raise AssertionError("Quick Export accepted no Context")

        explicit_context_collection = context_module.create_collection(
            bpy.context.scene,
            {
                "context_id": "explicit-context",
                "schema": context_module.SCHEMA,
                "version": context_module.VERSION,
                "plugin_instance_id": "plugin-instance",
                "capability": "capability",
                "source_game_path": "chara/equipment/e0001/model/c0101e0001_top.mdl",
                "managed_destination": r"D:\Penumbra\SourceMod\Files\models",
                "target_file_path": r"D:\Penumbra\SourceMod\Files\models\original.mdl",
                "source_mod_directory": "SourceModDirectory",
                "source_mod_name": "Source Mod",
                "backup_target_id": "c" * 64,
                "backup_directory": "D:/Cache/Backups/" + "c" * 64,
                "source_mod_root_path": r"D:\Penumbra\SourceMod",
                "target_relative_path": "Files/models/original.mdl",
                "import_id": "explicit-import",
                "callback_port": 42428,
                "import_file_name": "original.mdl",
            },
        )
        explicit_context_mesh_data = bpy.data.meshes.new("ExplicitContextMeshData")
        explicit_context_mesh_data.from_pydata(
            [(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)]
        )
        explicit_context_mesh = bpy.data.objects.new("0.0 Explicit Context", explicit_context_mesh_data)
        explicit_context_collection.objects.link(explicit_context_mesh)

        _require(
            "ACTIVE" not in {
                item[0] for item in props._export_destination_items(None, bpy.context)
            },
            "Context choices never expose the active-context fallback",
        )
        refresh_contexts = []
        original_variant_request = ops._request_variant_targets
        mapped_option_id = "option:11111111-1111-1111-1111-333333333333"

        def fake_variant_request(ref):
            refresh_contexts.append(ref.context_id)
            return [{
                "id": variant_group_id,
                "name": "Group A",
                "options": [
                    {
                        "id": mapped_option_id,
                        "name": "Original Option",
                        "modelPath": "Files/models/original.mdl",
                    },
                    {
                        "id": variant_option_id,
                        "name": "new-option",
                        "modelPath": variant_option_path,
                    },
                ],
            }]

        ops._request_variant_targets = lambda _ref: []
        empty_target_count = ops.refresh_variant_targets(bpy.context)
        _require(
            empty_target_count == 0 and instant_props.variant_target == props.IN_PLACE_TARGET,
            "a context with no Penumbra groups defaults to the In-place target",
        )
        ops._request_variant_targets = fake_variant_request
        try:
            instant_props.export_destination = props.NO_EXPORT_CONTEXT
            read_only_ref = ops.export_destination_context(bpy.context, persist=False)
            _require(
                read_only_ref.context_id == "explicit-context" and
                instant_props.export_destination == props.NO_EXPORT_CONTEXT,
                "UI context resolution does not write the Scene selector",
            )
            preselected_ref = ops.export_destination_context(bpy.context)
            _require(
                refresh_contexts == ["explicit-context"] and
                preselected_ref.context_id == "explicit-context" and
                instant_props.export_destination == "explicit-context" and
                instant_props.variant_targets_context_id == "explicit-context",
                "a sole Context is preselected and automatically refreshes Penumbra targets",
            )
            _require(
                instant_props.variant_target == mapped_option_id,
                "the imported mod's mapped Penumbra option is automatically selected",
            )
            instant_props.variant_target = "NEW_GROUP"
            _require(
                instant_props.variant_target == "NEW_GROUP",
                "a context refresh can switch from the mapped option to New Group",
            )
            ops.refresh_variant_targets(
                bpy.context,
                select_group_name="Group A",
                select_option_name="new-option",
            )
            _require(
                instant_props.variant_target == variant_option_id,
                "post-export target refresh selects the newly created option",
            )
            refresh_contexts.clear()
            _require(
                ops.refresh_variant_targets_after_operation(bpy.context) is None and
                refresh_contexts == ["explicit-context"],
                "post-operation target refresh reloads the selected Context",
            )
            recovery_module = importlib.import_module(f"{package_name}.instant_edit.recovery")
            original_reattach = recovery_module.reattach_collection
            reattached = []
            stale_answers = {"left": 1}

            def stale_then_fresh(ref):
                if stale_answers["left"]:
                    stale_answers["left"] -= 1
                    raise ops.PluginResponseError(401, "plugin_instance_mismatch", "export context was rejected")
                return fake_variant_request(ref)

            ops._request_variant_targets = stale_then_fresh
            recovery_module.reattach_collection = lambda collection, _scene: reattached.append(collection.name) or True
            refresh_contexts.clear()
            try:
                recovered_count = ops.refresh_variant_targets(bpy.context)
            finally:
                recovery_module.reattach_collection = original_reattach
                ops._request_variant_targets = fake_variant_request
            _require(
                recovered_count == 3 and reattached == [explicit_context_collection.name] and
                refresh_contexts == ["explicit-context"],
                "a target refresh the reloaded plugin rejects reattaches the Context and asks again",
            )
            selected_ref = ops.export_destination_context(bpy.context)
            _require(
                ops.export_objects_for_scope(selected_ref, "CURRENT_COLLECTION") == [explicit_context_mesh],
                "XIV Instant Edit Collection scope uses the explicitly selected Context",
            )
        finally:
            ops._request_variant_targets = original_variant_request

        class FakeModel:
            bones = ("root",)

        def fake_import(
            file_path,
            import_name,
            collection=None,
            context_metadata=None,
            **kwargs,
        ):
            _require(collection is not None, "XIV Instant Edit supplies a dedicated collection")
            _require(kwargs.get("require_collection") is True, "XIV Instant Edit requires collection containment")

            mesh = bpy.data.meshes.new("InstantEditRegressionImportedMesh")
            obj = bpy.data.objects.new("InstantEditRegressionImported", mesh)
            collection.objects.link(obj)
            created_objects_arg = kwargs.get("created_objects")
            if created_objects_arg is not None:
                created_objects_arg.append(obj)
            return (obj,)

        original_import = ops.ModelImport.from_file
        original_model_from_file = ops.XIVModel.from_file
        ops.ModelImport.from_file = staticmethod(fake_import)
        ops.XIVModel.from_file = staticmethod(lambda file_path: FakeModel())
        original_simple_directory = bpy.context.scene.xiv_ie_settings.export_directory
        original_set_directory = bpy.context.scene.xiv_ie_settings.simple_import_set_export_directory
        bpy.context.scene.xiv_ie_settings.simple_import_set_export_directory = True
        bpy.context.scene.xiv_ie_settings.export_directory = "before-instant-import"
        original_variant_request = ops._request_variant_targets
        import_refresh_start = len(refresh_contexts)
        ops._request_variant_targets = fake_variant_request

        try:
            result = bpy.ops.xiv_ie.instant_import(
                "EXEC_DEFAULT",
                file_path=str(temp_path),
                import_name="XIV Instant Edit Regression",
                schema="instant-edit.context",
                version=1,
                plugin_instance_id="plugin-instance",
                context_id="staging-isolation-context",
                import_id="staging-isolation-import",
                capability="capability",
                source_game_path="chara/equipment/e0001/model/c0101e0001_top.mdl",
                object_index=0,
                callback_port=42428,
                managed_destination=r"D:\Penumbra\SourceMod\models",
                target_file_path=r"D:\Penumbra\SourceMod\models\original.mdl",
                source_mod_directory="SourceModDirectory",
                source_mod_name="Source Mod",
                source_mod_root_path=r"D:\Penumbra\SourceMod",
                target_relative_path="Files/models/original.mdl",
                resource_manifest_version=0,
                resource_manifest_status="capture_failed",
            )
        finally:
            ops.ModelImport.from_file = original_import
            ops.XIVModel.from_file = original_model_from_file
            ops._request_variant_targets = original_variant_request

        _require(result == {"FINISHED"}, "versioned XIV Instant Edit request completes")
        _require(
            refresh_contexts[import_refresh_start:] == ["explicit-context"],
            "successful Instant Import automatically refreshes the selected target list",
        )
        _require(
            ntpath.basename(bpy.context.scene.xiv_ie_settings.export_directory) == "models",
            "mod-backed Instant Edit import uses the authorized model parent for Simple Export",
        )
        bpy.context.scene.xiv_ie_settings.export_directory = original_simple_directory
        bpy.context.scene.xiv_ie_settings.simple_import_set_export_directory = original_set_directory

        staging = next(
            collection
            for collection in bpy.data.collections
            if collection.get("instant_edit_collection_kind") == "instant_edit"
            and collection.get("context_id") == "staging-isolation-context"
        )
        created_objects = tuple(staging.objects)
        assert_staging_isolated(staging, created_objects, (sentinel,))
        _require(
            any(_same_object(staging.get("xiv_ie_armature"), item) for item in created_objects if item.type == "ARMATURE"),
            "the import records the armature it bound the Context's meshes to",
        )

        _require(
            any(_same_object(item, sentinel) for item in ambient.objects),
            "user sentinel remains in the ambient collection",
        )
        _require(sentinel.parent is None, "user sentinel parentage is unchanged")
        _require(len(sentinel.modifiers) == 0, "user sentinel modifiers are unchanged")
        _require(
            not any(
                any(_same_object(item, created) for item in ambient.objects)
                for created in created_objects
            ),
            "no staging object is linked to the ambient collection",
        )
        _require(
            tuple(bpy.context.selected_objects)
            and all(
                any(_same_object(item, selected) for item in bpy.context.selected_objects)
                for selected in before_selected
            ),
            "user selection is restored",
        )
        _require(
            _same_object(bpy.context.view_layer.objects.active, before_active),
            "user active object is restored",
        )

        mesh_objects = [obj for obj in created_objects if obj.type == "MESH"]
        armatures = [obj for obj in created_objects if obj.type == "ARMATURE"]
        _require(len(mesh_objects) == 1, "exactly one imported mesh is staged")
        _require(len(armatures) == 1, "exactly one imported armature is staged")
        _require(
            _same_object(mesh_objects[0].parent, armatures[0]),
            "only the returned imported mesh is parented to the armature",
        )
        _require(
            armatures[0].hide_get() and not mesh_objects[0].hide_get(),
            "the imported armature is hidden and its mesh stays visible",
        )
        _require(
            any(
                modifier.type == "ARMATURE"
                and _same_object(modifier.object, armatures[0])
                for modifier in mesh_objects[0].modifiers
            ),
            "the returned imported mesh receives the armature modifier",
        )

        skeleton_data = bpy.data.armatures.new("InstantEditRegressionSkeletonData")
        skeleton = bpy.data.objects.new("Skeleton", skeleton_data)
        ambient.objects.link(skeleton)
        existing_collection = bpy.data.collections.new("InstantEditRegressionExisting")
        bpy.context.scene.collection.children.link(existing_collection)
        existing_mesh_data = bpy.data.meshes.new("InstantEditRegressionExistingMeshData")
        existing_mesh = bpy.data.objects.new("InstantEditRegressionExistingMesh", existing_mesh_data)
        existing_collection.objects.link(existing_mesh)
        ops.InstantImport._bind_existing_armature(
            None,
            bpy.context,
            (existing_mesh,),
            existing_collection,
            "Skeleton",
            [existing_mesh],
        )
        _require(existing_mesh.parent is None, "existing-skeleton binding does not parent imported meshes")
        _require(
            len([modifier for modifier in existing_mesh.modifiers if modifier.type == "ARMATURE"]) == 1 and
            _same_object(next(modifier for modifier in existing_mesh.modifiers if modifier.type == "ARMATURE").object, skeleton),
            "existing-skeleton binding targets the named scene armature",
        )
        _require(
            not skeleton.get("instant_edit_context_id"),
            "existing scene armature is not tagged as an XIV Instant Edit object",
        )

        revocation = importlib.import_module(f"{package_name}.instant_edit.revocation")
        cache = importlib.import_module(f"{package_name}.instant_edit.cache")
        with tempfile.TemporaryDirectory() as revocation_temp:
            cache.configure_cache(revocation_temp, False)
            tombstone_context = {
                "context_id": "revocation-context",
                "import_id": "revocation-import",
                "capability": "revocation-capability",
                "callback_port": 42428,
            }
            _require(
                revocation.queue_context_revocations([tombstone_context]) == 1,
                "Clear Contexts can durably queue an authenticated revocation before metadata removal",
            )
            queued = revocation._load_locked()
            _require(
                queued and queued[0]["contextId"] == "revocation-context" and
                queued[0]["capability"] == "revocation-capability",
                "offline context revocations retain the authority needed for a later retry",
            )

        _require(
            not any(ops.racial_scaling.PROPERTY in obj for obj in created_objects),
            "an unscaled import leaves its meshes without a racial scaling tag",
        )
        ops.ModelImport.from_file = staticmethod(fake_import)
        ops.XIVModel.from_file = staticmethod(lambda file_path: FakeModel())
        ops._request_variant_targets = fake_variant_request
        scaled_objects = ()
        try:
            scaled_result = bpy.ops.xiv_ie.instant_import(
                "EXEC_DEFAULT",
                file_path=str(temp_path),
                import_name="XIV Instant Edit Scaled Regression",
                schema="instant-edit.context",
                version=1,
                plugin_instance_id="plugin-instance",
                context_id="racial-scaling-context",
                import_id="racial-scaling-import",
                capability="capability",
                source_game_path="chara/equipment/e6001/model/c0201e6001_top.mdl",
                object_index=0,
                callback_port=42428,
                managed_destination=r"D:\Penumbra\SourceMod\models",
                target_file_path=r"D:\Penumbra\SourceMod\models\original.mdl",
                source_mod_directory="SourceModDirectory",
                source_mod_name="Source Mod",
                source_mod_root_path=r"D:\Penumbra\SourceMod",
                target_relative_path="Files/models/original.mdl",
                resource_manifest_version=0,
                resource_manifest_status="capture_failed",
                racial_scaling="c0201 to c0801",
            )
            scaled_staging = next(
                collection for collection in bpy.data.collections
                if collection.get("context_id") == "racial-scaling-context")
            scaled_objects = tuple(scaled_staging.objects)
            scaled_meshes = [obj for obj in scaled_objects if obj.type == "MESH"]
            _require(
                scaled_result == {"FINISHED"} and scaled_meshes and
                all(obj.get(ops.racial_scaling.PROPERTY) == "c0201 to c0801" for obj in scaled_meshes) and
                not any(ops.racial_scaling.PROPERTY in obj for obj in scaled_objects if obj.type != "MESH"),
                "a racially scaled import tags each of its meshes with the xiv_racial_scaling custom property",
            )
        finally:
            ops.ModelImport.from_file = original_import
            ops.XIVModel.from_file = original_model_from_file
            ops._request_variant_targets = original_variant_request
            for obj in reversed(scaled_objects):
                if any(_same_object(item, obj) for item in bpy.data.objects):
                    bpy.data.objects.remove(obj, do_unlink=True)
            for collection in [c for c in bpy.data.collections if c.get("context_id") == "racial-scaling-context"]:
                bpy.data.collections.remove(collection, do_unlink=True)

        print("[RESULT] staging-isolation regression PASSED")
    finally:
        for obj in reversed(tuple(created_objects)):
            if any(_same_object(item, obj) for item in bpy.data.objects):
                bpy.data.objects.remove(obj, do_unlink=True)
        if sentinel is not None and any(_same_object(item, sentinel) for item in bpy.data.objects):
            bpy.data.objects.remove(sentinel, do_unlink=True)
        if existing_mesh is not None and any(_same_object(item, existing_mesh) for item in bpy.data.objects):
            bpy.data.objects.remove(existing_mesh, do_unlink=True)
        if skeleton is not None and any(_same_object(item, skeleton) for item in bpy.data.objects):
            bpy.data.objects.remove(skeleton, do_unlink=True)
        if explicit_context_mesh is not None and any(
            _same_object(item, explicit_context_mesh) for item in bpy.data.objects
        ):
            bpy.data.objects.remove(explicit_context_mesh, do_unlink=True)
        if explicit_context_collection is not None and any(
            _same_object(item, explicit_context_collection) for item in bpy.data.collections
        ):
            bpy.data.collections.remove(explicit_context_collection, do_unlink=True)
        if existing_collection is not None and any(_same_object(item, existing_collection) for item in bpy.data.collections):
            bpy.data.collections.remove(existing_collection, do_unlink=True)
        if staging is not None and any(_same_object(item, staging) for item in bpy.data.collections):
            bpy.data.collections.remove(staging, do_unlink=True)
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        with addon_session("_xiv_instant_edit_regression_addon") as addon:
            run_staging_isolation_regression(addon)
    except Exception as error:
        detail = str(error).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
        print(f"::error file=Blender-Addon/testing/bridge_regression.py::Bridge regression failed: {detail}", flush=True)
        raise
