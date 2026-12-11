// Two real independent MF/D3D11 containers; compressed fixture only.
// No HWND, configuration, host, network, desktop capture or OS input.
#include "../native/presenter.h"
#include <windows.h>
#include <dxgi1_2.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <chrono>
#include <fstream>
#include <iostream>
#include <memory>
#include <string_view>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;

template<typename Feed>
static int testResizeRecovery(HMODULE dll, Feed feed, unsigned codec) {
    const auto create = reinterpret_cast<decltype(&avw_create)>(GetProcAddress(dll, "avw_create"));
    const auto close = reinterpret_cast<decltype(&avw_close)>(GetProcAddress(dll, "avw_close"));
    const auto begin = reinterpret_cast<decltype(&avw_begin_stream)>(GetProcAddress(dll, "avw_begin_stream"));
    const auto stats = reinterpret_cast<decltype(&avw_stats)>(GetProcAddress(dll, "avw_stats"));
    const auto resize = reinterpret_cast<decltype(&avw_resize)>(GetProcAddress(dll, "avw_resize"));
    const auto swapChain = reinterpret_cast<decltype(&avw_swap_chain)>(GetProcAddress(dll, "avw_swap_chain"));
    const auto detached = reinterpret_cast<decltype(&avw_device_detached)>(GetProcAddress(dll, "avw_device_detached"));
    const auto keyframeRequested = reinterpret_cast<decltype(&avw_keyframe_requested)>(GetProcAddress(dll, "avw_keyframe_requested"));
    const auto diagnostic = reinterpret_cast<decltype(&avw_diagnostic)>(GetProcAddress(dll, "avw_diagnostic"));
    if (!create || !close || !begin || !stats || !resize || !swapChain || !detached || !keyframeRequested || !diagnostic) return 4;

    const std::unique_ptr<void, decltype(close)> presenter(create(), close);
    if (!presenter) return 7;
    void* handle = presenter.get();
    constexpr uint64_t epoch = 7;
    constexpr unsigned width = 900, height = 700;
    AvwStats current{};
    auto waitFor = [&](auto condition) {
        auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(4);
        do {
            if (!stats(handle, &current) || current.error) return false;
            if (condition(current)) return true;
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        } while (std::chrono::steady_clock::now() < deadline);
        return false;
    };
    auto fail = [&](const char* phase) {
        char detail[256]{};
        diagnostic(handle, detail, sizeof(detail));
        std::cerr << "resize recovery failed at " << phase << ": state=" << current.recoveryState
            << " deviceGeneration=" << current.deviceGeneration << " geometry=" << current.geometryApplied
            << '/' << current.geometrySubmitted << " frames=" << current.frames << " presents=" << current.presents
            << " diagnostic=" << detail << '\n';
        return 1;
    };

    if (begin(handle, epoch) != epoch || !feed(handle, 0, epoch) || !waitFor([&](const AvwStats& s) {
        return s.presentedEpoch == epoch && s.frames != 0 && s.presents != 0;
    })) return fail("initial keyframe present");
    const AvwStats before = current;
    keyframeRequested(handle); // Discard a request from stream startup.

    ComPtr<IUnknown> previous;
    previous.Attach(swapChain(handle));
    ComPtr<IDXGISwapChain1> chain;
    ComPtr<ID3D11Texture2D> backBuffer;
    if (!previous || FAILED(previous.As(&chain)) || FAILED(chain->GetBuffer(0, IID_PPV_ARGS(&backBuffer))))
        return fail("hold old swap-chain backbuffer");
    // Holding a direct backbuffer reference forces DXGI_ERROR_INVALID_CALL on ResizeBuffers.
    if (!resize(handle, width, height, 1, 1) || !waitFor([](const AvwStats& s) { return s.recoveryState == 1; }))
        return fail("wait for swap-chain detach");
    char detail[256]{};
    diagnostic(handle, detail, sizeof(detail));
    if (std::string_view(detail).find("ResizeBuffers: hr=0x887a0001") == std::string_view::npos)
        return fail("confirm injected ResizeBuffers error");

    backBuffer.Reset();
    chain.Reset();
    detached(handle);
    if (!waitFor([&](const AvwStats& s) {
        return s.recoveryState == 0 && s.deviceGeneration == before.deviceGeneration + 1 &&
            s.geometryApplied == s.geometrySubmitted && s.width == width && s.height == height;
    })) return fail("resize acknowledgement after rebuilding device");
    ComPtr<IUnknown> replacement;
    replacement.Attach(swapChain(handle));
    if (!replacement || replacement.Get() == previous.Get()) return fail("bind replacement swap chain");
    previous.Reset();

    if (!keyframeRequested(handle) || feed(handle, 1, epoch) || !feed(handle, 0, epoch) || !waitFor([&](const AvwStats& s) {
        return s.streamEpoch == epoch && s.presentedEpoch == epoch && s.frames > before.frames && s.presents > before.presents;
    })) return fail("resume the same stream after a fresh keyframe");
    std::cout << "{\"codec\":" << codec << ",\"resizeError\":\"0x887a0001\",\"deviceGeneration\":" << current.deviceGeneration
        << ",\"streamEpoch\":" << current.streamEpoch << ",\"width\":" << current.width << ",\"height\":" << current.height
        << ",\"presentsBefore\":" << before.presents << ",\"presentsAfter\":" << current.presents << "}" << std::endl;
    return 0;
}

