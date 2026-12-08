// Actual HCURSOR/DrawIconEx regression. No windows, hooks or pointer movement.
#include "../src-tauri/src/native/viewer.cpp"
#include <cmath>

struct Canvas {
    HDC dc = CreateCompatibleDC(nullptr);
    HBITMAP bitmap = nullptr;
    HGDIOBJ previous = nullptr;
    BYTE* pixels = nullptr;
    UINT width, height;
    Canvas(UINT w, UINT h) : width(w), height(h) {
        BITMAPINFO info{}; info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = w; info.bmiHeader.biHeight = -LONG(h);
        info.bmiHeader.biPlanes = 1; info.bmiHeader.biBitCount = 32;
        bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, reinterpret_cast<void**>(&pixels), nullptr, 0);
        if (!dc || !bitmap || !pixels) throw std::runtime_error("cursor test DIB creation failed");
        previous = SelectObject(dc, bitmap);
        for (UINT i = 0; i < w*h; ++i) {
            pixels[i*4] = pixels[i*4+1] = pixels[i*4+2] = 96; pixels[i*4+3] = 255;
        }
    }
    ~Canvas() { if (previous) SelectObject(dc, previous); if (bitmap) DeleteObject(bitmap); if (dc) DeleteDC(dc); }
    bool white(UINT x, UINT y) const {
        const BYTE* p = pixels + (y*width+x)*4;
        return p[0] > 104 && p[1] > 104 && p[2] > 104;
    }
};

static int failures = 0;
static void expect(bool condition, const char* label, double scale) {
    std::printf("%s scale=%.3f %s\n", condition ? "PASS" : "FAIL", scale, label);
    if (!condition) ++failures;
}

static void exercise(Viewer& viewer, const char* pattern, float scale) {
    CursorImage image; image.width = image.height = 32; image.hotX = image.hotY = 10;
    // Hidden RGB must not bleed from fully transparent texels when resampling.
    image.rgba.resize(32*32*4);
    for (size_t i = 0; i < image.rgba.size(); i += 4) image.rgba[i] = 255;
    const auto pixel = [&](UINT x, UINT y, BYTE r, BYTE g, BYTE b, BYTE a) {
        BYTE* p = image.rgba.data() + (y*32+x)*4;
        p[0] = r; p[1] = g; p[2] = b; p[3] = a;
    };
    if (std::string(pattern) != "transparent") {
        // Keep some opaque texels even if the broken sampler drops every white line.
        for (UINT y = 0; y < 3; ++y) for (UINT x = 0; x < 3; ++x) pixel(x, y, 220, 40, 40, 255);
        if (std::string(pattern) == "ibeam") {
            for (UINT x = 3; x < 29; ++x) { pixel(x, 1, 255, 255, 255, 255); pixel(x, 30, 255, 255, 255, 255); }
            for (UINT y = 1; y <= 30; ++y) pixel(15, y, 255, 255, 255, 255);
        } else if (std::string(pattern) == "edge") {
            for (UINT y = 0; y < 32; ++y) pixel(31, y, 255, 255, 255, 255);
        } else if (std::string(pattern) == "corner") pixel(31, 31, 255, 255, 255, 255);
    }
    viewer.cursorScale = scale; viewer.makeCursor(image);
    expect(image.handle != nullptr, "HCURSOR created", scale);
    if (!image.handle) return;
    ICONINFO icon{};
    if (!GetIconInfo(image.handle, &icon)) throw std::runtime_error("GetIconInfo failed");
    BITMAP description{}; GetObjectW(icon.hbmColor, sizeof(description), &description);
    UINT w = description.bmWidth, h = description.bmHeight;
    expect(icon.xHotspot == UINT(std::lround(10.0*w/32)) && icon.yHotspot == UINT(std::lround(10.0*h/32)), "hotspot uses actual output dimensions", scale);
    DeleteObject(icon.hbmColor); DeleteObject(icon.hbmMask);
    Canvas canvas(w, h);
    if (!DrawIconEx(canvas.dc, 0, 0, image.handle, w, h, 0, nullptr, DI_NORMAL)) throw std::runtime_error("DrawIconEx failed");
    GdiFlush();
    if (std::string(pattern) == "ibeam") {
        for (UINT row : {h/32, 30*h/32}) {
            UINT count = 0; for (UINT x = 0; x < w; ++x) count += canvas.white(x, row);
            expect(count > w/2, "I-beam cap survives", scale);
        }
        UINT margin = std::max(2u, UINT(std::ceil(scale)));
        UINT count = 0; for (UINT y = margin; y+margin < h; ++y) count += canvas.white(15*w/32, y);
        expect(count >= h-2*margin, "I-beam stem survives", scale);
    } else if (std::string(pattern) == "edge") {
        UINT count = 0; for (UINT y = 0; y < h; ++y) count += canvas.white(w-1, y);
        expect(count == h, "right edge is not discarded", scale);
    } else if (std::string(pattern) == "corner") {
        expect(canvas.white(w-1, h-1), "bottom-right pixel contributes", scale);
    } else {
        bool untouched = true;
        for (UINT i = 0; i < w*h; ++i) for (UINT channel = 0; channel < 3; ++channel) {
            if (canvas.pixels[i*4+channel] != 96) untouched = false;
        }
        expect(untouched, "fully transparent shape leaves background unchanged", scale);
    }
    DestroyCursor(image.handle);
}

