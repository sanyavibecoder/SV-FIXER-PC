#define UNICODE
#define _UNICODE
#include <windows.h>
#include <shellapi.h>
#include <sddl.h>
#include <objbase.h>
#include <shlobj.h>
#include <filesystem>
#include <future>
#include <stdexcept>
#include <string>
#include <thread>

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

class FirstLaunchNotice {
    static constexpr int width = 420;
    static constexpr int height = 148;

    bool enabled;
    HWND window = nullptr;
    std::thread thread;

    static HANDLE loadFont(HINSTANCE module, int id) {
        auto resource = FindResourceW(module, MAKEINTRESOURCEW(id), RT_RCDATA);
        if (!resource) return nullptr;
        auto data = LoadResource(module, resource);
        if (!data) return nullptr;
        DWORD count = 0;
        return AddFontMemResourceEx(LockResource(data), SizeofResource(module, resource), nullptr, &count);
    }

    static void drawText(HDC dc, const wchar_t* text, RECT line, const wchar_t* face, int size, COLORREF color) {
        auto font = CreateFontW(-size, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
            OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, face);
        auto previous = SelectObject(dc, font ? font : GetStockObject(DEFAULT_GUI_FONT));
        SetTextColor(dc, color);
        DrawTextW(dc, text, -1, &line, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        SelectObject(dc, previous);
        if (font) DeleteObject(font);
    }

    static void paint(HWND notice) {
        PAINTSTRUCT update{};
        auto dc = BeginPaint(notice, &update);
        auto dpi = static_cast<int>(GetDpiForWindow(notice));
        auto px = [dpi](int value) { return MulDiv(value, dpi, USER_DEFAULT_SCREEN_DPI); };
        RECT client{};
        GetClientRect(notice, &client);
        FillRect(dc, &client, static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH)));

        auto brush = static_cast<HBRUSH>(GetStockObject(DC_BRUSH));
        SetDCBrushColor(dc, RGB(64, 64, 64));
        FrameRect(dc, &client, brush);
        SetDCBrushColor(dc, RGB(44, 44, 44));
        RECT rule{px(26), px(65), client.right - px(26), px(66)};
        FillRect(dc, &rule, brush);

        SetBkMode(dc, TRANSPARENT);
        LONG right = client.right - px(26);
        drawText(dc, L"SV FIXER PC", {px(26), px(20), right, px(51)},
            L"Unbounded Medium", px(21), RGB(255, 255, 255));
        drawText(dc, L"Подготавливаем приложение к запуску", {px(26), px(79), right, px(103)},
            L"Inter", px(15), RGB(255, 255, 255));
        drawText(dc, L"Первый запуск может занять некоторое время.", {px(26), px(103), right, px(125)},
            L"Inter", px(13), RGB(209, 209, 209));
        EndPaint(notice, &update);
    }

    static LRESULT CALLBACK windowProc(HWND notice, UINT message, WPARAM wParam, LPARAM lParam) {
        switch (message) {
        case WM_PAINT:
            paint(notice);
            return 0;
        case WM_DPICHANGED: {
            const auto& bounds = *reinterpret_cast<const RECT*>(lParam);
            SetWindowPos(notice, nullptr, bounds.left, bounds.top, bounds.right - bounds.left,
                bounds.bottom - bounds.top, SWP_NOACTIVATE | SWP_NOZORDER);
            InvalidateRect(notice, nullptr, FALSE);
            return 0;
        }
        case WM_CLOSE:
            return 0;
        case WM_APP:
            DestroyWindow(notice);
            return 0;
        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(notice, message, wParam, lParam);
    }

    static HWND createWindow(HINSTANCE module) {
        constexpr wchar_t className[] = L"SvFixerPcFirstLaunch";
        WNDCLASSW windowClass{};
        windowClass.lpfnWndProc = windowProc;
        windowClass.hInstance = module;
        windowClass.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        windowClass.lpszClassName = className;
        if (!RegisterClassW(&windowClass) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS) return nullptr;

        MONITORINFO monitor{};
        monitor.cbSize = sizeof(monitor);
        if (!GetMonitorInfoW(MonitorFromWindow(GetForegroundWindow(), MONITOR_DEFAULTTOPRIMARY), &monitor)) {
            return nullptr;
        }
        const auto& area = monitor.rcWork;
        auto notice = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, className,
            L"SV FIXER PC — подготовка к запуску", WS_POPUP, area.left, area.top, 1, 1,
            nullptr, nullptr, module, nullptr);
        if (!notice) return nullptr;

        auto dpi = static_cast<int>(GetDpiForWindow(notice));
        int windowWidth = MulDiv(width, dpi, USER_DEFAULT_SCREEN_DPI);
        int windowHeight = MulDiv(height, dpi, USER_DEFAULT_SCREEN_DPI);
        SetWindowPos(notice, HWND_TOP, area.left + (area.right - area.left - windowWidth) / 2,
            area.top + (area.bottom - area.top - windowHeight) / 2, windowWidth, windowHeight, SWP_NOACTIVATE);
        return notice;
    }

