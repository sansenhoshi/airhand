// Win32 session window, Media Foundation decoding and D3D11 video presentation.
// The C ABI takes encoded access units from the existing authenticated session.
#define NOMINMAX
#include <windows.h>
#include <commctrl.h>
#include <d3d11_1.h>
#include <d3d10.h>
#include <dxgi1_3.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <deque>
#include <future>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <tuple>
#include <vector>

struct UniqueWinHandle {
    HANDLE h = nullptr;
    UniqueWinHandle() = default;
    ~UniqueWinHandle() { reset(); }
    UniqueWinHandle(const UniqueWinHandle&) = delete;
    UniqueWinHandle& operator=(const UniqueWinHandle&) = delete;
    UniqueWinHandle(UniqueWinHandle&& other) noexcept : h(other.h) { other.h = nullptr; }
    UniqueWinHandle& operator=(UniqueWinHandle&& other) noexcept {
        if (this != &other) { reset(); h = other.h; other.h = nullptr; }
        return *this;
    }
    void reset() noexcept { if (h) { CloseHandle(h); h = nullptr; } }
};

using Microsoft::WRL::ComPtr;
using Callback = void (*)(void*, unsigned, unsigned, unsigned, const char*);
constexpr UINT UPDATE = WM_APP + 1, INSPECT = WM_APP + 2, STOP = WM_APP + 3;
constexpr UINT EMBED = WM_APP + 4, FOCUS_VIDEO = WM_APP + 5, BLUR_VIDEO = WM_APP + 6;
constexpr UINT DETACH_VIDEO = WM_APP + 7;
constexpr UINT INSPECT_INPUT = WM_APP + 8;
constexpr UINT CURSOR_UPDATE = WM_APP + 9, INSPECT_CURSOR = WM_APP + 10, INSPECT_PROCESSOR = WM_APP + 11;
constexpr UINT INSPECT_TIMING = WM_APP + 12;
constexpr UINT VIDEO_READY = WM_APP + 13;
constexpr ULONG_PTR AIRHAND_INJECTED = 0x41697248;

struct Failure : std::runtime_error {
    HRESULT hr;
    Failure(HRESULT code, const char* where) : std::runtime_error(where), hr(code) {}
};
static void check(HRESULT hr, const char* where) { if (FAILED(hr)) throw Failure(hr, where); }
static bool mediaAvailable() {
    static HMODULE platform = LoadLibraryW(L"mfplat.dll");
    return platform != nullptr;
}
static std::wstring wide(const char* text) {
    int count = MultiByteToWideChar(CP_UTF8, 0, text, -1, nullptr, 0);
    if (count <= 1) return {};
    std::wstring result(count, 0);
    MultiByteToWideChar(CP_UTF8, 0, text, -1, result.data(), count);
    result.pop_back();
    return result;
}

struct Graphics {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> videoContext;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<IDXGISwapChain1> swap;
    ComPtr<ID3D11VideoProcessorEnumerator> enumeration;
    ComPtr<ID3D11VideoProcessor> processor;
    UINT inputWidth = 0, inputHeight = 0;
    uint64_t processorCreations = 0;
    HWND target = nullptr;
    UINT width = 0, height = 0;
    bool embedded = false;
    // Composition hosts submit physical pixels on the renderer thread. The
    // legacy HWND path continues to query its client rectangle below.
    bool composition = false;
    UINT surfaceWidth = 1280, surfaceHeight = 720;
    UINT swapFlags = 0;
    UINT presentFlags = 0;
    UniqueWinHandle latencyWaitable;
    std::array<float, 4> crop{0, 0, 1, 1};
    std::vector<std::tuple<ID3D11Texture2D*, UINT, ComPtr<ID3D11VideoProcessorInputView>>> inputViews;
    std::vector<std::pair<ID3D11Texture2D*, ComPtr<ID3D11VideoProcessorOutputView>>> outputViews;

    void initialize(HWND window = nullptr, bool forComposition = false) {
        inputViews.clear(); outputViews.clear(); latencyWaitable.reset(); swapFlags = presentFlags = 0;
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context), "D3D11CreateDevice");
        check(device.As(&video), "ID3D11VideoDevice");
        check(context.As(&videoContext), "ID3D11VideoContext");
        ComPtr<ID3D10Multithread> multithread;
        if (SUCCEEDED(context.As(&multithread))) multithread->SetMultithreadProtected(TRUE);
        UINT token = 0;
        check(MFCreateDXGIDeviceManager(&token, &manager), "MFCreateDXGIDeviceManager");
        check(manager->ResetDevice(device.Get(), token), "ResetDevice");
        target = window;
        composition = forComposition;
        if (!window && !composition) return;
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        check(device.As(&dxgi), "IDXGIDevice");
        ComPtr<IDXGIDevice1> latency;
        check(dxgi.As(&latency), "IDXGIDevice1");
        check(latency->SetMaximumFrameLatency(1), "SetMaximumFrameLatency");
        check(dxgi->GetAdapter(&adapter), "GetAdapter");
        check(adapter->GetParent(IID_PPV_ARGS(&factory)), "IDXGIFactory2");
        DXGI_SWAP_CHAIN_DESC1 description{};
        description.Width = 1280; description.Height = 720;
        description.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        description.SampleDesc.Count = 1;
        description.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        description.BufferCount = 2;
        description.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        description.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        if (composition) {
            description.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
            description.Scaling = DXGI_SCALING_STRETCH;
            description.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
            swapFlags = description.Flags;
            check(factory->CreateSwapChainForComposition(device.Get(), &description, nullptr, &swap), "CreateSwapChainForComposition");
            ComPtr<IDXGISwapChain2> chain2;
            if (SUCCEEDED(swap.As(&chain2))) {
                chain2->SetMaximumFrameLatency(1);
                latencyWaitable.h = chain2->GetFrameLatencyWaitableObject();
            }
        } else {
            check(factory->CreateSwapChainForHwnd(device.Get(), window, &description, nullptr, nullptr, &swap), "CreateSwapChainForHwnd");
            factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
        }
        width = 1280; height = 720;
    }
    bool resize() {
        RECT client{};
        if (!composition) GetClientRect(target, &client);
        UINT w = composition ? surfaceWidth : std::max<LONG>(1, client.right);
        UINT h = composition ? surfaceHeight : std::max<LONG>(1, client.bottom);
        if (w == width && h == height) return false;
        inputViews.clear(); outputViews.clear();
        processor.Reset(); enumeration.Reset();
        context->OMSetRenderTargets(0, nullptr, nullptr);
        check(swap->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, swapFlags), "ResizeBuffers");
        width = w; height = h;
        return true;
    }
    void useSurface(const ComPtr<IDXGISwapChain1>& surface, UINT flags, UINT presentOptions) {
        inputViews.clear();
        outputViews.clear();
        processor.Reset();
        enumeration.Reset();
        context->OMSetRenderTargets(0, nullptr, nullptr);
        swap = surface;
        swapFlags = flags;
        presentFlags = presentOptions;
        DXGI_SWAP_CHAIN_DESC1 description{};
        check(swap->GetDesc1(&description), "GetDesc1");
        width = description.Width;
        height = description.Height;
    }
    RECT destination(UINT sourceWidth, UINT sourceHeight) const {
        double scale = std::min(double(width) / sourceWidth, double(height) / sourceHeight);
        LONG w = LONG(sourceWidth * scale), h = LONG(sourceHeight * scale);
        LONG x = (LONG(width) - w) / 2, y = (LONG(height) - h) / 2;
        return {x, y, x + w, y + h};
    }
    bool present(ID3D11Texture2D* texture, UINT slice, UINT sourceWidth, UINT sourceHeight, bool display = true, UINT extraFlags = 0) {
        resize();
        D3D11_TEXTURE2D_DESC input{}; texture->GetDesc(&input);
        if (!processor || inputWidth != input.Width || inputHeight != input.Height) {
            inputViews.clear(); outputViews.clear();
            processor.Reset(); enumeration.Reset();
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
            content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            content.InputFrameRate = {60, 1}; content.OutputFrameRate = {60, 1};
            content.InputWidth = input.Width; content.InputHeight = input.Height;
            content.OutputWidth = width; content.OutputHeight = height;
            content.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            check(video->CreateVideoProcessorEnumerator(&content, &enumeration), "CreateVideoProcessorEnumerator");
            check(video->CreateVideoProcessor(enumeration.Get(), 0, &processor), "CreateVideoProcessor");
            // Remote desktop pixels must not inherit the driver's movie enhancements.
            videoContext->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
            D3D11_VIDEO_PROCESSOR_CAPS caps{};
            check(enumeration->GetVideoProcessorCaps(&caps), "GetVideoProcessorCaps");
            for (UINT filter = 0; filter <= D3D11_VIDEO_PROCESSOR_FILTER_STEREO_ADJUSTMENT; ++filter) {
                if (!(caps.FilterCaps & (1u << filter))) continue;
                D3D11_VIDEO_PROCESSOR_FILTER_RANGE range{};
                auto kind = D3D11_VIDEO_PROCESSOR_FILTER(filter);
                check(enumeration->GetVideoProcessorFilterRange(kind, &range), "GetVideoProcessorFilterRange");
                videoContext->VideoProcessorSetStreamFilter(processor.Get(), 0, kind, FALSE, range.Default);
            }
            // Every host encoder converts full-range desktop RGB to BT.709 studio NV12.
            // The swap chain is full-range RGB; leaving the range undefined loses blacks/whites.
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE studio{}, full{};
            studio.YCbCr_Matrix = 1;
            studio.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
            full.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
            videoContext->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &studio);
            videoContext->VideoProcessorSetOutputColorSpace(processor.Get(), &full);
            ComPtr<ID3D11VideoContext1> colors;
            if (SUCCEEDED(videoContext.As(&colors))) {
                colors->VideoProcessorSetStreamColorSpace1(processor.Get(), 0, DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
                colors->VideoProcessorSetOutputColorSpace1(processor.Get(), DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
            }
            inputWidth = input.Width; inputHeight = input.Height; ++processorCreations;
        }
        ComPtr<ID3D11VideoProcessorInputView> inputView;
        for (const auto& entry : inputViews) {
            if (std::get<0>(entry) == texture && std::get<1>(entry) == slice) {
                inputView = std::get<2>(entry);
                break;
            }
        }
        if (!inputView) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inputDescription{};
            inputDescription.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            inputDescription.Texture2D.ArraySlice = slice / std::max(1u, input.MipLevels);
            inputDescription.Texture2D.MipSlice = slice % std::max(1u, input.MipLevels);
            check(video->CreateVideoProcessorInputView(texture, enumeration.Get(), &inputDescription, &inputView), "CreateVideoProcessorInputView");
            if (inputViews.size() >= 32) inputViews.erase(inputViews.begin());
            inputViews.emplace_back(texture, slice, inputView);
        }
        ComPtr<ID3D11Texture2D> back;
        check(swap->GetBuffer(0, IID_PPV_ARGS(&back)), "GetBuffer");
        ComPtr<ID3D11VideoProcessorOutputView> outputView;
        for (const auto& entry : outputViews) {
            if (entry.first == back.Get()) {
                outputView = entry.second;
                break;
            }
        }
        if (!outputView) {
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outputDescription{};
            outputDescription.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            check(video->CreateVideoProcessorOutputView(back.Get(), enumeration.Get(), &outputDescription, &outputView), "CreateVideoProcessorOutputView");
            if (outputViews.size() >= 4) outputViews.erase(outputViews.begin());
            outputViews.emplace_back(back.Get(), outputView);
        }
        RECT source{LONG(crop[0]*sourceWidth), LONG(crop[1]*sourceHeight), LONG(crop[2]*sourceWidth), LONG(crop[3]*sourceHeight)};
        RECT dest = embedded ? RECT{0, 0, LONG(width), LONG(height)} : destination(sourceWidth, sourceHeight);
        RECT targetRect{0, 0, LONG(width), LONG(height)};
        videoContext->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        videoContext->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &source);
        videoContext->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &dest);
        videoContext->VideoProcessorSetOutputTargetRect(processor.Get(), TRUE, &targetRect);
        D3D11_VIDEO_COLOR color{};
        color.RGBA.A = 1.0f;
        videoContext->VideoProcessorSetOutputBackgroundColor(processor.Get(), FALSE, &color);
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE; stream.pInputSurface = inputView.Get();
        check(videoContext->VideoProcessorBlt(processor.Get(), outputView.Get(), 0, 1, &stream), "VideoProcessorBlt");
        if (!display) return true;
        HRESULT hr = swap->Present(0, presentFlags | extraFlags);
        if ((extraFlags & DXGI_PRESENT_DO_NOT_WAIT) && (hr == DXGI_ERROR_WAS_STILL_DRAWING || hr == DXGI_STATUS_OCCLUDED)) return false;
        check(hr, "Present");
        return true;
    }
};

