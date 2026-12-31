#include "nvenc_sdk.h"

#include <dlfcn.h>

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>

#include "nvEncodeAPI.h"
#include "dynlink_cuda.h"

namespace {

void *g_cuda_lib = nullptr;
void *g_enc_lib = nullptr;
tcuInit *p_cuInit = nullptr;
tcuDeviceGetCount *p_cuDeviceGetCount = nullptr;
tcuDeviceGet *p_cuDeviceGet = nullptr;
tcuCtxCreate_v2 *p_cuCtxCreate = nullptr;
tcuCtxDestroy_v2 *p_cuCtxDestroy = nullptr;
tcuCtxPushCurrent_v2 *p_cuCtxPushCurrent = nullptr;
tcuCtxPopCurrent_v2 *p_cuCtxPopCurrent = nullptr;
tcuCtxGetCurrent *p_cuCtxGetCurrent = nullptr;
tcuGetErrorString *p_cuGetErrorString = nullptr;
NVENCSTATUS(NVENCAPI *p_nvEncCreateInstance)(NV_ENCODE_API_FUNCTION_LIST *) = nullptr;

template <typename T>
bool load_symbol(void *lib, const char *name, T &out) {
	out = reinterpret_cast<T>(dlsym(lib, name));
	return out != nullptr;
}

bool load_libs(std::string &error) {
	if (!g_enc_lib) {
		g_cuda_lib = dlopen("libcuda.so.1", RTLD_NOW | RTLD_LOCAL);
		if (!g_cuda_lib) {
			const char *e = dlerror();
			error = std::string("cannot load libcuda.so.1: ") + (e ? e : "unknown");
			return false;
		}
		if (!load_symbol(g_cuda_lib, "cuInit", p_cuInit) ||
				!load_symbol(g_cuda_lib, "cuDeviceGetCount", p_cuDeviceGetCount) ||
				!load_symbol(g_cuda_lib, "cuDeviceGet", p_cuDeviceGet) ||
				!load_symbol(g_cuda_lib, "cuCtxCreate_v2", p_cuCtxCreate) ||
				!load_symbol(g_cuda_lib, "cuCtxDestroy_v2", p_cuCtxDestroy) ||
				!load_symbol(g_cuda_lib, "cuCtxPushCurrent_v2", p_cuCtxPushCurrent) ||
				!load_symbol(g_cuda_lib, "cuCtxPopCurrent_v2", p_cuCtxPopCurrent) ||
				!load_symbol(g_cuda_lib, "cuCtxGetCurrent", p_cuCtxGetCurrent) ||
				!load_symbol(g_cuda_lib, "cuGetErrorString", p_cuGetErrorString)) {
			error = "libcuda.so.1 is missing required CUDA symbols";
			return false;
		}
		g_enc_lib = dlopen("libnvidia-encode.so.1", RTLD_NOW | RTLD_LOCAL);
		if (!g_enc_lib) {
			const char *e = dlerror();
			error = std::string("cannot load libnvidia-encode.so.1: ") + (e ? e : "unknown");
			return false;
		}
		if (!load_symbol(g_enc_lib, "NvEncodeAPICreateInstance", p_nvEncCreateInstance)) {
			error = "libnvidia-encode.so.1 is missing NvEncodeAPICreateInstance";
			return false;
		}
	}
	return true;
}

bool nv_input_force_p010() {
	const char *v = std::getenv("GDFF_NV_INPUT");
	return v != nullptr && v[0] != '\0' && std::strcmp(v, "p010") == 0;
}

const char *cuda_err(CUresult r) {
	const char *s = nullptr;
	if (p_cuGetErrorString) {
		p_cuGetErrorString(r, &s);
	}
	return s ? s : "unknown CUDA error";
}

} // namespace

