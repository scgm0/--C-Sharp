# GDFFmpegMovie

Godot 的 GDExtension `MovieWriter`：把视频帧和音频直接送入 FFmpeg 子进程，编码为 MKV/MP4。默认使用 `h264_nvenc`（不可用时回退 `libx264`），输出 `yuv420p` 4:2:0、峰值码率 12 Mb/s，兼顾画质与广泛播放器（包括 MPlayer/VLC 等软件解码）的实时播放稳定性。需要 4:4:4 色度可显式设置 `chroma="444"`（部分播放器不支持且软件解码开销大）。

配合引擎异步读回补丁后，录制速度可超过实时；不装补丁也能用，但受基类同步读回和 CPU 缩放限制，约 19 fps（960×540）。

## 目录

- `gd_ffmpeg_movie.gdextension`：扩展描述
- `src/gd_ffmpeg_movie.cpp`：源码
- `build.sh`：重编脚本
- `bin/gdmoviewriter.linux.template_debug.x86_64.so`：预编译库
- `engine_async_readback.patch`：引擎异步读回补丁

## 工作方式

- 在 SCENE 初始化阶段注册 `MovieWriter` 子类；`--write-movie` 输出 `.mkv`/`.mp4` 时由本扩展接管。
- `_write_begin` 探测编码器与色度支持，调用 `MovieWriter.set_resize_frames(false)`（需补丁版引擎），并以固定输出尺寸启动 FFmpeg：
  - `pipe:0`：原始视频帧；偶数尺寸默认送 `yuv420p`（`chroma="444"` 时送 `yuv444p`），奇数尺寸/不支持 YUV 时送 `rgb24`。
  - `pipe:3`：48 kHz 立体声 `s16le` 音频，每帧一块（由引擎 dummy 音频驱动混音）。
- `_write_frame` 接受任意视口尺寸并归一化到电影尺寸：同尺寸直接拷贝/转 YUV；2 倍尺寸走 2×2 均值缩小；其他尺寸居中裁剪后双线性缩放。结果与音频一起入队（最多 8 帧），由写线程异步送入管道；主线程不因编码/写盘阻塞，也不因视口尺寸变化丢帧。
- 编码：NVENC 使用 `p5 + vbr + cq`（CQ 由 `video_quality` 映射），并限制 `-maxrate 12M -bufsize 24M`，避免复杂场景产出 40 Mb/s 级码流导致软件播放器慢放；`libx264` 用 `veryfast` + CRF，`libx265` 用 `fast` + CRF。默认 `yuv420p`，`chroma="444"` 时才使用 `yuv444p`。
- 色彩：帧由扩展按 BT.709 有限范围（16..235 / 16..240）直接转换，再通过 `setparams` 把 BT.709 primaries/transfer/matrix/range 写入帧，容器与码流元数据完整；RGB 回退路径使用 `scale`（accurate_rnd/full_chroma_int）后接 `setparams`。
- 音频 AAC 192 kb/s；恒定帧率。
- `_write_end` 关闭管道、等待写线程与 FFmpeg 退出并输出统计。进程被强杀时管道关闭，FFmpeg 仍会收尾，MKV 最安全。

## 项目设置

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `gd_movie_writer/encoder` | `auto` | `auto` / `h264_nvenc` / `hevc_nvenc` / `libx264` / `libx265`；不可用时回退 `libx264` |
| `gd_movie_writer/chroma` | `auto` | `auto`：使用 4:2:0（兼容性/播放性能最好）；`420`：同 4:2:0；`444`：强制 4:4:4（不可用时警告回退 420；软件解码开销大、部分播放器不支持） |
| `gd_movie_writer/ffmpeg_path` | `ffmpeg` | FFmpeg 路径（PATH 或绝对路径） |
| `editor/movie_writer/video_quality` | `0.75` | 映射到 10..51（NVENC `-cq`、x264/x265 `-crf`）；1.0 → 10 |

