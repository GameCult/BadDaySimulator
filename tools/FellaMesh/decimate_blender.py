"""Runs inside Blender (headless): adds pre-remesh convex-hull mittens (fingers +3 mm), thumb thickening (+3 mm), and
barefoot toe-bridges on the scaled unposed body, voxel-remeshes (0.007 m), keeps the largest connected component,
applies SMOOTH (factor=0.5, iterations=4), reduces to about N vertices with the Decimate modifier (Collapse, symmetry on X,
triangulate, weighted by protect_mask so forearms/shins/hands keep cross-section rings), and runs beautify_fill +
normal recalculation.
blender --background --factory-startup --python decimate_blender.py -- <dir> <target vertices>
Reads <dir>/pos.npy, <dir>/tris.npy, <dir>/finger_mask.npy, <dir>/thumb_mask.npy, <dir>/toe_mask.npy, <dir>/protect_mask.npy;
writes <dir>/out_pos.npy, <dir>/out_tris.npy and prints BLENDER <version>."""
from collections import deque
import sys

import bmesh
import bpy
from mathutils import kdtree
import numpy as np

directory, target = sys.argv[sys.argv.index("--") + 1], int(sys.argv[-1])
pos = np.load(directory + "/pos.npy")
tris = np.load(directory + "/tris.npy")
finger_mask = np.load(directory + "/finger_mask.npy")
thumb_mask = np.load(directory + "/thumb_mask.npy")
toe_mask = np.load(directory + "/toe_mask.npy")
protect_mask = np.load(directory + "/protect_mask.npy")

mesh = bpy.data.meshes.new("body")
mesh.from_pydata(pos.tolist(), [], tris.tolist())
obj = bpy.data.objects.new("body", mesh)
bpy.context.scene.collection.objects.link(obj)
bpy.context.view_layer.objects.active = obj


def add_convex_hull(target_bm, pts, inflate):
    if len(pts) < 4:
        return
    hb = bmesh.new()
    hverts = [hb.verts.new(tuple(p)) for p in pts]
    bmesh.ops.convex_hull(hb, input=hverts, use_existing_faces=False)
    unused = [v for v in hb.verts if not v.link_faces]
    if unused:
        bmesh.ops.delete(hb, geom=unused, context="VERTS")
    bmesh.ops.recalc_face_normals(hb, faces=hb.faces)
    if inflate != 0.0:
        hb.normal_update()
        for v in hb.verts:
            v.co += v.normal * inflate
    hb.verts.ensure_lookup_table()
    vmap = {v.index: target_bm.verts.new(v.co) for v in hb.verts}
    for f in hb.faces:
        try:
            target_bm.faces.new([vmap[v.index] for v in f.verts])
        except ValueError:
            pass
    hb.free()


bm = bmesh.new()
bm.from_mesh(mesh)
bm.verts.ensure_lookup_table()
bm.normal_update()
for i, v in enumerate(bm.verts):
    if thumb_mask[i]:
        v.co += v.normal * 0.003
for side_mask in (pos[:, 0] > 0.0, pos[:, 0] < 0.0):
    add_convex_hull(bm, pos[finger_mask & side_mask], 0.003)
    add_convex_hull(bm, pos[toe_mask & side_mask], 0.0)
bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
bm.to_mesh(mesh)
bm.free()
mesh.update()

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

smooth = obj.modifiers.new("s", "SMOOTH")
smooth.factor = 0.5
smooth.iterations = 4
bpy.ops.object.modifier_apply(modifier="s")

kd = kdtree.KDTree(len(pos))
for i, p in enumerate(pos):
    kd.insert(p, i)
kd.balance()

vg = obj.vertex_groups.new(name="collapse_weight")
for v in mesh.vertices:
    prot = sum(float(protect_mask[idx]) for _, idx, _ in kd.find_n(v.co, 4)) / 4.0
    vg.add([v.index], 1.0 - 0.28 * prot, "REPLACE")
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
