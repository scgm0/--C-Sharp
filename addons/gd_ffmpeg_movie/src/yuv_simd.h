// RGB(A)8 -> YUV420 转换：标量参考实现 + SSE2/AVX2 加速实现。
// 输出可直接是 P010/NV12 半平面（供 NVENC SDK 编码器使用）或平面 YUV（供 FFmpeg 管道使用）。
// BT.709 有限范围：
//   8-bit:  Y 16..235, Cb/Cr 16..240
//   10-bit: Y 64..940, Cb/Cr 64..960
//   P010: 10-bit 样本存放在 16-bit 字的高 10 位（左移 6）。
#pragma once

#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>

#if defined(__x86_64__) || defined(_M_X64) || defined(_M_AMD64)
#include <immintrin.h>
#define GDFF_X86_SIMD 1
#endif

namespace gdff_yuv {

inline uint8_t clamp_u8(int v) {
	return v < 0 ? uint8_t(0) : (v > 255 ? uint8_t(255) : uint8_t(v));
}
inline uint16_t clamp_u16(int v, int lo, int hi) {
	return static_cast<uint16_t>(v < lo ? lo : (v > hi ? hi : v));
}

inline uint8_t y8(int r, int g, int b) {
	return uint8_t((47 * r + 157 * g + 16 * b + 4224) >> 8);
}
inline uint8_t u8(int r, int g, int b) {
	return clamp_u8(128 + ((112 * b - 26 * r - 86 * g + 128) >> 8));
}
inline uint8_t v8(int r, int g, int b) {
	return clamp_u8(128 + ((112 * r - 102 * g - 10 * b + 128) >> 8));
}

inline uint16_t y10(int r, int g, int b) {
	return clamp_u16(64 + ((2993 * r + 10064 * g + 1016 * b + 2048) >> 12), 64, 940);
}
inline uint16_t u10_sum4(int rs, int gs, int bs) {
	return clamp_u16(512 + ((7197 * bs - 1649 * rs - 5547 * gs + 8192) >> 14), 64, 960);
}
inline uint16_t v10_sum4(int rs, int gs, int bs) {
	return clamp_u16(512 + ((7196 * rs - 6536 * gs - 660 * bs + 8192) >> 14), 64, 960);
}

inline void put_u16le(uint8_t *p, uint16_t v) {
	p[0] = static_cast<uint8_t>(v & 0xFF);
	p[1] = static_cast<uint8_t>(v >> 8);
}

// ---------------- 标量完整实现（同时作为无 SIMD 时的回退与测试基准） ----------------

// mode 0: yuv420p (8-bit planar), 1: yuv420p10le (10-bit planar),
//      2: nv12 (8-bit semiplanar), 3: p010 (10-bit semiplanar)
template <int MODE>
inline void rgba_scalar(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	const size_t src_stride = static_cast<size_t>(src_w) * 4;
	uint8_t *yp = dst;
	const size_t y_bytes = static_cast<size_t>(w) * h * (MODE == 1 || MODE == 3 ? 2 : 1);
	uint8_t *uv_base = dst + y_bytes;
	const int half_w = w / 2;
	const int half_h = h / 2;
	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
		const uint8_t *row1 = row0 + src_stride;
		for (int x = 0; x < w; x += 2) {
			const uint8_t *p00 = row0 + static_cast<size_t>(x) * 4;
			const uint8_t *p01 = p00 + 4;
			const uint8_t *p10 = row1 + static_cast<size_t>(x) * 4;
			const uint8_t *p11 = p10 + 4;
			const int r00 = p00[0], g00 = p00[1], b00 = p00[2];
			const int r01 = p01[0], g01 = p01[1], b01 = p01[2];
			const int r10 = p10[0], g10 = p10[1], b10 = p10[2];
			const int r11 = p11[0], g11 = p11[1], b11 = p11[2];
			const int rs = r00 + r01 + r10 + r11;
			const int gs = g00 + g01 + g10 + g11;
			const int bs = b00 + b01 + b10 + b11;
			const int ar = (rs + 2) >> 2, ag = (gs + 2) >> 2, ab = (bs + 2) >> 2;
			if (MODE == 0) {
				const size_t yrow0 = static_cast<size_t>(y) * w;
				const size_t yrow1 = yrow0 + w;
				yp[yrow0 + x] = y8(r00, g00, b00);
				yp[yrow0 + x + 1] = y8(r01, g01, b01);
				yp[yrow1 + x] = y8(r10, g10, b10);
				yp[yrow1 + x + 1] = y8(r11, g11, b11);
				uint8_t *u = uv_base + static_cast<size_t>(y / 2) * half_w;
				uint8_t *v = u + static_cast<size_t>(half_w) * half_h;
				u[x / 2] = u8(ar, ag, ab);
				v[x / 2] = v8(ar, ag, ab);
			} else if (MODE == 1) {
				const size_t yrow0 = static_cast<size_t>(y) * w * 2;
				const size_t yrow1 = yrow0 + static_cast<size_t>(w) * 2;
				put_u16le(yp + yrow0 + static_cast<size_t>(x) * 2, y10(r00, g00, b00));
				put_u16le(yp + yrow0 + static_cast<size_t>(x + 1) * 2, y10(r01, g01, b01));
				put_u16le(yp + yrow1 + static_cast<size_t>(x) * 2, y10(r10, g10, b10));
				put_u16le(yp + yrow1 + static_cast<size_t>(x + 1) * 2, y10(r11, g11, b11));
				uint8_t *u = uv_base + static_cast<size_t>(y / 2) * half_w * 2;
				uint8_t *v = u + static_cast<size_t>(half_w) * half_h * 2;
				put_u16le(u + static_cast<size_t>(x / 2) * 2, u10_sum4(rs, gs, bs));
				put_u16le(v + static_cast<size_t>(x / 2) * 2, v10_sum4(rs, gs, bs));
			} else if (MODE == 2) {
				const size_t yrow0 = static_cast<size_t>(y) * w;
				const size_t yrow1 = yrow0 + w;
				yp[yrow0 + x] = y8(r00, g00, b00);
				yp[yrow0 + x + 1] = y8(r01, g01, b01);
				yp[yrow1 + x] = y8(r10, g10, b10);
				yp[yrow1 + x + 1] = y8(r11, g11, b11);
				uint8_t *uv = uv_base + static_cast<size_t>(y / 2) * w;
				uv[x] = u8(ar, ag, ab);
				uv[x + 1] = v8(ar, ag, ab);
			} else { // MODE == 3 P010
				const size_t yrow0 = static_cast<size_t>(y) * w * 2;
				const size_t yrow1 = yrow0 + static_cast<size_t>(w) * 2;
				put_u16le(yp + yrow0 + static_cast<size_t>(x) * 2, static_cast<uint16_t>(y10(r00, g00, b00) << 6));
				put_u16le(yp + yrow0 + static_cast<size_t>(x + 1) * 2, static_cast<uint16_t>(y10(r01, g01, b01) << 6));
				put_u16le(yp + yrow1 + static_cast<size_t>(x) * 2, static_cast<uint16_t>(y10(r10, g10, b10) << 6));
				put_u16le(yp + yrow1 + static_cast<size_t>(x + 1) * 2, static_cast<uint16_t>(y10(r11, g11, b11) << 6));
				uint8_t *uv = uv_base + static_cast<size_t>(y / 2) * w * 2;
				put_u16le(uv + static_cast<size_t>(x) * 2, static_cast<uint16_t>(u10_sum4(rs, gs, bs) << 6));
				put_u16le(uv + static_cast<size_t>(x) * 2 + 2, static_cast<uint16_t>(v10_sum4(rs, gs, bs) << 6));
			}
		}
	}
}

