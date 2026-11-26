using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Accessibility;
using Microsoft.Win32.SafeHandles;
using Ronet.Network;

namespace ronet111;

internal static class SetupShutdown
{
    private const uint Synchronize = 0x100000, QueryLimitedInformation = 0x1000, Terminate = 0x0001;
    private const uint WaitTimeout = 258;
    private const uint WmClose = 0x0010, WmCommand = 0x0111, WmGetText = 0x000D;
    private const uint TrayCallback = 0x8001;
    private const int RightButtonUp = 0x0205, IdYes = 6, IdNo = 7;
    private const uint AccessibleClient = unchecked((uint)-4);
    private const uint GuiInMenuMode = 0x4;
    private const string LegacyAppName = "ronet111-app.exe";
    private static readonly Version QuitEventVersion = new(1, 8, 1);

    internal static void Close(IReadOnlyCollection<string> launchers)
    {
        using var current = Process.GetCurrentProcess();
        uint session = (uint)current.SessionId;
        var requested = new HashSet<(uint Id, long Started)>();
        var dismissedDialogs = new HashSet<(uint Id, long Started, nint Window)>();
        var hadMainWindow = new HashSet<(uint Id, long Started)>();
        var trayRequests = new Dictionary<(uint Id, long Started), TimeSpan>();
        var launcherNames = launchers.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clock = Stopwatch.StartNew();

        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            var snapshotTime = DateTime.UtcNow.ToFileTimeUtc();
            var entries = ReadProcesses();
            var candidates = new Dictionary<uint, Candidate>();
            try
            {
                foreach (var entry in entries)
                {
                    if (entry.Id == Environment.ProcessId || (!launcherNames.Contains(entry.Exe) && !IsManagedAppName(entry.Exe) &&
                        !entry.Exe.Equals(Installation.LegacyExeName, StringComparison.OrdinalIgnoreCase))) continue;
                    var candidate = OpenCandidate(entry.Id, session, snapshotTime);
                    if (candidate is not null) candidates.Add(entry.Id, candidate);
                }

                var hosts = candidates.Where(pair => launchers.Any(path => Installation.SamePath(path, pair.Value.Path)) &&
                    IsCurrentUser(pair.Value.Handle)).ToDictionary();
                var windows = ReadWindows(candidates.Keys.ToHashSet());
                var modernMainOwners = windows.Where(window => window.IsWpf && window.Title == "SV FIXER PC" &&
                    GetAppImageVersion(candidates[window.Id].Path) is { } version && version >= QuitEventVersion)
                    .Select(window => window.Id).ToHashSet();
                var children = new Dictionary<uint, List<uint>>();
                var startingChildren = new HashSet<uint>();

                bool waiting = hosts.Count != 0;
                foreach (var entry in entries)
                {
                    if (!IsManagedAppName(entry.Exe) || !candidates.TryGetValue(entry.Id, out var app)) continue;
                    var main = windows.FirstOrDefault(window => window.Id == entry.Id && window.IsMain);
                    bool installedChild = hosts.TryGetValue(entry.Parent, out var host) && app.Started >= host.Started;
                    if (installedChild)
                    {
                        if (!children.TryGetValue(entry.Parent, out var siblings)) children.Add(entry.Parent, siblings = []);
                        siblings.Add(entry.Id);
                    }
                    if (!installedChild && (main is null && !IsRuntimeCacheImage(app.Path) ||
                        !IsOrphan(entry, app, session, snapshotTime))) continue;
                    if (GetAppImageVersion(app.Path) is not { } appVersion || !IsCurrentUser(app.Handle)) continue;

                    waiting = true;
                    var identity = (entry.Id, app.Started);
                    if (main is not null) hadMainWindow.Add(identity);
                    if (requested.Contains(identity)) continue;
                    if (main is not null)
                    {
                        bool closed = main.Title == "ronet111" ? Post(main, WmClose) :
                            (appVersion >= QuitEventVersion && modernMainOwners.Count == 1 && modernMainOwners.Contains(entry.Id) &&
                                SingleInstance.RequestQuit()) || RequestTrayExit(main, windows, trayRequests, identity, clock.Elapsed);
                        if (closed) requested.Add(identity);
                    }
                    else if (IsKnownStartupCrash(app))
                    {
                        StopCrashedProcess(entry.Id, app);
                        requested.Add(identity);
                    }
                    else if (!hadMainWindow.Contains(identity)) startingChildren.Add(entry.Id);
                }

                foreach (var dialog in windows.Where(window => window.Class == "#32770" && window.Title == "SV FIXER PC"))
                {
                    if (!hosts.TryGetValue(dialog.Id, out var host) || dismissedDialogs.Contains((dialog.Id, host.Started, dialog.Handle))) continue;
                    var launched = children.GetValueOrDefault(dialog.Id);
                    uint starting = launched is [var child] && startingChildren.Contains(child) ? child : 0;
                    if (CloseLauncherDialog(dialog, starting, clock.Elapsed))
                        dismissedDialogs.Add((dialog.Id, host.Started, dialog.Handle));
                }
                if (!waiting) return;
            }
            catch (UnauthorizedAccessException error)
            {
                throw new IOException("Windows не разрешила закрыть старую версию SV FIXER PC. Запусти установщик от имени администратора и повтори удаление.", error);
            }
            finally { foreach (var candidate in candidates.Values) candidate.Dispose(); }
            Thread.Sleep(150);
        }

