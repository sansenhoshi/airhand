#pragma once
#include <windows.h>
#include <cstddef>
#ifdef AVW_BUILD
#define AWI extern "C" __declspec(dllexport)
#else
#define AWI extern "C" __declspec(dllimport)
#endif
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
