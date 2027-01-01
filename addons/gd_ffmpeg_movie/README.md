# GDFFmpegMovie

Godot 的 GDExtension `MovieWriter`：把视频帧和音频送入编码器，输出为 MKV/MP4。默认 `auto` 优先使用 Vulkan Video 零拷贝路径（`vulkan_video`：GPU 内把主视口 RGBA8 转 P010 后经 FFmpeg `hevc_vulkan` 编码 HEVC Main10，10-bit yuv420p10le，实测约 2× 于 NVENC SDK）；设备/驱动或环境不支持时自动回退直连 NVENC SDK 的 `hevc_nvenc`（HEVC Main10），NVENC SDK 也不可用时回退 Intel QSV 的 `hevc_qsv`，再回退 `libx264`。设置 `GDFF_VULKAN_VIDEO=0` 可强制回到旧的 NVENC SDK 默认路径。需要最大兼容性（老播放器、浏览器、Windows 默认解码器）可显式设置 `encoder="h264_nvenc"`。`h264_nvenc` 与 `hevc_nvenc` 现已改为 **直连 NVIDIA NVENC SDK**（参考 OBS `obs-nvenc` 思路自行实现，不走 FFmpeg 的 NVENC 封装），支持 `p1`..`p7` 预设（默认 `p6`）并避开 FFmpeg NVENC 的初始化死锁；码流由扩展内嵌的 libavformat/libavcodec 直接封装为 MP4/MKV（不落临时文件、不依赖 FFmpeg 子进程）；其他编码器仍通过 FFmpeg 子进程完成。

配合引擎异步读回补丁后，录制速度可超过实时；不装补丁也能用，但受基类同步读回和 CPU 缩放限制，约 19 fps（960×540）。

## 目录

- `gd_ffmpeg_movie.gdextension`：扩展描述
- `src/gd_ffmpeg_movie.cpp`：插件主源码
- `src/nvenc_sdk.h/.cpp`：直连 NVENC SDK 的 H.264/HEVC 硬件编码器
- `src/yuv_simd.h`：RGB(A)8 → YUV420 转换（SSE2/AVX2 加速；SDK 模式直接输出 P010/NV12 半平面）
- `thirdparty/ffnvcodec/`：NVIDIA 官方 MIT 许可头文件（`nvEncodeAPI.h` 13.1、`dynlink_cuda.h`）
- `build.sh`：重编脚本
- `bin/gdmoviewriter.linux.template_debug.x86_64.so`：预编译库（debug；编辑器加载）
- `bin/gdmoviewriter.linux.template_release.x86_64.so`：预编译库（release；导出包用）
- `engine_async_readback.patch`：引擎异步读回补丁（含独立渲染线程支持与 `_stall_for_frame` 优化）

## 工作方式

- 在 SCENE 初始化阶段注册 `MovieWriter` 子类；`--write-movie` 输出 `.mkv`/`.mp4` 时由本扩展接管。
- `_write_begin` 探测编码器与色度支持（FFmpeg 探测进程最多等待 3 秒，超时强杀并回退），调用 `MovieWriter.set_resize_frames(false)`（需补丁版引擎）。
  - `h264_nvenc` / `hevc_nvenc`（SDK 模式，偶数尺寸且非 4:4:4）：主线程转换阶段用 SSE2/AVX2 直接输出半平面 P010（HEVC 10-bit）或 NV12（H.264 8-bit），通过 10 帧容量的预分配帧槽位池送给写线程（缓冲跨帧复用）；写线程调用 `NvencSdkEncoder` 编码，得到 Annex-B 码流后交给扩展内嵌的 **libavformat/libavcodec 封装器**（系统 FFmpeg 库 `libavformat`/`libavcodec`/`libavutil`，非子进程）：首个 AU 的 VPS/SPS/PPS 作为 `hvc1` extradata 写入 MP4/MKV 文件头，之后逐 AU 写视频包；音频由内嵌 AAC 编码器（192 kb/s，48 kHz 立体声）按 1024 样本帧编码后与视频交错写入。**不再写 `.gdf_tmp_*` 临时文件，也不在结束时二次封装/重读视频**（此前 SDK 码流走 FFmpeg 裸 HEVC 管道封装在本机有概率卡死，因此改为内嵌库封装）。
  - 其他编码器以及 `chroma="444"`、奇数尺寸等回退路径仍以固定输出尺寸启动 FFmpeg：
    - `pipe:0`：原始视频帧；偶数尺寸默认送 `yuv420p`（`chroma="444"` 时送 `yuv444p`；HEVC 10-bit 路径直接送 `yuv420p10le`），奇数尺寸/不支持 YUV 时送 `rgb24`。
    - `pipe:3`：48 kHz 立体声 `s16le` 音频，每帧一块（由引擎 dummy 音频驱动混音）。
