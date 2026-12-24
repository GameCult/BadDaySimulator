"""Runs inside Blender (headless): voxel-remeshes the scaled unposed body, keeps the largest connected component, reduces to about N vertices
with the Decimate modifier (Collapse, symmetry on X, triangulate), and runs beautify_fill + normal recalculation.
blender --background --factory-startup --python decimate_blender.py -- <dir> <target vertices>
Reads <dir>/pos.npy and <dir>/tris.npy; writes <dir>/out_pos.npy, <dir>/out_tris.npy and prints BLENDER <version>."""
from collections import deque
import sys

import bmesh
import bpy
import numpy as np

directory, target = sys.argv[sys.argv.index("--") + 1], int(sys.argv[-1])
pos = np.load(directory + "/pos.npy")
tris = np.load(directory + "/tris.npy")
mesh = bpy.data.meshes.new("body")
mesh.from_pydata(pos.tolist(), [], tris.tolist())
obj = bpy.data.objects.new("body", mesh)
bpy.context.scene.collection.objects.link(obj)
bpy.context.view_layer.objects.active = obj

remesh = obj.modifiers.new("r", "REMESH")
remesh.mode = "VOXEL"
remesh.voxel_size = 0.007
remesh.adaptivity = 0.0
bpy.ops.object.modifier_apply(modifier="r")

bm = bmesh.new()
bm.from_mesh(mesh)
bm.verts.ensure_lookup_table()
visited = set()
components = []
for v in bm.verts:
    if v in visited:
        continue
    comp = []
    queue = deque([v])
    visited.add(v)
    while queue:
        cur = queue.popleft()
        comp.append(cur)
        for e in cur.link_edges:
            other = e.other_vert(cur)
            if other not in visited:
                visited.add(other)
                queue.append(other)
    components.append(comp)
if len(components) > 1:
    keep = set(max(components, key=len))
    drop = [v for v in bm.verts if v not in keep]
    bmesh.ops.delete(bm, geom=drop, context="VERTS")
bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
bm.to_mesh(mesh)
bm.free()
mesh.update()

mod = obj.modifiers.new("d", "DECIMATE")
mod.decimate_type = "COLLAPSE"
mod.use_symmetry = True
mod.symmetry_axis = "X"
mod.use_collapse_triangulate = True


def reduced(ratio):
    mod.ratio = ratio
    evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
    out = evaluated.to_mesh()
    count = len(out.vertices)
    evaluated.to_mesh_clear()
    return count


low, high = 0.0, 1.0  # bisect the ratio: vertex count rises with it
for _ in range(24):
    mid = (low + high) / 2
    if reduced(mid) < target:
        low = mid
    else:
        high = mid
mod.ratio = high
bpy.ops.object.modifier_apply(modifier="d")

bm = bmesh.new()
bm.from_mesh(mesh)
bmesh.ops.beautify_fill(bm, faces=bm.faces, edges=bm.edges, use_restrict_tag=False, method="ANGLE")
bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
bm.to_mesh(mesh)
bm.free()
mesh.update()

mesh.calc_loop_triangles()
verts = np.array([v.co[:] for v in mesh.vertices])
faces = np.array([t.vertices[:] for t in mesh.loop_triangles])
np.save(directory + "/out_pos.npy", verts)
np.save(directory + "/out_tris.npy", faces)
print("BLENDER", bpy.app.version_string, len(verts), len(faces))
