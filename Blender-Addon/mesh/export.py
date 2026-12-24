# Modified for XIV Instant Edit, 2026.
import bpy
import numpy as np

from contextlib import ExitStack, contextmanager
from pathlib         import Path
from bpy.types       import Context, UILayout
from mathutils       import Matrix

from .heels          import apply_calculated_heels_offset, is_heels_offset_attribute
from .objects        import visible_meshobj, armature_for_object
from .shapes         import get_shape_mix, shows_shape_mix
from ..io.model      import ModelExport, SceneHandler, exportable_shape_keys
from ..io.model.handler import fully_weighted
from ..properties    import get_settings
from ..backups       import create_backup
from ..instant_edit.character import is_hung_weapon
from ..instant_edit.context import CONTEXT_ARMATURE_PROPERTY, SIZE_COPY_NAME



_export_stats: dict[str, list[str]] = {}

# Modifiers that may change a mesh's bone weights: ShapeExports reads them again for each write.
_WEIGHT_MODIFIERS = frozenset({"DATA_TRANSFER", "VERTEX_WEIGHT_EDIT", "VERTEX_WEIGHT_MIX",
                               "VERTEX_WEIGHT_PROXIMITY", "NODES"})


@contextmanager
def _clean_export_state(export_objects, reset_scaling=False):
    """Temporarily export armatures at rest pose and optionally neutral scale.

    Blender users may pose or scale an imported model for display. FFXIV MDL
    exports must be evaluated from the armature rest pose. Scale neutralization
    is optional; every affected value is restored even if export fails. A
    weapon armature hung from a character's bone exports at the origin, where
    its own skeleton puts the model, not in the character's hand.
    """
    objects = tuple(dict.fromkeys(export_objects or ()))
    armatures = tuple(
        dict.fromkeys(
            armature
            for obj in objects
            if (armature := armature_for_object(obj)) is not None
        )
    )
    scales = (
        [(obj, obj.scale.copy()) for obj in (*objects, *armatures)]
        if reset_scaling else []
    )
    poses = [
        (
            armature,
            armature.data.pose_position,
            [
                (
                    bone,
                    tuple(bone.location),
                    bone.rotation_mode,
                    tuple(bone.rotation_quaternion),
                    tuple(bone.rotation_euler),
                    tuple(bone.rotation_axis_angle),
                    tuple(bone.scale),
                )
                for bone in armature.pose.bones
            ],
        )
        for armature in armatures
    ]
    hung = [(armature, armature.matrix_basis.copy()) for armature in armatures if is_hung_weapon(armature)]

    try:
        for obj, _scale in scales:
            obj.scale = (1.0, 1.0, 1.0)
        for armature, _pose_position, bones in poses:
            armature.data.pose_position = "REST"
            for bone, _location, _rotation_mode, _quaternion, _euler, _axis_angle, _scale in bones:
                bone.location = (0.0, 0.0, 0.0)
                bone.rotation_mode = "QUATERNION"
                bone.rotation_quaternion = (1.0, 0.0, 0.0, 0.0)
                bone.scale = (1.0, 1.0, 1.0)
        if hung:
            # Setting the world matrix reads the parent bone's current place.
            bpy.context.view_layer.update()
            for armature, _basis in hung:
                armature.matrix_world = Matrix.Identity(4)
        bpy.context.view_layer.update()
        yield
    finally:
        for armature, pose_position, bones in poses:
            armature.data.pose_position = pose_position
            for (
                bone,
                location,
                rotation_mode,
                quaternion,
                euler,
                axis_angle,
                scale,
            ) in bones:
                bone.location = location
                bone.rotation_mode = rotation_mode
                if rotation_mode == "QUATERNION":
                    bone.rotation_quaternion = quaternion
                elif rotation_mode == "AXIS_ANGLE":
                    bone.rotation_axis_angle = axis_angle
                else:
                    bone.rotation_euler = euler
                bone.scale = scale
        for obj, scale in scales:
            if obj.name in bpy.data.objects:
                obj.scale = scale
        for armature, basis in hung:
            if armature.name in bpy.data.objects:
                armature.matrix_basis = basis
        bpy.context.view_layer.update()