static GUID subtype(unsigned codec) {
    if (codec == 1) return MFVideoFormat_HEVC;
    if (codec == 2) return MFVideoFormat_AV1;
    return MFVideoFormat_H264;
}

struct DecoderWakeState {
    std::mutex lock;
    ComPtr<IMFAsyncResult> result;
    bool pending = false, armed = false, closed = false;
    std::mutex* hostMutex = nullptr;
    std::condition_variable* hostWake = nullptr;
    std::atomic<bool> ready{false};
};

class DecoderEventCallback final : public IMFAsyncCallback {
    std::atomic<ULONG> refs{1};
    std::shared_ptr<DecoderWakeState> state;
public:
    explicit DecoderEventCallback(std::shared_ptr<DecoderWakeState> s) : state(std::move(s)) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (iid == __uuidof(IUnknown) || iid == __uuidof(IMFAsyncCallback)) {
            *out = static_cast<IMFAsyncCallback*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        ULONG r = --refs;
        if (!r) delete this;
        return r;
    }
    HRESULT STDMETHODCALLTYPE GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE Invoke(IMFAsyncResult* res) override {
        // detachWake must wait until the callback finishes using the presenter's
        // mutex and condition variable. Its wait predicate only reads ready atomically.
        std::lock_guard stateLock(state->lock);
        if (state->closed) return S_OK;
        state->result = res;
        state->pending = true;
        state->armed = false;
        state->ready.store(true, std::memory_order_release);
        if (state->hostMutex && state->hostWake) {
            std::lock_guard hostLock(*state->hostMutex);
            state->hostWake->notify_one();
        }
        return S_OK;
    }
};

struct InputSampleSlot {
    ComPtr<IMFSample> sample;
    ComPtr<IMFMediaBuffer> buffer;
    DWORD capacity = 0;
};

struct Decoder {
    Graphics* graphics = nullptr;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    UINT width = 0, height = 0;
    unsigned codec = ~0u;
    unsigned requestedInput = 0;
    bool asynchronous = false;
    std::mutex* hostMutex = nullptr;
    std::condition_variable* hostWake = nullptr;
    std::shared_ptr<DecoderWakeState> wakeState;
    ComPtr<IMFAsyncCallback> wakeCallback;
    std::array<InputSampleSlot, 8> samplePool{};

    ~Decoder() { detachWake(); }
    Decoder() = default;
    Decoder(const Decoder&) = delete;
    Decoder& operator=(const Decoder&) = delete;
    Decoder(Decoder&& other) noexcept { *this = std::move(other); }
    Decoder& operator=(Decoder&& other) noexcept {
        if (this != &other) {
            detachWake();
            graphics = other.graphics;
            transform = std::move(other.transform);
            events = std::move(other.events);
            width = other.width; height = other.height;
            codec = other.codec; requestedInput = other.requestedInput;
            asynchronous = other.asynchronous;
            hostMutex = other.hostMutex; hostWake = other.hostWake;
            wakeState = std::move(other.wakeState);
            wakeCallback = std::move(other.wakeCallback);
            samplePool = std::move(other.samplePool);
            other.graphics = nullptr; other.asynchronous = false; other.requestedInput = 0;
        }
        return *this;
    }
    void bindWake(std::mutex* m, std::condition_variable* cv) noexcept {
        hostMutex = m; hostWake = cv;
    }
    void detachWake() noexcept {
        if (wakeState) {
            std::lock_guard g(wakeState->lock);
            wakeState->closed = true;
            wakeState->result.Reset();
            wakeState->pending = false;
            wakeState->armed = false;
            wakeState->ready.store(false, std::memory_order_release);
        }
        wakeCallback.Reset();
        wakeState.reset();
    }
    bool hasWakeEvent() const noexcept {
        return wakeState && wakeState->ready.load(std::memory_order_acquire);
    }
    template<class Output> void armWake(Output output) {
        if (!asynchronous || !events || !wakeState || !wakeCallback) return;
        pump(output);
        std::lock_guard g(wakeState->lock);
        if (wakeState->closed || wakeState->armed || wakeState->pending) return;
        if (SUCCEEDED(events->BeginGetEvent(wakeCallback.Get(), nullptr))) {
            wakeState->armed = true;
        }
    }

    bool outputType() {
        for (DWORD i = 0; i < 64; ++i) {
            ComPtr<IMFMediaType> type;
            if (FAILED(transform->GetOutputAvailableType(0, i, &type))) break;
            GUID format{}; type->GetGUID(MF_MT_SUBTYPE, &format);
            if (format == MFVideoFormat_NV12 && SUCCEEDED(transform->SetOutputType(0, type.Get(), 0))) return true;
        }
        ComPtr<IMFMediaType> type;
        MFCreateMediaType(&type);
        type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
        MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height);
        type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        return SUCCEEDED(transform->SetOutputType(0, type.Get(), 0));
    }
    void initialize(Graphics& g, unsigned format, UINT w, UINT h) {
        detachWake();
        for (auto& slot : samplePool) { slot.sample.Reset(); slot.buffer.Reset(); slot.capacity = 0; }
        transform.Reset(); events.Reset(); requestedInput = 0; asynchronous = false;
        graphics = &g; codec = format; width = w; height = h;
        MFT_REGISTER_TYPE_INFO input{MFMediaType_Video, subtype(format)};
        HRESULT last = MF_E_TOPO_CODEC_NOT_FOUND;
        for (UINT32 flags : {UINT32(MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER),
                UINT32(MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER)}) {
            IMFActivate** entries = nullptr; UINT32 count = 0;
            if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, flags, &input, nullptr, &entries, &count))) continue;
            for (UINT32 i = 0; i < count; ++i) {
                ComPtr<IMFTransform> candidate;
                HRESULT hr = entries[i]->ActivateObject(IID_PPV_ARGS(&candidate));
                if (FAILED(hr)) { last = hr; continue; }
                ComPtr<IMFAttributes> attributes;
                UINT32 async = 0;
                if (SUCCEEDED(candidate->GetAttributes(&attributes))) {
                    attributes->GetUINT32(MF_TRANSFORM_ASYNC, &async);
                    if (async) attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
                    attributes->SetUINT32(MF_LOW_LATENCY, TRUE);
                }
                hr = candidate->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(g.manager.Get()));
                if (FAILED(hr)) { last = hr; continue; }
                ComPtr<IMFMediaType> type;
                MFCreateMediaType(&type);
                type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                type->SetGUID(MF_MT_SUBTYPE, subtype(format));
                MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, w, h);
                MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, 60, 1);
                type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
                hr = candidate->SetInputType(0, type.Get(), 0);
                if (FAILED(hr)) { last = hr; continue; }
                transform = candidate;
                outputType();
                asynchronous = async != 0;
                if (asynchronous && FAILED(transform.As(&events))) { transform.Reset(); continue; }
                if (asynchronous && hostMutex && hostWake) {
                    wakeState = std::make_shared<DecoderWakeState>();
                    wakeState->hostMutex = hostMutex;
                    wakeState->hostWake = hostWake;
                    wakeCallback.Attach(new DecoderEventCallback(wakeState));
                }
                transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
                transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
                break;
            }
            for (UINT32 i = 0; i < count; ++i) entries[i]->Release();
            CoTaskMemFree(entries);
            if (transform) return;
        }
        throw Failure(last, "Media Foundation decoder initialization");
    }
    template<class Output> void drain(Output output, bool single = false) {
        const unsigned limit = single ? 1u : 16u;
        for (unsigned n = 0; n < limit; ++n) {
            MFT_OUTPUT_STREAM_INFO info{};
            check(transform->GetOutputStreamInfo(0, &info), "GetOutputStreamInfo");
            MFT_OUTPUT_DATA_BUFFER result{};
            ComPtr<IMFSample> allocated;
            if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))) {
                MFCreateSample(&allocated);
                ComPtr<IMFMediaBuffer> buffer;
                check(MFCreateMemoryBuffer(std::max<DWORD>(info.cbSize, width * height * 3 / 2), &buffer), "MFCreateMemoryBuffer(output)");
                allocated->AddBuffer(buffer.Get()); result.pSample = allocated.Get();
            }
            DWORD status = 0;
            HRESULT hr = transform->ProcessOutput(0, 1, &result, &status);
            if (result.pEvents) result.pEvents->Release();
            ComPtr<IMFSample> sample;
            if (result.pSample && result.pSample != allocated.Get()) sample.Attach(result.pSample);
            else sample = allocated;
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return;
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                check(outputType() ? S_OK : MF_E_INVALIDMEDIATYPE, "decoder output format");
                if (asynchronous) return;
                continue;
            }
            check(hr, "ProcessOutput");
            if (!sample) return;
            ComPtr<IMFMediaBuffer> buffer;
            check(sample->GetBufferByIndex(0, &buffer), "GetBufferByIndex");
            ComPtr<IMFDXGIBuffer> surface;
            ComPtr<ID3D11Texture2D> texture;
            UINT slice = 0;
            if (SUCCEEDED(buffer.As(&surface))) {
                check(surface->GetResource(IID_PPV_ARGS(&texture)), "GetResource");
                check(surface->GetSubresourceIndex(&slice), "GetSubresourceIndex");
            } else {
                ComPtr<IMFMediaBuffer> contiguous;
                check(sample->ConvertToContiguousBuffer(&contiguous), "ConvertToContiguousBuffer");
                BYTE* bytes = nullptr; DWORD length = 0;
                check(contiguous->Lock(&bytes, nullptr, &length), "Lock(NV12)");
                D3D11_TEXTURE2D_DESC description{};
                description.Width = (width + 1) & ~1u; description.Height = (height + 1) & ~1u;
                description.MipLevels = 1; description.ArraySize = 1;
                description.Format = DXGI_FORMAT_NV12; description.SampleDesc.Count = 1;
                description.Usage = D3D11_USAGE_DEFAULT; description.BindFlags = D3D11_BIND_RENDER_TARGET;
                UINT pitch = description.Width;
                ComPtr<IMFMediaType> current;
                if (SUCCEEDED(transform->GetOutputCurrentType(0, &current))) {
                    UINT32 stride = 0;
                    if (SUCCEEDED(current->GetUINT32(MF_MT_DEFAULT_STRIDE, &stride))) pitch = stride;
                }
                HRESULT create = E_INVALIDARG;
                if (length >= pitch * description.Height * 3 / 2) {
                    D3D11_SUBRESOURCE_DATA initial{bytes, pitch, length};
                    create = graphics->device->CreateTexture2D(&description, &initial, &texture);
                }
                contiguous->Unlock(); check(create, "CreateTexture2D(NV12)");
            }
            output(texture.Get(), slice);
        }
    }
    template<class Output> void handleEvent(IMFMediaEvent* event, Output& output) {
        MediaEventType type{}; event->GetType(&type);
        HRESULT status = S_OK; event->GetStatus(&status); check(status, "decoder event");
        if (type == METransformNeedInput) ++requestedInput;
        if (type == METransformHaveOutput) drain(output, true);
    }
    template<class Output> void pump(Output output) {
        if (!events) return;
        if (wakeState) {
            ComPtr<IMFAsyncResult> asyncRes;
            {
                std::lock_guard g(wakeState->lock);
                if (wakeState->pending) {
                    asyncRes = std::move(wakeState->result);
                    wakeState->pending = false;
                    wakeState->ready.store(false, std::memory_order_release);
                } else if (wakeState->armed) {
                    return;
                }
            }
            if (asyncRes) {
                ComPtr<IMFMediaEvent> ev;
                HRESULT hr = events->EndGetEvent(asyncRes.Get(), &ev);
                check(hr, "decoder EndGetEvent");
                handleEvent(ev.Get(), output);
            }
        }
        for (unsigned n = 0; n < 64; ++n) {
            ComPtr<IMFMediaEvent> event;
            HRESULT hr = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) return;
            check(hr, "decoder GetEvent");
            handleEvent(event.Get(), output);
        }
    }
    ComPtr<IMFSample> checkoutSample(const BYTE* bytes, size_t len) {
        const DWORD needed = DWORD(len);
        ComPtr<IMFSample> sample;
        ComPtr<IMFMediaBuffer> buffer;
        for (auto& slot : samplePool) {
            if (slot.sample) {
                ULONG rc = slot.sample->AddRef();
                slot.sample->Release();
                if (rc == 1) {
                    if (slot.capacity < needed) {
                        DWORD cap = std::max<DWORD>(needed, 65536);
                        slot.buffer.Reset();
                        check(MFCreateMemoryBuffer(cap, &slot.buffer), "MFCreateMemoryBuffer(pool)");
                        slot.sample->RemoveAllBuffers();
                        slot.sample->AddBuffer(slot.buffer.Get());
                        slot.capacity = cap;
                    }
                    sample = slot.sample;
                    buffer = slot.buffer;
                    break;
                }
            } else {
                DWORD cap = std::max<DWORD>(needed, 65536);
                check(MFCreateSample(&slot.sample), "MFCreateSample(pool)");
                check(MFCreateMemoryBuffer(cap, &slot.buffer), "MFCreateMemoryBuffer(pool)");
                slot.sample->AddBuffer(slot.buffer.Get());
                slot.capacity = cap;
                sample = slot.sample;
                buffer = slot.buffer;
                break;
            }
        }
        if (!sample) {
            check(MFCreateSample(&sample), "MFCreateSample(input)");
            check(MFCreateMemoryBuffer(needed, &buffer), "MFCreateMemoryBuffer(input)");
            sample->AddBuffer(buffer.Get());
        }
        BYTE* target = nullptr;
        check(buffer->Lock(&target, nullptr, nullptr), "Lock(input)");
        memcpy(target, bytes, len);
        buffer->Unlock();
        buffer->SetCurrentLength(needed);
        return sample;
    }
    template<class Output> bool push(const std::vector<BYTE>& data, bool key, uint64_t timestamp, Output output) {
        pump(output);
        if (asynchronous && !requestedInput) return false;
        ComPtr<IMFSample> sample = checkoutSample(data.data(), data.size());
        sample->SetSampleTime(timestamp * 10); sample->SetSampleDuration(10000000 / 60);
        sample->SetUINT32(MFSampleExtension_CleanPoint, key);
        HRESULT hr = transform->ProcessInput(0, sample.Get(), 0);
        if (hr == MF_E_NOTACCEPTING) { if (!asynchronous) drain(output); return false; }
        check(hr, "ProcessInput");
        if (asynchronous) --requestedInput;
        else drain(output);
        return true;
    }
};

