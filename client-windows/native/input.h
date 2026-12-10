#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>
#ifdef AVW_BUILD
#define AWI extern "C" __declspec(dllexport)
#else
#define AWI extern "C" __declspec(dllimport)
#endif
using AwcInputFn = int(*)(uint64_t id, uint64_t window, uint8_t kind, int32_t a, int32_t b, float fx, float fy, const uint8_t* code, size_t codeLen);
using AwiLocalFn = void(*)(void* ctx, uint32_t eventCode);
using AwiViewportFn = void(*)(void* ctx, uint32_t eventCode, int x, int y, int buttons, int data);
AWI void* awi_create(HWND) noexcept;
AWI unsigned awi_version() noexcept;
AWI HCURSOR awi_cursor_create(const BYTE* rgba, size_t bytes, unsigned width, unsigned height, unsigned hotX, unsigned hotY, double scale) noexcept;
AWI void awi_release_key(void*, unsigned vk) noexcept;
AWI void awi_relative(void*, bool enabled, int x, int y, int width, int height) noexcept;
AWI void awi_owner(void*, bool active, bool hover, bool resetEscape) noexcept;
AWI bool awi_active(void*) noexcept;
AWI bool awi_pointer_over(void*) noexcept;
AWI bool awi_send(void*, const char*, size_t) noexcept;
AWI size_t awi_poll(void*, char*, size_t) noexcept;
AWI void awi_wait(void*, unsigned) noexcept;
AWI void awi_close(void*) noexcept;
AWI void awi_bind_core(void*, uint64_t coreId, uint64_t window, AwcInputFn inputFn, AwiLocalFn localFn, void* localCtx) noexcept;
AWI void awi_window_state(void*, bool foreground, bool pointerOver) noexcept;
AWI bool awi_input(void*, uint8_t kind, int32_t a, int32_t b, float fx, float fy, const char* code, size_t codeLen) noexcept;
AWI HWND awi_viewport(void*, AwiViewportFn, void*) noexcept;
AWI void awi_viewport_bounds(void*, bool visible, int x, int y, int width, int height) noexcept;
AWI void awi_viewport_cursor(void*, HCURSOR) noexcept;
AWI void awi_viewport_release(void*) noexcept;
