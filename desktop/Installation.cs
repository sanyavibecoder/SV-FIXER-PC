using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using Ronet.Network;

namespace ronet111;

internal static partial class Installation
{
    private const string ExeName = "SV-FIXER-PC.exe";
    internal const string LegacyExeName = "ronet111.exe";
    internal const string SetupMutexName = @"Local\SV-FIXER-PC-setup";
    private const string StateMutexName = @"Local\SV-FIXER-PC-install-state";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ronet111";

    private sealed class State
    {
        public string Directory { get; set; } = "";
        public string Version { get; set; } = "";
        public bool RemovalPending { get; set; }
        public bool InstallationPending { get; set; }
        // Пока идёт установка — выбранные параметры. После установки — ярлыки, которые ещё нужно создать.
        public bool DesktopShortcut { get; set; }
        public bool StartMenuShortcut { get; set; }
    }

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SV-FIXER-PC");

    // Указатель install.json всегда лежит в %LOCALAPPDATA%\ronet111, чтобы его находил свежескачанный лаунчер.
    private static string StateFile => Path.Combine(App.LegacyDataDirectory, "install.json");
    private static string? StartMenuShortcut => GetShortcutPath(Environment.SpecialFolder.Programs, "SV FIXER PC.lnk");
    private static string? DesktopShortcut => GetShortcutPath(Environment.SpecialFolder.DesktopDirectory, "SV FIXER PC.lnk");

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }

    public static string? InstalledDirectory => ReadState()?.Directory;

    public static string? InstalledExe
    {
        get
        {
            var s = ReadState();
            if (s is null || s.InstallationPending || s.RemovalPending || string.IsNullOrWhiteSpace(s.Directory)) return null;
            try
            {
                foreach (var name in new[] { ExeName, LegacyExeName })
                {
                    var exe = Path.Combine(s.Directory, name);
                    if (File.Exists(exe)) return exe;
                }
                return null;
            }
            catch { return null; }
        }
    }

    private static State? ReadState()
    {
        try
        {
            if (!File.Exists(StateFile)) return null;
            return JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile));
        }
        catch { return null; }
    }

    private static void WriteState(string directory) => WriteState(new State
    {
        Directory = directory,
        Version = CurrentVersion.ToString(),
    });

    private static void WriteState(State state)
    {
        System.IO.Directory.CreateDirectory(App.LegacyDataDirectory);
        var temp = StateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, StateFile, overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    private static State? ChangeState(Func<State?, State?> change)
    {
        using var mutex = new Mutex(false, StateMutexName);
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            var state = change(ReadState());
            if (state is not null) WriteState(state);
            return state;
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>Копирует лаунчер в целевой exe через SV-FIXER-PC.exe.tmp блоками по 1 МБ. progress: 0..1. Бросает IOException, если файл занят запущенной копией.</summary>
    private static async Task<string> CopyLauncherAsync(string directory, IProgress<double>? progress, IProgress<string>? status,
        CancellationToken ct)
    {
        var source = App.PortableLauncher ?? throw new InvalidOperationException("Не portable-режим.");
        System.IO.Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, ExeName);
        if (SamePath(source, target) || (File.Exists(target) && SameLauncherBytes(source, target)))
        {
            progress?.Report(1);
            return target;
        }
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            const int Buffer = 1024 * 1024;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, Buffer, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, Buffer, FileOptions.Asynchronous))
            {
                long total = input.Length, done = 0;
                var buffer = new byte[Buffer];
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, Buffer), ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (total > 0)
                    {
                        progress?.Report((double)done / total);
                        status?.Report($"Копирую файлы: {done / 1048576.0:0.#} из {total / 1048576.0:0.#} МБ");
                    }
                }
            }
            File.Move(temp, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            throw new IOException("Не получилось записать SV-FIXER-PC.exe. Проверь, свободна ли папка установки, или выбери другую.", ex);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        progress?.Report(1);
        return target;
    }

    /// <summary>
    /// Ставит приложение в папку directory: exe, подпапка data (+ маркер ronet111.portable), перенос старых настроек, ярлыки, реестр.
    /// progress: 0..1; status — текущий шаг словами.
    /// </summary>
    public static async Task<IReadOnlyList<string>> InstallAsync(string directory, bool desktopShortcut, bool startMenuShortcut,
        IProgress<double>? progress = null, CancellationToken ct = default, IProgress<string>? status = null)
    {
        SetupShutdown.EnsureNoOrphanedApp();
        directory = Path.GetFullPath(directory);
        var previous = FindPreviousInstallation();
        bool repair = previous?.PendingOptions is not null && SamePath(previous.Directory, directory);
        if (previous?.PendingOptions is not null && previous.Launcher is not null && !repair)
            throw new IOException("Продолжи установку в папке, выбранной в прошлый раз.");
        if (repair) EnsureSafeRemovalDirectory(directory);
        var source = App.PortableLauncher ?? throw new InvalidOperationException("Не portable-режим.");
        var legacy = Path.Combine(directory, LegacyExeName);
        if (ExistingAttributes(legacy) is not null && !SamePath(source, legacy))
            throw new IOException($"Папка уже содержит файл или папку с таким именем. Выбери другую папку:\n{legacy}");
        var target = Path.Combine(directory, ExeName);
        if (ExistingAttributes(target) is { } attributes)
        {
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                (!SamePath(source, target) && (!repair || !SameLauncherBytes(source, target))))
            {
                string message = repair && SamePath(previous?.Launcher, target)
                    ? "Чтобы продолжить прерванную установку, запусти этот файл:"
                    : "Папка уже содержит файл или папку с таким именем. Выбери другую папку:";
                throw new IOException($"{message}\n{target}");
            }
        }
        var state = new State
        {
            Directory = directory,
            Version = CurrentVersion.ToString(),
            InstallationPending = true,
            DesktopShortcut = desktopShortcut,
            StartMenuShortcut = startMenuShortcut,
        };
        WriteState(state);

        status?.Report("Создаю папку");
        var dataDir = Path.Combine(directory, "data");
        System.IO.Directory.CreateDirectory(dataDir);
        progress?.Report(0.02);

        var copy = progress is null ? null : new Progress0To(progress, 0.02, 0.8);
        var exe = await CopyLauncherAsync(directory, copy, status, ct).ConfigureAwait(false);

        // Маркер пишем после копирования exe: пока установка не готова, лаунчер не считается «портативным».
        File.WriteAllText(Path.Combine(directory, App.PortableMarker),
            "Данные SV FIXER PC хранятся в папке data рядом с SV-FIXER-PC.exe." + Environment.NewLine);

        status?.Report("Переношу настройки");
        var migrate = progress is null ? null : new Progress0To(progress, 0.8, 0.92);
        await Task.Run(() => MigrateData(App.LegacyDataDirectory, dataDir, migrate, ct), ct).ConfigureAwait(false);

        status?.Report("Создаю ярлыки");
        progress?.Report(0.94);
        var skippedShortcuts = new List<string>();
        state.StartMenuShortcut = startMenuShortcut && !TryCreateShortcut(StartMenuShortcut, exe);
        state.DesktopShortcut = desktopShortcut && !TryCreateShortcut(DesktopShortcut, exe);
        if (state.StartMenuShortcut) skippedShortcuts.Add("Меню «Пуск»");
        if (state.DesktopShortcut) skippedShortcuts.Add("Рабочий стол");
        if (repair)
        {
            if (!startMenuShortcut) DeleteMatchingShortcut(StartMenuShortcut, [exe]);
            if (!desktopShortcut) DeleteMatchingShortcut(DesktopShortcut, [exe]);
        }
        progress?.Report(0.97);
        status?.Report("Регистрирую в списке программ");
        RegisterUninstall(directory, exe);
        state.InstallationPending = false;
        WriteState(state);
        status?.Report("Подготавливаю движок. Windows может запросить права администратора.");
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        preparation.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await EngineBroker.PrepareEngineCacheAsync(App.BundledEngine, App.EngineLauncher, portableLauncher: true,
                message => Trace.WriteLine(message), preparation.Token).ConfigureAwait(false);
            status?.Report("Готово");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            Trace.WriteLine($"Подготовка движка при установке: {error.Message}");
            status?.Report("Движок подготовится при первом включении обхода.");
        }
        progress?.Report(1);
        return skippedShortcuts;
    }

    /// <summary>Копирует (не перемещает) файлы старого хранилища, кроме install.json. Существующие файлы не перезаписываются.</summary>
    private static void MigrateData(string source, string target, IProgress<double>? progress, CancellationToken ct)
    {
        try
        {
            if (!System.IO.Directory.Exists(source) ||
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)), StringComparison.OrdinalIgnoreCase)) return;
            var files = System.IO.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Where(f => !string.Equals(Path.GetRelativePath(source, f), "install.json", StringComparison.OrdinalIgnoreCase))
                .ToList();
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var dest = Path.Combine(target, Path.GetRelativePath(source, files[i]));
                try
                {
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (!File.Exists(dest)) File.Copy(files[i], dest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                progress?.Report((i + 1.0) / files.Count);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        progress?.Report(1);
    }

    /// <summary>Лаунчер уже лежит в папке с маркером (папку перенесли или указатель потерян): принимаем его как установленную копию.</summary>
    internal static bool AdoptSelf(string launcher)
    {
        try
        {
            var full = Path.GetFullPath(launcher);
            System.IO.Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(full)!, "data"));
            RegisterUninstall(Path.GetDirectoryName(full)!, full);
            WriteState(Path.GetDirectoryName(full)!);
            return true;
        }
        catch { return false; }
    }

    private static bool IsInside(string path, string parent)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(path));
            return rel != "." && !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel);
        }
        catch { return false; }
    }

    private sealed class Progress0To(IProgress<double> inner, double from, double to) : IProgress<double>
    {
        public void Report(double value) => inner.Report(from + (to - from) * Math.Clamp(value, 0, 1));
    }

    public static void Install(string directory, bool desktopShortcut, bool startMenuShortcut) =>
        Task.Run(() => InstallAsync(directory, desktopShortcut, startMenuShortcut)).GetAwaiter().GetResult();

    /// <summary>Обновляет уже установленную копию: заменяет exe, версию в реестре и в install.json. Ярлыки не трогает.</summary>
    public static void Update()
    {
        var directory = InstalledDirectory ?? throw new InvalidOperationException("Установка не найдена.");
        // Только что закрытая копия ещё может держать exe несколько секунд: пробуем повторно.
        string exe;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                exe = Task.Run(() => CopyLauncherAsync(directory, null, null, default)).GetAwaiter().GetResult();
                break;
            }
            catch (IOException) when (attempt < 8) { Thread.Sleep(1000); }
        }
        RegisterUninstall(directory, exe);
        var state = ReadState() ?? new State { Directory = directory };
        state.Version = CurrentVersion.ToString();
        WriteState(state);
        MigrateLegacyName(directory, exe);
    }

    private static string? LegacyStartMenuShortcut => GetShortcutPath(Environment.SpecialFolder.Programs, "ronet111.lnk");
    private static string? LegacyDesktopShortcut => GetShortcutPath(Environment.SpecialFolder.DesktopDirectory, "ronet111.lnk");

    /// <summary>Переносит старую установку на новое имя: ярлыки ronet111.lnk заменяются на SV FIXER PC.lnk, старый exe удаляется.</summary>
    private static void MigrateLegacyName(string directory, string exe)
    {
        try
        {
            string legacy = Path.Combine(directory, LegacyExeName);
            string[] launchers = [legacy, exe];
            foreach (var (oldShortcut, newShortcut) in new[] { (LegacyStartMenuShortcut, StartMenuShortcut), (LegacyDesktopShortcut, DesktopShortcut) })
            {
                if (ShortcutTargets(oldShortcut, launchers) && TryCreateShortcut(newShortcut, exe))
                    DeleteMatchingShortcut(oldShortcut, launchers);
            }
            // Запущенный старый exe удалить нельзя: он останется лежать до следующего запуска.
            if (!string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) TryDelete(legacy);
        }
        catch { }
    }

    /// <summary>Записывает новую версию в install.json и реестр (после самообновления). Без установки ничего не делает.</summary>
    internal static void RecordVersion(Version version)
    {
        try
        {
            var updated = ChangeState(state =>
            {
                if (state is null || string.IsNullOrWhiteSpace(state.Directory)) return null;
                state.Version = new Version(version.Major, version.Minor, Math.Max(version.Build, 0)).ToString();
                return state;
            });
            if (updated is null) return;
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, true);
            key?.SetValue("DisplayVersion", updated.Version);
        }
        catch { }
    }

    /// <summary>Удаляет SV-FIXER-PC.exe.old рядом с установленным exe; ошибки игнорируются.</summary>
    internal static void CleanupOld(string launcher)
    {
        try
        {
            var exe = InstalledExe;
            if (exe is null || !SamePath(exe, launcher)) return;
            var directory = Path.GetDirectoryName(exe)!;
            EnsureSafeRemovalDirectory(directory);
            TryDeleteOwnedLauncher(exe + ".old", directory);
            // После переезда на SV-FIXER-PC.exe старый ronet111.exe мог остаться: при переносе он ещё был запущен.
            if (Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase))
            {
                string legacy = Path.Combine(Path.GetDirectoryName(exe)!, LegacyExeName);
                TryDeleteOwnedLauncher(legacy, directory);
                TryDeleteOwnedLauncher(legacy + ".old", directory);
            }
        }
        catch { }
    }

    public static async Task UninstallAsync()
    {
        var state = ReadState();
        var directory = state?.Directory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            var self = App.PortableLauncher;
            if (self is not null) directory = Path.GetDirectoryName(self);
        }

        bool dataInside = !string.IsNullOrWhiteSpace(directory) && IsInside(App.DataDirectory, directory);
        bool deleteData = Dialog.Ask(
            dataInside ? "Удалить папку SV FIXER PC вместе с данными (настройки, профили, журналы)?"
                       : "Удалить и данные SV FIXER PC (настройки, кэш)?", "Удаление SV FIXER PC");

        if (EngineBroker.MayHaveEngineCache())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await EngineBroker.ClearEngineCacheAsync(App.EngineLauncher, App.PortableLauncher is not null,
                    message => Trace.WriteLine(message), timeout.Token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                Trace.WriteLine($"Очистка кэша движка при удалении: {error.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(directory))
        {
            var launchers = LauncherNames.Select(name => Path.Combine(directory, name)).ToArray();
            foreach (var shortcut in new[] { StartMenuShortcut, DesktopShortcut, LegacyStartMenuShortcut, LegacyDesktopShortcut })
            {
                try { DeleteMatchingShortcut(shortcut, launchers); }
                catch { }
            }
        }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        TryDelete(StateFile);

        var commands = new List<string>();
        if (!string.IsNullOrWhiteSpace(directory))
        {
            var full = Path.GetFullPath(directory);
            if (deleteData && dataInside && File.Exists(Path.Combine(full, App.PortableMarker)) && !IsProtected(full))
                commands.Add($"rmdir /s /q \"{full}\"");
            else
                commands.AddRange(BuildCleanup(full));
        }
        if (deleteData && !dataInside && IsSafeToRemoveTree(App.DataDirectory))
            commands.Add($"rmdir /s /q \"{App.DataDirectory}\"");
        // Указатель install.json лежит в %LOCALAPPDATA%\ronet111; без /s rmdir уберёт эту папку, только если она пуста.
        if (IsSafeToRemoveTree(App.LegacyDataDirectory))
            commands.Add($"rmdir \"{App.LegacyDataDirectory}\"");
        // Распакованная лаунчером программа (%LOCALAPPDATA%\SV-FIXER-PC\runtime) — не данные, удаляем всегда.
        var runtime = Path.Combine(Path.GetDirectoryName(App.CrashLog)!, "runtime");
        if (Directory.Exists(runtime)) commands.Add($"rmdir /s /q \"{runtime}\"");
        // Копия для запуска от администратора; без прав администратора rmdir тихо не сработает.
        var elevatedRuntime = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SV-FIXER-PC");
        if (Directory.Exists(elevatedRuntime)) commands.Add($"rmdir /s /q \"{elevatedRuntime}\" 2>nul");
        if (commands.Count == 0) return;

        // Дважды, с паузой: временная распаковка может ещё держать файлы сразу после выхода.
        var script = "ping -n 4 127.0.0.1 >nul & " + string.Join(" & ", commands)
            + " & ping -n 4 127.0.0.1 >nul & " + string.Join(" & ", commands);
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", "/c " + script)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch { }
    }

    private static IEnumerable<string> BuildCleanup(string directory)
    {
        if (IsProtected(directory) || !System.IO.Directory.Exists(directory)) yield break;
        var allowed = new[] { ExeName, ExeName + ".old", ExeName + ".new", LegacyExeName, LegacyExeName + ".old", LegacyExeName + ".new" };
        bool onlyOurs;
        try
        {
            onlyOurs = System.IO.Directory.EnumerateFileSystemEntries(directory)
                .All(p => File.Exists(p) && allowed.Contains(Path.GetFileName(p), StringComparer.OrdinalIgnoreCase));
        }
        catch { yield break; }

        if (onlyOurs) yield return $"rmdir /s /q \"{directory}\"";
        else
            foreach (var name in allowed)
                yield return $"del /f /q \"{Path.Combine(directory, name)}\"";
    }

    private static bool IsSafeToRemoveTree(string path)
    {
        try { return !IsProtected(Path.GetFullPath(path)); } catch { return false; }
    }

    private static bool IsProtected(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd('\\', '/');
        if (full.Length <= 3) return true; // корень диска
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        };
        return roots.Any(r => !string.IsNullOrEmpty(r)
            && string.Equals(r.TrimEnd('\\', '/'), full, StringComparison.OrdinalIgnoreCase));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string? GetShortcutPath(Environment.SpecialFolder folder, string fileName)
    {
        // Windows возвращает настроенный путь, даже если папка перенаправлена или пока не существует.
        var directory = FullPath(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));
        return directory is null ? null : Path.Combine(directory, fileName);
    }

    internal static bool HasDesktopShortcut(string exe)
    {
        try { return ShortcutTargets(DesktopShortcut, [exe]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    internal static bool ApplyDesktopShortcutChoice(PreviousInstallation installation, bool requested)
    {
        if (installation.Launcher is not { } launcher) return false;
        bool pending = requested && !TryCreateShortcut(DesktopShortcut, launcher);
        RecordDesktopShortcutRequest(installation, pending);
        return !pending;
    }

    private static void RecordDesktopShortcutRequest(PreviousInstallation installation, bool pending)
    {
        if (installation is not { Launcher: { } launcher, RemovalPending: false, PendingOptions: null }) return;
        try
        {
            ChangeState(state =>
            {
                if (state is { InstallationPending: true } or { RemovalPending: true }) return null;
                if (state is not null && SamePath(state.Directory, installation.Directory))
                {
                    if (state.DesktopShortcut == pending) return null;
                    state.DesktopShortcut = pending;
                    return state;
                }

                if (!pending || !File.Exists(launcher)) return null;
                if (FullPath(state?.Directory) is { } savedDirectory &&
                    (!Directory.Exists(Path.GetPathRoot(savedDirectory)) ||
                     LauncherNames.Any(name => ExistingAttributes(Path.Combine(savedDirectory, name)) is not null))) return null;

                return new State
                {
                    Directory = installation.Directory,
                    Version = (GetLauncherVersion(launcher) ?? CurrentVersion).ToString(),
                    DesktopShortcut = true,
                };
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not record desktop shortcut request: {0}", ex.Message);
        }
    }

    internal static void RetryPendingShortcuts(string launcher)
    {
        try
        {
            var state = ReadState();
            if (state is null || (!state.DesktopShortcut && !state.StartMenuShortcut)) return;

            using var mutex = new Mutex(false, SetupMutexName);
            try { if (!mutex.WaitOne(0)) return; }
            catch (AbandonedMutexException) { }
            try
            {
                state = ReadState();
                if (state is not { InstallationPending: false, RemovalPending: false } ||
                    !SamePath(launcher, InstalledExe)) return;

                bool desktopCreated = state.DesktopShortcut && TryCreateShortcut(DesktopShortcut, launcher);
                bool startMenuCreated = state.StartMenuShortcut && TryCreateShortcut(StartMenuShortcut, launcher);
                if (!desktopCreated && !startMenuCreated) return;

                ChangeState(latest =>
                {
                    if (latest is not { InstallationPending: false, RemovalPending: false } ||
                        !SamePath(latest.Directory, state.Directory)) return null;
                    if (desktopCreated) latest.DesktopShortcut = false;
                    if (startMenuCreated) latest.StartMenuShortcut = false;
                    return latest;
                });
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not retry shortcut creation: {0}", ex.Message);
        }
    }

    private const int ShellItemCreated = 0x0002;
    private const uint ShellUnicodePath = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, string path, IntPtr otherItem);

    private static bool TryCreateShortcut(string? lnkPath, string exe)
    {
        if (FullPath(lnkPath) is not { } path) return false;
        var folder = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".lnk");
        object? shell = null, link = null;
        try
        {
            if (ExistingAttributes(path) is not null) return ShortcutTargets(path, [exe]);
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell недоступен.");
            shell = Activator.CreateInstance(type)!;
            System.IO.Directory.CreateDirectory(folder);
            dynamic sh = shell;
            link = sh.CreateShortcut(temp);
            dynamic l = link!;
            l.TargetPath = exe;
            l.WorkingDirectory = Path.GetDirectoryName(exe);
            l.IconLocation = exe + ",0";
            l.Description = "SV FIXER PC";
            l.Save();
            if (!ShortcutTargets(temp, [exe])) return false;
            try { File.Move(temp, path); }
            catch (IOException) when (File.Exists(path)) { return ShortcutTargets(path, [exe]); }
            SHChangeNotify(ShellItemCreated, ShellUnicodePath, path, IntPtr.Zero);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            Trace.TraceWarning("Could not create shortcut {0}: {1}", path, ex.Message);
            return false;
        }
        finally
        {
            if (link is not null) Marshal.FinalReleaseComObject(link);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
            TryDelete(temp);
        }
    }

    private static void RegisterUninstall(string directory, string exe)
    {
        long size = 0;
        try { size = new FileInfo(exe).Length / 1024; } catch { }
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "SV FIXER PC");
        key.SetValue("DisplayVersion", CurrentVersion.ToString());
        key.SetValue("Publisher", "SV FIXER PC");
        key.SetValue("DisplayIcon", exe);
        key.SetValue("InstallLocation", directory);
        key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Min(size, int.MaxValue), RegistryValueKind.DWord);
    }
}
