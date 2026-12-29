// GDFFmpegMovie：Godot MovieWriter GDExtension，把视频帧和音频直接送入
// FFmpeg 子进程（NVENC / libx264）编码为 MKV/MP4，不阻塞主线程。
// 仅支持 Linux。

#include <godot_cpp/classes/audio_server.hpp>
#include <godot_cpp/classes/image.hpp>
#include <godot_cpp/classes/movie_writer.hpp>
#include <godot_cpp/classes/project_settings.hpp>
#include <godot_cpp/core/class_db.hpp>
#include <godot_cpp/godot.hpp>
#include <godot_cpp/variant/packed_byte_array.hpp>
#include <godot_cpp/variant/packed_string_array.hpp>
#include <godot_cpp/variant/string.hpp>
#include <godot_cpp/variant/utility_functions.hpp>
#include <godot_cpp/variant/vector2i.hpp>

#include "nvenc_sdk.h"

#include <algorithm>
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
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>
#define GDFF_POSIX 1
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
		std::vector<uint8_t> rgba;
		std::vector<int16_t> audio;
	};

#if GDFF_POSIX
	void _writer_loop();
	Error _start_ffmpeg(int p_input_width, int p_input_height);
	Error _start_sdk_temp_files();
	int _mux_sdk_temp_files();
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
	bool sdk_initialized_ = false;
	int max_bitrate_kbps_ = 8000;
	NvencSdkEncoder *sdk_encoder_ = nullptr;
	std::vector<uint8_t> sdk_semiplanar_;
	std::string sdk_video_tmp_;
	std::string sdk_audio_tmp_;
	uint64_t sdk_mux_usec_ = 0;

	// 仅主线程访问（写线程 join 后除外）。
	std::thread writer_thread_;
	pid_t child_pid_ = -1;
	int video_write_fd_ = -1;
	int audio_write_fd_ = -1;
	std::chrono::steady_clock::time_point begin_time_;

	// 主线程与写线程共享。
	std::mutex mutex_;
	std::condition_variable cv_not_empty_;
	std::condition_variable cv_not_full_;
	std::deque<FramePacket> queue_;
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
	sdk_initialized_ = false;
	sdk_mux_usec_ = 0;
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

	// 峰值码率上限（kbps）：真正决定复杂画面的文件大小和码流上限。
	// 默认 8000 kbps：提高复杂画面/暗部/文字清晰度（较 2600/3000 码率显著提升）；
	// 需要更小体积时可在项目设置中下调到 3000~6000。
	int max_bitrate_kbps = int(ps->get_setting("gd_movie_writer/max_bitrate_kbps", 8000));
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

	auto choose_auto_encoder = [&]() -> std::string {
		if (chroma == "444") {
			return probe_encoder(ffmpeg_path_, "h264_nvenc", "yuv444p", "high444p") ? "h264_nvenc" : "libx264";
		}
		// 默认优先直连 NVENC SDK 的 hevc_nvenc（HEVC Main10）：速度/画质/体积最优，
		// 且 SDK 直连已避开 FFmpeg hevc_nvenc 的初始化死锁。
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
	if (requested == "auto") {
		requested = choose_auto_encoder();
	}

	static const char *kKnownEncoders[] = { "h264_nvenc", "hevc_nvenc", "hevc_qsv", "libx264", "libx265" };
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
	if (sdk_candidate) {
		probe_ok = nvenc_sdk_is_available();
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
	const bool use_sdk = even_size && chroma != "444" && (encoder_name_ == "h264_nvenc" || encoder_name_ == "hevc_nvenc");
	if (use_sdk) {
		// h264_nvenc / hevc_nvenc 直接调用 NVENC SDK（参考 OBS obs-nvenc 的实现），
		// 绕开 FFmpeg 的 NVENC 封装；FFmpeg 子进程只负责 MP4/MKV 复用和 AAC 音频。
		sdk_mode_ = true;
		sdk_hevc_ = encoder_name_ == "hevc_nvenc";
		use_yuv_ = true;
		use_yuv444_ = false;
		use_hevc10_ = sdk_hevc_;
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

	const Error start_err = sdk_mode_ ? _start_sdk_temp_files() : _start_ffmpeg(movie_width_, movie_height_);
	if (start_err != OK) {
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = false;
		return start_err;
	}
	return OK;
#endif
}

#if GDFF_POSIX
Error GDFFmpegMovieWriter::_start_sdk_temp_files() {
	const std::string suffix = ".gdf_tmp_" + std::to_string(static_cast<long>(::getpid()));
	sdk_video_tmp_ = output_path_ + suffix + (sdk_hevc_ ? ".hevc" : ".h264");
	sdk_audio_tmp_ = output_path_ + suffix + ".pcm";
	video_write_fd_ = ::open(sdk_video_tmp_.c_str(), O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
	if (video_write_fd_ < 0) {
		UtilityFunctions::push_error(String::utf8(("[GDFFmpegMovie] failed to create temporary video file " + sdk_video_tmp_ + ": " + std::strerror(errno)).c_str()));
		return ERR_CANT_CREATE;
	}
	audio_write_fd_ = ::open(sdk_audio_tmp_.c_str(), O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
	if (audio_write_fd_ < 0) {
		UtilityFunctions::push_error(String::utf8(("[GDFFmpegMovie] failed to create temporary audio file " + sdk_audio_tmp_ + ": " + std::strerror(errno)).c_str()));
		::close(video_write_fd_);
		video_write_fd_ = -1;
		::unlink(sdk_video_tmp_.c_str());
		sdk_video_tmp_.clear();
		sdk_audio_tmp_.clear();
		return ERR_CANT_CREATE;
	}
	child_pid_ = -1;
	{
		std::lock_guard<std::mutex> lock(mutex_);
		active_ = true;
		finishing_ = false;
		failed_ = false;
		queue_.clear();
	}
	begin_time_ = std::chrono::steady_clock::now();
	writer_thread_ = std::thread(&GDFFmpegMovieWriter::_writer_loop, this);
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] recording " + std::to_string(movie_width_) + "x" + std::to_string(movie_height_) + " @ " + fps_str_ + " fps -> " + output_path_ + " | encoder=" + encoder_name_ + " mode=nvenc_sdk q=" + qstr_ + " pix_fmt=" + (sdk_hevc_ ? "p010le" : "nv12") + " maxrate=" + maxrate_str_ + " (mux at end)").c_str()));
	return OK;
}

int GDFFmpegMovieWriter::_mux_sdk_temp_files() {
	std::vector<std::string> args;
	args.push_back(ffmpeg_path_);
	args.push_back("-hide_banner");
	args.push_back("-loglevel");
	args.push_back("warning");
	args.push_back("-nostdin");
	args.push_back("-y");
	args.push_back("-f");
	args.push_back(sdk_hevc_ ? "hevc" : "h264");
	args.push_back("-framerate");
	args.push_back(fps_str_);
	args.push_back("-i");
	args.push_back(sdk_video_tmp_);
	args.push_back("-f");
	args.push_back("s16le");
	args.push_back("-ar");
	args.push_back(std::to_string(kAudioMixRate));
	args.push_back("-ac");
	args.push_back(std::to_string(kAudioChannels));
	args.push_back("-i");
	args.push_back(sdk_audio_tmp_);
	args.push_back("-map");
	args.push_back("0:v:0");
	args.push_back("-map");
	args.push_back("1:a:0");
	args.push_back("-c:v");
	args.push_back("copy");
	if (sdk_hevc_ && mp4_container_) {
		args.push_back("-tag:v");
		args.push_back("hvc1");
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

	std::vector<char *> argv;
	argv.reserve(args.size() + 1);
	for (std::string &a : args) {
		argv.push_back(const_cast<char *>(a.c_str()));
	}
	argv.push_back(nullptr);
	pid_t pid = ::fork();
	if (pid < 0) {
		UtilityFunctions::push_error("[GDFFmpegMovie] fork() for mux failed");
		return -1;
	}
	if (pid == 0) {
		for (int fd = 3; fd < 1024; ++fd) {
			::close(fd);
		}
		sigset_t empty;
		sigemptyset(&empty);
		::sigprocmask(SIG_SETMASK, &empty, nullptr);
		::signal(SIGPIPE, SIG_DFL);
		::execvp(ffmpeg_path_.c_str(), argv.data());
		::_exit(127);
	}
	int status = 0;
	while (::waitpid(pid, &status, 0) < 0 && errno == EINTR) {
	}
	return WIFEXITED(status) ? WEXITSTATUS(status) : -1;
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
	if (p_frame_image.is_null() || p_frame_image->is_empty() || p_audio_frame_block == nullptr) {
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
	PackedByteArray bytes = image->get_data();
	const size_t byte_count = static_cast<size_t>(bytes.size());
	if (byte_count != static_cast<size_t>(src_w) * static_cast<size_t>(src_h) * bpp) {
		UtilityFunctions::push_warning(String::utf8(("[GDFFmpegMovie] frame byte size mismatch: got " + std::to_string(byte_count) + ", expected " + std::to_string(static_cast<size_t>(src_w) * static_cast<size_t>(src_h) * bpp)).c_str()));
		return OK;
	}
	const uint8_t *src = bytes.ptr();
	const size_t rgb_size = static_cast<size_t>(movie_width_) * static_cast<size_t>(movie_height_) * 3;
	const size_t yuv_luma_chroma = static_cast<size_t>(movie_width_) * static_cast<size_t>(movie_height_) + 2 * static_cast<size_t>(movie_width_ / 2) * static_cast<size_t>(movie_height_ / 2);
	const size_t yuv_size = use_hevc10_ ? yuv_luma_chroma * 2 : yuv_luma_chroma;
	FramePacket packet;
	packet.rgba.resize(use_hevc10_ ? yuv_size : ((use_yuv_ && !use_yuv444_) ? yuv_size : rgb_size));
	uint8_t *out = packet.rgba.data();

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

	if (crop_w == movie_width_ && crop_h == movie_height_) {
		if (use_yuv_) {
			if (use_yuv444_) {
				if (source_format == Image::FORMAT_RGBA8) {
					rgba8_region_to_yuv444p(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
				} else {
					rgb24_region_to_yuv444p(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
				}
			} else if (use_hevc10_) {
				if (source_format == Image::FORMAT_RGBA8) {
					rgba8_region_to_yuv420p10le(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
				} else {
					rgb24_region_to_yuv420p10le(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
				}
			} else if (source_format == Image::FORMAT_RGBA8) {
				rgba8_region_to_yuv420p(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
			} else {
				rgb24_region_to_yuv420p(src, src_w, crop_x, crop_y, movie_width_, movie_height_, out);
			}
		} else if (source_format == Image::FORMAT_RGB8) {
			const size_t row_bytes = static_cast<size_t>(movie_width_) * 3;
			const size_t src_stride = static_cast<size_t>(src_w) * 3;
			for (int y = 0; y < movie_height_; ++y) {
				const uint8_t *s = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 3;
				std::memcpy(out + static_cast<size_t>(y) * row_bytes, s, row_bytes);
			}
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
		}
	} else if (crop_w == movie_width_ * 2 && crop_h == movie_height_ * 2) {
		// 精确 2×2 均值缩小（如 1920×1080 → 960×540），保证 FFmpeg 输入尺寸固定。
		std::vector<uint8_t> rgb_tmp;
		uint8_t *box_out = out;
		if (use_yuv_) {
			rgb_tmp.resize(rgb_size);
			box_out = rgb_tmp.data();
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
			if (use_yuv444_) {
				rgb24_to_yuv444p(rgb_tmp.data(), movie_width_, movie_height_, out);
			} else if (use_hevc10_) {
				rgb24_to_yuv420p10le(rgb_tmp.data(), movie_width_, movie_height_, out);
			} else {
				rgb24_to_yuv420p(rgb_tmp.data(), movie_width_, movie_height_, out);
			}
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
		std::vector<uint8_t> rgb_tmp;
		uint8_t *resample_out = out;
		if (use_yuv_) {
			rgb_tmp.resize(rgb_size);
			resample_out = rgb_tmp.data();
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
			if (use_yuv444_) {
				rgb24_to_yuv444p(rgb_tmp.data(), movie_width_, movie_height_, out);
			} else if (use_hevc10_) {
				rgb24_to_yuv420p10le(rgb_tmp.data(), movie_width_, movie_height_, out);
			} else {
				rgb24_to_yuv420p(rgb_tmp.data(), movie_width_, movie_height_, out);
			}
		}
	}
	packet.audio.resize(audio_ints_per_frame_);
	for (size_t i = 0; i < audio_ints_per_frame_; ++i) {
		packet.audio[i] = static_cast<int16_t>(p_audio_frame_block[i] >> 16);
	}

	const auto copy_end = std::chrono::steady_clock::now();
	main_copy_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(copy_end - copy_begin).count();
	{
		std::unique_lock<std::mutex> lock(mutex_);
		const auto wait_begin = std::chrono::steady_clock::now();
		cv_not_full_.wait(lock, [this]() { return failed_ || !active_ || finishing_ || queue_.size() < kMaxQueuedFrames; });
		const auto wait_end = std::chrono::steady_clock::now();
		main_wait_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(wait_end - wait_begin).count();
		if (queue_.size() > max_queue_) {
			max_queue_ = queue_.size();
		}
		if (failed_ || !active_ || finishing_) {
			return OK;
		}
		queue_.push_back(std::move(packet));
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
	if (writer_thread_.joinable()) {
		writer_thread_.join();
	}
	if (sdk_encoder_ != nullptr) {
		delete sdk_encoder_;
		sdk_encoder_ = nullptr;
	}
	sdk_initialized_ = false;

	if (sdk_mode_) {
		if (!failed_ && written_frames_ > 0) {
			const auto mux_begin = std::chrono::steady_clock::now();
			const int mux_exit = _mux_sdk_temp_files();
			const auto mux_end = std::chrono::steady_clock::now();
			sdk_mux_usec_ = std::chrono::duration_cast<std::chrono::microseconds>(mux_end - mux_begin).count();
			child_exit_status_ = mux_exit;
			if (mux_exit != 0) {
				failed_ = true;
				fail_reason_ = "ffmpeg mux failed (exit " + std::to_string(mux_exit) + ")";
			}
		}
		if (!sdk_video_tmp_.empty()) {
			::unlink(sdk_video_tmp_.c_str());
			sdk_video_tmp_.clear();
		}
		if (!sdk_audio_tmp_.empty()) {
			::unlink(sdk_audio_tmp_.c_str());
			sdk_audio_tmp_.clear();
		}
	}

	const auto end_time = std::chrono::steady_clock::now();
	const double elapsed = std::chrono::duration<double>(end_time - begin_time_).count();
	const uint64_t frames = written_frames_;
	const double throughput = elapsed > 0.0 ? double(frames) / elapsed : 0.0;
	const double movie_seconds = fps_ > 0 ? double(frames) / double(fps_) : 0.0;
	const double realtime_pct = elapsed > 0.0 ? (movie_seconds / elapsed) * 100.0 : 0.0;

	std::string status;
	if (failed_) {
		status = " | FAILED: " + fail_reason_ + " (ffmpeg exit " + std::to_string(child_exit_status_) + ")";
	} else if (child_exit_status_ == 0) {
		status = " | ffmpeg exit 0";
	} else if (frames == 0 && child_exit_status_ == -1) {
		status = " | no frames written";
	} else {
		status = " | ERROR: ffmpeg exit " + std::to_string(child_exit_status_);
	}
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] timing: main_copy=" + std::to_string(main_copy_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, main_queue_wait=" + std::to_string(main_wait_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame, max_queue=" + std::to_string(max_queue_) + ", worker_pipe_write=" + std::to_string(worker_write_usec_ / 1000.0 / std::max<uint64_t>(1, frames)) + " ms/frame" + (sdk_mux_usec_ > 0 ? ", mux=" + std::to_string(sdk_mux_usec_ / 1000.0) + " ms" : "")).c_str()));
	UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] finished: " + std::to_string(frames) + " frames, " + std::to_string(written_bytes_) + " bytes, " +
			std::to_string(elapsed) + " s wall (" + std::to_string(throughput) + " fps, " + std::to_string(realtime_pct) + "% of realtime)" +
			" -> " + output_path_ + status).c_str()));
#endif
}

#if GDFF_POSIX
void GDFFmpegMovieWriter::_writer_loop() {
	for (;;) {
		FramePacket packet;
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
			packet = std::move(queue_.front());
			queue_.pop_front();
		}
		cv_not_full_.notify_one();

		if (sdk_mode_ && !sdk_initialized_) {
			if (sdk_encoder_ == nullptr) {
				sdk_encoder_ = new NvencSdkEncoder();
				std::string sdk_err;
				const int sdk_q = atoi(qstr_.c_str());
				if (!sdk_encoder_->Initialize(sdk_hevc_, static_cast<uint32_t>(movie_width_), static_cast<uint32_t>(movie_height_), fps_, "p7", "vbr", sdk_q, static_cast<uint32_t>(max_bitrate_kbps_), sdk_err)) {
					delete sdk_encoder_;
					sdk_encoder_ = nullptr;
					std::lock_guard<std::mutex> lock(mutex_);
					_fail_locked("NVENC SDK init failed: " + sdk_err);
					break;
				}
				sdk_initialized_ = true;
				UtilityFunctions::print(String::utf8(("[GDFFmpegMovie] NVENC SDK initialized: codec=" + std::string(sdk_hevc_ ? "hevc" : "h264") + " preset=p7 rc=vbr q=" + qstr_ + " maxrate=" + maxrate_str_).c_str()));
			}
		}

		const auto write_begin = std::chrono::steady_clock::now();
		if (sdk_mode_) {
			if (!sdk_initialized_ || sdk_encoder_ == nullptr) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked("NVENC SDK encoder is not initialized");
				break;
			}
			if (!planar_to_semiplanar(packet.rgba, movie_width_, movie_height_, sdk_hevc_, sdk_semiplanar_)) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked("failed to convert planar frame to semi-planar for NVENC");
				break;
			}
			std::vector<uint8_t> encoded;
			if (!sdk_encoder_->Encode(sdk_semiplanar_.data(), sdk_semiplanar_.size(), encoded)) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked("NVENC SDK encode failed");
				break;
			}
			if (!encoded.empty() && !write_all(video_write_fd_, encoded.data(), encoded.size())) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked(std::string("video pipe write failed: ") + std::strerror(errno));
				break;
			}
			if (!write_all(audio_write_fd_, packet.audio.data(), packet.audio.size() * sizeof(int16_t))) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked(std::string("audio pipe write failed: ") + std::strerror(errno));
				break;
			}
			const auto write_end = std::chrono::steady_clock::now();
			worker_write_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(write_end - write_begin).count();
			written_bytes_ += encoded.size() + packet.audio.size() * sizeof(int16_t);
			written_frames_++;
		} else {
			if (!write_all(video_write_fd_, packet.rgba.data(), packet.rgba.size())) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked(std::string("video pipe write failed: ") + std::strerror(errno));
				break;
			}
			if (!write_all(audio_write_fd_, packet.audio.data(), packet.audio.size() * sizeof(int16_t))) {
				std::lock_guard<std::mutex> lock(mutex_);
				_fail_locked(std::string("audio pipe write failed: ") + std::strerror(errno));
				break;
			}
			const auto write_end = std::chrono::steady_clock::now();
			worker_write_usec_ += std::chrono::duration_cast<std::chrono::microseconds>(write_end - write_begin).count();
			written_bytes_ += packet.rgba.size() + packet.audio.size() * sizeof(int16_t);
			written_frames_++;
		}
	}

	if (sdk_mode_ && sdk_initialized_ && sdk_encoder_ != nullptr && !failed_) {
		std::vector<uint8_t> tail;
		if (!sdk_encoder_->Finish(tail)) {
			std::lock_guard<std::mutex> lock(mutex_);
			_fail_locked("NVENC SDK finish failed");
		} else if (!tail.empty() && !write_all(video_write_fd_, tail.data(), tail.size())) {
			std::lock_guard<std::mutex> lock(mutex_);
			_fail_locked(std::string("video pipe tail write failed: ") + std::strerror(errno));
		} else {
			written_bytes_ += tail.size();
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

void initialize_gd_ffmpeg_movie_module(ModuleInitializationLevel p_level) {
	if (p_level != MODULE_INITIALIZATION_LEVEL_SCENE) {
		return;
	}
#if GDFF_POSIX
	::signal(SIGPIPE, SIG_IGN);
#endif
	GDREGISTER_CLASS(GDFFmpegMovieWriter);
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
