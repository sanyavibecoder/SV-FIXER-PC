using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace ronet111;

internal static partial class Installation
{
    private static readonly string[] LauncherNames = [ExeName, LegacyExeName];
    private static readonly byte[] LegacyLauncherMarker = Encoding.Unicode.GetBytes("RONET_PORTABLE_LAUNCHER=\0");

    internal sealed record InstallOptions(bool DesktopShortcut, bool StartMenuShortcut);

    internal sealed record PreviousInstallation(string Directory, string? Launcher, bool RemovalPending, InstallOptions? PendingOptions = null)
    {
        public bool RequiresRemoval => RemovalPending || (Launcher is not null && PendingOptions is null);
    }

    internal static PreviousInstallation? FindPreviousInstallation()
    {
        var state = ReadState();
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        var registeredDirectory = key?.GetValue("InstallLocation") as string;
        var defaultDirectory = File.Exists(Path.Combine(DefaultDirectory, App.PortableMarker)) ? DefaultDirectory : null;
        PreviousInstallation? savedDirectory = null;
        foreach (var candidate in new[] { state?.Directory, registeredDirectory, defaultDirectory })
        {
            var directory = FullPath(candidate);
            if (directory is null) continue;
            var launcher = LauncherNames.Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
            if (state?.InstallationPending == true && SamePath(directory, state.Directory))
            {
                if (launcher is not null && !IsOwnedLauncher(launcher, directory)) launcher = null;
                return new(directory, launcher, false, new(state.DesktopShortcut, state.StartMenuShortcut));
            }
            bool pending = state?.RemovalPending == true && SamePath(directory, state.Directory);
            if (launcher is not null || pending) return new(directory, launcher, pending);
            if (Directory.Exists(directory)) savedDirectory ??= new(directory, null, false);
        }
        return savedDirectory;
    }

    internal static bool SamePath(string? first, string? second) =>
        FullPath(first) is { } left && string.Equals(left, FullPath(second), StringComparison.OrdinalIgnoreCase);

    private static string? FullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    internal static Version? GetLauncherVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (!IsBrandedLauncher(info)) return null;
        return new Version(info.ProductMajorPart, info.ProductMinorPart, info.ProductBuildPart);
    }

    internal static bool SameLauncherBytes(string source, string target)
    {
        using var first = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var second = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return first.Length == second.Length && SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
    }

    internal static void RemovePreviousInstallation(string directory)
    {
        EnsureSafeRemovalDirectory(directory);

        var previous = FindPreviousInstallation();
        if (previous?.RequiresRemoval == true && !SamePath(previous.Directory, directory))
            throw new IOException("Папка установленной версии изменилась. Открой установщик заново.");

        var launchers = LauncherNames.Select(name => Path.Combine(directory, name)).ToArray();
        var files = new List<string>();
        foreach (var exe in launchers)
        {
            if (ExistingAttributes(exe) is not null)
            {
                if (!IsOwnedLauncher(exe, directory))
                    throw new IOException($"Не удалось подтвердить, что файл принадлежит SV FIXER PC. Проверь файл:\n{exe}");
                files.Add(exe);
            }
            foreach (var suffix in new[] { ".old", ".new", ".tmp" })
                if (IsOwnedLauncher(exe + suffix, directory)) files.Add(exe + suffix);
        }
        if (files.Any(file => SamePath(file, App.PortableLauncher)))
            throw new IOException("Перемести скачанный установщик в другую папку и запусти его оттуда.");

        SetupShutdown.Close(files);

        // Указатель на сохранённые данные остаётся до следующей установки. Прерванное удаление можно повторить.
        var state = ReadState();
        if (state is null || !SamePath(state.Directory, directory)) state = new State { Directory = directory };
        state.RemovalPending = true;
        WriteState(state);

        foreach (var file in files)
        {
            if (!IsOwnedLauncher(file, directory))
                throw new IOException($"Не удалось подтвердить файл для удаления:\n{file}");
            DeleteAndVerify(file);
        }
        if (launchers.Any(exe => ExistingAttributes(exe) is not null))
            throw new IOException("Файлы предыдущей версии остались в папке установки. Повтори удаление.");

        foreach (var shortcut in new[] { StartMenuShortcut, DesktopShortcut, LegacyStartMenuShortcut, LegacyDesktopShortcut })
            DeleteMatchingShortcut(shortcut, launchers);
        using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
        {
            if (SamePath(key?.GetValue("InstallLocation") as string, directory))
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey);
        }

        state.RemovalPending = false;
        WriteState(state);
    }

    private static void EnsureSafeRemovalDirectory(string directory)
    {
        if (FullPath(directory) is not { } full || IsProtected(full))
            throw new IOException("Не удалось безопасно определить папку старой версии.");
        for (var parent = new DirectoryInfo(full); parent is not null; parent = parent.Parent)
        {
            if (ExistingAttributes(parent.FullName) is { } attributes &&
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException($"Не удалось проверить папку старой версии:\n{full}");
        }
    }

    private static FileAttributes? ExistingAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool IsBrandedLauncher(FileVersionInfo info) =>
        info.ProductName == "SV FIXER PC" && info.InternalName == "SV-FIXER-PC" && info.OriginalFilename == ExeName;

    private static bool IsOwnedLauncher(string path, string directory)
    {
        if (ExistingAttributes(path) is not { } attributes ||
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return false;
        if (IsBrandedLauncher(FileVersionInfo.GetVersionInfo(path))) return true;

        // Лаунчеры до 1.8.1 собирались без VERSIONINFO, но содержат имя переменной для передачи пути приложению.
        var marker = new FileInfo(Path.Combine(directory, App.PortableMarker));
        if (!marker.Exists || marker.Length > 512 || (marker.Attributes & FileAttributes.ReparsePoint) != 0 ||
            !File.ReadAllText(marker.FullName).StartsWith("Данные ", StringComparison.Ordinal)) return false;
        using var input = File.OpenRead(path);
        var header = new byte[(int)Math.Min(input.Length, 1024 * 1024)];
        input.ReadExactly(header);
        return header.AsSpan().IndexOf(LegacyLauncherMarker) >= 0;
    }

    private static void TryDeleteOwnedLauncher(string path, string directory)
    {
        if (IsOwnedLauncher(path, directory)) TryDelete(path);
    }

    private static void DeleteAndVerify(string path)
    {
        File.Delete(path);
        if (ExistingAttributes(path) is not null) throw new IOException($"Не удалось удалить файл:\n{path}");
    }

    private static void DeleteMatchingShortcut(string? path, string[] launchers)
    {
        if (path is null) throw new IOException("Не удалось определить папку ярлыков Windows.");
        if (ShortcutTargets(path, launchers, requireReadable: true)) DeleteAndVerify(path);
    }

    private static bool ShortcutTargets(string? path, string[] launchers, bool requireReadable = false)
    {
        if (path is null) return false;
        object? shell = null, link = null;
        try
        {
            if (ExistingAttributes(path) is not { } attributes)
            {
                if (requireReadable && !Directory.Exists(Path.GetPathRoot(path)))
                    throw new IOException($"Папка ярлыка недоступна:\n{path}");
                return false;
            }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return false;
            using var readable = requireReadable ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null;
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell недоступен.");
            shell = Activator.CreateInstance(type)!;
            link = ((dynamic)shell).CreateShortcut(path);
            string target = ((dynamic)link!).TargetPath;
            return launchers.Any(exe => SamePath(exe, target));
        }
        catch (COMException) { return false; }
        finally
        {
            if (link is not null) Marshal.FinalReleaseComObject(link);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
        }
    }
}
