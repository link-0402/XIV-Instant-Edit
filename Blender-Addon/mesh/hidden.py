"""Cut away what other meshes cover, like skin under a top.

How much of a point shows is measured with rays over the hemisphere around its
normal, spread so that each stands for the same share of the light the point
would get: straight above counts most, grazing directions hardly. A point is
covered when less than a few percent of them get out. A pinhole between two
pieces of gear or a sliver at a grazing angle doesn't keep skin, while gear
that stands off the body, like a ruffle or lapel, has to reach about three
times its height past a point to cover it. The rules follow how the game draws
a model:

- Faces with the vertex's own material don't cover it, so skin parts don't
  hide each other's folds. Only where gear covers it from at least half the
  directions does the body block the rest: skin under the bust of a loose top
  shows nowhere, though rays through the body find the way out at the waist.
  The inside of the body blocks as well, as the open waist of a top's body is
  filled by the legs in game.
  Self Only instead tests a mesh against its own faces alone, for layers
  inside one mesh.
- A face whose material culls backfaces covers only with its front, so a ray
  passes through it from behind. Faces without a material cover with their
  front too. A vertex of a face drawn from both sides (no culling, or no
  material) must be covered on both sides.
- A face covers where its material is at least 90% opaque. When an image's
  alpha drives the material's Alpha, directly or through math nodes like the
  material preview's alpha test, a ray that hits the face reads that image
  where it hits, so a top's opaque parts cover the skin and its sheer parts
  don't. Gear the game draws solid because its material has no alpha
  threshold covers everywhere, whatever an older import drew. A mesh marked
  for transparency sorting, a Transparent BSDF or an alpha the test cannot
  follow covers nothing.
- Surfaces closer to a vertex than a small tolerance do not cover it, so a
  mesh lying on a copy of itself (a mannequin, a Backfaces duplicate) survives.
- The test uses each mesh in the rest pose, without modifiers, with its shape
  keys mixed as Blender shows them: a devkit body is tested in the shape it
  shows, not its basis. Keys an export turns off (kept shp_ keys, keys a send
  turned on for the game) are left out, as the exported model has them off.
  Each shp_ shape key is another state of the scene, with the key blended in
  fully on every mesh that has it; a vertex must be covered in every state.

The covered area is cleaned of specks and cut off a fixed distance (the margin)
under the edge of what covers it, as animations move the cover against what it
covers. The cut runs through the faces instead of around them, so its line is
as smooth as the edge of the cover; weights, UVs, colours, shape keys and
normals are interpolated along it.
"""

from __future__ import annotations

from dataclasses import dataclass
import json
import math

import bmesh
import numpy as np
from mathutils import Vector
from mathutils.bvhtree import BVHTree
from mathutils.geometry import barycentric_transform

from ..instant_edit.context import try_mesh_ids_from_name
from ..instant_edit.material_preview import drawn_solid
from .shapes import group_weights


# How far under the edge of a cover the cut runs, in metres.
MARGIN = 0.005
# The share of a point's hemisphere, weighted by the angle, that may show before it counts as uncovered.
_COVERED = 0.03
_RAYS = 128
# Specks smaller than this (square metres) follow what surrounds them. An uncovered one only when hardly any of it shows.
_SPECK = 4e-4
_FAINT = 0.12
# The share gear may leave open for the body itself to cover the rest.
_FOLD = 0.5
# How many times the search for a cover's edge halves the mesh edge it crosses.
_HALVINGS = 5
# A cut this close to a vertex, as a share of the edge, goes through the vertex instead.
_SNAP = 0.15
# A ray that passes through this many culled backfaces counts as escaped.
_MAX_HOPS = 64
# Relative to the size of the scene: the step past a surface a ray continues
# from, and the distance within which a surface does not cover a vertex.
_STEP = 1e-6
_TOLERANCE = 1e-4
# What a face hides: nothing, what lies behind its front, or both sides.
_BLOCKS_NOTHING, _BLOCKS_FRONT, _BLOCKS_BOTH = 0, 1, 2
# Behind a 90% opaque texel the skin shows at a tenth of its strength at most.
_MIN_OPACITY = 0.9


def _divide(a, b):
    """Blender's Math node divide: zero where the divisor is zero."""
    a, b = np.broadcast_arrays(np.asarray(a, dtype=np.float32), np.asarray(b, dtype=np.float32))
    return np.divide(a, b, out=np.zeros(a.shape, dtype=np.float32), where=b != 0)


# The Math nodes an opacity image may pass through on its way to Alpha.
_MATH = {
    "GREATER_THAN": lambda a, b: np.greater(a, b).astype(np.float32),
    "LESS_THAN": lambda a, b: np.less(a, b).astype(np.float32),
    "MULTIPLY": np.multiply,
    "DIVIDE": _divide,
    "ADD": np.add,
    "SUBTRACT": np.subtract,
    "MINIMUM": np.minimum,
    "MAXIMUM": np.maximum,
}


