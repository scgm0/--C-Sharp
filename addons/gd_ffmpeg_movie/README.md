# GDFFmpegMovie

Godot 的 GDExtension `MovieWriter`：把视频帧和音频直接送入 FFmpeg 子进程，编码为 MKV/MP4。默认 `auto` 优先使用 `hevc_nvenc` 的 HEVC Main10（10-bit yuv420p10le），兼顾高画质、暗部平滑与小体积；NVENC HEVC 不可用时回退 `h264_nvenc`，再回退 `libx264`。需要最大兼容性（老播放器、浏览器、Windows 默认解码器）可显式设置 `encoder="h264_nvenc"`。

配合引擎异步读回补丁后，录制速度可超过实时；不装补丁也能用，但受基类同步读回和 CPU 缩放限制，约 19 fps（960×540）。

## 目录

- `gd_ffmpeg_movie.gdextension`：扩展描述
- `src/gd_ffmpeg_movie.cpp`：源码
- `build.sh`：重编脚本
- `bin/gdmoviewriter.linux.template_debug.x86_64.so`：预编译库
- `engine_async_readback.patch`：引擎异步读回补丁（含独立渲染线程支持）

## 工作方式

- 在 SCENE 初始化阶段注册 `MovieWriter` 子类；`--write-movie` 输出 `.mkv`/`.mp4` 时由本扩展接管。
- `_write_begin` 探测编码器与色度支持，调用 `MovieWriter.set_resize_frames(false)`（需补丁版引擎），并以固定输出尺寸启动 FFmpeg：
  - `pipe:0`：原始视频帧；偶数尺寸默认送 `yuv420p`（`chroma="444"` 时送 `yuv444p`），奇数尺寸/不支持 YUV 时送 `rgb24`。
  - `pipe:3`：48 kHz 立体声 `s16le` 音频，每帧一块（由引擎 dummy 音频驱动混音）。
- `_write_frame` 接受任意视口尺寸并归一化到电影尺寸：同尺寸直接拷贝/转 YUV；2 倍尺寸走 2×2 均值缩小；其他尺寸居中裁剪后双线性缩放。结果与音频一起入队（最多 8 帧），由写线程异步送入管道；主线程不因编码/写盘阻塞，也不因视口尺寸变化丢帧。
- 编码：
  - `auto`/`hevc_nvenc`：`p7 + tune hq + multipass fullres + spatial-aq 1 (aq-strength 10)`，`vbr + cq`；支持 Main10 时输出 `p010le`（容器内为 `yuv420p10le` / HEVC Main 10，mp4 加 `hvc1`），否则 `yuv420p`。
  - `h264_nvenc`：`p6 + tune hq + spatial-aq 1 (aq-strength 10)`，`vbr + cq`，`yuv420p`（H.264 High；`chroma="444"` 时为 High 4:4:4 Predictive）。
  - `libx264`：`veryfast + CRF`；`libx265`：`fast + CRF`。
  - NVENC 编码统一限制 `-maxrate <max_bitrate_kbps>k -bufsize 2×max_bitrate_kbps`（默认 4 Mb/s），避免复杂场景码流暴涨；`libx264`/`libx265` 使用 CRF 控制体积。编码前在视频管道中由程序完成 RGB→BT.709 有限范围 YUV 转换：HEVC 10-bit 路径直接在转换阶段输出 `yuv420p10le`（保留小数精度，避免先在 8-bit 有限范围量化再放大导致暗部渐变条带），再送给 NVENC 编码为 `p010le`。
- 色彩：帧由扩展按 BT.709 有限范围（16..235 / 16..240）直接转换，再通过 `setparams` 把 BT.709 primaries/transfer/matrix/range 写入帧，容器与码流元数据完整；RGB 回退路径使用 `scale`（accurate_rnd/full_chroma_int）后接 `setparams`。
- 音频 AAC 192 kb/s；恒定帧率。
- `_write_end` 关闭管道、等待写线程与 FFmpeg 退出并输出统计。进程被强杀时管道关闭，FFmpeg 仍会收尾，MKV 最安全。

