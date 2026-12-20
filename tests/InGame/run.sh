#!/bin/sh
# In-game probe on display :97 (start Xvfb :97 first) with a sandboxed HOME, so real saves stay untouched.
# usage: run.sh <world.save>|new [seconds]   (new: quick start a new game, which begins in port)
#   env PROBE_HOLD=1: only lift the vessel, then wait (up to 10 minutes) for the UI to be driven with xdotool   env: PROBE_SHIFT=dx,dy (else the first small shift that fits)
# Shifts the vessel in its grid, compares everything aboard, lowers it into the sea, runs on and shows the picker.
set -e
HERE=$(cd "$(dirname "$0")" && pwd)
GAME=${TORPEDIA_DIR:-$HOME/Games/Ahwoo/Torpedia}
TML=$HERE/../../../TorpediaML/dist/TorpediaML
T=${PROBE_DIR:-/tmp/gridshiftprobe}
G="$T/home/Documents/My Games/Torpedia"
REAL="$HOME/Documents/My Games/Torpedia"

rm -rf "$G" && mkdir -p "$G/Saves/Probe" "$G/Mods"
cp "$REAL/settings.ini" "$G/"
[ "$1" = new ] && NEWGAME=1 || cp "$1" "$G/Saves/Probe/world.save"
cp -r "$HERE/../../out/GridShift" "$G/Mods/GridShift"
cp -r "$HERE/mod" "$G/Mods/GridShiftProbe"
printf 'mods = [\n\t{ enabled = true, id = "core" },\n\t{ enabled = true, id = "grid-shift" },\n\t{ enabled = true, id = "grid-shift-probe" },\n]\n' > "$G/ModManifest.toml"

cd "$GAME"
env -u WAYLAND_DISPLAY DISPLAY=:97 HOME="$T/home" PROBE_SECONDS=${2:-30} ${PROBE_SHIFT:+PROBE_SHIFT=$PROBE_SHIFT} ${PROBE_HOLD:+PROBE_HOLD=$PROBE_HOLD} PROBE_NEWGAME=${NEWGAME:-0} \
    DOTNET_STARTUP_HOOKS="$TML/TorpediaML.Loader.dll" DOTNET_ReadyToRun=0 nice ./torpedia --mute --nosplash > "$T/game.out" 2>&1 &
pid=$!
for _ in $(seq 1 600); do
    sleep 1
    if [ -f "$G/Mods/GridShiftProbe/mouse" ]; then
        DISPLAY=:97 xdotool mousemove $(cat "$G/Mods/GridShiftProbe/mouse") || true
        rm "$G/Mods/GridShiftProbe/mouse"
    fi
    [ -f "$G/Mods/GridShiftProbe/done" ] && break
    kill -0 $pid 2>/dev/null || break
done
DISPLAY=:97 import -window root "$T/shot.png" 2>/dev/null || true
kill $pid 2>/dev/null; sleep 2; kill -9 $pid 2>/dev/null || true
cat "$G/Logs/TorpediaML.log"
grep -h -i -E "error|exception" "$G"/Logs/Torpedia*.log 2>/dev/null | grep -v -i "TorpediaML" | head -40 || true
