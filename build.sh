#!/usr/bin/env bash
# Build and assemble a native ARM64 PortMaster package for Death's Door
# (GOG Windows v1.1.5 / 50052, Unity 2019.4.29f1 Mono .NET 4.x, Wwise 2019.2 v135)
# targeting 64-bit ARM Linux handhelds (RG Vita PRO, TrimUI Smart Pro S, R36S, H700).
#
# Usage:
#   ./build.sh --game <path-to-setup_deaths_door.exe-or-extracted-dir>
#              [--out <dir>] [--prebuilt <dir-with-arm64-runtimes>] [--pmunity <checkout-dir>]
set -euo pipefail

ROOT="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
GAME_SRC=""
OUT_DIR="$ROOT/out/portmaster"
PREBUILT_DIR="${DD_PREBUILT:-$ROOT/prebuilt/arm64}"
PMUNITY_DIR="${PMUNITY:-$ROOT/vendor/portmaster-unity}"
MONO_WORK="${MONO_WORK:-$ROOT/.mono64}"
UNITY_VER="2019.4.29f1"
UNITYPY_URL="https://files.pythonhosted.org/packages/10/a4/5b1c786cae645d30c882eac7933ab7c8916e13f1a571bf7d0f2cdc942a52/unitypy-1.25.4.tar.gz"
TPK_SHA256="16f1f8b809d1cd3bc3aeebf0cd43ecd3690b326a7a88b2273e57bcd83f5df608"

while [ $# -gt 0 ]; do
  case "$1" in
    --game)     GAME_SRC="$2"; shift 2 ;;
    --out)      OUT_DIR="$2"; shift 2 ;;
    --prebuilt) PREBUILT_DIR="$2"; shift 2 ;;
    --pmunity)  PMUNITY_DIR="$2"; shift 2 ;;
    -h|--help)  sed -n '2,8p' "$0"; exit 0 ;;
    *)          echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$GAME_SRC" ] || [ ! -e "$GAME_SRC" ]; then
  echo "Error: specify --game <path-to-GOG-installer-or-extracted-Death's-Door-dir>." >&2
  exit 2
fi
GAME_SRC="$(cd -P "$(dirname "$GAME_SRC")" && pwd -P)/$(basename "$GAME_SRC")"

DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
[ -x "$DOTNET" ] || { echo "Error: .NET 8 SDK ('dotnet') is required." >&2; exit 1; }
if [ -z "${DOTNET_ROOT:-}" ]; then
  _dotnet_dir="$(dirname "$(readlink -f "$DOTNET")")"
  [ -d "$_dotnet_dir/host" ] && export DOTNET_ROOT="$_dotnet_dir"
fi
export DOTNET_ROLL_FORWARD=Major

PYTHON="${PYTHON:-}"
if [ -z "$PYTHON" ]; then
  for cand in python3 "$HOME/.hermes/cache/m6-venv/bin/python3"; do
    if command -v "$cand" >/dev/null 2>&1 && "$cand" -c 'import UnityPy, lz4.block' >/dev/null 2>&1; then
      PYTHON="$cand"
      break
    fi
  done
fi
[ -n "$PYTHON" ] && [ -x "$(command -v "$PYTHON")" ] || {
  echo "Error: python3 with 'UnityPy' and 'lz4' is required (pip install UnityPy lz4; or pass PYTHON=...)." >&2
  exit 1
}

WORK="$ROOT/work"
mkdir -p "$WORK/players" "$WORK/winbcl" "$OUT_DIR"

if [ ! -d "$PMUNITY_DIR/.git" ]; then
  PMUNITY_DIR="$ROOT/vendor/portmaster-unity"
  if [ ! -d "$PMUNITY_DIR/.git" ]; then
    echo "==> Cloning wild1walker/portmaster-unity..."
    mkdir -p "$(dirname "$PMUNITY_DIR")"
    git clone --depth 1 --recurse-submodules --shallow-submodules \
      https://github.com/wild1walker/portmaster-unity "$PMUNITY_DIR"
  fi
