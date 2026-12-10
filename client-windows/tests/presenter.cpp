#include "presenter.h"
#include <dxgi1_2.h>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <thread>

int main() {
    if (avw_version() != 3) return 1;
    auto first = avw_create(), second = avw_create();
    if (!first || !second) { avw_close(first); avw_close(second); return 2; }
    int failures = 0;
    auto swap = avw_swap_chain(first);
    IDXGISwapChain1* chain = nullptr;
    if (!swap || FAILED(swap->QueryInterface(IID_PPV_ARGS(&chain)))) ++failures;
    if (chain) {
        DXGI_SWAP_CHAIN_DESC1 description{}; chain->GetDesc1(&description);
        if (description.SwapEffect != DXGI_SWAP_EFFECT_FLIP_DISCARD || description.Scaling != DXGI_SCALING_STRETCH) ++failures;
        chain->Release();
    }
    if (swap) swap->Release();
    if (avw_resize(first, 0, 1, 1, 1) || avw_resize(first, 10, 10, NAN, 1) || avw_resize(first, 32769, 1, 1, 1)) ++failures;
    if (avw_set_crop(first, -0.1f, 0.f, 1.f, 1.f) || avw_set_crop(first, 0.5f, 0.f, 0.52f, 1.f) || !avw_set_crop(first, 0.25f, 0.25f, 0.75f, 0.75f)) ++failures;
    avw_set_visible(first, false);
    avw_set_visible(first, true);
    if (avw_push(first, nullptr, 1, 0, 1, 1, true, 0)) ++failures;
    if(avw_begin_stream(first,7)!=7)++failures;
    const uint8_t stale=0;
    if(avw_push(first,&stale,1,0,16,16,true,0,6))++failures;
    for (unsigned i = 0; i < 2000; ++i) if (!avw_resize(first, 800+i%100, 600+i%100, 1.5f, 1.5f)) ++failures;
    avw_resize(first, 1111, 777, 1.25f, 1.25f);
    AvwStats stats{};
    auto until = std::chrono::steady_clock::now() + std::chrono::seconds(10);
    do {
        std::this_thread::sleep_for(std::chrono::milliseconds(5)); avw_stats(first, &stats);
    } while (stats.geometryApplied != stats.geometrySubmitted && !stats.error && std::chrono::steady_clock::now() < until);
    if (stats.error || stats.width != 1111 || stats.height != 777 || stats.geometryApplied != 2001) ++failures;
    std::printf("resize submitted=%llu processed=%llu latest=%llu\n", stats.geometrySubmitted, stats.geometryProcessed, stats.geometryApplied);
    avw_close(first);
    if (!avw_resize(second, 640, 480, 1, 1) || !avw_stats(second, &stats) || stats.error) ++failures;
    avw_close(second);
    // Repeated empty teardown exercises cancellation and COM/MF ownership.
    for (unsigned i = 0; i < 8; ++i) { auto handle = avw_create(); if (!handle) ++failures; avw_close(handle); }
    std::printf("composition ABI/resize/isolation/teardown failures=%d\n", failures);
    return failures ? 1 : 0;
}
