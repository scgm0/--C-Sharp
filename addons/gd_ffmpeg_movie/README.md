# GDFFmpegMovie

Godot 的 GDExtension `MovieWriter`：把视频帧和音频直接送入 FFmpeg 子进程，编码为 MKV/MP4。默认使用 `h264_nvenc`（不可用时回退 `libx264`），优先输出 `yuv444p` 4:4:4 色度并启用多遍分析/AQ，画面文字与彩色描边更锐利；4:4:4 不可用时自动回退 `yuv420p`。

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
  - `pipe:0`：原始视频帧；偶数尺寸按所选色度送 `yuv444p`（默认）或 `yuv420p`，奇数尺寸/不支持 YUV 时送 `rgb24`。
  - `pipe:3`：48 kHz 立体声 `s16le` 音频，每帧一块（由引擎 dummy 音频驱动混音）。
- `_write_frame` 接受任意视口尺寸并归一化到电影尺寸：同尺寸直接拷贝/转 YUV；2 倍尺寸走 2×2 均值缩小；其他尺寸居中裁剪后双线性缩放。结果与音频一起入队（最多 8 帧），由写线程异步送入管道；主线程不因编码/写盘阻塞，也不因视口尺寸变化丢帧。
- 编码：NVENC 使用 `p5 + tune hq + multipass 2 + spatial-aq + temporal-aq + aq-strength 8`，CQ 由 `video_quality` 映射；`libx264` 用 `veryfast` + CRF，`libx265` 用 `fast` + CRF。`yuv444p` 优先、不可用回退 `yuv420p`。
- 色彩：帧由扩展按 BT.709 有限范围（16..235 / 16..240）直接转换，再通过 `setparams` 把 BT.709 primaries/transfer/matrix/range 写入帧，容器与码流元数据完整；RGB 回退路径使用 `scale`（accurate_rnd/full_chroma_int）后接 `setparams`。
- 音频 AAC 192 kb/s；恒定帧率。
- `_write_end` 关闭管道、等待写线程与 FFmpeg 退出并输出统计。进程被强杀时管道关闭，FFmpeg 仍会收尾，MKV 最安全。

## 项目设置

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `gd_movie_writer/encoder` | `auto` | `auto` / `h264_nvenc` / `hevc_nvenc` / `libx264` / `libx265`；不可用时回退 `libx264` |
| `gd_movie_writer/chroma` | `auto` | `auto`：优先 `444`，不支持时回退 `420`；`444`：强制 4:4:4（不可用会警告并回退）；`420`：强制 4:2:0，兼容性最好 |
| `gd_movie_writer/ffmpeg_path` | `ffmpeg` | FFmpeg 路径（PATH 或绝对路径） |
| `editor/movie_writer/video_quality` | `0.75` | 映射到 10..51（NVENC `-cq`、x264/x265 `-crf`）；1.0 → 10 |

`editor/movie_writer/movie_file` 需以 `.mkv` 或 `.mp4` 结尾才会选中本扩展；`.avi`/`.png` 仍由 Godot 内置写入器处理。

4:4:4（H.264 High 4:4:4 Predictive）对彩色文字和边缘最清晰，VLC/mpv/ffplay/ffmpeg 可正常播放；部分浏览器、QuickTime 或硬件解码器不支持 4:4:4，如需广泛兼容或上传到限制格式的平台，请在项目设置中显式设置 `chroma="420"`（4:2:0 兼容性相同但画质仍优于旧参数）。

```ini
[gd_movie_writer]
encoder="libx264"
chroma="420"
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

GTX 1650，1920×1080@60，900 帧（15 秒）：

- 输出 H.264 High 4:4:4 Predictive（`yuv444p`，BT.709 有限范围，primaries/transfer/matrix/range 完整）+ AAC 48 kHz 立体声。
- 文件 23.1 MB，12.3 Mb/s；录制耗时 7.60 s（118.4 fps，197% 实时）；主线程拷贝/转换 2.58 ms/帧，写线程 3.79 ms/帧，队列峰值 7。
- 强制 `chroma="420"` 回归正常：H.264 High / yuv420p，色彩元数据完整；`libx264` 自动 4:4:4 回退可用（软件编码约 21 fps）。
- 960×540 旧配置：600 帧约 4.3–7.7 s；视口由 960×540 切到 1920×1080 的回归测试全部帧正常输出。
- 无补丁引擎：约 19 fps（960×540）。