static unsigned capabilities() {
    static unsigned result = [] {
        if (!mediaAvailable()) return 0u;
        unsigned mask = 0;
        std::thread probe([&] {
            CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            if (SUCCEEDED(MFStartup(MF_VERSION))) {
                try {
                    Graphics graphics; graphics.initialize();
                    for (unsigned codec = 0; codec < 3; ++codec) {
                        try { Decoder decoder; decoder.initialize(graphics, codec, 2560, 1440); mask |= 1u << codec; }
                        catch (...) {}
                    }
                } catch (...) {}
                MFShutdown();
            }
            CoUninitialize();
        });
        probe.join(); return mask;
    }();
    return result;
}

struct Packet {
    std::vector<BYTE> data;
    unsigned codec, width, height, seq;
    bool key;
    uint64_t timestamp;
};
struct Update { unsigned kind, a, b; std::string text; };
struct CursorUpdate { std::vector<BYTE> packet; };
struct CursorImage {
    std::vector<BYTE> rgba;
    UINT width = 0, height = 0, hotX = 0, hotY = 0;
    HCURSOR handle = nullptr;
};
struct NativeHole { LONG left, top, right, bottom; std::array<LONG,4> radii; };
static_assert(sizeof(NativeHole) == 32, "NativeHole must match the Rust repr(C) layout");
struct Embedding { HWND parent; RECT bounds; std::array<float,4> crop; std::vector<NativeHole> holes; bool visible; };
// Match the opaque CSS popup, including each rounded corner. A rectangular
// cutout (or padding for a CSS shadow) otherwise reveals WebView's black canvas.
static HRGN overlayRegion(const NativeHole& hole, const RECT& bounds) {
    const LONG left = hole.left-bounds.left, top = hole.top-bounds.top;
    const LONG right = hole.right-bounds.left, bottom = hole.bottom-bounds.top;
    HRGN cut = CreateRectRgn(left, top, right, bottom);
    const LONG limit = std::max(0L, std::min(right-left, bottom-top)/2);
    for (unsigned i = 0; i < 4; ++i) {
        const LONG radius = std::clamp(hole.radii[i], 0L, limit);
        if (!radius) continue;
        const bool east = i == 1 || i == 2, south = i >= 2;
        const LONG cx = east ? right-radius : left+radius, cy = south ? bottom-radius : top+radius;
        HRGN corner = CreateRectRgn(east ? cx : left, south ? cy : top, east ? right : cx, south ? bottom : cy);
        HRGN circle = CreateEllipticRgn(cx-radius, cy-radius, cx+radius, cy+radius);
        CombineRgn(corner, corner, circle, RGN_DIFF);
        CombineRgn(cut, cut, corner, RGN_DIFF);
        DeleteObject(circle); DeleteObject(corner);
    }
    return cut;
}
// Input is straight RGBA; the caller owns the returned non-shared cursor.
static HCURSOR makeDesktopCursor(const BYTE* pixels, UINT width, UINT height, UINT hotX, UINT hotY, double cursorScale) {
    if (!pixels || !width || !height || width > 512 || height > 512 || hotX >= width || hotY >= height || !std::isfinite(cursorScale)) return nullptr;
    const double scale = std::min({std::max(double(cursorScale), 0.1), 16.0, 256.0 / std::max(width, height)});
    const UINT w = std::max(1u, UINT(width * scale + 0.5)), h = std::max(1u, UINT(height * scale + 0.5));
    BITMAPINFO info{}; info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = w; info.bmiHeader.biHeight = -LONG(h);
    info.bmiHeader.biPlanes = 1; info.bmiHeader.biBitCount = 32; info.bmiHeader.biCompression = BI_RGB;
    const UINT maskStride = ((w + 15) / 16) * 2;
    std::vector<BYTE> maskBits(maskStride * h, 0xff);
    void* bits = nullptr;
    HBITMAP color = CreateDIBSection(nullptr, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!color || !bits) { if (color) DeleteObject(color); return nullptr; }
    auto target = static_cast<BYTE*>(bits);
    // Integrate each destination pixel's source footprint. Point sampling can
    // remove entire one-pixel strokes and omit the last row/column after rounding.
    const double sx = double(width) / w, sy = double(height) / h;
    const double area = sx * sy;
    bool allZeroAlpha = true, anyRgb = false;
    for (UINT i = 0; i < width * height; ++i) {
        const BYTE* s = &pixels[i * 4];
        if (s[3] != 0) { allZeroAlpha = false; break; }
        if (s[0] | s[1] | s[2]) anyRgb = true;
    }
    const bool fixZeroAlpha = allZeroAlpha && anyRgb;
    for (UINT y = 0; y < h; ++y) for (UINT x = 0; x < w; ++x) {
        const double x0 = x*sx, x1 = (x+1)*sx, y0 = y*sy, y1 = (y+1)*sy;
        double rgba[4]{};
        for (UINT iy = UINT(std::floor(y0)); iy < std::min(height, UINT(std::ceil(y1))); ++iy) {
            double wy = std::min(y1, double(iy+1)) - std::max(y0, double(iy));
            for (UINT ix = UINT(std::floor(x0)); ix < std::min(width, UINT(std::ceil(x1))); ++ix) {
                double weight = wy * (std::min(x1, double(ix+1)) - std::max(x0, double(ix)));
                const BYTE* source = &pixels[(iy*width+ix)*4];
                const BYTE srcAlpha = (fixZeroAlpha && (source[0] | source[1] | source[2])) ? 255 : source[3];
                double alpha = srcAlpha * weight;
                // Filter premultiplied channels so hidden RGB cannot bleed into edges.
                for (UINT c = 0; c < 3; ++c) rgba[c] += source[c] * alpha / 255.0;
                rgba[3] += alpha;
            }
        }
        auto byte = [&](UINT c) { return BYTE(std::clamp(std::lround(rgba[c] / area), 0l, 255l)); };
        // HCURSOR bitmaps take straight color. Windows applies alpha while
        // drawing; storing the filtered premultiplied color applies it twice.
        auto straight = [&](UINT c) { return BYTE(std::clamp(std::lround(rgba[c] * 255.0 / rgba[3]), 0l, 255l)); };
        BYTE* pixel = target + (y*w+x)*4;
        pixel[3] = byte(3);
        if (pixel[3]) {
            pixel[0] = straight(2); pixel[1] = straight(1); pixel[2] = straight(0);
            maskBits[y*maskStride+x/8] &= BYTE(~(0x80u >> (x%8)));
        }
        else pixel[0] = pixel[1] = pixel[2] = 0;
    }
    // Windows falls back to the AND mask when the whole bitmap has zero alpha.
    HBITMAP mask = CreateBitmap(w, h, 1, 1, maskBits.data());
    if (!mask) { DeleteObject(color); return nullptr; }
    ICONINFO icon{};
    icon.xHotspot = std::min(w-1, UINT(double(hotX)*w/width + 0.5));
    icon.yHotspot = std::min(h-1, UINT(double(hotY)*h/height + 0.5));
    icon.hbmColor = color; icon.hbmMask = mask;
    // The DIB is already resampled to exact physical pixels for the target
    // viewport; prevent Windows 11 DWM from applying a second DPI scale factor.
    using SetCursorCreationScaling = UINT(WINAPI*)(UINT);
    static const auto setCursorCreationScaling = []() -> SetCursorCreationScaling {
        HMODULE user32 = GetModuleHandleW(L"user32.dll");
        return user32 ? reinterpret_cast<SetCursorCreationScaling>(GetProcAddress(user32, "SetThreadCursorCreationScaling")) : nullptr;
    }();
    const UINT previousScaling = setCursorCreationScaling ? setCursorCreationScaling(1 /* CURSOR_CREATION_SCALING_NONE */) : 0;
    HCURSOR made = CreateIconIndirect(&icon);
    if (setCursorCreationScaling && previousScaling) setCursorCreationScaling(previousScaling);
    DeleteObject(color); DeleteObject(mask);
    return made;
}