def check_triangulation(objects=None) -> list[str]:
    """Names of meshes with faces of more than three corners and no Triangulate modifier."""
    visible = list(objects) if objects is not None else visible_meshobj()
    not_triangulated = []

    for obj in visible:
        if any(modifier.type == "TRIANGULATE" and modifier.show_viewport for modifier in obj.modifiers):
            continue
        polygons = obj.data.polygons
        corners  = np.empty(len(polygons), dtype=np.int32)
        polygons.foreach_get("loop_total", corners)
        if np.any(corners > 3):
            not_triangulated.append(obj.name)

    return not_triangulated

def _has_triangulate_modifier(obj) -> bool:
    return any(modifier.type == "TRIANGULATE" for modifier in obj.modifiers)

def triangulation_refusals(objects=None) -> list[str]:
    """check_triangulation, less the meshes Auto Triangulate would fix on export."""
    names = check_triangulation(objects)
    if not names or not get_settings().auto_triangulate:
        return names
    visible = list(objects) if objects is not None else visible_meshobj()
    keep = {obj.name for obj in visible if _has_triangulate_modifier(obj)}
    return [name for name in names if name in keep]

def auto_triangulate(objects) -> list[str]:
    """With Auto Triangulate on, give untriangulated meshes without a Triangulate modifier one
    (Fixed quads, Beauty n-gons, Keep Normals). Returns the names of the meshes that got one."""
    if not get_settings().auto_triangulate:
        return []
    names = set(check_triangulation(objects))
    added = []
    for obj in objects:
        if obj.name not in names or _has_triangulate_modifier(obj):
            continue
        modifier = obj.modifiers.new("Triangulate", "TRIANGULATE")
        modifier.quad_method = "FIXED"
        modifier.ngon_method = "BEAUTY"
        modifier.min_vertices = 4
        modifier.keep_custom_normals = True
        added.append(obj.name)
    return added

def check_uv_layers(objects=None) -> list[str]:
    """Problems with the UV maps meshes would export, one sentence per mesh (see get_xiv_uv_layers)."""
    from ..io.model.com.exceptions import XIVMeshError
    from ..io.model.exp.accessors import get_xiv_uv_layers

    visible = list(objects) if objects is not None else visible_meshobj()
    problems = []
    for obj in visible:
        try:
            get_xiv_uv_layers(obj)
        except XIVMeshError as error:
            problems.append(str(error))
    return problems

def export_armature(objects, collection=None):
    """The armature prepare_for_export gives a mesh without one: the one the export's Context
    ``collection`` was imported onto (the plugin's Skeleton object when that setting is on), else
    the one its meshes use, else the one the other exported meshes use, else Simple Import's
    Skeleton Object. None when that isn't a single armature in the scene."""
    scene_objects = bpy.context.scene.objects

    def sole(armatures):
        found = {armature for armature in armatures
                 if getattr(armature, "type", None) == "ARMATURE" and armature.name in scene_objects}
        return found.pop() if len(found) == 1 else None

    sources = []
    if collection is not None:
        sources.append((collection.get(CONTEXT_ARMATURE_PROPERTY),))
        sources.append(obj if obj.type == "ARMATURE" else armature_for_object(obj)
                       for obj in collection.all_objects if obj.type in {"ARMATURE", "MESH"})
    sources.append(armature_for_object(obj) for obj in objects)
    sources.append((get_settings().simple_import_skeleton,))
    for armatures in sources:
        armature = sole(armatures)
        if armature is not None:
            return armature
    return None

def _gets_armature(obj, fallback) -> bool:
    """Whether prepare_for_export gives ``obj`` the armature ``fallback``."""
    return fallback is not None and armature_for_object(obj) is None and obj.is_editable

def add_missing_armatures(objects, armature) -> list[str]:
    """Give the meshes without an armature an Armature modifier for ``armature``, filling in an
    empty one they have. Returns the names of the meshes that got it."""
    added = []
    for obj in dict.fromkeys(objects):
        if not _gets_armature(obj, armature):
            continue
        modifier = next((modifier for modifier in obj.modifiers
                         if modifier.type == "ARMATURE" and modifier.object is None), None)
        if modifier is None:
            modifier = obj.modifiers.new(name="Armature", type="ARMATURE")
        modifier.object = armature
        added.append(obj.name)
    return added

