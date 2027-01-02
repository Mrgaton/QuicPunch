// DXGI acquisition (including the hardware cursor) uses FFmpeg's ddagrab filter.
// The same D3D11 device composes directly into a pooled NV12 encoder texture, which goes to NVENC or, on other
// graphics cards, to the encoder that their driver offers through Media Foundation.
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <string>
#include <vector>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavfilter/avfilter.h>
#include <libavfilter/buffersink.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/time.h>
}

using Microsoft::WRL::ComPtr;

#define API extern "C" __declspec(dllexport)

namespace {
// Keep diagnostics thread-local without a C++ destructor during pthread teardown.
thread_local char error[512];

int fail(const char* operation, int status = AVERROR_EXTERNAL) {
    char message[AV_ERROR_MAX_STRING_SIZE];
    av_strerror(status, message, sizeof(message));
    std::snprintf(error, sizeof(error), "%s: %s", operation, message);
    return status;
}

enum Backend { NVENC = 0, MEDIA_FOUNDATION = 1 };

// A game can fill the graphics card. The capture and the encoding take little of it, but they would wait for their turn
// behind each of its pictures. Windows may refuse without special rights, and then everything stays as it was.
void raise_gpu_priority(IDXGIDevice* device) {
    static const bool process = [] {
        using SetPriority = LONG(WINAPI*)(HANDLE, int);
        auto library = GetModuleHandleW(L"gdi32.dll");
        auto set = library ? reinterpret_cast<SetPriority>(reinterpret_cast<void*>(GetProcAddress(library, "D3DKMTSetProcessSchedulingPriorityClass"))) : nullptr;
        constexpr int high = 4;
        return set && set(GetCurrentProcess(), high) == 0;
    }();
    (void)process;
    device->SetGPUThreadPriority(7);
}

struct DisplayRegion { int index, x, y, width, height; };
struct FrameTimings { int64_t capture_us, compose_us, encode_us, captured; };

struct Source {
    AVFilterGraph* graph = avfilter_graph_alloc();
    AVFilterContext* sink = nullptr;
    AVFrame* frame = av_frame_alloc();
    const uint8_t* texture = nullptr;
    const uint8_t* slice = nullptr;
    RECT destination{};
    ~Source() { av_frame_free(&frame); avfilter_graph_free(&graph); }
};

struct Encoder {
    AVBufferRef* device = nullptr;
    AVBufferRef* surfaces = nullptr;
    AVCodecContext* codec = nullptr;
    AVFrame* frame = av_frame_alloc();
    AVPacket* packet = av_packet_alloc();
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> context;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    std::vector<std::unique_ptr<Source>> sources;
    FrameTimings timings{};
    int64_t origin = 0, last_pts = -1, next_key = 0, key_interval = 0;
    int64_t next_capture = 0, last_capture = 0;
    int previous_rate = 0, previous_buffer = 0;
    HANDLE timer = nullptr;
    int width = 0, height = 0;
    Backend backend = NVENC;
    // Textures that an encoder working on its own may still be reading.
    std::deque<AVFrame*> reading;

    ~Encoder() {
        av_packet_free(&packet);
        av_frame_free(&frame);
        avcodec_free_context(&codec);
        for (auto texture : reading) av_frame_free(&texture);
        av_buffer_unref(&surfaces);
        av_buffer_unref(&device);
        if (timer) CloseHandle(timer);
    }

    AVD3D11VADeviceContext* d3d() const {
        return static_cast<AVD3D11VADeviceContext*>(reinterpret_cast<AVHWDeviceContext*>(device->data)->hwctx);
    }

