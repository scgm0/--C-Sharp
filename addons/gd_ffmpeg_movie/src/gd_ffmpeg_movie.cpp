// GDFFmpegMovie：Godot MovieWriter GDExtension，把视频帧和音频直接送入
// FFmpeg 子进程（NVENC / libx264）编码为 MKV/MP4，不阻塞主线程。
// 仅支持 Linux。

#include <godot_cpp/classes/audio_server.hpp>
#include <godot_cpp/classes/display_server.hpp>
#include <godot_cpp/classes/image.hpp>
#include <godot_cpp/classes/movie_writer.hpp>
#include <godot_cpp/classes/project_settings.hpp>
#include <godot_cpp/classes/rd_texture_format.hpp>
#include <godot_cpp/classes/rendering_device.hpp>
#include <godot_cpp/classes/rendering_server.hpp>
#include <godot_cpp/classes/scene_tree.hpp>
#include <godot_cpp/classes/viewport.hpp>
#include <godot_cpp/classes/window.hpp>
#include <godot_cpp/core/class_db.hpp>
#include <godot_cpp/godot.hpp>
#include <godot_cpp/variant/callable_method_pointer.hpp>
#include <godot_cpp/variant/dictionary.hpp>
#include <godot_cpp/variant/packed_byte_array.hpp>
#include <godot_cpp/variant/packed_string_array.hpp>
#include <godot_cpp/variant/rid.hpp>
#include <godot_cpp/variant/string.hpp>
#include <godot_cpp/variant/utility_functions.hpp>
#include <godot_cpp/variant/vector2i.hpp>

#include "nvenc_sdk.h"
#include "vulkan_video.h"
#include "yuv_simd.h"

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/channel_layout.h>
#include <libavutil/frame.h>
#include <libavutil/opt.h>
}

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#if defined(__linux__)
#include <cerrno>
#include <csignal>
#include <fcntl.h>
#include <poll.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>
#define GDFF_POSIX 1
#ifndef F_SETPIPE_SZ
#define F_SETPIPE_SZ 1031
#endif
#else
#define GDFF_POSIX 0
#endif

using namespace godot;

namespace {

constexpr uint32_t kAudioMixRate = 48000;
constexpr uint32_t kAudioChannels = 2;
constexpr size_t kMaxQueuedFrames = 8;

inline double clampd(double v, double lo, double hi) {
	return v < lo ? lo : (v > hi ? hi : v);
}

std::string to_std_string(const String &p_string) {
	CharString utf8 = p_string.utf8();
	return std::string(utf8.get_data());
}

#if GDFF_POSIX

bool write_all(int p_fd, const void *p_data, size_t p_size) {
	const uint8_t *p = static_cast<const uint8_t *>(p_data);
	while (p_size > 0) {
		ssize_t w = ::write(p_fd, p, p_size);
		if (w < 0) {
			if (errno == EINTR) {
				continue;
			}
			return false;
		}
		if (w == 0) {
			return false;
		}
		p += w;
		p_size -= static_cast<size_t>(w);
	}
	return true;
}

// 启动探测子进程并等待结束，丢弃 stdout/stderr。
bool run_probe(const std::string &p_executable, const std::vector<std::string> &p_args) {
	std::vector<char *> argv;
	argv.reserve(p_args.size() + 1);
	for (const std::string &a : p_args) {
		argv.push_back(const_cast<char *>(a.c_str()));
	}
	argv.push_back(nullptr);

	pid_t pid = ::fork();
	if (pid < 0) {
		return false;
	}
	if (pid == 0) {
		int devnull = ::open("/dev/null", O_RDWR);
		if (devnull >= 0) {
			::dup2(devnull, STDOUT_FILENO);
			::dup2(devnull, STDERR_FILENO);
			if (devnull > STDERR_FILENO) {
				::close(devnull);
			}
		}
		for (int fd = 3; fd < 1024; ++fd) {
			::close(fd);
		}
		sigset_t empty;
		sigemptyset(&empty);
		::sigprocmask(SIG_SETMASK, &empty, nullptr);
		::signal(SIGPIPE, SIG_DFL);
		::execvp(p_executable.c_str(), argv.data());
		::_exit(127);
	}
	int status = 0;
	const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(3000);
	for (;;) {
		pid_t w = ::waitpid(pid, &status, WNOHANG);
		if (w == pid) {
			return WIFEXITED(status) && WEXITSTATUS(status) == 0;
		}
		if (w < 0 && errno != EINTR) {
			return false;
		}
		if (std::chrono::steady_clock::now() >= deadline) {
			::kill(pid, SIGKILL);
			while (::waitpid(pid, &status, 0) < 0 && errno == EINTR) {
			}
			return false;
		}
		::usleep(5000);
	}
}

bool probe_encoder(const std::string &p_ffmpeg, const std::string &p_encoder, const std::string &p_pix_fmt = "", const std::string &p_profile = "") {
	if (p_ffmpeg.empty() || p_encoder.empty()) {
		return false;
	}
	std::vector<std::string> args = {
		p_ffmpeg,
		"-hide_banner",
		"-loglevel", "error",
		"-nostdin",
		"-f", "lavfi",
		// HEVC NVENC 要求最小宽度，用 256x256 避免探测误判不可用。
		"-i", "color=c=black:s=256x256:r=30",
		"-frames:v", "3",
		"-c:v", p_encoder
	};
	if (!p_pix_fmt.empty()) {
		args.push_back("-pix_fmt");
		args.push_back(p_pix_fmt);
	}
	if (!p_profile.empty()) {
		args.push_back("-profile:v");
		args.push_back(p_profile);
	}
	args.push_back("-f");
	args.push_back("null");
	args.push_back("-");
	return run_probe(p_ffmpeg, args);
}

#endif // GDFF_POSIX

// BT.709 有限范围（16..235 / 16..240）RGB → YUV 4:2:0 转换。
// 预转换可减少管道数据量，并省去 FFmpeg/NVENC 的 swscale 矩阵转换。
inline uint8_t yuv_clamp_u8(int v) {
	return v < 0 ? uint8_t(0) : (v > 255 ? uint8_t(255) : uint8_t(v));
}
inline uint8_t yuv_y(int r, int g, int b) {
	return uint8_t((47 * r + 157 * g + 16 * b + 4224) >> 8);
}
inline uint8_t yuv_u(int r, int g, int b) {
	return yuv_clamp_u8(128 + ((112 * b - 26 * r - 86 * g + 128) >> 8));
}
inline uint8_t yuv_v(int r, int g, int b) {
	return yuv_clamp_u8(128 + ((112 * r - 102 * g - 10 * b + 128) >> 8));
}

void rgba8_region_to_yuv420p(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *yuv) {
	uint8_t *yp = yuv;
	uint8_t *up = yp + static_cast<size_t>(w) * h;
	uint8_t *vp = up + static_cast<size_t>(w / 2) * (h / 2);
	const size_t src_stride = static_cast<size_t>(src_w) * 4;
	const size_t dst_uv_stride = static_cast<size_t>(w / 2);
	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
		const uint8_t *row1 = row0 + src_stride;
		uint8_t *yrow0 = yp + static_cast<size_t>(y) * w;
		uint8_t *yrow1 = yrow0 + w;
		uint8_t *urow = up + static_cast<size_t>(y / 2) * dst_uv_stride;
		uint8_t *vrow = vp + static_cast<size_t>(y / 2) * dst_uv_stride;
		for (int x = 0; x < w; x += 2) {
			const uint8_t *p00 = row0 + static_cast<size_t>(x) * 4;
			const uint8_t *p01 = p00 + 4;
			const uint8_t *p10 = row1 + static_cast<size_t>(x) * 4;
			const uint8_t *p11 = p10 + 4;
			const int r00 = p00[0], g00 = p00[1], b00 = p00[2];
			const int r01 = p01[0], g01 = p01[1], b01 = p01[2];
			const int r10 = p10[0], g10 = p10[1], b10 = p10[2];
			const int r11 = p11[0], g11 = p11[1], b11 = p11[2];
			yrow0[x] = yuv_y(r00, g00, b00);
			yrow0[x + 1] = yuv_y(r01, g01, b01);
			yrow1[x] = yuv_y(r10, g10, b10);
			yrow1[x + 1] = yuv_y(r11, g11, b11);
			const int ar = (r00 + r01 + r10 + r11 + 2) >> 2;
			const int ag = (g00 + g01 + g10 + g11 + 2) >> 2;
			const int ab = (b00 + b01 + b10 + b11 + 2) >> 2;
			const int ci = x >> 1;
			urow[ci] = yuv_u(ar, ag, ab);
			vrow[ci] = yuv_v(ar, ag, ab);
		}
	}
}

void rgb24_region_to_yuv420p(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *yuv) {
	uint8_t *yp = yuv;
	uint8_t *up = yp + static_cast<size_t>(w) * h;
	uint8_t *vp = up + static_cast<size_t>(w / 2) * (h / 2);
	const size_t src_stride = static_cast<size_t>(src_w) * 3;
	const size_t dst_uv_stride = static_cast<size_t>(w / 2);
	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 3;
		const uint8_t *row1 = row0 + src_stride;
		uint8_t *yrow0 = yp + static_cast<size_t>(y) * w;
		uint8_t *yrow1 = yrow0 + w;
		uint8_t *urow = up + static_cast<size_t>(y / 2) * dst_uv_stride;
		uint8_t *vrow = vp + static_cast<size_t>(y / 2) * dst_uv_stride;
		for (int x = 0; x < w; x += 2) {
			const uint8_t *p00 = row0 + static_cast<size_t>(x) * 3;
			const uint8_t *p01 = p00 + 3;
			const uint8_t *p10 = row1 + static_cast<size_t>(x) * 3;
			const uint8_t *p11 = p10 + 3;
			const int r00 = p00[0], g00 = p00[1], b00 = p00[2];
			const int r01 = p01[0], g01 = p01[1], b01 = p01[2];
			const int r10 = p10[0], g10 = p10[1], b10 = p10[2];
			const int r11 = p11[0], g11 = p11[1], b11 = p11[2];
			yrow0[x] = yuv_y(r00, g00, b00);
			yrow0[x + 1] = yuv_y(r01, g01, b01);
			yrow1[x] = yuv_y(r10, g10, b10);
			yrow1[x + 1] = yuv_y(r11, g11, b11);
			const int ar = (r00 + r01 + r10 + r11 + 2) >> 2;
			const int ag = (g00 + g01 + g10 + g11 + 2) >> 2;
			const int ab = (b00 + b01 + b10 + b11 + 2) >> 2;
			const int ci = x >> 1;
			urow[ci] = yuv_u(ar, ag, ab);
			vrow[ci] = yuv_v(ar, ag, ab);
		}
	}
}

void rgb24_to_yuv420p(const uint8_t *rgb, int w, int h, uint8_t *yuv) {
	rgb24_region_to_yuv420p(rgb, w, 0, 0, w, h, yuv);
}

// BT.709 有限范围 10-bit 转换（Y 64..940、Cb/Cr 64..960）。
// 直接输出 10-bit YUV 可以保留 RGB→YUV 的小数精度，避免先在 8-bit
// 有限范围里量化再放大造成暗部渐变条带。
inline uint16_t yuv10_clamp(int v, int lo, int hi) {
	return static_cast<uint16_t>(v < lo ? lo : (v > hi ? hi : v));
}
inline uint16_t yuv10_y(int r, int g, int b) {
	return yuv10_clamp(64 + ((2993 * r + 10064 * g + 1016 * b + 2048) >> 12), 64, 940);
}
inline uint16_t yuv10_u_sum4(int rsum, int gsum, int bsum) {
	return yuv10_clamp(512 + ((7197 * bsum - 1649 * rsum - 5547 * gsum + 8192) >> 14), 64, 960);
}
inline uint16_t yuv10_v_sum4(int rsum, int gsum, int bsum) {
	return yuv10_clamp(512 + ((7196 * rsum - 6536 * gsum - 660 * bsum + 8192) >> 14), 64, 960);
}
inline void put_u16le(uint8_t *p, uint16_t v) {
	p[0] = static_cast<uint8_t>(v & 0xFF);
	p[1] = static_cast<uint8_t>(v >> 8);
}

void rgba8_region_to_yuv420p10le(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *yuv) {
	uint8_t *yp = yuv;
	uint8_t *up = yp + static_cast<size_t>(w) * h * 2;
	uint8_t *vp = up + static_cast<size_t>(w / 2) * (h / 2) * 2;
	const size_t src_stride = static_cast<size_t>(src_w) * 4;
	const size_t dst_y_stride = static_cast<size_t>(w) * 2;
	const size_t dst_uv_stride = static_cast<size_t>(w / 2) * 2;
	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
		const uint8_t *row1 = row0 + src_stride;
		uint8_t *yrow0 = yp + static_cast<size_t>(y) * dst_y_stride;
		uint8_t *yrow1 = yrow0 + dst_y_stride;
		uint8_t *urow = up + static_cast<size_t>(y / 2) * dst_uv_stride;
		uint8_t *vrow = vp + static_cast<size_t>(y / 2) * dst_uv_stride;
		for (int x = 0; x < w; x += 2) {
			const uint8_t *p00 = row0 + static_cast<size_t>(x) * 4;
			const uint8_t *p01 = p00 + 4;
			const uint8_t *p10 = row1 + static_cast<size_t>(x) * 4;
			const uint8_t *p11 = p10 + 4;
			const int r00 = p00[0], g00 = p00[1], b00 = p00[2];
			const int r01 = p01[0], g01 = p01[1], b01 = p01[2];
			const int r10 = p10[0], g10 = p10[1], b10 = p10[2];
			const int r11 = p11[0], g11 = p11[1], b11 = p11[2];
			put_u16le(yrow0 + x * 2, yuv10_y(r00, g00, b00));
			put_u16le(yrow0 + (x + 1) * 2, yuv10_y(r01, g01, b01));
			put_u16le(yrow1 + x * 2, yuv10_y(r10, g10, b10));
			put_u16le(yrow1 + (x + 1) * 2, yuv10_y(r11, g11, b11));
			const int rs = r00 + r01 + r10 + r11;
			const int gs = g00 + g01 + g10 + g11;
			const int bs = b00 + b01 + b10 + b11;
			put_u16le(urow + x, yuv10_u_sum4(rs, gs, bs));
			put_u16le(vrow + x, yuv10_v_sum4(rs, gs, bs));
		}
	}
}

void rgb24_region_to_yuv420p10le(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *yuv) {
	uint8_t *yp = yuv;
	uint8_t *up = yp + static_cast<size_t>(w) * h * 2;
	uint8_t *vp = up + static_cast<size_t>(w / 2) * (h / 2) * 2;
	const size_t src_stride = static_cast<size_t>(src_w) * 3;
	const size_t dst_y_stride = static_cast<size_t>(w) * 2;
	const size_t dst_uv_stride = static_cast<size_t>(w / 2) * 2;
	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 3;
		const uint8_t *row1 = row0 + src_stride;
		uint8_t *yrow0 = yp + static_cast<size_t>(y) * dst_y_stride;
		uint8_t *yrow1 = yrow0 + dst_y_stride;
		uint8_t *urow = up + static_cast<size_t>(y / 2) * dst_uv_stride;
		uint8_t *vrow = vp + static_cast<size_t>(y / 2) * dst_uv_stride;
		for (int x = 0; x < w; x += 2) {
			const uint8_t *p00 = row0 + static_cast<size_t>(x) * 3;
			const uint8_t *p01 = p00 + 3;
			const uint8_t *p10 = row1 + static_cast<size_t>(x) * 3;
			const uint8_t *p11 = p10 + 3;
			const int r00 = p00[0], g00 = p00[1], b00 = p00[2];
			const int r01 = p01[0], g01 = p01[1], b01 = p01[2];
			const int r10 = p10[0], g10 = p10[1], b10 = p10[2];
			const int r11 = p11[0], g11 = p11[1], b11 = p11[2];
			put_u16le(yrow0 + x * 2, yuv10_y(r00, g00, b00));
			put_u16le(yrow0 + (x + 1) * 2, yuv10_y(r01, g01, b01));
			put_u16le(yrow1 + x * 2, yuv10_y(r10, g10, b10));
			put_u16le(yrow1 + (x + 1) * 2, yuv10_y(r11, g11, b11));
			const int rs = r00 + r01 + r10 + r11;
			const int gs = g00 + g01 + g10 + g11;
			const int bs = b00 + b01 + b10 + b11;
			put_u16le(urow + x, yuv10_u_sum4(rs, gs, bs));
			put_u16le(vrow + x, yuv10_v_sum4(rs, gs, bs));
		}
	}
}

void rgb24_to_yuv420p10le(const uint8_t *rgb, int w, int h, uint8_t *yuv) {
	rgb24_region_to_yuv420p10le(rgb, w, 0, 0, w, h, yuv);
}

