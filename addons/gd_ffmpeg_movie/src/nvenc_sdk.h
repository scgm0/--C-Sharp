// 直连 NVIDIA NVENC SDK 的 H.264/HEVC 编码器（参考 OBS obs-nvenc 的调用方式自行实现）。
// 只负责把半平面帧编码为 Annex B 码流；封装由外部 FFmpeg 子进程完成。
#pragma once

#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

bool nvenc_sdk_is_available();

class NvencSdkEncoder {
public:
	// 输入格式。Auto 保持旧行为：HEVC 用 P010、H.264 用 NV12。
	// Abgr：让 NVENC 直接接受 RGBA8 源像素（内存布局与 Godot 的 RGBA8 一致，
	// NV_ENC_BUFFER_FORMAT_ABGR），RGB→YUV 转换由 GPU 编码器内部完成。
	enum class InputFormat {
		Auto,
		Abgr,
	};
	// preset: p4/p5/p6/p7；rate_mode: "vbr" 或 "cqp"；
	// quality: VBR 的 targetQuality 或 CQP 的 QP；max_bitrate_kbps 仅 VBR 生效。
	// enable_aq：是否启用 NVENC 空间自适应量化（spatial AQ）。关闭可显著降低编码耗时
	// （1080p60 HEVC 实测约快 15~20%），代价是码率/体积略增、画质略降。
	bool Initialize(bool hevc, uint32_t width, uint32_t height, uint32_t fps,
			const std::string &preset, const std::string &rate_mode,
			int quality, uint32_t max_bitrate_kbps, std::string &error,
			InputFormat input_format = InputFormat::Auto, bool enable_aq = true);
	// 输入：半平面 NV12（8bit，W*H*3/2 字节）、P010（10bit，W*H*3 字节），
	// 或 InputFormat::Abgr 时的 RGBA8（W*H*4 字节，行紧密排列或 stride=p_stride）。
	// 输出：当前帧编码出的 Annex B 码流（可能为空，正常无延迟时每帧一包）。
	bool Encode(const uint8_t *data, size_t bytes, std::vector<uint8_t> &out_packet, size_t stride = 0);
	// 输入格式是否为 ABGR（RGBA8 源像素直供）。
	bool UsesAbgrInput() const;
	// 在最终使用编码器的线程上调用一次，把初始化时创建的 CUDA 上下文设为该线程 current。
	bool BindThread();
	// 在当前线程弹出该 CUDA 上下文（如初始化线程在把编码器交给写线程之前）。
	void UnbindThread();
	// 冲刷编码器（EOS）。
	bool Finish(std::vector<uint8_t> &out_packet);
	void Destroy();
	bool IsHevc() const;
	uint32_t Width() const;
	uint32_t Height() const;

	NvencSdkEncoder();
	~NvencSdkEncoder();
	NvencSdkEncoder(const NvencSdkEncoder &) = delete;
	NvencSdkEncoder &operator=(const NvencSdkEncoder &) = delete;

private:
	struct Impl;
	Impl *impl_ = nullptr;
};
