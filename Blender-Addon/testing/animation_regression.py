"""Animations received from the plugin: take parsing, the game-to-armature conversion, keying,
and the /animation endpoint. Run through run_blender_suites.py."""

import importlib
import json
import math
from pathlib import Path
import struct
import sys
import threading
import time
import urllib.error
import urllib.request
from unittest.mock import patch

import bpy
import numpy as np
from mathutils import Euler, Matrix, Quaternion, Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from blender_fixtures import addon_session, temporary_scene_data


PACKAGE = "_xiv_instant_edit_animation_regression"
K = Matrix(((1, 0, 0, 0), (0, 0, -1, 0), (0, 1, 0, 0), (0, 0, 0, 1)))


def require(condition, message):
    if not condition:
        raise AssertionError(message)
    print(f"[PASS] {message}")


def rejects(parse, body, code, message):
    module = importlib.import_module(f"{PACKAGE}.instant_edit.diagnostics")
    try:
        parse(body)
    except module.BridgeRequestError as error:
        require(error.code == code, f"{message} ({error.code})")
        return
    raise AssertionError(f"Expected rejection: {message}")


# ----------------------------------------------------------------------
# Game-side fixtures, written the way the plugin writes them.


def quat(axis, degrees):
    """A game rotation as (x, y, z, w)."""
    q = Quaternion(Vector(axis).normalized(), math.radians(degrees))
    return (q.x, q.y, q.z, q.w)


def transform(t=(0, 0, 0), q=(0, 0, 0, 1), s=(1, 1, 1)):
    return list(t) + list(q) + list(s)


# name, parent, reference
SKELETON = [
    ("n_root", -1, transform()),
    ("j_kosi", 0, transform((0.0, 1.02, 0.03), quat((0, 0, 1), 12))),
    ("j_sebo_a", 1, transform((0.08, 0.04, 0.0), quat((1, 0, 0), 21))),
    ("j_mune_l", 2, transform((0.05, 0.11, 0.08), quat((0.3, 1, 0.2), 35))),
    ("j_asi_a_l", 1, transform((0.1, -0.05, 0.09), quat((0.2, 0.1, 1), -150))),
    ("j_asi_b_l", 4, transform((0.42, 0.0, 0.0), quat((0, 0, 1), 8))),
    ("j_asi_c_l", 5, transform((0.39, 0.0, 0.0), quat((0, 1, 0), 5))),
]
NAMES = [name for name, _, _ in SKELETON]
PARENTS = [parent for _, parent, _ in SKELETON]


def game_matrix(values):
    t = Vector(values[0:3])
    x, y, z, w = values[3:7]
    s = values[7:10]
    return (Matrix.Translation(t) @ Quaternion((w, x, y, z)).to_matrix().to_4x4()
            @ Matrix.Diagonal((s[0], s[1], s[2], 1.0)))


def model_matrices(local_values):
    model = []
    for bone, parent in enumerate(PARENTS):
        local = game_matrix(local_values[bone])
        model.append(local if parent < 0 else model[parent] @ local)
    return model


def moving_frames(count, rate=30.0, seed=3):
    """Game-local samples: every bone turns about its own axis and the hips bob."""
    random = np.random.default_rng(seed)
    axes = random.normal(size=(len(SKELETON), 3))
    speeds = random.uniform(20, 90, size=len(SKELETON))
    times = [i / rate for i in range(count)]
    frames = []
    for t in times:
        frame = []
        for bone, (_, _, reference) in enumerate(SKELETON):
            base = Quaternion((reference[6], reference[3], reference[4], reference[5]))
            turn = Quaternion(Vector(axes[bone]).normalized(), math.radians(speeds[bone] * t))
            q = base @ turn
            translation = list(reference[0:3])
            if NAMES[bone] == "j_kosi":
                translation[1] += 0.03 * math.sin(2 * math.pi * t)
            frame.append(transform(translation, (q.x, q.y, q.z, q.w)))
        frames.append(frame)
    return times, frames


def take_body(names=NAMES, parents=PARENTS, references=None, times=None, frames=None, **options):
    references = references or [reference for _, _, reference in SKELETON]
    header = {
        "schema": "instant-edit.animation",
        "version": 1,
        "pluginVersion": "1.2.4",
        "kind": options.get("kind", "recording"),
        "name": options.get("name", "Regression take"),
        "targetObject": options.get("target", "Skeleton"),
        "keyScale": options.get("key_scale", False),
        "loop": options.get("loop", False),
        "source": {"character": "Regression"},
        "bones": [{"name": n, "parent": p, "reference": list(r)} for n, p, r in zip(names, parents, references)],
        "times": list(times),
    }
    data = json.dumps(header).encode("utf-8")
    head = b"XIEA" + struct.pack("<II", 1, len(data)) + data
    head += b"\0" * ((-len(head)) % 4)
    return head + np.asarray(frames, dtype="<f4").tobytes()


# ----------------------------------------------------------------------
# Scene fixtures.


def orientation_offsets(seed=11):
    """Per-bone rest orientations unlike the game's, as glTF or FBX importers create them."""
    random = np.random.default_rng(seed)
    return {name: Quaternion(Vector(random.normal(size=3)).normalized(), random.uniform(0, math.pi)).to_matrix().to_4x4()
            for name in NAMES}


def build_armature(name="Skeleton", world=Matrix.Identity(4), bones=None, parents=None, head_offsets=None,
                   game_axes=False):
    """An armature whose rest pose is the game reference pose, with other bone orientations, or
    with the game's own bone axes, as the add-on's imports have them."""
    reference_model = model_matrices([reference for _, _, reference in SKELETON])
    offsets = {name: Matrix.Identity(4) for name in NAMES} if game_axes else orientation_offsets()
    data = bpy.data.armatures.new(name + " Data")
    obj = bpy.data.objects.new(name, data)
    bpy.context.scene.collection.objects.link(obj)
    obj.matrix_world = world
    bpy.context.view_layer.update()
    for selected in tuple(bpy.context.selected_objects):
        selected.select_set(False)
    bpy.context.view_layer.objects.active = obj
    obj.select_set(True)
    inverse_world = world.inverted()
    world_rotation = world.to_quaternion().to_matrix().to_4x4()
    bpy.ops.object.mode_set(mode="EDIT")
    try:
        for bone in bones or NAMES:
            index = NAMES.index(bone)
            head = inverse_world @ (K @ reference_model[index]).to_translation()
            if head_offsets and bone in head_offsets:
                head += Vector(head_offsets[bone])
            rotation = world_rotation.inverted() @ K @ reference_model[index].to_quaternion().to_matrix().to_4x4() @ offsets[bone]
            edit = data.edit_bones.new(bone)
            edit.head, edit.tail = (0, 0, 0), (0, 0.05, 0)
            edit.matrix = Matrix.Translation(head) @ rotation
        for bone in bones or NAMES:
            parent = (parents or {}).get(bone, PARENTS[NAMES.index(bone)])
            parent_name = parent if isinstance(parent, str) else (NAMES[parent] if parent >= 0 else None)
            if parent_name and parent_name in data.edit_bones:
                data.edit_bones[bone].parent = data.edit_bones[parent_name]
    finally:
        bpy.ops.object.mode_set(mode="OBJECT")
    return obj


def world_pose(obj, bone):
    return obj.matrix_world @ obj.pose.bones[bone].matrix


def angle_between(a, b):
    """Angle between two rotations; q and -q are the same rotation. atan2 keeps small angles
    measurable in mathutils' single precision, where acos(w) rounds them to zero."""
    difference = a.rotation_difference(b)
    return 2 * math.atan2(Vector((difference.x, difference.y, difference.z)).length, abs(difference.w))


