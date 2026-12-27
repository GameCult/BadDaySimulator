#!/usr/bin/env python3
"""Builds client/fella/fella_skin.glb: Fella's drawn body, MakeHuman's CC0 base mesh fitted to the Lodur plan's skeleton.

Pipeline (each step reads only the pinned inputs in tools/FellaMesh/input and the plan JSON from `baddaysim plan`):
  1. verify the pinned MakeHuman files by size and SHA-256;
  2. take the base mesh at the macro values (only MakeHuman's neutral ones: see MACROS), keep the body group, scale
     the whole body so its crown meets the plan's crown, soles on y = 0;
  3. Blender pre-remesh hand/foot shaping (finger convex-hull mittens +3 mm, thumb +3 mm, barefoot toe-bridges),
     voxel remesh (0.007 m), keep largest connected component, SMOOTH (0.5 x 4), symmetric Collapse decimate
     weighted against forearm/shin cross-section collapse, beautify_fill (ANGLE), and normal recalculation on the scaled
     unposed MakeHuman A-pose, run headless with private user folders; each surviving vertex takes k=6 inverse-distance
     part weights and nearest-vertex UV;
  4. per plan part, an affine map from the MakeHuman bones it owns to the plan's creation pose using chain-composed
     twist-free swing rotations on the limbs (UpperArm->LowerArm->Palm->{Thumb,Fingers} and Thigh->Shin), a smooth
     partial downward rotation on clavicle.L/R and shoulder01.L/R into UpperArm.L/R's angle (keeping Torso/UpperArm
     part ownership intact), and length stretch along each axis (girth kept); weights get 2 Laplacian smoothing passes
     (alpha=0.35), and every decimated vertex is posed by Dual-Quaternion Skinning (DQS) into the creation pose;
  5. every face goes to the part with the most weight; a vertex on faces of two or more parts is a joint-ring vertex,
     emitted once per part with shared weights (0.5/0.5 on limb/trunk rings, and smooth MakeHuman `w_skin` weights with
     `clavicle`+`shoulder01` on the Torso side across the `Torso <-> UpperArm` shoulder transition) and one shared normal;
  6. one glTF primitive per part, JOINTS_0/WEIGHTS_0, one skin whose joints are the plan's parts, inverse binds from
     the plan's creation frames.

The skeleton is never typed here: part labels, creation frames and joint anchors come from the plan.
Usage: build_fella_mesh.py [--out client/fella/fella_skin.glb] [--check] [--plan plan.json] [macro options]
"""
import argparse
import hashlib
import os
import tempfile
import json
import struct
import subprocess
import sys
from collections import Counter, deque
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
INPUT = HERE / "input"

# The pinned MakeHuman files (makehumancommunity/makehuman, CC0 1.0): name -> (bytes, sha256).
PINS = {
    "base.obj": (1749303, "8e761e6624b8f54536409135d1636da63b32486a90d4897f84e121d144f6fb4c"),
    "default.mhskel": (117790, "99f179bce0aa850b45d4191a1d0d234c5851f881c057439470ded3bddf729a24"),
    "default_weights.mhw": (897521, "0f3641d651ae3d00ad6b4ccee43142edb109d3bd909d27d9e4139ef1beed8625"),
}
# The Blender the glb is built with: its Decimate result is only reproducible on this version (--check refuses any other).
BLENDER_VERSION = "5.3.1"
BLENDER_DEFAULT = r"C:\Program Files (x86)\Steam\steamapps\common\Blender\blender.exe"  # or the BLENDER environment variable
MAKEHUMAN_COMMIT = "a8bc2d54ff0ac92e78ff71431b1023eda42bf482"

# MakeHuman's neutral macro values (its defaults: gender 0.5 is the androgynous base, lodur:ruling:default-fella-androgynous-base).
# The base mesh is the model with no macro target applied; a target set is not pinned yet, so any other value is refused
# until the follow-up fella-body-variety pins the macrodetails targets and ports their weighting.
MACROS = {"gender": 0.5, "age": 0.5, "muscle": 0.5, "weight": 0.5, "height": 0.5, "proportions": 0.5}

TARGET_VERTICES = 950  # about the whole body after decimation, before joint rings are copied per part
RING_PASSES = 8  # rounds of moving faces off a third part at a vertex; a vertex where three still meet is weighted to its two heaviest
RING = 0.5  # a joint-ring vertex's weight on each of its two parts
CLAVICLE_BLEND = 0.85  # fraction of UpperArm's downward rotation applied to clavicle.L/R and shoulder01.L/R during DQS
SHOULDER_CENTER_DROP = 0.020  # m below Shoulder capsule top so the deltoid top meets the capsule without a flat shelf

SIDE_SUFFIX = {"Left": ".L", "Right": ".R"}


def fail(message):
    sys.exit(f"build_fella_mesh: {message}")


# ---------------------------------------------------------------- inputs

def load_pinned():
    for name, (size, sha) in PINS.items():
        data = (INPUT / name).read_bytes()
        if len(data) != size or hashlib.sha256(data).hexdigest() != sha:
            fail(f"{INPUT / name} is not the pinned MakeHuman file (size or SHA-256 differs)")
    obj_v, obj_vt, faces, group = [], [], [], None
    for line in (INPUT / "base.obj").read_text().splitlines():
        t = line.split()
        if not t:
            continue
        if t[0] == "v":
            obj_v.append([float(x) for x in t[1:4]])
        elif t[0] == "vt":
            obj_vt.append([float(x) for x in t[1:3]])
        elif t[0] == "g":
            group = t[1]
        elif t[0] == "f" and group == "body":
            faces.append([tuple(int(i) - 1 for i in c.split("/")) for c in t[1:]])
    skeleton = json.loads((INPUT / "default.mhskel").read_text())
    weights = json.loads((INPUT / "default_weights.mhw").read_text())["weights"]
    return np.array(obj_v), np.array(obj_vt), faces, skeleton, weights


