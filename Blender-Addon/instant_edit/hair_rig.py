"""Custom hair skeletons: a hair rig in Blender that Quick Export sends as the model's own skeleton.

A rig is an armature whose ``xiv_hair_rig`` custom property says which race it is for and how its
bones form chains, as JSON: {"race": "c0801", "chains": [{"kind": "back", "bones": [...]}]}. Its
``j_ex_hair_`` bones are the custom skeleton; any other bone (j_kao and the body) is the game's own.
The hair meshes are weighted to those bones and deformed by the armature through an Armature
modifier. Quick Export sends the bones in the game's Y-up model space as ``hairSkeleton``, and the
plugin builds the skeleton file and points the hair's EST entry at it. Each bone is turned so its
game X axis runs from head to tail, as the vanilla hair bones point. When the plugin later sends that
hair again, its skeleton carries the rig (read back from the hair's physics file), and the armature
built for it becomes the rig again (`rig_bone_rests`, `write_rig`).
"""

import json
import re

from mathutils import Matrix
import numpy as np

from ..materials import _EST_RACE_PATTERN, group_mesh_objects
from ..mesh.objects import armature_for_object
from .animation import GAME_TO_BLENDER

RIG_PROPERTY = "xiv_hair_rig"
BONE_PREFIX = "j_ex_hair_"
# The plugin's checks (HairSkeletonRequest.Validate), repeated here to name what fails.
CHAIN_KINDS = ("bangs", "side", "back", "ponytail", "bun")
MAX_RIG_BONES = 64
_BONE_NAME = re.compile(r"j_ex_hair_[0-9]{2}_[a-z]")
# The vanilla hair skeleton's bones. A rig points the EST entry at its own skeleton, so they don't load.
_VANILLA_HAIR_BONE = re.compile(r"j_ex_h[0-9]{4}_")
# A mesh's bone table holds at most 64 bones.
MAX_MESH_BONES = 64
_SCALE_TOLERANCE = 1e-4
# A chain's tip must be this far from its last bone, and each chain bone from the one before, in metres.
_MIN_CHAIN_TIP = 0.001
_BLENDER_TO_GAME = Matrix(GAME_TO_BLENDER.tolist()).inverted()
# How far a chain's hair reaches past it toward the body (`_chain_reach`): the kinds whose physics collides with the body,
# the least weight a vertex has on the chain to be its hair, how far beside the chain it may lie (metres; farther out it
# lies round the body's curve), and the share of the hair within the reach (single hairs beyond it don't count).
_REACHING_KINDS = ("side", "back", "ponytail")
_REACH_WEIGHT = 0.3
_REACH_BESIDE = 0.03
_REACH_SHARE = 0.95
# The game's hair bones point along X, Blender's along Y: this turn makes the bone's Y its X.
_ALONG_X = Matrix(((0.0, -1.0, 0.0, 0.0), (1.0, 0.0, 0.0, 0.0), (0.0, 0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)))


def _listed(names) -> str:
    names = sorted(names)
    return f"{', '.join(names[:3])}{'…' if len(names) > 3 else ''}"


def _weighted_groups(obj, wanted) -> set[str]:
    """The names of ``obj``'s vertex groups that ``wanted`` accepts and that weight some vertex."""
    candidates = {group.index: group.name for group in obj.vertex_groups if wanted(group.name)}
    found = set()
    if not candidates:
        return found
    for vertex in obj.data.vertices:
        for element in vertex.groups:
            if element.weight > 0.0 and element.group in candidates:
                found.add(candidates[element.group])
        if len(found) == len(candidates):
            break
    return found


def _rig_armatures(objects, fallback=None) -> list:
    """The armatures of the meshes' Armature modifiers that carry RIG_PROPERTY, in name order.
    ``fallback`` stands for the armature of meshes without one."""
    found = {}
    for obj in objects:
        if getattr(obj, "type", None) != "MESH":
            continue
        for modifier in obj.modifiers:
            armature = getattr(modifier, "object", None) if modifier.type == "ARMATURE" else None
            if armature is not None and RIG_PROPERTY in armature:
                found[armature.name] = armature
        if fallback is not None and RIG_PROPERTY in fallback and armature_for_object(obj) is None:
            found[fallback.name] = fallback
    return [found[name] for name in sorted(found)]