// RGB24 (3 bytes/pixel) 标量实现：非 RGBA8 源（如 RGB8 图像）或缩放缓冲使用。
template <int MODE>
inline void rgb24_scalar(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	const size_t src_stride = static_cast<size_t>(src_w) * 3;
	uint8_t *yp = dst;
	const size_t y_bytes = static_cast<size_t>(w) * h * (MODE == 1 || MODE == 3 ? 2 : 1);
	uint8_t *uv_base = dst + y_bytes;
	const int half_w = w / 2;
	const int half_h = h / 2;
	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 3;
		const uint8_t *row1 = row0 + src_stride;
		for (int x = 0; x < w; x += 2) {
			const uint8_t *p00 = row0 + static_cast<size_t>(x) * 3;
			const uint8_t *p01 = p00 + 3;
			const uint8_t *p10 = row1 + static_cast<size_t>(x) * 3;
			const uint8_t *p11 = p10 + 3;
			const int r00 = p00[0], g00 = p00[1], b00 = p00[2];
			const int r01 = p01[0], g01 = p01[1], b01 = p01[2];
			const int r10 = p10[0], g10 = p10[1], b10 = p10[2];
			const int r11 = p11[0], g11 = p11[1], b11 = p11[2];
			const int rs = r00 + r01 + r10 + r11;
			const int gs = g00 + g01 + g10 + g11;
			const int bs = b00 + b01 + b10 + b11;
			const int ar = (rs + 2) >> 2, ag = (gs + 2) >> 2, ab = (bs + 2) >> 2;
			if (MODE == 0) {
				const size_t yrow0 = static_cast<size_t>(y) * w;
				const size_t yrow1 = yrow0 + w;
				yp[yrow0 + x] = y8(r00, g00, b00);
				yp[yrow0 + x + 1] = y8(r01, g01, b01);
				yp[yrow1 + x] = y8(r10, g10, b10);
				yp[yrow1 + x + 1] = y8(r11, g11, b11);
				uint8_t *u = uv_base + static_cast<size_t>(y / 2) * half_w;
				uint8_t *v = u + static_cast<size_t>(half_w) * half_h;
				u[x / 2] = u8(ar, ag, ab);
				v[x / 2] = v8(ar, ag, ab);
			} else if (MODE == 1) {
				const size_t yrow0 = static_cast<size_t>(y) * w * 2;
				const size_t yrow1 = yrow0 + static_cast<size_t>(w) * 2;
				put_u16le(yp + yrow0 + static_cast<size_t>(x) * 2, y10(r00, g00, b00));
				put_u16le(yp + yrow0 + static_cast<size_t>(x + 1) * 2, y10(r01, g01, b01));
				put_u16le(yp + yrow1 + static_cast<size_t>(x) * 2, y10(r10, g10, b10));
				put_u16le(yp + yrow1 + static_cast<size_t>(x + 1) * 2, y10(r11, g11, b11));
				uint8_t *u = uv_base + static_cast<size_t>(y / 2) * half_w * 2;
				uint8_t *v = u + static_cast<size_t>(half_w) * half_h * 2;
				put_u16le(u + static_cast<size_t>(x / 2) * 2, u10_sum4(rs, gs, bs));
				put_u16le(v + static_cast<size_t>(x / 2) * 2, v10_sum4(rs, gs, bs));
			} else if (MODE == 2) {
				const size_t yrow0 = static_cast<size_t>(y) * w;
				const size_t yrow1 = yrow0 + w;
				yp[yrow0 + x] = y8(r00, g00, b00);
				yp[yrow0 + x + 1] = y8(r01, g01, b01);
				yp[yrow1 + x] = y8(r10, g10, b10);
				yp[yrow1 + x + 1] = y8(r11, g11, b11);
				uint8_t *uv = uv_base + static_cast<size_t>(y / 2) * w;
				uv[x] = u8(ar, ag, ab);
				uv[x + 1] = v8(ar, ag, ab);
			} else {
				const size_t yrow0 = static_cast<size_t>(y) * w * 2;
				const size_t yrow1 = yrow0 + static_cast<size_t>(w) * 2;
				put_u16le(yp + yrow0 + static_cast<size_t>(x) * 2, static_cast<uint16_t>(y10(r00, g00, b00) << 6));
				put_u16le(yp + yrow0 + static_cast<size_t>(x + 1) * 2, static_cast<uint16_t>(y10(r01, g01, b01) << 6));
				put_u16le(yp + yrow1 + static_cast<size_t>(x) * 2, static_cast<uint16_t>(y10(r10, g10, b10) << 6));
				put_u16le(yp + yrow1 + static_cast<size_t>(x + 1) * 2, static_cast<uint16_t>(y10(r11, g11, b11) << 6));
				uint8_t *uv = uv_base + static_cast<size_t>(y / 2) * w * 2;
				put_u16le(uv + static_cast<size_t>(x) * 2, static_cast<uint16_t>(u10_sum4(rs, gs, bs) << 6));
				put_u16le(uv + static_cast<size_t>(x) * 2 + 2, static_cast<uint16_t>(v10_sum4(rs, gs, bs) << 6));
			}
		}
	}
}