def apply_object_transforms(objects) -> list[str]:
    """Apply the meshes' own location, rotation and scale to their vertices and shape keys, as
    Blender's Apply All Transforms does; they look the same and export the same. Left as they are:
    meshes in Edit Mode, linked or sharing their mesh, animated, with a zero or mirroring scale
    (Blender bends their custom normals and faces), or with a modifier other than Armature (Mirror,
    Solidify, Bevel and the like work in the mesh's own space, so their result would change).
    Returns the names of the meshes applied."""
    applied = []
    for obj in dict.fromkeys(objects):
        matrix = obj.matrix_basis.copy()
        if matrix == Matrix.Identity(4) or matrix.determinant() <= 1e-12:
            continue
        data = obj.data
        animation = obj.animation_data
        if (obj.mode == "EDIT" or not obj.is_editable or not data.is_editable or data.users > 1
                or (animation is not None and (animation.action is not None or animation.drivers))
                or any(modifier.type != "ARMATURE" for modifier in obj.modifiers)):
            continue
        data.transform(matrix, shape_keys=True)
        data.update()
        for child in obj.children:
            # Children keep their place: the parent's applied transform moves into their parent inverse.
            child.matrix_parent_inverse = matrix @ child.matrix_parent_inverse
        obj.location = obj.delta_location = (0.0, 0.0, 0.0)
        obj.rotation_euler = obj.delta_rotation_euler = (0.0, 0.0, 0.0)
        obj.rotation_quaternion = obj.delta_rotation_quaternion = (1.0, 0.0, 0.0, 0.0)
        obj.rotation_axis_angle = (0.0, 0.0, 1.0, 0.0)
        obj.scale = obj.delta_scale = (1.0, 1.0, 1.0)
        applied.append(obj.name)
    return applied

def prepare_for_export(objects, collection=None) -> None:
    """Set the meshes up for export as one would by hand: a mesh without an armature gets an
    Armature modifier for export_armature's armature, and every mesh its transforms applied."""
    objects = list(objects)
    if any(armature_for_object(obj) is None for obj in objects):
        armature = export_armature(objects, collection)
        if armature is not None:
            add_missing_armatures(objects, armature)
    apply_object_transforms(objects)
    bpy.context.view_layer.update()

def _weighted_without_armature(obj, fallback=None) -> bool:
    """A mesh with faces and a weight on every vertex they use but no armature to drive it."""
    if armature_for_object(obj) is not None or _gets_armature(obj, fallback) or not obj.vertex_groups:
        return False
    return fully_weighted(obj)

def check_armatures(objects=None, fallback=None) -> list[str]:
    """Names of fully weighted meshes without an armature: the armature is what they miss. Meshes
    prepare_for_export gives ``fallback`` (export_armature's) are not missing one."""
    visible = list(objects) if objects is not None else visible_meshobj()
    return [obj.name for obj in visible if _weighted_without_armature(obj, fallback)]

def check_weights(objects=None, no_armature=None, fallback=None) -> list[str]:
    """Names of meshes without a vertex group for any bone of their armature.

    A quick check for the sidebar and before an export starts; the export itself
    then refuses every vertex without a bone weight (SceneHandler.check_weights).
    Fully weighted meshes without an armature are left to check_armatures; pass its
    result as ``no_armature`` to skip scanning their vertices again. Meshes
    prepare_for_export gives ``fallback`` are checked against its bones.
    """
    visible = list(objects) if objects is not None else visible_meshobj()
    if no_armature is None:
        no_armature = check_armatures(visible, fallback)
    unweighted = []

    for obj in visible:
        # A bone-parented mesh without groups follows its bone; the MDL writer weights it fully.
        if not obj.vertex_groups and obj.parent_type == "BONE" and obj.parent_bone:
            continue
        # An empty mesh is refused as one ("Empty meshes"), not for its weights too.
        if len(obj.data.vertices) == 0:
            continue
        if obj.name in no_armature:
            continue
        armature = armature_for_object(obj) or (fallback if _gets_armature(obj, fallback) else None)
        bones    = armature.data.bones if armature is not None else ()
        if not any(group.name in bones for group in obj.vertex_groups):
            unweighted.append(obj.name)

    return unweighted

