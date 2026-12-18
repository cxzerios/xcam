// XCam's WPF video adapter. Hardware-decoding and colour-conversion approach
// adapted from Xiaomi Camera Viewer (MIT); see THIRD-PARTY-NOTICES.md.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <d2d1.h>
#include <dwrite.h>
#include <wrl/client.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
}

using Microsoft::WRL::ComPtr;
struct VideoStatistics { int width; int height; uint64_t frames; };
struct DetectionOverlay { float x, y, width, height, score; int category; };

static void require(HRESULT result, const char* operation) {
    if (FAILED(result)) {
        char message[256];
        snprintf(message, sizeof(message), "%s failed (0x%08lX). Check your GPU driver and HEVC/H.264 support.", operation, (unsigned long)result);
        throw std::runtime_error(message);
    }
}
static void avrequire(int result, const char* operation) {
    if (result < 0) {
        char error[AV_ERROR_MAX_STRING_SIZE];
        av_strerror(result, error, sizeof(error));
        throw std::runtime_error(std::string(operation) + ": " + error);
    }
}
static void writeError(const std::string& text, char* output, int capacity) {
    if (output && capacity > 0) {
        size_t length = std::min(text.size(), size_t(capacity - 1));
        memcpy(output, text.data(), length); output[length] = 0;
    }
}

