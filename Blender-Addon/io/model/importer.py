# Modified for XIV Instant Edit, 2026.
import bpy
import numpy as np
import random
import uuid

from bpy.types       import Mesh, Material
from numpy           import ushort, byte
from numpy.typing    import NDArray
from collections     import defaultdict

from .imp.accessors  import *
from .imp.streams    import get_submesh_streams, create_stream_arrays
from .imp.weights    import create_weight_matrix, set_weights
from ...xivpy.model  import XIVModel, Submesh, VertexDeclaration, VertexUsage
from .com.exceptions import XIVMeshError, XIVModelError
from ...instant_edit.material_preview import create_preview_material
from ...instant_edit.context import free_mesh_object_name, try_mesh_ids_from_name


def mesh_group_conflict_offset(incoming_groups, visible_groups) -> int:
    """Return the smallest offset that makes incoming groups disjoint."""
    incoming = sorted({int(group) for group in incoming_groups if int(group) >= 0})
    visible = {int(group) for group in visible_groups if int(group) >= 0}
    offset = 0
    while any(group + offset in visible for group in incoming):
        offset += 1
    return offset


def visible_mesh_group_ids(objects=None) -> set[int]:
    """Read numeric groups from visible mesh objects, ignoring unrelated names."""
    groups = set()
    for obj in objects if objects is not None else getattr(bpy.context, "visible_objects", ()):
        if obj.type != "MESH":
            continue
        ids = try_mesh_ids_from_name(obj)
        if ids is not None:
            groups.add(ids[0])
    return groups


def occupied_mesh_group_ids(context) -> set[int]:
    """The groups an import must not reuse: those of visible meshes, and of parts a character
    send imported hidden, which export with their model's visible parts."""
    from ...instant_edit.character import is_game_hidden

    visible = tuple(obj for obj in getattr(context, "visible_objects", ()) if obj.type == "MESH")
    hidden = tuple(
        obj for obj in getattr(getattr(context, "scene", None), "objects", ())
        if obj.type == "MESH" and is_game_hidden(obj)
    )
    return visible_mesh_group_ids(visible + hidden)


def material_object_label(material_path: str) -> str:
    """Return the compact object label derived from an FFXIV material path."""
    name = (material_path or "").replace("\\", "/").rsplit("/", 1)[-1].strip()
    if name.casefold().endswith(".mtrl"):
        name = name[:-5]
    if name.casefold().startswith("mt_"):
        name = name[3:]
    return name

    
def material_colour(col_idx):
    colours = { 
                0: (0.03, 0.15, 0.3, 1.0),   # indigo  
                1: (0.3, 0.03, 0.03, 1.0),   # red
                2: (0.18, 0.03, 0.3, 1.0),   # purple
                3: (0.3, 0.18, 0.03, 1.0),   # orange
                4: (0.3, 0.3, 0.03, 1.0),    # yellow
                5: (0.03, 0.3, 0.3, 1.0),    # cyan
                6: (0.03, 0.03, 0.3, 1.0),   # blue
                7: (0.9, 0.04, 0.5, 1.0),    # pink
                8: (0.18, 0.3, 0.03, 1.0),   # lime
                9: (0.03, 0.3, 0.03, 1.0),   # green
            }
    return colours.get(col_idx, colours[random.randint(0, 9)])


def create_material(name: str, col_idx) -> Material:
    
    if name in bpy.data.materials.keys():
        return bpy.data.materials[name]
    else:
        material = bpy.data.materials.new(name)

    material.use_nodes = True
    material.node_tree.nodes.clear()

    principled = material.node_tree.nodes.new(type='ShaderNodeBsdfPrincipled')
    principled.location = (0, 0)
    
    output = material.node_tree.nodes.new(type='ShaderNodeOutputMaterial')
    output.location = (400, 0)
    
    material.node_tree.links.new(principled.outputs['BSDF'], output.inputs['Surface'])
    
    principled.inputs['Base Color'].default_value = material_colour(col_idx)
    
    principled.inputs['Roughness'].default_value = 0.6
    principled.inputs['Metallic'].default_value = 0.0

    material.surface_render_method = 'DITHERED'
    material.use_backface_culling  = True

    return material

def get_shapes(model: XIVModel, lod: int) -> dict[int, list[tuple[str, NDArray]]]:
    shapes      = defaultdict(list)
    shape_dtype = [("base_indices_idx", np.uint32), ("replace_vert_idx", np.uint32)]
    for shape in model.shapes:
        start_idx = shape.mesh_start_idx[lod]
        for mesh in model.shape_meshes[start_idx: start_idx + shape.mesh_count[lod]]:
            offset = mesh.shape_value_offset
            count  = mesh.shape_value_count
            if not count:
                continue

            ushort_values = model.shape_values[offset: offset + count]
            mesh_values   = np.zeros(ushort_values.shape, dtype=shape_dtype)
            
            mesh_values["base_indices_idx"] = ushort_values["base_indices_idx"]
            mesh_values["replace_vert_idx"] = ushort_values["replace_vert_idx"]
            
            mesh_values["base_indices_idx"] += mesh.mesh_idx_offset
            shapes[mesh.mesh_idx_offset].append((shape.name, mesh_values))
    
    return shapes

    
