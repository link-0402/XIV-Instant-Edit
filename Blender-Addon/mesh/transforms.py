import bpy

from bpy.types import Object
from mathutils import Matrix


def apply_transforms(obj: Object, clear_parent: bool=False):
        world_transform = obj.matrix_world.copy()
        if obj.data is None:
            return
        if world_transform == Matrix.Identity(4):
            return

        if clear_parent:
            obj.parent = None
            
        if obj.type == 'MESH':
            obj.data.transform(world_transform, shape_keys=True)
            obj.data.update()
        else:
            obj.data.transform(world_transform)
            obj.update_tag(refresh={"DATA"})
            bpy.context.view_layer.update()
        obj.matrix_basis.identity()
