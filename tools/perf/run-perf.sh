#!/bin/sh
# In-engine perf harness runner. Usage: tools/perf/run-perf.sh [runs] [extra harness args, e.g. --carves=400 --ao=0]
# Needs GODOT (path to the Godot .NET console binary) or the default below. Builds the demo project first.
GODOT="${GODOT:-M:/Godot_v4.8-rc2_mono_win64/Godot_v4.8-rc2_mono_win64_console.exe}"
RUNS="${1:-3}"; [ $# -gt 0 ] && shift
cd "$(dirname "$0")/../.." || exit 1
dotnet build VoxelKitDemo.csproj -v q --nologo || exit 1
i=1
while [ "$i" -le "$RUNS" ]; do
  echo "=== run $i ==="
  "$GODOT" --path . --rendering-driver vulkan --windowed --minimized --resolution 640x360 --disable-vsync \
    res://demo/perf/perf.tscn -- "$@" 2>&1 | grep -E "PERF|REGIONS|WARNING|ERROR"
  i=$((i + 1))
done