def _weighted_bone_count(objects) -> int:
    """How many distinct vertex groups weight some vertex of ``objects``."""
    if len({group.name for obj in objects for group in obj.vertex_groups}) <= MAX_MESH_BONES:
        # Within the limit even counting unweighted groups, so skip the vertex scan.
        return 0
    names = set()
    for obj in objects:
        groups = {group.index: group.name for group in obj.vertex_groups}
        for vertex in obj.data.vertices:
            for element in vertex.groups:
                if element.weight > 0.0 and element.group in groups:
                    names.add(groups[element.group])
    return len(names)


def _rig_matrix(armature, reset_scaling: bool) -> tuple[Matrix | None, str]:
    """The armature's world matrix as the mesh export sees it, or None with the problem.

    Reset Armature Scaling exports at scale 1, so the armature's own scale is divided out.
    """
    scale = tuple(armature.scale)
    basis = armature.matrix_world.to_3x3()
    sizes = [abs(value) for value in basis.to_scale()]
    if (min(scale) <= 0.0 or basis.determinant() <= 0.0
            or max(scale) - min(scale) > _SCALE_TOLERANCE * max(scale)
            or max(sizes) - min(sizes) > _SCALE_TOLERANCE * max(sizes)):
        return None, (
            f"Hair rig {armature.name} has a negative or non-uniform scale ({', '.join(f'{value:g}' for value in scale)}). "
            "Set the same positive scale on all axes."
        )
    matrix = armature.matrix_world.copy()
    if reset_scaling:
        matrix = matrix @ Matrix.Diagonal((*(1.0 / value for value in scale), 1.0))
    return matrix, ""


def _rig_bones(armature, matrix) -> list[dict]:
    """The armature's BONE_PREFIX bones, parents first, in the game's model space."""
    ordered = []
    pending = [bone for bone in armature.data.bones if bone.parent is None]
    pending.reverse()
    while pending:
        bone = pending.pop()
        ordered.append(bone)
        pending.extend(reversed(bone.children))
    bones = []
    for bone in ordered:
        if not bone.name.startswith(BONE_PREFIX):
            continue
        parent = bone.parent.name if bone.parent is not None else ""
        translation, rotation, _scale = (_BLENDER_TO_GAME @ matrix @ bone.matrix_local @ _ALONG_X).decompose()
        rotation.normalize()
        bones.append({
            "name": bone.name,
            "parent": parent if parent.startswith(BONE_PREFIX) else "j_kao",
            "model": [*translation, rotation.x, rotation.y, rotation.z, rotation.w, 1.0, 1.0, 1.0],
        })
    return bones


def _hair_weights(obj, names) -> tuple[np.ndarray, np.ndarray]:
    """``obj``'s vertices weighted to the groups ``names``: (their indices, each one's weight on each of them)."""
    column = {group.index: names[group.name] for group in obj.vertex_groups if group.name in names}
    rows, columns, weights = [], [], []
    if column:
        for vertex in obj.data.vertices:
            for element in vertex.groups:
                if element.weight > 0.0 and element.group in column:
                    rows.append(vertex.index)
                    columns.append(column[element.group])
                    weights.append(element.weight)
    index, row = np.unique(np.array(rows, dtype=np.int64), return_inverse=True)
    result = np.zeros((len(index), len(names)))
    result[row, columns] = weights
    return index, result


def _chain_reach(points, line, axis) -> list[float]:
    """How far the hair ``points`` ((n, 3)) of a chain reaches past it toward the head's vertical axis through ``axis``, at
    each point of its ``line`` ((m, 3), its bones' heads, then its tip), Z up: 0 where the hair all lies on its outer
    side. Each point counts at the nearer end of the bone it lies beside, measured from the bone, so a chain's slope
    isn't taken for its hair's thickness."""
    result = np.zeros(len(line))
    start, span = line[:-1], np.diff(line, axis=0)
    size = np.maximum((span * span).sum(axis=1), 1e-12)
    along = np.clip(((points[:, None] - start) * span).sum(axis=2) / size, 0.0, 1.0)
    away = np.linalg.norm(points[:, None] - start - along[:, :, None] * span, axis=2)
    bone = away.argmin(axis=1)
    along = along[np.arange(len(points)), bone]
    on = start[bone] + along[:, None] * span[bone]
    inward = (axis - on) * (1.0, 1.0, 0.0)
    inward /= np.maximum(np.linalg.norm(inward, axis=1), 1e-9)[:, None]
    off = points - on
    reach = (off * inward).sum(axis=1)
    beside = np.linalg.norm(off - reach[:, None] * inward, axis=1) <= _REACH_BESIDE
    node = bone + (along > 0.5)
    for k in range(len(line)):
        mine = reach[beside & (node == k)]
        if len(mine):
            result[k] = max(float(np.quantile(mine, _REACH_SHARE)), 0.0)
    return result.tolist()