public:
    explicit FirstLaunchNotice(bool shouldShow) : enabled(shouldShow) {}
    ~FirstLaunchNotice() { close(); }

    void show() {
        if (!enabled || thread.joinable()) return;
        try {
            std::promise<HWND> ready;
            auto shown = ready.get_future();
            thread = std::thread([ready = std::move(ready)]() mutable {
                SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
                auto module = GetModuleHandleW(nullptr);
                auto brandFont = loadFont(module, 102);
                auto bodyFont = loadFont(module, 103);
                auto notice = createWindow(module);
                if (notice) {
                    ShowWindow(notice, SW_SHOWNOACTIVATE);
                    UpdateWindow(notice);
                }
                ready.set_value(notice);
                if (notice) {
                    MSG message{};
                    while (GetMessageW(&message, nullptr, 0, 0) > 0) {
                        TranslateMessage(&message);
                        DispatchMessageW(&message);
                    }
                }
                if (bodyFont) RemoveFontMemResourceEx(bodyFont);
                if (brandFont) RemoveFontMemResourceEx(brandFont);
            });
            window = shown.get();
        } catch (...) {
            // The notice is optional. Continue startup even if its UI could not start.
        }
    }

    void close() {
        if (!thread.joinable()) return;
        if (window) SendMessageW(window, WM_APP, 0, 0);
        thread.join();
        window = nullptr;
    }
};

