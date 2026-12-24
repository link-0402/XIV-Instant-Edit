"""FFXIV material-path helpers shared by the panel and export operators."""

from __future__ import annotations

from collections import defaultdict
from dataclasses import dataclass
from itertools import count
import re
import uuid

import bpy
from bpy.app.handlers import persistent

from .io.model.exp.validators import clean_material_path
from .instant_edit.context import (
    MASHUP_SOURCE_MATERIAL_PROPERTY,
    _LOD_SUFFIX,
    _parse_mesh_name,
    ContextValidationError,
    active_mesh_id_plan,
    context_id_for_object,
    free_mesh_object_name,
    mesh_ids_at_end,
    mesh_ids_from_name,
    mesh_name_info,
    mesh_object_name,
    try_mesh_ids_from_name,
)
from .mesh.heels import is_heels_offset_attribute, normalize_heels_offset
from .mesh.objects import visible_meshobj
from .xivpy.model import is_model_attribute_name


MATERIAL_PRESETS = {
    "gen2/vanilla": "/mt_c0101b0001_a.mtrl",
    "gen3/tbse": "/mt_c0101b0001_b.mtrl",
    "bibo": "/mt_c0101b0001_bibo.mtrl",
    "bibopube": "/mt_c0201b0001_bibopube.mtrl",
    "betterpube": "/mt_c0201b0001_betterpube.mtrl",
    "yet another piercing": "/mt_c0201b0001_piercings.mtrl",
    "yet another fingernail": "/mt_c0201b0001_yafinger.mtrl",
    "yet another toenail": "/mt_c0201b0001_yatoe.mtrl",
}

# A race's body material, shared by its body, hands, legs and feet; devkits add
# suffixed ones such as _b, _bibo, _bibopube or _yafinger.
_BODY_MATERIAL = re.compile(r"^mt_c\d{4}b0001(?:_[a-z0-9_]+)?\.mtrl$", re.IGNORECASE)

_CUSTOM_ATTRIBUTE = re.compile(r"^[a-z0-9_]+$")


def is_body_material(path: str) -> bool:
    """Return whether a material path names a race's body material (mt_c####b0001*.mtrl)."""
    file_name = (path or "").replace("\\", "/").rsplit("/", 1)[-1]
    return _BODY_MATERIAL.fullmatch(file_name) is not None

ATTRIBUTE_NAMES = {
    "nek": "Neck",
    "ude": "Elbow",
    "hij": "Wrist",
    "arm": "Hand",
    "kod": "Waist",
    "hiz": "Knee",
    "sne": "Shin",
    "leg": "Boot",
    "lpd": "Knee Pad",
}

ATTRIBUTE_VARIANTS = {
    "mv": "Head",
    "tv": "Body",
    "gv": "Glove",
    "dv": "Leg",
    "sv": "Shoe",
    "ev": "Earring",
    "nv": "Necklace",
    "wv": "Bracelet",
    "rv": "Ring",
    "fv": "Face",
    "hv": "Hair",
}

# These are the model-visible attribute families that can be represented by
# the generated Penumbra IMC group. Hair and face attributes deliberately remain
# out of this preset; their custom attributes can still be authored with the
# atrx_ convention and exported through the regular ATR group.
ATTRIBUTE_GROUP_FAMILIES = (
    "mv", "tv", "gv", "dv", "sv", "ev", "nv", "wv", "rv",
)
# IMC attribute masks have ten bits, _a to _j.
ATTRIBUTE_GROUP_SUFFIXES = tuple("abcdefghij")
_ATTRIBUTE_VARIANT_PATTERN = re.compile(
    r"^atr_(?:" + "|".join(ATTRIBUTE_GROUP_FAMILIES) + r")_(?:"
    + "|".join(ATTRIBUTE_GROUP_SUFFIXES) + r")$"
)

# Face toggles (atr_fv_a - atr_fv_g) are addable presets like the other
# variant families above, but Glamourer and character creation already drive
# them in-game, so they're kept out of ATTRIBUTE_GROUP_FAMILIES:
# attribute_group_data() must never turn one into a generated Penumbra Option group.
FACE_ATTRIBUTE_SUFFIXES = tuple("abcdefg")
_FACE_ATTRIBUTE_PATTERN = re.compile(
    r"^atr_fv_(?:" + "|".join(FACE_ATTRIBUTE_SUFFIXES) + r")$"
)

# Hair variants (atr_hv_a - atr_hv_h) are addable presets too, but the game has
# no IMC file for hair and Penumbra cannot load an IMC group for it, so they
# never get a generated Option group either.
HAIR_ATTRIBUTE_SUFFIXES = tuple("abcdefgh")
_HAIR_ATTRIBUTE_PATTERN = re.compile(
    r"^atr_hv_(?:" + "|".join(HAIR_ATTRIBUTE_SUFFIXES) + r")$"
)

# The Add Attribute dialog's presets, one category at a time:
# (category, label, ((attribute, name), ...)).
ATTRIBUTE_PRESET_CATEGORIES = (
    ("BODY_PARTS", "Body Parts", tuple((f"atr_{key}", name) for key, name in ATTRIBUTE_NAMES.items())),
    *(
        (family.upper(), ATTRIBUTE_VARIANTS[family],
         tuple((f"atr_{family}_{suffix}", suffix.upper()) for suffix in suffixes))
        for family, suffixes in (
            *((family, ATTRIBUTE_GROUP_SUFFIXES) for family in ATTRIBUTE_GROUP_FAMILIES),
            ("hv", HAIR_ATTRIBUTE_SUFFIXES),
            ("fv", FACE_ATTRIBUTE_SUFFIXES),
        )
    ),
)