def check_pose(obj, frame_values, bones, tolerance, message):
    """Pose bone heads sit on the game joints and every bone turned as far as the game bone."""
    model = model_matrices(frame_values)
    reference = model_matrices([reference for _, _, reference in SKELETON])
    worst_position = worst_angle = 0.0
    for bone in bones:
        index = NAMES.index(bone)
        pose = world_pose(obj, bone)
        rest = obj.matrix_world @ obj.data.bones[bone].matrix_local
        expected_head = (K @ model[index]).to_translation()
        worst_position = max(worst_position, (pose.to_translation() - expected_head).length)
        game_turn = (K @ model[index]).to_quaternion() @ (K @ reference[index]).to_quaternion().inverted()
        scene_turn = pose.to_quaternion() @ rest.to_quaternion().inverted()
        worst_angle = max(worst_angle, angle_between(game_turn, scene_turn))
    require(worst_position < tolerance and worst_angle < tolerance,
            f"{message} (head error {worst_position:.2e}, angle error {worst_angle:.2e})")


# The game's own way of combining bone transforms (Havok's hkQsTransform), written independently
# of the add-on: a parent's scale multiplies the child's per axis and never moves the child.


def split(values):
    """A take transform as (position, turn, scale)."""
    return Vector(values[0:3]), Quaternion((values[6], values[3], values[4], values[5])), Vector(values[7:10])


def join(position, turn, scale):
    return list(position) + [turn.x, turn.y, turn.z, turn.w] + list(scale)


def havok_compose(parent, local):
    (tp, qp, sp), (tl, ql, sl) = parent, local
    return tp + qp @ tl, qp @ ql, Vector((sp.x * sl.x, sp.y * sl.y, sp.z * sl.z))


def havok_relative(parent, child):
    (tp, qp, sp), (tc, qc, sc) = parent, child
    inverse = qp.inverted()
    return (inverse @ (tc - tp), inverse @ qc,
            Vector(c / p if abs(p) > 1e-8 else 1.0 for c, p in zip(sc, sp)))


def havok_models(frame):
    """A frame of take transforms composed to model space the game's way."""
    models = []
    for bone, parent in enumerate(PARENTS):
        local = split(frame[bone])
        models.append(local if parent < 0 else havok_compose(models[parent], local))
    return models


def customize(models, edits):
    """Customize+'s edits in model space: a bone scales along its own axes and moves along its
    turned axes, unscaled, while its children stay where they are."""
    edited = list(models)
    for name, (translation, scaling) in edits.items():
        position, turn, scale = models[NAMES.index(name)]
        edited[NAMES.index(name)] = (position + turn @ Vector(translation), turn,
                                     Vector((scale.x * scaling[0], scale.y * scaling[1], scale.z * scaling[2])))
    return edited


def recorded(models):
    """What the recorder reads: each bone relative to its parent, the game's way."""
    return [join(*(models[bone] if parent < 0 else havok_relative(models[parent], models[bone])))
            for bone, parent in enumerate(PARENTS)]


def pose_errors(obj, models, bones, keyed_scale=True):
    """How far pose bone heads are from the game joints, and bone axes from the game bone's axes,
    scaled like them or unscaled when scale is not keyed. Needs an armature with the game's bone axes."""
    worst_head = worst_axis = 0.0
    for bone in bones:
        position, turn, scale = models[NAMES.index(bone)]
        if not keyed_scale:
            scale = Vector((1.0, 1.0, 1.0))
        expected = K @ Matrix.Translation(position) @ turn.to_matrix().to_4x4() @ Matrix.Diagonal((*scale, 1.0))
        actual = obj.matrix_world @ obj.pose.bones[bone].matrix
        worst_head = max(worst_head, (actual.to_translation() - expected.to_translation()).length)
        for axis in range(3):
            worst_axis = max(worst_axis, (actual.col[axis].xyz - expected.col[axis].xyz).length)
    return worst_head, worst_axis


def check_scaled_pose(obj, models, bones, tolerance, message, keyed_scale=True):
    worst_head, worst_axis = pose_errors(obj, models, bones, keyed_scale)
    require(worst_head < tolerance and worst_axis < tolerance,
            f"{message} (head error {worst_head:.2e}, axis error {worst_axis:.2e})")


# ----------------------------------------------------------------------


def run_parse_cases(animation):
    times, frames = moving_frames(4)
    take = animation.parse_take(take_body(times=times, frames=frames, key_scale=True, loop=True))
    require(take.bones == tuple(NAMES) and list(take.parents) == PARENTS and take.samples.shape == (4, len(NAMES), 10),
            "a take keeps its bone names, hierarchy and per-frame samples")
    require(take.kind == "recording" and take.key_scale and take.loop and take.target_object == "Skeleton"
            and take.source == {"character": "Regression"},
            "a take keeps its kind, options, target and source facts")
    require(abs(take.duration - 0.1) < 1e-9, "a take's duration spans its first to last frame time")

    body = take_body(times=times, frames=frames)
    rejects(animation.parse_take, b"XIEB" + body[4:], "invalid_animation_container", "a body without the take magic is refused")
    rejects(animation.parse_take, body[:4] + struct.pack("<I", 2) + body[8:], "unsupported_animation_version",
            "an unknown format version is refused")
    rejects(animation.parse_take, body[:-4], "animation_size_mismatch", "truncated samples are refused")
    rejects(animation.parse_take, take_body(times=[0.0, 0.1, 0.1, 0.2], frames=frames), "invalid_animation_times",
            "frame times must increase")
    rejects(animation.parse_take, take_body(parents=[-1, 0, 1, 2, 5, 4, 5], times=times, frames=frames),
            "invalid_animation_hierarchy", "a bone listed before its parent is refused")
    rejects(animation.parse_take, take_body(names=NAMES[:-1] + ["j_kosi"], times=times, frames=frames),
            "invalid_animation_bones", "a skeleton naming a bone twice is refused")
    broken = [[list(bone) for bone in frame] for frame in frames]
    broken[2][3][6] = 3.0
    rejects(animation.parse_take, take_body(times=times, frames=broken), "invalid_animation_rotation",
            "rotations that are not unit quaternions are refused")
    broken[2][3][6] = float("nan")
    rejects(animation.parse_take, take_body(times=times, frames=broken), "invalid_animation_values",
            "non-finite samples are refused")
    # Numbers no float64 can hold and JSON nested past Python's recursion limit used to escape the
    # parser as OverflowError/RecursionError: the handler thread died and the client got an empty reply.
    huge_reference = [list(reference) for _, _, reference in SKELETON]
    huge_reference[0][0] = 10 ** 400
    rejects(animation.parse_take, take_body(references=huge_reference, times=times, frames=frames),
            "invalid_animation_values", "a reference value too large for a float is refused, not raised")
    rejects(animation.parse_take, take_body(times=[0.0, 10 ** 400], frames=frames[:2]), "invalid_animation_times",
            "a frame time too large for a float is refused, not raised")
    nested = b"[" * 20000 + b"]" * 20000
    rejects(animation.parse_take, b"XIEA" + struct.pack("<II", 1, len(nested)) + nested, "invalid_animation_header",
            "a header nested past the recursion limit is refused, not raised")
    header = json.loads(body[12:12 + struct.unpack_from("<I", body, 8)[0]])
    header["kind"] = "pose"
    data = json.dumps(header).encode()
    wrong_kind = b"XIEA" + struct.pack("<II", 1, len(data)) + data
    wrong_kind += b"\0" * ((-len(wrong_kind)) % 4) + np.asarray(frames, dtype="<f4").tobytes()
    rejects(animation.parse_take, wrong_kind, "invalid_animation_kind", "an unknown take kind is refused")