`editor/movie_writer/movie_file` 需以 `.mkv` 或 `.mp4` 结尾才会选中本扩展；`.avi`/`.png` 仍由 Godot 内置写入器处理。

默认 `yuv420p`（H.264 High）可被 MPlayer/VLC/mpv/浏览器/硬件解码器稳定实时播放；峰值码率 12 Mb/s，避免高复杂度场景码流暴涨导致播放卡顿/慢放。如确需 4:4:4 更锐利的彩色文字（H.264 High 4:4:4 Predictive），可显式设置 `chroma="444"`，但 MPlayer 等单线程软件解码器在 1080p60 下可能无法实时播放，且部分浏览器/QuickTime/硬件解码器不支持。

```ini
[gd_movie_writer]
encoder="h264_nvenc"
chroma="444"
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

- `servers/movie_writer/movie_writer.h/.cpp`：用 `RenderingDevice::texture_get_data_async()` 异步取帧，并与音频配对；新增 `set_resize_frames(false)` 和 `flush_frames()`。
  - 安全渲染线程（默认 `thread_model=1`）：主线程直接提交异步读回。
  - 独立渲染线程（`thread_model=2`，PR 126034）：通过 `RenderingServer::call_on_render_thread()` 把读回请求排在当前帧 `_draw` 之后，由渲染线程查询视口、提交 `texture_get_data_async()`；完成数据经互斥队列回主线程与音频配对。视口测量、格式检测和读回都不在主线程调用同步 getter，退出时由渲染线程冲刷剩余 GPU 拷贝，因此不再出现每帧 `RenderingServer synchronizations` 警告。
  - GL/headless 等不支持异步读回的环境走原同步路径。
- `main/main.cpp`：退出迭代时调用 `movie_writer->flush_frames()`，趁视口仍然存在写出最后几帧；不强制切换渲染线程模式，普通运行和电影录制都保留项目设置的 `thread_model`。
- 完整 diff 见 `engine_async_readback.patch`；编辑器二进制为 `/home/scgm/GodotBuild/godot/bin/godot.linuxbsd.editor.dev.x86_64.llvm.mono`，可用 `/home/scgm/GodotBuild/build_mvl.sh` 第 1 行重编。

## 实测

GTX 1650，1920×1080@60，5000 帧（83.33 秒）完整录制，默认设置（`h264_nvenc`、`yuv420p`、`q=10`、`maxrate=12M`）：

- 输出 H.264 High@4.2 / yuv420p（BT.709 有限范围，primaries/transfer/matrix/range 完整）+ AAC 48 kHz 立体声；文件 112 MB，11.25 Mb/s。
- 录制耗时 54.23 s（92.2 fps，153.7% 实时）；主线程拷贝/转换 3.59 ms/帧，写线程 1.62 ms/帧，队列峰值 7。
- MPlayer（`-vo xv`，1080p60）实放后段 10 s 片段：VC 2.57 s、VO 0.22 s、A-V 0.000，流畅实时（相同片段旧 4:4:4 输出在系统有负载时曾慢放至 13–22 s）。
- 960×540 旧配置：600 帧约 4.3–7.7 s；视口由 960×540 切到 1920×1080 的回归测试全部帧正常输出。
- 独立渲染线程 `thread_model=2`（Forward+，1920×1080@60）：600 帧录制 4.38 s（136.9 fps，228% 实时），输出 600 帧 / 10.000 s，0 条每帧同步警告；同机 `--render-thread safe` 300 帧 2.92 s（102.8 fps），两种模式性能同一水平。录制日志中一次性出现的 `WARNING: In rare cases the separate rendering thread feature can result...` 是 PR 126034 的项目启动提示，不是同步警告。
- 320×180 确定性帧编号测试（`thread_model=2`）：900 帧全部按 `+1` 连续解码，无丢帧/重复/乱序。
- 无补丁引擎：约 19 fps（960×540）。