def load_plan(path):
    if path:
        text = Path(path).read_text()
    else:
        text = subprocess.run(
            ["dotnet", "run", "--project", str(ROOT / "src" / "BadDay.Cli"), "--", "plan"],
            check=True, capture_output=True, text=True, cwd=ROOT).stdout
        lines = text.splitlines()
        start = next((i for i, line in enumerate(lines) if line.lstrip().startswith("{")), None)
        if start is None:
            fail("`baddaysim plan` produced no JSON object")
        text = "\n".join(lines[start:])
    plan = json.loads(text)
    if len(plan["parts"]) != 19 or len(plan["joints"]) != 18:
        fail("the plan is not the 19-part, 18-joint humanoid")
    return plan


class Plan:
    def __init__(self, plan):
        self.parts = plan["parts"]
        self.index = {(p["label"], p["side"]): i for i, p in enumerate(self.parts)}
        self.joint = {(j["label"], j["side"]): np.array(j["anchor"]) for j in plan["joints"]}
        self.parent = {j["child"]: j["parent"] for j in plan["joints"]}

    def center(self, label, side):
        return np.array(self.parts[self.index[(label, side)]]["position"])

    def anchor(self, label, side):
        return self.joint[(label, side)]

    def name(self, i):
        p = self.parts[i]
        return p["label"] if p["side"] == "Center" else f"{p['label']}.{p['side']}"


# ---------------------------------------------------------------- fitting

def unit(v):
    return v / np.linalg.norm(v)


def frame(axis, across):
    d = unit(axis)
    a = unit(across - np.dot(across, d) * d)
    return np.column_stack([d, a, np.cross(d, a)])


def swing_rot(u, v):
    """Minimal-angle rotation matrix R in SO(3) taking unit(u) to unit(v)."""
    a, b = unit(u), unit(v)
    c = float(np.dot(a, b))
    if c < -1.0 + 1e-12:
        ortho = np.array([1.0, 0.0, 0.0]) if abs(a[0]) < 0.9 else np.array([0.0, 1.0, 0.0])
        axis = unit(np.cross(a, ortho))
        return -np.eye(3) + 2.0 * np.outer(axis, axis)
    k = np.cross(a, b)
    skew = np.array([[0.0, -k[2], k[1]], [k[2], 0.0, -k[0]], [-k[1], k[0], 0.0]])
    return np.eye(3) + skew + (skew @ skew) / (1.0 + c)


def slerp_rot(r0, r1, alpha):
    """Interpolates from rotation matrix r0 toward r1 along their minimal geodesic by fraction alpha."""
    d = r1 @ r0.T
    ang = float(np.arccos(np.clip((np.trace(d) - 1.0) * 0.5, -1.0, 1.0)))
    if ang < 1e-8:
        return r0
    axis = np.array([d[2, 1] - d[1, 2], d[0, 2] - d[2, 0], d[1, 0] - d[0, 1]]) / (2.0 * np.sin(ang))
    a = ang * alpha
    skew = np.array([[0.0, -axis[2], axis[1]], [axis[2], 0.0, -axis[0]], [-axis[1], axis[0], 0.0]])
    return (np.eye(3) + np.sin(a) * skew + (1.0 - np.cos(a)) * (skew @ skew)) @ r0


def affine_with_rot(p, q, p2, q2, r, keep_length=False):
    """Affine map using an explicit rotation matrix r, stretched along d = unit(q - p)."""
    d = unit(q - p)
    s = 1.0 if keep_length else np.linalg.norm(q2 - p2) / np.linalg.norm(q - p)
    a = r @ (np.eye(3) + (s - 1.0) * np.outer(d, d))
    return a, p2 - a @ p


def segment_map(p, q, across, p2, q2, across2, keep_length=False):
    """The affine map taking MakeHuman's segment p->q onto the plan's p2->q2: the axis rotated onto the axis with the
    across reference kept, stretched along the axis by the length ratio; perpendicular extent untouched."""
    r = frame(q2 - p2, across2) @ frame(unit(q - p), across).T
    return affine_with_rot(p, q, p2, q2, r, keep_length=keep_length)


