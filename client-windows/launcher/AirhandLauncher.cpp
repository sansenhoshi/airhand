#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

#include <filesystem>
#include <string>
#include <vector>

namespace {

std::wstring QuoteArgument(const std::wstring& argument) {
    std::wstring quoted = L"\"";
    std::size_t backslashes = 0;

    for (wchar_t character : argument) {
        if (character == L'\\') {
            ++backslashes;
            continue;
        }

        if (character == L'\"') {
            quoted.append(backslashes * 2 + 1, L'\\');
            quoted.push_back(L'\"');
        } else {
            quoted.append(backslashes, L'\\');
            quoted.push_back(character);
        }
        backslashes = 0;
    }

    quoted.append(backslashes * 2, L'\\');
    quoted.push_back(L'\"');
    return quoted;
}

std::wstring GetLauncherPath() {
    std::vector<wchar_t> buffer(32768);
    const DWORD length = GetModuleFileNameW(nullptr, buffer.data(), static_cast<DWORD>(buffer.size()));
    if (length == 0 || length >= buffer.size()) {
        return {};
    }
    return std::wstring(buffer.data(), length);
}

void ShowStartError(DWORD errorCode) {
    wchar_t message[256]{};
    if (PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE) {
        swprintf_s(message, L"无法启动 Airhand。Windows 错误 %lu。", errorCode);
    } else {
        swprintf_s(message, L"Airhand could not be started. Windows error %lu.", errorCode);
    }
    MessageBoxW(nullptr, message, L"Airhand", MB_OK | MB_ICONERROR);
}

} // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    const std::wstring launcherPath = GetLauncherPath();
    if (launcherPath.empty()) {
        ShowStartError(GetLastError());
        return 1;
    }

    const std::filesystem::path applicationDirectory =
        std::filesystem::path(launcherPath).parent_path() / L"app";
    const std::filesystem::path applicationPath = applicationDirectory / L"Airhand.WinUI.exe";

    int argumentCount = 0;
    LPWSTR* arguments = CommandLineToArgvW(GetCommandLineW(), &argumentCount);
    if (arguments == nullptr) {
        ShowStartError(GetLastError());
        return 1;
    }

    std::wstring commandLine = QuoteArgument(applicationPath.native());
    for (int index = 1; index < argumentCount; ++index) {
        commandLine.push_back(L' ');
        commandLine += QuoteArgument(arguments[index]);
    }
    LocalFree(arguments);

    STARTUPINFOW startupInfo{};
    startupInfo.cb = sizeof(startupInfo);
    PROCESS_INFORMATION processInfo{};
    const BOOL started = CreateProcessW(
        applicationPath.c_str(),
        commandLine.data(),
        nullptr,
        nullptr,
        FALSE,
        0,
        nullptr,
        applicationDirectory.c_str(),
        &startupInfo,
        &processInfo);

    if (!started) {
        ShowStartError(GetLastError());
        return 1;
    }

    CloseHandle(processInfo.hThread);
    CloseHandle(processInfo.hProcess);
    return 0;
}