void rgba8_region_to_yuv444p(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *yuv) {
	uint8_t *yp = yuv;
	uint8_t *up = yp + static_cast<size_t>(w) * h;
	uint8_t *vp = up + static_cast<size_t>(w) * h;
	const size_t src_stride = static_cast<size_t>(src_w) * 4;
	for (int y = 0; y < h; ++y) {
		const uint8_t *s = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
		uint8_t *yrow = yp + static_cast<size_t>(y) * w;
		uint8_t *urow = up + static_cast<size_t>(y) * w;
		uint8_t *vrow = vp + static_cast<size_t>(y) * w;
		for (int x = 0; x < w; ++x) {
			const int r = s[x * 4 + 0];
			const int g = s[x * 4 + 1];
			const int b = s[x * 4 + 2];
			yrow[x] = yuv_y(r, g, b);
			urow[x] = yuv_u(r, g, b);
			vrow[x] = yuv_v(r, g, b);
		}
	}
}

void rgb24_region_to_yuv444p(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *yuv) {
	uint8_t *yp = yuv;
	uint8_t *up = yp + static_cast<size_t>(w) * h;
	uint8_t *vp = up + static_cast<size_t>(w) * h;
	const size_t src_stride = static_cast<size_t>(src_w) * 3;
	for (int y = 0; y < h; ++y) {
		const uint8_t *s = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 3;
		uint8_t *yrow = yp + static_cast<size_t>(y) * w;
		uint8_t *urow = up + static_cast<size_t>(y) * w;
		uint8_t *vrow = vp + static_cast<size_t>(y) * w;
		for (int x = 0; x < w; ++x) {
			const int r = s[x * 3 + 0];
			const int g = s[x * 3 + 1];
			const int b = s[x * 3 + 2];
			yrow[x] = yuv_y(r, g, b);
			urow[x] = yuv_u(r, g, b);
			vrow[x] = yuv_v(r, g, b);
		}
	}
}

void rgb24_to_yuv444p(const uint8_t *rgb, int w, int h, uint8_t *yuv) {
	rgb24_region_to_yuv444p(rgb, w, 0, 0, w, h, yuv);
}

// 将平面 YUV420（8bit yuv420p / 10bit yuv420p10le）转为 NVENC 输入队列所需的
// 半平面 NV12 / P010。10bit 时平面数据为低位对齐的 10bit 样本，P010 需左移 6 位。
bool planar_to_semiplanar(const std::vector<uint8_t> &planar, int w, int h, bool ten_bit, std::vector<uint8_t> &out) {
	if (w <= 0 || h <= 0 || (w & 1) || (h & 1)) {
		return false;
	}
	const size_t bpp = ten_bit ? 2 : 1;
	const size_t y_bytes = static_cast<size_t>(w) * static_cast<size_t>(h) * bpp;
	const size_t uv_bytes = y_bytes / 2;
	if (planar.size() != y_bytes + uv_bytes) {
		return false;
	}
	out.resize(y_bytes + uv_bytes);
	if (ten_bit) {
		// 平面 10-bit 样本为低位对齐，P010 的 Y/UV 都必须是 16-bit 字的高 10 位（左移 6）。
		const uint16_t *y_src = reinterpret_cast<const uint16_t *>(planar.data());
		uint16_t *y_dst = reinterpret_cast<uint16_t *>(out.data());
		const size_t y_count = static_cast<size_t>(w) * static_cast<size_t>(h);
		for (size_t i = 0; i < y_count; ++i) {
			y_dst[i] = static_cast<uint16_t>(y_src[i] << 6);
		}
	} else {
		memcpy(out.data(), planar.data(), y_bytes);
	}
	const uint8_t *u_src = planar.data() + y_bytes;
	const uint8_t *v_src = u_src + y_bytes / 4;
	const size_t row_bytes = static_cast<size_t>(w) * bpp;
	uint8_t *uv_dst = out.data() + y_bytes;
	const int half_w = w / 2;
	const int half_h = h / 2;
	if (ten_bit) {
		for (int y = 0; y < half_h; ++y) {
			const uint16_t *u_row = reinterpret_cast<const uint16_t *>(u_src) + static_cast<size_t>(y) * half_w;
			const uint16_t *v_row = reinterpret_cast<const uint16_t *>(v_src) + static_cast<size_t>(y) * half_w;
			uint16_t *d_row = reinterpret_cast<uint16_t *>(uv_dst + static_cast<size_t>(y) * row_bytes);
			for (int x = 0; x < half_w; ++x) {
				d_row[x * 2 + 0] = static_cast<uint16_t>(u_row[x] << 6);
				d_row[x * 2 + 1] = static_cast<uint16_t>(v_row[x] << 6);
			}
		}
	} else {
		for (int y = 0; y < half_h; ++y) {
			const uint8_t *u_row = u_src + static_cast<size_t>(y) * half_w;
			const uint8_t *v_row = v_src + static_cast<size_t>(y) * half_w;
			uint8_t *d_row = uv_dst + static_cast<size_t>(y) * row_bytes;
			for (int x = 0; x < half_w; ++x) {
				d_row[x * 2 + 0] = u_row[x];
				d_row[x * 2 + 1] = v_row[x];
			}
		}
	}
	return true;
}

} // namespace

// NVENC SDK 码流 + AAC 音频的内嵌封装器：直接调用 libavformat/libavcodec，
// 替代 FFmpeg 子进程管道（管道封装在裸 HEVC 流上有概率卡死）。
// SDK 输出按 Annex-B 完整 NAL 序列化输入，每收齐一个访问单元（AU）就转换为
// 一个 AVPacket；首个 AU 的参数集（VPS/SPS/PPS）作为 extradata 写入文件头。
class SdkStreamMuxer {
public:
	bool Open(const std::string &p_output, bool p_hevc, int p_width, int p_height, uint32_t p_fps, bool p_mp4, std::string &error) {
		Close();
		hevc_ = p_hevc;
		width_ = p_width;
		height_ = p_height;
		fps_ = p_fps;
		mp4_ = p_mp4;
		av_log_set_level(AV_LOG_WARNING);
		ResetState();

		out_ctx_ = nullptr;
		int ret = avformat_alloc_output_context2(&out_ctx_, nullptr, nullptr, p_output.c_str());
		if (ret < 0 || out_ctx_ == nullptr) {
			error = "avformat_alloc_output_context2 failed";
			return false;
		}
		video_stream_ = avformat_new_stream(out_ctx_, nullptr);
		if (!video_stream_) {
			error = "avformat_new_stream(video) failed";
			Close();
			return false;
		}
		AVCodecParameters *vpar = video_stream_->codecpar;
		vpar->codec_type = AVMEDIA_TYPE_VIDEO;
		vpar->codec_id = hevc_ ? AV_CODEC_ID_HEVC : AV_CODEC_ID_H264;
		vpar->width = width_;
		vpar->height = height_;
		vpar->format = hevc_ ? AV_PIX_FMT_YUV420P10LE : AV_PIX_FMT_YUV420P;
		vpar->profile = hevc_ ? AV_PROFILE_HEVC_MAIN_10 : AV_PROFILE_H264_HIGH;
		vpar->color_range = AVCOL_RANGE_MPEG;
		vpar->color_primaries = AVCOL_PRI_BT709;
		vpar->color_trc = AVCOL_TRC_BT709;
		vpar->color_space = AVCOL_SPC_BT709;
		if (mp4_) {
			vpar->codec_tag = hevc_ ? MKTAG('h', 'v', 'c', '1') : MKTAG('a', 'v', 'c', '1');
		}
		video_stream_->time_base = { 1, static_cast<int>(fps_) };
		video_stream_->avg_frame_rate = { static_cast<int>(fps_), 1 };
		video_stream_->r_frame_rate = { static_cast<int>(fps_), 1 };
		video_stream_->id = 0;

		const AVCodec *aenc = avcodec_find_encoder(AV_CODEC_ID_AAC);
		if (!aenc) {
			error = "AAC encoder unavailable in FFmpeg libraries";
			Close();
			return false;
		}
		aac_ctx_ = avcodec_alloc_context3(aenc);
		if (!aac_ctx_) {
			error = "avcodec_alloc_context3(aac) failed";
			Close();
			return false;
		}
		aac_ctx_->sample_rate = kAudioMixRate;
		aac_ctx_->bit_rate = 192000;
		av_channel_layout_default(&aac_ctx_->ch_layout, kAudioChannels);
		aac_ctx_->sample_fmt = AV_SAMPLE_FMT_FLTP;
		aac_ctx_->time_base = { 1, static_cast<int>(kAudioMixRate) };
		if (out_ctx_->oformat->flags & AVFMT_GLOBALHEADER) {
			aac_ctx_->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
		}
		// 可选调参（默认保持 FFmpeg 自带的 nmr 编码器与最高质量设置）。
		// 实测 aac_coder=fast 可把写线程 AAC 编码耗时大致减半，aac_nmr_speed=0..4 次之。
		// 可在录制时通过环境变量试用，例如 GDFF_AAC_CODER=fast 或 GDFF_AAC_NMR_SPEED=4。
		if (const char *aac_coder_env = std::getenv("GDFF_AAC_CODER")) {
			av_opt_set(aac_ctx_->priv_data, "aac_coder", aac_coder_env, 0);
		}
		if (const char *aac_nmr_env = std::getenv("GDFF_AAC_NMR_SPEED")) {
			av_opt_set(aac_ctx_->priv_data, "aac_nmr_speed", aac_nmr_env, 0);
		}
		ret = avcodec_open2(aac_ctx_, aenc, nullptr);
		if (ret < 0) {
			char buf[256] = {};
			av_strerror(ret, buf, sizeof(buf));
			error = std::string("avcodec_open2(aac) failed: ") + buf;
			Close();
			return false;
		}
		audio_stream_ = avformat_new_stream(out_ctx_, nullptr);
		if (!audio_stream_) {
			error = "avformat_new_stream(audio) failed";
			Close();
			return false;
		}
		ret = avcodec_parameters_from_context(audio_stream_->codecpar, aac_ctx_);
		if (ret < 0) {
			error = "avcodec_parameters_from_context(aac) failed";
			Close();
			return false;
		}
		audio_stream_->time_base = aac_ctx_->time_base;
		audio_stream_->id = 1;

		aac_frame_ = av_frame_alloc();
		if (!aac_frame_) {
			error = "av_frame_alloc failed";
			Close();
			return false;
		}
		aac_frame_->format = AV_SAMPLE_FMT_FLTP;
		av_channel_layout_default(&aac_frame_->ch_layout, kAudioChannels);
		aac_frame_->sample_rate = kAudioMixRate;
		aac_frame_->nb_samples = kAacFrameSamples;
		ret = av_frame_get_buffer(aac_frame_, 0);
		if (ret < 0) {
			error = "av_frame_get_buffer failed";
			Close();
			return false;
		}
		audio_pkt_ = av_packet_alloc();
		if (!audio_pkt_) {
			error = "av_packet_alloc failed";
			Close();
			return false;
		}
		if (!(out_ctx_->oformat->flags & AVFMT_NOFILE)) {
			ret = avio_open(&out_ctx_->pb, p_output.c_str(), AVIO_FLAG_WRITE);
			if (ret < 0) {
				char buf[256] = {};
				av_strerror(ret, buf, sizeof(buf));
				error = std::string("avio_open failed: ") + buf;
				Close();
				return false;
			}
		}
		// 文件头延后到首个 AU 的参数集就绪后再写（见 EnsureHeader）。
		opened_ = true;
		return true;
	}

	// 喂入一段由完整 Annex-B NAL 单元组成的码流（每个 NAL 含 4 字节起始码）。
	bool FeedVideo(const uint8_t *p_data, size_t p_size, std::string &error) {
		if (!opened_) {
			error = "muxer not open";
			return false;
		}
		// 将 NVENC 输出的 Annex-B 码流追加进缓冲，按起始码切出完整 NAL；
		// 最后一个尚未被下一个起始码终止的 NAL 留到下次或 Finish() 再处理。
		nal_buffer_.insert(nal_buffer_.end(), p_data, p_data + p_size);
		return ProcessNals(error);
	}

	bool FeedAudio(const int16_t *p_samples, size_t p_sample_frames, std::string &error) {
		if (!opened_) {
			error = "muxer not open";
			return false;
		}
		size_t pos = 0;
		while (pos < p_sample_frames) {
			const size_t need = kAacFrameSamples - audio_pending_frames_;
			const size_t take = std::min(need, p_sample_frames - pos);
			audio_pending_.insert(audio_pending_.end(),
					reinterpret_cast<const uint8_t *>(p_samples + pos * kAudioChannels),
					reinterpret_cast<const uint8_t *>(p_samples + (pos + take) * kAudioChannels));
			audio_pending_frames_ += take;
			pos += take;
			if (audio_pending_frames_ == kAacFrameSamples) {
				if (!EncodeAudioFrame(error)) {
					return false;
				}
			}
		}
		audio_samples_fed_ += p_sample_frames;
		return true;
	}

	bool Finish(std::string &error) {
		if (!opened_) {
			return true;
		}
		// 处理残留数据：若仍有未收束的 AU，交给 libavformat 的 parser 判定；
		// 这里把已累积的 NAL 直接按 AU 生成包（每帧一个 AU）。
		if (!FlushPendingAu(error)) {
			Close();
			return false;
		}
		// 音频尾帧用静音补齐。
		if (audio_pending_frames_ > 0) {
			const size_t pad_frames = kAacFrameSamples - audio_pending_frames_;
			audio_pending_.insert(audio_pending_.end(), pad_frames * sizeof(int16_t) * kAudioChannels, 0);
			audio_pending_frames_ = kAacFrameSamples;
			if (!EncodeAudioFrame(error)) {
				Close();
				return false;
			}
		}
		if (!audio_eof_) {
			audio_eof_ = true;
			avcodec_send_frame(aac_ctx_, nullptr);
			if (!DrainAudio(error)) {
				Close();
				return false;
			}
		}
		if (!header_written_) {
			// 没有收到任何视频包（极少见）：仍写出一个合法但无帧的文件头。
			if (!EnsureHeader(error)) {
				Close();
				return false;
			}
		}
		int ret = av_write_trailer(out_ctx_);
		if (ret < 0) {
			char buf[256] = {};
			av_strerror(ret, buf, sizeof(buf));
			error = std::string("av_write_trailer failed: ") + buf;
			Close();
			return false;
		}
		Close();
		return true;
	}

	void Close() {
		if (aac_ctx_) {
			avcodec_free_context(&aac_ctx_);
		}
		if (aac_frame_) {
			av_frame_free(&aac_frame_);
		}
		if (audio_pkt_) {
			av_packet_free(&audio_pkt_);
		}
		if (out_ctx_) {
			if (out_ctx_->pb) {
				avio_closep(&out_ctx_->pb);
			}
			avformat_free_context(out_ctx_);
			out_ctx_ = nullptr;
		}
		opened_ = false;
	}

	uint64_t VideoBytes() const { return video_bytes_; }

private:
	static constexpr int kAacFrameSamples = 1024;

	void ResetState() {
		nal_buffer_.clear();
		current_au_nals_.clear();
		param_extradata_.clear();
		audio_pending_.clear();
		audio_pending_frames_ = 0;
		header_written_ = false;
		au_has_vcl_ = false;
		video_pts_ = 0;
		audio_samples_fed_ = 0;
		video_bytes_ = 0;
		audio_eof_ = false;
		audio_samples_seq_ = 0;
		deferred_audio_.clear();
	}

	bool EnsureHeader(std::string &error) {
		if (header_written_) {
			return true;
		}
		if (param_extradata_.empty()) {
			error = "no parameter sets (VPS/SPS/PPS) received from encoder";
			return false;
		}
		AVCodecParameters *vpar = video_stream_->codecpar;
		av_freep(&vpar->extradata);
		vpar->extradata = static_cast<uint8_t *>(av_mallocz(param_extradata_.size() + AV_INPUT_BUFFER_PADDING_SIZE));
		if (!vpar->extradata) {
			error = "av_mallocz extradata failed";
			return false;
		}
		std::memcpy(vpar->extradata, param_extradata_.data(), param_extradata_.size());
		vpar->extradata_size = static_cast<int>(param_extradata_.size());
		int ret = avformat_write_header(out_ctx_, nullptr);
		if (ret < 0) {
			char buf[256] = {};
			av_strerror(ret, buf, sizeof(buf));
			error = std::string("avformat_write_header failed: ") + buf;
			return false;
		}
		header_written_ = true;
		// 文件头写入前不可能安全地调用 av_interleaved_write_frame —— libavformat 的
		// 各流 FFFrac priv_pts 由 avformat_write_header() 内部 init_pts() 初始化，
		// 未初始化时 den=0，frac_add() 会除以 0（SIGFPE）。
		// 低帧率（<47fps，每视频帧音频样本 > 1024）时首帧音频就会先于首个视频 AU
		// 产生 AAC 包，因此这些包必须延迟到文件头写入之后再送出。
		if (!DrainDeferredAudio(error)) {
			return false;
		}
		return true;
	}

	struct PendingNal {
		std::vector<uint8_t> data; // 含起始码
		int type = -1;
		bool has_vcl = false;
		bool is_param = false;
		bool is_vcl = false;
		bool first_slice = false;
		bool is_aud = false;
	};