def part_table(plan, joint):
    """(part ordinal) -> (MakeHuman bone names, (a, t) affine map).
    MakeHuman points are bone heads or tails; plan points are joint anchors, or the part's far end where the plan gives
    only a centre (a part's joint sits at its near end, so the far end is twice the centre minus the anchor).
    Pelvis, Torso, Head, and Foot use segment_map; limbs use chain-composed minimal-rotation swing maps."""
    h = lambda bone: joint[bone + "____head"]
    t = lambda bone: joint[bone + "____tail"]
    x_axis = np.array([1.0, 0.0, 0.0])
    rows = {}

    def far(label, side, anchor_label, anchor_side=None):
        return 2.0 * plan.center(label, side) - plan.anchor(anchor_label, anchor_side or side)

    hips = (plan.anchor("Hip", "Left") + plan.anchor("Hip", "Right")) / 2.0
    crown = 2.0 * plan.center("Head", "Center") - plan.anchor("Neck", "Center")  # the plan's head rests on its neck joint
    spine_seam = h("spine03") + 0.28 * (t("spine03") - h("spine03"))  # MakeHuman's Pelvis/Torso 50/50 weight contour sits ~2.9 cm above spine03 head

    p_pelvis, q_pelvis = (h("upperleg01.L") + h("upperleg01.R")) / 2.0, spine_seam
    p2_pelvis, q2_pelvis = hips, plan.anchor("Spine", "Center")
    r_pelvis = frame(q2_pelvis - p2_pelvis, x_axis) @ frame(unit(q_pelvis - p_pelvis), x_axis).T
    rows[plan.index[("Pelvis", "Center")]] = (
        ["root", "pelvis.L", "pelvis.R", "spine05", "spine04"],
        affine_with_rot(p_pelvis, q_pelvis, p2_pelvis, q2_pelvis, r_pelvis))

    p_torso, q_torso = spine_seam, h("neck02")
    p2_torso, q2_torso = plan.anchor("Spine", "Center"), plan.anchor("Neck", "Center")
    r_torso = frame(q2_torso - p2_torso, x_axis) @ frame(unit(q_torso - p_torso), x_axis).T
    rows[plan.index[("Torso", "Center")]] = (
        ["spine03", "spine02", "spine01", "neck01", "clavicle.L", "clavicle.R", "breast.L", "breast.R"],
        affine_with_rot(p_torso, q_torso, p2_torso, q2_torso, r_torso))

    rows[plan.index[("Head", "Center")]] = (
        None,  # every bone not listed by another part: the neck's upper bones, the skull, jaw, face and tongue
        segment_map(h("neck02"), np.array([t("head")[0], joint["__crown"][1], t("head")[2]]), x_axis,
                    plan.anchor("Neck", "Center"), crown, x_axis))

    def chain(r_prev, p, q, p2, q2):
        r = swing_rot(r_prev @ (q - p), q2 - p2) @ r_prev
        return r, affine_with_rot(p, q, p2, q2, r)

    for side, sx in (("Left", ".L"), ("Right", ".R")):
        hand = lambda bone: bone + sx
        r_upper, m_upper = chain(r_torso, h(hand("upperarm01")), h(hand("lowerarm01")),
                                 plan.anchor("Shoulder", side), plan.anchor("Elbow", side))
        rows[plan.index[("UpperArm", side)]] = ([hand("shoulder01"), hand("upperarm01"), hand("upperarm02")], m_upper)

        r_lower, m_lower = chain(r_upper, h(hand("lowerarm01")), h(hand("wrist")),
                                 plan.anchor("Elbow", side), plan.anchor("Wrist", side))
        rows[plan.index[("LowerArm", side)]] = ([hand("lowerarm01"), hand("lowerarm02")], m_lower)

        r_palm, m_palm = chain(r_lower, h(hand("wrist")), h("finger3-1" + sx),
                               plan.anchor("Wrist", side), far("Palm", side, "Wrist"))
        rows[plan.index[("Palm", side)]] = ([hand("wrist")] + [f"metacarpal{i}{sx}" for i in range(1, 5)], m_palm)

        _, m_thumb = chain(r_palm, h("finger1-1" + sx), t("finger1-3" + sx),
                           plan.anchor("Thumb", side), far("Thumb", side, "Thumb"))
        rows[plan.index[("Thumb", side)]] = ([f"finger1-{i}{sx}" for i in (1, 2, 3)], m_thumb)

        _, m_fingers = chain(r_palm, h("finger3-1" + sx), t("finger3-3" + sx),
                             plan.anchor("Fingers", side), far("Fingers", side, "Fingers"))
        rows[plan.index[("Fingers", side)]] = ([f"finger{n}-{i}{sx}" for n in (2, 3, 4, 5) for i in (1, 2, 3)], m_fingers)

        r_thigh, m_thigh = chain(r_pelvis, h(hand("upperleg01")), h(hand("lowerleg01")),
                                 plan.anchor("Hip", side), plan.anchor("Knee", side))
        rows[plan.index[("Thigh", side)]] = ([hand("upperleg01"), hand("upperleg02")], m_thigh)

        _, m_shin = chain(r_thigh, h(hand("lowerleg01")), t(hand("lowerleg02")),
                          plan.anchor("Knee", side), plan.anchor("Ankle", side))
        rows[plan.index[("Shin", side)]] = ([hand("lowerleg01"), hand("lowerleg02")], m_shin)

        toes = [f"toe{n}-{i}{sx}" for n in range(1, 6) for i in (1, 2, 3) if not (n == 1 and i == 3)]
        rows[plan.index[("Foot", side)]] = (
            [hand("foot")] + toes,
            segment_map(h(hand("foot")), t(hand("foot")), x_axis,
                        plan.anchor("Ankle", side), plan.anchor("Ankle", side) + t(hand("foot")) - h(hand("foot")), x_axis,
                        keep_length=True))  # the foot keeps MakeHuman's sole pitch and length
    return rows