// ---------------- SSE2 ----------------

#if defined(GDFF_X86_SIMD) && defined(__SSE2__)
#define GDFF_HAVE_SSE2 1

template <int SHIFT>
inline __m128i sse_y4(const __m128i lo, const __m128i hi, const __m128i c_rg, const __m128i c_b, const __m128i c_round, const __m128i c_base) {
	// lo = [r0 g0 b0 a0 r1 g1 b1 a1], hi = [r2 g2 b2 a2 r3 g3 b3 a3]
	__m128i a = _mm_add_epi32(_mm_madd_epi16(_mm_shuffle_epi32(lo, _MM_SHUFFLE(2, 0, 2, 0)), c_rg),
			_mm_madd_epi16(_mm_shuffle_epi32(lo, _MM_SHUFFLE(3, 1, 3, 1)), c_b));
	__m128i b = _mm_add_epi32(_mm_madd_epi16(_mm_shuffle_epi32(hi, _MM_SHUFFLE(2, 0, 2, 0)), c_rg),
			_mm_madd_epi16(_mm_shuffle_epi32(hi, _MM_SHUFFLE(3, 1, 3, 1)), c_b));
	__m128i v = _mm_unpacklo_epi64(a, b); // [p0 p1 p2 p3]
	v = _mm_add_epi32(v, c_round);
	v = _mm_srai_epi32(v, SHIFT);
	v = _mm_add_epi32(v, c_base);
	return v;
}