def run_conversion_cases(animation):
    scene = bpy.context.scene
    scene.render.fps, scene.render.fps_base = 30, 1.0
    scene.frame_start = 1
    times, frames = moving_frames(31)
    take = animation.parse_take(take_body(times=times, frames=frames, name="Walk loop"))

    with temporary_scene_data():
        world = Matrix.Translation((2.0, -1.0, 0.5)) @ Euler((0.3, -0.2, 1.1)).to_matrix().to_4x4() @ Matrix.Scale(0.01, 4)
        rig = build_armature(world=world)
        rig.pose.bones["j_asi_b_l"].rotation_mode = "YXZ"
        rig.pose.bones["j_sebo_a"].rotation_mode = "AXIS_ANGLE"
        result = animation.apply_take(take)
        require(result["armature"] == "Skeleton" and result["action"] == "Walk loop" and result["frames"] == 31
                and result["frameStart"] == 1 and result["frameEnd"] == 31 and result["matchedBones"] == len(NAMES)
                and result["missingBoneCount"] == 0,
                "a take lands on the named armature as an action spanning its frames")
        require(rig.animation_data.action.name == "Walk loop" and rig.animation_data.action.use_fake_user
                and scene.frame_end == 31, "the action is kept with a fake user and the scene range covers it")
        for frame in (1, 9, 31):
            scene.frame_set(frame)
            check_pose(rig, frames[frame - 1], NAMES, 2e-4,
                       f"frame {frame} reproduces the game's model-space pose through a scaled, rotated armature object "
                       "with arbitrary rest orientations, Euler and axis-angle bones")
        paths = {curve.data_path for curve in _fcurves(rig.animation_data.action)}
        require('pose.bones["j_asi_b_l"].rotation_euler' in paths and 'pose.bones["j_sebo_a"].rotation_axis_angle' in paths
                and 'pose.bones["j_kosi"].rotation_quaternion' in paths,
                "each bone is keyed in its own rotation mode")
        require(not any(path.endswith(".scale") for path in paths), "scale is left to the scene unless requested")
        root = [curve for curve in _fcurves(rig.animation_data.action)
                if curve.data_path == 'pose.bones["n_root"].location']
        require(root and all(len(curve.keyframe_points) == 1 for curve in root),
                "channels that never change get a single key")
        metadata = rig.animation_data.action[animation.METADATA_PROPERTY]
        require(metadata["kind"] == "recording" and metadata["source"]["character"] == "Regression",
                "the action records where the take came from")

    with temporary_scene_data():
        # The scene armature has no j_asi_b_l: its child hangs straight from j_asi_a_l.
        rig = build_armature(bones=[n for n in NAMES if n != "j_asi_b_l"], parents={"j_asi_c_l": "j_asi_a_l"})
        extra = None
        bpy.context.view_layer.objects.active = rig
        bpy.ops.object.mode_set(mode="EDIT")
        try:
            extra = rig.data.edit_bones.new("scene_only_helper")
            extra.head, extra.tail = (0, 0, 0), (0, 0.1, 0)
            extra.parent = rig.data.edit_bones["j_kosi"]
        finally:
            bpy.ops.object.mode_set(mode="OBJECT")
        result = animation.apply_take(take)
        require(result["missingBoneCount"] == 1 and result["missingBones"] == ["j_asi_b_l"],
                "game bones the armature lacks are reported")
        scene.frame_set(17)
        check_pose(rig, frames[16], [n for n in NAMES if n != "j_asi_b_l"], 2e-4,
                   "a bone parented differently in the scene still follows the game's model-space pose")
        require(not any("scene_only_helper" in curve.data_path for curve in _fcurves(rig.animation_data.action)),
                "armature bones the take does not name stay unkeyed")

    with temporary_scene_data():
        # Other proportions: the knee and ankle sit elsewhere, but turn like the game bones.
        rig = build_armature(head_offsets={"j_asi_b_l": (0.0, 0.05, -0.04), "j_asi_c_l": (0.02, 0.0, 0.03)})
        animation.apply_take(take)
        scene.frame_set(21)
        model = model_matrices(frames[20])
        reference = model_matrices([r for _, _, r in SKELETON])
        worst = 0.0
        for bone in ("j_asi_b_l", "j_asi_c_l"):
            index = NAMES.index(bone)
            game_turn = (K @ model[index]).to_quaternion() @ (K @ reference[index]).to_quaternion().inverted()
            scene_turn = world_pose(rig, bone).to_quaternion() @ (rig.matrix_world @ rig.data.bones[bone].matrix_local).to_quaternion().inverted()
            worst = max(worst, angle_between(game_turn, scene_turn))
        require(worst < 2e-4, f"a rest pose with other proportions still turns every bone like the game (error {worst:.2e})")

    with temporary_scene_data():
        scene.render.fps = 24
        rig = build_armature()
        # Uneven recording times, resampled onto the scene's 24 fps.
        uneven = [0.0, 0.011, 0.029, 0.05, 0.061, 0.083, 0.1]
        dense_times, dense_frames = moving_frames(121, rate=120.0, seed=5)
        picked = [round(t * 120) for t in uneven]
        body = take_body(times=[dense_times[i] for i in picked], frames=[dense_frames[i] for i in picked], key_scale=True)
        result = animation.apply_take(animation.parse_take(body))
        require(result["frames"] == 3 and result["frameEnd"] == scene.frame_start + 2,
                "uneven sample times are resampled onto the scene frame rate")
        scene.frame_set(scene.frame_start + 1)
        # 1/24 s lies between the 0.029 s and 0.05 s samples; the densely sampled truth is close.
        check_pose(rig, dense_frames[5], NAMES, 3e-3, "resampled frames interpolate between the recorded samples")
        require(any(curve.data_path.endswith(".scale") for curve in _fcurves(rig.animation_data.action)),
                "scale is keyed when the take asks for it")
        scene.render.fps = 30
        # The plugin's times are single floats: 70 frames of 2.3333333 s fall a hair short of frame 70.
        times, frames = moving_frames(71)
        result = animation.apply_take(animation.parse_take(take_body(times=[float(np.float32(t)) for t in times], frames=frames)))
        require(result["frames"] == 71 and result["frameEnd"] == scene.frame_start + 70,
                "a take whose single-float length falls just short of a frame keeps its last frame")


# Uneven scaling like a Customize+ body template: (translation, scaling) per bone.
CUSTOMIZE = {
    "j_kosi": ((0.0, 0.0, 0.0), (1.0, 1.15, 1.1)),
    "j_asi_a_l": ((0.01, 0.0, 0.01), (1.0, 1.36, 1.4)),
    "j_asi_b_l": ((0.0, 0.01, 0.01), (1.0, 1.15, 1.29)),
    "j_mune_l": ((0.0, 0.0, 0.0), (1.12, 1.55, 1.55)),
}


