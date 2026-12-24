# Modified for XIV Instant Edit, 2026.
import numpy as np

from numpy            import single, ubyte
from bpy.types        import Object
from numpy.typing     import NDArray
from collections      import defaultdict

from .shapes          import create_shape_data, submesh_to_mesh_shapes, create_face_data
from .weights         import sort_weights, normalise_weights, empty_vertices
from .streams         import create_stream_arrays, get_corner_vertices, get_submesh_streams, update_mesh_streams
from .accessors       import get_weights, get_xiv_uv_layers
from .validators      import clean_material_path, BONE_LIMIT, USHORT_LIMIT
from .                import vertex_rules
from ..handler        import exportable_shape_keys
from ..com.schema     import get_array_type
from ..com.helpers    import normalised_int_array, WEIGHT_THRESHOLD, unweighted_message
from ..com.exceptions import XIVModelError, XIVMeshError

from ....xivpy.model  import (XIVModel, Mesh as XIVMesh, Submesh,
                             VertexDeclaration, VertexType, VertexUsage,
                             BoneTable, Lod, ShapeMesh, BoundingBox,
                             XIV_COL)


def get_material_idx(obj: Object, material_list: list[str]) -> int:
    material = obj["xiv_material"] if "xiv_material" in obj else obj.material_slots[0].name
    material_name = clean_material_path(material)

    if material_name in material_list:
        material_idx = material_list.index(material_name)
    else:
        material_idx = len(material_list)
        material_list.append(material_name)
    
    return material_idx

def bone_bounding_box(positions: NDArray, blend_indices: NDArray, nonzero_mask: NDArray, bone_list: list[str], lod_bones: list[str], bone_bboxes: list[BoundingBox]) -> None:
    table_index = {name: index for index, name in enumerate(lod_bones)}
    # Each bone's vertices, in ascending order: the mask is read row by row, and the sort is stable.
    table_indices = blend_indices[nonzero_mask]
    vertices      = np.nonzero(nonzero_mask)[0][np.argsort(table_indices, kind="stable")]
    ends          = np.cumsum(np.bincount(table_indices, minlength=len(lod_bones)))
    for bone_idx, bone_name in enumerate(bone_list):
        table_idx = table_index.get(bone_name)
        if table_idx is None:
            continue
        start = ends[table_idx - 1] if table_idx else 0
        if start == ends[table_idx]:
            continue

        bone_bbox = BoundingBox.from_array(positions[vertices[start: ends[table_idx]]])
        
        if bone_bboxes[bone_idx]:
            bone_bboxes[bone_idx].merge(bone_bbox)
        else:
            bone_bboxes[bone_idx] = bone_bbox

def decl_from_blend_mesh(submeshes: list[Object], export_flow=False) -> VertexDeclaration:
    decl = VertexDeclaration()

    decl.create_element(VertexType.SINGLE3, VertexUsage.POSITION, 0)
    decl.create_element(VertexType.USHORT4, VertexUsage.BLEND_WEIGHTS, 0)
    decl.create_element(VertexType.USHORT4, VertexUsage.BLEND_INDICES, 0)

    decl.create_element(VertexType.SINGLE3, VertexUsage.NORMAL, 1)
    decl.create_element(VertexType.NBYTE4, VertexUsage.TANGENT, 1)

    col_count = 1
    uv_count  = 1
    has_flow  = False
    for obj in submeshes:
        # Imported flow data lives in the "xiv_flow" colour layer; the property can switch it off.
        if obj.get("xiv_flow", "xiv_flow" in obj.data.color_attributes) or vertex_rules.plan(obj).flow:
            has_flow = True

        col_count = max(col_count, len([layer for layer in obj.data.color_attributes 
                                        if layer.name.lower().startswith(XIV_COL)]))
        # Hair Wind writes a generated vc1; hair with no hair bone groups gets none.
        if vertex_rules.plan(obj).wind and vertex_rules.has_hair_groups(obj):
            col_count = 2
        
        uv_count = max(uv_count, len(get_xiv_uv_layers(obj)), 2 if vertex_rules.plan(obj).uv2 else 1)

    col_count = min(col_count, 2)
    uv_count  = min(uv_count, 3)

    if has_flow and export_flow:
        decl.create_element(VertexType.NBYTE4, VertexUsage.FLOW, 1)

    for i in range(col_count):
        decl.create_element(VertexType.NBYTE4, VertexUsage.COLOUR, 1, i)
    
    if uv_count > 1:
        decl.create_element(VertexType.SINGLE4, VertexUsage.UV, 1)
    else:
        decl.create_element(VertexType.SINGLE2, VertexUsage.UV, 1)

    if uv_count == 3:
        decl.create_element(VertexType.SINGLE2, VertexUsage.UV, 1, 1)

    return decl