struct NvencSdkEncoder::Impl {
	NV_ENCODE_API_FUNCTION_LIST api{};
	NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS session_params{};
	void *session = nullptr;
	CUcontext ctx = nullptr;
	CUdevice device = 0;
	NV_ENC_CONFIG config{};
	NV_ENC_INITIALIZE_PARAMS init_params{};
	uint32_t width = 0;
	uint32_t height = 0;
	uint32_t fps = 0;
	uint32_t gop = 0;
	bool hevc = false;
	bool prof = false;
	uint64_t prof_lock_ns = 0;
	uint64_t prof_copy_ns = 0;
	uint64_t prof_unlock_ns = 0;
	uint64_t prof_pic_ns = 0;
	uint64_t prof_drain_ns = 0;
	uint64_t prof_frames = 0;
	NV_ENC_BUFFER_FORMAT format = NV_ENC_BUFFER_FORMAT_NV12;
	// 是否让 NVENC 直接接受 RGBA8 源像素（ABGR 输入格式，RGB→YUV 在编码器内部完成）。
	bool abgr_input = false;
	// 输入格式实际使用的像素/行字节数与总字节数（随 ABGR/P010/NV12 变化）。
	size_t input_row_bytes = 0;
	size_t input_buffer_bytes = 0;
	// 2 帧在飞 + 1 帧当前填充只需 3 个槽位；从 4 减到 3 可减少工作集，
	// 让输入缓冲更容易留在 L3 缓存中。
	static constexpr int kBufferCount = 3;
	NV_ENC_INPUT_PTR input_buffers[kBufferCount] = {};
	NV_ENC_OUTPUT_PTR bitstream_buffers[kBufferCount] = {};
	uint32_t next_index = 0;
	uint64_t timestamp = 0;
	bool initialized = false;
	bool session_created = false;
	bool api_ready = false;

	struct CtxScope {
		Impl *self;
		bool pushed;
		explicit CtxScope(Impl *p) :
				self(p), pushed(false) {
			if (p->ctx) {
				// 已在本线程 current 时无需再 push（避免某些驱动上重复 push 失败）。
				if (p_cuCtxGetCurrent) {
					CUcontext cur = nullptr;
					if (p_cuCtxGetCurrent(&cur) == CUDA_SUCCESS && cur == p->ctx) {
						return;
					}
				}
				pushed = self->push_ctx();
			}
		}
		~CtxScope() {
			if (pushed) {
				self->pop_ctx();
			}
		}
	};

	bool push_ctx() {
		if (!ctx || !p_cuCtxPushCurrent) {
			return false;
		}
		// 某些驱动在上下文已经是当前上下文时 push 可能失败；先检查当前上下文。
		if (p_cuCtxGetCurrent) {
			CUcontext cur = nullptr;
			if (p_cuCtxGetCurrent(&cur) == CUDA_SUCCESS && cur == ctx) {
				return true;
			}
		}
		return p_cuCtxPushCurrent(ctx) == CUDA_SUCCESS;
	}

	void pop_ctx() {
		if (!ctx || !p_cuCtxPopCurrent) {
			return;
		}
		CUcontext cur = nullptr;
		if (p_cuCtxGetCurrent && p_cuCtxGetCurrent(&cur) == CUDA_SUCCESS && cur != ctx) {
			// 当前线程上没有我们的上下文，不要误弹其它线程/库的上下文。
			return;
		}
		CUcontext old = nullptr;
		p_cuCtxPopCurrent(&old);
	}

	void release_nvenc_resources() {
		if (!api_ready) {
			return;
		}
		for (int i = 0; i < kBufferCount; i++) {
			if (input_buffers[i] && api.nvEncDestroyInputBuffer) {
				api.nvEncDestroyInputBuffer(session, input_buffers[i]);
				input_buffers[i] = nullptr;
			}
			if (bitstream_buffers[i] && api.nvEncDestroyBitstreamBuffer) {
				api.nvEncDestroyBitstreamBuffer(session, bitstream_buffers[i]);
				bitstream_buffers[i] = nullptr;
			}
		}
		if (session_created && session && api.nvEncDestroyEncoder) {
			api.nvEncDestroyEncoder(session);
		}
		session = nullptr;
		session_created = false;
	}