def run_scale_cases(animation):
    scene = bpy.context.scene
    scene.render.fps, scene.render.fps_base = 30, 1.0
    scene.frame_start = 1
    times, frames = moving_frames(31)
    # A recording of a character whose bones something scales in model space after the animation:
    # the scaled bones' children keep their places, so the recorded locals compensate.
    customized = [customize(havok_models(frame), CUSTOMIZE) for frame in frames]
    body = take_body(times=times, frames=[recorded(models) for models in customized], name="Scaled take", key_scale=True)
    below_uneven = {"j_sebo_a", "j_asi_a_l", "j_asi_b_l", "j_asi_c_l"}

    with temporary_scene_data():
        rig = build_armature(game_axes=True)
        result = animation.apply_take(animation.parse_take(body))
        for frame in (1, 9, 31):
            scene.frame_set(frame)
            check_scaled_pose(rig, customized[frame - 1], NAMES, 2e-4,
                              f"frame {frame} with keyed scale reproduces the game's scaled pose: joints where the game "
                              "puts them and bone axes scaled like the game's")
        aligned = {bone.name for bone in rig.data.bones if bone.inherit_scale == "ALIGNED"}
        require(aligned == below_uneven and result["alignedBoneCount"] == len(below_uneven)
                and set(result["alignedBones"]) == below_uneven,
                "bones under an unevenly scaled parent, and only those, now inherit scale Aligned and the result says so")
        for name in below_uneven:
            rig.data.bones[name].inherit_scale = "FULL"
        scene.frame_set(9)
        _head, sheared = pose_errors(rig, customized[8], NAMES)
        require(sheared > 1e-2, f"with Full inheritance those bones would scale unlike the game's (axis error {sheared:.2e})")

    with temporary_scene_data():
        rig = build_armature(game_axes=True)
        unkeyed = take_body(times=times, frames=[recorded(models) for models in customized], name="Unscaled take")
        result = animation.apply_take(animation.parse_take(unkeyed))
        scene.frame_set(17)
        check_scaled_pose(rig, customized[16], NAMES, 2e-4,
                          "without keyed scale the joints still sit where the game puts them and bones turn like "
                          "the game's, at their own scale", keyed_scale=False)
        require(result["alignedBoneCount"] == 0 and all(bone.inherit_scale == "FULL" for bone in rig.data.bones),
                "without keyed scale the armature's Inherit Scale is left alone")

    with temporary_scene_data():
        # A scale in the hips' local transform, as an animation track or a pose tool sets it: every
        # bone below inherits it, axis by axis, without moving.
        grown = [list(map(list, frame)) for frame in frames]
        for frame in grown:
            frame[NAMES.index("j_kosi")][7:10] = [1.2, 0.9, 1.1]
        rig = build_armature(game_axes=True)
        rig.data.bones["j_mune_l"].inherit_scale = "NONE"
        result = animation.apply_take(animation.parse_take(take_body(times=times, frames=grown, name="Grown", key_scale=True)))
        scene.frame_set(23)
        check_scaled_pose(rig, havok_models(grown[22]), NAMES, 2e-4,
                          "a scaled parent passes its scale down the way the game does, even to a bone set to "
                          "inherit no scale")
        require(result["alignedBoneCount"] == 5, "every bone under the unevenly scaled hips inherits scale Aligned")

    with temporary_scene_data():
        # The scene armature has no j_asi_b_l: its child hangs straight from the scaled thigh.
        rig = build_armature(bones=[n for n in NAMES if n != "j_asi_b_l"], parents={"j_asi_c_l": "j_asi_a_l"},
                             game_axes=True)
        animation.apply_take(animation.parse_take(body))
        scene.frame_set(5)
        check_scaled_pose(rig, customized[4], [n for n in NAMES if n != "j_asi_b_l"], 2e-4,
                          "a bone parented differently in the scene still gets the game's scaled pose")

    with temporary_scene_data():
        # Mod skeletons hide bones by scaling them to nothing, in the reference pose too.
        references = [list(reference) for _, _, reference in SKELETON]
        hidden = NAMES.index("j_sebo_a")
        references[hidden][7:10] = [0.0, 0.0, 0.0]
        vanished = [list(map(list, frame)) for frame in frames]
        for frame in vanished:
            frame[hidden][7:10] = [0.0, 0.0, 0.0]
        rig = build_armature(game_axes=True)
        animation.apply_take(animation.parse_take(
            take_body(references=references, times=times, frames=vanished, name="Hidden bone", key_scale=True)))
        scene.frame_set(12)
        models = havok_models(vanished[11])
        check_scaled_pose(rig, models, [n for n in NAMES if n not in ("j_sebo_a", "j_mune_l")], 2e-4,
                          "a bone scaled to nothing in the reference pose doesn't break the take")
        worst = max((rig.pose.bones[n].head - (K @ models[NAMES.index(n)][0])).length for n in ("j_sebo_a", "j_mune_l"))
        require(worst < 2e-4, f"bones below a hidden bone keep their places (head error {worst:.2e})")


def inverse_error(animation, take, rig, key_scale):
    """How far the inverse of the send math lands from each matched bone's game transform relative
    to its matched ancestor (model space without one): position, angle and scale, the worst of all."""
    matched = animation.match_bones(rig, take.bones)
    bones = [(bone.matrix_local, index, ancestor) for bone, index, ancestor in matched]
    bases = np.stack([basis for basis, _inherited in
                      animation.pose_bases(take, take.samples, rig.matrix_world, bones, key_scale=key_scale)])
    values = animation.game_from_bases(take, bases, rig.matrix_world, bones, key_scale)
    worst = 0.0
    for frame in range(len(take.times)):
        models = havok_models(take.samples[frame])
        for slot, (_rest, index, ancestor) in enumerate(bones):
            if ancestor == PARENTS[index]:
                expected = split(take.samples[frame][index])
            elif ancestor < 0:
                expected = models[index]
            else:
                expected = havok_relative(models[ancestor], models[index])
            actual = split(values[frame, slot])
            worst = max(worst, (expected[0] - actual[0]).length, angle_between(expected[1], actual[1]),
                        (expected[2] - actual[2]).length)
    return worst


def run_inverse_cases(animation):
    scene = bpy.context.scene
    scene.render.fps, scene.render.fps_base = 30, 1.0
    scene.frame_start = 1
    times, frames = moving_frames(31)
    take = animation.parse_take(take_body(times=times, frames=frames, name="Inverse"))
    world = Matrix.Translation((2.0, -1.0, 0.5)) @ Euler((0.3, -0.2, 1.1)).to_matrix().to_4x4() @ Matrix.Scale(0.01, 4)

    with temporary_scene_data():
        rig = build_armature(world=world)
        error = inverse_error(animation, take, rig, False)
        require(error < 1e-5, f"the inverse of the send math gives back every bone's game transform (error {error:.2e})")

    with temporary_scene_data():
        rig = build_armature(world=world, bones=[n for n in NAMES if n != "j_sebo_a"], parents={"j_mune_l": "j_kosi"})
        matched = {bone.name: ancestor for bone, _index, ancestor in animation.match_bones(rig, take.bones)}
        error = inverse_error(animation, take, rig, False)
        require(matched["j_mune_l"] == NAMES.index("j_kosi") and error < 1e-5,
                f"a bone under a bone the armature lacks comes back relative to its matched ancestor (error {error:.2e})")

    customized = [customize(havok_models(frame), CUSTOMIZE) for frame in frames]
    scaled = animation.parse_take(take_body(times=times, frames=[recorded(models) for models in customized],
                                            name="Scaled inverse", key_scale=True))
    with temporary_scene_data():
        rig = build_armature(world=world)
        error = inverse_error(animation, scaled, rig, True)
        require(error < 1e-5, f"with keyed scale, positions under a scaled ancestor come back unscaled (error {error:.2e})")

    # Keyed scale over samples that all have scale one, on a skeleton whose hips are scaled in the
    # reference pose: the send divides no position, so the read multiplies none.
    references = [list(reference) for _, _, reference in SKELETON]
    references[NAMES.index("j_kosi")][7:10] = [1.2, 1.2, 1.2]
    grown = animation.parse_take(take_body(references=references, times=times, frames=frames,
                                           name="Scaled reference", key_scale=True))
    with temporary_scene_data():
        rig = build_armature(world=world)
        error = inverse_error(animation, grown, rig, True)
        require(error < 1e-5, f"with keyed scale but unscaled samples, a scaled reference bone moves no child (error {error:.2e})")

    with temporary_scene_data():
        rig = build_armature()
        result = animation.apply_take(take)
        metadata = rig.animation_data.action[animation.METADATA_PROPERTY]
        require(abs(metadata["duration"] - take.duration) < 1e-9 and metadata["frameStart"] == result["frameStart"]
                and metadata["frameEnd"] == result["frameEnd"],
                "a send records its duration and frame range on the action")


def read_request(names=NAMES, parents=PARENTS, rate=30.0, target="Skeleton", **changes):
    """A read request as the plugin writes it, for the suite's skeleton."""
    payload = {
        "schema": "instant-edit.animation-read-request",
        "version": 1,
        "pluginVersion": "1.2.4",
        "targetObject": target,
        "rate": rate,
        "clip": {"gamePath": "chara/human/c0101/animation/a0001/bt_common/emote/regression.pap", "clip": "cbem_regression"},
        "bones": [{"name": n, "parent": p, "reference": list(r)} for n, p, (_, _, r) in zip(names, parents, SKELETON)],
    }
    payload.update(changes)
    return json.dumps(payload).encode("utf-8")


def read_body(body):
    """A read reply's header and its (frames, bones, 10) samples."""
    require(body[:4] == b"XIEA" and struct.unpack_from("<I", body, 4)[0] == 1, "a read reply is an XIEA container")
    length = struct.unpack_from("<I", body, 8)[0]
    header = json.loads(body[12:12 + length])
    offset = 12 + length
    offset += (-offset) % 4
    samples = np.frombuffer(body, dtype="<f4", offset=offset).reshape(len(header["times"]), len(header["bones"]), 10)
    return header, samples