static void exerciseAlpha(Viewer& viewer, const std::array<BYTE, 4>& rgba) {
    CursorImage image; image.width = image.height = 8;
    for (UINT i = 0; i < 64; ++i) image.rgba.insert(image.rgba.end(), rgba.begin(), rgba.end());
    viewer.cursorScale = 1; viewer.makeCursor(image);
    if (!image.handle) throw std::runtime_error("alpha cursor creation failed");
    Canvas canvas(8, 8);
    DrawIconEx(canvas.dc, 0, 0, image.handle, 8, 8, 0, nullptr, DI_NORMAL); GdiFlush();
    bool correct = true;
    for (UINT c = 0; c < 3; ++c) {
        int expected = int(std::lround((rgba[2-c]*rgba[3] + 96.0*(255-rgba[3]))/255.0));
        std::printf("alpha=%u channel=%u expected=%d actual=%u\n", rgba[3], c, expected, canvas.pixels[c]);
        if (std::abs(int(canvas.pixels[c])-expected) > 1) correct = false;
    }
    expect(correct, "semi-transparent color is composited once", 1);
    DestroyCursor(image.handle);
}

static void exerciseCache(Viewer& viewer) {
    viewer.cursorScale = 1;
    std::vector<BYTE> packet(24 + 17*23*4, 255);
    std::fill(packet.begin(), packet.begin()+24, 0);
    packet[0] = 2; packet[1] = 7; packet[2] = 9; packet[3] = 24;
    packet[8] = 17; packet[10] = 23; packet[12] = 10; packet[14] = 10;
    viewer.applyCursor(packet);
    HCURSOR original = viewer.cursor();
    expect(viewer.cursorSlot == 9 && viewer.cursorSlots[9].handle != nullptr, "new packet selects cursor slot", 1);
    std::vector<BYTE> cached(packet.begin(), packet.begin()+24); cached[1] = 5;
    viewer.applyCursor(cached);
    expect(viewer.cursor() == original, "cached packet reuses existing HCURSOR", 1);
    viewer.update(Update{8, 350, 1, ""});
    ICONINFO icon{};
    if (!GetIconInfo(viewer.cursor(), &icon)) throw std::runtime_error("scaled cache GetIconInfo failed");
    BITMAP bitmap{}; GetObjectW(icon.hbmColor, sizeof(bitmap), &bitmap);
    expect(bitmap.bmWidth == 6 && bitmap.bmHeight == 8 && icon.xHotspot == 4 && icon.yHotspot == 3,
        "cached non-square cursor is regenerated with correct size and hotspot", 0.35);
    DeleteObject(icon.hbmColor); DeleteObject(icon.hbmMask);
    HCURSOR scaled = viewer.cursor();
    viewer.applyCursor(cached);
    expect(viewer.cursor() == scaled, "cache reuse preserves scaled cursor", 0.35);
    packet[12] = 255; viewer.applyCursor(packet);
    expect(viewer.cursor() == scaled && viewer.cursorSlots[9].hotX == 10,
        "invalid hotspot cannot corrupt the active shape", 0.35);
    for (auto& image : viewer.cursorSlots) if (image.handle) { DestroyCursor(image.handle); image.handle = nullptr; }
    viewer.cursorSlot = -1;
}

int main() {
    try {
        Viewer viewer{};
        viewer.stopped = true; // makeCursor must never acquire or change the real cursor.
        exerciseAlpha(viewer, {255, 255, 255, 128});
        exerciseAlpha(viewer, {180, 90, 30, 128});
        exerciseAlpha(viewer, {180, 90, 30, 64});
        for (float scale : {1.0f, 0.5f, 0.35f, 0.73f, 1.5f, 2.0f, 3.0f}) {
            for (const char* pattern : {"ibeam", "edge", "corner", "transparent"}) {
                std::printf("pattern=%s\n", pattern); exercise(viewer, pattern, scale);
            }
        }
        exerciseCache(viewer);
        std::printf("cursor regression failures=%d\n", failures);
        return failures ? 1 : 0;
    } catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); return 2; }
}
