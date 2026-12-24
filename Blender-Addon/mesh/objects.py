import re
import bpy

from bpy.types import Object, Depsgraph


def xiv_mesh_check(obj: Object) -> bool:
    return (re.search(r"^\d+.\d+\s", obj.name) or re.search(r"\s\d+.\d+$", obj.name))

def visible_meshobj(mesh_id=False) -> list[Object]:
    """
    Checks all visible objects and returns them if they contain a mesh. 
    If looking for xiv mesh IDs it will also hide non-xiv meshes
    """

    visible_meshobj = []
    for obj in bpy.context.visible_objects:
        if not obj.type == 'MESH':
            continue
        if mesh_id and not xiv_mesh_check(obj):
            obj.hide_set(state=True)
            continue

        visible_meshobj.append(obj)

    return sorted(visible_meshobj, key=lambda obj: obj.name)

def get_collection_obj(collection_name: str, type='ANY', sub_collections=False) -> list[Object]:
    collection = bpy.data.collections.get(collection_name)

    all_objects = []
    if type == 'ANY':
        all_objects.extend(collection.objects)

    else:
        objects = [obj for obj in collection.objects if obj.type == type]
        all_objects.extend(objects)
    
    if sub_collections:
        for children in collection.children:
            sub_obj = get_collection_obj(children.name, type=type, sub_collections=True)
            all_objects.extend(sub_obj)
    
    return all_objects

def armature_for_object(obj: Object) -> Object | None:
    """Return the armature that drives a mesh, if any.

    The first Armature modifier that points at an armature object wins: it is
    what deforms the mesh, even when the mesh is parented to another rig (a
    retargeted outfit kept under its source rig). Otherwise an armature parent
    is used.
    """
    modifier_armature = next(
        (
            modifier.object
            for modifier in obj.modifiers
            if modifier.type == "ARMATURE"
            and modifier.object is not None
            and modifier.object.type == "ARMATURE"
        ),
        None,
    )
    if modifier_armature is not None:
        return modifier_armature
    if obj.parent and obj.parent.type == "ARMATURE":
        return obj.parent
    return None

def customize_plus_refusal(objects: list[Object]) -> str:
    """Why an export of ``objects`` would write Magic Fit's Customize+ preview, or "" when it is off.

    While the preview is on, a mesh's Armature modifier is switched off and a copy after it follows
    a hidden rig, a child of the armature with the custom property "mf_cplus" (Magic Fit's
    cplus/rig.py). The rig's constraints change the bones at rest pose too, so the export would
    write the template's body shape.
    """
    rigs = [
        modifier.object
        for obj in objects
        for modifier in obj.modifiers
        if modifier.type == "ARMATURE"
        and modifier.show_viewport
        and modifier.object is not None
        and "mf_cplus" in modifier.object
    ]
    if not rigs:
        return ""
    names = dict.fromkeys((rig.parent or rig).name for rig in rigs)
    return f"Turn off Magic Fit's Customize+ on {', '.join(names)} before exporting."

def safe_object_delete(obj: Object) -> None:
    """Safely delete an object with proper reference cleanup."""
    if not obj or obj.name not in bpy.data.objects:
        return
        
    try:
        if obj.parent:
            obj.parent = None

        if obj.animation_data:
            obj.animation_data_clear()
        
        if obj.type == 'MESH' and obj.data and obj.data.shape_keys:
            if obj.data.shape_keys.animation_data:
                obj.data.shape_keys.animation_data_clear()
        
        for collection in obj.users_collection:
            collection.objects.unlink(obj)
        
        # If it's a mesh type and its sole user, we just delete the object from the data level.
        if obj.data and obj.type == "MESH" and obj.data.users == 1:
            bpy.data.meshes.remove(obj.data, do_unlink=True, do_id_user=True, do_ui_user=True)
        else:
            bpy.data.objects.remove(obj, do_unlink=True, do_id_user=True, do_ui_user=True)
        
    except Exception as e:
        print(f"Error deleting object {obj.name}: {e}")

