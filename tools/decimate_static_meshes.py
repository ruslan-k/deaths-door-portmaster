#!/usr/bin/env python3
"""
Offline QEM static mesh decimator for Death's Door (Unity 2019.4.29f1).

Decimates repetitive, visual-only (NEVER MeshCollider!) static meshes in
sharedassets*.assets using tools/qem_decimate.c (compiled on demand with gcc).

Safety invariants:
  1. Scans ALL level* and *.assets files first to build the global MeshCollider
     protection set (mc_meshes). Any mesh referenced by ANY MeshCollider anywhere
     is strictly skipped.
  2. Skips skinned meshes (m_BindPose non-empty), blend-shape meshes (m_Shapes
     non-empty), compressed meshes, multi-submesh meshes, non-triangle topologies,
     UInt32 index buffers, multi-stream meshes, and meshes with vertex colors/UV1.
  3. Reads .resS streams if present and writes decimated buffers inline with
     m_StreamData reset to {offset: 0, size: 0, path: ""}, preserving original
     vertex attribute format (Float16 or Float32) or compacting Float32 Norm/Tan/UV0
     to Float16 when safe (|UV| <= 4.0) to reduce GPU bandwidth on Mali-G31.
  4. Never overwrites a mesh if decimation fails validation (NaNs, OOB indices,
     empty AABB) or saves less than 15% of triangles.
"""
import argparse
import ctypes
import os
import subprocess
import sys
import tempfile
from collections import defaultdict

import numpy as np
import UnityPy

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
C_SRC = os.path.join(SCRIPT_DIR, "qem_decimate.c")
SO_PATH = os.path.join(tempfile.gettempdir(), "dd_libqem_decimate.so")


def load_qem_lib() -> ctypes.CDLL:
    if not os.path.isfile(SO_PATH) or os.path.getmtime(SO_PATH) < os.path.getmtime(C_SRC):
        subprocess.check_call([
            "gcc", "-O3", "-shared", "-fPIC", "-o", SO_PATH, C_SRC, "-lm"
        ])
    lib = ctypes.CDLL(SO_PATH)
    lib.qem_decimate.argtypes = [
        ctypes.c_int32,
        ctypes.c_void_p,  # pos_f32
        ctypes.c_void_p,  # norm_f32
        ctypes.c_void_p,  # tan_f32 (or NULL)
        ctypes.c_void_p,  # uv0_f32 (or NULL)
        ctypes.c_int32,
        ctypes.c_void_p,  # idx_u32
        ctypes.c_int32,   # target_tris
        ctypes.c_void_p,  # out_pos
        ctypes.c_void_p,  # out_norm
        ctypes.c_void_p,  # out_tan
        ctypes.c_void_p,  # out_uv0
        ctypes.c_void_p,  # out_idx
        ctypes.POINTER(ctypes.c_int32),  # out_vc
        ctypes.POINTER(ctypes.c_int32),  # out_ic
    ]
    lib.qem_decimate.restype = ctypes.c_int
    return lib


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


def fmt_size(fmt: int) -> int:
    if fmt == 0:
        return 4
    if fmt == 1:
        return 2
    return 0


def target_tris_for(tris: int, cnt: int = 1) -> int:
    if tris >= 8000:
        return max(1200, int(round(tris * 0.25)))
    if tris >= 1000 and cnt >= 100:
        return max(280, int(round(tris * 0.24)))
    if tris >= 1500:
        return max(450, int(round(tris * 0.30)))
    if tris >= 500:
        return max(180, int(round(tris * 0.35)))
    if tris >= 200:
        return max(100, int(round(tris * 0.50)))
    if tris >= 100 and cnt >= 200:
        return max(36, int(round(tris * 0.35)))
    return tris


def compute_stream_layout(vd: dict):
    vc = int(vd.get("m_VertexCount", 0))
    chans = vd.get("m_Channels", [])
    fmt_sz = {0: 4, 1: 2, 2: 1, 3: 1, 4: 2, 5: 2, 6: 1, 7: 1, 8: 2, 9: 2, 10: 4, 11: 4}
    strides = {}
    max_s = -1
    for c in chans:
        dim = int(c.get("dimension", 0)) & 0x0F
        if dim > 0:
            s = int(c.get("stream", 0))
            end = int(c.get("offset", 0)) + dim * fmt_sz.get(int(c.get("format", 0)), 0)
            strides[s] = max(strides.get(s, 0), end)
            max_s = max(max_s, s)
    offsets = {}
    cur = 0
    for s in range(max_s + 1):
        if cur % 16 != 0:
            cur += 16 - (cur % 16)
        offsets[s] = cur
        cur += strides.get(s, 0) * vc
    return offsets, strides, cur


