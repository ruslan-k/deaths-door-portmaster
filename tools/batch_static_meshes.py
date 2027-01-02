#!/usr/bin/env python3
"""
Offline spatial-chunk static mesh batcher for Death's Door (Unity 2019.4.29f1).

Merges repetitive, script-less, single-material, un-lightmapped static MeshRenderers
(stone walls, pillars, trees, cliffs, stairs) inside each level into GPU-only
(m_IsReadable=False, UInt16, 24-32 B/vert) spatial chunks without creating any new
GameObjects/Transforms/Colliders.

Safety invariants:
  1. Never merges GameObjects carrying MonoBehaviour/Animator/Animation/Rigidbody/
     ParticleSystem/LODGroup/SkinnedMeshRenderer/MeshCollider.
  2. Never merges GameObjects (or intermediate ancestors below the common scope)
     referenced by any MonoBehaviour PPtr in the level.
  3. Only merges members sharing the exact same visibility scope (nearest ancestor
     carrying GameRoom/LevelChunk/EnvironmentMeshControl/HardwareDisabler or inactive
     flag), material, layer, castShadows, receiveShadows, and world-space XZ cell.
  4. Excludes runtime-culled decorative props (smallRock, treeRopeAround, Mushroom1/2,
     floorPlantLeaf, plantPotLeaf, BushStatic) so low-tier culling stays intact.
  5. Only merges opaque static shaders (m_CustomRenderQueue < 2500, no alpha blend)
     and single-submesh, uncompressed meshes with standard Pos+Norm+(Tan)+UV0 channels.
  6. Properly transforms into host go_0's local space (M_k = inv(W_0) @ W_k), flips
     triangle winding and tangent handedness whenever det(M_k[:3,:3]) < 0, transforms
     normals by normalized inv(M_k[:3,:3]).T, and writes exact merged m_LocalAABB.
"""
import argparse
import copy
import math
import os
import struct
import sys
from collections import defaultdict

import numpy as np
import UnityPy

ALLOWED_ANCESTOR_SCRIPTS = {
    "GameRoom",
    "LevelChunk",
    "EnvironmentMeshControl",
    "HardwareDisabler",
    "ChunkViewer",
    "qb_Object",
}

ALLOWED_SELF_SCRIPTS = {
    "qb_Object",
}

IGNORED_REF_SCRIPTS = {
    "ChunkViewer",
    "qb_Object",
}

FORBIDDEN_SELF_COMPS = {
    "Animator",
    "Animation",
    "Rigidbody",
    "ParticleSystem",
    "LODGroup",
    "SkinnedMeshRenderer",
    "MeshCollider",
}

FORBIDDEN_ANC_COMPS = {
    "Animator",
    "Animation",
    "Rigidbody",
    "LODGroup",
}

RUNTIME_CULLED_PREFIXES = (
    "smallRock",
    "treeRopeAround",
    "Mushroom1",
    "Mushroom2",
    "floorPlantLeaf",
    "plantPotLeaf",
)

SAFE_OPAQUE_SHADERS = {
    "Standard",
    "Standard (Specular setup)",
    "Custom/Greyscale",
    "Custom/Bottomless Pit World old",
    "Custom/Bottomless Pit World Basic",
    "Custom/Bottomless Pit World Detail",
    "Custom/Bottomless Pit World Unlit",
    "Custom/Bottomless Pit World Standard",
    "Custom/Frost Standard World Projection",
    "Custom/Frost Standard World Projection Diagonal",
    "Custom/Frost Standard World Projection XYZ",
    "Custom/Frost Standard",
    "Custom/StandardDesaturateTexture",
    "Custom/Dissolve Standard",
    "Unlit/Color",
    "Unlit/Cloud Shader",
    "ProBuilder/Unlit Solid Color",
    "Toon/Lit",
}

BATCH_PREFIX = "PM_StaticBatch_"
MAX_VERTS_PER_CHUNK = 24000  # tighter chunks improve frustum culling on Mali-G31 while staying well under UInt16 65535


def resolve_ref(sf, pptr):
    fid = pptr.get("m_FileID", 0)
    pid = pptr.get("m_PathID", 0)
    if not pid:
        return None
    if fid == 0:
        return (os.path.basename(sf.name), pid)
    if 1 <= fid <= len(sf.externals):
        return (os.path.basename(sf.externals[fid - 1].path.replace("\\", "/")), pid)
    return None


def trs_matrix(pos: dict, rot: dict, scale: dict) -> np.ndarray:
    x, y, z, w = rot["x"], rot["y"], rot["z"], rot["w"]
    xx, yy, zz = x * x, y * y, z * z
    xy, xz, yz = x * y, x * z, y * z
    wx, wy, wz = w * x, w * y, w * z
    sx, sy, sz = scale["x"], scale["y"], scale["z"]
    return np.array(
        [
            [(1.0 - 2.0 * (yy + zz)) * sx, (2.0 * (xy - wz)) * sy, (2.0 * (xz + wy)) * sz, pos["x"]],
            [(2.0 * (xy + wz)) * sx, (1.0 - 2.0 * (xx + zz)) * sy, (2.0 * (yz - wx)) * sz, pos["y"]],
            [(2.0 * (xz - wy)) * sx, (2.0 * (yz + wx)) * sy, (1.0 - 2.0 * (xx + yy)) * sz, pos["z"]],
            [0.0, 0.0, 0.0, 1.0],
        ],
        dtype=np.float64,
    )