struct Viewer;
static LRESULT CALLBACK windowProc(HWND, UINT, WPARAM, LPARAM);
static LRESULT CALLBACK videoProc(HWND, UINT, WPARAM, LPARAM);
static LRESULT CALLBACK qualityProc(HWND, UINT, WPARAM, LPARAM);
static LRESULT CALLBACK keyboardProc(int, WPARAM, LPARAM);
static thread_local Viewer* currentViewer = nullptr;

struct Viewer {
    Callback callback; void* context;
    std::atomic<HWND> window{nullptr}; HWND screen = nullptr, tabs = nullptr;
    std::array<HWND, 14> buttons{};
    HWND quality = nullptr;
    std::array<HWND, 4> fields{};
    std::thread thread;
    std::mutex mutex;
    std::deque<Packet> packets;
    size_t bytes = 0;
    std::atomic<bool> stopped{false};
    std::atomic<uint64_t> presented{0};
    std::deque<double> presentIntervals;
    std::chrono::steady_clock::time_point previousPresent{};
    Graphics graphics;
    Decoder decoder;
    ComPtr<ID3D11Texture2D> lastTexture;
    UINT lastSlice = 0, videoWidth = 0, videoHeight = 0;
    unsigned codec = 0, fps = 60, bitrate = 12000, shortSide = 0;
    unsigned mask = 1;
    bool waitingKey = true, fullscreen = false, relative = false, confined = false;
    bool clip = true, audio = true, microphone = false, privacy = false, adaptive = true;
    WINDOWPLACEMENT placement{sizeof(WINDOWPLACEMENT)};
    DWORD style = 0;
    std::array<bool, 256> held{};
    std::vector<unsigned> displayIds;
    std::wstring network, failure;
    POINT lastMouse{};
    bool mouseKnown = false;
    bool pointerInside = false, hoverBlocked = false;
    std::array<CursorImage, 32> cursorSlots;
    int cursorSlot = -1;
    bool cursorVisible = true, cursorInFrame = false, localCursor = true;
    float cursorScale = 1;
    bool repaint = false;
    bool standalone = true, swapChord = false;
    std::atomic<bool> keyboardEnabled{true}, swapModifiers{false}, inputEnabled{true};
    std::atomic<ULONGLONG> escapeAt{0};
    ULONGLONG pointerAt = 0;
    ULONGLONG focusAt = 0;
    HFONT font = nullptr;

