#!/usr/bin/env python3
"""
Apply Unity asset optimizations to Death's Door's staged globalgamemanagers:

1. --hdr32: Switch GraphicsSettings Tier1/Tier2/Tier3 CameraHDRMode from FP16 (1)
   to R11G11B10 (2, 32-bit GL_R11F_G11F_B10F), halving HDR bandwidth on Mali GPUs.
   (Auxiliary TargetTexture/overlay cameras such as UI3D cam, UICam, and
   _ParticleTextureCam are forced to m_HDR=False under --forward-mobile so R11G11B10
   never strips their alpha channel.)
2. --no-warn-stacktrace: Disable Mono script stack-trace unwinding for Warning and Log
   messages in PlayerSettings.m_StackTraceTypes (keeping Error/Assert/Exception intact).
3. --native-res: Ensure PlayerSettings.defaultIsNativeResolution is True so UA_RENDER_SIZE
   boots cleanly without software-scaled offscreen blits.
4. --quality: Set QualitySettings baselines (pixelLightCount=4, shadowResolution=1,
   shadowDistance=140.0, softParticles=False, antiAliasing=0, textureQuality=0).
   (Per-device low/med/high runtime tiers are further refined by DD_TIER in DeathsDoorPatcher.)
5. --no-analytics: Disable UnityConnectSettings and UnityAnalyticsSettings so offline
   handhelds make zero network/DNS attempts.
6. --strip-readable: Clear unused CPU m_IsReadable flags on Texture2D (zero GetPixels/
   GetRawTextureData callers) and on local/cross-file Meshes referenced exclusively by
   plain Transform/MeshFilter/MeshRenderer GameObjects (never MeshCollider or scripts).
7. --scripting-json: Generate ScriptingAssemblies.json from MonoManager.m_AssemblyNames
   so Unity 2019.4 honors UA_MONO64_ASSEMBLIES=scripting (avoiding eager preload of
   unused .NET classlib/facade DLLs).
8. --shrink-rt: Resize persistent UI3D RenderTexture in sharedassets15.assets from
   1280x720 -> 640x360 to save ~5.5 MB VRAM and 4x UI3D fillrate.
"""
import argparse
import json
import os
import struct
import sys
import UnityPy