def _reaches(chains, armature, matrix, objects) -> list[dict]:
    """``chains`` with each one's "reach" (`_chain_reach`, metres), measured on the weighted hair of ``objects`` at rest.
    The physics makes a node as big as that where there is room, so the hair stays out of the body and not just the
    bone inside it. A chain whose kind collides with nothing, or without hair of its own, gets none. Modifiers other than
    the armature's aren't applied first: hair they add counts for nothing here."""
    bones = armature.data.bones
    measured = [chain for chain in chains if chain["kind"] in _REACHING_KINDS]
    names = {name: k for k, name in enumerate(name for chain in measured for name in chain["bones"])}
    if not names or "j_kao" not in bones:
        return chains
    to_armature = armature.matrix_world.inverted_safe()
    points, weights = [], []
    for obj in objects:
        index, weight = _hair_weights(obj, names)
        if not len(index):
            continue
        co = np.empty(len(obj.data.vertices) * 3)
        obj.data.vertices.foreach_get("co", co)
        place = np.array(to_armature @ obj.matrix_world)
        points.append(co.reshape(-1, 3)[index] @ place[:3, :3].T + place[:3, 3])
        weights.append(weight)
    if not points:
        return chains
    # The armature's own space, then its (uniform) scale and turn: Z is up there as in the world.
    turn = np.array(matrix)
    points = np.vstack(points) @ turn[:3, :3].T
    weights = np.vstack(weights)
    axis = turn[:3, :3] @ np.array(bones["j_kao"].head_local)
    result = []
    for chain in chains:
        columns = [names[name] for name in chain["bones"]] if chain["kind"] in _REACHING_KINDS else []
        mine = weights[:, columns].sum(axis=1) >= _REACH_WEIGHT if columns else np.zeros(0, dtype=bool)
        if mine.any():
            line = np.array([bones[name].head_local for name in chain["bones"]] + [bones[chain["bones"][-1]].tail_local])
            chain = {**chain, "reach": _chain_reach(points[mine], line @ turn[:3, :3].T, axis)}
        result.append(chain)
    return result


def _game_point(matrix, point) -> list[float]:
    """An armature-space point in the game's model space."""
    return list(_BLENDER_TO_GAME @ matrix @ point)


def _chains_issue(chains, armature, matrix) -> str:
    """Why the rig's chains break the plugin's rules, or ""."""
    armature_name = armature.name
    bone_names = {bone.name for bone in armature.data.bones if bone.name.startswith(BONE_PREFIX)}
    if not isinstance(chains, list):
        return f"The hair rig chains on {armature_name} must be a list."
    chained = set()
    for chain in chains:
        kind = chain.get("kind") if isinstance(chain, dict) else None
        members = chain.get("bones") if isinstance(chain, dict) else None
        if not isinstance(kind, str) or kind not in CHAIN_KINDS:
            return (
                f"The hair rig on {armature_name} has an invalid chain type "
                f"{kind!r}. Use one of: {', '.join(CHAIN_KINDS)}."
            )
        if not isinstance(members, list) or not members:
            return f"The hair rig's {kind} chain on {armature_name} has no bones."
        for name in members:
            if not isinstance(name, str) or name not in bone_names:
                return f"The {kind} chain references {name!r}, which is not a {BONE_PREFIX} bone on {armature_name}."
            if name in chained:
                return f"{name} is in more than one hair rig chain on {armature_name}."
            chained.add(name)
        for previous, name in zip(members, members[1:]):
            parent = armature.data.bones[name].parent
            if parent is None or parent.name != previous:
                return (
                    f"{name} follows {previous} in the {kind} chain on {armature_name}, but its parent "
                    f"is {parent.name if parent is not None else 'none'}. List chain bones from the "
                    "root down."
                )
        last = armature.data.bones[members[-1]]
        head = _game_point(matrix, last.head_local)
        tip = _game_point(matrix, last.tail_local)
        if sum((a - b) ** 2 for a, b in zip(head, tip)) < _MIN_CHAIN_TIP ** 2:
            return f"The hair rig's {kind} chain on {armature_name} ends at {last.name}, which has zero length."
        # An unconnected child can start at its parent's head; the plugin needs a direction between them.
        for previous, name in zip(members, members[1:]):
            start = _game_point(matrix, armature.data.bones[previous].head_local)
            end = _game_point(matrix, armature.data.bones[name].head_local)
            if sum((a - b) ** 2 for a, b in zip(start, end)) < _MIN_CHAIN_TIP ** 2:
                return (
                    f"{name} overlaps {previous} in the {kind} chain on {armature_name}. Move it at "
                    "least 1 mm away."
                )
    return ""