# Every other attribute the game's own gear, accessory, body, hair, face, tail
# and ear models use, typos included (surveyed from the game data 2026-09-28).
# The game drives them itself, so they're exported on the mesh but never get a
# generated group. Keep in sync with GameAttributeNames in the plugin's
# PenumbraService.cs.
GAME_ATTRIBUTE_NAMES = frozenset((
    "atr_ar", "atr_arm", "atr_arm1", "atr_arm2", "atr_arm3", "atr_armc", "atr_armhh",
    "atr_bak", "atr_bak1", "atr_bak3", "atr_bak4", "atr_bakh", "atr_blt", "atr_bv_a",
    "atr_cn_ankle", "atr_cn_neck", "atr_cn_waist", "atr_cn_wrist", "atr_del",
    "atr_hair", "atr_head", "atr_hig", "atr_hij", "atr_hij1", "atr_hiz", "atr_hiz1", "atr_hrn",
    "atr_inr", "atr_kam", "atr_kam1", "atr_kam4", "atr_kam23", "atr_kam24",
    "atr_kao", "atr_kao1", "atr_kao2", "atr_kao3", "atr_kod", "atr_kod1", "atr_kod2",
    "atr_leg", "atr_leg1", "atr_lod", "atr_lod1", "atr_lod2", "atr_lod12",
    "atr_lod117", "atr_lod118", "atr_lod119", "atr_lod120", "atr_lpd", "atr_mim", "atr_mv_a1",
    "atr_nek", "atr_nek2", "atr_sne", "atr_sne1", "atr_st", "atr_sta", "atr_star",
    "atr_tlh", "atr_tls", "atr_top", "atr_top1", "atr_top3", "atr_tv_h1", "atr_ude", "atr_ude1", "atr_vsr",
))

_BUILTIN_ATTRIBUTE_NAMES = frozenset(f"atr_{name}" for name in ATTRIBUTE_NAMES) | GAME_ATTRIBUTE_NAMES


@dataclass(frozen=True)
class MaterialGroup:
    mesh_index: int
    objects: tuple

    @property
    def parts(self) -> tuple[int, ...]:
        return tuple(sorted({mesh_ids_from_name(obj)[1] for obj in self.objects}))

    @property
    def part_instances(self) -> tuple["MeshPartInstance", ...]:
        return mesh_part_instances(self.objects, self.mesh_index)


@dataclass(frozen=True)
class MeshPartInstance:
    """One visible part, kept separate from other objects with the same IDs."""

    mesh_index: int
    part_index: int
    instance_key: str
    objects: tuple


def mesh_part_objects(objects, mesh_index: int, part_index: int) -> tuple:
    """Return all visible objects representing one part, including its LODs."""
    result = []
    for obj in objects:
        ids = try_mesh_ids_from_name(obj)
        if ids is None:
            continue
        group, part, _lod = ids
        if group == mesh_index and part == part_index:
            result.append(obj)
    return tuple(sorted(result, key=lambda obj: obj.name))


def mesh_part_instance_key(obj) -> str:
    """Return the stable identity used to separate duplicate visible parts.

    Numeric mesh IDs are export coordinates, not object identity.  Imported
    objects carry a per-import key; older context imports fall back to their
    context and display label so their LODs remain together.  Untagged scene
    objects use their collection and label as the least-invasive fallback.
    """
    imported = obj.get("instant_edit_import_instance_id", "")
    if isinstance(imported, str) and imported:
        return f"import:{imported}"

    try:
        context_id = context_id_for_object(obj)
    except Exception:
        context_id = ""
    try:
        label = " ".join(mesh_name_info(obj).label.split()).casefold()
    except Exception:
        label = str(getattr(obj, "name", "")).strip().casefold()

    if context_id:
        return f"context:{context_id}|label:{label}"

    collection_ids = sorted(
        str(collection.as_pointer())
        for collection in getattr(obj, "users_collection", ())
    )
    return f"collection:{','.join(collection_ids)}|label:{label}"


def _import_id(obj) -> str:
    value = obj.get("instant_edit_import_instance_id", "")
    return value if isinstance(value, str) else ""


def _copied_import_keys(objects) -> dict[int, str]:
    """Object pointer -> what tells apart copies of one imported part.

    A copy of an imported mesh (Duplicate, or Join then Separate) keeps its
    import instance id, group and part, so it would read as the same part. Where
    two objects of one import share a group, part and LOD, every object of that
    part is told apart by its label (by its name where labels match too); its
    LODs share the label and stay together. The check reads the names, not a
    drag's planned IDs, so a part keeps its key while it is dragged.
    """
    import_ids = {_import_id(obj) for obj in objects if getattr(obj, "type", None) == "MESH"} - {""}
    if not import_ids:
        return {}
    parts = defaultdict(list)
    for obj in bpy.data.objects:
        if obj.type != "MESH" or _import_id(obj) not in import_ids:
            continue
        try:
            info = _parse_mesh_name(obj)
        except ContextValidationError:
            continue
        label = " ".join(info.label.split()).casefold()
        parts[(_import_id(obj), info.mesh_group, info.mesh_part)].append((obj, info.lod, label))
    keys = {}
    for members in parts.values():
        lods = defaultdict(int)
        for _obj, lod, _label in members:
            lods[lod] += 1
        if max(lods.values()) < 2:
            continue
        shared = defaultdict(int)
        for _obj, lod, label in members:
            shared[(lod, label)] += 1
        for obj, lod, label in members:
            keys[obj.as_pointer()] = f"label:{label}" if shared[(lod, label)] == 1 else f"object:{obj.name}"
    return keys


def mesh_part_instances(
    objects,
    mesh_index: int,
    part_index: int | None = None,
) -> tuple[MeshPartInstance, ...]:
    """Group visible objects into independently movable part instances."""
    objects = tuple(objects)
    copies = _copied_import_keys(objects)
    grouped = defaultdict(list)
    for obj in objects:
        if getattr(obj, "type", None) != "MESH":
            continue
        ids = try_mesh_ids_from_name(obj)
        if ids is None:
            continue
        group, part, _lod = ids
        if group != mesh_index or (part_index is not None and part != part_index):
            continue
        key = mesh_part_instance_key(obj)
        copy = copies.get(obj.as_pointer())
        grouped[(part, f"{key}|{copy}" if copy else key)].append(obj)

    instances = []
    for (part, instance_key), part_objects in grouped.items():
        instances.append(
            MeshPartInstance(
                mesh_index,
                part,
                instance_key,
                tuple(sorted(part_objects, key=lambda obj: obj.name.casefold())),
            )
        )
    return tuple(
        sorted(
            instances,
            key=lambda item: (
                item.part_index,
                _planned_object_name(item.objects[0]).casefold() if item.objects else "",
                item.instance_key,
            ),
        )
    )


