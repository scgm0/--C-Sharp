#!/usr/bin/env bash
# 重新编译 GDExtension（需已编译好的 Godot 4.8 godot-cpp，以及系统 FFmpeg 开发库 libavformat/libavcodec/libavutil）：
#   GODOT_CPP_PATH=~/Godot4/godot-cpp-4.8 ./build.sh
#   GODOT_CPP_PATH=~/Godot4/godot-cpp-4.8 ./build.sh --release
# 首次准备 godot-cpp：
#   cd "$GODOT_CPP_PATH" && scons platform=linux target=template_debug api_version=4.8 -j$(nproc)
#   cd "$GODOT_CPP_PATH" && scons platform=linux target=template_release api_version=4.8 -j$(nproc)
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
GODOT_CPP_PATH="${GODOT_CPP_PATH:-$HOME/Godot4/godot-cpp-4.8}"
CXX="${CXX:-g++}"
RELEASE=0
if [ "${1:-}" = "--release" ]; then
  RELEASE=1
fi
if [ "$RELEASE" = "1" ]; then
  LIB="$GODOT_CPP_PATH/bin/libgodot-cpp.linux.template_release.x86_64.a"
  OUT="$HERE/bin/gdmoviewriter.linux.template_release.x86_64.so"
  EXTRA_DEFS=()
else
  LIB="$GODOT_CPP_PATH/bin/libgodot-cpp.linux.template_debug.x86_64.a"
  OUT="$HERE/bin/gdmoviewriter.linux.template_debug.x86_64.so"
  EXTRA_DEFS=(-DDEBUG_ENABLED)
fi
OBJDIR="$(mktemp -d)"
trap 'rm -rf "$OBJDIR"' EXIT

[ -f "$LIB" ] || { echo "缺少 $LIB；请先编译 godot-cpp（见本脚本顶部说明）" >&2; exit 1; }
mkdir -p "$HERE/bin"

# 系统 FFmpeg 库的编译/链接参数（libavformat/libavcodec/libavutil）。
if command -v pkg-config >/dev/null 2>&1 && pkg-config --exists libavformat libavcodec libavutil; then
  AV_CFLAGS="$(pkg-config --cflags libavformat libavcodec libavutil)"
  AV_LIBS="$(pkg-config --libs libavformat libavcodec libavutil)"
else
  AV_CFLAGS=""
  AV_LIBS="-lavformat -lavcodec -lavutil"
fi

COMMON_FLAGS=(
  -std=c++17 -O3 -fno-exceptions -fPIC -m64 -march=x86-64
  -ffunction-sections -fdata-sections -fvisibility=hidden
  "${EXTRA_DEFS[@]}" -DNDEBUG -DTHREADS_ENABLED -DGDEXTENSION -DLINUX_ENABLED -DUNIX_ENABLED
  -I"$GODOT_CPP_PATH/include" -I"$GODOT_CPP_PATH/gen/include"
  -I"$HERE/thirdparty/ffnvcodec"
)

# gd_ffmpeg_movie.cpp 直接调用 FFmpeg 库（libavformat/libavcodec/libavutil）做
# NVENC SDK / Vulkan Video 码流的内嵌 MP4/MKV 封装与 AAC 音频编码。
"$CXX" "${COMMON_FLAGS[@]}" $AV_CFLAGS -c "$HERE/src/gd_ffmpeg_movie.cpp" -o "$OBJDIR/gd_ffmpeg_movie.o"
"$CXX" "${COMMON_FLAGS[@]}" -c "$HERE/src/nvenc_sdk.cpp" -o "$OBJDIR/nvenc_sdk.o"
# Vulkan Video 零拷贝编码器（dlopen libvulkan.so.1，不直接链接 -lvulkan）
"$CXX" "${COMMON_FLAGS[@]}" $AV_CFLAGS -I"$HERE/src" -c "$HERE/src/vulkan_video.cpp" -o "$OBJDIR/vulkan_video.o"

"$CXX" -shared -m64 -march=x86-64 -Wl,--gc-sections \
  -static-libgcc -static-libstdc++ -Wl,--exclude-libs=libstdc++.a:libgcc.a:libgcc_eh.a \
  "$OBJDIR/gd_ffmpeg_movie.o" "$OBJDIR/nvenc_sdk.o" "$OBJDIR/vulkan_video.o" "$LIB" $AV_LIBS -lpthread -ldl -o "$OUT"
echo "已生成 $OUT"