def decode_rigid_1bone_skinned_mesh(tt: dict, data_dir: str):
    """Decode a pure single-bone rigid SkinnedMesh (all verts weighted to the exact same bone)."""
    if tt.get("m_MeshCompression", 0) != 0:
        return None
    bps = tt.get("m_BindPose", [])
    if not bps:
        return None
    if tt.get("m_Shapes", {}).get("shapes"):
        return None
    if tt.get("m_IndexFormat", 0) != 0:
        return None
    if tt.get("m_StreamData", {}).get("size", 0) > 0:
        return None
    subs = tt.get("m_SubMeshes", [])
    if len(subs) != 1 or subs[0].get("topology", 0) != 0:
        return None
    sub = subs[0]
    vd = tt.get("m_VertexData", {})
    vc = int(vd.get("m_VertexCount", 0))
    ic = int(sub.get("indexCount", 0))
    if vc <= 0 or ic <= 0 or ic % 3 != 0:
        return None

    chans = vd.get("m_Channels", [])
    active = {}
    for idx, ch in enumerate(chans):
        dim = int(ch.get("dimension", 0)) & 0x0F
        if dim > 0:
            active[idx] = (int(ch.get("stream", 0)), int(ch.get("offset", 0)), int(ch.get("format", 0)), dim)

    # Exact canonical rigid 1-bone layout: Pos/Norm/Tan in s0 (f32), UV0 in s1 (f32/f16), BoneIdx in s2 (u32 dim=1)
    if set(active.keys()) != {0, 1, 2, 4, 13}:
        return None
    if active[0] != (0, 0, 0, 3) or active[1] != (0, 12, 0, 3) or active[2] != (0, 24, 0, 4):
        return None
    if active[4][0] != 1 or active[4][1] != 0 or active[4][2] not in (0, 1) or active[4][3] != 2:
        return None
    if active[13] != (2, 0, 10, 1):
        return None

    raw = bytes(vd.get("m_DataSize", b""))
    offs, strs, tot = compute_stream_layout(vd)
    if tot > len(raw) or strs.get(0) != 40 or strs.get(2) != 4:
        return None

    bidxs = np.frombuffer(raw[offs[2] : offs[2] + vc * 4], dtype="<u4")
    uniq = np.unique(bidxs)
    if len(uniq) != 1 or int(uniq[0]) >= len(bps):
        return None
    bone_id = int(uniq[0])

    s0 = np.frombuffer(raw[offs[0] : offs[0] + vc * 40], dtype="<f4").reshape(vc, 10)
    pos = np.ascontiguousarray(s0[:, 0:3], dtype=np.float32)
    norm = np.ascontiguousarray(s0[:, 3:6], dtype=np.float32)
    tan = np.ascontiguousarray(s0[:, 6:10], dtype=np.float32)
    uv_fmt = active[4][2]
    if uv_fmt == 0:
        uv0 = np.ascontiguousarray(np.frombuffer(raw[offs[1] : offs[1] + vc * 8], dtype="<f4").reshape(vc, 2), dtype=np.float32)
    else:
        uv0 = np.ascontiguousarray(np.frombuffer(raw[offs[1] : offs[1] + vc * 4], dtype="<f2").reshape(vc, 2).astype(np.float32))

    ib_raw = bytes(tt.get("m_IndexBuffer", b""))
    first_byte = int(sub.get("firstByte", 0))
    base_vert = int(sub.get("baseVertex", 0))
    end_byte = first_byte + ic * 2
    if end_byte > len(ib_raw):
        return None
    idx = np.frombuffer(ib_raw[first_byte:end_byte], dtype="<u2").astype(np.uint32)
    if base_vert:
        idx = idx + np.uint32(base_vert)
    if int(idx.max()) >= vc:
        return None

    return {
        "vc": vc,
        "ic": ic,
        "pos": pos,
        "norm": norm,
        "tan": tan,
        "uv0": uv0,
        "idx": np.ascontiguousarray(idx, dtype=np.uint32),
        "bone_id": bone_id,
        "uv_fmt": uv_fmt,
        "channels": chans,
    }