def fit(plan, mh_v, mh_faces, skeleton, mh_weights):
    """Step 2 and 3a: the body-group mesh in MakeHuman's scaled unposed A-pose, with per-part weights and creation-pose affine maps.
    Returns unposed positions (n, 3), triangles, part weights (n, 19), skin weights (n, 23), uv index, and skin maps.
    Clavicle.L/R and shoulder01.L/R get dedicated DQS skinning channels that slope smoothly into UpperArm.L/R while
    keeping Torso and UpperArm part ownership and stump cap rings untouched."""
    body = sorted({c[0] for f in mh_faces for c in f})
    remap = {v: i for i, v in enumerate(body)}
    pos = mh_v[body]
    tris, tri_uv = [], []
    for f in mh_faces:  # MakeHuman's quads, split on the first diagonal
        corners = [(remap[c[0]], c[1]) for c in f]
        for k in range(1, len(corners) - 1):
            tris.append([corners[0][0], corners[k][0], corners[k + 1][0]])
            tri_uv.append([corners[0][1], corners[k][1], corners[k + 1][1]])

    joint = {name: mh_v[idx].mean(axis=0) for name, idx in skeleton["joints"].items()}
    ymin, ymax = pos[:, 1].min(), pos[:, 1].max()
    joint["__crown"] = np.array([0.0, ymax, 0.0])
    crown_plan = 2.0 * plan.center("Head", "Center") - plan.anchor("Neck", "Center")
    scale = crown_plan[1] / (ymax - ymin)
    shift = np.array([0.0, ymin, 0.0])
    pos = (pos - shift) * scale
    joint = {k: (v - shift) * scale for k, v in joint.items()}

    rows = part_table(plan, joint)
    owner = {}
    for part, row in rows.items():
        for bone in row[0] or []:
            if bone in owner:
                fail(f"bone {bone} is claimed by two parts")
            owner[bone] = part
    head = plan.index[("Head", "Center")]
    nparts = len(plan.parts)
    shoulder_bones = ["clavicle.L", "clavicle.R", "shoulder01.L", "shoulder01.R"]
    extra_idx = {bn: nparts + i for i, bn in enumerate(shoulder_bones)}
    w = np.zeros((len(pos), nparts))
    w_skin = np.zeros((len(pos), nparts + len(shoulder_bones)))
    for bone, entries in mh_weights.items():
        part = owner.get(bone, head)
        sidx = extra_idx.get(bone, part)
        for v, x in entries:
            if v in remap:
                w[remap[v], part] += x
                w_skin[remap[v], sidx] += x
    total = w.sum(axis=1)
    if total.min() <= 0.0:
        fail("a body vertex has no skin weight")
    w /= total[:, None]
    w_skin /= w_skin.sum(axis=1, keepdims=True)

    skin_maps = {part: row[1] for part, row in rows.items()}
    h = lambda bone: joint[bone + "____head"]
    t = lambda bone: joint[bone + "____tail"]
    a_torso, t_torso = skin_maps[plan.index[("Torso", "Center")]]
    u_t, _, vt_t = np.linalg.svd(a_torso)
    r_torso = u_t @ vt_t
    if np.linalg.det(r_torso) < 0:
        u_t[:, -1] *= -1
        r_torso = u_t @ vt_t
    for side, sx in (("Left", ".L"), ("Right", ".R")):
        p_ua, q_ua = h("upperarm01" + sx), h("lowerarm01" + sx)
        p2_ua = plan.anchor("Shoulder", side) + np.array([0.0, -SHOULDER_CENTER_DROP, 0.0])
        q2_ua = plan.anchor("Elbow", side)
        r_ua = swing_rot(r_torso @ (q_ua - p_ua), q2_ua - p2_ua) @ r_torso
        skin_maps[plan.index[("UpperArm", side)]] = affine_with_rot(p_ua, q_ua, p2_ua, q2_ua, r_ua)

        p_cl, q_cl = h("clavicle" + sx), t("clavicle" + sx)
        p2_cl = a_torso @ p_cl + t_torso
        r_cl = slerp_rot(r_torso, r_ua, CLAVICLE_BLEND)
        s_cl = np.linalg.norm(a_torso @ (q_cl - p_cl)) / np.linalg.norm(q_cl - p_cl)
        d_cl = unit(q_cl - p_cl)
        a_cl = r_cl @ (np.eye(3) + (s_cl - 1.0) * np.outer(d_cl, d_cl))
        t_cl = p2_cl - a_cl @ p_cl
        skin_maps[extra_idx["clavicle" + sx]] = (a_cl, t_cl)

        p_sh = h("shoulder01" + sx)
        p2_sh = a_cl @ p_sh + t_cl
        skin_maps[extra_idx["shoulder01" + sx]] = (r_cl, p2_sh - r_cl @ p_sh)

    return pos, np.array(tris), w, w_skin, tri_uv, skin_maps, extra_idx


# ---------------------------------------------------------------- decimation

def knn_weights(src_pos, src_w, dst_pos, k=6):
    """k-nearest inverse-distance weighted part-weight transfer from unposed source vertices to decimated vertices."""
    out = np.empty((len(dst_pos), src_w.shape[1]), dtype=np.float64)
    for i, p in enumerate(dst_pos):
        d2 = ((src_pos - p) ** 2).sum(axis=1)
        idx = np.argpartition(d2, k)[:k]
        inv_d = 1.0 / np.maximum(np.sqrt(d2[idx]), 1e-6)
        weights = (inv_d[:, None] * src_w[idx]).sum(axis=0)
        out[i] = weights / weights.sum()
    return out


