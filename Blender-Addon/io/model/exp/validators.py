import re
import bmesh
import numpy as np

from numpy     import ushort, iinfo
from bpy.types import Object


USHORT_LIMIT = iinfo(ushort).max
# A vertex names each of its bones in one byte.
BONE_LIMIT   = 256

def clean_material_path(name: str):
    name = re.sub(r'\.\d{3}$', "", name.strip())
    # Blender material names carry their Context's tag, as in "mt_x.mtrl [Some Mod]"
    # (older imports: a Context ID), which may be cut short; a game path never does.
    name = re.sub(r'(\.mtrl)\s+\[.*$', r'\1', name, flags=re.IGNORECASE)
    if not name.endswith(".mtrl"):
        name = name + ".mtrl"
    # A bare file name is relative to the model's own material folder, which a leading "/" says. A path with a
    # directory in it is a full game path (monsters, bgcommon, ...) and stays as the model had it: with a "/" in
    # front the game would look for it under the model's material folder.
    if "/" not in name:
        name = "/" + name
    return name

def remove_loose_verts(obj: Object) -> None:
    # On most meshes every vertex has a face: nothing to remove, so no BMesh to fill.
    mesh = obj.data
    loop_vertices = np.empty(len(mesh.loops), dtype=np.int32)
    mesh.loops.foreach_get("vertex_index", loop_vertices)
    used = np.zeros(len(mesh.vertices), dtype=bool)
    used[loop_vertices] = True
    if used.all():
        mesh.update()
        return

    bm = bmesh.new()
    bm.from_mesh(obj.data)
    
    loose_verts = [vert for vert in bm.verts if len(vert.link_faces) == 0]
    changed = bool(loose_verts)
    if loose_verts and not bm.faces:
        # A faceless mesh (a vanilla VFX container whose degenerate triangle the import dropped)
        # exports as one zero-area triangle on its first vertex, keeping its weights and material.
        first = loose_verts[0]
        bm.faces.new((first, bm.verts.new(first.co, first), bm.verts.new(first.co, first)))
        loose_verts = loose_verts[1:]
    if loose_verts:
        bmesh.ops.delete(bm, geom=loose_verts, context='VERTS')
    # A lone vertex leaves nothing to delete, but its triangle is still written.
    if changed:
        bm.verts.ensure_lookup_table()
        bm.edges.ensure_lookup_table()
        bm.to_mesh(obj.data)

    bm.free()
    obj.data.update()