class VideoRenderer {
public:
    HWND window;
    std::string error;
    VideoStatistics stats{};
    bool captureNext = false;
    AVFrame* aiFrame = nullptr;
    AVFrame* aiCpu = nullptr;
    int aiInputBgr(uint8_t* output, int count, int edge) {
        if (!aiFrame || !output || edge < 320 || edge > 1280 || count != 3 * edge * edge) return 0;
        if (!aiCpu) aiCpu = av_frame_alloc();
        if (!aiCpu) return -1;
        if (aiCpu->width != aiFrame->width || aiCpu->height != aiFrame->height) av_frame_unref(aiCpu);
        int result = av_hwframe_transfer_data(aiCpu, aiFrame, 0);
        av_frame_free(&aiFrame);
        if (result < 0 || aiCpu->format != AV_PIX_FMT_NV12) return -1;
        std::fill(output, output + count, uint8_t(114));
        double scale = std::min(double(edge) / aiCpu->width, double(edge) / aiCpu->height);
        int w = int(aiCpu->width * scale), h = int(aiCpu->height * scale);
        for (int y = 0; y < h; ++y) for (int x = 0; x < w; ++x) {
            int sx = std::min(aiCpu->width - 1, int(x / scale)), sy = std::min(aiCpu->height - 1, int(y / scale));
            float yy = float(aiCpu->data[0][sy * aiCpu->linesize[0] + sx]) - 16;
            auto uv = aiCpu->data[1] + (sy / 2) * aiCpu->linesize[1] + (sx / 2) * 2;
            float u = float(uv[0]) - 128, v = float(uv[1]) - 128;
            int p = (y * edge + x) * 3;
            output[p] = uint8_t(std::clamp(1.164f * yy + 2.112f * u, 0.0f, 255.0f));
            output[p + 1] = uint8_t(std::clamp(1.164f * yy - .213f * u - .533f * v, 0.0f, 255.0f));
            output[p + 2] = uint8_t(std::clamp(1.164f * yy + 1.793f * v, 0.0f, 255.0f));
        }
        return 1;
    }
    int aiInput(float* output, int count) {
        if (!aiFrame || count != 3 * 1280 * 1280) return 0;
        AVFrame* cpu = av_frame_alloc();
        if (!cpu) return -1;
        int result = av_hwframe_transfer_data(cpu, aiFrame, 0);
        av_frame_free(&aiFrame);
        if (result < 0 || cpu->format != AV_PIX_FMT_NV12) { av_frame_free(&cpu); return -1; }
        std::fill(output, output + count, 114.0f);
        double scale = std::min(1280.0 / cpu->width, 1280.0 / cpu->height);
        int w = int(cpu->width * scale), h = int(cpu->height * scale);
        for (int y = 0; y < h; ++y) for (int x = 0; x < w; ++x) {
            int sx = std::min(cpu->width - 1, int(x / scale)), sy = std::min(cpu->height - 1, int(y / scale));
            float yy = float(cpu->data[0][sy * cpu->linesize[0] + sx]) - 16;
            auto uv = cpu->data[1] + (sy / 2) * cpu->linesize[1] + (sx / 2) * 2;
            float u = float(uv[0]) - 128, v = float(uv[1]) - 128;
            int p = y * 1280 + x;
            output[p] = std::clamp(1.164f * yy + 2.112f * u, 0.0f, 255.0f);
            output[1280 * 1280 + p] = std::clamp(1.164f * yy - .213f * u - .533f * v, 0.0f, 255.0f);
            output[2 * 1280 * 1280 + p] = std::clamp(1.164f * yy + 1.793f * v, 0.0f, 255.0f);
        }
        av_frame_free(&cpu); return 1;
    }
    double zoom = 1, centerX = 0.5, centerY = 0.5;
    std::vector<DetectionOverlay> boxes;
    ComPtr<ID2D1Factory> drawingFactory;
    ComPtr<IDWriteFactory> textFactory;
    ComPtr<IDWriteTextFormat> textFormat;
    void drawBoxes(ID3D11Texture2D* buffer, const RECT& clip, double left, double top, double width, double height) {
        if (boxes.empty()) return;
        if (!drawingFactory) {
            require(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, drawingFactory.GetAddressOf()), "Detection drawing factory");
            require(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory), reinterpret_cast<IUnknown**>(textFactory.GetAddressOf())), "Detection text factory");
            require(textFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 13, L"en-us", &textFormat), "Detection text format");
        }
        ComPtr<IDXGISurface> surface;
        require(buffer->QueryInterface(IID_PPV_ARGS(&surface)), "Detection surface");
        ComPtr<ID2D1RenderTarget> target;
        auto properties = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_DEFAULT,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
        require(drawingFactory->CreateDxgiSurfaceRenderTarget(surface.Get(), &properties, &target), "Detection render target");
        ComPtr<ID2D1SolidColorBrush> brush, background;
        require(target->CreateSolidColorBrush(D2D1::ColorF(1, 1, 1), &brush), "Detection brush");
        require(target->CreateSolidColorBrush(D2D1::ColorF(0.02f, .04f, .08f, .90f), &background), "Detection background");
        target->BeginDraw();
        target->PushAxisAlignedClip(D2D1::RectF(float(clip.left), float(clip.top), float(clip.right), float(clip.bottom)), D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
        for (auto& box : boxes) {
            float x = float(left + (box.x - box.width / 2) * width), y = float(top + (box.y - box.height / 2) * height);
            float right = x + float(box.width * width), bottom = y + float(box.height * height);
            if (right <= clip.left || x >= clip.right || bottom <= clip.top || y >= clip.bottom) continue;
            bool animal = box.category >= 14 && box.category <= 23;
            brush->SetColor(box.category == 0 ? D2D1::ColorF(.2f, .7f, 1) : animal ? D2D1::ColorF(1, .72f, .2f) : D2D1::ColorF(.25f, .9f, .65f));
            target->DrawRectangle(D2D1::RectF(x, y, right, bottom), brush.Get(), 2);
            const wchar_t* label = L"Vehicle";
            switch (box.category) {
                case 0: label = L"Person"; break; case 1: label = L"Bicycle"; break;
                case 2: label = L"Car"; break; case 3: label = L"Motorcycle"; break;
                case 5: label = L"Bus"; break; case 7: label = L"Truck"; break;
                default: if (animal) { static const wchar_t* names[] = {L"Bird",L"Cat",L"Dog",L"Horse",L"Sheep",L"Cow",L"Elephant",L"Bear",L"Zebra",L"Giraffe"}; label = names[box.category - 14]; }
            }
            wchar_t text[80];
            swprintf_s(text, L"%s%s %.0f%%", animal && box.score < .65f ? L"Possible " : L"", label, box.score * 100);
            float labelWidth = std::min(float(clip.right - clip.left), float(wcslen(text) * 8 + 12));
            float tx = std::clamp(x, float(clip.left), float(clip.right) - labelWidth);
            float ty = std::clamp(y - 25, float(clip.top), std::max(float(clip.top), float(clip.bottom) - 25));
            auto area = D2D1::RectF(tx, ty, tx + labelWidth, ty + 25);
            target->FillRectangle(area, background.Get());
            target->DrawText(text, UINT32(wcslen(text)), textFormat.Get(), D2D1::RectF(tx + 5, ty + 3, area.right, area.bottom), brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        target->PopAxisAlignedClip();
        require(target->EndDraw(), "Drawing detections");
    }
    std::vector<uint32_t> diagnosticPixels;
    UINT diagnosticWidth = 0, diagnosticHeight = 0;
    explicit VideoRenderer(HWND target) : window(target) {}
    ~VideoRenderer() {
        av_frame_free(&aiCpu);
        av_frame_free(&aiFrame);
        avcodec_free_context(&decoder);
        av_buffer_unref(&hardware);
        av_frame_free(&frame);
        av_packet_free(&packet);
    }

    void initialize() {
        if (!IsWindow(window)) throw std::runtime_error("The video window is not ready.");
        D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        require(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            levels, 2, D3D11_SDK_VERSION, &device, nullptr, &context), "Direct3D device creation");
        require(device.As(&videoDevice), "GPU video interface");
        require(context.As(&videoContext), "GPU video context");
        require(context.As(&multithread), "GPU multithread interface");
        multithread->SetMultithreadProtected(TRUE);
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        require(device.As(&dxgi), "DXGI device");
        require(dxgi->GetAdapter(&adapter), "DXGI adapter");
        require(adapter->GetParent(IID_PPV_ARGS(&factory)), "DXGI factory");
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = 1; desc.Height = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        require(factory->CreateSwapChainForHwnd(device.Get(), window, &desc, nullptr, nullptr, &swapchain), "Video swap chain");
        factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
        if (avcodec_version() >> 16 != LIBAVCODEC_VERSION_MAJOR || avutil_version() >> 16 != LIBAVUTIL_VERSION_MAJOR)
            throw std::runtime_error("The FFmpeg DLL versions do not match the renderer. Restore the supplied DLLs.");
    }

    void openDecoder(int codec) {
        if (decoder && codec == activeCodec) return;
        avcodec_free_context(&decoder);
        av_buffer_unref(&hardware);
        AVCodecID id = codec == 2 ? AV_CODEC_ID_HEVC : codec == 1 ? AV_CODEC_ID_H264 : AV_CODEC_ID_NONE;
        const AVCodec* implementation = avcodec_find_decoder(id);
        if (!implementation) throw std::runtime_error("Unsupported camera video codec.");
        hardware = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
        if (!hardware) throw std::bad_alloc();
        auto* hw = (AVD3D11VADeviceContext*)((AVHWDeviceContext*)hardware->data)->hwctx;
        hw->device = device.Get(); hw->device->AddRef();
        hw->device_context = context.Get(); hw->device_context->AddRef();
        // FFmpeg and the video processor share one GPU and immediate context.
        hw->lock_ctx = multithread.Get();
        hw->lock = [](void* p) { ((ID3D10Multithread*)p)->Enter(); };
        hw->unlock = [](void* p) { ((ID3D10Multithread*)p)->Leave(); };
        avrequire(av_hwdevice_ctx_init(hardware), "GPU decoder device");
        decoder = avcodec_alloc_context3(implementation);
        if (!decoder) throw std::bad_alloc();
        decoder->hw_device_ctx = av_buffer_ref(hardware);
        if (!decoder->hw_device_ctx) throw std::bad_alloc();
        decoder->get_format = [](AVCodecContext*, const AVPixelFormat* formats) {
            for (auto* p = formats; *p != AV_PIX_FMT_NONE; ++p)
                if (*p == AV_PIX_FMT_D3D11) return *p;
            return AV_PIX_FMT_NONE;
        };
        decoder->thread_count = 1;
        decoder->flags |= AV_CODEC_FLAG_LOW_DELAY;
        avrequire(avcodec_open2(decoder, implementation, nullptr), "Opening hardware decoder");
        if (!frame) frame = av_frame_alloc();
        if (!packet) packet = av_packet_alloc();
        if (!frame || !packet) throw std::bad_alloc();
        activeCodec = codec;
    }

    int push(const uint8_t* bytes, int length, int codec, int64_t pts) {
        if (!bytes || length <= 0) throw std::runtime_error("Empty video packet.");
        openDecoder(codec);
        // Own a padded packet: libavcodec requires AV_INPUT_BUFFER_PADDING_SIZE
        // zero bytes beyond the packet. A pinned managed byte[] is not enough.
        av_packet_unref(packet);
        avrequire(av_new_packet(packet, length), "Video packet allocation");
        memcpy(packet->data, bytes, length);
        packet->pts = packet->dts = pts;
        uint64_t before = stats.frames;
        int result = avcodec_send_packet(decoder, packet);
        if (result == AVERROR(EAGAIN)) {
            drain(); result = avcodec_send_packet(decoder, packet);
        }
        av_packet_unref(packet);
        if (result == AVERROR_INVALIDDATA) return 0;
        avrequire(result, "Decoding camera video");
        drain();
        return int(stats.frames - before);
    }

    void testPattern() {
        constexpr int w = 640, h = 360;
        std::vector<uint8_t> pixels(w * h * 3 / 2, 128);
        // Black-to-white limited-range bars exercise NV12 -> RGB and sizing.
        for (int y = 0; y < h; ++y)
            for (int x = 0; x < w; ++x) pixels[y * w + x] = uint8_t(16 + (x / 80) * 31);
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w; desc.Height = h; desc.MipLevels = 1; desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_NV12; desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT; desc.BindFlags = D3D11_BIND_DECODER;
        D3D11_SUBRESOURCE_DATA data{};
        data.pSysMem = pixels.data(); data.SysMemPitch = w;
        ComPtr<ID3D11Texture2D> texture;
        require(device->CreateTexture2D(&desc, &data, &texture), "Diagnostic video texture");
        render(texture.Get(), 0, w, h, false, AVCOL_SPC_BT709, true);
    }

private:
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D10Multithread> multithread;
    ComPtr<ID3D11VideoDevice> videoDevice;
    ComPtr<ID3D11VideoContext> videoContext;
    ComPtr<IDXGISwapChain1> swapchain;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    AVCodecContext* decoder = nullptr;
    AVBufferRef* hardware = nullptr;
    AVFrame* frame = nullptr;
    AVPacket* packet = nullptr;
    int activeCodec = 0;
    UINT outputWidth = 1, outputHeight = 1;
    UINT inputWidth = 0, inputHeight = 0;

    void drain() {
        while (true) {
            int result = avcodec_receive_frame(decoder, frame);
            if (result == AVERROR(EAGAIN) || result == AVERROR_EOF) break;
            avrequire(result, "Receiving decoded video");
            try {
                if (frame->format != AV_PIX_FMT_D3D11) throw std::runtime_error("GPU decoding is unavailable for this camera format.");
                render((ID3D11Texture2D*)frame->data[0], UINT((uintptr_t)frame->data[1]),
                    frame->width, frame->height, frame->color_range == AVCOL_RANGE_JPEG, frame->colorspace);
                stats.width = frame->width; stats.height = frame->height; ++stats.frames;
                if (captureNext) {
                    av_frame_free(&aiFrame); aiFrame = av_frame_clone(frame); captureNext = false;
                }
            } catch (...) { av_frame_unref(frame); throw; }
            av_frame_unref(frame);
        }
    }

    void render(ID3D11Texture2D* input, UINT slice, UINT width, UINT height, bool fullRange, AVColorSpace colorSpace, bool diagnostic = false) {
        RECT client{};
        if (!GetClientRect(window, &client)) throw std::runtime_error("The video window was closed.");
        UINT w = std::max<LONG>(1, client.right), h = std::max<LONG>(1, client.bottom);
        if (w != outputWidth || h != outputHeight) {
            context->OMSetRenderTargets(0, nullptr, nullptr);
            require(swapchain->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, 0), "Resizing video");
            outputWidth = w; outputHeight = h;
            enumerator.Reset(); processor.Reset();
        }
        if (!processor || inputWidth != width || inputHeight != height) {
            processor.Reset(); enumerator.Reset();
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
            desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            desc.InputWidth = width; desc.InputHeight = height;
            desc.OutputWidth = w; desc.OutputHeight = h;
            desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            require(videoDevice->CreateVideoProcessorEnumerator(&desc, &enumerator), "Video processor capabilities");
            require(videoDevice->CreateVideoProcessor(enumerator.Get(), 0, &processor), "GPU colour conversion");
            inputWidth = width; inputHeight = height;
        }
        ComPtr<ID3D11Texture2D> backbuffer;
        require(swapchain->GetBuffer(0, IID_PPV_ARGS(&backbuffer)), "Video backbuffer");
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outputDesc{};
        outputDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorOutputView> outputView;
        require(videoDevice->CreateVideoProcessorOutputView(backbuffer.Get(), enumerator.Get(), &outputDesc, &outputView), "Video output view");
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inputDesc{};
        inputDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        inputDesc.Texture2D.ArraySlice = slice;
        ComPtr<ID3D11VideoProcessorInputView> inputView;
        require(videoDevice->CreateVideoProcessorInputView(input, enumerator.Get(), &inputDesc, &inputView), "Video input view");
        double scale = std::min(double(w) / width, double(h) / height) * zoom;
        double dw = width * scale, dh = height * scale;
        double halfX = std::min(0.5, w / (2 * dw)), halfY = std::min(0.5, h / (2 * dh));
        double left = w / 2.0 - std::clamp(centerX, halfX, 1 - halfX) * dw;
        double top = h / 2.0 - std::clamp(centerY, halfY, 1 - halfY) * dh;
        RECT destination{ LONG(std::ceil(std::max(0.0, left))), LONG(std::ceil(std::max(0.0, top))),
            LONG(std::floor(std::min(double(w), left + dw))), LONG(std::floor(std::min(double(h), top + dh))) };
        RECT source{ std::clamp<LONG>(LONG(std::round((destination.left - left) / dw * width)), 0, LONG(width) - 1),
            std::clamp<LONG>(LONG(std::round((destination.top - top) / dh * height)), 0, LONG(height) - 1),
            std::clamp<LONG>(LONG(std::round((destination.right - left) / dw * width)), 1, LONG(width)),
            std::clamp<LONG>(LONG(std::round((destination.bottom - top) / dh * height)), 1, LONG(height)) };
        videoContext->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &source);
        videoContext->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &destination);
        videoContext->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        videoContext->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE cs{};
        cs.YCbCr_Matrix = colorSpace == AVCOL_SPC_BT470BG || colorSpace == AVCOL_SPC_SMPTE170M ? 0 : 1;
        cs.Nominal_Range = fullRange ? D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255 : D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        videoContext->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &cs);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{};
        videoContext->VideoProcessorSetOutputColorSpace(processor.Get(), &rgb);
        D3D11_VIDEO_COLOR black{};
        black.RGBA.A = 1;
        videoContext->VideoProcessorSetOutputBackgroundColor(processor.Get(), FALSE, &black);
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE; stream.pInputSurface = inputView.Get();
        require(videoContext->VideoProcessorBlt(processor.Get(), outputView.Get(), 0, 1, &stream), "Presenting GPU video");
        drawBoxes(backbuffer.Get(), destination, left, top, dw, dh);
        if (diagnostic) {
            // Readback is diagnostic-only; live zoom never copies video to CPU/WPF.
            D3D11_TEXTURE2D_DESC desc{}; backbuffer->GetDesc(&desc);
            desc.BindFlags = 0; desc.MiscFlags = 0; desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            ComPtr<ID3D11Texture2D> staging;
            require(device->CreateTexture2D(&desc, nullptr, &staging), "Diagnostic readback texture");
            context->CopyResource(staging.Get(), backbuffer.Get());
            D3D11_MAPPED_SUBRESOURCE mapped{};
            require(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "Diagnostic readback");
            diagnosticPixels.resize(size_t(w) * h); diagnosticWidth = w; diagnosticHeight = h;
            for (UINT y = 0; y < h; ++y) memcpy(diagnosticPixels.data() + size_t(y) * w, static_cast<uint8_t*>(mapped.pData) + size_t(y) * mapped.RowPitch, size_t(w) * 4);
            context->Unmap(staging.Get(), 0);
        }
        HRESULT present = swapchain->Present(0, 0);
        if (present != DXGI_STATUS_OCCLUDED) require(present, "Presenting video window");
    }
};

