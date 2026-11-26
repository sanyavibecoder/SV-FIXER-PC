using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ronet.Network;

internal static class EnginePackage
{
    private const string RootName = "SV-FIXER-PC-engine-v1";
    private const string PackagePrefix = "package-";
    private const string StagingPrefix = "staging-";
    private const string RetiredPrefix = "retired-";
    private const int SharingViolation = 32;
    private const int AlreadyExists = 183;
    private const uint ListDirectory = 0x1;
    private const uint ReadAttributes = 0x80;
    private const uint ReadControl = 0x20000;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint Overlapped = 0x40000000;
    private const int WriteRights = (int)(FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership) | 0x50000000; // GENERIC_WRITE | GENERIC_ALL
    private const int AddChildren = 0x6;
    private const string DirectorySecurityDescriptor = "O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)";
    private const string FileSecurityDescriptor = "O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)";
    private static readonly SecurityIdentifier administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier trustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private static readonly Dictionary<string, string> hashes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["winws.exe"] = "AFFB4F69D2EA302A7ABCCD5325D81826E140DDAE014F1E070BC4A6C0DD555188",
        ["WinDivert.dll"] = "C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2",
        ["WinDivert64.sys"] = "8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2",
        ["cygwin1.dll"] = "103104A52E5293CE418944725DF19E2BF81AD9269B9A120D71D39028E821499B",
        [BypassProfiles.FakeTls] = "936C2BEE4CFB80AA3C426B2DCBCC834B3FBCD1ADB17172959DC569C73A14275C",
        [BypassProfiles.Quic] = "F4589C57749F956BB30538197A521D7005F8B0A8723B4707E72405E51DDAC50A",
        [BypassProfiles.Tls4pda] = "EEFEAF09DDE8D69B1F176212541F63C68B314A33A335ECED99A8A29F17254DA8",
        [BypassProfiles.DiscordUdp] = "2FE18B3BD20807D36704D0B072092EE49AE84EDCA907A4420AB9A0F0F28FDDCF",
        [BypassProfiles.Stun] = "9CD5469309780CA56C0BD97266524A48C7EE529D02C3179CFECB20B260A59641",
        [BypassProfiles.Sferum] = "E6DD8D724EECC6A7340BF64E2EBEC81C60BC4E078C6F702B4B6BA9BF184180AD"
    };

    private static readonly string packageName = PackagePrefix + ManifestHash(EngineManager.PackageVersion, hashes);

    internal static string ManifestHash(string version, IReadOnlyDictionary<string, string> files) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version + "\n" +
            string.Join('\n', files.OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase)
                .Select(file => file.Key.ToUpperInvariant() + " " + file.Value)))));

    internal static Task<Lease> OpenAsync(string bundled, Action<string> log, CancellationToken token) =>
        OpenAsync(bundled, requirePersistent: false, log, token);

    internal static async Task PrepareAsync(string bundled, Action<string> log, CancellationToken token)
    {
        RequirePrivileges();
        using var prepared = await OpenAsync(bundled, requirePersistent: true, log, token).ConfigureAwait(false);
    }

    private static async Task<Lease> OpenAsync(string bundled, bool requirePersistent, Action<string> log, CancellationToken token)
    {
        try { return await OpenPersistentAsync(bundled, log, token).ConfigureAwait(false); }
        catch (Exception error) when (!requirePersistent && IsFileFailure(error))
        {
            log($"Кэш движка недоступен: {error.Message} Готовлю временный пакет.");
            string parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            using var tree = OpenDirectoryTree(parent, allowAddChildren: true);
            return await StageAsync(bundled, parent, publishAs: null, token).ConfigureAwait(false);
        }
    }

    private static async Task<Lease> OpenPersistentAsync(string bundled, Action<string> log, CancellationToken token)
    {
        string programFiles = ProgramFiles();
        using var tree = OpenDirectoryTree(programFiles, allowAddChildren: false);
        string root = Path.Combine(programFiles, RootName);
        CreatePrivateDirectory(root, allowExisting: true);
        using var directory = OpenDirectory(root, privateDirectory: true);
        using var cacheLock = await OpenCacheLockAsync(root, token).ConfigureAwait(false);
        string current = Path.Combine(root, packageName);
        Lease? package = null;
        try { package = await OpenPackageAsync(current, temporary: false, token).ConfigureAwait(false); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { }
        catch (Exception error) when (IsFileFailure(error))
        {
            log($"Пересоздаю повреждённый пакет движка: {error.Message}");
            TryRemovePackage(MoveAside(root, current));
        }

        if (package is not null) log("Движок: использую подготовленный пакет.");
        else
        {
            package = await StageAsync(bundled, root, current, token).ConfigureAwait(false);
            log("Движок: пакет подготовлен и сохранён.");
        }
        try
        {
            foreach (string other in CacheDirectories(root).Where(path => !path.Equals(current, StringComparison.OrdinalIgnoreCase)))
            {
                if (token.IsCancellationRequested) break;
                try { RemoveCachedDirectory(root, other); }
                catch (Exception error) when (IsFileFailure(error)) { }
            }
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    internal static bool MayHavePersistentCache()
    {
        try { return Directory.EnumerateDirectories(ProgramFiles(), RootName).Any(); }
        catch (Exception error) when (IsFileFailure(error)) { return false; }
    }

    internal static async Task ClearAsync(Action<string> log, CancellationToken token)
    {
        RequirePrivileges();
        string programFiles = ProgramFiles();
        using var tree = OpenDirectoryTree(programFiles, allowAddChildren: false);
        string root = Path.Combine(programFiles, RootName);
        SafeFileHandle directory;
        try { directory = OpenDirectory(root, privateDirectory: true); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return; }
        using (directory)
        using (await OpenCacheLockAsync(root, token).ConfigureAwait(false))
        {
            foreach (string path in CacheDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                try { RemoveCachedDirectory(root, path); }
                catch (Exception error) when (IsFileFailure(error) &&
                    (error is Win32Exception native ? native.NativeErrorCode : error.HResult & 0xFFFF) is SharingViolation or 5)
                {
                    throw new IOException("Пакет движка занят или недоступен. Выключи обход и повтори очистку.", error);
                }
            }
        }
        log("Кэш движка очищен.");
    }

    private static IEnumerable<string> CacheDirectories(string root) =>
        Directory.GetFileSystemEntries(root).Where(path => IsCacheDirectoryName(Path.GetFileName(path)));

    internal static bool IsCacheDirectoryName(string name) =>
        (name.StartsWith(PackagePrefix, StringComparison.Ordinal) && name.Length == PackagePrefix.Length + 64 &&
            name.AsSpan(PackagePrefix.Length).IndexOfAnyExcept("0123456789ABCDEF") < 0) ||
        IsWorkDirectoryName(name, StagingPrefix) || IsWorkDirectoryName(name, RetiredPrefix);

    private static bool IsWorkDirectoryName(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(name[prefix.Length..], "N", out _);

    private static async Task<Lease> StageAsync(string bundled, string parent, string? publishAs, CancellationToken token)
    {
        string prefix = publishAs is null ? "SV-FIXER-PC-engine-" : StagingPrefix;
        string staged = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
        CreatePrivateDirectory(staged, allowExisting: false);
        string directory = staged;
        try
        {
            using (OpenDirectory(staged, privateDirectory: true))
                await CopyVerifiedAsync(bundled, staged, token).ConfigureAwait(false);
            if (publishAs is not null)
            {
                Directory.Move(staged, publishAs);
                directory = publishAs;
            }
            return await OpenPackageAsync(directory, temporary: publishAs is null, token).ConfigureAwait(false);
        }
        catch
        {
            TryRemovePackage(directory);
            throw;
        }
    }

    private static async Task CopyVerifiedAsync(string bundled, string staged, CancellationToken token)
    {
        var files = new List<FileStream>();
        try
        {
            foreach (var (name, expected) in hashes)
            {
                var input = new FileStream(Path.Combine(bundled, name), FileMode.Open, FileAccess.Read, FileShare.Read,
                    8192, FileOptions.Asynchronous);
                files.Add(input);
                await VerifyFileAsync(input, name, expected, token).ConfigureAwait(false);
            }
            foreach (FileStream input in files)
            {
                string path = Path.Combine(staged, Path.GetFileName(input.Name));
                var security = new FileSecurity();
                security.SetSecurityDescriptorSddlForm(FileSecurityDescriptor);
                await using var target = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.WriteData,
                    FileShare.None, 8192, FileOptions.Asynchronous, security);
                input.Position = 0;
                await input.CopyToAsync(target, token).ConfigureAwait(false);
            }
        }
        finally { DisposeFiles(files); }
    }

    internal static async Task VerifyBundledAsync(string bundled, CancellationToken token)
    {
        foreach (var (name, expected) in hashes)
        {
            await using var file = new FileStream(Path.Combine(bundled, name), FileMode.Open, FileAccess.Read,
                FileShare.Read, 8192, FileOptions.Asynchronous);
            await VerifyFileAsync(file, name, expected, token).ConfigureAwait(false);
        }
    }

    internal static void RemoveLegacyStoragePackage(string directory)
    {
        foreach (string file in hashes.Keys) File.Delete(Path.Combine(directory, file));
        Directory.Delete(directory);
    }

    private static async Task<Lease> OpenPackageAsync(string directory, bool temporary, CancellationToken token)
    {
        var handle = OpenDirectory(directory, privateDirectory: true);
        var files = new List<FileStream>();
        try
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any(path => !hashes.ContainsKey(Path.GetFileName(path))))
                throw new IOException("В пакете движка есть неизвестные файлы.");
            foreach (var (name, expected) in hashes)
            {
                SafeFileHandle file;
                try
                {
                    file = Open(Path.Combine(directory, name), GenericRead | ReadControl, FileShare.Read,
                        FileMode.Open, OpenReparsePoint | Overlapped);
                }
                catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
                {
                    throw new IOException($"В пакете движка отсутствует {name}.", error);
                }
                try
                {
                    VerifyObject(file, directory: false, privateObject: true, allowAddChildren: false);
                    var stream = new FileStream(file, FileAccess.Read, 8192, isAsync: true);
                    files.Add(stream);
                    await VerifyFileAsync(stream, name, expected, token).ConfigureAwait(false);
                }
                catch
                {
                    file.Dispose();
                    throw;
                }
            }
            return new(directory, handle, files, temporary);
        }
        catch
        {
            DisposeFiles(files);
            handle.Dispose();
            throw;
        }
    }

    private static async Task VerifyFileAsync(FileStream file, string name, string expected, CancellationToken token)
    {
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (actual != expected) throw new IOException($"SHA-256 не совпадает для {name}.");
    }

    private static void RemoveCachedDirectory(string root, string path) =>
        RemovePackage(Path.GetFileName(path).StartsWith(RetiredPrefix, StringComparison.Ordinal) ? path : MoveAside(root, path));

    private static string MoveAside(string root, string path)
    {
        // A running process holds the directory without delete sharing, so a failed rename leaves it intact.
        using (OpenDirectory(path, privateDirectory: true)) { }
        string retired = Path.Combine(root, RetiredPrefix + Guid.NewGuid().ToString("N"));
        Directory.Move(path, retired);
        return retired;
    }

    private static void RemovePackage(string directory)
    {
        using (OpenDirectory(directory, privateDirectory: true))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                // Never descend into an unexpected entry, including directory reparse points.
                if (File.GetAttributes(path).HasFlag(FileAttributes.Directory)) Directory.Delete(path);
                else File.Delete(path);
            }
        }
        Directory.Delete(directory);
    }

    private static void TryRemovePackage(string directory)
    {
        try { RemovePackage(directory); }
        catch (Exception error) when (IsFileFailure(error)) { }
    }

    private static async Task<SafeFileHandle> OpenCacheLockAsync(string root, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string path = Path.Combine(root, "cache.lock");
                using var security = new NativeSecurity(directory: false);
                SafeFileHandle handle = Open(path, GenericRead | GenericWrite | ReadControl, FileShare.None,
                    FileMode.OpenOrCreate, OpenReparsePoint, security.Attributes);
                try
                {
                    VerifyObject(handle, directory: false, privateObject: true, allowAddChildren: false);
                    return handle;
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
            catch (Win32Exception error) when (error.NativeErrorCode == SharingViolation)
            {
                await Task.Delay(35, token).ConfigureAwait(false);
            }
        }
    }

    private static DirectoryTree OpenDirectoryTree(string path, bool allowAddChildren)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string? root = Path.GetPathRoot(path);
        if (root is null || root.Length != 3 || root[1] != ':')
            throw new IOException("Для кэша движка нужен локальный системный диск.");
        var tree = new DirectoryTree();
        try
        {
            string current = root;
            tree.Handles.Add(OpenDirectory(current, privateDirectory: false, allowAddChildren: current != path || allowAddChildren));
            foreach (string component in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, component);
                tree.Handles.Add(OpenDirectory(current, privateDirectory: false, allowAddChildren: current != path || allowAddChildren));
            }
            return tree;
        }
        catch
        {
            tree.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenDirectory(string path, bool privateDirectory, bool allowAddChildren = false)
    {
        var directory = Open(path, ListDirectory | ReadAttributes | ReadControl, FileShare.ReadWrite, FileMode.Open,
            OpenReparsePoint | BackupSemantics);
        try
        {
            VerifyObject(directory, directory: true, privateDirectory, allowAddChildren);
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private static void VerifyObject(SafeFileHandle handle, bool directory, bool privateObject, bool allowAddChildren)
    {
        FileAttributes attributes = File.GetAttributes(handle);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("Кэш движка содержит ссылку или объект неожиданного типа.");
        uint error = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out IntPtr descriptor);
        if (error != 0) throw new Win32Exception((int)error);
        try
        {
            byte[] binary = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, binary, 0, binary.Length);
            var security = new RawSecurityDescriptor(binary, 0);
            if (!HasTrustedAccess(security, privateObject, allowAddChildren))
                throw new IOException("У кэша движка или родительской папки небезопасные права доступа.");
        }
        finally { LocalFree(descriptor); }
    }

    internal static bool HasTrustedAccess(RawSecurityDescriptor security, bool privateObject, bool allowAddChildren)
    {
        if (!Trusted(security.Owner, privateObject) || security.DiscretionaryAcl is not { } acl ||
            (privateObject && !security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected)))
            return false;
        int forbidden = allowAddChildren ? WriteRights & ~AddChildren : WriteRights;
        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce rule || rule.IsCallback) return false;
            if (rule.AceQualifier == AceQualifier.AccessDenied) continue;
            if (rule.AceQualifier != AceQualifier.AccessAllowed) return false;
            if (!Trusted(rule.SecurityIdentifier, privateObject) &&
                (privateObject || (!rule.AceFlags.HasFlag(AceFlags.InheritOnly) && (rule.AccessMask & forbidden) != 0)))
                return false;
        }
        return true;
    }

    private static bool Trusted(SecurityIdentifier? sid, bool privateObject) =>
        sid == administrators || sid == system || (!privateObject && sid == trustedInstaller);

    private static void CreatePrivateDirectory(string path, bool allowExisting)
    {
        using var security = new NativeSecurity(directory: true);
        if (CreateDirectoryW(path, security.Attributes)) return;
        int error = Marshal.GetLastWin32Error();
        if (!allowExisting || error != AlreadyExists) throw new Win32Exception(error);
    }

    private static SafeFileHandle Open(string path, uint access, FileShare share, FileMode mode, uint flags,
        IntPtr security = default)
    {
        var handle = CreateFileW(path, access, share, security, mode, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    private static string ProgramFiles()
    {
        Guid id = new("905e63b6-c1bf-494e-b29c-65b732d3d21a"); // FOLDERID_ProgramFiles
        int error = SHGetKnownFolderPath(in id, 0, IntPtr.Zero, out IntPtr path);
        if (error != 0) throw new IOException("Не удалось определить системную папку Program Files.", error);
        try { return Marshal.PtrToStringUni(path)!; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    private static void RequirePrivileges()
    {
        if (!Environment.IsPrivilegedProcess)
            throw new InvalidOperationException("Для изменения кэша движка нужны права администратора.");
    }

    private static bool IsFileFailure(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception;

    private static void DisposeFiles(List<FileStream> files)
    {
        foreach (FileStream file in files) file.Dispose();
    }

    internal sealed class Lease(string directory, SafeFileHandle handle, List<FileStream> files, bool temporary) : IDisposable
    {
        public string Directory { get; } = directory;

        public void Dispose()
        {
            DisposeFiles(files);
            handle.Dispose();
            if (temporary) TryRemovePackage(Directory);
        }
    }

    private sealed class DirectoryTree : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];

        public void Dispose()
        {
            foreach (SafeFileHandle handle in Handles) handle.Dispose();
        }
    }

    private sealed class NativeSecurity : IDisposable
    {
        private readonly GCHandle descriptor;
        internal IntPtr Attributes { get; }

        internal NativeSecurity(bool directory)
        {
            string sddl = directory ? DirectorySecurityDescriptor : FileSecurityDescriptor;
            var security = new RawSecurityDescriptor(sddl);
            byte[] binary = new byte[security.BinaryLength];
            security.GetBinaryForm(binary, 0);
            descriptor = GCHandle.Alloc(binary, GCHandleType.Pinned);
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor.AddrOfPinnedObject()
            };
            Attributes = Marshal.AllocHGlobal(attributes.Length);
            Marshal.StructureToPtr(attributes, Attributes, fDeleteOld: false);
        }

        public void Dispose()
        {
            Marshal.FreeHGlobal(Attributes);
            descriptor.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint securityInfo, out IntPtr owner,
        out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);
}