def read_error(header, samples, frames, names=None):
    """How far each read bone (or only ``names``) is from the take's frames, relative to its ancestor as
    the reply holds it."""
    worst = 0.0
    for frame, values in zip(frames, samples):
        models = havok_models(frame)
        for slot, bone in enumerate(header["bones"]):
            index, ancestor = bone["index"], bone["ancestor"]
            if names is not None and NAMES[index] not in names:
                continue
            if ancestor == PARENTS[index]:
                expected = split(frame[index])
            elif ancestor < 0:
                expected = models[index]
            else:
                expected = havok_relative(models[ancestor], models[index])
            actual = split(values[slot].tolist())
            worst = max(worst, (expected[0] - actual[0]).length, angle_between(expected[1], actual[1]),
                        (expected[2] - actual[2]).length)
    return worst


def refuses_read(reader, request, code, message):
    try:
        reader.read_motion(request)
    except reader.AnimationApplyError as error:
        require(error.code == code, f"{message} ({error.code})")
        return
    raise AssertionError(f"Expected refusal: {message}")


def run_read_cases(animation, reader):
    scene = bpy.context.scene
    scene.render.fps, scene.render.fps_base = 30, 1.0
    scene.frame_start = 1
    times, frames = moving_frames(31)
    take = animation.parse_take(take_body(times=times, frames=frames, name="Read back"))
    request = reader.parse_read_request(read_request())

    with temporary_scene_data():
        rig = build_armature()
        rig.pose.bones["j_asi_b_l"].rotation_mode = "YXZ"
        animation.apply_take(take)
        _summary, body = reader.read_motion(request)
        header, samples = read_body(body)
        error = read_error(header, samples, frames)
        require(header["schema"] == "instant-edit.animation-read" and header["kind"] == "blender"
                and header["evaluated"] == "keys" and len(header["times"]) == 31 and error < 1e-5,
                f"an unedited action reads back as the take, from its keys (error {error:.2e})")

        constraint = rig.pose.bones["j_asi_c_l"].constraints.new("COPY_LOCATION")
        constraint.influence = 0.0
        header, samples = read_body(reader.read_motion(request)[1])
        error = read_error(header, samples, frames)
        require(header["evaluated"] == "scene" and error < 1e-5, f"the scene path reads the same motion (error {error:.2e})")

        target = bpy.data.objects.new("Offset", None)
        scene.collection.objects.link(target)
        target.location = (0.1, 0.0, 0.0)
        constraint.target = target
        constraint.use_offset = True
        constraint.influence = 1.0
        header, samples = read_body(reader.read_motion(request)[1])
        bone = NAMES.index("j_asi_c_l")
        shifts = [havok_models(values.tolist())[bone][0] - havok_models(frame)[bone][0]
                  for frame, values in zip(frames, samples)]
        worst = max((shift - Vector((0.1, 0.0, 0.0))).length for shift in shifts)
        require(worst < 1e-4, f"a constraint's effect is read back (error {worst:.2e})")

    with temporary_scene_data():
        scene.render.fps = 24
        rig = build_armature()
        animation.apply_take(take)
        header, samples = read_body(reader.read_motion(request)[1])
        require(abs(header["duration"] - 1.0) < 1e-9 and len(header["times"]) == 31,
                "a 24 fps scene keeps the sent length")
        scene.render.fps = 30

    with temporary_scene_data():
        rig = build_armature()
        animation.apply_take(take)
        scene.render.fps_base = 1.001
        scene.frame_end = 30
        header, _samples = read_body(reader.read_motion(request)[1])
        # Blender keeps fps_base in single precision: 1.001 reads back as 1.00100005.
        expected = 29 / (30 / scene.render.fps_base)
        require(abs(header["duration"] - expected) < 1e-9 and len(header["times"]) == round(expected * 30) + 1,
                "the scene's real frame rate times the read")
        scene.render.fps_base = 1.0

    with temporary_scene_data():
        rig = build_armature()
        animation.apply_take(take)
        scene.frame_start, scene.frame_end = 5, 40
        header, samples = read_body(reader.read_motion(request)[1])
        first = read_error(header, samples[:1], frames[4:5])
        last = read_error(header, samples[-1:], frames[-1:])
        require(header["frameStart"] == 5 and len(header["times"]) == 36 and first < 1e-5 and last < 1e-5,
                f"the read starts at Start and holds the last key past the action (errors {first:.2e}, {last:.2e})")
        scene.frame_start, scene.frame_end = 1, 31

    with temporary_scene_data():
        rig = build_armature()
        animation.apply_take(take)
        rig.pose.bones["j_kosi"].constraints.new("COPY_ROTATION").influence = 0.0
        action = rig.animation_data.action
        bpy.ops.object.mode_set(mode="POSE")
        scene.frame_set(7, subframe=0.25)
        actions, objects = len(bpy.data.actions), len(bpy.data.objects)
        header, _samples = read_body(reader.read_motion(request)[1])
        state = (scene.frame_current, round(scene.frame_subframe, 6), rig.mode, rig.animation_data.action,
                 len(bpy.data.actions), len(bpy.data.objects))
        require(header["evaluated"] == "scene" and state == (7, 0.25, "POSE", action, actions, objects),
                "reading leaves Blender as it was")
        bpy.ops.object.mode_set(mode="OBJECT")

    with temporary_scene_data():
        # A control bone the game doesn't have, between the knee and the foot.
        rig = build_armature()
        bpy.ops.object.mode_set(mode="EDIT")
        bones = rig.data.edit_bones
        control = bones.new("ctrl_foot")
        control.head = bones["j_asi_c_l"].head
        control.tail = control.head + Vector((0.0, 0.05, 0.0))
        control.parent = bones["j_asi_b_l"]
        bones["j_asi_c_l"].parent = control
        bpy.ops.object.mode_set(mode="OBJECT")
        animation.apply_take(take)
        header, samples = read_body(reader.read_motion(request)[1])
        error = read_error(header, samples, frames)
        require(header["evaluated"] == "keys" and error < 1e-5,
                f"a control bone at rest between game bones is read from the keys (error {error:.2e})")
        pose_control = rig.pose.bones["ctrl_foot"]
        pose_control.rotation_quaternion = Quaternion(Vector((1.0, 0.0, 0.0)), math.radians(20))
        pose_control.keyframe_insert("rotation_quaternion", frame=1)
        header, samples = read_body(reader.read_motion(request)[1])
        moved = read_error(header, samples, frames, {"j_asi_c_l"})
        others = read_error(header, samples, frames, set(NAMES) - {"j_asi_c_l"})
        require(header["evaluated"] == "scene" and moved > math.radians(10) and others < 1e-5,
                f"an animated control bone between game bones is read from the scene (foot turned {math.degrees(moved):.1f} deg)")

    with temporary_scene_data():
        scene.render.fps = 24
        rig = build_armature()
        animation.apply_take(take)
        scene.render.fps = 30
        header, _samples = read_body(reader.read_motion(request)[1])
        require(abs(header["duration"] - (scene.frame_end - scene.frame_start) / 30) < 1e-9,
                "a scene frame rate changed after the send times the read as Blender now plays it")

    with temporary_scene_data():
        rig = build_armature()
        animation.apply_take(take)
        bob = next(curve for curve in _fcurves(rig.animation_data.action)
                   if curve.data_path == 'pose.bones["j_kosi"].location' and curve.array_index == 1)
        bob.mute = True
        scene.frame_set(1)
        from_keys = read_body(reader.read_motion(request)[1])
        rig.pose.bones["n_root"].constraints.new("COPY_ROTATION").influence = 0.0
        from_scene = read_body(reader.read_motion(request)[1])
        difference = float(np.abs(from_keys[1] - from_scene[1]).max())
        require(from_keys[0]["evaluated"] == "keys" and from_scene[0]["evaluated"] == "scene" and difference < 1e-5,
                f"a muted curve is left out, as Blender leaves it out (difference {difference:.2e})")

    with temporary_scene_data():
        # The chest hangs from the thigh in Blender, which the game skeleton doesn't have it under.
        build_armature(parents={"j_mune_l": "j_asi_a_l"})
        animation.apply_take(take)
        try:
            reader.read_motion(request)
        except reader.AnimationApplyError as error:
            require(error.code == "animation_hierarchy_mismatch"
                    and "j_mune_l" in error.cause and "j_asi_a_l" in error.cause,
                    f"a bone parented unlike the game skeleton is refused, naming both bones ({error.code})")
        else:
            raise AssertionError("a bone parented unlike the game skeleton was read")

    with temporary_scene_data():
        rig = build_armature()
        animation.apply_take(take)
        header, _samples = read_body(reader.read_motion(request)[1])
        require(header.get("scaleIgnored") is False, "a motion without scale reads back with nothing left out")
        hips = rig.pose.bones["j_kosi"]
        hips.scale = (1.2, 1.2, 1.2)
        hips.keyframe_insert("scale", frame=1)
        header, _samples = read_body(reader.read_motion(request)[1])
        require(header["keyedScale"] is False and header.get("scaleIgnored") is True,
                "a scale keyed onto a motion sent without scale is left out, and the reply says so")

    # The send and the read take an object turn under 15 degrees, and a scale within 2/3 to 1.5,
    # as part of the conversion; bigger ones they leave out. Both kinds read back the take.
    turn = Matrix.Rotation(math.radians(10), 4, "Z")
    for world, what in ((Matrix.Translation((2.0, -1.0, 0.5)), "moved"),
                        (turn, "turned 10 degrees"),
                        (Matrix.Translation((2.0, -1.0, 0.0)) @ Matrix.Rotation(math.radians(90), 4, "Z"),
                         "moved and turned 90 degrees"),
                        (Matrix.Scale(1.25, 4), "scaled 1.25"),
                        (Matrix.Scale(2.0, 4), "scaled 2"),
                        (Matrix.Translation((0.5, 0.3, 0.0)) @ turn @ Matrix.Scale(0.8, 4),
                         "moved, turned 10 degrees and scaled 0.8")):
        with temporary_scene_data():
            build_armature(world=world)
            animation.apply_take(take)
            header, samples = read_body(reader.read_motion(request)[1])
            error = read_error(header, samples, frames)
            require(header["evaluated"] == "keys" and error < 1e-5,
                    f"an armature object {what} reads back the take (error {error:.2e})")

    with temporary_scene_data():
        settings = scene.xiv_ie_settings
        shown, active = build_armature("Shown Character"), build_armature("Active Character")
        for rig in (shown, active):
            animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, target=rig.name)))
        bpy.context.view_layer.objects.active = active
        settings.pose_armature = shown
        try:
            unnamed = reader.parse_read_request(read_request(target=""))
            require(reader.read_motion(unnamed)[0]["armature"] == active.name,
                    "with two armatures a read without a name takes the active one, not the Pose section's")
        finally:
            settings.pose_armature = None

    with temporary_scene_data():
        rig = build_armature()
        rig.pose.bones["j_asi_b_l"].rotation_mode = "YXZ"
        animation.apply_take(take)
        rig.pose.bones["n_root"].constraints.new("COPY_ROTATION").influence = 0.0
        bpy.ops.object.mode_set(mode="POSE")
        scene.frame_set(4)
        # Pose changes the user hasn't keyed, on channels the action animates.
        hips, knee = rig.pose.bones["j_kosi"], rig.pose.bones["j_asi_b_l"]
        hips.location = Vector(hips.location) + Vector((0.05, -0.02, 0.01))
        hips.rotation_quaternion = Quaternion(Vector((0.0, 1.0, 0.0)), math.radians(15)) @ hips.rotation_quaternion
        knee.rotation_euler = Euler((0.3, -0.1, 0.2), "YXZ")
        tweaks = (tuple(hips.location), tuple(hips.rotation_quaternion), tuple(knee.rotation_euler))
        header, _samples = read_body(reader.read_motion(request)[1])
        after = (tuple(hips.location), tuple(hips.rotation_quaternion), tuple(knee.rotation_euler))
        drift = max(abs(a - b) for kept, now in zip(tweaks, after) for a, b in zip(kept, now))
        require(header["evaluated"] == "scene" and drift < 1e-6,
                f"reading from the scene keeps pose changes that aren't keyed (drift {drift:.2e})")
        bpy.ops.object.mode_set(mode="OBJECT")

    with temporary_scene_data():
        rig = build_armature()
        refuses_read(reader, request, "animation_none", "an armature without animation is refused")
        animation.apply_take(take)
        rig.data.pose_position = "REST"
        refuses_read(reader, request, "animation_rest_position", "an armature showing its rest position is refused")
        rig.data.pose_position = "POSE"
        bpy.ops.object.mode_set(mode="EDIT")
        refuses_read(reader, request, "animation_armature_edit_mode", "an armature in Edit Mode is refused")
        bpy.ops.object.mode_set(mode="OBJECT")
        others = reader.parse_read_request(read_request(names=[f"other_{n}" for n in NAMES]))
        refuses_read(reader, others, "animation_no_matching_bones", "a skeleton the armature has none of is refused")
        scene.frame_end = scene.frame_start
        refuses_read(reader, request, "animation_read_too_short", "a scene range without length is refused")
        scene.frame_end = 31

    rejects(reader.parse_read_request, b"{", "invalid_read_request", "a read request that is not JSON is refused")
    rejects(reader.parse_read_request, b"[]", "invalid_read_request", "a read request that is not an object is refused")
    rejects(reader.parse_read_request, read_request(schema="instant-edit.animation"), "unsupported_read_schema",
            "a read request with another schema is refused")
    rejects(reader.parse_read_request, read_request(rate=0), "invalid_read_rate", "a read rate of zero is refused")
    rejects(reader.parse_read_request, read_request(rate=10 ** 400), "invalid_read_rate",
            "a read rate too large for a float is refused, not raised")
    rejects(reader.parse_read_request, b"[" * 20000 + b"]" * 20000, "invalid_read_request",
            "a read request nested past the recursion limit is refused, not raised")
    rejects(reader.parse_read_request, read_request(parents=[-1, 0, 1, 2, 5, 4, 5]), "invalid_animation_hierarchy",
            "a read request listing a bone before its parent is refused")