	bool ProcessNals(std::string &error) {
		// 从 nal_buffer_ 中按起始码切出完整 NAL；最后一个可能不完整，留在缓冲中。
		size_t pos = 0;
		while (true) {
			// 找到起始码
			size_t sc_off = 0, sc_len = 0;
			if (!FindStartCode(nal_buffer_, pos, sc_off, sc_len)) {
				// 没有起始码：保留尾部 3 字节
				if (nal_buffer_.size() > 3) {
					nal_buffer_.erase(nal_buffer_.begin(), nal_buffer_.end() - 3);
				}
				break;
			}
			size_t next_sc_off = 0, next_sc_len = 0;
			if (!FindStartCode(nal_buffer_, sc_off + sc_len, next_sc_off, next_sc_len)) {
				// 这个 NAL 还没有结束（下一个起始码尚未到）：等待更多数据。
				if (sc_off > 0) {
					nal_buffer_.erase(nal_buffer_.begin(), nal_buffer_.begin() + static_cast<std::ptrdiff_t>(sc_off));
				}
				break;
			}
			const size_t nal_begin = sc_off;
			const size_t nal_end = next_sc_off;
			std::vector<uint8_t> nal(nal_buffer_.begin() + nal_begin, nal_buffer_.begin() + nal_end);
			nal_buffer_.erase(nal_buffer_.begin(), nal_buffer_.begin() + static_cast<std::ptrdiff_t>(nal_end));
			if (!HandleNal(nal, error)) {
				return false;
			}
			pos = 0;
		}
		return true;
	}

	bool HandleNal(const std::vector<uint8_t> &p_nal, std::string &error) {
		if (p_nal.size() < 4) {
			return true;
		}
		size_t hdr = (p_nal[2] == 1) ? 3 : 4;
		if (hdr >= p_nal.size()) {
			return true;
		}
		const int type = hevc_ ? ((p_nal[hdr] >> 1) & 0x3F) : (p_nal[hdr] & 0x1F);
		const bool is_vcl = hevc_ ? (type <= 31) : (type == 1 || type == 5);
		const bool is_param = hevc_ ? (type == 32 || type == 33 || type == 34) : (type == 7 || type == 8);
		const bool is_aud = hevc_ ? (type == 35) : (type == 9);
		bool first_slice = false;
		if (is_vcl) {
			if (hevc_) {
				// HEVC NAL 头为 2 字节，first_slice_segment_in_pic_flag 位于 slice header 首字节（NAL 头之后）的最高位。
				first_slice = (hdr + 2 < p_nal.size()) && ((p_nal[hdr + 2] & 0x80) != 0);
			} else {
				first_slice = (hdr + 1 < p_nal.size()) && ((p_nal[hdr + 1] & 0x80) != 0);
			}
		}
		if (is_param && !header_written_) {
			// 参数集（含起始码）累积为 Annex-B extradata
			param_extradata_.insert(param_extradata_.end(), p_nal.begin(), p_nal.end());
		}
		// 新 AU 的开始条件：AUD，或首个 slice 且当前 AU 已含 VCL。
		const bool starts_new_au = is_aud || (first_slice && au_has_vcl_);
		if (starts_new_au) {
			if (!EmitAu(error)) {
				return false;
			}
		}
		if (is_aud) {
			// AUD 本身不写入 AU 数据（可选）
			return true;
		}
		current_au_nals_.push_back(p_nal);
		if (is_vcl) {
			au_has_vcl_ = true;
		}
		return true;
	}

	bool EmitAu(std::string &error) {
		if (current_au_nals_.empty()) {
			au_has_vcl_ = false;
			return true;
		}
		if (!EnsureHeader(error)) {
			return false;
		}
		size_t payload_size = 0;
		bool key = false;
		for (const std::vector<uint8_t> &nal : current_au_nals_) {
			payload_size += nal.size();
			if (nal.size() >= 4) {
				const size_t hdr = (nal[2] == 1) ? 3 : 4;
				if (hdr < nal.size()) {
					const int type = hevc_ ? ((nal[hdr] >> 1) & 0x3F) : (nal[hdr] & 0x1F);
					if (hevc_ ? (type >= 16 && type <= 21) : (type == 5)) {
						key = true;
					}
				}
			}
		}
		AVPacket *pkt = av_packet_alloc();
		if (!pkt) {
			error = "av_packet_alloc failed";
			return false;
		}
		if (av_new_packet(pkt, static_cast<int>(payload_size)) < 0) {
			av_packet_free(&pkt);
			error = "av_new_packet failed";
			return false;
		}
		uint8_t *dst = pkt->data;
		for (const std::vector<uint8_t> &nal : current_au_nals_) {
			std::memcpy(dst, nal.data(), nal.size());
			dst += nal.size();
		}
		pkt->stream_index = video_stream_->index;
		pkt->pts = av_rescale_q(video_pts_, { 1, static_cast<int>(fps_) }, video_stream_->time_base);
		pkt->dts = pkt->pts;
		pkt->duration = av_rescale_q(1, { 1, static_cast<int>(fps_) }, video_stream_->time_base);
		if (key) {
			pkt->flags |= AV_PKT_FLAG_KEY;
		}
		int ret = av_interleaved_write_frame(out_ctx_, pkt);
		av_packet_free(&pkt);
		if (ret < 0) {
			char buf[256] = {};
			av_strerror(ret, buf, sizeof(buf));
			error = std::string("av_interleaved_write_frame(video) failed: ") + buf;
			return false;
		}
		video_pts_++;
		video_bytes_ += payload_size;
		current_au_nals_.clear();
		au_has_vcl_ = false;
		// 记录每个 AU 的起始错位统计（仅用于确保 libavformat 不会插入额外时基转换）。
		return true;
	}

	bool FlushPendingAu(std::string &error) {
		// 若缓冲中还留有最后一段完整的 NAL（没有后续起始码来终止），把它作为
		// 最后一个 NAL 处理。
		if (!nal_buffer_.empty()) {
			size_t sc_off = 0, sc_len = 0;
			if (FindStartCode(nal_buffer_, 0, sc_off, sc_len)) {
				if (sc_off > 0) {
					nal_buffer_.erase(nal_buffer_.begin(), nal_buffer_.begin() + static_cast<std::ptrdiff_t>(sc_off));
				}
				std::vector<uint8_t> nal = nal_buffer_;
				nal_buffer_.clear();
				if (!HandleNal(nal, error)) {
					return false;
				}
			} else {
				nal_buffer_.clear();
			}
		}
		return EmitAu(error);
	}

	bool EncodeAudioFrame(std::string &error) {
		int ret = av_frame_make_writable(aac_frame_);
		if (ret < 0) {
			error = "av_frame_make_writable failed";
			return false;
		}
		const int16_t *src = reinterpret_cast<const int16_t *>(audio_pending_.data());
		for (int c = 0; c < kAudioChannels; ++c) {
			float *dst = reinterpret_cast<float *>(aac_frame_->data[c]);
			for (int i = 0; i < kAacFrameSamples; ++i) {
				dst[i] = static_cast<float>(src[i * kAudioChannels + c]) / 32768.0f;
			}
		}
		aac_frame_->pts = audio_samples_seq_;
		audio_samples_seq_ += kAacFrameSamples;
		ret = avcodec_send_frame(aac_ctx_, aac_frame_);
		audio_pending_.clear();
		audio_pending_frames_ = 0;
		if (ret < 0) {
			error = "avcodec_send_frame(aac) failed";
			return false;
		}
		return DrainAudio(error);
	}

	bool DrainAudio(std::string &error) {
		for (;;) {
			int ret = avcodec_receive_packet(aac_ctx_, audio_pkt_);
			if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) {
				return true;
			}
			if (ret < 0) {
				error = "avcodec_receive_packet(aac) failed";
				return false;
			}
			audio_pkt_->stream_index = audio_stream_->index;
			av_packet_rescale_ts(audio_pkt_, aac_ctx_->time_base, audio_stream_->time_base);
			if (!header_written_ || !deferred_audio_.empty()) {
				// 文件头尚未写入（或仍有更早的延迟音频包）：按顺序缓存，
				// 等 EnsureHeader() 写完文件头后再统一写出。
				DeferredAudioPacket deferred;
				deferred.data.assign(audio_pkt_->data, audio_pkt_->data + audio_pkt_->size);
				deferred.pts = audio_pkt_->pts;
				deferred.dts = audio_pkt_->dts;
				deferred.duration = audio_pkt_->duration;
				deferred.flags = audio_pkt_->flags;
				deferred_audio_.push_back(std::move(deferred));
				av_packet_unref(audio_pkt_);
				continue;
			}
			ret = av_interleaved_write_frame(out_ctx_, audio_pkt_);
			av_packet_unref(audio_pkt_);
			if (ret < 0) {
				error = "av_interleaved_write_frame(audio) failed";
				return false;
			}
		}
	}

	bool DrainDeferredAudio(std::string &error) {
		for (const DeferredAudioPacket &deferred : deferred_audio_) {
			AVPacket *pkt = av_packet_alloc();
			if (!pkt) {
				error = "av_packet_alloc(audio) failed";
				return false;
			}
			if (av_new_packet(pkt, static_cast<int>(deferred.data.size())) < 0) {
				av_packet_free(&pkt);
				error = "av_new_packet(audio) failed";
				return false;
			}
			std::memcpy(pkt->data, deferred.data.data(), deferred.data.size());
			pkt->stream_index = audio_stream_->index;
			pkt->pts = deferred.pts;
			pkt->dts = deferred.dts;
			pkt->duration = deferred.duration;
			pkt->flags = deferred.flags;
			int ret = av_interleaved_write_frame(out_ctx_, pkt);
			av_packet_free(&pkt);
			if (ret < 0) {
				char buf[256] = {};
				av_strerror(ret, buf, sizeof(buf));
				error = std::string("av_interleaved_write_frame(deferred audio) failed: ") + buf;
				return false;
			}
		}
		deferred_audio_.clear();
		return true;
	}

	static bool FindStartCode(const std::vector<uint8_t> &buf, size_t from, size_t &off, size_t &len) {
		for (size_t i = from; i + 3 <= buf.size(); ++i) {
			if (buf[i] == 0 && buf[i + 1] == 0) {
				if (buf[i + 2] == 1) {
					off = i;
					len = 3;
					return true;
				}
				if (i + 4 <= buf.size() && buf[i + 2] == 0 && buf[i + 3] == 1) {
					off = i;
					len = 4;
					return true;
				}
			}
		}
		return false;
	}

	AVFormatContext *out_ctx_ = nullptr;
	AVStream *video_stream_ = nullptr;
	AVStream *audio_stream_ = nullptr;
	AVCodecContext *aac_ctx_ = nullptr;
	AVFrame *aac_frame_ = nullptr;
	AVPacket *audio_pkt_ = nullptr;
	bool hevc_ = false;
	int width_ = 0;
	int height_ = 0;
	uint32_t fps_ = 0;
	bool mp4_ = false;
	bool opened_ = false;
	bool header_written_ = false;
	bool au_has_vcl_ = false;
	bool audio_eof_ = false;
	std::vector<uint8_t> nal_buffer_;
	std::vector<std::vector<uint8_t>> current_au_nals_;
	std::vector<uint8_t> param_extradata_;
	struct DeferredAudioPacket {
		std::vector<uint8_t> data;
		int64_t pts = 0;
		int64_t dts = 0;
		int64_t duration = 0;
		int flags = 0;
	};
	std::vector<uint8_t> audio_pending_;
	std::vector<DeferredAudioPacket> deferred_audio_;
	size_t audio_pending_frames_ = 0;
	int64_t video_pts_ = 0;
	uint64_t audio_samples_fed_ = 0;
	uint64_t audio_samples_seq_ = 0;
	uint64_t video_bytes_ = 0;
};

class GDFFmpegMovieWriter : public MovieWriter {
	GDCLASS(GDFFmpegMovieWriter, MovieWriter)

public:
	uint32_t _get_audio_mix_rate() const override { return kAudioMixRate; }
	AudioServer::SpeakerMode _get_audio_speaker_mode() const override { return AudioServer::SPEAKER_MODE_STEREO; }

	bool _handles_file(const String &p_path) const override {
		String ext = p_path.get_extension().to_lower();
		return ext == "mkv" || ext == "mp4";
	}

	PackedStringArray _get_supported_extensions() const override {
		PackedStringArray exts;
		exts.push_back("mkv");
		exts.push_back("mp4");
		return exts;
	}

	Error _write_begin(const Vector2i &p_movie_size, uint32_t p_fps, const String &p_base_path) override;
	Error _write_frame(const Ref<Image> &p_frame_image, const int32_t *p_audio_frame_block) override;
	void _write_end() override;

protected:
	static void _bind_methods() {}

private:
	struct FramePacket {
		std::vector<uint8_t> rgba; // 预分配输出缓冲：SDK 模式为 P010/NV12 半平面，其它模式为平面 YUV/RGB
		std::vector<int16_t> audio; // 预分配音频缓冲：每帧立体声 int16 样本
		std::vector<uint8_t> scratch; // 2x2/双线性缩放时的 RGB 中间缓冲，跨帧复用
		// 零拷贝直供（NVENC ABGR 输入）：直接持有源 RGBA8 的 PackedByteArray 引用，
		// 主线程不做转换，写线程按 src_stride 读源像素送进 NVENC。
		PackedByteArray source_bytes;
		uint8_t *direct_ptr = nullptr;
		size_t direct_bytes = 0;
		size_t direct_stride = 0;
		bool direct_abgr = false;
		uint8_t *video_data = nullptr;
		size_t video_size = 0;
	};

#if GDFF_POSIX
	void _writer_loop();
	Error _start_ffmpeg(int p_input_width, int p_input_height);
	Error _start_sdk_mux();
	Error _start_vulkan_video();
	void _vk_init_render_thread();
	void _vk_frame_on_render_thread();
	void _vk_cleanup_render_thread();
	Error _launch_ffmpeg(const std::vector<std::string> &p_args, const std::string &p_banner);
	void _init_frame_pool(size_t p_video_bytes);
	size_t _video_buffer_bytes() const;
	void _fail_locked(const std::string &p_reason) {
		if (!failed_) {
			failed_ = true;
			fail_reason_ = p_reason;
		}
		cv_not_full_.notify_all();
		cv_not_empty_.notify_all();
	}
#endif

	std::string ffmpeg_path_;
	std::string encoder_name_;
	std::string output_path_;

	int movie_width_ = 0; // 输出（电影）尺寸。
	int movie_height_ = 0;
	uint32_t fps_ = 0;
	size_t audio_ints_per_frame_ = 0;
	std::string qstr_;
	std::string gop_str_;
	std::string fps_str_;
	std::string maxrate_str_;
	std::string bufsize_str_;
	bool mp4_container_ = false;
	bool use_yuv_ = false;
	bool use_yuv444_ = false;
	bool use_hevc10_ = false;
	bool sdk_mode_ = false;
	bool sdk_hevc_ = false;
	// Vulkan Video (hevc_vulkan) 零拷贝模式：direct_gpu_frames=true，渲染线程 driver callback 做 GPU 转换。
	bool vulkan_mode_ = false;
	gdff_vulkan::VulkanVideoEncoder vk_encoder_;
	gdff_vulkan::Host vk_host_;
	RID viewport_rid_;
	RID vk_rd_tex_;
	bool vk_init_done_ = false;
	bool vk_init_ok_ = false;
	std::string vk_init_error_;
	std::mutex vk_init_mutex_;
	std::condition_variable vk_init_cv_;
	bool vk_cleanup_done_ = false;
	uint64_t vk_frame_pts_ = 0;
	std::deque<std::vector<int16_t>> pending_vulkan_audio_; // 仅写线程访问：封装器打开前暂存的音频帧
	// 尝试让 NVENC 直接接受 RGBA8（ABGR 输入）以省掉主线程 RGB→YUV 转换；失败回退 P010/NV12。
	bool sdk_try_abgr_ = false;
	bool sdk_abgr_active_ = false;
	bool sdk_initialized_ = false;
	int max_bitrate_kbps_ = 12000;
	// 是否启用 NVENC 空间 AQ（自适应量化）：关闭可显著提速，代价是码率/体积略增。
	bool sdk_use_aq_ = true;
	NvencSdkEncoder *sdk_encoder_ = nullptr;
	std::string sdk_preset_ = "p6";
	uint64_t sdk_mux_usec_ = 0;
	uint64_t sdk_encode_usec_ = 0;
	uint64_t sdk_feed_video_usec_ = 0;
	uint64_t sdk_feed_audio_usec_ = 0;
	uint64_t sdk_written_frames_ = 0;
	std::vector<uint8_t> encoded_packet_; // 写线程复用的 NVENC 码流缓冲，避免每帧分配

	// 仅主线程访问（写线程 join 后除外）。
	std::thread writer_thread_;
	pid_t child_pid_ = -1;
	int video_write_fd_ = -1;
	int audio_write_fd_ = -1;
	// SDK 模式：写线程独占的 libavformat/libavcodec 封装器（HEVC/H.264 + AAC）。
	// 仅由写线程访问，_write_end join 后才安全释放。
	SdkStreamMuxer sdk_muxer_;
	bool sdk_muxer_opened_ = false;
	std::chrono::steady_clock::time_point begin_time_;