class ModelImport:

    @classmethod
    def from_file(
        cls,
        file_path: str,
        import_name: str,
        collection=None,
        context_metadata=None,
        *,
        select_objects: bool = True,
        require_collection: bool = False,
        created_objects: list | None = None,
        material_preview=None,
        material_context_key: str = "",
        left_out_parts: list | None = None,
    ) -> tuple:
        """``left_out_parts`` gets what couldn't be read, see _leave_out."""
        importer = cls()
        importer.collection = collection
        importer.context_metadata = context_metadata or {}
        importer.select_objects = select_objects
        importer.require_collection = require_collection
        importer.created_objects = created_objects if created_objects is not None else []
        importer.material_preview = material_preview
        importer.material_context_key = material_context_key
        importer.left_out_parts = left_out_parts if left_out_parts is not None else []
        return importer._import_mdl(XIVModel.from_file(file_path), import_name)

    @classmethod
    def from_bytes(
        cls,
        data: bytes,
        import_name: str,
        collection=None,
        context_metadata=None,
        *,
        select_objects: bool = True,
        require_collection: bool = False,
        created_objects: list | None = None,
        material_preview=None,
        material_context_key: str = "",
        left_out_parts: list | None = None,
    ) -> tuple:
        importer = cls()
        importer.collection = collection
        importer.context_metadata = context_metadata or {}
        importer.select_objects = select_objects
        importer.require_collection = require_collection
        importer.created_objects = created_objects if created_objects is not None else []
        importer.material_preview = material_preview
        importer.material_context_key = material_context_key
        importer.left_out_parts = left_out_parts if left_out_parts is not None else []
        return importer._import_mdl(XIVModel.from_bytes(data), import_name)

    def _import_mdl(self, model: XIVModel, import_name: str) -> tuple:
        self.model    = model
        self.obj_name = import_name
        self.import_instance_id = uuid.uuid4().hex
        self.created_mesh_objects = []
        self.material_cache = {}

        if self.require_collection and self.collection is None:
            raise ValueError("a dedicated import collection is required")

        mdl_buffer    = model.buffers
        lod_level     = 0
        mesh_count    = model.lods[lod_level].mesh_count
        incoming_groups = {
            mesh_idx
            for mesh_idx, mesh in enumerate(model.meshes[:mesh_count])
            if mesh.vertex_count > 0
        }
        settings = getattr(getattr(bpy.context, "scene", None), "xiv_ie_settings", None)
        resolve_mesh_group_conflicts = getattr(settings, "resolve_mesh_group_conflicts", False)
        self.mesh_group_offset = (
            mesh_group_conflict_offset(incoming_groups, occupied_mesh_group_ids(bpy.context))
            if resolve_mesh_group_conflicts
            else 0
        )

        idx_size   = self.model.header.idx_buffer_size[lod_level]
        idx_offset = self.model.header.idx_offset[lod_level]
        if idx_size % 2 or idx_offset + idx_size > len(mdl_buffer):
            raise XIVModelError(
                "the model file is broken: its triangles are cut off. Re-export it from its source.")
        indices    = np.frombuffer(mdl_buffer, np.dtype(byte), idx_size, idx_offset).view(ushort)
        lod_buffer = mdl_buffer[self.model.header.vert_offset[lod_level]:]

        if indices.shape[0] == 0:
            print(f"Model has no vertex indices.")
            return tuple(self.created_mesh_objects)

        # A stray index shifts every later triangle: the game draws holes and Blender
        # rejects the face arrays with an opaque "internal error setting the array".
        # It does the same for an index past the mesh's vertices.
        for mesh_idx, mesh in enumerate(self.model.meshes[:mesh_count]):
            if mesh.vertex_count == 0:
                continue
            for submesh in self.model.submeshes[mesh.submesh_index: mesh.submesh_index + mesh.submesh_count]:
                used = indices[submesh.idx_offset: submesh.idx_offset + submesh.idx_count]
                if submesh.idx_count % 3 or len(used) < submesh.idx_count:
                    problem = "has an incomplete triangle"
                elif len(used) and np.max(used) >= mesh.vertex_count:
                    problem = "uses a vertex it doesn't have"
                else:
                    continue
                raise XIVModelError(
                    f"the model file is broken: mesh {mesh_idx} {problem}. Re-export it from its source.")

        if self.select_objects:
            # selected_objects is a fresh list each time; clearing it deselects nothing.
            for obj in bpy.context.selected_objects:
                obj.select_set(False)
        self.shapes = get_shapes(self.model, lod_level)
        for mesh_idx, mesh in enumerate(self.model.meshes[:mesh_count]):
            self.mesh_idx, self.mesh = mesh_idx, mesh
            
            self._read_xiv_mesh(lod_buffer, indices)

        return tuple(self.created_mesh_objects)

    def _leave_out(self, submesh_idx: int | None, reason: str) -> None:
        """Record a part that couldn't be read, or the whole mesh (None), numbered as its object would be."""
        self.left_out_parts.append(
            {"mesh": self.mesh_idx + self.mesh_group_offset, "part": submesh_idx, "reason": reason})
            
    def _read_xiv_mesh(self, lod_buffer: bytes, indices: NDArray) -> None:
        if self.mesh.vertex_count == 0:
            print(f"Mesh #{self.mesh_idx}: Mesh has no vertices.")
            return
        
        submeshes = self.model.submeshes[self.mesh.submesh_index: self.mesh.submesh_index + self.mesh.submesh_count]
        has_faces = any(submesh.idx_count for submesh in submeshes) if submeshes else self.mesh.idx_count > 0
        vert_decl = self.model.vertex_declarations[self.mesh_idx]
        streams   = create_stream_arrays(lod_buffer, self.mesh, vert_decl, self.mesh_idx)
        if not streams:
            if has_faces:
                self._leave_out(None, "its vertices don't match their declared size")
            return
        self._verify_attributes(streams, vert_decl)
        if has_faces and not submeshes:
            self._leave_out(None, "it has no parts")

        material_path = self.model.materials[self.mesh.material_idx]
        material = self.material_cache.get(material_path)
        if material is None:
            fallback = material_colour(self.mesh.material_idx)
            if self.material_preview is not None:
                material = create_preview_material(
                    material_path,
                    fallback,
                    self.material_preview,
                    self.material_context_key,
                )
            if material is None:
                material = create_material(material_path, self.mesh.material_idx)
            self.material_cache[material_path] = material
        mesh_shapes = self.shapes[self.mesh.start_idx] if self.mesh.start_idx in self.shapes else []
        for submesh_idx, submesh in enumerate(submeshes):
            if submesh.idx_count == 0:
                continue
            self.submesh_idx, self.submesh = submesh_idx, submesh
            
            try:
                self._create_blend_obj(submesh, streams, indices, mesh_shapes, material)
            except XIVMeshError as e:
                print(f"Mesh #{self.mesh_idx}.{submesh_idx}: {e}")
                self._leave_out(submesh_idx, str(e))
                continue

    def _create_blend_obj(self, submesh: Submesh, streams: dict[int, NDArray], indices: NDArray[ushort], shapes: list[tuple[str, NDArray]], material: Material):

        def create_v_groups() -> list[int]:
            for bone_idx in bone_table:
                bone_name = self.model.bones[bone_idx]
                new_obj.vertex_groups.new(name=bone_name)

        def create_shape_keys() -> None:
            for shape_name, shape_values in shapes:
                shape_indices = indices[shape_values["base_indices_idx"]]
                submesh_mask  = np.isin(shape_indices, submesh_indices)
                submesh_values        = shape_values[submesh_mask]
                submesh_shape_indices = shape_indices[submesh_mask]

                if len(submesh_values) == 0:
                    continue
                if not new_obj.data.shape_keys:
                    new_obj.shape_key_add(name="Basis")

                pos = get_shape_positions(
                                    streams, 
                                    submesh_values["replace_vert_idx"], 
                                    submesh_shape_indices)

                submesh_pos = pos[vert_start: vert_start + vert_count].flatten()
                shape_key   = new_obj.shape_key_add(name=shape_name)
                shape_key.data.foreach_set("co", submesh_pos)
                shape_key.value = 0.0

        def set_attributes(attribute_mask: int) -> None:
            while attribute_mask:
                bit = attribute_mask & -attribute_mask
                
                position = bit.bit_length() - 1
                if position < len(self.model.attributes):
                    attr_name = self.model.attributes[position]
                    new_obj[attr_name] = True
            
                attribute_mask ^= bit
        
        submesh_indices = indices[submesh.idx_offset: submesh.idx_offset + submesh.idx_count]
        submesh_streams, vert_start, vert_count = get_submesh_streams(streams, submesh_indices)

        material_path = self.model.materials[self.mesh.material_idx]
        object_label = material_object_label(material_path) or self.obj_name
        effective_mesh_idx = self.mesh_idx + self.mesh_group_offset
        obj_name   = free_mesh_object_name(effective_mesh_idx, self.submesh_idx, object_label)
        blend_mesh = self._create_blend_mesh(submesh_streams, submesh_indices - vert_start, vert_count)
        new_obj    = bpy.data.objects.new(
                            name=obj_name, 
                            object_data=blend_mesh
                        )
        blend_mesh.name = obj_name
        
        if self.weights:
            bone_table = self.model.bone_tables[self.mesh.bone_table_idx].bone_idx
            create_v_groups()
            weight_matrix = create_weight_matrix(
                                        new_obj, 
                                        submesh_streams[0]["blend_weights"].astype(np.float32) / 255.0, 
                                        submesh_streams[0]["blend_indices"],
                                        bone_table
                                    )
            
            set_weights(new_obj, weight_matrix)

        create_shape_keys() 
        set_attributes(submesh.attribute_idx_mask)
        new_obj.data.materials.append(material)
        new_obj["xiv_material"] = material_path
        new_obj["original_material"] = material.name
        new_obj["material_index"] = int(self.mesh.material_idx)
        new_obj["mesh_index"] = int(effective_mesh_idx)
        new_obj["submesh_index"] = int(self.submesh_idx)
        new_obj["instant_edit_import_instance_id"] = self.import_instance_id
        if self.context_metadata:
            for key, value in self.context_metadata.items():
                new_obj[key] = value

        # _import_mdl already rejects a missing collection when require_collection is set,
        # so reaching this with target_collection None means the ambient collection is fine.
        target_collection = getattr(self, "collection", None) or bpy.context.collection
        target_collection.objects.link(new_obj)
        self.created_mesh_objects.append(new_obj)
        self.created_objects.append(new_obj)
        if self.select_objects:
            new_obj.select_set(True)

    def _create_blend_mesh(self, streams: dict[int, NDArray], submesh_indices: NDArray, vert_count: int) -> Mesh:
        uvs    : list[NDArray] = []
        colours: list[NDArray] = get_colours(streams, self.col_count)
        new_mesh = bpy.data.meshes.new("temp_name")

        positions = get_positions(streams)
        new_mesh.vertices.add(vert_count)
        new_mesh.vertices.foreach_set("co", positions.flatten())
        
        loop_count = submesh_indices.shape[0]
        new_mesh.loops.add(loop_count)
        new_mesh.loops.foreach_set("vertex_index", submesh_indices)

        triangle_count = loop_count // 3
        loop_start     = np.arange(0, loop_count, 3, dtype=np.uint32)
        loop_total     = np.full(triangle_count, 3, dtype=np.uint32)
        new_mesh.polygons.add(triangle_count)
        new_mesh.polygons.foreach_set("loop_start", loop_start)
        new_mesh.polygons.foreach_set("loop_total", loop_total)

        if self.uv0:
            uvs.extend(get_uv0(streams))
        if self.uv1:
            uvs.append(get_uv1(streams))

        for idx, uv_arr in enumerate(uvs):
            layer = new_mesh.uv_layers.new(name=f"uv{idx}")
            layer.uv.foreach_set("vector", uv_arr[submesh_indices].ravel())

        for idx, col_arr in enumerate(colours):
            col_attr = new_mesh.color_attributes.new(name=f"vc{idx}", type='FLOAT_COLOR', domain='CORNER')
            col_attr.data.foreach_set("color", col_arr[submesh_indices].ravel())

        if self.normals:
            normals = get_normals(streams)

        if all((self.normals, self.tangents, self.flow)):
            bitangents = get_bitangents(streams)
            flow       = get_flow(streams[1]["flow"], normals, bitangents)
            flow_attr  = new_mesh.color_attributes.new(name=f"xiv_flow", type='FLOAT_COLOR', domain='CORNER')
            flow_attr.data.foreach_set("color", flow[submesh_indices].ravel())

        # Validate only after every corner layer is filled: it removes duplicate faces
        # (e.g. a back face reusing the front face's vertices) together with their
        # corners, which would leave arrays sized from submesh_indices too long.
        new_mesh.update()
        new_mesh.validate()

        # Per-vertex, so unaffected by faces removed during validation.
        if self.normals:
            new_mesh.normals_split_custom_set_from_vertices(normals)

        return new_mesh
    
    def _verify_attributes(self, streams: dict[int, NDArray], vert_decl: VertexDeclaration) -> None:
        arr_fields = {field for stream in streams.values() for field in stream.dtype.fields}

        if "position" in arr_fields:
            self.positions = True
        else:
            raise XIVMeshError("No Position data.")
        
        self.weights   = all(field in streams[0].dtype.names for field in ("blend_weights", "blend_indices"))
        self.normals   = "normal" in arr_fields
        self.tangents  = "tangent" in arr_fields 
        self.flow      = "flow" in arr_fields
        self.uv0       = "uv0" in arr_fields
        self.uv1       = "uv1" in arr_fields
        self.col_count = vert_decl.usage_count(VertexUsage.COLOUR)
    
