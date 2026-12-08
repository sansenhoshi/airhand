// Standalone GPU regression: compile with MSVC and the same libraries as viewer.cpp.
// A hidden window exercises the actual NV12 -> swap-chain presentation path.
#include "../src-tauri/src/native/viewer.cpp"
#include <cmath>

static int run(bool composition) {
    check(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "CoInitializeEx");
    check(MFStartup(MF_VERSION), "MFStartup");
    HWND window = CreateWindowExW(0, L"STATIC", L"Airhand color regression",
        WS_POPUP, 0, 0, 256, 256, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!window) return 2;
    int failures = 0;
    {
        Graphics graphics; graphics.initialize(window, composition);
        constexpr UINT size = 256, block = 64;
        const std::array<std::array<int, 3>, 16> colors{{
            {0, 0, 0}, {8, 8, 8}, {32, 32, 32}, {64, 64, 64},
            {128, 128, 128}, {224, 224, 224}, {247, 247, 247}, {255, 255, 255},
            {255, 0, 0}, {0, 255, 0}, {0, 0, 255}, {255, 255, 0},
            {255, 0, 255}, {0, 255, 255}, {196, 100, 52}, {60, 100, 180},
        }};
        std::vector<BYTE> nv12(size * size * 3 / 2);
        const auto byte = [](double value) { return BYTE(std::clamp(int(std::lround(value)), 0, 255)); };
        for (UINT y = 0; y < size; ++y) for (UINT x = 0; x < size; ++x) {
            const auto& rgb = colors[(y / block) * 4 + x / block];
            double r = rgb[0] / 255.0, g = rgb[1] / 255.0, b = rgb[2] / 255.0;
            double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            nv12[y * size + x] = byte(16 + 219 * luma);
            if (!(x % 2) && !(y % 2)) {
                UINT uv = size * size + (y / 2) * size + x;
                nv12[uv] = byte(128 + 224 * (b - luma) / 1.8556);
                nv12[uv + 1] = byte(128 + 224 * (r - luma) / 1.5748);
            }
        }
        D3D11_TEXTURE2D_DESC description{};
        description.Width = size; description.Height = size;
        description.MipLevels = 1; description.ArraySize = 1;
        description.Format = DXGI_FORMAT_NV12; description.SampleDesc.Count = 1;
        description.Usage = D3D11_USAGE_DEFAULT; description.BindFlags = D3D11_BIND_RENDER_TARGET;
        D3D11_SUBRESOURCE_DATA initial{nv12.data(), size, UINT(nv12.size())};
        ComPtr<ID3D11Texture2D> texture;
        check(graphics.device->CreateTexture2D(&description, &initial, &texture), "NV12 test texture");
        uint64_t creations = 0;
        for (UINT targetSize : {256u, 384u, 192u, 256u}) {
            SetWindowPos(window, nullptr, 0, 0, targetSize, targetSize, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            graphics.surfaceWidth = targetSize; graphics.surfaceHeight = targetSize;
            graphics.present(texture.Get(), 0, size, size, false);
            graphics.present(texture.Get(), 0, size, size, false);
            if (graphics.processorCreations != ++creations) ++failures;
            BOOL automatic = TRUE;
            graphics.videoContext->VideoProcessorGetStreamAutoProcessingMode(graphics.processor.Get(), 0, &automatic);
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE input{}, output{};
            graphics.videoContext->VideoProcessorGetStreamColorSpace(graphics.processor.Get(), 0, &input);
            graphics.videoContext->VideoProcessorGetOutputColorSpace(graphics.processor.Get(), &output);
            std::printf("output=%u auto_processing=%d input_matrix=%u input_range=%u output_rgb_range=%u output_range=%u\n",
                targetSize, automatic, input.YCbCr_Matrix, input.Nominal_Range, output.RGB_Range, output.Nominal_Range);
            if (automatic) ++failures;
            D3D11_VIDEO_PROCESSOR_CAPS caps{};
            check(graphics.enumeration->GetVideoProcessorCaps(&caps), "GetVideoProcessorCaps");
            for (UINT filter = 0; filter < 8; ++filter) if (caps.FilterCaps & (1u << filter)) {
                BOOL enabled = TRUE; int level = 0;
                graphics.videoContext->VideoProcessorGetStreamFilter(graphics.processor.Get(), 0,
                    D3D11_VIDEO_PROCESSOR_FILTER(filter), &enabled, &level);
                std::printf("filter=%u enabled=%d level=%d\n", filter, enabled, level);
                if (enabled) ++failures;
            }
            ComPtr<ID3D11Texture2D> back, staging;
            check(graphics.swap->GetBuffer(0, IID_PPV_ARGS(&back)), "GetBuffer");
            back->GetDesc(&description); description.Usage = D3D11_USAGE_STAGING;
            description.BindFlags = 0; description.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            check(graphics.device->CreateTexture2D(&description, nullptr, &staging), "staging");
            graphics.context->CopyResource(staging.Get(), back.Get());
            D3D11_MAPPED_SUBRESOURCE mapped{};
            check(graphics.context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "Map");
            for (UINT i = 0; i < colors.size(); ++i) {
                UINT x = ((i % 4) * block + block / 2) * targetSize / size;
                UINT y = ((i / 4) * block + block / 2) * targetSize / size;
                const BYTE* p = static_cast<const BYTE*>(mapped.pData) + y * mapped.RowPitch + x * 4;
                const auto& want = colors[i];
                int error = std::max({std::abs(int(p[2]) - want[0]), std::abs(int(p[1]) - want[1]), std::abs(int(p[0]) - want[2])});
                std::printf("patch=%u expected=%d,%d,%d actual=%u,%u,%u max_error=%d\n",
                    i, want[0], want[1], want[2], p[2], p[1], p[0], error);
                if (error > 3) ++failures;
            }
            graphics.context->Unmap(staging.Get(), 0);
        }
    }
    DestroyWindow(window); MFShutdown(); CoUninitialize();
    std::printf("color regression failures=%d\n", failures);
    return failures ? 1 : 0;
}

int main(int argc, char** argv) {
    try { return run(argc == 2 && std::string(argv[1]) == "--composition"); }
    catch (const Failure& error) { std::fprintf(stderr, "%s: HRESULT=0x%08lx\n", error.what(), error.hr); }
    catch (const std::exception& error) { std::fprintf(stderr, "%s\n", error.what()); }
    return 2;
}