	// 主线程与写线程共享。
	std::mutex mutex_;
	std::condition_variable cv_not_empty_;
	std::condition_variable cv_not_full_;
	// 定长帧槽位池：主线程填满一个槽位入队，写线程消费后归还；缓冲跨帧复用。
	std::vector<FramePacket> frame_pool_;
	std::deque<size_t> free_slots_;
	std::deque<size_t> queue_; // 已入队槽位索引
	bool active_ = false;
	bool finishing_ = false;
	bool failed_ = false;
	std::string fail_reason_;
	int child_exit_status_ = -1;
	uint64_t enqueued_frames_ = 0;
	uint64_t written_frames_ = 0;
	uint64_t written_bytes_ = 0;
	uint64_t main_wait_usec_ = 0;
	uint64_t main_copy_usec_ = 0;
	uint64_t main_data_usec_ = 0;
	uint64_t main_conv_usec_ = 0;
	uint64_t main_audio_usec_ = 0;
	uint64_t worker_write_usec_ = 0;
	size_t max_queue_ = 0;
	bool format_logged_ = false;
	int last_source_width_ = 0;
	int last_source_height_ = 0;
};

Error GDFFmpegMovieWriter::_write_begin(const Vector2i &p_movie_size, uint32_t p_fps, const String &p_base_path) {
#if !GDFF_POSIX
	UtilityFunctions::push_error("[GDFFmpegMovie] only supported on Linux in this build");
	return ERR_UNAVAILABLE;
#else
	if (active_ || writer_thread_.joinable()) {
		UtilityFunctions::push_warning("[GDFFmpegMovie] recording is already active, ignoring _write_begin");
		return ERR_ALREADY_IN_USE;
	}
	if (p_fps == 0 || p_movie_size.x <= 0 || p_movie_size.y <= 0) {
		UtilityFunctions::push_error("[GDFFmpegMovie] invalid movie size or fps");
		return ERR_INVALID_PARAMETER;
	}

	movie_width_ = p_movie_size.x;
	movie_height_ = p_movie_size.y;
	fps_ = p_fps;
	audio_ints_per_frame_ = (static_cast<size_t>(kAudioMixRate) * kAudioChannels) / fps_;
	if (audio_ints_per_frame_ == 0) {
		UtilityFunctions::push_error("[GDFFmpegMovie] fps is too high for the audio mix rate");
		return ERR_INVALID_PARAMETER;
	}
	enqueued_frames_ = 0;
	written_frames_ = 0;
	written_bytes_ = 0;
	main_wait_usec_ = 0;
	main_copy_usec_ = 0;
	main_data_usec_ = 0;
	main_conv_usec_ = 0;
	main_audio_usec_ = 0;
	worker_write_usec_ = 0;
	max_queue_ = 0;
	format_logged_ = false;
	last_source_width_ = 0;
	last_source_height_ = 0;
	child_exit_status_ = -1;
	fail_reason_.clear();
	use_hevc10_ = false;
	sdk_mode_ = false;
	sdk_hevc_ = false;
	vulkan_mode_ = false;
	vk_init_done_ = false;
	vk_init_ok_ = false;
	vk_init_error_.clear();
	vk_cleanup_done_ = false;
	viewport_rid_ = RID();
	vk_rd_tex_ = RID();
	vk_frame_pts_ = 0;
	sdk_initialized_ = false;
	sdk_mux_usec_ = 0;
	sdk_encode_usec_ = 0;
	sdk_feed_video_usec_ = 0;
	sdk_feed_audio_usec_ = 0;
	sdk_muxer_opened_ = false;
	encoded_packet_.clear();
	sdk_abgr_active_ = false;
	sdk_try_abgr_ = false;
	if (sdk_encoder_ != nullptr) {
		delete sdk_encoder_;
		sdk_encoder_ = nullptr;
	}

	ProjectSettings *ps = ProjectSettings::get_singleton();
	String setting_encoder = ps->get_setting("gd_movie_writer/encoder", String("auto"));
	String setting_ffmpeg = ps->get_setting("gd_movie_writer/ffmpeg_path", String("ffmpeg"));
	double quality = clampd(double(ps->get_setting("editor/movie_writer/video_quality", 0.75)), 0.0, 1.0);
	String setting_chroma = ps->get_setting("gd_movie_writer/chroma", String("auto"));
	setting_chroma = setting_chroma.strip_edges().to_lower();
	std::string chroma = to_std_string(setting_chroma);
	if (chroma != "auto" && chroma != "444" && chroma != "420") {
		UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] unknown chroma mode '" + chroma + "', falling back to auto").c_str()));
		chroma = "auto";
	}

	ffmpeg_path_ = to_std_string(setting_ffmpeg);
	if (ffmpeg_path_.empty()) {
		ffmpeg_path_ = "ffmpeg";
	}

	// NVENC SDK 编码 preset（p1..p7，默认 p6）：p5 最快、p6 均衡、p7 画质最好但最慢。
	String setting_preset = ps->get_setting("gd_movie_writer/preset", String("p6"));
	setting_preset = setting_preset.strip_edges().to_lower();
	std::string preset = to_std_string(setting_preset);
	if (preset != "p1" && preset != "p2" && preset != "p3" && preset != "p4" && preset != "p5" && preset != "p6" && preset != "p7") {
		UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] unknown preset '" + preset + "', falling back to p6").c_str()));
		preset = "p6";
	}
	sdk_preset_ = preset;

	// NVENC 自适应量化（spatial AQ，默认开启）。关闭可把 1080p60 HEVC 编码耗时降低约 15~20%，
	// 但码率/文件体积会增大约 5%，画质略有差异（同源离线对比 PSNR 约 53 dB）。
	// 需要极限录制性能时可在项目设置里设 gd_movie_writer/aq=false（或录制时临时用 GDFF_NV_AQ=0）。
	bool use_aq = bool(ps->get_setting("gd_movie_writer/aq", true));
	if (const char *aq_env = std::getenv("GDFF_NV_AQ")) {
		use_aq = std::atoi(aq_env) != 0;
	}
	sdk_use_aq_ = use_aq;

	// 峰值码率上限（kbps）：真正决定复杂画面的文件大小和码流上限。
	// 默认 12000 kbps（12 Mbps）：提高复杂画面/暗部/文字清晰度（较 8000 进一步提升）；
	// 需要更小体积时可在项目设置中下调到 3000~8000。
	int max_bitrate_kbps = int(ps->get_setting("gd_movie_writer/max_bitrate_kbps", 12000));
	if (max_bitrate_kbps < 500) {
		max_bitrate_kbps = 500;
	} else if (max_bitrate_kbps > 100000) {
		max_bitrate_kbps = 100000;
	}
	max_bitrate_kbps_ = max_bitrate_kbps;
	maxrate_str_ = std::to_string(max_bitrate_kbps) + "k";
	bufsize_str_ = std::to_string(max_bitrate_kbps * 2) + "k";

	String path = p_base_path;
	if (path.begins_with("res://") || path.begins_with("user://")) {
		path = ps->globalize_path(path);
	}
	output_path_ = to_std_string(path);

	const String extension = path.get_extension().to_lower();
	const bool mp4_container = extension == "mp4";

	const char *vk_env = std::getenv("GDFF_VULKAN_VIDEO");
	const bool vk_env_off = vk_env != nullptr && (std::string(vk_env) == "0" || std::string(vk_env) == "off");
	const bool vk_env_on = vk_env != nullptr && vk_env[0] != '\0' && !vk_env_off;

	auto choose_auto_encoder = [&]() -> std::string {
		if (chroma == "444") {
			return probe_encoder(ffmpeg_path_, "h264_nvenc", "yuv444p", "high444p") ? "h264_nvenc" : "libx264";
		}
		// 默认优先 Vulkan Video 零拷贝路径（GPU 内 RGBA8→P010→HEVC Main10 编码）：
		// 相比 NVENC SDK 省掉写线程的输入拷贝，实测约 2× 吞吐。设备/驱动不可用时
		// 在下方 _start_vulkan_video() 失败后自动回退 NVENC SDK，再回退 QSV/libx264。
		// GDFF_VULKAN_VIDEO=0 可强制回到旧的 NVENC SDK 默认路径。
		if (!vk_env_off) {
			return "vulkan_video";
		}
		// 以下为关闭 Vulkan Video 时的自动选择：优先直连 NVENC SDK 的 hevc_nvenc
		// （HEVC Main10），SDK 直连已避开 FFmpeg hevc_nvenc 的初始化死锁。
		if (nvenc_sdk_is_available()) {
			return "hevc_nvenc";
		}
		// 无可用 NVIDIA NVENC SDK 时回退 Intel QSV 的 HEVC Main10。
		if (probe_encoder(ffmpeg_path_, "hevc_qsv", "p010le", "main10")) {
			return "hevc_qsv";
		}
		return "libx264";
	};

	std::string requested = to_std_string(setting_encoder);
	if (requested.empty()) {
		requested = "auto";
	}
	if (vk_env_on) {
		requested = "vulkan_video";
	}
	if (requested == "auto") {
		requested = choose_auto_encoder();
	}
	const bool vulkan_requested = (requested == "vulkan_video" || requested == "hevc_vulkan");

	static const char *kKnownEncoders[] = { "vulkan_video", "hevc_vulkan", "h264_nvenc", "hevc_nvenc", "hevc_qsv", "libx264", "libx265" };
	bool known = false;
	for (const char *k : kKnownEncoders) {
		if (requested == k) {
			known = true;
			break;
		}
	}
	if (!known) {
		UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] unknown encoder '" + requested + "', falling back to auto").c_str()));
		requested = choose_auto_encoder();
	}
	const bool sdk_candidate = chroma != "444" && (requested == "h264_nvenc" || requested == "hevc_nvenc");
	bool probe_ok = true;
	if (sdk_candidate || vulkan_requested) {
		probe_ok = true;
	} else {
		probe_ok = probe_encoder(ffmpeg_path_, requested);
	}
	if (!probe_ok) {
		const std::string fallback = "libx264";
		if (requested != fallback && probe_encoder(ffmpeg_path_, fallback)) {
			UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] encoder '" + requested + "' is unavailable, falling back to libx264").c_str()));
			requested = fallback;
		} else {
			UtilityFunctions::push_error(String::utf8(("[GDFFmpegMovie] encoder '" + requested + "' is unavailable (ffmpeg: " + ffmpeg_path_ + ")").c_str()));
			return ERR_CANT_CREATE;
		}
	}
	encoder_name_ = requested;

	// video_quality [0..1] 映射到 16..46（NVENC CQ / x264/x265 CRF）；
	// 1.0 表示高画质但不过度堆码率，0 表示尽量小体积。
	const int qval = int(std::lround(16.0 + 30.0 * (1.0 - quality)));
	qstr_ = std::to_string(qval);
	fps_str_ = std::to_string(fps_);
	gop_str_ = std::to_string(static_cast<int>(fps_) * 2);
	mp4_container_ = mp4_container;

	// 让基类跳过逐帧 CPU 裁剪/缩放；本扩展自行把任意尺寸画面归一化到
	// 固定输出尺寸，视口尺寸变化不会影响视频流尺寸。
	if (has_method("set_resize_frames")) {
		call("set_resize_frames", false);
	}

	child_pid_ = -1;
	video_write_fd_ = -1;
	audio_write_fd_ = -1;
	// 默认使用 4:2:0 色度：软件解码器（如 MPlayer）和硬件解码器兼容性最好，
	// 播放 1080p60 时开销远低于 4:4:4。需要 4:4:4 时显式设置 chroma="444"。
	const bool even_size = (movie_width_ % 2 == 0) && (movie_height_ % 2 == 0);
	const bool try_vulkan_video = (vulkan_requested || vk_env_on) && even_size && chroma != "444";
	bool use_sdk = even_size && chroma != "444" && (encoder_name_ == "h264_nvenc" || encoder_name_ == "hevc_nvenc");
	if (try_vulkan_video) {
		// 优先尝试 Vulkan Video（GPU 零拷贝）；失败则回退 NVENC SDK。
		sdk_mode_ = false;
		encoder_name_ = "vulkan_video";
		use_yuv_ = true;
		use_yuv444_ = false;
		use_hevc10_ = true;
		_init_frame_pool(_video_buffer_bytes());
		const Error vk_err = _start_vulkan_video();
		if (vk_err == OK) {
			return OK;
		}
		// 回退：优先 NVENC SDK（HEVC Main10 直连）；无可用 NVENC SDK 时退回 QSV / libx264。
		if (nvenc_sdk_is_available()) {
			UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] Vulkan Video unavailable, falling back to NVENC SDK: " + vk_init_error_).c_str()));
			encoder_name_ = "hevc_nvenc";
			use_sdk = true;
		} else if (probe_encoder(ffmpeg_path_, "hevc_qsv", "p010le", "main10")) {
			UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] Vulkan Video unavailable, falling back to hevc_qsv: " + vk_init_error_).c_str()));
			encoder_name_ = "hevc_qsv";
			use_sdk = false;
		} else {
			UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] Vulkan Video unavailable, falling back to libx264: " + vk_init_error_).c_str()));
			encoder_name_ = "libx264";
			use_sdk = false;
		}
	}
	if (use_sdk) {
		// h264_nvenc / hevc_nvenc 直接调用 NVENC SDK（参考 OBS obs-nvenc 的实现），
		// 绕开 FFmpeg 的 NVENC 封装；FFmpeg 子进程只负责 MP4/MKV 复用和 AAC 音频。
		sdk_mode_ = true;
		sdk_hevc_ = encoder_name_ == "hevc_nvenc";
		use_yuv_ = true;
		use_yuv444_ = false;
		use_hevc10_ = sdk_hevc_;
		// 默认尝试 ABGR 直供（NVENC 内部做 RGB→YUV，省掉主线程转换与 P010 拷贝）；
		// GDFF_NV_INPUT=p010 可强制使用旧的 P010/NV12 输入做对比；空字符串视为未设置。
		const char *input_env = std::getenv("GDFF_NV_INPUT");
		sdk_try_abgr_ = !(input_env && input_env[0] != '\0' && std::string(input_env) == "p010");
	} else {
		sdk_mode_ = false;
		bool use_444 = false;
		if (even_size && chroma == "444") {
			const std::string profile = encoder_name_ == "h264_nvenc" ? "high444p" : "";
			if (probe_encoder(ffmpeg_path_, encoder_name_, "yuv444p", profile)) {
				use_444 = true;
			} else {
				UtilityFunctions::push_warning("[GDFFmpegMovie] 4:4:4 chroma is unavailable for the selected encoder, falling back to 4:2:0");
			}
		}
		use_yuv_ = even_size;
		use_yuv444_ = use_444;
		// 默认 HEVC 10-bit Main10：比 H.264 8-bit 更省码率且减少暗部渐变条带。
		use_hevc10_ = use_yuv_ && !use_yuv444_ && (encoder_name_ == "hevc_nvenc" || encoder_name_ == "hevc_qsv") && probe_encoder(ffmpeg_path_, encoder_name_, "p010le", "main10");
	}

	_init_frame_pool(_video_buffer_bytes());

	const Error start_err = sdk_mode_ ? _start_sdk_mux() : _start_ffmpeg(movie_width_, movie_height_);
	if (start_err != OK) {
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = false;
		return start_err;
	}
	return OK;
#endif
}

#if GDFF_POSIX
size_t GDFFmpegMovieWriter::_video_buffer_bytes() const {
	// 4:2:0 输出：10-bit(P010/yuv420p10le) 为 3 字节/像素，8-bit(NV12/yuv420p) 为 1.5 字节/像素；
	// 4:4:4 与 RGB 输出为 3 字节/像素。
	const size_t w = static_cast<size_t>(movie_width_);
	const size_t h = static_cast<size_t>(movie_height_);
	if (!use_yuv_ || use_yuv444_) {
		return w * h * 3;
	}
	return use_hevc10_ ? w * h * 3 : (w * h * 3) / 2;
}

void GDFFmpegMovieWriter::_init_frame_pool(size_t p_video_bytes) {
	// 预分配帧槽位池：队列最多 kMaxQueuedFrames 帧，另外给正在编码的写线程
	// 与主线程当前正在填充的帧各留余量，保证主线程转换与写线程编码可持续重叠
	// （若主线程必须等写线程释放槽位后才能开始转换，转换与编码会串行化）。
	// 缓冲跨帧复用，避免每帧对 6MB 级视频缓冲与音频缓冲重新分配。
	constexpr size_t kPoolSize = kMaxQueuedFrames + 2;
	frame_pool_.clear();
	free_slots_.clear();
	queue_.clear();
	frame_pool_.resize(kPoolSize);
	for (size_t i = 0; i < kPoolSize; ++i) {
		frame_pool_[i].rgba.resize(p_video_bytes);
		frame_pool_[i].video_data = frame_pool_[i].rgba.data();
		frame_pool_[i].video_size = 0;
		frame_pool_[i].direct_ptr = nullptr;
		frame_pool_[i].direct_bytes = 0;
		frame_pool_[i].direct_stride = 0;
		frame_pool_[i].direct_abgr = false;
		frame_pool_[i].source_bytes = PackedByteArray();
		frame_pool_[i].audio.resize(audio_ints_per_frame_);
		free_slots_.push_back(i);
	}
}