    int open_source(const DisplayRegion& region, const RECT& desktop, int fps, IDXGIAdapter* adapter, bool alone) {
        ComPtr<IDXGIOutput> output;
        DXGI_OUTPUT_DESC desc{};
        if (FAILED(adapter->EnumOutputs(region.index, output.GetAddressOf())) || FAILED(output->GetDesc(&desc)) ||
            !desc.AttachedToDesktop || desc.Rotation != DXGI_MODE_ROTATION_IDENTITY ||
            desc.DesktopCoordinates.left != region.x || desc.DesktopCoordinates.top != region.y ||
            desc.DesktopCoordinates.right != region.x + region.width || desc.DesktopCoordinates.bottom != region.y + region.height)
            return fail("DXGI output changed");

        auto source = std::make_unique<Source>();
        if (!source->graph || !source->frame) return fail("allocate capture graph", AVERROR(ENOMEM));
        source->graph->nb_threads = 1;
        const AVFilter* filter = avfilter_get_by_name("ddagrab");
        if (!filter) return fail("ddagrab filter unavailable", AVERROR_FILTER_NOT_FOUND);
        AVFilterContext* capture = avfilter_graph_alloc_filter(source->graph, filter, "desktop");
        if (!capture) return fail("allocate ddagrab", AVERROR(ENOMEM));
        capture->hw_device_ctx = av_buffer_ref(device);
        if (!capture->hw_device_ctx) return fail("reference D3D11 device", AVERROR(ENOMEM));
        std::string args = "output_idx=" + std::to_string(region.index) + ":framerate=" + std::to_string(fps) +
            ":draw_mouse=1:output_fmt=bgra:dup_frames=1:application_paced=1:paced_timeout=" + (alone ? "4" : "0");
        int status = avfilter_init_str(capture, args.c_str());
        if (status >= 0) status = avfilter_graph_create_filter(&source->sink, avfilter_get_by_name("buffersink"), "textures", nullptr, nullptr, source->graph);
        if (status >= 0) status = avfilter_link(capture, 0, source->sink, 0);
        if (status >= 0) status = avfilter_graph_config(source->graph, nullptr);
        if (status < 0) return fail("open DXGI capture filter", status);
        if (av_buffersink_get_w(source->sink) != region.width || av_buffersink_get_h(source->sink) != region.height)
            return fail("DXGI texture bounds changed");

        auto scale_x = [&](int x) { return MulDiv(x - desktop.left, width, desktop.right - desktop.left); };
        auto scale_y = [&](int y) { return MulDiv(y - desktop.top, height, desktop.bottom - desktop.top); };
        source->destination = {scale_x(region.x), scale_y(region.y), scale_x(region.x + region.width), scale_y(region.y + region.height)};
        if (source->destination.left >= source->destination.right || source->destination.top >= source->destination.bottom)
            return fail("output is too small for the monitor layout");
        sources.push_back(std::move(source));
        return 0;
    }

    int initialize(const DisplayRegion* displays, int count, int codec_id, int fps, int bitrate, int gop_ms,
        int buffer_ms, const char* preset, bool vbr, int quality) {
        auto status = av_hwdevice_ctx_create(&device, AV_HWDEVICE_TYPE_D3D11VA, nullptr, nullptr, 0);
        if (status < 0) return fail("create capture D3D11 device", status);
        constexpr DWORD high_resolution_timer = 0x00000002;
        timer = CreateWaitableTimerExW(nullptr, nullptr, high_resolution_timer, TIMER_MODIFY_STATE | SYNCHRONIZE);
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        auto d3d_device = d3d()->device;
        if (FAILED(d3d_device->QueryInterface(IID_PPV_ARGS(dxgi.GetAddressOf()))) || FAILED(dxgi->GetAdapter(adapter.GetAddressOf())) ||
            FAILED(d3d_device->QueryInterface(IID_PPV_ARGS(video.GetAddressOf()))) ||
            FAILED(d3d()->device_context->QueryInterface(IID_PPV_ARGS(context.GetAddressOf()))))
            return fail("query D3D11 video processor");
        raise_gpu_priority(dxgi.Get());

        RECT desktop{0, 0, width, height};
        int input_width = width, input_height = height;
        if (count) {
            const auto& first = displays[0];
            desktop = {first.x, first.y, first.x + first.width, first.y + first.height};
            for (int i = 0; i < count; ++i) {
                const auto& display = displays[i];
                desktop.left = std::min<long>(desktop.left, display.x);
                desktop.top = std::min<long>(desktop.top, display.y);
                desktop.right = std::max<long>(desktop.right, display.x + display.width);
                desktop.bottom = std::max<long>(desktop.bottom, display.y + display.height);
                input_width = std::max(input_width, display.width);
                input_height = std::max(input_height, display.height);
            }
            auto previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            for (int i = 0; i < count && status >= 0; ++i) status = open_source(displays[i], desktop, fps, adapter.Get(), count == 1);
            if (previous) SetThreadDpiAwarenessContext(previous);
            if (status < 0) return status;
        }

        D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
        content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        content.InputWidth = input_width;
        content.InputHeight = input_height;
        content.OutputWidth = width;
        content.OutputHeight = height;
        content.InputFrameRate = content.OutputFrameRate = {static_cast<UINT>(fps), 1};
        content.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        D3D11_VIDEO_PROCESSOR_CAPS capabilities{};
        UINT rgb = 0, nv12 = 0;
        if (FAILED(video->CreateVideoProcessorEnumerator(&content, enumerator.GetAddressOf())) ||
            FAILED(enumerator->GetVideoProcessorCaps(&capabilities)) || capabilities.MaxInputStreams < static_cast<UINT>(count) ||
            FAILED(enumerator->CheckVideoProcessorFormat(DXGI_FORMAT_B8G8R8A8_UNORM, &rgb)) || !(rgb & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT) ||
            FAILED(enumerator->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &nv12)) || !(nv12 & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT) ||
            FAILED(video->CreateVideoProcessor(enumerator.Get(), 0, processor.GetAddressOf())))
            return fail("GPU monitor composition unsupported");