def mesh_part_instance_objects(
    objects,
    mesh_index: int,
    part_index: int,
    instance_key: str | None = None,
) -> tuple:
    """Return one duplicate-safe part instance, including all of its LODs."""
    if instance_key is None:
        return mesh_part_objects(objects, mesh_index, part_index)
    for instance in mesh_part_instances(objects, mesh_index, part_index):
        if instance.instance_key == instance_key:
            return instance.objects
    return ()


def mesh_display_name(obj) -> str:
    """Return the editable human label while hiding the exporter mesh ID."""
    display_object = obj
    instance_objects = getattr(obj, "objects", None)
    if instance_objects is not None:
        display_object = next(iter(instance_objects), None)
        if display_object is None:
            return "Unnamed Part"
    try:
        label = mesh_name_info(display_object).label
    except Exception:
        label = str(getattr(display_object, "name", "")).strip()
    return label or "Unnamed Part"


def convert_mesh_names(objects) -> int:
    """Move mesh IDs to the side of the name the preferences put them, without allowing name collisions."""
    at_end = mesh_ids_at_end()
    candidates = []
    for obj in objects:
        if obj.type != "MESH":
            continue
        try:
            info = mesh_name_info(obj)
        except Exception:
            continue
        if info.prefix != at_end:
            continue
        ids = (info.mesh_group, info.mesh_part, " ".join(info.label.split()), info.lod)
        target = mesh_object_name(*ids, at_end=at_end)
        # A name without a label, or whose label reads as an ID, keeps its IDs at the front.
        if target != obj.name:
            candidates.append((obj, target, ids))

    if not candidates:
        return 0

    candidate_ids = {obj.as_pointer() for obj, _target, _ids in candidates}
    existing_names = {
        obj.name
        for obj in objects
        if obj.as_pointer() not in candidate_ids
    }
    targets = defaultdict(list)
    for obj, target, _ids in candidates:
        targets[target].append(obj.name)
    conflicts = {
        target: names
        for target, names in targets.items()
        if target in existing_names or len(names) > 1
    }
    if conflicts:
        details = "; ".join(
            f"{target} ({', '.join(names)})"
            for target, names in sorted(conflicts.items())
        )
        raise ValueError(f"Moving mesh IDs would create duplicate names: {details}")

    all_names = {obj.name for obj in objects}
    temporary_names = []
    for index, (obj, _target, _ids) in enumerate(candidates):
        temporary = f"__xiv_ie_mesh_name_convert_{obj.as_pointer()}_{index}"
        while temporary in all_names or temporary in temporary_names:
            temporary += "_"
        temporary_names.append(temporary)

    originals = [(obj, obj.name) for obj, _target, _ids in candidates]
    try:
        for (obj, _target, _ids), temporary in zip(candidates, temporary_names):
            obj.name = temporary
        for obj, _target, ids in candidates:
            obj.name = free_mesh_object_name(*ids, at_end=at_end)
    except Exception:
        for (obj, _old_name), temporary in zip(originals, temporary_names):
            obj.name = temporary
        for obj, old_name in originals:
            obj.name = old_name
        raise
    return len(candidates)


def mesh_part_attributes(objects) -> tuple[str, ...]:
    """Return the enabled XIV attributes represented by a mesh part."""
    attributes = {
        key
        for obj in objects
        for key, value in obj.items()
        if is_model_attribute_name(key) and value
    }
    return tuple(sorted(attributes))


def attribute_group_data(
    objects,
    *,
    use_lods: bool = True,
) -> tuple[tuple[str, ...], dict[str, int]]:
    """Return model attributes and canonical IMC suffix masks for Penumbra groups.

    Penumbra's IMC attribute columns are defined by the tag suffix rather than
    the attribute's position in the MDL table: _a is bit 0, _b is bit 1, and
    so on. The game's own attributes (GAME_ATTRIBUTE_NAMES, such as body
    parts and hair pieces) are excluded because the game drives them; they
    aren't gear or accessory part tags. Face toggles (atr_fv_*) are excluded
    because Glamourer and character creation drive them, and hair variants
    (atr_hv_*) because Penumbra cannot make an IMC group for hair. All of them
    are still exported on the mesh; they just never get a generated Option
    group here.
    """
    model_attributes: list[str] = []
    exported_lods = range(3 if use_lods else 1)
    for lod_level in exported_lods:
        for obj in objects:
            if getattr(obj, "type", None) != "MESH":
                continue
            data = getattr(obj, "data", None)
            if data is not None and hasattr(data, "vertices") and len(data.vertices) == 0:
                continue
            ids = try_mesh_ids_from_name(obj)
            if ids is None or ids[2] != lod_level:
                continue
            for key in obj.keys():
                attribute = str(key).strip()
                if not is_model_attribute_name(attribute) or not obj[key]:
                    continue
                if attribute not in model_attributes:
                    model_attributes.append(attribute)

    tags: list[str] = []
    masks: dict[str, int] = {}
    invalid_custom: list[str] = []
    for attribute in model_attributes:
        if attribute in _BUILTIN_ATTRIBUTE_NAMES:
            continue
        if _ATTRIBUTE_VARIANT_PATTERN.fullmatch(attribute):
            tags.append(attribute)
            suffix = attribute.rsplit("_", 1)[-1]
            masks[attribute] = 1 << ATTRIBUTE_GROUP_SUFFIXES.index(suffix)
        elif _FACE_ATTRIBUTE_PATTERN.fullmatch(attribute):
            # Exported on the mesh like any other attribute, but never turned
            # into a Penumbra Option group: Glamourer and character creation
            # already drive face toggles, so a generated group would conflict.
            continue
        elif _HAIR_ATTRIBUTE_PATTERN.fullmatch(attribute):
            # Also exported on the mesh only: Penumbra has no IMC group for hair.
            continue
        elif attribute.startswith("atrx_"):
            tags.append(attribute)
        elif attribute.startswith("atr"):
            invalid_custom.append(attribute)

    if invalid_custom:
        names = ", ".join(sorted(invalid_custom))
        raise ValueError(
            "Custom attributes for Penumbra attribute groups must start with "
            f"atrx_: {names}"
        )
    return tuple(tags), masks