def patch_globalgamemanagers(
    path: str,
    hdr32: bool,
    no_warn_stacktrace: bool,
    native_res: bool,
    quality: bool,
    no_analytics: bool,
    forward_mobile: bool = False,
    no_gpu_skinning: bool = False,
) -> None:
    env = UnityPy.load(path)
    changed = False

    for obj in env.objects:
        tname = obj.type.name
        if (hdr32 or forward_mobile) and tname == "GraphicsSettings":
            tree = obj.read_typetree()
            mod = False
            for tier_key in ("m_TierSettings_Tier1", "m_TierSettings_Tier2", "m_TierSettings_Tier3"):
                ts = tree.get(tier_key)
                if not isinstance(ts, dict):
                    continue
                if hdr32 and ts.get("hdrMode") != 2:
                    old = ts.get("hdrMode")
                    ts["hdrMode"] = 2
                    print(f"[optimize_assets] {tier_key}.hdrMode: {old} -> 2 (R11G11B10)")
                    mod = True
                if forward_mobile:
                    tier_updates = {
                        "renderingPath": 1,
                        "useCascadedShadowMaps": False,
                        "enableLPPV": False,
                        "realtimeGICPUUsage": 0,
                    }
                    t_mod = []
                    for k, v in tier_updates.items():
                        if k in ts and ts[k] != v:
                            t_mod.append(f"{k}:{ts[k]}->{v}")
                            ts[k] = v
                    if t_mod:
                        print(f"[optimize_assets] {tier_key}: {', '.join(t_mod)}")
                        mod = True
            if mod:
                obj.save_typetree(tree)
                changed = True
        elif forward_mobile and tname == "PhysicsManager":
            tree = obj.read_typetree()
            mod = False
            if tree.get("m_AutoSyncTransforms"):
                tree["m_AutoSyncTransforms"] = False
                mod = True
            if tree.get("m_DefaultSolverIterations", 0) > 4:
                tree["m_DefaultSolverIterations"] = 4
                mod = True
            if "m_ReuseCollisionCallbacks" in tree and not tree.get("m_ReuseCollisionCallbacks"):
                tree["m_ReuseCollisionCallbacks"] = True
                mod = True
            # Layer 18 (Tentacle) exists exclusively on level25 ForestMother Vine_* trigger colliders
            # (DamageDiversion.OnTriggerEnter only tests CompareTag("Player")). Keep collisions with
            # Layer 0 (Default/Player), Layer 11 (PlayerBullets), and Layer 21 (Hookshot), and clear
            # Layer 8 (World) etc. so animated vine capsules never run BV4 mesh overlaps against the arena!
            mat = tree.get("m_LayerCollisionMatrix")
            if isinstance(mat, list) and len(mat) >= 32:
                keep_l18 = (1 << 0) | (1 << 11) | (1 << 21)
                new_m18 = mat[18] & keep_l18
                l18_changed = (mat[18] != new_m18)
                mat[18] = new_m18
                for j in range(32):
                    if j == 18:
                        continue
                    want_bit = (new_m18 >> j) & 1
                    cur_bit = (mat[j] >> 18) & 1
                    if cur_bit != want_bit:
                        if want_bit:
                            mat[j] |= (1 << 18)
                        else:
                            mat[j] &= ~(1 << 18)
                        l18_changed = True
                if l18_changed:
                    tree["m_LayerCollisionMatrix"] = mat
                    print(f"[optimize_assets] PhysicsManager: pruned Layer 18 (Tentacle) collision matrix -> {hex(new_m18)} (Default|PlayerBullets|Hookshot only)")
                    mod = True
            if mod:
                print("[optimize_assets] PhysicsManager: m_AutoSyncTransforms=False, m_DefaultSolverIterations=4, m_ReuseCollisionCallbacks=True")
                obj.save_typetree(tree)
                changed = True
        elif forward_mobile and tname == "TimeManager":
            tree = obj.read_typetree()
            if tree.get("Maximum Allowed Timestep", 0.0) > 0.05:
                old = tree["Maximum Allowed Timestep"]
                tree["Maximum Allowed Timestep"] = 0.05
                print(f"[optimize_assets] TimeManager.Maximum Allowed Timestep: {old:.3f} -> 0.050 (Fixed Timestep kept at {tree.get('Fixed Timestep', 0.02):.3f})")
                obj.save_typetree(tree)
                changed = True
        elif (no_warn_stacktrace or native_res or no_gpu_skinning) and tname == "PlayerSettings":
            tree = obj.read_typetree()
            mod = False
            if no_warn_stacktrace:
                st = tree.get("m_StackTraceTypes")
                if isinstance(st, list) and len(st) >= 5:
                    new_st = list(st)
                    new_st[2] = 0  # Warning -> None
                    new_st[3] = 0  # Log -> None
                    if new_st != st:
                        tree["m_StackTraceTypes"] = new_st
                        print(f"[optimize_assets] PlayerSettings.m_StackTraceTypes: {st} -> {new_st}")
                        mod = True
            if native_res and tree.get("defaultIsNativeResolution") is False:
                tree["defaultIsNativeResolution"] = True
                print("[optimize_assets] PlayerSettings.defaultIsNativeResolution: False -> True")
                mod = True
            if no_gpu_skinning and tree.get("gpuSkinning"):
                tree["gpuSkinning"] = False
                print("[optimize_assets] PlayerSettings.gpuSkinning: True -> False")
                mod = True
            if mod:
                obj.save_typetree(tree)
                changed = True
        elif no_analytics and tname == "UnityConnectSettings":
            tree = obj.read_typetree()
            mod = False
            if tree.get("m_Enabled"):
                tree["m_Enabled"] = False
                mod = True
            ua = tree.get("UnityAnalyticsSettings")
            if isinstance(ua, dict) and (ua.get("m_Enabled") or ua.get("m_InitializeOnStartup")):
                ua["m_Enabled"] = False
                ua["m_InitializeOnStartup"] = False
                mod = True
            if mod:
                print("[optimize_assets] UnityConnectSettings + UnityAnalyticsSettings disabled (offline)")
                obj.save_typetree(tree)
                changed = True
        elif quality and tname == "QualitySettings":
            tree = obj.read_typetree()
            mod = False
            qlist = tree.get("m_QualitySettings", [])
            for i, q in enumerate(qlist):
                if not isinstance(q, dict):
                    continue
                updates = {
                    "pixelLightCount": 1 if forward_mobile else 4,
                    "shadows": 0 if forward_mobile else q.get("shadows", 1),
                    "shadowResolution": 1,
                    "shadowCascades": 1,
                    "shadowDistance": 140.0,
                    "softParticles": False,
                    "antiAliasing": 0,
                    "anisotropicFiltering": 0,
                    "textureQuality": 0,
                    "realtimeReflectionProbes": False,
                    "skinWeights": 2,
                    "blendWeights": 2,
                }
                q_mod = []
                for k, v in updates.items():
                    if k in q and q[k] != v:
                        q_mod.append(f"{k}:{q[k]}->{v}")
                        q[k] = v
                if q_mod:
                    print(f"[optimize_assets] QualitySettings[{i}] ({q.get('name')}): {', '.join(q_mod)}")
                    mod = True
            if mod:
                obj.save_typetree(tree)
                changed = True

    if changed:
        tmp = path + ".tmp"
        with open(tmp, "wb") as f:
            f.write(env.file.save())
        os.replace(tmp, path)
        print(f"[optimize_assets] Updated {path}")
    else:
        print(f"[optimize_assets] {path}: already up to date")


