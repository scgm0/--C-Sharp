// Vulkan Video (HEVC Main10) 零拷贝编码器实现。
// 见 vulkan_video.h 的总体说明。所有 Vulkan 对象共享 Godot 的 VkDevice，
// 转换命令通过引擎的 driver callback 直接录制到 Godot 的 graphics 命令缓冲里；
// 编码由 FFmpeg 的 hevc_vulkan 在独立的 video encode queue（family 4）上完成。
#include "vulkan_video.h"
#include <deque>

#include "vulkan_convert_spv.h"

#include <vulkan/vulkan.h>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/buffer.h>
#include <libavutil/error.h>
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_vulkan.h>
#include <libavutil/mem.h>
#include <libavutil/opt.h>
#include <libavutil/pixfmt.h>
}

#include <cstdlib>
#include <cstring>
#include <dlfcn.h>
#include <pthread.h>

namespace gdff_vulkan {

namespace {
const char *av_err_str(int p_err) {
	static thread_local char buf[AV_ERROR_MAX_STRING_SIZE];
	av_strerror(p_err, buf, sizeof(buf));
	return buf;
}
} // namespace

struct VulkanVideoEncoder::FrameEntry {
	VulkanVideoEncoder *owner = nullptr;
	AVVkFrame *vkf = nullptr;
	VkImage image = VK_NULL_HANDLE;
	VkDeviceMemory img_mem = VK_NULL_HANDLE;
	VkBuffer ybuf = VK_NULL_HANDLE;
	VkDeviceMemory ymem = VK_NULL_HANDLE;
	VkBuffer uvbuf = VK_NULL_HANDLE;
	VkDeviceMemory uvmem = VK_NULL_HANDLE;
	VkDescriptorSet dset = VK_NULL_HANDLE;
	bool pending = false;
};

void VulkanVideoEncoder::_gpu_convert_callback(void *p_driver, GdfCommandBufferID p_cmd_buffer, void *p_userdata) {
	(void)p_driver;
	FrameEntry *e = static_cast<FrameEntry *>(p_userdata);
	if (e == nullptr || e->owner == nullptr) {
		return;
	}
	e->owner->_record_convert(p_cmd_buffer.id, e);
}


struct VulkanVideoEncoder::VulkanState {
	void *lib = nullptr;
	PFN_vkGetInstanceProcAddr gipa = nullptr;
	PFN_vkGetDeviceProcAddr gdpa = nullptr;
	PFN_vkCreateImage CreateImage = nullptr;
	PFN_vkDestroyImage DestroyImage = nullptr;
	PFN_vkGetImageMemoryRequirements GetImageMemoryRequirements = nullptr;
	PFN_vkBindImageMemory BindImageMemory = nullptr;
	PFN_vkCreateImageView CreateImageView = nullptr;
	PFN_vkDestroyImageView DestroyImageView = nullptr;
	PFN_vkCreateBuffer CreateBuffer = nullptr;
	PFN_vkDestroyBuffer DestroyBuffer = nullptr;
	PFN_vkGetBufferMemoryRequirements GetBufferMemoryRequirements = nullptr;
	PFN_vkBindBufferMemory BindBufferMemory = nullptr;
	PFN_vkAllocateMemory AllocateMemory = nullptr;
	PFN_vkFreeMemory FreeMemory = nullptr;
	PFN_vkCreateSemaphore CreateSemaphore = nullptr;
	PFN_vkDestroySemaphore DestroySemaphore = nullptr;
	PFN_vkCreateSampler CreateSampler = nullptr;
	PFN_vkDestroySampler DestroySampler = nullptr;
	PFN_vkCreateShaderModule CreateShaderModule = nullptr;
	PFN_vkDestroyShaderModule DestroyShaderModule = nullptr;
	PFN_vkCreateDescriptorSetLayout CreateDescriptorSetLayout = nullptr;
	PFN_vkDestroyDescriptorSetLayout DestroyDescriptorSetLayout = nullptr;
	PFN_vkCreateDescriptorPool CreateDescriptorPool = nullptr;
	PFN_vkDestroyDescriptorPool DestroyDescriptorPool = nullptr;
	PFN_vkAllocateDescriptorSets AllocateDescriptorSets = nullptr;
	PFN_vkUpdateDescriptorSets UpdateDescriptorSets = nullptr;
	PFN_vkCreatePipelineLayout CreatePipelineLayout = nullptr;
	PFN_vkDestroyPipelineLayout DestroyPipelineLayout = nullptr;
	PFN_vkCreateComputePipelines CreateComputePipelines = nullptr;
	PFN_vkDestroyPipeline DestroyPipeline = nullptr;
	PFN_vkCmdPipelineBarrier CmdPipelineBarrier = nullptr;
	PFN_vkCmdBindPipeline CmdBindPipeline = nullptr;
	PFN_vkCmdBindDescriptorSets CmdBindDescriptorSets = nullptr;
	PFN_vkCmdPushConstants CmdPushConstants = nullptr;
	PFN_vkCmdDispatch CmdDispatch = nullptr;
	PFN_vkCmdCopyBufferToImage CmdCopyBufferToImage = nullptr;
	PFN_vkWaitSemaphores WaitSemaphores = nullptr;
	PFN_vkGetPhysicalDeviceQueueFamilyProperties2 GetPhysicalDeviceQueueFamilyProperties2 = nullptr;
	PFN_vkGetDeviceQueue GetDeviceQueue = nullptr;
	PFN_vkGetPhysicalDeviceMemoryProperties GetPhysicalDeviceMemoryProperties = nullptr;

	VkInstance inst = VK_NULL_HANDLE;
	VkPhysicalDevice pdev = VK_NULL_HANDLE;
	VkDevice dev = VK_NULL_HANDLE;
	VkPhysicalDeviceMemoryProperties mp{};
	uint32_t gfx_fam = 0;
	uint32_t video_fam = 0;

	VkDescriptorSetLayout dsl = VK_NULL_HANDLE;
	VkPipelineLayout pl = VK_NULL_HANDLE;
	VkPipeline pipe = VK_NULL_HANDLE;
	VkDescriptorPool dpool = VK_NULL_HANDLE;
	VkSampler sampler = VK_NULL_HANDLE;
	VkImageView src_view = VK_NULL_HANDLE;
	VkImage src_image = VK_NULL_HANDLE;
	VkFormat src_format = VK_FORMAT_UNDEFINED;
	// 当 Godot 重建主视口纹理（VkImage 变化）时，旧视图/旧图的 descriptor 更新排队延迟回收。
	std::deque<VkImageView> retired_views;
	std::deque<VkImage> retired_images;

