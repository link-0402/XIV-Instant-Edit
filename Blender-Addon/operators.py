import os
from pathlib import Path
import uuid

import bpy
from bpy.props import BoolProperty, CollectionProperty, EnumProperty, FloatProperty, IntProperty, StringProperty
from bpy.types import Context, Operator, OperatorFileListElement

from .instant_edit.context import (ContextValidationError, _value, context_collections, free_mesh_object_name,
                                   left_out_parts, left_out_warning, mesh_ids_at_end, mesh_name_info,
                                   try_mesh_ids_from_name)
from .materials import (
    ATTRIBUTE_PRESET_CATEGORIES,
    assign_material_path,
    backface_copies,
    commit_mesh_id_plan,
    find_material_group,
    follow_hand_changed_slots,
    game_hidden_parts,
    group_mesh_objects,
    mesh_part_instance_objects,
    mesh_part_instances,
    material_mismatch_parts,
    material_paths,
    material_sources,
    material_suggestions,
    matching_material_path,
    other_group_materials,
    rename_mesh_parts,
    same_context_objects,
    set_mesh_part_attribute,
    shared_base_contexts,
    split_mesh_label,
    split_mesh_plan,
    convert_mesh_names,
)
from .mesh_list import (DragSession, ListMetrics, list_parts, moved_part, placement_plan, scene_parts,
                        untangled_placement)
from .mesh.export import (auto_triangulate, check_uv_layers, check_weights, check_armatures, dropped_shape_keys_warning, export_armature,
                          export_result, get_export_stats, prepare_for_export, ShapeExports, triangulation_refusals)
from .mesh.hidden import MARGIN, covered_excess, remove_covered
from .mesh.racial_scaling import apply_deformer, check_invertible, follows_a_bone
from .mesh.objects import baked_copy, customize_plus_refusal, visible_meshobj
from .mesh.armatures import available_armatures, combine_armatures
from .pose import delete_action, pose_armature, show_action, shown_action, toggle_rest_pose
from .properties import get_settings
from .xivpy.model import XIVModel
from .backups import clear_backups, list_backups, restore_local, target_folder


_ACTIVE_MESH_DRAG: tuple[str, int, int, int, str] | None = None
_ACTIVE_MESH_DRAG_PLAN: dict[int, tuple[int, int]] | None = None
# The Add Attribute dialog lists one category's presets at a time. Blender
# needs dynamic enum strings kept alive, so every category's items are built once.
_ATTRIBUTE_CATEGORY_ITEMS = tuple(
    (category, label, f"Show {label} attributes")
    for category, label, _presets in ATTRIBUTE_PRESET_CATEGORIES
)
_ATTRIBUTE_PRESET_ITEMS = {
    category: tuple(
        (attribute, f"{name} ({attribute})", f"Add {attribute} to this mesh part")
        for attribute, name in presets
    )
    for category, _label, presets in ATTRIBUTE_PRESET_CATEGORIES
}


def _attribute_preset_items(operator, _context):
    return _ATTRIBUTE_PRESET_ITEMS.get(operator.category, ())


def _attribute_category_changed(operator, _context):
    operator.selection = _ATTRIBUTE_PRESET_ITEMS[operator.category][0][0]


def active_mesh_drag_state() -> tuple[str, int, int, int, str] | None:
    """Return scope, current group/part, ceiling, and optional instance key."""
    return _ACTIVE_MESH_DRAG


def active_mesh_drag_plan() -> dict[int, tuple[int, int]] | None:
    """Return the planned mesh IDs of the drag in progress, if any."""
    return _ACTIVE_MESH_DRAG_PLAN


def _redraw(context: Context) -> None:
    if context.screen:
        for area in context.screen.areas:
            area.tag_redraw()


def _region_zoom(region) -> float:
    """Pixels per layout pixel of a region's View2D (1.0 unless the user zoomed it)."""
    try:
        _x, bottom = region.view2d.view_to_region(0.0, 0.0, clip=False)
        _x, top = region.view2d.view_to_region(0.0, 1000.0, clip=False)
    except (AttributeError, RuntimeError, TypeError):
        return 1.0
    zoom = abs(top - bottom) / 1000.0
    return zoom if zoom > 0.0 else 1.0


class _new_objects_since:
    """Diff bpy.data.objects around a block that runs a built-in import operator.

    Blender's built-in importers (e.g. import_scene.fbx) don't report which
    objects they created, unlike ModelImport.from_file's explicit
    created_objects parameter, so this is the only way to recover that list.
    """

    def __enter__(self):
        self._before = set(bpy.data.objects)
        self.created: list = []
        return self

    def __exit__(self, exc_type, exc_value, traceback):
        self.created = [obj for obj in bpy.data.objects if obj not in self._before]


def _simple_import_bind_existing_skeleton(imported_objects: list, skeleton) -> list:
    """Rebind this import's meshes and remove only its imported armatures."""
    mesh_objects = [obj for obj in imported_objects if obj.type == "MESH"]
    for obj in mesh_objects:
        for modifier in tuple(obj.modifiers):
            if modifier.type == "ARMATURE":
                obj.modifiers.remove(modifier)
        obj.parent = None
        modifier = obj.modifiers.new(name="Armature", type="ARMATURE")
        modifier.object = skeleton

    remaining = []
    for obj in imported_objects:
        if obj.type != "ARMATURE":
            remaining.append(obj)
            continue
        data = obj.data
        bpy.data.objects.remove(obj, do_unlink=True)
        if data is not None and data.users == 0 and data.name in bpy.data.armatures:
            bpy.data.armatures.remove(data)
    return remaining


def _simple_import_create_armature(
    context: Context,
    file_path: Path,
    mesh_objects: list,
    imported_objects: list | None = None,
):
    """Create the armature for an MDL imported from disk: the game's skeleton when the running
    plugin finds one for the file's name, else the model's bones without a rest pose.

    Returns (armature, note for the report or an empty string)."""
    from .instant_edit.skeleton import create_armature, request_skeleton

    model = XIVModel.from_file(str(file_path))
    game_skeleton, reason = request_skeleton(file_path)
    target_collection = context.collection or context.scene.collection
    previous_selection = tuple(context.selected_objects)
    previous_active = context.view_layer.objects.active
    armature_obj, report = create_armature(
        context, target_collection, "InstantEditArmature", model.bones, mesh_objects, game_skeleton,
        created_objects=imported_objects)

    for obj in mesh_objects:
        obj.parent = armature_obj
        modifier = obj.modifiers.new(name="Armature", type="ARMATURE")
        modifier.object = armature_obj

    for obj in previous_selection:
        if obj.name in bpy.data.objects:
            obj.select_set(True)
    context.view_layer.objects.active = (
        previous_active
        if previous_active is not None and previous_active.name in bpy.data.objects
        else armature_obj
    )
    if game_skeleton is None:
        return armature_obj, f"bones have no rest pose: {reason}" if report.placeholders else ""
    return armature_obj, report.summary()


def _simple_import_remove_objects(objects: list) -> None:
    """Remove only objects created by a failed simple import."""
    for obj in reversed(objects):
        if obj.name not in bpy.data.objects:
            continue
        data = getattr(obj, "data", None)
        object_type = getattr(obj, "type", "")
        bpy.data.objects.remove(obj, do_unlink=True)
        data_collection = {"MESH": bpy.data.meshes, "ARMATURE": bpy.data.armatures}.get(object_type)
        if data is not None and data_collection is not None and data.users == 0 and data.name in data_collection:
            data_collection.remove(data)


def _simple_import_select_objects(objects: list) -> None:
    for obj in tuple(bpy.context.selected_objects):
        obj.select_set(False)
    valid_objects = [obj for obj in objects if obj.name in bpy.data.objects]
    for obj in valid_objects:
        obj.select_set(True)
    if valid_objects:
        bpy.context.view_layer.objects.active = valid_objects[-1]


class _StashListError(RuntimeError):
    """A model Save to Stash wrote that its stash folder's list of exports couldn't take."""


def _source_files(objects) -> list[str]:
    """The files the meshes were imported from (Simple Import records them), each once, in order."""
    return list(dict.fromkeys(
        value for value in (obj.get("instant_edit_source_file") for obj in objects)
        if isinstance(value, str) and value.strip()))


def _source_stash_folders(objects) -> list[str]:
    """The stash folders the plugin sent the meshes' files from (Send to Blender records them), each once, in order."""
    return list(dict.fromkeys(
        value for value in (obj.get("instant_edit_stash_folder") for obj in objects)
        if isinstance(value, str) and value.strip()))


def _stash_name(value: str) -> str:
    """Simple Export's file name as Save to Stash takes it, without '.mdl'; "" when it can't take it.
    The name may name a stash folder too, so it can't hold characters folder names can't have."""
    from .instant_edit import sizes

    name = (value or "").strip()
    if not name or name in {".", ".."} or Path(name).name != name:
        return ""
    if name.lower().endswith(".mdl"):
        name = name[:-len(".mdl")]
    return name if name and sizes.file_part(name) == name else ""


# (cache base, sources, file name, source stash folders) and the stash folder they pick, for the panel.
_automatic_stash_folder: tuple = (None, "")


def automatic_stash_folder(context: Context) -> str:
    """The name of the stash folder Save to Stash picks when none is chosen; "" when the file name
    can't name one. For the panel, which draws often: it remembers its answer while the sources
    and name stay the same."""
    from .instant_edit import cache, stash

    global _automatic_stash_folder
    try:
        objects = XIVIE_OT_simple_export._objects(context, persist=False)
    except ContextValidationError:
        objects = []
    key = (cache.cache_base_directory(), tuple(_source_files(objects)), _stash_name(get_settings().export_name),
           tuple(_source_stash_folders(objects)))
    if _automatic_stash_folder[0] != key:
        try:
            folder = stash.target_folder(key[1], None, key[2], key[3]).name if key[2] else ""
        except ValueError:
            folder = ""
        _automatic_stash_folder = (key, folder)
    return _automatic_stash_folder[1]