- `_write_frame` 接受任意视口尺寸并归一化到电影尺寸：同尺寸直接拷贝/转 YUV；2 倍尺寸走 2×2 均值缩小；其他尺寸居中裁剪后双线性缩放。源像素通过 `PackedByteArray::ptr()` 零拷贝读取（不再复制 8.29 MB/帧），转换输出写入预分配槽位池中的帧槽位；主线程最多等队列空出（队列上限 8 帧），写线程编码/封装与主线程转换并行，不因视口尺寸变化丢帧。
- **ABGR 直供（默认）**：SDK 模式下同尺寸的 RGBA8 帧不再在主线程做 RGB→YUV，而是把源 `PackedByteArray` 的引用（线程安全引用计数共享，不复制像素）随槽位传给写线程，由 `NvencSdkEncoder` 以 `NV_ENC_BUFFER_FORMAT_ABGR`（RGBA8 字节序）输入，RGB→YUV 转换与 Main10 编码都在 NVENC 内部完成；写线程只做 `src_stride` 感知的输入缓冲拷贝（1080p 为一次 8.29 MB 大块 memcpy，`encode` 约 4.2 ms/帧）。初始化失败会自动回退旧 P010/NV12 输入；`GDFF_NV_INPUT=p010` 可强制旧路径对比，`GDFF_NV_PROF=1` 可看 `abgr8/p010le` 与各步骤耗时。ABGR 输出码流与旧路径一致（HEVC Main10 `yuv420p10le` / `hvc1` / BT.709 tv），非直供（源 2×2 缩小或双线性缩放后仍是 RGB24，走原 P010/NV12 转换路径）。
- AVX2 的 P010（HEVC）转换对大尺寸对齐帧默认使用非临时存储（`movntdq`，避免 6.2 MB 输出触发写分配；480p 以下/非 16 字节对齐路径回退普通存储），可用 `GDFF_CONV_NT=0` 关闭对比；NVENC 侧输入缓冲从 4 降到 3（2 帧在飞 + 1 帧填充）以缩小工作集（ABGR 直供时拷贝量约为 P010 路径的两倍但省掉主线程转换，适合并发带宽紧张的场景）。
- 音频 AAC 编码默认使用 FFmpeg 自带配置；可用环境变量 `GDFF_AAC_CODER=fast` 或 `GDFF_AAC_NMR_SPEED=0..4` 试用更快但质量略低的编码（实测 1800 帧 `feed_a` 约 0.64 → 0.32 ms/帧）。
- 诊断：`GDFF_NV_PROF=1` 时写线程退出会输出 NVENC 各步骤耗时（`lock_input / copy / unlock_input / encode_picture / drain_lockbs` 每帧均值），`GDFF_NV_TUNING=ll|ull|uhq`、`GDFF_NV_AQ`、`GDFF_NV_AQ_STRENGTH`、`GDFF_NV_TEMPAQ`、`GDFF_NV_MULTIPASS` 为 NVENC 调参实验变量；`GDFF_NV_AQ=0` 会覆盖项目设置 `gd_movie_writer/aq`。`GDFF_NV_INPUT=p010` 强制旧 P010/NV12 输入（空字符串视为未设置）。
- NVENC 初始化在主线程 `_start_sdk_mux()` 同步完成以先确定实际输入格式（ABGR 或回退 P010/NV12，`sdk_abgr_active_` 在首帧写入前已知）；初始化线程在启动写线程前 `UnbindThread()` 弹出 CUDA 上下文，写线程启动时 `BindThread()` 再把它设为该线程 current，写线程退出时 `Destroy()` 自行确保上下文 current。
- 编码：
  - `auto`（默认）：SDK 可用时等价于 `hevc_nvenc`（直连 NVENC SDK，HEVC Main10）；SDK 不可用时等价于 `hevc_qsv`；再不可用回退 `libx264`。
  - `hevc_qsv`（显式或 auto 回退）：`-preset veryfast -global_quality <q> -maxrate -bufsize`，输出 `p010le` 的 HEVC Main 10（容器内 `yuv420p10le`，mp4 加 `hvc1`）；FFmpeg 自动把输入 `yuv420p10le` 转为 QSV 所需硬件帧。
  - `hevc_nvenc`：**NVENC SDK 直连**（`mode=nvenc_sdk`）：支持 `gd_movie_writer/preset`（默认 `p6`）、VBR target quality、空间 AQ（`gd_movie_writer/aq` 默认开、强度 10）、ABGR 直供（默认，回退 Main10 10-bit P010）；Temporal AQ 关闭（本机驱动下 HEVC 开 Temporal AQ 会崩溃）；无 B 帧、无 lookahead，立即输出，输出 `yuv420p10le`（mp4 加 `hvc1`）。
  - `h264_nvenc`：**NVENC SDK 直连**（`mode=nvenc_sdk`）：支持 `gd_movie_writer/preset`（默认 `p6`）、VBR target quality、空间 AQ（`gd_movie_writer/aq`）+ temporal AQ 1、ABGR 直供（回退 NV12），无 B 帧/lookahead，输出 `NV12`（H.264 High / yuv420p）；峰值码率默认 12 Mb/s（见 `max_bitrate_kbps`）。仅 `chroma="444"` 或奇数尺寸回退 FFmpeg h264_nvenc（High 4:4:4 Predictive）。
  - `libx264`：`veryfast + CRF`；`libx265`：`fast + CRF`。
  - 硬件编码统一限制 `maxrate = max_bitrate_kbps kbps`、`bufsize = 2×max_bitrate_kbps`（默认 12 Mb/s），避免复杂场景码流暴涨；SDK 的 `maxrate` 直接作为 VBR 的峰值码率上限；`libx264`/`libx265` 使用 CRF 控制体积。编码前在视频管道中由程序完成 RGB→BT.709 有限范围 YUV 转换：HEVC 10-bit 路径直接在转换阶段输出 `yuv420p10le`（保留小数精度，避免先在 8-bit 有限范围量化再放大导致暗部渐变条带）。
- 色彩：帧由扩展按 BT.709 有限范围（16..235 / 16..240）直接转换，再通过 `setparams` 把 BT.709 primaries/transfer/matrix/range 写入帧，容器与码流元数据完整；RGB 回退路径使用 `scale`（accurate_rnd/full_chroma_int）后接 `setparams`。SDK 的 ABGR 输入把 RGB→YUV 交给 NVENC 内部完成（VUI 设 BT.709；输出仍为 HEVC Main10 `yuv420p10le` / BT.709 tv）。
- 音频 AAC 192 kb/s；恒定帧率。
- `_write_end` 等待写线程收尾（NVENC EOS、封装器写尾部索引）、关闭管道并输出统计；SDK 模式日志为 `(libavformat mux)`，`mux=` 统计内嵌封装器 Open+Finish 的耗时（通常几十毫秒内）；非 SDK 模式仍由 FFmpeg 子进程完成封装。
- 帧率：按 `--fixed-fps` 支持任意帧率（24/25/30/40/50/60 等均已验证）。内嵌封装器的文件头延后到首个视频 AU 参数集就绪后再写；在文件头写入前产生的 AAC 包会先缓存在 `deferred_audio_`，`EnsureHeader()` 写完 `avformat_write_header()` 后再按顺序送出——否则低帧率（每视频帧音频样本 > 1024，即 fps < 47）时首帧音频会先于文件头写入，libavformat 的 `FFStream.priv_pts` 尚未初始化（den=0），`frac_add()` 除零会触发 SIGFPE 崩溃。