def strip_readable_assets(data_dir: str) -> None:
    """Clear m_IsReadable on Texture2Ds and strictly static-visual Meshes across *.assets & level*."""
    safe_comps = {"Transform", "RectTransform", "MeshFilter", "MeshRenderer"}
    files = sorted(
        f for f in os.listdir(data_dir)
        if os.path.isfile(os.path.join(data_dir, f))
        and (f.endswith(".assets") or f.startswith("level"))
        and not f.endswith(".resS")
        and not f.endswith(".resource")
    )

    def resolve_ref(sf, pptr):
        fid = pptr.get("m_FileID", 0)
        pid = pptr.get("m_PathID", 0)
        if not pid:
            return None
        if fid == 0:
            return (os.path.basename(sf.name), pid)
        if 1 <= fid <= len(sf.externals):
            ext = os.path.basename(sf.externals[fid - 1].path.replace("\\", "/"))
            return (ext, pid)
        return None

    # Pass A: gather global MeshCollider refs and MeshFilter usagesafety across all files
    protected_meshes: set[tuple[str, int]] = set()
    used_mf_meshes: set[tuple[str, int]] = set()
    envs: list[tuple[str, object]] = []

    for fname in files:
        fpath = os.path.join(data_dir, fname)
        env = UnityPy.load(fpath)
        envs.append((fname, env))

        # Map component path_id -> type name, and GameObject path_id -> set of component type names
        comp_types: dict[int, str] = {}
        go_comps: dict[int, set[str]] = {}
        for obj in env.objects:
            comp_types[obj.path_id] = obj.type.name
        for obj in env.objects:
            if obj.type.name != "GameObject":
                continue
            tree = obj.read_typetree()
            ctypes = set()
            for entry in tree.get("m_Component", []):
                cp = entry.get("component", {})
                if cp.get("m_FileID", 0) == 0:
                    ctypes.add(comp_types.get(cp.get("m_PathID", 0), "Unknown"))
                else:
                    ctypes.add("ExternalComponent")
            go_comps[obj.path_id] = ctypes

        for obj in env.objects:
            tname = obj.type.name
            if tname == "MeshCollider":
                tree = obj.read_typetree()
                ref = resolve_ref(obj.assets_file, tree.get("m_Mesh", {}))
                if ref:
                    protected_meshes.add(ref)
            elif tname == "MeshFilter":
                tree = obj.read_typetree()
                ref = resolve_ref(obj.assets_file, tree.get("m_Mesh", {}))
                if not ref:
                    continue
                used_mf_meshes.add(ref)
                go_ptr = tree.get("m_GameObject", {})
                if go_ptr.get("m_FileID", 0) != 0:
                    protected_meshes.add(ref)
                    continue
                ctypes = go_comps.get(go_ptr.get("m_PathID", 0), {"Unknown"})
                if not ctypes.issubset(safe_comps):
                    protected_meshes.add(ref)

    # Pass B: clear m_IsReadable on Texture2D and safe Meshes, saving modified files atomically
    total_tex = 0
    total_tex_mb = 0.0
    total_mesh = 0
    total_mesh_mb = 0.0
    for fname, env in envs:
        changed = False
        f_tex = 0
        f_mesh = 0
        for obj in env.objects:
            tname = obj.type.name
            if tname == "Texture2D":
                tree = obj.read_typetree()
                if tree.get("m_IsReadable"):
                    sd_info = tree.get("m_StreamData", {})
                    sz = sd_info.get("size", 0) or len(tree.get("image data", b"")) or tree.get("m_CompleteImageSize", 0)
                    tree["m_IsReadable"] = False
                    obj.save_typetree(tree)
                    changed = True
                    f_tex += 1
                    total_tex += 1
                    total_tex_mb += sz / 1048576.0
            elif tname == "Mesh":
                key = (fname, obj.path_id)
                if key not in used_mf_meshes or key in protected_meshes:
                    continue
                tree = obj.read_typetree()
                if tree.get("m_IsReadable"):
                    sd_info = tree.get("m_StreamData", {})
                    vd = tree.get("m_VertexData", {})
                    ib = tree.get("m_IndexBuffer", [])
                    sz = sd_info.get("size", 0) or (len(vd.get("m_DataSize", b"")) + len(ib))
                    tree["m_IsReadable"] = False
                    obj.save_typetree(tree)
                    changed = True
                    f_mesh += 1
                    total_mesh += 1
                    total_mesh_mb += sz / 1048576.0
        if changed:
            fpath = os.path.join(data_dir, fname)
            tmp = fpath + ".tmp"
            with open(tmp, "wb") as f:
                f.write(env.file.save())
            os.replace(tmp, fpath)
            print(f"[optimize_assets] {fname}: stripped readable tex={f_tex}, mesh={f_mesh}")

    print(
        f"[optimize_assets] --strip-readable total: "
        f"{total_tex} Texture2D ({total_tex_mb:.1f} MB), {total_mesh} Mesh ({total_mesh_mb:.1f} MB)"
    )