class XIVIE_OT_simple_export(Operator):
    bl_idname = "xiv_ie.simple_export"
    bl_label = "Export Model File"
    bl_description = "Export the meshes chosen by Export Parts to the export folder in the selected format"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def description(cls, context, properties):
        if get_settings().export_destination == "STASH":
            return "Save the meshes chosen by Export Parts as an MDL into the plugin's stash"
        return cls.bl_description

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to export")
            return False
        if not visible_meshobj():
            cls.poll_message_set("No visible meshes to export")
            return False
        return True

    @staticmethod
    def _objects(context: Context, persist: bool = True) -> list:
        """The meshes Export Parts picks. Raises ContextValidationError without a needed Context.
        ``persist`` False stores no Context choice, as a panel's draw needs."""
        from .instant_edit.ops import export_destination_context, export_objects_for_scope

        scope = getattr(context.scene.xiv_ie_instant_edit_props, "export_scope", "VISIBLE")
        ref = export_destination_context(context, persist=persist) if scope == "CURRENT_COLLECTION" else None
        return export_objects_for_scope(ref, scope)

    @staticmethod
    def _left_out_warning() -> str:
        """One sentence naming the parts an import couldn't read (see store_left_out_parts) when the
        export writes over the model file it read, which loses them; "" otherwise."""
        from .instant_edit import sizes

        settings = get_settings()
        folder = bpy.path.abspath((settings.export_directory or "").strip())
        name = (settings.export_name or "").strip()
        if settings.export_destination == "STASH" or settings.model_format != "MDL" or not folder or not name:
            return ""
        if name.lower().endswith(".mdl"):
            name = name[:-len(".mdl")]
        size_names = sizes.export_names()
        names = [name] if size_names is None else [f"{name} {sizes.file_part(size)}" for size in size_names]
        written = {os.path.normcase((Path(folder) / f"{item}.mdl").resolve()) for item in names}
        parts = []
        for collection in context_collections():
            target = _value(collection, "target_file_path", "")
            if target and os.path.normcase(Path(target).resolve()) in written:
                parts.extend(left_out_parts(collection))
        return f"{left_out_warning(parts)}." if parts else ""

    def invoke(self, context: Context, event):
        # Racially scaled meshes are for preview; confirm before writing their scaled shape.
        # Confirm too before overwriting a model with parts the import couldn't read, before leaving
        # out shape keys while Keep Shape Keys is off, and before a batch of Magic Fit sizes, which
        # takes a while.
        from .instant_edit import sizes
        from .instant_edit.racial_scaling import simple_export_warning

        try:
            objects = self._objects(context)
        except ContextValidationError:
            objects = []
        scaled = simple_export_warning(objects)
        dropped = dropped_shape_keys_warning(objects)
        left_out = self._left_out_warning()
        size_count = sizes.batch_count()
        batch = " ".join(sizes.batch_warning(size_count)) if size_count else ""
        if not left_out and not scaled and not dropped and not batch:
            return self.execute(context)
        return context.window_manager.invoke_confirm(
            self,
            event,
            title="Export Without These Parts?" if left_out
            else "Export Racially Scaled Meshes?" if scaled
            else "Export Without Shape Keys?" if dropped else f"Export {size_count} Sizes?",
            message=" ".join(warning for warning in (batch, left_out, scaled, dropped) if warning),
            confirm_text="Export",
            icon="WARNING" if left_out or scaled or dropped else "QUESTION",
        )

    def execute(self, context: Context):
        from contextlib import nullcontext

        from .instant_edit import cache, sizes, stash, steps
        from .instant_edit.ops import _exporting_as_mdl

        settings = get_settings()
        # Save to Stash writes an MDL into the plugin's stash (instant_edit/stash.py) and lists it there.
        to_stash = settings.export_destination == "STASH"
        model_format = "MDL" if to_stash else settings.model_format
        name = (settings.export_name or "").strip()
        if to_stash:
            try:
                cache.ensure_cache_root()
            except (OSError, ValueError) as error:
                self.report({"ERROR"}, f"Could not use the cache folder: {error}")
                return {"CANCELLED"}
        else:
            # abspath("") (an empty setting, or "//" in a file that was never saved) is "", and Path("") is the
            # directory Blender was started from: the model would be written there, over whatever has its name.
            chosen = bpy.path.abspath((settings.export_directory or "").strip())
            directory = Path(chosen).resolve() if chosen else None
            if directory is None or not directory.is_dir():
                self.report({"ERROR"}, "Choose an existing export folder.")
                return {"CANCELLED"}
        if not name or name in {".", ".."} or Path(name).name != name or (to_stash and not _stash_name(name)):
            self.report({"ERROR"}, "Enter a valid file name without a path.")
            return {"CANCELLED"}

        suffix = {"MDL": ".mdl", "FBX": ".fbx", "GLTF": ".gltf"}[model_format]
        if name.lower().endswith(suffix):
            name = name[:-len(suffix)]
        scope = getattr(context.scene.xiv_ie_instant_edit_props, "export_scope", "VISIBLE")
        try:
            objects = self._objects(context)
        except ContextValidationError as error:
            message = (
                "Select a Context before exporting the Context Collection."
                if scope == "CURRENT_COLLECTION" else str(error)
            )
            self.report({"ERROR"}, message)
            return {"CANCELLED"}
        if not objects:
            self.report({"ERROR"}, "No visible mesh objects match Export Parts.")
            return {"CANCELLED"}
        refusal = customize_plus_refusal(objects)
        if refusal:
            self.report({"ERROR"}, refusal)
            return {"CANCELLED"}
        from .instant_edit.ops import export_destination_context
        try:
            collection = export_destination_context(context, persist=False).collection
        except ContextValidationError:
            collection = None
        # A refused export leaves no undo step, so everything is checked before prepare_for_export
        # changes the meshes. Those without an armature get this one there.
        fallback_armature = export_armature(objects, collection)
        # The game only takes weighted triangles, whichever format carries them there.
        not_triangulated = triangulation_refusals(objects)
        if not_triangulated:
            self.report({"ERROR"}, "Not triangulated: " + ", ".join(not_triangulated))
            return {"CANCELLED"}
        no_armature = check_armatures(objects, fallback_armature)
        if no_armature:
            self.report({"ERROR"}, "No armature: " + ", ".join(no_armature))
            return {"CANCELLED"}
        unweighted = check_weights(objects, no_armature, fallback_armature)
        if unweighted:
            self.report({"ERROR"}, "No bone weights: " + ", ".join(unweighted))
            return {"CANCELLED"}
        uv_problems = check_uv_layers(objects) if model_format == "MDL" else []
        if uv_problems:
            self.report({"ERROR"}, " ".join(uv_problems))
            return {"CANCELLED"}
        size_issue = sizes.picked_issue(context.scene) if sizes.wanted() else ""
        if size_issue:
            self.report({"ERROR"}, size_issue)
            return {"CANCELLED"}
        from .instant_edit.racial_scaling import simple_export_warning

        scaled = simple_export_warning(objects)
        dropped = dropped_shape_keys_warning(objects)
        left_out = self._left_out_warning()

        def done(report, written):
            from .instant_edit.ops import refresh_variant_targets_after_operation

            get_export_stats(bpy.context)
            # A model saved to the stash goes into no Penumbra mod, so there are no targets to refresh.
            refresh_error = None if folder is not None else refresh_variant_targets_after_operation(bpy.context)
            message = f"Exported {', '.join(written)}" if written else f"Exported {name}{suffix}"
            if folder is not None:
                message += f" to the stash folder {folder.name}"
            warnings = [warning for warning in (left_out, scaled, dropped) if warning]
            if warnings:
                message += ". " + " ".join(warnings)
            if refresh_error is not None:
                message += f"; could not refresh Penumbra targets: {refresh_error}"
            report({"WARNING"} if refresh_error is not None or warnings else {"INFO"}, message)

        def failed(report, error):
            report({"ERROR"}, str(error) if isinstance(error, _StashListError) else f"Export failed: {error}")

        # The stash folder: the one chosen, else the one the plugin sent the meshes' file from (inside
        # the cache or not), else the one in the cache holding a file the meshes came from, else a new
        # one named after the file. The models go in its Blender folder.
        folder, sources, hair_skeleton = None, [], None
        if to_stash:
            # A hair's own rig goes in the list too, so a mod pack built from the model gets its skeleton.
            from .instant_edit.hair_rig import hair_skeleton_payload

            hair_skeleton, hair_skeleton_issue = hair_skeleton_payload(
                objects, reset_scaling=settings.reset_scaling_on_export, fallback=fallback_armature, reach=True)
            if hair_skeleton_issue:
                self.report({"ERROR"}, hair_skeleton_issue)
                return {"CANCELLED"}
            source_files = _source_files(objects)
            try:
                folder = stash.target_folder(source_files, settings.export_stash_folder, name,
                                             _source_stash_folders(objects))
            except ValueError:
                self.report({"ERROR"}, "Choose a folder in the Stash menu.")
                return {"CANCELLED"}
            sources = stash.export_sources(source_files)
            directory = folder / stash.EXPORTS_FOLDER
            try:
                directory.mkdir(parents=True, exist_ok=True)
            except OSError as error:
                failed(self.report, error)
                return {"CANCELLED"}
        # Meshes without an armature get the selected Context's, and every mesh its transforms applied.
        prepare_for_export(objects, collection)
        auto_triangulate(objects)

        def listed(file_name):
            """List ``file_name``, just written, in the stash folder's blender-exports.json, which
            the plugin reads to show the model."""
            if folder is None:
                return
            try:
                stash.record_export(folder, directory / file_name, sources, hair_skeleton)
            except (OSError, ValueError) as error:
                raise _StashListError(f"Saved {file_name}, but could not add it to the stash list: {error}") from error

        def as_model_format():
            """The scene's Format for the export, which SceneHandler reads: MDL for the stash
            (the Format the panel hides there may be another), else as it is."""
            return _exporting_as_mdl() if to_stash else nullcontext()

        if sizes.wanted():
            # A file per size picked in Magic Fit, the size added to its name, a size at a time
            # with Blender drawing between them (steps.start).
            def size_steps():
                written = []
                exports = None

                def session(exported):
                    nonlocal exports
                    exports = ShapeExports(exported, model_format)
                    return exports

                def export(_sized, _index, size_name):
                    file_name = f"{name} {sizes.file_part(size_name)}"
                    exports.write(directory / file_name)
                    written.append(file_name + suffix)
                    listed(file_name + suffix)

                # Inside the steps: with a window, steps.start returns before they run.
                with as_model_format():
                    yield from sizes.export_steps(objects, export, session)
                return written

            return steps.start(context, size_steps(), done, failed, self.report,
                               "Sizes already exported remain in the folder.")
        try:
            with as_model_format():
                export_result(directory / name, model_format, export_objects=objects)
            listed(name + suffix)
        except Exception as error:
            failed(self.report, error)
            return {"CANCELLED"}
        done(self.report, [])
        return {"FINISHED"}