def rig_bone_rests(skeleton, rests) -> dict:
    """{bone: (rest, length)} for the BONE_PREFIX bones of a game skeleton with a hair rig, whose ``rests``
    (armature space) are the game's bind pose: each turned so its Y axis is the game bone's X, which
    `_rig_bones` turns back, and as long as the way to the next bone of its chain, or to the chain's tip
    for its last bone (`hair_skeleton_payload` reads the tip off its tail). A bone in no chain reaches its
    first rig child, else keeps the skeleton's bone length."""
    from .skeleton import BONE_LENGTH

    turn = np.array([list(row) for row in _ALONG_X], dtype=np.float64).T
    ends = {}
    for chain in skeleton.hair_rig["chains"]:
        bones = chain["bones"]
        for bone, after in zip(bones, bones[1:]):
            ends[bone] = rests[after][:3, 3]
        ends[bones[-1]] = (GAME_TO_BLENDER @ np.array([*chain["tip"], 1.0]))[:3]
    children = {}
    for name, parent in zip(skeleton.bones, skeleton.parents):
        if parent >= 0 and name.startswith(BONE_PREFIX):
            children.setdefault(skeleton.bones[parent], name)
    result = {}
    for name in skeleton.bones:
        if not name.startswith(BONE_PREFIX):
            continue
        rest = rests[name]
        end = ends.get(name)
        if end is None and name in children:
            end = rests[children[name]][:3, 3]
        length = float(np.linalg.norm(end - rest[:3, 3])) if end is not None else 0.0
        result[name] = (rest @ turn, length if length > 1e-6 else BONE_LENGTH)
    return result


def write_rig(armature, rig: dict) -> None:
    """Give ``armature`` the hair rig of a game skeleton (`skeleton.GameSkeleton.hair_rig`) as RIG_PROPERTY."""
    armature[RIG_PROPERTY] = json.dumps({"race": rig["race"], "chains": [
        {"kind": chain["kind"], "bones": list(chain["bones"])} for chain in rig["chains"]]})


def weighted_hair_bones(objects) -> list[str]:
    """The BONE_PREFIX vertex groups that weight some vertex of the meshes among ``objects``, sorted."""
    meshes = [obj for obj in objects if getattr(obj, "type", None) == "MESH"]
    return sorted(set().union(*(_weighted_groups(obj, lambda name: name.startswith(BONE_PREFIX)) for obj in meshes)))


def with_keep_flags(rig: dict, objects, build_skeleton: bool, build_physics: bool) -> dict:
    """``rig`` as Quick Export sends it with the panel's hair boxes: unchanged when both are ticked; with the
    skeleton box off the plugin keeps the mod's skeleton (and its physics) if the weighted bones fit it; with
    only the physics box off it rebuilds the skeleton and keeps the mod's physics."""
    if not build_skeleton:
        return {**rig, "keepSkeleton": True, "weightedBones": weighted_hair_bones(objects)}
    if not build_physics:
        return {**rig, "keepPhysics": True}
    return rig