## 项目设置

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `gd_movie_writer/encoder` | `auto` | `auto` / `vulkan_video` / `hevc_nvenc` / `hevc_qsv` / `h264_nvenc` / `libx264` / `libx265`；`auto` 默认优先 `vulkan_video`（Vulkan Video 零拷贝路径：GPU 内 RGBA8→P010→Vulkan Video HEVC Main10 编码，需引擎补丁与 NVIDIA Vulkan Video），不可用时自动回退 NVENC SDK 的 `hevc_nvenc`，再回退 `hevc_qsv`、`libx264`；显式 `hevc_nvenc`/`h264_nvenc` 走 NVENC SDK 直连；`hevc_vulkan` 为 `vulkan_video` 别名；录制时可用 `GDFF_VULKAN_VIDEO=1` 强制选择、`GDFF_VULKAN_VIDEO=0` 强制回到 NVENC SDK 自动选择 |
| `gd_movie_writer/max_bitrate_kbps` | `12000` | 峰值码率上限（kbps，bufsize 为 2 倍）；复杂画面达到上限，简单画面按质量码率自适应；SDK 模式直接限制 VBR 峰值。默认 12000（较此前 8000 画质进一步提升），需要更小体积可下调到 3000–8000 |
| `gd_movie_writer/preset` | `p6` | NVENC SDK 编码预设 `p1`..`p7`：p5 最快、p6 均衡、p7 画质最好但最慢；非法值告警后回退 `p6`。仅 SDK 模式（`hevc_nvenc`/`h264_nvenc`）生效 |
| `gd_movie_writer/aq` | `true` | NVENC 空间自适应量化（spatial AQ，强度 10）。设为 `false` 可显著提升录制速度（1080p60 HEVC 实测 1800 帧 197→234 fps、`encode` 4.32→2.73 ms/帧，约快 15~20%），代价是码率/文件体积约增 5%（9.66→9.95 Mb/s）；同源离线对比 AQ 开/关 PSNR≈53 dB、SSIM≈0.999，画质差异很小。仅 SDK 模式生效；录制时也可用 `GDFF_NV_AQ=0/1` 临时覆盖 |
| `gd_movie_writer/chroma` | `auto` | `auto`：默认使用 4:2:0；`420`：同 4:2:0；`444`：显式请求 4:4:4（软件解码开销大、部分播放器不支持；auto 编码器会优先 h264_nvenc） |
| `gd_movie_writer/ffmpeg_path` | `ffmpeg` | FFmpeg 路径（PATH 或绝对路径） |
| `gd_movie_writer/vulkan_quality_level` | `-1` | Vulkan Video 专用 qualityLevel 0..6（越大画质越高/越慢；GTX 1650 驱动上限 6）。`-1` 表示按 `editor/movie_writer/video_quality` 线性映射 `int(q*6+0.5)`；显式 0..6 直接指定，不再受 `video_quality` 影响。仅 Vulkan Video 路径生效；`GDFF_VK_QUALITY` 环境变量优先级最高 |
| `gd_movie_writer/vulkan_async_depth` | `2` | Vulkan Video / FFmpeg `hevc_vulkan` 编码队列异步深度 1..8：越大吞吐越高但延迟与在飞帧数越多。也可用 `GDFF_VK_ASYNC_DEPTH` 覆盖 |
| `editor/movie_writer/video_quality` | `0.75` | 映射到 16..46（NVENC `-cq` / SDK targetQuality、x264/x265 `-crf`）；Vulkan Video 路径线性映射为 qualityLevel `0..6`（`int(q*6+0.5)`：0.5→3、0.75→5、1.0→6；可用 `gd_movie_writer/vulkan_quality_level` 或 `GDFF_VK_QUALITY` 覆盖）。1.0 → 16（高画质），默认 0.75 → 24 |

`gd_movie_writer/*` 在扩展初始化时通过 `ProjectSettings.add_property_info()` 动态注册编辑器提示（不改引擎）：`encoder`/`chroma`/`preset` 为字符串枚举下拉，`max_bitrate_kbps`/`vulkan_quality_level`/`vulkan_async_depth` 为数值范围，`aq` 为布尔。只填充空缺项，不覆盖 `project.godot` 中已有值；保持默认值的项不会写入 `project.godot`，在编辑器 Project Settings 中改过后才会持久化。

Vulkan Video 路径相关环境变量：`GDFF_VULKAN_VIDEO=1`（不写项目设置也可启用）、`GDFF_VULKAN_VIDEO=0`（强制关闭，`auto` 走旧的 NVENC SDK 默认路径）、`GDFF_VK_QUALITY=0..6`（覆盖 `gd_movie_writer/vulkan_quality_level`）、`GDFF_VK_ASYNC_DEPTH`（覆盖 `gd_movie_writer/vulkan_async_depth`）。该路径要求：主视口为 RGBA8（非 HDR）、视口尺寸等于录制分辨率（不支持录制中窗口缩放）、设备具备 `VK_KHR_video_queue/video_encode_queue/video_encode_h265/video_maintenance1`（GTX 1650 + 驱动 620.85.02 已验证）；否则自动回退 NVENC SDK 并给出 WARNING。