class XIVIE_OT_select_stash_folder(Operator):
    bl_idname = "xiv_ie.select_stash_folder"
    bl_label = "Select Stash Folder"
    bl_description = "Save into this stash folder"
    bl_options = {"INTERNAL"}

    # A folder name in the stash; empty picks it from the model.
    folder: StringProperty(options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def description(cls, context, properties):
        if not properties.folder:
            return "Save into the stash folder the model came from, or a new one named after the file"
        return cls.bl_description

    def execute(self, _context):
        get_settings().export_stash_folder = self.folder
        return {"FINISHED"}


_IMPORT_SUFFIXES = {"MDL": (".mdl",), "FBX": (".fbx",), "GLTF": (".gltf", ".glb"), "DAE": (".dae",)}


def _collada_importer():
    """The operator that imports .dae files: Blender 4.5's own, or on Blender 5 (which dropped it)
    one a COLLADA add-on registers. None when there is neither. Looked up at each import, so an
    add-on enabled later counts."""
    for module, name in (("wm", "collada_import"), ("import_scene", "collada")):
        operator = getattr(getattr(bpy.ops, module), name)
        try:
            operator.get_rna_type()
        except KeyError:
            continue
        return operator
    return None


class XIVIE_OT_simple_import(Operator):
    bl_idname = "xiv_ie.simple_import"
    bl_label = "Import Model File"
    bl_description = "Import one or more MDL, FBX, glTF, or COLLADA files into the current scene"
    bl_options = {"REGISTER", "UNDO"}

    filepath: StringProperty(options={"HIDDEN"})  # type: ignore
    # The file browser fills these when several files are selected.
    directory: StringProperty(subtype="DIR_PATH", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    files: CollectionProperty(type=OperatorFileListElement, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    filter_glob: StringProperty(
        default="*.mdl;*.fbx;*.gltf;*.glb;*.dae",
        subtype="FILE_PATH",
        options={"HIDDEN"},
    )  # type: ignore
    import_format: EnumProperty(
        items=[
            ("AUTO", "Automatic", "Detect the format from the file extension"),
            ("MDL", "MDL", "FFXIV model"),
            ("FBX", "FBX", "Autodesk FBX"),
            ("GLTF", "glTF", "glTF"),
            ("DAE", "COLLADA", "COLLADA (.dae)"),
        ],
        default="AUTO",
        options={"HIDDEN", "SKIP_SAVE"},
    )  # type: ignore
    # The bridge imports from the plugin's package folders, which aren't export folders.
    keep_export_directory: BoolProperty(default=False, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to import")
            return False
        return True

    def invoke(self, context: Context, event):
        context.window_manager.fileselect_add(self)
        return {"RUNNING_MODAL"}

    def _file_paths(self) -> list[Path]:
        names = [item.name for item in self.files if item.name]
        if names and self.directory:
            directory = Path(bpy.path.abspath(self.directory))
            return [(directory / name).resolve() for name in names]
        return [Path(bpy.path.abspath(self.filepath)).resolve()]

    def _import_format(self, file_path: Path) -> tuple[str, tuple]:
        """The format to import file_path as and the suffixes that format takes."""
        import_format = self.import_format
        if import_format == "AUTO":
            suffix = file_path.suffix.casefold()
            import_format = next(
                (name for name, suffixes in _IMPORT_SUFFIXES.items() if suffix in suffixes), "")
        return import_format, _IMPORT_SUFFIXES.get(import_format, ())

    @staticmethod
    def _import_file(context: Context, file_path: Path, import_format: str, skeleton) -> tuple[list, str]:
        """Import one file. Returns (its objects, a note on its skeleton and parts it couldn't read);
        on failure removes what it created and raises."""
        imported_objects = []
        tracker = None
        skeleton_note = ""
        try:
            if import_format == "MDL":
                from .io.model import ModelImport

                # The importer appends each object to this list as it makes it, so the list is what a failure part-way
                # has to remove; imported_objects is only reassigned once the importer has returned.
                created_objects = imported_objects = []
                unread_parts = []
                imported = ModelImport.from_file(
                    str(file_path),
                    file_path.stem,
                    select_objects=False,
                    created_objects=created_objects,
                    left_out_parts=unread_parts,
                )
                imported_objects = list(created_objects or imported)
                mesh_objects = [obj for obj in imported_objects if obj.type == "MESH"]
                if skeleton is not None:
                    imported_objects = _simple_import_bind_existing_skeleton(imported_objects, skeleton)
                elif mesh_objects:
                    _armature, skeleton_note = _simple_import_create_armature(
                        context,
                        file_path,
                        mesh_objects,
                        imported_objects,
                    )
                skeleton_note = "; ".join(note for note in (left_out_warning(unread_parts), skeleton_note) if note)
            else:
                with _new_objects_since() as tracker:
                    if import_format == "FBX":
                        result = bpy.ops.import_scene.fbx(
                            filepath=str(file_path),
                            colors_type="LINEAR",
                        )
                    elif import_format == "DAE":
                        importer = _collada_importer()
                        if importer is None:
                            raise RuntimeError("Blender 5 needs a COLLADA add-on to import .dae files")
                        result = importer(filepath=str(file_path))
                    else:
                        # Bone shapes add an Icosphere in a glTF_not_exported collection.
                        result = bpy.ops.import_scene.gltf(
                            filepath=str(file_path),
                            disable_bone_shape=True,
                        )
                imported_objects = tracker.created
                if "FINISHED" not in result:
                    raise RuntimeError("the importer was cancelled")
                if skeleton is not None:
                    imported_objects = _simple_import_bind_existing_skeleton(imported_objects, skeleton)

                import_instance_id = uuid.uuid4().hex
                for obj in imported_objects:
                    if obj.type == "MESH":
                        obj["instant_edit_import_instance_id"] = import_instance_id
            # Save to Stash saves next to the stash folder this file came from.
            for obj in imported_objects:
                if obj.type == "MESH":
                    obj["instant_edit_source_file"] = str(file_path)
        except Exception:
            # The tracker records what the FBX/glTF importer made when it was left, by an exception too.
            _simple_import_remove_objects(tracker.created if tracker is not None and not imported_objects else imported_objects)
            raise
        return imported_objects, skeleton_note

    @staticmethod
    def _share_armatures(context: Context, imported_objects: list, batch_armatures: list) -> tuple[list, int, list]:
        """Move this file's meshes onto an armature from an earlier file in the batch with the
        same layout (Sims parts exported one file each), deleting its own copy.
        Returns (the file's remaining objects, how many armatures were merged, errors). An
        armature that fails to merge stays, with the file's objects already imported."""
        from .mesh.armatures import matching_layout, merge_into

        meshes = [obj for obj in imported_objects if obj.type == "MESH"]
        merged = []
        errors = []
        for armature in [obj for obj in imported_objects if obj.type == "ARMATURE"]:
            try:
                base = next((kept for kept in batch_armatures if matching_layout(kept, armature)), None)
                if base is None:
                    batch_armatures.append(armature)
                    continue
                merge_into(context, base, armature, meshes)
            except Exception as error:
                errors.append(str(error))
                continue
            merged.append(armature)
        remaining = [obj for obj in imported_objects if not any(obj is gone for gone in merged)]
        return remaining, len(merged), errors

    # The last import's result, for the bridge: the plugin's Send to Blender shows it in game.
    last_report: tuple[str, str] = ("INFO", "")

    def _finish(self, level: set, message: str) -> None:
        type(self).last_report = (next(iter(level)), message)
        self.report(level, message)

    def execute(self, context: Context):
        file_paths = self._file_paths()
        settings = get_settings()
        skeleton = settings.simple_import_skeleton
        use_existing_skeleton = settings.simple_import_use_existing_skeleton

        if use_existing_skeleton and (skeleton is None or skeleton.type != "ARMATURE"):
            self._finish({"ERROR"}, "Choose an existing armature for the imported meshes.")
            return {"CANCELLED"}

        jobs = []
        problems = []
        for file_path in file_paths:
            import_format, expected_suffixes = self._import_format(file_path)
            if file_path.is_file() and file_path.suffix.casefold() in expected_suffixes:
                jobs.append((file_path, import_format))
                continue
            valid = "/".join(
                item[1:].upper() for item in (expected_suffixes or (".mdl", ".fbx", ".gltf", ".glb", ".dae")))
            if len(file_paths) == 1:
                self._finish({"ERROR"}, f"Choose a valid {valid} file.")
                return {"CANCELLED"}
            problems.append(f"{file_path.name} is not a valid {valid} file")

        all_objects = []
        imported_names = []
        skeleton_notes = []
        last_folder = None
        # Armatures kept so far; a later file whose armature matches one shares it instead.
        batch_armatures = []
        merged_count = 0
        for file_path, import_format in jobs:
            try:
                imported_objects, skeleton_note = self._import_file(
                    context, file_path, import_format, skeleton if use_existing_skeleton else None)
            except Exception as error:
                if len(file_paths) == 1:
                    self._finish({"ERROR"}, f"Import failed: {error}")
                    return {"CANCELLED"}
                problems.append(f"{file_path.name} failed: {error}")
                continue
            if not use_existing_skeleton:
                imported_objects, merged, errors = self._share_armatures(
                    context, imported_objects, batch_armatures)
                merged_count += merged
                problems.extend(f"{file_path.name} kept its own armature: {error}" for error in errors)
            all_objects.extend(imported_objects)
            imported_names.append(file_path.name)
            if skeleton_note:
                skeleton_notes.append(
                    skeleton_note if len(jobs) == 1 else f"{file_path.name}: {skeleton_note}")
            last_folder = file_path.parent

        if not imported_names:
            self._finish({"ERROR"}, "Import failed: " + "; ".join(problems))
            return {"CANCELLED"}

        _simple_import_select_objects(all_objects)
        if (settings.simple_import_set_export_directory and not self.keep_export_directory
                and last_folder is not None):
            settings.export_directory = str(last_folder)

        from .instant_edit.ops import refresh_variant_targets_after_operation

        refresh_error = refresh_variant_targets_after_operation(context)
        imported_count = sum(obj.type == "MESH" for obj in all_objects)
        count_text = f" ({imported_count} mesh object{'s' if imported_count != 1 else ''})" if imported_count else ""
        files_text = imported_names[0] if len(imported_names) == 1 else f"{len(imported_names)} files"
        message = f"Imported {files_text}{count_text}"
        notes = skeleton_notes + problems
        if merged_count:
            message += f"; {merged_count} matching armature{'s' if merged_count != 1 else ''} combined"
        if notes:
            message += "; " + "; ".join(notes)
        if refresh_error is not None:
            message += f"; could not refresh Penumbra targets: {refresh_error}"
        self._finish({"WARNING"} if refresh_error is not None or notes else {"INFO"}, message)
        return {"FINISHED"}


class XIVIE_OT_restore_backup(Operator):
    bl_idname = "xiv_ie.restore_backup"
    bl_label = "Restore Backup"
    bl_description = "Restore this backup after backing up the current model"
    bl_options = {"REGISTER", "UNDO"}

    backup_name: StringProperty(options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    def invoke(self, context: Context, event):
        folder, _source = target_folder(get_settings(), context)
        entry = next((item for item in list_backups(folder) if item.path.name == self.backup_name), None)
        if entry is None:
            self.report({"ERROR"}, "That backup no longer exists.")
            return {"CANCELLED"}
        stamp = entry.created.astimezone().strftime("%Y-%m-%d %H:%M:%S")
        return context.window_manager.invoke_confirm(
            self,
            event,
            title="Restore Backup?",
            message=(
                f"Replace {entry.original_name} with the backup from {stamp}? "
                "The current file is backed up first."
            ),
            confirm_text="Restore",
            icon="WARNING",
        )

    def execute(self, context: Context):
        settings = get_settings()
        folder, source = target_folder(settings, context)
        if folder is None:
            self.report({"ERROR"}, "The target export folder is unavailable.")
            return {"CANCELLED"}
        entry = next((item for item in list_backups(folder) if item.path.name == self.backup_name), None)
        if entry is None:
            self.report({"ERROR"}, "That backup no longer exists.")
            return {"CANCELLED"}
        try:
            quick = False
            try:
                from .instant_edit.context import ContextValidationError
                from .instant_edit.ops import (export_destination_context,
                                               plugin_warning_summary,
                                               restore_quick_backup)

                ref = export_destination_context(context)
                quick = source == "Quick Export target" and entry.original_name.lower().endswith(".mdl")
                if quick:
                    result = restore_quick_backup(context, entry.path.name)
            except (ContextValidationError, ImportError):
                pass
            if not quick:
                restore_local(folder, entry)
        except Exception as error:
            self.report({"ERROR"}, f"Restore failed: {error}")
            return {"CANCELLED"}
        warnings = result.get("warnings", []) if quick else []
        message = (
            f"Restored {entry.original_name} with warnings: {plugin_warning_summary(warnings)}"
            if warnings else f"Restored {entry.original_name}"
        )
        self.report({"WARNING"} if warnings else {"INFO"}, message)
        return {"FINISHED"}


class XIVIE_OT_import_backup(Operator):
    bl_idname = "xiv_ie.import_backup"
    bl_label = "Import Backup"
    bl_description = "Import this model backup into a new collection"
    bl_options = {"REGISTER", "UNDO"}

    backup_name: StringProperty(options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        return context.mode == "OBJECT"

    def execute(self, context: Context):
        folder, _source = target_folder(get_settings(), context)
        if folder is None:
            self.report({"ERROR"}, "The target export folder is unavailable.")
            return {"CANCELLED"}
        entry = next((item for item in list_backups(folder) if item.path.name == self.backup_name), None)
        if entry is None:
            self.report({"ERROR"}, "That backup no longer exists.")
            return {"CANCELLED"}
        collection = bpy.data.collections.new(f"Backup - {Path(entry.original_name).stem}")
        context.scene.collection.children.link(collection)
        is_mdl = entry.original_name.lower().endswith(".mdl")
        tracker = _new_objects_since()
        unread_parts = []
        try:
            with tracker:
                if is_mdl:
                    from .io.model import ModelImport

                    imported = ModelImport.from_file(
                        str(entry.path), Path(entry.original_name).stem,
                        collection=collection, require_collection=True, left_out_parts=unread_parts,
                    )
                    count = len(imported)
                else:
                    result = bpy.ops.import_scene.fbx(filepath=str(entry.path), colors_type="LINEAR")
                    if "FINISHED" not in result:
                        raise RuntimeError("Blender FBX importer did not finish")
            if not is_mdl:
                new_objects = tracker.created
                for obj in new_objects:
                    if collection not in obj.users_collection:
                        collection.objects.link(obj)
                    for old_collection in tuple(obj.users_collection):
                        if old_collection != collection:
                            old_collection.objects.unlink(obj)
                count = len(new_objects)
        except Exception as error:
            for obj in tracker.created:
                bpy.data.objects.remove(obj, do_unlink=True)
            if collection.name in bpy.data.collections:
                bpy.data.collections.remove(collection)
            self.report({"ERROR"}, f"Import failed: {error}")
            return {"CANCELLED"}
        from .instant_edit.ops import refresh_variant_targets_after_operation

        refresh_error = refresh_variant_targets_after_operation(context)
        message = (
            f"Imported {entry.original_name} into {collection.name} "
            f"({count} object{'s' if count != 1 else ''})"
        )
        if unread_parts:
            message += f"; {left_out_warning(unread_parts)}"
        if refresh_error is not None:
            message += f"; could not refresh Penumbra targets: {refresh_error}"
        self.report({"WARNING"} if refresh_error is not None or unread_parts else {"INFO"}, message)
        return {"FINISHED"}


class XIVIE_OT_clear_backups(Operator):
    bl_idname = "xiv_ie.clear_backups"
    bl_label = "Clear All Backups"
    bl_description = "Delete all model backups in the current target folder"
    # Not REGISTER: Repeat Last would delete another target's backups without the confirmation.

    folder_label: StringProperty(options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    backup_count: IntProperty(default=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    def invoke(self, context: Context, event):
        folder, _source = target_folder(get_settings(), context)
        self.folder_label = str(folder) if folder is not None else "Unavailable folder"
        self.backup_count = len(list_backups(folder))
        # invoke_confirm never calls draw(); the dialog must show what is deleted.
        return context.window_manager.invoke_props_dialog(
            self, width=460, title="Delete All Backups?", confirm_text="Delete")

    def draw(self, context: Context):
        layout = self.layout
        count = self.backup_count
        layout.label(text=f"Delete {count} backup{'s' if count != 1 else ''} from:", icon="ERROR")
        layout.label(text=self.folder_label, icon="BLANK1")
        layout.label(text="This cannot be undone.", icon="BLANK1")

    def execute(self, context: Context):
        folder, source = target_folder(get_settings(), context)
        if source == "Quick Export target":
            try:
                from .instant_edit.ops import clear_quick_backups
                clear_quick_backups(context)
                removed = self.backup_count
            except Exception as error:
                self.report({"ERROR"}, f"Could not delete backups: {error}")
                return {"CANCELLED"}
        else:
            removed = clear_backups(folder)
        self.report({"INFO"}, f"Cleared {removed} backup{'s' if removed != 1 else ''}.")
        return {"FINISHED"}


class XIVIE_OT_drag_mesh_order(Operator):
    bl_idname = "xiv_ie.drag_mesh_order"
    bl_label = "Drag to Reorder"
    bl_description = "Click, move the pointer to the new position, then click again to drop"
    bl_options = {"REGISTER", "UNDO", "BLOCKING"}

    scope: EnumProperty(
        items=(
            ("GROUP", "Mesh Group", "Reorder the entire mesh group"),
            ("PART", "Mesh Part", "Move this part within or between mesh groups"),
        ),
        default="GROUP",
        options={"HIDDEN", "SKIP_SAVE"},
    )  # type: ignore
    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part_instance: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        return context.mode == "OBJECT"

    @classmethod
    def description(cls, context, properties):
        item = "mesh group" if properties.scope == "GROUP" else "mesh part"
        # Blender runs button operators on release, so the drag starts on a click.
        return (
            f"Click to pick up this {item}, move the pointer to the new position, "
            "and click again to drop. Esc or right-click cancels"
        )

    def invoke(self, context: Context, event):
        global _ACTIVE_MESH_DRAG, _ACTIVE_MESH_DRAG_PLAN
        try:
            self._session = DragSession(
                scene_parts(),
                ListMetrics.from_preferences(context.preferences),
                self.scope,
                self.mesh_group,
                self.mesh_part,
                self.mesh_part_instance,
            )
        except LookupError as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        # The layout is in unzoomed pixels; Ctrl+Middle-mouse can zoom the sidebar.
        self._zoom = _region_zoom(getattr(context, "region", None))
        self._start_y = event.mouse_y
        self._visible_objects = tuple(visible_meshobj())
        _ACTIVE_MESH_DRAG = self._session.drag_state()
        _ACTIVE_MESH_DRAG_PLAN = self._session.plan()

        context.window.cursor_modal_set("MOVE_Y")
        context.workspace.status_text_set(
            "Move the pointer to the new position and click to drop; Esc or right-click to cancel"
        )
        context.window_manager.modal_handler_add(self)
        _redraw(context)
        return {"RUNNING_MODAL"}

    def modal(self, context: Context, event):
        global _ACTIVE_MESH_DRAG, _ACTIVE_MESH_DRAG_PLAN
        if event.type == "MOUSEMOVE":
            if self._session.update((self._start_y - event.mouse_y) / self._zoom):
                _ACTIVE_MESH_DRAG = self._session.drag_state()
                _ACTIVE_MESH_DRAG_PLAN = self._session.plan()
                _redraw(context)
            return {"RUNNING_MODAL"}

        if event.type in {"ESC", "RIGHTMOUSE", "WINDOW_DEACTIVATE"}:
            if event.type == "WINDOW_DEACTIVATE" or event.value == "PRESS":
                return self._finish(context, cancelled=True)

        if event.type in {"RET", "NUMPAD_ENTER", "SPACE"} and event.value == "PRESS":
            return self._finish(context, cancelled=False)

        if event.type == "LEFTMOUSE":
            if event.value == "RELEASE":
                return self._finish(context, cancelled=False)

        return {"RUNNING_MODAL"}

    def _finish(self, context: Context, cancelled: bool):
        global _ACTIVE_MESH_DRAG, _ACTIVE_MESH_DRAG_PLAN
        _ACTIVE_MESH_DRAG = None
        _ACTIVE_MESH_DRAG_PLAN = None
        context.window.cursor_modal_restore()
        context.workspace.status_text_set(None)
        plan = self._session.plan()
        if not cancelled and plan:
            try:
                commit_mesh_id_plan(plan, self._visible_objects, self._session.group_move())
            except ValueError as error:
                self.report({"ERROR"}, str(error))
                cancelled = True
        _redraw(context)
        return {"CANCELLED"} if cancelled or not plan else {"FINISHED"}


class XIVIE_OT_untangle_mesh_groups(Operator):
    bl_idname = "xiv_ie.untangle_mesh_groups"
    bl_label = "Untangle Mesh Groups"
    bl_description = (
        "Move parts with a different material to new mesh groups "
        "and renumber parts without duplicates or gaps"
    )
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to untangle mesh groups")
            return False
        return True

    def execute(self, context: Context):
        visible = tuple(visible_meshobj())
        follow_hand_changed_slots(visible)
        parts = list_parts(visible)
        placement = untangled_placement(parts)
        plan = placement_plan(parts, placement)
        if not plan:
            self.report({"INFO"}, "Nothing to untangle.")
            return {"CANCELLED"}
        try:
            commit_mesh_id_plan(plan, visible)
        except ValueError as error:
            self.report({"ERROR"}, f"Could not untangle mesh groups: {error}")
            return {"CANCELLED"}
        moved = [part for part in parts if placement[part.ident][0] != part.group]
        renumbered = sum(placement[part.ident] != (part.group, part.part) for part in parts) - len(moved)
        if moved:
            groups = len({placement[part.ident][0] for part in moved})
            message = (
                f"Moved {len(moved)} part{'s' if len(moved) != 1 else ''} to "
                f"{groups} new mesh group{'s' if groups != 1 else ''}"
                f"{f' and renumbered {renumbered}' if renumbered else ''}."
            )
        else:
            message = f"Renumbered {renumbered} part{'s' if renumbered != 1 else ''}."
        self.report({"INFO"}, message)
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_select_mesh_part(Operator):
    bl_idname = "xiv_ie.select_mesh_part"
    bl_label = "Select Mesh Part"
    bl_description = "Select this part's objects; Shift-click adds or removes them"
    bl_options = {"REGISTER", "UNDO"}

    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part_instance: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    extend: BoolProperty(name="Extend", default=False, options={"SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to select mesh parts")
            return False
        return True

    @classmethod
    def description(cls, context, properties):
        lines = [cls.bl_description]
        group = find_material_group(context, properties.mesh_group)
        if group is not None:
            if properties.mesh_part in material_mismatch_parts(group.objects):
                lines.append("Uses a different material from the rest of the mesh group.")
            instances = mesh_part_instances(group.objects, properties.mesh_group, properties.mesh_part)
            if len(instances) > 1:
                lines.append("Another visible part uses the same number. Use Untangle Mesh Groups to give each part its own.")
        return "\n".join(lines)

    def invoke(self, context: Context, event):
        self.extend = event.shift
        return self.execute(context)

    def execute(self, context: Context):
        objects = mesh_part_instance_objects(
            visible_meshobj(),
            self.mesh_group,
            self.mesh_part,
            self.mesh_part_instance or None,
        )
        objects = [obj for obj in objects if obj.name in context.view_layer.objects]
        if not objects:
            self.report({"ERROR"}, f"Mesh part {self.mesh_group}.{self.mesh_part} is no longer visible.")
            return {"CANCELLED"}
        # Shift-click toggles like the Outliner: a fully selected part is removed.
        deselect = self.extend and all(obj.select_get() for obj in objects)
        if not self.extend:
            for obj in context.selected_objects:
                obj.select_set(False)
        for obj in objects:
            obj.select_set(not deselect)
        if not deselect:
            context.view_layer.objects.active = objects[0]
        _redraw(context)
        return {"FINISHED"}


def _share_local_views(context: Context, pairs) -> None:
    """Show each copy in every local view its original is shown in, as Duplicate does."""
    if context.screen is None:
        return
    for area in context.screen.areas:
        space = area.spaces.active if area.type == "VIEW_3D" else None
        if space is None or space.local_view is None:
            continue
        for original, copy in pairs:
            if original.local_view_get(space):
                copy.local_view_set(space, True)


def _flip_normals_in_edit_mode(context: Context, objects) -> None:
    """Run Edit Mode's Normals > Flip on every face of `objects`, leaving them selected.

    Only the Edit Mode operator also reverses custom normals, which imported
    meshes carry; Mesh.flip_normals() and bmesh's reverse_faces leave them.
    """
    for obj in context.selected_objects:
        obj.select_set(False)
    for obj in objects:
        obj.select_set(True)
    context.view_layer.objects.active = objects[0]
    bpy.ops.object.mode_set(mode="EDIT")
    try:
        if any(obj.mode != "EDIT" for obj in objects):
            raise RuntimeError("failed to switch the duplicate to Edit Mode")
        # Hidden faces are neither selected nor flipped, so reveal them on the copy first.
        bpy.ops.mesh.reveal()
        bpy.ops.mesh.select_all(action="SELECT")
        bpy.ops.mesh.flip_normals()
    finally:
        bpy.ops.object.mode_set(mode="OBJECT")


def _remove_objects(objects) -> None:
    for obj in objects:
        mesh = obj.data
        bpy.data.objects.remove(obj, do_unlink=True)
        if mesh is not None and mesh.users == 0:
            bpy.data.meshes.remove(mesh)


class XIVIE_OT_duplicate_backfaces(Operator):
    bl_idname = "xiv_ie.duplicate_backfaces"
    bl_label = "Duplicate with Backfaces"
    bl_description = (
        "Duplicate this part with flipped normals and insert it as the next part number"
    )
    bl_options = {"REGISTER", "UNDO"}

    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part_instance: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to duplicate mesh parts")
            return False
        return True

    def execute(self, context: Context):
        visible = tuple(visible_meshobj())
        originals = mesh_part_instance_objects(
            visible,
            self.mesh_group,
            self.mesh_part,
            self.mesh_part_instance or None,
        )
        if not originals:
            self.report({"ERROR"}, f"Mesh part {self.mesh_group}.{self.mesh_part} is no longer visible.")
            return {"CANCELLED"}
        copies = backface_copies(originals)
        _share_local_views(context, list(zip(originals, copies)))
        try:
            _flip_normals_in_edit_mode(context, copies)
            objects = visible + tuple(copies)
            parts = list_parts(objects)
            added = next(part for part in parts if copies[0] in part.objects)
            # The copy shares the original's number, so dropping it one higher
            # inserts it: parts in the way move up until a free number.
            placement = moved_part(parts, added.ident, self.mesh_group, self.mesh_part + 1)
            commit_mesh_id_plan(placement_plan(parts, placement), objects)
        except (RuntimeError, ValueError) as error:
            _remove_objects(copies)
            self.report({"ERROR"}, f"Could not add the backface part: {error}")
            return {"CANCELLED"}
        self.report({"INFO"}, f"Added part {self.mesh_group}.{self.mesh_part + 1} with flipped normals")
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_bake_mesh_copy(Operator):
    bl_idname = "xiv_ie.bake_mesh_copy"
    bl_label = "Duplicate with Modifiers Applied"
    bl_description = (
        "Duplicate this part with shape keys and modifiers applied, keeping the "
        "Armature modifier and hiding the original"
    )
    bl_options = {"REGISTER", "UNDO"}

    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part_instance: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to duplicate with modifiers applied")
            return False
        return True

    def execute(self, context: Context):
        originals = mesh_part_instance_objects(
            tuple(visible_meshobj()),
            self.mesh_group,
            self.mesh_part,
            self.mesh_part_instance or None,
        )
        if not originals:
            self.report({"ERROR"}, f"Mesh part {self.mesh_group}.{self.mesh_part} is no longer visible.")
            return {"CANCELLED"}
        copies = []
        for obj in originals:
            try:
                copies.append(baked_copy(obj))
            except RuntimeError as error:
                _remove_objects(copies)
                self.report({"ERROR"}, f"Could not duplicate {obj.name}: {error}")
                return {"CANCELLED"}
            info = mesh_name_info(obj)
            if not info.prefix:
                # Blender made the copy's name unique by changing the part number at its end.
                copies[-1].name = free_mesh_object_name(
                    info.mesh_group, info.mesh_part, info.label, info.lod, at_end=True)
        _share_local_views(context, list(zip(originals, copies)))
        for obj in originals:
            obj.hide_set(True)
        for obj in context.view_layer.objects:
            obj.select_set(obj in copies)
        context.view_layer.objects.active = copies[0]
        if len(copies) == 1:
            self.report({"INFO"}, f"Created {copies[0].name} and hid {originals[0].name}")
        else:
            self.report({"INFO"}, f"Created {len(copies)} copies and hid the originals")
        _redraw(context)
        return {"FINISHED"}


# The material path a mesh exports in place of its slot material, and its alias.
_MATERIAL_PATH_PROPERTIES = ("xiv_material", "instant_edit_xiv_material")


def _face_materials(obj) -> list:
    """The materials `obj`'s faces use, in slot order; a mesh without faces has its first slot's."""
    slots = obj.material_slots
    if not slots:
        return [None]
    indices = [0] * len(obj.data.polygons)
    obj.data.polygons.foreach_get("material_index", indices)
    materials = []
    for index in sorted({min(index, len(slots) - 1) for index in indices} or {0}):
        if slots[index].material not in materials:
            materials.append(slots[index].material)
    return materials


def _merge_material_slots(obj) -> None:
    """Point every face at the first slot holding its material, so Separate makes one piece per material."""
    first = {}
    remap = [first.setdefault(slot.material, index) for index, slot in enumerate(obj.material_slots)]
    indices = [0] * len(obj.data.polygons)
    obj.data.polygons.foreach_get("material_index", indices)
    merged = [remap[min(index, len(remap) - 1)] for index in indices]
    if merged != indices:
        obj.data.polygons.foreach_set("material_index", merged)


def _can_separate(obj) -> bool:
    """Whether Edit Mode takes `obj`: not one linked from another file, nor a library override. Linked
    mesh data another object uses too is fine, since the split works on a copy of it."""
    mesh = obj.data
    return (obj.library is None and obj.override_library is None and mesh.override_library is None
            and (mesh.library is None or mesh.users > 1))


def _separate_by_material(context: Context, obj) -> list:
    """Split `obj` with Edit Mode's Separate by Material and return its pieces, `obj` first.

    Edit Mode takes in every selected mesh, so only `obj` is selected while it runs.
    """
    if obj.data.users > 1:
        obj.data = obj.data.copy()
    _merge_material_slots(obj)
    for other in context.selected_objects:
        other.select_set(False)
    obj.select_set(True)
    context.view_layer.objects.active = obj
    active_key = obj.active_shape_key_index
    key_names = {block.name for block in obj.data.shape_keys.key_blocks} if obj.data.shape_keys else set()
    # Edit Mode then works on the basis shape.
    obj.active_shape_key_index = 0
    with _new_objects_since() as new:
        bpy.ops.object.mode_set(mode="EDIT")
        try:
            bpy.ops.mesh.select_all(action="SELECT")
            bpy.ops.mesh.separate(type="MATERIAL")
        finally:
            bpy.ops.object.mode_set(mode="OBJECT")
    pieces = [obj, *new.created]
    for piece in pieces:
        # Blender 4.5's Separate gives the pieces of a mesh with custom normals an extra "Basis.001".
        keys = piece.data.shape_keys
        for block in [block for block in keys.key_blocks if block.name not in key_names] if keys else ():
            piece.shape_key_remove(block)
        piece.active_shape_key_index = active_key
    return pieces


def _keep_material(obj, material) -> None:
    """Leave `material` alone in slot 0, the slot export reads, with every face on it."""
    mesh = obj.data
    slots = obj.material_slots
    indices = [0] * len(mesh.polygons)
    mesh.polygons.foreach_get("material_index", indices)
    kept = not slots or (len(slots) == 1 and slots[0].link == "DATA" and slots[0].material == material)
    if kept and not any(indices):
        return
    if mesh.users > 1:
        mesh = obj.data = mesh.copy()
    if not kept:
        mesh.materials.clear()
        mesh.materials.append(material)
        obj.material_slots[0].link = "DATA"
    mesh.polygons.foreach_set("material_index", [0] * len(indices))


class XIVIE_OT_split_by_material(Operator):
    bl_idname = "xiv_ie.split_by_material"
    bl_label = "Split by Material"
    bl_description = (
        "Split the selected meshes into one mesh per material, "
        "giving each an unused mesh number"
    )
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to split meshes")
            return False
        if not any(obj.visible_get() for obj in _selected_meshes(context)):
            cls.poll_message_set("Select the meshes to split")
            return False
        return True

    def execute(self, context: Context):
        visible = visible_meshobj()
        selected = [obj for obj in visible if obj.select_get()]
        used = {obj.as_pointer(): _face_materials(obj) for obj in selected}
        if all(len(materials) < 2 for materials in used.values()):
            self.report({"INFO"}, "Each selected mesh uses only one material.")
            return {"CANCELLED"}
        # Checked before the first split, so a refusal leaves every mesh as it was.
        linked = next((obj for obj in selected
                       if len(used[obj.as_pointer()]) > 1 and not _can_separate(obj)), None)
        if linked is not None:
            self.report({"ERROR"}, f"{linked.name} is linked from another file, so nothing was split.")
            return {"CANCELLED"}
        # New meshes never join a visible mesh outside the selection, nor a part the game
        # doesn't show that exports with a visible model.
        others = [obj for obj in visible if obj.as_pointer() not in used]
        taken = {
            ids[0] for obj in (*others, *game_hidden_parts(visible))
            if (ids := try_mesh_ids_from_name(obj)) is not None
        }
        meshes = []
        for obj in selected:
            names = tuple(getattr(material, "name", None) for material in used[obj.as_pointer()])
            meshes.append((obj.name, *split_mesh_label(obj), names))
        plan = split_mesh_plan(meshes, taken)

        selection = list(context.selected_objects)
        active = context.view_layer.objects.active
        targets = []
        try:
            for obj in selected:
                name, materials = obj.name, used[obj.as_pointer()]
                if len(materials) < 2:
                    _keep_material(obj, materials[0])
                    targets.append((obj, *plan[name, getattr(materials[0], "name", None)]))
                    continue
                for piece in _separate_by_material(context, obj):
                    material = _face_materials(piece)[0]
                    _keep_material(piece, material)
                    for key in _MATERIAL_PATH_PROPERTIES:
                        piece.pop(key, None)
                    targets.append((piece, *plan[name, getattr(material, "name", None)]))
        except RuntimeError as error:
            self.report({"ERROR"}, f"Could not split the meshes: {error}")
            return {"CANCELLED"}
        finally:
            for obj in (*selection, *(target[0] for target in targets)):
                obj.select_set(True)
            context.view_layer.objects.active = active
        try:
            rename_mesh_parts(targets, visible_meshobj())
        except ValueError as error:
            self.report({"ERROR"}, f"Could not rename the split meshes: {error}")
            return {"CANCELLED"}

        numbers = sorted({target[1] for target in targets})
        message = f"Split into {len(numbers)} meshes: {numbers[0]} to {numbers[-1]}"
        exported = [obj for group in group_mesh_objects(visible_meshobj()) for obj in group.objects]
        material_count = len(material_paths(exported))
        if material_count > XIVModel.MATERIAL_LIMIT:
            self.report({"WARNING"}, f"{message}. The visible meshes now use {material_count} materials, "
                                     f"but a model can have at most {XIVModel.MATERIAL_LIMIT}")
        else:
            self.report({"INFO"}, message)
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_remove_hidden_vertices(Operator):
    bl_idname = "xiv_ie.remove_hidden_vertices"
    bl_label = "Remove Hidden Vertices"
    bl_description = "Delete vertices on the selected meshes covered by other meshes, such as skin under a top"
    bl_options = {"REGISTER", "UNDO"}

    # Set by the Mesh Groups right-click menu, which works on that part only.
    part_only: BoolProperty(default=False, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part_instance: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    hidden_by: EnumProperty(
        name="Hidden By",
        items=(
            ("VISIBLE", "Visible Meshes",
             "Check against visible meshes with a different material, like clothes over a body. "
             "First hide meshes that aren't shown together in game, such as a mannequin"),
            ("SELF", "Self Only", "Check only against a mesh's own faces, like layers inside one mesh"),
        ),
        default="VISIBLE",
    )  # type: ignore
    margin: FloatProperty(
        name="Margin",
        description="How far the skin reaches under the edge of what covers it, so animations don't open gaps",
        default=MARGIN,
        min=0.0,
        soft_max=0.05,
        max=1.0,
        step=0.1,
        precision=3,
        subtype="DISTANCE",
    )  # type: ignore

    @classmethod
    def description(cls, context, properties):
        target = "this part" if properties.part_only else "the selected meshes"
        return (
            f"Delete vertices and faces on {target} covered by other meshes, such as skin under a top.\nChecks "
            "the rest pose and shp_ shape keys, ignoring transparent areas and culled backfaces"
        )

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to remove hidden vertices")
            return False
        return True

    def _targets(self, context: Context) -> list:
        if self.part_only:
            objects = mesh_part_instance_objects(
                visible_meshobj(), self.mesh_group, self.mesh_part, self.mesh_part_instance or None,
            )
            return [obj for obj in objects if obj.name in context.view_layer.objects]
        return _selected_meshes(context)

    def execute(self, context: Context):
        targets = self._targets(context)
        if not targets:
            if self.part_only:
                self.report({"ERROR"}, f"Mesh part {self.mesh_group}.{self.mesh_part} is no longer visible.")
            else:
                self.report({"ERROR"}, "Select the meshes to clean up.")
            return {"CANCELLED"}
        visible = [obj for obj in context.visible_objects if obj.type == "MESH"]
        window_manager = context.window_manager
        window_manager.progress_begin(0, 1000)
        try:
            found = covered_excess(
                targets,
                visible if self.hidden_by == "VISIBLE" else None,
                margin=self.margin,
                progress=lambda fraction: window_manager.progress_update(int(fraction * 1000)),
            )
            removed = {obj: remove_covered(obj, excess) for obj, excess in found.items()}
        finally:
            window_manager.progress_end()
        total = sum(removed.values())
        changed = [obj for obj, count in removed.items() if count]
        if not total:
            self.report({"INFO"}, "No hidden vertices to remove")
            return {"FINISHED"}
        where = changed[0].name if len(changed) == 1 else f"{len(changed)} meshes"
        self.report({"INFO"}, f"Removed {total:,} hidden vertices from {where}")
        _redraw(context)
        return {"FINISHED"}


def _model_race_items():
    from .instant_edit.racial_scaling import PLAYER_RACES, race_label

    return tuple((str(code), race_label(code), f"The selected meshes are made for {label}")
                 for code, label in PLAYER_RACES)


def _target_race_items():
    from .instant_edit.racial_scaling import PLAYER_RACES, race_label

    return (("0", "My Character", "Your character's current race in game"),) + tuple(
        (str(code), race_label(code), f"Reshape for {label}") for code, label in PLAYER_RACES)


# Blender needs dynamic enum strings kept alive, so the items are built once.
_MODEL_RACE_ITEMS = _model_race_items()
_TARGET_RACE_ITEMS = _target_race_items()


class XIVIE_OT_apply_racial_scaling(Operator):
    bl_idname = "xiv_ie.apply_racial_scaling"
    bl_label = "Apply Racial Scaling"
    bl_description = (
        "Reshape the selected meshes for another race using in-game racial scaling so they can be "
        "exported.\nRequires XIV Instant Edit running to read your character's collection"
    )
    bl_options = {"REGISTER", "UNDO"}

    model_race: EnumProperty(
        name="From",
        description="The race the selected meshes are made for",
        items=_MODEL_RACE_ITEMS,
        default="201",
    )  # type: ignore
    race: EnumProperty(
        name="To",
        description="The race to reshape the meshes for",
        items=_TARGET_RACE_ITEMS,
        default="0",
    )  # type: ignore
    detected: BoolProperty(default=False, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to apply racial scaling")
            return False
        if not _selected_meshes(context):
            cls.poll_message_set("Select the meshes to reshape")
            return False
        return True

    def invoke(self, context: Context, event):
        from .instant_edit.racial_scaling import detect_model_race

        found = {detect_model_race(obj) for obj in _selected_meshes(context)} - {None}
        self.detected = len(found) == 1
        if self.detected:
            self.model_race = str(found.pop())
        return context.window_manager.invoke_props_dialog(
            self, width=400, title="Apply Racial Scaling", confirm_text="Apply")

    def draw(self, context: Context):
        from .instant_edit.racial_scaling import applied, race_label

        marks = {applied(obj) for obj in _selected_meshes(context)}
        layout = self.layout
        column = layout.column()
        column.use_property_split = True
        column.use_property_decorate = False
        row = column.row()
        # A reshaped mesh keeps the race it was made for.
        row.enabled = None in marks
        row.prop(self, "model_race")
        column.prop(self, "race")
        current = sorted({mark[1] for mark in marks if mark})
        if current:
            names = " and ".join(race_label(race) for race in current)
            layout.label(text=f"Currently shaped for {names}. Applying replaces it.", icon="INFO")
            layout.label(text="Choose the model's own race to remove scaling.", icon="BLANK1")
        elif not self.detected:
            layout.label(text="Could not detect the model's race. Check From.", icon="ERROR")
        notes = layout.column(align=True)
        notes.active = False
        notes.label(text="Shape keys and normals are updated too. The armature is unchanged.")
        notes.label(text="Uses your character's collection, so skeleton mods apply.")

    def execute(self, context: Context):
        from .instant_edit.racial_scaling import (
            PROPERTY, applied, applied_matrices, inherit, race_label, request_deformer, set_applied,
        )

        # (mesh, model race, race it is shaped for now or None), once per mesh data.
        plans, meshes, previews = [], set(), []
        for obj in _selected_meshes(context):
            if obj.get(PROPERTY):
                previews.append(obj.name)
            elif obj.data not in meshes:
                meshes.add(obj.data)
                plans.append((obj, *(applied(obj) or (int(self.model_race), None))))
        if not plans:
            self.report({"ERROR"}, "The selected meshes were imported with racial scaling for "
                                   "preview. Re-import them with racial scaling off to "
                                   "reshape them.")
            return {"CANCELLED"}
        deformers = {}

        def deformer(model_race: int, race: int):
            if (model_race, race) not in deformers:
                deformers[model_race, race] = request_deformer(model_race, race)
            return deformers[model_race, race]

        def scaling_now(obj, model_race: int, current: int | None):
            # The matrices applied earlier, kept with the mark; marks from before they were kept
            # take the collection's current ones.
            if not current:
                return None
            stored = applied_matrices(obj)
            return stored if stored is not None else inherit(obj, deformer(model_race, current)[1])

        def scaling_for(obj, model_race: int):
            race, matrices = deformer(model_race, int(self.race))
            return race, inherit(obj, matrices)

        try:
            steps = [(obj, model_race, current, *scaling_for(obj, model_race),
                      scaling_now(obj, model_race, current))
                     for obj, model_race, current in plans]
            for obj, *_plan in plans:
                check_invertible(obj)
        except ValueError as error:
            self.report({"ERROR"}, f"Racial scaling failed: {error}")
            return {"CANCELLED"}
        changed, unchanged, unmoved, reached = [], [], [], set()
        for obj, model_race, current, race, matrices, previous in steps:
            reached.add(race)
            if race == (current or model_race):
                unchanged.append(obj.name)
            # A mesh on bones the race leaves alone is the right shape for it as it is.
            elif apply_deformer(obj, matrices, previous) or follows_a_bone(obj):
                set_applied(obj, model_race, race, matrices)
                obj.update_tag()
                changed.append(obj)
            else:
                unmoved.append(obj.name)
        if not changed:
            if unmoved:
                self.report({"WARNING"}, "Nothing changed: the selected meshes have no weights on an armature's bones.")
            else:
                self.report({"INFO"}, f"The meshes are already shaped for {' and '.join(race_label(race) for race in sorted(reached))}.")
            return {"CANCELLED"}
        where = changed[0].name if len(changed) == 1 else f"{len(changed)} meshes"
        if all(applied(obj) is None for obj in changed):
            message = f"Removed racial scaling from {where}"
        else:
            message = f"Reshaped {where} for {' and '.join(race_label(race) for race in sorted(reached))}"

        def listed(names):
            return f"{', '.join(names[:3])}{', ...' if len(names) > 3 else ''}"

        problems = []
        if previews:
            problems.append(f"scaled for preview: {listed(previews)}")
        if unchanged:
            problems.append(f"already shaped for this race: {listed(unchanged)}")
        if unmoved:
            problems.append(f"no weights on an armature's bones: {listed(unmoved)}")
        if problems:
            message += f" ({'; '.join(problems)})"
        self.report({"WARNING"} if problems else {"INFO"}, message)
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_copy_text(Operator):
    bl_idname = "xiv_ie.copy_text"
    bl_label = "Copy"
    bl_description = "Copy this text to the clipboard"
    bl_options = {"INTERNAL"}

    text: StringProperty(default="", maxlen=8192, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def description(cls, context, properties):
        return f"Copy to the clipboard:\n{properties.text}" if properties.text else cls.bl_description

    def execute(self, context: Context):
        context.window_manager.clipboard = self.text
        self.report({"INFO"}, "Copied to the clipboard")
        return {"FINISHED"}


class XIVIE_OT_combine_armatures(Operator):
    bl_idname = "xiv_ie.combine_armatures"
    bl_label = "Combine Armatures"
    bl_description = "Create a combined armature in rest pose, hide the originals, and reassign their visible meshes"
    bl_options = {"REGISTER", "UNDO"}

    def _armature_search(self, context, edit_text):
        return [obj.name for obj in available_armatures(context)]

    base_armature: StringProperty(
        name="Base Armature",
        description="Use this armature's rest bones when both armatures share a bone name",
        search=_armature_search,
    )  # type: ignore
    additional_armature: StringProperty(
        name="Additional Armature",
        description="Add rest bones from this armature that are missing from the base armature",
        search=_armature_search,
    )  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        if context.mode != "OBJECT":
            cls.poll_message_set("Switch to Object Mode to combine armatures")
            return False
        if len(available_armatures(context)) < 2:
            cls.poll_message_set("At least two armatures are needed in the active view layer")
            return False
        return True

    def invoke(self, context: Context, event):
        active = context.view_layer.objects.active
        self.base_armature = active.name if active and active.type == "ARMATURE" else ""
        self.additional_armature = next(
            (obj.name for obj in context.selected_objects
             if obj.type == "ARMATURE" and obj != active), "")
        # With exactly two rigs available there is only one sensible pairing.
        armatures = [obj.name for obj in available_armatures(context)]
        if len(armatures) == 2:
            if self.base_armature not in armatures:
                self.base_armature = armatures[0]
            if self.additional_armature not in armatures or self.additional_armature == self.base_armature:
                self.additional_armature = next(name for name in armatures if name != self.base_armature)
        return context.window_manager.invoke_props_dialog(
            self, width=480, title="Combine Armatures", confirm_text="Combine")

    def draw(self, context: Context):
        self.layout.prop(self, "base_armature")
        self.layout.prop(self, "additional_armature")
        self.layout.label(text="Shared bone names use the base armature.")
        self.layout.label(text="Original armatures are kept and hidden in this view layer.")
        self.layout.label(text="Only visible meshes are reassigned; weights stay unchanged.")
        self.layout.label(text="The new armature starts in rest pose without animation controls.")

    def execute(self, context: Context):
        try:
            result, count = combine_armatures(
                context, context.view_layer.objects.get(self.base_armature),
                context.view_layer.objects.get(self.additional_armature),
            )
        except Exception as error:
            self.report({"ERROR"}, f"Could not combine armatures: {error}")
            return {"CANCELLED"}
        _redraw(context)
        self.report({"INFO"}, f'{result.name}: {len(result.data.bones)} bones, {count} meshes reassigned.')
        return {"FINISHED"}


class XIVIE_OT_convert_mesh_names(Operator):
    bl_idname = "xiv_ie.convert_mesh_names"
    bl_label = "Move Mesh IDs to Front"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def description(cls, _context: Context, _properties) -> str:
        if mesh_ids_at_end():
            return "Move mesh IDs from the front of mesh names to the end across the scene"
        return "Move mesh IDs from the end of mesh names to the front across the scene"

    @classmethod
    def poll(cls, context: Context):
        return context.mode == "OBJECT"

    def execute(self, context: Context):
        try:
            converted = convert_mesh_names(bpy.context.scene.objects)
        except ValueError as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        side, other = ("end", "leading") if mesh_ids_at_end() else ("front", "trailing")
        if converted:
            self.report({"INFO"}, f"Moved mesh IDs to the {side} on {converted} object{'s' if converted != 1 else ''}.")
        else:
            self.report({"INFO"}, f"No {other} mesh IDs found.")
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_mesh_attribute(Operator):
    bl_idname = "xiv_ie.mesh_attribute"
    bl_label = "Mesh Part Attribute"
    bl_description = "Add or remove an FFXIV attribute on this mesh part"
    bl_options = {"REGISTER", "UNDO"}

    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    mesh_part_instance: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    attribute: StringProperty(default="NEW", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore
    custom: BoolProperty(name="Custom", default=False)  # type: ignore
    custom_attribute: StringProperty(
        name="",
        description="Attribute name or heels offset, such as atrx_cape or heels_offset=0.15",
        default="",
        maxlen=128,
    )  # type: ignore
    # Keep category above selection: Python callers' keyword arguments are
    # applied in this order, and selection only lists the category's presets.
    category: EnumProperty(
        name="Category",
        items=_ATTRIBUTE_CATEGORY_ITEMS,
        default="BODY_PARTS",
        update=_attribute_category_changed,
    )  # type: ignore
    selection: EnumProperty(
        name="Attribute",
        items=_attribute_preset_items,
    )  # type: ignore

    @classmethod
    def description(cls, context, properties):
        if properties.attribute == "NEW":
            return "Add an FFXIV attribute to this mesh part"
        return f"Remove {properties.attribute} from this mesh part"

    def invoke(self, context: Context, event):
        if self.attribute != "NEW":
            return self.execute(context)
        return context.window_manager.invoke_props_dialog(
            self, width=340, title=f"Add Attribute to Part {self.mesh_group}.{self.mesh_part}",
            confirm_text="Add")

    def draw(self, context: Context):
        layout = self.layout
        row = layout.row(align=True)
        row.prop(self, "custom", text="Preset", toggle=True, invert_checkbox=True)
        row.prop(self, "custom", text="Custom", toggle=True)
        if self.custom:
            layout.prop(self, "custom_attribute", placeholder="atrx_name or heels_offset=0.15")
        else:
            column = layout.column()
            column.use_property_split = True
            column.use_property_decorate = False
            column.prop(self, "category")
            column.prop(self, "selection")

    def execute(self, context: Context):
        value = self.custom_attribute if self.custom else self.selection
        enabled = self.attribute == "NEW"
        if not enabled:
            value = self.attribute
        try:
            attribute = set_mesh_part_attribute(
                visible_meshobj(),
                self.mesh_group,
                self.mesh_part,
                value,
                enabled,
                self.mesh_part_instance or None,
            )
        except ValueError as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        _redraw(context)
        verb = "Added" if enabled else "Removed"
        self.report({"INFO"}, f"{verb} {attribute} on mesh part {self.mesh_group}.{self.mesh_part}")
        return {"FINISHED"}


_QUICK_MATERIAL_NONE = "NONE"
# The material dialog's quick selectors as (path, mesh groups) pairs, plus the
# enum items built from them. Blender requires dynamically generated enum
# strings to remain alive for as long as the enum is in use.
_QUICK_MATERIALS: tuple[tuple[str, tuple[int, ...]], ...] = ()
_QUICK_MATERIAL_ITEMS = [(_QUICK_MATERIAL_NONE, "None", "")]


def _mesh_groups_label(groups) -> str:
    return "Mesh " + ", ".join(f"#{group}" for group in groups)


def _model_mesh_objects(context: Context) -> list:
    """Return the meshes Quick Export writes as the selected Context's model."""
    from .instant_edit.ops import export_destination_context, export_objects_for_scope

    try:
        ref = export_destination_context(context, persist=False)
    except ContextValidationError:
        ref = None
    scope = getattr(context.scene.xiv_ie_instant_edit_props, "export_scope", "VISIBLE")
    try:
        return export_objects_for_scope(ref, scope)
    except ContextValidationError:
        return visible_meshobj()


def _prepare_quick_materials(context: Context, mesh_group: int) -> tuple:
    """Offer the materials of the model's other mesh groups in the material dialog,
    from the group's own Context only."""
    global _QUICK_MATERIALS, _QUICK_MATERIAL_ITEMS
    objects = _model_mesh_objects(context)
    group = next((item for item in group_mesh_objects(objects) if item.mesh_index == mesh_group), None)
    if group is not None:
        objects = same_context_objects(objects, group)
    _QUICK_MATERIALS = tuple(other_group_materials(objects, mesh_group))
    _QUICK_MATERIAL_ITEMS = [(_QUICK_MATERIAL_NONE, "None", "")] + [
        (path, path, f"Use the material from {_mesh_groups_label(groups)}")
        for path, groups in _QUICK_MATERIALS
    ]
    return _QUICK_MATERIALS


class XIVIE_OT_mesh_material(Operator):
    bl_idname = "xiv_ie.mesh_material"
    bl_label = "Mesh Material"
    bl_description = "View or change the FFXIV material path for this mesh group"
    bl_options = {"REGISTER", "UNDO"}

    mesh_group: IntProperty(default=0, min=0, options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def description(cls, context, properties):
        group = find_material_group(context, properties.mesh_group)
        sources = material_sources(group.objects, visible_meshobj()) if group is not None else []
        paths = [f"{path} ({mod})" if mod else path for path, mod in sources]
        if len(paths) == 1:
            return f"{paths[0]}\nChange the FFXIV material of mesh group {properties.mesh_group}"
        if paths:
            return "Parts in this mesh group use different materials:\n" + "\n".join(paths)
        return f"Set the FFXIV material of mesh group {properties.mesh_group}"

    def _material_search(self, context, edit_text):
        group = find_material_group(context, self.mesh_group)
        suggestions = material_suggestions(
            group, shared_base_contexts(visible_meshobj())) if group is not None else []
        listed = [path for path, _usage in suggestions]
        suggestions.extend(
            (path, _mesh_groups_label(groups))
            for path, groups in _QUICK_MATERIALS
            if matching_material_path(path, listed) is None
        )
        return suggestions

    def _material_edited(self, _context):
        # Keep a quick selector pressed only while it matches the material path.
        choice = matching_material_path(
            self.material, [path for path, _groups in _QUICK_MATERIALS]
        ) or _QUICK_MATERIAL_NONE
        if self.quick_material != choice:
            self.quick_material = choice

    def _quick_material_items(self, _context):
        return _QUICK_MATERIAL_ITEMS

    def _quick_material_selected(self, _context):
        choice = self.quick_material
        if choice not in {"", _QUICK_MATERIAL_NONE} and matching_material_path(
            self.material, (choice,)
        ) is None:
            self.material = choice

    material: StringProperty(
        name="Material Path",
        description="FFXIV .mtrl path used when exporting this mesh group",
        search=_material_search,
        search_options={"SUGGESTION"},
        update=_material_edited,
    )  # type: ignore
    quick_material: EnumProperty(
        name="Other Mesh Group Materials",
        description="Use a material already assigned to another mesh group of this model",
        items=_quick_material_items,
        update=_quick_material_selected,
        options={"SKIP_SAVE"},
    )  # type: ignore

    @classmethod
    def poll(cls, context: Context):
        return context.mode == "OBJECT"

    def invoke(self, context: Context, event):
        group = find_material_group(context, self.mesh_group)
        if group is None:
            self.report({"ERROR"}, f"Mesh group {self.mesh_group} is no longer available.")
            return {"CANCELLED"}
        _prepare_quick_materials(context, self.mesh_group)
        paths = material_paths(group.objects)
        self.material = paths[0] if len(paths) == 1 else ""
        return context.window_manager.invoke_props_dialog(
            self,
            width=520,
            title=f"Material for Mesh Group {self.mesh_group}",
            confirm_text="Assign Material",
        )

    def draw(self, context: Context):
        self.layout.prop(self, "material", text="")
        if not _QUICK_MATERIALS:
            return
        self.layout.separator()
        self.layout.label(text="Materials on other mesh groups:")
        column = self.layout.column(align=True)
        for path, groups in _QUICK_MATERIALS:
            row = column.row(align=True).split(factor=0.75, align=True)
            row.prop_enum(self, "quick_material", path, text=path)
            row.label(text=_mesh_groups_label(groups))

    def execute(self, context: Context):
        group = find_material_group(context, self.mesh_group)
        if group is None:
            self.report({"ERROR"}, f"Mesh group {self.mesh_group} is no longer available.")
            return {"CANCELLED"}
        try:
            path = assign_material_path(group.objects, self.material)
        except ValueError as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}

        if context.screen:
            for area in context.screen.areas:
                area.tag_redraw()
        self.report({"INFO"}, f"Mesh group {self.mesh_group}: {path}")
        return {"FINISHED"}


def _selected_meshes(context: Context) -> list:
    return [obj for obj in context.selected_objects if obj.type == "MESH"]


class XIVIE_OT_show_pose_action(Operator):
    bl_idname = "xiv_ie.show_pose_action"
    bl_label = "Show Action"
    bl_description = "Pose the armature with this action using the current timeline frame"
    bl_options = {"REGISTER", "UNDO"}

    action: StringProperty(default="", options={"HIDDEN", "SKIP_SAVE"})  # type: ignore

    @classmethod
    def description(cls, context, properties):
        if not properties.action:
            return "Clear the action from the armature, keeping its current pose"
        return cls.bl_description

    @classmethod
    def poll(cls, context: Context):
        if pose_armature(context) is None:
            cls.poll_message_set("No armature to pose")
            return False
        return True

    def execute(self, context: Context):
        armature = pose_armature(context)
        action = bpy.data.actions.get(self.action) if self.action else None
        if self.action and action is None:
            self.report({"ERROR"}, f'The action "{self.action}" no longer exists.')
            return {"CANCELLED"}
        try:
            show_action(context, armature, action)
        except (AttributeError, RuntimeError, TypeError) as error:
            self.report({"ERROR"}, f"Could not pose {armature.name}: {error}")
            return {"CANCELLED"}
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_delete_pose_action(Operator):
    bl_idname = "xiv_ie.delete_pose_action"
    bl_label = "Delete Action"
    bl_description = "Delete the current action from the file and reset its bones to their rest pose"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: Context):
        armature = pose_armature(context)
        if armature is None or shown_action(armature) is None:
            cls.poll_message_set("No active action on the armature")
            return False
        return True

    def invoke(self, context: Context, event):
        action = shown_action(pose_armature(context))
        return context.window_manager.invoke_confirm(
            self,
            event,
            title="Delete Action?",
            message=f'Delete "{action.name}" from the file? Affected bones will return to their rest pose.',
            confirm_text="Delete",
            icon="WARNING",
        )

    def execute(self, context: Context):
        action = shown_action(pose_armature(context))
        name = action.name
        try:
            delete_action(action)
        except (ReferenceError, RuntimeError) as error:
            self.report({"ERROR"}, f'Could not delete "{name}": {error}')
            return {"CANCELLED"}
        self.report({"INFO"}, f'Deleted action "{name}"')
        _redraw(context)
        return {"FINISHED"}


class XIVIE_OT_toggle_rest_pose(Operator):
    bl_idname = "xiv_ie.toggle_rest_pose"
    bl_label = "Toggle Rest Pose"
    bl_description = "Toggle the armature between its rest pose and active pose or action"
    # Not UNDO: like a view toggle, it should not add a step in any mode.
    bl_options = {"REGISTER"}

    @classmethod
    def poll(cls, context: Context):
        if pose_armature(context) is None:
            cls.poll_message_set("No armature to pose")
            return False
        return True

    def execute(self, context: Context):
        armature = pose_armature(context)
        try:
            position = toggle_rest_pose(armature)
        except (AttributeError, RuntimeError, TypeError) as error:
            self.report({"ERROR"}, f"Could not toggle rest pose on {armature.name}: {error}")
            return {"CANCELLED"}
        self.report({"INFO"}, f"{armature.name}: {'rest pose' if position == 'REST' else 'posed'}")
        _redraw(context)
        return {"FINISHED"}