	// 传给 FFmpeg 外部设备上下文的数据，必须在 FFmpeg 全部释放前保持有效。
	std::vector<std::string> dev_ext_strs;
	std::vector<const char *> dev_ext_ptrs;
	VkPhysicalDeviceFeatures2 f2{};
	VkPhysicalDeviceVulkan12Features f12{};
	VkPhysicalDeviceVulkan13Features f13{};
};

VulkanVideoEncoder::VulkanVideoEncoder() {}

VulkanVideoEncoder::~VulkanVideoEncoder() {
	if (vk_ != nullptr) {
		_cleanup_vulkan();
	}
}

bool VulkanVideoEncoder::_find_memory_type(const void *p_mem_props, uint32_t p_type_filter, uint32_t p_flags, uint32_t &r_index) {
	const VkPhysicalDeviceMemoryProperties *mp = static_cast<const VkPhysicalDeviceMemoryProperties *>(p_mem_props);
	for (uint32_t i = 0; i < mp->memoryTypeCount; ++i) {
		if ((p_type_filter & (1u << i)) != 0 && (mp->memoryTypes[i].propertyFlags & p_flags) == p_flags) {
			r_index = i;
			return true;
		}
	}
	return false;
}

bool VulkanVideoEncoder::init_render_thread(const Host &p_host, int p_width, int p_height, uint32_t p_fps,
		int p_bitrate_kbps, double p_quality01, int p_quality_level, int p_async_depth, std::string &r_error) {
	if (initialized_) {
		r_error = "already initialized";
		return false;
	}
	host_ = p_host;
	width_ = p_width;
	height_ = p_height;
	fps_ = p_fps;
	bitrate_kbps_ = p_bitrate_kbps;
	quality01_ = p_quality01;
	async_depth_ = p_async_depth < 1 ? 1 : p_async_depth;
	if ((width_ & 1) != 0 || (height_ & 1) != 0 || width_ < 64 || height_ < 64) {
		r_error = "invalid dimensions for Vulkan Video";
		return false;
	}
	// Vulkan Video qualityLevel [0..6]（越大质量越高/越慢）。
	// 优先顺序：GDFF_VK_QUALITY 环境变量 > 显式 p_quality_level（>=0）> 由 video_quality(0..1) 线性映射。
	if (p_quality_level >= 0) {
		quality_level_ = p_quality_level;
	} else {
		quality_level_ = int(quality01_ * 6.0 + 0.5);
	}
	if (quality_level_ < 0) {
		quality_level_ = 0;
	} else if (quality_level_ > 6) {
		quality_level_ = 6;
	}
	if (const char *q_env = std::getenv("GDFF_VK_QUALITY")) {
		int q = std::atoi(q_env);
		if (q >= 0 && q <= 7) {
			quality_level_ = q;
		}
	}
	if (const char *d_env = std::getenv("GDFF_VK_ASYNC_DEPTH")) {
		int d = std::atoi(d_env);
		if (d >= 1 && d <= 8) {
			async_depth_ = d;
		}
	}

	if (!_init_vulkan(r_error)) {
		_cleanup_vulkan();
		return false;
	}
	if (!_init_ffmpeg(r_error)) {
		_cleanup_ffmpeg();
		_cleanup_vulkan();
		return false;
	}
	initialized_ = true;
	return true;
}

bool VulkanVideoEncoder::_init_vulkan(std::string &r_error) {
	vk_ = new VulkanState();
	vk_->lib = dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
	if (vk_->lib == nullptr) {
		r_error = "failed to dlopen libvulkan.so.1";
		return false;
	}
	vk_->gipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(dlsym(vk_->lib, "vkGetInstanceProcAddr"));
	if (vk_->gipa == nullptr) {
		r_error = "failed to resolve vkGetInstanceProcAddr";
		return false;
	}

	vk_->dev = reinterpret_cast<VkDevice>(uintptr_t(host_.get_device_handle(host_.user, 0)));
	vk_->pdev = reinterpret_cast<VkPhysicalDevice>(uintptr_t(host_.get_device_handle(host_.user, 1)));
	vk_->inst = reinterpret_cast<VkInstance>(uintptr_t(host_.get_device_handle(host_.user, 2)));
	vk_->gfx_fam = uint32_t(host_.get_device_handle(host_.user, 3));
	if (vk_->dev == VK_NULL_HANDLE || vk_->pdev == VK_NULL_HANDLE || vk_->inst == VK_NULL_HANDLE) {
		r_error = "failed to get Godot Vulkan device handles";
		return false;
	}

	vk_->gdpa = reinterpret_cast<PFN_vkGetDeviceProcAddr>(vk_->gipa(vk_->inst, "vkGetDeviceProcAddr"));
	if (vk_->gdpa == nullptr) {
		r_error = "failed to resolve vkGetDeviceProcAddr";
		return false;
	}
#define GDFF_LOAD_DEV(pfn, name)                                                        \
	do {                                                                                \
		vk_->pfn = reinterpret_cast<decltype(vk_->pfn)>(vk_->gdpa(vk_->dev, "vk" name)); \
		if (vk_->pfn == nullptr) {                                                      \
			r_error = std::string("failed to load Vulkan function vk") + name;          \
			return false;                                                               \
		}                                                                               \
	} while (0)
	GDFF_LOAD_DEV(CreateImage, "CreateImage");
	GDFF_LOAD_DEV(DestroyImage, "DestroyImage");
	GDFF_LOAD_DEV(GetImageMemoryRequirements, "GetImageMemoryRequirements");
	GDFF_LOAD_DEV(BindImageMemory, "BindImageMemory");
	GDFF_LOAD_DEV(CreateImageView, "CreateImageView");
	GDFF_LOAD_DEV(DestroyImageView, "DestroyImageView");
	GDFF_LOAD_DEV(CreateBuffer, "CreateBuffer");
	GDFF_LOAD_DEV(DestroyBuffer, "DestroyBuffer");
	GDFF_LOAD_DEV(GetBufferMemoryRequirements, "GetBufferMemoryRequirements");
	GDFF_LOAD_DEV(BindBufferMemory, "BindBufferMemory");
	GDFF_LOAD_DEV(AllocateMemory, "AllocateMemory");
	GDFF_LOAD_DEV(FreeMemory, "FreeMemory");
	GDFF_LOAD_DEV(CreateSemaphore, "CreateSemaphore");
	GDFF_LOAD_DEV(DestroySemaphore, "DestroySemaphore");
	GDFF_LOAD_DEV(CreateSampler, "CreateSampler");
	GDFF_LOAD_DEV(DestroySampler, "DestroySampler");
	GDFF_LOAD_DEV(CreateShaderModule, "CreateShaderModule");
	GDFF_LOAD_DEV(DestroyShaderModule, "DestroyShaderModule");
	GDFF_LOAD_DEV(CreateDescriptorSetLayout, "CreateDescriptorSetLayout");
	GDFF_LOAD_DEV(DestroyDescriptorSetLayout, "DestroyDescriptorSetLayout");
	GDFF_LOAD_DEV(CreateDescriptorPool, "CreateDescriptorPool");
	GDFF_LOAD_DEV(DestroyDescriptorPool, "DestroyDescriptorPool");
	GDFF_LOAD_DEV(AllocateDescriptorSets, "AllocateDescriptorSets");
	GDFF_LOAD_DEV(UpdateDescriptorSets, "UpdateDescriptorSets");
	GDFF_LOAD_DEV(CreatePipelineLayout, "CreatePipelineLayout");
	GDFF_LOAD_DEV(DestroyPipelineLayout, "DestroyPipelineLayout");
	GDFF_LOAD_DEV(CreateComputePipelines, "CreateComputePipelines");
	GDFF_LOAD_DEV(DestroyPipeline, "DestroyPipeline");
	GDFF_LOAD_DEV(CmdPipelineBarrier, "CmdPipelineBarrier");
	GDFF_LOAD_DEV(CmdBindPipeline, "CmdBindPipeline");
	GDFF_LOAD_DEV(CmdBindDescriptorSets, "CmdBindDescriptorSets");
	GDFF_LOAD_DEV(CmdPushConstants, "CmdPushConstants");
	GDFF_LOAD_DEV(CmdDispatch, "CmdDispatch");
	GDFF_LOAD_DEV(CmdCopyBufferToImage, "CmdCopyBufferToImage");
	GDFF_LOAD_DEV(WaitSemaphores, "WaitSemaphores");
#undef GDFF_LOAD_DEV
	vk_->GetPhysicalDeviceQueueFamilyProperties2 = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties2>(vk_->gipa(vk_->inst, "vkGetPhysicalDeviceQueueFamilyProperties2"));
	vk_->GetDeviceQueue = reinterpret_cast<PFN_vkGetDeviceQueue>(vk_->gipa(vk_->inst, "vkGetDeviceQueue"));
	vk_->GetPhysicalDeviceMemoryProperties = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(vk_->gipa(vk_->inst, "vkGetPhysicalDeviceMemoryProperties"));
	if (vk_->GetPhysicalDeviceQueueFamilyProperties2 == nullptr || vk_->GetDeviceQueue == nullptr || vk_->GetPhysicalDeviceMemoryProperties == nullptr) {
		r_error = "failed to load Vulkan instance functions";
		return false;
	}
	vk_->GetPhysicalDeviceMemoryProperties(vk_->pdev, &vk_->mp);

	// 查找支持 H.265 encode 的 video queue family。
	uint32_t fam_count = 0;
	vk_->GetPhysicalDeviceQueueFamilyProperties2(vk_->pdev, &fam_count, nullptr);
	std::vector<VkQueueFamilyProperties2> fam2(fam_count);
	std::vector<VkQueueFamilyVideoPropertiesKHR> fam_vid(fam_count);
	for (uint32_t i = 0; i < fam_count; ++i) {
		fam2[i].sType = VK_STRUCTURE_TYPE_QUEUE_FAMILY_PROPERTIES_2;
		fam2[i].pNext = &fam_vid[i];
		fam_vid[i].sType = VK_STRUCTURE_TYPE_QUEUE_FAMILY_VIDEO_PROPERTIES_KHR;
		fam_vid[i].pNext = nullptr;
	}
	vk_->GetPhysicalDeviceQueueFamilyProperties2(vk_->pdev, &fam_count, fam2.data());
	bool found_video = false;
	for (uint32_t i = 0; i < fam_count; ++i) {
		if ((fam2[i].queueFamilyProperties.queueFlags & VK_QUEUE_VIDEO_ENCODE_BIT_KHR) != 0 &&
				(fam_vid[i].videoCodecOperations & VK_VIDEO_CODEC_OPERATION_ENCODE_H265_BIT_KHR) != 0) {
			vk_->video_fam = i;
			found_video = true;
			break;
		}
	}
	if (!found_video) {
		r_error = "no Vulkan video encode queue family supporting H.265";
		return false;
	}
	VkQueue vq = VK_NULL_HANDLE;
	vk_->GetDeviceQueue(vk_->dev, vk_->video_fam, 0, &vq);
	if (vq == VK_NULL_HANDLE) {
		r_error = "vkGetDeviceQueue returned null for video family";
		return false;
	}

	// 当前主视口源图像（RGBA8）与尺寸校验。
	vk_->src_image = reinterpret_cast<VkImage>(uintptr_t(host_.get_viewport_image(host_.user)));
	vk_->src_format = VkFormat(host_.get_viewport_vkformat(host_.user));
	const uint64_t vp_size = host_.get_viewport_size(host_.user);
	const int vp_w = int(vp_size >> 32);
	const int vp_h = int(vp_size & 0xffffffffu);
	if (vk_->src_image == VK_NULL_HANDLE) {
		r_error = "no main viewport texture";
		return false;
	}
	if (vp_w != width_ || vp_h != height_) {
		r_error = "viewport size " + std::to_string(vp_w) + "x" + std::to_string(vp_h) + " does not match movie size " + std::to_string(width_) + "x" + std::to_string(height_);
		return false;
	}
	if (vk_->src_format != VK_FORMAT_R8G8B8A8_UNORM) {
		r_error = "unsupported viewport texture format " + std::to_string(int(vk_->src_format)) + " (only R8G8B8A8_UNORM supported)";
		return false;
	}

	// 源图像视图 + sampler。
	{
		VkImageViewCreateInfo vi{};
		vi.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
		vi.image = vk_->src_image;
		vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
		vi.format = vk_->src_format;
		vi.components = { VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY };
		vi.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
		VkResult vr = vk_->CreateImageView(vk_->dev, &vi, nullptr, &vk_->src_view);
		if (vr != VK_SUCCESS) {
			r_error = "CreateImageView(src) failed: " + std::to_string(int(vr));
			return false;
		}
	}
	{
		VkSamplerCreateInfo si{};
		si.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO;
		si.magFilter = VK_FILTER_NEAREST;
		si.minFilter = VK_FILTER_NEAREST;
		si.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
		si.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
		si.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
		VkResult vr = vk_->CreateSampler(vk_->dev, &si, nullptr, &vk_->sampler);
		if (vr != VK_SUCCESS) {
			r_error = "CreateSampler failed: " + std::to_string(int(vr));
			return false;
		}
	}
	{
		VkDescriptorSetLayoutBinding b[3]{};
		b[0].binding = 0;
		b[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
		b[0].descriptorCount = 1;
		b[0].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
		b[1].binding = 1;
		b[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
		b[1].descriptorCount = 1;
		b[1].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
		b[2].binding = 2;
		b[2].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
		b[2].descriptorCount = 1;
		b[2].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
		VkDescriptorSetLayoutCreateInfo di{};
		di.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
		di.bindingCount = 3;
		di.pBindings = b;
		VkResult vr = vk_->CreateDescriptorSetLayout(vk_->dev, &di, nullptr, &vk_->dsl);
		if (vr != VK_SUCCESS) {
			r_error = "CreateDescriptorSetLayout failed: " + std::to_string(int(vr));
			return false;
		}
	}
	{
		VkPushConstantRange pcr{};
		pcr.stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
		pcr.offset = 0;
		pcr.size = 8;
		VkPipelineLayoutCreateInfo pi{};
		pi.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
		pi.setLayoutCount = 1;
		pi.pSetLayouts = &vk_->dsl;
		pi.pushConstantRangeCount = 1;
		pi.pPushConstantRanges = &pcr;
		VkResult vr = vk_->CreatePipelineLayout(vk_->dev, &pi, nullptr, &vk_->pl);
		if (vr != VK_SUCCESS) {
			r_error = "CreatePipelineLayout failed: " + std::to_string(int(vr));
			return false;
		}
	}
	{
		VkShaderModuleCreateInfo smi{};
		smi.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
		smi.codeSize = g_vk_convert_spv_size;
		smi.pCode = reinterpret_cast<const uint32_t *>(g_vk_convert_spv);
		VkShaderModule mod = VK_NULL_HANDLE;
		VkResult vr = vk_->CreateShaderModule(vk_->dev, &smi, nullptr, &mod);
		if (vr != VK_SUCCESS) {
			r_error = "CreateShaderModule failed: " + std::to_string(int(vr));
			return false;
		}
		VkComputePipelineCreateInfo cpi{};
		cpi.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO;
		cpi.stage.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
		cpi.stage.stage = VK_SHADER_STAGE_COMPUTE_BIT;
		cpi.stage.module = mod;
		cpi.stage.pName = "main";
		cpi.layout = vk_->pl;
		vr = vk_->CreateComputePipelines(vk_->dev, VK_NULL_HANDLE, 1, &cpi, nullptr, &vk_->pipe);
		vk_->DestroyShaderModule(vk_->dev, mod, nullptr);
		if (vr != VK_SUCCESS) {
			r_error = "CreateComputePipelines failed: " + std::to_string(int(vr));
			return false;
		}
	}
	{
		const uint32_t max_sets = 256;
		VkDescriptorPoolSize ps[2]{};
		ps[0].type = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
		ps[0].descriptorCount = max_sets;
		ps[1].type = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
		ps[1].descriptorCount = max_sets * 2;
		VkDescriptorPoolCreateInfo dpi{};
		dpi.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
		dpi.maxSets = max_sets;
		dpi.poolSizeCount = 2;
		dpi.pPoolSizes = ps;
		VkResult vr = vk_->CreateDescriptorPool(vk_->dev, &dpi, nullptr, &vk_->dpool);
		if (vr != VK_SUCCESS) {
			r_error = "CreateDescriptorPool failed: " + std::to_string(int(vr));
			return false;
		}
	}
	return true;
}

bool VulkanVideoEncoder::_init_ffmpeg(std::string &r_error) {
	// 设备扩展列表（来自 Godot 已启用的设备扩展）。
	vk_->dev_ext_strs.clear();
	if (host_.get_enabled_extensions != nullptr) {
		host_.get_enabled_extensions(host_.user, vk_->dev_ext_strs);
	}
	vk_->dev_ext_ptrs.clear();
	for (const std::string &s : vk_->dev_ext_strs) {
		if (!s.empty()) {
			vk_->dev_ext_ptrs.push_back(s.c_str());
		}
	}
	auto has_ext = [&](const char *p_name) -> bool {
		for (const std::string &s : vk_->dev_ext_strs) {
			if (s == p_name) {
				return true;
			}
		}
		return false;
	};
	if (!has_ext(VK_KHR_VIDEO_QUEUE_EXTENSION_NAME) || !has_ext(VK_KHR_VIDEO_ENCODE_QUEUE_EXTENSION_NAME) ||
			!has_ext(VK_KHR_VIDEO_ENCODE_H265_EXTENSION_NAME) || !has_ext(VK_KHR_VIDEO_MAINTENANCE_1_EXTENSION_NAME)) {
		r_error = "Godot Vulkan device does not have the required VK_KHR video extensions enabled";
		return false;
	}

	// 外部 device context。
	AVBufferRef *hw = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_VULKAN);
	if (hw == nullptr) {
		r_error = "av_hwdevice_ctx_alloc(VULKAN) failed";
		return false;
	}
	AVHWDeviceContext *hdc = reinterpret_cast<AVHWDeviceContext *>(hw->data);
	AVVulkanDeviceContext *dc = reinterpret_cast<AVVulkanDeviceContext *>(hdc->hwctx);
	std::memset(dc, 0, sizeof(*dc));
	dc->get_proc_addr = vk_->gipa;
	dc->inst = vk_->inst;
	dc->phys_dev = vk_->pdev;
	dc->act_dev = vk_->dev;

	// device_features（值成员）：Vulkan12 timelineSemaphore + Vulkan13 synchronization2。
	// 结构持久保留在 VulkanState 中（FFmpeg 后期仍会读取其 pNext 链）。
	vk_->f12 = {};
	vk_->f12.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES;
	vk_->f12.timelineSemaphore = VK_TRUE;
	vk_->f13 = {};
	vk_->f13.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES;
	vk_->f13.synchronization2 = VK_TRUE;
	vk_->f12.pNext = &vk_->f13;
	vk_->f13.pNext = nullptr;
	vk_->f2 = {};
	vk_->f2.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2;
	vk_->f2.pNext = &vk_->f12;
	dc->device_features = vk_->f2;

	dc->enabled_inst_extensions = nullptr;
	dc->nb_enabled_inst_extensions = 0;
	dc->enabled_dev_extensions = vk_->dev_ext_ptrs.empty() ? nullptr : vk_->dev_ext_ptrs.data();
	dc->nb_enabled_dev_extensions = int(vk_->dev_ext_ptrs.size());

	dc->nb_qf = 2;
	dc->qf[0].idx = int(vk_->gfx_fam);
	dc->qf[0].num = 1;
	dc->qf[0].flags = VkQueueFlagBits(VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT | VK_QUEUE_TRANSFER_BIT);
	dc->qf[0].video_caps = VkVideoCodecOperationFlagBitsKHR(0);
	dc->qf[1].idx = int(vk_->video_fam);
	dc->qf[1].num = 1;
	dc->qf[1].flags = VkQueueFlagBits(VK_QUEUE_VIDEO_ENCODE_BIT_KHR | VK_QUEUE_TRANSFER_BIT);
	dc->qf[1].video_caps = VK_VIDEO_CODEC_OPERATION_ENCODE_H265_BIT_KHR;

	int ret = av_hwdevice_ctx_init(hw);
	if (ret < 0) {
		r_error = std::string("av_hwdevice_ctx_init failed: ") + av_err_str(ret);
		av_buffer_unref(&hw);
		return false;
	}
	hw_dev_ = hw;

	pool_ = av_buffer_pool_init2(sizeof(AVVkFrame), this, +[](void *p_opaque, size_t) -> AVBufferRef * {
		return static_cast<VulkanVideoEncoder *>(p_opaque)->_alloc_entry();
	}, nullptr);
	if (pool_ == nullptr) {
		r_error = "av_buffer_pool_init2 failed";
		return false;
	}

	hw_frames_ = av_hwframe_ctx_alloc(hw_dev_);
	if (hw_frames_ == nullptr) {
		r_error = "av_hwframe_ctx_alloc failed";
		return false;
	}
	{
		AVHWFramesContext *fc = reinterpret_cast<AVHWFramesContext *>(hw_frames_->data);
		AVVulkanFramesContext *vfc = reinterpret_cast<AVVulkanFramesContext *>(fc->hwctx);
		std::memset(vfc, 0, sizeof(*vfc));
		fc->format = AV_PIX_FMT_VULKAN;
		fc->sw_format = AV_PIX_FMT_P010;
		fc->width = width_;
		fc->height = height_;
		fc->pool = pool_;
		ret = av_hwframe_ctx_init(hw_frames_);
		if (ret < 0) {
			r_error = std::string("av_hwframe_ctx_init failed: ") + av_err_str(ret);
			return false;
		}
		if (vfc->format[0] != VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16) {
			r_error = "unexpected FFmpeg Vulkan frame format " + std::to_string(int(vfc->format[0]));
			return false;
		}
	}

	const AVCodec *codec = avcodec_find_encoder_by_name("hevc_vulkan");
	if (codec == nullptr) {
		r_error = "FFmpeg encoder hevc_vulkan is not available";
		return false;
	}
	codec_ctx_ = avcodec_alloc_context3(codec);
	if (codec_ctx_ == nullptr) {
		r_error = "avcodec_alloc_context3 failed";
		return false;
	}
	AVCodecContext *cc = codec_ctx_;
	cc->width = width_;
	cc->height = height_;
	cc->time_base = AVRational{ 1, int(fps_) };
	cc->framerate = AVRational{ int(fps_), 1 };
	cc->pix_fmt = AV_PIX_FMT_VULKAN;
	cc->bit_rate = int64_t(bitrate_kbps_) * 1000;
	cc->rc_max_rate = cc->bit_rate;
	cc->rc_buffer_size = int(cc->bit_rate * 2);
	cc->gop_size = int(fps_) * 2;
	cc->max_b_frames = 0;
	cc->hw_device_ctx = av_buffer_ref(hw_dev_);
	cc->hw_frames_ctx = av_buffer_ref(hw_frames_);
	ret = av_opt_set_int(cc->priv_data, "quality", quality_level_, 0);
	if (ret < 0) {
		r_error = std::string("av_opt_set_int(quality) failed: ") + av_err_str(ret);
		return false;
	}
	ret = av_opt_set_int(cc->priv_data, "async_depth", async_depth_, 0);
	if (ret < 0) {
		r_error = std::string("av_opt_set_int(async_depth) failed: ") + av_err_str(ret);
		return false;
	}
	ret = avcodec_open2(cc, codec, nullptr);
	if (ret < 0) {
		r_error = std::string("avcodec_open2(hevc_vulkan) failed: ") + av_err_str(ret);
		return false;
	}
	pkt_scratch_ = av_packet_alloc();
	if (pkt_scratch_ == nullptr) {
		r_error = "av_packet_alloc failed";
		return false;
	}
	return true;
}

AVBufferRef *VulkanVideoEncoder::_alloc_entry() {
	VulkanState *s = vk_;
	if (s == nullptr) {
		return nullptr;
	}
	FrameEntry *e = new FrameEntry();
	e->owner = this;
	AVVkFrame *f = av_vk_frame_alloc();
	if (f == nullptr) {
		delete e;
		return nullptr;
	}
	e->vkf = f;

	// 1) P010 multiplane 图像（CONCURRENT sharing across graphics + video family）。
	VkImageCreateInfo ici{};
	ici.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
	ici.imageType = VK_IMAGE_TYPE_2D;
	ici.format = VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16;
	ici.extent = { uint32_t(width_), uint32_t(height_), 1 };
	ici.mipLevels = 1;
	ici.arrayLayers = 1;
	ici.samples = VK_SAMPLE_COUNT_1_BIT;
	ici.tiling = VK_IMAGE_TILING_OPTIMAL;
	ici.usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
			VK_IMAGE_USAGE_VIDEO_ENCODE_SRC_BIT_KHR | VK_IMAGE_USAGE_SAMPLED_BIT;
	ici.flags = VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT | VK_IMAGE_CREATE_ALIAS_BIT |
			VK_IMAGE_CREATE_EXTENDED_USAGE_BIT | VK_IMAGE_CREATE_VIDEO_PROFILE_INDEPENDENT_BIT_KHR;
	ici.sharingMode = VK_SHARING_MODE_CONCURRENT;
	uint32_t qfs[2] = { s->gfx_fam, s->video_fam };
	ici.queueFamilyIndexCount = 2;
	ici.pQueueFamilyIndices = qfs;
	ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
	if (s->CreateImage(s->dev, &ici, nullptr, &e->image) != VK_SUCCESS) {
		_free_entry(e);
		return nullptr;
	}
	VkMemoryRequirements mr{};
	s->GetImageMemoryRequirements(s->dev, e->image, &mr);
	uint32_t mem_type = 0;
	if (!_find_memory_type(&s->mp, mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, mem_type)) {
		_free_entry(e);
		return nullptr;
	}
	VkMemoryAllocateInfo mai{};
	mai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
	mai.allocationSize = mr.size;
	mai.memoryTypeIndex = mem_type;
	if (s->AllocateMemory(s->dev, &mai, nullptr, &e->img_mem) != VK_SUCCESS) {
		_free_entry(e);
		return nullptr;
	}
	if (s->BindImageMemory(s->dev, e->image, e->img_mem, 0) != VK_SUCCESS) {
		_free_entry(e);
		return nullptr;
	}

	// 2) Y / UV device-local storage buffers。
	auto create_buf = [&](VkDeviceSize p_size, VkBuffer &r_buf, VkDeviceMemory &r_mem) -> bool {
		VkBufferCreateInfo bci{};
		bci.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
		bci.size = p_size;
		bci.usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
		bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
		if (s->CreateBuffer(s->dev, &bci, nullptr, &r_buf) != VK_SUCCESS) {
			return false;
		}
		VkMemoryRequirements bmr{};
		s->GetBufferMemoryRequirements(s->dev, r_buf, &bmr);
		uint32_t bt = 0;
		if (!_find_memory_type(&s->mp, bmr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, bt)) {
			return false;
		}
		VkMemoryAllocateInfo bmai{};
		bmai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
		bmai.allocationSize = bmr.size;
		bmai.memoryTypeIndex = bt;
		if (s->AllocateMemory(s->dev, &bmai, nullptr, &r_mem) != VK_SUCCESS) {
			return false;
		}
		if (s->BindBufferMemory(s->dev, r_buf, r_mem, 0) != VK_SUCCESS) {
			return false;
		}
		return true;
	};
	const VkDeviceSize y_size = VkDeviceSize(width_) * VkDeviceSize(height_) * 2;
	const VkDeviceSize uv_size = VkDeviceSize(width_ / 2) * VkDeviceSize(height_ / 2) * 4;
	if (!create_buf(y_size, e->ybuf, e->ymem) || !create_buf(uv_size, e->uvbuf, e->uvmem)) {
		_free_entry(e);
		return nullptr;
	}

	// 3) timeline semaphore（初值 0）。
	VkSemaphoreTypeCreateInfo stci{};
	stci.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO;
	stci.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
	stci.initialValue = 0;
	VkSemaphoreCreateInfo sci{};
	sci.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO;
	sci.pNext = &stci;
	if (s->CreateSemaphore(s->dev, &sci, nullptr, &f->sem[0]) != VK_SUCCESS) {
		_free_entry(e);
		return nullptr;
	}

	f->img[0] = e->image;
	f->mem[0] = e->img_mem;
	f->size[0] = size_t(mr.size);
	f->tiling = VK_IMAGE_TILING_OPTIMAL;
	f->flags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT;
	f->layout[0] = VK_IMAGE_LAYOUT_UNDEFINED;
	f->access[0] = 0;
	f->sem_value[0] = 0;
	f->offset[0] = 0;
	f->queue_family[0] = VK_QUEUE_FAMILY_IGNORED;

	// 4) descriptor set：binding0 src view+sampler，binding1 Y，binding2 UV。
	VkDescriptorSetAllocateInfo dsai{};
	dsai.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
	dsai.descriptorPool = s->dpool;
	dsai.descriptorSetCount = 1;
	dsai.pSetLayouts = &s->dsl;
	if (s->AllocateDescriptorSets(s->dev, &dsai, &e->dset) != VK_SUCCESS) {
		_free_entry(e);
		return nullptr;
	}
	VkDescriptorImageInfo dii{};
	dii.sampler = s->sampler;
	dii.imageView = s->src_view;
	dii.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
	VkDescriptorBufferInfo dy{};
	dy.buffer = e->ybuf;
	dy.offset = 0;
	dy.range = VK_WHOLE_SIZE;
	VkDescriptorBufferInfo duv{};
	duv.buffer = e->uvbuf;
	duv.offset = 0;
	duv.range = VK_WHOLE_SIZE;
	VkWriteDescriptorSet w[3]{};
	w[0].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
	w[0].dstSet = e->dset;
	w[0].dstBinding = 0;
	w[0].descriptorCount = 1;
	w[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
	w[0].pImageInfo = &dii;
	w[1].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
	w[1].dstSet = e->dset;
	w[1].dstBinding = 1;
	w[1].descriptorCount = 1;
	w[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
	w[1].pBufferInfo = &dy;
	w[2].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
	w[2].dstSet = e->dset;
	w[2].dstBinding = 2;
	w[2].descriptorCount = 1;
	w[2].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
	w[2].pBufferInfo = &duv;
	s->UpdateDescriptorSets(s->dev, 3, w, 0, nullptr);

	entries_[uint64_t(reinterpret_cast<uintptr_t>(f->img[0]))] = e;
	return av_buffer_create(reinterpret_cast<uint8_t *>(f), sizeof(AVVkFrame), &VulkanVideoEncoder::_frame_free_cb, e, 0);
}

void VulkanVideoEncoder::_free_entry(FrameEntry *p_entry) {
	if (p_entry == nullptr) {
		return;
	}
	VulkanState *s = vk_;
	if (s != nullptr) {
		if (p_entry->vkf != nullptr && p_entry->vkf->sem[0] != VK_NULL_HANDLE) {
			VkSemaphoreWaitInfo wi{};
			wi.sType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO;
			wi.semaphoreCount = 1;
			wi.pSemaphores = &p_entry->vkf->sem[0];
			wi.pValues = &p_entry->vkf->sem_value[0];
			if (s->WaitSemaphores != nullptr) {
				s->WaitSemaphores(s->dev, &wi, UINT64_MAX);
			}
			s->DestroySemaphore(s->dev, p_entry->vkf->sem[0], nullptr);
			p_entry->vkf->sem[0] = VK_NULL_HANDLE;
		}
		if (p_entry->image != VK_NULL_HANDLE) {
			s->DestroyImage(s->dev, p_entry->image, nullptr);
			p_entry->image = VK_NULL_HANDLE;
		}
		if (p_entry->img_mem != VK_NULL_HANDLE) {
			s->FreeMemory(s->dev, p_entry->img_mem, nullptr);
			p_entry->img_mem = VK_NULL_HANDLE;
		}
		if (p_entry->ybuf != VK_NULL_HANDLE) {
			s->DestroyBuffer(s->dev, p_entry->ybuf, nullptr);
			p_entry->ybuf = VK_NULL_HANDLE;
		}
		if (p_entry->ymem != VK_NULL_HANDLE) {
			s->FreeMemory(s->dev, p_entry->ymem, nullptr);
			p_entry->ymem = VK_NULL_HANDLE;
		}
		if (p_entry->uvbuf != VK_NULL_HANDLE) {
			s->DestroyBuffer(s->dev, p_entry->uvbuf, nullptr);
			p_entry->uvbuf = VK_NULL_HANDLE;
		}
		if (p_entry->uvmem != VK_NULL_HANDLE) {
			s->FreeMemory(s->dev, p_entry->uvmem, nullptr);
			p_entry->uvmem = VK_NULL_HANDLE;
		}
	}
	if (p_entry->vkf != nullptr) {
		if (p_entry->vkf->img[0] != VK_NULL_HANDLE) {
			auto it = entries_.find(uint64_t(reinterpret_cast<uintptr_t>(p_entry->vkf->img[0])));
			if (it != entries_.end() && it->second == p_entry) {
				entries_.erase(it);
			}
		}
		if (p_entry->vkf->internal != nullptr) {
			pthread_mutex_destroy(reinterpret_cast<pthread_mutex_t *>(p_entry->vkf->internal));
			av_free(p_entry->vkf->internal);
			p_entry->vkf->internal = nullptr;
		}
		av_free(p_entry->vkf);
		p_entry->vkf = nullptr;
	}
	delete p_entry;
}

void VulkanVideoEncoder::_frame_free_cb(void *p_opaque, uint8_t *p_data) {
	(void)p_data;
	FrameEntry *e = static_cast<FrameEntry *>(p_opaque);
	if (e != nullptr && e->owner != nullptr) {
		e->owner->_free_entry(e);
	}
}

bool VulkanVideoEncoder::submit_frame_render_thread(int64_t p_pts, std::string &r_error) {
	if (!initialized_ || vk_ == nullptr || hw_frames_ == nullptr || codec_ctx_ == nullptr) {
		r_error = "encoder not initialized";
		return false;
	}
	// 当前不支持视口 resize/格式变化。
	// 主视口纹理可能在窗口尺寸/可见性状态确定后被 Godot 重建（新的 VkImage/RID）。
	// 追踪当前 VkImage/format，变化时重建源视图并刷新所有 descriptor set 的 binding0；
	// 被替换的旧视图在延迟若干帧后销毁（等 GPU 不再引用）。
	const uint64_t cur_img = host_.get_viewport_image(host_.user);
	const VkFormat cur_fmt = VkFormat(host_.get_viewport_vkformat(host_.user));
	if (cur_img == 0 || cur_fmt == VK_FORMAT_UNDEFINED) {
		r_error = "main viewport texture is unavailable";
		return false;
	}
	const uint64_t vp_sz = host_.get_viewport_size(host_.user);
	if (int(vp_sz >> 32) != width_ || int(vp_sz & 0xffffffffu) != height_) {
		r_error = "viewport size changed (resize not supported in Vulkan Video mode)";
		return false;
	}
	if (cur_img != uint64_t(reinterpret_cast<uintptr_t>(vk_->src_image)) || cur_fmt != vk_->src_format) {
		VkImageView new_view = VK_NULL_HANDLE;
		VkImageViewCreateInfo vi{};
		vi.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
		vi.image = reinterpret_cast<VkImage>(uintptr_t(cur_img));
		vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
		vi.format = cur_fmt;
		vi.components = { VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY };
		vi.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
		VkResult vr = vk_->CreateImageView(vk_->dev, &vi, nullptr, &new_view);
		if (vr != VK_SUCCESS) {
			r_error = "CreateImageView(src, retarget) failed: " + std::to_string(int(vr));
			return false;
		}
		if (vk_->src_view != VK_NULL_HANDLE) {
			vk_->retired_views.push_back(vk_->src_view);
		}
		if (vk_->src_image != VK_NULL_HANDLE && vk_->src_image != reinterpret_cast<VkImage>(uintptr_t(cur_img))) {
			vk_->retired_images.push_back(vk_->src_image);
		}
		vk_->src_view = new_view;
		vk_->src_image = reinterpret_cast<VkImage>(uintptr_t(cur_img));
		vk_->src_format = cur_fmt;
		// 刷新所有活动 Entry 的 binding0。
		for (auto &kv : entries_) {
			FrameEntry *en = kv.second;
			if (en == nullptr || en->dset == VK_NULL_HANDLE) {
				continue;
			}
			VkDescriptorImageInfo dii{};
			dii.sampler = vk_->sampler;
			dii.imageView = vk_->src_view;
			dii.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
			VkWriteDescriptorSet w{};
			w.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
			w.dstSet = en->dset;
			w.dstBinding = 0;
			w.descriptorCount = 1;
			w.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
			w.pImageInfo = &dii;
			vk_->UpdateDescriptorSets(vk_->dev, 1, &w, 0, nullptr);
		}
		// 延迟回收：上两次的旧视图（超过 2 帧）已不再被 GPU 使用。
		while (vk_->retired_views.size() > 2) {
			vk_->DestroyImageView(vk_->dev, vk_->retired_views.front(), nullptr);
			vk_->retired_views.pop_front();
		}
		while (vk_->retired_images.size() > 2) {
			// 不销毁 Godot 的 VkImage；仅保留历史，不主动销毁（由 Godot 回收）。
			vk_->retired_images.pop_front();
		}
	}

	AVFrame *fr = av_frame_alloc();
	if (fr == nullptr) {
		r_error = "av_frame_alloc failed";
		return false;
	}
	fr->format = AV_PIX_FMT_VULKAN;
	fr->width = width_;
	fr->height = height_;
	fr->pts = p_pts;
	fr->hw_frames_ctx = av_buffer_ref(hw_frames_);
	if (fr->hw_frames_ctx == nullptr) {
		av_frame_free(&fr);
		r_error = "av_buffer_ref(hw_frames) failed";
		return false;
	}
	int ret = av_hwframe_get_buffer(hw_frames_, fr, 0);
	if (ret < 0) {
		av_frame_free(&fr);
		r_error = std::string("av_hwframe_get_buffer failed: ") + av_err_str(ret);
		return false;
	}
	AVVkFrame *vkf = reinterpret_cast<AVVkFrame *>(fr->data[0]);
	if (vkf == nullptr || vkf->img[0] == VK_NULL_HANDLE) {
		av_frame_free(&fr);
		r_error = "invalid AVVkFrame from pool";
		return false;
	}
	auto it = entries_.find(uint64_t(reinterpret_cast<uintptr_t>(vkf->img[0])));
	if (it == entries_.end() || it->second == nullptr) {
		av_frame_free(&fr);
		r_error = "AVVkFrame not found in entries map";
		return false;
	}
	FrameEntry *e = it->second;
	if (e->pending) {
		av_frame_free(&fr);
		r_error = "AVVkFrame reused before previous conversion callback completed";
		return false;
	}

	// timeline：复用帧先等上次编码完成，再 signal 本次转换写入值。
	const uint64_t cur = vkf->sem_value[0];
	if (cur > 0 && host_.timeline_wait != nullptr) {
		host_.timeline_wait(host_.user, int64_t(intptr_t(vkf->sem[0])), int64_t(cur));
	}
	const uint64_t sig = cur + 1;
	if (host_.timeline_signal != nullptr) {
		host_.timeline_signal(host_.user, int64_t(intptr_t(vkf->sem[0])), int64_t(sig));
	}
	vkf->sem_value[0] = sig;

	e->pending = true;
	pending_callbacks_.fetch_add(1);
	host_.add_driver_callback(host_.user, int64_t(intptr_t(&VulkanVideoEncoder::_gpu_convert_callback)), int64_t(intptr_t(e)), 13);

	{
		std::lock_guard<std::mutex> lock(frames_mutex_);
		pending_frames_.push_back(fr);
	}
	frames_cv_.notify_one();
	frame_index_++;
	return true;
}

void VulkanVideoEncoder::_record_convert(uint64_t p_cmd_buffer, FrameEntry *p_entry) {
	VulkanState *s = vk_;
	if (s == nullptr || p_entry == nullptr || p_entry->vkf == nullptr) {
		if (p_entry != nullptr) {
			p_entry->pending = false;
			pending_callbacks_.fetch_sub(1);
		}
		return;
	}
	VkCommandBuffer cmd = *reinterpret_cast<VkCommandBuffer *>(uintptr_t(p_cmd_buffer));
	AVVkFrame *vkf = p_entry->vkf;
	const VkImage img = vkf->img[0];

	VkImageMemoryBarrier ib{};
	ib.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
	ib.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
	ib.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
	ib.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
	ib.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
	ib.image = img;
	ib.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
	ib.subresourceRange.baseMipLevel = 0;
	ib.subresourceRange.levelCount = 1;
	ib.subresourceRange.baseArrayLayer = 0;
	ib.subresourceRange.layerCount = 1;
	ib.srcAccessMask = 0;
	ib.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
	s->CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);

	s->CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, s->pipe);
	s->CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, s->pl, 0, 1, &p_entry->dset, 0, nullptr);
	uint32_t pc[2] = { uint32_t(width_), uint32_t(height_) };
	s->CmdPushConstants(cmd, s->pl, VK_SHADER_STAGE_COMPUTE_BIT, 0, 8, pc);
	s->CmdDispatch(cmd, (uint32_t(width_) / 2 + 7) / 8, (uint32_t(height_) / 2 + 7) / 8, 1);

	VkMemoryBarrier mb{};
	mb.sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER;
	mb.srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
	mb.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
	s->CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &mb, 0, nullptr, 0, nullptr);