#define API extern "C" __declspec(dllexport)
// Invoked only on the video worker. Normalized coordinates use the uncropped source frame.
API int xcv_set_boxes(VideoRenderer* renderer, const DetectionOverlay* boxes, int count) {
    if (!renderer || count < 0 || count > 256 || (count && !boxes)) return -1;
    try {
        renderer->boxes.clear();
        for (int i = 0; i < count; ++i) {
            const auto& b = boxes[i];
            if (!std::isfinite(b.x) || !std::isfinite(b.y) || !std::isfinite(b.width) || !std::isfinite(b.height) || !std::isfinite(b.score) || b.width <= 0 || b.height <= 0) continue;
            renderer->boxes.push_back(b);
        }
        return 0;
    } catch (...) { return -1; }
}
API void xcv_ai_request(VideoRenderer* renderer, int enabled) {
    renderer->captureNext = enabled > 0;
    if (enabled <= 0) av_frame_free(&renderer->aiFrame);
    if (enabled < 0) av_frame_free(&renderer->aiCpu);
}
API int xcv_ai_input_bgr(VideoRenderer* renderer, uint8_t* output, int count, int edge) {
    try { return renderer->aiInputBgr(output, count, edge); } catch (...) { return -1; }
}
API int xcv_ai_input(VideoRenderer* renderer, float* output, int count) {
    try { return renderer->aiInput(output, count); } catch (...) { return -1; }
}
API void* xcv_create(HWND window, char* error, int capacity) {
    VideoRenderer* renderer = nullptr;
    try { renderer = new VideoRenderer(window); renderer->initialize(); return renderer; }
    catch (const std::exception& e) { writeError(e.what(), error, capacity); delete renderer; return nullptr; }
    catch (...) { writeError("Unexpected video initialization error.", error, capacity); delete renderer; return nullptr; }
}
API int xcv_push(VideoRenderer* renderer, const uint8_t* bytes, int length, int codec, int64_t pts, VideoStatistics* stats) {
    if (!renderer) return -1;
    try { int n = renderer->push(bytes, length, codec, pts); if (stats) *stats = renderer->stats; return n; }
    catch (const std::exception& e) { renderer->error = e.what(); return -1; }
    catch (...) { renderer->error = "Unexpected video decoding error."; return -1; }
}
API int xcv_test_pattern(VideoRenderer* renderer) {
    if (!renderer) return -1;
    try { renderer->testPattern(); return 0; }
    catch (const std::exception& e) { renderer->error = e.what(); return -1; }
    catch (...) { renderer->error = "Unexpected video presentation error."; return -1; }
}
// Called on the renderer's existing video worker, never concurrently with push.
API int xcv_set_view(VideoRenderer* renderer, double zoom, double centerX, double centerY) {
    if (!renderer || !std::isfinite(zoom) || !std::isfinite(centerX) || !std::isfinite(centerY)) return -1;
    renderer->zoom = std::clamp(zoom, 1.0, 8.0);
    renderer->centerX = std::clamp(centerX, 0.0, 1.0); renderer->centerY = std::clamp(centerY, 0.0, 1.0);
    return 0;
}
API int xcv_test_pixel(VideoRenderer* renderer, int x, int y, uint32_t* color) {
    if (!renderer || !color || x < 0 || y < 0 || UINT(x) >= renderer->diagnosticWidth || UINT(y) >= renderer->diagnosticHeight) return -1;
    *color = renderer->diagnosticPixels[size_t(y) * renderer->diagnosticWidth + x]; return 0;
}
API int xcv_error(VideoRenderer* renderer, char* error, int capacity) {
    if (!renderer) return 0;
    writeError(renderer->error, error, capacity);
    return capacity > 0 ? int(std::min(renderer->error.size(), size_t(capacity - 1))) : 0;
}
API void xcv_destroy(VideoRenderer* renderer) { delete renderer; }