## 项目设置

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `gd_movie_writer/encoder` | `auto` | `auto` / `h264_nvenc` / `hevc_nvenc` / `libx264` / `libx265`；`auto` 优先 HEVC Main10，依次回退 H.264 NVENC、libx264 |
| `gd_movie_writer/max_bitrate_kbps` | `4000` | 峰值码率上限（kbps，bufsize 为 2 倍）；复杂画面达到上限，简单画面按质量码率自适应 |
| `gd_movie_writer/chroma` | `auto` | `auto`：默认使用 4:2:0；`420`：同 4:2:0；`444`：显式请求 4:4:4（软件解码开销大、部分播放器不支持；auto 编码器会优先 h264_nvenc） |
| `gd_movie_writer/ffmpeg_path` | `ffmpeg` | FFmpeg 路径（PATH 或绝对路径） |
| `editor/movie_writer/video_quality` | `0.75` | 映射到 18..46（NVENC `-cq`、x264/x265 `-crf`）；1.0 → 18（高画质），默认 0.75 → 25 |

`editor/movie_writer/movie_file` 需以 `.mkv` 或 `.mp4` 结尾才会选中本扩展；`.avi`/`.png` 仍由 Godot 内置写入器处理。

默认 `auto` 输出 HEVC Main 10 8-bit 源 10-bit 编码（mp4 `hvc1`，MKV HEVC），已在本机 MPlayer（`-vo xv`）、mpv、VLC 验证可正常实时播放；编码 10-bit 能在低码率下保持暗部渐变平滑、减少条带。若要在老设备/浏览器/Windows 默认播放器上获得最大兼容性，可显式使用 H.264：

```ini
[gd_movie_writer]
encoder="h264_nvenc"
max_bitrate_kbps=4000
```

如确需 4:4:4 更锐利的彩色文字（H.264 High 4:4:4 Predictive），可显式设置 `chroma="444"` 并配合 `encoder="h264_nvenc"`，但 MPlayer 等单线程软件解码器在 1080p60 下可能无法实时播放，且部分浏览器/QuickTime/硬件解码器不支持。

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

GTX 1650，1920×1080@60，Forward Mobile，独立渲染线程 `thread_model=2`：

- 默认 `auto`（HEVC Main 10，`q=18`，`maxrate=4000k`）900 帧（15 s）：
  - 输出 HEVC Main 10 / `yuv420p10le`（`hvc1`，BT.709 有限范围，primaries/transfer/matrix/range 完整）+ AAC 48 kHz 立体声；文件 6.09 MB（3.25 Mb/s，约 44 MB/108 s）。
  - 录制耗时 9.24 s（97.4 fps，162.4% 实时）；主线程转换 6.90 ms/帧，写线程 5.54 ms/帧，队列峰值 7，0 错误。
  - 10-bit 直接转换后暗部渐变条带明显改善（同一场景 8-bit 路径放大可见同心条带，10-bit 路径接近实时画面）。
  - MPlayer `-vo xv` 解码 15 s 片段：VC 4.67 s、VO 1.23 s，实时播放有余量，无慢放。
- H.264 兼容模式 `encoder="h264_nvenc"` 300 帧：H.264 High / yuv420p / bt709 tv；文件 0.75 MB（早期简单画面 1.2 Mb/s）；录制 3.10 s（96.8 fps）。
- 对比旧配置（`h264_nvenc` p5 + `maxrate 12M` + q10）：108 s 视频约 153 MB / 11.4 Mb/s；新默认在更小约 70% 体积下使用 HEVC 10-bit + p7/multipass/AQ，暗部渐变与文字边缘更干净。
- 独立渲染线程 `thread_model=2`（Forward+，1920×1080@60）：600 帧录制 4.38 s（136.9 fps，228% 实时），输出 600 帧 / 10.000 s，0 条每帧同步警告；同机 `--render-thread safe` 300 帧 2.92 s（102.8 fps），两种模式性能同一水平。录制日志中一次性出现的 `WARNING: In rare cases the separate rendering thread feature can result...` 是 PR 126034 的项目启动提示，不是同步警告。
- 320×180 确定性帧编号测试（`thread_model=2`）：900 帧全部按 `+1` 连续解码，无丢帧/重复/乱序。
- 无补丁引擎：约 19 fps（960×540）。