def decimate(plan, pos, tris, w, w_skin, uv, target):
    """Blender pre-remesh hand/foot shaping, voxel remesh (0.007 m), largest component, SMOOTH (0.5 x 4), symmetric Collapse
    decimate (weighted to preserve forearm/shin/hand cross-sections) to about `target` vertices, beautify_fill (ANGLE),
    and normal recalculation on the unposed body; each surviving vertex takes k=6 inverse-distance part/skin weights and
    nearest-vertex UV. Returns the Blender version used."""
    finger_mask = (w[:, plan.index[("Fingers", "Left")]] > 0.35) | (w[:, plan.index[("Fingers", "Right")]] > 0.35)
    thumb_mask = (w[:, plan.index[("Thumb", "Left")]] > 0.45) | (w[:, plan.index[("Thumb", "Right")]] > 0.45)
    toe_mask = (((w[:, plan.index[("Foot", "Left")]] > 0.5) | (w[:, plan.index[("Foot", "Right")]] > 0.5))
                & (pos[:, 2] > 0.075) & (pos[:, 1] < 0.055))
    limb_w = (w[:, plan.index[("LowerArm", "Left")]] + w[:, plan.index[("LowerArm", "Right")]]
              + w[:, plan.index[("Shin", "Left")]] + w[:, plan.index[("Shin", "Right")]])
    hand_w = (w[:, plan.index[("Thumb", "Left")]] + w[:, plan.index[("Thumb", "Right")]]
              + w[:, plan.index[("Fingers", "Left")]] + w[:, plan.index[("Fingers", "Right")]])
    protect_mask = np.clip(limb_w + 0.5 * hand_w, 0.0, 1.0)
    with tempfile.TemporaryDirectory() as tmp:
        tmp = Path(tmp)
        np.save(tmp / "pos.npy", pos)
        np.save(tmp / "tris.npy", tris)
        np.save(tmp / "finger_mask.npy", finger_mask)
        np.save(tmp / "thumb_mask.npy", thumb_mask)
        np.save(tmp / "toe_mask.npy", toe_mask)
        np.save(tmp / "protect_mask.npy", protect_mask)
        env = dict(os.environ)
        for name in ("CONFIG", "EXTENSIONS", "SCRIPTS"):  # Blender never reads or writes the operator's user folders
            (tmp / name).mkdir()
            env[f"BLENDER_USER_{name}"] = str(tmp / name)
        run = subprocess.run([os.environ.get("BLENDER", BLENDER_DEFAULT), "--background", "--factory-startup", "--python", str(HERE / "decimate_blender.py"), "--", str(tmp), str(target)],
                             env=env, capture_output=True, text=True)
        line = next((l for l in run.stdout.splitlines() if l.startswith("BLENDER ")), None)
        if run.returncode or line is None:
            fail("Blender did not decimate:\n" + run.stdout[-800:] + run.stderr[-800:])
        version = line.split()[1]
        out_pos, out_tris = np.load(tmp / "out_pos.npy"), np.load(tmp / "out_tris.npy")
    nearest = np.array([int(np.argmin(((pos - p) ** 2).sum(axis=1))) for p in out_pos])
    return out_pos, out_tris, knn_weights(pos, w, out_pos, k=6), knn_weights(pos, w_skin, out_pos, k=6), uv[nearest], version


# ---------------------------------------------------------------- partition

def partition(pos, tris, w):
    """Step 5. Returns per-part (vertex ids, triangles) and the per-vertex joint weights."""
    nparts = w.shape[1]
    face_part = np.array([int(np.argmax(w[t].sum(axis=0))) for t in tris])
    for _ in range(RING_PASSES):  # a joint ring joins two parts: where three meet, the faces of the part with the least weight there go to the other two
        touching = [dict() for _ in range(len(pos))]
        for f, t in enumerate(tris):
            for v in t:
                touching[v].setdefault(int(face_part[f]), []).append(f)
        moved = False
        for v, parts in enumerate(touching):
            if len(parts) < 3:
                continue
            keep = sorted(parts, key=lambda p: (-w[v, p], p))[:2]
            for p, faces in parts.items():
                if p in keep:
                    continue
                for f in faces:
                    face_part[f] = max(keep, key=lambda q: (w[tris[f]][:, q].sum(), -q))
                    moved = True
        if not moved:
            break
    touching = [set() for _ in range(len(pos))]
    for f, t in enumerate(tris):
        for v in t:
            touching[v].add(int(face_part[f]))
    joints = np.zeros((len(pos), 2), dtype=np.int64)
    weights = np.zeros((len(pos), 2))
    for v, parts in enumerate(touching):
        if len(parts) == 1:
            joints[v, 0] = next(iter(parts))
            weights[v, 0] = 1.0
        else:
            two = sorted(parts, key=lambda p: (-w[v, p], p))[:2]
            joints[v] = two
            weights[v] = RING
    normals = np.zeros_like(pos)
    for t in tris:
        nrm = np.cross(pos[t[1]] - pos[t[0]], pos[t[2]] - pos[t[0]])  # area-weighted
        for v in t:
            normals[v] += nrm
    length = np.linalg.norm(normals, axis=1)
    normals /= np.where(length > 0, length, 1.0)[:, None]
    per_part = []
    for p in range(nparts):
        faces = tris[face_part == p]
        ids = sorted({int(v) for t in faces for v in t})
        per_part.append((ids, faces))
    return per_part, joints, weights, normals


def smooth_shoulder_weights(plan, per_part, joints, weights, w_skin, extra_idx, min_blend=0.02):
    """Extends the Torso <-> UpperArm runtime skinning transition across the deltoid/pectoral shoulder region using
    smoothed MakeHuman skin weights (with clavicle and shoulder01 on the Torso side of the glenohumeral pivot),
    keeping per-part face ownership and closed joint-ring pairs intact."""
    torso_i = plan.index[("Torso", "Center")]
    touching = [set() for _ in range(len(weights))]
    for p, (_, faces) in enumerate(per_part):
        for f in faces:
            for v in f:
                touching[int(v)].add(p)
    for side, sx in (("Left", ".L"), ("Right", ".R")):
        ua_i = plan.index[("UpperArm", side)]
        cl_i = extra_idx["clavicle" + sx]
        sh_i = extra_idx["shoulder01" + sx]
        for v in range(len(weights)):
            if not (touching[v] <= {torso_i, ua_i}):
                continue
            t_eff = float(w_skin[v, torso_i] + w_skin[v, cl_i] + w_skin[v, sh_i])
            ua_eff = float(w_skin[v, ua_i])
            tot = t_eff + ua_eff
            if tot <= 1e-8:
                continue
            t_w, ua_w = t_eff / tot, ua_eff / tot
            if touching[v] == {torso_i, ua_i} or min(t_w, ua_w) >= min_blend:
                if t_w >= ua_w:
                    joints[v] = [torso_i, ua_i]
                    weights[v] = [t_w, ua_w]
                else:
                    joints[v] = [ua_i, torso_i]
                    weights[v] = [ua_w, t_w]