def check_dropped_shape_keys(objects=None) -> list[str]:
    """Names of meshes whose shape keys an export leaves out because Keep Shape Keys is off.

    Meshes on a body material are skipped: devkit body parts carry shape keys
    that are meant to be left out.
    """
    if get_settings().keep_shapekeys:
        return []
    from ..materials import export_material_path, is_body_material

    visible = list(objects) if objects is not None else visible_meshobj()
    return [
        obj.name for obj in visible
        if exportable_shape_keys(obj) and not is_body_material(export_material_path(obj))
    ]

def dropped_shape_keys_warning(objects=None) -> str:
    """One sentence naming the meshes check_dropped_shape_keys finds, or "" when there are none."""
    names = check_dropped_shape_keys(objects)
    if not names:
        return ""
    shown = ", ".join(names[:5])
    if len(names) > 5:
        shown += f", +{len(names) - 5} more"
    return f"Keep Shape Keys is off, so the export leaves out the shape keys of {shown}."

def draw_dropped_shape_keys(layout: UILayout, names: list[str]) -> None:
    """Draw check_dropped_shape_keys' meshes into an export confirmation dialog."""
    if not names:
        return
    layout.label(text="Keep Shape Keys is off, so these meshes export without their shape keys:", icon="ERROR")
    column = layout.column(align=True)
    for name in names[:12]:
        column.label(text=name, icon="MESH_DATA")
    if len(names) > 12:
        column.label(text=f"+{len(names) - 12} more meshes", icon="BLANK1")
    layout.label(text="Turn on Keep Shape Keys in Options > Export to keep them.", icon="BLANK1")

def flush_edit_mode(objects) -> None:
    """Write Edit Mode changes, and material slots changed by hand, into the meshes, which exports and checks read."""
    from ..materials import follow_hand_changed_slots
    for obj in objects or ():
        if obj.mode == "EDIT":
            obj.update_from_editmode()
    follow_hand_changed_slots(objects or ())

@contextmanager
def _showing(export_objects):
    """Show hidden meshes an export was given for its duration: parts a character send imported
    hidden because the game didn't draw them still belong to their model."""
    view_layer = bpy.context.view_layer
    hidden = [
        obj for obj in dict.fromkeys(export_objects or ())
        if obj.name in view_layer.objects and obj.hide_get()
    ]
    for obj in hidden:
        obj.hide_set(False)
    try:
        yield
    finally:
        for obj in hidden:
            if obj.name in view_layer.objects:
                obj.hide_set(True)


@contextmanager
def _unpinned(export_objects, sizes=False):
    """Take Blender's Shape Key Lock off for the export's duration: it shows the active key fully on
    whatever the keys' values are, so the keys an export turns off would stay in the mesh. Meshes
    without such keys export as they show, except at ``sizes``, which are key values too."""
    from .hidden import export_off_keys

    pinned = [
        obj for obj in dict.fromkeys(export_objects or ())
        if obj.show_only_shape_key and obj.data.shape_keys is not None and (sizes or export_off_keys(obj))
    ]
    for obj in pinned:
        obj.show_only_shape_key = False
    try:
        yield
    finally:
        for obj in pinned:
            obj.show_only_shape_key = True


def export_result(file_path: Path, file_format: str, batch=False, export_objects=None, materials=None) -> None:
    """``materials`` maps meshes to the material path they export with in place of their own."""
    settings = get_settings()
    flush_edit_mode(export_objects)
    with _showing(export_objects), _unpinned(export_objects), \
            _clean_export_state(export_objects, settings.reset_scaling_on_export):
        bpy.context.evaluated_depsgraph_get().update()
        export = FileExport(file_path, file_format, batch=batch, export_objects=export_objects,
                            materials=materials)
        export.export_template()

