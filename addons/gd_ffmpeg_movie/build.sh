#!/usr/bin/env bash
# 重新编译 GDExtension（需已编译好的 Godot 4.8 godot-cpp）：
#   GODOT_CPP_PATH=~/Godot4/godot-cpp-4.8 ./build.sh
# 首次准备 godot-cpp：
#   cd "$GODOT_CPP_PATH" && scons platform=linux target=template_debug api_version=4.8 -j$(nproc)
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
GODOT_CPP_PATH="${GODOT_CPP_PATH:-$HOME/Godot4/godot-cpp-4.8}"
CXX="${CXX:-g++}"
LIB="$GODOT_CPP_PATH/bin/libgodot-cpp.linux.template_debug.x86_64.a"
OUT="$HERE/bin/gdmoviewriter.linux.template_debug.x86_64.so"
OBJDIR="$(mktemp -d)"
trap 'rm -rf "$OBJDIR"' EXIT

[ -f "$LIB" ] || { echo "缺少 $LIB；请先编译 godot-cpp（见本脚本顶部说明）" >&2; exit 1; }
mkdir -p "$HERE/bin"

COMMON_FLAGS=(
  -std=c++17 -O3 -fno-exceptions -fPIC -m64 -march=x86-64
  -ffunction-sections -fdata-sections -fvisibility=hidden
  -DDEBUG_ENABLED -DNDEBUG -DTHREADS_ENABLED -DGDEXTENSION -DLINUX_ENABLED -DUNIX_ENABLED
  -I"$GODOT_CPP_PATH/include" -I"$GODOT_CPP_PATH/gen/include"
  -I"$HERE/thirdparty/ffnvcodec"
)
"$CXX" "${COMMON_FLAGS[@]}" -c "$HERE/src/gd_ffmpeg_movie.cpp" -o "$OBJDIR/gd_ffmpeg_movie.o"
"$CXX" "${COMMON_FLAGS[@]}" -c "$HERE/src/nvenc_sdk.cpp" -o "$OBJDIR/nvenc_sdk.o"

"$CXX" -shared -m64 -march=x86-64 -Wl,--gc-sections \
  -static-libgcc -static-libstdc++ -Wl,--exclude-libs=libstdc++.a:libgcc.a:libgcc_eh.a \
  "$OBJDIR/gd_ffmpeg_movie.o" "$OBJDIR/nvenc_sdk.o" "$LIB" -lpthread -ldl -o "$OUT"
echo "已生成 $OUT"