fi

# Install Unity 2019.4 Boehm GC thread-exit patch for Mono64
cp -f "$ROOT/tools/patches/thread-exit-2019.4.patch" \
  "$PMUNITY_DIR/tools/mono64/patches/thread-exit-2019.4.patch"

# Apply reproducible patches to portmaster-unity if not yet present
REBUILD_PMU=0
for patch_file in \
  "$ROOT/tools/patches/wwise-v135-v145.patch" \
  "$ROOT/tools/patches/srgb-present.patch" \
  "$ROOT/tools/patches/gles3-shadows.patch" \
  "$ROOT/tools/patches/exit-hotkey.patch" \
  "$ROOT/tools/patches/texcodec-straight-alpha.patch"; do
  [ -f "$patch_file" ] || continue
  pname="$(basename "$patch_file")"
  if git -C "$PMUNITY_DIR" apply --reverse --check "$patch_file" >/dev/null 2>&1; then
    echo "==> Patch $pname already applied to $PMUNITY_DIR"
  elif [ "$pname" = "wwise-v135-v145.patch" ] && grep -q "135" "$PMUNITY_DIR/setup-rs/crates/wwise/src/lib.rs" 2>/dev/null; then
    echo "==> Wwise v135 support already present in $PMUNITY_DIR"
  elif [ "$pname" = "srgb-present.patch" ] && grep -q "UA_DISPLAY_SRGB" "$PMUNITY_DIR/runtime/host/display.c" 2>/dev/null; then
    echo "==> sRGB present support already present in $PMUNITY_DIR"
  elif [ "$pname" = "gles3-shadows.patch" ] && grep -q "flip_vec2" "$PMUNITY_DIR/setup-rs/crates/shaderx/src/dxbc.rs" 2>/dev/null; then
    echo "==> GLES3 shadow/flip fixes already present in $PMUNITY_DIR"
  elif [ "$pname" = "exit-hotkey.patch" ] && grep -q "evdev_hotkey_poll" "$PMUNITY_DIR/runtime/host/input.c" 2>/dev/null; then
    echo "==> Exit hotkey support already present in $PMUNITY_DIR"
  elif [ "$pname" = "texcodec-straight-alpha.patch" ] && grep -q "straight_alpha_resize" "$PMUNITY_DIR/setup-rs/crates/texcodec/src/image.rs" 2>/dev/null; then
    echo "==> Straight-alpha texture resize fix already present in $PMUNITY_DIR"
  else
    echo "==> Applying $pname to $PMUNITY_DIR..."
    git -C "$PMUNITY_DIR" apply "$patch_file"
    REBUILD_PMU=1
  fi
done

PMU_BIN="$PMUNITY_DIR/setup-rs/target/release/pmu"
if [ "$REBUILD_PMU" -eq 1 ] || [ ! -x "$PMU_BIN" ]; then
  (cd "$PMUNITY_DIR/setup-rs" && cargo build --release --bin pmu)
fi

PMHLSLCC_BIN="$PMUNITY_DIR/tools/hlslcc/out/pmhlslcc"
[ -x "$PMHLSLCC_BIN" ] || "$PMUNITY_DIR/tools/hlslcc/build.sh"

ASMPATCH_DLL="$PMUNITY_DIR/tools/asmpatch/out/any/asmpatch.dll"
[ -f "$ASMPATCH_DLL" ] || "$DOTNET" build "$PMUNITY_DIR/tools/asmpatch/asmpatch.csproj" \
  -c Release -o "$PMUNITY_DIR/tools/asmpatch/out/any" -v q -nologo
CECIL_DLL="$PMUNITY_DIR/tools/asmpatch/out/any/Mono.Cecil.dll"

TPK_FILE="${PMU_TPK:-$WORK/lzma.tpk}"
if [ ! -f "$TPK_FILE" ]; then
  curl -fsSL "$UNITYPY_URL" | tar -xzO unitypy-1.25.4/UnityPy/resources/lzma.tpk > "$TPK_FILE"
  echo "$TPK_SHA256  $TPK_FILE" | sha256sum -c -