def mesh_has_flow(blend_objs: list[Object]) -> bool:
    # Any part with flow gives the mesh its flow stream; the parts without flow write no direction.
    return any(obj.get("xiv_flow", "xiv_flow" in obj.data.color_attributes) or vertex_rules.plan(obj).flow
               for obj in blend_objs)

def export_vertex_count(blend_objs: list[Object]) -> tuple[int, int, bool]:
    """The MDL vertices the parts of one mesh export as: corners of a Blender vertex
    whose normal, tangent, UV or colour differ become separate vertices. Returns them,
    apart the copies of such vertices that the shape keys Keep Shape Keys exports move,
    and whether that second count is an estimate (see _shape_vertex_count)."""
    mesh_flow = mesh_has_flow(blend_objs)
    vert_decl = decl_from_blend_mesh(blend_objs, mesh_flow)
    vertices = shape_vertices = 0
    estimated = False
    for obj in blend_objs:
        if len(obj.data.vertices):
            source_vertices = get_corner_vertices(obj, vert_decl, mesh_flow)[1]
            vertices += len(source_vertices)
            shapes, guessed = _shape_vertex_count(obj, source_vertices)
            shape_vertices += shapes
            estimated |= guessed
    return vertices, shape_vertices, estimated

def _shape_vertex_count(obj: Object, source_vertices: NDArray) -> tuple[int, bool]:
    # As create_shape_data counts them: per exported key, the split vertices it moves from the basis.
    # A modifier that changes the vertex count (Decimate, Mirror, Subdivision) leaves the keys on the
    # vertices before it. The export evaluates a copy per key for those (_shape_vert_mismatch), too
    # slow to run after every edit, so each key's share of moved vertices stands in: an estimate.
    keys = obj.data.shape_keys
    kept = [key for key in exportable_shape_keys(obj) if key.name != keys.reference_key.name] if keys else []
    if not kept:
        return 0, False
    count = len(keys.reference_key.data)
    same = count == len(obj.data.vertices)
    base = np.zeros(count * 3, single)
    keys.reference_key.data.foreach_get("co", base)
    base = base.reshape(-1, 3)
    shape = np.zeros(count * 3, single)
    total = 0
    for key in kept:
        key.data.foreach_get("co", shape)
        moved = np.any(np.abs(shape.reshape(-1, 3) - base) > 1e-6, axis=1)
        if same:
            total += int(moved[source_vertices].sum())
        elif count:
            total += round(int(moved.sum()) / count * len(source_vertices))
    return total, not same

HALF_TYPES = {
    VertexType.SINGLE2: VertexType.HALF2,
    VertexType.SINGLE3: VertexType.HALF4,
    VertexType.SINGLE4: VertexType.HALF4,
}

def reduce_decl_precision(decl: VertexDeclaration) -> None:
    # As TexTools writes a model that would exceed the vertex buffer limit: half positions,
    # normals and UVs, and no flow.
    decl.vertex_elements = [element for element in decl.vertex_elements if element.usage != VertexUsage.FLOW]
    for element in decl.vertex_elements:
        if element.usage in (VertexUsage.POSITION, VertexUsage.NORMAL, VertexUsage.UV):
            element.type = HALF_TYPES[element.type]
    decl.update_offsets()

def half_stream(array: NDArray, half_type: np.dtype) -> NDArray:
    half_array = np.zeros(len(array), half_type)
    for field in half_type.names:
        if field == "position":
            half_array[field][:, :3] = array[field]
            half_array[field][:, 3]  = 1
        elif field == "normal":
            half_array[field][:, :3] = array[field]
        else:
            half_array[field] = array[field]

    return half_array

