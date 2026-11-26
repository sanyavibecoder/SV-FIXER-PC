using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace ronet111;

internal sealed record UpdateInfo(Version Version, Uri Download, string Sha256);

// Self-update from the latest GitHub release: the asset SV-FIXER-PC.exe replaces the portable launcher in place.
internal static class Updater
{
    private const string Asset = "SV-FIXER-PC.exe";
    private const long MaxSize = 400L * 1024 * 1024;

    internal static string? Repository { get; } = typeof(Updater).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(item => item.Key == "UpdateRepository")?.Value is { Length: > 0 } value ? value : null;

    internal static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0));

    internal static bool Enabled => Repository is not null && App.PortableLauncher is not null;

    private static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static HttpClient Client()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"SV-FIXER-PC/{Current}");
        return client;
    }

    internal static async Task<UpdateInfo?> CheckAsync(CancellationToken token)
    {
        if (Repository is null) throw new InvalidOperationException("Обновления недоступны для этого приложения.");
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
            !Version.TryParse(tag.GetString()?.TrimStart('v', 'V'), out var parsed))
            throw new InvalidDataException("Сервер не вернул номер версии.");
        var latest = Normalize(parsed);
        if (latest <= Current) return null;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Файл обновления {latest} недоступен.");

        Uri? download = null, checksum = null;
        string? digest = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object ||
                !asset.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                !asset.TryGetProperty("browser_download_url", out var urlValue) || urlValue.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(urlValue.GetString(), UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.IdnHost != "github.com") continue;
            string? name = nameValue.GetString();
            if (name == Asset)
            {
                download = url;
                if (asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { } text &&
                    text.StartsWith("sha256:", StringComparison.Ordinal)) digest = text[7..];
            }
            else if (name == Asset + ".sha256") checksum = url;
        }
        if (download is null) throw new InvalidDataException($"Файл обновления {latest} недоступен.");
        if (!IsSha256(digest) && checksum is not null)
            digest = (await client.GetStringAsync(checksum, timeout.Token))
                .Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        // Without a checksum the download cannot be verified, so the update is not offered.
        if (digest is null || !IsSha256(digest))
            throw new InvalidDataException($"Контрольная сумма обновления {latest} недоступна или некорректна.");
        return new(latest, download, digest.ToLowerInvariant());

        static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }

    // Downloads next to the launcher as SV-FIXER-PC.exe.new and checks SHA-256 before anything is replaced.
    internal static async Task<string> DownloadAsync(UpdateInfo update, string launcher, IProgress<double> progress,
        CancellationToken token)
    {
        string target = launcher + ".new";
        using var client = Client();
        using var response = await client.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        if (total > MaxSize) throw new InvalidDataException("Файл обновления слишком большой.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
            {
                byte[] buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    done += read;
                    if (done > MaxSize) throw new InvalidDataException("Файл обновления слишком большой.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    if (total > 0) progress.Report((double)done / total.Value);
                }
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != update.Sha256)
                throw new InvalidDataException("Контрольная сумма обновления не совпала.");
            return target;
        }
        catch
        {
            TryDelete(target);
            throw;
        }
    }

    // A running exe can be renamed but not overwritten: move it aside, then put the new file in its place.
    internal static void Apply(string launcher, string downloaded)
    {
        string old = launcher + ".old";
        TryDelete(old);
        File.Move(launcher, old);
        try { File.Move(downloaded, launcher); }
        catch
        {
            File.Move(old, launcher);
            throw;
        }
    }

    internal static void Cleanup(string launcher)
    {
        TryDelete(launcher + ".old");
        TryDelete(launcher + ".new");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