def _hemisphere(count: int) -> np.ndarray:
    """Unit vectors over the hemisphere around +Z, evenly spread by the cosine of their
    angle to it. Neighbours in the list lie far apart, so the first few already cover it.
    Every other one mirrors the last, so both sides of a body are cut alike."""
    vectors = []
    for index in range(count // 2):
        share, fraction, bits = 0.0, 0.5, index
        while bits:
            share += fraction * (bits & 1)
            bits >>= 1
            fraction /= 2.0
        share += 1.0 / count
        turn = math.pi * ((index + 0.5) * 0.6180339887498949 % 1.0)
        x, y, z = math.sqrt(share) * math.cos(turn), math.sqrt(share) * math.sin(turn), math.sqrt(1.0 - share)
        vectors += [(x, y, z), (x, -y, z)]
    return np.array(vectors)


def export_off_keys(obj) -> frozenset[str]:
    """The shape keys an export turns off before it writes the mesh (see
    SceneHandler.prepare_scene): the shp_ keys it keeps, which the game applies
    itself, and the keys a character send turned on because the game had them on."""
    from ..instant_edit.character import game_shape_keys
    from ..io.model import exportable_shape_keys
    from ..properties import get_settings
    off = {key.name for key in game_shape_keys(obj)}
    if obj.data.shape_keys is not None and get_settings().keep_shapekeys:
        off.update(key.name for key in exportable_shape_keys(obj))
    return frozenset(off)


def shape_positions(obj, extra_key: str = "", off: frozenset[str] = frozenset(),
                    weights: dict | None = None) -> np.ndarray:
    """The object's local vertex positions as Blender shows them from its shape
    keys (each key's value, mute, relative key and vertex group, or the pinned
    key alone), the keys in ``off`` left out and ``extra_key`` blended in fully.
    With keys in ``off`` nothing is pinned, as in an export (export.py's _unpinned).
    ``weights`` caches vertex group weights between calls on the same object."""
    keys = obj.data.shape_keys
    count = len(obj.data.vertices)
    if keys is None or not keys.use_relative:
        co = np.empty(count * 3, dtype=np.float64)
        obj.data.vertices.foreach_get("co", co)
        return co.reshape(-1, 3)
    blocks = keys.key_blocks
    coordinates = {}
    if weights is None:
        weights = {}

    def co(block):
        if block.name not in coordinates:
            values = np.empty(count * 3, dtype=np.float64)
            block.data.foreach_get("co", values)
            coordinates[block.name] = values.reshape(-1, 3)
        return coordinates[block.name]

    pinned = obj.active_shape_key if obj.show_only_shape_key and not off else None
    if pinned is not None and not extra_key:
        # Blender's shape lock: the pinned key alone, the reference key while it is muted,
        # and limited by its vertex group against the reference key.
        reference = keys.reference_key or blocks[0]
        if pinned.mute:
            pinned = reference
        shown = co(pinned).copy()
        limit = group_weights(obj, pinned.vertex_group, weights) if pinned != reference else None
        if limit is not None:
            base = co(reference)
            shown = base + (shown - base) * limit[:, None]
        return shown
    mix = co(blocks[0]).copy()
    for key in blocks[1:]:
        if key.name == extra_key:
            blend = 1.0
        elif key.mute or key.name in off:
            continue
        else:
            blend = key.value
        if blend == 0.0:
            continue
        offset = (co(key) - co(key.relative_key)) * blend
        limit = group_weights(obj, key.vertex_group, weights)
        mix += offset if limit is None else offset * limit[:, None]
    return mix


def _unit(vectors: np.ndarray) -> np.ndarray:
    lengths = np.linalg.norm(vectors, axis=1, keepdims=True)
    return np.divide(vectors, lengths, out=np.zeros_like(vectors), where=lengths > 0)


def _surface_normals(positions: np.ndarray, triangles: np.ndarray, count: int) -> np.ndarray:
    """Per vertex, the area-weighted normal of its triangles at ``positions``."""
    corners = positions[triangles]
    faces = np.cross(corners[:, 1] - corners[:, 0], corners[:, 2] - corners[:, 0])
    normals = np.zeros((count, 3))
    for corner in range(3):
        np.add.at(normals, triangles[:, corner], faces)
    return _unit(normals)


def _turned(normals: np.ndarray, before: np.ndarray, after: np.ndarray) -> np.ndarray:
    """``normals`` turned by how each vertex's surface normal turned from
    ``before`` to ``after``, keeping their lengths."""
    lengths = np.linalg.norm(normals, axis=1, keepdims=True)
    return _unit(_unit(normals) + after - before) * lengths


def shape_key_states(obj, off: frozenset[str] = frozenset(), weights: dict | None = None) -> dict[str, np.ndarray]:
    """The object's shp_ shape keys, which the game applies, as local vertex
    positions: the exported shape (``off`` left out) with that key blended in fully.
    ``weights`` caches vertex group weights (see shape_positions)."""
    keys = obj.data.shape_keys
    if keys is None or not keys.use_relative:
        return {}
    if weights is None:
        weights = {}
    return {key.name: shape_positions(obj, key.name, off, weights)
            for key in keys.key_blocks[1:] if key.name.startswith("shp")}


@dataclass
class _Opacity:
    """Where a material's opacity image hides what lies behind it."""

    # One byte per texel, rows from the bottom like Blender's pixels: 1 hides.
    hides_at: bytes
    width: int
    height: int
    extension: str
    # The UV map the image node reads; empty for the mesh's active render map.
    uv_map: str

    def hides(self, u: float, v: float) -> bool:
        if not (math.isfinite(u) and math.isfinite(v)):
            return False
        if self.extension == "REPEAT":
            u, v = u % 1.0, v % 1.0
        elif self.extension == "CLIP" and not (0.0 <= u <= 1.0 and 0.0 <= v <= 1.0):
            return False
        x = min(max(int(u * self.width), 0), self.width - 1)
        y = min(max(int(v * self.height), 0), self.height - 1)
        return bool(self.hides_at[y * self.width + x])


def _opacity_source(alpha):
    """The image node whose alpha feeds the ``alpha`` socket and the Math steps
    on the way (nearest Alpha first), or None for anything else."""
    steps = []
    socket = alpha
    for _depth in range(32):
        if not socket.is_linked:
            return None
        link = socket.links[0]
        node = link.from_node
        if node.type == "REROUTE":
            socket = node.inputs[0]
        elif node.type == "TEX_IMAGE":
            return (node, steps) if link.from_socket.name == "Alpha" else None
        elif node.type == "MATH" and node.operation in _MATH:
            operands = (node.inputs[0], node.inputs[1])
            linked = [index for index, operand in enumerate(operands) if operand.is_linked]
            if len(linked) != 1:
                return None
            index = linked[0]
            steps.append((node.operation, index, float(operands[1 - index].default_value), node.use_clamp))
            socket = operands[index]
        else:
            return None
    return None


def _read_opacity(node, steps) -> _Opacity | None:
    image = node.image
    vector = node.inputs["Vector"]
    uv_map = ""
    if vector.is_linked:
        source = vector.links[0].from_node
        if source.type != "UVMAP":
            return None
        uv_map = source.uv_map
    width, height = image.size if image is not None else (0, 0)
    if not width or not height:
        return None
    channels = image.channels
    if channels == 4:
        pixels = np.empty(width * height * 4, dtype=np.float32)
        image.pixels.foreach_get(pixels)
        values = pixels[3::4].copy()
        del pixels
    else:
        values = np.ones(width * height, dtype=np.float32)
    for operation, index, constant, clamp in reversed(steps):
        values = _MATH[operation](*((values, constant) if index == 0 else (constant, values)))
        if clamp:
            values = np.clip(values, 0.0, 1.0)
    opaque = (np.asarray(values) >= _MIN_OPACITY).reshape(height, width)
    # Filtering blends a texel with its neighbours, so one next to a
    # see-through texel does not count.
    hides_at = opaque.copy()
    for axis in (0, 1):
        for shift in (-1, 1):
            hides_at &= np.roll(opaque, shift, axis=axis)
    return _Opacity(hides_at.tobytes(), width, height, node.extension, uv_map)


def material_cover(material) -> bool | _Opacity:
    """Where a material hides what lies behind it: everywhere (True), nowhere
    (False), or where an opacity image says."""
    if material is None:
        return True
    shader_package = str(material.get("xiv_shader_package", ""))
    # The eye occlusion shell only shades the eyes, whatever older imports drew.
    if shader_package.casefold() == "characterocclusion.shpk":
        return False
    # Older imports drew gear without an alpha threshold see-through.
    try:
        constants = json.loads(str(material.get("xiv_shader_constants", "[]")))
        if shader_package and isinstance(constants, list) and drawn_solid(
                shader_package, [constant for constant in constants if isinstance(constant, dict)]):
            return True
    except (TypeError, ValueError):
        pass
    tree = material.node_tree
    nodes = list(tree.nodes) if tree is not None else []
    if any(node.type == "BSDF_TRANSPARENT" for node in nodes):
        return False
    principled = [node for node in nodes if node.type == "BSDF_PRINCIPLED"]
    if not principled:
        return getattr(material, "surface_render_method", "") != "BLENDED"
    cover = True
    for node in principled:
        alpha = node.inputs.get("Alpha")
        if alpha is None:
            continue
        if not alpha.is_linked:
            if alpha.default_value < _MIN_OPACITY:
                return False
            continue
        source = _opacity_source(alpha)
        opacity = _read_opacity(*source) if source is not None else None
        if opacity is None or cover is not True:
            return False
        cover = opacity
    return cover


def material_key(material) -> str | None:
    """The material's name without the .001 Blender adds to a second import of it."""
    if material is None:
        return None
    base, dot, suffix = material.name.rpartition(".")
    return base if dot and len(suffix) == 3 and suffix.isdigit() else material.name


def mesh_lod(obj) -> int | None:
    """The LOD an Instant Edit part name gives, or None for other meshes."""
    ids = try_mesh_ids_from_name(obj)
    return None if ids is None else ids[2]


@dataclass
class _Mesh:
    """One object's triangles, normals and positions in world space."""

    obj: object
    matrix: np.ndarray
    basis: np.ndarray
    states: dict[str, np.ndarray]
    # Per vertex: the average of its corner normals in world space, and
    # whether a face using it is drawn from both sides.
    normals: np.ndarray
    two_sided: np.ndarray
    triangles: np.ndarray
    # The vertex of each face corner, the first corner of each face and its corner count.
    loop_vertices: np.ndarray
    polygon_starts: np.ndarray
    polygon_sizes: np.ndarray
    edges: np.ndarray
    # Per triangle: what it hides (_BLOCKS_*) and the material_key of its material.
    blocks: np.ndarray
    materials: list
    # Per triangle: the index into ``opacities`` of the image that says where
    # it hides, or -1 where all of it does. Each entry has its triangles' UVs.
    opacity_index: np.ndarray
    opacities: list[tuple[_Opacity, np.ndarray]]

    @classmethod
    def read(cls, obj, covers: dict) -> "_Mesh":
        """``covers`` caches material_cover per material across meshes."""
        mesh = obj.data
        mesh.calc_loop_triangles()
        count = len(mesh.vertices)
        off = export_off_keys(obj)
        # Vertex group weights, read once for the basis and every shp_ state.
        weights = {}
        basis = shape_positions(obj, off=off, weights=weights)
        triangles = np.empty(len(mesh.loop_triangles) * 3, dtype=np.int64)
        mesh.loop_triangles.foreach_get("vertices", triangles)
        triangles = triangles.reshape(-1, 3)
        triangle_loops = np.empty(len(mesh.loop_triangles) * 3, dtype=np.int64)
        mesh.loop_triangles.foreach_get("loops", triangle_loops)
        triangle_loops = triangle_loops.reshape(-1, 3)
        polygons = np.empty(len(mesh.loop_triangles), dtype=np.int64)
        mesh.loop_triangles.foreach_get("polygon_index", polygons)
        loop_vertices = np.empty(len(mesh.loops), dtype=np.int64)
        mesh.loops.foreach_get("vertex_index", loop_vertices)
        polygon_starts = np.empty(len(mesh.polygons), dtype=np.int64)
        mesh.polygons.foreach_get("loop_start", polygon_starts)
        polygon_sizes = np.empty(len(mesh.polygons), dtype=np.int64)
        mesh.polygons.foreach_get("loop_total", polygon_sizes)
        edges = np.empty(len(mesh.edges) * 2, dtype=np.int64)
        mesh.edges.foreach_get("vertices", edges)
        matrix = np.array(obj.matrix_world, dtype=np.float64)
        corner_normals = np.empty(len(mesh.loops) * 3, dtype=np.float64)
        mesh.corner_normals.foreach_get("vector", corner_normals)
        normals = np.zeros((count, 3))
        np.add.at(normals, loop_vertices, corner_normals.reshape(-1, 3))
        stored = np.empty(count * 3, dtype=np.float64)
        mesh.vertices.foreach_get("co", stored)
        stored = stored.reshape(-1, 3)
        if not np.array_equal(basis, stored):
            # The corner normals are the stored shape's: turn each by how the
            # shape keys turn its surface, so the cone faces out of the shape tested.
            normals = _turned(normals, _surface_normals(stored, triangles, count),
                              _surface_normals(basis, triangles, count))
        # Normals follow the inverse transpose, which keeps them pointing out
        # of a scaled or mirrored mesh. The pseudo-inverse also takes a mesh
        # scaled flat to zero, which a plain inverse refuses.
        normals = normals @ np.linalg.pinv(matrix[:3, :3])
        if np.linalg.det(matrix[:3, :3]) < 0:
            # Blender draws a mirrored object with its faces turned back
            # around; do the same so the world-space normals point outwards.
            triangles = triangles[:, (0, 2, 1)]
            triangle_loops = triangle_loops[:, (0, 2, 1)]
        # A material index past the last slot draws with no material.
        slots = [slot.material for slot in obj.material_slots] + [None]
        transparent = bool(obj.get("xiv_transparency", False))
        slot_covers = []
        uv_corners: dict[str, np.ndarray | None] = {}
        opacities = []
        slot_opacity = []
        for material in slots:
            key = material.as_pointer() if material is not None else None
            if key not in covers:
                covers[key] = material_cover(material)
            cover = covers[key]
            index = -1
            if isinstance(cover, _Opacity):
                layer = mesh.uv_layers.get(cover.uv_map) if cover.uv_map else next(
                    (layer for layer in mesh.uv_layers if layer.active_render), None)
                if layer is not None and layer.name not in uv_corners:
                    uv = np.empty(len(mesh.loops) * 2, dtype=np.float64)
                    layer.data.foreach_get("uv", uv)
                    uv_corners[layer.name] = uv.reshape(-1, 2)[triangle_loops]
                if layer is None:
                    cover = False
                else:
                    index = len(opacities)
                    opacities.append((cover, uv_corners[layer.name]))
            slot_covers.append(cover)
            slot_opacity.append(index)
        slot_blocks = np.array([
            _BLOCKS_NOTHING if transparent or cover is False
            else _BLOCKS_FRONT if material is None or material.use_backface_culling
            else _BLOCKS_BOTH
            for material, cover in zip(slots, slot_covers)
        ], dtype=np.int8)
        polygon_material = np.zeros(len(mesh.polygons), dtype=np.int64)
        mesh.polygons.foreach_get("material_index", polygon_material)
        polygon_material = np.minimum(polygon_material, len(slots) - 1)
        material_index = polygon_material[polygons]
        slot_keys = [material_key(material) for material in slots]
        # Faces without a material are drawn from both sides too.
        slot_culled = np.array([material is not None and material.use_backface_culling for material in slots])
        two_sided = np.zeros(count, dtype=bool)
        two_sided[loop_vertices[~slot_culled[np.repeat(polygon_material, polygon_sizes)]]] = True
        return cls(obj, matrix, basis, shape_key_states(obj, off, weights), normals, two_sided, triangles,
                   loop_vertices, polygon_starts, polygon_sizes, edges.reshape(-1, 2),
                   slot_blocks[material_index], [slot_keys[index] for index in material_index.tolist()],
                   np.array(slot_opacity, dtype=np.int64)[material_index], opacities)

    def world(self, local: np.ndarray) -> np.ndarray:
        return local @ self.matrix[:3, :3].T + self.matrix[:3, 3]

    def own_materials(self) -> frozenset:
        """The materials its faces use."""
        return frozenset(self.materials)


class _Scene:
    """The covering triangles of one scene state in a BVH tree."""

    def __init__(self, meshes: list[_Mesh], positions: list[np.ndarray], extent: float, own: frozenset):
        """``own`` has the material_key of the targets' own faces."""
        points = []
        triangles = []
        self.blocks = []
        self.own = []
        # Per triangle: None where all of it hides, else its opacity image,
        # corners and UVs for reading the image where a ray hits.
        self.textures = []
        offset = 0
        for mesh, world in zip(meshes, positions):
            chosen = np.flatnonzero(mesh.blocks != _BLOCKS_NOTHING)
            self.own += [mesh.materials[triangle] in own for triangle in chosen.tolist()]
            points.append(world)
            triangles.append(mesh.triangles[chosen] + offset)
            self.blocks += mesh.blocks[chosen].tolist()
            for triangle in chosen.tolist():
                index = mesh.opacity_index[triangle]
                if index < 0:
                    self.textures.append(None)
                    continue
                opacity, uvs = mesh.opacities[index]
                corners = [Vector(point) for point in world[mesh.triangles[triangle]].tolist()]
                uv = [Vector((u, v, 0.0)) for u, v in uvs[triangle].tolist()]
                self.textures.append((opacity, *corners, *uv))
            offset += len(world)
        co = np.concatenate(points) if points else np.zeros((0, 3))
        faces = np.concatenate(triangles) if triangles else np.zeros((0, 3), dtype=np.int64)
        self.tree = BVHTree.FromPolygons(co.tolist(), faces.tolist(), all_triangles=True)
        self.step = max(extent * _STEP, 1e-7)
        self.tolerance = max(extent * _TOLERANCE, self.step * 2)

    def escapes(self, point: Vector, direction: Vector) -> int:
        """What a viewer far away along ``direction`` sees of ``point``: 0 when gear covers
        it, 1 when only its own mesh does, 2 when nothing does."""
        ray_cast = self.tree.ray_cast
        blocks = self.blocks
        own = self.own
        seen = 2
        textures = self.textures
        step = direction * self.step
        origin = point + step
        travelled = self.step
        for _hop in range(_MAX_HOPS):
            location, normal, index, distance = ray_cast(origin, direction)
            if location is None:
                return seen
            travelled += distance
            # The viewer looks back along the ray, so it sees the front of a
            # surface whose normal points along the ray.
            if travelled > self.tolerance and (own[index] or blocks[index] == _BLOCKS_BOTH or normal.dot(direction) > 0.0):
                texture = textures[index]
                hides = texture is None
                if not hides:
                    uv = barycentric_transform(location, *texture[1:])
                    hides = texture[0].hides(uv.x, uv.y)
                if hides and not own[index]:
                    return 0
                if hides:
                    seen = 1
            origin = location + step
            travelled += self.step
        return seen

    def openness(self, point: np.ndarray, normal: np.ndarray, rays: np.ndarray, two_sided: bool,
                 enough: float) -> float:
        """The share of ``rays``, turned to point along ``normal``, that nothing covers. For a
        vertex drawn from both sides, that of the more open side. Stops counting at ``enough``.
        The point's own mesh covers only where gear leaves at most _FOLD open."""
        length = float(np.linalg.norm(normal))
        if length == 0.0:
            return 1.0
        normal = normal / length
        side = np.cross(normal, (1.0, 0.0, 0.0) if abs(normal[0]) < 0.9 else (0.0, 1.0, 0.0))
        side /= np.linalg.norm(side)
        # Mirroring the scene left to right mirrors these too: only the second axis turns around.
        directions = rays @ np.stack((side, np.cross(normal, side), normal))
        origin = Vector(point.tolist())
        most = 0
        limit, fold = enough * len(rays), _FOLD * len(rays)
        for chosen in ((directions, -directions) if two_sided else (directions,)):
            free = past_gear = 0
            for direction in chosen.tolist():
                seen = self.escapes(origin, Vector(direction))
                free += seen == 2
                past_gear += seen > 0
                if free >= limit or past_gear > fold:
                    break
            most = max(most, past_gear if past_gear > fold else free)
        return most / len(rays)


class _Target:
    """One mesh whose covered parts may go, with its vertices welded at seams."""

    def __init__(self, mesh: _Mesh):
        self.mesh = mesh
        points, first, weld = np.unique(mesh.basis, axis=0, return_index=True, return_inverse=True)
        self.weld = weld.ravel()
        # One vertex per welded position, and the welded normal and sides there.
        self.first = first
        self.points = mesh.world(points)
        self.normals = np.zeros((len(points), 3))
        np.add.at(self.normals, self.weld, mesh.normals)
        self.two_sided = np.zeros(len(points), dtype=bool)
        np.logical_or.at(self.two_sided, self.weld, mesh.two_sided)
        # How much of each point shows, the most of any scene state.
        self.open = np.zeros(len(points))

        self.triangles = self.weld[mesh.triangles]
        # The triangles' sides, the diagonals of larger faces included.
        sides = np.sort(np.concatenate([self.triangles[:, pair] for pair in ((0, 1), (1, 2), (2, 0))]), axis=1)
        self.edges, uses = np.unique(sides[sides[:, 0] != sides[:, 1]], axis=0, return_counts=True)
        self.open_edges = self.edges[uses == 1]
        corners = self.points[self.triangles]
        areas = np.linalg.norm(np.cross(corners[:, 1] - corners[:, 0], corners[:, 2] - corners[:, 0]), axis=1) / 6.0
        self.areas = np.zeros(len(points))
        for corner in range(3):
            np.add.at(self.areas, self.triangles[:, corner], areas)

    def smoothed(self, values: np.ndarray, rounds: int) -> np.ndarray:
        """``values`` evened out between neighbours. The mesh's open edge keeps its own, so
        it still matches the part it continues in."""
        still = np.zeros(len(self.points), dtype=bool)
        still[self.open_edges] = True
        first, second = self.edges.T
        count = np.bincount(self.edges.ravel(), minlength=len(self.points))
        still |= count == 0
        for _round in range(rounds):
            total = np.bincount(first, values[second], len(values)) + np.bincount(second, values[first], len(values))
            mean = np.divide(total, count, out=np.zeros(len(values)), where=count > 0)
            values = np.where(still, values, (values + mean) / 2.0)
        return values

    def _areas(self, chosen: np.ndarray):
        """The connected areas of the ``chosen`` points that border others, as (points, size)."""
        label = np.arange(len(self.points))
        inside = self.edges[chosen[self.edges[:, 0]] & chosen[self.edges[:, 1]]]
        while len(inside):
            lowest = label.copy()
            np.minimum.at(lowest, inside[:, 0], label[inside[:, 1]])
            np.minimum.at(lowest, inside[:, 1], label[inside[:, 0]])
            lowest = lowest[lowest]
            if np.array_equal(lowest, label):
                break
            label = lowest
        crossing = self.edges[chosen[self.edges[:, 0]] != chosen[self.edges[:, 1]]].ravel()
        for area in np.unique(label[crossing[chosen[crossing]]]).tolist():
            points = np.flatnonzero(chosen & (label == area))
            yield points, float(self.areas[points].sum())

    def drop_specks(self) -> None:
        """Let specks follow what surrounds them: spots that hardly show, then covered ones."""
        for points, size in list(self._areas(self.open >= _COVERED)):
            if size < _SPECK and self.open[points].max() < _FAINT:
                self.open[points] = 0.0
        for points, size in list(self._areas(self.open < _COVERED)):
            if size < _SPECK:
                self.open[points] = 2.0 * _COVERED

    def crossings(self) -> np.ndarray:
        """The edges from a covered point to one that shows, as (covered, showing) rows."""
        hidden = self.open < _COVERED
        first, second = self.edges.T
        return np.concatenate((self.edges[hidden[first] & ~hidden[second]], self.edges[hidden[second] & ~hidden[first]][:, ::-1]))

    def side(self, uncovered: bool, shares: dict) -> list[list[tuple]]:
        """The parts of the triangles that show, or that don't, as polygons. ``shares`` has
        how far along each of the ``crossings`` the cover ends."""
        shows = self.open >= _COVERED
        points = self.points
        polygons = []
        for triangle, sides in zip(self.triangles.tolist(), shows[self.triangles].tolist()):
            if uncovered not in sides:
                continue
            polygon = []
            for corner in range(3):
                here, there = triangle[corner], triangle[corner - 2]
                if sides[corner] == uncovered:
                    polygon.append(points[here])
                if sides[corner] != sides[corner - 2]:
                    covered, showing = (there, here) if sides[corner] else (here, there)
                    share = shares[covered, showing]
                    polygon.append(points[covered] * (1.0 - share) + points[showing] * share)
            polygons.append([tuple(point.tolist()) for point in polygon])
        return polygons

    def excess(self, shown: BVHTree | None, covered: BVHTree | None, margin: float) -> np.ndarray:
        """Per point, how far it lies inside what stays: ``margin`` minus the distance to
        the nearest point that shows, which counts as negative for points that show."""
        hidden = self.open < _COVERED
        result = np.where(hidden, -np.inf, np.inf)
        if shown is None or covered is None:
            return result
        for index, point in enumerate(self.points.tolist()):
            tree = shown if hidden[index] else covered
            distance = tree.find_nearest(Vector(point))[3]
            result[index] = margin - distance if hidden[index] else margin + distance
        # Rounds the line off, but always keeps the nearer part of the margin.
        result = np.maximum(self.smoothed(result, 6), result - 0.6 * margin)
        for points, size in list(self._areas(result < 0.0)):
            if size < _SPECK:
                result[points] = margin + 1.0
        return result


def _polygon_tree(polygons: list[list[tuple]]) -> BVHTree | None:
    if not polygons:
        return None
    points = [point for polygon in polygons for point in polygon]
    faces, start = [], 0
    for polygon in polygons:
        faces.append(tuple(range(start, start + len(polygon))))
        start += len(polygon)
    return BVHTree.FromPolygons(points, faces)


def _state_positions(mesh: _Mesh, state: str | None) -> np.ndarray:
    local = mesh.states.get(state, mesh.basis) if state else mesh.basis
    return mesh.world(local)


def _state_moves(meshes: list[_Mesh], state: str) -> bool:
    return any(state in mesh.states and not np.array_equal(mesh.states[state], mesh.basis) for mesh in meshes)


def covered_excess(targets, occluders=None, *, margin: float = MARGIN, progress=None) -> dict:
    """Map each target's mesh to a number per vertex for ``remove_covered``: negative
    where other meshes cover it more than ``margin`` metres from what shows.

    ``occluders`` are the meshes that can cover the targets besides the targets
    themselves, whose own faces cover folds only (see the module's rules); None means
    each target is tested against its own faces alone. A target only counts
    meshes of its own LOD among the occluders, and meshes without an Instant Edit
    name as every LOD (and as LOD 0 when they are the targets). ``progress`` is
    called with the fraction done.

    The result has one entry per mesh datablock, keyed by one of the objects
    using it: a vertex of a mesh several objects show must be covered in each.
    """
    targets = list(dict.fromkeys(obj for obj in targets if obj.type == "MESH"))
    if occluders is not None:
        occluders = [obj for obj in dict.fromkeys(occluders) if obj.type == "MESH"]
        shared = {obj.data.as_pointer() for obj in targets}
        targets += [obj for obj in occluders if obj.data.as_pointer() in shared and obj not in targets]
    read = {}
    covers = {}

    def mesh_of(obj) -> _Mesh:
        if obj not in read:
            read[obj] = _Mesh.read(obj, covers)
        return read[obj]

    # Each test: the targets, the meshes that may cover them, and the
    # targets' own materials.
    tests = []
    if occluders is None:
        tests = [([obj], [obj], frozenset()) for obj in targets]
    else:
        by_scene: dict = {}
        for obj in targets:
            lod = mesh_lod(obj) or 0
            by_scene.setdefault((lod, mesh_of(obj).own_materials()), []).append(obj)
        for (lod, materials), group in by_scene.items():
            others = [obj for obj in occluders if obj not in group and mesh_lod(obj) in {lod, None}]
            tests.append((group, group + others, materials))

    plan = []
    for group, members, own in tests:
        meshes = [mesh_of(obj) for obj in members]
        states = [None] + sorted({name for mesh in meshes for name in mesh.states if _state_moves(meshes, name)})
        plan.append((group, meshes, own, states))
    search_targets = {obj: _Target(read[obj]) for group, *_rest in plan for obj in group}
    total = sum(len(search_targets[obj].first) * len(states) for group, _m, _i, states in plan for obj in group) or 1
    done = 0
    rays = _hemisphere(_RAYS)

    result = {}
    for group, meshes, own, states in plan:
        corners = np.concatenate([mesh.world(mesh.basis) for mesh in meshes if len(mesh.basis)] or [np.zeros((1, 3))])
        extent = float(np.linalg.norm(corners.max(axis=0) - corners.min(axis=0)))
        index = {id(mesh): position for position, mesh in enumerate(meshes)}
        parts = [search_targets[obj] for obj in group]
        scenes = []
        for state in states:
            positions = [_state_positions(mesh, state) for mesh in meshes]
            scene = _Scene(meshes, positions, extent, own)
            scenes.append((scene, [positions[index[id(target.mesh)]][target.first] for target in parts]))
            for target, world in zip(parts, scenes[-1][1]):
                for count, position in enumerate(np.flatnonzero(target.open < _FAINT).tolist()):
                    target.open[position] = max(target.open[position], scene.openness(
                        world[position], target.normals[position], rays, target.two_sided[position], _FAINT))
                    if progress is not None and count % 256 == 255:
                        progress(min((done + count) / total, 1.0))
                done += len(target.first)

        # Where the cover ends along the edges it crosses, in the state that shows the most.
        shares = []
        for part, target in enumerate(parts):
            target.drop_specks()
            crossings = target.crossings()
            ends = np.ones(len(crossings))
            for scene, worlds in scenes:
                world = worlds[part]
                for row, (covered, showing) in enumerate(crossings.tolist()):
                    low, high = 0.0, ends[row]
                    for _halving in range(_HALVINGS):
                        middle = (low + high) / 2.0
                        if scene.openness(world[covered] * (1.0 - middle) + world[showing] * middle,
                                          target.normals[covered] * (1.0 - middle) + target.normals[showing] * middle,
                                          rays, target.two_sided[covered] and target.two_sided[showing], _COVERED) < _COVERED:
                            low = middle
                        else:
                            high = middle
                    ends[row] = high
            shares.append(dict(zip(map(tuple, crossings.tolist()), ends.tolist())))
        # Parts of one body share the distances, so the cut runs on from one into the next.
        shown, covered = (_polygon_tree([polygon for target, ends in zip(parts, shares) for polygon in target.side(uncovered, ends)])
                          for uncovered in (True, False))
        for obj, target in zip(group, parts):
            found = target.excess(shown, covered, margin)[target.weld]
            key = obj.data.as_pointer()
            owner, other = result.get(key, (obj, None))
            result[key] = (owner, found if other is None else np.maximum(other, found))
    if progress is not None:
        progress(1.0)
    return dict(result.values())


_NORMALS = ".xiv_ie_cut_normals"


def remove_covered(obj, excess: np.ndarray) -> int:
    """Cut ``obj`` along the line where ``excess``, a number per vertex, is zero and delete
    the negative side. Returns how many vertices went."""
    mesh = obj.data
    excess = np.asarray(excess, dtype=np.float64)
    used = np.zeros(len(mesh.vertices), dtype=bool)
    loop_vertices = np.empty(len(mesh.loops), dtype=np.int64)
    mesh.loops.foreach_get("vertex_index", loop_vertices)
    used[loop_vertices] = True
    if not np.any(used & (excess < 0.0)):
        return 0
    edges = np.empty(len(mesh.edges) * 2, dtype=np.int64)
    mesh.edges.foreach_get("vertices", edges)
    edges = edges.reshape(-1, 2)
    edges = np.concatenate((edges, edges[:, ::-1]))
    # A cut that passes a vertex closely goes through it, which leaves no slivers. A vertex
    # split at a seam moves with its other copies: they have the same edges.
    crossing = edges[(excess[edges[:, 0]] > 0.0) & (excess[edges[:, 1]] < 0.0)]
    stays, goes = excess[crossing[:, 0]], excess[crossing[:, 1]]
    with np.errstate(invalid="ignore"):
        share = np.where(np.isinf(goes), 0.0, np.where(np.isinf(stays), 1.0, stays / (stays - goes)))
    side = np.sign(excess)
    _points, weld = np.unique(_stored(mesh), axis=0, return_inverse=True)
    weld = weld.ravel()
    snapped = np.zeros(len(_points), dtype=bool)
    snapped[weld[crossing[share < _SNAP, 0]]] = True
    snapped[weld[crossing[share > 1.0 - _SNAP, 1]]] = True
    side[snapped[weld]] = 0.0

    # Corner normals are stored against the faces around them, which the cut changes.
    custom_normals = mesh.has_custom_normals
    if custom_normals:
        normals = np.empty(len(mesh.loops) * 3, dtype=np.float32)
        mesh.corner_normals.foreach_get("vector", normals)
        mesh.attributes.new(_NORMALS, "FLOAT_VECTOR", "CORNER").data.foreach_set("vector", normals)
    bm = bmesh.new()
    try:
        bm.from_mesh(mesh)
        original = list(bm.verts)
        sides = dict(zip(original, side.tolist()))
        depth = dict(zip(original, excess.tolist()))

        def crosses(edge) -> bool:
            return sides[edge.verts[0]] * sides[edge.verts[1]] < 0.0

        # A face the cut enters more than once is cut as triangles.
        bmesh.ops.triangulate(bm, faces=[
            face for face in bm.faces if len(face.verts) > 3 and {-1.0, 1.0} <= {sides[vert] for vert in face.verts}
            and sum(crosses(edge) for edge in face.edges) + sum(sides[vert] == 0.0 for vert in face.verts) != 2])
        for edge in [edge for edge in bm.edges if crosses(edge)]:
            kept, gone = sorted(edge.verts, key=lambda vert: -sides[vert])
            _edge, vert = bmesh.utils.edge_split(edge, kept, depth[kept] / (depth[kept] - depth[gone]))
            sides[vert] = 0.0
            depth[vert] = 0.0
        for face in [face for face in bm.faces if {-1.0, 1.0} <= {sides[vert] for vert in face.verts}]:
            bmesh.utils.face_split(face, *(vert for vert in face.verts if sides[vert] == 0.0))
        bmesh.ops.delete(bm, context="FACES", geom=[
            face for face in bm.faces
            if (low := min(sides[vert] for vert in face.verts)) < 0.0
            or low == max(sides[vert] for vert in face.verts) == 0.0 and sum(depth[vert] for vert in face.verts) < 0.0])
        removed = sum(not vert.is_valid for vert in original)
        bm.to_mesh(mesh)
    finally:
        bm.free()
        if custom_normals and len(mesh.loops) == 0:
            custom_normals = False
        if custom_normals:
            normals = np.empty(len(mesh.loops) * 3, dtype=np.float32)
            mesh.attributes[_NORMALS].data.foreach_get("vector", normals)
        if (attribute := mesh.attributes.get(_NORMALS)) is not None:
            mesh.attributes.remove(attribute)
        if custom_normals:
            mesh.normals_split_custom_set(_unit(normals.reshape(-1, 3)))
    mesh.update()
    return removed


def _stored(mesh) -> np.ndarray:
    points = np.empty(len(mesh.vertices) * 3, dtype=np.float64)
    mesh.vertices.foreach_get("co", points)
    return points.reshape(-1, 3)