	VkBufferImageCopy c0{};
	c0.bufferOffset = 0;
	c0.imageSubresource.aspectMask = VK_IMAGE_ASPECT_PLANE_0_BIT;
	c0.imageSubresource.mipLevel = 0;
	c0.imageSubresource.baseArrayLayer = 0;
	c0.imageSubresource.layerCount = 1;
	c0.imageExtent = { uint32_t(width_), uint32_t(height_), 1 };
	s->CmdCopyBufferToImage(cmd, p_entry->ybuf, img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &c0);
	VkBufferImageCopy c1{};
	c1.bufferOffset = 0;
	c1.imageSubresource.aspectMask = VK_IMAGE_ASPECT_PLANE_1_BIT;
	c1.imageSubresource.mipLevel = 0;
	c1.imageSubresource.baseArrayLayer = 0;
	c1.imageSubresource.layerCount = 1;
	c1.imageExtent = { uint32_t(width_ / 2), uint32_t(height_ / 2), 1 };
	s->CmdCopyBufferToImage(cmd, p_entry->uvbuf, img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &c1);

	vkf->layout[0] = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
	vkf->access[0] = VK_ACCESS_TRANSFER_WRITE_BIT;
	p_entry->pending = false;
	pending_callbacks_.fetch_sub(1);
}