# Magic Fit's Hair Weights tags the hair meshes it weights with the hair skeleton it
# used: the EST entry (160 loads skl_c0801h0160.sklb) and the race it belongs to.
EST_HAIR_PROPERTY = "xiv_est_hair"
EST_RACE_PROPERTY = "xiv_est_race"
_EST_RACE_PATTERN = re.compile(r"c(?:0[1-9]|1[0-8])01")


def hair_skeleton_tags(objects) -> tuple[list[dict] | None, str]:
    """Return the hair EST entry the meshes' Magic Fit tags ask for, and any problem.

    ``[]`` means no mesh carries a tag (Hair Weights removes them when it weights
    without a hair skeleton), so the plugin takes back an entry it set before. One
    entry means every tagged mesh agrees; untagged parts use body bones only and
    fit any hair skeleton. ``None`` comes with a message when tags disagree or are
    malformed: the plugin then leaves the mod's EST entries as they are.
    """
    tagged: dict[tuple[int, str], list[str]] = {}
    invalid: list[str] = []
    for obj in objects:
        if getattr(obj, "type", None) != "MESH":
            continue
        entry = obj.get(EST_HAIR_PROPERTY)
        race = obj.get(EST_RACE_PROPERTY)
        if entry is None and race is None:
            continue
        if isinstance(entry, float) and entry.is_integer():
            entry = int(entry)
        if (
            isinstance(entry, bool) or not isinstance(entry, int) or not 1 <= entry <= 9999
            or not isinstance(race, str) or not _EST_RACE_PATTERN.fullmatch(race)
        ):
            invalid.append(obj.name)
            continue
        tagged.setdefault((entry, race), []).append(obj.name)
    if invalid:
        return None, (
            f"Invalid hair skeleton tags ({EST_HAIR_PROPERTY}/{EST_RACE_PROPERTY}) on "
            f"{', '.join(sorted(invalid)[:3])}{'…' if len(invalid) > 3 else ''}; "
            "the EST entry is left unchanged."
        )
    if len(tagged) > 1:
        described = "; ".join(
            f"{entry} ({race}) on {', '.join(sorted(names)[:2])}{'…' if len(names) > 2 else ''}"
            for (entry, race), names in sorted(tagged.items())
        )
        return None, (
            f"Meshes are weighted to different hair skeletons: {described}. "
            "Weight them all to the same skeleton; the EST entry is left "
            "unchanged."
        )
    if not tagged:
        return [], ""
    ((entry, race),) = tagged
    return [{"slot": "Hair", "entry": entry, "race": race}], ""


def attribute_display_name(attribute: str) -> str:
    """Turn common XIV attribute keys into Mesh Studio's compact labels."""
    if attribute.startswith("atr_"):
        parts = attribute.split("_")
        attribute_id = parts[1] if len(parts) > 1 else ""
        if attribute_id in ATTRIBUTE_VARIANTS and len(parts) > 2:
            return f"{ATTRIBUTE_VARIANTS[attribute_id]} {parts[2].upper()}"
        return ATTRIBUTE_NAMES.get(attribute_id, attribute)
    if attribute.startswith("heels_offset="):
        return f"Heels: {attribute.split('=', 1)[1]}"
    if attribute.startswith("skin_suffix="):
        return f"Skin: {attribute.split('=', 1)[1]}"
    return attribute


def normalize_mesh_attribute(value: str) -> str:
    text = str(value or "").strip()
    # SimpleHeels' heels_offset=<number> is the one attribute that carries a
    # value, so it gets its own validation instead of the name-only pattern.
    if is_heels_offset_attribute(text) and "=" in text:
        return normalize_heels_offset(text)
    attribute = text.lower().replace(" ", "_")
    if not _CUSTOM_ATTRIBUTE.fullmatch(attribute):
        raise ValueError(
            "Custom attributes must use only letters, numbers, or underscores "
            "(or heels_offset=<number>)."
        )
    if not is_model_attribute_name(attribute):
        raise ValueError(
            "Custom attributes must start with atr, heels_offset, or skin_suffix."
        )
    return attribute


def set_mesh_part_attribute(
    objects,
    mesh_index: int,
    part_index: int,
    value: str,
    enabled: bool,
    instance_key: str | None = None,
) -> str:
    attribute = normalize_mesh_attribute(value) if enabled else str(value or "").strip()
    if not is_model_attribute_name(attribute):
        raise ValueError("This is not a valid mesh attribute.")
    replaces_heels = enabled and is_heels_offset_attribute(attribute)
    for obj in mesh_part_instance_objects(objects, mesh_index, part_index, instance_key):
        if replaces_heels:
            for key in [key for key in obj.keys() if is_heels_offset_attribute(key)]:
                del obj[key]
        if enabled:
            obj[attribute] = True
        elif attribute in obj:
            del obj[attribute]
    return attribute


def backface_copies(objects) -> list:
    """Copy one part's objects (every LOD) as a new part named "<name> Backfaces".

    The copies keep the part's IDs, collections and properties, and share a new
    import instance id so they form one part of their own for the caller to
    renumber.
    """
    instance_id = uuid.uuid4().hex
    copies = []
    for obj in objects:
        group, part, lod = mesh_ids_from_name(obj)
        copy = obj.copy()
        copy.data = obj.data.copy()
        copy["instant_edit_import_instance_id"] = instance_id
        for collection in obj.users_collection:
            collection.objects.link(copy)
        copy.name = free_mesh_object_name(group, part, f"{mesh_display_name(obj)} Backfaces", lod)
        copies.append(copy)
    return copies


