"""Export-time vertex data rules: repair what Blender's join fills in and give each shader the vertex data
vanilla models carry (Knowledge Vault: Textures and Materials/Vertex Colours and UV Sets).

Works on the corner arrays the exporter reads (UVs in file space, colours as bytes, flow as RG colour);
the Blender mesh is never written."""
import re

from dataclasses import dataclass
from functools   import cache

import numpy as np

from bpy.types       import Object
from mathutils       import kdtree
from numpy.typing    import NDArray

from .accessors      import get_xiv_uv_layers
from ..com.helpers   import ZERO_FLOW_COLOUR, zero_flow_colours
from ....properties  import get_settings


WHITE_BYTES  = (255, 255, 255, 255)
ZERO_BYTES   = (0, 0, 0, 0)
NO_WIND      = (0, 0, 0, 255)
IRIS_RIGHT   = (255, 0, 0, 255)
IRIS_LEFT    = (0, 255, 0, 255)
# Red is muscle tone: vanilla faces hold 0 at the neck, and white shows a seam there once the muscle slider isn't at 100.
FACE_SKIN    = (0, 255, 255, 255)
# A UV map Blender fills in (0, 0) is (0, 1) in the file; vanilla writes an unused UV2 as (-1, 2).
FILL_UV      = (0.0, 1.0)
EMPTY_UV2    = (-1.0, 2.0)
# Flow colour along +V (the binormal), vanilla hair's direction (round trip on c0101h0191, 2026-11-09).
HAIR_FLOW_COLOUR = (0.5, 1.0)
_FACE_NAME   = re.compile(r"mt_c\d{4}f\d{4}_", re.IGNORECASE)
_BODY_NAME   = re.compile(r"mt_c\d{4}b\d{4}_", re.IGNORECASE)
# Hair bones: vanilla j_kami_ and j_ex_hNNNN_, and a custom rig's j_ex_hair_NN_ (as instant_edit/hair_rig.py's
# _VANILLA_HAIR_BONE and _BONE_NAME; repeated here because the exporter doesn't import the instant_edit package).
_HAIR_BONE   = re.compile(r"j_kami_|j_ex_h[0-9]{4}_|j_ex_hair_[0-9]{2}_")


@dataclass(frozen=True)
class ShaderInfo:
    package: str = ""
    confirmed: bool = False
    is_face: bool = False
    is_body: bool = False

    @property
    def is_face_skin(self) -> bool:
        return self.is_face and self.package == "skin.shpk"


@dataclass(frozen=True)
class Needs:
    uv2: bool = False
    flow: bool = False
    wind: bool = False


def object_shader(obj: Object) -> ShaderInfo:
    material = obj.material_slots[0].material if obj.material_slots else None
    name = str(obj.get("xiv_material") or (material.name if material else "")).lower()
    package = str(material.get("xiv_shader_package", "") if material else "").lower()
    game_path = str(material.get("xiv_mtrl_game_path", "") if material else "").lower()
    is_face = "/obj/face/" in game_path or bool(_FACE_NAME.search(name))
    is_body = bool(_BODY_NAME.search(name)) and package in ("", "skin.shpk")
    if package:
        return ShaderInfo(package, True, is_face, is_body)
    if "_hir_" in name:
        return ShaderInfo("hair.shpk", False, is_face)
    if "_iri_" in name:
        return ShaderInfo("iris.shpk", False, is_face)
    if is_face and "_fac_" in name:
        return ShaderInfo("skin.shpk", False, True)
    return ShaderInfo("", False, is_face, is_body)


def _copies_uv2(info: ShaderInfo) -> bool:
    """Shaders whose UV2 is a copy of UV1 in vanilla: hair (not brows and lashes) and characterscroll."""
    return (info.package == "hair.shpk" and not info.is_face) or info.package == "characterscroll.shpk"


def _usable_flow(obj: Object) -> bool:
    """The object's xiv_flow has a direction somewhere and isn't all Blender join fill."""
    layer = obj.data.color_attributes.get("xiv_flow")
    if layer is None:
        return False
    values = np.zeros(len(layer.data) * 4, np.float32)
    layer.data.foreach_get("color", values)
    rg = values.reshape(-1, 4)[:, :2]
    if np.all(rg == 1.0) or np.all(rg == 0.0):
        return False
    return not zero_flow_colours(rg).all()


def plan(obj: Object) -> Needs:
    info = object_shader(obj)
    hair = info.package == "hair.shpk" and info.confirmed and not info.is_face
    return Needs(uv2=_copies_uv2(info) and len(get_xiv_uv_layers(obj)) < 2,
                 flow=hair and obj.get("xiv_flow", True) is not False and not _usable_flow(obj),
                 wind=hair and get_settings().hair_wind)