def verify_topology(plan, pos, tris, per_part, joints, weights):
    """Asserts a closed manifold genus-0 surface (V - E + F == 2) with zero cross-limb joint rings."""
    edges = Counter()
    adj = [[] for _ in range(len(pos))]
    for a, b, c in tris:
        ia, ib, ic = int(a), int(b), int(c)
        for u, v in ((ia, ib), (ib, ic), (ic, ia)):
            edges[(min(u, v), max(u, v))] += 1
            adj[u].append(v)
            adj[v].append(u)
    non_manifold = sum(1 for count in edges.values() if count != 2)
    if non_manifold:
        fail(f"decimated mesh has {non_manifold} non-manifold edges")

    visited = set()
    components = 0
    for start in range(len(pos)):
        if start in visited:
            continue
        components += 1
        queue = deque([start])
        visited.add(start)
        while queue:
            cur = queue.popleft()
            for nxt in adj[cur]:
                if nxt not in visited:
                    visited.add(nxt)
                    queue.append(nxt)
    if components != 1:
        fail(f"decimated mesh has {components} connected components, expected 1")

    euler = len(pos) - len(edges) + len(tris)
    if euler != 2:
        fail(f"decimated mesh is not genus-0: V({len(pos)}) - E({len(edges)}) + F({len(tris)}) = {euler} != 2")

    touching = [set() for _ in range(len(pos))]
    for p, (_, faces) in enumerate(per_part):
        for f in faces:
            for v in f:
                touching[int(v)].add(p)
    for v, parts in enumerate(touching):
        if len(parts) > 2:
            names = ", ".join(plan.name(p) for p in sorted(parts))
            fail(f"vertex {v} touches {len(parts)} parts ({names}); expected at most 2")

    for v in range(len(pos)):
        if weights[v, 1] > 0.0:
            p0, p1 = int(joints[v, 0]), int(joints[v, 1])
            if p0 == p1 or (plan.parent.get(p0) != p1 and plan.parent.get(p1) != p0):
                fail(f"cross-limb joint ring at vertex {v} between {plan.name(p0)} and {plan.name(p1)}")

    p0, p1, p2 = pos[tris[:, 0]], pos[tris[:, 1]], pos[tris[:, 2]]
    e0, e1, e2 = p1 - p0, p2 - p1, p0 - p2
    u0 = e0 / np.maximum(np.linalg.norm(e0, axis=1, keepdims=True), 1e-12)
    u1 = e1 / np.maximum(np.linalg.norm(e1, axis=1, keepdims=True), 1e-12)
    u2 = e2 / np.maximum(np.linalg.norm(e2, axis=1, keepdims=True), 1e-12)
    angles = np.degrees(np.arccos(np.clip(np.column_stack([
        np.einsum("ij,ij->i", u0, -u2),
        np.einsum("ij,ij->i", u1, -u0),
        np.einsum("ij,ij->i", u2, -u1),
    ]), -1.0, 1.0)))
    min_angle = float(angles.min())
    needles = int((angles.min(axis=1) < 5.0).sum())
    if needles:
        fail(f"decimated mesh has {needles} needle triangles with min angle < 5.0 deg (worst {min_angle:.2f} deg)")

    mirrored = pos.copy()
    mirrored[:, 0] = -mirrored[:, 0]
    mirror_gap_mm = float(np.sqrt(((mirrored[:, None, :] - pos[None, :, :]) ** 2).sum(axis=2)).min(axis=1).max() * 1000.0)
    emitted_verts = sum(len(ids) for ids, _ in per_part)
    part_summary = ", ".join(f"{plan.name(p)}:{len(ids)}v/{len(faces)}t" for p, (ids, faces) in enumerate(per_part))
    print(f"topology: {len(pos)} welded verts ({emitted_verts} emitted), {len(tris)} tris, min_angle={min_angle:.2f} deg, mirror_gap={mirror_gap_mm:.1f} mm")
    print(f"parts: {part_summary}")


# ---------------------------------------------------------------- glTF

def quat_mul(a, b):
    x1, y1, z1, w1 = a
    x2, y2, z2, w2 = b
    return (w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2, w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2,
            w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2, w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2)


def quat_conj(q):
    return (-q[0], -q[1], -q[2], q[3])


def quat_rotate(q, v):
    x, y, z, w = q
    u = np.array([x, y, z])
    return v + 2.0 * np.cross(u, np.cross(u, v) + w * v)


