class XIVModelError(Exception):
    """Error in XIVModel"""
    pass

class XIVMeshError(XIVModelError):
    """Error in a XIVMesh"""
    pass

class XIVMeshIDError(XIVMeshError):
    """Meshes uses an x.y identifier in their name before processing.
    Unable to resolve said identifier."""
    pass

class XIVMeshParentError(XIVMeshError):
    """Raised if mesh parent is not a visible armature"""
    pass