def actions_request(target="Skeleton", game_path="chara/human/c0101/animation/a0001/bt_common/emote/regression.pap", **changes):
    """A request for the picker's actions as the plugin writes it."""
    payload = {
        "schema": "instant-edit.animation-actions-request",
        "version": 1,
        "pluginVersion": "1.2.4",
        "targetObject": target,
        "clip": {"gamePath": game_path},
    }
    payload.update(changes)
    return json.dumps(payload).encode("utf-8")


def run_picker_cases(animation, reader):
    """The plugin's picker: the actions the Pose panel lists for the read's armature, and a read of an
    action Blender doesn't show, which shows it over its own frames first."""
    scene = bpy.context.scene
    scene.render.fps, scene.render.fps_base = 30, 1.0
    scene.frame_start, scene.frame_end = 1, 31
    times, frames = moving_frames(31)
    short_times, short_frames = moving_frames(11, seed=5)
    clip = "chara/human/c0101/animation/a0001/bt_common/emote/regression.pap"
    listing = reader.parse_actions_request(actions_request())
    with temporary_scene_data():
        rig = build_armature()
        animation.apply_take(animation.parse_take(take_body(times=short_times, frames=short_frames, name="Short take")))
        animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, name="Long take")))
        long = rig.animation_data.action
        metadata = long[animation.METADATA_PROPERTY].to_dict()
        metadata["source"]["gamePath"] = clip
        long[animation.METADATA_PROPERTY] = metadata
        bpy.data.actions.new("Empty take").use_fake_user = True
        result = reader.list_actions(listing)
        rows = {row["name"]: row for row in result["actions"]}
        require(result["schema"] == "instant-edit.animation-actions" and result["armature"] == "Skeleton"
                and {"Short take", "Long take"} <= set(rows) and "Empty take" not in rows,
                "the picker lists the actions that key the armature's bones")
        require(rows["Long take"]["shown"] and not rows["Short take"]["shown"]
                and rows["Long take"]["fromClip"] and not rows["Short take"]["fromClip"],
                "the picker says which action Blender shows and which was sent from the clip")
        require(abs(rows["Long take"]["duration"] - 1.0) < 1e-9 and abs(rows["Short take"]["duration"] - 10 / 30) < 1e-9,
                "the picker gives each action the length a read of it takes")

        header, samples = read_body(reader.read_motion(reader.parse_read_request(read_request(action="Short take")))[1])
        error = read_error(header, samples, short_frames)
        require(header["action"] == "Short take" and len(header["times"]) == 11 and error < 1e-5
                and rig.animation_data.action.name == "Short take" and (scene.frame_start, scene.frame_end) == (1, 11),
                f"a picked action Blender doesn't show is shown over its own frames and read (error {error:.2e})")
        scene.frame_end = 21
        header, _samples = read_body(reader.read_motion(reader.parse_read_request(read_request(action="Short take")))[1])
        require(len(header["times"]) == 21 and scene.frame_end == 21,
                "the action Blender shows is read over the scene's range, as without a pick")
        refuses_read(reader, reader.parse_read_request(read_request(action="Gone take")), "animation_action_missing",
                     "a picked action Blender no longer has is refused")
        refuses_read(reader, reader.parse_read_request(read_request(action="Empty take")), "animation_action_other_armature",
                     "a picked action that keys none of the armature's bones is refused")
        require(rig.animation_data.action.name == "Short take", "a refused pick leaves the shown action")
        single = bpy.data.actions["Short take"].copy()
        single.name = "Single frame take"
        for curve in _fcurves(single):
            while len(curve.keyframe_points) > 1:
                curve.keyframe_points.remove(curve.keyframe_points[-1])
        single_metadata = single[animation.METADATA_PROPERTY].to_dict()
        single_metadata["frameStart"] = single_metadata["frameEnd"] = 1
        single_metadata.pop("duration", None)
        single[animation.METADATA_PROPERTY] = single_metadata
        refuses_read(reader, reader.parse_read_request(read_request(action="Single frame take")), "animation_read_too_short",
                     "a picked action one frame long is refused")
        require(rig.animation_data.action.name == "Short take" and (scene.frame_start, scene.frame_end) == (1, 21),
                "a pick refused after it was shown puts the action and the scene's range back")

        # The user makes the clip longer in Blender; its constant channels keep their one key.
        for curve in _fcurves(long):
            if len(curve.keyframe_points) > 1:
                curve.keyframe_points.insert(46, curve.keyframe_points[-1].co.y)
        rows = {row["name"]: row for row in reader.list_actions(listing)["actions"]}
        header, _samples = read_body(reader.read_motion(reader.parse_read_request(read_request(action="Long take")))[1])
        require(abs(rows["Long take"]["duration"] - 1.5) < 1e-9 and len(header["times"]) == 46 and scene.frame_end == 46,
                "a sent action made longer in Blender is listed and read to its last key")

        rig.animation_data.action = None
        bone = rig.pose.bones["j_kosi"]
        bone.location, bone.scale = (0.1, 0.2, 0.3), (1.5, 1.5, 1.5)
        refuses_read(reader, reader.parse_read_request(read_request(action="Single frame take")), "animation_read_too_short",
                     "a one-frame pick is refused on an armature without an action too")
        require(rig.animation_data.action is None and (bone.location - Vector((0.1, 0.2, 0.3))).length < 1e-6
                and (bone.scale - Vector((1.5, 1.5, 1.5))).length < 1e-6,
                "a refused pick puts a pose set by hand back")