def quat_matrix(q):
    x, y, z, w = q
    return np.array([[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
                     [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
                     [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])


def write_glb(plan, per_part, joints, weights, normals, pos, uv, provenance):
    blob = bytearray()
    views, accessors = [], []

    def add(array, ctype, ctype_name, target=None, bounds=False):
        while len(blob) % 4:
            blob.append(0)
        data = np.ascontiguousarray(array).tobytes()
        views.append({"buffer": 0, "byteOffset": len(blob), "byteLength": len(data), **({"target": target} if target else {})})
        blob.extend(data)
        acc = {"bufferView": len(views) - 1, "componentType": ctype, "count": len(array), "type": ctype_name}
        if bounds:
            acc["min"] = [float(x) for x in array.min(axis=0)]
            acc["max"] = [float(x) for x in array.max(axis=0)]
        accessors.append(acc)
        return len(accessors) - 1

    FLOAT, USHORT, UINT = 5126, 5123, 5125
    primitives = []
    for p, (ids, faces) in enumerate(per_part):
        if not ids:
            fail(f"part {plan.name(p)} owns no vertices")
        local = {v: i for i, v in enumerate(ids)}
        j4 = np.zeros((len(ids), 4), dtype=np.uint16)
        w4 = np.zeros((len(ids), 4), dtype=np.float32)
        j4[:, :2] = joints[ids]
        w4[:, :2] = weights[ids]
        # a vertex with a single part has weight 0 in slot 1: its joint slot stays 0 with weight 0
        idx = np.array([[local[v] for v in t] for t in faces], dtype=np.uint32).reshape(-1)
        primitives.append({"attributes": {
            "POSITION": add(pos[ids].astype(np.float32), FLOAT, "VEC3", 34962, bounds=True),
            "NORMAL": add(normals[ids].astype(np.float32), FLOAT, "VEC3", 34962),
            "TEXCOORD_0": add(uv[ids].astype(np.float32), FLOAT, "VEC2", 34962),
            "JOINTS_0": add(j4, USHORT, "VEC4", 34962),
            "WEIGHTS_0": add(w4, FLOAT, "VEC4", 34962)},
            "indices": add(idx, UINT, "SCALAR", 34963), "mode": 4})

    # joint nodes: the plan's part tree, each node at its creation frame (local = parent^-1 * world)
    world_q = [tuple(p["rotation"]) for p in plan.parts]
    world_t = [np.array(p["position"]) for p in plan.parts]
    nodes, children = [], {}
    for p in range(len(plan.parts)):
        if p in plan.parent:
            parent = plan.parent[p]
            q = quat_mul(quat_conj(world_q[parent]), world_q[p])
            t = quat_rotate(quat_conj(world_q[parent]), world_t[p] - world_t[parent])
            children.setdefault(parent, []).append(p)
        else:
            q, t = world_q[p], world_t[p]
        nodes.append({"name": plan.name(p), "translation": [float(x) for x in np.float32(t)], "rotation": [float(x) for x in np.float32(q)]})
    for parent, kids in children.items():
        nodes[parent]["children"] = kids
    roots = [p for p in range(len(plan.parts)) if p not in plan.parent]
    inverse = np.zeros((len(plan.parts), 4, 4), dtype=np.float32)
    for p in range(len(plan.parts)):
        r = quat_matrix(world_q[p]).T  # inverse rotation
        m = np.eye(4)
        m[:3, :3] = r
        m[:3, 3] = -r @ world_t[p]
        inverse[p] = m.T  # glTF matrices are column-major
    ibm = add(inverse, FLOAT, "MAT4")
    nodes.append({"name": "Fella", "mesh": 0, "skin": 0})
    gltf = {
        "asset": {"version": "2.0", "generator": "tools/FellaMesh/build_fella_mesh.py", "extras": provenance},
        "scene": 0, "scenes": [{"nodes": roots + [len(nodes) - 1]}], "nodes": nodes,
        "meshes": [{"name": "Fella", "primitives": primitives}],
        "skins": [{"name": "Plan", "joints": list(range(len(plan.parts))), "inverseBindMatrices": ibm, "skeleton": roots[0]}],
        "buffers": [{"byteLength": len(blob)}], "bufferViews": views, "accessors": accessors,
    }
    js = json.dumps(gltf, sort_keys=True, separators=(",", ":")).encode()
    js += b" " * (-len(js) % 4)
    while len(blob) % 4:
        blob.append(0)
    total = 12 + 8 + len(js) + 8 + len(blob)
    return b"glTF" + struct.pack("<II", 2, total) + struct.pack("<I4s", len(js), b"JSON") + js + struct.pack("<I4s", len(blob), b"BIN\0") + bytes(blob)


# ---------------------------------------------------------------- main

def mat_to_quat(r):
    """Rotation matrix in SO(3) to unit quaternion (x, y, z, w)."""
    tr = r[0, 0] + r[1, 1] + r[2, 2]
    if tr > 0.0:
        s = np.sqrt(tr + 1.0) * 2.0
        w = 0.25 * s
        x = (r[2, 1] - r[1, 2]) / s
        y = (r[0, 2] - r[2, 0]) / s
        z = (r[1, 0] - r[0, 1]) / s
    elif r[0, 0] > r[1, 1] and r[0, 0] > r[2, 2]:
        s = np.sqrt(1.0 + r[0, 0] - r[1, 1] - r[2, 2]) * 2.0
        w = (r[2, 1] - r[1, 2]) / s
        x = 0.25 * s
        y = (r[0, 1] + r[1, 0]) / s
        z = (r[0, 2] + r[2, 0]) / s
    elif r[1, 1] > r[2, 2]:
        s = np.sqrt(1.0 + r[1, 1] - r[0, 0] - r[2, 2]) * 2.0
        w = (r[0, 2] - r[2, 0]) / s
        x = (r[0, 1] + r[1, 0]) / s
        y = 0.25 * s
        z = (r[1, 2] + r[2, 1]) / s
    else:
        s = np.sqrt(1.0 + r[2, 2] - r[0, 0] - r[1, 1]) * 2.0
        w = (r[1, 0] - r[0, 1]) / s
        x = (r[0, 2] + r[2, 0]) / s
        y = (r[1, 2] + r[2, 1]) / s
        z = 0.25 * s
    q = np.array([x, y, z, w], dtype=np.float64)
    return q / np.linalg.norm(q)


def smooth_weights(tris, w, passes=2, alpha=0.35):
    """Laplacian weight smoothing over decimated mesh connectivity, renormalized per vertex."""
    nbrs = [set() for _ in range(len(w))]
    for a, b, c in tris:
        ia, ib, ic = int(a), int(b), int(c)
        nbrs[ia].update((ib, ic))
        nbrs[ib].update((ia, ic))
        nbrs[ic].update((ia, ib))
    out = w.copy()
    for _ in range(passes):
        nxt = out.copy()
        for v, ns in enumerate(nbrs):
            if ns:
                nxt[v] = (1.0 - alpha) * out[v] + alpha * out[list(ns)].mean(axis=0)
        out = nxt / nxt.sum(axis=1, keepdims=True)
    return out


def dual_quaternion_skin(pos, w, maps):
    """Volume-preserving Dual-Quaternion Skinning (DQS) using polar R + residual affine translation dp = (a @ p + t) - R @ p."""
    n, p_count = len(pos), w.shape[1]
    q_r = np.zeros((p_count, 4), dtype=np.float64)
    q_d = np.zeros((n, p_count, 4), dtype=np.float64)
    for part, (a, t) in maps.items():
        u, _, vt = np.linalg.svd(a)
        r = u @ vt
        if np.linalg.det(r) < 0:
            u[:, -1] *= -1
            r = u @ vt
        q = mat_to_quat(r)
        q_r[part] = q
        dp = (pos @ a.T + t) - (pos @ r.T)
        vr, wr = q[:3], q[3]
        q_d[:, part, :3] = 0.5 * (wr * dp + np.cross(dp, vr))
        q_d[:, part, 3] = -0.5 * (dp @ vr)
    ref = np.argmax(w, axis=1)
    signs = np.where(np.einsum("ij,pj->ip", q_r[ref], q_r) < 0.0, -1.0, 1.0)
    sw = signs * w
    br = sw @ q_r
    bd = np.einsum("ip,ipj->ij", sw, q_d)
    norm = np.linalg.norm(br, axis=1, keepdims=True)
    qr_b, qd_b = br / norm, bd / norm
    v_r, w_r = qr_b[:, :3], qr_b[:, 3:4]
    v_d, w_d = qd_b[:, :3], qd_b[:, 3:4]
    t_eff = 2.0 * (w_r * v_d - w_d * v_r + np.cross(v_r, v_d))
    return pos + 2.0 * np.cross(v_r, np.cross(v_r, pos) + w_r * pos) + t_eff


def build(args):
    for name, value in MACROS.items():
        if getattr(args, name) != value:
            fail(f"--{name} {getattr(args, name)}: only MakeHuman's neutral macro values ({name} {value}) are pinned; "
                 "other bodies wait for follow-up fella-body-variety, which pins the macrodetails targets")
    mh_v, mh_vt, faces, skeleton, mh_weights = load_pinned()
    plan = Plan(load_plan(args.plan))
    pos, tris, w, w_skin, tri_uv, skin_maps, extra_idx = fit(plan, mh_v, faces, skeleton, mh_weights)
    uv = np.zeros((len(pos), 2))
    for t, tu in zip(tris, tri_uv):  # a vertex takes the UV of the first corner that names it (seams keep one island's)
        for v, c in zip(t, tu):
            if not uv[v].any():
                uv[v] = mh_vt[c]
    pos, tris, w, w_skin, uv, blender = decimate(plan, pos, tris, w, w_skin, uv, TARGET_VERTICES)
    w = smooth_weights(tris, w, passes=2, alpha=0.35)
    w_skin = smooth_weights(tris, w_skin, passes=2, alpha=0.35)
    pos = dual_quaternion_skin(pos, w_skin, skin_maps)
    per_part, joints, weights, normals = partition(pos, tris, w)
    smooth_shoulder_weights(plan, per_part, joints, weights, w_skin, extra_idx)
    verify_topology(plan, pos, tris, per_part, joints, weights)
    provenance = {"source": "makehumancommunity/makehuman", "commit": MAKEHUMAN_COMMIT, "license": "CC0 1.0",
                  "inputs": {k: v[1] for k, v in PINS.items()}, "macros": MACROS, "blender": blender}
    return write_glb(plan, per_part, joints, weights, normals, pos, uv, provenance), len(pos), blender


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--out", default=str(ROOT / "client" / "fella" / "fella_skin.glb"))
    ap.add_argument("--check", action="store_true", help="rebuild and compare bytes with the checked-in glb")
    ap.add_argument("--plan", help="a plan JSON file instead of running `baddaysim plan`")
    for name, value in MACROS.items():
        ap.add_argument(f"--{name}", type=float, default=value)
    args = ap.parse_args()
    data, vertices, blender = build(args)
    out = Path(args.out)
    if args.check:
        if blender != BLENDER_VERSION:
            fail(f"--check is only defined on Blender {BLENDER_VERSION}, the version the checked-in glb was built with; this run used Blender {blender}, so the bytes are not comparable (set BLENDER to a {BLENDER_VERSION} executable)")
        if not out.exists() or out.read_bytes() != data:
            fail(f"{out} differs from a rebuild")
        print(f"fella_skin.glb is the byte-identical rebuild ({len(data)} bytes, {vertices} decimated vertices)")
        return
    if blender != BLENDER_VERSION:
        print(f"warning: built with Blender {blender}, not the pinned {BLENDER_VERSION}: update BLENDER_VERSION and the input README, or --check will refuse", file=sys.stderr)
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_bytes(data)
    print(f"wrote {out} ({len(data)} bytes, {vertices} decimated vertices)")


if __name__ == "__main__":
    main()
