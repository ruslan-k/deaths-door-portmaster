#!/usr/bin/env python3
"""
Offline skinned-mesh optimizer for Death's Door (Unity 2019.4.29f1):

Phase 1 (Boss SMR merge in level25):
  Merges each forest_mother rig's 15 same-material, same-armature, non-vine
  SkinnedMeshRenderers (headMother + flowerHead + lowerBodyMother +
  skirtLeaf01..skirtLeaf01_011) into 1 unified SkinnedMeshRenderer hosted on
  headMother (49 bones instead of 15 x 139 = 2,085 bone slots; -14 skinned
  draw calls per boss instance). Keeps the 4 Vine_* SMRs separate so per-vine
  DamageableVine cracking/tinting works identically, and keeps disabled sibling
  SMRs intact so DamageableBoss.mesh stays null-safe.

Phase 2 (Global unused-bone pruning across ALL 30 levels & sharedassets):
  Across all Unity asset files in staged_data, finds every skinned Mesh whose
  only referrers are SkinnedMeshRenderers with matching m_Bones length,
  computes the exact set of vertex-weighted bone indices, remaps BlendIndices
  in-place, slices m_BindPose / m_BoneNameHashes / m_BonesAABB, and slices
  every referencing SkinnedMeshRenderer's m_Bones in lockstep.
  Eliminates ~85.7% of dead bone matrix computations game-wide (750k -> 107k
  bone slots; level25: 45,982 -> ~4,890) with 100% identical visuals.
"""
import argparse
import copy
import os
import struct
import sys
from collections import defaultdict

import UnityPy

FMT_SIZE = {
    0: 4,   # Float32
    1: 2,   # Float16
    2: 1,   # UNorm8
    3: 1,   # SNorm8
    4: 2,   # UNorm16
    5: 2,   # SNorm16
    6: 1,   # UInt8
    7: 1,   # SInt8
    8: 2,   # UInt16
    9: 2,   # SInt16
    10: 4,  # UInt32
    11: 4,  # SInt32
}

MERGED_BOSS_PREFIX = "PM_Merged_ForestMother_"
MERGED_REDEEMER_PREFIX = "PM_Merged_Redeemer_"
MERGED_SKELECROW_PREFIX = "PM_Merged_Skelecrow_"
MERGED_GRAVEDIGGER_PREFIX = "PM_Merged_Gravedigger_"
MERGED_FROG_PREFIX = "PM_Merged_Frog_"


def compute_streams(vdata: dict):
    vc = int(vdata["m_VertexCount"])
    chans = vdata["m_Channels"]
    max_stream = -1
    strides = {}
    for c in chans:
        if c["dimension"] > 0:
            s = int(c["stream"])
            end = int(c["offset"]) + int(c["dimension"]) * FMT_SIZE[int(c["format"])]
            strides[s] = max(strides.get(s, 0), end)
            max_stream = max(max_stream, s)
    offsets = {}
    cur = 0
    for s in range(max_stream + 1):
        if cur % 16 != 0:
            cur += 16 - (cur % 16)
        offsets[s] = cur
        cur += strides.get(s, 0) * vc
    return offsets, strides, cur


def resolve_ref(sf, pptr: dict):
    pid = int(pptr.get("m_PathID", 0))
    if not pid:
        return None
    fid = int(pptr.get("m_FileID", 0))
    if fid == 0:
        return (os.path.basename(sf.name).lower(), pid)
    if 0 < fid <= len(sf.externals):
        ext = os.path.basename(sf.externals[fid - 1].path).lower()
        return (ext, pid)
    return None


def union_aabb(aabbs: list[dict]) -> dict:
    min_x = min_y = min_z = 1e30
    max_x = max_y = max_z = -1e30
    for b in aabbs:
        c = b["m_Center"]
        e = b["m_Extent"]
        min_x = min(min_x, c["x"] - e["x"])
        min_y = min(min_y, c["y"] - e["y"])
        min_z = min(min_z, c["z"] - e["z"])
        max_x = max(max_x, c["x"] + e["x"])
        max_y = max(max_y, c["y"] + e["y"])
        max_z = max(max_z, c["z"] + e["z"])
    return {
        "m_Center": {
            "x": 0.5 * (min_x + max_x),
            "y": 0.5 * (min_y + max_y),
            "z": 0.5 * (min_z + max_z),
        },
        "m_Extent": {
            "x": 0.5 * (max_x - min_x),
            "y": 0.5 * (max_y - min_y),
            "z": 0.5 * (max_z - min_z),
        },
    }