def copy_mesh_object(source_obj: Object, depsgraph: Depsgraph, export=True) -> Object:
    """Fast evaluated mesh copy without depsgraph update."""

    eval_obj  = source_obj.evaluated_get(depsgraph)

    new_obj = source_obj.copy()
    owned_mesh = None
    try:
        owned_mesh = bpy.data.meshes.new_from_object(
                        eval_obj,
                        preserve_all_data_layers=True,
                        depsgraph=depsgraph
                        )
    
        new_obj.data = owned_mesh
        for collection in source_obj.users_collection:
            collection.objects.link(new_obj)

        new_obj.parent = source_obj.parent
        # Setting the parent resets the parent inverse, which would move the copy.
        new_obj.matrix_parent_inverse = source_obj.matrix_parent_inverse.copy()
    
        # If we don't do this, we will crash later if the original mesh had an invalid driver.
        if new_obj.animation_data:
            new_obj.animation_data_clear()
        
        if new_obj.data.shape_keys:
            if new_obj.data.shape_keys.animation_data:
                new_obj.data.shape_keys.animation_data_clear()
        
        # This is just cleanup
        new_obj.modifiers.clear()
        new_obj.shape_key_clear()

        # Assuming TT FBX import needs an armature modifier. The rig comes from
        # the source, which may be rigged by modifier only or parented to a
        # non-armature object; only an armature object may be assigned.
        if export:
            armature        = new_obj.modifiers.new(name="Armature", type="ARMATURE")
            armature.object = armature_for_object(source_obj)

        return new_obj
    except Exception:
        bpy.data.objects.remove(new_obj, do_unlink=True)
        if owned_mesh is not None and owned_mesh.users == 0:
            bpy.data.meshes.remove(owned_mesh)
        raise


def quick_copy(source_obj: Object, key_name: str=None) -> Object:
    temp_obj = source_obj.copy()
    owned_mesh = None
    try:
        owned_mesh = source_obj.data.copy()
        temp_obj.data = owned_mesh

        # When using these you will need to call a despgraph update afterwards if you want to evaluate them
        if key_name:
            key = temp_obj.data.shape_keys.key_blocks[key_name]
            key.mute = False
            # A slider that ends below 1 would hold the value there.
            key.slider_max = max(key.slider_max, 1)
            key.value = 1

        for collection in source_obj.users_collection:
            collection.objects.link(temp_obj)

        if temp_obj.animation_data:
            temp_obj.animation_data_clear()
        
        if temp_obj.data.shape_keys:
            if temp_obj.data.shape_keys.animation_data:
                temp_obj.data.shape_keys.animation_data_clear()

        return temp_obj
    except Exception:
        bpy.data.objects.remove(temp_obj, do_unlink=True)
        if owned_mesh is not None and owned_mesh.users == 0:
            bpy.data.meshes.remove(owned_mesh)
        raise


def baked_copy(source_obj: Object) -> Object:
    """Copy a mesh as an export writes it and an import brings it back: its shape keys at their
    current values and every modifier but Armature applied.

    The copy keeps the Armature modifiers, with their settings, and an armature parent, so the
    pose moves it as it moves the original.
    """
    armatures      = [modifier for modifier in source_obj.modifiers if modifier.type == "ARMATURE"]
    shown          = [(modifier, modifier.show_viewport) for modifier in armatures]
    parent_type    = source_obj.parent_type
    # Every change of parent_type resets the parent inverse, which would move the mesh.
    parent_inverse = source_obj.matrix_parent_inverse.copy()
    for modifier in armatures:
        modifier.show_viewport = False
    # An armature parent deforms the mesh like a modifier; an object parent places it the same.
    if parent_type == "ARMATURE":
        source_obj.parent_type = "OBJECT"
        source_obj.matrix_parent_inverse = parent_inverse
    try:
        depsgraph = bpy.context.evaluated_depsgraph_get()
        depsgraph.update()
        new_obj = copy_mesh_object(source_obj, depsgraph, export=False)
    finally:
        for modifier, show in shown:
            modifier.show_viewport = show
        if source_obj.parent_type != parent_type:
            source_obj.parent_type = parent_type
            source_obj.matrix_parent_inverse = parent_inverse

    if new_obj.parent_type != parent_type:
        new_obj.parent_type = parent_type
    new_obj.matrix_parent_inverse = parent_inverse
    for source in armatures:
        modifier = new_obj.modifiers.new(name=source.name, type="ARMATURE")
        for prop in source.bl_rna.properties:
            if prop.is_readonly or prop.identifier in {"rna_type", "name", "type", "is_active"}:
                continue
            setattr(modifier, prop.identifier, getattr(source, prop.identifier))
    return new_obj