def has_hair_groups(obj: Object) -> bool:
    return any(_HAIR_BONE.match(group.name) for group in obj.vertex_groups)


def _wind_ramp(obj: Object, loop_vertices: NDArray) -> NDArray | None:
    """Vanilla-style wind colour per corner: R = strength x the vertex's share of hair bone weight, so the
    sway (R squared) builds up toward the ends. Vanilla hair is 0 on most vertices with a mean R of 1-47 and
    255 at most; a full 255 on all hanging hair swayed far too much in game (2026-12-11). None when no vertex
    has hair bone weight."""
    hair_groups = {group.index for group in obj.vertex_groups if _HAIR_BONE.match(group.name)}
    if not hair_groups:
        return None
    hair = np.zeros(len(obj.data.vertices), np.float64)
    total = np.zeros(len(obj.data.vertices), np.float64)
    for vertex in obj.data.vertices:
        for element in vertex.groups:
            total[vertex.index] += element.weight
            if element.group in hair_groups:
                hair[vertex.index] += element.weight
    if not np.any(hair > 0.0):
        return None
    share = np.divide(hair, total, out=np.zeros_like(hair), where=total > 0.0)
    ramp = np.zeros((len(share), 4), np.uint8)
    strength = float(np.clip(get_settings().hair_wind_strength, 0.0, 1.0))
    ramp[:, 0] = np.round(255.0 * strength * np.clip(share, 0.0, 1.0))
    ramp[:, 3] = 255
    return ramp[loop_vertices]


def loose_parts(obj: Object, loop_vertices: NDArray) -> NDArray:
    """Part id per corner: corners whose vertices connect through edges share an id."""
    edges = np.zeros(len(obj.data.edges) * 2, np.int64)
    obj.data.edges.foreach_get("vertices", edges)
    a, b = edges[0::2], edges[1::2]
    labels = np.arange(len(obj.data.vertices), dtype=np.int64)
    while True:
        low = np.minimum(labels[a], labels[b])
        updated = labels.copy()
        np.minimum.at(updated, a, low)
        np.minimum.at(updated, b, low)
        updated = updated[updated]
        if np.array_equal(updated, labels):
            break
        labels = updated
    return labels[loop_vertices].astype(np.int32)


def _fill_mask(parts, values: NDArray, fills) -> NDArray:
    """Corners of parts that hold one fill value on every corner; ``parts()`` gives loose_parts' ids,
    asked for only when some corner holds a fill value."""
    mask = np.zeros(len(values), bool)
    filled = [matches for matches in (np.all(values == np.asarray(fill, values.dtype), axis=1) for fill in fills)
              if matches.any()]
    if not filled:
        return mask
    _ids, inverse = np.unique(parts(), return_inverse=True)
    totals = np.bincount(inverse)
    for matches in filled:
        whole = np.bincount(inverse, weights=matches, minlength=len(totals)) == totals
        mask |= whole[inverse]
    return mask


class _Nearest:
    """Nearest authored corner by vertex position, built once per object."""

    def __init__(self, obj: Object):
        self.positions = np.zeros(len(obj.data.vertices) * 3, np.float64)
        obj.data.vertices.foreach_get("co", self.positions)
        self.positions = self.positions.reshape(-1, 3)

    def copy(self, values: NDArray, loop_vertices: NDArray, fill: NDArray) -> None:
        source = np.flatnonzero(~fill)
        vertices, first = np.unique(loop_vertices[source], return_index=True)
        tree = kdtree.KDTree(len(vertices))
        for index, vertex in enumerate(vertices):
            tree.insert(self.positions[vertex], index)
        tree.balance()
        targets, inverse = np.unique(loop_vertices[fill], return_inverse=True)
        found = np.array([tree.find(self.positions[vertex])[1] for vertex in targets], np.int64)
        values[fill] = values[source[first[found]]][inverse]


def _repair(values: NDArray, parts, fills, default, loop_vertices: NDArray, nearest) -> int:
    """Give fill parts their nearest authored value, or ``default`` when nothing is authored; return parts changed."""
    fill = _fill_mask(parts, values, fills)
    if not fill.any():
        return 0
    if fill.all():
        default = np.asarray(default, values.dtype)
        changed = ~np.all(values == default, axis=1)
        values[changed] = default
        return len(np.unique(parts()[changed]))
    nearest().copy(values, loop_vertices, fill)
    return len(np.unique(parts()[fill]))