Error GDFFmpegMovieWriter::_start_vulkan_video() {
	// 必须在渲染线程安装 Godot 访问钩子 + 初始化 Vulkan/FFmpeg。
	RenderingServer *rs = RenderingServer::get_singleton();
	RenderingDevice *rd = rs != nullptr ? rs->get_rendering_device() : nullptr;
	if (rd == nullptr) {
		vk_init_error_ = "no RenderingDevice";
		return ERR_UNAVAILABLE;
	}
	// 主视口 RID 在主线程通过 SceneTree 根窗口获取（Viewport::get_viewport_rid 有主线程检查）。
	{
		SceneTree *tree = SceneTree::get_singleton();
		Window *root = tree != nullptr ? tree->get_root() : nullptr;
		viewport_rid_ = root != nullptr ? root->get_viewport_rid() : RID();
	}
	if (!viewport_rid_.is_valid()) {
		vk_init_error_ = "no main viewport RID (SceneTree root unavailable)";
		return ERR_UNAVAILABLE;
	}
	{
		std::lock_guard<std::mutex> lock(vk_init_mutex_);
		vk_init_done_ = false;
		vk_init_ok_ = false;
		vk_init_error_.clear();
	}

	vk_host_ = gdff_vulkan::Host();
	vk_host_.user = this;
	vk_host_.get_device_handle = [](void *p_user, int64_t p_what) -> uint64_t {
		GDFFmpegMovieWriter *self = static_cast<GDFFmpegMovieWriter *>(p_user);
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r == nullptr) {
			return 0;
		}
		switch (p_what) {
			case 0:
				return r->get_driver_resource(RenderingDevice::DRIVER_RESOURCE_LOGICAL_DEVICE, RID(), 0);
			case 1:
				return r->get_driver_resource(RenderingDevice::DRIVER_RESOURCE_PHYSICAL_DEVICE, RID(), 0);
			case 2:
				return r->get_driver_resource(RenderingDevice::DRIVER_RESOURCE_TOPMOST_OBJECT, RID(), 0);
			case 3:
				return r->get_driver_resource(RenderingDevice::DRIVER_RESOURCE_QUEUE_FAMILY, RID(), 0);
		}
		(void)self;
		return 0;
	};
	vk_host_.get_viewport_image = [](void *p_user) -> uint64_t {
		GDFFmpegMovieWriter *self = static_cast<GDFFmpegMovieWriter *>(p_user);
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r == nullptr || !self->vk_rd_tex_.is_valid()) {
			return 0;
		}
		return r->get_driver_resource(RenderingDevice::DRIVER_RESOURCE_TEXTURE, self->vk_rd_tex_, 0);
	};
	vk_host_.get_viewport_vkformat = [](void *p_user) -> uint64_t {
		GDFFmpegMovieWriter *self = static_cast<GDFFmpegMovieWriter *>(p_user);
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r == nullptr || !self->vk_rd_tex_.is_valid()) {
			return 0;
		}
		return r->get_driver_resource(RenderingDevice::DRIVER_RESOURCE_TEXTURE_DATA_FORMAT, self->vk_rd_tex_, 0);
	};
	vk_host_.get_viewport_size = [](void *p_user) -> uint64_t {
		GDFFmpegMovieWriter *self = static_cast<GDFFmpegMovieWriter *>(p_user);
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r == nullptr || !self->vk_rd_tex_.is_valid()) {
			return 0;
		}
		Ref<RDTextureFormat> fmt = r->texture_get_format(self->vk_rd_tex_);
		if (fmt.is_null()) {
			return 0;
		}
		return (uint64_t(fmt->get_width()) << 32) | uint64_t(fmt->get_height());
	};
	vk_host_.get_enabled_extensions = [](void *p_user, std::vector<std::string> &r_out) {
		(void)p_user;
		r_out.clear();
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r == nullptr) {
			return;
		}
		Variant exts = r->call("get_device_enabled_extensions");
		PackedStringArray arr = exts;
		for (int64_t i = 0; i < arr.size(); ++i) {
			String s = arr[i];
			r_out.push_back(to_std_string(s));
		}
	};
	vk_host_.timeline_signal = [](void *p_user, int64_t p_semaphore, int64_t p_value) {
		(void)p_user;
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r != nullptr) {
			r->call("add_timeline_signal_bind", p_semaphore, p_value);
		}
	};
	vk_host_.timeline_wait = [](void *p_user, int64_t p_semaphore, int64_t p_value) {
		(void)p_user;
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r != nullptr) {
			r->call("add_timeline_wait_bind", p_semaphore, p_value);
		}
	};
	vk_host_.add_driver_callback = [](void *p_user, int64_t p_callback, int64_t p_userdata, int64_t p_usage) {
		GDFFmpegMovieWriter *self = static_cast<GDFFmpegMovieWriter *>(p_user);
		RenderingDevice *r = RenderingServer::get_singleton()->get_rendering_device();
		if (r != nullptr) {
			r->call("driver_callback_add_bind", p_callback, p_userdata, self->vk_rd_tex_, p_usage);
		}
	};

	{
		std::lock_guard<std::mutex> lock(vk_init_mutex_);
		vk_init_done_ = false;
		vk_init_ok_ = false;
		vk_init_error_.clear();
	}
	// MovieWriter::begin 在首帧渲染前执行，此时主视口 render target 还是 4x4 占位（窗口尚未可见/分配尺寸）。
	// 在渲染线程初始化时会把主视口尺寸设为录制尺寸并重新读取纹理。
	rs->call_on_render_thread(callable_mp(this, &GDFFmpegMovieWriter::_vk_init_render_thread));
	{
		std::unique_lock<std::mutex> lock(vk_init_mutex_);
		vk_init_cv_.wait(lock, [this]() { return vk_init_done_; });
	}
	if (!vk_init_ok_) {
		if (vk_init_error_.empty()) {
			vk_init_error_ = "Vulkan Video render-thread init failed";
		}
		return ERR_CANT_CREATE;
	}

	{
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = true;
		finishing_ = false;
		failed_ = false;
		queue_.clear();
		free_slots_.clear();
		for (size_t i = 0; i < frame_pool_.size(); ++i) {
			free_slots_.push_back(i);
		}
	}
	vulkan_mode_ = true;
	if (has_method("set_direct_gpu_frames")) {
		call("set_direct_gpu_frames", true);
	}
	sdk_written_frames_ = 0;
	sdk_mux_usec_ = 0;
	sdk_encode_usec_ = 0;
	sdk_feed_video_usec_ = 0;
	sdk_feed_audio_usec_ = 0;
	begin_time_ = std::chrono::steady_clock::now();
	writer_thread_ = std::thread(&GDFFmpegMovieWriter::_writer_loop, this);
	const std::string size_str = std::to_string(movie_width_) + "x" + std::to_string(movie_height_);
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] Vulkan Video initialized: codec=hevc main10 quality=" + std::to_string(vk_encoder_.quality_level()) + " async_depth=" + std::to_string(vk_encoder_.async_depth()) + " maxrate=" + maxrate_str_ + " (GPU zero-copy RGBA8->P010, FFmpeg hevc_vulkan)").c_str()));
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] recording " + size_str + " @ " + fps_str_ + " fps -> " + output_path_ + " | encoder=vulkan_video mode=vulkan_video quality=" + std::to_string(vk_encoder_.quality_level()) + " maxrate=" + maxrate_str_ + " (libavformat mux)").c_str()));
	return OK;
}

void GDFFmpegMovieWriter::_vk_init_render_thread() {
	std::string err;
	RenderingServer *rs = RenderingServer::get_singleton();
	RenderingDevice *rd = rs != nullptr ? rs->get_rendering_device() : nullptr;
	bool ok = false;
	if (rd != nullptr && rs->get_current_rendering_method() != "gl_compatibility") {
		if (!viewport_rid_.is_valid()) {
			err = "invalid main viewport RID";
		} else {
			// begin() 发生在首帧渲染之前，主视口 render target 此时通常是 4x4 占位；
			// 直接设置视口尺寸为录制尺寸，强制 render target 重建为 1920x1080 的纹理。
			auto read_fmt = [&]() -> Ref<RDTextureFormat> {
				RID vp_tex = rs->viewport_get_texture(viewport_rid_);
				vk_rd_tex_ = vp_tex.is_valid() ? rs->texture_get_rd_texture(vp_tex, false) : RID();
				return vk_rd_tex_.is_valid() ? rd->texture_get_format(vk_rd_tex_) : Ref<RDTextureFormat>();
			};
			Ref<RDTextureFormat> fmt = read_fmt();
			if (fmt.is_null() || int(fmt->get_width()) != movie_width_ || int(fmt->get_height()) != movie_height_) {
				rs->viewport_set_size(viewport_rid_, movie_width_, movie_height_, 1);
				fmt = read_fmt();
			}
			if (fmt.is_null()) {
				err = "no main viewport RD texture";
			} else if (int(fmt->get_width()) != movie_width_ || int(fmt->get_height()) != movie_height_) {
				err = "viewport size " + std::to_string(fmt->get_width()) + "x" + std::to_string(fmt->get_height()) + " differs from movie size";
			} else if (fmt->get_format() != RenderingDevice::DATA_FORMAT_R8G8B8A8_UNORM) {
				err = "viewport format " + std::to_string(int(fmt->get_format())) + " is not R8G8B8A8_UNORM";
			} else {
				const double quality = ProjectSettings::get_singleton()->get_setting("editor/movie_writer/video_quality", 0.75);
				const int vk_quality_level = int(ProjectSettings::get_singleton()->get_setting("gd_movie_writer/vulkan_quality_level", -1));
				const int vk_async_depth = int(ProjectSettings::get_singleton()->get_setting("gd_movie_writer/vulkan_async_depth", 2));
				ok = vk_encoder_.init_render_thread(vk_host_, movie_width_, movie_height_, fps_, max_bitrate_kbps_, double(quality), vk_quality_level, vk_async_depth, err);
			}
		}
	} else {
		err = "no Vulkan RenderingDevice";
	}
	{
		std::lock_guard<std::mutex> lock(vk_init_mutex_);
		vk_init_ok_ = ok;
		vk_init_error_ = err;
		vk_init_done_ = true;
	}
	vk_init_cv_.notify_all();
}

void GDFFmpegMovieWriter::_vk_frame_on_render_thread() {
	if (!vulkan_mode_ && !vk_encoder_.active()) {
		return;
	}
	// 每帧刷新主视口 RD 纹理 RID（窗口/视口尺寸变化或首帧分配后 render target 会重建，
	// 旧纹理 RID 与 VkImage 会失效；vulkan_video 内部会按新 VkImage 重建源视图）。
	RenderingServer *rs = RenderingServer::get_singleton();
	if (rs != nullptr && viewport_rid_.is_valid()) {
		RID vp_tex = rs->viewport_get_texture(viewport_rid_);
		if (vp_tex.is_valid()) {
			RID rd_tex = rs->texture_get_rd_texture(vp_tex, false);
			if (rd_tex.is_valid()) {
				vk_rd_tex_ = rd_tex;
			}
		}
	}
	std::string err;
	const int64_t pts = int64_t(vk_encoder_.frames_submitted());
	if (!vk_encoder_.submit_frame_render_thread(pts, err)) {
		std::lock_guard<std::mutex> lock(mutex_);
		_fail_locked("Vulkan Video submit failed: " + err);
		vk_encoder_.finish_frames();
	}
}

void GDFFmpegMovieWriter::_vk_cleanup_render_thread() {
	vk_encoder_.cleanup_render_thread();
	{
		std::lock_guard<std::mutex> lock(vk_init_mutex_);
		vk_cleanup_done_ = true;
	}
	vk_init_cv_.notify_all();
}

Error GDFFmpegMovieWriter::_start_sdk_mux() {
	// NVENC SDK 直接编码出 HEVC/H.264 裸码流，写线程把完整 NAL 喂给内嵌的
	// libavformat/libavcodec 封装器（视频直写 + AAC 音频编码），不再用 FFmpeg
	// 子进程管道，也不再落盘 .hevc/.pcm 临时文件。
	{
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = true;
		finishing_ = false;
		failed_ = false;
		queue_.clear();
		free_slots_.clear();
		for (size_t i = 0; i < frame_pool_.size(); ++i) {
			free_slots_.push_back(i);
		}
	}
	sdk_written_frames_ = 0;
	sdk_mux_usec_ = 0;

	// 在主线程同步初始化 NVENC：这样 `sdk_abgr_active_` 在首帧写入前就已确定，
	// 主线程能准确决定走 ABGR 直供还是回退 P010/NV12 转换。
	sdk_abgr_active_ = false;
	sdk_initialized_ = false;
	if (sdk_encoder_ == nullptr) {
		sdk_encoder_ = new NvencSdkEncoder();
	}
	{
		std::string sdk_err;
		const int sdk_q = atoi(qstr_.c_str());
		const NvencSdkEncoder::InputFormat input_fmt = sdk_try_abgr_ ? NvencSdkEncoder::InputFormat::Abgr : NvencSdkEncoder::InputFormat::Auto;
		const bool abgr_requested = sdk_try_abgr_;
		bool init_ok = sdk_encoder_->Initialize(sdk_hevc_, static_cast<uint32_t>(movie_width_), static_cast<uint32_t>(movie_height_), fps_, sdk_preset_, "vbr", sdk_q, static_cast<uint32_t>(max_bitrate_kbps_), sdk_err, input_fmt, sdk_use_aq_);
		sdk_abgr_active_ = init_ok && sdk_encoder_->UsesAbgrInput();
		if (!init_ok && abgr_requested) {
			// ABGR 输入在当前驱动/参数组合不可用时回退旧 P010/NV12 行为。
			sdk_err.clear();
			init_ok = sdk_encoder_->Initialize(sdk_hevc_, static_cast<uint32_t>(movie_width_), static_cast<uint32_t>(movie_height_), fps_, sdk_preset_, "vbr", sdk_q, static_cast<uint32_t>(max_bitrate_kbps_), sdk_err, NvencSdkEncoder::InputFormat::Auto, sdk_use_aq_);
			sdk_abgr_active_ = false;
		}
		if (!init_ok) {
			delete sdk_encoder_;
			sdk_encoder_ = nullptr;
			std::lock_guard<std::mutex> lock(mutex_);
			_fail_locked("NVENC SDK init failed: " + sdk_err);
			UtilityFunctions::push_error(String::utf8(("[GDFFmpegMovie] NVENC SDK init failed: " + sdk_err).c_str()));
			return ERR_CANT_CREATE;
		}
		sdk_initialized_ = true;
		// 上下文将在写线程里 BindThread() 重新设为 current；初始化线程先弹出。
		sdk_encoder_->UnbindThread();
		const char *tune_env = std::getenv("GDFF_NV_TUNING");
		const std::string init_msg = std::string("[GDFFmpegMovie] NVENC SDK initialized: codec=") + (sdk_hevc_ ? "hevc" : "h264") + " preset=" + sdk_preset_ + " rc=vbr q=" + qstr_ + " maxrate=" + maxrate_str_ + " aq=" + (sdk_use_aq_ ? "1" : "0") + " input=" + (sdk_abgr_active_ ? "abgr8" : (sdk_hevc_ ? "p010le" : "nv12le")) + (tune_env ? (std::string(" tuning=") + tune_env) : std::string());
		UtilityFunctions::print(String::utf8(init_msg.c_str()));
	}
	begin_time_ = std::chrono::steady_clock::now();
	writer_thread_ = std::thread(&GDFFmpegMovieWriter::_writer_loop, this);

	const std::string size_str = std::to_string(movie_width_) + "x" + std::to_string(movie_height_);
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] recording " + size_str + " @ " + fps_str_ + " fps -> " + output_path_ +
			" | encoder=" + encoder_name_ + " mode=nvenc_sdk preset=" + sdk_preset_ + " q=" + qstr_ + " aq=" + (sdk_use_aq_ ? "1" : "0") + " pix_fmt=" + std::string(sdk_abgr_active_ ? "abgr8" : (sdk_hevc_ ? "p010le" : "nv12")) +
			" maxrate=" + maxrate_str_ + " (libavformat mux)").c_str()));
	return OK;
}

