// Experimental host only: reuse the same Graphics/Decoder implementation as
// the shipped viewer and native regressions. Do not fork the codec/color path.
#include "../../client/src-tauri/src/native/viewer.cpp"
#include "input.cpp"
#include "tray.cpp"
#include "presenter.h"
#include <dxgi1_3.h>
#include <condition_variable>
#include <fstream>
#include <filesystem>
#include <optional>

namespace {
struct Geometry { UINT width, height; float scaleX, scaleY; uint64_t generation; };
struct Replay { std::wstring path; UINT width, height, codec; };
struct Presenter {
    std::mutex mutex;
    std::condition_variable wake;
    bool stopping = false;
    std::optional<Geometry> geometry;
    std::optional<Replay> replay;
    std::deque<Packet> packets;
    size_t bytes = 0;
    size_t queuedPackets = 0; // Includes an access unit currently offered to MFT.
    std::thread thread;
    ComPtr<IDXGISwapChain1> swap;
    AvwStats stats{};
    bool resetRequested=false, detached=false, waitingKeyframe=true, keyframeRequested=false;
    std::string diagnostic;
    bool flushStream=false;

    void run(std::promise<bool> ready) noexcept {
        HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        HRESULT mf = FAILED(com) ? com : MFStartup(MF_VERSION);
        bool announced = false;
        try {
            check(com, "CoInitializeEx"); check(mf, "MFStartup");
            // These resources are destroyed before MFShutdown/CoUninitialize.
            Graphics graphics; graphics.initialize(nullptr, true);
            Decoder decoder;
            ComPtr<ID3D11Texture2D> retained;
            UINT retainedSlice = 0, videoWidth = 0, videoHeight = 0;
            unsigned inFlight = 0;
            swap = graphics.swap;
            stats.deviceGeneration=1;
            stats.streamEpoch=1;
            ready.set_value(true); announced = true;
            std::deque<Packet> fixture;
            auto nextFrame = std::chrono::steady_clock::now();
            std::optional<Geometry> lastGeometry;
            std::deque<std::chrono::steady_clock::time_point> recoveries;
            unsigned consecutiveDecoderFailures = 0;
            std::chrono::steady_clock::time_point lastKeyframeSignal{};
            std::chrono::steady_clock::time_point blockedSince{};
            uint64_t decoderEpoch=1;
            const auto output = [&](ID3D11Texture2D* texture, UINT slice) {
                if (inFlight) --inFlight;
                consecutiveDecoderFailures = 0;
                blockedSince = {};
                {std::lock_guard lock(mutex);if(decoderEpoch!=stats.streamEpoch)return;}
                retained = texture; retainedSlice = slice;
                graphics.present(texture, slice, videoWidth, videoHeight);
                std::lock_guard lock(mutex); ++stats.frames; ++stats.presents;stats.presentedEpoch=decoderEpoch;
            };
            for (;;) {
                std::optional<Geometry> size;
                std::optional<Replay> file;
                std::optional<Packet> packet;
                bool counted = false;
                bool reset=false;
                bool flush=false;uint64_t epoch=0;
                bool awaitingKey = false;
                {
                    std::unique_lock lock(mutex);
                    // Only an active asynchronous MFT/fixture requires polling.
                    if (inFlight || !fixture.empty() || !packets.empty())
                        wake.wait_for(lock, std::chrono::milliseconds(2), [&] { return stopping || geometry || replay || resetRequested || flushStream; });
                    else if (waitingKeyframe)
                        wake.wait_for(lock, std::chrono::milliseconds(250), [&] { return stopping || geometry || replay || !packets.empty() || resetRequested || flushStream; });
                    else
                        wake.wait(lock, [&] { return stopping || geometry || replay || !packets.empty() || resetRequested || flushStream; });
                    if (stopping) break;
                    ++stats.workerWakeups;
                    size.swap(geometry); file.swap(replay);
                    reset=resetRequested;resetRequested=false;
                    flush=flushStream;flushStream=false;epoch=stats.streamEpoch;
                    awaitingKey = waitingKeyframe;
                    if (!packets.empty()) {
                        packet = std::move(packets.front()); packets.pop_front(); counted = true;
                    }
                }
                try {
                if(reset)throw Failure(DXGI_ERROR_DEVICE_REMOVED,"explicit presentation device reset");
                if(flush){retained.Reset();decoder=Decoder{};inFlight=0;consecutiveDecoderFailures=0;blockedSince={};lastKeyframeSignal={};decoderEpoch=epoch;}
                if (awaitingKey && !packet) {
                    auto now = std::chrono::steady_clock::now();
                    if (lastKeyframeSignal == std::chrono::steady_clock::time_point{} || now - lastKeyframeSignal >= std::chrono::milliseconds(500)) {
                        lastKeyframeSignal = now;
                        std::lock_guard lock(mutex);
                        if (waitingKeyframe) keyframeRequested = true;
                    }
                }
                if (size) {
                    lastGeometry=size;
                    graphics.surfaceWidth = size->width; graphics.surfaceHeight = size->height;
                    graphics.resize();
                    ComPtr<IDXGISwapChain2> chain; check(graphics.swap.As(&chain), "IDXGISwapChain2");
                    DXGI_MATRIX_3X2_F inverse{1 / size->scaleX, 0, 0, 1 / size->scaleY, 0, 0};
                    check(chain->SetMatrixTransform(&inverse), "SetMatrixTransform");
                    if (retained) graphics.present(retained.Get(), retainedSlice, videoWidth, videoHeight);
                    std::lock_guard lock(mutex);
                    stats.width = size->width; stats.height = size->height;
                    stats.geometryApplied = size->generation;
                    ++stats.geometryProcessed;
                    if (retained) ++stats.presents;
                }
                if (file) {
                    // Explicit diagnostic input; never read config, identity or credentials.
                    std::ifstream stream(std::filesystem::path(file->path), std::ios::binary | std::ios::ate);
                    if (!stream || stream.tellg() <= 0 || stream.tellg() > 64 * 1024 * 1024) throw Failure(E_INVALIDARG, "fixture size");
                    std::vector<BYTE> data(static_cast<size_t>(stream.tellg())); stream.seekg(0);
                    if (!stream.read(reinterpret_cast<char*>(data.data()), data.size())) throw Failure(E_FAIL, "fixture read");
                    std::vector<size_t> starts;
                    for (size_t i = 0; i + 5 < data.size(); ++i) {
                        size_t prefix = 0;
                        if (!data[i] && !data[i+1] && !data[i+2] && data[i+3] == 1) prefix = 4;
                        else if (!data[i] && !data[i+1] && data[i+2] == 1) prefix = 3;
                        if (!prefix) continue;
                        unsigned nal = file->codec == 0 ? data[i+prefix] & 31 : (data[i+prefix] >> 1) & 63;
                        if (nal == (file->codec == 0 ? 9u : 35u)) starts.push_back(i);
                        i += prefix;
                    }
                    if (starts.empty()) throw Failure(E_INVALIDARG, "fixture requires access-unit delimiters");
                    starts.front() = 0; starts.push_back(data.size()); fixture.clear();
                    retained.Reset(); decoder.events.Reset(); decoder.transform.Reset(); inFlight = 0;
                    for (size_t i = 0; i + 1 < starts.size(); ++i)
                        fixture.push_back(Packet{std::vector<BYTE>(data.begin()+starts[i], data.begin()+starts[i+1]),
                            file->codec, file->width, file->height, unsigned(i), i == 0, i * 16667});
                    nextFrame = std::chrono::steady_clock::now();
                }
                if (decoder.transform) decoder.pump(output);
                if (!packet && !fixture.empty() && std::chrono::steady_clock::now() >= nextFrame) {
                    packet = std::move(fixture.front()); fixture.pop_front();
                    nextFrame += std::chrono::microseconds(16667);
                }
                if (packet) {
                    if (!decoder.transform || decoder.width != packet->width || decoder.height != packet->height || decoder.codec != packet->codec) {
                        if (!packet->key) {
                            std::lock_guard lock(mutex);waitingKeyframe=true;keyframeRequested=true;
                            if (counted) { bytes -= packet->data.size(); --queuedPackets; }
                            continue;
                        }
                        retained.Reset(); inFlight = 0; decoder.initialize(graphics, packet->codec, packet->width, packet->height);
                        videoWidth = packet->width; videoHeight = packet->height;
                    }
                    if(packet->key)lastKeyframeSignal={};
                    ++inFlight;
                    if (!decoder.push(packet->data, packet->key, packet->timestamp, output)) {
                        --inFlight;
                        auto now = std::chrono::steady_clock::now();
                        if (blockedSince == std::chrono::steady_clock::time_point{}) blockedSince = now;
                        else if (now - blockedSince >= std::chrono::milliseconds(1500))
                            throw Failure(MF_E_NOTACCEPTING, "asynchronous decoder input stalled");
                        if (counted) { std::lock_guard lock(mutex); if(epoch==stats.streamEpoch)packets.push_front(std::move(*packet));else{bytes-=packet->data.size();--queuedPackets;} }
                        else fixture.push_front(std::move(*packet));
                    } else {
                        blockedSince = {};
                        if (counted) {
                            std::lock_guard lock(mutex); bytes -= packet->data.size(); --queuedPackets;
                        }
                    }
                }
                } catch(const Failure& failure) {
                    HRESULT removed=graphics.device?graphics.device->GetDeviceRemovedReason():S_OK;
                    char detail[256];sprintf_s(detail,"%s: hr=0x%08lx removed=0x%08lx",failure.what(),failure.hr,removed);
                    {std::lock_guard lock(mutex);diagnostic=detail;}
                    bool deviceLost=failure.hr==DXGI_ERROR_DEVICE_REMOVED||failure.hr==DXGI_ERROR_DEVICE_RESET||failure.hr==DXGI_ERROR_DEVICE_HUNG||FAILED(removed);
                    if(!deviceLost){
                        if(++consecutiveDecoderFailures>12)throw;
                        decoder=Decoder{};inFlight=0;blockedSince={};
                        lastKeyframeSignal=std::chrono::steady_clock::now();
                        std::lock_guard lock(mutex);
                        packets.clear();bytes=0;queuedPackets=0;
                        waitingKeyframe=true;keyframeRequested=true;
                        continue;
                    }
                    auto now=std::chrono::steady_clock::now();
                    while(!recoveries.empty()&&now-recoveries.front()>std::chrono::seconds(30))recoveries.pop_front();
                    if(recoveries.size()>=3)throw;
                    recoveries.push_back(now);
                    {
                        std::unique_lock lock(mutex);stats.recoveryState=1;waitingKeyframe=true;detached=false;
                        packets.clear();bytes=0;queuedPackets=0;
                        if(!wake.wait_for(lock,std::chrono::seconds(8),[&]{return detached||stopping;}))throw Failure(E_ABORT,"XAML swap-chain detach acknowledgement timed out");
                        if(stopping)break;
                        stats.recoveryState=2;
                    }
                    retained.Reset();decoder=Decoder{};inFlight=0;
                    ComPtr<IDXGISwapChain1> retired;
                    {std::lock_guard lock(mutex);retired=std::move(swap);}
                    retired.Reset();graphics=Graphics{};
                    graphics.initialize(nullptr,true);
                    if(lastGeometry){
                        graphics.surfaceWidth=lastGeometry->width;graphics.surfaceHeight=lastGeometry->height;graphics.resize();
                        ComPtr<IDXGISwapChain2> chain;check(graphics.swap.As(&chain),"recovery IDXGISwapChain2");
                        DXGI_MATRIX_3X2_F matrix{1/lastGeometry->scaleX,0,0,1/lastGeometry->scaleY,0,0};check(chain->SetMatrixTransform(&matrix),"recovery SetMatrixTransform");
                    }
                    {std::lock_guard lock(mutex);swap=graphics.swap;++stats.deviceGeneration;++stats.deviceRecoveries;stats.recoveryState=0;keyframeRequested=true;}
                }
            }
        } catch (const Failure& failure) {
            std::lock_guard lock(mutex); stats.error = failure.hr;
            char detail[192];sprintf_s(detail,"%s: hr=0x%08lx",failure.what(),failure.hr);if(!diagnostic.empty())diagnostic+="; fatal: ";diagnostic+=detail;
        } catch (...) {
            std::lock_guard lock(mutex); stats.error = E_FAIL;
        }
        if (!announced) ready.set_value(false);
        ComPtr<IDXGISwapChain1> retired;{std::lock_guard lock(mutex);retired=std::move(swap);}retired.Reset();
        if (SUCCEEDED(mf)) MFShutdown();
        if (SUCCEEDED(com)) CoUninitialize();
    }
};
}

