# GDFFmpegMovie

Godot 的 GDExtension `MovieWriter`：把视频帧和音频直接送入 FFmpeg 子进程，编码为 MKV/MP4。默认使用 `h264_nvenc`，不可用时回退 `libx264`。

配合引擎异步读回补丁后，录制速度可超过实时；不装补丁也能用，但受基类同步读回和 CPU 缩放限制，约 19 fps（960×540）。

## 目录

- `gd_ffmpeg_movie.gdextension`：扩展描述
- `src/gd_ffmpeg_movie.cpp`：源码
- `build.sh`：重编脚本
- `bin/gdmoviewriter.linux.template_debug.x86_64.so`：预编译库
- `engine_async_readback.patch`：引擎异步读回补丁

## 工作方式

- 在 SCENE 初始化阶段注册 `MovieWriter` 子类；`--write-movie` 输出 `.mkv`/`.mp4` 时由本扩展接管。
- `_write_begin` 探测编码器，调用 `MovieWriter.set_resize_frames(false)`（需补丁版引擎），并以固定输出尺寸启动 FFmpeg：
  - `pipe:0`：原始视频帧；偶数尺寸直接送 BT.709 有限范围 `yuv420p`，奇数尺寸送 `rgb24`。
  - `pipe:3`：48 kHz 立体声 `s16le` 音频，每帧一块（由引擎 dummy 音频驱动混音）。
- `_write_frame` 接受任意视口尺寸并归一化到电影尺寸：同尺寸直接拷贝/转 YUV；2 倍尺寸走 2×2 均值缩小；其他尺寸居中裁剪后双线性缩放。结果与音频一起入队（最多 8 帧），由写线程异步送入管道；主线程不因编码/写盘阻塞，也不因视口尺寸变化丢帧。
- 编码器：`h264_nvenc`（默认自动探测）、`hevc_nvenc`、`libx264`、`libx265`；音频 AAC 192 kb/s；恒定帧率。
- `_write_end` 关闭管道、等待写线程与 FFmpeg 退出并输出统计。进程被强杀时管道关闭，FFmpeg 仍会收尾，MKV 最安全。

## 项目设置

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `gd_movie_writer/encoder` | `auto` | `auto` / `h264_nvenc` / `hevc_nvenc` / `libx264` / `libx265`；不可用时回退 `libx264` |
| `gd_movie_writer/ffmpeg_path` | `ffmpeg` | FFmpeg 路径（PATH 或绝对路径） |
| `editor/movie_writer/video_quality` | `0.75` | 映射到 10..51（NVENC `-cq`、x264/x265 `-crf`）；1.0 → 10 |

`editor/movie_writer/movie_file` 需以 `.mkv` 或 `.mp4` 结尾才会选中本扩展；`.avi`/`.png` 仍由 Godot 内置写入器处理。

```ini
[gd_movie_writer]
encoder="libx264"
```

## 编译

预编译库基于 Godot 4.8 API 的 godot-cpp（默认路径 `~/Godot4/godot-cpp-4.8`）。

```bash
cd ~/Godot4/godot-cpp-4.8
scons platform=linux target=template_debug api_version=4.8 -j$(nproc)
cd "项目路径/addons/gd_ffmpeg_movie"
GODOT_CPP_PATH=~/Godot4/godot-cpp-4.8 ./build.sh
```

编辑器扫描扩展后会写入 `.godot/extension_list.cfg`；命令行运行前确认其中有 `res://addons/gd_ffmpeg_movie/gd_ffmpeg_movie.gdextension`。

## 引擎补丁

更高速度依赖 `/home/scgm/GodotBuild/godot` 的补丁（已应用并重编）：

- `servers/movie_writer/movie_writer.h/.cpp`：用 `RenderingDevice::texture_get_data_async()` 异步取帧，并与音频配对；新增 `set_resize_frames(false)` 和 `flush_frames()`；GL/headless/独立渲染线程走原同步路径。
- `main/main.cpp`：退出迭代时调用 `movie_writer->flush_frames()`，趁视口仍然存在写出最后几帧。
- 完整 diff 见 `engine_async_readback.patch`；编辑器二进制为 `/home/scgm/GodotBuild/godot/bin/godot.linuxbsd.editor.dev.x86_64.llvm.mono`，可用 `/home/scgm/GodotBuild/build_mvl.sh` 第 1 行重编。

## 实测

GTX 1650，1920×1080@60，600 帧：

- 输出 H.264（`yuv420p`，BT.709 有限范围）+ AAC 48 kHz 立体声，约 11.5 MB，10.021 s。
- 录制耗时 6.6 s（约 90 fps，150% 实时），整进程含启动约 8.9 s；主线程拷贝 3.8 ms/帧，写线程 1.9 ms/帧。
- 960×540 旧配置：600 帧约 4.3–7.7 s；视口由 960×540 切到 1920×1080 的回归测试全部帧正常输出。
- 无补丁引擎：约 19 fps（960×540）。