def _planned_object_name(obj) -> str:
    """Return the object's name, or the name a pending drag will give it."""
    plan = active_mesh_id_plan()
    if not plan or obj.as_pointer() not in plan:
        return obj.name
    info = mesh_name_info(obj)
    return mesh_object_name(info.mesh_group, info.mesh_part, mesh_display_name(obj), info.lod)


def commit_mesh_id_plan(plan: dict[int, tuple[int, int]], objects, group_move: tuple[int, int] | None = None) -> int:
    """Rename every object a drag moved, in one collision-checked pass.

    `group_move` is the group a group drag moved and the slot it dropped it at
    (see mesh_list.DragSession.group_move). Must run outside planned_mesh_ids()
    so the objects' current names are read.
    """
    objects = tuple(objects)
    hidden = game_hidden_parts(objects)
    if hidden:
        plan = _plan_game_hidden_parts(plan, objects, hidden, group_move)
        objects += hidden
    targets = []
    for obj in objects:
        planned = plan.get(obj.as_pointer())
        if planned is None:
            continue
        info = mesh_name_info(obj)
        if planned == (info.mesh_group, info.mesh_part):
            continue
        targets.append((obj, planned[0], planned[1], info.lod, mesh_display_name(obj)))
    return _rename_mesh_targets(targets, objects)


def game_hidden_parts(objects) -> tuple:
    """The parts a character send imported hidden because the game didn't draw them, of the models
    `objects` show. The list doesn't show them, but they export with their model (see
    character.with_game_hidden_parts), so a reorder has to keep their IDs apart from the others'."""
    from .instant_edit.character import with_game_hidden_parts

    present = {obj.as_pointer() for obj in objects}
    return tuple(
        obj for obj in with_game_hidden_parts(bpy.context.scene, objects)
        if obj.as_pointer() not in present
    )


def _plan_game_hidden_parts(plan, objects, hidden, group_move) -> dict[int, tuple[int, int]]:
    """Extend a reorder plan to the game-hidden parts of the listed models.

    Moving a mesh group renumbers the groups of hidden parts as it does the
    listed groups, keeping their part numbers. A move that would give a listed
    part the ID of a hidden part of the same model is refused, since the export
    would then hold two parts with one ID; unhiding the part lists it, and it
    moves with the rest.
    """
    from .mesh_list import moved_group_index

    plan = dict(plan)
    if group_move is not None:
        for obj in hidden:
            info = mesh_name_info(obj)
            group = moved_group_index(info.mesh_group, *group_move)
            if group != info.mesh_group:
                plan[obj.as_pointer()] = (group, info.mesh_part)

    def context_of(obj) -> str:
        try:
            return context_id_for_object(obj)
        except ContextValidationError:
            return ""

    taken = {}
    for obj in hidden:
        info = mesh_name_info(obj)
        group, part = plan.get(obj.as_pointer(), (info.mesh_group, info.mesh_part))
        taken[(context_of(obj), group, part, info.lod)] = obj
    for obj in objects:
        planned = plan.get(obj.as_pointer())
        if planned is None:
            continue
        info = mesh_name_info(obj)
        other = taken.get((context_of(obj), planned[0], planned[1], info.lod))
        if other is not None:
            raise ValueError(
                f"This would give {obj.name} the same number as {other.name}, a part hidden in game "
                "that still exports with the model. Unhide it to move it with the others."
            )
    return plan


def _rename_mesh_targets(targets, objects=None) -> int:
    """Apply mesh-ID renames without allowing Blender to suffix collisions.

    Collisions are only checked against `objects` (the visible mesh objects
    shown in the materials list). Hidden objects aren't listed there and
    can't be moved or renamed alongside the visible ones, so they must not
    block a move.
    """
    targets = tuple(targets)
    if not targets:
        return 0

    desired = [
        (obj, mesh_object_name(group, part, label, lod))
        for obj, group, part, lod, label in targets
    ]
    desired_names = [name for _obj, name in desired]
    if len(set(desired_names)) != len(desired_names):
        raise ValueError("This would create duplicate object names.")

    target_ids = {obj.as_pointer() for obj, _name in desired}
    pool = bpy.data.objects if objects is None else objects
    existing_names = {
        _planned_object_name(obj) for obj in pool if obj.as_pointer() not in target_ids
    }
    conflicts = sorted(set(desired_names) & existing_names)
    if conflicts:
        raise ValueError(
            "This would conflict with existing objects: " + ", ".join(conflicts)
        )

    plan = active_mesh_id_plan()
    if plan is not None:
        # A drag in progress only records the move; commit_mesh_id_plan
        # renames once the drop is released.
        for obj, group, part, _lod, _label in targets:
            plan[obj.as_pointer()] = (group, part)
        return len(desired)

    originals = [(obj, obj.name) for obj, _name in desired]
    all_names = {obj.name for obj in bpy.data.objects}
    temporary_names = []
    for index, (obj, _name) in enumerate(desired):
        temporary = f"__xiv_ie_move_{obj.as_pointer()}_{index}"
        while temporary in all_names or temporary in temporary_names:
            temporary += "_"
        temporary_names.append(temporary)

    try:
        for (obj, _name), temporary in zip(desired, temporary_names):
            obj.name = temporary
        for obj, group, part, lod, label in targets:
            obj.name = free_mesh_object_name(group, part, label, lod)
    except Exception:
        for (obj, _old_name), temporary in zip(originals, temporary_names):
            obj.name = temporary
        for obj, old_name in originals:
            obj.name = old_name
        raise
    return len(desired)


def rename_mesh_parts(targets, objects=None) -> int:
    """Rename (object, mesh, part, lod, label) targets in one collision-checked pass."""
    return _rename_mesh_targets(targets, objects)


