#pragma once
#include <cstdint>
#include <cstddef>
#include <unknwn.h>
#include <windef.h>

#ifdef AVW_BUILD
#define AVW extern "C" __declspec(dllexport)
#else
#define AVW extern "C" __declspec(dllimport)
#endif

// Presenter ABI v3. Encoded access units are copied before submit returns;
// no decoded pixels cross the ABI. All functions except close are nonblocking
// with respect to decoding/GPU work. create/close must run off the UI thread.
// The owner serializes close against all submissions and detaches XAML first.
struct AvwStats {
    uint64_t frames, presents, geometrySubmitted, geometryApplied, geometryProcessed, workerWakeups, deviceGeneration, deviceRecoveries, streamEpoch, presentedEpoch;
    uint32_t width, height;
    int32_t error;
    uint32_t recoveryState;
};
AVW uint32_t avw_version() noexcept;
AVW void* avw_create() noexcept;
// Returns an AddRef'ed COM reference; release after UI-thread SetSwapChain.
AVW IUnknown* avw_swap_chain(void*) noexcept;
AVW bool avw_resize(void*, uint32_t, uint32_t, float, float) noexcept;
AVW bool avw_push(void*, const uint8_t*, size_t, uint32_t, uint32_t, uint32_t, bool, uint64_t, uint64_t epoch=0) noexcept;
AVW bool avw_replay(void*, const wchar_t*, uint32_t, uint32_t, uint32_t) noexcept;
AVW bool avw_stats(void*, AvwStats*) noexcept;
AVW void avw_device_detached(void*) noexcept;
AVW bool avw_keyframe_requested(void*) noexcept;
AVW bool avw_reset_device(void*) noexcept;
AVW size_t avw_diagnostic(void*, char*, size_t) noexcept;
AVW uint64_t avw_begin_stream(void*,uint64_t) noexcept;
AVW void avw_set_visible(void*, bool) noexcept;
AVW bool avw_set_crop(void*, float, float, float, float) noexcept;
enum AvwHwndState : unsigned { AVW_HWND_PENDING, AVW_HWND_READY, AVW_HWND_UNAVAILABLE, AVW_HWND_DETACHED };
AVW unsigned avw_hwnd(void*, HWND) noexcept;
AVW void avw_close(void*) noexcept;