def generate_scripting_json(ggm_path: str, data_dir: str) -> None:
    """Write ScriptingAssemblies.json from MonoManager.m_AssemblyNames for UA_MONO64_ASSEMBLIES=scripting."""
    env = UnityPy.load(ggm_path)
    names: list[str] = []
    for obj in env.objects:
        if obj.type.name == "MonoManager":
            tree = obj.read_typetree()
            raw_names = tree.get("m_AssemblyNames", [])
            managed_dir = os.path.join(data_dir, "Managed")
            names = [n for n in raw_names if os.path.exists(os.path.join(managed_dir, n))]
            break
    if not names:
        print("[optimize_assets] --scripting-json: MonoManager.m_AssemblyNames empty/missing")
        return
    out_path = os.path.join(data_dir, "ScriptingAssemblies.json")
    tmp = out_path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump({"names": names, "types": [16] * len(names)}, f, indent=2)
    os.replace(tmp, out_path)
    print(f"[optimize_assets] Wrote {out_path} ({len(names)} assemblies)")


def shrink_render_textures(data_dir: str) -> None:
    """Shrink persistent UI3D RenderTexture in sharedassets15.assets (1280x720 -> 640x360)."""
    sa15 = os.path.join(data_dir, "sharedassets15.assets")
    if not os.path.isfile(sa15):
        return
    env = UnityPy.load(sa15)
    changed = False
    for obj in env.objects:
        if obj.type.name != "RenderTexture":
            continue
        tree = obj.read_typetree()
        if tree.get("m_Name") == "UI3D" and tree.get("m_Width", 0) > 640:
            old_w, old_h = tree.get("m_Width"), tree.get("m_Height")
            tree["m_Width"] = 640
            tree["m_Height"] = 360
            obj.save_typetree(tree)
            changed = True
            print(f"[optimize_assets] sharedassets15.assets UI3D RenderTexture: {old_w}x{old_h} -> 640x360")
    if changed:
        tmp = sa15 + ".tmp"
        with open(tmp, "wb") as f:
            f.write(env.file.save())
        os.replace(tmp, sa15)