        RECT full{0, 0, width, height};
        context->VideoProcessorSetOutputTargetRect(processor.Get(), TRUE, &full);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE input_color{}, output_color{};
        input_color.RGB_Range = 0;
        output_color.YCbCr_Matrix = 1;
        output_color.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        context->VideoProcessorSetOutputColorSpace(processor.Get(), &output_color);
        for (UINT i = 0; i < sources.size(); ++i) {
            RECT source{0, 0, displays[i].width, displays[i].height};
            context->VideoProcessorSetStreamSourceRect(processor.Get(), i, TRUE, &source);
            context->VideoProcessorSetStreamDestRect(processor.Get(), i, TRUE, &sources[i]->destination);
            context->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), i, FALSE);
            context->VideoProcessorSetStreamColorSpace(processor.Get(), i, &input_color);
        }

        surfaces = av_hwframe_ctx_alloc(device);
        if (!surfaces) return fail("allocate NV12 textures", AVERROR(ENOMEM));
        auto frames = reinterpret_cast<AVHWFramesContext*>(surfaces->data);
        frames->format = AV_PIX_FMT_D3D11;
        frames->sw_format = AV_PIX_FMT_NV12;
        frames->width = width;
        frames->height = height;
        static_cast<AVD3D11VAFramesContext*>(frames->hwctx)->BindFlags = D3D11_BIND_RENDER_TARGET;
        if ((status = av_hwframe_ctx_init(surfaces)) < 0) return fail("initialize NV12 textures", status);

        const bool nvenc = backend == NVENC;
        const AVCodec* encoder = avcodec_find_encoder_by_name(nvenc ? codec_id == 1 ? "h264_nvenc" : "hevc_nvenc" : codec_id == 1 ? "h264_mf" : "hevc_mf");
        if (!encoder) return fail("hardware encoder unavailable", AVERROR_ENCODER_NOT_FOUND);
        codec = avcodec_alloc_context3(encoder);
        if (!frame || !packet || !codec) return fail("allocate encoder", AVERROR(ENOMEM));
        codec->hw_frames_ctx = av_buffer_ref(surfaces);
        if (!codec->hw_frames_ctx) return fail("reference NV12 textures", AVERROR(ENOMEM));
        codec->width = width;
        codec->height = height;
        codec->pix_fmt = AV_PIX_FMT_D3D11;
        codec->time_base = {1, 1000000};
        codec->framerate = {fps, 1};
        codec->color_range = AVCOL_RANGE_MPEG;
        codec->colorspace = AVCOL_SPC_BT709;
        codec->color_primaries = AVCOL_PRI_BT709;
        codec->color_trc = AVCOL_TRC_BT709;
        codec->bit_rate = codec->rc_max_rate = bitrate;
        codec->rc_buffer_size = std::max<int64_t>(bitrate / fps, int64_t(bitrate) * buffer_ms / 1000);
        previous_buffer = buffer_ms;
        // Zero sends key frames only when somebody asks for one. A periodic one is worse than the still image it
        // replaces, so the picture would blur and sharpen again at every interval.
        codec->gop_size = gop_ms ? std::max(1, fps * gop_ms / 1000) : fps * 36000;
        codec->max_b_frames = 0;
        codec->flags |= AV_CODEC_FLAG_LOW_DELAY;
        key_interval = gop_ms ? gop_ms * 1000LL : INT64_MAX / 2;
        AVDictionary* options = nullptr;
        if (!nvenc) {
            DXGI_ADAPTER_DESC card{};
            if (FAILED(adapter->GetDesc(&card))) return fail("identify graphics card");
            int64_t luid;
            static_assert(sizeof(luid) == sizeof(card.AdapterLuid));
            std::memcpy(&luid, &card.AdapterLuid, sizeof(luid));
            codec->profile = codec_id == 1 ? AV_PROFILE_H264_HIGH : AV_PROFILE_HEVC_MAIN;
            // Zero is the fastest and a hundred the one that compresses most.
            codec->compression_level = !std::strcmp(preset, "speed") ? 0 : !std::strcmp(preset, "quality") ? 80 : 40;
            av_dict_set_int(&options, "adapter_luid", luid, 0);
            av_dict_set(&options, "hw_encoding", "1", 0);
            av_dict_set(&options, "scenario", "display_remoting", 0);
            av_dict_set(&options, "rate_control", vbr ? "pc_vbr" : "cbr", 0);
            status = avcodec_open2(codec, encoder, &options);
            av_dict_free(&options);
            return status < 0 ? fail("open Media Foundation encoder", status) : 0;
        }
        av_dict_set(&options, "preset", preset, 0);
        av_dict_set(&options, "profile", codec_id == 1 ? "high" : "main", 0);
        av_dict_set(&options, "tune", "ull", 0);
        av_dict_set(&options, "rc", vbr ? "vbr" : "cbr", 0);
        av_dict_set(&options, "rc-lookahead", "0", 0);
        av_dict_set(&options, "zerolatency", "1", 0);
        av_dict_set(&options, "forced-idr", "1", 0);
        av_dict_set(&options, "delay", "0", 0);
        if (vbr) av_dict_set_int(&options, "cq", quality, 0);
        status = avcodec_open2(codec, encoder, &options);
        av_dict_free(&options);
        return status < 0 ? fail("open D3D11 NVENC encoder", status) : 0;
    }

    int compose() {
        int status = av_hwframe_get_buffer(surfaces, frame, 0);
        if (status < 0) return fail("acquire NV12 texture", status);
        std::vector<ComPtr<ID3D11VideoProcessorInputView>> views(sources.size());
        std::vector<D3D11_VIDEO_PROCESSOR_STREAM> streams(sources.size());
        for (size_t i = 0; i < sources.size(); ++i) {
            const AVFrame* input = sources[i]->frame;
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc{};
            desc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            desc.Texture2D.ArraySlice = static_cast<UINT>(reinterpret_cast<uintptr_t>(input->data[1]));
            if (FAILED(video->CreateVideoProcessorInputView(reinterpret_cast<ID3D11Texture2D*>(input->data[0]), enumerator.Get(), &desc, views[i].GetAddressOf())))
                return fail("create captured texture view");
            streams[i].Enable = TRUE;
            streams[i].pInputSurface = views[i].Get();
        }
        ComPtr<ID3D11VideoProcessorOutputView> target;
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc{};
        desc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        if (FAILED(video->CreateVideoProcessorOutputView(reinterpret_cast<ID3D11Texture2D*>(frame->data[0]), enumerator.Get(), &desc, target.GetAddressOf())))
            return fail("create NV12 output view");
        // Empty input is used by the hardware smoke test. It exercises composition
        // and NVENC on a synthetic solid surface without capturing the desktop.
        D3D11_VIDEO_COLOR background{};
        background.YCbCr = {0.0625f, 0.5f, 0.5f, 1.0f};
        if (sources.empty()) background.YCbCr.Y = 0.25f + 0.125f * ((last_pts / 16667) & 3);
        context->VideoProcessorSetOutputBackgroundColor(processor.Get(), TRUE, &background);
        if (FAILED(context->VideoProcessorBlt(processor.Get(), target.Get(), 0, static_cast<UINT>(streams.size()), streams.data())))
            return fail("compose GPU textures");
        return 0;
    }

    int receive(uint8_t* buffer, int capacity, int64_t* pts, int* key) {
        int status = avcodec_receive_packet(codec, packet);
        if (status == AVERROR(EAGAIN)) return 0;
        if (status < 0) return fail("read encoded packet", status);
        if (!reading.empty()) { av_frame_free(&reading.front()); reading.pop_front(); }
        int size = packet->size;
        if (size > capacity) size = fail("encoded packet exceeds media limit", AVERROR(ENOSPC));
        else {
            std::memcpy(buffer, packet->data, size);
            *pts = packet->pts;
            *key = !!(packet->flags & AV_PKT_FLAG_KEY);
        }
        av_packet_unref(packet);
        return size;
    }

    void sleep_until(int64_t when) {
        auto remaining = when - av_gettime_relative();
        if (remaining <= 0) return;
        LARGE_INTEGER due;
        due.QuadPart = -remaining * 10;
        if (timer && SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE)) WaitForSingleObject(timer, INFINITE);
        else av_usleep(static_cast<unsigned>(remaining));
    }

    // Several monitors have no common refresh, so all of them are polled on the same grid.
    int capture_grid(int64_t interval) {
        auto now = av_gettime_relative();
        if (next_capture < now - interval || next_capture > now + interval) next_capture = now;
        sleep_until(next_capture);
        next_capture += interval;
        auto start = av_gettime_relative();
        for (auto& source : sources) {
            av_frame_unref(source->frame);
            int status = av_buffersink_get_frame(source->sink, source->frame);
            if (status < 0) return status;
        }
        timings.capture_us = av_gettime_relative() - start;
        return 0;
    }

    // One monitor is captured when it changes. A still picture is repeated a little below the requested rate, late
    // enough for a monitor that refreshes slightly slower than that never to get a repetition before its next picture.
    int capture_change(int64_t interval) {
        auto& source = *sources[0];
        if (next_capture > av_gettime_relative() + interval) next_capture = 0;
        sleep_until(next_capture);
        for (;;) {
            auto start = av_gettime_relative();
            av_frame_unref(source.frame);
            int status = av_buffersink_get_frame(source.sink, source.frame);
            if (status < 0) return status;
            auto now = av_gettime_relative();
            // ddagrab repeats a picture by referencing the same texture again.
            bool changed = source.frame->data[0] != source.texture || source.frame->data[1] != source.slice;
            if (!changed && now - last_capture < interval * 11 / 10) continue;
            source.texture = source.frame->data[0];
            source.slice = source.frame->data[1];
            last_capture = now;
            timings.capture_us = now - start;
            // The average never exceeds the requested rate, but one picture may come early to follow the monitor.
            if (changed) next_capture = std::max(next_capture + interval * 97 / 100, now + interval * 3 / 4);
            return 0;
        }
    }

    int read(uint8_t* buffer, int capacity, int64_t* pts, int* key, bool force_key, int target_bitrate, int target_fps, int buffer_ms) {
        timings = {};
        int rate = std::clamp(target_fps, 5, codec->framerate.num);
        int64_t interval = 1000000 / rate;
        if (rate != previous_rate) next_capture = 0;
        previous_rate = rate;
        int captured = sources.size() == 1 ? capture_change(interval) : capture_grid(interval);
        if (captured == AVERROR(EAGAIN)) return 0;
        if (captured < 0) return fail("read desktop texture", captured);
        timings.captured = 1;
        auto start = av_gettime_relative();
        buffer_ms = std::clamp(buffer_ms, 16, 250);
        if (target_bitrate >= 500000 && target_bitrate <= 100000000 && (target_bitrate != codec->bit_rate || buffer_ms != previous_buffer)) {
            codec->bit_rate = codec->rc_max_rate = target_bitrate;
            codec->rc_buffer_size = std::max<int64_t>(target_bitrate / codec->framerate.num, int64_t(target_bitrate) * buffer_ms / 1000);
            previous_buffer = buffer_ms;
        }
        int status = compose();
        timings.compose_us = av_gettime_relative() - start;
        if (status < 0) return status;

        start = av_gettime_relative();
        if (!origin) origin = start;
        last_pts = std::max(last_pts + 1, start - origin);
        frame->pts = last_pts;
        frame->pict_type = force_key || last_pts >= next_key ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;
        if (frame->pict_type == AV_PICTURE_TYPE_I) next_key = last_pts + key_interval;
        if (backend != NVENC) {
            if (reading.size() >= 4) return fail("encoder does not answer", AVERROR(ETIMEDOUT));
            auto texture = av_frame_clone(frame);
            if (!texture) return fail("keep NV12 texture", AVERROR(ENOMEM));
            reading.push_back(texture);
        }
        status = avcodec_send_frame(codec, frame);
        av_frame_unref(frame);
        if (status < 0) return fail("submit NV12 texture", status);
        status = receive(buffer, capacity, pts, key);
        // This encoder works on its own. Leaving now would deliver its picture with the next one.
        if (backend != NVENC)
            while (!status && av_gettime_relative() - start < 60000) {
                sleep_until(av_gettime_relative() + 200);
                status = receive(buffer, capacity, pts, key);
            }
        timings.encode_us = av_gettime_relative() - start;
        return status;
    }
};
} // namespace