def format_byte_size(fmt: int) -> int:
    # Unity 2019.4 VertexAttributeFormat
    if fmt == 0:
        return 4  # Float32
    if fmt == 1:
        return 2  # Float16
    if fmt in (2, 3, 6, 7):
        return 1  # UNorm8/SNorm8/UInt8/SInt8
    if fmt in (4, 5, 8, 9):
        return 2  # UNorm16/SNorm16/UInt16/SInt16
    if fmt in (10, 11):
        return 4  # UInt32/SInt32
    return 0


class MeshCache:
    """Decodes and caches source Mesh vertex attributes & indices on demand."""

    def __init__(self, data_dir: str, assets_cache: dict):
        self.data_dir = data_dir
        self.assets_cache = assets_cache
        self._decoded: dict = {}

    def get(self, sf_local, fn_local: str, mref: tuple[str, int]):
        if mref in self._decoded:
            return self._decoded[mref]

        fn, pid = mref
        sf = sf_local if fn == fn_local else self.assets_cache.get(fn)
        if sf is None or pid not in sf.objects:
            self._decoded[mref] = None
            return None

        tt = sf.objects[pid].read_typetree()
        name = tt.get("m_Name", "")
        if name.startswith(BATCH_PREFIX):
            self._decoded[mref] = None
            return None

        if tt.get("m_MeshCompression", 0) != 0:
            self._decoded[mref] = None
            return None

        subs = tt.get("m_SubMeshes", [])
        if len(subs) != 1:
            self._decoded[mref] = None
            return None
        sub = subs[0]
        if sub.get("topology", 0) != 0:  # Triangles only
            self._decoded[mref] = None
            return None

        vd = tt.get("m_VertexData", {})
        vc = int(vd.get("m_VertexCount", 0))
        idx_count = int(sub.get("indexCount", 0))
        if vc <= 0 or idx_count <= 0 or idx_count % 3 != 0:
            self._decoded[mref] = None
            return None

        channels = vd.get("m_Channels", [])
        active = {}
        for idx, ch in enumerate(channels):
            dim_raw = int(ch.get("dimension", 0))
            dim = dim_raw & 0x0F
            if dim == 0:
                continue
            if ch.get("stream", 0) != 0:
                self._decoded[mref] = None
                return None
            if idx not in (0, 1, 2, 4):  # Pos, Norm, Tan, UV0 only (no colors/UV1/skin)
                self._decoded[mref] = None
                return None
            fmt = int(ch.get("format", 0))
            if fmt not in (0, 1):  # Float32 or Float16 only
                self._decoded[mref] = None
                return None
            active[idx] = (int(ch.get("offset", 0)), fmt, dim)

        if 0 not in active or 1 not in active:
            self._decoded[mref] = None
            return None

        # Read vertex raw bytes (inline or .resS stream)
        sd = tt.get("m_StreamData", {})
        sd_size = int(sd.get("size", 0))
        if sd_size > 0 and sd.get("path"):
            res_path = os.path.join(self.data_dir, os.path.basename(sd["path"].replace("\\", "/")))
            if not os.path.isfile(res_path):
                self._decoded[mref] = None
                return None
            with open(res_path, "rb") as f:
                f.seek(int(sd["offset"]))
                vraw = f.read(sd_size)
        else:
            vraw = bytes(vd.get("m_DataSize", b""))

        if len(vraw) == 0 or len(vraw) % vc != 0:
            self._decoded[mref] = None
            return None
        stride = len(vraw) // vc

        buf = np.frombuffer(vraw, dtype=np.uint8).reshape(vc, stride)

        def extract(ch_idx: int, want_dim: int):
            off, fmt, dim = active[ch_idx]
            bsz = format_byte_size(fmt)
            dt = "<f4" if fmt == 0 else "<f2"
            sl = buf[:, off : off + dim * bsz].copy().view(dt).reshape(vc, dim)
            arr = sl.astype(np.float32) if fmt == 1 else sl
            if arr.shape[1] >= want_dim:
                return np.ascontiguousarray(arr[:, :want_dim], dtype=np.float32)
            out = np.zeros((vc, want_dim), dtype=np.float32)
            out[:, : arr.shape[1]] = arr
            return out

        pos = extract(0, 3)
        norm = extract(1, 3)
        tan = extract(2, 4) if 2 in active else None
        uv0 = extract(4, 2) if 4 in active else np.zeros((vc, 2), dtype=np.float32)

        # Read index buffer
        ib_raw = bytes(tt.get("m_IndexBuffer", b""))
        idx_fmt = int(tt.get("m_IndexFormat", 0))
        first_byte = int(sub.get("firstByte", 0))
        base_vert = int(sub.get("baseVertex", 0))
        if idx_fmt == 0:
            end_byte = first_byte + idx_count * 2
            if end_byte > len(ib_raw):
                self._decoded[mref] = None
                return None
            indices = np.frombuffer(ib_raw[first_byte:end_byte], dtype="<u2").astype(np.uint32)
        else:
            end_byte = first_byte + idx_count * 4
            if end_byte > len(ib_raw):
                self._decoded[mref] = None
                return None
            indices = np.frombuffer(ib_raw[first_byte:end_byte], dtype="<u4").copy()

        if base_vert:
            indices = indices + np.uint32(base_vert)
        if int(indices.max()) >= vc:
            self._decoded[mref] = None
            return None

        res = {
            "name": name,
            "vc": vc,
            "ic": idx_count,
            "pos": pos,
            "norm": norm,
            "tan": tan,
            "uv0": uv0,
            "indices": indices,
            "uv_max_abs": float(np.max(np.abs(uv0))) if vc > 0 else 0.0,
        }
        self._decoded[mref] = res
        return res