AVFrame *VulkanVideoEncoder::take_frame() {
	std::unique_lock<std::mutex> lock(frames_mutex_);
	frames_cv_.wait(lock, [this]() { return !pending_frames_.empty() || finish_requested_; });
	if (pending_frames_.empty()) {
		return nullptr;
	}
	AVFrame *fr = pending_frames_.front();
	pending_frames_.pop_front();
	return fr;
}

void VulkanVideoEncoder::finish_frames() {
	std::lock_guard<std::mutex> lock(frames_mutex_);
	finish_requested_ = true;
	frames_cv_.notify_all();
}

void VulkanVideoEncoder::_drain_packets(std::deque<AVPacket *> &r_packets, std::string &r_error, bool &r_ok, bool &r_eof) {
	r_ok = true;
	r_eof = false;
	if (codec_ctx_ == nullptr || pkt_scratch_ == nullptr) {
		r_error = "codec not initialized";
		r_ok = false;
		return;
	}
	if (eof_) {
		r_eof = true;
		return;
	}
	for (;;) {
		av_packet_unref(pkt_scratch_);
		int ret = avcodec_receive_packet(codec_ctx_, pkt_scratch_);
		if (ret == 0) {
			AVPacket *pkt = av_packet_alloc();
			if (pkt == nullptr) {
				r_ok = false;
				r_error = "av_packet_alloc failed";
				return;
			}
			av_packet_move_ref(pkt, pkt_scratch_);
			r_packets.push_back(pkt);
			continue;
		}
		if (ret == AVERROR(EAGAIN)) {
			break;
		}
		if (ret == AVERROR_EOF) {
			eof_ = true;
			r_eof = true;
			break;
		}
		r_ok = false;
		r_error = std::string("avcodec_receive_packet failed: ") + av_err_str(ret);
		break;
	}
}