Error GDFFmpegMovieWriter::_launch_ffmpeg(const std::vector<std::string> &p_args, const std::string &p_banner) {
	std::vector<std::string> args = p_args;
	// 创建两条管道：子进程 fd 0 读视频，fd 3 读音频。
	int video_pipe[2] = { -1, -1 };
	int audio_pipe[2] = { -1, -1 };
	if (::pipe2(video_pipe, O_CLOEXEC) != 0 || ::pipe2(audio_pipe, O_CLOEXEC) != 0) {
		if (video_pipe[0] >= 0) {
			::close(video_pipe[0]);
			::close(video_pipe[1]);
		}
		if (audio_pipe[0] >= 0) {
			::close(audio_pipe[0]);
			::close(audio_pipe[1]);
		}
		UtilityFunctions::push_error("[GDFFmpegMovie] failed to create pipes");
		return ERR_CANT_CREATE;
	}

	std::vector<char *> argv;
	argv.reserve(args.size() + 1);
	for (std::string &a : args) {
		argv.push_back(const_cast<char *>(a.c_str()));
	}
	argv.push_back(nullptr);

	pid_t pid = ::fork();
	if (pid < 0) {
		::close(video_pipe[0]);
		::close(video_pipe[1]);
		::close(audio_pipe[0]);
		::close(audio_pipe[1]);
		UtilityFunctions::push_error("[GDFFmpegMovie] fork() failed");
		return ERR_CANT_CREATE;
	}
	if (pid == 0) {
		// 子进程：exec 前只调用异步信号安全函数。
		if (video_pipe[0] != STDIN_FILENO) {
			::dup2(video_pipe[0], STDIN_FILENO);
		}
		if (audio_pipe[0] != 3) {
			::dup2(audio_pipe[0], 3);
		}
		if (video_pipe[0] != STDIN_FILENO && video_pipe[0] != 3) {
			::close(video_pipe[0]);
		}
		if (audio_pipe[0] != STDIN_FILENO && audio_pipe[0] != 3) {
			::close(audio_pipe[0]);
		}
		::close(video_pipe[1]);
		::close(audio_pipe[1]);
		for (int fd = 4; fd < 1024; ++fd) {
			::close(fd);
		}
		sigset_t empty;
		sigemptyset(&empty);
		::sigprocmask(SIG_SETMASK, &empty, nullptr);
		::signal(SIGPIPE, SIG_DFL);
		::execvp(ffmpeg_path_.c_str(), argv.data());
		::_exit(127);
	}

	// 父进程。
	::close(video_pipe[0]);
	::close(audio_pipe[0]);
	video_write_fd_ = video_pipe[1];
	audio_write_fd_ = audio_pipe[1];
	child_pid_ = pid;
	{
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = true;
		finishing_ = false;
		failed_ = false;
		queue_.clear();
		free_slots_.clear();
		for (size_t i = 0; i < frame_pool_.size(); ++i) {
			free_slots_.push_back(i);
		}
	}
	begin_time_ = std::chrono::steady_clock::now();
	writer_thread_ = std::thread(&GDFFmpegMovieWriter::_writer_loop, this);

	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] " + p_banner + " pid=" + std::to_string(pid)).c_str()));
	return OK;
}

Error GDFFmpegMovieWriter::_start_ffmpeg(int p_input_width, int p_input_height) {
	const std::string size_str = std::to_string(p_input_width) + "x" + std::to_string(p_input_height);
	std::vector<std::string> args;
	args.push_back(ffmpeg_path_);
	args.push_back("-hide_banner");
	args.push_back("-loglevel");
	args.push_back("warning");
	args.push_back("-nostdin");
	args.push_back("-y");
	// 输入 0：主视口原始视频帧（yuv420p 或 rgb24）。
	args.push_back("-f");
	args.push_back("rawvideo");
	args.push_back("-pixel_format");
	if (use_hevc10_) {
		args.push_back("yuv420p10le");
	} else {
		args.push_back(use_yuv444_ ? "yuv444p" : (use_yuv_ ? "yuv420p" : "rgb24"));
	}
	args.push_back("-video_size");
	args.push_back(size_str);
	args.push_back("-framerate");
	args.push_back(fps_str_);
	args.push_back("-i");
	args.push_back("pipe:0");
	// 输入 1：交错 s16le 立体声音频，每帧一块。
	args.push_back("-f");
	args.push_back("s16le");
	args.push_back("-ar");
	args.push_back(std::to_string(kAudioMixRate));
	args.push_back("-ac");
	args.push_back(std::to_string(kAudioChannels));
	args.push_back("-i");
	args.push_back("pipe:3");

	args.push_back("-map");
	args.push_back("0:v:0");
	args.push_back("-map");
	args.push_back("1:a:0");

	if (encoder_name_ == "hevc_qsv") {
		args.push_back("-c:v");
		args.push_back("hevc_qsv");
		args.push_back("-preset");
		args.push_back("veryfast");
		args.push_back("-global_quality");
		args.push_back(qstr_);
		args.push_back("-maxrate");
		args.push_back(maxrate_str_);
		args.push_back("-bufsize");
		args.push_back(bufsize_str_);
		args.push_back("-pix_fmt");
		args.push_back("p010le");
		args.push_back("-profile:v");
		args.push_back("main10");
		args.push_back("-g");
		args.push_back(gop_str_);
		if (mp4_container_) {
			args.push_back("-tag:v");
			args.push_back("hvc1");
		}
	} else if (encoder_name_ == "h264_nvenc" || encoder_name_ == "hevc_nvenc") {
		args.push_back("-c:v");
		args.push_back(encoder_name_);
		// HEVC 用 p7 + hq tune（注意其初始化在本机可能卡死，自动模式默认不选）；
		// H.264 用 p6 + hq tune + 空域/时域 AQ：实测同画质下体积更小、速度仍在 130fps+。
		args.push_back("-preset");
		args.push_back(encoder_name_ == "hevc_nvenc" ? "p7" : "p6");
		args.push_back("-tune");
		args.push_back("hq");
		args.push_back("-spatial-aq");
		args.push_back("1");
		args.push_back("-aq-strength");
		args.push_back("10");
		if (encoder_name_ == "h264_nvenc") {
			args.push_back("-temporal-aq");
			args.push_back("1");
		}
		args.push_back("-rc");
		args.push_back("vbr");
		args.push_back("-cq");
		args.push_back(qstr_);
		args.push_back("-b:v");
		args.push_back("0");
		args.push_back("-maxrate");
		args.push_back(maxrate_str_);
		args.push_back("-bufsize");
		args.push_back(bufsize_str_);
		args.push_back("-pix_fmt");
		args.push_back(use_hevc10_ ? "p010le" : (use_yuv444_ ? "yuv444p" : "yuv420p"));
		if (use_hevc10_) {
			args.push_back("-profile:v");
			args.push_back("main10");
		} else if (encoder_name_ == "h264_nvenc" && use_yuv444_) {
			args.push_back("-profile:v");
			args.push_back("high444p");
		}
		args.push_back("-g");
		args.push_back(gop_str_);
		if (encoder_name_ == "hevc_nvenc" && mp4_container_) {
			args.push_back("-tag:v");
			args.push_back("hvc1");
		}
	} else if (encoder_name_ == "libx264") {
		args.push_back("-c:v");
		args.push_back("libx264");
		args.push_back("-preset");
		args.push_back("veryfast");
		args.push_back("-crf");
		args.push_back(qstr_);
		args.push_back("-pix_fmt");
		args.push_back(use_yuv444_ ? "yuv444p" : "yuv420p");
		args.push_back("-g");
		args.push_back(gop_str_);
	} else { // libx265
		args.push_back("-c:v");
		args.push_back("libx265");
		args.push_back("-preset");
		args.push_back("fast");
		args.push_back("-crf");
		args.push_back(qstr_);
		args.push_back("-pix_fmt");
		args.push_back(use_yuv444_ ? "yuv444p" : "yuv420p");
		args.push_back("-g");
		args.push_back(gop_str_);
		args.push_back("-x265-params");
		args.push_back("log-level=error");
		if (mp4_container_) {
			args.push_back("-tag:v");
			args.push_back("hvc1");
		}
	}
	// 画面已由扩展归一化；用 setparams 把 BT.709 有限范围信息写入帧，
	// 确保编码器 VUI 与容器 colr 元数据完整（新版 FFmpeg 命令行 color_* 不再可靠）。
	if (use_yuv_) {
		args.push_back("-vf");
		args.push_back("setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv");
	} else {
		// RGB 输入为全范围 sRGB，转为 BT.709 有限范围并写入色彩元数据。
		args.push_back("-vf");
		args.push_back("scale=out_color_matrix=bt709:out_range=tv:flags=bicubic+accurate_rnd+full_chroma_int,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv");
	}
	args.push_back("-c:a");
	args.push_back("aac");
	args.push_back("-b:a");
	args.push_back("192k");
	args.push_back("-ar");
	args.push_back(std::to_string(kAudioMixRate));
	args.push_back("-ac");
	args.push_back(std::to_string(kAudioChannels));
	args.push_back(output_path_);

	// 创建两条管道：子进程 fd 0 读视频，fd 3 读音频。
	int video_pipe[2] = { -1, -1 };
	int audio_pipe[2] = { -1, -1 };
	if (::pipe2(video_pipe, O_CLOEXEC) != 0 || ::pipe2(audio_pipe, O_CLOEXEC) != 0) {
		if (video_pipe[0] >= 0) {
			::close(video_pipe[0]);
			::close(video_pipe[1]);
		}
		UtilityFunctions::push_error("[GDFFmpegMovie] failed to create pipes");
		return ERR_CANT_CREATE;
	}

	std::vector<char *> argv;
	argv.reserve(args.size() + 1);
	for (std::string &a : args) {
		argv.push_back(const_cast<char *>(a.c_str()));
	}
	argv.push_back(nullptr);

	pid_t pid = ::fork();
	if (pid < 0) {
		::close(video_pipe[0]);
		::close(video_pipe[1]);
		::close(audio_pipe[0]);
		::close(audio_pipe[1]);
		UtilityFunctions::push_error("[GDFFmpegMovie] fork() failed");
		return ERR_CANT_CREATE;
	}
	if (pid == 0) {
		// 子进程：exec 前只调用异步信号安全函数。
		if (video_pipe[0] != STDIN_FILENO) {
			::dup2(video_pipe[0], STDIN_FILENO);
		}
		if (audio_pipe[0] != 3) {
			::dup2(audio_pipe[0], 3);
		}
		if (video_pipe[0] != STDIN_FILENO && video_pipe[0] != 3) {
			::close(video_pipe[0]);
		}
		if (audio_pipe[0] != STDIN_FILENO && audio_pipe[0] != 3) {
			::close(audio_pipe[0]);
		}
		::close(video_pipe[1]);
		::close(audio_pipe[1]);
		for (int fd = 4; fd < 1024; ++fd) {
			::close(fd);
		}
		sigset_t empty;
		sigemptyset(&empty);
		::sigprocmask(SIG_SETMASK, &empty, nullptr);
		::signal(SIGPIPE, SIG_DFL);
		::execvp(ffmpeg_path_.c_str(), argv.data());
		::_exit(127);
	}

	// 父进程。
	::close(video_pipe[0]);
	::close(audio_pipe[0]);
	video_write_fd_ = video_pipe[1];
	audio_write_fd_ = audio_pipe[1];
	child_pid_ = pid;
	{
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = true;
		finishing_ = false;
		failed_ = false;
		queue_.clear();
	}
	begin_time_ = std::chrono::steady_clock::now();
	writer_thread_ = std::thread(&GDFFmpegMovieWriter::_writer_loop, this);

	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] recording " + size_str + " @ " + fps_str_ + " fps -> " + output_path_ + " | encoder=" + encoder_name_ + " mode=" + (sdk_mode_ ? "nvenc_sdk" : "ffmpeg") + " q=" + qstr_ + " pix_fmt=" + (sdk_mode_ ? (sdk_hevc_ ? "p010le" : "nv12") : (use_hevc10_ ? "p010le" : (use_yuv444_ ? "yuv444p" : "yuv420p"))) + " maxrate=" + maxrate_str_ + " pid=" + std::to_string(pid)).c_str()));
	return OK;
}
#endif