def split_mesh_label(obj) -> tuple[str, int]:
    """Return the label and LOD Split by Material names `obj`'s pieces with.

    A plain name such as "Top LOD1" has no mesh ID, so its LOD suffix is read here, up to
    LOD2 as mesh names allow.
    """
    try:
        lod = mesh_name_info(obj).lod
    except ContextValidationError:
        name = str(obj.name).strip()
        suffix = _LOD_SUFFIX.search(name)
        if suffix is None or int(suffix.group(1)) > 2 or not name[:suffix.start()].strip():
            return mesh_display_name(obj), 0
        return name[:suffix.start()].rstrip(), int(suffix.group(1))
    return mesh_display_name(obj), lod


def split_mesh_plan(meshes, taken) -> dict[tuple[str, str | None], tuple[int, int, int, str]]:
    """Number the meshes Split by Material makes, one per material.

    `meshes` holds (name, label, lod, materials) per selected mesh, `materials` naming
    the materials its faces use in slot order (None for an empty slot). `taken` holds
    the mesh numbers the other visible meshes keep. Each material gets the next free
    number in order of first appearance, meshes by name and then slot order. Its pieces
    are parts 0 to n-1 in name order. A LOD joins the part with its label that has no
    piece at that LOD yet, and a split mesh's pieces add their material to the label.
    Returns (name, material) -> (mesh, part, lod, label).
    """
    meshes = sorted(meshes, key=lambda mesh: mesh[0])
    taken = set(taken)
    free = (number for number in count() if number not in taken)
    numbers = {}
    for _name, _label, _lod, materials in meshes:
        for material in materials:
            if material not in numbers:
                numbers[material] = next(free)
    parts = defaultdict(int)
    labelled = defaultdict(list)
    filled = set()
    plan = {}
    for name, label, lod, materials in meshes:
        for material in materials:
            group = numbers[material]
            if len(materials) > 1 and material is not None:
                piece_label = f"{label} {material}"
            else:
                piece_label = label
            part = next((part for part in labelled[group, piece_label] if (group, part, lod) not in filled), None)
            if part is None:
                part = parts[group]
                parts[group] += 1
                labelled[group, piece_label].append(part)
            filled.add((group, part, lod))
            plan[name, material] = (group, part, lod, piece_label)
    return plan


def _property(obj, name: str, default=None):
    if name in obj:
        return obj[name]
    return obj.get(f"instant_edit_{name}", default)


def _mesh_index(obj) -> int:
    return mesh_ids_from_name(obj)[0]


def group_mesh_objects(objects) -> list[MaterialGroup]:
    """Group mesh objects by XIV Instant Edit context and FFXIV mesh index."""
    grouped = defaultdict(list)
    for obj in objects:
        if obj.type != "MESH" or len(obj.data.vertices) == 0:
            continue
        try:
            mesh_index = _mesh_index(obj)
        except Exception:
            continue
        grouped[mesh_index].append(obj)

    return [
        MaterialGroup(mesh_index, tuple(sorted(group, key=lambda obj: obj.name)))
        for mesh_index, group in sorted(grouped.items(), key=lambda item: item[0])
    ]


def visible_material_groups() -> list[MaterialGroup]:
    return group_mesh_objects(visible_meshobj())


def material_paths(objects) -> list[str]:
    """Return the distinct export material paths represented by a mesh group."""
    paths = {}
    for obj in objects:
        path = export_material_path(obj)
        if path:
            paths.setdefault(_material_identity_key(path), path)
    return sorted(paths.values())


def export_material_path(obj) -> str:
    """Return the normalized path the MDL exporter will read from one object."""
    value = _property(obj, "xiv_material", "")
    if not isinstance(value, str) or not value.strip():
        slots = getattr(obj, "material_slots", ())
        if not slots or slots[0].material is None:
            return ""
        value = slots[0].material.name
    try:
        return clean_material_path(value.strip())
    except (AttributeError, TypeError, ValueError):
        return ""


def _material_identity_key(material: str) -> tuple[str, str]:
    """Return the material identity used by group consistency checks.

    FFXIV's Bibo body material is intentionally shared by several model
    prefixes, so its full path is the one supported exception to exact-path
    matching.  Other materials retain their complete normalized path as the
    identity used for comparisons.
    """
    filename = material.rsplit("/", 1)[-1].casefold()
    if filename.endswith("_bibo.mtrl"):
        return ("bibo", "_bibo.mtrl")
    return ("path", material)


def first_material_identity(objects) -> tuple[str, str] | None:
    """Return the material identity of the first of `objects` that exports one.

    Objects are taken in the exporter's order, lowest LOD then part then name,
    so for a mesh group this is the material its export uses.
    """
    for obj in sorted(
        objects,
        key=lambda obj: (mesh_ids_from_name(obj)[2], mesh_ids_from_name(obj)[1], obj.name.casefold()),
    ):
        path = export_material_path(obj)
        if path:
            return _material_identity_key(path)
    return None


def material_mismatch_parts(objects) -> set[int]:
    """Identify part rows that diverge from the group's authoritative material.

    The exporter builds each LOD mesh from its lowest-numbered part. The lowest
    available LOD/part is therefore the group-wide reference; a part is warned
    when any of its LOD objects is missing that material or exports another one.
    """
    ordered = sorted(
        objects,
        key=lambda obj: (
            mesh_ids_from_name(obj)[2],
            mesh_ids_from_name(obj)[1],
            obj.name.casefold(),
        ),
    )
    if not ordered:
        return set()
    authoritative = export_material_path(ordered[0])
    authoritative_key = _material_identity_key(authoritative) if authoritative else None
    mismatches = set()
    for obj in ordered:
        _group, part, _lod = mesh_ids_from_name(obj)
        path = export_material_path(obj)
        if not authoritative_key or not path or _material_identity_key(path) != authoritative_key:
            mismatches.add(part)
    return mismatches


def normalize_material_path(value: str) -> str:
    value = value.strip()
    if not value:
        raise ValueError("Enter a material path")
    return clean_material_path(MATERIAL_PRESETS.get(value.lower(), value))