bool VulkanVideoEncoder::encode_frame(AVFrame *p_frame, std::deque<AVPacket *> &r_packets, std::string &r_error) {
	if (codec_ctx_ == nullptr || p_frame == nullptr) {
		r_error = "invalid encoder state";
		return false;
	}
	int ret = avcodec_send_frame(codec_ctx_, p_frame);
	if (ret == AVERROR(EAGAIN)) {
		bool ok = true, eof = false;
		_drain_packets(r_packets, r_error, ok, eof);
		if (!ok) {
			return false;
		}
		ret = avcodec_send_frame(codec_ctx_, p_frame);
	}
	if (ret < 0 && ret != AVERROR_EOF) {
		r_error = std::string("avcodec_send_frame failed: ") + av_err_str(ret);
		return false;
	}
	bool ok = true, eof = false;
	_drain_packets(r_packets, r_error, ok, eof);
	return ok;
}

bool VulkanVideoEncoder::flush(std::deque<AVPacket *> &r_packets, std::string &r_error) {
	if (codec_ctx_ == nullptr) {
		r_error = "invalid encoder state";
		return false;
	}
	if (eof_) {
		return true;
	}
	{
		bool ok = true, eof = false;
		_drain_packets(r_packets, r_error, ok, eof);
		if (!ok) {
			return false;
		}
		if (eof) {
			return true;
		}
	}
	int ret = avcodec_send_frame(codec_ctx_, nullptr);
	if (ret == AVERROR(EAGAIN)) {
		bool ok = true, eof = false;
		_drain_packets(r_packets, r_error, ok, eof);
		if (!ok) {
			return false;
		}
		if (!eof) {
			ret = avcodec_send_frame(codec_ctx_, nullptr);
		}
	}
	if (ret < 0 && ret != AVERROR_EOF) {
		r_error = std::string("avcodec_send_frame(flush) failed: ") + av_err_str(ret);
		return false;
	}
	bool ok = true, eof = false;
	_drain_packets(r_packets, r_error, ok, eof);
	return ok;
}

