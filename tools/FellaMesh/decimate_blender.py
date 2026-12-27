"""Runs inside Blender (headless): reduces the scaled unposed raw MakeHuman body to about N vertices with the Decimate
modifier (Collapse, symmetry on X, triangulate, weighted by ankle_mask so the ankle band keeps cross-section rings
without collapsing into an hourglass pinch), and runs beautify_fill + normal recalculation.
blender --background --factory-startup --python decimate_blender.py -- <dir> <target vertices>
Reads <dir>/pos.npy, <dir>/tris.npy, <dir>/ankle_mask.npy;
writes <dir>/out_pos.npy, <dir>/out_tris.npy and prints BLENDER <version>."""
import sys

import bmesh
import bpy
import numpy as np

directory, target = sys.argv[sys.argv.index("--") + 1], int(sys.argv[-1])
pos = np.load(directory + "/pos.npy")
tris = np.load(directory + "/tris.npy")
ankle_mask = np.load(directory + "/ankle_mask.npy")

mesh = bpy.data.meshes.new("body")
mesh.from_pydata(pos.tolist(), [], tris.tolist())
obj = bpy.data.objects.new("body", mesh)
bpy.context.scene.collection.objects.link(obj)
bpy.context.view_layer.objects.active = obj

vg = obj.vertex_groups.new(name="collapse_weight")
for i in range(len(mesh.vertices)):
    vg.add([i], 1.0 - 0.8 * float(ankle_mask[i]), "REPLACE")
mesh.update()

mod = obj.modifiers.new("d", "DECIMATE")
mod.decimate_type = "COLLAPSE"
mod.use_symmetry = True
mod.symmetry_axis = "X"
mod.use_collapse_triangulate = True
mod.vertex_group = "collapse_weight"
mod.vertex_group_factor = 1.0


def reduced(ratio):
    mod.ratio = ratio
    evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
    out = evaluated.to_mesh()
    count = len(out.vertices)
    evaluated.to_mesh_clear()
    return count


low, high = 0.0, 0.5  # bisect the ratio: vertex count rises with it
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