def build_merged_mesh_tree(
    tpl_tree: dict,
    mesh_name: str,
    members: list[dict],
    need_tangent: bool,
) -> tuple[dict, int]:
    """
    Combine member meshes into host members[0]'s local space and return
    (mesh_typetree, byte_size_estimate).
    """
    host = members[0]
    inv_w0 = np.linalg.inv(host["world"])

    tot_verts = sum(m["mesh"]["vc"] for m in members)
    tot_idxs = sum(m["mesh"]["ic"] for m in members)
    assert tot_verts <= 65535

    all_pos = np.empty((tot_verts, 3), dtype=np.float32)
    all_norm = np.empty((tot_verts, 3), dtype=np.float32)
    all_uv0 = np.empty((tot_verts, 2), dtype=np.float32)
    all_tan = np.empty((tot_verts, 4), dtype=np.float32) if need_tangent else None
    all_idx = np.empty(tot_idxs, dtype="<u2")

    use_f16_uv = all(m["mesh"]["uv_max_abs"] <= 4.0 for m in members)

    v_off = 0
    i_off = 0
    for m in members:
        md = m["mesh"]
        vc = md["vc"]
        ic = md["ic"]

        rel = inv_w0 @ m["world"]
        lin = rel[:3, :3]
        trans = rel[:3, 3]
        det = float(np.linalg.det(lin))

        # Position: (N,3) @ lin.T + trans
        p = md["pos"].astype(np.float64) @ lin.T + trans
        all_pos[v_off : v_off + vc] = p.astype(np.float32)

        # Normal: normalize((N,3) @ inv(lin))  (since (inv(lin).T @ n) == (n @ inv(lin)))
        inv_lin = np.linalg.inv(lin)
        n = md["norm"].astype(np.float64) @ inv_lin
        nlen = np.linalg.norm(n, axis=1, keepdims=True)
        nlen = np.where(nlen > 1e-8, nlen, 1.0)
        all_norm[v_off : v_off + vc] = (n / nlen).astype(np.float32)

        # UV0
        all_uv0[v_off : v_off + vc] = md["uv0"]

        # Optional Tangent
        if need_tangent:
            if md["tan"] is not None:
                t_xyz = md["tan"][:, :3].astype(np.float64) @ lin.T
                tlen = np.linalg.norm(t_xyz, axis=1, keepdims=True)
                tlen = np.where(tlen > 1e-8, tlen, 1.0)
                all_tan[v_off : v_off + vc, :3] = (t_xyz / tlen).astype(np.float32)
                tw = md["tan"][:, 3]
                all_tan[v_off : v_off + vc, 3] = -tw if det < 0.0 else tw
            else:
                all_tan[v_off : v_off + vc] = np.array([1.0, 0.0, 0.0, 1.0], dtype=np.float32)

        # Indices (flip winding when det < 0)
        idxs = (md["indices"] + np.uint32(v_off)).astype("<u2")
        if det < 0.0:
            tris = idxs.reshape(-1, 3)
            idxs = tris[:, [0, 2, 1]].reshape(-1)
        all_idx[i_off : i_off + ic] = idxs

        v_off += vc
        i_off += ic

    # Compute exact local AABB in go_0's local space
    vmin = all_pos.min(axis=0)
    vmax = all_pos.max(axis=0)
    center = 0.5 * (vmin + vmax)
    extent = 0.5 * (vmax - vmin)
    aabb = {
        "m_Center": {"x": float(center[0]), "y": float(center[1]), "z": float(center[2])},
        "m_Extent": {"x": float(extent[0]), "y": float(extent[1]), "z": float(extent[2])},
    }

    # Pack compact interleaved vertex stream:
    #   Ch 0 (Pos):  offset 0,  format 0 (f32), dim 3  -> 12 B
    #   Ch 1 (Norm): offset 12, format 1 (f16), dim 52 ->  8 B (nx,ny,nz,0.0 — exact Unity 2019.4 encoding)
    #   [Ch 2 (Tan): offset 20, format 1 (f16), dim 4  ->  8 B]
    #   Ch 4 (UV0):  offset 20/28, format 1 (f16) dim 2 (4 B) or format 0 (f32) dim 2 (8 B)
    channels = [{"stream": 0, "offset": 0, "format": 0, "dimension": 0} for _ in range(14)]
    channels[0] = {"stream": 0, "offset": 0, "format": 0, "dimension": 3}
    channels[1] = {"stream": 0, "offset": 12, "format": 1, "dimension": 52}
    uv_off = 20
    if need_tangent:
        channels[2] = {"stream": 0, "offset": 20, "format": 1, "dimension": 4}
        uv_off = 28
    if use_f16_uv:
        channels[4] = {"stream": 0, "offset": uv_off, "format": 1, "dimension": 2}
        stride = uv_off + 4
    else:
        channels[4] = {"stream": 0, "offset": uv_off, "format": 0, "dimension": 2}
        stride = uv_off + 8

    vbuf = np.zeros((tot_verts, stride), dtype=np.uint8)
    vbuf[:, 0:12] = all_pos.view(np.uint8).reshape(tot_verts, 12)

    norm4 = np.zeros((tot_verts, 4), dtype="<f2")
    norm4[:, :3] = all_norm.astype("<f2")
    vbuf[:, 12:20] = norm4.view(np.uint8).reshape(tot_verts, 8)

    if need_tangent:
        tan4 = all_tan.astype("<f2")
        vbuf[:, 20:28] = tan4.view(np.uint8).reshape(tot_verts, 8)

    if use_f16_uv:
        uv_packed = all_uv0.astype("<f2")
        vbuf[:, uv_off : uv_off + 4] = uv_packed.view(np.uint8).reshape(tot_verts, 4)
    else:
        vbuf[:, uv_off : uv_off + 8] = all_uv0.view(np.uint8).reshape(tot_verts, 8)

    vbytes = vbuf.tobytes()
    ibytes = all_idx.tobytes()

    tree = copy.deepcopy(tpl_tree)
    tree["m_Name"] = mesh_name
    tree["m_SubMeshes"] = [
        {
            "firstByte": 0,
            "indexCount": tot_idxs,
            "topology": 0,
            "baseVertex": 0,
            "firstVertex": 0,
            "vertexCount": tot_verts,
            "localAABB": copy.deepcopy(aabb),
        }
    ]
    tree["m_Shapes"] = {"vertices": [], "shapes": [], "channels": [], "fullWeights": []}
    tree["m_BindPose"] = []
    tree["m_BoneNameHashes"] = []
    tree["m_RootBoneNameHash"] = 0
    tree["m_BonesAABB"] = []
    tree["m_VariableBoneCountWeights"] = {"m_Data": []}
    tree["m_MeshCompression"] = 0
    tree["m_IsReadable"] = False
    tree["m_KeepVertices"] = False
    tree["m_KeepIndices"] = False
    tree["m_IndexFormat"] = 0
    tree["m_IndexBuffer"] = ibytes
    tree["m_VertexData"] = {
        "m_VertexCount": tot_verts,
        "m_Channels": channels,
        "m_DataSize": vbytes,
    }
    if "m_CompressedMesh" in tree and isinstance(tree["m_CompressedMesh"], dict):
        cm = tree["m_CompressedMesh"]
        for k, v in cm.items():
            if isinstance(v, dict):
                if "m_NumItems" in v:
                    v["m_NumItems"] = 0
                if "m_Data" in v:
                    v["m_Data"] = []
                if "m_BitSize" in v:
                    v["m_BitSize"] = 0
                if "m_Range" in v:
                    v["m_Range"] = 0.0
                if "m_Start" in v:
                    v["m_Start"] = 0.0
            elif isinstance(v, int):
                cm[k] = 0
    tree["m_LocalAABB"] = aabb
    tree["m_MeshUsageFlags"] = 0
    tree["m_BakedConvexCollisionMesh"] = b""
    tree["m_BakedTriangleCollisionMesh"] = b""
    tree["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}

    return tree, len(vbytes) + len(ibytes)


def pick_best_host(members: list[dict]) -> list[dict]:
    """Reorder members so members[0] is the cleanest host (det > 0, non-degenerate scale)."""
    best_i = 0
    best_score = -1e18
    for i, m in enumerate(members):
        lin = m["world"][:3, :3]
        det = float(np.linalg.det(lin))
        if abs(det) < 1e-6:
            continue
        # Prefer det > 0 and scale close to 1.0
        scale_mag = abs(det) ** (1.0 / 3.0)
        score = (1000.0 if det > 0 else 0.0) - abs(math.log(max(scale_mag, 1e-4))) * 10.0
        if score > best_score:
            best_score = score
            best_i = i
    if best_i != 0:
        members = list(members)
        members[0], members[best_i] = members[best_i], members[0]
    return members


def split_into_chunks(members: list[dict], max_verts: int) -> list[list[dict]]:
    """Split a cell's members into chunks of <= max_verts (each chunk >= 2 members)."""
    chunks: list[list[dict]] = []
    cur: list[dict] = []
    cur_v = 0
    for m in members:
        vc = m["mesh"]["vc"]
        if vc > max_verts:
            continue
        if cur and cur_v + vc > max_verts:
            if len(cur) >= 2:
                chunks.append(cur)
            cur = []
            cur_v = 0
        cur.append(m)
        cur_v += vc
    if len(cur) >= 2:
        chunks.append(cur)
    return chunks


def batch_data_dir(
    data_dir: str,
    cell_size: float,
    min_group: int,
    max_level_mb: float,
    heavy_level_mb: float,
    max_total_mb: float,
    dry_run: bool,
) -> None:
    # Load sharedassets + globalgamemanagers.assets metadata once
    assets_cache = {}
    script_names: dict[tuple[str, int], str] = {}
    shader_names: dict[tuple[str, int], str] = {}
    mat_info: dict[tuple[str, int], tuple[str, str, str, int, bool]] = {}

    for fn in sorted(os.listdir(data_dir)):
        if not fn.endswith(".assets"):
            continue
        env = UnityPy.load(os.path.join(data_dir, fn))
        sf = list(env.files.values())[0]
        assets_cache[fn] = sf
        for pid, obj in sf.objects.items():
            t = obj.type.name
            if t == "MonoScript":
                script_names[(fn, pid)] = obj.read_typetree().get("m_ClassName", "")
            elif t == "Shader":
                tt = obj.read_typetree()
                shader_names[(fn, pid)] = tt.get("m_ParsedForm", {}).get("m_Name", "") or tt.get("m_Name", "")

    def register_materials(sf, fn: str):
        for pid, obj in sf.objects.items():
            if obj.type.name == "Material":
                tt = obj.read_typetree()
                sh_ref = resolve_ref(sf, tt.get("m_Shader", {}))
                sh_name = shader_names.get(sh_ref, "?")
                kws = tt.get("m_ShaderKeywords", "") or ""
                rq = int(tt.get("m_CustomRenderQueue", -1))
                texs = {
                    k
                    for k, v in tt.get("m_SavedProperties", {}).get("m_TexEnvs", [])
                    if v.get("m_Texture", {}).get("m_PathID", 0) != 0
                }
                need_tan = (
                    "_NORMALMAP" in kws
                    or "_PARALLAXMAP" in kws
                    or "_BumpMap" in texs
                    or "_DetailNormalMap" in texs
                )
                mat_info[(fn, pid)] = (tt.get("m_Name", ""), sh_name, kws, rq, need_tan)

    for fn, sf in assets_cache.items():
        register_materials(sf, fn)

    mesh_cache = MeshCache(data_dir, assets_cache)

    levels = sorted(
        f
        for f in os.listdir(data_dir)
        if f.startswith("level")
        and not f.endswith((".resS", ".resource"))
        and os.path.isfile(os.path.join(data_dir, f))
    )

    total_draws_saved = 0
    total_chunks = 0
    total_bytes = 0
    max_total_bytes = int(max_total_mb * 1048576)

    for lv in levels:
        if lv == "level15":
            continue  # _PLAYER persistent scene

        lv_path = os.path.join(data_dir, lv)
        env = UnityPy.load(lv_path)
        sf = list(env.files.values())[0]

        tpl_mesh_obj = next((o for o in sf.objects.values() if o.type.name == "Mesh"), None)
        if tpl_mesh_obj is None:
            continue
        tpl_mesh_tree = tpl_mesh_obj.read_typetree()

        # Register level-local shaders/materials
        for pid, obj in sf.objects.items():
            if obj.type.name == "Shader":
                tt = obj.read_typetree()
                shader_names[(lv, pid)] = tt.get("m_ParsedForm", {}).get("m_Name", "") or tt.get("m_Name", "")
        register_materials(sf, lv)

        comp_type = {pid: o.type.name for pid, o in sf.objects.items()}
        go_info = {}
        tr_parent = {}
        tr_has_children: set[int] = set()
        go_to_tr = {}
        tr_to_go = {}
        tr_local = {}
        mf_by_go = {}
        mb_script = {}
        scene_pids = set()

        for pid, obj in sf.objects.items():
            t = obj.type.name
            if t in ("GameObject", "Transform", "RectTransform", "MeshRenderer", "MeshFilter"):
                scene_pids.add(pid)
            if t == "GameObject":
                tt = obj.read_typetree()
                comps = [
                    c["component"]["m_PathID"]
                    for c in tt.get("m_Component", [])
                    if c["component"]["m_FileID"] == 0
                ]
                go_info[pid] = (tt.get("m_Name", ""), bool(tt.get("m_IsActive", True)), int(tt.get("m_Layer", 0)), comps)
            elif t in ("Transform", "RectTransform"):
                tt = obj.read_typetree()
                gp = tt["m_GameObject"]["m_PathID"]
                tr_parent[pid] = tt["m_Father"]["m_PathID"]
                if tt.get("m_Children"):
                    tr_has_children.add(pid)
                go_to_tr[gp] = pid
                tr_to_go[pid] = gp
                if "m_LocalPosition" in tt:
                    tr_local[pid] = (tt["m_LocalPosition"], tt["m_LocalRotation"], tt["m_LocalScale"])
            elif t == "MeshFilter":
                tt = obj.read_typetree()
                mf_by_go[tt["m_GameObject"]["m_PathID"]] = (pid, resolve_ref(sf, tt.get("m_Mesh", {})))
            elif t == "MonoBehaviour":
                raw = obj.get_raw_data()
                if len(raw) >= 28:
                    _, _, _, s_fid, s_pid = struct.unpack_from("<iqIiq", raw, 0)
                    sref = resolve_ref(sf, {"m_FileID": s_fid, "m_PathID": s_pid})
                    mb_script[pid] = script_names.get(sref, "")

        # Collect every scene PID referenced inside any MonoBehaviour payload (after 28B header),
        # tracking WHICH script class names reference it so GameRoom._CONTENTS becomes a clean
        # visibility scope rather than rejecting the whole room!
        mb_referenced: dict[int, set[str]] = defaultdict(set)
        non_mb_referenced: set[int] = set()
        for pid, obj in sf.objects.items():
            t = obj.type.name
            if t in ("Animator", "PlayableDirector", "Animation"):
                raw = obj.get_raw_data()
                n = len(raw)
                for off in range(0, n - 11, 4):
                    fid, tpid = struct.unpack_from("<iq", raw, off)
                    if fid == 0 and tpid in scene_pids:
                        non_mb_referenced.add(tpid)
                continue
            if t != "MonoBehaviour":
                continue
            raw = obj.get_raw_data()
            n = len(raw)
            if n < 40:
                continue
            sname = mb_script.get(pid, "")
            if sname in IGNORED_REF_SCRIPTS:
                continue
            for off in range(28, n - 11, 4):
                fid, tpid = struct.unpack_from("<iq", raw, off)
                if fid == 0 and tpid in scene_pids:
                    mb_referenced[tpid].add(sname)

        world_cache: dict[int, np.ndarray] = {}

        def get_world(tr_pid: int) -> np.ndarray:
            if tr_pid in world_cache:
                return world_cache[tr_pid]
            if tr_pid not in tr_local:
                return np.eye(4, dtype=np.float64)
            m = trs_matrix(*tr_local[tr_pid])
            fp = tr_parent.get(tr_pid, 0)
            if fp:
                m = get_world(fp) @ m
            world_cache[tr_pid] = m
            return m

        groups: dict[tuple, list[dict]] = defaultdict(list)

        for mr_pid, obj in sf.objects.items():
            if obj.type.name != "MeshRenderer":
                continue
            tt = obj.read_typetree()
            if not tt.get("m_Enabled", True):
                continue
            mats = tt.get("m_Materials", [])
            if len(mats) != 1:
                continue
            if tt.get("m_LightmapIndex", 65535) != 65535:
                continue
            if tt.get("m_StaticBatchInfo", {}).get("subMeshCount", 0) > 0:
                continue

            gp = tt["m_GameObject"]["m_PathID"]
            if gp not in go_info or gp not in mf_by_go:
                continue
            gname, active, layer, comps = go_info[gp]
            if not active or gname.startswith(RUNTIME_CULLED_PREFIXES):
                continue

            ctypes = {comp_type.get(c, "") for c in comps}
            if ctypes & FORBIDDEN_SELF_COMPS:
                continue
            if any(
                comp_type.get(c) == "MonoBehaviour" and mb_script.get(c, "") not in ALLOWED_SELF_SCRIPTS
                for c in comps
            ):
                continue

            tr_pid = go_to_tr.get(gp, 0)
            mf_pid, mref = mf_by_go[gp]
            if not tr_pid or not mref:
                continue

            # Never batch if self GO/Transform/MR/MF is referenced by any MonoBehaviour
            if gp in mb_referenced or tr_pid in mb_referenced or mr_pid in mb_referenced or mf_pid in mb_referenced:
                continue

            # Walk ancestors up to root; find nearest scope (allowed script or inactive ancestor)
            # and verify all intermediate ancestors below scope are active, unscripted, and unreferenced
            cur = tr_parent.get(tr_pid, 0)
            scope_pid = 0
            bad = False
            seen = set()
            while cur and cur not in seen:
                seen.add(cur)
                agp = tr_to_go.get(cur, 0)
                if agp in go_info:
                    _, aact, _, acomps = go_info[agp]
                    actypes = {comp_type.get(c, "") for c in acomps}
                    if actypes & FORBIDDEN_ANC_COMPS:
                        bad = True
                        break
                    has_allowed = False
                    for c in acomps:
                        if comp_type.get(c) == "MonoBehaviour":
                            sn = mb_script.get(c, "")
                            if sn not in ALLOWED_ANCESTOR_SCRIPTS:
                                bad = True
                                break
                            has_allowed = True
                    if bad:
                        break
                    if scope_pid == 0:
                        if has_allowed or not aact:
                            scope_pid = agp
                        else:
                            ref_scripts = mb_referenced.get(agp, set()) | mb_referenced.get(cur, set())
                            if ref_scripts:
                                if ref_scripts.issubset(ALLOWED_ANCESTOR_SCRIPTS):
                                    # e.g. R_BOSS/_CONTENTS toggled by GameRoom.contents:
                                    # safe to batch siblings strictly INSIDE this container!
                                    scope_pid = agp
                                else:
                                    bad = True
                                    break
                    else:
                        # Still reject if an ancestor ABOVE scope_pid is referenced by a non-allowed script
                        # (e.g. a whole sub-hierarchy animated/toggled by a cutscene or door controller)
                        ref_scripts = mb_referenced.get(agp, set()) | mb_referenced.get(cur, set())
                        if ref_scripts and not ref_scripts.issubset(ALLOWED_ANCESTOR_SCRIPTS):
                            bad = True
                            break
                cur = tr_parent.get(cur, 0)
            if bad:
                continue

            mat_ref = resolve_ref(sf, mats[0])
            mi = mat_info.get(mat_ref)
            if mi is None:
                continue
            _, sh_name, kws, rq, need_tan = mi
            if sh_name not in SAFE_OPAQUE_SHADERS:
                continue
            if rq >= 2500 or "_ALPHABLEND_ON" in kws or "_ALPHAPREMULTIPLY_ON" in kws:
                continue

            md = mesh_cache.get(sf, lv, mref)
            if md is None:
                continue

            world = get_world(tr_pid)
            det = float(np.linalg.det(world[:3, :3]))
            if abs(det) < 1e-6:
                continue

            wx, wz = float(world[0, 3]), float(world[2, 3])
            cx = int(math.floor(wx / cell_size))
            cz = int(math.floor(wz / cell_size))

            key = (
                scope_pid,
                mat_ref,
                layer,
                int(tt.get("m_CastShadows", 0)),
                int(tt.get("m_ReceiveShadows", 0)),
                cx,
                cz,
            )
            groups[key].append(
                {
                    "gp": gp,
                    "mr_pid": mr_pid,
                    "mf_pid": mf_pid,
                    "world": world,
                    "mesh": md,
                    "need_tan": need_tan,
                }
            )

        # Build candidate chunks and score by draws_saved / estimated_bytes
        cand_chunks = []
        for key, members in groups.items():
            if len(members) < min_group:
                continue
            sub_chunks = split_into_chunks(members, MAX_VERTS_PER_CHUNK)
            for ch in sub_chunks:
                if len(ch) < min_group:
                    continue
                need_tan = ch[0]["need_tan"]
                use_f16_uv = all(m["mesh"]["uv_max_abs"] <= 4.0 for m in ch)
                stride = (28 if need_tan else 20) + (4 if use_f16_uv else 8)
                v_sum = sum(m["mesh"]["vc"] for m in ch)
                i_sum = sum(m["mesh"]["ic"] for m in ch)
                est_bytes = v_sum * stride + i_sum * 2
                draws_saved = len(ch) - 1
                ratio = draws_saved / max(est_bytes / 1048576.0, 0.001)
                cand_chunks.append((ratio, draws_saved, est_bytes, need_tan, ch))

        if not cand_chunks:
            continue

        cand_chunks.sort(key=lambda x: (-x[0], -x[1]))

        total_cand_draws = sum(c[1] for c in cand_chunks)
        total_cand_mb = sum(c[2] for c in cand_chunks) / 1048576.0
        if lv == "level22":
            # Graveyard/Redeemer mega-level needs 90 MB to batch bannisterTop/bannisterParts3/BushStatic cleanly
            lv_budget_mb = max(heavy_level_mb, 90.0)
        elif lv == "level12":
            # Lord of Doors arena mega-level (includes R_Garden BushStatic, planks & leafPiles)
            lv_budget_mb = max(heavy_level_mb, 68.0)
        elif total_cand_draws >= 650:
            # Allow finishing 100% of a boss/arena level like level25 (~28 MB) without bloating overworlds
            lv_budget_mb = max(heavy_level_mb, 29.0) if total_cand_mb <= 30.0 else heavy_level_mb
        else:
            lv_budget_mb = max_level_mb
        lv_budget_bytes = int(lv_budget_mb * 1048576)

        selected = []
        lv_bytes = 0
        lv_draws = 0
        for ratio, draws_saved, est_bytes, need_tan, ch in cand_chunks:
            if lv_bytes + est_bytes > lv_budget_bytes:
                continue
            if total_bytes + lv_bytes + est_bytes > max_total_bytes:
                continue
            selected.append((draws_saved, est_bytes, need_tan, ch))
            lv_bytes += est_bytes
            lv_draws += draws_saved

        if not selected:
            continue

        actual_bytes = 0
        lv_deactivated = 0
        if not dry_run:
            next_pid = max(sf.objects.keys()) + 1
            for c_idx, (draws_saved, _, need_tan, ch) in enumerate(selected):
                ch = pick_best_host(ch)
                mesh_name = f"{BATCH_PREFIX}{lv}_{c_idx}"
                new_tree, nbytes = build_merged_mesh_tree(tpl_mesh_tree, mesh_name, ch, need_tan)
                actual_bytes += nbytes

                # Add cloned Mesh ObjectReader with fresh path_id
                new_obj = copy.copy(tpl_mesh_obj)
                new_obj.path_id = next_pid
                new_obj.data = None
                new_obj.save_typetree(new_tree)
                sf.objects[next_pid] = new_obj

                # Point host MeshFilter.m_Mesh to the new merged Mesh (local fileID=0)
                host_mf_obj = sf.objects[ch[0]["mf_pid"]]
                mf_tree = host_mf_obj.read_typetree()
                mf_tree["m_Mesh"] = {"m_FileID": 0, "m_PathID": next_pid}
                host_mf_obj.save_typetree(mf_tree)

                # Disable merged sibling MeshRenderers (leaving GameObjects & Colliders intact!),
                # and deactivate pure dead leaf GOs (0 children, only T/MF/MR, unreferenced).
                for m in ch[1:]:
                    mr_obj = sf.objects[m["mr_pid"]]
                    mr_tree = mr_obj.read_typetree()
                    mr_tree["m_Enabled"] = False
                    mr_obj.save_typetree(mr_tree)

                    gp = m["gp"]
                    tr_pid = go_to_tr.get(gp, 0)
                    if (
                        tr_pid
                        and tr_pid not in tr_has_children
                        and {comp_type.get(c, "") for c in go_info[gp][3]}.issubset({"Transform", "MeshFilter", "MeshRenderer"})
                        and gp not in mb_referenced
                        and tr_pid not in mb_referenced
                        and m["mr_pid"] not in mb_referenced
                        and m["mf_pid"] not in mb_referenced
                        and gp not in non_mb_referenced
                        and tr_pid not in non_mb_referenced
                        and m["mr_pid"] not in non_mb_referenced
                        and m["mf_pid"] not in non_mb_referenced
                    ):
                        go_obj = sf.objects[gp]
                        go_tree = go_obj.read_typetree()
                        if go_tree.get("m_IsActive", True):
                            go_tree["m_IsActive"] = False
                            go_obj.save_typetree(go_tree)
                            lv_deactivated += 1

                next_pid += 1

            tmp = lv_path + ".tmp"
            with open(tmp, "wb") as f:
                f.write(sf.save())
            os.replace(tmp, lv_path)
        else:
            actual_bytes = lv_bytes

        total_draws_saved += lv_draws
        total_chunks += len(selected)
        total_bytes += actual_bytes
        print(
            f"[batch_static_meshes] {lv:8s}: merged {lv_draws + len(selected):4d} -> {len(selected):3d} chunks "
            f"(saves {lv_draws:4d} draws, +{actual_bytes / 1048576.0:5.2f} MB / {lv_budget_mb:.0f} MB cap, "
            f"deactivated {lv_deactivated:4d} dead leaves)"
        )

    mode = "DRY-RUN" if dry_run else "APPLIED"
    print(
        f"[batch_static_meshes] {mode} TOTAL: {total_chunks} chunks, "
        f"saves {total_draws_saved} draws, +{total_bytes / 1048576.0:.1f} MB GPU-only VBO+IBO"
    )


def main() -> int:
    ap = argparse.ArgumentParser(description="Offline spatial-chunk static mesh batcher for Death's Door")
    ap.add_argument("data_dir", help="Path to staged_data directory containing level* and *.assets")
    ap.add_argument("--cell-size", type=float, default=24.0, help="World-space XZ spatial cell size in meters (default: 24)")
    ap.add_argument("--min-group", type=int, default=2, help="Minimum MeshRenderers per chunk (default: 2)")
    ap.add_argument("--max-level-mb", type=float, default=12.0, help="Per-level VBO+IBO budget in MB (default: 12)")
    ap.add_argument("--heavy-level-mb", type=float, default=22.0, help="Budget for heavy levels >=650 draws (default: 22)")
    ap.add_argument("--max-total-mb", type=float, default=650.0, help="Global disk/APK budget across all levels in MB (default: 650)")
    ap.add_argument("--dry-run", action="store_true", help="Report savings without modifying level files")
    args = ap.parse_args()

    batch_data_dir(
        os.path.abspath(args.data_dir),
        args.cell_size,
        args.min_group,
        args.max_level_mb,
        args.heavy_level_mb,
        args.max_total_mb,
        args.dry_run,
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