static int testDecodeRecovery(HMODULE dll, const std::vector<unsigned char>& data, size_t firstEnd, unsigned codec, bool afterFirstFrame) {
    const auto create = reinterpret_cast<decltype(&avw_create)>(GetProcAddress(dll, "avw_create"));
    const auto close = reinterpret_cast<decltype(&avw_close)>(GetProcAddress(dll, "avw_close"));
    const auto push = reinterpret_cast<decltype(&avw_push)>(GetProcAddress(dll, "avw_push"));
    const auto begin = reinterpret_cast<decltype(&avw_begin_stream)>(GetProcAddress(dll, "avw_begin_stream"));
    const auto stats = reinterpret_cast<decltype(&avw_stats)>(GetProcAddress(dll, "avw_stats"));
    const auto keyframeRequested = reinterpret_cast<decltype(&avw_keyframe_requested)>(GetProcAddress(dll, "avw_keyframe_requested"));
    const auto diagnostic = reinterpret_cast<decltype(&avw_diagnostic)>(GetProcAddress(dll, "avw_diagnostic"));
    if (!create || !close || !push || !begin || !stats || !keyframeRequested || !diagnostic) return 4;

    // A valid Annex B header with no video slice can be accepted by MF without yielding a picture.
    std::vector<unsigned char> headers;
    size_t start = 0;
    unsigned parameterSets = 0;
    for (size_t i = 0; i + 4 < firstEnd; ++i) {
        size_t prefix = 0;
        if (!data[i] && !data[i + 1] && data[i + 2] == 1) prefix = 3;
        if (!data[i] && !data[i + 1] && !data[i + 2] && data[i + 3] == 1) prefix = 4;
        if (!prefix) continue;
        unsigned nal = codec == 0 ? data[i + prefix] & 31 : (data[i + prefix] >> 1) & 63;
        bool isSlice = codec == 0 ? nal >= 1 && nal <= 5 : nal < 32;
        if (isSlice) { start = i; break; }
        if (codec == 0 && (nal == 7 || nal == 8)) parameterSets |= 1u << (nal - 7);
        if (codec == 1 && nal >= 32 && nal <= 34) parameterSets |= 1u << (nal - 32);
        i += prefix - 1;
    }
    if (!start || parameterSets != (codec == 0 ? 3u : 7u)) return 6;
    headers.assign(data.begin(), data.begin() + start);
    std::unique_ptr<void, decltype(close)> presenter(create(), close);
    if (!presenter) return 7;
    void* handle = presenter.get();
    constexpr uint64_t epoch = 9;
    AvwStats state{};
    auto waitFor = [&](auto condition, std::chrono::milliseconds timeout) {
        auto deadline = std::chrono::steady_clock::now() + timeout;
        do {
            if (!stats(handle, &state) || state.error) return false;
            if (condition()) return true;
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        } while (std::chrono::steady_clock::now() < deadline);
        return false;
    };
    using namespace std::chrono_literals;
    if (begin(handle, epoch) != epoch || !waitFor([&] { return keyframeRequested(handle); }, 1s)) return 9;
    if (afterFirstFrame) {
        if (!push(handle, data.data(), firstEnd, codec, 2560, 1440, true, 0, epoch) ||
            !waitFor([&] { return state.presents > 0 && state.presentedEpoch == epoch; }, 4s)) return 16;
        if (waitFor([&] { return keyframeRequested(handle); }, 1200ms) || state.error) return 17;
    }
    const auto before = state;
    if (!push(handle, headers.data(), headers.size(), codec, 2560, 1440, true, 16667, epoch)) return 9;
    const bool request = waitFor([&] { return keyframeRequested(handle); }, 350ms);
    char detail[256]{};
    diagnostic(handle, detail, sizeof(detail));
    if (request || state.frames != before.frames || detail[0]) {
        std::cerr << "Unexpected result for header-only input: request=" << request << " frames=" << state.frames << " diagnostic=" << detail << '\n';
        return 10;
    }
    if (afterFirstFrame) {
        if (waitFor([&] { return keyframeRequested(handle); }, 400ms) || state.error) return 19;
        if (!push(handle, headers.data(), headers.size(), codec, 2560, 1440, true, 33334, epoch)) return 20;
    }
    if (!waitFor([&] { return keyframeRequested(handle); }, 1500ms)) {
        std::cerr << "No keyframe request after accepted input with no decoded frame\n";
        return 11;
    }
    for (int retry = 0; retry < 2; ++retry) {
        if (afterFirstFrame && !push(handle, headers.data(), headers.size(), codec, 2560, 1440, true, (retry + 3) * 16667, epoch)) return 18;
        if (!waitFor([&] { return keyframeRequested(handle); }, 1200ms)) return 14;
    }
    if (waitFor([&] { return keyframeRequested(handle); }, 1200ms) || state.error) return 15;
    if (!push(handle, data.data(), firstEnd, codec, 2560, 1440, true, 100002, epoch) ||
        !waitFor([&] { return state.presents > before.presents && state.presentedEpoch == epoch; }, 4s)) return 12;
    if (waitFor([&] { return keyframeRequested(handle); }, 1200ms) || state.error) return 13;
    if (afterFirstFrame) {
        const auto recovered = state;
        if (begin(handle, epoch + 1) != epoch + 1 || !waitFor([&] { return keyframeRequested(handle); }, 1s) ||
            push(handle, data.data(), firstEnd, codec, 2560, 1440, true, 116669, epoch) ||
            !push(handle, data.data(), firstEnd, codec, 2560, 1440, true, 116669, epoch + 1) ||
            !waitFor([&] { return state.presents > recovered.presents && state.presentedEpoch == epoch + 1; }, 4s)) return 21;
    }
    std::cout << "{\"decodeRecovery\":true,\"afterFirstFrame\":" << std::boolalpha << afterFirstFrame << ",\"codec\":" << codec << ",\"requests\":3,\"epoch\":" << epoch << ",\"presents\":" << state.presents << "}\n";
    return 0;
}