def convert_bc6h_cubemaps(data_dir: str) -> int:
    """Decode PC-only BC6H (fmt=24) Cubemaps to Mali-safe inline RGBA32 (fmt=4) with all mips."""
    try:
        import numpy as np
        import texture2ddecoder
    except ImportError:
        print("[optimize_assets] Warning: texture2ddecoder/numpy missing; skipping BC6H cubemap conversion")
        return 0

    files = sorted(
        f for f in os.listdir(data_dir)
        if os.path.isfile(os.path.join(data_dir, f))
        and (f.endswith(".assets") or f.startswith("level"))
        and not f.endswith((".resS", ".resource"))
    )
    converted = 0
    for fname in files:
        fpath = os.path.join(data_dir, fname)
        env = UnityPy.load(fpath)
        changed = False
        for obj in env.objects:
            if obj.type.name != "Cubemap":
                continue
            tree = obj.read_typetree()
            if int(tree.get("m_TextureFormat", 0)) != 24:
                continue
            w = int(tree.get("m_Width", 0))
            h = int(tree.get("m_Height", 0))
            n_faces = int(tree.get("m_ImageCount", 6))
            n_mips = int(tree.get("m_MipCount", 1))
            sd = tree.get("m_StreamData", {})
            sd_size = int(sd.get("size", 0))
            if sd_size > 0 and sd.get("path"):
                res_path = os.path.join(data_dir, os.path.basename(sd["path"].replace("\\", "/")))
                if not os.path.isfile(res_path):
                    continue
                with open(res_path, "rb") as f:
                    f.seek(int(sd["offset"]))
                    raw = f.read(sd_size)
            else:
                raw = bytes(tree.get("image data", b""))
            if not raw or w <= 0 or h <= 0 or len(raw) % n_faces != 0:
                continue

            face_src_sz = len(raw) // n_faces
            out_bytes = bytearray()
            face_dst_sz = 0
            for fi in range(n_faces):
                fraw = raw[fi * face_src_sz : (fi + 1) * face_src_sz]
                foff = 0
                mw, mh = w, h
                dst_this = 0
                for _ in range(n_mips):
                    bc_sz = max(1, (mw + 3) // 4) * max(1, (mh + 3) // 4) * 16
                    if foff + bc_sz > len(fraw):
                        break
                    # decode_bc6 outputs BGRA8 -> swizzle to RGBA8 for Unity TextureFormat.RGBA32 (4)
                    bgra = np.frombuffer(
                        texture2ddecoder.decode_bc6(fraw[foff : foff + bc_sz], mw, mh),
                        dtype=np.uint8,
                    ).reshape(mh, mw, 4)
                    rgba = bgra[:, :, [2, 1, 0, 3]].copy()
                    rgba[:, :, 3] = 255
                    b = rgba.tobytes()
                    out_bytes.extend(b)
                    dst_this += len(b)
                    foff += bc_sz
                    mw = max(1, mw // 2)
                    mh = max(1, mh // 2)
                if fi == 0:
                    face_dst_sz = dst_this
            if face_dst_sz <= 0:
                continue
            tree["m_TextureFormat"] = 4  # RGBA32 (universally supported on Mali-G31/G52)
            tree["m_CompleteImageSize"] = face_dst_sz
            tree["image data"] = bytes(out_bytes)
            tree["m_StreamData"] = {"offset": 0, "size": 0, "path": ""}
            obj.save_typetree(tree)
            changed = True
            converted += 1
            print(f"[optimize_assets] {fname}:{obj.path_id} Cubemap '{tree.get('m_Name')}': BC6H(24) -> inline RGBA32(4) {w}x{h}x{n_faces} ({n_mips} mips, {len(out_bytes)} B)")
        if changed:
            tmp = fpath + ".tmp"
            with open(tmp, "wb") as f:
                f.write(env.file.save())
            os.replace(tmp, fpath)
    return converted


def optimize_forward_mobile(data_dir: str) -> None:
    """Switch cameras to Forward, swap Standard LOD-150 first, disable HBAO boot MonoBehaviours, cap SkinnedMeshRenderer bones to 2."""
    files = sorted(
        f for f in os.listdir(data_dir)
        if os.path.isfile(os.path.join(data_dir, f))
        and (f.endswith(".assets") or f.startswith("level"))
        and not f.endswith((".resS", ".resource"))
    )

    hbao_script_ids: set[int] = set()
    shader_names: dict[tuple[str, int], str] = {}
    envs: list[tuple[str, object]] = []
    for fname in files:
        env = UnityPy.load(os.path.join(data_dir, fname))
        envs.append((fname, env))
        for obj in env.objects:
            if obj.type.name == "MonoScript":
                tree = obj.read_typetree()
                if tree.get("m_ClassName") == "HBAO":
                    hbao_script_ids.add(obj.path_id)
            elif obj.type.name == "Shader":
                tree = obj.read_typetree()
                sname = tree.get("m_ParsedForm", {}).get("m_Name") or tree.get("m_Name", "")
                if sname:
                    shader_names[(fname, obj.path_id)] = sname

    def _resolve_shader(fname: str, sf, pptr: dict) -> tuple[str, int] | None:
        fid = pptr.get("m_FileID", 0)
        pid = pptr.get("m_PathID", 0)
        if not pid:
            return None
        if fid == 0:
            return (fname, pid)
        if 1 <= fid <= len(sf.externals):
            return (os.path.basename(sf.externals[fid - 1].path.replace("\\", "/")), pid)
        return None

    swapped_shaders = 0
    fwd_cams = 0
    ldr_aux_cams = 0
    disabled_hbao = 0
    capped_smr = 0
    capped_mesh_ps = 0
    fixed_zero_denoms = 0
    fixed_stencil_queues = 0
    water_alt_refl = 0
    prefab_vlights = 0
    zero_denom_mat_floats = ("_HeightMax", "_ZMax", "_GradientPosition1", "_SecondaryFoamIntensity")
    forward_stencil_queues = {
        "InsideDoor_Mask": 2450,
        "Stencil_Stencil Mask": 2450,
        "InsideDoor_Mask Reverse": 2451,
        "ShortcutDoor_GREY": 2460,
        "ShortcutDoorMetal_GREY": 2460,
        "BullKnockerMatte": 2460,
        "BullKnockerShiny": 2460,
    }
    water_alt_refl_fixes = {
        "SwampWaterSolid_Inside": ((0.27, 0.28, 0.16, 1.0), (0.05, 0.05, 0.07, 1.0)),
        "ForestWaterSolid": ((0.27, 0.31, 0.24, 1.0), (0.05, 0.05, 0.07, 1.0)),
        "SwampWaterSolid": ((0.27, 0.31, 0.24, 1.0), (0.05, 0.05, 0.07, 1.0)),
        "SwampWaterSolid_graveyard_caves": ((0.20, 0.24, 0.18, 1.0), (0.05, 0.05, 0.07, 1.0)),
        "GrandmaWaterSolid 3": ((0.25, 0.28, 0.25, 1.0), (0.06, 0.07, 0.08, 1.0)),
        "grandmaFloorWhite_Decay": ((0.16, 0.16, 0.16, 1.0), (0.08, 0.08, 0.09, 1.0)),
        "grandmaFloor_Decay": ((0.12, 0.12, 0.13, 1.0), (0.06, 0.06, 0.07, 1.0)),
    }

    for fname, env in envs:
        changed = False
        is_level = fname.startswith("level")
        mesh_ps_gos: set[int] = set()
        for obj in env.objects:
            if obj.type.name == "ParticleSystemRenderer":
                ptree = obj.read_typetree()
                if ptree.get("m_RenderMode") == 4:
                    mesh_ps_gos.add(ptree["m_GameObject"]["m_PathID"])
        for obj in env.objects:
            tname = obj.type.name
            if tname == "ParticleSystem":
                tree = obj.read_typetree()
                gid = tree.get("m_GameObject", {}).get("m_PathID", 0)
                if gid in mesh_ps_gos:
                    im = tree.get("InitialModule")
                    if isinstance(im, dict) and im.get("maxNumParticles", 0) > 24:
                        im["maxNumParticles"] = 24
                        obj.save_typetree(tree)
                        capped_mesh_ps += 1
                        changed = True
            elif tname == "Shader":
                tree = obj.read_typetree()
                pf = tree.get("m_ParsedForm", {})
                nm = pf.get("m_Name", "")
                if nm in ("Standard", "Standard (Specular setup)"):
                    subs = pf.get("m_SubShaders", [])
                    if len(subs) >= 2 and subs[0].get("m_LOD") == 300 and subs[1].get("m_LOD") == 150:
                        subs[0], subs[1] = subs[1], subs[0]
                        pf["m_SubShaders"] = subs
                        tree["m_ParsedForm"] = pf
                        obj.save_typetree(tree)
                        swapped_shaders += 1
                        changed = True
                        print(f"[optimize_assets] {fname}: swapped '{nm}' SubShader LOD-150 before LOD-300")
            elif tname == "Camera":
                tree = obj.read_typetree()
                cmod = False
                if tree.get("m_RenderingPath") != 1:
                    tree["m_RenderingPath"] = 1
                    cmod = True
                if tree.get("m_AllowMSAA"):
                    tree["m_AllowMSAA"] = False
                    cmod = True
                has_rt = tree.get("m_TargetTexture", {}).get("m_PathID", 0) != 0
                clear_flags = tree.get("m_ClearFlags", 0)
                if (has_rt or clear_flags in (3, 4)) and tree.get("m_HDR"):
                    tree["m_HDR"] = False
                    cmod = True
                    ldr_aux_cams += 1
                    print(f"[optimize_assets] {fname}:{obj.path_id} Camera m_HDR True -> False (rt={has_rt}, clearFlags={clear_flags})")
                if cmod:
                    obj.save_typetree(tree)
                    fwd_cams += 1
                    changed = True
            elif is_level and tname == "MonoBehaviour" and hbao_script_ids:
                raw = bytearray(obj.get_raw_data())
                if len(raw) >= 28:
                    _, _, en, _, sc_pid = struct.unpack_from("<iqIiq", raw, 0)
                    if sc_pid in hbao_script_ids and (en & 0xFF) == 1:
                        struct.pack_into("<I", raw, 12, 0)
                        obj.set_raw_data(bytes(raw))
                        disabled_hbao += 1
                        changed = True
            elif tname == "SkinnedMeshRenderer":
                tree = obj.read_typetree()
                # Set SkinQuality.Auto (0) so QualitySettings.skinWeights controls 1/2/4 bones per tier
                if tree.get("m_Quality", 0) != 0:
                    tree["m_Quality"] = 0
                    obj.save_typetree(tree)
                    capped_smr += 1
                    changed = True
            elif tname == "Material":
                tree = obj.read_typetree()
                mname = tree.get("m_Name", "")
                floats = tree.get("m_SavedProperties", {}).get("m_Floats")
                mmod = False
                if mname in forward_stencil_queues:
                    want_rq = forward_stencil_queues[mname]
                    old_rq = int(tree.get("m_CustomRenderQueue", -1))
                    if old_rq != want_rq:
                        tree["m_CustomRenderQueue"] = want_rq
                        mmod = True
                        fixed_stencil_queues += 1
                        print(f"[optimize_assets] {fname}: '{mname}' renderQueue {old_rq} -> {want_rq}")
                else:
                    sref = _resolve_shader(fname, obj.assets_file, tree.get("m_Shader", {}))
                    sname = shader_names.get(sref, "") if sref else ""
                    old_rq = int(tree.get("m_CustomRenderQueue", -1))
                    if sname == "Custom/Dissolve Keyhole Mask" and old_rq == -1:
                        tree["m_CustomRenderQueue"] = 2450
                        mmod = True
                        fixed_stencil_queues += 1
                        print(f"[optimize_assets] {fname}: '{mname}' ({sname}) renderQueue -1 -> 2450")
                    elif sname in ("Stencil/Stencil Render Keyhole", "Stencil/Stencil Render Keyhole Z") and old_rq == -1:
                        tree["m_CustomRenderQueue"] = 2460
                        mmod = True
                        fixed_stencil_queues += 1
                        print(f"[optimize_assets] {fname}: '{mname}' ({sname}) renderQueue -1 -> 2460")
                if isinstance(floats, list):
                    for idx, entry in enumerate(floats):
                        if len(entry) >= 2 and entry[0] in zero_denom_mat_floats and entry[1] == 0.0:
                            floats[idx] = (entry[0], 0.001)
                            mmod = True
                            fixed_zero_denoms += 1
                elif isinstance(floats, dict):
                    for k in zero_denom_mat_floats:
                        if floats.get(k) == 0.0:
                            floats[k] = 0.001
                            mmod = True
                            fixed_zero_denoms += 1
                if mname in water_alt_refl_fixes:
                    day_rgba, night_rgba = water_alt_refl_fixes[mname]
                    colors = tree.get("m_SavedProperties", {}).get("m_Colors")
                    w_fixed = False
                    def _is_black(c):
                        return isinstance(c, dict) and c.get("r", 0.0) <= 0.001 and c.get("g", 0.0) <= 0.001 and c.get("b", 0.0) <= 0.001
                    def _mk_col(rgba):
                        return {"r": rgba[0], "g": rgba[1], "b": rgba[2], "a": rgba[3]}
                    if isinstance(colors, list):
                        for idx, entry in enumerate(colors):
                            if len(entry) >= 2 and entry[0] == "_AltReflectionColor" and _is_black(entry[1]):
                                colors[idx] = (entry[0], _mk_col(day_rgba))
                                w_fixed = True
                            elif len(entry) >= 2 and entry[0] == "_AltReflectionColorNight" and _is_black(entry[1]):
                                colors[idx] = (entry[0], _mk_col(night_rgba))
                                w_fixed = True
                    elif isinstance(colors, dict):
                        if "_AltReflectionColor" in colors and _is_black(colors["_AltReflectionColor"]):
                            colors["_AltReflectionColor"] = _mk_col(day_rgba)
                            w_fixed = True
                        if "_AltReflectionColorNight" in colors and _is_black(colors["_AltReflectionColorNight"]):
                            colors["_AltReflectionColorNight"] = _mk_col(night_rgba)
                            w_fixed = True
                    if w_fixed:
                        mmod = True
                        water_alt_refl += 1
                        print(f"[optimize_assets] {fname}: '{mname}' _AltReflectionColor -> {day_rgba[:3]} (night {night_rgba[:3]})")
                if mmod:
                    obj.save_typetree(tree)
                    changed = True
            elif fname in ("sharedassets9.assets", "sharedassets13.assets") and tname == "Light":
                tree = obj.read_typetree()
                if tree.get("m_Type") == 2 and tree.get("m_Range", 0.0) <= 16.0 and tree.get("m_RenderMode", 0) == 0:
                    tree["m_RenderMode"] = 2
                    obj.save_typetree(tree)
                    prefab_vlights += 1
                    changed = True

        if changed:
            fpath = os.path.join(data_dir, fname)
            tmp = fpath + ".tmp"
            with open(tmp, "wb") as f:
                f.write(env.file.save())
            os.replace(tmp, fpath)

    bc6_converted = convert_bc6h_cubemaps(data_dir)
    print(
        f"[optimize_assets] --forward-mobile total: "
        f"shaders_lod150={swapped_shaders}, forward_cams={fwd_cams}, "
        f"ldr_aux_cams={ldr_aux_cams}, "
        f"hbao_disabled={disabled_hbao}, smr_bone2={capped_smr}, "
        f"mesh_ps_capped={capped_mesh_ps}, "
        f"zero_denom_mats={fixed_zero_denoms}, bc6_cubemaps={bc6_converted}, "
        f"stencil_queues={fixed_stencil_queues}, water_alt_refl={water_alt_refl}, "
        f"prefab_vlights={prefab_vlights}"
    )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("globalgamemanagers", help="Path to staged globalgamemanagers")
    ap.add_argument("--hdr32", action="store_true")
    ap.add_argument("--no-warn-stacktrace", action="store_true")
    ap.add_argument("--native-res", action="store_true")
    ap.add_argument("--quality", action="store_true")
    ap.add_argument("--no-analytics", action="store_true")
    ap.add_argument("--strip-readable", action="store_true")
    ap.add_argument("--scripting-json", action="store_true")
    ap.add_argument("--shrink-rt", action="store_true")
    ap.add_argument("--forward-mobile", action="store_true")
    ap.add_argument("--no-gpu-skinning", action="store_true")
    args = ap.parse_args()
    data_dir = os.path.dirname(os.path.abspath(args.globalgamemanagers))
    patch_globalgamemanagers(
        args.globalgamemanagers,
        args.hdr32,
        args.no_warn_stacktrace,
        args.native_res,
        args.quality,
        args.no_analytics,
        args.forward_mobile,
        args.no_gpu_skinning,
    )
    if args.strip_readable:
        strip_readable_assets(data_dir)
    if args.shrink_rt:
        shrink_render_textures(data_dir)
    if args.forward_mobile:
        optimize_forward_mobile(data_dir)
    if args.scripting_json:
        generate_scripting_json(args.globalgamemanagers, data_dir)
    return 0


if __name__ == "__main__":
    sys.exit(main())