fi
export PMU_TPK="$TPK_FILE"
export PMHLSLCC="$PMHLSLCC_BIN"

echo "==> Building DeathsDoorPatcher..."
"$DOTNET" build "$ROOT/tools/DeathsDoorPatcher/DeathsDoorPatcher.csproj" -c Release \
  -p:MonoCecilPath="$CECIL_DLL" -v q -nologo
PATCHER_DLL="$ROOT/tools/DeathsDoorPatcher/bin/Release/net8.0/DeathsDoorPatcher.dll"

# Locate ARM64 open-source runtime components
UA_HOST="$PREBUILT_DIR/ua_host"
LIBIL2CPP_MONO="$PREBUILT_DIR/libil2cpp.so"
MONO_DIR="$PREBUILT_DIR/unity-2019.4-mbe"
[ -x "$UA_HOST" ] || UA_HOST="$PMUNITY_DIR/runtime/host/out/arm64/ua_host"
[ -f "$LIBIL2CPP_MONO" ] || LIBIL2CPP_MONO="$PMUNITY_DIR/runtime/mono64/out/arm64/libil2cpp_mono.so"
[ -f "$MONO_DIR/libmonobdwgc-2.0.so" ] || MONO_DIR="$MONO_WORK/out/unity-2019.4-mbe"

[ -x "$UA_HOST" ] || OPENH264=0 "$PMUNITY_DIR/runtime/build.sh"
[ -f "$LIBIL2CPP_MONO" ] || "$PMUNITY_DIR/runtime/mono64/build.sh"
[ -f "$MONO_DIR/libmonobdwgc-2.0.so" ] || "$PMUNITY_DIR/tools/mono64/build-mono.sh" "$UNITY_VER" "$MONO_WORK"

