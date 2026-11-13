#define UNICODE
#define _UNICODE
#include <windows.h>
#include <shellapi.h>
#include <sddl.h>
#include <objbase.h>
#include <filesystem>
#include <stdexcept>
#include <string>

namespace fs = std::filesystem;
using namespace std::string_literals;

struct Workspace {
    fs::path path;
    ~Workspace() {
        if (!path.empty()) {
            std::error_code ignored;
            fs::remove_all(path, ignored);
        }
    }
};

static fs::path createWorkspace(bool privileged) {
    wchar_t root[MAX_PATH + 1]{};
    DWORD length = privileged ? GetSystemWindowsDirectoryW(root, MAX_PATH) : GetTempPathW(MAX_PATH, root);
    if (!length || length >= MAX_PATH) throw std::runtime_error("temporary directory");
    GUID id{};
    wchar_t name[40]{};
    if (FAILED(CoCreateGuid(&id)) || !StringFromGUID2(id, name, ARRAYSIZE(name)))
        throw std::runtime_error("temporary name");
    fs::path base(root);
    if (privileged) base /= L"Temp";
    auto path = base / (L"SV-FIXER-PC-"s + name);
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    SECURITY_ATTRIBUTES security{sizeof(SECURITY_ATTRIBUTES), nullptr, FALSE};
    if (privileged) {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)", SDDL_REVISION_1, &descriptor, nullptr))
            throw std::runtime_error("temporary permissions");
        security.lpSecurityDescriptor = descriptor;
    }
    BOOL created = CreateDirectoryW(path.c_str(), privileged ? &security : nullptr);
    if (descriptor) LocalFree(descriptor);
    if (!created) throw std::runtime_error("create temporary directory");
    return path;
}

static void extract(const fs::path& path) {
    HMODULE self = GetModuleHandleW(nullptr);
    HRSRC resource = FindResourceW(self, MAKEINTRESOURCEW(101), RT_RCDATA);
    if (!resource) throw std::runtime_error("application payload");
    HGLOBAL data = LoadResource(self, resource);
    void* bytes = data ? LockResource(data) : nullptr;
    DWORD length = SizeofResource(self, resource), written = 0;
    if (!bytes || !length) throw std::runtime_error("application payload");
    HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("create application");
    BOOL copied = WriteFile(file, bytes, length, &written, nullptr);
    CloseHandle(file);
    if (!copied || written != length) throw std::runtime_error("extract application");
}

static std::wstring quote(const std::wstring& text) {
    std::wstring result = L"\"";
    size_t slashes = 0;
    for (wchar_t c : text) {
        if (c == L'\\') { ++slashes; continue; }
        result.append(c == L'"' ? slashes * 2 + 1 : slashes, L'\\');
        slashes = 0;
        result += c;
    }
    result.append(slashes * 2, L'\\');
    return result + L'"';
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int count = 0;
    auto args = CommandLineToArgvW(GetCommandLineW(), &count);
    if (!args) return 1;
    bool broker = count > 1 && std::wstring(args[1]) == L"--engine-broker";
    std::wstring arguments;
    for (int i = 1; i < count; ++i) arguments += L" " + quote(args[i]);
    LocalFree(args);
    try {
        wchar_t launcher[32768]{};
        DWORD length = GetModuleFileNameW(nullptr, launcher, ARRAYSIZE(launcher));
        if (!length || length >= ARRAYSIZE(launcher)) throw std::runtime_error("launcher path");
        // Use the protected cache for a broker or an explicitly elevated main window.
        HANDLE token = nullptr;
        TOKEN_ELEVATION elevation{};
        DWORD returned = 0;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            throw std::runtime_error("process token");
        BOOL queried = GetTokenInformation(token, TokenElevation, &elevation, sizeof(elevation), &returned);
        CloseHandle(token);
        if (!queried) throw std::runtime_error("process elevation");
        Workspace temp{createWorkspace(elevation.TokenIsElevated != 0)};
        auto executable = temp.path / L"SV-FIXER-PC-app.exe";
        extract(executable);
        auto command = quote(executable.native()) + arguments;
        std::wstring environment;
        auto set = [&](std::wstring item) { environment += item; environment += L'\0'; };
        if (elevation.TokenIsElevated) {
            wchar_t windows[MAX_PATH + 1]{};
            if (!GetSystemWindowsDirectoryW(windows, MAX_PATH)) throw std::runtime_error("Windows path");
            set(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + temp.path.native());
            set(L"PATH="s + windows + L"\\System32");
            set(L"SVFIXER_PORTABLE_LAUNCHER="s + launcher);
            set(L"SystemRoot="s + windows);
            set(L"TEMP=" + temp.path.native());
            set(L"TMP=" + temp.path.native());
        } else {
            LPWCH parent = GetEnvironmentStringsW();
            if (!parent) throw std::runtime_error("process environment");
            for (auto entry = parent; *entry; entry += wcslen(entry) + 1) {
                if (_wcsnicmp(entry, L"DOTNET_BUNDLE_EXTRACT_BASE_DIR=", 31) &&
                    _wcsnicmp(entry, L"SVFIXER_PORTABLE_LAUNCHER=", 26)) set(entry);
            }
            FreeEnvironmentStringsW(parent);
            set(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + temp.path.native());
            set(L"SVFIXER_PORTABLE_LAUNCHER="s + launcher);
        }
        environment += L'\0';
        STARTUPINFOW startup{sizeof(STARTUPINFOW)};
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_UNICODE_ENVIRONMENT,
            environment.data(), temp.path.c_str(), &startup, &process)) throw std::runtime_error("start application");
        CloseHandle(process.hThread);
        WaitForSingleObject(process.hProcess, INFINITE);
        DWORD code = 1;
        GetExitCodeProcess(process.hProcess, &code);
        CloseHandle(process.hProcess);
        return static_cast<int>(code);
    } catch (...) {
        if (!broker) MessageBoxW(nullptr, L"Не удалось распаковать или запустить SV FIXER PC.", L"SV FIXER PC", MB_ICONERROR);
        return 1;
    }
}
