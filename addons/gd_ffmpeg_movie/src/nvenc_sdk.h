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
	// preset: p4/p5/p6/p7；rate_mode: "vbr" 或 "cqp"；
	// quality: VBR 的 targetQuality 或 CQP 的 QP；max_bitrate_kbps 仅 VBR 生效。
	bool Initialize(bool hevc, uint32_t width, uint32_t height, uint32_t fps,
			const std::string &preset, const std::string &rate_mode,
			int quality, uint32_t max_bitrate_kbps, std::string &error);
	// 输入：半平面 NV12（8bit，W*H*3/2 字节）或 P010（10bit，W*H*3 字节）。
	// 输出：当前帧编码出的 Annex B 码流（可能为空，正常无延迟时每帧一包）。
	bool Encode(const uint8_t *semiplanar, size_t bytes, std::vector<uint8_t> &out_packet);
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
