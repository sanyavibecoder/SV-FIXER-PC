using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace ronet111;

internal static class Installation
{
    private const string ExeName = "SV-FIXER-PC.exe";
    internal const string LegacyExeName = "ronet111.exe";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ronet111";

    private sealed class State
    {
        public string Directory { get; set; } = "";
        public string Version { get; set; } = "";
    }

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SV-FIXER-PC");

    // Указатель install.json всегда лежит в %LOCALAPPDATA%\ronet111, чтобы его находил свежескачанный лаунчер.
    private static string StateFile => Path.Combine(App.LegacyDataDirectory, "install.json");
    private static string StartMenuShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "SV FIXER PC.lnk");
    private static string DesktopShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SV FIXER PC.lnk");

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }

    public static Version? InstalledVersion => Version.TryParse(ReadState()?.Version, out var v) ? v : null;

    public static string? InstalledDirectory => ReadState()?.Directory;

    public static string? InstalledExe
    {
        get
        {
            var s = ReadState();
            if (s is null || string.IsNullOrWhiteSpace(s.Directory)) return null;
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

    private static void WriteState(string directory)
    {
        System.IO.Directory.CreateDirectory(App.LegacyDataDirectory);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new State
        {
            Directory = directory,
            Version = CurrentVersion.ToString(),
        }));
    }

    /// <summary>Копирует лаунчер в целевой exe через SV-FIXER-PC.exe.tmp блоками по 1 МБ. progress: 0..1. Бросает IOException, если файл занят запущенной копией.</summary>
    private static async Task<string> CopyLauncherAsync(string directory, IProgress<double>? progress, IProgress<string>? status, CancellationToken ct)
    {
        var source = App.PortableLauncher ?? throw new InvalidOperationException("Не portable-режим.");
        System.IO.Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, ExeName);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(1);
            return target;
        }
        var temp = target + ".tmp";
        try
        {
            const int Buffer = 1024 * 1024;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, Buffer, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, Buffer, FileOptions.Asynchronous))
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
            File.Move(temp, target, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            throw new IOException("Не получилось заменить SV-FIXER-PC.exe: файл занят. Закрой запущенный SV FIXER PC и попробуй ещё раз.", ex);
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
    public static async Task InstallAsync(string directory, bool desktopShortcut, bool startMenuShortcut,
        IProgress<double>? progress = null, CancellationToken ct = default, IProgress<string>? status = null)
    {
        directory = Path.GetFullPath(directory);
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
        if (startMenuShortcut) CreateShortcut(StartMenuShortcut, exe);
        if (desktopShortcut) CreateShortcut(DesktopShortcut, exe);
        progress?.Report(0.97);
        status?.Report("Регистрирую в списке программ");
        RegisterUninstall(directory, exe);
        WriteState(directory);
        status?.Report("Готово");
        progress?.Report(1);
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
        WriteState(directory);
        MigrateLegacyName(directory, exe);
    }

    private static string LegacyStartMenuShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ronet111.lnk");
    private static string LegacyDesktopShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ronet111.lnk");

    /// <summary>Переносит старую установку на новое имя: ярлыки ronet111.lnk заменяются на SV FIXER PC.lnk, старый exe удаляется.</summary>
    private static void MigrateLegacyName(string directory, string exe)
    {
        try
        {
            if (File.Exists(LegacyStartMenuShortcut)) { CreateShortcut(StartMenuShortcut, exe); TryDelete(LegacyStartMenuShortcut); }
            if (File.Exists(LegacyDesktopShortcut)) { CreateShortcut(DesktopShortcut, exe); TryDelete(LegacyDesktopShortcut); }
            // Запущенный старый exe удалить нельзя: он останется лежать, но ярлыки уже ведут на новый файл.
            string legacy = Path.Combine(directory, LegacyExeName);
            if (!string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) TryDelete(legacy);
        }
        catch { }
    }

    /// <summary>Записывает новую версию в install.json и реестр (после самообновления). Без установки ничего не делает.</summary>
    internal static void RecordVersion(Version version)
    {
        try
        {
            var state = ReadState();
            if (state is null || string.IsNullOrWhiteSpace(state.Directory)) return;
            state.Version = new Version(version.Major, version.Minor, Math.Max(version.Build, 0)).ToString();
            System.IO.Directory.CreateDirectory(App.LegacyDataDirectory);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(state));
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, true);
            key?.SetValue("DisplayVersion", state.Version);
        }
        catch { }
    }

    /// <summary>Удаляет SV-FIXER-PC.exe.old рядом с установленным exe; ошибки игнорируются.</summary>
    internal static void CleanupOld()
    {
        try
        {
            var exe = InstalledExe;
            if (exe is null) return;
            TryDelete(exe + ".old");
            // После переезда на SV-FIXER-PC.exe старый ronet111.exe мог остаться: при переносе он ещё был запущен.
            if (Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase))
            {
                string legacy = Path.Combine(Path.GetDirectoryName(exe)!, LegacyExeName);
                TryDelete(legacy);
                TryDelete(legacy + ".old");
            }
        }
        catch { }
    }

    public static void Uninstall()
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

        TryDelete(StartMenuShortcut);
        TryDelete(DesktopShortcut);
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ronet111.lnk"));
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ronet111.lnk"));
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

    private static void CreateShortcut(string lnkPath, string exe)
    {
        object? shell = null, link = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell недоступен.");
            shell = Activator.CreateInstance(type)!;
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
            dynamic sh = shell;
            link = sh.CreateShortcut(lnkPath);
            dynamic l = link!;
            l.TargetPath = exe;
            l.WorkingDirectory = Path.GetDirectoryName(exe);
            l.IconLocation = exe + ",0";
            l.Description = "SV FIXER PC";
            l.Save();
        }
        finally
        {
            if (link is not null) Marshal.FinalReleaseComObject(link);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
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