# Fetch official Unity 2019.4.29f1 ARM64 Android IL2CPP player
PLAYER_DIR="$WORK/players/$UNITY_VER"
if [ ! -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" ]; then
  echo "==> Fetching official Unity $UNITY_VER ARM64 Android player..."
  "$PMU_BIN" player fetch "$UNITY_VER" "$PLAYER_DIR" --backend il2cpp --abi arm64-v8a --managed
fi

# Extract GOG installer if needed
GAME_DIR=""
if [ -f "$GAME_SRC" ]; then
  GAME_DIR="$WORK/extracted"
  if [ ! -f "$GAME_DIR/DeathsDoor_Data/globalgamemanagers" ] && [ ! -f "$GAME_DIR/app/DeathsDoor_Data/globalgamemanagers" ]; then
    rm -rf "$GAME_DIR" && mkdir -p "$GAME_DIR"
    innoextract -s -q -d "$GAME_DIR" "$GAME_SRC"
  fi
else
  GAME_DIR="$GAME_SRC"
fi

DATA_DIR=""
for cand in "$GAME_DIR/DeathsDoor_Data" "$GAME_DIR/app/DeathsDoor_Data" "$GAME_DIR"; do
  if [ -f "$cand/globalgamemanagers" ] && [ -d "$cand/Managed" ]; then
    DATA_DIR="$cand"
    break
  fi
done
[ -n "$DATA_DIR" ] || { echo "Error: 'DeathsDoor_Data' not found in $GAME_SRC" >&2; exit 1; }

echo "==> Converting DX11 shaders (GLES 3.00), settings, audio, and textures (0.5x ASTC 6x6; sharp fonts & toon ramps)..."
cat > "$WORK/convert.json" <<'EOF'
{
  "shaders": {"from": ["d3d11"]},
  "textures": {
    "scale": 0.5,
    "block": [6, 6],
    "quality": "fast",
    "sharp_names": "SDF|tmpro|Font|Cursor|Logo|control_icon|^qb_prefabPaneDropdownIcon_open_active$|^qb_prefabPaneDropdownIcon_open_normal$|^hxFalloff$|TOON_GRADIENT|^SearchTex$|^gradient_std$",
    "scale_sharp": 1.0,
    "sharp_block": [4, 4]
  }
}
EOF
rm -rf "$WORK/converted" && mkdir -p "$WORK/converted"
"$PMU_BIN" convert "$DATA_DIR" "$WORK/converted" \
  --config "$WORK/convert.json" --steps shaders,settings,audio,textures

echo "==> Staging assets (skipping 1.3 GiB raw/console Wwise bloat)..."
rm -rf "$WORK/staged_data" "$WORK/asmpatch_out"
mkdir -p "$WORK/staged_data/StreamingAssets/Audio/GeneratedSoundBanks/Windows"
for item in "$DATA_DIR"/*; do
  base="$(basename "$item")"
  case "$base" in
    StreamingAssets|Plugins|Managed) continue ;;
    *) cp -al "$item" "$WORK/staged_data/" ;;
  esac
done
cp -a "$DATA_DIR/Managed" "$WORK/staged_data/"
[ -f "$DATA_DIR/StreamingAssets/desc.txt" ] && cp -f "$DATA_DIR/StreamingAssets/desc.txt" "$WORK/staged_data/StreamingAssets/"
# Satisfy AkBasePathGetter.EvaluateGamePaths() File.Exists(.../Init.bnk) check without raw Wwise banks
dd if=/dev/zero of="$WORK/staged_data/StreamingAssets/Audio/GeneratedSoundBanks/Windows/Init.bnk" bs=32 count=1 status=none

# Overlay converted files, breaking hardlinks first
(cd "$WORK/converted" && find . -type f ! -name '.pmunity.json' -print0) | while IFS= read -r -d '' rel; do
  mkdir -p "$WORK/staged_data/$(dirname "$rel")"
  cp --remove-destination -f "$WORK/converted/$rel" "$WORK/staged_data/$(dirname "$rel")/$(basename "$rel")"
done

echo "==> Auditing & fixing D3D11->GLES3 shader Y-flips..."
"$PYTHON" "$ROOT/tools/audit_gles3_assets.py" --audit "$WORK/staged_data" || true
"$PYTHON" "$ROOT/tools/audit_gles3_assets.py" --fix "$WORK/staged_data"

echo "==> Decimating repetitive visual-only static meshes (QEM, MeshCollider-safe)..."
"$PYTHON" "$ROOT/tools/decimate_static_meshes.py" "$WORK/staged_data"

echo "==> Batching static walls/trees/props into GPU-only spatial chunks..."
"$PYTHON" "$ROOT/tools/batch_static_meshes.py" "$WORK/staged_data"

echo "==> Pruning unused skinned bones & merging boss same-material SMRs..."
"$PYTHON" "$ROOT/tools/optimize_skinned_meshes.py" "$WORK/staged_data"

echo "==> Optimizing globalgamemanagers (R11G11B10 HDR, stack traces, quality baseline)..."
"$PYTHON" "$ROOT/tools/optimize_assets.py" \
  --hdr32 --no-warn-stacktrace --native-res --quality --no-analytics --strip-readable --scripting-json --shrink-rt --forward-mobile \
  "$WORK/staged_data/globalgamemanagers"

echo "==> Patching Managed DLLs (asmpatch + DeathsDoorPatcher)..."
mkdir -p "$WORK/asmpatch_out"
"$DOTNET" "$ASMPATCH_DLL" --with=streaming-assets "$WORK/staged_data/Managed" "$WORK/asmpatch_out"
if compgen -G "$WORK/asmpatch_out/*.dll" >/dev/null; then
  cp -f "$WORK/asmpatch_out"/*.dll "$WORK/staged_data/Managed/"
fi
"$DOTNET" "$PATCHER_DLL" "$WORK/staged_data/Managed"

echo "==> Fetching Unity $UNITY_VER Unix BCL (winbcl)..."
rm -rf "$WORK/winbcl" && mkdir -p "$WORK/winbcl"
"$PMU_BIN" winbcl "$WORK/staged_data" "$WORK/winbcl" --player "$PLAYER_DIR" >/dev/null
BCL_ARGS=()
for dll in "$WORK/winbcl"/*.dll; do
  [ -f "$dll" ] && BCL_ARGS+=(--managed-file "$dll")
done

DEST="$OUT_DIR/deathsdoor"
rm -rf "$DEST" && mkdir -p "$DEST/lib" "$DEST/data"

echo "==> Converting Wwise 2019.2 (v135) soundbanks..."
WWISE_BANKS="$DATA_DIR/StreamingAssets/Audio/GeneratedSoundBanks/Windows"
WWISE_LIB="$DATA_DIR/Plugins/x86_64/AkSoundEngine.dll"
# Note: Death's Door's original Player.bnk contains 17 dead stop/pause/resume/play event targets;
# verify Init/Player packs exist and zero media check failures occurred.
"$PMU_BIN" wwise --check --wwise-lib "$WWISE_LIB" "$WWISE_BANKS" "$DEST/wwise" 2>&1 | tee "$WORK/wwise.log" || true
if grep -qE "check: media|error:" "$WORK/wwise.log"; then
  echo "Error: Wwise conversion reported media/decode errors!" >&2
  exit 1
fi
[ -s "$DEST/wwise/Player.uaww.pak" ] && [ -s "$DEST/wwise/Init.uaww.json" ] || {
  echo "Error: Wwise outputs missing in $DEST/wwise" >&2
  exit 1
}

echo "==> Packing Android ARM64 APK + OBBs..."
rm -rf "$WORK/android" && mkdir -p "$WORK/android"
"$PMU_BIN" android-data \
  --src "$WORK/staged_data" \
  --pkg "$PLAYER_DIR" \
  --name "deathsdoor" \
  --mono64 \
  --no-inline-textures \
  --streaming-assets both \
  "${BCL_ARGS[@]}" \
  --out "$WORK/android" \
  --pack all \
  --package "com.acidnerve.deathsdoor" \
  --version-code 1 \
  --zip-dir "$DEST"
cp -f "$WORK/android/plugins.map" "$DEST/plugins.map"

cp -f "$ROOT/portmaster/Deaths Door.sh" "$OUT_DIR/Deaths Door.sh"
chmod 755 "$OUT_DIR/Deaths Door.sh"
cp -f "$ROOT/portmaster/deathsdoor/port.env" "$DEST/port.env"
cp -f "$ROOT/portmaster/deathsdoor/gamepad.ini" "$DEST/gamepad.ini"
cp -f "$ROOT/portmaster/deathsdoor/port.json" "$DEST/port.json"
cp -f "$ROOT/portmaster/deathsdoor/gameinfo.xml" "$DEST/gameinfo.xml"
[ -f "$ROOT/portmaster/deathsdoor/cover.png" ] && cp -f "$ROOT/portmaster/deathsdoor/cover.png" "$DEST/cover.png"
[ -f "$ROOT/portmaster/deathsdoor/screenshot.png" ] && cp -f "$ROOT/portmaster/deathsdoor/screenshot.png" "$DEST/screenshot.png"
[ -d "$ROOT/portmaster/deathsdoor/licenses" ] && cp -a "$ROOT/portmaster/deathsdoor/licenses" "$DEST/licenses"
cp -f "$UA_HOST" "$DEST/ua_host" && chmod 755 "$DEST/ua_host"
cp -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libmain.so" "$DEST/lib/libmain.so"
cp -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" "$DEST/lib/libunity.so"
cp -f "$LIBIL2CPP_MONO" "$DEST/lib/libil2cpp.so"
cp -f "$MONO_DIR/libmonobdwgc-2.0.so" "$DEST/lib/libmonobdwgc-2.0.so"
[ -f "$MONO_DIR/libMonoPosixHelper.so" ] && cp -f "$MONO_DIR/libMonoPosixHelper.so" "$DEST/lib/libMonoPosixHelper.so"

echo "==> Done! PortMaster package ready in $OUT_DIR (Deaths Door.sh + deathsdoor/)"
du -sh "$DEST"