    void emit(unsigned kind, unsigned a = 0, unsigned b = 0, const char* text = "") { callback(context, kind, a, b, text); }
    void input(const char* json) { emit(3, 0, 0, json); }
    void release() {
        escapeAt = 0;
        input("{\"type\":\"releaseAll\"}");
        if (!standalone) emit(4, 122, 0);
        mouseKnown = false;
        if (confined) { ClipCursor(nullptr); confined = false; }
        if (GetCapture() == screen) ReleaseCapture();
    }
    bool captures() const {
        GUITHREADINFO info{sizeof(info)};
        return inputEnabled && keyboardEnabled && !stopped && GetForegroundWindow() == GetAncestor(screen, GA_ROOT) &&
            GetGUIThreadInfo(0, &info) && info.hwndFocus == screen;
    }
    HCURSOR cursor() const {
        if (relative || (cursorInFrame && !localCursor)) return nullptr;
        return cursorSlot >= 0 && cursorSlots[cursorSlot].handle ? cursorSlots[cursorSlot].handle : LoadCursorW(nullptr, IDC_ARROW);
    }
    void refreshCursor() {
        POINT at{}; GetCursorPos(&at);
        if (captures() && WindowFromPoint(at) == screen) SetCursor(cursor());
    }
    void makeCursor(CursorImage& image) {
        if (image.rgba.empty()) return;
        HCURSOR made = makeDesktopCursor(image.rgba.data(), image.width, image.height, image.hotX, image.hotY, cursorScale);
        if (made) {
            HCURSOR old = image.handle; image.handle = made;
            refreshCursor(); if (old) DestroyCursor(old);
        }
    }
    void applyCursor(const std::vector<BYTE>& p) {
        if (p.size() < 24 || p[0] != 2 || p[3] < 24 || p[3] > p.size()) return;
        if (p[1] & 6) {
            if (p[2] >= cursorSlots.size()) return;
            auto& image = cursorSlots[p[2]];
            if (p[1] & 2) {
                auto word = [&](size_t at) { return UINT(p[at]) | UINT(p[at+1]) << 8; };
                UINT w = word(8), h = word(10), hx = word(12), hy = word(14);
                if (!w || !h || w > 256 || h > 256 || hx >= w || hy >= h || p.size()-p[3] != size_t(w)*h*4) return;
                image.width = w; image.height = h; image.hotX = hx; image.hotY = hy;
                image.rgba.assign(p.begin()+p[3], p.end()); makeCursor(image);
            }
            if (image.handle) cursorSlot = p[2];
        }
        cursorVisible = (p[1] & 1) != 0; cursorInFrame = (p[1] & 8) != 0;
        refreshCursor();
    }
    void enterPointer() {
        if (pointerInside) return;
        pointerInside = true;
        TRACKMOUSEEVENT track{sizeof(track), TME_LEAVE, screen, 0}; TrackMouseEvent(&track);
        if (!hoverBlocked && inputEnabled && IsWindowVisible(screen) && GetForegroundWindow() == GetAncestor(screen, GA_ROOT)) {
            keyboardEnabled = true; focusAt = 0; focusScreen();
        }
    }
    void focusScreen() {
        // Leaving a desktop viewport disables capture without moving HWND focus.
        // Reentry still has to notify the web controls and restore relative capture.
        bool already = GetFocus() == screen;
        SetFocus(screen);
        if (already && captures()) { if (!standalone) emit(4, 122, 1); confine(); }
        refreshCursor();
    }
    void leavePointer() {
        pointerInside = false; hoverBlocked = false;
        if (!relative && GetCapture() != screen) { keyboardEnabled = false; focusAt = 0; release(); }
    }
    void uiPointer(UINT message, WPARAM buttons, POINT point) {
        if (standalone) return;
        const bool down = message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN || message == WM_MBUTTONDOWN || message == WM_XBUTTONDOWN;
        const bool leave = message == WM_MOUSELEAVE;
        ULONGLONG now = GetTickCount64();
        if (!down && !leave && now - pointerAt < 8) return;
        pointerAt = now;
        if (!leave) {
            MapWindowPoints(screen, GetParent(screen), &point, 1);
        }
        char position[80]; sprintf_s(position, "[%ld,%ld]", point.x, point.y);
        unsigned mask = (buttons & MK_LBUTTON ? 1 : 0) | (buttons & MK_RBUTTON ? 2 : 0) | (buttons & MK_MBUTTON ? 4 : 0) |
            (buttons & MK_XBUTTON1 ? 8 : 0) | (buttons & MK_XBUTTON2 ? 16 : 0);
        emit(6, leave ? 2 : down ? 1 : 0, mask, position);
    }
    void embed(const Embedding& embedding) {
        if (GetParent(screen) != embedding.parent) {
            release();
            SetLastError(0);
            if (!SetParent(screen, embedding.parent) && GetLastError())
                throw Failure(HRESULT_FROM_WIN32(GetLastError()), "SetParent(native video)");
        }
        graphics.embedded = true; graphics.crop = embedding.crop;
        const RECT& bounds = embedding.bounds;
        SetWindowPos(screen, HWND_TOP, bounds.left, bounds.top,
            std::max(1L, bounds.right-bounds.left), std::max(1L, bounds.bottom-bounds.top), SWP_NOACTIVATE);
        HRGN region = CreateRectRgn(0, 0, bounds.right-bounds.left, bounds.bottom-bounds.top);
        for (const NativeHole& hole : embedding.holes) {
            HRGN cut = overlayRegion(hole, bounds);
            CombineRgn(region, region, cut, RGN_DIFF); DeleteObject(cut);
        }
        if (!SetWindowRgn(screen, region, TRUE)) DeleteObject(region);
        ShowWindow(screen, embedding.visible ? SW_SHOWNOACTIVATE : SW_HIDE);
        repaint = true;
    }
    void confine() {
        if (!relative || !captures()) return;
        RECT rect{}; GetClientRect(screen, &rect);
        MapWindowPoints(screen, nullptr, reinterpret_cast<POINT*>(&rect), 2);
        ClipCursor(&rect); SetCapture(screen); confined = true;
    }
    void settings() {
        char json[256];
        sprintf_s(json, "{\"fps\":%u,\"bitrateKbps\":%u,\"maxShort\":%u,\"adaptive\":%s,\"codec\":\"%s\",\"drawCursor\":%s}",
            fps, bitrate, shortSide, adaptive ? "true" : "false", codec == 1 ? "h265" : codec == 2 ? "av1" : "h264", relative ? "true" : "false");
        emit(4, 104, 0, json);
        SetWindowTextW(buttons[3], codec == 1 ? L"H.265" : codec == 2 ? L"AV1" : L"H.264");
    }
    void layout() {
        RECT area{}; GetClientRect(window, &area);
        if (!standalone) { if (GetParent(screen) == window) MoveWindow(screen, 0, 0, area.right, area.bottom, TRUE); return; }
        MoveWindow(tabs, 0, 0, area.right, 28, TRUE);
        int x = 4, y = 30;
        for (unsigned i = 0; i < buttons.size(); ++i) {
            int width = i == 0 ? 150 : i == 1 ? 86 : i == 2 ? 100 : i == 6 || i == 10 || i == 11 ? 90 : 66;
            if (x + width > area.right && x > 4) { x = 4; y += 32; }
            MoveWindow(buttons[i], x, y, width, 28, TRUE); x += width + 3;
        }
        y += 34;
        MoveWindow(screen, 0, y, area.right, std::max(1L, area.bottom - y), TRUE);
    }
    void toggleFullscreen() {
        HWND hwnd = window;
        release();
        if (!fullscreen) {
            style = GetWindowLongW(hwnd, GWL_STYLE); GetWindowPlacement(hwnd, &placement);
            MONITORINFO monitor{sizeof(monitor)}; GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &monitor);
            SetWindowLongW(hwnd, GWL_STYLE, style & ~WS_OVERLAPPEDWINDOW);
            SetWindowPos(hwnd, HWND_TOP, monitor.rcMonitor.left, monitor.rcMonitor.top,
                monitor.rcMonitor.right - monitor.rcMonitor.left, monitor.rcMonitor.bottom - monitor.rcMonitor.top, SWP_FRAMECHANGED);
        } else {
            SetWindowLongW(hwnd, GWL_STYLE, style); SetWindowPlacement(hwnd, &placement);
            SetWindowPos(hwnd, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        fullscreen = !fullscreen; SetFocus(screen);
    }
    void qualityPanel() {
        release();
        if (quality) { SetForegroundWindow(quality); return; }
        quality = CreateWindowExW(WS_EX_DLGMODALFRAME, L"Airhand.Native.Quality", L"画质", WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
            CW_USEDEFAULT, CW_USEDEFAULT, 360, 290, window, nullptr, GetModuleHandleW(nullptr), this);
        const wchar_t* labels[] = {L"分辨率", L"码率（kbps）", L"帧率", L"编码"};
        for (unsigned i = 0; i < 4; ++i) {
            HWND label = CreateWindowW(L"STATIC", labels[i], WS_CHILD | WS_VISIBLE, 18, 20 + 44*i, 100, 25, quality, nullptr, nullptr, nullptr);
            SendMessageW(label, WM_SETFONT, WPARAM(font), TRUE);
            fields[i] = CreateWindowW(L"COMBOBOX", L"", WS_CHILD | WS_VISIBLE | WS_VSCROLL | (i == 1 || i == 2 ? CBS_DROPDOWN : CBS_DROPDOWNLIST),
                126, 16 + 44*i, 190, 250, quality, HMENU(UINT_PTR(200 + i)), nullptr, nullptr);
            SendMessageW(fields[i], WM_SETFONT, WPARAM(font), TRUE);
        }
        for (auto label : {L"原始分辨率", L"720p", L"1080p", L"1440p", L"2160p"}) SendMessageW(fields[0], CB_ADDSTRING, 0, LPARAM(label));
        unsigned sizes[] = {0, 720, 1080, 1440, 2160};
        for (unsigned i = 0; i < 5; ++i) if (shortSide == sizes[i]) SendMessageW(fields[0], CB_SETCURSEL, i, 0);
        for (auto label : {L"2000", L"4000", L"8000", L"12000", L"20000", L"40000", L"80000"}) SendMessageW(fields[1], CB_ADDSTRING, 0, LPARAM(label));
        SetWindowTextW(fields[1], std::to_wstring(bitrate).c_str());
        for (auto label : {L"15", L"24", L"30", L"60", L"90", L"120"}) SendMessageW(fields[2], CB_ADDSTRING, 0, LPARAM(label));
        SetWindowTextW(fields[2], std::to_wstring(fps).c_str());
        unsigned selection = 0;
        for (unsigned i = 0; i < 3; ++i) if (mask & (1u << i)) {
            int entry = int(SendMessageW(fields[3], CB_ADDSTRING, 0, LPARAM(i == 0 ? L"H.264" : i == 1 ? L"H.265" : L"AV1")));
            SendMessageW(fields[3], CB_SETITEMDATA, entry, i); if (i == codec) selection = entry;
        }
        SendMessageW(fields[3], CB_SETCURSEL, selection, 0);
        HWND apply = CreateWindowW(L"BUTTON", L"应用", WS_CHILD | WS_VISIBLE | BS_DEFPUSHBUTTON, 220, 205, 96, 30, quality, HMENU(210), nullptr, nullptr);
        SendMessageW(apply, WM_SETFONT, WPARAM(font), TRUE);
        ShowWindow(quality, SW_SHOW); SetFocus(fields[0]);
    }
    unsigned menu(HMENU popup, unsigned button) {
        release(); RECT rect{}; GetWindowRect(buttons[button], &rect);
        return TrackPopupMenu(popup, TPM_RETURNCMD | TPM_LEFTALIGN, rect.left, rect.bottom, 0, window, nullptr);
    }
    void command(unsigned id) {
        release();
        if (id == 102) MessageBoxW(window, network.c_str(), L"网络详情", MB_OK);
        if (id == 103) {
            HMENU popup = CreatePopupMenu();
            for (unsigned i = 0; i < 3; ++i) AppendMenuW(popup, MF_STRING | ((mask & (1u << i)) ? 0 : MF_GRAYED) | (codec == i ? MF_CHECKED : 0),
                300 + i, i == 0 ? L"H.264" : i == 1 ? L"H.265" : L"AV1");
            unsigned selected = menu(popup, 3); DestroyMenu(popup);
            if (selected >= 300 && selected <= 302) { codec = selected - 300; settings(); }
        }
        if (id == 104) { qualityPanel(); return; }
        if (id == 105) {
            HMENU popup = CreatePopupMenu();
            const wchar_t* labels[] = {L"发送 Win+V", L"发送 Win+Shift+S", L"发送 PrintScreen", L"发送 Alt+Tab", L"发送 Ctrl+Shift+Esc"};
            for (unsigned i = 0; i < 5; ++i) AppendMenuW(popup, MF_STRING, 310+i, labels[i]);
            unsigned selected = menu(popup, 5); DestroyMenu(popup);
            if (selected >= 310 && selected <= 314) emit(4, 105, selected - 310);
        }
        if (id == 106) { clip = !clip; emit(4, id, clip); SetWindowTextW(buttons[6], clip ? L"剪贴板 ✓" : L"剪贴板 ×"); }
        if (id == 107) { audio = !audio; emit(4, id, audio); SetWindowTextW(buttons[7], audio ? L"声音 ✓" : L"声音 ×"); }
        if (id == 108) { microphone = !microphone; emit(4, id, microphone); SetWindowTextW(buttons[8], microphone ? L"麦克风 ✓" : L"麦克风 ×"); }
        if (id == 109) { privacy = !privacy; emit(4, id, privacy); }
        if (id == 110) { relative = !relative; SetWindowTextW(buttons[10], relative ? L"相对鼠标" : L"绝对鼠标"); if (standalone) emit(4, 124, relative); }
        if (id == 111) {
            RECT rect{0, 0, LONG(videoWidth ? videoWidth : 1280), LONG(videoHeight ? videoHeight + 96 : 816)};
            AdjustWindowRectEx(&rect, GetWindowLongW(window, GWL_STYLE), FALSE, 0);
            SetWindowPos(window, nullptr, 0, 0, rect.right-rect.left, rect.bottom-rect.top, SWP_NOMOVE | SWP_NOZORDER);
        }
        if (id == 112) toggleFullscreen();
        if (id == 113) { emit(4, 114); ShowWindow(window, SW_HIDE); return; }
        SetFocus(screen);
        confine();
    }
    void update(Update& update) {
        auto value = wide(update.text.c_str());
        if (update.kind == 0) {
            size_t split = value.find(L'|');
            auto name = value.substr(0, split);
            auto code = split == std::wstring::npos ? L"" : value.substr(split + 1);
            SetWindowTextW(buttons[0], name.c_str());
            SetWindowTextW(buttons[1], code.c_str());
            SetWindowTextW(window, (name + L" · " + code + L" · Airhand").c_str());
        }
        if (update.kind == 1) network = value;
        if (update.kind == 2) {
            TabCtrl_DeleteAllItems(tabs); displayIds.clear();
            size_t start = 0;
            while (start < value.size()) {
                size_t end = value.find(L'|', start); if (end == std::wstring::npos) end = value.size();
                auto item = value.substr(start, end - start); size_t colon = item.find(L':');
                unsigned id = colon == std::wstring::npos ? unsigned(displayIds.size()) : wcstoul(item.c_str(), nullptr, 10);
                auto label = colon == std::wstring::npos ? item : item.substr(colon + 1);
                TCITEMW tab{}; tab.mask = TCIF_TEXT; tab.pszText = label.data();
                TabCtrl_InsertItem(tabs, int(displayIds.size()), &tab); displayIds.push_back(id);
                if (id == update.a) TabCtrl_SetCurSel(tabs, int(displayIds.size())-1);
                start = end + 1;
            }
        }
        if (update.kind == 3) mask = capabilities() & update.a;
        if (update.kind == 4) {
            audio = (update.a & 1) != 0; clip = (update.a & 2) != 0; privacy = (update.a & 4) != 0;
            SetWindowTextW(buttons[6], clip ? L"剪贴板 ✓" : L"剪贴板 ×");
            SetWindowTextW(buttons[7], audio ? L"声音 ✓" : L"声音 ×");
        }
        if (update.kind == 5) {
            EnableWindow(buttons[8], update.a != 0);
            if (update.a == 0 || update.a == 5 || update.a == 7) microphone = false;
            SetWindowTextW(buttons[8], microphone ? L"麦克风 ✓" : L"麦克风");
        }
        if (update.kind == 6) {
            privacy = update.a == 3 || update.a == 4;
            EnableWindow(buttons[9], update.a >= 2);
            SetWindowTextW(buttons[9], privacy ? L"防窥 ✓" : update.a == 5 ? L"防窥失败" : L"防窥");
        }
        if (update.kind == 9) adaptive = update.a != 0;
        if (update.kind == 7) {
            relative = (update.a & 1) != 0; swapModifiers = (update.a & 2) != 0;
            inputEnabled = (update.a & 4) != 0;
            if (standalone) SetWindowTextW(buttons[10], relative ? L"相对鼠标" : L"绝对鼠标");
            if (!inputEnabled) { keyboardEnabled = false; focusAt = 0; release(); }
            if (relative && captures()) confine();
            else if (confined) {
                ClipCursor(nullptr); confined = false;
                if (GetCapture() == screen) ReleaseCapture();
            }
            refreshCursor();
        }
        if (update.kind == 8) {
            float scale = std::clamp(update.a / 1000.0f, 0.01f, 16.0f);
            localCursor = update.b != 0;
            if (std::abs(scale - cursorScale) > 0.01f) { cursorScale = scale; for (auto& image : cursorSlots) makeCursor(image); }
            refreshCursor();
        }
    }
    void showFrame(ID3D11Texture2D* texture, UINT slice) {
        lastTexture = texture; lastSlice = slice;
        graphics.present(texture, slice, videoWidth, videoHeight);
        auto now = std::chrono::steady_clock::now();
        if (previousPresent.time_since_epoch().count()) {
            presentIntervals.push_back(std::chrono::duration<double, std::milli>(now-previousPresent).count());
            if (presentIntervals.size() > 512) presentIntervals.pop_front();
        }
        previousPresent = now;
        ++presented;
    }
    void tick() {
        // WebView2 restores its own focus after top-level activation. Reapply the
        // requested video focus after those activation messages have completed.
        // An actual HTML pointer/focus event sends BLUR_VIDEO and cancels this.
        if (focusAt && GetTickCount64() >= focusAt) {
            focusAt = 0;
            if (keyboardEnabled && inputEnabled && GetForegroundWindow() == GetAncestor(screen, GA_ROOT)) SetFocus(screen);
        }
        if (repaint && lastTexture) {
            repaint = false;
            graphics.present(lastTexture.Get(), lastSlice, videoWidth, videoHeight);
            confine();
        }
        if (escapeAt && GetTickCount64() - escapeAt >= 1000) {
            hoverBlocked = true; keyboardEnabled = false; focusAt = 0; release();
            SetFocus(graphics.embedded ? GetAncestor(screen, GA_ROOT) : buttons[10]);
        }
        auto output = [&](ID3D11Texture2D* texture, UINT slice) { showFrame(texture, slice); };
        if (decoder.transform) decoder.pump(output);
        for (unsigned n = 0; n < 3; ++n) {
            Packet packet;
            {
                std::lock_guard<std::mutex> lock(mutex);
                if (packets.empty()) break;
                packet = std::move(packets.front()); packets.pop_front(); bytes -= packet.data.size();
            }
            if (waitingKey && !packet.key) { emit(1, packet.seq); continue; }
            try {
                if (!decoder.transform || packet.codec != decoder.codec || packet.width != decoder.width || packet.height != decoder.height) {
                    if (!packet.key) { waitingKey = true; emit(1, packet.seq); emit(2); continue; }
                    lastTexture.Reset();
                    decoder.initialize(graphics, packet.codec, packet.width, packet.height);
                    videoWidth = packet.width; videoHeight = packet.height; codec = packet.codec;
                    SetWindowTextW(buttons[3], codec == 1 ? L"H.265" : codec == 2 ? L"AV1" : L"H.264");
                }
                if (!decoder.push(packet.data, packet.key, packet.timestamp, output)) {
                    std::lock_guard<std::mutex> lock(mutex);
                    bytes += packet.data.size(); packets.push_front(std::move(packet)); break;
                }
                waitingKey = false;
                emit(1, packet.seq);
            } catch (const Failure& error) {
                char detail[256]; sprintf_s(detail, "%s failed (0x%08lx)", error.what(), error.hr);
                failure = wide(detail); SetWindowTextW(window, (L"Airhand · " + failure).c_str());
                emit(1, packet.seq); emit(5, packet.codec, 0, detail);
                decoder.transform.Reset(); decoder.events.Reset(); waitingKey = true;
            }
        }
    }
    uint64_t inspect() {
        if (!lastTexture || !videoWidth) return 0;
        // Render the retained decoded texture before reading the actual swap-chain target.
        graphics.present(lastTexture.Get(), lastSlice, videoWidth, videoHeight, false);
        ComPtr<ID3D11Texture2D> back;
        check(graphics.swap->GetBuffer(0, IID_PPV_ARGS(&back)), "inspect GetBuffer");
        D3D11_TEXTURE2D_DESC description{}; back->GetDesc(&description);
        description.Usage = D3D11_USAGE_STAGING; description.BindFlags = 0;
        description.CPUAccessFlags = D3D11_CPU_ACCESS_READ; description.MiscFlags = 0;
        ComPtr<ID3D11Texture2D> readback;
        check(graphics.device->CreateTexture2D(&description, nullptr, &readback), "inspect CreateTexture2D");
        graphics.context->CopyResource(readback.Get(), back.Get());
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(graphics.context->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &mapped), "inspect Map");
        uint64_t sum = 0;
        for (UINT y = 0; y < description.Height; y += 17) for (UINT x = 0; x < description.Width; x += 17) {
            auto pixel = static_cast<const BYTE*>(mapped.pData) + y*mapped.RowPitch + x*4;
            sum += pixel[0] + pixel[1] + pixel[2];
        }
        graphics.context->Unmap(readback.Get(), 0); return sum;
    }
    void run(std::string title, std::promise<bool> ready) {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        bool mf = SUCCEEDED(MFStartup(MF_VERSION));
        std::thread keyboardThread;
        // Ordinary MsgWait timeouts are rounded by the system timer tick. Wake
        // immediately on input packets and poll asynchronous MFT output with a
        // high-resolution wait, rather than delivering alternating 1/30ms frames.
        HANDLE outputTimer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        try {
            if (!mf) throw Failure(E_FAIL, "MFStartup");
            INITCOMMONCONTROLSEX controls{sizeof(controls), ICC_TAB_CLASSES}; InitCommonControlsEx(&controls);
            static std::once_flag classes;
            std::call_once(classes, [] {
                for (auto entry : {std::make_pair(L"Airhand.Native.Session", windowProc),
                        std::make_pair(L"Airhand.Native.Video", videoProc), std::make_pair(L"Airhand.Native.Quality", qualityProc)}) {
                    WNDCLASSEXW cls{sizeof(cls)}; cls.lpfnWndProc = entry.second;
                    cls.hInstance = GetModuleHandleW(nullptr); cls.hCursor = LoadCursorW(nullptr, IDC_ARROW);
                    cls.hbrBackground = (HBRUSH)(COLOR_BTNFACE + 1); cls.lpszClassName = entry.first;
                    if (!RegisterClassExW(&cls)) throw Failure(HRESULT_FROM_WIN32(GetLastError()), "RegisterClassExW");
                }
            });
            font = CreateFontW(-15, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
            window = CreateWindowExW(0, L"Airhand.Native.Session", wide(title.c_str()).c_str(), WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
                CW_USEDEFAULT, CW_USEDEFAULT, 1440, 900, nullptr, nullptr, GetModuleHandleW(nullptr), this);
            if (!window) throw Failure(HRESULT_FROM_WIN32(GetLastError()), "CreateWindowExW");
            screen = CreateWindowExW(0, L"Airhand.Native.Video", L"", WS_CHILD | WS_VISIBLE | WS_TABSTOP,
                0, 95, 1440, 805, window, nullptr, GetModuleHandleW(nullptr), this);
            tabs = CreateWindowW(WC_TABCONTROLW, L"", WS_CHILD | WS_VISIBLE, 0, 0, 1440, 28, window, HMENU(90), nullptr, nullptr);
            const wchar_t* labels[] = {L"机器名", L"控制码", L"网络详情", L"编码", L"画质", L"快捷键", L"剪贴板 ✓", L"声音 ✓", L"麦克风", L"防窥", L"鼠标模式", L"窗口大小", L"全屏", L"断开"};
            SendMessageW(tabs, WM_SETFONT, WPARAM(font), TRUE);
            for (unsigned i = 0; i < buttons.size(); ++i) {
                buttons[i] = CreateWindowW(L"BUTTON", labels[i], WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                    0, 30, 80, 28, window, HMENU(UINT_PTR(100+i)), nullptr, nullptr);
                SendMessageW(buttons[i], WM_SETFONT, WPARAM(font), TRUE);
            }
            graphics.initialize(screen);
            RAWINPUTDEVICE mouse{1, 2, 0, screen};
            if (!RegisterRawInputDevices(&mouse, 1, sizeof(mouse))) throw Failure(HRESULT_FROM_WIN32(GetLastError()), "RegisterRawInputDevices");
            layout();
            if (standalone) { ShowWindow(window, SW_SHOW); SetForegroundWindow(window); SetFocus(screen); }
            // A busy MFT, GPU resize, or cross-thread WebView2 operation must never
            // delay the low-level keyboard hook and let Windows discard it.
            std::promise<bool> keyboardReady; auto hooked = keyboardReady.get_future();
            keyboardThread = std::thread([this, ready = std::move(keyboardReady)]() mutable {
                currentViewer = this;
                HHOOK keyboard = SetWindowsHookExW(WH_KEYBOARD_LL, keyboardProc, GetModuleHandleW(nullptr), 0);
                ready.set_value(keyboard != nullptr);
                if (keyboard) {
                    while (!stopped) {
                        MsgWaitForMultipleObjectsEx(0, nullptr, 20, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                        MSG message{};
                        while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) { TranslateMessage(&message); DispatchMessageW(&message); }
                    }
                    UnhookWindowsHookEx(keyboard);
                }
                currentViewer = nullptr;
            });
            if (!hooked.get()) throw Failure(E_FAIL, "SetWindowsHookExW");
            ready.set_value(true);
            while (!stopped) {
                LARGE_INTEGER due{}; due.QuadPart = -20000; // 2ms, relative 100ns units
                bool timed = outputTimer && SetWaitableTimer(outputTimer, &due, 0, nullptr, nullptr, FALSE);
                MsgWaitForMultipleObjectsEx(timed ? 1 : 0, timed ? &outputTimer : nullptr, timed ? INFINITE : 2, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                MSG message{};
                while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) {
                    if (message.message == WM_QUIT) { stopped = true; break; }
                    TranslateMessage(&message); DispatchMessageW(&message);
                }
                if (!stopped) {
                    try { tick(); }
                    catch (const Failure& error) { char detail[200]; sprintf_s(detail, "%s (0x%08lx)", error.what(), error.hr); emit(5, codec, 0, detail); decoder.transform.Reset(); decoder.events.Reset(); }
                }
            }
        } catch (const std::exception& error) {
            emit(5, codec, 0, error.what());
            try { ready.set_value(false); } catch (...) {}
        }
        stopped = true;
        if (outputTimer) CloseHandle(outputTimer);
        if (keyboardThread.joinable()) keyboardThread.join();
        release();
        MSG pending{};
        while (PeekMessageW(&pending, window, UPDATE, UPDATE, PM_REMOVE)) delete reinterpret_cast<Update*>(pending.lParam);
        while (PeekMessageW(&pending, window, EMBED, EMBED, PM_REMOVE)) delete reinterpret_cast<Embedding*>(pending.lParam);
        while (PeekMessageW(&pending, window, CURSOR_UPDATE, CURSOR_UPDATE, PM_REMOVE)) delete reinterpret_cast<CursorUpdate*>(pending.lParam);
        SetCursor(LoadCursorW(nullptr, IDC_ARROW));
        for (auto& image : cursorSlots) if (image.handle) DestroyCursor(image.handle);
        if (quality) DestroyWindow(quality);
        if (IsWindow(screen)) DestroyWindow(screen);
        if (window) DestroyWindow(window);
        window = nullptr;
        if (font) DeleteObject(font);
        lastTexture.Reset(); decoder.events.Reset(); decoder.transform.Reset(); graphics = Graphics{};
        if (mf) MFShutdown(); CoUninitialize(); stopped = true;
    }
};

static Viewer* owner(HWND hwnd, UINT message, LPARAM lparam) {
    if (message == WM_NCCREATE) SetWindowLongPtrW(hwnd, GWLP_USERDATA, LONG_PTR(reinterpret_cast<CREATESTRUCTW*>(lparam)->lpCreateParams));
    return reinterpret_cast<Viewer*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
}
static LRESULT CALLBACK windowProc(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    Viewer* viewer = owner(hwnd, message, lparam);
    if (viewer) switch (message) {
        case WM_SIZE: if (viewer->screen) { viewer->layout(); viewer->repaint = true; } return 0;
        case WM_ACTIVATEAPP: if (!wparam) viewer->release(); return 0;
        case WM_ACTIVATE:
            if (viewer->standalone) viewer->emit(4, 123, LOWORD(wparam) != WA_INACTIVE);
            break;
        case WM_COMMAND: viewer->command(LOWORD(wparam)); return 0;
        case WM_NOTIFY: if (reinterpret_cast<NMHDR*>(lparam)->hwndFrom == viewer->tabs && reinterpret_cast<NMHDR*>(lparam)->code == TCN_SELCHANGE) {
            int index = TabCtrl_GetCurSel(viewer->tabs);
            if (index >= 0 && size_t(index) < viewer->displayIds.size()) { viewer->release(); viewer->emit(4, 120, viewer->displayIds[index]); SetFocus(viewer->screen); }
        } return 0;
        case UPDATE: { std::unique_ptr<Update> update(reinterpret_cast<Update*>(lparam)); viewer->update(*update); return 0; }
        case CURSOR_UPDATE: { std::unique_ptr<CursorUpdate> update(reinterpret_cast<CursorUpdate*>(lparam)); viewer->applyCursor(update->packet); return 0; }
        case INSPECT_PROCESSOR: return LRESULT(viewer->graphics.processorCreations);
        case VIDEO_READY: return 0;
        case INSPECT_TIMING: {
            if (wparam) { viewer->presentIntervals.clear(); viewer->previousPresent = {}; return 0; }
            auto out = reinterpret_cast<double*>(lparam);
            std::vector<double> values(viewer->presentIntervals.begin(), viewer->presentIntervals.end());
            if (values.empty()) return 0;
            std::sort(values.begin(), values.end());
            double total = 0; for (double value : values) total += value;
            out[0] = total / values.size(); out[1] = values[(values.size()-1)*95/100]; out[2] = values.back(); out[3] = double(values.size());
            return 1;
        }
        case INSPECT_CURSOR: {
            ICONINFO icon{};
            if (!GetIconInfo(viewer->cursor(), &icon)) return 0;
            auto result = LRESULT(1 | (icon.xHotspot << 8) | (icon.yHotspot << 20));
            DeleteObject(icon.hbmColor); DeleteObject(icon.hbmMask); return result;
        }
        case EMBED: {
            std::unique_ptr<Embedding> embedding(reinterpret_cast<Embedding*>(lparam));
            try { viewer->embed(*embedding); }
            catch (const Failure& error) { char detail[200]; sprintf_s(detail, "%s (0x%08lx)", error.what(), error.hr); viewer->emit(5, viewer->codec, 0, detail); }
            return 0;
        }
        case FOCUS_VIDEO: {
            if (viewer->standalone) {
                ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
            }
            HWND host = GetAncestor(viewer->screen, GA_ROOT);
            if (IsWindowVisible(host) && IsWindowVisible(viewer->screen)) {
                viewer->keyboardEnabled = true;
                viewer->hoverBlocked = false;
                SetForegroundWindow(host); viewer->focusScreen();
                if (viewer->graphics.embedded) viewer->focusAt = GetTickCount64() + 120;
            }
            return 0;
        }
        case BLUR_VIDEO: viewer->focusAt = 0; viewer->keyboardEnabled = false; viewer->release(); return 0;
        case DETACH_VIDEO:
            viewer->keyboardEnabled = false; viewer->release();
            ShowWindow(viewer->screen, SW_HIDE); SetParent(viewer->screen, viewer->window); return 0;
        case INSPECT: try { return LRESULT(viewer->inspect()); } catch (...) { return 0; }
        case INSPECT_INPUT: {
            GUITHREADINFO info{sizeof(info)}; bool ok = GetGUIThreadInfo(0, &info) != 0;
            return (viewer->inputEnabled ? 1 : 0) | (viewer->keyboardEnabled ? 2 : 0) | (viewer->captures() ? 4 : 0) |
                (GetForegroundWindow() == GetAncestor(viewer->screen, GA_ROOT) ? 8 : 0) | (ok ? 16 : 0) |
                (info.hwndFocus == viewer->screen ? 32 : 0) | (GetFocus() == viewer->screen ? 64 : 0) |
                (viewer->relative ? 128 : 0) | (viewer->confined ? 256 : 0) |
                (viewer->pointerInside ? 512 : 0) | (viewer->hoverBlocked ? 1024 : 0);
        }
        case STOP: viewer->stopped = true; return 0;
        case WM_CLOSE: viewer->release(); viewer->emit(4, 114); ShowWindow(hwnd, SW_HIDE); return 0;
        case WM_SETFOCUS: SetFocus(viewer->screen); return 0;
    }
    return DefWindowProcW(hwnd, message, wparam, lparam);
}
static LRESULT CALLBACK qualityProc(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    Viewer* viewer = owner(hwnd, message, lparam);
    if (viewer && message == WM_COMMAND && LOWORD(wparam) == 210) {
        unsigned sizes[] = {0, 720, 1080, 1440, 2160};
        int size = int(SendMessageW(viewer->fields[0], CB_GETCURSEL, 0, 0));
        viewer->shortSide = sizes[std::clamp(size, 0, 4)];
        wchar_t number[32]{}; GetWindowTextW(viewer->fields[1], number, 32);
        viewer->bitrate = std::clamp<unsigned>(wcstoul(number, nullptr, 10), 100, 100000);
        GetWindowTextW(viewer->fields[2], number, 32);
        viewer->fps = std::clamp<unsigned>(wcstoul(number, nullptr, 10), 1, 120);
        int selected = int(SendMessageW(viewer->fields[3], CB_GETCURSEL, 0, 0));
        if (selected >= 0) viewer->codec = unsigned(SendMessageW(viewer->fields[3], CB_GETITEMDATA, selected, 0));
        viewer->settings(); DestroyWindow(hwnd); SetForegroundWindow(viewer->window); SetFocus(viewer->screen); return 0;
    }
    if (viewer && message == WM_DESTROY) { viewer->quality = nullptr; return 0; }
    return DefWindowProcW(hwnd, message, wparam, lparam);
}
static LRESULT CALLBACK videoProc(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    Viewer* viewer = owner(hwnd, message, lparam);
    if (!viewer) return DefWindowProcW(hwnd, message, wparam, lparam);
    const bool xbutton = message == WM_XBUTTONDOWN || message == WM_XBUTTONUP;
    if (message == WM_ERASEBKGND) return 1;
    if (message == WM_PAINT) {
        PAINTSTRUCT paint{}; BeginPaint(hwnd, &paint);
        if (!viewer->lastTexture) FillRect(paint.hdc, &paint.rcPaint, (HBRUSH)GetStockObject(BLACK_BRUSH));
        EndPaint(hwnd, &paint); return 0;
    }
    if (message == WM_KILLFOCUS) {
        viewer->release();
        if (viewer->graphics.embedded && viewer->keyboardEnabled) viewer->focusAt = GetTickCount64() + 120;
        return 0;
    }
    if (message == WM_MOUSELEAVE) { viewer->uiPointer(message, 0, POINT{}); viewer->leavePointer(); return 0; }
    if (message >= WM_MOUSEFIRST && message <= WM_MOUSELAST && GetMessageExtraInfo() == AIRHAND_INJECTED)
        return xbutton ? TRUE : DefWindowProcW(hwnd, message, wparam, lparam);
    if (message == WM_SETFOCUS) {
        if (viewer->hoverBlocked || !viewer->inputEnabled) return 0;
        viewer->keyboardEnabled = true;
        if (!viewer->standalone) viewer->emit(4, 122, 1);
        RAWINPUTDEVICE mouse{1, 2, 0, hwnd}; RegisterRawInputDevices(&mouse, 1, sizeof(mouse));
        viewer->confine(); return 0;
    }
    if (message == WM_SETCURSOR && viewer->captures()) { SetCursor(viewer->cursor()); return TRUE; }
    if (message == WM_INPUT) {
        RAWINPUT raw{}; UINT size = sizeof(raw);
        if (GetRawInputData(HRAWINPUT(lparam), RID_INPUT, &raw, &size, sizeof(RAWINPUTHEADER)) != UINT(-1) &&
                raw.header.dwType == RIM_TYPEMOUSE && viewer->relative && viewer->captures() &&
                !(raw.data.mouse.usFlags & MOUSE_MOVE_ABSOLUTE)) {
            char json[128]; sprintf_s(json, "{\"type\":\"mouseDelta\",\"dx\":%ld,\"dy\":%ld}", raw.data.mouse.lLastX, raw.data.mouse.lLastY); viewer->input(json);
        }
        return DefWindowProcW(hwnd, message, wparam, lparam);
    }
    if (message == WM_MOUSEMOVE || message == WM_LBUTTONDOWN || message == WM_LBUTTONUP ||
            message == WM_RBUTTONDOWN || message == WM_RBUTTONUP || message == WM_MBUTTONDOWN || message == WM_MBUTTONUP || xbutton) {
        const unsigned extra = xbutton ? GET_XBUTTON_WPARAM(wparam) : 0;
        if (xbutton && extra != XBUTTON1 && extra != XBUTTON2) return TRUE;
        const bool down = message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN || message == WM_MBUTTONDOWN || message == WM_XBUTTONDOWN;
        POINT point{SHORT(LOWORD(lparam)), SHORT(HIWORD(lparam))};
        if (message == WM_MOUSEMOVE) viewer->enterPointer();
        if (message == WM_MOUSEMOVE || down) viewer->uiPointer(message, wparam, point);
        if (!viewer->inputEnabled) {
            if (message == WM_LBUTTONDOWN) viewer->emit(4, 121);
            return xbutton ? TRUE : 0;
        }
        if (down) { viewer->hoverBlocked = false; viewer->keyboardEnabled = true; viewer->focusScreen(); SetCapture(hwnd); }
        if (!viewer->captures()) return xbutton ? TRUE : 0;
        char json[256];
        if (!viewer->relative) {
            RECT dest = viewer->graphics.embedded ? RECT{0,0,LONG(viewer->graphics.width),LONG(viewer->graphics.height)} :
                viewer->graphics.destination(std::max(1u, viewer->videoWidth), std::max(1u, viewer->videoHeight));
            double x = std::clamp(double(point.x-dest.left) / std::max(1L, dest.right-dest.left), 0.0, 1.0);
            double y = std::clamp(double(point.y-dest.top) / std::max(1L, dest.bottom-dest.top), 0.0, 1.0);
            if (viewer->graphics.embedded) {
                auto crop = viewer->graphics.crop;
                x = crop[0] + x*(crop[2]-crop[0]); y = crop[1] + y*(crop[3]-crop[1]);
            }
            sprintf_s(json, "{\"type\":\"mouseMove\",\"x\":%.6f,\"y\":%.6f,\"stream\":0}", x, y); viewer->input(json);
        }
        viewer->lastMouse = point; viewer->mouseKnown = true;
        if (message != WM_MOUSEMOVE) {
            const char* button = xbutton ? (extra == XBUTTON1 ? "back" : "forward") :
                message == WM_LBUTTONDOWN || message == WM_LBUTTONUP ? "left" : message == WM_RBUTTONDOWN || message == WM_RBUTTONUP ? "right" : "middle";
            sprintf_s(json, "{\"type\":\"mouseButton\",\"button\":\"%s\",\"down\":%s}", button, down ? "true" : "false"); viewer->input(json);
            if (!down && !viewer->relative && !(wparam & (MK_LBUTTON | MK_RBUTTON | MK_MBUTTON | MK_XBUTTON1 | MK_XBUTTON2))) ReleaseCapture();
            if (!down && !viewer->relative) {
                POINT at{}; GetCursorPos(&at);
                if (WindowFromPoint(at) != hwnd) viewer->leavePointer();
            }
        }
        return xbutton ? TRUE : 0;
    }
    if (message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL) {
        if (viewer->captures()) { char json[128]; int delta = SHORT(HIWORD(wparam));
            sprintf_s(json, "{\"type\":\"wheel\",\"dx\":%d,\"dy\":%d}", message == WM_MOUSEHWHEEL ? delta : 0, message == WM_MOUSEWHEEL ? delta : 0); viewer->input(json); }
        return 0;
    }
    return DefWindowProcW(hwnd, message, wparam, lparam);
}

static std::string keyCode(const KBDLLHOOKSTRUCT& key) {
    unsigned vk = key.vkCode, scan = key.scanCode;
    bool ext = (key.flags & LLKHF_EXTENDED) != 0;
    if (vk >= 'A' && vk <= 'Z') return std::string("Key") + char(vk);
    if (vk >= '0' && vk <= '9') return std::string("Digit") + char(vk);
    if (vk >= VK_F1 && vk <= VK_F24) return "F" + std::to_string(vk - VK_F1 + 1);
    if (vk >= VK_NUMPAD0 && vk <= VK_NUMPAD9) return "Numpad" + std::to_string(vk - VK_NUMPAD0);
    switch (vk) {
        case VK_LWIN: return "MetaLeft"; case VK_RWIN: return "MetaRight";
        case VK_LSHIFT: case VK_RSHIFT: case VK_SHIFT: return scan == 0x36 ? "ShiftRight" : "ShiftLeft";
        case VK_LCONTROL: case VK_RCONTROL: case VK_CONTROL: return ext ? "ControlRight" : "ControlLeft";
        case VK_LMENU: case VK_RMENU: case VK_MENU: return ext ? "AltRight" : "AltLeft";
        case VK_RETURN: return ext ? "NumpadEnter" : "Enter";
        case VK_TAB: return "Tab"; case VK_ESCAPE: return "Escape"; case VK_SPACE: return "Space";
        case VK_BACK: return "Backspace"; case VK_CAPITAL: return "CapsLock";
        case VK_SNAPSHOT: return "PrintScreen"; case VK_PAUSE: return "Pause";
        case VK_HOME: return "Home"; case VK_END: return "End";
        case VK_PRIOR: return "PageUp"; case VK_NEXT: return "PageDown";
        case VK_INSERT: return "Insert"; case VK_DELETE: return "Delete";
        case VK_LEFT: return "ArrowLeft"; case VK_RIGHT: return "ArrowRight";
        case VK_UP: return "ArrowUp"; case VK_DOWN: return "ArrowDown";
        case VK_APPS: return "ContextMenu"; case VK_NUMLOCK: return "NumLock"; case VK_SCROLL: return "ScrollLock";
        case VK_ADD: return "NumpadAdd"; case VK_SUBTRACT: return "NumpadSubtract";
        case VK_MULTIPLY: return "NumpadMultiply"; case VK_DIVIDE: return "NumpadDivide"; case VK_DECIMAL: return "NumpadDecimal";
        case VK_OEM_1: return "Semicolon"; case VK_OEM_PLUS: return "Equal"; case VK_OEM_COMMA: return "Comma";
        case VK_OEM_MINUS: return "Minus"; case VK_OEM_PERIOD: return "Period"; case VK_OEM_2: return "Slash";
        case VK_OEM_3: return "Backquote"; case VK_OEM_4: return "BracketLeft"; case VK_OEM_5: return "Backslash";
        case VK_OEM_6: return "BracketRight"; case VK_OEM_7: return "Quote"; case VK_OEM_102: return "IntlBackslash";
        case VK_VOLUME_MUTE: return "AudioVolumeMute"; case VK_VOLUME_UP: return "AudioVolumeUp"; case VK_VOLUME_DOWN: return "AudioVolumeDown";
        case VK_MEDIA_NEXT_TRACK: return "MediaTrackNext"; case VK_MEDIA_PREV_TRACK: return "MediaTrackPrevious";
        case VK_MEDIA_PLAY_PAUSE: return "MediaPlayPause"; case VK_MEDIA_STOP: return "MediaStop";
        default: return {};
    }
}
static LRESULT CALLBACK keyboardProc(int code, WPARAM wparam, LPARAM lparam) {
    Viewer* viewer = currentViewer;
    if (code != HC_ACTION || !viewer) return CallNextHookEx(nullptr, code, wparam, lparam);
    auto& key = *reinterpret_cast<KBDLLHOOKSTRUCT*>(lparam);
    if (key.dwExtraInfo == AIRHAND_INJECTED) return CallNextHookEx(nullptr, code, wparam, lparam);
    bool down = wparam == WM_KEYDOWN || wparam == WM_SYSKEYDOWN;
    bool up = wparam == WM_KEYUP || wparam == WM_SYSKEYUP;
    if ((!up && !down) || key.vkCode >= viewer->held.size()) return CallNextHookEx(nullptr, code, wparam, lparam);
    bool owned = viewer->held[key.vkCode];
    if (viewer->captures()) {
        auto physical = keyCode(key);
        if (!physical.empty()) {
            if (down && !owned && std::none_of(viewer->held.begin(), viewer->held.end(), [](bool held) { return held; })) viewer->swapChord = viewer->swapModifiers;
            viewer->held[key.vkCode] = down;
            if (key.vkCode == VK_ESCAPE) {
                if (down && !owned) viewer->escapeAt = GetTickCount64();
                if (up) viewer->escapeAt = 0;
            }
            if (viewer->swapChord) {
                if (physical == "ControlLeft") physical = "MetaLeft"; else if (physical == "MetaLeft") physical = "ControlLeft";
                else if (physical == "ControlRight") physical = "MetaRight"; else if (physical == "MetaRight") physical = "ControlRight";
            }
            char json[200]; sprintf_s(json, "{\"type\":\"key\",\"code\":\"%s\",\"down\":%s}", physical.c_str(), down ? "true" : "false"); viewer->input(json);
            return 1;
        }
    } else if (owned) {
        if (up) viewer->held[key.vkCode] = false;
        return 1;
    }
    return CallNextHookEx(nullptr, code, wparam, lparam);
}

extern "C" unsigned av_capabilities() { return capabilities(); }
static void* openViewer(const char* title, Callback callback, void* context, unsigned codec, unsigned fps, unsigned bitrate, unsigned shortSide, bool standalone) {
    if (!mediaAvailable()) return nullptr;
    try {
        auto viewer = std::make_unique<Viewer>();
        viewer->standalone = standalone;
        viewer->callback = callback; viewer->context = context; viewer->codec = codec;
        viewer->fps = fps; viewer->bitrate = bitrate; viewer->shortSide = shortSide;
        std::promise<bool> ready; auto initialized = ready.get_future();
        viewer->thread = std::thread([pointer = viewer.get(), title = std::string(title), ready = std::move(ready)]() mutable { pointer->run(title, std::move(ready)); });
        if (!initialized.get()) { if (viewer->thread.joinable()) viewer->thread.join(); return nullptr; }
        return viewer.release();
    } catch (...) { return nullptr; }
}
extern "C" void* av_open(const char* title, Callback callback, void* context, unsigned codec, unsigned fps, unsigned bitrate, unsigned shortSide) {
    return openViewer(title, callback, context, codec, fps, bitrate, shortSide, true);
}
extern "C" void* av_open_embedded(const char* title, Callback callback, void* context, unsigned codec, unsigned fps, unsigned bitrate, unsigned shortSide) {
    return openViewer(title, callback, context, codec, fps, bitrate, shortSide, false);
}
extern "C" void av_embed(void* pointer, HWND parent, const RECT* bounds, const float* crop, const NativeHole* holes, size_t count, bool visible) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (!viewer || viewer->stopped) return;
    auto embedding = std::make_unique<Embedding>();
    embedding->parent = parent; embedding->bounds = *bounds; embedding->visible = visible;
    std::copy(crop, crop+4, embedding->crop.begin());
    if (holes && count) embedding->holes.assign(holes, holes+count);
    if (PostMessageW(viewer->window, EMBED, 0, LPARAM(embedding.get()))) embedding.release();
}
extern "C" void av_visible(void* pointer, bool visible) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (!viewer || !viewer->screen) return;
    if (!visible) PostMessageW(viewer->window, BLUR_VIDEO, 0, 0);
    ShowWindowAsync(viewer->screen, visible ? SW_SHOWNOACTIVATE : SW_HIDE);
}
extern "C" void av_blur(void* pointer) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (viewer) PostMessageW(viewer->window, BLUR_VIDEO, 0, 0);
}
extern "C" void av_detach(void* pointer) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (viewer && !viewer->stopped) SendMessageW(viewer->window, DETACH_VIDEO, 0, 0);
}
extern "C" bool av_push(void* pointer, const BYTE* data, size_t len, unsigned codec, unsigned width, unsigned height, unsigned seq, bool key, uint64_t timestamp) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (!viewer || viewer->stopped || !data || !len || !width || !height || width > 8192 || height > 8192) return false;
    std::lock_guard<std::mutex> lock(viewer->mutex);
    if (viewer->packets.size() >= 16 || viewer->bytes + len > 64u*1024*1024) return false;
    viewer->packets.push_back(Packet{std::vector<BYTE>(data, data+len), codec, width, height, seq, key, timestamp});
    viewer->bytes += len;
    PostMessageW(viewer->window, VIDEO_READY, 0, 0);
    return true;
}
extern "C" void av_update(void* pointer, unsigned kind, const char* text, unsigned a, unsigned b) {
    auto viewer = static_cast<Viewer*>(pointer);
    auto update = std::make_unique<Update>(Update{kind, a, b, text ? text : ""});
    if (viewer && viewer->window && PostMessageW(viewer->window, UPDATE, 0, LPARAM(update.get()))) update.release();
}
extern "C" void av_focus(void* pointer) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (viewer && viewer->window) PostMessageW(viewer->window, FOCUS_VIDEO, 0, 0);
}
extern "C" void av_cursor(void* pointer, const BYTE* packet, size_t len) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (!viewer || viewer->stopped || !packet || len < 24 || len > 256u*256*4+255) return;
    auto update = std::make_unique<CursorUpdate>(); update->packet.assign(packet, packet+len);
    if (PostMessageW(viewer->window, CURSOR_UPDATE, 0, LPARAM(update.get()))) update.release();
}
extern "C" uint64_t av_processor_creations(void* pointer) { return uint64_t(SendMessageW(static_cast<Viewer*>(pointer)->window, INSPECT_PROCESSOR, 0, 0)); }
extern "C" uint64_t av_cursor_state(void* pointer) { return uint64_t(SendMessageW(static_cast<Viewer*>(pointer)->window, INSPECT_CURSOR, 0, 0)); }
extern "C" bool av_frame_timing(void* pointer, double* values, bool reset) { return SendMessageW(static_cast<Viewer*>(pointer)->window, INSPECT_TIMING, reset, LPARAM(values)) != 0; }
extern "C" void av_close(void* pointer) {
    auto viewer = static_cast<Viewer*>(pointer);
    if (!viewer) return;
    viewer->stopped = true;
    if (viewer->window) PostMessageW(viewer->window, STOP, 0, 0);
    if (viewer->thread.joinable()) viewer->thread.join();
    delete viewer;
}
extern "C" uint64_t av_presented(void* pointer) { return static_cast<Viewer*>(pointer)->presented.load(); }
extern "C" HWND av_video_window(void* pointer) { return static_cast<Viewer*>(pointer)->screen; }
extern "C" unsigned av_input_state(void* pointer) { return unsigned(SendMessageW(static_cast<Viewer*>(pointer)->window, INSPECT_INPUT, 0, 0)); }
extern "C" uint64_t av_readback(void* pointer) {
    auto viewer = static_cast<Viewer*>(pointer);
    return uint64_t(SendMessageW(viewer->window, INSPECT, 0, 0));
}