class CreateLOD:
    def __init__(self, model: XIVModel, lod_level: int, face_data: bool):
        self.model        = model
        self.lod_level    = lod_level
        self.face_data    = face_data

        self.bbox          = BoundingBox()
        self.idx_offset    = 0
        self.stream_offset = 0
        
        self.lod_bones      : list[str]     = []
        self.vertex_buffers : list[NDArray] = []
        self.indices_buffers: list[bytes]   = []

        self.shape_meshes: dict[str, list[tuple[int, NDArray]]] = defaultdict(list)
        self.export_stats: dict[str, list[str]]                 = defaultdict(list)
        # Meshes with vertices the game would leave behind; the LOD is refused once all are read.
        self.unweighted  : list[str]                            = []

    @classmethod
    def construct(cls, model: XIVModel, lod_level: int, active_lod: Lod, face_data: bool, sorted_meshes: list[list[Object]]) -> 'CreateLOD':
        lod = cls(model, lod_level, face_data)
        lod._construct(active_lod, sorted_meshes)
        return lod

    def _construct(self, active_lod: Lod, sorted_meshes: list[list[Object]]):

        def bone_name_to_table(bone_names: list[str]) -> None:
            bone_table = BoneTable()
            for bone in bone_names:
                if bone in self.model.bones:
                    bone_table.bone_idx.append(self.model.bones.index(bone))
                else:
                    print(f"Model: Couldn't find {bone}, bone table might not be accurate.")
            
            bone_table.bone_count = len(bone_table.bone_idx)
            self.model.bone_tables.append(bone_table)

        for mesh_scene_idx, blend_objs in enumerate(sorted_meshes):
            self.mesh_idx = active_lod.mesh_idx + mesh_scene_idx
            try:
                self._create_mesh(blend_objs)
            except XIVMeshError as e:
                raise XIVMeshError(f"Mesh #{self.mesh_idx}: {e}") 
   
            active_lod.mesh_count            += 1
            # Vanilla models increment these even when not used.
            active_lod.water_mesh_idx        += 1
            active_lod.shadow_mesh_idx       += 1
            active_lod.vertical_fog_mesh_idx += 1

        if self.unweighted:
            raise XIVMeshError(unweighted_message(self.unweighted))

        if self.model.mdl_bounding_box:
            self.model.mdl_bounding_box.merge(self.bbox)
        else:
            self.model.mdl_bounding_box = self.bbox

        bone_name_to_table(self.lod_bones)

        if sum(buffer.nbytes for buffer in self.vertex_buffers) > self.model.VERTEX_BUFFER_LIMIT:
            self._reduce_precision(active_lod)

        self.model.buffers += self._lod_buffer(active_lod, self.lod_level)

        if self.shape_meshes:
            self._create_shape_meshes(self.lod_level)

    def _reduce_precision(self, active_lod: Lod) -> None:
        stream_offset = 0
        for count in range(active_lod.mesh_count):
            mesh_idx  = active_lod.mesh_idx + count
            mesh      = self.model.meshes[mesh_idx]
            vert_decl = self.model.vertex_declarations[mesh_idx]
            reduce_decl_precision(vert_decl)

            for stream, half_type in get_array_type(vert_decl).items():
                buffer_idx = count * 2 + stream
                self.vertex_buffers[buffer_idx] = half_stream(self.vertex_buffers[buffer_idx], half_type)

                mesh.vertex_buffer_offset[stream] = stream_offset
                mesh.vertex_buffer_stride[stream] = half_type.itemsize
                stream_offset += self.vertex_buffers[buffer_idx].nbytes

        self.stream_offset = stream_offset
        self.export_stats[f"LOD {self.lod_level}"].append(
            "Saved at half precision to fit the 8 MiB vertex limit; flow data was left out.")

    def _lod_buffer(self, active_lod: Lod, lod_level: int) -> bytes:

        def update_submesh_offsets(mesh: XIVMesh, padding: int) -> None:
            start = mesh.submesh_index
            count = mesh.submesh_count

            for submesh in self.model.submeshes[start: start + count]:
                submesh.idx_offset += padding

        header = self.model.header
        current_offset = len(self.model.buffers)
        lod_buffer     = b''
        
        vert_buffer_size = 0
        for buffer in self.vertex_buffers:
            byte_buffer = buffer.tobytes()
            lod_buffer += byte_buffer
            vert_buffer_size += len(byte_buffer)
        print(f"Vertex buffer: LOD {lod_level} total {vert_buffer_size:,} bytes "
              f"({vert_buffer_size / 1024 / 1024:.2f} MiB) of the {self.model.VERTEX_BUFFER_LIMIT:,} byte limit")

        idx_offset = current_offset + vert_buffer_size
        header.vert_buffer_size[lod_level] = vert_buffer_size
        header.vert_offset[lod_level]      = current_offset
        header.idx_offset[lod_level]       = idx_offset

        active_lod.vertex_data_offset        = current_offset
        active_lod.vertex_buffer_size        = vert_buffer_size
        active_lod.idx_data_offset           = idx_offset
        active_lod.edge_geometry_data_offset = idx_offset

        idx_buffer_size = 0
        added_padding   = 0
        mesh_start      = active_lod.mesh_idx
        for mesh_idx, mesh_buffer in enumerate(self.indices_buffers):
            mesh = self.model.meshes[mesh_start + mesh_idx]
            mesh.start_idx = idx_buffer_size // 2

            if added_padding:
                update_submesh_offsets(mesh, added_padding // 2)

            lod_buffer += mesh_buffer

            current_size   = len(lod_buffer)
            padding        = (16 - (current_size % 16)) % 16 
            lod_buffer    += bytes(padding)
            added_padding += padding

            idx_buffer_size += len(mesh_buffer) + padding

        active_lod.idx_buffer_size        = idx_buffer_size
        header.idx_buffer_size[lod_level] = idx_buffer_size

        return lod_buffer

    def _create_shape_meshes(self, lod_level: int) -> None:
        arr_offset = len(self.model.shape_values)
        if arr_offset < self.model.mesh_header.shape_value_count:
            self.model.shape_values = np.resize(self.model.shape_values, self.model.mesh_header.shape_value_count)

        current_count = arr_offset
        for shape_name, arrays in self.shape_meshes.items():
            shape = self.model.get_shape(shape_name, create_missing=True)
            shape.mesh_start_idx[lod_level] = len(self.model.shape_meshes)
            
            shape_mesh_count = 0
            for mesh_idx, shape_values in arrays:
                shape_mesh = ShapeMesh()
                shape_mesh.mesh_idx_offset    = self.model.meshes[mesh_idx].start_idx
                shape_mesh.shape_value_offset = current_count
                shape_mesh.shape_value_count  = len(shape_values)

                end_offset = current_count + len(shape_values)
                self.model.shape_values[current_count: end_offset] = shape_values
                self.model.shape_meshes.append(shape_mesh)

                current_count     = end_offset
                shape_mesh_count += 1
                
            shape.mesh_count[lod_level] = shape_mesh_count

    def _create_mesh(self, blend_objs: list[Object]) -> None:
        self.mesh         = XIVMesh()
        self.bone_limit   = 4
        self.mesh_indices = b''
        mesh_header       = self.model.mesh_header

        # Blender loop-domain attributes can require multiple MDL vertices for
        # one Blender vertex. The final count is accumulated per submesh below.
        self.mesh.vertex_count = 0
        
        self.mesh.submesh_index       = len(self.model.submeshes)
        self.mesh.bone_table_idx      = self.lod_level
        self.mesh.vertex_stream_count = 2
        try:
            self.mesh.material_idx    = get_material_idx(blend_objs[0], self.model.materials) 
        except:
            raise XIVMeshError(f"Missing material path.")

        mesh_flow = mesh_has_flow(blend_objs)
        vert_decl = decl_from_blend_mesh(blend_objs, mesh_flow)
        self.model.vertex_declarations.append(vert_decl)

        mesh_geo: list[NDArray] = []
        mesh_tex: list[NDArray] = []
        
        vert_offset = 0
        self.shape_arrays: dict[str, list[tuple[NDArray, dict[int, NDArray]]]] = defaultdict(list)
        for obj in blend_objs:
            if len(obj.data.vertices) == 0:
                continue

            submesh_vert_count = self._create_submesh(
                obj, vert_decl, vert_offset, mesh_geo, mesh_tex, mesh_flow
            )
            if vert_offset + submesh_vert_count > USHORT_LIMIT:
                raise XIVMeshError(f"Exceeds the {USHORT_LIMIT} vertices limit.")

            vert_offset             += submesh_vert_count
            self.mesh.vertex_count  += submesh_vert_count
            self.mesh.submesh_count += 1

        if self.bone_limit < 5:
            vert_decl.update_usage_type(VertexUsage.BLEND_WEIGHTS, VertexType.UBYTE4)
            vert_decl.update_usage_type(VertexUsage.BLEND_INDICES, VertexType.UBYTE4)
        
        if self.shape_arrays:
            mesh_header.shape_value_count += submesh_to_mesh_shapes(
                                                            self.mesh, 
                                                            self.mesh_idx, 
                                                            self.shape_meshes, 
                                                            self.shape_arrays, 
                                                            mesh_geo, 
                                                            mesh_tex, 
                                                            vert_offset
                                                        )

        if mesh_header.shape_value_count > USHORT_LIMIT:
            raise XIVModelError(f"Model exceeds the {USHORT_LIMIT} shape values limit. Consider removing unneeded shape keys.")

        mesh_streams       = create_stream_arrays(self.mesh.vertex_count, vert_decl)
        self.stream_offset = update_mesh_streams(self.mesh, mesh_streams, mesh_geo, mesh_tex, self.stream_offset, self.bone_limit)

        if self.bbox:
            self.bbox.merge(BoundingBox.from_array(mesh_streams[0]["position"]))
        else:
            self.bbox = BoundingBox.from_array(mesh_streams[0]["position"])
 
        bone_bounding_box(
                    mesh_streams[0]["position"], 
                    mesh_streams[0]["blend_indices"], 
                    mesh_streams[0]["blend_weights"] > 0,
                    self.model.bones,
                    self.lod_bones,
                    self.model.bone_bounding_boxes
                )
        
        if self.face_data:
            create_face_data(self.model, mesh_streams[0]["position"])
    
        self.vertex_buffers.append(mesh_streams[0])
        self.vertex_buffers.append(mesh_streams[1])
        self.indices_buffers.append(self.mesh_indices)
        self.model.meshes.append(self.mesh)

    def _create_submesh(self, obj: Object, vert_decl: VertexDeclaration, vert_offset: int, mesh_geo: list[NDArray], mesh_tex: list[NDArray], mesh_flow: bool) -> int:

        def attribute_bitmask(obj: Object) -> int:
            bitmask = 0
            for idx, attr in enumerate(self.model.attributes):
                if attr in obj.keys() and obj[attr]:
                    bitmask |= (1 << idx)
            
            return bitmask
        
        submesh = Submesh()
        notes: list[str] = []
        indices, submesh_streams, shapes, source_vertices = get_submesh_streams(
            obj, vert_decl, mesh_flow, notes=notes
        )
        if notes:
            self.export_stats[obj.name].extend(notes)
        if vert_offset + len(source_vertices) > USHORT_LIMIT:
            raise XIVMeshError(f"Exceeds the {USHORT_LIMIT} vertices limit.")
        submesh.attribute_idx_mask       = attribute_bitmask(obj)

        if not obj.vertex_groups and obj.parent_type == 'BONE' and obj.parent_bone:
            # A bone-parented object follows that bone in Blender, so weight it fully
            # to the bone instead of exporting weightless vertices.
            obj.vertex_groups.new(name=obj.parent_bone).add(list(range(len(obj.data.vertices))), 1.0, 'REPLACE')
            self.export_stats[obj.name].append(f"Weighted to its parent bone {obj.parent_bone}.")

        if not obj.vertex_groups:
            raise XIVMeshError(
                f"{obj.name} has no vertex groups for the skeleton, so it would not show in game. "
                "Weight it to the armature or parent it to a bone."
            )
        bonemap = self._create_blend_arrays(obj, submesh_streams, source_vertices)
        submesh.bone_start_idx = len(self.model.submesh_bonemaps)
        submesh.bone_count     = len(bonemap)
        
        for shape_name, pos in shapes.items():
            shape_data = create_shape_data(self.mesh, pos, indices, submesh_streams, vert_decl)
            if shape_data is None:
                continue
            
            self.shape_arrays[shape_name].append(shape_data)
    
        self.mesh_indices += (indices + vert_offset).astype(np.uint16).tobytes()

        submesh.idx_offset   = self.idx_offset
        submesh.idx_count    = len(indices)
        self.mesh.idx_count += len(indices)
        self.idx_offset     += len(indices)

        mesh_geo.append(submesh_streams[0])
        mesh_tex.append(submesh_streams[1]) 
        self.model.submeshes.append(submesh)

        return len(source_vertices)
        
    def _create_blend_arrays(self, obj: Object, streams: dict[int, NDArray], source_vertices: NDArray) -> tuple[int, int]:

        def check_empty() -> list[int]:
            return np.flatnonzero(~np.any(weight_matrix > 0.0, axis=0)).tolist()

        def vgroup_to_bone_list(idx_with_weights: set[int]) -> dict[int, int]:
            vgroup_to_table: dict[int, int] = {}
            for vgroup in obj.vertex_groups:
                if vgroup.index not in idx_with_weights:
                    continue

                if vgroup.name not in self.model.bones:
                    self.model.bone_bounding_boxes.append(BoundingBox())
                    self.model.bones.append(vgroup.name)
                
                if vgroup.name not in self.lod_bones:
                    if len(self.lod_bones) == BONE_LIMIT:
                        raise XIVMeshError(f"{obj.name} takes the model past {BONE_LIMIT} bones. Weight it to fewer bones.")
                    vgroup_to_table[vgroup.index] = len(self.lod_bones)
                    self.lod_bones.append(vgroup.name)
                else:
                    vgroup_to_table[vgroup.index] = self.lod_bones.index(vgroup.name)
            
            return vgroup_to_table

        def submesh_to_model_bone_idx() -> list[int]:
            table_of_group = np.zeros(group_count, dtype=ubyte)
            for group_idx, bone_idx in vgroup_to_table.items():
                table_of_group[group_idx] = bone_idx
            blend_indices[:, :bone_limit][nonzero] = table_of_group[top_indices[nonzero]]
            
            return list(vgroup_to_table.values())
        
        source_vert_count = len(obj.data.vertices)
        vert_count    = len(source_vertices)
        group_count   = len(obj.vertex_groups)
        weights       = get_weights(obj, source_vert_count, group_count)
        weight_matrix = weights[source_vertices]
        empty_groups  = check_empty()

        # Every vertex a face uses needs a bone weight (SceneHandler.check_weights leaves this to the MDL writer).
        used     = np.unique(source_vertices)
        missing  = int(np.count_nonzero(~(np.max(weights, axis=1, initial=0.0) > WEIGHT_THRESHOLD)[used]))
        if missing:
            self.unweighted.append(
                f"{obj.name} (all)" if missing == len(used) else f"{obj.name} ({missing:,} of {len(used):,})")

        blend_weights = np.zeros((vert_count, 8), dtype=single)
        blend_indices = np.zeros((vert_count, 8), dtype=ubyte)
        
        masked_weights, sorted_weights, sorted_indices = sort_weights(weight_matrix, empty_groups)
        bone_limit  = min(8, sorted_weights.shape[1])
        top_indices = sorted_indices[:, :bone_limit]

        weight_sums, norm_weights     = normalise_weights(sorted_weights, bone_limit) 
        empty_verts                   = empty_vertices(norm_weights, top_indices)
        blend_weights[:, :bone_limit] = normalised_int_array(norm_weights)

        nonzero = blend_weights[:, :bone_limit] > 0
        idx_with_weights = set(np.unique(top_indices[nonzero]))

        vgroup_to_table = vgroup_to_bone_list(idx_with_weights)
        bonemap         = submesh_to_model_bone_idx()

        streams[0]["blend_weights"] = blend_weights
        streams[0]["blend_indices"] = blend_indices

        bone_per_vert = np.sum(masked_weights > 0.0, axis=1)
        exceeds_limit = np.sum(bone_per_vert > 8)
        normalised    = np.sum((weight_sums < 0.99) | (weight_sums > 1.01))

        if empty_verts:
            self.export_stats[obj.name].append(f"{empty_verts} empty vertices had major weight corrections.")
        if normalised:
            self.export_stats[obj.name].append(f"{normalised} vertices had weight corrections.")
        if exceeds_limit:
            self.export_stats[obj.name].append(f"Corrected {exceeds_limit} vertices that exceeded the bone limit.")

        self.bone_limit = max(self.bone_limit, np.max(np.sum(nonzero, axis=1)))

        self.model.submesh_bonemaps.extend(bonemap)

        return bonemap
        
