import bpy

from bpy.props import BoolProperty, IntProperty
from bpy.types import AddonPreferences, Operator

from .instant_edit.cache import (
    cache_root,
    clean_cache,
    diagnostics_root,
    ensure_cache_root,
    ensure_diagnostics_root,
)


def _update_listen_port(self, _context) -> None:
    from .instant_edit.server import set_server_port
    set_server_port(self.instant_edit_blender_port)


class XIVIE_OT_clean_cache(Operator):
    bl_idname = "xiv_ie.clean_cache"
    bl_label = "Clean Blender Cache Now"
    bl_description = "Remove cached model files and reports, plus backups older than the limit set in game (7 days by default)"

    def execute(self, _context):
        try:
            jobs, byte_count = clean_cache()
        except Exception as error:
            from .instant_edit.diagnostics import record_failure
            record_failure(
                component="blender_addon",
                operation="cache_cleanup",
                stage="cache_cleanup",
                code="cache_cleanup_failed",
                cause="Blender could not clean the XIV Instant Edit cache.",
                remedy="Choose a writable cache folder, or close Blender and delete the XIV Instant Edit cache folder.",
                endpoint="/settings/cache/cleanup",
                exception=error,
            )
            self.report({"ERROR"}, f"Cache cleanup failed: {error}")
            return {"CANCELLED"}
        self.report({"INFO"}, f"Removed {jobs} cache item(s), {byte_count / (1024 * 1024):.1f} MiB")
        return {"FINISHED"}


def _open_folder(operator: Operator, folder, label: str):
    try:
        path = folder()
        result = bpy.ops.wm.path_open(filepath=str(path))
    except Exception as error:
        operator.report({"ERROR"}, f"Could not open {label}: {error}")
        return {"CANCELLED"}
    if "FINISHED" not in result:
        operator.report({"ERROR"}, f"Could not open {label}.")
        return {"CANCELLED"}
    return {"FINISHED"}


class XIVIE_OT_open_cache_folder(Operator):
    bl_idname = "xiv_ie.open_cache_folder"
    bl_label = "Open Cache"
    bl_description = "Open the XIV Instant Edit cache folder"

    def execute(self, _context):
        return _open_folder(self, ensure_cache_root, "the XIV Instant Edit cache folder")


class XIVIE_OT_open_diagnostics_folder(Operator):
    bl_idname = "xiv_ie.open_diagnostics_folder"
    bl_label = "Open Diagnostics"
    bl_description = "Open the Dalamud plugin diagnostics folder"

    def execute(self, _context):
        return _open_folder(self, ensure_diagnostics_root, "the Dalamud diagnostics folder")


class XIVIEPreferences(AddonPreferences):
    bl_idname = __package__

    instant_edit_blender_port: IntProperty(
        name="Blender Listen Port",
        description="Port used to receive imports from the XIV Instant Edit Dalamud plugin",
        default=42424,
        min=1,
        max=65535,
        update=_update_listen_port,
    )  # type: ignore

    instant_edit_plugin_port: IntProperty(
        name="Plugin Callback Port",
        description="Fallback port used to reconnect saved Contexts",
        default=42428,
        min=1,
        max=65535,
    )  # type: ignore

    mesh_ids_at_end: BoolProperty(
        name="Mesh IDs at End",
        description='Name meshes "Collar 2.1" instead of "2.1 Collar" when importing, reordering or splitting',
        default=False,
    )  # type: ignore

    def draw(self, context) -> None:
        layout = self.layout
        layout.label(text="XIV Instant Edit Connection")
        layout.prop(self, "instant_edit_blender_port")
        layout.prop(self, "instant_edit_plugin_port")
        layout.separator()
        layout.label(text="XIV Instant Edit Cache")
        layout.label(text="Cache folder and automatic cleanup are set in the in-game plugin settings.")
        layout.label(text=f"Cache folder: {cache_root()}")
        layout.label(text=f"Diagnostics: {diagnostics_root()}")
        layout.operator("xiv_ie.clean_cache", icon="TRASH")
        layout.separator()
        self._draw_shortcuts(context)

    def _draw_shortcuts(self, context) -> None:
        import rna_keymap_ui
        from .keymaps import SHORTCUTS, user_shortcut

        layout = self.layout
        layout.label(text="Keyboard Shortcuts")
        keyconfig = context.window_manager.keyconfigs.user
        for idname, label in SHORTCUTS:
            keymap, item = user_shortcut(context, idname)
            if item is None:
                layout.label(text=f"{label}: restart Blender to assign a key.", icon="INFO")
                continue
            rna_keymap_ui.draw_kmi([], keyconfig, keymap, item, layout, 0)


def get_prefs() -> XIVIEPreferences:
    return bpy.context.preferences.addons[__package__].preferences
