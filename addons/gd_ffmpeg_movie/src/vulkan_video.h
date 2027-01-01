// Vulkan Video (HEVC Main10) 零拷贝编码器：在 Godot 渲染线程上以 driver callback
// 插入 compute shader（RGBA8 -> P010，BT.709 limited），结果写入自建 P010 VkImage，
// 再交给内嵌 FFmpeg (hevc_vulkan，外部 VkDevice) 在独立 video queue 上编码，
// 输出 Annex-B 码流给写线程的 SdkStreamMuxer。全部 Vulkan 对象共享 Godot 的 VkDevice。
#ifndef GDFF_VULKAN_VIDEO_H
#define GDFF_VULKAN_VIDEO_H

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

struct AVBufferRef;
struct AVBufferPool;
struct AVCodecContext;
struct AVPacket;
struct AVFrame;
struct AVVkFrame;

namespace gdff_vulkan {

// 由扩展（gd_ffmpeg_movie.cpp）提供的 Godot 引擎访问钩子。
// 全部回调都只在 Godot 渲染线程上被调用。
struct Host {
	void *user = nullptr;
	// what: 0=VkDevice, 1=VkPhysicalDevice, 2=VkInstance, 3=main queue family index
	uint64_t (*get_device_handle)(void *p_user, int64_t p_what) = nullptr;
	uint64_t (*get_viewport_image)(void *p_user) = nullptr; // 当前主视口 VkImage
	uint64_t (*get_viewport_vkformat)(void *p_user) = nullptr; // 当前主视口 VkFormat（RD 视图格式）
	uint64_t (*get_viewport_size)(void *p_user) = nullptr; // (width << 32) | height
	void (*get_enabled_extensions)(void *p_user, std::vector<std::string> &r_out) = nullptr;
	void (*timeline_signal)(void *p_user, int64_t p_semaphore, int64_t p_value) = nullptr;
	void (*timeline_wait)(void *p_user, int64_t p_semaphore, int64_t p_value) = nullptr;
	// 把回调插入下一帧 RDG 的 driver callback（usage=13 TEXTURE_SAMPLE；RID 由 host 侧取）
	void (*add_driver_callback)(void *p_user, int64_t p_callback, int64_t p_userdata, int64_t p_usage) = nullptr;
};

class VulkanVideoEncoder {
public:
	VulkanVideoEncoder();
	~VulkanVideoEncoder();

	// 必须在渲染线程调用（通过 RenderingServer::call_on_render_thread）。
	// p_quality_level: Vulkan Video qualityLevel [0..6]；-1 表示按 p_quality01 (0..1) 自动映射。
	// p_async_depth: FFmpeg hevc_vulkan 编码队列深度（>=1，默认 2）。
	bool init_render_thread(const Host &p_host, int p_width, int p_height, uint32_t p_fps,
			int p_bitrate_kbps, double p_quality01, int p_quality_level, int p_async_depth, std::string &r_error);
	// 每帧在渲染线程调用：从池取 AVVkFrame，插入 driver callback 与 timeline 同步。
	bool submit_frame_render_thread(int64_t p_pts, std::string &r_error);
	// 释放全部 Vulkan + FFmpeg 资源（渲染线程）。
	void cleanup_render_thread();

	// 写线程：阻塞等待下一帧（返回 nullptr 表示已无更多帧可编码）。
	AVFrame *take_frame();
	// 写线程：通知不再有帧到达（唤醒 take_frame）。
	void finish_frames();
	// 写线程：送入一帧并取回所有可用 Annex-B 码流包；返回 false 表示致命错误。
	bool encode_frame(AVFrame *p_frame, std::deque<AVPacket *> &r_packets, std::string &r_error);
	// 写线程：flush 编码器并取回剩余码流包。
	bool flush(std::deque<AVPacket *> &r_packets, std::string &r_error);

	bool active() const { return initialized_; }
	int pending_callbacks() const { return pending_callbacks_.load(); }
	uint32_t frames_submitted() const { return frame_index_; }
	AVCodecContext *codec_ctx() const { return codec_ctx_; }
	int quality_level() const { return quality_level_; }
	int async_depth() const { return async_depth_; }

	// 引擎 RDD::CommandBufferID 是带用户定义拷贝构造的非平凡 8 字节结构体（Itanium ABI 下按隐藏引用传递）。
	// 这里用同构结构体按值接收，p_cmd_buffer.id 即引擎 CommandBufferInfo*（首成员为 VkCommandBuffer）。
	struct GdfCommandBufferID {
		uint64_t id = 0;
		GdfCommandBufferID() = default;
		GdfCommandBufferID(const GdfCommandBufferID &p_other) : id(p_other.id) {}
		explicit GdfCommandBufferID(uint64_t p_id) : id(p_id) {}
	};
	static void _gpu_convert_callback(void *p_driver, GdfCommandBufferID p_cmd_buffer, void *p_userdata);

private:
	struct VulkanState;
	struct FrameEntry;

	bool _init_vulkan(std::string &r_error);
	bool _init_ffmpeg(std::string &r_error);
	void _cleanup_ffmpeg();
	void _cleanup_vulkan();
	void _record_convert(uint64_t p_cmd_buffer, FrameEntry *p_entry);
	AVBufferRef *_alloc_entry();
	void _free_entry(FrameEntry *p_entry);
	static bool _find_memory_type(const void *p_mem_props, uint32_t p_type_filter, uint32_t p_flags, uint32_t &r_index);
	static void _frame_free_cb(void *p_opaque, uint8_t *p_data);
	void _drain_packets(std::deque<AVPacket *> &r_packets, std::string &r_error, bool &r_ok, bool &r_eof);

	Host host_;
	VulkanState *vk_ = nullptr;

	int width_ = 0;
	int height_ = 0;
	uint32_t fps_ = 0;
	int bitrate_kbps_ = 0;
	double quality01_ = 1.0;
	int quality_level_ = 0;
	int async_depth_ = 2;

	AVBufferRef *hw_dev_ = nullptr;
	AVBufferRef *hw_frames_ = nullptr;
	AVBufferPool *pool_ = nullptr;
	AVCodecContext *codec_ctx_ = nullptr;
	AVPacket *pkt_scratch_ = nullptr;

	std::unordered_map<uint64_t, FrameEntry *> entries_; // key = (uint64_t)VkImage

	std::mutex frames_mutex_;
	std::condition_variable frames_cv_;
	std::deque<AVFrame *> pending_frames_;
	bool finish_requested_ = false;

	bool initialized_ = false;
	bool eof_ = false;
	uint32_t frame_index_ = 0;
	std::atomic<int> pending_callbacks_{ 0 };
};

} // namespace gdff_vulkan

#endif