	bool init_internal(bool p_hevc, uint32_t w, uint32_t h, uint32_t p_fps,
			const std::string &preset, const std::string &rate_mode,
			int quality, uint32_t max_bitrate_kbps, bool p_abgr_input, bool p_enable_aq, std::string &error) {
		if (w < 64 || h < 64 || (w & 1) || (h & 1)) {
			error = "NVENC requires even dimensions of at least 64x64";
			return false;
		}
		if (p_fps == 0) {
			error = "invalid fps";
			return false;
		}
		width = w;
		height = h;
		prof = std::getenv("GDFF_NV_PROF") != nullptr;
		fps = p_fps;
		gop = fps * 2;
		hevc = p_hevc;
		abgr_input = p_abgr_input && !nv_input_force_p010();
		if (!load_libs(error)) {
			return false;
		}
		api = NV_ENCODE_API_FUNCTION_LIST{};
		api.version = NV_ENCODE_API_FUNCTION_LIST_VER;
		NVENCSTATUS st = p_nvEncCreateInstance(&api);
		if (st != NV_ENC_SUCCESS) {
			error = "NvEncodeAPICreateInstance failed (" + std::to_string((int)st) + ")";
			return false;
		}
		api_ready = true;
		if (!api.nvEncOpenEncodeSessionEx || !api.nvEncGetEncodePresetConfigEx ||
				!api.nvEncInitializeEncoder || !api.nvEncCreateInputBuffer ||
				!api.nvEncLockInputBuffer || !api.nvEncUnlockInputBuffer ||
				!api.nvEncEncodePicture || !api.nvEncCreateBitstreamBuffer ||
				!api.nvEncLockBitstream || !api.nvEncUnlockBitstream ||
				!api.nvEncDestroyInputBuffer || !api.nvEncDestroyBitstreamBuffer ||
				!api.nvEncDestroyEncoder) {
			error = "NVENC API function table is incomplete";
			return false;
		}
		CUresult cr = p_cuInit(0);
		if (cr != CUDA_SUCCESS) {
			error = std::string("cuInit failed: ") + cuda_err(cr);
			return false;
		}
		int device_count = 0;
		cr = p_cuDeviceGetCount(&device_count);
		if (cr != CUDA_SUCCESS || device_count <= 0) {
			error = "no CUDA device available for NVENC";
			return false;
		}
		cr = p_cuDeviceGet(&device, 0);
		if (cr != CUDA_SUCCESS) {
			error = std::string("cuDeviceGet failed: ") + cuda_err(cr);
			return false;
		}
		cr = p_cuCtxCreate(&ctx, 0, device);
		if (cr != CUDA_SUCCESS) {
			error = std::string("cuCtxCreate failed: ") + cuda_err(cr);
			ctx = nullptr;
			return false;
		}
		// 创建上下文后使它成为初始化线程的 current；写线程启动时通过 BindThread() 切到写线程。
		// （init_internal 结束时不再 pop，由调用方决定何时 UnbindThread。）
		if (p_cuCtxGetCurrent) {
			CUcontext cur = nullptr;
			if (!(p_cuCtxGetCurrent(&cur) == CUDA_SUCCESS && cur == ctx)) {
				if (p_cuCtxPushCurrent(ctx) != CUDA_SUCCESS) {
					error = "failed to make CUDA context current";
					return false;
				}
			}
		} else if (p_cuCtxPushCurrent(ctx) != CUDA_SUCCESS) {
			error = "failed to make CUDA context current";
			return false;
		}

		session_params = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS{};
		session_params.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
		session_params.apiVersion = NVENCAPI_VERSION;
		session_params.deviceType = NV_ENC_DEVICE_TYPE_CUDA;
		session_params.device = ctx;
		st = api.nvEncOpenEncodeSessionEx(&session_params, &session);
		if (st != NV_ENC_SUCCESS) {
			error = "nvEncOpenEncodeSessionEx failed (" + std::to_string((int)st) + ")";
			return false;
		}
		session_created = true;

		GUID codec_guid = hevc ? NV_ENC_CODEC_HEVC_GUID : NV_ENC_CODEC_H264_GUID;
		GUID preset_guid = NV_ENC_PRESET_P6_GUID;
		if (preset == "p1") {
			preset_guid = NV_ENC_PRESET_P1_GUID;
		} else if (preset == "p2") {
			preset_guid = NV_ENC_PRESET_P2_GUID;
		} else if (preset == "p3") {
			preset_guid = NV_ENC_PRESET_P3_GUID;
		} else if (preset == "p4") {
			preset_guid = NV_ENC_PRESET_P4_GUID;
		} else if (preset == "p5") {
			preset_guid = NV_ENC_PRESET_P5_GUID;
		} else if (preset == "p7") {
			preset_guid = NV_ENC_PRESET_P7_GUID;
		}
		NV_ENC_TUNING_INFO tuning_info = NV_ENC_TUNING_INFO_HIGH_QUALITY;
		if (const char *t = std::getenv("GDFF_NV_TUNING")) {
			std::string ts = t;
			if (ts == "ll") {
				tuning_info = NV_ENC_TUNING_INFO_LOW_LATENCY;
			} else if (ts == "ull") {
				tuning_info = NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;
			} else if (ts == "uhq") {
				tuning_info = NV_ENC_TUNING_INFO_ULTRA_HIGH_QUALITY;
			}
		}
		NV_ENC_PRESET_CONFIG preset_config{};
		preset_config.version = NV_ENC_PRESET_CONFIG_VER;
		preset_config.presetCfg.version = NV_ENC_CONFIG_VER;
		st = api.nvEncGetEncodePresetConfigEx(session, codec_guid, preset_guid,
				tuning_info, &preset_config);
		if (st != NV_ENC_SUCCESS) {
			error = "nvEncGetEncodePresetConfigEx failed (" + std::to_string((int)st) + ")";
			return false;
		}
		config = preset_config.presetCfg;
		config.version = NV_ENC_CONFIG_VER;
		config.frameFieldMode = NV_ENC_PARAMS_FRAME_FIELD_MODE_FRAME;
		config.gopLength = gop;
		config.frameIntervalP = 1; // 不生成 B 帧，显示顺序与输入一致，可立即取回码流。
		config.rcParams.enableLookahead = 0;
		config.rcParams.lookaheadDepth = 0;
		config.rcParams.multiPass = NV_ENC_MULTI_PASS_DISABLED;
		config.rcParams.enableAQ = p_enable_aq ? 1 : 0;
		config.rcParams.aqStrength = 10;
		// HEVC + Temporal AQ 在本机驱动会导致 nvEncEncodePicture 直接崩溃；H.264 正常。
		config.rcParams.enableTemporalAQ = hevc ? 0 : 1;
		// 实验用环境变量（用于参数对比矩阵；默认保持项目设置的行为）。
		if (const char *v = std::getenv("GDFF_NV_AQ")) {
			config.rcParams.enableAQ = std::atoi(v) ? 1 : 0;
		}
		if (const char *v = std::getenv("GDFF_NV_AQ_STRENGTH")) {
			config.rcParams.aqStrength = static_cast<uint8_t>(std::max(0, std::min(15, std::atoi(v))));
		}
		if (const char *v = std::getenv("GDFF_NV_TEMPAQ")) {
			config.rcParams.enableTemporalAQ = std::atoi(v) ? 1 : 0;
		}
		if (const char *v = std::getenv("GDFF_NV_MULTIPASS")) {
			config.rcParams.multiPass = std::atoi(v) ? NV_ENC_TWO_PASS_QUARTER_RESOLUTION : NV_ENC_MULTI_PASS_DISABLED;
		}
		config.rcParams.averageBitRate = 0;
		config.rcParams.vbvBufferSize = 0;
		const int q = std::max(0, std::min(51, quality));
		if (rate_mode == "cqp") {
			config.rcParams.rateControlMode = NV_ENC_PARAMS_RC_CONSTQP;
			config.rcParams.constQP.qpInterP = q;
			config.rcParams.constQP.qpInterB = q;
			config.rcParams.constQP.qpIntra = q;
			config.rcParams.maxBitRate = 0;
			config.rcParams.targetQuality = 0;
		} else {
			config.rcParams.rateControlMode = NV_ENC_PARAMS_RC_VBR;
			config.rcParams.maxBitRate = max_bitrate_kbps * 1000u;
			config.rcParams.targetQuality = (uint8_t)q;
		}

		if (hevc) {
			// ABGR8 输入：RGBA8 源像素直接交给 NVENC（其内部做 RGB→YUV 转换后编码 Main10）。
			format = abgr_input ? NV_ENC_BUFFER_FORMAT_ABGR : NV_ENC_BUFFER_FORMAT_YUV420_10BIT;
			config.profileGUID = NV_ENC_HEVC_PROFILE_MAIN10_GUID;
			NV_ENC_CONFIG_HEVC &hc = config.encodeCodecConfig.hevcConfig;
			hc.chromaFormatIDC = 1;
			hc.inputBitDepth = abgr_input ? NV_ENC_BIT_DEPTH_8 : NV_ENC_BIT_DEPTH_10;
			hc.outputBitDepth = NV_ENC_BIT_DEPTH_10;
			hc.idrPeriod = gop;
			hc.repeatSPSPPS = 1;
			hc.disableSPSPPS = 0;
			hc.outputAUD = 1;
			hc.sliceMode = 0;
			hc.hevcVUIParameters.videoSignalTypePresentFlag = 1;
			hc.hevcVUIParameters.videoFullRangeFlag = 0;
			hc.hevcVUIParameters.colourDescriptionPresentFlag = 1;
			hc.hevcVUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
			hc.hevcVUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
			hc.hevcVUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
		} else {
			format = abgr_input ? NV_ENC_BUFFER_FORMAT_ABGR : NV_ENC_BUFFER_FORMAT_NV12;
			config.profileGUID = NV_ENC_H264_PROFILE_HIGH_GUID;
			NV_ENC_CONFIG_H264 &hc = config.encodeCodecConfig.h264Config;
			hc.chromaFormatIDC = 1;
			hc.inputBitDepth = NV_ENC_BIT_DEPTH_8;
			hc.outputBitDepth = NV_ENC_BIT_DEPTH_8;
			hc.idrPeriod = gop;
			hc.repeatSPSPPS = 1;
			hc.disableSPSPPS = 0;
			hc.outputAUD = 1;
			hc.h264VUIParameters.videoSignalTypePresentFlag = 1;
			hc.h264VUIParameters.videoFullRangeFlag = 0;
			hc.h264VUIParameters.colourDescriptionPresentFlag = 1;
			hc.h264VUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
			hc.h264VUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
			hc.h264VUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
		}

		init_params = NV_ENC_INITIALIZE_PARAMS{};
		init_params.version = NV_ENC_INITIALIZE_PARAMS_VER;
		init_params.encodeGUID = codec_guid;
		init_params.presetGUID = preset_guid;
		init_params.encodeWidth = width;
		init_params.encodeHeight = height;
		init_params.darWidth = width;
		init_params.darHeight = height;
		init_params.frameRateNum = fps;
		init_params.frameRateDen = 1;
		init_params.enableEncodeAsync = 0;
		init_params.enablePTD = 1;
		init_params.encodeConfig = &config;
		init_params.tuningInfo = tuning_info;
		if (abgr_input) {
			// 让 NVENC 在内部把 RGB 转 YUV 时按 BT.709 limited range 处理，与旧 P010 路径一致。
			// 该字段位于公共 config 结构中；不支持时驱动会忽略。
			if (hevc) {
				config.encodeCodecConfig.hevcConfig.hevcVUIParameters.videoFormat = (NV_ENC_VUI_VIDEO_FORMAT)1;
			} else {
				config.encodeCodecConfig.h264Config.h264VUIParameters.videoFormat = (NV_ENC_VUI_VIDEO_FORMAT)1;
			}
		}
		size_t in_row_bytes = abgr_input ? static_cast<size_t>(width) * 4 : static_cast<size_t>(width) * (hevc ? 2 : 1);
		input_row_bytes = in_row_bytes;
		input_buffer_bytes = abgr_input ? in_row_bytes * height : (hevc ? in_row_bytes * height * 3 / 2 : in_row_bytes * height * 3 / 2);
		if (!hevc && !abgr_input) {
			input_buffer_bytes = static_cast<size_t>(width) * height * 3 / 2;
		}
		st = api.nvEncInitializeEncoder(session, &init_params);
		if (st != NV_ENC_SUCCESS) {
			const char *msg = api.nvEncGetLastErrorString ? api.nvEncGetLastErrorString(session) : nullptr;
			error = "nvEncInitializeEncoder failed (" + std::to_string((int)st) + ")" +
					(msg ? std::string(": ") + msg : std::string());
			return false;
		}
		for (int i = 0; i < kBufferCount; i++) {
			NV_ENC_CREATE_INPUT_BUFFER create_input{};
			create_input.version = NV_ENC_CREATE_INPUT_BUFFER_VER;
			create_input.width = width;
			create_input.height = height;
			create_input.bufferFmt = format;
			create_input.memoryHeap = NV_ENC_MEMORY_HEAP_SYSMEM_CACHED;
			st = api.nvEncCreateInputBuffer(session, &create_input);
			if (st != NV_ENC_SUCCESS) {
				error = "nvEncCreateInputBuffer failed (" + std::to_string((int)st) + ")";
				return false;
			}
			input_buffers[i] = create_input.inputBuffer;

			NV_ENC_CREATE_BITSTREAM_BUFFER create_bs{};
			create_bs.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
			st = api.nvEncCreateBitstreamBuffer(session, &create_bs);
			if (st != NV_ENC_SUCCESS) {
				error = "nvEncCreateBitstreamBuffer failed (" + std::to_string((int)st) + ")";
				return false;
			}
			bitstream_buffers[i] = create_bs.bitstreamBuffer;
		}
		initialized = true;
		return true;
	}