template <int MODE>
inline void rgba_sse2(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	static_assert(MODE >= 0 && MODE <= 3, "invalid mode");
	const __m128i zero = _mm_setzero_si128();
	const bool ten = (MODE == 1 || MODE == 3);
	const __m128i c_rg = ten ? _mm_set1_epi32((10064 << 16) | 2993) : _mm_set1_epi32((157 << 16) | 47);
	const __m128i c_b = ten ? _mm_set1_epi32(1016) : _mm_set1_epi32(16);
	const __m128i c_round = _mm_set1_epi32(ten ? 2048 : 128);
	const __m128i c_base = _mm_set1_epi32(ten ? 64 : 16);
	const __m128i c_u = ten ? _mm_set_epi16(0, 7197, -5547, -1649, 0, 7197, -5547, -1649)
							: _mm_set_epi16(0, 112, -86, -26, 0, 112, -86, -26);
	const __m128i c_v = ten ? _mm_set_epi16(0, -660, -6536, 7196, 0, -660, -6536, 7196)
							: _mm_set_epi16(0, -10, -102, 112, 0, -10, -102, 112);
	const __m128i c_uv_round = _mm_set1_epi32(ten ? 8192 : 128);
	const __m128i c_uv_base = _mm_set1_epi32(ten ? 512 : 128);
	const __m128i c_two = _mm_set1_epi16(2);

	const size_t src_stride = static_cast<size_t>(src_w) * 4;
	const size_t y_stride = static_cast<size_t>(w) * (ten ? 2 : 1);
	const size_t y_bytes = static_cast<size_t>(w) * h * (ten ? 2 : 1);
	const size_t half_w = static_cast<size_t>(w) / 2;
	const size_t half_h = static_cast<size_t>(h) / 2;
	uint8_t *yp = dst;
	uint8_t *uv_base = dst + y_bytes;

	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
		const uint8_t *row1 = row0 + src_stride;
		uint8_t *yrow0 = yp + static_cast<size_t>(y) * y_stride;
		uint8_t *yrow1 = yrow0 + y_stride;
		for (int x = 0; x < w; x += 4) {
			__m128i s0 = _mm_loadu_si128(reinterpret_cast<const __m128i *>(row0 + static_cast<size_t>(x) * 4));
			__m128i s1 = _mm_loadu_si128(reinterpret_cast<const __m128i *>(row1 + static_cast<size_t>(x) * 4));
			__m128i lo0 = _mm_unpacklo_epi8(s0, zero);
			__m128i hi0 = _mm_unpackhi_epi8(s0, zero);
			__m128i lo1 = _mm_unpacklo_epi8(s1, zero);
			__m128i hi1 = _mm_unpackhi_epi8(s1, zero);

			__m128i y0v = ten ? sse_y4<12>(lo0, hi0, c_rg, c_b, c_round, c_base) : sse_y4<8>(lo0, hi0, c_rg, c_b, c_round, c_base);
			__m128i y1v = ten ? sse_y4<12>(lo1, hi1, c_rg, c_b, c_round, c_base) : sse_y4<8>(lo1, hi1, c_rg, c_b, c_round, c_base);
			__m128i y0p = _mm_packs_epi32(y0v, y0v); // 前 4 个 int16 为 p0..p3
			__m128i y1p = _mm_packs_epi32(y1v, y1v);
			if (MODE == 3) {
				y0p = _mm_slli_epi16(y0p, 6);
				y1p = _mm_slli_epi16(y1p, 6);
				_mm_storel_epi64(reinterpret_cast<__m128i *>(yrow0 + static_cast<size_t>(x) * 2), y0p);
				_mm_storel_epi64(reinterpret_cast<__m128i *>(yrow1 + static_cast<size_t>(x) * 2), y1p);
			} else if (MODE == 1) {
				_mm_storel_epi64(reinterpret_cast<__m128i *>(yrow0 + static_cast<size_t>(x) * 2), y0p);
				_mm_storel_epi64(reinterpret_cast<__m128i *>(yrow1 + static_cast<size_t>(x) * 2), y1p);
			} else {
				__m128i y0b = _mm_packus_epi16(y0p, y0p);
				__m128i y1b = _mm_packus_epi16(y1p, y1p);
				*reinterpret_cast<uint32_t *>(yrow0 + x) = static_cast<uint32_t>(_mm_cvtsi128_si32(y0b));
				*reinterpret_cast<uint32_t *>(yrow1 + x) = static_cast<uint32_t>(_mm_cvtsi128_si32(y1b));
			}

			// Chroma: 2x2 sums for pixels (x,x+1) and (x+2,x+3).
			__m128i slo = _mm_add_epi16(lo0, lo1);
			__m128i tlo = _mm_add_epi16(slo, _mm_shuffle_epi32(slo, _MM_SHUFFLE(1, 0, 3, 2))); // 低64 = [rs0 gs0 bs0 as0]
			__m128i shi = _mm_add_epi16(hi0, hi1);
			__m128i thi = _mm_add_epi16(shi, _mm_shuffle_epi32(shi, _MM_SHUFFLE(1, 0, 3, 2)));
			__m128i s = _mm_unpacklo_epi64(tlo, thi); // 像素0/1 sums + 像素2/3 sums
			if (!ten) {
				s = _mm_srli_epi16(_mm_add_epi16(s, c_two), 2); // 2x2 average
			}
			__m128i mu = _mm_madd_epi16(s, c_u);
			mu = _mm_add_epi32(mu, _mm_shuffle_epi32(mu, _MM_SHUFFLE(2, 3, 0, 1))); // [U0 U0 U1 U1]
			mu = _mm_add_epi32(mu, c_uv_round);
			mu = _mm_srai_epi32(mu, ten ? 14 : 8);
			mu = _mm_add_epi32(mu, c_uv_base);
			__m128i mv = _mm_madd_epi16(s, c_v);
			mv = _mm_add_epi32(mv, _mm_shuffle_epi32(mv, _MM_SHUFFLE(2, 3, 0, 1)));
			mv = _mm_add_epi32(mv, c_uv_round);
			mv = _mm_srai_epi32(mv, ten ? 14 : 8);
			mv = _mm_add_epi32(mv, c_uv_base);

			__m128i mu2 = _mm_shuffle_epi32(mu, _MM_SHUFFLE(3, 2, 2, 0)); // [U0 U1 U1 U1]
			__m128i mv2 = _mm_shuffle_epi32(mv, _MM_SHUFFLE(3, 2, 2, 0)); // [V0 V1 V1 V1]
			__m128i uv_pair = _mm_unpacklo_epi32(mu2, mv2); // [U0 V0 U1 V1] 32-bit
			__m128i uv16 = _mm_packs_epi32(uv_pair, uv_pair); // [U0 V0 U1 V1 ...] int16
			if (MODE == 3) {
				uv16 = _mm_slli_epi16(uv16, 6);
				uint8_t *uvrow = uv_base + static_cast<size_t>(y / 2) * w * 2;
				_mm_storel_epi64(reinterpret_cast<__m128i *>(uvrow + static_cast<size_t>(x) * 2), uv16);
			} else if (MODE == 2) {
				uint8_t *uvrow = uv_base + static_cast<size_t>(y / 2) * w;
				__m128i uvb = _mm_packus_epi16(uv16, uv16);
				*reinterpret_cast<uint32_t *>(uvrow + x) = static_cast<uint32_t>(_mm_cvtsi128_si32(uvb));
			} else {
				uint16_t vals[4];
				_mm_storel_epi64(reinterpret_cast<__m128i *>(vals), uv16);
				if (MODE == 1) {
					uint8_t *urow = uv_base + static_cast<size_t>(y / 2) * half_w * 2;
					uint8_t *vrow = urow + half_w * half_h * 2;
					put_u16le(urow + static_cast<size_t>(x / 2) * 2, vals[0]);
					put_u16le(urow + static_cast<size_t>(x / 2) * 2 + 2, vals[2]);
					put_u16le(vrow + static_cast<size_t>(x / 2) * 2, vals[1]);
					put_u16le(vrow + static_cast<size_t>(x / 2) * 2 + 2, vals[3]);
				} else { // MODE 0 yuv420p planar 8-bit
					uint8_t *urow = uv_base + static_cast<size_t>(y / 2) * half_w;
					uint8_t *vrow = urow + half_w * half_h;
					urow[x / 2] = static_cast<uint8_t>(vals[0]);
					urow[x / 2 + 1] = static_cast<uint8_t>(vals[2]);
					vrow[x / 2] = static_cast<uint8_t>(vals[1]);
					vrow[x / 2 + 1] = static_cast<uint8_t>(vals[3]);
				}
			}
		}
	}
}
#endif // GDFF_HAVE_SSE2