        throw new IOException("Старая версия SV FIXER PC не завершила работу за 30 секунд. Повтори удаление.");
    }

    private static bool RequestTrayExit(AppWindow main, List<AppWindow> windows,
        Dictionary<(uint Id, long Started), TimeSpan> trayRequests, (uint Id, long Started) identity, TimeSpan elapsed)
    {
        // 1.8.0 has no Quit event. Invoke Exit through its own tray menu so it can stop the engine and restore routes/DNS.
        var tray = windows.FirstOrDefault(window => window.Id == main.Id && window.Thread == main.Thread &&
            window.IsWpf && window.Title == "SV FIXER PC tray");
        if (tray is not null)
        {
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            if (GetGUIThreadInfo(tray.Thread, ref info) && (info.Flags & GuiInMenuMode) != 0 && info.MenuOwner == tray.Handle)
            {
                var menu = windows.FirstOrDefault(window => window.Id == tray.Id && window.Thread == tray.Thread && window.Class == "#32768");
                return menu is not null && InvokeExitMenuItem(menu);
            }
        }
        if (trayRequests.TryGetValue(identity, out var last) && elapsed - last < TimeSpan.FromSeconds(1)) return false;
        trayRequests[identity] = elapsed;
        if (tray is null) Post(main, WmClose); // Hiding the main window creates the tray window on first use.
        else
        {
            AllowSetForegroundWindow(tray.Id);
            Post(tray, TrayCallback, 1, RightButtonUp);
        }
        return false;
    }

    private static bool InvokeExitMenuItem(AppWindow menu)
    {
        if (GetWindowThreadProcessId(menu.Handle, out uint id) != menu.Thread || id != menu.Id) return false;
        var interfaceId = typeof(IAccessible).GUID;
        if (AccessibleObjectFromWindow(menu.Handle, AccessibleClient, ref interfaceId, out var accessible) < 0 || accessible is null) return false;
        try
        {
            if (accessible.accChildCount != 2 || accessible.get_accName(2) != "Выход") return false;
            accessible.accDoDefaultAction(2);
            return true;
        }
        catch (COMException) { return false; } // The popup can disappear while the installer is examining it.
        finally { Marshal.ReleaseComObject(accessible); }
    }

    private static bool CloseLauncherDialog(AppWindow dialog, uint startingChild, TimeSpan elapsed)
    {
        nint yes = GetDlgItem(dialog.Handle, IdYes), no = GetDlgItem(dialog.Handle, IdNo);
        if (yes == 0 || no == 0) return Post(dialog, WmClose);
        if (!IsStartupWatchdog(dialog)) return false;
        // Yes releases the native modal loop while an initialized app completes its own cleanup.
        if (startingChild == 0) return Post(dialog, WmCommand, IdYes, yes);
        if (elapsed < TimeSpan.FromSeconds(5)) return false;
        // No is the old launcher's own cancel-startup action. Let a late application or setup window stay open.
        if (ReadWindows([startingChild]).Any(window => window.IsMain || IsWindowVisible(window.Handle)))
            return Post(dialog, WmCommand, IdYes, yes);
        return Post(dialog, WmCommand, IdNo, no);
    }

    private static bool IsStartupWatchdog(AppWindow dialog)
    {
        bool matched = false;
        var type = new StringBuilder(32);
        var text = new StringBuilder(128);
        EnumChildWindows(dialog.Handle, (control, _) =>
        {
            if (GetWindowThreadProcessId(control, out uint id) != dialog.Thread || id != dialog.Id ||
                GetClassNameW(control, type, type.Capacity) == 0 || type.ToString() != "Static") return true;
            if (SendMessageTimeoutW(control, WmGetText, text.Capacity, text, 2, 100, out _) == 0) return true;
            matched = text.ToString().StartsWith("SV FIXER PC запускается слишком долго,", StringComparison.Ordinal);
            return !matched;
        }, 0);
        return matched;
    }

    private static Version? GetAppImageVersion(string image)
    {
        try
        {
            var version = FileVersionInfo.GetVersionInfo(image);
            // The .NET apphost keeps the assembled product metadata even when a portable launcher renames the file.
            return version.ProductName is "SV FIXER PC" or "ronet111" &&
                string.Equals(version.OriginalFilename, "ronet111.dll", StringComparison.OrdinalIgnoreCase)
                ? new Version(version.ProductMajorPart, version.ProductMinorPart, version.ProductBuildPart) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void EnsureNoOrphanedApp() => Close([]);

    private static bool IsOrphan(Entry entry, Candidate app, uint session, long snapshotTime)
    {
        using var parent = OpenCandidate(entry.Parent, session, snapshotTime);
        return parent is null || parent.Started > app.Started;
    }

    private static bool IsManagedAppName(string exe) =>
        exe.Equals(EngineBroker.PortableAppName, StringComparison.OrdinalIgnoreCase) ||
        exe.Equals(LegacyAppName, StringComparison.OrdinalIgnoreCase);

    private static bool IsKnownStartupCrash(Candidate candidate)
    {
        // 1.8.20 could leave its dispatcher alive after this XAML failure, before constructing the engine or listening for Quit.
        // The error dialog can already have been dismissed. The broker uses a separate temporary workspace.
        if (!IsRuntimeCacheImage(candidate.Path) || !IsCurrentUser(candidate.Handle)) return false;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(candidate.Path);
            if (version.ProductName != "SV FIXER PC" || version.ProductMajorPart != 1 ||
                version.ProductMinorPart != 8 || version.ProductBuildPart != 20) return false;

            using var stream = File.Open(App.CrashLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 600 * 1024) return false;
            using var reader = new StreamReader(stream);
            // The launcher can append its watchdog entry after the managed startup crash.
            return reader.ReadToEnd().Split("==== ", StringSplitOptions.RemoveEmptyEntries).Any(crash =>
                crash.Length > 19 && DateTime.TryParseExact(crash.AsSpan(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out DateTime time) &&
                (time.ToUniversalTime() - DateTime.FromFileTimeUtc(candidate.Started)).TotalSeconds is >= -1 and <= 60 &&
                crash.Contains(" dispatcher v1.8.20.0 ", StringComparison.Ordinal) &&
                crash.Contains("broker=False", StringComparison.Ordinal) &&
                crash.Contains("System.Windows.Markup.XamlParseException:", StringComparison.Ordinal) &&
                crash.Contains("System.Windows.Style.Resources", StringComparison.Ordinal) &&
                crash.Contains("System.InvalidCastException:", StringComparison.Ordinal) &&
                crash.Contains("at ronet111.MainWindow.InitializeComponent()", StringComparison.Ordinal) &&
                crash.Contains("at ronet111.MainWindow..ctor()", StringComparison.Ordinal) &&
                crash.Contains("at ronet111.App.OnStartup(", StringComparison.Ordinal));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsRuntimeCacheImage(string image)
    {
        var imageDirectory = Path.GetDirectoryName(image);
        var cacheKey = Path.GetFileName(imageDirectory);
        if (cacheKey is not { Length: 16 } || !cacheKey.All(Uri.IsHexDigit) ||
            !Path.GetFileName(image).Equals(EngineBroker.PortableAppName, StringComparison.OrdinalIgnoreCase)) return false;
        var cache = Path.GetDirectoryName(imageDirectory);
        var userCache = Path.Combine(Path.GetDirectoryName(App.CrashLog)!, "runtime");
        var protectedCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SV-FIXER-PC", "runtime");
        return Installation.SamePath(cache, userCache) || Installation.SamePath(cache, protectedCache);
    }

    private static bool IsCurrentUser(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, 0x0008, out var token)) return false; // TOKEN_QUERY
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
            return owner.User is { } sid && current.User is { } currentSid && sid.Equals(currentSid);
    }

    private static void StopCrashedProcess(uint id, Candidate candidate)
    {
        if (WaitForSingleObject(candidate.Handle, 0) != WaitTimeout) return;
        using var process = OpenProcess(Terminate | QueryLimitedInformation, false, id);
        if (!process.IsInvalid && GetProcessTimes(process, out long started, out _, out _, out _) &&
            started == candidate.Started && TerminateProcess(process, 1)) return;
        if (WaitForSingleObject(candidate.Handle, 0) != WaitTimeout) return;
        throw new IOException("Старая версия остановилась при запуске и не отвечает. Запусти установщик от имени администратора и повтори удаление.");
    }

    private static Candidate? OpenCandidate(uint id, uint session, long snapshotTime)
    {
        if (!ProcessIdToSessionId(id, out uint actualSession) || actualSession != session) return null;
        var handle = OpenProcess(Synchronize | QueryLimitedInformation, false, id);
        if (!handle.IsInvalid && GetProcessTimes(handle, out long started, out long exited, out _, out _) &&
            started <= snapshotTime && exited == 0)
        {
            var path = new StringBuilder(32768);
            uint size = (uint)path.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, path, ref size)) return new(handle, path.ToString(), started);
        }
        handle.Dispose();
        return null;
    }

    private static List<Entry> ReadProcesses()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot.IsInvalid) throw new Win32Exception();
        var process = new NativeEntry { Size = (uint)Marshal.SizeOf<NativeEntry>() };
        var entries = new List<Entry>();
        bool available = Process32FirstW(snapshot, ref process);
        while (available)
        {
            entries.Add(new(process.Id, process.Parent, process.Exe));
            available = Process32NextW(snapshot, ref process);
        }
        if (Marshal.GetLastWin32Error() != 18) throw new Win32Exception(); // ERROR_NO_MORE_FILES
        return entries;
    }

    private static List<AppWindow> ReadWindows(HashSet<uint> appIds)
    {
        var windows = new List<AppWindow>();
        var title = new StringBuilder(128);
        var type = new StringBuilder(256);
        EnumWindows((handle, _) =>
        {
            uint thread = GetWindowThreadProcessId(handle, out uint id);
            if (thread == 0 || !appIds.Contains(id) || GetClassNameW(handle, type, type.Capacity) == 0) return true;
            string name = GetWindowTextW(handle, title, title.Capacity) == 0 ? "" : title.ToString();
            windows.Add(new(handle, id, thread, name, type.ToString()));
            return true;
        }, 0);
        return windows;
    }

    private static bool Post(AppWindow window, uint message, nint wParam = 0, nint lParam = 0)
    {
        if (GetWindowThreadProcessId(window.Handle, out uint id) != window.Thread || id != window.Id) return false;
        if (PostMessageW(window.Handle, message, wParam, lParam)) return true;
        if (Marshal.GetLastWin32Error() == 5) throw new UnauthorizedAccessException();
        return false;
    }

    private sealed record Entry(uint Id, uint Parent, string Exe);
    private sealed record AppWindow(nint Handle, uint Id, uint Thread, string Title, string Class)
    {
        internal bool IsWpf => Class.StartsWith("HwndWrapper[", StringComparison.Ordinal);
        internal bool IsMain => IsWpf && Title is "SV FIXER PC" or "ronet111";
    }
    private sealed record Candidate(SafeProcessHandle Handle, string Path, long Started) : IDisposable
    {
        public void Dispose() => Handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeEntry
    {
        public uint Size, Usage, Id;
        public nint DefaultHeap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
    }

    private delegate bool EnumWindowsCallback(nint window, nint parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref NativeEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32NextW(SafeFileHandle snapshot, ref NativeEntry entry);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint id, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long started, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint window, EnumWindowsCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, StringBuilder title, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder type, int size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint id);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint window, int id);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint id);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam,
        StringBuilder lParam, uint flags, uint timeout, out nint result);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint window, uint id, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);
}