	bool drain_slot(int slot, std::vector<uint8_t> &out) {
		NV_ENC_LOCK_BITSTREAM lock{};
		lock.version = NV_ENC_LOCK_BITSTREAM_VER;
		lock.outputBitstream = bitstream_buffers[slot];
		lock.doNotWait = false;
		NVENCSTATUS st = api.nvEncLockBitstream(session, &lock);
		if (st != NV_ENC_SUCCESS) {
			return false;
		}
		if (lock.bitstreamSizeInBytes > 0 && lock.bitstreamBufferPtr) {
			const uint8_t *p = static_cast<const uint8_t *>(lock.bitstreamBufferPtr);
			out.insert(out.end(), p, p + lock.bitstreamSizeInBytes);
		}
		st = api.nvEncUnlockBitstream(session, lock.outputBitstream);
		return st == NV_ENC_SUCCESS;
	}

	// 流水线：最多保持 2 帧在飞（submit 当前帧后取回上一帧），让 CPU 填充/提交与 GPU 编码重叠。
	// 由于采用 3 个输入/输出缓冲槽位环形复用，in-flight 帧的槽位不会被覆盖。
	int inflight_count = 0;
	int inflight_oldest = 0;
	bool encode_internal(const uint8_t *data, size_t bytes, std::vector<uint8_t> &out, size_t data_stride) {
		out.clear();
		const auto t0 = std::chrono::steady_clock::now();
		const size_t row_bytes = input_row_bytes;
		const size_t src_stride = data_stride > 0 ? data_stride : row_bytes;
		// 允许 bytes 大于/等于实际所需（例如源 stride 大于行宽时传入整个源缓冲大小）。
		const size_t expected = abgr_input ? static_cast<size_t>(width) * height * 4 : (hevc ? static_cast<size_t>(width) * height * 3 : static_cast<size_t>(width) * height * 3 / 2);
		if (bytes < expected || src_stride < row_bytes) {
			return false;
		}
		NV_ENC_LOCK_INPUT_BUFFER lock_input{};
		lock_input.version = NV_ENC_LOCK_INPUT_BUFFER_VER;
		lock_input.inputBuffer = input_buffers[next_index];
		NVENCSTATUS st = api.nvEncLockInputBuffer(session, &lock_input);
		if (st != NV_ENC_SUCCESS) {
			return false;
		}
		const auto t1 = std::chrono::steady_clock::now();
		uint8_t *dst = static_cast<uint8_t *>(lock_input.bufferDataPtr);
		const uint32_t pitch = lock_input.pitch;
		if (!dst || pitch < row_bytes) {
			api.nvEncUnlockInputBuffer(session, input_buffers[next_index]);
			return false;
		}
		if (abgr_input) {
			// 输入是 RGBA8 源像素，按行拷进 NVENC 的 ABGR 输入缓冲；pitch==row_bytes 时整块一次拷贝。
			if (pitch == row_bytes && src_stride == row_bytes) {
				memcpy(dst, data, row_bytes * height);
			} else {
				for (uint32_t y = 0; y < height; y++) {
					memcpy(dst + static_cast<size_t>(y) * pitch, data + static_cast<size_t>(y) * src_stride, row_bytes);
				}
			}
		} else if (pitch == row_bytes) {
			// 常见的紧密排列（1080p 下 pitch == row_bytes）：Y/UV 两段各一次大块拷贝，
			// 避免 1620 次逐行 memcpy（memcpy 调用本身 + 小尺寸分支开销）。
			const size_t y_bytes = row_bytes * height;
			memcpy(dst, data, y_bytes);
			memcpy(dst + y_bytes, data + y_bytes, y_bytes / 2);
		} else {
			for (uint32_t y = 0; y < height; y++) {
				memcpy(dst + static_cast<size_t>(y) * pitch, data + static_cast<size_t>(y) * row_bytes, row_bytes);
			}
			dst += static_cast<size_t>(pitch) * height;
			const uint8_t *uv_src = data + row_bytes * height;
			for (uint32_t y = 0; y < height / 2; y++) {
				memcpy(dst + static_cast<size_t>(y) * pitch, uv_src + static_cast<size_t>(y) * row_bytes, row_bytes);
			}
		}
		const auto t2 = std::chrono::steady_clock::now();
		st = api.nvEncUnlockInputBuffer(session, input_buffers[next_index]);
		if (st != NV_ENC_SUCCESS) {
			return false;
		}
		const auto t3 = std::chrono::steady_clock::now();

		NV_ENC_PIC_PARAMS pic{};
		pic.version = NV_ENC_PIC_PARAMS_VER;
		pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
		pic.inputBuffer = input_buffers[next_index];
		pic.inputWidth = width;
		pic.inputHeight = height;
		pic.inputPitch = static_cast<uint32_t>(row_bytes);
		pic.outputBitstream = bitstream_buffers[next_index];
		pic.bufferFmt = format;
		pic.inputTimeStamp = timestamp;
		pic.frameIdx = static_cast<uint32_t>(timestamp);
		timestamp++;
		st = api.nvEncEncodePicture(session, &pic);
		const auto t4 = std::chrono::steady_clock::now();
		if (st != NV_ENC_SUCCESS && st != NV_ENC_ERR_NEED_MORE_INPUT) {
			return false;
		}
		const int submitted_index = next_index;
		next_index = (next_index + 1) % kBufferCount;
		if (st == NV_ENC_SUCCESS) {
			if (inflight_count == 0) {
				inflight_oldest = submitted_index;
			}
			inflight_count++;
			// 保持 2 帧在飞：先取回最老的一帧，本帧在 GPU 上继续编码。
			if (inflight_count >= 2) {
				if (!drain_slot(inflight_oldest, out)) {
					return false;
				}
				inflight_oldest = (inflight_oldest + 1) % kBufferCount;
				inflight_count--;
			}
		}
		const auto t5 = std::chrono::steady_clock::now();
		if (prof && prof_frames == 1) {
			std::fprintf(stderr, "[NVENC prof] pitch=%u row_bytes=%zu\n", pitch, row_bytes);
		}
		if (prof) {
			prof_lock_ns += std::chrono::duration_cast<std::chrono::nanoseconds>(t1 - t0).count();
			prof_copy_ns += std::chrono::duration_cast<std::chrono::nanoseconds>(t2 - t1).count();
			prof_unlock_ns += std::chrono::duration_cast<std::chrono::nanoseconds>(t3 - t2).count();
			prof_pic_ns += std::chrono::duration_cast<std::chrono::nanoseconds>(t4 - t3).count();
			prof_drain_ns += std::chrono::duration_cast<std::chrono::nanoseconds>(t5 - t4).count();
			prof_frames++;
		}
		return true;
	}
};

