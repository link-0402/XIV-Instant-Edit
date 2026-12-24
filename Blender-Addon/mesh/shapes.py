import numpy as np

from numpy        import single, double
from bpy.types    import Object
from numpy.typing import NDArray

# How far Blender's single precision may put an evaluated vertex from the shape mix, in rounding steps
# of the largest coordinate: 20 active keys and a resting armature came to 4.
_ROUNDING_STEPS = 16


def group_weights(obj: Object, name: str, cache: dict | None = None) -> NDArray[double] | None:
    """Per vertex, the weight in vertex group ``name``, or None when there is no
    such group. ``cache`` keeps each group's weights across calls on one object."""
    if cache is not None and name in cache:
        return cache[name]
    group = obj.vertex_groups.get(name) if name else None
    weights = None
    if group is not None:
        weights = np.zeros(len(obj.data.vertices))
        index = group.index
        for vertex in obj.data.vertices:
            for element in vertex.groups:
                if element.group == index:
                    weights[vertex.index] = element.weight
                    break
    if cache is not None:
        cache[name] = weights
    return weights


def get_shape_mix(source_obj: Object, extra_key: str="") -> NDArray[single]:
    """
    Get current mix of shape keys from a mesh. 
    The extra key is optional and will blend that key in at its full value.
    A key with a vertex group moves each vertex by its weight, as Blender shows it.
    """
    key_blocks = source_obj.data.shape_keys.key_blocks
    vert_count = len(source_obj.data.vertices)
    co_bases   = {}

    basis_co = np.zeros(vert_count * 3, dtype=double)
    key_blocks[0].data.foreach_get("co", basis_co)
    co_bases[key_blocks[0].name] = basis_co

    # We need a copy of the main basis to mix our keys with
    mix_coords = basis_co.copy()

    # Account for keys with a different relative shape
    for key in key_blocks[1:]:
        if key.relative_key.name in co_bases:
            continue
        relative_co = np.zeros(vert_count * 3, dtype=double)
        key.relative_key.data.foreach_get("co", relative_co)
        co_bases[key.relative_key.name] = relative_co

    for key in key_blocks[1:]:
        if key.name == extra_key:
            keep  = True
            blend = 1
        else:
            keep  = False
            blend = key.value
            
        if keep or (key.value != 0 and not key.mute):
            relative_key = key.relative_key.name
            key_coords   = np.zeros(vert_count * 3, dtype=double)
            key.data.foreach_get("co", key_coords)

            # Use relative key coordinates to get offset
            offset      = key_coords - co_bases[relative_key]
            limit       = group_weights(source_obj, key.vertex_group)
            if limit is not None:
                offset *= np.repeat(limit, 3)
            mix_coords += offset * blend
    
    return mix_coords.astype(single)


def shows_shape_mix(source_obj: Object, evaluated) -> bool:
    """Whether the ``evaluated`` mesh has the vertices where the shape keys of ``source_obj`` alone
    put them. When a modifier moved, added or removed some, its keys must be evaluated too."""
    if not source_obj.modifiers:
        return True
    vert_count = len(evaluated.vertices)
    if vert_count != len(source_obj.data.vertices):
        return False
    coords = np.empty(vert_count * 3, dtype=single)
    evaluated.vertices.foreach_get("co", coords)
    rounding = _ROUNDING_STEPS * np.finfo(single).eps * np.abs(coords).max(initial=0.0)
    return not np.any(np.abs(coords - get_shape_mix(source_obj)) > max(1e-6, rounding))