class ShapeExports:
    """Export the same meshes several times while their shape keys change, like a model at each of
    Magic Fit's sizes, with ``write`` inside the ``with`` block.

    For an MDL, the export copies are made and prepared once (split along UV seams and sharp edges,
    the slow part of an export), and each write only moves their vertices, shape keys and custom
    normals to the shape the meshes show then, and gives meshes whose modifiers may change their
    weights (a devkit's Data Transfer switched per size) the weights they evaluate to then. That
    writes what a fresh export of the shape would,
    but for custom normals: set again on the split copy, they come out up to about 0.0005 off
    (0.03 degrees), and a tangent byte may round the other way. Other formats, meshes with
    transparency (their faces are reordered) and meshes whose copies can't be followed back to
    their vertices or whose modifiers reshape their kept shape keys are exported afresh each time.

    The meshes keep their names, visibility and shape key values while the block runs, so they can
    change between writes (Magic Fit adds a key per size).
    """

    _SOURCE_VERTEX = "xiv_ie_source_vertex"
    _SOURCE_CORNER = "xiv_ie_source_corner"
    _COPY_NAME     = SIZE_COPY_NAME

    def __init__(self, export_objects, file_format: str, materials=None):
        self.export_objects = list(export_objects)
        self.materials      = materials
        self.file_format    = file_format
        self.copies         = None
        self._handler       = None
        self._contexts      = None

    def __enter__(self) -> "ShapeExports":
        self._contexts = ExitStack()
        try:
            self._contexts.enter_context(_unpinned(self.export_objects, sizes=True))
            if self.file_format != 'MDL':
                return self
            flush_edit_mode(self.export_objects)
            settings = get_settings()
            self._contexts.enter_context(_showing(self.export_objects))
            self._contexts.enter_context(
                _clean_export_state(self.export_objects, settings.reset_scaling_on_export))
            bpy.context.evaluated_depsgraph_get().update()
            self._make_copies()
        except BaseException:
            self._close()
            raise
        return self

    def __exit__(self, *_exc) -> bool:
        self._close()
        return False

    def write(self, file_path: Path) -> None:
        """Export the meshes as they show now to ``file_path`` (without its extension)."""
        global _export_stats

        if self.copies is None or not self._move_copies():
            export_result(file_path, self.file_format, export_objects=self.export_objects, materials=self.materials)
            return
        copies = [source["copy"] for source in self.copies]
        settings = get_settings()
        with self._named_copies():
            self._reset_heels_offsets()
            heels_offset = apply_calculated_heels_offset(copies) if settings.calculate_heels_offset else None
            create_backup(file_path.parent, file_path.name + ".mdl")
            _export_stats = ModelExport.export_scene(
                copies, str(file_path) + ".mdl", settings.use_lods, [], **settings.get_model_flags())
        if heels_offset is not None:
            attribute, obj_name = heels_offset
            _export_stats.setdefault(obj_name, []).append(f"Calculated {attribute}.")

    def _make_copies(self) -> None:
        view_layer = bpy.context.view_layer
        active = view_layer.objects.active
        try:
            self._copy_meshes()
        finally:
            # Preparing a copy makes it active; the meshes stay in front of the user meanwhile.
            if active is not None and active.name in view_layer.objects:
                view_layer.objects.active = active

    def _copy_meshes(self) -> None:
        handler = SceneHandler(source_objects=self.export_objects, materials=self.materials)
        self._handler = handler
        handler.prepare_scene()
        handler.process_scene()
        sources = []
        for (original, stats), copy in zip(handler.meshes.items(), handler.export_objs):
            sources.append({
                "original": original,
                "copy": copy,
                "name": stats["old_name"],
                # Kept and game shape keys are off in an export; Magic Fit's sizes turn others on.
                "off_keys": [name for name, _value in stats["shape_values"]],
                "kept_keys": [key.name for key in stats["shape"]],
                "transparency": stats["transparency"],
                "weights": any(modifier.type in _WEIGHT_MODIFIERS for modifier in original.modifiers),
            })
        if any(source["transparency"] for source in sources) or any(
                source["kept_keys"] and not shows_shape_mix(source["original"], source["copy"].data)
                for source in sources):
            # Exported afresh each time: drop the copies.
            handler.restore_meshes()
            self._handler = None
            return

        from ..io.model.exp.scene import prepare_export_mesh, PREPARED_PROPERTY

        # While the meshes are still hidden: preparing a copy enters Edit Mode, which takes in
        # every selected mesh.
        for source in sources:
            copy = source["copy"]
            mesh = copy.data
            source["vertex_count"] = len(mesh.vertices)
            source["corner_count"] = len(mesh.loops)
            # The world matrix prepare_export_mesh applies, before it makes it the identity.
            source["matrix"] = copy.matrix_world.copy()
            for name, domain, count in ((self._SOURCE_VERTEX, 'POINT', len(mesh.vertices)),
                                        (self._SOURCE_CORNER, 'CORNER', len(mesh.loops))):
                attribute = mesh.attributes.new(name, 'INT', domain)
                attribute.data.foreach_set("value", np.arange(count, dtype=np.int32))
            prepare_export_mesh(copy)
            copy[PREPARED_PROPERTY] = True
            source["heels"] = {key: copy[key] for key in copy.keys() if is_heels_offset_attribute(key)}
            for key, name, count in (("vertices", self._SOURCE_VERTEX, len(copy.data.vertices)),
                                     ("corners", self._SOURCE_CORNER, len(copy.data.loops))):
                values = np.empty(count, dtype=np.int32)
                copy.data.attributes[name].data.foreach_get("value", values)
                source[key] = values
        for source in sources:
            source["copy"].hide_set(True)
        self._release_sources()
        self.copies = sources

    def _release_sources(self) -> None:
        """Give the meshes back their names, visibility and key values, which SceneHandler changed
        while making the copies; the copies take other names until they're written."""
        handler = self._handler
        for copy in handler.export_objs:
            copy.name = self._COPY_NAME
        # Backwards, as SceneHandler.restore_meshes does.
        for obj, stats in reversed(handler.meshes.items()):
            obj.name = stats["old_name"]
            obj.hide_set(stats["hidden"])
            if stats.get("selected") and not obj.hide_get():
                obj.select_set(True)
            keys = obj.data.shape_keys
            if keys is not None:
                for key_name, value in stats["shape_values"]:
                    block = keys.key_blocks.get(key_name)
                    if block is not None:
                        block.value = value

    @contextmanager
    def _named_copies(self):
        """The copies under the meshes' names while they're written, as the writer reads parts from names."""
        sources = self.copies
        for source in sources:
            source["original"].name = "temp_export"
        for source in sources:
            source["copy"].name = source["name"]
        try:
            yield
        finally:
            for source in sources:
                source["copy"].name = self._COPY_NAME
            for source in sources:
                source["original"].name = source["name"]

    def _reset_heels_offsets(self) -> None:
        """Give the copies back the heels_offset attributes they were made with: an offset calculated
        for an earlier shape would stay on them, though a shape with nothing below the floor gets none."""
        for source in self.copies:
            copy = source["copy"]
            for key in [key for key in copy.keys() if is_heels_offset_attribute(key)]:
                del copy[key]
            for key, value in source["heels"].items():
                copy[key] = value

    def _move_copies(self) -> bool:
        """Give the copies the shape the meshes show now, with their kept and game shape keys off,
        as SceneHandler copies them. False when a modifier now reshapes a mesh with kept shape keys
        (a devkit switches modifiers per size), which needs a fresh export."""
        turned_off = []
        for source in self.copies:
            keys = source["original"].data.shape_keys
            if keys is None:
                continue
            for name in source["off_keys"]:
                block = keys.key_blocks.get(name)
                if block is not None and block.value != 0:
                    turned_off.append((block, block.value))
                    block.value = 0
        try:
            depsgraph = bpy.context.evaluated_depsgraph_get()
            return all(self._move_copy(source, depsgraph) for source in self.copies)
        finally:
            for block, value in reversed(turned_off):
                block.value = value

    def _move_copy(self, source: dict, depsgraph) -> bool:
        original = source["original"]
        evaluated = original.evaluated_get(depsgraph)
        # Only the positions and normals are read, and the weights where modifiers may change them.
        mesh = bpy.data.meshes.new_from_object(
            evaluated, preserve_all_data_layers=source["weights"], depsgraph=depsgraph)
        try:
            if len(mesh.vertices) != source["vertex_count"] or len(mesh.loops) != source["corner_count"]:
                raise ValueError(f"{source['name']}: its vertex count changed between exports.")
            if source["kept_keys"] and not shows_shape_mix(original, mesh):
                return False
            co = np.empty(len(mesh.vertices) * 3, dtype=np.float32)
            mesh.vertices.foreach_get("co", co)
            normals = None
            if mesh.has_custom_normals:
                normals = np.empty(len(mesh.loops) * 3, dtype=np.float32)
                mesh.corner_normals.foreach_get("vector", normals)
            weights = self._read_weights(mesh) if source["weights"] else None
        finally:
            bpy.data.meshes.remove(mesh)

        copy = source["copy"]
        data = copy.data
        moved = co.reshape(-1, 3)[source["vertices"]].ravel()
        data.vertices.foreach_set("co", moved)
        keys = data.shape_keys
        if keys is not None:
            keys.key_blocks[0].data.foreach_set("co", moved)
            for block in keys.key_blocks[1:]:
                # As SceneHandler keeps a shape key: the mesh's mix with this key fully on.
                mix = get_shape_mix(original, block.name).reshape(-1, 3)[source["vertices"]]
                block.data.foreach_set("co", mix.astype(np.float32).ravel())
        if normals is not None:
            data.normals_split_custom_set(normals.reshape(-1, 3)[source["corners"]])
        if weights is not None:
            self._write_weights(copy, weights, source["vertices"],
                                armature_for_object(copy) or armature_for_object(original))
        self._transform(data, source["matrix"])
        data.update()
        return True

    def _read_weights(self, mesh) -> list[list[tuple[str, float]]]:
        """Each vertex's (group name, weight) of an evaluated ``mesh``, in its order."""
        # A mesh keeps its group names, but only an object lists them.
        holder = bpy.data.objects.new(self._COPY_NAME, mesh)
        try:
            names = [group.name for group in holder.vertex_groups]
        finally:
            bpy.data.objects.remove(holder)
        return [[(names[element.group], element.weight) for element in vertex.groups]
                for vertex in mesh.vertices]

    @staticmethod
    def _write_weights(copy, weights: list, vertices, armature) -> None:
        """Give ``copy`` the ``weights`` of the vertices it was split from (``vertices``), in their
        order, as a fresh copy would have them: in the groups of its skeleton's (``armature``) bones,
        found through an Armature modifier or the parent."""
        groups = copy.vertex_groups
        bones = armature.data.bones if armature is not None else {}
        everything = list(range(len(copy.data.vertices)))
        for group in groups:
            group.remove(everything)
        for index, vertex in enumerate(vertices.tolist()):
            for name, weight in weights[vertex]:
                group = groups.get(name)
                if group is None:
                    if bones.get(name) is None:
                        continue
                    group = groups.new(name=name)
                group.add([index], weight, 'REPLACE')

    @staticmethod
    def _transform(data, matrix: Matrix) -> None:
        """Move ``data`` by ``matrix`` as apply_transforms moves a copy into world space."""
        if matrix != Matrix.Identity(4):
            data.transform(matrix, shape_keys=True)

    def _close(self) -> None:
        handler, self._handler, self.copies = self._handler, None, None
        try:
            if handler is not None:
                handler.restore_meshes()
        finally:
            if self._contexts is not None:
                contexts, self._contexts = self._contexts, None
                contexts.close()