bool nvenc_sdk_is_available() {
	std::string error;
	return load_libs(error);
}

NvencSdkEncoder::NvencSdkEncoder() :
		impl_(new Impl()) {
}

NvencSdkEncoder::~NvencSdkEncoder() {
	Destroy();
	delete impl_;
}

bool NvencSdkEncoder::Initialize(bool hevc, uint32_t width, uint32_t height, uint32_t fps,
		const std::string &preset, const std::string &rate_mode,
		int quality, uint32_t max_bitrate_kbps, std::string &error,
		InputFormat input_format, bool enable_aq) {
	Destroy();
	error.clear();
	const bool want_abgr = input_format == InputFormat::Abgr && !nv_input_force_p010();
	bool ok = impl_->init_internal(hevc, width, height, fps, preset, rate_mode, quality, max_bitrate_kbps, want_abgr, enable_aq, error);
	if (!ok) {
		Destroy();
	}
	return ok;
}

bool NvencSdkEncoder::Encode(const uint8_t *data, size_t bytes, std::vector<uint8_t> &out_packet, size_t stride) {
	out_packet.clear();
	if (!impl_->initialized) {
		return false;
	}
	return impl_->encode_internal(data, bytes, out_packet, stride);
}

bool NvencSdkEncoder::UsesAbgrInput() const {
	return impl_ != nullptr && impl_->initialized && impl_->abgr_input;
}