def merge_forest_mother_smrs(by_base: dict, modified: set, dry_run: bool) -> tuple[int, int]:
    """Phase 1: Merge 16 non-vine same-material ForestMother SMRs into headMother in level25."""
    if "level25" not in by_base:
        return 0, 0
    _, sf25 = by_base["level25"]

    # Idempotency check: only skip if a headMother SMR actually references a merged boss mesh.
    # Also remove any orphaned PM_Merged_ForestMother_* meshes left from an earlier run.
    merged_mesh_pids = set()
    for pid, obj in list(sf25.objects.items()):
        if obj.type.name == "Mesh":
            d = obj.read_typetree()
            if str(d.get("m_Name", "")).startswith(MERGED_BOSS_PREFIX):
                merged_mesh_pids.add(pid)
    if merged_mesh_pids:
        referenced_merged = set()
        for obj in sf25.objects.values():
            if obj.type.name == "SkinnedMeshRenderer":
                sd = obj.read_typetree()
                mp = sd.get("m_Mesh", {})
                if int(mp.get("m_FileID", 0)) == 0 and int(mp.get("m_PathID", 0)) in merged_mesh_pids:
                    referenced_merged.add(int(mp["m_PathID"]))
        if referenced_merged:
            print("[optimize_skinned_meshes] level25 ForestMother SMRs already merged; skipping Phase 1.")
            return 0, 0
        if not dry_run:
            for orphan_pid in merged_mesh_pids:
                sf25.objects.pop(orphan_pid, None)
            print(f"[optimize_skinned_meshes] Cleaned {len(merged_mesh_pids)} orphaned {MERGED_BOSS_PREFIX}* meshes before Phase 1.")

    tpl_mesh_obj = next((o for o in sf25.objects.values() if o.type.name == "Mesh"), None)
    if tpl_mesh_obj is None:
        print("[optimize_skinned_meshes] Warning: no Mesh template in level25; skipping Phase 1.")
        return 0, 0

    go_name = {}
    go_layer = {}
    go_comps = {}
    tr_go = {}
    go_tr = {}
    tr_children = defaultdict(list)
    comp_type = {pid: o.type.name for pid, o in sf25.objects.items()}
    smr_by_go = {}

    for pid, obj in sf25.objects.items():
        t = obj.type.name
        if t == "GameObject":
            d = obj.read_typetree()
            go_name[pid] = d.get("m_Name", "")
            go_layer[pid] = int(d.get("m_Layer", 0))
            go_comps[pid] = [
                int(c["component"]["m_PathID"])
                for c in d.get("m_Component", [])
                if int(c["component"].get("m_FileID", 0)) == 0
            ]
        elif t == "Transform":
            d = obj.read_typetree()
            gp = int(d["m_GameObject"]["m_PathID"])
            tr_go[pid] = gp
            go_tr[gp] = pid
            for ch in d.get("m_Children", []):
                if int(ch.get("m_FileID", 0)) == 0:
                    tr_children[pid].append(int(ch["m_PathID"]))
        elif t == "SkinnedMeshRenderer":
            d = obj.read_typetree()
            smr_by_go[int(d["m_GameObject"]["m_PathID"])] = (pid, obj, d)

    next_pid = max(sf25.objects.keys()) + 1
    rigs_merged = 0
    draws_saved = 0

    for gpid, nm in list(go_name.items()):
        if nm not in ("forest_mother", "forest_mother_intro"):
            continue
        tpid = go_tr.get(gpid, 0)
        if not tpid:
            continue

        # Collect candidate direct children
        host_entry = None
        candidates = []
        for ch_tpid in tr_children.get(tpid, []):
            ch_gpid = tr_go.get(ch_tpid, 0)
            ch_name = go_name.get(ch_gpid, "")
            if ch_gpid not in smr_by_go:
                continue
            if not (ch_name in ("headMother", "upperBodyMother", "flowerHead", "lowerBodyMother") or ch_name.startswith("skirtLeaf")):
                continue
            # Never merge children with their own Animator (e.g., CUTSCENE_Steal/forest_mother/flowerHead)
            if any(comp_type.get(cpid) == "Animator" for cpid in go_comps.get(ch_gpid, [])):
                continue
            smr_pid, smr_obj, smr_d = smr_by_go[ch_gpid]
            if not smr_d.get("m_Enabled", True):
                continue
            entry = (ch_name, ch_gpid, smr_pid, smr_obj, smr_d)
            if ch_name == "headMother":
                host_entry = entry
            else:
                candidates.append(entry)

        if host_entry is None or not candidates:
            continue

        # Ensure headMother is first (host) and all candidates match material/shadow/layer/rootBone
        host_name, host_gpid, host_smr_pid, host_smr_obj, host_smr_d = host_entry
        host_mats = [(int(m["m_FileID"]), int(m["m_PathID"])) for m in host_smr_d.get("m_Materials", [])]
        host_root = (int(host_smr_d["m_RootBone"]["m_FileID"]), int(host_smr_d["m_RootBone"]["m_PathID"]))
        host_cast = int(host_smr_d.get("m_CastShadows", 0))
        host_recv = int(host_smr_d.get("m_ReceiveShadows", 0))
        host_layer = go_layer[host_gpid]

        members = [host_entry]
        for ent in sorted(candidates, key=lambda x: x[0]):
            cn, cg, sp, so, sd = ent
            mats = [(int(m["m_FileID"]), int(m["m_PathID"])) for m in sd.get("m_Materials", [])]
            root = (int(sd["m_RootBone"]["m_FileID"]), int(sd["m_RootBone"]["m_PathID"]))
            if (
                mats == host_mats
                and root == host_root
                and int(sd.get("m_CastShadows", 0)) == host_cast
                and int(sd.get("m_ReceiveShadows", 0)) == host_recv
                and go_layer[cg] == host_layer
            ):
                members.append(ent)

        if len(members) < 2:
            continue

        # Build merged geometry + unified bone palette
        merged_bone_map = {}  # (fid, pid) -> new_idx
        merged_bone_pptrs = []
        merged_bindposes = []
        merged_hashes = []
        merged_bone_aabbs = []

        s0_chunks = []
        s1_chunks = []
        s2_chunks = []
        idx_chunks = []
        local_aabbs = []
        smr_aabbs = []
        vert_base = 0
        host_mesh_tpl = None
        valid_members = []

        for cn, cg, sp, so, sd in members:
            mref = resolve_ref(sf25, sd["m_Mesh"])
            if not mref or mref[0] not in by_base:
                continue
            msf = by_base[mref[0]][1]
            mobj = msf.objects.get(mref[1])
            if mobj is None:
                continue
            md = mobj.read_typetree()
            if (
                md.get("m_MeshCompression", 0) != 0
                or md.get("m_IndexFormat", 0) != 0
                or len(md.get("m_SubMeshes", [])) != 1
                or md["m_SubMeshes"][0].get("topology", 0) != 0
                or len(md.get("m_Shapes", {}).get("shapes", [])) > 0
                or md.get("m_StreamData", {}).get("size", 0) > 0
            ):
                continue

            vd = md["m_VertexData"]
            vc = int(vd["m_VertexCount"])
            chans = vd["m_Channels"]
            raw = bytes(vd["m_DataSize"])
            offs, strs, tot = compute_streams(vd)
            if tot > len(raw) or strs.get(0) != 40 or strs.get(1) != 8:
                continue
            c12 = chans[12]
            c13 = chans[13]
            if not (
                (c12["dimension"] == 4 and c12["format"] == 0 and c13["dimension"] == 4 and c13["format"] == 10 and strs.get(2) == 32)
                or (c12["dimension"] == 0 and c13["dimension"] == 1 and c13["format"] == 10 and strs.get(2) == 4)
            ):
                continue

            bones = sd["m_Bones"]
            bps = md["m_BindPose"]
            hashes = md.get("m_BoneNameHashes", [])
            baabbs = md.get("m_BonesAABB", [])
            if len(bones) != len(bps):
                continue

            # Extract and remap bone weights/indices for this member
            s2_off = offs[2]
            member_s2 = bytearray(vc * 32)
            local_remap = {}
            bindpose_conflict = False

            # First pass: verify all weighted bones and register into merged bone table
            temp_bones_to_add = []
            used_old_indices = set()
            if c13["dimension"] == 4:
                for v in range(vc):
                    pos = s2_off + v * 32
                    w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, pos)
                    for w, idx in ((w0, i0), (w1, i1), (w2, i2), (w3, i3)):
                        if w > 0.0:
                            used_old_indices.add(idx)
            else:
                for v in range(vc):
                    (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                    used_old_indices.add(i0)

            for old_i in sorted(used_old_indices):
                bpptr = bones[old_i]
                bkey = (int(bpptr["m_FileID"]), int(bpptr["m_PathID"]))
                bp = bps[old_i]
                if bkey in merged_bone_map:
                    existing_bp = merged_bindposes[merged_bone_map[bkey]]
                    diff = max(abs(existing_bp[k] - bp[k]) for k in bp)
                    if diff > 1e-3:
                        bindpose_conflict = True
                        break
                    local_remap[old_i] = merged_bone_map[bkey]
                else:
                    temp_bones_to_add.append((old_i, bkey, bpptr, bp))

            if bindpose_conflict:
                print(f"[optimize_skinned_meshes] Skipping {cn} in {nm}: bindPose mismatch > 1e-3")
                continue

            for old_i, bkey, bpptr, bp in temp_bones_to_add:
                new_i = len(merged_bone_pptrs)
                merged_bone_map[bkey] = new_i
                merged_bone_pptrs.append(copy.deepcopy(bpptr))
                merged_bindposes.append(copy.deepcopy(bp))
                if len(hashes) == len(bps):
                    merged_hashes.append(hashes[old_i])
                if len(baabbs) == len(bps):
                    merged_bone_aabbs.append(copy.deepcopy(baabbs[old_i]))
                local_remap[old_i] = new_i

            # Rewrite stream 2 into canonical 4-bone (16B weights + 16B uint32 indices)
            if c13["dimension"] == 4:
                for v in range(vc):
                    pos = s2_off + v * 32
                    w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, pos)
                    ni0 = local_remap[i0] if w0 > 0.0 else 0
                    ni1 = local_remap[i1] if w1 > 0.0 else 0
                    ni2 = local_remap[i2] if w2 > 0.0 else 0
                    ni3 = local_remap[i3] if w3 > 0.0 else 0
                    struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, w2, w3, ni0, ni1, ni2, ni3)
            else:
                for v in range(vc):
                    (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                    ni0 = local_remap[i0]
                    struct.pack_into("<4f4I", member_s2, v * 32, 1.0, 0.0, 0.0, 0.0, ni0, 0, 0, 0)

            # Copy stream 0 and stream 1 verbatim
            s0_chunks.append(raw[offs[0] : offs[0] + vc * 40])
            s1_chunks.append(raw[offs[1] : offs[1] + vc * 8])
            s2_chunks.append(bytes(member_s2))

            # Offset UInt16 indices by vert_base
            ibuf = bytes(md["m_IndexBuffer"])
            ic = len(ibuf) // 2
            idxs = struct.unpack(f"<{ic}H", ibuf)
            shifted = struct.pack(f"<{ic}H", *(x + vert_base for x in idxs))
            idx_chunks.append(shifted)

            local_aabbs.append(md["m_LocalAABB"])
            smr_aabbs.append(sd["m_AABB"])
            if cn == "headMother":
                host_mesh_tpl = copy.deepcopy(md)
            vert_base += vc
            valid_members.append((cn, cg, sp, so, sd))

        if host_mesh_tpl is None or len(valid_members) < 2 or vert_base > 65535:
            continue

        # Assemble 16-byte aligned merged vertex buffer
        s0_all = b"".join(s0_chunks)
        s1_all = b"".join(s1_chunks)
        s2_all = b"".join(s2_chunks)
        vbuf = bytearray(s0_all)
        if len(vbuf) % 16 != 0:
            vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
        vbuf.extend(s1_all)
        if len(vbuf) % 16 != 0:
            vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
        vbuf.extend(s2_all)

        ibuf_all = b"".join(idx_chunks)
        tot_idx = len(ibuf_all) // 2
        merged_local_aabb = union_aabb(local_aabbs)
        merged_smr_aabb = union_aabb(smr_aabbs)

        new_tree = host_mesh_tpl
        new_tree["m_Name"] = f"{MERGED_BOSS_PREFIX}{rigs_merged}"
        new_tree["m_SubMeshes"] = [
            {
                "firstByte": 0,
                "indexCount": tot_idx,
                "topology": 0,
                "baseVertex": 0,
                "firstVertex": 0,
                "vertexCount": vert_base,
                "localAABB": copy.deepcopy(merged_local_aabb),
            }
        ]
        new_tree["m_BindPose"] = merged_bindposes
        new_tree["m_BoneNameHashes"] = merged_hashes if len(merged_hashes) == len(merged_bindposes) else []
        new_tree["m_BonesAABB"] = merged_bone_aabbs if len(merged_bone_aabbs) == len(merged_bindposes) else []
        new_tree["m_IndexFormat"] = 0
        new_tree["m_IndexBuffer"] = ibuf_all
        new_tree["m_VertexData"]["m_VertexCount"] = vert_base
        new_tree["m_VertexData"]["m_DataSize"] = bytes(vbuf)
        new_tree["m_LocalAABB"] = merged_local_aabb
        new_tree["m_IsReadable"] = False
        new_tree["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}

        if not dry_run:
            new_obj = copy.copy(tpl_mesh_obj)
            new_obj.path_id = next_pid
            new_obj.data = None
            new_obj.save_typetree(new_tree)
            sf25.objects[next_pid] = new_obj

            # Update host SMR (headMother)
            host_smr_d["m_Mesh"] = {"m_FileID": 0, "m_PathID": next_pid}
            host_smr_d["m_Bones"] = merged_bone_pptrs
            host_smr_d["m_AABB"] = merged_smr_aabb
            host_smr_obj.save_typetree(host_smr_d)

            # Disable merged sibling SMRs (keep GameObjects/components intact for DamageableBoss.mesh!)
            for cn, cg, sp, so, sd in valid_members[1:]:
                sd["m_Enabled"] = False
                so.save_typetree(sd)

            next_pid += 1
            modified.add("level25")

        rigs_merged += 1
        draws_saved += len(valid_members) - 1
        print(
            f"[optimize_skinned_meshes] Merged {nm} rig #{rigs_merged}: "
            f"{len(valid_members)} SMRs -> 1 ({vert_base} verts, {tot_idx // 3} tris, "
            f"{len(valid_members) * 139} -> {len(merged_bindposes)} bone slots)"
        )

    return rigs_merged, draws_saved


def merge_redeemer_smrs(by_base: dict, modified: set, dry_run: bool) -> tuple[int, int]:
    """Phase 1B: Merge redeemer_BOSS (and _IDLE_REDEEMER_NORTH) same-material SMRs in level22."""
    if "level22" not in by_base:
        return 0, 0
    _, sf22 = by_base["level22"]

    merged_mesh_pids = set()
    for pid, obj in list(sf22.objects.items()):
        if obj.type.name == "Mesh":
            d = obj.read_typetree()
            if str(d.get("m_Name", "")).startswith(MERGED_REDEEMER_PREFIX):
                merged_mesh_pids.add(pid)
    if merged_mesh_pids:
        referenced_merged = set()
        for obj in sf22.objects.values():
            if obj.type.name == "SkinnedMeshRenderer":
                sd = obj.read_typetree()
                mp = sd.get("m_Mesh", {})
                if int(mp.get("m_FileID", 0)) == 0 and int(mp.get("m_PathID", 0)) in merged_mesh_pids:
                    referenced_merged.add(int(mp["m_PathID"]))
        if referenced_merged:
            print("[optimize_skinned_meshes] level22 Redeemer SMRs already merged; skipping Phase 1B.")
            return 0, 0
        if not dry_run:
            for orphan_pid in merged_mesh_pids:
                sf22.objects.pop(orphan_pid, None)

    tpl_mesh_obj = next((o for o in sf22.objects.values() if o.type.name == "Mesh"), None)
    if tpl_mesh_obj is None:
        return 0, 0

    go_name = {}
    go_layer = {}
    go_comps = {}
    tr_go = {}
    go_tr = {}
    tr_children = defaultdict(list)
    comp_type = {pid: o.type.name for pid, o in sf22.objects.items()}
    smr_by_go = {}

    for pid, obj in sf22.objects.items():
        t = obj.type.name
        if t == "GameObject":
            d = obj.read_typetree()
            go_name[pid] = d.get("m_Name", "")
            go_layer[pid] = int(d.get("m_Layer", 0))
            go_comps[pid] = [
                int(c["component"]["m_PathID"])
                for c in d.get("m_Component", [])
                if int(c["component"].get("m_FileID", 0)) == 0
            ]
        elif t == "Transform":
            d = obj.read_typetree()
            gp = int(d["m_GameObject"]["m_PathID"])
            tr_go[pid] = gp
            go_tr[gp] = pid
            for ch in d.get("m_Children", []):
                if int(ch.get("m_FileID", 0)) == 0:
                    tr_children[pid].append(int(ch["m_PathID"]))
        elif t == "SkinnedMeshRenderer":
            d = obj.read_typetree()
            smr_by_go[int(d["m_GameObject"]["m_PathID"])] = (pid, obj, d)

    next_pid = max(sf22.objects.keys()) + 1
    groups_merged = 0
    draws_saved = 0

    for gpid, nm in list(go_name.items()):
        if nm not in ("redeemer_BOSS", "_IDLE_REDEEMER_NORTH"):
            continue
        tpid = go_tr.get(gpid, 0)
        if not tpid:
            continue

        by_key = defaultdict(list)
        for ch_tpid in tr_children.get(tpid, []):
            ch_gpid = tr_go.get(ch_tpid, 0)
            if ch_gpid not in smr_by_go:
                continue
            if any(comp_type.get(cpid) in ("Animator", "MonoBehaviour") for cpid in go_comps.get(ch_gpid, [])):
                continue
            smr_pid, smr_obj, smr_d = smr_by_go[ch_gpid]
            if not smr_d.get("m_Enabled", True):
                continue
            mats = tuple((int(m["m_FileID"]), int(m["m_PathID"])) for m in smr_d.get("m_Materials", []))
            if len(mats) != 1:
                continue
            root = (int(smr_d["m_RootBone"]["m_FileID"]), int(smr_d["m_RootBone"]["m_PathID"]))
            key = (mats, root, int(smr_d.get("m_CastShadows", 0)), int(smr_d.get("m_ReceiveShadows", 0)), go_layer[ch_gpid])
            by_key[key].append((go_name.get(ch_gpid, ""), ch_gpid, smr_pid, smr_obj, smr_d))

        for _, members in by_key.items():
            if len(members) < 2:
                continue
            # Sort so largest mesh is host first
            member_data = []
            for cn, cg, sp, so, sd in members:
                mref = resolve_ref(sf22, sd["m_Mesh"])
                if not mref or mref[0] not in by_base:
                    continue
                mobj = by_base[mref[0]][1].objects.get(mref[1])
                if mobj is None:
                    continue
                md = mobj.read_typetree()
                if (
                    md.get("m_MeshCompression", 0) != 0
                    or md.get("m_IndexFormat", 0) != 0
                    or len(md.get("m_SubMeshes", [])) != 1
                    or md["m_SubMeshes"][0].get("topology", 0) != 0
                    or len(md.get("m_Shapes", {}).get("shapes", [])) > 0
                    or md.get("m_StreamData", {}).get("size", 0) > 0
                ):
                    continue
                vd = md["m_VertexData"]
                vc = int(vd["m_VertexCount"])
                chans = vd["m_Channels"]
                raw = bytes(vd["m_DataSize"])
                offs, strs, tot = compute_streams(vd)
                if tot > len(raw) or strs.get(0) != 40 or strs.get(1) != 8:
                    continue
                c12, c13 = chans[12], chans[13]
                if (c12["dimension"] == 4 and c12["format"] == 0 and c13["dimension"] == 4 and c13["format"] == 10 and strs.get(2) == 32):
                    s2_kind = 4
                elif (c12["dimension"] == 2 and c12["format"] == 0 and c13["dimension"] == 2 and c13["format"] == 10 and strs.get(2) == 16):
                    s2_kind = 2
                elif (c12["dimension"] == 0 and c13["dimension"] == 1 and c13["format"] == 10 and strs.get(2) == 4):
                    s2_kind = 1
                else:
                    continue
                if len(sd["m_Bones"]) != len(md["m_BindPose"]):
                    continue
                member_data.append((vc, cn, cg, sp, so, sd, md, raw, offs, s2_kind))

            if len(member_data) < 2:
                continue
            member_data.sort(key=lambda x: (-x[0], x[1]))

            # Pack into batches of <= 65535 vertices (handles un-decimated too)
            batches = []
            cur = []
            cur_v = 0
            for item in member_data:
                if cur and cur_v + item[0] > 65535:
                    if len(cur) >= 2:
                        batches.append(cur)
                    cur = []
                    cur_v = 0
                cur.append(item)
                cur_v += item[0]
            if len(cur) >= 2:
                batches.append(cur)

            for batch in batches:
                merged_bone_map = {}
                merged_bone_pptrs = []
                merged_bindposes = []
                merged_hashes = []
                merged_bone_aabbs = []
                s0_chunks, s1_chunks, s2_chunks, idx_chunks = [], [], [], []
                local_aabbs, smr_aabbs = [], []
                vert_base = 0
                valid_batch = []
                host_mesh_tpl = None

                for vc, cn, cg, sp, so, sd, md, raw, offs, s2_kind in batch:
                    bones = sd["m_Bones"]
                    bps = md["m_BindPose"]
                    hashes = md.get("m_BoneNameHashes", [])
                    baabbs = md.get("m_BonesAABB", [])
                    s2_off = offs[2]
                    used_old = set()
                    if s2_kind == 4:
                        for v in range(vc):
                            w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, s2_off + v * 32)
                            for w, idx in ((w0, i0), (w1, i1), (w2, i2), (w3, i3)):
                                if w > 0.0:
                                    used_old.add(idx)
                    elif s2_kind == 2:
                        for v in range(vc):
                            w0, w1, i0, i1 = struct.unpack_from("<2f2I", raw, s2_off + v * 16)
                            for w, idx in ((w0, i0), (w1, i1)):
                                if w > 0.0:
                                    used_old.add(idx)
                    else:
                        for v in range(vc):
                            (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                            used_old.add(i0)

                    temp_add = []
                    local_remap = {}
                    bp_conflict = False
                    for old_i in sorted(used_old):
                        bpptr = bones[old_i]
                        bkey = (int(bpptr["m_FileID"]), int(bpptr["m_PathID"]))
                        bp = bps[old_i]
                        if bkey in merged_bone_map:
                            ex = merged_bindposes[merged_bone_map[bkey]]
                            if max(abs(ex[k] - bp[k]) for k in bp) > 1e-2:
                                bp_conflict = True
                                break
                            local_remap[old_i] = merged_bone_map[bkey]
                        else:
                            temp_add.append((old_i, bkey, bpptr, bp))
                    if bp_conflict:
                        print(f"[optimize_skinned_meshes] Redeemer skipping {cn} in {nm}: bindPose mismatch > 1e-2")
                        continue

                    for old_i, bkey, bpptr, bp in temp_add:
                        new_i = len(merged_bone_pptrs)
                        merged_bone_map[bkey] = new_i
                        merged_bone_pptrs.append(copy.deepcopy(bpptr))
                        merged_bindposes.append(copy.deepcopy(bp))
                        if len(hashes) == len(bps):
                            merged_hashes.append(hashes[old_i])
                        if len(baabbs) == len(bps):
                            merged_bone_aabbs.append(copy.deepcopy(baabbs[old_i]))
                        local_remap[old_i] = new_i

                    member_s2 = bytearray(vc * 32)
                    if s2_kind == 4:
                        for v in range(vc):
                            w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, s2_off + v * 32)
                            struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, w2, w3,
                                             local_remap[i0] if w0 > 0.0 else 0,
                                             local_remap[i1] if w1 > 0.0 else 0,
                                             local_remap[i2] if w2 > 0.0 else 0,
                                             local_remap[i3] if w3 > 0.0 else 0)
                    elif s2_kind == 2:
                        for v in range(vc):
                            w0, w1, i0, i1 = struct.unpack_from("<2f2I", raw, s2_off + v * 16)
                            struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, 0.0, 0.0,
                                             local_remap[i0] if w0 > 0.0 else 0,
                                             local_remap[i1] if w1 > 0.0 else 0, 0, 0)
                    else:
                        for v in range(vc):
                            (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                            struct.pack_into("<4f4I", member_s2, v * 32, 1.0, 0.0, 0.0, 0.0, local_remap[i0], 0, 0, 0)

                    s0_chunks.append(raw[offs[0] : offs[0] + vc * 40])
                    s1_chunks.append(raw[offs[1] : offs[1] + vc * 8])
                    s2_chunks.append(bytes(member_s2))
                    ibuf = bytes(md["m_IndexBuffer"])
                    ic = len(ibuf) // 2
                    idxs = struct.unpack(f"<{ic}H", ibuf)
                    idx_chunks.append(struct.pack(f"<{ic}H", *(x + vert_base for x in idxs)))
                    local_aabbs.append(md["m_LocalAABB"])
                    smr_aabbs.append(sd["m_AABB"])
                    if host_mesh_tpl is None:
                        host_mesh_tpl = copy.deepcopy(md)
                    vert_base += vc
                    valid_batch.append((cn, so, sd))

                if host_mesh_tpl is None or len(valid_batch) < 2:
                    continue

                # Force canonical 4-bone stream-2 channels on merged template
                chans = host_mesh_tpl["m_VertexData"]["m_Channels"]
                chans[12] = {"stream": 2, "offset": 0, "format": 0, "dimension": 4}
                chans[13] = {"stream": 2, "offset": 16, "format": 10, "dimension": 4}

                vbuf = bytearray(b"".join(s0_chunks))
                if len(vbuf) % 16 != 0:
                    vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
                vbuf.extend(b"".join(s1_chunks))
                if len(vbuf) % 16 != 0:
                    vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
                vbuf.extend(b"".join(s2_chunks))
                ibuf_all = b"".join(idx_chunks)
                tot_idx = len(ibuf_all) // 2
                merged_local_aabb = union_aabb(local_aabbs)
                merged_smr_aabb = union_aabb(smr_aabbs)

                new_tree = host_mesh_tpl
                new_tree["m_Name"] = f"{MERGED_REDEEMER_PREFIX}{groups_merged}"
                new_tree["m_SubMeshes"] = [{
                    "firstByte": 0, "indexCount": tot_idx, "topology": 0,
                    "baseVertex": 0, "firstVertex": 0, "vertexCount": vert_base,
                    "localAABB": copy.deepcopy(merged_local_aabb),
                }]
                new_tree["m_BindPose"] = merged_bindposes
                new_tree["m_BoneNameHashes"] = merged_hashes if len(merged_hashes) == len(merged_bindposes) else []
                new_tree["m_BonesAABB"] = merged_bone_aabbs if len(merged_bone_aabbs) == len(merged_bindposes) else []
                new_tree["m_IndexFormat"] = 0
                new_tree["m_IndexBuffer"] = ibuf_all
                new_tree["m_VertexData"]["m_VertexCount"] = vert_base
                new_tree["m_VertexData"]["m_DataSize"] = bytes(vbuf)
                new_tree["m_LocalAABB"] = merged_local_aabb
                new_tree["m_IsReadable"] = False
                new_tree["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}

                if not dry_run:
                    new_obj = copy.copy(tpl_mesh_obj)
                    new_obj.path_id = next_pid
                    new_obj.data = None
                    new_obj.save_typetree(new_tree)
                    sf22.objects[next_pid] = new_obj
                    _, host_so, host_sd = valid_batch[0]
                    host_sd["m_Mesh"] = {"m_FileID": 0, "m_PathID": next_pid}
                    host_sd["m_Bones"] = merged_bone_pptrs
                    host_sd["m_AABB"] = merged_smr_aabb
                    host_so.save_typetree(host_sd)
                    for _, sib_so, sib_sd in valid_batch[1:]:
                        sib_sd["m_Enabled"] = False
                        sib_so.save_typetree(sib_sd)
                    next_pid += 1
                    modified.add("level22")

                groups_merged += 1
                draws_saved += len(valid_batch) - 1
                print(
                    f"[optimize_skinned_meshes] Merged {nm} group #{groups_merged}: "
                    f"{len(valid_batch)} SMRs -> 1 ({vert_base} verts, {tot_idx // 3} tris, "
                    f"{len(merged_bindposes)} bones)"
                )

    return groups_merged, draws_saved


def merge_skelecrow_smrs(by_base: dict, modified: set, dry_run: bool) -> tuple[int, int]:
    """Phase 1C: Merge each skelecrow* pile's 28 same-material SMRs into 1 SMR per pile across all levels."""
    total_groups = 0
    total_draws_saved = 0

    for bname in sorted(by_base.keys()):
        if not bname.startswith("level"):
            continue
        _, sf = by_base[bname]

        merged_mesh_pids = set()
        for pid, obj in list(sf.objects.items()):
            if obj.type.name == "Mesh":
                d = obj.read_typetree()
                if str(d.get("m_Name", "")).startswith(MERGED_SKELECROW_PREFIX):
                    merged_mesh_pids.add(pid)
        if merged_mesh_pids:
            referenced_merged = set()
            for obj in sf.objects.values():
                if obj.type.name == "SkinnedMeshRenderer":
                    sd = obj.read_typetree()
                    mp = sd.get("m_Mesh", {})
                    if int(mp.get("m_FileID", 0)) == 0 and int(mp.get("m_PathID", 0)) in merged_mesh_pids:
                        referenced_merged.add(int(mp["m_PathID"]))
            if referenced_merged:
                print(f"[optimize_skinned_meshes] {bname} skelecrow SMRs already merged; skipping.")
                continue
            if not dry_run:
                for orphan_pid in merged_mesh_pids:
                    sf.objects.pop(orphan_pid, None)

        go_name = {}
        go_layer = {}
        go_comps = {}
        tr_go = {}
        go_tr = {}
        tr_children = defaultdict(list)
        comp_type = {pid: o.type.name for pid, o in sf.objects.items()}
        smr_by_go = {}
        has_skelecrow = False

        for pid, obj in sf.objects.items():
            t = obj.type.name
            if t == "GameObject":
                d = obj.read_typetree()
                nm = d.get("m_Name", "")
                go_name[pid] = nm
                if nm.lower().startswith("skelecrow"):
                    has_skelecrow = True
                go_layer[pid] = int(d.get("m_Layer", 0))
                go_comps[pid] = [
                    int(c["component"]["m_PathID"])
                    for c in d.get("m_Component", [])
                    if int(c["component"].get("m_FileID", 0)) == 0
                ]
            elif t == "Transform":
                d = obj.read_typetree()
                gp = int(d["m_GameObject"]["m_PathID"])
                tr_go[pid] = gp
                go_tr[gp] = pid
                for ch in d.get("m_Children", []):
                    if int(ch.get("m_FileID", 0)) == 0:
                        tr_children[pid].append(int(ch["m_PathID"]))
            elif t == "SkinnedMeshRenderer":
                d = obj.read_typetree()
                smr_by_go[int(d["m_GameObject"]["m_PathID"])] = (pid, obj, d)

        if not has_skelecrow:
            continue

        tpl_mesh_obj = next((o for o in sf.objects.values() if o.type.name == "Mesh"), None)
        if tpl_mesh_obj is None:
            continue

        next_pid = max(sf.objects.keys()) + 1
        lv_groups = 0
        lv_saved = 0

        for gpid, nm in list(go_name.items()):
            if not nm.lower().startswith("skelecrow"):
                continue
            tpid = go_tr.get(gpid, 0)
            if not tpid:
                continue

            by_key = defaultdict(list)
            for ch_tpid in tr_children.get(tpid, []):
                ch_gpid = tr_go.get(ch_tpid, 0)
                if ch_gpid not in smr_by_go:
                    continue
                if any(comp_type.get(cpid) in ("Animator", "MonoBehaviour") for cpid in go_comps.get(ch_gpid, [])):
                    continue
                smr_pid, smr_obj, smr_d = smr_by_go[ch_gpid]
                if not smr_d.get("m_Enabled", True):
                    continue
                mats = tuple((int(m["m_FileID"]), int(m["m_PathID"])) for m in smr_d.get("m_Materials", []))
                if len(mats) != 1:
                    continue
                root = (int(smr_d["m_RootBone"]["m_FileID"]), int(smr_d["m_RootBone"]["m_PathID"]))
                key = (mats, root, int(smr_d.get("m_CastShadows", 0)), int(smr_d.get("m_ReceiveShadows", 0)), go_layer[ch_gpid])
                by_key[key].append((go_name.get(ch_gpid, ""), ch_gpid, smr_pid, smr_obj, smr_d))

            for _, members in by_key.items():
                if len(members) < 2:
                    continue
                member_data = []
                for cn, cg, sp, so, sd in members:
                    mref = resolve_ref(sf, sd["m_Mesh"])
                    if not mref or mref[0] not in by_base:
                        continue
                    mobj = by_base[mref[0]][1].objects.get(mref[1])
                    if mobj is None:
                        continue
                    md = mobj.read_typetree()
                    if (
                        md.get("m_MeshCompression", 0) != 0
                        or md.get("m_IndexFormat", 0) != 0
                        or len(md.get("m_SubMeshes", [])) != 1
                        or md["m_SubMeshes"][0].get("topology", 0) != 0
                        or len(md.get("m_Shapes", {}).get("shapes", [])) > 0
                        or md.get("m_StreamData", {}).get("size", 0) > 0
                    ):
                        continue
                    vd = md["m_VertexData"]
                    vc = int(vd["m_VertexCount"])
                    chans = vd["m_Channels"]
                    raw = bytes(vd["m_DataSize"])
                    offs, strs, tot = compute_streams(vd)
                    if tot > len(raw) or strs.get(0) != 40:
                        continue
                    c4 = chans[4]
                    if c4["stream"] == 1 and c4["offset"] == 0 and c4["dimension"] == 2 and c4["format"] == 0 and strs.get(1) == 8:
                        uv_fmt = 0
                    elif c4["stream"] == 1 and c4["offset"] == 0 and c4["dimension"] == 2 and c4["format"] == 1 and strs.get(1) == 4:
                        uv_fmt = 1
                    else:
                        continue
                    c12, c13 = chans[12], chans[13]
                    if (c12["dimension"] == 4 and c12["format"] == 0 and c13["dimension"] == 4 and c13["format"] == 10 and strs.get(2) == 32):
                        s2_kind = 4
                    elif (c12["dimension"] == 2 and c12["format"] == 0 and c13["dimension"] == 2 and c13["format"] == 10 and strs.get(2) == 16):
                        s2_kind = 2
                    elif (c12["dimension"] == 0 and c13["dimension"] == 1 and c13["format"] == 10 and strs.get(2) == 4):
                        s2_kind = 1
                    else:
                        continue
                    if len(sd["m_Bones"]) != len(md["m_BindPose"]):
                        continue
                    member_data.append((vc, cn, cg, sp, so, sd, md, raw, offs, uv_fmt, s2_kind))

                if len(member_data) < 2:
                    continue
                member_data.sort(key=lambda x: (-x[0], x[1]))

                batches = []
                cur = []
                cur_v = 0
                for item in member_data:
                    if cur and cur_v + item[0] > 65535:
                        if len(cur) >= 2:
                            batches.append(cur)
                        cur = []
                        cur_v = 0
                    cur.append(item)
                    cur_v += item[0]
                if len(cur) >= 2:
                    batches.append(cur)

                for batch in batches:
                    merged_bone_map = {}
                    merged_bone_pptrs = []
                    merged_bindposes = []
                    merged_hashes = []
                    merged_bone_aabbs = []
                    s0_chunks, s1_chunks, s2_chunks, idx_chunks = [], [], [], []
                    local_aabbs, smr_aabbs = [], []
                    vert_base = 0
                    valid_batch = []
                    host_mesh_tpl = None

                    for vc, cn, cg, sp, so, sd, md, raw, offs, uv_fmt, s2_kind in batch:
                        bones = sd["m_Bones"]
                        bps = md["m_BindPose"]
                        hashes = md.get("m_BoneNameHashes", [])
                        baabbs = md.get("m_BonesAABB", [])
                        s2_off = offs[2]
                        used_old = set()
                        if s2_kind == 4:
                            for v in range(vc):
                                w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, s2_off + v * 32)
                                for w, idx in ((w0, i0), (w1, i1), (w2, i2), (w3, i3)):
                                    if w > 0.0:
                                        used_old.add(idx)
                        elif s2_kind == 2:
                            for v in range(vc):
                                w0, w1, i0, i1 = struct.unpack_from("<2f2I", raw, s2_off + v * 16)
                                for w, idx in ((w0, i0), (w1, i1)):
                                    if w > 0.0:
                                        used_old.add(idx)
                        else:
                            for v in range(vc):
                                (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                                used_old.add(i0)

                        temp_add = []
                        local_remap = {}
                        bp_conflict = False
                        for old_i in sorted(used_old):
                            bpptr = bones[old_i]
                            bkey = (int(bpptr["m_FileID"]), int(bpptr["m_PathID"]))
                            bp = bps[old_i]
                            if bkey in merged_bone_map:
                                ex = merged_bindposes[merged_bone_map[bkey]]
                                if max(abs(ex[k] - bp[k]) for k in bp) > 1e-2:
                                    bp_conflict = True
                                    break
                                local_remap[old_i] = merged_bone_map[bkey]
                            else:
                                temp_add.append((old_i, bkey, bpptr, bp))
                        if bp_conflict:
                            print(f"[optimize_skinned_meshes] {bname} skelecrow skipping {cn}: bindPose mismatch > 1e-2")
                            continue

                        for old_i, bkey, bpptr, bp in temp_add:
                            new_i = len(merged_bone_pptrs)
                            merged_bone_map[bkey] = new_i
                            merged_bone_pptrs.append(copy.deepcopy(bpptr))
                            merged_bindposes.append(copy.deepcopy(bp))
                            if len(hashes) == len(bps):
                                merged_hashes.append(hashes[old_i])
                            if len(baabbs) == len(bps):
                                merged_bone_aabbs.append(copy.deepcopy(baabbs[old_i]))
                            local_remap[old_i] = new_i

                        member_s2 = bytearray(vc * 32)
                        if s2_kind == 4:
                            for v in range(vc):
                                w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, s2_off + v * 32)
                                struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, w2, w3,
                                                 local_remap[i0] if w0 > 0.0 else 0,
                                                 local_remap[i1] if w1 > 0.0 else 0,
                                                 local_remap[i2] if w2 > 0.0 else 0,
                                                 local_remap[i3] if w3 > 0.0 else 0)
                        elif s2_kind == 2:
                            for v in range(vc):
                                w0, w1, i0, i1 = struct.unpack_from("<2f2I", raw, s2_off + v * 16)
                                struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, 0.0, 0.0,
                                                 local_remap[i0] if w0 > 0.0 else 0,
                                                 local_remap[i1] if w1 > 0.0 else 0, 0, 0)
                        else:
                            for v in range(vc):
                                (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                                struct.pack_into("<4f4I", member_s2, v * 32, 1.0, 0.0, 0.0, 0.0, local_remap[i0], 0, 0, 0)

                        s0_chunks.append(raw[offs[0] : offs[0] + vc * 40])
                        if uv_fmt == 0:
                            s1_chunks.append(raw[offs[1] : offs[1] + vc * 8])
                        else:
                            # Upcast Float16 UV0 -> Float32 UV0 for canonical merged stream 1
                            uv_f32 = bytearray(vc * 8)
                            s1_off = offs[1]
                            for v in range(vc):
                                u, vv = struct.unpack_from("<2e", raw, s1_off + v * 4)
                                struct.pack_into("<2f", uv_f32, v * 8, u, vv)
                            s1_chunks.append(bytes(uv_f32))
                        s2_chunks.append(bytes(member_s2))
                        ibuf = bytes(md["m_IndexBuffer"])
                        ic = len(ibuf) // 2
                        idxs = struct.unpack(f"<{ic}H", ibuf)
                        idx_chunks.append(struct.pack(f"<{ic}H", *(x + vert_base for x in idxs)))
                        local_aabbs.append(md["m_LocalAABB"])
                        smr_aabbs.append(sd["m_AABB"])
                        if host_mesh_tpl is None:
                            host_mesh_tpl = copy.deepcopy(md)
                        vert_base += vc
                        valid_batch.append((cn, so, sd))

                    if host_mesh_tpl is None or len(valid_batch) < 2:
                        continue

                    chans = host_mesh_tpl["m_VertexData"]["m_Channels"]
                    chans[4] = {"stream": 1, "offset": 0, "format": 0, "dimension": 2}
                    chans[12] = {"stream": 2, "offset": 0, "format": 0, "dimension": 4}
                    chans[13] = {"stream": 2, "offset": 16, "format": 10, "dimension": 4}

                    vbuf = bytearray(b"".join(s0_chunks))
                    if len(vbuf) % 16 != 0:
                        vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
                    vbuf.extend(b"".join(s1_chunks))
                    if len(vbuf) % 16 != 0:
                        vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
                    vbuf.extend(b"".join(s2_chunks))
                    ibuf_all = b"".join(idx_chunks)
                    tot_idx = len(ibuf_all) // 2
                    merged_local_aabb = union_aabb(local_aabbs)
                    merged_smr_aabb = union_aabb(smr_aabbs)

                    new_tree = host_mesh_tpl
                    new_tree["m_Name"] = f"{MERGED_SKELECROW_PREFIX}{lv_groups}"
                    new_tree["m_SubMeshes"] = [{
                        "firstByte": 0, "indexCount": tot_idx, "topology": 0,
                        "baseVertex": 0, "firstVertex": 0, "vertexCount": vert_base,
                        "localAABB": copy.deepcopy(merged_local_aabb),
                    }]
                    new_tree["m_BindPose"] = merged_bindposes
                    new_tree["m_BoneNameHashes"] = merged_hashes if len(merged_hashes) == len(merged_bindposes) else []
                    new_tree["m_BonesAABB"] = merged_bone_aabbs if len(merged_bone_aabbs) == len(merged_bindposes) else []
                    new_tree["m_IndexFormat"] = 0
                    new_tree["m_IndexBuffer"] = ibuf_all
                    new_tree["m_VertexData"]["m_VertexCount"] = vert_base
                    new_tree["m_VertexData"]["m_DataSize"] = bytes(vbuf)
                    new_tree["m_LocalAABB"] = merged_local_aabb
                    new_tree["m_IsReadable"] = False
                    new_tree["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}

                    if not dry_run:
                        new_obj = copy.copy(tpl_mesh_obj)
                        new_obj.path_id = next_pid
                        new_obj.data = None
                        new_obj.save_typetree(new_tree)
                        sf.objects[next_pid] = new_obj
                        _, host_so, host_sd = valid_batch[0]
                        host_sd["m_Mesh"] = {"m_FileID": 0, "m_PathID": next_pid}
                        host_sd["m_Bones"] = merged_bone_pptrs
                        host_sd["m_AABB"] = merged_smr_aabb
                        host_so.save_typetree(host_sd)
                        for _, sib_so, sib_sd in valid_batch[1:]:
                            sib_sd["m_Enabled"] = False
                            sib_so.save_typetree(sib_sd)
                        next_pid += 1
                        modified.add(bname)

                    lv_groups += 1
                    lv_saved += len(valid_batch) - 1

        if lv_groups:
            total_groups += lv_groups
            total_draws_saved += lv_saved
            print(
                f"[optimize_skinned_meshes] Merged {bname} skelecrow: "
                f"{lv_saved + lv_groups} SMRs -> {lv_groups} (saves {lv_saved} draws/dispatches)"
            )

    return total_groups, total_draws_saved


def _merge_rig_smrs(
    bname: str,
    prefix: str,
    by_base: dict,
    modified: set,
    dry_run: bool,
    root_filter,
    child_filter,
    label: str,
) -> tuple[int, int]:
    """Generic same-material direct-child SMR merger (supports 1/2/4-bone and f16/f32 UV0)."""
    if bname not in by_base:
        return 0, 0
    _, sf = by_base[bname]

    merged_mesh_pids = set()
    for pid, obj in list(sf.objects.items()):
        if obj.type.name == "Mesh":
            d = obj.read_typetree()
            if str(d.get("m_Name", "")).startswith(prefix):
                merged_mesh_pids.add(pid)
    if merged_mesh_pids:
        referenced_merged = set()
        for obj in sf.objects.values():
            if obj.type.name == "SkinnedMeshRenderer":
                sd = obj.read_typetree()
                mp = sd.get("m_Mesh", {})
                if int(mp.get("m_FileID", 0)) == 0 and int(mp.get("m_PathID", 0)) in merged_mesh_pids:
                    referenced_merged.add(int(mp["m_PathID"]))
        if referenced_merged:
            print(f"[optimize_skinned_meshes] {bname} {label} SMRs already merged; skipping.")
            return 0, 0
        if not dry_run:
            for orphan_pid in merged_mesh_pids:
                sf.objects.pop(orphan_pid, None)

    tpl_mesh_obj = next((o for o in sf.objects.values() if o.type.name == "Mesh"), None)
    if tpl_mesh_obj is None:
        return 0, 0

    go_name = {}
    go_layer = {}
    go_comps = {}
    tr_go = {}
    go_tr = {}
    tr_children = defaultdict(list)
    comp_type = {pid: o.type.name for pid, o in sf.objects.items()}
    smr_by_go = {}

    for pid, obj in sf.objects.items():
        t = obj.type.name
        if t == "GameObject":
            d = obj.read_typetree()
            go_name[pid] = d.get("m_Name", "")
            go_layer[pid] = int(d.get("m_Layer", 0))
            go_comps[pid] = [
                int(c["component"]["m_PathID"])
                for c in d.get("m_Component", [])
                if int(c["component"].get("m_FileID", 0)) == 0
            ]
        elif t == "Transform":
            d = obj.read_typetree()
            gp = int(d["m_GameObject"]["m_PathID"])
            tr_go[pid] = gp
            go_tr[gp] = pid
            for ch in d.get("m_Children", []):
                if int(ch.get("m_FileID", 0)) == 0:
                    tr_children[pid].append(int(ch["m_PathID"]))
        elif t == "SkinnedMeshRenderer":
            d = obj.read_typetree()
            smr_by_go[int(d["m_GameObject"]["m_PathID"])] = (pid, obj, d)

    next_pid = max(sf.objects.keys()) + 1
    groups_merged = 0
    draws_saved = 0

    for gpid, nm in list(go_name.items()):
        if not root_filter(nm):
            continue
        tpid = go_tr.get(gpid, 0)
        if not tpid:
            continue

        by_key = defaultdict(list)
        for ch_tpid in tr_children.get(tpid, []):
            ch_gpid = tr_go.get(ch_tpid, 0)
            if ch_gpid not in smr_by_go:
                continue
            ch_name = go_name.get(ch_gpid, "")
            if not child_filter(nm, ch_name):
                continue
            if any(comp_type.get(cpid) in ("Animator", "MonoBehaviour") for cpid in go_comps.get(ch_gpid, [])):
                continue
            smr_pid, smr_obj, smr_d = smr_by_go[ch_gpid]
            if not smr_d.get("m_Enabled", True):
                continue
            mats = tuple((int(m["m_FileID"]), int(m["m_PathID"])) for m in smr_d.get("m_Materials", []))
            if len(mats) != 1:
                continue
            root = (int(smr_d["m_RootBone"]["m_FileID"]), int(smr_d["m_RootBone"]["m_PathID"]))
            key = (mats, root, int(smr_d.get("m_CastShadows", 0)), int(smr_d.get("m_ReceiveShadows", 0)), go_layer[ch_gpid])
            by_key[key].append((ch_name, ch_gpid, smr_pid, smr_obj, smr_d))

        for _, members in by_key.items():
            if len(members) < 2:
                continue
            member_data = []
            for cn, cg, sp, so, sd in members:
                mref = resolve_ref(sf, sd["m_Mesh"])
                if not mref or mref[0] not in by_base:
                    continue
                mobj = by_base[mref[0]][1].objects.get(mref[1])
                if mobj is None:
                    continue
                md = mobj.read_typetree()
                if (
                    md.get("m_MeshCompression", 0) != 0
                    or md.get("m_IndexFormat", 0) != 0
                    or len(md.get("m_SubMeshes", [])) != 1
                    or md["m_SubMeshes"][0].get("topology", 0) != 0
                    or len(md.get("m_Shapes", {}).get("shapes", [])) > 0
                    or md.get("m_StreamData", {}).get("size", 0) > 0
                ):
                    continue
                vd = md["m_VertexData"]
                vc = int(vd["m_VertexCount"])
                chans = vd["m_Channels"]
                raw = bytes(vd["m_DataSize"])
                offs, strs, tot = compute_streams(vd)
                if tot > len(raw) or strs.get(0) != 40:
                    continue
                c4 = chans[4]
                if c4["stream"] == 1 and c4["offset"] == 0 and c4["dimension"] == 2 and c4["format"] == 0 and strs.get(1) == 8:
                    uv_fmt = 0
                elif c4["stream"] == 1 and c4["offset"] == 0 and c4["dimension"] == 2 and c4["format"] == 1 and strs.get(1) == 4:
                    uv_fmt = 1
                else:
                    continue
                c12, c13 = chans[12], chans[13]
                if c12["dimension"] == 4 and c12["format"] == 0 and c13["dimension"] == 4 and c13["format"] == 10 and strs.get(2) == 32:
                    s2_kind = 4
                elif c12["dimension"] == 2 and c12["format"] == 0 and c13["dimension"] == 2 and c13["format"] == 10 and strs.get(2) == 16:
                    s2_kind = 2
                elif c12["dimension"] == 0 and c13["dimension"] == 1 and c13["format"] == 10 and strs.get(2) == 4:
                    s2_kind = 1
                else:
                    continue
                if len(sd["m_Bones"]) != len(md["m_BindPose"]):
                    continue
                member_data.append((vc, cn, cg, sp, so, sd, md, raw, offs, uv_fmt, s2_kind))

            if len(member_data) < 2:
                continue
            member_data.sort(key=lambda x: (-x[0], x[1]))

            batches = []
            cur = []
            cur_v = 0
            for item in member_data:
                if cur and cur_v + item[0] > 65535:
                    if len(cur) >= 2:
                        batches.append(cur)
                    cur = []
                    cur_v = 0
                cur.append(item)
                cur_v += item[0]
            if len(cur) >= 2:
                batches.append(cur)

            for batch in batches:
                merged_bone_map = {}
                merged_bone_pptrs = []
                merged_bindposes = []
                merged_hashes = []
                merged_bone_aabbs = []
                s0_chunks, s1_chunks, s2_chunks, idx_chunks = [], [], [], []
                local_aabbs, smr_aabbs = [], []
                vert_base = 0
                valid_batch = []
                host_mesh_tpl = None

                for vc, cn, cg, sp, so, sd, md, raw, offs, uv_fmt, s2_kind in batch:
                    bones = sd["m_Bones"]
                    bps = md["m_BindPose"]
                    hashes = md.get("m_BoneNameHashes", [])
                    baabbs = md.get("m_BonesAABB", [])
                    s2_off = offs[2]
                    used_old = set()
                    if s2_kind == 4:
                        for v in range(vc):
                            w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, s2_off + v * 32)
                            for w, idx in ((w0, i0), (w1, i1), (w2, i2), (w3, i3)):
                                if w > 0.0:
                                    used_old.add(idx)
                    elif s2_kind == 2:
                        for v in range(vc):
                            w0, w1, i0, i1 = struct.unpack_from("<2f2I", raw, s2_off + v * 16)
                            for w, idx in ((w0, i0), (w1, i1)):
                                if w > 0.0:
                                    used_old.add(idx)
                    else:
                        for v in range(vc):
                            (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                            used_old.add(i0)

                    temp_add = []
                    local_remap = {}
                    bp_conflict = False
                    for old_i in sorted(used_old):
                        bpptr = bones[old_i]
                        bkey = (int(bpptr["m_FileID"]), int(bpptr["m_PathID"]))
                        bp = bps[old_i]
                        if bkey in merged_bone_map:
                            ex = merged_bindposes[merged_bone_map[bkey]]
                            if max(abs(ex[k] - bp[k]) for k in bp) > 1e-2:
                                bp_conflict = True
                                break
                            local_remap[old_i] = merged_bone_map[bkey]
                        else:
                            temp_add.append((old_i, bkey, bpptr, bp))
                    if bp_conflict:
                        print(f"[optimize_skinned_meshes] {label} skipping {cn} in {nm}: bindPose mismatch > 1e-2")
                        continue

                    for old_i, bkey, bpptr, bp in temp_add:
                        new_i = len(merged_bone_pptrs)
                        merged_bone_map[bkey] = new_i
                        merged_bone_pptrs.append(copy.deepcopy(bpptr))
                        merged_bindposes.append(copy.deepcopy(bp))
                        if len(hashes) == len(bps):
                            merged_hashes.append(hashes[old_i])
                        if len(baabbs) == len(bps):
                            merged_bone_aabbs.append(copy.deepcopy(baabbs[old_i]))
                        local_remap[old_i] = new_i

                    member_s2 = bytearray(vc * 32)
                    if s2_kind == 4:
                        for v in range(vc):
                            w0, w1, w2, w3, i0, i1, i2, i3 = struct.unpack_from("<4f4I", raw, s2_off + v * 32)
                            struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, w2, w3,
                                             local_remap[i0] if w0 > 0.0 else 0,
                                             local_remap[i1] if w1 > 0.0 else 0,
                                             local_remap[i2] if w2 > 0.0 else 0,
                                             local_remap[i3] if w3 > 0.0 else 0)
                    elif s2_kind == 2:
                        for v in range(vc):
                            w0, w1, i0, i1 = struct.unpack_from("<2f2I", raw, s2_off + v * 16)
                            struct.pack_into("<4f4I", member_s2, v * 32, w0, w1, 0.0, 0.0,
                                             local_remap[i0] if w0 > 0.0 else 0,
                                             local_remap[i1] if w1 > 0.0 else 0, 0, 0)
                    else:
                        for v in range(vc):
                            (i0,) = struct.unpack_from("<I", raw, s2_off + v * 4)
                            struct.pack_into("<4f4I", member_s2, v * 32, 1.0, 0.0, 0.0, 0.0, local_remap[i0], 0, 0, 0)

                    s0_chunks.append(raw[offs[0] : offs[0] + vc * 40])
                    if uv_fmt == 0:
                        s1_chunks.append(raw[offs[1] : offs[1] + vc * 8])
                    else:
                        uv_f32 = bytearray(vc * 8)
                        s1_off = offs[1]
                        for v in range(vc):
                            u, vv = struct.unpack_from("<2e", raw, s1_off + v * 4)
                            struct.pack_into("<2f", uv_f32, v * 8, u, vv)
                        s1_chunks.append(bytes(uv_f32))
                    s2_chunks.append(bytes(member_s2))
                    ibuf = bytes(md["m_IndexBuffer"])
                    ic = len(ibuf) // 2
                    idxs = struct.unpack(f"<{ic}H", ibuf)
                    idx_chunks.append(struct.pack(f"<{ic}H", *(x + vert_base for x in idxs)))
                    local_aabbs.append(md["m_LocalAABB"])
                    smr_aabbs.append(sd["m_AABB"])
                    if host_mesh_tpl is None:
                        host_mesh_tpl = copy.deepcopy(md)
                    vert_base += vc
                    valid_batch.append((cn, so, sd))

                if host_mesh_tpl is None or len(valid_batch) < 2:
                    continue

                chans = host_mesh_tpl["m_VertexData"]["m_Channels"]
                chans[4] = {"stream": 1, "offset": 0, "format": 0, "dimension": 2}
                chans[12] = {"stream": 2, "offset": 0, "format": 0, "dimension": 4}
                chans[13] = {"stream": 2, "offset": 16, "format": 10, "dimension": 4}

                vbuf = bytearray(b"".join(s0_chunks))
                if len(vbuf) % 16 != 0:
                    vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
                vbuf.extend(b"".join(s1_chunks))
                if len(vbuf) % 16 != 0:
                    vbuf.extend(b"\x00" * (16 - (len(vbuf) % 16)))
                vbuf.extend(b"".join(s2_chunks))
                ibuf_all = b"".join(idx_chunks)
                tot_idx = len(ibuf_all) // 2
                merged_local_aabb = union_aabb(local_aabbs)
                merged_smr_aabb = union_aabb(smr_aabbs)

                new_tree = host_mesh_tpl
                new_tree["m_Name"] = f"{prefix}{groups_merged}"
                new_tree["m_SubMeshes"] = [{
                    "firstByte": 0, "indexCount": tot_idx, "topology": 0,
                    "baseVertex": 0, "firstVertex": 0, "vertexCount": vert_base,
                    "localAABB": copy.deepcopy(merged_local_aabb),
                }]
                new_tree["m_BindPose"] = merged_bindposes
                new_tree["m_BoneNameHashes"] = merged_hashes if len(merged_hashes) == len(merged_bindposes) else []
                new_tree["m_BonesAABB"] = merged_bone_aabbs if len(merged_bone_aabbs) == len(merged_bindposes) else []
                new_tree["m_IndexFormat"] = 0
                new_tree["m_IndexBuffer"] = ibuf_all
                new_tree["m_VertexData"]["m_VertexCount"] = vert_base
                new_tree["m_VertexData"]["m_DataSize"] = bytes(vbuf)
                new_tree["m_LocalAABB"] = merged_local_aabb
                new_tree["m_IsReadable"] = False
                new_tree["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}

                if not dry_run:
                    new_obj = copy.copy(tpl_mesh_obj)
                    new_obj.path_id = next_pid
                    new_obj.data = None
                    new_obj.save_typetree(new_tree)
                    sf.objects[next_pid] = new_obj
                    _, host_so, host_sd = valid_batch[0]
                    host_sd["m_Mesh"] = {"m_FileID": 0, "m_PathID": next_pid}
                    host_sd["m_Bones"] = merged_bone_pptrs
                    host_sd["m_AABB"] = merged_smr_aabb
                    host_so.save_typetree(host_sd)
                    for _, sib_so, sib_sd in valid_batch[1:]:
                        sib_sd["m_Enabled"] = False
                        sib_so.save_typetree(sib_sd)
                    next_pid += 1
                    modified.add(bname)

                groups_merged += 1
                draws_saved += len(valid_batch) - 1
                print(
                    f"[optimize_skinned_meshes] Merged {nm} {label} group #{groups_merged}: "
                    f"{len(valid_batch)} SMRs -> 1 ({vert_base} verts, {tot_idx // 3} tris, "
                    f"{len(merged_bindposes)} bones)"
                )

    return groups_merged, draws_saved


def merge_gravedigger_smrs(by_base: dict, modified: set, dry_run: bool) -> tuple[int, int]:
    """Phase 1D: Merge BOSS_GraveDigger's 18 same-material SMRs in level22 (never touch GD_Dead/Death/Intro)."""
    return _merge_rig_smrs(
        "level22",
        MERGED_GRAVEDIGGER_PREFIX,
        by_base,
        modified,
        dry_run,
        lambda nm: nm == "BOSS_GraveDigger",
        lambda _rn, _cn: True,
        "BOSS_GraveDigger",
    )


def merge_frog_smrs(by_base: dict, modified: set, dry_run: bool) -> tuple[int, int]:
    """Phase 1E: Merge FROG_BOSS_MAIN armor SMRs (17->1) and FROG_BOSS_FAT body SMRs (12->1) in level13."""
    def _frog_child(root_name: str, ch_name: str) -> bool:
        if root_name == "FROG_BOSS_MAIN":
            return ch_name.endswith(("_swampKingArmorText", "_swampKingArmorText1", "_swampKingArmorText2"))
        if root_name == "FROG_BOSS_FAT":
            return ch_name.endswith("_swampV2Text")
        return False

    return _merge_rig_smrs(
        "level13",
        MERGED_FROG_PREFIX,
        by_base,
        modified,
        dry_run,
        lambda nm: nm in ("FROG_BOSS_MAIN", "FROG_BOSS_FAT"),
        _frog_child,
        "FrogBoss",
    )


def prune_global_skinned_bones(by_base: dict, modified: set, dry_run: bool) -> dict:
    """Phase 2: Prune unused bones across all skinned Meshes and referencing SMRs."""
    smr_refs = defaultdict(list)  # (m_base, m_pid) -> list of (s_base, s_pid, s_obj, len_bones)
    other_refs = defaultdict(set)

    for bname, (_, sf) in by_base.items():
        for pid, obj in sf.objects.items():
            t = obj.type.name
            if t == "SkinnedMeshRenderer":
                d = obj.read_typetree()
                mk = resolve_ref(sf, d["m_Mesh"])
                if mk:
                    smr_refs[mk].append((bname, pid, obj, len(d["m_Bones"])))
            elif t in ("MeshFilter", "MeshCollider", "ParticleSystemRenderer"):
                d = obj.read_typetree()
                mp = d.get("m_Mesh")
                if isinstance(mp, dict):
                    mk = resolve_ref(sf, mp)
                    if mk:
                        other_refs[mk].add(t)

    stats = {
        "meshes_pruned": 0,
        "smrs_pruned": 0,
        "bones_before": 0,
        "bones_after": 0,
        "skipped_conflict": 0,
        "skipped_mismatch": 0,
        "skipped_format": 0,
    }

    for mk, refs in smr_refs.items():
        mb, mpid = mk
        if mb not in by_base:
            continue
        msf = by_base[mb][1]
        mobj = msf.objects.get(mpid)
        if mobj is None or mobj.type.name != "Mesh":
            continue
        md = mobj.read_typetree()
        bps = md.get("m_BindPose", [])
        old_nb = len(bps)
        if old_nb <= 1:
            continue

        if other_refs.get(mk):
            stats["skipped_conflict"] += 1
            continue
        if any(r[3] != old_nb for r in refs):
            stats["skipped_mismatch"] += 1
            continue
        if (
            md.get("m_MeshCompression", 0) != 0
            or md.get("m_StreamData", {}).get("size", 0) > 0
            or len(md.get("m_VariableBoneCountWeights", {}).get("m_Data", [])) > 0
        ):
            stats["skipped_format"] += 1
            continue

        vd = md["m_VertexData"]
        vc = int(vd["m_VertexCount"])
        chans = vd["m_Channels"]
        if len(chans) <= 13:
            stats["skipped_format"] += 1
            continue
        c12 = chans[12]
        c13 = chans[13]
        dim = int(c13["dimension"])
        if int(c13["format"]) != 10 or dim not in (1, 2, 4):
            stats["skipped_format"] += 1
            continue
        if dim > 1 and (int(c12["dimension"]) != dim or int(c12["format"]) != 0 or int(c12["stream"]) != int(c13["stream"])):
            stats["skipped_format"] += 1
            continue

        raw = vd["m_DataSize"]
        offs, strs, tot = compute_streams(vd)
        if tot > len(raw) or (len(raw) - tot) >= 16:
            stats["skipped_format"] += 1
            continue

        s_idx = int(c13["stream"])
        s_off = offs[s_idx]
        s_stride = strs[s_idx]
        i_off = int(c13["offset"])
        w_off = int(c12["offset"])

        # Scan used bones
        used = set()
        oob = False
        if dim == 1:
            for v in range(vc):
                (idx,) = struct.unpack_from("<I", raw, s_off + v * s_stride + i_off)
                if idx >= old_nb:
                    oob = True
                    break
                used.add(idx)
        else:
            w_fmt = f"<{dim}f"
            i_fmt = f"<{dim}I"
            for v in range(vc):
                base = s_off + v * s_stride
                ws = struct.unpack_from(w_fmt, raw, base + w_off)
                idxs = struct.unpack_from(i_fmt, raw, base + i_off)
                for w, idx in zip(ws, idxs):
                    if w > 0.0:
                        if idx >= old_nb:
                            oob = True
                            break
                        used.add(idx)
                if oob:
                    break

        if oob or not used or len(used) >= old_nb:
            continue

        used_sorted = sorted(used)
        new_nb = len(used_sorted)
        remap = {old_i: new_i for new_i, old_i in enumerate(used_sorted)}

        stats["meshes_pruned"] += 1
        stats["smrs_pruned"] += len(refs)
        stats["bones_before"] += old_nb * len(refs)
        stats["bones_after"] += new_nb * len(refs)

        if dry_run:
            continue

        buf = bytearray(raw)
        if dim == 1:
            for v in range(vc):
                pos = s_off + v * s_stride + i_off
                (idx,) = struct.unpack_from("<I", buf, pos)
                struct.pack_into("<I", buf, pos, remap[idx])
        else:
            w_fmt = f"<{dim}f"
            i_fmt = f"<{dim}I"
            for v in range(vc):
                base = s_off + v * s_stride
                ws = struct.unpack_from(w_fmt, buf, base + w_off)
                idxs = struct.unpack_from(i_fmt, buf, base + i_off)
                new_idxs = tuple(remap[idx] if w > 0.0 else 0 for w, idx in zip(ws, idxs))
                struct.pack_into(i_fmt, buf, base + i_off, *new_idxs)

        vd["m_DataSize"] = bytes(buf)
        md["m_BindPose"] = [bps[i] for i in used_sorted]
        if len(md.get("m_BoneNameHashes", [])) == old_nb:
            old_h = md["m_BoneNameHashes"]
            md["m_BoneNameHashes"] = [old_h[i] for i in used_sorted]
        if len(md.get("m_BonesAABB", [])) == old_nb:
            old_a = md["m_BonesAABB"]
            md["m_BonesAABB"] = [old_a[i] for i in used_sorted]
        mobj.save_typetree(md)
        modified.add(mb)

        for sb, spid, sobj, _ in refs:
            sd = sobj.read_typetree()
            old_bones = sd["m_Bones"]
            sd["m_Bones"] = [old_bones[i] for i in used_sorted]
            sobj.save_typetree(sd)
            modified.add(sb)

    return stats


def verify_level_bones(data_dir: str, lv_name: str, sa_name: str, prefix: str) -> None:
    """Re-load level + sharedassets from disk and verify 100% bone index safety."""
    p_lvl = os.path.join(data_dir, lv_name)
    p_sa = os.path.join(data_dir, sa_name)
    if not (os.path.isfile(p_lvl) and os.path.isfile(p_sa)):
        return
    env = UnityPy.load(p_lvl, p_sa)
    by_b = {os.path.basename(n).lower(): sf for n, sf in env.files.items() if hasattr(sf, "objects")}
    sf = by_b[lv_name]

    active_smrs = 0
    active_bones = 0
    checked_meshes = set()
    merged_rigs = 0
    for pid, obj in sf.objects.items():
        if obj.type.name != "SkinnedMeshRenderer":
            continue
        sd = obj.read_typetree()
        nb = len(sd["m_Bones"])
        if sd.get("m_Enabled", True):
            active_smrs += 1
            active_bones += nb
        mk = resolve_ref(sf, sd["m_Mesh"])
        if not mk or mk[0] not in by_b:
            continue
        mobj = by_b[mk[0]].objects.get(mk[1])
        if mobj is None:
            continue
        md = mobj.read_typetree()
        is_merged = str(md.get("m_Name", "")).startswith(prefix)
        if is_merged and sd.get("m_Enabled", True):
            merged_rigs += 1
        bps = md.get("m_BindPose", [])
        if nb > 0 and len(bps) > 0:
            if nb != len(bps):
                if is_merged:
                    raise AssertionError(f"{lv_name} merged SMR {pid} m_Bones({nb}) != Mesh {mk} m_BindPose({len(bps)})")
                continue
            if mk not in checked_meshes:
                checked_meshes.add(mk)
                vd = md["m_VertexData"]
                chans = vd["m_Channels"]
                c12, c13 = chans[12], chans[13]
                dim = int(c13["dimension"])
                if dim > 0 and int(c13["format"]) == 10:
                    offs, strs, _ = compute_streams(vd)
                    raw = vd["m_DataSize"]
                    s_off = offs[int(c13["stream"])]
                    s_stride = strs[int(c13["stream"])]
                    i_off = int(c13["offset"])
                    for v in range(int(vd["m_VertexCount"])):
                        idxs = struct.unpack_from(f"<{dim}I", raw, s_off + v * s_stride + i_off)
                        for idx in idxs:
                            assert idx < len(bps), f"OOB bone index {idx} >= {len(bps)} in {mk}"
    print(f"[optimize_skinned_meshes] Verified {lv_name}: {active_smrs} enabled SMRs ({merged_rigs} merged rigs), {active_bones} total bone slots (0 OOB indices)")


def verify_level25(data_dir: str) -> None:
    verify_level_bones(data_dir, "level25", "sharedassets25.assets", MERGED_BOSS_PREFIX)
    verify_level_bones(data_dir, "level22", "sharedassets22.assets", MERGED_REDEEMER_PREFIX)
    verify_level_bones(data_dir, "level22", "sharedassets22.assets", MERGED_GRAVEDIGGER_PREFIX)
    verify_level_bones(data_dir, "level13", "sharedassets13.assets", MERGED_FROG_PREFIX)
    verify_level_bones(data_dir, "level12", "sharedassets12.assets", MERGED_SKELECROW_PREFIX)
    verify_level_bones(data_dir, "level27", "sharedassets27.assets", MERGED_SKELECROW_PREFIX)


def main() -> int:
    ap = argparse.ArgumentParser(description="Optimize Death's Door skinned meshes (boss merge + global bone pruning)")
    ap.add_argument("data_dir", help="Staged DeathsDoor_Data directory")
    ap.add_argument("--dry-run", action="store_true", help="Report savings without writing files")
    args = ap.parse_args()

    data_dir = os.path.abspath(args.data_dir)
    if not os.path.isdir(data_dir):
        print(f"Error: directory not found: {data_dir}", file=sys.stderr)
        return 1

    # Load all level* and *.assets files (skip globalgamemanagers and resource streams)
    target_paths = []
    for fn in sorted(os.listdir(data_dir)):
        fp = os.path.join(data_dir, fn)
        if not os.path.isfile(fp):
            continue
        if fn.endswith((".resS", ".resource", ".json", ".txt", ".xml")):
            continue
        if fn.startswith("level") or fn.endswith(".assets"):
            if fn.startswith("globalgamemanagers"):
                continue
            target_paths.append(fp)

    print(f"[optimize_skinned_meshes] Loading {len(target_paths)} asset files from {data_dir}...")
    env = UnityPy.load(*target_paths)
    by_base = {}
    for full_path, sf in env.files.items():
        if hasattr(sf, "objects"):
            by_base[os.path.basename(full_path).lower()] = (full_path, sf)

    modified = set()

    # Phase 1: Merge ForestMother 16 non-vine SMRs in level25
    rigs_merged, draws_saved = merge_forest_mother_smrs(by_base, modified, args.dry_run)
    # Phase 1B: Merge Redeemer same-material SMRs in level22
    red_merged, red_saved = merge_redeemer_smrs(by_base, modified, args.dry_run)
    # Phase 1C: Merge skelecrow* static bone pile SMRs across all levels
    sk_merged, sk_saved = merge_skelecrow_smrs(by_base, modified, args.dry_run)
    # Phase 1D: Merge BOSS_GraveDigger SMRs in level22
    gd_merged, gd_saved = merge_gravedigger_smrs(by_base, modified, args.dry_run)
    # Phase 1E: Merge FROG_BOSS_MAIN armor & FROG_BOSS_FAT body SMRs in level13
    fg_merged, fg_saved = merge_frog_smrs(by_base, modified, args.dry_run)
    rigs_merged += red_merged + sk_merged + gd_merged + fg_merged
    draws_saved += red_saved + sk_saved + gd_saved + fg_saved

    # Flush & reload ALL Phase 1/1B/1C modified levels so UnityPy's reader reflects the new m_Mesh / m_Enabled
    # fields before Phase 2 calls read_typetree() + save_typetree() on shared SMRs!
    phase1_saved = False
    for lv_flush in sorted(list(modified)):
        if not args.dry_run:
            lv_path, lv_sf = by_base[lv_flush]
            tmp_path = lv_path + ".skopt.tmp"
            with open(tmp_path, "wb") as f:
                f.write(lv_sf.save())
            os.replace(tmp_path, lv_path)
            modified.discard(lv_flush)
            phase1_saved = True
            env_fresh = UnityPy.load(lv_path)
            for fp, sf in env_fresh.files.items():
                if hasattr(sf, "objects"):
                    by_base[lv_flush] = (lv_path, sf)
                    break

    # Phase 2: Prune unused bones across all levels & sharedassets
    stats = prune_global_skinned_bones(by_base, modified, args.dry_run)

    saved_bones = stats["bones_before"] - stats["bones_after"]
    pct = 100.0 * saved_bones / max(1, stats["bones_before"])
    print(
        f"[optimize_skinned_meshes] Phase 2 pruned {stats['meshes_pruned']} meshes / {stats['smrs_pruned']} SMRs: "
        f"{stats['bones_before']} -> {stats['bones_after']} bone slots (-{saved_bones}, -{pct:.1f}%) "
        f"[skipped: conflict={stats['skipped_conflict']}, mismatch={stats['skipped_mismatch']}, fmt={stats['skipped_format']}]"
    )

    if not args.dry_run and (modified or phase1_saved):
        if modified:
            print(f"[optimize_skinned_meshes] Writing {len(modified)} modified asset files...")
            for bname in sorted(modified):
                full_path, sf = by_base[bname]
                tmp_path = full_path + ".skopt.tmp"
                with open(tmp_path, "wb") as f:
                    f.write(sf.save())
                os.replace(tmp_path, full_path)
        verify_level25(data_dir)
    elif args.dry_run:
        print(f"[optimize_skinned_meshes] Dry-run complete (would modify {len(modified)} files, rigs={rigs_merged}, draws_saved={draws_saved}).")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
