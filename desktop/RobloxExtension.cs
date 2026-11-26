using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ronet111;

internal sealed record RobloxBrowserProfile(
    string BrowserKey, string BrowserName, string Executable, string ExtensionsPage, string DirectoryName, string Name)
{
    internal string Key => BrowserKey + "/" + DirectoryName;
    public string DisplayName => $"{BrowserName} · {Name}";

    internal void Open(string address)
    {
        var start = new ProcessStartInfo(Executable) { UseShellExecute = false };
        start.ArgumentList.Add("--profile-directory=" + DirectoryName);
        start.ArgumentList.Add(address);
        using var process = Process.Start(start);
    }
}

internal static class RobloxExtension
{
    private const string ResourcePrefix = "RobloxExtension.";
    private static readonly string[] Files = ["manifest.json", "servers.js", "content.js"];
    private static readonly Regex ProfileDirectory = new(@"\A(?:Default|Profile [0-9]+)\z", RegexOptions.CultureInvariant);
    private static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Root = Path.Combine(
        LocalData, "SV-FIXER-PC", "RobloxExtension");
    private static readonly Lazy<string> Version = new(() =>
    {
        using var resource = OpenResource("manifest.json");
        using var manifest = JsonDocument.Parse(resource);
        return System.Version.Parse(manifest.RootElement.GetProperty("version").GetString()!).ToString();
    });

    internal static string Folder => Path.Combine(Root, "v1");
    internal static bool IsPrepared => Files.All(file => File.Exists(Path.Combine(Folder, file)));
    private static string SetupFile => Path.Combine(Root, "setup.txt");

    internal static string GameAddress(long placeId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(placeId);
        return $"https://www.roblox.com/games/{placeId.ToString(CultureInfo.InvariantCulture)}?sv-fixer=best-latency";
    }

    // Load unpacked links to this folder in place. Keep the path stable across app and extension updates.
    internal static void PrepareFolder()
    {
        Directory.CreateDirectory(Folder);
        foreach (string file in Files)
        {
            string path = Path.Combine(Folder, file);
            using var resource = OpenResource(file);
            using var content = new MemoryStream();
            resource.CopyTo(content);
            byte[] expected = content.ToArray();
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected)) continue;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, expected);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
    }

    internal static (string? ProfileKey, bool IsCurrent) ReadSetup()
    {
        try
        {
            var saved = File.ReadLines(SetupFile).Take(2).ToArray();
            if (saved.Length == 2) return (saved[1], saved[0] == Version.Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return default;
    }

    internal static void SaveSetup(RobloxBrowserProfile profile)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllLines(SetupFile, [Version.Value, profile.Key]);
    }

    internal static IReadOnlyList<RobloxBrowserProfile> FindProfiles()
    {
        List<RobloxBrowserProfile> profiles = [];
        AddBrowser("chrome", "Google Chrome", @"Google\Chrome", "chrome://extensions/");
        AddBrowser("msedge", "Microsoft Edge", @"Microsoft\Edge", "edge://extensions/");
        return profiles;

        void AddBrowser(string key, string name, string productFolder, string page)
        {
            if (FindBrowser(key + ".exe", productFolder) is not { } executable) return;
            string data = Path.Combine(LocalData, productFolder, "User Data");
            foreach (var (directory, label) in FindProfileNames(data))
                profiles.Add(new(key, name, executable, page, directory, label));
        }
    }

    private static string? FindBrowser(string file, string productFolder)
    {
        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var registered = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + file);
            if (registered?.GetValue(null) is string exe && Path.IsPathFullyQualified(exe) && File.Exists(exe)) return exe;
        }

        var folders = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.LocalApplicationData };
        foreach (var folder in folders)
        {
            string path = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(path)) continue;
            string exe = Path.Combine(path, productFolder, "Application", file);
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    internal static IReadOnlyList<(string Directory, string Name)> FindProfileNames(string data)
    {
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        string? lastUsed = null;
        try
        {
            foreach (string path in Directory.EnumerateDirectories(data))
            {
                string directory = Path.GetFileName(path);
                if (ProfileDirectory.IsMatch(directory)) names[directory] = directory;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (names.Count == 0) return [("Default", "Основной профиль")];

        try
        {
            // Local State lists UI display names. Read no account fields or browser session files.
            using var input = File.Open(Path.Combine(data, "Local State"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var state = JsonDocument.Parse(input);
            if (GetProperty(state.RootElement, "profile") is { } profile)
            {
                lastUsed = GetString(profile, "last_used");
                if (GetProperty(profile, "info_cache") is { } cache)
                    foreach (string directory in names.Keys.ToArray())
                        if (GetProperty(cache, directory) is { } details &&
                            GetString(details, "name") is { Length: > 0 } name &&
                            !string.Equals(name, directory, StringComparison.Ordinal))
                            names[directory] = $"{name} ({directory})";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }

        return names.OrderByDescending(pair => pair.Key == lastUsed)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    private static JsonElement? GetProperty(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : null;

    private static string? GetString(JsonElement parent, string name) =>
        GetProperty(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static string? DefaultBrowserKey()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
        return (key?.GetValue("ProgId") as string) switch
        {
            "ChromeHTML" => "chrome",
            "MSEdgeHTM" => "msedge",
            _ => null
        };
    }

    private static Stream OpenResource(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourcePrefix + name)
        ?? throw new InvalidOperationException($"Missing bundled Roblox extension file: {name}");
}