`editor/movie_writer/movie_file` 需以 `.mkv` 或 `.mp4` 结尾才会选中本扩展；`.avi`/`.png` 仍由 Godot 内置写入器处理。

默认 `auto`（`hevc_nvenc` 直连 SDK）输出 HEVC Main 10 8-bit 源 10-bit 编码（mp4 `hvc1`，MKV HEVC），已在本机 MPlayer（`-vo xv`）、mpv、VLC 验证可正常实时播放；编码 10-bit 能在低码率下保持暗部渐变平滑、减少条带。

> **关于 NVENC / 为什么直连 SDK**：在本机 GTX 1650（NVIDIA 620.85.02）+ FFmpeg 9.1 + Godot Vulkan 环境下，FFmpeg 的 `hevc_nvenc` 初始化会偶发无限期卡死（停在 `Nvenc initialized / CQ mode enabled`，输出 0 字节），独立运行 FFmpeg 也能复现；FFmpeg 的 h264_nvenc 也受限于 p7/lookahead 卡死。OBS Studio 是 GPL-2.0 开源软件，其 `obs-nvenc` 直接加载 `libcuda.so.1` / `libnvidia-encode.so.1` 并调用 `NvEncodeAPICreateInstance`，不经过 FFmpeg。本扩展未拷贝 OBS 代码，而是基于 NVIDIA MIT 许可头文件实现了 `NvencSdkEncoder`，`h264_nvenc`/`hevc_nvenc` 显式选择及默认 `auto` 的 `hevc_nvenc` 均走这条稳定路径。依赖驱动提供的上述两个动态库（通常 NVIDIA 驱动自带）；SDK 不可用时显式 nvenc 会警告并回退 `libx264`。

若要在老设备/浏览器/Windows 默认播放器上获得最大兼容性，可显式使用 H.264：

```ini
[gd_movie_writer]
encoder="h264_nvenc"
max_bitrate_kbps=12000
```

如确需 4:4:4 更锐利的彩色文字（H.264 High 4:4:4 Predictive），可显式设置 `chroma="444"` 并配合 `encoder="h264_nvenc"`，但 MPlayer 等单线程软件解码器在 1080p60 下可能无法实时播放，且部分浏览器/QuickTime/硬件解码器不支持。

## 编译

预编译库基于 Godot 4.8 API 的 godot-cpp（默认路径 `~/Godot4/godot-cpp-4.8`）。`build.sh` 同时编译 `src/gd_ffmpeg_movie.cpp`、`src/nvenc_sdk.cpp` 与 `src/vulkan_video.cpp`（`--release` 编 release 库到 `bin/gdmoviewriter.linux.template_release.x86_64.so`），头文件包含 vendored 的 `thirdparty/ffnvcodec/`，`src/vulkan_convert_spv.h` 为预编译 SPIR-V；因 SDK 模式内嵌 libavformat/libavcodec/libavutil 封装与 AAC 编码，编译需要系统 FFmpeg 开发库（Ubuntu：`libavformat-dev libavcodec-dev libavutil-dev`，`pkg-config --cflags/--libs libavformat libavcodec libavutil` 可用；否则回退 `-lavformat -lavcodec -lavutil`），最终链接 `$AV_LIBS -ldl -lpthread`。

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
- `servers/rendering/rendering_device.cpp`（`_stall_for_frame`）：
  - 异步读回的 `PackedByteArray` 改用 32 个轮换缓冲（原来单个 `thread_local` 缓冲在 `ptrw()` 时因上一帧仍被主线程引用而触发 CowData 整块写时复制，1080p 每帧约 8.3 MB 额外 memcpy；扩展的 ABGR 直供会在 10 个槽位池中跨线程持有源引用多帧，32 个轮换缓冲覆盖 10 个槽位池与在途延迟，避免复用仍被跨线程持有的缓冲）；
  - 纹理下载的行拷贝直接使用下载 staging 块已持有的持久映射 `StagingBufferBlock::data_ptr`（按 `driver_id` 查找），不再对 510 个 region 逐个 `buffer_map/buffer_unmap`；
  - 行拷贝（RGBA8 1080p 每帧 30×17 个 64×64 region、每行 256 字节）在行宽/步长/地址 16 字节对齐且行宽 ≥64 字节时改用手写 SSE2 非临时写（`_mm_stream_si128` + `_mm_sfence`），避免走 glibc `memcpy` 的中尺寸分支（此前渲染线程约 71% 用户态样本耗在这里）；其他格式/尺寸仍走逐行 `memcpy`。
- 完整 diff 见 `engine_async_readback.patch`（早期异步读回补丁，含 `main/main.cpp`、`movie_writer.cpp/.h`、`rendering_device.cpp` 四个文件）；Vulkan Video 路径的额外引擎补丁（PR #114940 额外扩展设置、video 扩展与 timeline/sync2/videoMaintenance1 特性、`RenderingDevice::driver_callback_add_bind`/`add_timeline_wait_bind`/`add_timeline_signal_bind`、`MovieWriter.set_direct_gpu_frames`）见 `engine_vulkan_video.patch`（两个补丁均已应用到当前引擎树，release 模板与 export 包二进制已同步）；编辑器二进制为 `/home/scgm/GodotBuild/godot/bin/godot.linuxbsd.editor.dev.x86_64.llvm.mono`，release 模板为 `/home/scgm/GodotBuild/godot/bin/godot.linuxbsd.template_release.x86_64.llvm.mono`。
- 重编引擎（增量；参数需与 `.scons_env.json` 一致）：
  ```bash
  cd /home/scgm/GodotBuild/godot
  # release 模板（导出用；编译后拷到 export/球武道 C Sharps.x86_64）
  scons platform=linuxbsd target=template_release module_mono_enabled=yes linker=mold lto=thin optimize=speed use_llvm=yes scu_build=yes production=yes fast_unsafe=yes disable_path_overrides=yes disable_xr=yes speechd=yes static_cpp=yes tests=no debug_symbols=no accesskit=no -j7
  # editor（编辑器/命令行 --path 运行用）
  scons platform=linuxbsd target=editor linker=mold lto=thin optimize=none use_llvm=yes scu_build=yes scu_limit=0 module_mono_enabled=yes production=yes dev_build=yes disable_path_overrides=yes accesskit=no speechd=yes disable_xr=yes warnings=all werror=no debug_symbols=no tests=no custom_modules= -j7
  ```