API const char* qpv_screen_error() { return error; }

API void* qpv_screen_open(const DisplayRegion* displays, int count, int codec_id, int width, int height,
    int fps, int bitrate, int gop_ms, int buffer_ms, const char* preset, int vbr, int quality, int backend) {
    if ((backend != NVENC && backend != MEDIA_FOUNDATION) || count < 0 || count > 16 || (count && !displays) || (codec_id != 1 && codec_id != 5) || !preset ||
        width < 128 || width > 7680 || height < 128 || height > 4320 || ((width | height) & 1) ||
        fps < 5 || fps > 144 || bitrate < 500000 || bitrate > 100000000 || (gop_ms && gop_ms < 250) || gop_ms > 5000 || buffer_ms < 16 || buffer_ms > 250) {
        fail("screen encoder settings", AVERROR(EINVAL));
        return nullptr;
    }
    try {
        auto encoder = std::make_unique<Encoder>();
        encoder->width = width;
        encoder->height = height;
        encoder->backend = static_cast<Backend>(backend);
        if (encoder->initialize(displays, count, codec_id, fps, bitrate, gop_ms, buffer_ms, preset, vbr != 0, quality) < 0) return nullptr;
        return encoder.release();
    } catch (const std::bad_alloc&) { fail("allocate screen encoder", AVERROR(ENOMEM)); return nullptr; }
}

API int qpv_screen_read(void* handle, uint8_t* buffer, int capacity, int64_t* pts, int* key, int force_key,
    int target_bitrate, int target_fps, int buffer_ms, FrameTimings* timings) {
    if (!handle || !buffer || capacity <= 0 || !pts || !key || !timings) return fail("read screen encoder", AVERROR(EINVAL));
    auto encoder = static_cast<Encoder*>(handle);
    try {
        int status = encoder->read(buffer, capacity, pts, key, force_key != 0, target_bitrate, target_fps, buffer_ms);
        *timings = encoder->timings;
        return status;
    } catch (const std::bad_alloc&) { return fail("allocate screen frame", AVERROR(ENOMEM)); }
}

API void qpv_screen_close(void* handle) { delete static_cast<Encoder*>(handle); }