// ---------------- AVX2 ----------------

#if defined(GDFF_X86_SIMD) && (defined(__GNUC__) || defined(__clang__))
inline bool avx2_available() {
	static const bool avail = __builtin_cpu_supports("avx2");
	return avail;
}

template <int MODE>
__attribute__((target("avx2"))) inline __m256i avx2_y_range(const __m256i lo, const __m256i hi, const __m256i c_rgba, const __m256i c_round, const __m256i c_base) {
	// madd_epi16(lo, [cr,cg,cb,0]) -> 每像素 2 个 int32；hadd 把两者相加 -> [p0,p1,p0,p1] / [p4,p5,p4,p5]。
	__m256i m_lo = _mm256_madd_epi16(lo, c_rgba);
	__m256i m_hi = _mm256_madd_epi16(hi, c_rgba);
	__m256i a = _mm256_hadd_epi32(m_lo, m_lo);
	__m256i b = _mm256_hadd_epi32(m_hi, m_hi);
	__m256i v = _mm256_unpacklo_epi64(a, b); // lane0 = p0..p3，lane1 = p4..p7
	return _mm256_add_epi32(v, c_round);
}

inline bool conv_nt_enabled() {
	// 非临时写（streaming store）避免写出 6.22MB P010 时触发写分配读缓存行（额外 6.22MB 读流量），
	// 在录制三线程并发、内存带宽受限时减少总内存流量。可用 GDFF_CONV_NT=0 关闭。
	static const bool enabled = []() {
		const char *v = std::getenv("GDFF_CONV_NT");
		return v == nullptr || v[0] != '0';
	}();
	return enabled;
}

