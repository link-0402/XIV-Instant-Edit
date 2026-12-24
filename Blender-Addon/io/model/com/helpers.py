import numpy as np

from numpy        import single, ubyte
from numpy.typing import NDArray


# The MDL exporter drops smaller weights (exp/weights.normalise_weights).
WEIGHT_THRESHOLD = 1e-6

def unweighted_message(meshes: list[str]) -> str:
    """The refusal for meshes with vertices the game would leave behind, as "Name (3 of 10)"."""
    return ("Vertices without bone weights: " + ", ".join(meshes)
            + ". Weight every vertex to the armature's bones before exporting.")

def byte_to_vector(byte_vectors: NDArray) -> NDArray:
    floats = (byte_vectors.astype(single) / (255.0 * 0.5)) - 1
    return normalise_vectors(floats)

def vector_to_bytes(float_tangents: NDArray) -> NDArray:
    clamped_tan = np.clip(float_tangents, -1.0, 1.0)
    compressed  = (clamped_tan + 1) * (255.0 * 0.5)
    
    return compressed.round().astype(ubyte)

def byte_sign(float_signs: NDArray) -> NDArray:
    return np.where(float_signs < 0, 0, -1).astype(ubyte)

def quantise_flow(flow_vectors: NDArray) -> NDArray:
    # 128 steps, align with byte format limitations
    precision = np.pi / 64 
    angles    = np.arctan2(flow_vectors[:, 1], flow_vectors[:, 0])
    quantised = np.round(angles / precision) * precision

    return np.c_[np.cos(quantised), np.sin(quantised)]

# Vanilla models store a vertex without a flow direction as the zero vector.
ZERO_FLOW_BYTES = (127, 127, 127, 255)
# The flow colour of such a vertex: the centre, which is no direction.
ZERO_FLOW_COLOUR = (0.5, 0.5)

def zero_flow_bytes(flow_bytes: NDArray) -> NDArray:
    """Mask of MDL flow values that are (close to) the zero vector."""
    vectors = flow_bytes[:, :3].astype(single) / (255.0 * 0.5) - 1
    return np.linalg.norm(vectors, axis=1) < 0.1

def zero_flow_colours(flow_colours: NDArray) -> NDArray:
    """Mask of flow colours near the centre, which carry no direction."""
    return np.linalg.norm(flow_colours[:, :2] * 2 - 1, axis=1) < 0.25

def calc_tangents_with_bitangent(normals: NDArray, bitangents: NDArray, signs: NDArray):
    raw_tangents = np.cross(normals, bitangents)
    tangents     = raw_tangents * signs[:, np.newaxis]
    
    return normalise_vectors(tangents)

def normalise_vectors(vectors: NDArray) -> NDArray:
    """Assumes float vectors."""
    norms = np.linalg.norm(vectors, axis=1, keepdims=True)
    norms = np.where(norms == 0, 1, norms)

    return vectors / norms

def normalised_int_array(float_array: NDArray) -> NDArray:
    int_values = float_array * 255
    
    base_values = np.floor(int_values).astype(np.int16)
    remainders  = 255 - base_values.sum(axis=1) 
    fractions   = int_values - base_values    
    col_pos     = np.arange(float_array.shape[1])
    incr_mask   = col_pos < remainders[:, None]
    
    sorted_col_indices = np.argpartition(
                                    -fractions, 
                                    kth=col_pos, 
                                    axis=1
                                )

    result    = base_values.copy()
    incr_pos  = sorted_col_indices[incr_mask]
    incr_rows = np.where(incr_mask)[0]
    
    np.add.at(result, (incr_rows, incr_pos), 1)
    
    return result.astype(np.uint8)