def find_material_group(context, mesh_index: int) -> MaterialGroup | None:
    return next(
        (group for group in visible_material_groups() if group.mesh_index == mesh_index),
        None,
    )


def assign_material_path(objects, value: str) -> str:
    """Assign one normalized FFXIV material path to every submesh in a group.

    The meshes also take the Blender material of a mesh that already uses that
    path, so the preview shows the new material's textures."""
    path = normalize_material_path(value)
    preview = preview_material_for(path, objects)
    for obj in objects:
        _keep_imported_preview(obj)
        obj["xiv_material"] = path
        obj.pop(MASHUP_SOURCE_MATERIAL_PROPERTY, None)
        if "instant_edit_xiv_material" in obj or _context_of(obj):
            obj["instant_edit_xiv_material"] = path
        if preview is not None:
            _set_preview_material(obj, preview)
            obj[SLOT_MATERIAL_PROPERTY] = preview.name
    return path


# The Blender material a mesh was imported with, kept once its material path is
# changed so choosing the imported path again brings that preview back.
IMPORTED_PREVIEW_PROPERTY = "instant_edit_imported_preview"


def _slot_material(obj):
    slots = getattr(obj, "material_slots", ())
    return slots[0].material if slots else None


def _keep_imported_preview(obj) -> None:
    if IMPORTED_PREVIEW_PROPERTY in obj:
        return
    imported, material = imported_material_path(obj), _slot_material(obj)
    if material is not None and imported and matching_material_path(export_material_path(obj), (imported,)):
        obj[IMPORTED_PREVIEW_PROPERTY] = material


def _set_preview_material(obj, material) -> None:
    if obj.type != "MESH":
        return
    if not obj.material_slots:
        obj.data.materials.append(material)
    for slot in obj.material_slots:
        slot.material = material


def preview_material_for(path: str, objects):
    """Return the Blender material that previews ``path`` for ``objects``.

    It is a mesh's imported preview of that path, else the material of another
    mesh exporting that path, from the same Contexts first. With none, it is a
    plain material named after the path."""
    target = (path,)
    group = {obj.as_pointer() for obj in objects}
    contexts = {_context_of(obj) for obj in objects}
    candidates = sorted(
        (obj for obj in bpy.data.objects if obj.type == "MESH"),
        key=lambda obj: (_context_of(obj) not in contexts, obj.as_pointer() not in group, obj.name),
    )
    for obj in candidates:
        if matching_material_path(imported_material_path(obj), target):
            kept = obj.get(IMPORTED_PREVIEW_PROPERTY)
            if isinstance(kept, bpy.types.Material):
                return kept
            if matching_material_path(export_material_path(obj), target) and _slot_material(obj) is not None:
                return _slot_material(obj)
    for obj in candidates:
        if obj.as_pointer() not in group and _slot_material(obj) is not None \
                and matching_material_path(export_material_path(obj), target):
            return _slot_material(obj)
    from .io.model.importer import create_material
    return create_material(path, _mesh_index(objects[0]) if objects else 0)


def imported_material_path(obj) -> str:
    """Return the normalized material path ``obj`` was imported with, if any."""
    value = _property(obj, "original_material", "")
    if not isinstance(value, str) or not value.strip():
        return ""
    try:
        return clean_material_path(value.strip())
    except (AttributeError, TypeError, ValueError):
        return ""


# The Blender material a mesh's xiv_material was last set with, so a later
# change of its material slot by hand is told apart.
SLOT_MATERIAL_PROPERTY = "instant_edit_slot_material"


def _slot_material_path(obj, current: str) -> str:
    """The material path the slot's Blender material is named after, in ``current``'s folder; "" when it names none."""
    material = _slot_material(obj)
    name = material.name if material is not None else ""
    if ".mtrl" not in name.casefold():
        return ""
    file_name = clean_material_path(name).rsplit("/", 1)[-1]
    folder = current.rsplit("/", 1)[0] if "/" in current else ""
    return f"{folder}/{file_name}"


def hand_changed_slot_path(obj) -> str:
    """The material path a material slot changed by hand gives ``obj``; "" when it has none.

    The slot counts as changed by hand when it no longer holds the material the
    mesh's xiv_material was set with (on import, or last here or by the Material
    field), and holds another FFXIV material instead. A mashup's material alias
    stays."""
    if getattr(obj, "type", None) != "MESH" or getattr(obj, "library", None) is not None:
        return ""
    if MASHUP_SOURCE_MATERIAL_PROPERTY in obj:
        return ""
    current = obj.get("xiv_material")
    material = _slot_material(obj)
    if not isinstance(current, str) or not current.strip() or material is None:
        return ""
    current = current.strip()
    followed = obj.get(SLOT_MATERIAL_PROPERTY)
    if not isinstance(followed, str) or not followed:
        imported = imported_material_path(obj)
        if not imported or not matching_material_path(current, (imported,)):
            return ""
        followed = obj.get("original_material")
    if material.name == followed:
        return ""
    path = _slot_material_path(obj, current)
    if not path or matching_material_path(path, (normalize_material_path(current),)):
        return ""
    return path


def follow_hand_changed_slots(objects) -> list:
    """Give each mesh whose material slot was changed by hand that material's path; return the meshes changed."""
    changed = []
    for obj in objects:
        path = hand_changed_slot_path(obj)
        if not path:
            continue
        original = obj.get("original_material")
        if IMPORTED_PREVIEW_PROPERTY not in obj and isinstance(original, str) \
                and matching_material_path(obj["xiv_material"], (imported_material_path(obj),)):
            imported = bpy.data.materials.get(original)
            if imported is not None:
                obj[IMPORTED_PREVIEW_PROPERTY] = imported
        obj["xiv_material"] = path
        if "instant_edit_xiv_material" in obj or _context_of(obj):
            obj["instant_edit_xiv_material"] = path
        obj[SLOT_MATERIAL_PROPERTY] = _slot_material(obj).name
        changed.append(obj)
    return changed