def hair_skeleton_payload(objects, reset_scaling: bool = False, fallback=None,
                          reach: bool = False) -> tuple[dict | None, str]:
    """Return the hairSkeleton Quick Export sends for the meshes' hair rig, and any problem.

    ``(None, "")`` means the meshes use no rig: no mesh is weighted to a ``j_ex_hair_`` vertex group,
    whatever their armature carries. ``None`` comes with a message naming the bone or mesh when the
    rig can't be sent as it is. ``reset_scaling`` is the Reset Armature Scaling setting, ``fallback``
    the armature the export will give meshes without one (mesh/export.py export_armature). An export that
    sends the rig asks for its chains' ``reach`` too (`_reaches`); a check of the scene leaves it out.
    """
    meshes = [obj for obj in objects if getattr(obj, "type", None) == "MESH"]
    weighted_hair = {obj: _weighted_groups(obj, lambda name: name.startswith(BONE_PREFIX)) for obj in meshes}
    hair_groups = set().union(*weighted_hair.values())
    if not hair_groups:
        return None, ""
    armatures = _rig_armatures([obj for obj, groups in weighted_hair.items() if groups], fallback)
    if not armatures:
        return None, (
            f"Meshes are weighted to hair bones ({_listed(hair_groups)}), but none of their armatures "
            f"have a hair rig ({RIG_PROPERTY})."
        )
    if len(armatures) > 1:
        return None, (
            f"The meshes use more than one hair rig ({_listed(armature.name for armature in armatures)}). "
            "Use one hair rig for all of them."
        )
    armature = armatures[0]
    try:
        rig = json.loads(armature[RIG_PROPERTY])
    except (TypeError, ValueError):
        rig = None
    if not isinstance(rig, dict):
        return None, f"The hair rig ({RIG_PROPERTY}) on {armature.name} is not valid JSON."
    misnamed = [
        bone.name for bone in armature.data.bones
        if bone.name.startswith(BONE_PREFIX) and not _BONE_NAME.fullmatch(bone.name)
    ]
    if misnamed:
        return None, (
            f"{armature.name} has invalid hair bone names: {_listed(misnamed)}. Name them j_ex_hair_ with "
            "two digits, an underscore and one lowercase letter (j_ex_hair_01_a)."
        )
    race = rig.get("race")
    if not isinstance(race, str) or not _EST_RACE_PATTERN.fullmatch(race):
        return None, f"The hair rig on {armature.name} uses invalid race {race!r}. Use a player race code such as c0801."
    matrix, scale_issue = _rig_matrix(armature, reset_scaling)
    if scale_issue:
        return None, scale_issue
    bones = _rig_bones(armature, matrix)
    if not 1 <= len(bones) <= MAX_RIG_BONES:
        return None, (
            f"{armature.name} has {len(bones)} {BONE_PREFIX} bones; a hair skeleton supports 1 to {MAX_RIG_BONES}."
        )
    chains = rig.get("chains")
    chains = [] if chains is None else chains
    chains_issue = _chains_issue(chains, armature, matrix)
    if chains_issue:
        return None, chains_issue
    chains = [
        {**chain, "tip": _game_point(matrix, armature.data.bones[chain["bones"][-1]].tail_local)}
        for chain in chains
    ]
    missing = hair_groups - {bone.name for bone in armature.data.bones}
    if missing:
        return None, f"{armature.name} is missing bones for hair vertex groups: {_listed(missing)}."
    for obj in sorted(meshes, key=lambda mesh: mesh.name):
        vanilla = _weighted_groups(obj, _VANILLA_HAIR_BONE.match)
        if vanilla:
            return None, (
                f"{obj.name} is weighted to the hair skeleton's own bones ({_listed(vanilla)}), which don't "
                "load with a hair rig. Move those weights to the rig's bones."
            )
    for group in group_mesh_objects(meshes):
        weighted = _weighted_bone_count(group.objects)
        if weighted > MAX_MESH_BONES:
            return None, (
                f"Mesh {group.mesh_index} is weighted to {weighted} bones; "
                f"a mesh can use at most {MAX_MESH_BONES}."
            )
    if reach:
        chains = _reaches(chains, armature, matrix, meshes)
    return {"race": race, "bones": bones, "chains": chains}, ""