def get_export_stats(context: Context) -> None:
    global _export_stats

    def draw_popup(self, context: Context):
            layout: UILayout = self.layout
            for obj_name, messages in export_stats.items():
                layout.label(text=obj_name, icon='OUTLINER_OB_MESH')
                layout.separator(type='LINE')
                for message in messages:
                    layout.label(text=message, icon='INFO')
                layout.separator(type='SPACE', factor=2)

    if _export_stats:
        export_stats  = _export_stats.copy()
        _export_stats = {}
        context.window_manager.popup_menu(draw_popup, title=f"Model created succesfully!", icon='CHECKMARK')

def get_export_settings(format: str) -> dict[str, str | int | bool]:
    if format == 'GLTF':
        return {
            "export_format": "GLTF_SEPARATE", 
            "export_texture_dir": "GLTF Textures",
            "use_selection": False,
            "use_active_collection": False,
            "export_animations": False,
            "export_extras": True,
            "export_leaf_bone": False,
            "export_apply": True,
            "use_visible": True,
            "export_morph_normal": False,
            "export_try_sparse_sk": False,
            "export_attributes": True,
            "export_normals": True,
            "export_tangents": True,
            "export_skins": True,
            "export_influence_nb": 8,
            "export_active_vertex_color_when_no_material": True,
            "export_all_vertex_colors": True,
            "export_image_format": "NONE"
        }
    
    elif format == 'FBX':
        return {
            "use_selection": False,
            "use_active_collection": False,
            "bake_anim": False,
            "use_custom_props": True,
            "use_triangles": False,
            "add_leaf_bones": False,
            "use_mesh_modifiers": False,
            "use_visible": True,
            "colors_type": 'LINEAR'
        }
    