def run_left_over_cases(animation):
    """Swapping the armature's action leaves nothing of the last one on bones the new one doesn't key."""
    pose = importlib.import_module(f"{PACKAGE}.pose")
    scene = bpy.context.scene
    scene.render.fps, scene.render.fps_base = 30, 1.0
    scene.frame_start, scene.frame_end = 1, 31
    times, frames = moving_frames(31)
    scaled = [[values[:7] + [1.3, 1.3, 1.3] for values in frame] for frame in frames]
    # The first four bones, of which one stays the user's.
    whole = {"times": times, "frames": [frame[:4] for frame in scaled], "names": NAMES[:4], "parents": PARENTS[:4],
             "references": [reference for _, _, reference in SKELETON[:4]]}
    part = {"times": times, "frames": [frame[:2] for frame in frames], "names": NAMES[:2], "parents": PARENTS[:2],
            "references": [reference for _, _, reference in SKELETON[:2]]}

    def at_rest(bone) -> bool:
        return bone.matrix_basis == Matrix.Identity(4)

    with temporary_scene_data():
        rig = build_armature()
        bones = rig.pose.bones
        by_hand = Vector((0.0, 0.1, 0.0))
        bones["j_asi_a_l"].location = by_hand
        scene.frame_set(16)
        animation.apply_take(animation.parse_take(take_body(name="Whole take", key_scale=True, **whole)))
        first = rig.animation_data.action
        require(not at_rest(bones["j_sebo_a"]) and not at_rest(bones["j_mune_l"]) and bones["j_kosi"].scale.x > 1.1,
                "the first take poses and scales its bones")
        animation.apply_take(animation.parse_take(take_body(name="Part take", **part)))
        second = rig.animation_data.action
        require(at_rest(bones["j_sebo_a"]) and at_rest(bones["j_mune_l"]),
                "a take puts bones only the last animation keyed back to rest")
        require((bones["j_kosi"].scale - Vector((1, 1, 1))).length < 1e-6 and not at_rest(bones["j_kosi"]),
                "a take without scale takes the last one's scale off the bones it keys")
        require((bones["j_asi_a_l"].location - by_hand).length < 1e-6, "a bone neither keys keeps the pose set by hand")

        pose.show_action(bpy.context, rig, first)
        scene.frame_set(16)
        posed = bones["j_sebo_a"].matrix_basis.copy()
        pose.show_action(bpy.context, rig, second)
        bpy.context.view_layer.update()
        require(posed != Matrix.Identity(4) and at_rest(bones["j_sebo_a"]) and (bones["j_kosi"].scale.x - 1.0) < 1e-6
                and (bones["j_asi_a_l"].location - by_hand).length < 1e-6,
                "showing another action does the same")
        pose.show_action(bpy.context, rig, first)
        scene.frame_set(16)
        pose.show_action(bpy.context, rig, None)
        bpy.context.view_layer.update()
        require(not at_rest(bones["j_sebo_a"]), "taking the action off keeps the pose")


def run_failure_cases(animation):
    times, frames = moving_frames(3)
    take = animation.parse_take(take_body(times=times, frames=frames, name="Interrupted take"))
    with temporary_scene_data():
        rig = build_armature()
        before = bpy.data.actions.new("Previous action")
        rig.animation_data_create()
        rig.animation_data.action = before
        original = animation._key
        calls = []

        def failing(*args, **kwargs):
            calls.append(args[2])
            if len(calls) > 3:
                raise RuntimeError("forced keying failure")
            return original(*args, **kwargs)

        with patch.object(animation, "_key", failing):
            try:
                animation.apply_take(take)
            except RuntimeError:
                pass
            else:
                raise AssertionError("the forced keying failure did not surface")
        require(rig.animation_data.action == before and "Interrupted take" not in bpy.data.actions,
                "an animation that fails part-way leaves the armature's previous action in place")
        rig.animation_data_clear()
        with patch.object(animation, "_key", failing):
            try:
                animation.apply_take(take)
            except RuntimeError:
                pass
        require(rig.animation_data is None, "an armature that had no animation data gets none from a failed animation")
        bpy.data.actions.remove(before)

    with temporary_scene_data():
        # In NLA tweak mode the armature's action cannot be replaced; the take must be refused before
        # it creates an action that nothing could ever be keyed into or removed again.
        rig = build_armature()
        animation_data = rig.animation_data_create()
        tweaked = bpy.data.actions.new("Tweaked action")
        animation_data.action = tweaked
        curve = tweaked.fcurve_ensure_for_datablock(rig, f'pose.bones["{NAMES[0]}"].location', index=0)
        curve.keyframe_points.insert(1, 1.0)
        animation_data.nla_tracks.new().strips.new("Strip", 1, tweaked)
        animation_data.action = None
        animation_data.use_tweak_mode = True
        require(animation_data.use_tweak_mode, "the fixture's armature is in NLA tweak mode")
        actions_before = sorted(action.name for action in bpy.data.actions)
        try:
            animation.apply_take(take)
        except animation.AnimationApplyError as error:
            require(error.code == "animation_target_tweak_mode" and "NLA" in error.remedy,
                    "an armature in NLA tweak mode is refused with a message that says how to leave it")
        else:
            raise AssertionError("a take was applied to an armature in NLA tweak mode")
        require(sorted(action.name for action in bpy.data.actions) == actions_before,
                "the refused take leaves no action behind")
        animation_data.use_tweak_mode = False