## 实测

GTX 1650，1920×1080@60，Forward Mobile，独立渲染线程 `thread_model=2`：

- **Vulkan Video 零拷贝路径（路径 A；现为 `auto` 默认；`GDFF_VULKAN_VIDEO=1`，release 导出包，3600 帧 / 60 s，`GDFF_VK_QUALITY=0`，Dummy 音频）**：**471.5 fps**（7.636 s wall，786% 实时），文件 88.1 MB（10.2 Mb/s）；`worker_pipe_write=2.00 ms/帧`、`encode=1.40`、`feed_v=0.039`、`feed_a=0.53`、`main_copy=0.000`、`main_queue_wait=0.71`、`max_queue=8`；同条件 NVENC SDK（`GDFF_NV_AQ=0`）3600 帧 226.2 fps（15.916 s，87.2 MB，`encode=2.47`、`worker_pipe_write=3.09`、`max_queue=3`）→ **约 2.08× 提升**，瓶颈从写线程 NVENC 拷贝+编码转移到 FFmpeg 编码队列/AAC，并接近纯渲染上限（450–572 fps）。
  - 默认 `auto`（不设任何环境变量）30 帧小测：`encoder=vulkan_video mode=vulkan_video quality=6`（`project.godot` 的 `movie_writer/video_quality=1.0` 映射为 qualityLevel 6，画质优先；追求速度可设 `GDFF_VK_QUALITY=0` 或降低 `video_quality`），`GDFF_VULKAN_VIDEO=0` 则回到 `encoder=hevc_nvenc mode=nvenc_sdk`。
  - 600 帧：`GDFF_VK_QUALITY=0` 348.8 fps（1.720 s，编码日志 `quality=0`）；`quality=6` 293.2 fps（2.046 s）；同条件 NVENC SDK `GDFF_NV_AQ=0` 195.6 fps（3.068 s）。
  - 输出校验：ffprobe `hevc Main 10 / yuv420p10le / 1920×1080 / 60/1 / 3600 帧 / 60.0 s` + AAC LC 48 kHz 立体声；无 `Parameter "tex" is null`、无 VUID。首帧抽样色值与 NVENC 输出对比 PSNR ≈ 39.6 dB、逐像素颜色一致（长时对比帧间画面因游戏模拟非确定性自然发散）。
  - 实现：扩展 `src/vulkan_video.{h,cpp}` 用 `dlopen("libvulkan.so.1")` 操作 Godot 的 `VkDevice`，内嵌 compute shader（`src/vulkan_convert_spv.h`，RGBA8→BT.709 limited 10-bit，与 `yuv_simd.h` 同公式）经引擎 `driver_callback_add_bind` 插入 RDG，把主视口纹理在 GPU 上转为 P010 到自建 `AVVkFrame`（自定义 `AVBufferPool`：P010 multiplane 图 + Y/UV storage buffer + timeline semaphore），用引擎 `add_timeline_wait_bind/add_timeline_signal_bind` 与 FFmpeg `hevc_vulkan`（外部 `AVVulkanDeviceContext` 挂同一 `VkDevice`，同 video encode 队列族 4）同步，码流仍经 `SdkStreamMuxer` 封装。引擎补丁（`get_device_enabled_extensions`、`driver_callback_add_bind`、timeline wait/signal 附加提交、`MovieWriter.set_direct_gpu_frames`、video 扩展与 timeline/sync2/videoMaintenance1 特性启用等）见 `engine_vulkan_video.patch`。
  - 关键修复：引擎回调 `RDD::CommandBufferID` 因有用户定义拷贝构造在 Itanium ABI 下按隐藏引用传递，扩展须用同构非平凡结构体按值接收（否则 `id` 被解引用成垃圾导致驱动崩溃）；HEVC NAL 头为 2 字节，SdkStreamMuxer 的 `first_slice` 判断需读 `p_nal[hdr+2]` 的 0x80（否则多 slice 帧被误合并/丢帧）；`_start_vulkan_video` 需等根窗口/视口分配后初始化（`_write_begin` 时视口为 4×4 占位）并每帧刷新 RD 纹理 RID。

- **低帧率修复（`--fixed-fps < 50` 录制崩溃）**：此前 `--fixed-fps 24/25/30/40` 会在首帧音频包触发 `av_interleaved_write_frame` 时因 `FFStream.priv_pts.den=0` 除零 SIGFPE（EXIT=136、0 字节输出）；现已缓存文件头之前的音频包到 `deferred_audio_` 并在文件头写入后送出。修复后 `--fixed-fps 30/40/60`（每段 3 s，90/120/180 帧）均正常：HEVC Main 10 / hvc1 / yuv420p10le / 1920×1080 / BT.709 tv / 30/1、40/1、60/1 帧率与帧数正确，AAC 48 kHz 立体声 142 帧 / 3.008 s；editor 二进制 `--fixed-fps 30` 60 帧同样正确；`--fixed-fps 30` MKV（P010）也正常。