def apply(obj: Object, loop_vertices: NDArray, uvs: list[NDArray], colours: list[NDArray], flow: NDArray | None,
          uv_count: int, needs: Needs) -> tuple[list[NDArray], list[NDArray], NDArray | None, list[str]]:
    lines: list[str] = []
    info = object_shader(obj)
    parts = cache(lambda: loose_parts(obj, loop_vertices))

    uvs = list(uvs)
    copy_line = "Hair UV2 copied from UV1." if info.package == "hair.shpk" else "UV2 copied from UV1."
    if len(uvs) < 2 and needs.uv2:
        uvs.append(uvs[0].copy())
        lines.append(copy_line)
    elif len(uvs) >= 2 and info.package == "hair.shpk" and not info.is_face:
        fill = _fill_mask(parts, uvs[1], (FILL_UV,))
        if fill.any():
            uvs[1] = uvs[1].copy()
            uvs[1][fill] = uvs[0][fill]
            lines.append(copy_line)
    elif len(uvs) < 2 <= uv_count:
        uvs.append(np.tile(np.asarray(EMPTY_UV2, uvs[0].dtype), (len(uvs[0]), 1)))
    nearest_corner = []

    def nearest():
        if not nearest_corner:
            nearest_corner.append(_Nearest(obj))
        return nearest_corner[0]

    colours = [array.copy() for array in colours]
    if info.package == "iris.shpk":
        # Vanilla irises mark the eye side in vc0: red on +X, green on -X (file X = Blender X); white or black is join fill.
        positions = np.zeros(len(obj.data.vertices) * 3, np.float64)
        obj.data.vertices.foreach_get("co", positions)
        right = positions.reshape(-1, 3)[loop_vertices, 0] >= 0.0
        sides = np.where(right[:, None], np.asarray(IRIS_RIGHT, np.uint8), np.asarray(IRIS_LEFT, np.uint8))
        if not colours:
            colours = [sides]
            lines.append("Set iris side colours.")
        else:
            fill = _fill_mask(parts, colours[0], (WHITE_BYTES, ZERO_BYTES))
            if fill.any():
                colours[0][fill] = sides[fill]
                lines.append("Set iris side colours.")
    elif not colours and info.is_face_skin:
        colours = [np.tile(np.asarray(FACE_SKIN, np.uint8), (len(loop_vertices), 1))]
        lines.append("No vertex colours: set the face's.")
    elif not colours and info.is_body:
        lines.append("No vertex colours: the skin may show seams with the muscle slider.")
    # Only the fill that does harm counts: black vc0 (Blender 5.2) and full-wind vc1 (4.5). Imported models hold
    # whole white vc0 and no-wind vc1 parts of their own (vanilla sample, 2026-11-10).
    repaired = 0
    for index, values in enumerate(colours[:2]):
        fills, default = (((ZERO_BYTES,), FACE_SKIN if info.is_face_skin else WHITE_BYTES) if index == 0
                          else ((WHITE_BYTES,), NO_WIND))
        repaired += _repair(values, parts, fills, default, loop_vertices, nearest)
    if repaired:
        lines.append(f"Repaired joined vertex colours on {repaired} part{'s' if repaired > 1 else ''}.")
    # After the join repair, so the ramp is never taken for fill. A second colour with wind (R or G above 0, the
    # only channels the shaders read) stays, whatever its layer name; one with none (an imported mod hair's
    # vc1 is often 0 everywhere) takes the ramp.
    if needs.wind and len(colours) >= 2 and np.any(colours[1][:, :2]):
        lines.append("Hair has its own wind colours: Hair Wind skipped.")
    elif needs.wind:
        ramp = _wind_ramp(obj, loop_vertices)
        if ramp is None:
            lines.append("No hair bone weights: hair wind skipped.")
        else:
            if not colours:
                colours = [np.full((len(loop_vertices), 4), 255, np.uint8)]
            colours[1:2] = [ramp]
            lines.append("Added hair wind.")

    if flow is not None and "xiv_flow" in obj.data.color_attributes and obj.get("xiv_flow", True):
        flow = flow.copy()
        repaired = _repair(flow, parts, ((1.0, 1.0), (0.0, 0.0)), ZERO_FLOW_COLOUR, loop_vertices, nearest)
        if repaired:
            lines.append(f"Repaired joined flow on {repaired} part{'s' if repaired > 1 else ''}.")
    if flow is not None and needs.flow:
        flow = np.tile(np.asarray(HAIR_FLOW_COLOUR, flow.dtype), (len(flow), 1))
        lines.append("Added hair flow.")

    return uvs, colours, flow, lines