Error GDFFmpegMovieWriter::_write_frame(const Ref<Image> &p_frame_image, const int32_t *p_audio_frame_block) {
#if !GDFF_POSIX
	return OK;
#else
	{
		std::lock_guard<std::mutex> lock(mutex_);
		if (!active_ || failed_ || finishing_) {
			return OK;
		}
	}
	if (p_audio_frame_block == nullptr) {
		return OK;
	}
	if (vulkan_mode_) {
		// GPU 零拷贝：主线程只把音频入槽，同时把读取本帧视口纹理的 GPU 转换 callback 排到渲染线程（下一帧 RDG）。
		if (!vk_encoder_.active()) {
			return OK;
		}
		size_t slot_index = 0;
		{
			std::unique_lock<std::mutex> lock(mutex_);
			const auto wait_begin = std::chrono::steady_clock::now();
			cv_not_full_.wait(lock, [this]() { return failed_ || !active_ || finishing_ || !free_slots_.empty(); });
			const auto wait_end = std::chrono::steady_clock::now();
			main_wait_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(wait_end - wait_begin).count();
			if (failed_ || !active_ || finishing_) {
				return OK;
			}
			slot_index = free_slots_.front();
			free_slots_.pop_front();
		}
		FramePacket &packet = frame_pool_[slot_index];
		packet.video_size = 0;
		packet.source_bytes = PackedByteArray();
		packet.direct_ptr = nullptr;
		packet.direct_bytes = 0;
		packet.direct_stride = 0;
		packet.direct_abgr = false;
		const auto audio_begin = std::chrono::steady_clock::now();
		for (size_t i = 0; i < audio_ints_per_frame_; ++i) {
			packet.audio[i] = static_cast<int16_t>(p_audio_frame_block[i] >> 16);
		}
		const auto audio_end = std::chrono::steady_clock::now();
		main_audio_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(audio_end - audio_begin).count();
		{
			std::unique_lock<std::mutex> lock(mutex_);
			const auto wait_begin = std::chrono::steady_clock::now();
			cv_not_full_.wait(lock, [this]() { return failed_ || !active_ || finishing_ || queue_.size() < kMaxQueuedFrames; });
			const auto wait_end = std::chrono::steady_clock::now();
			main_wait_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(wait_end - wait_begin).count();
			if (failed_ || !active_ || finishing_) {
				free_slots_.push_back(slot_index);
				return OK;
			}
			if (queue_.size() + 1 > max_queue_) {
				max_queue_ = queue_.size() + 1;
			}
			queue_.push_back(slot_index);
			enqueued_frames_++;
		}
		RenderingServer::get_singleton()->call_on_render_thread(callable_mp(this, &GDFFmpegMovieWriter::_vk_frame_on_render_thread));
		cv_not_empty_.notify_one();
		return OK;
	}
	if (p_frame_image.is_null() || p_frame_image->is_empty()) {
		return OK;
	}

	Ref<Image> image = p_frame_image;
	Image::Format source_format = image->get_format();
	if (source_format != Image::FORMAT_RGB8 && source_format != Image::FORMAT_RGBA8) {
		// 少见的 HDR/半浮点格式：复制后转换，不修改基类持有的图像。
		Ref<Image> converted = image->duplicate();
		converted->convert(Image::FORMAT_RGB8);
		image = converted;
		source_format = image->get_format();
		if (source_format != Image::FORMAT_RGB8) {
			UtilityFunctions::push_warning("[GDFFmpegMovie] unsupported frame image format, skipping frame");
			return OK;
		}
	}
	int src_w = image->get_width();
	int src_h = image->get_height();
	if (src_w <= 0 || src_h <= 0) {
		return OK;
	}
	if (!format_logged_) {
		format_logged_ = true;
		last_source_width_ = src_w;
		last_source_height_ = src_h;
		UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] first frame format=" + std::to_string(int(image->get_format())) + " size=" + std::to_string(src_w) + "x" + std::to_string(src_h)).c_str()));
	} else if (src_w != last_source_width_ || src_h != last_source_height_) {
		last_source_width_ = src_w;
		last_source_height_ = src_h;
		UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] viewport size changed to " + std::to_string(src_w) + "x" + std::to_string(src_h) + " (normalizing frames to " + std::to_string(movie_width_) + "x" + std::to_string(movie_height_) + ")").c_str()));
	}

	const auto copy_begin = std::chrono::steady_clock::now();
	const size_t bpp = source_format == Image::FORMAT_RGBA8 ? 4 : 3;
	// 零拷贝读取：godot-cpp 4.8 未绑定 Image::ptr()，但 Image::get_data 返回的是
	// Godot 内部像素数据的引用拷贝，PackedByteArray::ptr() 可直接取得源像素地址，
	// 省掉每帧 8.29MB 的内存复制。
	const auto data_begin = std::chrono::steady_clock::now();
	PackedByteArray bytes = image->get_data();
	const auto data_end = std::chrono::steady_clock::now();
	main_data_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(data_end - data_begin).count();
	const size_t byte_count = static_cast<size_t>(bytes.size());
	if (byte_count != static_cast<size_t>(src_w) * static_cast<size_t>(src_h) * bpp) {
		UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] frame byte size mismatch: got " + std::to_string(byte_count) + ", expected " + std::to_string(static_cast<size_t>(src_w) * static_cast<size_t>(src_h) * bpp)).c_str()));
		return OK;
	}
	const uint8_t *src = bytes.ptr();

	// 先从定长槽位池取出空闲槽位；转换耗时较长，放在锁外完成，之后再加锁等队列空位并入队，
	// 这样主线程转换与写线程 NVENC 编码/管道写入可以并行重叠。
	size_t slot_index = 0;
	{
		std::unique_lock<std::mutex> lock(mutex_);
		const auto wait_begin = std::chrono::steady_clock::now();
		cv_not_full_.wait(lock, [this]() { return failed_ || !active_ || finishing_ || !free_slots_.empty(); });
		const auto wait_end = std::chrono::steady_clock::now();
		main_wait_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(wait_end - wait_begin).count();
		if (failed_ || !active_ || finishing_) {
			return OK;
		}
		slot_index = free_slots_.front();
		free_slots_.pop_front();
	}
	FramePacket &packet = frame_pool_[slot_index];
	uint8_t *out = packet.rgba.data();
	packet.video_size = 0;
	// 释放上一帧遗留的源引用（若为直供帧），并清除直供标记
	packet.source_bytes = PackedByteArray();
	packet.direct_ptr = nullptr;
	packet.direct_bytes = 0;
	packet.direct_stride = 0;
	packet.direct_abgr = false;
	const auto conv_begin = std::chrono::steady_clock::now();

	// 按电影宽高比居中裁剪（与 MovieWriter 基类规则一致）。
	int crop_w = src_w, crop_h = src_h, crop_x = 0, crop_y = 0;
	const float src_aspect = float(src_w) / float(src_h);
	const float dst_aspect = float(movie_width_) / float(movie_height_);
	if (src_aspect > dst_aspect) {
		crop_w = int(src_h * dst_aspect);
		crop_x = (src_w - crop_w) / 2;
	} else if (src_aspect < dst_aspect) {
		crop_h = int(src_w / dst_aspect);
		crop_y = (src_h - crop_h) / 2;
	}
	crop_w = std::min(crop_w, src_w - crop_x);
	crop_h = std::min(crop_h, src_h - crop_y);

	const bool direct_rgba = source_format == Image::FORMAT_RGBA8;
	const size_t rgb_size = static_cast<size_t>(movie_width_) * static_cast<size_t>(movie_height_) * 3;

	// 统一转换入口：RGBA8 源走 SIMD（SSE2/AVX2）直接输出目标布局；
	// SDK 模式直接输出 P010/NV12 半平面，其它模式输出平面 YUV。
	auto convert_rgba = [&](const uint8_t *s, int sw, int cx, int cy, int w, int h, uint8_t *d) {
		if (use_yuv444_) {
			if (direct_rgba) {
				rgba8_region_to_yuv444p(s, sw, cx, cy, w, h, d);
			} else {
				rgb24_region_to_yuv444p(s, sw, cx, cy, w, h, d);
			}
		} else if (sdk_mode_) {
			if (direct_rgba) {
				if (sdk_hevc_) {
					gdff_yuv::rgba_to_p010(s, sw, cx, cy, w, h, d);
				} else {
					gdff_yuv::rgba_to_nv12(s, sw, cx, cy, w, h, d);
				}
			} else {
				if (sdk_hevc_) {
					gdff_yuv::rgb24_to_p010(s, sw, cx, cy, w, h, d);
				} else {
					gdff_yuv::rgb24_to_nv12(s, sw, cx, cy, w, h, d);
				}
			}
		} else if (use_hevc10_) {
			if (direct_rgba) {
				gdff_yuv::rgba_to_yuv420p10le(s, sw, cx, cy, w, h, d);
			} else {
				gdff_yuv::rgb24_to_yuv420p10le(s, sw, cx, cy, w, h, d);
			}
		} else if (use_yuv_) {
			if (direct_rgba) {
				gdff_yuv::rgba_to_yuv420p(s, sw, cx, cy, w, h, d);
			} else {
				gdff_yuv::rgb24_to_yuv420p(s, sw, cx, cy, w, h, d);
			}
		}
	};
	std::vector<uint8_t> &rgb_tmp = packet.scratch;
	auto ensure_rgb_tmp = [&]() -> uint8_t * {
		if (rgb_tmp.size() < rgb_size) {
			rgb_tmp.resize(rgb_size);
		}
		return rgb_tmp.data();
	};

	if (crop_w == movie_width_ && crop_h == movie_height_) {
		if (use_yuv_) {
			if (sdk_mode_ && sdk_abgr_active_ && direct_rgba) {
				// 零拷贝直供：不转换，把源 PackedByteArray 的引用（线程安全的引用计数共享）
				// 传给写线程，由 NVENC 的 ABGR 输入格式在编码器内部做 RGB→YUV。
				packet.source_bytes = bytes;
				packet.direct_ptr = const_cast<uint8_t *>(src + static_cast<size_t>(crop_y) * static_cast<size_t>(src_w) * 4 + static_cast<size_t>(crop_x) * 4);
				packet.direct_bytes = static_cast<size_t>(src_w) * static_cast<size_t>(src_h) * 4;
				packet.direct_stride = static_cast<size_t>(src_w) * 4;
				packet.direct_abgr = true;
				packet.video_size = 0;
			} else {
				convert_rgba(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
				packet.video_size = _video_buffer_bytes();
			}
		} else if (source_format == Image::FORMAT_RGB8) {
			const size_t row_bytes = static_cast<size_t>(movie_width_) * 3;
			const size_t src_stride = static_cast<size_t>(src_w) * 3;
			for (int y = 0; y < movie_height_; ++y) {
				const uint8_t *s = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 3;
				std::memcpy(out + static_cast<size_t>(y) * row_bytes, s, row_bytes);
			}
			packet.video_size = rgb_size;
		} else {
			const size_t src_stride = static_cast<size_t>(src_w) * 4;
			for (int y = 0; y < movie_height_; ++y) {
				const uint8_t *s = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
				uint8_t *d = out + static_cast<size_t>(y) * movie_width_ * 3;
				for (int x = 0; x < movie_width_; ++x) {
					d[x * 3 + 0] = s[x * 4 + 0];
					d[x * 3 + 1] = s[x * 4 + 1];
					d[x * 3 + 2] = s[x * 4 + 2];
				}
			}
			packet.video_size = rgb_size;
		}
	} else if (crop_w == movie_width_ * 2 && crop_h == movie_height_ * 2) {
		// 精确 2×2 均值缩小（如 1920×1080 → 960×540），保证 FFmpeg 输入尺寸固定。
		uint8_t *box_out = out;
		if (use_yuv_) {
			box_out = ensure_rgb_tmp();
		}
		if (source_format == Image::FORMAT_RGBA8) {
			const size_t src_stride = static_cast<size_t>(src_w) * 4;
			const size_t dst_stride = static_cast<size_t>(movie_width_) * 3;
			for (int y = 0; y < movie_height_; ++y) {
				const uint8_t *r0 = src + static_cast<size_t>(crop_y + y * 2) * src_stride + static_cast<size_t>(crop_x) * 4;
				const uint8_t *r1 = r0 + src_stride;
				uint8_t *d = box_out + static_cast<size_t>(y) * dst_stride;
				for (int x = 0; x < movie_width_; ++x) {
					const uint8_t *a = r0 + static_cast<size_t>(x) * 8;
					const uint8_t *b = r1 + static_cast<size_t>(x) * 8;
					const uint16_t r = uint16_t(a[0]) + a[4] + b[0] + b[4] + 2;
					const uint16_t g = uint16_t(a[1]) + a[5] + b[1] + b[5] + 2;
					const uint16_t bl = uint16_t(a[2]) + a[6] + b[2] + b[6] + 2;
					d[x * 3 + 0] = uint8_t(r >> 2);
					d[x * 3 + 1] = uint8_t(g >> 2);
					d[x * 3 + 2] = uint8_t(bl >> 2);
				}
			}
		} else {
			const size_t src_stride = static_cast<size_t>(src_w) * 3;
			const size_t dst_stride = static_cast<size_t>(movie_width_) * 3;
			for (int y = 0; y < movie_height_; ++y) {
				const uint8_t *r0 = src + static_cast<size_t>(crop_y + y * 2) * src_stride + static_cast<size_t>(crop_x) * 3;
				const uint8_t *r1 = r0 + src_stride;
				uint8_t *d = box_out + static_cast<size_t>(y) * dst_stride;
				for (int x = 0; x < movie_width_; ++x) {
					const uint8_t *a = r0 + static_cast<size_t>(x) * 6;
					const uint8_t *b = r1 + static_cast<size_t>(x) * 6;
					const uint16_t r = uint16_t(a[0]) + a[3] + b[0] + b[3] + 2;
					const uint16_t g = uint16_t(a[1]) + a[4] + b[1] + b[4] + 2;
					const uint16_t bl = uint16_t(a[2]) + a[5] + b[2] + b[5] + 2;
					d[x * 3 + 0] = uint8_t(r >> 2);
					d[x * 3 + 1] = uint8_t(g >> 2);
					d[x * 3 + 2] = uint8_t(bl >> 2);
				}
			}
		}
		if (use_yuv_) {
			convert_rgba(box_out, movie_width_, 0, 0, movie_width_, movie_height_, out);
			packet.video_size = _video_buffer_bytes();
		} else {
			packet.video_size = rgb_size;
		}
	} else {
		// 其他尺寸/比例：在裁剪区域内做双线性缩放（避免调用引擎 O0 的 Image::resize）。
		const size_t src_stride = static_cast<size_t>(src_w) * bpp;
		const uint8_t *base = src + static_cast<size_t>(crop_y) * src_stride + static_cast<size_t>(crop_x) * bpp;
		std::vector<int> x0(movie_width_), x1(movie_width_);
		std::vector<float> wx(movie_width_);
		const float sx_scale = float(crop_w) / float(movie_width_);
		for (int x = 0; x < movie_width_; ++x) {
			float fx = (float(x) + 0.5f) * sx_scale - 0.5f;
			int ix = int(std::floor(fx));
			float w = fx - float(ix);
			if (ix < 0) {
				ix = 0;
				w = 0.0f;
			}
			int ix1 = ix + 1;
			if (ix >= crop_w) {
				ix = crop_w - 1;
				w = 0.0f;
				ix1 = ix;
			} else if (ix1 >= crop_w) {
				ix1 = crop_w - 1;
			}
			x0[x] = ix;
			x1[x] = ix1;
			wx[x] = w;
		}
		const float sy_scale = float(crop_h) / float(movie_height_);
		const size_t dst_stride = static_cast<size_t>(movie_width_) * 3;
		uint8_t *resample_out = out;
		if (use_yuv_) {
			resample_out = ensure_rgb_tmp();
		}
		for (int y = 0; y < movie_height_; ++y) {
			float fy = (float(y) + 0.5f) * sy_scale - 0.5f;
			int iy = int(std::floor(fy));
			float wy = fy - float(iy);
			if (iy < 0) {
				iy = 0;
				wy = 0.0f;
			}
			int iy1 = iy + 1;
			if (iy >= crop_h) {
				iy = crop_h - 1;
				wy = 0.0f;
				iy1 = iy;
			} else if (iy1 >= crop_h) {
				iy1 = crop_h - 1;
			}
			const uint8_t *row0 = base + static_cast<size_t>(iy) * src_stride;
			const uint8_t *row1 = base + static_cast<size_t>(iy1) * src_stride;
			uint8_t *d = resample_out + static_cast<size_t>(y) * dst_stride;
			for (int x = 0; x < movie_width_; ++x) {
				const uint8_t *p00 = row0 + static_cast<size_t>(x0[x]) * bpp;
				const uint8_t *p01 = row0 + static_cast<size_t>(x1[x]) * bpp;
				const uint8_t *p10 = row1 + static_cast<size_t>(x0[x]) * bpp;
				const uint8_t *p11 = row1 + static_cast<size_t>(x1[x]) * bpp;
				const float wxl = wx[x];
				const float wxr = 1.0f - wxl;
				for (int c = 0; c < 3; ++c) {
					const float top = float(p00[c]) * wxr + float(p01[c]) * wxl;
					const float bot = float(p10[c]) * wxr + float(p11[c]) * wxl;
					d[x * 3 + c] = static_cast<uint8_t>(top * (1.0f - wy) + bot * wy + 0.5f);
				}
			}
		}
		if (use_yuv_) {
			convert_rgba(resample_out, movie_width_, 0, 0, movie_width_, movie_height_, out);
			packet.video_size = _video_buffer_bytes();
		} else {
			packet.video_size = rgb_size;
		}
	}
	const auto conv_end = std::chrono::steady_clock::now();
	main_conv_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(conv_end - conv_begin).count();
	for (size_t i = 0; i < audio_ints_per_frame_; ++i) {
		packet.audio[i] = static_cast<int16_t>(p_audio_frame_block[i] >> 16);
	}
	const auto audio_end = std::chrono::steady_clock::now();
	main_audio_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(audio_end - conv_end).count();

	const auto copy_end = std::chrono::steady_clock::now();
	main_copy_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(copy_end - copy_begin).count();
	{
		std::unique_lock<std::mutex> lock(mutex_);
		const auto wait_begin = std::chrono::steady_clock::now();
		cv_not_full_.wait(lock, [this]() { return failed_ || !active_ || finishing_ || queue_.size() < kMaxQueuedFrames; });
		const auto wait_end = std::chrono::steady_clock::now();
		main_wait_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(wait_end - wait_begin).count();
		if (failed_ || !active_ || finishing_) {
			free_slots_.push_back(slot_index);
			return OK;
		}
		if (queue_.size() + 1 > max_queue_) {
			max_queue_ = queue_.size() + 1;
		}
		queue_.push_back(slot_index);
		enqueued_frames_++;
	}
	cv_not_empty_.notify_one();
	return OK;
#endif
}