def run_target_cases(animation):
    times, frames = moving_frames(3)
    with temporary_scene_data():
        first = build_armature("Body Rig")
        second = build_armature("Other Rig")
        bpy.context.view_layer.objects.active = second
        result = animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, target="Missing")))
        require(result["armature"] == "Other Rig", "without the named object the active armature is used")
        bpy.context.view_layer.objects.active = None
        try:
            animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, target="Missing")))
        except animation.AnimationApplyError as error:
            require(error.code == "animation_target_missing", "several armatures and none named or active is refused")
        else:
            raise AssertionError("an ambiguous target was accepted")
        mesh = bpy.data.objects.new("Skeleton", bpy.data.meshes.new("Not a rig"))
        bpy.context.scene.collection.objects.link(mesh)
        try:
            animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, target="Skeleton")))
        except animation.AnimationApplyError as error:
            require(error.code == "animation_target_not_armature", "a named object that is not an armature is refused")
        else:
            raise AssertionError("a mesh target was accepted")
        bpy.data.objects.remove(mesh)
        bpy.data.objects.remove(first)
        result = animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, target="")))
        require(result["armature"] == "Other Rig", "the scene's only armature is used when none is named")
        unrelated = build_armature("Unrelated", bones=["n_root"])
        unrelated.data.bones["n_root"].name = "root"
        try:
            animation.apply_take(animation.parse_take(take_body(times=times, frames=frames, target="Unrelated")))
        except animation.AnimationApplyError as error:
            require(error.code == "animation_no_matching_bones", "an armature without any of the take's bones is refused")
        else:
            raise AssertionError("an armature without matching bones was accepted")


def run_endpoint_cases(server):
    from http.server import ThreadingHTTPServer

    status = server._status_payload()
    require(server.ANIMATION_IMPORT_CAPABILITY in status["capabilities"], "the add-on advertises animation import")
    times, frames = moving_frames(5)
    with temporary_scene_data():
        build_armature()
        listener = ThreadingHTTPServer(("127.0.0.1", 0), server._ImportHandler)
        thread = threading.Thread(target=listener.serve_forever, daemon=True)
        thread.start()
        try:
            def post(body):
                outcome = {}

                def send():
                    request = urllib.request.Request(
                        f"http://127.0.0.1:{listener.server_address[1]}/animation", data=body, method="POST",
                        headers={"Content-Type": "application/octet-stream"})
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

            done = post(take_body(times=times, frames=frames, name="Endpoint take"))
            require(done.get("status") == 200 and done["body"]["applied"] and done["body"]["action"] == "Endpoint take"
                    and done["body"]["matchedBones"] == len(NAMES),
                    "the endpoint keys a take on Blender's main thread and reports the result")
            bad = post(b"XIEA" + struct.pack("<II", 1, 1000) + b"{}")
            require(bad.get("status") == 400 and bad["body"]["code"] == "invalid_animation_header"
                    and bad["body"]["operation"] == "animation_import",
                    "a malformed take is refused with a structured failure")
            missing = post(take_body(times=times, frames=frames, target="Missing", names=["a", "b", "c", "d", "e", "f", "g"]))
            require(missing.get("status") == 422 and missing["body"]["code"] == "animation_no_matching_bones"
                    and missing["body"]["stage"] == "animation_processing",
                    "a take the scene cannot use reports why from the main thread")

            def post_read(body, content_type="application/json", path="/animation/read"):
                outcome = {}

                def send():
                    request = urllib.request.Request(
                        f"http://127.0.0.1:{listener.server_address[1]}{path}", data=body, method="POST",
                        headers={"Content-Type": content_type})
                    try:
                        with urllib.request.urlopen(request, timeout=30) as response:
                            outcome["status"], outcome["type"] = response.status, response.headers.get_content_type()
                            outcome["body"] = response.read()
                    except urllib.error.HTTPError as error:
                        outcome["status"], outcome["type"] = error.code, error.headers.get_content_type()
                        outcome["body"] = error.read()

                sender = threading.Thread(target=send, daemon=True)
                sender.start()
                deadline = time.monotonic() + 30
                while sender.is_alive() and time.monotonic() < deadline:
                    server.process_animation_queue()
                    time.sleep(0.01)
                sender.join(1)
                return outcome

            require(server.ANIMATION_READ_CAPABILITY in status["capabilities"], "the add-on advertises animation reads")
            read = post_read(read_request())
            header, _samples = read_body(read.get("body", b""))
            require(read.get("status") == 200 and read["type"] == "application/octet-stream" and header["action"] == "Endpoint take",
                    "the endpoint reads the motion on Blender's main thread and returns it")
            unmatched = post_read(read_request(names=[f"other_{n}" for n in NAMES]))
            failure = json.loads(unmatched.get("body", b"{}"))
            require(unmatched.get("status") == 422 and failure["code"] == "animation_no_matching_bones"
                    and failure["operation"] == "animation_read" and failure["stage"] == "animation_processing",
                    "a read the scene cannot answer reports why from the main thread")
            bad = post_read(b"{")
            require(bad.get("status") == 400 and json.loads(bad["body"])["code"] == "invalid_read_request",
                    "a malformed read request is refused with a structured failure")
            wrong = post_read(read_request(), content_type="application/octet-stream")
            require(wrong.get("status") == 415, "a read request must be JSON")
            require(server.ANIMATION_ACTIONS_CAPABILITY in status["capabilities"], "the add-on advertises the picker's list")
            listed = post_read(actions_request(), path="/animation/actions")
            shown = [row["name"] for row in json.loads(listed.get("body", b"{}")).get("actions", []) if row["shown"]]
            require(listed.get("status") == 200 and listed["type"] == "application/json" and shown == ["Endpoint take"],
                    "the endpoint lists the armature's actions on Blender's main thread")
            bad = post_read(b"{", path="/animation/actions")
            require(bad.get("status") == 400 and json.loads(bad["body"])["operation"] == "animation_actions",
                    "a malformed list request is refused with a structured failure")
            import http.client
            connection = http.client.HTTPConnection("127.0.0.1", listener.server_address[1], timeout=30)
            connection.putrequest("POST", "/animation/read")
            connection.putheader("Content-Type", "application/json")
            connection.putheader("Content-Length", str(4 * 1024 * 1024 + 1))
            connection.endheaders()
            response = connection.getresponse()
            too_large = json.loads(response.read())
            connection.close()
            require(response.status == 413 and too_large["code"] == "request_body_too_large",
                    "a read request over 4 MiB is refused before it is read")
        finally:
            listener.shutdown()
            listener.server_close()


def _fcurves(action):
    if hasattr(action, "fcurves"):
        return list(action.fcurves)
    return [curve for layer in action.layers for strip in layer.strips
            for bag in strip.channelbags for curve in bag.fcurves]


if __name__ == "__main__":
    with addon_session(PACKAGE):
        animation_module = importlib.import_module(f"{PACKAGE}.instant_edit.animation")
        server_module = importlib.import_module(f"{PACKAGE}.instant_edit.server")
        run_parse_cases(animation_module)
        run_conversion_cases(animation_module)
        run_scale_cases(animation_module)
        run_inverse_cases(animation_module)
        run_read_cases(animation_module, importlib.import_module(f"{PACKAGE}.instant_edit.animation_read"))
        run_picker_cases(animation_module, importlib.import_module(f"{PACKAGE}.instant_edit.animation_read"))
        run_left_over_cases(animation_module)
        run_failure_cases(animation_module)
        run_target_cases(animation_module)
        run_endpoint_cases(server_module)
    print(f"Animation regression passed on Blender {bpy.app.version_string}")