static bool hasInstalledMarker(const fs::path& launcher) {
    std::error_code error;
    return fs::is_regular_file(launcher.parent_path() / L"ronet111.portable", error);
}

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
static fs::path cachedApplication(fs::path& directory, const fs::path& root, FirstLaunchNotice& notice) {
    std::error_code error;
    if (!fs::is_directory(root, error)) notice.show();
    auto [bytes, size] = payload();
    unsigned long long hash = 14695981039346656037ull; // FNV-1a
    for (DWORD i = 0; i < size; ++i) hash = (hash ^ bytes[i]) * 1099511628211ull;
    wchar_t name[17]{};
    swprintf_s(name, L"%016llx", hash);
    directory = root / name;
    auto executable = directory / L"SV-FIXER-PC-app.exe";
    auto have = fs::file_size(executable, error);
    if (error || have != size) {
        notice.show();
        fs::create_directories(directory);
        auto partial = directory / (L"app-"s + std::to_wstring(GetCurrentProcessId()) + L".tmp");
        extract(partial, CREATE_ALWAYS);
        if (!MoveFileExW(partial.c_str(), executable.c_str(), MOVEFILE_REPLACE_EXISTING)) {
            DeleteFileW(partial.c_str());
            have = fs::file_size(executable, error);
            if (error || have != size) throw std::runtime_error("cache application");
        }
    }
    if (fs::directory_iterator(directory / L"unpacked", error) == fs::directory_iterator{}) notice.show();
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

struct StartupWatch { HANDLE process; DWORD pid; const std::wstring& text; };

static INT_PTR CALLBACK watchStartupDialog(HWND dialog, UINT message, WPARAM wParam, LPARAM lParam) {
    constexpr UINT_PTR timer = 1;
    switch (message) {
    case WM_INITDIALOG: {
        const auto& child = *reinterpret_cast<const StartupWatch*>(lParam);
        SetWindowLongPtrW(dialog, DWLP_USER, lParam);
        SetDlgItemTextW(dialog, 1001, child.text.c_str());
        SetDlgItemTextW(dialog, IDYES, L"Да");
        SetDlgItemTextW(dialog, IDNO, L"Нет");
        auto icon = LoadIconW(nullptr, IDI_WARNING);
        SendDlgItemMessageW(dialog, 1002, STM_SETICON, reinterpret_cast<WPARAM>(icon), 0);
        if (!SetTimer(dialog, timer, 200, nullptr)) EndDialog(dialog, IDYES);
        return TRUE;
    }
    case WM_TIMER: {
        if (wParam != timer) return FALSE;
        const auto& child = *reinterpret_cast<const StartupWatch*>(GetWindowLongPtrW(dialog, DWLP_USER));
        if (WaitForSingleObject(child.process, 0) == WAIT_OBJECT_0 || hasVisibleWindow(child.pid))
            EndDialog(dialog, IDYES);
        return TRUE;
    }
    case WM_COMMAND:
        if (LOWORD(wParam) == IDYES || LOWORD(wParam) == IDNO) {
            EndDialog(dialog, LOWORD(wParam));
            return TRUE;
        }
        return LOWORD(wParam) == IDCANCEL;
    case WM_CLOSE:
        return TRUE;
    case WM_DESTROY:
        KillTimer(dialog, timer);
        return TRUE;
    }
    return FALSE;
}

static bool cancelDelayedStartup(HANDLE process, DWORD pid, const std::wstring& text) {
    StartupWatch child{process, pid, text};
    return DialogBoxParamW(GetModuleHandleW(nullptr), MAKEINTRESOURCEW(104), nullptr, watchStartupDialog,
        reinterpret_cast<LPARAM>(&child)) == IDNO;
}

// Watchdog: the app normally shows a window within seconds. If it has not after 25 s, something
// (usually an antivirus holding its files) is stalling it; say so instead of hanging invisibly.
static bool exitedBeforeWindow(HANDLE process, DWORD pid, const fs::path& directory, FirstLaunchNotice& notice) {
    auto started = GetTickCount64();
    bool warned = false;
    DWORD state;
    while ((state = WaitForSingleObject(process, 500)) == WAIT_TIMEOUT) {
        if (hasVisibleWindow(pid)) {
            notice.close();
            WaitForSingleObject(process, INFINITE);
            return false;
        }
        if (warned) continue;
        auto elapsed = GetTickCount64() - started;
        if (elapsed < 25000) {
            // A populated .NET cache can still need repairs. Give fast starts time to finish silently.
            if (elapsed >= 1000) notice.show();
            continue;
        }
        warned = true;
        notice.close();
        appendLog(L"окно не появилось за 25 с, папка " + directory.native());
        std::wstring text =
            L"SV FIXER PC запускается слишком долго, окно так и не появилось.\n\n"
            L"Чаще всего так бывает, когда антивирус проверяет или блокирует файлы программы. "
            L"Добавь в исключения антивируса эту папку:\n" + directory.native() +
            L"\n\nПодождать ещё? «Нет» закроет программу.";
        if (cancelDelayedStartup(process, pid, text)) {
            if (WaitForSingleObject(process, 0) == WAIT_OBJECT_0) return true;
            if (!TerminateProcess(process, 1)) return WaitForSingleObject(process, 5000) == WAIT_OBJECT_0;
            appendLog(L"запуск отменён пользователем");
            WaitForSingleObject(process, 5000);
            return false;
        }
    }
    return state == WAIT_OBJECT_0;
}

static void reportStartupFailure(DWORD code, const fs::path& executable) {
    wchar_t hex[11]{};
    swprintf_s(hex, L"0x%08lX", code);
    appendLog(L"приложение завершилось с ошибкой, окно не обнаружено, код "s + hex + L", файл " + executable.native());
    if (code != 0x80131506u) return; // Managed startup errors can already have shown a dialog.

    std::wstring text = L"Не удалось обнаружить окно SV FIXER PC перед завершением процесса. Код ошибки: "s + hex + L"."
        L"\n\nНа некоторых версиях Windows такой сбой связан с неполной поддержкой аппаратной защиты стека (CET). "
        L"Установи все доступные обновления Windows и попробуй снова."
        L"\n\nЕсли ошибка повторится, отправь файл %LOCALAPPDATA%\\SV-FIXER-PC\\crash.log в поддержку.";
    MessageBoxW(nullptr, text.c_str(), L"SV FIXER PC", MB_ICONERROR | MB_SETFOREGROUND);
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

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int show) {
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
        FirstLaunchNotice notice(count == 1 && show != SW_HIDE && !hasInstalledMarker(launcher));
        // The broker gets its own throwaway copy: two processes must not share an elevated .NET extraction.
        if (!broker) {
            try { executable = cachedApplication(directory, elevated ? protectedRuntime() : localData() / L"runtime", notice); }
            catch (...) {
                appendLog(L"кэш недоступен, распаковка во временную папку");
                executable.clear();
            }
        }
        if (executable.empty()) {
            notice.show();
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
        bool earlyExit = false;
        if (broker) WaitForSingleObject(process.hProcess, INFINITE);
        else earlyExit = exitedBeforeWindow(process.hProcess, process.dwProcessId, directory, notice);
        notice.close();
        DWORD code = 1;
        bool haveCode = GetExitCodeProcess(process.hProcess, &code) != FALSE;
        CloseHandle(process.hProcess);
        if (earlyExit && haveCode && code != 0) reportStartupFailure(code, executable);
        return static_cast<int>(code);
    } catch (...) {
        appendLog(L"не удалось распаковать или запустить приложение, код " + std::to_wstring(GetLastError()));
        if (!broker) MessageBoxW(nullptr,
            L"Не удалось распаковать или запустить SV FIXER PC.\n\nЧаще всего это антивирус: он удаляет или блокирует файлы программы. "
            L"Добавь папку %LOCALAPPDATA%\\SV-FIXER-PC в исключения и запусти ещё раз.", L"SV FIXER PC", MB_ICONERROR);
        return 1;
    }
}