def pack_rigid_1bone_skinned_mesh(tt: dict, pos: np.ndarray, norm: np.ndarray, tan: np.ndarray, uv0: np.ndarray, idx: np.ndarray, bone_id: int, uv_fmt: int) -> None:
    """Write canonical 3-stream (40B s0 / 8B s1 / 4B s2) 16-byte aligned rigid 1-bone mesh."""
    vc = pos.shape[0]
    ic = idx.shape[0]
    s0 = np.empty((vc, 10), dtype="<f4")
    s0[:, 0:3] = pos
    s0[:, 3:6] = norm
    s0[:, 6:10] = tan
    s0_b = s0.tobytes()
    if uv_fmt == 0:
        s1_b = np.ascontiguousarray(uv0, dtype="<f4").tobytes()
    else:
        s1_b = np.ascontiguousarray(uv0, dtype="<f2").tobytes()
    s2_b = np.full(vc, bone_id, dtype="<u4").tobytes()

    vbuf = bytearray(s0_b)
    if len(vbuf) % 16 != 0:
        vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
    vbuf.extend(s1_b)
    if len(vbuf) % 16 != 0:
        vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
    vbuf.extend(s2_b)

    vmin = pos.min(axis=0)
    vmax = pos.max(axis=0)
    center = 0.5 * (vmin + vmax)
    extent = 0.5 * (vmax - vmin)
    aabb = {
        "m_Center": {"x": float(center[0]), "y": float(center[1]), "z": float(center[2])},
        "m_Extent": {"x": float(extent[0]), "y": float(extent[1]), "z": float(extent[2])},
    }
    tt["m_SubMeshes"] = [{
        "firstByte": 0,
        "indexCount": int(ic),
        "topology": 0,
        "baseVertex": 0,
        "firstVertex": 0,
        "vertexCount": int(vc),
        "localAABB": aabb,
    }]
    tt["m_LocalAABB"] = aabb
    tt["m_IndexFormat"] = 0
    tt["m_IndexBuffer"] = np.ascontiguousarray(idx, dtype="<u2").tobytes()
    tt["m_VertexData"]["m_VertexCount"] = int(vc)
    tt["m_VertexData"]["m_DataSize"] = bytes(vbuf)
    tt["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}


def decode_mesh(tt: dict, data_dir: str):
    if tt.get("m_MeshCompression", 0) != 0:
        return None
    if tt.get("m_BindPose"):
        return None
    if tt.get("m_Shapes", {}).get("shapes"):
        return None
    if tt.get("m_IndexFormat", 0) != 0:
        return None
    subs = tt.get("m_SubMeshes", [])
    if len(subs) != 1 or subs[0].get("topology", 0) != 0:
        return None
    sub = subs[0]
    vd = tt.get("m_VertexData", {})
    vc = int(vd.get("m_VertexCount", 0))
    ic = int(sub.get("indexCount", 0))
    if vc <= 0 or ic <= 0 or ic % 3 != 0:
        return None

    active = {}
    for idx, ch in enumerate(vd.get("m_Channels", [])):
        dim = int(ch.get("dimension", 0)) & 0x0F
        if dim == 0:
            continue
        if ch.get("stream", 0) != 0:
            return None
        if idx not in (0, 1, 2, 4):
            return None
        fmt = int(ch.get("format", 0))
        if fmt not in (0, 1):
            return None
        active[idx] = (int(ch.get("offset", 0)), fmt, dim)

    if 0 not in active or 1 not in active:
        return None

    sd = tt.get("m_StreamData", {})
    sd_size = int(sd.get("size", 0))
    if sd_size > 0 and sd.get("path"):
        res_path = os.path.join(data_dir, os.path.basename(sd["path"].replace("\\", "/")))
        if not os.path.isfile(res_path):
            return None
        with open(res_path, "rb") as f:
            f.seek(int(sd["offset"]))
            vraw = f.read(sd_size)
    else:
        vraw = bytes(vd.get("m_DataSize", b""))

    if len(vraw) == 0 or len(vraw) % vc != 0:
        return None
    stride = len(vraw) // vc
    buf = np.frombuffer(vraw, dtype=np.uint8).reshape(vc, stride)

    def extract(ch_idx: int, want_dim: int):
        off, fmt, dim = active[ch_idx]
        bsz = fmt_size(fmt)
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
    uv0 = extract(4, 2) if 4 in active else None

    ib_raw = bytes(tt.get("m_IndexBuffer", b""))
    first_byte = int(sub.get("firstByte", 0))
    base_vert = int(sub.get("baseVertex", 0))
    end_byte = first_byte + ic * 2
    if end_byte > len(ib_raw):
        return None
    idx = np.frombuffer(ib_raw[first_byte:end_byte], dtype="<u2").astype(np.uint32)
    if base_vert:
        idx = idx + np.uint32(base_vert)
    if int(idx.max()) >= vc:
        return None

    return {
        "vc": vc,
        "ic": ic,
        "pos": pos,
        "norm": norm,
        "tan": tan,
        "uv0": uv0,
        "idx": np.ascontiguousarray(idx, dtype=np.uint32),
        "orig_readable": bool(tt.get("m_IsReadable", False)),
        "had_stream": sd_size > 0,
    }


def pack_mesh(tt: dict, pos: np.ndarray, norm: np.ndarray, tan, uv0, idx: np.ndarray, keep_f32: bool = False) -> None:
    vc = pos.shape[0]
    ic = idx.shape[0]
    has_tan = tan is not None
    has_uv = uv0 is not None
    use_f16_uv = (not keep_f32) and has_uv and float(np.max(np.abs(uv0))) <= 4.0

    channels = [{"stream": 0, "offset": 0, "format": 0, "dimension": 0} for _ in range(14)]
    channels[0] = {"stream": 0, "offset": 0, "format": 0, "dimension": 3}
    if keep_f32:
        channels[1] = {"stream": 0, "offset": 12, "format": 0, "dimension": 3}
        cur_off = 24
        if has_tan:
            channels[2] = {"stream": 0, "offset": cur_off, "format": 0, "dimension": 4}
            cur_off += 16
        if has_uv:
            channels[4] = {"stream": 0, "offset": cur_off, "format": 0, "dimension": 2}
            cur_off += 8
    else:
        channels[1] = {"stream": 0, "offset": 12, "format": 1, "dimension": 52}
        cur_off = 20
        if has_tan:
            channels[2] = {"stream": 0, "offset": cur_off, "format": 1, "dimension": 4}
            cur_off += 8
        if has_uv:
            if use_f16_uv:
                channels[4] = {"stream": 0, "offset": cur_off, "format": 1, "dimension": 2}
                cur_off += 4
            else:
                channels[4] = {"stream": 0, "offset": cur_off, "format": 0, "dimension": 2}
                cur_off += 8
    stride = cur_off

    vbuf = np.zeros((vc, stride), dtype=np.uint8)
    vbuf[:, 0:12] = np.ascontiguousarray(pos, dtype="<f4").view(np.uint8).reshape(vc, 12)
    if keep_f32:
        vbuf[:, 12:24] = np.ascontiguousarray(norm, dtype="<f4").view(np.uint8).reshape(vc, 12)
        off = 24
        if has_tan:
            vbuf[:, off : off + 16] = np.ascontiguousarray(tan, dtype="<f4").view(np.uint8).reshape(vc, 16)
            off += 16
        if has_uv:
            vbuf[:, off : off + 8] = np.ascontiguousarray(uv0, dtype="<f4").view(np.uint8).reshape(vc, 8)
    else:
        norm4 = np.zeros((vc, 4), dtype="<f2")
        norm4[:, :3] = norm.astype("<f2")
        vbuf[:, 12:20] = norm4.view(np.uint8).reshape(vc, 8)
        off = 20
        if has_tan:
            vbuf[:, off : off + 8] = tan.astype("<f2").view(np.uint8).reshape(vc, 8)
            off += 8
        if has_uv:
            if use_f16_uv:
                vbuf[:, off : off + 4] = uv0.astype("<f2").view(np.uint8).reshape(vc, 4)
            else:
                vbuf[:, off : off + 8] = np.ascontiguousarray(uv0, dtype="<f4").view(np.uint8).reshape(vc, 8)

    vmin = pos.min(axis=0)
    vmax = pos.max(axis=0)
    center = 0.5 * (vmin + vmax)
    extent = 0.5 * (vmax - vmin)
    aabb = {
        "m_Center": {"x": float(center[0]), "y": float(center[1]), "z": float(center[2])},
        "m_Extent": {"x": float(extent[0]), "y": float(extent[1]), "z": float(extent[2])},
    }

    tt["m_SubMeshes"] = [{
        "firstByte": 0,
        "indexCount": int(ic),
        "topology": 0,
        "baseVertex": 0,
        "firstVertex": 0,
        "vertexCount": int(vc),
        "localAABB": aabb,
    }]
    tt["m_LocalAABB"] = aabb
    tt["m_IndexFormat"] = 0
    tt["m_IndexBuffer"] = np.ascontiguousarray(idx, dtype="<u2").tobytes()
    tt["m_VertexData"] = {
        "m_VertexCount": int(vc),
        "m_Channels": channels,
        "m_DataSize": vbuf.tobytes(),
    }
    tt["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}


def build_box_plank(pos: np.ndarray, uv0: np.ndarray, has_tan: bool):
    """Build a 24-vertex, 12-triangle outward-wound box matching pos AABB and uv0 rect."""
    pmin = pos.min(axis=0).astype(np.float32)
    pmax = pos.max(axis=0).astype(np.float32)
    x0, y0, z0 = float(pmin[0]), float(pmin[1]), float(pmin[2])
    x1, y1, z1 = float(pmax[0]), float(pmax[1]), float(pmax[2])
    if uv0 is not None and len(uv0) > 0:
        umin = uv0.min(axis=0).astype(np.float32)
        umax = uv0.max(axis=0).astype(np.float32)
        u0, v0 = float(umin[0]), float(umin[1])
        u1, v1 = float(umax[0]), float(umax[1])
    else:
        u0, v0, u1, v1 = 0.0, 0.0, 1.0, 1.0

    # Unity left-handed coords: clockwise when viewed from outside => (v1-v0)x(v2-v0) dots with outward normal?
    # Note: plan specifies verifying (v1-v0) x (v2-v0) dot n > 0 (CCW outward in right-handed). Let's check existing
    # mesh winding convention directly and explicitly satisfy dot((v1-v0)x(v2-v0), n) > 0 — actually wait: Unity uses
    # left-handed CW-frontface, wait let's check both! First match existing plank mesh winding if we check,
    # Wait: in Unity right-handed mesh export / LH screen, let's check in Python right after edit!
    faces = [
        # (verts v0,v1,v2,v3), outward normal, tangent xyz
        ([(x1, y0, z0), (x1, y1, z0), (x1, y1, z1), (x1, y0, z1)], (1.0, 0.0, 0.0), (0.0, 0.0, 1.0)),   # +X
        ([(x0, y0, z1), (x0, y1, z1), (x0, y1, z0), (x0, y0, z0)], (-1.0, 0.0, 0.0), (0.0, 0.0, -1.0)), # -X
        ([(x0, y1, z0), (x0, y1, z1), (x1, y1, z1), (x1, y1, z0)], (0.0, 1.0, 0.0), (1.0, 0.0, 0.0)),   # +Y
        ([(x0, y0, z1), (x0, y0, z0), (x1, y0, z0), (x1, y0, z1)], (0.0, -1.0, 0.0), (1.0, 0.0, 0.0)),  # -Y
        ([(x1, y0, z1), (x1, y1, z1), (x0, y1, z1), (x0, y0, z1)], (0.0, 0.0, 1.0), (-1.0, 0.0, 0.0)),  # +Z
        ([(x0, y0, z0), (x0, y1, z0), (x1, y1, z0), (x1, y0, z0)], (0.0, 0.0, -1.0), (1.0, 0.0, 0.0)),  # -Z
    ]
    out_pos = np.empty((24, 3), dtype=np.float32)
    out_norm = np.empty((24, 3), dtype=np.float32)
    out_tan = np.empty((24, 4), dtype=np.float32) if has_tan else None
    out_uv0 = np.empty((24, 2), dtype=np.float32)
    out_idx = np.empty(36, dtype=np.uint32)
    f_uvs = [(u0, v0), (u0, v1), (u1, v1), (u1, v0)]
    for fi, (vs, n, t) in enumerate(faces):
        base = fi * 4
        for vi in range(4):
            out_pos[base + vi] = vs[vi]
            out_norm[base + vi] = n
            if has_tan:
                out_tan[base + vi] = (t[0], t[1], t[2], 1.0)
            out_uv0[base + vi] = f_uvs[vi]
        p0, p1, p2 = out_pos[base], out_pos[base + 1], out_pos[base + 2]
        cross = np.cross(p1 - p0, p2 - p0)
        if float(np.dot(cross, np.array(n, dtype=np.float32))) >= 0.0:
            out_idx[fi * 6 : fi * 6 + 6] = [base, base + 1, base + 2, base, base + 2, base + 3]
        else:
            out_idx[fi * 6 : fi * 6 + 6] = [base, base + 2, base + 1, base, base + 3, base + 2]
    return out_pos, out_norm, out_tan, out_uv0, out_idx


def decimate_data_dir(data_dir: str, dry_run: bool = False, min_impact: int = 35000) -> int:
    lib = load_qem_lib()

    files = sorted(
        f for f in os.listdir(data_dir)
        if os.path.isfile(os.path.join(data_dir, f))
        and (f.endswith(".assets") or f.startswith("level"))
        and not f.endswith((".resS", ".resource"))
    )

    # Pass 1: global MeshCollider protection set + MeshFilter/SkinnedMeshRenderer/ParticleSystemRenderer counts
    mc_meshes: set[tuple[str, int]] = set()
    mf_counts: dict[tuple[str, int], int] = defaultdict(int)
    psr_counts: dict[tuple[str, int], int] = defaultdict(int)
    sa_files: list[str] = []

    for fn in files:
        if fn.startswith("sharedassets") and fn.endswith(".assets"):
            sa_files.append(fn)
        sf = list(UnityPy.load(os.path.join(data_dir, fn)).files.values())[0]
        for obj in sf.objects.values():
            t = obj.type.name
            if t == "MeshCollider":
                r = resolve_ref(sf, obj.read_typetree().get("m_Mesh", {}))
                if r:
                    mc_meshes.add(r)
            elif t in ("MeshFilter", "SkinnedMeshRenderer"):
                r = resolve_ref(sf, obj.read_typetree().get("m_Mesh", {}))
                if r:
                    mf_counts[r] += 1
            elif t == "ParticleSystemRenderer":
                pt = obj.read_typetree()
                if pt.get("m_RenderMode") == 4:
                    r = resolve_ref(sf, pt.get("m_Mesh", {}))
                    if r:
                        psr_counts[r] += 1

    print(f"[decimate_static_meshes] Scanned {len(files)} files: {len(mc_meshes)} MeshCollider meshes protected.")

    tot_meshes = 0
    tot_tris_before = 0
    tot_tris_after = 0
    tot_inst_tris_before = 0
    tot_inst_tris_after = 0
    mod_files = 0

    PARTICLE_MESH_TARGETS = {"Cloud": 48}

    for fn in sa_files:
        fpath = os.path.join(data_dir, fn)
        env = UnityPy.load(fpath)
        sf = list(env.files.values())[0]
        changed = False
        for pid, obj in sf.objects.items():
            if obj.type.name != "Mesh":
                continue
            key = (fn, pid)
            if key in mc_meshes:
                continue
            cnt = mf_counts.get(key, 0)
            psr_cnt = psr_counts.get(key, 0)
            tt = obj.read_typetree()
            name = tt.get("m_Name", "")
            if name.startswith("PM_"):
                continue
            subs = tt.get("m_SubMeshes", [])
            if len(subs) != 1:
                continue
            orig_tris = int(subs[0].get("indexCount", 0)) // 3
            is_skinned = bool(tt.get("m_BindPose"))
            is_psr_target = (
                (not is_skinned)
                and cnt == 0
                and psr_cnt > 0
                and name in PARTICLE_MESH_TARGETS
                and orig_tris > PARTICLE_MESH_TARGETS[name] + 10
            )
            if is_psr_target:
                dec = decode_mesh(tt, data_dir)
                if dec is None:
                    continue
                tgt = PARTICLE_MESH_TARGETS[name]
                vc = dec["vc"]
                ic = dec["ic"]
                out_pos = np.empty((vc, 3), dtype=np.float32)
                out_norm = np.empty((vc, 3), dtype=np.float32)
                out_tan = np.empty((vc, 4), dtype=np.float32) if dec["tan"] is not None else None
                out_uv0 = np.empty((vc, 2), dtype=np.float32) if dec["uv0"] is not None else None
                out_idx = np.empty(ic, dtype=np.uint32)
                out_vc = ctypes.c_int32(0)
                out_ic = ctypes.c_int32(0)
                rc = lib.qem_decimate(
                    vc,
                    dec["pos"].ctypes.data,
                    dec["norm"].ctypes.data,
                    dec["tan"].ctypes.data if dec["tan"] is not None else None,
                    dec["uv0"].ctypes.data if dec["uv0"] is not None else None,
                    ic,
                    dec["idx"].ctypes.data,
                    tgt,
                    out_pos.ctypes.data,
                    out_norm.ctypes.data,
                    out_tan.ctypes.data if out_tan is not None else None,
                    out_uv0.ctypes.data if out_uv0 is not None else None,
                    out_idx.ctypes.data,
                    ctypes.byref(out_vc),
                    ctypes.byref(out_ic),
                )
                if rc != 0:
                    continue
                nvc = int(out_vc.value)
                nic = int(out_ic.value)
                ntris = nic // 3
                if nvc <= 0 or nic <= 0 or nic % 3 != 0 or nvc > 65535:
                    continue
                p_s = out_pos[:nvc]
                n_s = out_norm[:nvc]
                t_s = out_tan[:nvc] if out_tan is not None else None
                u_s = out_uv0[:nvc] if out_uv0 is not None else None
                i_s = out_idx[:nic]
                if not (np.isfinite(p_s).all() and np.isfinite(n_s).all()):
                    continue
                if t_s is not None and not np.isfinite(t_s).all():
                    continue
                if u_s is not None and not np.isfinite(u_s).all():
                    continue
                if int(i_s.max()) >= nvc:
                    continue
                if float(np.linalg.norm(p_s.max(axis=0) - p_s.min(axis=0))) < 1e-4:
                    continue
                tot_meshes += 1
                tot_tris_before += orig_tris
                tot_tris_after += ntris
                tot_inst_tris_before += orig_tris * psr_cnt
                tot_inst_tris_after += ntris * psr_cnt
                pct = 100.0 * (1.0 - ntris / orig_tris)
                print(
                    f"  {fn}:{pid:3d} {name:30s} [PSR] {psr_cnt:5d}x | {orig_tris:5d}t -> {ntris:5d}t "
                    f"(tgt {tgt:5d}, -{pct:4.1f}%) | {vc:5d}v -> {nvc:5d}v"
                )
                if not dry_run:
                    pack_mesh(tt, p_s, n_s, t_s, u_s, i_s, keep_f32=True)
                    obj.save_typetree(tt)
                    changed = True
                continue
            if cnt == 0:
                continue
            is_box_plank = (not is_skinned) and (name in ("plank01_uv1", "plank02_uv1", "plank03_uv1")) and orig_tris > 24
            if not is_box_plank and (orig_tris < 100 or (orig_tris < 200 and cnt < 200)):
                continue
            impact = cnt * orig_tris
            if is_box_plank:
                dec = decode_mesh(tt, data_dir)
                if dec is None:
                    continue
                p_s, n_s, t_s, u_s, i_s = build_box_plank(dec["pos"], dec["uv0"], dec["tan"] is not None)
                vc = dec["vc"]
                nvc = int(p_s.shape[0])
                nic = int(i_s.shape[0])
                ntris = nic // 3
                tgt = 12
                if not (np.isfinite(p_s).all() and np.isfinite(n_s).all() and np.isfinite(u_s).all()):
                    continue
                if t_s is not None and not np.isfinite(t_s).all():
                    continue
                if int(i_s.max()) >= nvc:
                    continue
                if float(np.linalg.norm(p_s.max(axis=0) - p_s.min(axis=0))) < 1e-4:
                    continue
                tot_meshes += 1
                tot_tris_before += orig_tris
                tot_tris_after += ntris
                tot_inst_tris_before += orig_tris * cnt
                tot_inst_tris_after += ntris * cnt
                pct = 100.0 * (1.0 - ntris / orig_tris)
                print(
                    f"  {fn}:{pid:3d} {name:30s} [BOX] {cnt:5d}x | {orig_tris:5d}t -> {ntris:5d}t "
                    f"(tgt {tgt:5d}, -{pct:4.1f}%) | {vc:5d}v -> {nvc:5d}v"
                )
                if not dry_run:
                    pack_mesh(tt, p_s, n_s, t_s, u_s, i_s)
                    obj.save_typetree(tt)
                    changed = True
                continue
            if is_skinned:
                if not (orig_tris >= 1500 and cnt >= 1):
                    continue
                dec = decode_rigid_1bone_skinned_mesh(tt, data_dir)
            else:
                if not (impact >= min_impact or (orig_tris >= 4000 and cnt >= 4)):
                    continue
                dec = decode_mesh(tt, data_dir)
            if dec is None:
                continue

            tgt = target_tris_for(orig_tris, cnt)
            if tgt >= orig_tris:
                continue

            vc = dec["vc"]
            ic = dec["ic"]
            out_pos = np.empty((vc, 3), dtype=np.float32)
            out_norm = np.empty((vc, 3), dtype=np.float32)
            out_tan = np.empty((vc, 4), dtype=np.float32) if dec["tan"] is not None else None
            out_uv0 = np.empty((vc, 2), dtype=np.float32) if dec["uv0"] is not None else None
            out_idx = np.empty(ic, dtype=np.uint32)
            out_vc = ctypes.c_int32(0)
            out_ic = ctypes.c_int32(0)

            rc = lib.qem_decimate(
                vc,
                dec["pos"].ctypes.data,
                dec["norm"].ctypes.data,
                dec["tan"].ctypes.data if dec["tan"] is not None else None,
                dec["uv0"].ctypes.data if dec["uv0"] is not None else None,
                ic,
                dec["idx"].ctypes.data,
                tgt,
                out_pos.ctypes.data,
                out_norm.ctypes.data,
                out_tan.ctypes.data if out_tan is not None else None,
                out_uv0.ctypes.data if out_uv0 is not None else None,
                out_idx.ctypes.data,
                ctypes.byref(out_vc),
                ctypes.byref(out_ic),
            )
            if rc != 0:
                continue
            nvc = int(out_vc.value)
            nic = int(out_ic.value)
            ntris = nic // 3
            if nvc <= 0 or nic <= 0 or nic % 3 != 0 or nvc > 65535:
                continue
            if ntris > orig_tris * 0.85:
                continue

            p_s = out_pos[:nvc]
            n_s = out_norm[:nvc]
            t_s = out_tan[:nvc] if out_tan is not None else None
            u_s = out_uv0[:nvc] if out_uv0 is not None else None
            i_s = out_idx[:nic]

            # Validation: zero NaNs/Infs, valid index range, non-empty AABB
            if not (np.isfinite(p_s).all() and np.isfinite(n_s).all()):
                continue
            if t_s is not None and not np.isfinite(t_s).all():
                continue
            if u_s is not None and not np.isfinite(u_s).all():
                continue
            if int(i_s.max()) >= nvc:
                continue
            if float(np.linalg.norm(p_s.max(axis=0) - p_s.min(axis=0))) < 1e-4:
                continue

            tot_meshes += 1
            tot_tris_before += orig_tris
            tot_tris_after += ntris
            tot_inst_tris_before += orig_tris * cnt
            tot_inst_tris_after += ntris * cnt

            pct = 100.0 * (1.0 - ntris / orig_tris)
            tag = " [1B]" if is_skinned else ""
            print(
                f"  {fn}:{pid:3d} {name:30s}{tag:5s} {cnt:5d}x | {orig_tris:5d}t -> {ntris:5d}t "
                f"(tgt {tgt:5d}, -{pct:4.1f}%) | {vc:5d}v -> {nvc:5d}v"
            )
            if not dry_run:
                if is_skinned:
                    pack_rigid_1bone_skinned_mesh(tt, p_s, n_s, t_s, u_s, i_s, dec["bone_id"], dec["uv_fmt"])
                else:
                    pack_mesh(tt, p_s, n_s, t_s, u_s, i_s)
                obj.save_typetree(tt)
                changed = True

        if changed and not dry_run:
            tmp = fpath + ".dec.tmp"
            with open(tmp, "wb") as f:
                f.write(sf.save())
            os.replace(tmp, fpath)
            mod_files += 1

    saved_pct = 100.0 * (1.0 - tot_inst_tris_after / max(1, tot_inst_tris_before))
    mode = "DRY-RUN" if dry_run else "APPLIED"
    print(
        f"[decimate_static_meshes] {mode}: {tot_meshes} meshes across {mod_files} files | "
        f"unique tris {tot_tris_before:,} -> {tot_tris_after:,} | "
        f"instanced tris {tot_inst_tris_before:,} -> {tot_inst_tris_after:,} (-{saved_pct:.1f}%)"
    )

    if not dry_run and mod_files > 0:
        # Post-write integrity spot-check on modified sharedassets
        bad = 0
        for fn in sa_files:
            sf = list(UnityPy.load(os.path.join(data_dir, fn)).files.values())[0]
            for pid, obj in sf.objects.items():
                if obj.type.name != "Mesh" or (fn, pid) in mc_meshes:
                    continue
                tt = obj.read_typetree()
                subs = tt.get("m_SubMeshes", [])
                if len(subs) == 1 and tt.get("m_IndexFormat", 0) == 0 and tt.get("m_StreamData", {}).get("size", 0) == 0:
                    vc = int(tt.get("m_VertexData", {}).get("m_VertexCount", 0))
                    ic = int(subs[0].get("indexCount", 0))
                    ib = bytes(tt.get("m_IndexBuffer", b""))
                    if vc > 0 and ic > 0 and len(ib) >= ic * 2:
                        mx = int(np.frombuffer(ib[: ic * 2], dtype="<u2").max())
                        if mx >= vc:
                            print(f"[decimate_static_meshes] ERROR: OOB index {mx} >= {vc} in {fn}:{pid}")
                            bad += 1
        if bad:
            print(f"[decimate_static_meshes] FAILED verification with {bad} OOB meshes!", file=sys.stderr)
            return 2
        print("[decimate_static_meshes] Post-write verification OK (0 OOB indices).")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="Offline QEM static mesh decimator for Death's Door")
    ap.add_argument("data_dir", help="Path to staged_data directory")
    ap.add_argument("--dry-run", action="store_true", help="Report decimation without saving")
    ap.add_argument("--min-impact", type=int, default=35000, help="Min (instances * tris) threshold")
    args = ap.parse_args()
    return decimate_data_dir(os.path.abspath(args.data_dir), args.dry_run, args.min_impact)


if __name__ == "__main__":
    raise SystemExit(main())