- **第四轮：NVENC 空间 AQ 开关（`gd_movie_writer/aq`）+ ABGR/P010 判断修复（release 导出包 1800 帧，HEVC Main10 `p6 q16 maxrate=12000k`，Dummy 音频）**：
  - 默认（ABGR 直供，`aq=1`）：9.137 s wall（197.0 fps，328% 实时），`conv=0.000046`、`encode=4.32`（`copy=1.29`、`encode_picture=2.96`、`drain=0.038`）、`feed_a=0.49`、`main_queue_wait=3.12`、`worker_pipe_write=4.85`；文件 36.9 MB（视频 9.66 Mb/s）。
  - `aq=0`（关闭 AQ）：7.694 s wall（**234.0 fps**，390% 实时；3000–4000 帧长测 224–229 fps），`encode=2.73`（`copy=1.57`、`encode_picture=0.13`、`drain_lockbs=0.98`）、`feed_a=0.58`、`main_queue_wait≈0`、`worker_pipe_write=3.35`、`max_queue=3`；文件 38.0 MB（视频 9.95 Mb/s，+3–5%）。→ 关闭 AQ 后写线程从 4.85→3.35 ms/帧，端到端提升约 19%；此时写线程仍是唯一瓶颈（主线程/渲染线程几乎空闲）。
  - `GDFF_NV_INPUT=p010`（旧 P010 路径）：900 帧 4.632 s（194.3 fps），`conv=2.77`、`encode=3.94`（`copy=1.65`、`encode_picture=2.19`），与 ABGR 默认（188–197 fps）持平；`GDFF_NV_AQ=0` 在 P010 下 900 帧 204 fps。
  - AQ 强度：只要 `enableAQ=1`，`aqStrength` 0/4/6/10/15 性能都在 ~183–186 fps（600 帧），只有 `enableAQ=0` 才快（204 fps）——与强度数值无关。
  - 离线同源画质对比（真实 1080p60 HEVC 视频解码后以 AQ=1 / AQ=0 各重编 30 s，p6 q16 12Mbps）：AQ=1 33.0 MB / 356 fps，AQ=0 35.0 MB / 388 fps，AQ=1 vs AQ=0 `PSNR y=52.22 dB (avg 53.06)`、`SSIM All=0.999092` → 同源下画质差异极小，AQ=0 体积约大 6%。
  - 修复：`GDFF_NV_INPUT` 为空的字符串时主线程/写线程对 ABGR 的判断曾不一致（主线程走直供、写线程用 P010 缓冲 → 产生只有 0.8 MB 的坏码流）；现在空串视为未设置，且 NVENC 初始化移到主线程同步完成使 `UsesAbgrInput()` 在首帧前确定。
  - 写线程 `GDFF_NV_PROF=1`（900 帧，ABGR+aq0）：`copy=1.68`、`encode_picture=0.14`、`drain_lockbs=0.91`、`unlock=0.05`、`lock=0.002`；主线程 `conv≈0`。
  - 零拷贝补充实验：普通 `malloc` 内存 `cuMemHostRegister(DEVICEMAP|PORTABLE)` 可以成功注册为 NVENC `CUDADEVICEPTR` 输入（`nvEncRegisterResource` 返回 0，`map=0.005 ms`），但无 2 帧在飞流水线时单帧同步 `nvEncLockBitstream` 等待 3.46 ms，300 帧合计 3.52 ms/帧，约等于当前 copy+encode 总耗时；未接入。


- **第三轮：ABGR 直供 + 引擎读回轮换缓冲 32（默认路径；release 导出包 1800 帧，`GDFF_NV_PROF=1`）**：
  - 默认 ABGR：9.11 s wall（197.5 fps，329% 实时），36.7 MB，`conv=0.00002 ms/帧`、`main_copy=0.004 ms/帧`、`main_queue_wait=3.15–4.0`（主/渲染线程等写线程）、`worker_pipe_write=4.77`、`encode=4.22`（`copy=1.29`、`encode_picture=2.86`）、`feed_a=0.51`；`CPU render 0.44 ms/帧`、`Encoding 3.22`。ffprobe：HEVC Main 10 / hvc1 / yuv420p10le / 1920×1080 / BT.709 tv / 60/1 / 1800 帧 / 30.000 s；AAC LC 48 kHz 立体声 1408 帧 / 30.016 s。
  - 同条件对比旧路径（`GDFF_NV_INPUT=p010`）：8.94 s（201.3 fps），`conv=2.51`、`encode=3.83`（`copy=1.52`、`encode_picture=2.20`）、`feed_a=0.65`。→ ABGR 把主线程转换清零（`conv 2.5→0.00002 ms/帧`），但写线程的输入拷贝翻倍到 8.29 MB/帧（`encode 3.8→4.2 ms`），端到端与 P010 路径持平略低（187–205 fps 区间噪声内，写线程成为唯一瓶颈）；价值在于 CPU 占用/内存流量分布（主线程/渲染线程空出，`CPU render` 0.44 ms/帧）。
  - 读回轮换缓冲 32：用 memprof 验证 ABGR 路径下渲染线程不再出现 8.29 MB CowData 写时复制（环 4 时 900 帧约 7.4 GB、环 32 时无该桶，COW 降到 0.4 次/帧引擎其它）。
  - 零拷贝（NVENC 直接读 CUDA pinned/设备内存）已验证可行但未接入：`cuMemHostAlloc(DEVICEMAP|PORTABLE)` + `cuMemHostGetDevicePointer` 能注册 `NV_ENC_INPUT_RESOURCE_TYPE_CUDADEVICEPTR`（`pitch=W*4`），但无流水线单帧 `nvEncLockBitstream` 等待使速度仅 ~118 fps；设备内存 `cuMemAllocPitch` 注册可行但 H2D（PCIe gen1 x16）同步拷贝 1.2–1.8 ms/帧，收益被抵消。
  - `GDFF_NV_SKIP_COPY` 仅用于实验（已从发布代码移除）。