template <int MODE>
__attribute__((target("avx2"))) inline void rgba_avx2(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	static_assert(MODE >= 0 && MODE <= 3, "invalid mode");
	const __m256i zero = _mm256_setzero_si256();
	const bool ten = (MODE == 1 || MODE == 3);
	const int cr = ten ? 2993 : 47;
	const int cg = ten ? 10064 : 157;
	const int cb = ten ? 1016 : 16;
	const __m256i c_rgba = _mm256_broadcastsi128_si256(_mm_setr_epi32(cr | (cg << 16), cb, cr | (cg << 16), cb));
	const __m256i c_round = _mm256_set1_epi32(ten ? 2048 : 128);
	const __m256i c_base = _mm256_set1_epi32(ten ? 64 : 16);
	const __m128i c_u128 = ten ? _mm_set_epi16(0, 7197, -5547, -1649, 0, 7197, -5547, -1649)
							   : _mm_set_epi16(0, 112, -86, -26, 0, 112, -86, -26);
	const __m128i c_v128 = ten ? _mm_set_epi16(0, -660, -6536, 7196, 0, -660, -6536, 7196)
							   : _mm_set_epi16(0, -10, -102, 112, 0, -10, -102, 112);
	const __m256i c_u = _mm256_broadcastsi128_si256(c_u128);
	const __m256i c_v = _mm256_broadcastsi128_si256(c_v128);
	const __m256i c_uv_round = _mm256_set1_epi32(ten ? 8192 : 128);
	const __m256i c_uv_base = _mm256_set1_epi32(ten ? 512 : 128);
	const __m256i c_two = _mm256_set1_epi16(2);

	const size_t src_stride = static_cast<size_t>(src_w) * 4;
	const size_t y_stride = static_cast<size_t>(w) * (ten ? 2 : 1);
	const size_t y_bytes = static_cast<size_t>(w) * h * (ten ? 2 : 1);
	const size_t half_w = static_cast<size_t>(w) / 2;
	const size_t half_h = static_cast<size_t>(h) / 2;
	uint8_t *yp = dst;
	uint8_t *uv_base = dst + y_bytes;
	// P010 且输出按 16 字节对齐（w%8==0 时行距/行内偏移均对齐）、大尺寸时可用非临时写，
	// 避免写出 6.22MB P010 时触发写分配读缓存行（额外 6.22MB 读流量）。
	const bool nt = (MODE == 3) && conv_nt_enabled() && ((reinterpret_cast<uintptr_t>(dst) & 15) == 0) && w >= 640 && h >= 360;

	for (int y = 0; y < h; y += 2) {
		const uint8_t *row0 = src + static_cast<size_t>(crop_y + y) * src_stride + static_cast<size_t>(crop_x) * 4;
		const uint8_t *row1 = row0 + src_stride;
		uint8_t *yrow0 = yp + static_cast<size_t>(y) * y_stride;
		uint8_t *yrow1 = yrow0 + y_stride;
		for (int x = 0; x < w; x += 8) {
			__m256i s0 = _mm256_loadu_si256(reinterpret_cast<const __m256i *>(row0 + static_cast<size_t>(x) * 4));
			__m256i s1 = _mm256_loadu_si256(reinterpret_cast<const __m256i *>(row1 + static_cast<size_t>(x) * 4));
			__m256i lo0 = _mm256_unpacklo_epi8(s0, zero);
			__m256i hi0 = _mm256_unpackhi_epi8(s0, zero);
			__m256i lo1 = _mm256_unpacklo_epi8(s1, zero);
			__m256i hi1 = _mm256_unpackhi_epi8(s1, zero);

			__m256i y0v = ten ? avx2_y_range<12>(lo0, hi0, c_rgba, c_round, c_base) : avx2_y_range<8>(lo0, hi0, c_rgba, c_round, c_base);
			__m256i y1v = ten ? avx2_y_range<12>(lo1, hi1, c_rgba, c_round, c_base) : avx2_y_range<8>(lo1, hi1, c_rgba, c_round, c_base);
			const int SHIFT = ten ? 12 : 8;
			y0v = _mm256_srai_epi32(y0v, SHIFT);
			y0v = _mm256_add_epi32(y0v, c_base);
			y1v = _mm256_srai_epi32(y1v, SHIFT);
			y1v = _mm256_add_epi32(y1v, c_base);
			__m256i y0p = _mm256_packs_epi32(y0v, y0v);
			__m256i y1p = _mm256_packs_epi32(y1v, y1v);
			__m128i y0_16 = _mm_unpacklo_epi64(_mm256_castsi256_si128(y0p), _mm256_extracti128_si256(y0p, 1));
			__m128i y1_16 = _mm_unpacklo_epi64(_mm256_castsi256_si128(y1p), _mm256_extracti128_si256(y1p, 1));
			if (MODE == 3) {
				y0_16 = _mm_slli_epi16(y0_16, 6);
				y1_16 = _mm_slli_epi16(y1_16, 6);
				if (nt) {
					_mm_stream_si128(reinterpret_cast<__m128i *>(yrow0 + static_cast<size_t>(x) * 2), y0_16);
					_mm_stream_si128(reinterpret_cast<__m128i *>(yrow1 + static_cast<size_t>(x) * 2), y1_16);
				} else {
					_mm_storeu_si128(reinterpret_cast<__m128i *>(yrow0 + static_cast<size_t>(x) * 2), y0_16);
					_mm_storeu_si128(reinterpret_cast<__m128i *>(yrow1 + static_cast<size_t>(x) * 2), y1_16);
				}
			} else if (MODE == 1) {
				_mm_storeu_si128(reinterpret_cast<__m128i *>(yrow0 + static_cast<size_t>(x) * 2), y0_16);
				_mm_storeu_si128(reinterpret_cast<__m128i *>(yrow1 + static_cast<size_t>(x) * 2), y1_16);
			} else {
				__m128i y0_8 = _mm_packus_epi16(y0_16, y0_16);
				__m128i y1_8 = _mm_packus_epi16(y1_16, y1_16);
				_mm_storel_epi64(reinterpret_cast<__m128i *>(yrow0 + x), y0_8);
				_mm_storel_epi64(reinterpret_cast<__m128i *>(yrow1 + x), y1_8);
			}

			// Chroma
			__m256i slo = _mm256_add_epi16(lo0, lo1);
			__m256i tlo = _mm256_add_epi16(slo, _mm256_shuffle_epi32(slo, _MM_SHUFFLE(1, 0, 3, 2)));
			__m256i shi = _mm256_add_epi16(hi0, hi1);
			__m256i thi = _mm256_add_epi16(shi, _mm256_shuffle_epi32(shi, _MM_SHUFFLE(1, 0, 3, 2)));
			__m256i s = _mm256_unpacklo_epi64(tlo, thi);
			if (!ten) {
				s = _mm256_srli_epi16(_mm256_add_epi16(s, c_two), 2);
			}
			__m256i mu = _mm256_madd_epi16(s, c_u);
			__m256i mv = _mm256_madd_epi16(s, c_v);
			__m256i uh = _mm256_hadd_epi32(mu, mu); // [U01,U23,U01,U23] per lane
			__m256i vh = _mm256_hadd_epi32(mv, mv); // [V01,V23,V01,V23] per lane
			uh = _mm256_add_epi32(uh, c_uv_round);
			uh = _mm256_srai_epi32(uh, ten ? 14 : 8);
			uh = _mm256_add_epi32(uh, c_uv_base);
			vh = _mm256_add_epi32(vh, c_uv_round);
			vh = _mm256_srai_epi32(vh, ten ? 14 : 8);
			vh = _mm256_add_epi32(vh, c_uv_base);
			__m256i uv_pair = _mm256_unpacklo_epi32(uh, vh); // [U01,V01,U23,V23] per lane
			__m256i uv_packed = _mm256_packs_epi32(uv_pair, uv_pair);
			__m128i uv16 = _mm_unpacklo_epi64(_mm256_castsi256_si128(uv_packed), _mm256_extracti128_si256(uv_packed, 1));
			if (MODE == 3) {
				uv16 = _mm_slli_epi16(uv16, 6);
				uint8_t *uvrow = uv_base + static_cast<size_t>(y / 2) * w * 2;
				if (nt) {
					_mm_stream_si128(reinterpret_cast<__m128i *>(uvrow + static_cast<size_t>(x) * 2), uv16);
				} else {
					_mm_storeu_si128(reinterpret_cast<__m128i *>(uvrow + static_cast<size_t>(x) * 2), uv16);
				}
			} else if (MODE == 2) {
				uint8_t *uvrow = uv_base + static_cast<size_t>(y / 2) * w;
				__m128i uvb = _mm_packus_epi16(uv16, uv16);
				_mm_storel_epi64(reinterpret_cast<__m128i *>(uvrow + x), uvb);
			} else {
				uint16_t vals[8];
				_mm_storeu_si128(reinterpret_cast<__m128i *>(vals), uv16);
				if (MODE == 1) {
					uint8_t *urow = uv_base + static_cast<size_t>(y / 2) * half_w * 2;
					uint8_t *vrow = urow + half_w * half_h * 2;
					for (int k = 0; k < 4; ++k) {
						put_u16le(urow + static_cast<size_t>(x / 2 + k) * 2, vals[k * 2]);
						put_u16le(vrow + static_cast<size_t>(x / 2 + k) * 2, vals[k * 2 + 1]);
					}
				} else { // MODE 0
					uint8_t *urow = uv_base + static_cast<size_t>(y / 2) * half_w;
					uint8_t *vrow = urow + half_w * half_h;
					for (int k = 0; k < 4; ++k) {
						urow[x / 2 + k] = static_cast<uint8_t>(vals[k * 2]);
						vrow[x / 2 + k] = static_cast<uint8_t>(vals[k * 2 + 1]);
					}
				}
			}
		}
	}
	if (nt) {
		_mm_sfence();
	}
}