void VulkanVideoEncoder::_cleanup_ffmpeg() {
	if (pkt_scratch_ != nullptr) {
		av_packet_free(&pkt_scratch_);
	}
	if (codec_ctx_ != nullptr) {
		avcodec_free_context(&codec_ctx_);
	}
	if (hw_frames_ != nullptr) {
		av_buffer_unref(&hw_frames_);
	}
	if (pool_ != nullptr) {
		av_buffer_pool_uninit(&pool_);
	}
	if (hw_dev_ != nullptr) {
		av_buffer_unref(&hw_dev_);
	}
}

void VulkanVideoEncoder::_cleanup_vulkan() {
	VulkanState *s = vk_;
	if (s != nullptr) {
		if (s->dev != VK_NULL_HANDLE) {
			if (s->sampler != VK_NULL_HANDLE) {
				s->DestroySampler(s->dev, s->sampler, nullptr);
			}
			if (s->dpool != VK_NULL_HANDLE) {
				s->DestroyDescriptorPool(s->dev, s->dpool, nullptr);
			}
			if (s->pipe != VK_NULL_HANDLE) {
				s->DestroyPipeline(s->dev, s->pipe, nullptr);
			}
			if (s->pl != VK_NULL_HANDLE) {
				s->DestroyPipelineLayout(s->dev, s->pl, nullptr);
			}
			if (s->dsl != VK_NULL_HANDLE) {
				s->DestroyDescriptorSetLayout(s->dev, s->dsl, nullptr);
			}
			for (VkImageView rv : s->retired_views) {
				s->DestroyImageView(s->dev, rv, nullptr);
			}
			s->retired_views.clear();
			s->retired_images.clear();
			if (s->src_view != VK_NULL_HANDLE) {
				s->DestroyImageView(s->dev, s->src_view, nullptr);
			}
		}
		if (s->lib != nullptr) {
			dlclose(s->lib);
			s->lib = nullptr;
		}
		delete s;
		vk_ = nullptr;
	}
	entries_.clear();
}

void VulkanVideoEncoder::cleanup_render_thread() {
	// 先释放尚未编码的 AVFrame（归还 AVBufferPool 引用），再销毁 FFmpeg/Vulkan 对象。
	{
		std::lock_guard<std::mutex> lock(frames_mutex_);
		for (AVFrame *fr : pending_frames_) {
			av_frame_free(&fr);
		}
		pending_frames_.clear();
	}
	_cleanup_ffmpeg();
	_cleanup_vulkan();
	finish_requested_ = false;
	initialized_ = false;
	eof_ = false;
	frame_index_ = 0;
	pending_callbacks_.store(0);
}

} // namespace gdff_vulkan