int wmain(int argc,wchar_t** argv){
    if (argc != 4 && argc != 5) return 2;
    const bool resizeOnly = argc == 5 && std::wstring_view(argv[4]) == L"--resize-recovery";
    const bool firstFrameOnly = argc == 5 && std::wstring_view(argv[4]) == L"--first-frame-recovery";
    const bool stalledDecodeOnly = argc == 5 && std::wstring_view(argv[4]) == L"--stalled-decode-recovery";
    if (argc == 5 && !resizeOnly && !firstFrameOnly && !stalledDecodeOnly) return 2;
    HMODULE dll=LoadLibraryW(argv[1]);if(!dll)return 3;
    const auto create=reinterpret_cast<decltype(&avw_create)>(GetProcAddress(dll,"avw_create"));
    const auto close=reinterpret_cast<decltype(&avw_close)>(GetProcAddress(dll,"avw_close"));
    const auto push=reinterpret_cast<decltype(&avw_push)>(GetProcAddress(dll,"avw_push"));
    const auto begin=reinterpret_cast<decltype(&avw_begin_stream)>(GetProcAddress(dll,"avw_begin_stream"));
    const auto stats=reinterpret_cast<decltype(&avw_stats)>(GetProcAddress(dll,"avw_stats"));
    const auto resize=reinterpret_cast<decltype(&avw_resize)>(GetProcAddress(dll,"avw_resize"));
    const auto visible=reinterpret_cast<decltype(&avw_set_visible)>(GetProcAddress(dll,"avw_set_visible"));
    const auto hwnd=reinterpret_cast<decltype(&avw_hwnd)>(GetProcAddress(dll,"avw_hwnd"));
    if(!create||!close||!push||!begin||!stats||!resize||!visible||!hwnd)return 4;
    unsigned codec=unsigned(_wtoi(argv[3]));
    std::ifstream file(argv[2],std::ios::binary|std::ios::ate);
    if(!file||file.tellg()<=0||file.tellg()>64*1024*1024)return 5;
    std::vector<unsigned char> data(size_t(file.tellg()));file.seekg(0);file.read(reinterpret_cast<char*>(data.data()),data.size());
    std::vector<size_t> starts;
    for(size_t i=0;i+5<data.size();++i){size_t prefix=0;if(!data[i]&&!data[i+1]&&!data[i+2]&&data[i+3]==1)prefix=4;else if(!data[i]&&!data[i+1]&&data[i+2]==1)prefix=3;if(!prefix)continue;unsigned nal=codec==0?data[i+prefix]&31:(data[i+prefix]>>1)&63;if(nal==(codec==0?9u:35u))starts.push_back(i);i+=prefix;}
    if(starts.size()<10)return 6;starts.front()=0;starts.push_back(data.size());
    if (firstFrameOnly || stalledDecodeOnly) {
        int result = codec <= 1 ? testDecodeRecovery(dll, data, starts[1], codec, stalledDecodeOnly) : 2;
        FreeLibrary(dll);
        return result;
    }
    auto feed=[&](void* handle,size_t i,uint64_t epoch){return push(handle,data.data()+starts[i],starts[i+1]-starts[i],codec,2560,1440,i==0,i*16667,epoch);};
    if (resizeOnly) {
        int result = testResizeRecovery(dll, feed, codec);
        FreeLibrary(dll);
        return result;
    }
    void* old=create();if(!old)return 7;void* candidate=nullptr;int failure=0;unsigned assertions=0;
    auto check=[&](bool ok){++assertions;if(!ok&&!failure)failure=int(assertions)+10;return ok;};
    auto wait=[&](void* handle,uint64_t frames,uint64_t epoch){for(int i=0;i<4000;++i){AvwStats value{};if(!stats(handle,&value)||value.error)return false;if(value.frames>=frames&&value.presentedEpoch==epoch)return true;std::this_thread::sleep_for(std::chrono::milliseconds(1));}return false;};
    auto waitForPresent=[&](void* handle, uint64_t previous) {
        for(int i=0;i<2000;++i) {
            AvwStats value{};
            if(!stats(handle,&value)||value.error) return false;
            if(value.presents>previous) return true;
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
        return false;
    };
    resize(old,640,360,1,1);check(begin(old,2)==2);
    // No later packet, resize, or timer can wake a stalled first access unit.
    check(feed(old,0,2));check(wait(old,1,2));
    for(size_t i=1;i<8;++i) { check(feed(old,i,2)); check(wait(old,i+1,2)); }
    check(wait(old,8,2));AvwStats frozen{};stats(old,&frozen);
    candidate=create();check(candidate!=nullptr);
    if(candidate){
        visible(candidate,false);
        check(hwnd(candidate,nullptr)==AVW_HWND_DETACHED);
        resize(candidate,640,360,1,1);check(begin(candidate,3)==3);
        check(!feed(candidate,0,2)); // Old local presentation generation cannot enter.
        for(size_t i=0;i<8;++i) { check(feed(candidate,i,3)); check(wait(candidate,i+1,3)); }
        AvwStats hidden{};stats(candidate,&hidden);
        check(hidden.presents==0);
        std::this_thread::sleep_for(std::chrono::milliseconds(80));
        AvwStats idle{};stats(candidate,&idle);
        check(idle.workerWakeups<=hidden.workerWakeups+1); // Hidden cache must not poll composition latency.
        visible(candidate,true);
        check(waitForPresent(candidate,0)); // Reveal the retained frame with no incoming packet.
        visible(candidate,false);
        visible(candidate,true);
        AvwStats shown{};stats(candidate,&shown);
        check(shown.presents>1 || waitForPresent(candidate,1));
        AvwStats kept{};stats(old,&kept);check(kept.frames==frozen.frames&&kept.presentedEpoch==2);
        unsigned switches = 0;
        size_t index = 8;
        visible(old, false);
        while (!failure && switches < 32 && index + 2 < starts.size()) {
            bool backToPrimary = switches % 2 == 0;
            void* next = backToPrimary ? old : candidate;
            void* previous = backToPrimary ? candidate : old;
            AvwStats before{};
            check(stats(next, &before));
            visible(previous, false);
            visible(next, true);
            check(waitForPresent(next, before.presents));
            check(feed(old, index, 2) && wait(old, index + 1, 2));
            check(feed(candidate, index, 3) && wait(candidate, index + 1, 3));
            ++index;
            ++switches;
        }
        check(switches >= 1);
        visible(candidate, true);
        std::thread retired([&]{close(old);});
        check(feed(candidate,index,3));check(wait(candidate,index+1,3));retired.join();old=nullptr;
        AvwStats live{};check(stats(candidate,&live)&&live.presentedEpoch==3&&live.frames>=9);
        std::cout<<"{\"codec\":"<<codec<<",\"assertions\":"<<assertions<<",\"failure\":"<<failure<<",\"switches\":"<<switches<<",\"oldFrames\":"<<kept.frames<<",\"newFrames\":"<<live.frames<<",\"scope\":\"local-independent-containers-only\"}"<<std::endl;
        close(candidate);
    }
    if(old)close(old);FreeLibrary(dll);return failure?1:0;
}