#endif // GDFF_X86_SIMD (AVX2)

// ---------------- 入口 ----------------

// mode 0 yuv420p, 1 yuv420p10le, 2 nv12, 3 p010
template <int MODE>
inline void rgba_convert(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	if (w <= 0 || h <= 0 || (w & 1) || (h & 1)) {
		return;
	}
#if defined(GDFF_X86_SIMD) && defined(__GNUC__) && !defined(__clang__)
	if (avx2_available() && (w % 8 == 0)) {
		rgba_avx2<MODE>(src, src_w, crop_x, crop_y, w, h, dst);
		return;
	}
#endif
#if defined(GDFF_HAVE_SSE2)
	if (w % 4 == 0) {
		rgba_sse2<MODE>(src, src_w, crop_x, crop_y, w, h, dst);
		return;
	}
#endif
	rgba_scalar<MODE>(src, src_w, crop_x, crop_y, w, h, dst);
}

inline void rgba_to_yuv420p(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgba_convert<0>(src, src_w, crop_x, crop_y, w, h, dst);
}
inline void rgba_to_yuv420p10le(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgba_convert<1>(src, src_w, crop_x, crop_y, w, h, dst);
}
inline void rgba_to_nv12(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgba_convert<2>(src, src_w, crop_x, crop_y, w, h, dst);
}
inline void rgba_to_p010(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgba_convert<3>(src, src_w, crop_x, crop_y, w, h, dst);
}

inline void rgb24_to_yuv420p(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgb24_scalar<0>(src, src_w, crop_x, crop_y, w, h, dst);
}
inline void rgb24_to_yuv420p10le(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgb24_scalar<1>(src, src_w, crop_x, crop_y, w, h, dst);
}
inline void rgb24_to_nv12(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgb24_scalar<2>(src, src_w, crop_x, crop_y, w, h, dst);
}
inline void rgb24_to_p010(const uint8_t *src, int src_w, int crop_x, int crop_y, int w, int h, uint8_t *dst) {
	rgb24_scalar<3>(src, src_w, crop_x, crop_y, w, h, dst);
}

} // namespace gdff_yuv
