using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ronet111;

internal sealed class RobloxGame(long placeId, long universeId, string name, string players) : INotifyPropertyChanged
{
    public long PlaceId { get; } = placeId;
    public long UniverseId { get; } = universeId;
    public string Name { get; } = name;
    public string Players { get; } = players;

    private ImageSource? icon;
    public ImageSource? Icon
    {
        get => icon;
        set
        {
            icon = value;
            PropertyChanged?.Invoke(this, new(nameof(Icon)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Поиск игр через публичный API Roblox.</summary>
internal static class RobloxGames
{
    private const int MaxResults = 25;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly Dictionary<string, (JsonDocument Json, DateTime At)> SearchCache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<IReadOnlyList<RobloxGame>> SearchAsync(string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        query = query.Trim();
        if (query.Length is 0 or > 60) return [];
        lock (SearchCache)
        {
            if (SearchCache.TryGetValue(query, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5))
                return Parse(cached.Json.RootElement);
        }
        string url = "https://apis.roblox.com/search-api/omni-search?searchQuery=" + Uri.EscapeDataString(query) +
            "&sessionId=" + Guid.NewGuid() + "&pageType=all";
        var json = await GetJsonAsync(url, token).ConfigureAwait(false);
        lock (SearchCache)
        {
            if (SearchCache.Count > 50) SearchCache.Clear();
            SearchCache[query] = (json, DateTime.UtcNow);
        }
        return Parse(json.RootElement);
    }

    /// <summary>Иконки игр одним запросом; в ответе ссылки на картинки tr.rbxcdn.com.</summary>
    internal static async Task<IReadOnlyDictionary<long, Uri>> IconsAsync(IEnumerable<long> universeIds, CancellationToken token)
    {
        var ids = universeIds.Where(id => id > 0).Distinct().Take(100).ToList();
        Dictionary<long, Uri> icons = [];
        if (ids.Count == 0) return icons;
        string url = "https://thumbnails.roblox.com/v1/games/icons?universeIds=" + string.Join(",", ids) +
            "&returnPolicy=PlaceHolder&size=150x150&format=Png&isCircular=false";
        using var json = await GetJsonAsync(url, token).ConfigureAwait(false);
        if (!TryProperty(json.RootElement, "data", JsonValueKind.Array, out var data)) return icons;
        foreach (var item in data.EnumerateArray())
        {
            if (TryProperty(item, "targetId", JsonValueKind.Number, out var target) && target.TryGetInt64(out long id) &&
                TryProperty(item, "imageUrl", JsonValueKind.String, out var image) &&
                Uri.TryCreate(image.GetString(), UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase))
                icons[id] = uri;
        }
        return icons;
    }

    internal static async Task<ImageSource> LoadIconAsync(Uri uri, CancellationToken token)
    {
        var bytes = await Http.GetByteArrayAsync(uri, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;
        image.DecodePixelWidth = 96;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal static IReadOnlyList<RobloxGame> Parse(JsonElement root)
    {
        List<RobloxGame> games = [];
        if (!TryProperty(root, "searchResults", JsonValueKind.Array, out var groups)) return games;
        foreach (var group in groups.EnumerateArray())
        {
            if (!TryProperty(group, "contents", JsonValueKind.Array, out var contents)) continue;
            foreach (var item in contents.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("contentType", out var type) &&
                    (type.ValueKind != JsonValueKind.String || type.GetString() != "Game")) continue;
                if (!TryProperty(item, "rootPlaceId", JsonValueKind.Number, out var place) ||
                    !place.TryGetInt64(out long placeId) || placeId <= 0) continue;
                if (!TryProperty(item, "name", JsonValueKind.String, out var title) || title.GetString() is not { } text) continue;
                string name = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
                if (name.Length == 0) continue;
                if (name.Length > 80) name = name[..80] + "…";
                long players = TryProperty(item, "playerCount", JsonValueKind.Number, out var count) &&
                    count.TryGetInt64(out long value) ? value : 0;
                long universe = TryProperty(item, "universeId", JsonValueKind.Number, out var id) &&
                    id.TryGetInt64(out long u) ? u : 0;
                games.Add(new(placeId, universe, name, players > 0 ? $"{players:N0} онлайн".Replace(' ', ' ') : "никого онлайн"));
                if (games.Count >= MaxResults) return games;
            }
        }
        return games;
    }

    /// <summary>Подсказки Roblox по началу названия: "murder" -> "murder mystery 2", "murder duels"...</summary>
    internal static async Task<IReadOnlyList<string>> SuggestAsync(string prefix, CancellationToken token)
    {
        prefix = prefix.Trim();
        if (prefix.Length is < 2 or > 60) return [];
        string url = "https://apis.roblox.com/games-autocomplete/v1/get-suggestion/" + Uri.EscapeDataString(prefix);
        using var json = await GetJsonAsync(url, token).ConfigureAwait(false);
        List<string> found = [];
        if (!TryProperty(json.RootElement, "entries", JsonValueKind.Array, out var entries)) return found;
        foreach (var entry in entries.EnumerateArray())
        {
            if (!TryProperty(entry, "searchQuery", JsonValueKind.String, out var query) ||
                query.GetString() is not { Length: > 0 } text) continue;
            text = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (text.Length is > 0 and <= 60 && !found.Contains(text, StringComparer.OrdinalIgnoreCase)) found.Add(text);
            if (found.Count >= 6) break;
        }
        return found;
    }

    private static bool TryProperty(JsonElement element, string name, JsonValueKind kind, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) && value.ValueKind == kind;
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("SV-FIXER-PC");
        using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            // Roblox ограничивает частоту запросов: одна повторная попытка через полторы секунды.
            await Task.Delay(1500, token).ConfigureAwait(false);
            using var again = new HttpRequestMessage(HttpMethod.Get, url);
            again.Headers.UserAgent.ParseAdd("SV-FIXER-PC");
            using var retry = await Http.SendAsync(again, token).ConfigureAwait(false);
            retry.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await retry.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        }
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }
}