bool NvencSdkEncoder::BindThread() {
	if (impl_ == nullptr || impl_->ctx == nullptr) {
		return impl_ != nullptr;
	}
	return impl_->push_ctx();
}

void NvencSdkEncoder::UnbindThread() {
	if (impl_ != nullptr && impl_->ctx != nullptr) {
		impl_->pop_ctx();
	}
}

bool NvencSdkEncoder::Finish(std::vector<uint8_t> &out_packet) {
	out_packet.clear();
	if (!impl_->initialized) {
		return false;
	}
	NV_ENC_PIC_PARAMS pic{};
	pic.version = NV_ENC_PIC_PARAMS_VER;
	pic.encodePicFlags = NV_ENC_PIC_FLAG_EOS;
	NVENCSTATUS st = impl_->api.nvEncEncodePicture(impl_->session, &pic);
	if (st != NV_ENC_SUCCESS && st != NV_ENC_ERR_NEED_MORE_INPUT) {
		return false;
	}
	// 流水线延迟：按提交顺序取回仍在飞的帧（正常只剩最后一帧）。
	while (impl_->inflight_count > 0) {
		if (!impl_->drain_slot(impl_->inflight_oldest, out_packet)) {
			return false;
		}
		impl_->inflight_oldest = (impl_->inflight_oldest + 1) % Impl::kBufferCount;
		impl_->inflight_count--;
	}
	return true;
}