- **录制性能第二轮优化后（引擎 `_stall_for_frame` 轮换缓冲/持久映射/SSE2 非临时写行拷贝 + AVX2 非临时写 P010 直出 + NVENC 3 缓冲 + 紧密排列输入单块拷贝 + 内嵌 libavformat/AAC）**：
  - 不开录制（`--fixed-fps 60 --disable-vsync --print-fps --audio-driver Dummy`，导出包）：约 541 fps（1.84 mspf）。
  - 导出包（release 模板）1800 帧（30 s）：多次 8.92–9.17 s wall（196–202 fps，315–338% 实时；最好 201.8 fps / 8.919 s），文件 41.8–41.8 MB（约 10.8 Mb/s），`main_copy=2.42–2.67 ms/帧`、`conv=2.41–2.66`、`main_queue_wait=0.19–0.26`、`max_queue=8`、`worker_pipe_write=4.21–4.46`、`mux=2.4–2.8 ms`、`data=0.0005`、`encode=3.57–3.68`、`feed_v=0.044`、`feed_a=0.59–0.74`；Godot 日志 `CPU render 0.49 ms/帧`、`GPU render 0.43`、`Encoding 2.69`。ffprobe：HEVC Main 10 / yuv420p10le / hvc1 / 1920×1080 / BT.709 tv / r/avg_frame_rate=60/1 / nb_frames=1800 / duration=30.000 s；AAC LC 48 kHz 立体声 1408 帧 / 30.016 s。
  - 对比（同一引擎补丁后、未加 AVX2 NT/NVENC fastpath 前，b13 记录）：1800 帧约 10.0–11.1 s（162–179 fps），`conv=3.2–3.5`、`encode=4.0–4.4`；900 帧 168–173 fps。更早（第二轮优化启动前的初始状态）1800 帧 12.2–13.4 s（135–147 fps，editor）与 11.65 s（154.5 fps，导出包）。
  - 6000 帧（100 s）连续录制：33.02 s wall（181.7 fps，302.9% 实时），文件 134.3 MB，`conv=2.42`、`encode=3.99`、`feed_a=0.66`，无卡死。
  - editor 二进制 900 帧：5.75 s（156.5 fps），`conv=1.55`、`encode=3.67`、`feed_a=0.52`；ffprobe 900 帧 / 15.000 s 正确（editor 与导出包 conv 读数波动/差异原因未完全查清；端到端以导出包更快）。
  - NVENC 耗时细分（`GDFF_NV_PROF=1`，900 帧导出包）：`lock_input=0.002 ms`、`copy=1.66 ms`（3 缓冲；此前 4 缓冲 1.95 ms、逐行 copy 约 2.0+）、`unlock_input=0.056 ms`、`encode_picture=1.98 ms`（Linux 同步模式不可异步，`enableEncodeAsync=1` 在该平台不支持）、`drain_lockbs=0.045 ms`；同时 `encode` 合计约 3.75 ms/帧。
  - AVX2 P010 转换孤立 bench：普通存储 1.24–1.25 ms/帧 → 非临时存储 1.14 ms/帧（1080p 读 8.29 MB + 写 3.11 MB 理论带宽下限约 0.72–0.9 ms）。并发三阶段（staging 写入 / AVX2 转换 / NVENC 输入拷贝）下总内存带宽成为瓶颈（合计约 1.9–2.0 阶段/秒）。
  - 线程 CPU（导出包 1800 帧全程）：Render Thread 7.06 s、主线程 6.80 s、写线程 4.65 s、.NET Tiered JIT 0.78 s；perf 采样显示 Render Thread 的 libc memcpy 占比从 71% 降到 2%（SSE2 NT 行拷贝），主线程扩展 `rgba_avx2<3>` 占约 80%，写线程 libc 67.7% + libavcodec 21.9%。
  - AAC 选项：默认 vs `GDFF_AAC_CODER=fast`，1800 帧各 3 次：wall 8.87–8.94 s vs 8.93–9.03 s（差异在噪声内），`feed_a` 0.50–0.65 vs 0.31–0.34 ms/帧；默认保留 FFmpeg 默认 nmr 最高质量，需要时可用环境变量开启 fast。
  - 一次运行开销（进程 wall 减录制 wall）：约 1.0–1.1 s（启动/初始化/退出）。

- 第一轮优化后（内嵌封装/P010 直出/槽位池，历史数据）：默认 `auto`（本机为直连 SDK `hevc_nvenc`，HEVC Main 10，`q=16`，`maxrate=12000k`，`preset p6`，内嵌 libavformat 封装、P010 直出、槽位池复用）：
  - 600 帧（10 s）：文件 3.48 MB（2.78 Mb/s），录制 7.13 s（84.1 fps，140.2% 实时），`main_copy=2.61 ms/帧`、`main_queue_wait=0.26 ms/帧`、`worker_pipe_write=6.60 ms/帧`、`mux=11.7 ms`；输出 HEVC Main 10 / `yuv420p10le`（`hvc1`，BT.709 有限范围完整，r/avg_frame_rate 60/1，600 帧 / 10.000 s）+ AAC 48 kHz 立体声 470 帧 / 10.005 s；0 错误。
  - 900 帧（15 s）：文件 10.62 MB（5.67 Mb/s），录制 9.96 s（90.4 fps，150.7% 实时），`main_copy=2.49 ms/帧`、`main_queue_wait=0.23 ms/帧`、`worker_pipe_write=6.43 ms/帧`、`mux=9.3 ms`；对比旧实现同机同设置 900 帧：13.47 s（66.8 fps），`main_copy=5.26 ms/帧`、`worker_pipe_write=11.31 ms/帧`、`mux=724.6 ms`。
  - 1800 帧（30 s）：文件 28.79 MB（7.67 Mb/s），录制 19.08 s（94.3 fps，157.2% 实时），`main_copy=2.38 ms/帧`、`main_queue_wait=0.07 ms/帧`、`worker_pipe_write=6.11 ms/帧`、`mux=2.1 ms`；对比旧实现同机 1800 帧：22.52 s（79.9 fps），`main_copy=4.52 ms/帧`、`worker_pipe_write=11.31 ms/帧`、`mux=323.2 ms`。字节体积与旧实现基本持平（同一场景/码率控制）。
  - 1800 帧 preset 对比（同场景，p5/p6/p7 各一次）：p5 17.24 s（104.4 fps）28.64 MB；p6 17.05 s（105.6 fps）28.67 MB；p7 20.37 s（88.4 fps）28.51 MB。p5/p6 体积基本一致，p6 略快，p7 慢约 15–18%，默认取 `p6`。
  - 连续多轮 600/900/1800 帧录制均正常完成（无卡死、无丢帧，输出帧数准确）。
  - 此前旧默认（`p7`，临时文件 + 结束后 FFmpeg 二次封装）：900 帧（15 s）文件 9.37 MB（4.99 Mb/s），录制 9.77 s（92.2 fps），主线程 5.17 ms/帧、写线程 9.94 ms/帧、结束封装 123.6 ms；再此前 `q=18/maxrate=2600k` 为 4.20 MB（2.23 Mb/s）。
  - 阶段实测（优化前，完整一局 74859 帧 799.1 s）：`main_copy=4.32 ms/帧`、`main_queue_wait=1.22 ms/帧`、`worker_pipe_write=10.06 ms/帧`、`mux=4761.9 ms`；分析表明主线程 RGB→YUV10 标量转换约 2.9 ms/帧 + 平面→半平面 1.08 ms/帧 + 每帧 6.2 MB 分配等是主要消耗。
