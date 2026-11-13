#define UNICODE
#define _UNICODE
#include <windows.h>
#include <shellapi.h>
#include <sddl.h>
#include <objbase.h>
#include <shlobj.h>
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

struct Payload { const unsigned char* bytes; DWORD length; };

static Payload payload() {
    HMODULE self = GetModuleHandleW(nullptr);
    HRSRC resource = FindResourceW(self, MAKEINTRESOURCEW(101), RT_RCDATA);
    if (!resource) throw std::runtime_error("application payload");
    HGLOBAL data = LoadResource(self, resource);
    void* bytes = data ? LockResource(data) : nullptr;
    DWORD length = SizeofResource(self, resource);
    if (!bytes || !length) throw std::runtime_error("application payload");
    return {static_cast<const unsigned char*>(bytes), length};
}

static void extract(const fs::path& path, DWORD disposition = CREATE_NEW) {
    auto [bytes, length] = payload();
    DWORD written = 0;
    HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, disposition, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("create application");
    BOOL copied = WriteFile(file, bytes, length, &written, nullptr);
    CloseHandle(file);
    if (!copied || written != length) throw std::runtime_error("extract application");
}

static fs::path localData() {
    wchar_t local[MAX_PATH + 1]{};
    DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", local, MAX_PATH);
    if (!length || length >= MAX_PATH) throw std::runtime_error("local application data");
    return fs::path(local) / L"SV-FIXER-PC";
}

// Program Files: only administrators can write there, so an elevated start can safely reuse what it finds.
static fs::path protectedRuntime() {
    PWSTR folder = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_ProgramFiles, 0, nullptr, &folder))) throw std::runtime_error("program files");
    fs::path path(folder);
    CoTaskMemFree(folder);
    return path / L"SV-FIXER-PC" / L"runtime";
}

// The app is unpacked once per version into %LOCALAPPDATA%\SV-FIXER-PC\runtime\<hash>, or, when started
// as administrator, into %ProgramFiles%\SV-FIXER-PC\runtime\<hash>. Before 1.8.5 an elevated start unpacked
// all of it into C:\Windows\Temp every time, which with Windows Defender took longer than the 25 s watchdog.
// Unpacking ~400 files (200 MB) on every start took seconds and, with a file-scanning antivirus,
// could stall so long that no window ever appeared. Later starts reuse the unpacked copy; files an
// antivirus removed from it are unpacked again by the .NET host, and a damaged exe is rewritten here.
static fs::path cachedApplication(fs::path& directory, const fs::path& root) {
    auto [bytes, size] = payload();
    unsigned long long hash = 14695981039346656037ull; // FNV-1a
    for (DWORD i = 0; i < size; ++i) hash = (hash ^ bytes[i]) * 1099511628211ull;
    wchar_t name[17]{};
    swprintf_s(name, L"%016llx", hash);
    directory = root / name;
    fs::create_directories(directory);
    auto executable = directory / L"SV-FIXER-PC-app.exe";
    std::error_code error;
    auto have = fs::file_size(executable, error);
    if (error || have != size) {
        auto partial = directory / (L"app-"s + std::to_wstring(GetCurrentProcessId()) + L".tmp");
        extract(partial, CREATE_ALWAYS);
        if (!MoveFileExW(partial.c_str(), executable.c_str(), MOVEFILE_REPLACE_EXISTING)) {
            DeleteFileW(partial.c_str());
            have = fs::file_size(executable, error);
            if (error || have != size) throw std::runtime_error("cache application");
        }
    }
    // Older versions: a folder still in use cannot be renamed, so only idle ones are removed.
    for (auto& entry : fs::directory_iterator(root, error)) {
        std::error_code ignored;
        if (!entry.is_directory(ignored) || entry.path().filename() == name) continue;
        if (entry.path().extension() == L".old") { fs::remove_all(entry.path(), ignored); continue; }
        auto doomed = entry.path();
        doomed += L".old";
        if (MoveFileExW(entry.path().c_str(), doomed.c_str(), 0)) fs::remove_all(doomed, ignored);
    }
    return executable;
}

static void appendLog(const std::wstring& line) {
    try {
        auto path = localData() / L"crash.log";
        fs::create_directories(path.parent_path());
        HANDLE file = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
            OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return;
        SYSTEMTIME now{};
        GetLocalTime(&now);
        wchar_t stamp[64]{};
        swprintf_s(stamp, L"==== %04u-%02u-%02u %02u:%02u:%02u launcher ", now.wYear, now.wMonth, now.wDay,
            now.wHour, now.wMinute, now.wSecond);
        std::wstring text = stamp + line + L"\r\n";
        int bytes = WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
        std::string utf8(bytes, '\0');
        WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), utf8.data(), bytes, nullptr, nullptr);
        DWORD written = 0;
        WriteFile(file, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
        CloseHandle(file);
    } catch (...) {}
}