void NvencSdkEncoder::Destroy() {
	if (!impl_) {
		return;
	}
	if (impl_->ctx) {
		// Destroy() 可能在初始化线程（已 Unbind）或关闭线程上调用，确保上下文在该线程 current。
		impl_->push_ctx();
	}
	if (impl_->prof && impl_->prof_frames > 0 && std::getenv("GDFF_NV_PROF")) {
		const double n = static_cast<double>(impl_->prof_frames);
		std::fprintf(stderr, "[NVENC prof] frames=%.0f lock_input=%.3f ms copy=%.3f ms unlock_input=%.3f ms encode_picture=%.3f ms drain_lockbs=%.3f ms (per frame)\n",
				n, impl_->prof_lock_ns / 1e6 / n, impl_->prof_copy_ns / 1e6 / n, impl_->prof_unlock_ns / 1e6 / n, impl_->prof_pic_ns / 1e6 / n, impl_->prof_drain_ns / 1e6 / n);
	}
	if (impl_->ctx) {
		impl_->release_nvenc_resources();
		if (p_cuCtxDestroy) {
			p_cuCtxDestroy(impl_->ctx);
		}
		impl_->ctx = nullptr;
	} else if (impl_->api_ready) {
		impl_->release_nvenc_resources();
	}
	impl_->initialized = false;
	impl_->api_ready = false;
	impl_->next_index = 0;
	impl_->timestamp = 0;
	impl_->inflight_count = 0;
	impl_->inflight_oldest = 0;
}

bool NvencSdkEncoder::IsHevc() const {
	return impl_->hevc;
}

uint32_t NvencSdkEncoder::Width() const {
	return impl_->width;
}

uint32_t NvencSdkEncoder::Height() const {
	return impl_->height;
}