- 显式 `encoder="hevc_qsv"`（本机 Intel UHD 630，QSV 硬件编码，`q=18`，`preset veryfast`）：
  - 600 帧（10 s）：输出 HEVC Main 10 / `yuv420p10le`（`hvc1`，BT.709 有限范围完整）+ AAC 48 kHz 立体声；文件 3.0 MB（2.47 Mb/s）；录制耗时 9.80 s（61.2 fps，102.1% 实时）；主线程转换 10.9 ms/帧，写线程 10.1 ms/帧，队列峰值 7，0 错误。
  - 连续 5 次 60 帧启动+录制全部成功（无卡死）；60 帧从启动到退出约 4.6 s，插件内录制约 1.66 s（36 fps，含 QSV/启动开销）。
  - 10-bit 直接转换后暗部渐变条带明显改善（同一场景 8-bit 路径放大可见同心条带，10-bit 路径接近实时画面）；抽帧检查画面颜色/文字正常，无花屏。
  - `hevc_qsv` 速度低于 SDK NVENC（~60 fps vs ~105 fps），作为无 NVIDIA SDK 时的可靠回退。
- H.264 兼容模式 `encoder="h264_nvenc"`（直连 NVENC SDK，默认 p6 / VBR / spatial AQ 10 / temporal AQ 1）：在 `maxrate=12000k` 时 900 帧（15 s）文件 **3.19 MB（1.69 Mb/s）**，录制 7.34 s（122.7 fps，204.5% 实时），主线程 5.17 ms/帧、写线程 4.44 ms/帧、结束封装 122.5 ms（已计入录制耗时）；H.264 High / yuv420p / BT.709 元数据完整，`has_b_frames=0`。现默认 `maxrate=12000k`，体积会随场景明显增大、画质同步提高，可按需下调项目设置；不再经过 FFmpeg 的 NVENC 路径。连续 60 帧重复测试稳定、无卡死。
  - `encoder="hevc_nvenc"`（直连 NVENC SDK，HEVC Main10 / yuv420p10le，默认 p6 / VBR）900 帧：默认现为 `q=16 / maxrate=12000k`，文件 **9.37 MB（4.99 Mb/s）**，录制 9.77 s（92.2 fps）；此前 `q=18 / maxrate=2600k` 为 4.20 MB（2.23 Mb/s）；`maxrate=12000k / q=16` 的码流仍保持 900 帧 / 15.000 s 与完整元数据；连续 3 次 60 帧测试稳定无卡死。
  - H.264 仍为 8-bit 4:2:0，暗部渐变条带无法像 HEVC Main10 那样从源头消除；需要无条带画质请保持默认 `auto`（直连 SDK `hevc_nvenc`）或显式 `hevc_nvenc`/`hevc_qsv`（10-bit）。
  - 参数实验：旧版 SDK 写死 p7；现默认 p6（实测 p5/p6/p7 见上，p6 速度/体积均衡，p7 更慢约 15–18%，p5 略更快、体积相当）；`maxrate` 2200/2400/2600 对应体积 2.50/2.65/3.21 MB，现为画质优先默认 12000k（900 帧约 9.37 MB / 4.99 Mb/s）；FFmpeg 的 p7 与 lookahead 卡死问题在直连 SDK 中不存在。
- 对比旧配置（`h264_nvenc` p5 + `maxrate 12M` + q10）：108 s 视频约 153 MB / 11.4 Mb/s；新默认使用直连 SDK 的 HEVC 10-bit（`hevc_nvenc`），文件显著更小，暗部渐变与文字边缘更干净。
- 独立渲染线程 `thread_model=2`（Forward+，1920×1080@60）：600 帧录制 4.38 s（136.9 fps，228% 实时），输出 600 帧 / 10.000 s，0 条每帧同步警告；同机 `--render-thread safe` 300 帧 2.92 s（102.8 fps），两种模式性能同一水平。录制日志中一次性出现的 `WARNING: In rare cases the separate rendering thread feature can result...` 是 PR 126034 的项目启动提示，不是同步警告。
- 320×180 确定性帧编号测试（`thread_model=2`）：900 帧全部按 `+1` 连续解码，无丢帧/重复/乱序。
- 无补丁引擎：约 19 fps（960×540）。
