# Death's Door — ARM64 PortMaster Port

Native 64-bit ARM (`aarch64`) Linux PortMaster packaging and runtime patcher for **Death's Door** (GOG Windows `v1.1.5 / 50052`, Unity `2019.4.29f1` Mono `.NET 4.x`, Wwise `2019.2` `v135`), built on [`wild1walker/portmaster-unity`](https://github.com/wild1walker/portmaster-unity).

> **No game data is included in this repository.** Supply your own legally purchased GOG Windows installer (`setup_deaths_door_1.1.5_(50052).exe`) or extracted game directory to build the PortMaster package locally.

## Screenshots

| Anbernic RG Vita PRO (`1920×1080`) | TrimUI Smart Pro S (`1280×720`) |
| --- | --- |
| ![RG Vita PRO](docs/screenshots/rgvitapro.png) | ![TrimUI Smart Pro S](docs/screenshots/tsps.png) |

| R36S (`640×480` 4:3) | Anbernic H700 (`640×480` 4:3) |
| --- | --- |
| ![R36S](docs/screenshots/r36s.png) | ![H700](docs/screenshots/h700.png) |

## Technical Overview

- **Runtime:** Official Unity `2019.4.29f1` ARM64 Android IL2CPP player paired with cross-compiled ARM64 `unity-2019.4-mbe` Mono (`libmonobdwgc-2.0.so`, `glibc 2.31` ABI) + Boehm GC thread-exit fix (`thread-exit-2019.4.patch`).
- **Audio (Wwise `2019.2` / bank version `135`):** `wwise-v135-v145.patch` enables `pmu wwise` conversion of `Init.bnk` + `Player.bnk` + 206 `.wem` files into `Player.uaww.pak` (`221.4 MB`, `2,130/2,130` Vorbis streams verified, `0` media errors).
- **Shaders & Color Space:** `263/269` DX11 shaders translated to OpenGL ES `3.00` (`0` runtime shader errors), `73` shaders patched (`1,589` exact-byte-length replacements in `tools/audit_gles3_assets.py`: PPv2 & `Shader Forge/blurPanel` Y-flips including `Post Process Mark/Fog`, `51` SpecCube `log2` NaN clamps, and `2` `dot()->log2()` NaN clamps in `Marc Sureda/StylizedWater` and `Unlit/SpecialFX/Liquid`), and Unity Linear color space (`m_ActiveColorSpace=1`) presented via native Wayland sRGB or KMSDRM `GL_SRGB8_ALPHA8` offscreen FBO + exact OETF shader (`srgb-present.patch`).
- **Textures, Meshes & Assets:** `670` textures compressed `1,468 MB → 217 MB` (`0.5×` ASTC `6×6`; `1.0×` ASTC `4×4` for SDF fonts, `control_icon_*` button atlases, LUTs, and 1D toon ramps), with `tools/patches/texcodec-straight-alpha.patch` fixing `54` darkened straight-alpha textures during downscaling. `tools/decimate_static_meshes.py` (backed by `tools/qem_decimate.c`) runs offline QEM static mesh decimation, box-plank replacements (`-90%`), and `Cloud` `ParticleSystemRenderer` decimation (`230t → 48t`). `tools/batch_static_meshes.py` performs an offline spatial-chunk static mesh merge (`48m` world-space XZ cells, GPU-only `m_IsReadable=False`, `24–32 B/vert` Float16 normals/UVs, `UInt16` indices, mirrored-transform winding/normal/tangent handling, `GameRoom`/`_CONTENTS` scope isolation, `MonoBehaviour` `PPtr` safety scan, and dead leaf sibling GO deactivation), collapsing **`51,153` static draw calls** into `4,855` chunks across all 30 levels (including **`1,052 → 113` chunks** in `level25` / Grove of Spirits & Demonic Forest Spirit boss arena, and **`857 → 21` chunks** in `level0` / Hall of Doors). `tools/optimize_skinned_meshes.py` performs offline skinned-mesh optimization across all 30 levels & `sharedassets*`: (1) merges same-material, same-armature boss SMRs including `forest_mother` (`15–16 → 1` on `headMother`, keeping the 4 `Vine_*` SMRs separate and disabled siblings intact for `DamageableBoss.mesh` null-safety), `Redeemer`, `BOSS_GraveDigger` (`18 → 1`), `FROG_BOSS_MAIN` armor (`16 → 1`), `FROG_BOSS_FAT` (`12 → 1`), and `skelecrow`, and (2) prunes unused bones globally across **732 skinned meshes / 12,493 SMRs** (`705,865 → 104,656` bone slots, **`-85.2%`**, cutting `UnityMain` skinning CPU `17.8% → 5.9%`, **`-5.4 ms/frame`**, and shrinking `deathsdoor.apk` by `9.3 MB`). `tools/optimize_assets.py` enforces the mobile **Forward `LOD-150` `BRDF3` pipeline** (`--forward-mobile`, replacing 4-MRT `DeferredShading`), disables boot `HBAO`, resets `SkinnedMeshRenderer` quality to `SkinQuality.Auto` (`14,148` SMRs so per-tier `QualitySettings.skinWeights` takes effect), enforces 32-bit `R11G11B10` HDR on main cameras while forcing `m_HDR=False` on auxiliary RT/overlay cameras (`UI3D cam`, `UICam`, `_ParticleTextureCam` — preventing `R11G11B10`'s 0-alpha buffer from turning Pause Menu `WEAPONS`/`SHINY THINGS` tabs black or stripping `ParticeTex` alpha), decodes `2` PC-only BC6H cubemaps to inline RGBA32, sets Forward-mode stencil render queues (`2450`/`2451`/`2460` across `ShortcutDoor`, `InsideDoor_Mask`, `BullKnocker*`, and `SoulAbsorb` `Keyhole`/`Eye*`/`Plane`), restores non-black `_AltReflectionColor` fallbacks on `5` water materials and `2` Ceramic Manor decayed floor materials (`grandmaFloorWhite_Decay`, `grandmaFloor_Decay`), marks prefab point lights `ForceVertex`, configures `PhysicsManager` (`m_AutoSyncTransforms=False`, `4` solver iterations, `m_ReuseCollisionCallbacks=True`, and prunes `Layer 18: Tentacle` collision matrix to `Default|PlayerBullets|Hookshot` only (`0x200801`) so animated boss vines never test BV4 mesh overlaps against static `Layer 8: World` arena geometry), sets `Maximum Allowed Timestep = 0.05s`, strips `161.8 MB` of unused CPU `m_IsReadable` copies (`29` textures / `4,484` static meshes), shrinks the persistent `UI3D` `RenderTexture` (`1280×720 → 640×360`), disables offline Unity Analytics (`net_call_attempts: 0`), and emits `ScriptingAssemblies.json` (`UA_MONO64_ASSEMBLIES=scripting`).
- **Managed Patches (`tools/DeathsDoorPatcher`):**
  - Stubs `16` GOG Galaxy methods, adds `22` Wwise SWIG `CopyTo()` null-guards, neutralizes `Screen.SetResolution()`, silences `Buttons.DebugLogging()`, strips `1,038` non-error `Debug.Log`/`LogWarning`/`LogFormat` calls across `Assembly-CSharp.dll` (folding `597` `Box`/`String.Concat` GC allocations, eliminating `ForestSpirit start conga` combat spam) + sets `Debug.unityLogger.filterLogType = LogType.Error` (`DD_DEBUG_LOG=1` to restore), releases duplicate `_PLAYER` CJK SDF atlases and visual mesh CPU copies (`UploadMeshData(true)`) on scene settle, fixes `InControl.dll` Android triggers (`Analog 6/7`), disables `UnityKeyboardProvider`, and patches `TMP_SpriteAsset.{Awake,UpdateLookupTables}` in `Unity.TextMeshPro.dll` to auto-scale `GlyphRect` on downscaled button icon atlases.
  - **Forward lighting batching, LOD & present pipelining:** `DDPortRuntime.ApplyTier()` sets `GraphicsDeviceSettings.waitForPresentSyncPoint = EndFrame`, `pixelLightCount = 0` (`low`) / `1` (`med`) / `2` (`high`), `lodBias = 0.5 / 0.7 / 1.0`, `maximumLODLevel = 1 / 0 / 0`, `particleRaycastBudget = 4 / 16 / 64`, `shadowDistance = 45m / 60m / 95m`, forces `Directional` lights to `ForcePixel` and `Point`/`Spot` lights to `ForceVertex` (`VERTEXLIGHT_ON` `Shade4PointLights`) on `low` tier (eliminating `FORWARDADD` draw doubling), and injects on-demand `FogRenderer.GetCameraFlags()` + direct `depthTextureMode =` assignment in `PostProcessLayer.SetLegacyCameraFlags()`.
  - **Post-processing & Switch culling:** Caches `DDPortRuntime.IsHighTier()` and `DDPostProcessCache` (`Bloom`/`Grain` checks) to eliminate per-frame `getenv()` P/Invokes, throttles `ColorGradingRenderer.RenderHDRPipeline2D()` LUT baking and `GetCurveTexture().Apply()` to every 8th frame and `PostProcessManager.UpdateSettings()` volume blending 4× on `low`/`med` tier (running immediately on new `PostProcessLayer`/scene changes), disables `Bloom`/`Grain` on `low`/`med` (fast Bloom diffusion cap `≤ 3.0` on `high`), and enables Acid Nerve's built-in Switch/low-end culling (`2,138` `HardwareDisabler`, `680` `HardwareLight`, `DynamicBone` `30 Hz` + distant disable).
  - **CPU, frustum-culling & heavy-arena / boss optimizations (`UnityMain`):** Scans all scene objects including inactive rooms and boss hierarchies (`Resources.FindObjectsOfTypeAll` + `scene.IsValid()`). Sets `Camera.eventMask = 0` on all cameras (eliminating desktop `SendMouseEvents` raycasts), normalizes `SkinnedMeshFixer.fixMeshesBounds()` by `rootBone.lossyScale` (fixing Blender's `100×–254×` rig scale inflating world AABBs to `2–5 km` across `2,132` bones in `lvl_HallOfDoors`), enables `AnimatorCullingMode.CullCompletely` & `updateWhenOffscreen = false` on non-player rigs, disables unused `GraphicRaycaster`s, converts Betty's lair wide `_LightSource*` spotlights to directional (restoring warm bronze disc lighting on `coatBase`), updates `ShortcutDoor.Anim_DoorClosed()` queue (`2000 → 2460`) for Forward stencil ordering, enables Redeemer focus mode, idle-disables hidden `ButtonPrompt` + `Canvas` pairs, `LocTextTMP` (preserving `private bool done` serialization layout with `ResetForPort()`), `LanguageFontSize`, `NPCSpeechBubble`, `UIFlash`, unfocused `UIButton`/`UIAction`, `ButtonPromptArea`, `NPCCharacter`, and `LookAtIK`, and throttles/distance-culls `GroundSensor`, `RippleSpawner`, `KillKey`, `LightDistanceControl`, `PointOfInterest`, `LevelChunk`, `ForestSpirit` (`4×` idle, `2×` active on `low`/`med`), `ForestSpiritController.updateCulling()` (`8×`, `50 Hz → ~6 Hz`), `CookieGenerator` (downscales `1024×1024` light-cookie `RenderTexture` → `256×256` and throttles `OnRenderObject` blit `3×` on `low`/`med`, eliminating Pass 2 `1024×1024` and cutting peak UMA VRAM `-47 MB`), `SineFloat`, `HookshotPost`, `DoorSecretGlow`, `Pulser`, `Shine`, and `HallCrow`. On `low` tier (`DD_FULL_DECOR=1` to restore), also sets `QualitySettings.skinWeights = SkinWeights.OneBone` (overridable via `DD_SKIN_WEIGHTS=2`, while preserving `SkinQuality.Bone2` on the Player crow), caps `Time.maximumDeltaTime = 0.04f` (keeping authentic `50 Hz` `Time.fixedDeltaTime = 0.02f`), switches all non-Player `Rigidbody`s to `CollisionDetectionMode.Discrete` (eliminating continuous CCD sweeps on `_FORESTMOTHER_BOSS`'s animated tentacle colliders & 494+ enemies), thins `_FORESTMOTHER_BOSS` `DamageDiversion` `Vine_*` trigger `CapsuleCollider`s `64 → 24` (`6`/vine at `2.45×` height for gap-free coverage), halves `ObjectRing.count` (`12 → 6` runtime-spawned boss base-leaf Animators/SMRs), disables non-Player `AILookAtIK`/`LookAtIK` solvers (including `_FORESTMOTHER_BOSS`'s 139-bone rig), disables secondary `ForestSpirit` petal SMRs (`SmallPetals`/`TinyPetals`/`BigPetals_skirt`), thins non-interactable spectator `ForestSpirit`s to 25% (~11 cheering arena spectators), culls collider-less micro-decor (`smallRock`, `treeRopeAround`, `Mushroom1`/`Mushroom2`, 75% `floorPlantLeaf`/`plantPotLeaf`, 50% `BushStatic`), thins boss `VineParticles` 15→1 (`maxParticles <= 3`), and caps `SlamParticle <= 6` and other non-player `ParticleSystem.main.maxParticles <= 8` (cutting `Job.Worker` 3D `Cloud` mesh-particle CPU load ~70%).
- **Runtime Tuning (`port.env`):** Enables `UA_GL_DSCLEAR=1`, `UA_GL_DSINVAL=1`, `UA_JIT_WARM=1`, `-job-worker-count 2` on `low`/`med`, and lowers `UA_WWISE_VOICES` to `10` (`low`) / `16` (`med`) / `32` (`high`) (cutting boss-fight Wwise CPU mix from `24.3%` to `14.6%` with `0` dropouts).
- **Fast Clean Exit & Input Polling (`exit-hotkey.patch`):** `UA_EXIT_HOTKEY` handles `START+(SELECT|GUIDE)` via both SDL GameController and direct Linux `/dev/input/event*` `EVIOCGKEY` polling (immune to mismatched CRC16 `GO-Super Gamepad` mappings), flushes caches and restores fbdev before `_exit(0)`, and gates `input.req` polling (`enoent_spam: []`).

## Build Instructions

Prerequisites: Linux host with `.NET 8 SDK`, `Cargo`/`Rust`, `Docker` (for ARM64 `ua_host` and Mono cross-builds if not prebuilt), `innoextract`, and Python 3 with `UnityPy` and `lz4`.

```bash
./build.sh --game "/path/to/setup_deaths_door_1.1.5_(50052).exe"
```

You can also point `--game` at an already-extracted `DeathsDoor` directory, override the output folder with `--out <dir>`, pass prebuilt ARM64 runtimes with `--prebuilt <dir>`, or reuse an existing `portmaster-unity` checkout with `--pmunity <dir>`.

Copy `out/portmaster/Deaths Door.sh` and `out/portmaster/deathsdoor/` to your handheld's `ports/` directory.

## Verified QA Metrics (`portmaster-bench`)

Tested sequentially in headless QEMU + VirGL with `PM_MALI_STRICT=1` across all 4 calibrated CFW profiles (`lvl_HallOfDoors`, plus extended `v1.3.0` (`v7.1`) Grove of Spirits + Demonic Forest Spirit boss verification on `r36s-archr` and `zram=0` Grove verification on `h700-muos`).

| Metric | RG Vita PRO (`rgvitapro-rocknix`) | TrimUI Smart Pro S (`tsps-spruce`) |
| --- | --- | --- |
| Display / Backend | `1920×1080` Wayland sRGB | `1280×720` KMSDRM + sRGB FBO |
| Tier / Render | `high`, `960×540` (Bloom + Med shadows) | `med`, `854×480` (Bloom/shadows off) |
| Gameplay FPS (v1 → v4) | `13.9` → `18.6` VM (`33.5–39.2` est. HW) | `10.7–13.8` → `15.8–19.6` VM (`18.6–23.1` est. JIT) |
| Draws / FBO Switches | `461.1` draws / `7.1` FBO (was `21.0`) | `286.1–292.4` draws / `5.1` FBO (was `16.0`) |
| Textures / UMA | `76.3 MB` tex / `172.7 MB` (peak `207.3 MB`) | `28.3 MB` tex / `111.3–116.6 MB` (peak `126.9 MB`) |
| HW Free RAM Est. | `2,449.7 MB` (`uma_oom_risk: false`) | `240.1–248.8 MB` (`uma_oom_risk: false`) |
| Errors / Exit | `0` shader/net/ENOENT, `hotkey_exit_ok: true` | `0` shader/net/ENOENT, `hotkey_exit_ok: true` |

| Metric | R36S (`r36s-archr`) | Anbernic H700 (`h700-muos`) |
| --- | --- | --- |
| Display / Backend | `640×480` 4:3 KMSDRM | `640×480` 4:3 KMSDRM |
| Tier / Render | `low`, `480×360` (Bloom/shadows off) | `low`, `480×360` (Bloom/shadows off) |
| Title FPS (v1.3.0) | **`65.1–66.4` avg / `73.6` max** (`p99 31.5 ms`, `5.1` FBO) | **`59.8` avg / `60.4` max** (`p99 28.5 ms`, `5.0` FBO) |
| Gameplay FPS (v1 → v1.3.0) | `15.9` → `35.2` avg / `39.7` max Hall; **`47.0` avg / `57.0` max Grove** (`min 33.9`, `p99 36.1 ms`, was `22.0`); **`23.5–26.1` avg / `27.4–39.6` max Demonic Forest Spirit Boss** (`p99 61.5–66.8 ms` steady, down from `73–89 ms` in `v1.2.0` / `251 ms` in `v1.1.0`; real RK3326 silicon runs higher due to QEMU `TCG_SMC_JIT_BIAS`) | `15.8` → **`57.9` avg / `60.1` max** Hall; **`43.1` avg / `60.3` max Grove** (`p99 40.1 ms` incl. load) |
| Draws / FBO Switches | `70–92` Hall / **`119.5` Grove** (was `380`) / **`169.7–192.3` Boss** (was `212–239` in `v1.2.0`, `460` in `v1.1.0`; **`5` passes**, `5.5` FBO) | **`94–117` draws** / `5.0–5.3` FBO (was `140.1` / `16.0`) |
| Textures / UMA | `21.3 MB` tex / `58.6–65.4 MB` live (**peak `94.4 MB`**, down from `141.3 MB`, `-46.9 MB`) | `21.3 MB` tex / `58.6 MB` live (**peak `94.3 MB`**, down from `119.4 MB`) |
| HW Free RAM Est. | `288.6–299.6 MB` (`zram_thrash_risk: false` in gameplay) | `254 MB` free (`0 MB` ZRAM, `0` OOM kills, `uma_oom_risk: false`) |
| Errors / Exit | `0` shader/net/ENOENT, `evdev` `hotkey_exit_ok: true` | `0` shader/net/ENOENT, `GUIDE+START` `hotkey_exit_ok: true` |

### Real-Hardware R36S All-12-Bosses Benchmarks (`v1.4.0` / `v1.4.1`)

Verified steady FPS on physical **R36S** (`640×480`, `low` tier, `0` managed exceptions):

| Boss | ID | Steady FPS |
| --- | --- | --- |
| Old Crow | `oldcrow` | `59.3–60.0` |
| Guardian of the Door | `servant` | `50.4–51.6` |
| Witch of Urns | `grandma` | `43.0–51.1` |
| Lord of Doors Phase 2 — Betty Arena | `lod2_betty` | `46.1–47.0` |
| Betty | `betty` | `36.4–46.8` |
| Lord of Doors Phase 1 | `lod1` | `38.4–46.5` |
| Grey Crow / Gravedigger | `gravedigger` | `38.5–45.8` |
| Redeemer | `redeemer` | `36.9–37.9` |
| Demonic Forest Spirit | `forest` | `33.6–37.2` |
| Lord of Doors Phase 2 — Forest Arena | `lod2_forest` | `32.6–41.7` |
| Lord of Doors Phase 2 — Garden Arena | `lod2_garden` | `31.4–37.3` |
| Frog King | `frog` | `30.1–37.1` |

### Known Limitations & Performance Notes

- **TrimUI Smart Pro S (`med` tier):** `tsps-spruce` currently runs `med` tier with `pixelLightCount=1` and `854×480` render, giving `15.8–19.6` VM (`18.6–23.1` est. HW JIT, `286–292` draws) vs `30+ FPS` on `low` tier (`r36s`/`h700`). Setting `DD_TIER=low` in `port.env` switches `tsps` to `ForceVertex` point/spot lighting if higher FPS is preferred over per-pixel point lights.
- **ZRAM bursts on scene transitions:** On 1 GB ZRAM profiles (`r36s-archr`, `tsps-spruce`), brief paging spikes occur during scene loads and settle cleanly to `zram_thrash_risk: false` in steady gameplay & boss combat. `h700-muos` (`0 MB` ZRAM) runs with `0` OOM kills.
- **KMSDRM TBDR / shader warmup:** First entry into new rooms compiles GLES programs once (cached persistently in `ua_progcache` for subsequent launches).

## Controls

| Action | Button |
| --- | --- |
| Move (or D-Pad via `UA_DPAD_STICK=auto`) | Left Stick / D-Pad |
| Melee Attack (Light / Heavy) | `X` / `R2` |
| Roll / Dodge & Confirm | `A` |
| Interact / Advance Dialogue | `A` (Xbox) / `B` (Nintendo) |
| Aim & Fire Ranged Bow / Magic | Hold `L2` + Left Stick |
| Exit Port Cleanly | `SELECT + START` (or `GUIDE + START`) |

## Runtime Overrides (`deathsdoor/port.env`)

`port.env` detects available RAM and CPU architecture (`CPU part` `0xd03`/`0xd04` vs `0xd05`+) automatically. Override any setting before launch or inside `deathsdoor/port.env`:

| Variable | Effect |
| --- | --- |
| `DD_TIER` | `low`, `med`, or `high` graphics/memory preset |
| `UA_RENDER_SIZE` | Internal render size (e.g. `480x360`, `854x480`, `960x540`) |
| `DD_PIXEL_LIGHTS` | `1` re-enables per-pixel point/spot lights on `low` tier |
| `DD_SHADOWS` | `1` enables HardOnly shadows on `low`/`med` |
| `DD_BLOOM` | `1` enables fast Bloom on `low`/`med`; `0` disables on `high` |
| `DD_PRESENT_SYNC` | `begin` reverts `EndFrame` present pipelining to `BeginFrame` |
| `DD_FULL_DECOR` | `1` restores full ForestSpirit petals/IK/spectators, `ObjectRing` count, micro-decor, and `VineParticles` on `low` tier |
| `DD_SKIN_WEIGHTS` | `2` restores 2-bone skinning on `low` tier (defaults to `1` bone on non-Player rigs, `2` bones on Player crow) |
| `DD_DEBUG_LOG` | `1` restores Unity `Debug.Log`/`LogWarning` filtering (`LogType.Error` by default) |
| `UA_WWISE_VOICES` | Max simultaneous Wwise voices (defaults to `10` low / `16` med / `32` high) |
| `UA_FRAME_LOCK` | Optional FPS cap (defaults to `45` on `high` tier) |
| `UA_EXIT_HOTKEY` | `0` disables built-in `START+(SELECT|GUIDE)` fast exit |

## License

Port packaging scripts, patches, and `DeathsDoorPatcher` are licensed under the MIT License (see [LICENSE](LICENSE)). Death's Door is © Acid Nerve / Devolver Digital.
