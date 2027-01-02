#!/bin/bash
# PORTMASTER: deathsdoor.zip, Deaths Door.sh

XDG_DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}

if [ -d "/opt/system/Tools/PortMaster/" ]; then
  controlfolder="/opt/system/Tools/PortMaster"
elif [ -d "/opt/tools/PortMaster/" ]; then
  controlfolder="/opt/tools/PortMaster"
elif [ -d "$HOME/.config/PortMaster/" ]; then
  controlfolder="$HOME/.config/PortMaster"
elif [ -d "$XDG_DATA_HOME/PortMaster/" ]; then
  controlfolder="$XDG_DATA_HOME/PortMaster"
elif [ -d "/mnt/SDCARD/Persistent/portmaster/PortMaster/" ]; then
  controlfolder="/mnt/SDCARD/Persistent/portmaster/PortMaster"
else
  controlfolder="/roms/ports/PortMaster"
fi

[ -f "$controlfolder/control.txt" ] && source "$controlfolder/control.txt"
[ -f "${controlfolder}/mod_${CFW_NAME}.txt" ] && source "${controlfolder}/mod_${CFW_NAME}.txt"
type get_controls >/dev/null 2>&1 && get_controls

SCRIPT_DIR="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
if [ -d "$SCRIPT_DIR/deathsdoor" ]; then
  GAMEDIR="$SCRIPT_DIR/deathsdoor"
else
  GAMEDIR="/${directory:-roms}/ports/deathsdoor"
fi
cd "$GAMEDIR" || exit 1
mv -f "$GAMEDIR/log.txt" "$GAMEDIR/log.prev.txt" 2>/dev/null || true
: > "$GAMEDIR/log.txt" && exec > >(tee "$GAMEDIR/log.txt") 2>&1
MEM_MB=$(awk '/MemTotal/{print int($2/1024)}' /proc/meminfo)
echo "Death's Door: ${CFW_NAME:-linux} on ${DEVICE_NAME:-$(uname -n)} (${DEVICE_ARCH:-$(uname -m)}), ${DISPLAY_WIDTH:-?}x${DISPLAY_HEIGHT:-?}, RAM ${MEM_MB} MB"

if [ "$(uname -m)" != aarch64 ]; then
  type pm_message >/dev/null 2>&1 && pm_message "Death's Door requires a 64-bit ARM (aarch64) system (this one: $(uname -m))."
  sleep 8
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

if [ ! -f "$GAMEDIR/deathsdoor.apk" ] || [ ! -f "$GAMEDIR/lib/libunity.so" ] || [ ! -f "$GAMEDIR/lib/libmonobdwgc-2.0.so" ]; then
  type pm_message >/dev/null 2>&1 && pm_message "Death's Door game data or runtime libraries are missing in $GAMEDIR."
  sleep 8
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

mkdir -p "$GAMEDIR/data"

# Wayland / Sway defaults (ROCKNIX on RG Vita PRO) without forcing drivers on KMSDRM/ALSA CFWs
for _wsock in /var/run/0-runtime-dir/wayland-1 /var/run/0-runtime-dir/wayland-0; do
  if [ -S "$_wsock" ]; then
    export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/var/run/0-runtime-dir}"
    export WAYLAND_DISPLAY="${WAYLAND_DISPLAY:-$(basename "$_wsock")}"
    export MALI_WAYLAND_AFBC="${MALI_WAYLAND_AFBC:-0}"
    break
  fi
done

if [ -n "${sdl_controllerconfig:-}" ]; then
  export SDL_GAMECONTROLLERCONFIG="$sdl_controllerconfig"
fi
if [ -f "$controlfolder/gamecontrollerdb.txt" ]; then
  if [ -z "${SDL_GAMECONTROLLERCONFIG_FILE:-}" ] || ! grep -q "platform:Linux" "$SDL_GAMECONTROLLERCONFIG_FILE" 2>/dev/null; then
    export SDL_GAMECONTROLLERCONFIG_FILE="$controlfolder/gamecontrollerdb.txt"
  fi
fi

export LD_LIBRARY_PATH="$GAMEDIR/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export UA_FPS="${UA_FPS:-0}"
export UA_GL_PROGCACHE=1
export UA_GL_ARENA=1
export UA_GLES_POOL=1
export UA_PRESENT_SYNC=end
export UA_PAD_NAME="${UA_PAD_NAME:-Xbox Wireless Controller}"
export UA_TOUCH="${UA_TOUCH:-0}"
[ -d "$GAMEDIR/wwise" ] && export UA_WWISE_DATA="${UA_WWISE_DATA:-$GAMEDIR/wwise}"

# Load per-game runtime overrides and automatic hardware tier selection
[ -f "$GAMEDIR/port.env" ] && source "$GAMEDIR/port.env"

# spruceOS ALSA guard (e.g. TrimUI Smart Pro S): fallback if default PCM points to missing "Playback"
if [ -z "${AUDIODEV:-}" ] && [ -z "${WAYLAND_DISPLAY:-}" ] && [ -f "${HOME:-}/.asoundrc" ]; then
  if grep -q 'pcm\.!default.*"spruce_speaker"' "$HOME/.asoundrc" 2>/dev/null \
     && grep -q 'playback\.pcm "Playback"' "$HOME/.asoundrc" 2>/dev/null \
     && ! grep -qs 'pcm\.Playback' /etc/asound.conf /usr/etc/asound.conf "$HOME/.asoundrc" 2>/dev/null; then
    export AUDIODEV="plughw:0,0"
  fi
fi

# Strip stale desktop resolution keys from Unity PlayerPrefs when UA_RENDER_SIZE is active
if [ -n "${UA_RENDER_SIZE:-}" ] && [ -d "$GAMEDIR/data/shared_prefs" ]; then
  for _pf in "$GAMEDIR/data/shared_prefs"/*.prefs; do
    [ -f "$_pf" ] || continue
    grep -vE 'Screenmanager Resolution|DefaultResolution' "$_pf" > "${_pf}.tmp" 2>/dev/null || true
    mv -f "${_pf}.tmp" "$_pf"
  done
fi

chmod +x "$GAMEDIR/ua_host" 2>/dev/null || true

GPTOKEYB_PID=""
# Exit hotkey (Select+Start / Guide+Start) is handled natively inside ua_host; avoid gptokeyb2's
# ~5-6% idle CPU overhead on low-tier handhelds unless explicitly requested.
if [ "${DD_USE_GPTOKEYB:-0}" = "1" ]; then
  if [ -n "${GPTOKEYB2:-}" ] && [ -f "$GAMEDIR/gamepad.ini" ]; then
    $GPTOKEYB2 "ua_host" -c "$GAMEDIR/gamepad.ini" &
    GPTOKEYB_PID=$!
  elif [ -n "${GPTOKEYB:-}" ]; then
    $GPTOKEYB "ua_host" &
    GPTOKEYB_PID=$!
  fi
fi
type pm_platform_helper >/dev/null 2>&1 && pm_platform_helper "$GAMEDIR/ua_host"

./ua_host "$GAMEDIR"
rc=$?
echo "Death's Door exited ($rc)"

if [ -n "$GPTOKEYB_PID" ]; then
  kill -TERM "$GPTOKEYB_PID" 2>/dev/null || true
  sleep 0.1
  kill -KILL "$GPTOKEYB_PID" 2>/dev/null || true
  pkill -9 -f "gptokeyb" 2>/dev/null || true
fi
type pm_finish >/dev/null 2>&1 && pm_finish
exec >/dev/null 2>&1
exit $rc