void GDFFmpegMovieWriter::_write_end() {
#if !GDFF_POSIX
	return;
#else
	{
		std::lock_guard<std::mutex> lock(mutex_);
		if (!active_ && !writer_thread_.joinable()) {
			return;
		}
		finishing_ = true;
		active_ = false;
	}
	cv_not_empty_.notify_all();
	cv_not_full_.notify_all();
	if (vulkan_mode_) {
		// 让渲染线程把尚未在回调中执行的 GPU 转换帧提交/记录完（写入路径），
		// 使最后几帧的 timeline semaphore signal 生效，再由写线程 flush。
		RenderingServer *rs = RenderingServer::get_singleton();
		if (rs != nullptr) {
			rs->force_sync();
			if (vk_encoder_.pending_callbacks() > 0) {
				rs->force_draw(false, 0.0);
				rs->force_sync();
			}
		}
		vk_encoder_.finish_frames();
	}
	if (writer_thread_.joinable()) {
		writer_thread_.join();
	}
	if (vulkan_mode_ && vk_encoder_.active()) {
		RenderingServer *rs = RenderingServer::get_singleton();
		if (rs != nullptr) {
			{
				std::lock_guard<std::mutex> lock(vk_init_mutex_);
				vk_cleanup_done_ = false;
			}
			rs->call_on_render_thread(callable_mp(this, &GDFFmpegMovieWriter::_vk_cleanup_render_thread));
			{
				std::unique_lock<std::mutex> lock(vk_init_mutex_);
				vk_init_cv_.wait(lock, [this]() { return vk_cleanup_done_; });
			}
		}
	}
	if (sdk_encoder_ != nullptr) {
		delete sdk_encoder_;
		sdk_encoder_ = nullptr;
	}
	sdk_initialized_ = false;

	const auto end_time = std::chrono::steady_clock::now();
	const double elapsed = std::chrono::duration<double>(end_time - begin_time_).count();
	const uint64_t frames = written_frames_;
	const double throughput = elapsed > 0.0 ? double(frames) / elapsed : 0.0;
	const double movie_seconds = fps_ > 0 ? double(frames) / double(fps_) : 0.0;
	const double realtime_pct = elapsed > 0.0 ? (movie_seconds / elapsed) * 100.0 : 0.0;

	std::string status;
	if (failed_) {
		status = " | FAILED: " + fail_reason_ + (sdk_mode_ ? "" : " (ffmpeg exit " + std::to_string(child_exit_status_) + ")");
	} else if (sdk_mode_) {
		status = " | libavformat mux ok";
	} else if (vulkan_mode_) {
		status = " | libavformat mux ok (vulkan video)";
	} else if (child_exit_status_ == 0) {
		status = " | ffmpeg exit 0";
	} else if (frames == 0 && child_exit_status_ == -1) {
		status = " | no frames written";
	} else {
		status = " | ERROR: ffmpeg exit " + std::to_string(child_exit_status_);
	}
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] timing: main_copy=" + std::to_string(main_copy_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, main_queue_wait=" + std::to_string(main_wait_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, max_queue=" + std::to_string(max_queue_) + ", worker_pipe_write=" + std::to_string(worker_write_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame" + (sdk_mux_usec_ > 0 ? ", mux=" + std::to_string(sdk_mux_usec_ / 1000.0) + " ms" : "")
				+ ", data=" + std::to_string(main_data_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, conv=" + std::to_string(main_conv_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, audio=" + std::to_string(main_audio_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame"
				+ ((sdk_mode_ || vulkan_mode_) ? ", encode=" + std::to_string(sdk_encode_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, feed_v=" + std::to_string(sdk_feed_video_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, feed_a=" + std::to_string(sdk_feed_audio_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame" : "")).c_str()));
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] finished: " + std::to_string(frames) + " frames, " + std::to_string(written_bytes_) + " bytes, " +
			std::to_string(elapsed) + " s wall (" + std::to_string(throughput) + " fps, " + std::to_string(realtime_pct) + "% of realtime)" +
			" -> " + output_path_ + status).c_str()));
#endif
}

#if GDFF_POSIX
void GDFFmpegMovieWriter::_writer_loop() {
	if (sdk_mode_ && sdk_encoder_ != nullptr) {
		if (!sdk_encoder_->BindThread()) {
			std::lock_guard<std::mutex> lock(mutex_);
			_fail_locked("failed to bind CUDA context to writer thread");
		}
	}
	// Vulkan Video 模式：写线程把 FFmpeg hevc_vulkan 产生的 Annex-B 包和每帧音频
	// 喂给内嵌的 SdkStreamMuxer；视频包可能滞后 1-2 帧（async 编码），音频按帧独立喂入。
	auto vk_feed_packets = [&](std::deque<AVPacket *> &p_pkts, std::string &r_err, bool &r_ok) {
		r_ok = true;
		for (AVPacket *pkt : p_pkts) {
			if (pkt == nullptr) {
				continue;
			}
			if (r_ok && !sdk_muxer_opened_) {
				const auto mux_begin = std::chrono::steady_clock::now();
				if (!sdk_muxer_.Open(output_path_, true, movie_width_, movie_height_, fps_, mp4_container_, r_err)) {
					r_ok = false;
				} else {
					sdk_muxer_opened_ = true;
					const auto mux_end = std::chrono::steady_clock::now();
					sdk_mux_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(mux_end - mux_begin).count();
				}
			}
			const auto fv_begin = std::chrono::steady_clock::now();
			if (r_ok && pkt->size > 0 && !sdk_muxer_.FeedVideo(pkt->data, size_t(pkt->size), r_err)) {
				r_ok = false;
			} else if (r_ok) {
				written_bytes_ += size_t(pkt->size);
			}
			const auto fv_end = std::chrono::steady_clock::now();
			sdk_feed_video_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(fv_end - fv_begin).count();
			av_packet_free(&pkt);
		}
		p_pkts.clear();
	};
	for (;;) {
		size_t slot_index = 0;
		bool have_packet = false;
		{
			std::unique_lock<std::mutex> lock(mutex_);
			cv_not_empty_.wait(lock, [this]() { return !queue_.empty() || finishing_ || failed_; });
			if (failed_) {
				break;
			}
			if (queue_.empty()) {
				if (finishing_) {
					break;
				}
				continue;
			}
			slot_index = queue_.front();
			queue_.pop_front();
			have_packet = true;
		}
		if (!have_packet) {
			continue;
		}
		FramePacket &packet = frame_pool_[slot_index];

		const auto write_begin = std::chrono::steady_clock::now();
		bool ok = true;
		std::string err;
		if (vulkan_mode_) {
			AVFrame *fr = vk_encoder_.take_frame();
			if (fr == nullptr) {
				// 没有更多的 Vulkan 帧（submit 失败或结束）：跳过该槽位，仅保留失败/结束状态。
				std::lock_guard<std::mutex> lock(mutex_);
				free_slots_.push_back(slot_index);
				if (!failed_ && !finishing_) {
					_fail_locked("Vulkan Video frame queue ended unexpectedly");
				}
				break;
			}
			std::deque<AVPacket *> pkts;
			const auto enc_begin = std::chrono::steady_clock::now();
			if (!vk_encoder_.encode_frame(fr, pkts, err)) {
				ok = false;
			}
			const auto enc_end = std::chrono::steady_clock::now();
			sdk_encode_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(enc_end - enc_begin).count();
			av_frame_free(&fr);
			if (ok) {
				vk_feed_packets(pkts, err, ok);
			}
			if (ok) {
				const auto fa_begin = std::chrono::steady_clock::now();
				if (!sdk_muxer_opened_) {
					// 视频包尚未到达（async 延迟），先把音频暂存？SdkStreamMuxer 需先 Open；
					// 因此这里要求至少已打开封装器；如果还没有视频包，说明首帧还没输出，用 Open 延迟到视频包出现（见下：先缓存音频到 pending_audio_for_mux_）。
					// 简化：若封装器未开，把本帧音频累积到 sdk_muxer_ 的延迟音频缓冲无法直接访问；
					// 改为在首次打开封装器前不喂音频，而把音频帧数据保存在本槽位不归还，等封装器打开后补喂。
					// 实际实现：把音频累积到一个待喂队列。
					pending_vulkan_audio_.push_back(packet.audio);
				} else if (!sdk_muxer_.FeedAudio(packet.audio.data(), packet.audio.size() / kAudioChannels, err)) {
					ok = false;
				}
				const auto fa_end = std::chrono::steady_clock::now();
				sdk_feed_audio_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(fa_end - fa_begin).count();
			}
			if (ok) {
				// 若积压了音频（封装器刚打开），先喂完积压。
				if (sdk_muxer_opened_ && !pending_vulkan_audio_.empty()) {
					for (auto &a : pending_vulkan_audio_) {
						if (!sdk_muxer_.FeedAudio(a.data(), a.size() / kAudioChannels, err)) {
							ok = false;
							break;
						}
					}
					pending_vulkan_audio_.clear();
				}
				const auto write_end = std::chrono::steady_clock::now();
				worker_write_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(write_end - write_begin).count();
				written_bytes_ += packet.audio.size() * sizeof(int16_t);
				written_frames_++;
				sdk_written_frames_++;
			}
		} else if (sdk_mode_) {
			if (!sdk_initialized_ || sdk_encoder_ == nullptr) {
				ok = false;
				err = "NVENC SDK encoder is not initialized";
			} else {
				// ABGR 直供：主线程未做转换，直接把源 RGBA8 引用按 stride 送进 NVENC；
				// 其余情况（P010/NV12 半平面或缩放后的中间 RGB24）照旧走 rgba 缓冲。
				const auto enc_begin = std::chrono::steady_clock::now();
				bool encoded_ok = false;
				if (packet.direct_abgr && sdk_abgr_active_ && packet.direct_ptr != nullptr) {
					encoded_ok = sdk_encoder_->Encode(packet.direct_ptr, packet.direct_bytes, encoded_packet_, packet.direct_stride);
				} else {
					const uint8_t *src_data = packet.rgba.data();
					const size_t src_bytes = packet.video_size > 0 ? packet.video_size : packet.rgba.size();
					encoded_ok = sdk_encoder_->Encode(src_data, src_bytes, encoded_packet_);
				}
				const auto enc_end = std::chrono::steady_clock::now();
				sdk_encode_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(enc_end - enc_begin).count();
				if (!encoded_ok) {
					ok = false;
					err = "NVENC SDK encode failed";
				} else {
					// 初始化封装器（首帧）：等待 NVENC 初始化完成后再打开输出文件。
					if (!sdk_muxer_opened_) {
						const auto mux_begin = std::chrono::steady_clock::now();
						if (!sdk_muxer_.Open(output_path_, sdk_hevc_, movie_width_, movie_height_, fps_, mp4_container_, err)) {
							ok = false;
						} else {
							sdk_muxer_opened_ = true;
							const auto mux_end = std::chrono::steady_clock::now();
							sdk_mux_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(mux_end - mux_begin).count();
						}
					}
					const auto fv_begin = std::chrono::steady_clock::now();
					if (ok && !encoded_packet_.empty() && !sdk_muxer_.FeedVideo(encoded_packet_.data(), encoded_packet_.size(), err)) {
						ok = false;
					}
					const auto fv_end = std::chrono::steady_clock::now();
					sdk_feed_video_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(fv_end - fv_begin).count();
					// FeedAudio 的样本帧数按立体声帧计（每帧 kAudioChannels 个 int16）。
					const auto fa_begin = std::chrono::steady_clock::now();
					if (ok && !sdk_muxer_.FeedAudio(packet.audio.data(), packet.audio.size() / kAudioChannels, err)) {
						ok = false;
					}
					const auto fa_end = std::chrono::steady_clock::now();
					sdk_feed_audio_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(fa_end - fa_begin).count();
				}
			}
			if (ok) {
				const auto write_end = std::chrono::steady_clock::now();
				worker_write_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(write_end - write_begin).count();
				written_bytes_ += encoded_packet_.size() + packet.audio.size() * sizeof(int16_t);
				written_frames_++;
				sdk_written_frames_++;
			}
		} else {
			if (!write_all(video_write_fd_, packet.rgba.data(), packet.video_size)) {
				ok = false;
				err = std::string("video pipe write failed: ") + std::strerror(errno);
			} else if (!write_all(audio_write_fd_, packet.audio.data(), packet.audio.size() * sizeof(int16_t))) {
				ok = false;
				err = std::string("audio pipe write failed: ") + std::strerror(errno);
			}
			if (ok) {
				const auto write_end = std::chrono::steady_clock::now();
				worker_write_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(write_end - write_begin).count();
				written_bytes_ += packet.video_size + packet.audio.size() * sizeof(int16_t);
				written_frames_++;
			}
		}
		{
			std::lock_guard<std::mutex> lock(mutex_);
			if (ok) {
				free_slots_.push_back(slot_index);
			} else {
				free_slots_.push_back(slot_index);
				_fail_locked(err);
				break;
			}
		}
		cv_not_full_.notify_one();
	}

	if (vulkan_mode_) {
		// Vulkan Video：flush 编码器，取回剩余码流包。
		if (!failed_ && vk_encoder_.active()) {
			std::string err;
			bool ok = true;
			std::deque<AVPacket *> pkts;
			if (!vk_encoder_.flush(pkts, err)) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked("Vulkan Video flush failed: " + err);
			} else {
				vk_feed_packets(pkts, err, ok);
				if (!ok) {
					std::lock_guard<std::mutex> lock(mutex_);
					_fail_locked("vulkan video mux failed: " + err);
				}
			}
		}
		// 若之前因视频包延迟积压了音频，封装器已打开后补喂。
		if (sdk_muxer_opened_ && !pending_vulkan_audio_.empty()) {
			std::string err;
			bool ok = true;
			for (auto &a : pending_vulkan_audio_) {
				if (!sdk_muxer_.FeedAudio(a.data(), a.size() / kAudioChannels, err)) {
					ok = false;
					break;
				}
			}
			pending_vulkan_audio_.clear();
			if (!ok) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked("vulkan video pending audio mux failed: " + err);
			}
		}
	}
	if (sdk_mode_ && sdk_initialized_ && sdk_encoder_ != nullptr && !failed_) {
		std::vector<uint8_t> tail;
		std::string err;
		if (!sdk_encoder_->Finish(tail)) {
			std::lock_guard<std::mutex> lock(mutex_);
			_fail_locked("NVENC SDK finish failed");
		} else {
			if (!tail.empty()) {
				if (!sdk_muxer_opened_) {
					// 极少见：所有帧都只有音频没有输出视频包；仍需要有用视频头才能合法封装。
					if (!sdk_muxer_.Open(output_path_, sdk_hevc_, movie_width_, movie_height_, fps_, mp4_container_, err)) {
						std::lock_guard<std::mutex> lock(mutex_);
						_fail_locked("muxer open failed: " + err);
					} else {
						sdk_muxer_opened_ = true;
					}
				}
				if (sdk_muxer_opened_ && !sdk_muxer_.FeedVideo(tail.data(), tail.size(), err)) {
					std::lock_guard<std::mutex> lock(mutex_);
					_fail_locked("mux video tail failed: " + err);
				} else {
					written_bytes_ += tail.size();
				}
			}
		}
	}
	if ((sdk_mode_ || vulkan_mode_) && sdk_muxer_opened_) {
		if (failed_) {
			// 录制中途失败：关闭封装器避免泄漏（输出文件不完整）。
			sdk_muxer_.Close();
			sdk_muxer_opened_ = false;
		} else {
			std::string err;
			const auto fin_begin = std::chrono::steady_clock::now();
			if (!sdk_muxer_.Finish(err)) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked("mux finish failed: " + err);
			}
			const auto fin_end = std::chrono::steady_clock::now();
			sdk_mux_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(fin_end - fin_begin).count();
			sdk_muxer_opened_ = false;
		}
	}
	if (sdk_encoder_ != nullptr) {
		delete sdk_encoder_;
		sdk_encoder_ = nullptr;
	}
	sdk_initialized_ = false;

	{
		std::lock_guard<std::mutex> lock(mutex_);
		queue_.clear();
		free_slots_.clear();
		for (size_t i = 0; i < frame_pool_.size(); ++i) {
			free_slots_.push_back(i);
		}
	}
	if (video_write_fd_ >= 0) {
		::close(video_write_fd_);
		video_write_fd_ = -1;
	}
	if (audio_write_fd_ >= 0) {
		::close(audio_write_fd_);
		audio_write_fd_ = -1;
	}
	if (child_pid_ > 0) {
		int status = 0;
		while (::waitpid(child_pid_, &status, 0) < 0 && errno == EINTR) {
		}
		child_exit_status_ = WIFEXITED(status) ? WEXITSTATUS(status) : -1;
		child_pid_ = -1;
	}
	{
		std::lock_guard<std::mutex> lock(mutex_);
		cv_not_full_.notify_all();
		cv_not_empty_.notify_all();
	}
}
#endif

static GDFFmpegMovieWriter *g_ffmpeg_movie_writer = nullptr;

// 运行时把 gd_movie_writer/* 注册为带编辑器提示的项目设置（不需要改动引擎）。
// ProjectSettings.add_property_info 要求设置已存在，因此先用 set_setting 建立条目，
// 再用 set_initial_value 记录默认值（值未改动的默认项不会被写进 project.godot）。
// 只做“填充空缺”，不覆盖用户已有的 project.godot 值。
static void _gdff_register_project_setting(ProjectSettings *ps, const String &p_name, const Variant &p_default, Variant::Type p_type, PropertyHint p_hint, const String &p_hint_string) {
	if (!ps->has_setting(p_name)) {
		ps->set_setting(p_name, p_default);
		ps->set_initial_value(p_name, p_default);
	}
	Dictionary info;
	info["name"] = p_name;
	info["type"] = int(p_type);
	info["hint"] = int(p_hint);
	info["hint_string"] = p_hint_string;
	ps->add_property_info(info);
}

static void _gdff_register_project_settings() {
	ProjectSettings *ps = ProjectSettings::get_singleton();
	if (ps == nullptr) {
		return;
	}
	// encoder 使用字符串枚举下拉：auto 会根据可用性优先 Vulkan Video（零拷贝）再 NVENC SDK。
	_gdff_register_project_setting(ps, "gd_movie_writer/encoder", String("auto"), Variant::STRING, PROPERTY_HINT_ENUM, "auto,vulkan_video,hevc_nvenc,h264_nvenc,hevc_qsv,libx264,libx265");
	_gdff_register_project_setting(ps, "gd_movie_writer/chroma", String("auto"), Variant::STRING, PROPERTY_HINT_ENUM, "auto,420,444");
	_gdff_register_project_setting(ps, "gd_movie_writer/preset", String("p6"), Variant::STRING, PROPERTY_HINT_ENUM, "p1,p2,p3,p4,p5,p6,p7");
	_gdff_register_project_setting(ps, "gd_movie_writer/aq", true, Variant::BOOL, PROPERTY_HINT_NONE, "");
	_gdff_register_project_setting(ps, "gd_movie_writer/max_bitrate_kbps", 12000, Variant::INT, PROPERTY_HINT_RANGE, "500,100000,1");
	_gdff_register_project_setting(ps, "gd_movie_writer/ffmpeg_path", String("ffmpeg"), Variant::STRING, PROPERTY_HINT_NONE, "");
	// Vulkan Video 专用的 qualityLevel [0..6]；-1 表示跟随 editor/movie_writer/video_quality 自动映射。
	_gdff_register_project_setting(ps, "gd_movie_writer/vulkan_quality_level", -1, Variant::INT, PROPERTY_HINT_RANGE, "-1,6,1");
	// Vulkan Video / FFmpeg hevc_vulkan 编码队列异步深度（默认 2；越大吞吐越高、延迟越高、占用帧数越多）。
	_gdff_register_project_setting(ps, "gd_movie_writer/vulkan_async_depth", 2, Variant::INT, PROPERTY_HINT_RANGE, "1,8,1");
}

void initialize_gd_ffmpeg_movie_module(ModuleInitializationLevel p_level) {
	if (p_level != MODULE_INITIALIZATION_LEVEL_SCENE) {
		return;
	}
#if GDFF_POSIX
	::signal(SIGPIPE, SIG_IGN);
#endif
	GDREGISTER_CLASS(GDFFmpegMovieWriter);
	_gdff_register_project_settings();
	if (g_ffmpeg_movie_writer == nullptr) {
		g_ffmpeg_movie_writer = memnew(GDFFmpegMovieWriter);
		MovieWriter::add_writer(g_ffmpeg_movie_writer);
	}
}

void uninitialize_gd_ffmpeg_movie_module(ModuleInitializationLevel p_level) {
	if (p_level != MODULE_INITIALIZATION_LEVEL_SCENE) {
		return;
	}
	if (g_ffmpeg_movie_writer != nullptr) {
		memdelete(g_ffmpeg_movie_writer);
		g_ffmpeg_movie_writer = nullptr;
	}
}

extern "C" {

GDExtensionBool GDE_EXPORT gd_ffmpeg_movie_library_init(GDExtensionInterfaceGetProcAddress p_get_proc_address, GDExtensionClassLibraryPtr p_library, GDExtensionInitialization *r_initialization) {
	godot::GDExtensionBinding::InitObject init_obj(p_get_proc_address, p_library, r_initialization);
	init_obj.register_initializer(initialize_gd_ffmpeg_movie_module);
	init_obj.register_terminator(uninitialize_gd_ffmpeg_movie_module);
	init_obj.set_minimum_library_initialization_level(MODULE_INITIALIZATION_LEVEL_SCENE);
	return init_obj.init();
}

} // extern "C"