@contextmanager
def _hidden_outside_export(export_objs):
    """Hide the visible meshes that are not part of this export while Blender's FBX or glTF exporter runs.

    Those exporters write every visible object, not the list the MDL writer is given, so a mesh the chosen
    Parts leave out ("Visible except mannequin", "Context collection only") would be written into the file.
    """
    keep = set(export_objs)
    hidden = []
    for obj in bpy.context.view_layer.objects:
        if obj.type == "MESH" and obj not in keep and obj.visible_get():
            obj.hide_set(True)
            hidden.append(obj)
    try:
        yield
    finally:
        for obj in hidden:
            if obj.name in bpy.data.objects:
                obj.hide_set(False)


class FileExport:
    def __init__(self, file_path: Path, file_format: str, batch=False, export_objects=None, materials=None):
        self.file_format = file_format
        self.file_path   = file_path
        self.batch       = batch
        self.export_objects = export_objects
        self.materials      = materials
 
    def export_template(self):
        global _export_stats

        scene_handler = None
        try:
            scene_handler = SceneHandler(batch=self.batch, source_objects=self.export_objects, materials=self.materials)
            scene_handler.prepare_scene()
            scene_handler.process_scene()

            heels_offset = None
            if get_settings().calculate_heels_offset:
                # Measured on the prepared export copies: rest pose, modifiers
                # and shape-key basis match what the exporter writes.
                heels_offset = apply_calculated_heels_offset(scene_handler.export_objs)

            if self.file_format == 'GLTF':
                with _hidden_outside_export(scene_handler.export_objs):
                    bpy.ops.export_scene.gltf(
                                        filepath=str(self.file_path) + ".gltf", 
                                        **get_export_settings('GLTF')
                                    )

            elif self.file_format == 'FBX':
                create_backup(self.file_path.parent, self.file_path.name + ".fbx")
                with _hidden_outside_export(scene_handler.export_objs):
                    bpy.ops.export_scene.fbx(
                                        filepath=str(self.file_path) + ".fbx", 
                                        **get_export_settings('FBX')
                                    )
                
            else:
                settings = get_settings()
                create_backup(self.file_path.parent, self.file_path.name + ".mdl")
                _export_stats = ModelExport.export_scene(
                                                scene_handler.export_objs, 
                                                str(self.file_path) + ".mdl",
                                                settings.use_lods,
                                                [],
                                                **settings.get_model_flags()
                                            )

            if heels_offset is not None:
                attribute, obj_name = heels_offset
                _export_stats.setdefault(obj_name, []).append(f"Calculated {attribute}.")

        finally:
            if scene_handler is not None:
                scene_handler.restore_meshes()
        