def _follow_slots_now():
    try:
        follow_hand_changed_slots(bpy.data.objects)
    except (AttributeError, ReferenceError, RuntimeError, TypeError, ValueError):
        pass
    return None


@persistent
def follow_slots_after_update(_scene, _depsgraph) -> None:
    """Follow material slots changed by hand once a burst of updates settles."""
    if bpy.app.timers.is_registered(_follow_slots_now):
        bpy.app.timers.unregister(_follow_slots_now)
    bpy.app.timers.register(_follow_slots_now, first_interval=0.2)


def stop_following_slots() -> None:
    if bpy.app.timers.is_registered(_follow_slots_now):
        bpy.app.timers.unregister(_follow_slots_now)


def _context_of(obj) -> str:
    """The object's Context, or "" when it is linked to several. Used where the answer only decides what a panel or
    a menu offers; the export path keeps the strict check."""
    try:
        return context_id_for_object(obj)
    except ContextValidationError:
        return ""


def shared_base_contexts(objects) -> dict:
    """Map the Contexts of ``objects`` to (source mod name, collection) when two or
    more of them were imported from the same base model, such as two faces that
    both replace Miqo'te face 2. Other Contexts are left out."""
    context_ids = {_context_of(obj) for obj in objects} - {"", None}
    by_model = defaultdict(dict)
    for collection in bpy.data.collections:
        context_id = _property(collection, "context_id", "")
        if context_id in context_ids:
            game_path = str(_property(collection, "source_game_path", "")).casefold()
            mod_name = _property(collection, "source_mod_name", "") or "Unknown mod"
            by_model[game_path][context_id] = (mod_name, collection)
    return {
        context_id: source
        for contexts in by_model.values() if len(contexts) > 1
        for context_id, source in contexts.items()
    }


def material_sources(group_objects, objects, shared=None) -> list[tuple[str, str]]:
    """Return a mesh group's materials, each with the source mod it comes from.

    The mod is only named while visible Contexts share a base model; it is ""
    otherwise. A material comes from the part's own Context when that Context
    imported it, else from another Context sharing the base that did, which is
    where a mashup takes it from too.
    """
    shared = shared_base_contexts(objects) if shared is None else shared
    imported = {
        context_id: {
            _material_identity_key(path)
            for path in map(imported_material_path, collection.all_objects) if path
        }
        for context_id, (_mod, collection) in shared.items()
    }
    sources = {}
    for obj in sorted(group_objects, key=lambda obj: (
            mesh_ids_from_name(obj)[2], mesh_ids_from_name(obj)[1], obj.name.casefold())):
        path = export_material_path(obj)
        if not path:
            continue
        key = _material_identity_key(path)
        own = _context_of(obj)
        candidates = [own] + [context_id for context_id in shared if context_id != own]
        source = next((context_id for context_id in candidates if key in imported.get(context_id, ())), own)
        sources.setdefault(key, (path, shared.get(source, ("", None))[0]))
    return sorted(sources.values(), key=lambda item: item[0].casefold())


def same_context_objects(objects, group: MaterialGroup) -> list:
    """Keep the objects from the Contexts the group's parts belong to.

    A Context's mod only has its own materials, so another Context's material
    would not load for these parts and would fail a mashup.
    """
    contexts = {_context_of(obj) for obj in group.objects}
    return [obj for obj in objects if _context_of(obj) in contexts]


def material_suggestions(group: MaterialGroup, shared=None) -> list[tuple[str, str]]:
    """Return the group's imported materials first, then its current ones with part counts.

    ``shared`` is shared_base_contexts(): an imported material then names the
    mod it was imported from."""
    shared = shared or {}
    mods = {}
    for obj in group.objects:
        path = imported_material_path(obj)
        if path:
            mods.setdefault(path, shared.get(_context_of(obj), ("", None))[0])
    imported = sorted(mods, key=str.casefold)
    current = _current_material_suggestions(group)
    suggestions = []
    for path in imported:
        usage = next((usage for current_path, usage in current
                      if matching_material_path(current_path, (path,))), "")
        label = f"Imported from {mods[path]}" if mods[path] else "Imported"
        suggestions.append((path, f"{label}, {usage}" if usage else label))
    suggestions.extend(
        (path, usage) for path, usage in current
        if matching_material_path(path, imported) is None)
    return suggestions


def _current_material_suggestions(group: MaterialGroup) -> list[tuple[str, str]]:
    """Return material candidates and per-part usage information for one group."""
    counts = defaultdict(int)
    representatives = {}

    for part_instance in group.part_instances:
        part_materials = set()
        for obj in part_instance.objects:
            path = export_material_path(obj)
            if not path:
                continue
            identity = _material_identity_key(path)
            part_materials.add(identity)
            representatives.setdefault(identity, path)

        for identity in part_materials:
            counts[identity] += 1

    suggestions = []
    for identity, path in sorted(
        representatives.items(),
        key=lambda item: item[1].casefold(),
    ):
        count = counts[identity]
        suffix = "part" if count == 1 else "parts"
        suggestions.append((path, f"{count} {suffix}"))
    return suggestions


def other_group_materials(objects, mesh_index: int) -> list[tuple[str, tuple[int, ...]]]:
    """Return the materials of a model's other mesh groups and the groups using each.

    The material dialog offers these as quick selectors so one group can reuse
    another group's material.  Paths are deduplicated with the same identity
    rules as the group consistency checks and ordered by their first group.
    """
    usage = {}
    for group in group_mesh_objects(objects):
        if group.mesh_index == mesh_index:
            continue
        for path in material_paths(group.objects):
            _path, groups = usage.setdefault(_material_identity_key(path), (path, []))
            groups.append(group.mesh_index)
    return [(path, tuple(groups)) for path, groups in usage.values()]


def matching_material_path(value: str, paths) -> str | None:
    """Return the entry of ``paths`` that ``value`` would export as, if any."""
    try:
        identity = _material_identity_key(normalize_material_path(value))
    except (AttributeError, TypeError, ValueError):
        return None
    return next((path for path in paths if _material_identity_key(path) == identity), None)