uint32_t avw_version() noexcept { return 3; }
void* avw_create() noexcept {
    if(!mediaAvailable())return nullptr;
    try {
        auto presenter = std::make_unique<Presenter>();
        std::promise<bool> ready; auto initialized = ready.get_future();
        presenter->thread = std::thread([p = presenter.get(), ready = std::move(ready)]() mutable { p->run(std::move(ready)); });
        if (!initialized.get()) { presenter->thread.join(); return nullptr; }
        return presenter.release();
    } catch (...) { return nullptr; }
}
IUnknown* avw_swap_chain(void* handle) noexcept {
    auto p = static_cast<Presenter*>(handle);
    if (!p) return nullptr;
    std::lock_guard lock(p->mutex);
    auto swap = p->swap.Get(); if (swap) swap->AddRef(); return swap;
}
bool avw_resize(void* handle, uint32_t width, uint32_t height, float sx, float sy) noexcept {
    auto p = static_cast<Presenter*>(handle);
    if (!p || !width || !height || width > 32768 || height > 32768 || !std::isfinite(sx) || !std::isfinite(sy) || sx < .1f || sy < .1f || sx > 16 || sy > 16) return false;
    std::lock_guard lock(p->mutex); if (p->stopping || p->stats.error) return false;
    p->geometry = Geometry{width, height, sx, sy, ++p->stats.geometrySubmitted}; p->wake.notify_one(); return true;
}
bool avw_push(void* handle, const uint8_t* data, size_t length, uint32_t codec, uint32_t width, uint32_t height, bool key, uint64_t timestamp, uint64_t epoch) noexcept {
    try {
        auto p = static_cast<Presenter*>(handle);
        if (!p || !data || !length || length > 16*1024*1024 || codec > 2 || !width || !height || width > 8192 || height > 8192) return false;
        Packet packet{std::vector<BYTE>(data, data+length), codec, width, height, 0, key, timestamp};
        std::lock_guard lock(p->mutex);
        if (p->stopping || p->stats.error || (epoch&&epoch!=p->stats.streamEpoch) || p->stats.recoveryState || (p->waitingKeyframe&&!key)) return false;
        if (key && (p->queuedPackets >= 16 || p->bytes + length > 64*1024*1024) && !p->packets.empty()) {
            for (const auto& pending : p->packets) { p->bytes -= pending.data.size(); --p->queuedPackets; }
            p->packets.clear();
        }
        if (p->queuedPackets >= 16 || p->bytes + length > 64*1024*1024) {
            p->waitingKeyframe = true; p->keyframeRequested = true;
            return false;
        }
        if(key)p->waitingKeyframe=false;
        p->packets.push_back(std::move(packet));
        ++p->queuedPackets; p->bytes += length; p->wake.notify_one(); return true;
    } catch (...) { return false; }
}
bool avw_replay(void* handle, const wchar_t* path, uint32_t width, uint32_t height, uint32_t codec) noexcept {
    try {
        auto p = static_cast<Presenter*>(handle);
        if (!p || !path || !*path || !width || !height || width > 8192 || height > 8192 || codec > 1) return false;
        std::lock_guard lock(p->mutex); if (p->stopping || p->stats.error) return false;
        p->replay = Replay{path, width, height, codec}; p->wake.notify_one(); return true;
    } catch (...) { return false; }
}
bool avw_stats(void* handle, AvwStats* output) noexcept {
    auto p = static_cast<Presenter*>(handle); if (!p || !output) return false;
    std::lock_guard lock(p->mutex); *output = p->stats; return true;
}
void avw_close(void* handle) noexcept {
    auto p = static_cast<Presenter*>(handle); if (!p) return;
    { std::lock_guard lock(p->mutex); p->stopping = true; p->wake.notify_one(); }
    if (p->thread.joinable()) p->thread.join(); delete p;
}
void avw_device_detached(void* handle) noexcept {auto p=static_cast<Presenter*>(handle);if(!p)return;std::lock_guard lock(p->mutex);p->detached=true;p->wake.notify_one();}
bool avw_keyframe_requested(void* handle) noexcept {auto p=static_cast<Presenter*>(handle);if(!p)return false;std::lock_guard lock(p->mutex);bool requested=p->keyframeRequested;p->keyframeRequested=false;return requested;}
bool avw_reset_device(void* handle) noexcept {auto p=static_cast<Presenter*>(handle);if(!p)return false;std::lock_guard lock(p->mutex);if(p->stopping||p->stats.error)return false;p->resetRequested=true;p->wake.notify_one();return true;}
size_t avw_diagnostic(void* handle,char* buffer,size_t capacity) noexcept {auto p=static_cast<Presenter*>(handle);if(!p||!buffer||!capacity)return 0;std::lock_guard lock(p->mutex);size_t n=std::min(p->diagnostic.size(),capacity-1);memcpy(buffer,p->diagnostic.data(),n);buffer[n]=0;return n;}
uint64_t avw_begin_stream(void* handle,uint64_t epoch) noexcept {auto p=static_cast<Presenter*>(handle);if(!p||!epoch)return 0;std::lock_guard lock(p->mutex);if(p->stopping||p->stats.error||epoch<p->stats.streamEpoch)return 0;
    for(const auto& packet:p->packets){p->bytes-=packet.data.size();--p->queuedPackets;}p->packets.clear();p->waitingKeyframe=true;p->flushStream=true;p->stats.streamEpoch=epoch;p->wake.notify_one();return epoch;}
