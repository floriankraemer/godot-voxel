#!/bin/sh
# In-engine perf harness runner. Usage: [OPT=1] tools/perf/run-perf.sh [runs] [extra harness args, e.g. --carves=400 --ao=0]
# Needs GODOT (path to the Godot .NET console binary) or the default below. Builds the demo project first.
# OPT=1 builds the demo assembly optimized (what an exported game runs; `dotnet build --no-incremental -p:Optimize=true`,
# because MSBuild does not rebuild an up-to-date project when only a property changed) and rebuilds the Debug assembly
# afterwards, so the editor and the other gates see Debug again. Report both builds from now on.
# BUILD_ARGS="-p:VoxelKitCoreAssembly=true" builds the Debug demo with Core as its own (optimised) assembly, as a game can (docs/performance.md); rebuild without it afterwards.
# NOBUILD=1 skips the build (build optimized once with `dotnet build VoxelKitDemo.csproj --no-incremental -p:Optimize=true`, run, rebuild Debug).
# The run fails (exit 2) when the direct region encoding fell back to the array path ("array path N" with N > 0 or a
# "using the array path" warning), because that silently costs 30 % of the node time.
GODOT="${GODOT:-M:/Godot_v4.8-rc2_mono_win64/Godot_v4.8-rc2_mono_win64_console.exe}"
RUNS="${1:-3}"; [ $# -gt 0 ] && shift
cd "$(dirname "$0")/../.." || exit 1
if [ "${NOBUILD:-0}" = 1 ]; then
  :   # NOBUILD=1: use the assembly that is there (to run several harness invocations on one optimized build)
elif [ "${OPT:-0}" = 1 ]; then
  trap 'dotnet build VoxelKitDemo.csproj --no-incremental -v q --nologo >/dev/null' EXIT
  dotnet build VoxelKitDemo.csproj --no-incremental -p:Optimize=true -v q --nologo || exit 1
  echo "PERF | build: optimized (Optimize=true)"
else
  dotnet build VoxelKitDemo.csproj -v q --nologo ${BUILD_ARGS:-} || exit 1
fi
OUT="$(mktemp)"
rc=0
i=1
while [ "$i" -le "$RUNS" ]; do
  echo "=== run $i ==="
  "$GODOT" --path . --rendering-driver vulkan --windowed --minimized --resolution 640x360 --disable-vsync \
    res://demo/perf/perf.tscn -- "$@" 2>&1 | grep -E "PERF|REGIONS|WARNING|ERROR|VIS|SEAM|AOSHOT|ENC" | tee "$OUT"
  if grep -qE "using the array path|through the array path [1-9]" "$OUT"; then
    echo "FAIL | the direct region encoding fell back to the array path"; rc=2
  fi
  i=$((i + 1))
done
rm -f "$OUT"
exit $rc