static BOOL CALLBACK findVisibleWindow(HWND window, LPARAM found) {
    auto& target = *reinterpret_cast<std::pair<DWORD, bool>*>(found);
    DWORD pid = 0;
    GetWindowThreadProcessId(window, &pid);
    if (pid == target.first && IsWindowVisible(window)) {
        target.second = true;
        return FALSE;
    }
    return TRUE;
}

static bool hasVisibleWindow(DWORD pid) {
    std::pair<DWORD, bool> target{pid, false};
    EnumWindows(findVisibleWindow, reinterpret_cast<LPARAM>(&target));
    return target.second;
}

// Watchdog: the app normally shows a window within seconds. If it has not after 25 s, something
// (usually an antivirus holding its files) is stalling it; say so instead of hanging invisibly.
static void waitForApplication(HANDLE process, DWORD pid, const fs::path& directory) {
    auto started = GetTickCount64();
    bool warned = false;
    while (WaitForSingleObject(process, 500) == WAIT_TIMEOUT) {
        if (hasVisibleWindow(pid)) {
            WaitForSingleObject(process, INFINITE);
            return;
        }
        if (warned || GetTickCount64() - started < 25000) continue;
        warned = true;
        appendLog(L"окно не появилось за 25 с, папка " + directory.native());
        std::wstring text =
            L"SV FIXER PC запускается слишком долго, окно так и не появилось.\n\n"
            L"Чаще всего так бывает, когда антивирус проверяет или блокирует файлы программы. "
            L"Добавь в исключения антивируса эту папку:\n" + directory.native() +
            L"\n\nПодождать ещё? «Нет» закроет программу.";
        if (MessageBoxW(nullptr, text.c_str(), L"SV FIXER PC", MB_ICONWARNING | MB_YESNO | MB_SETFOREGROUND) == IDNO) {
            appendLog(L"запуск отменён пользователем");
            TerminateProcess(process, 1);
            WaitForSingleObject(process, 5000);
            return;
        }
    }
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
        bool elevated = elevation.TokenIsElevated != 0;
        Workspace temp;
        fs::path directory, executable;
        // The broker gets its own throwaway copy: two processes must not share an elevated .NET extraction.
        if (!broker) {
            try { executable = cachedApplication(directory, elevated ? protectedRuntime() : localData() / L"runtime"); }
            catch (...) {
                appendLog(L"кэш недоступен, распаковка во временную папку");
                executable.clear();
            }
        }
        if (executable.empty()) {
            temp.path = createWorkspace(elevated);
            directory = temp.path;
            executable = temp.path / L"SV-FIXER-PC-app.exe";
            extract(executable);
        }
        auto command = quote(executable.native()) + arguments;
        std::wstring environment;
        auto set = [&](std::wstring item) { environment += item; environment += L'\0'; };
        if (broker) {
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
            // .NET host and profiler variables could load foreign code into an elevated process; the rest of
            // the user's environment stays (an elevated window started without it never showed up for some users).
            for (auto entry = parent; *entry; entry += wcslen(entry) + 1) {
                if (_wcsnicmp(entry, L"DOTNET_", 7) && _wcsnicmp(entry, L"COREHOST_", 9) &&
                    _wcsnicmp(entry, L"COR_", 4) && _wcsnicmp(entry, L"CORECLR_", 8) &&
                    _wcsnicmp(entry, L"SVFIXER_PORTABLE_LAUNCHER=", 26)) set(entry);
            }
            FreeEnvironmentStringsW(parent);
            set(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + (directory / L"unpacked").native());
            set(L"SVFIXER_PORTABLE_LAUNCHER="s + launcher);
        }
        environment += L'\0';
        STARTUPINFOW startup{sizeof(STARTUPINFOW)};
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_UNICODE_ENVIRONMENT,
            environment.data(), directory.c_str(), &startup, &process)) throw std::runtime_error("start application");
        CloseHandle(process.hThread);
        if (broker) WaitForSingleObject(process.hProcess, INFINITE);
        else waitForApplication(process.hProcess, process.dwProcessId, directory);
        DWORD code = 1;
        GetExitCodeProcess(process.hProcess, &code);
        CloseHandle(process.hProcess);
        return static_cast<int>(code);
    } catch (...) {
        appendLog(L"не удалось распаковать или запустить приложение, код " + std::to_wstring(GetLastError()));
        if (!broker) MessageBoxW(nullptr,
            L"Не удалось распаковать или запустить SV FIXER PC.\n\nЧаще всего это антивирус: он удаляет или блокирует файлы программы. "
            L"Добавь папку %LOCALAPPDATA%\\SV-FIXER-PC в исключения и запусти ещё раз.", L"SV FIXER PC", MB_ICONERROR);
        return 1;
    }
}
