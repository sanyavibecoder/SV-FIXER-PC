using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media;

namespace ronet111;

internal sealed class RobloxGame(long placeId, long universeId, string name, string players) : INotifyPropertyChanged
{
    public long PlaceId { get; } = placeId;
    public long UniverseId { get; } = universeId;
    public string Name { get; } = name;
    public string Players { get; } = players;

    // "117 729 онлайн · пинг ~80 мс": пинг дописывается, когда придёт список серверов.
    public string Details => ping is { } value ? $"{Players} · пинг ~{value} мс" : Players;

    private int? ping;
    public int? Ping
    {
        get => ping;
        set
        {
            ping = value;
            PropertyChanged?.Invoke(this, new(nameof(Ping)));
            PropertyChanged?.Invoke(this, new(nameof(Details)));
        }
    }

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

/// <summary>Поиск любой игры Roblox через публичный поиск сайта и запуск через roblox://.</summary>
internal static class RobloxGames
{
    private const int MaxResults = 25;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly Dictionary<string, (JsonDocument Json, DateTime At)> SearchCache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<IReadOnlyList<RobloxGame>> SearchAsync(string query, CancellationToken token)
    {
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
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return icons;
        foreach (var item in data.EnumerateArray())
        {
            if (item.TryGetProperty("targetId", out var target) && target.TryGetInt64(out long id) &&
                item.TryGetProperty("imageUrl", out var image) && Uri.TryCreate(image.GetString(), UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase))
                icons[id] = uri;
        }
        return icons;
    }

    internal static IReadOnlyList<RobloxGame> Parse(JsonElement root)
    {
        List<RobloxGame> games = [];
        if (!root.TryGetProperty("searchResults", out var groups) || groups.ValueKind != JsonValueKind.Array) return games;
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in contents.EnumerateArray())
            {
                if (item.TryGetProperty("contentType", out var type) && type.GetString() != "Game") continue;
                if (!item.TryGetProperty("rootPlaceId", out var place) || !place.TryGetInt64(out long placeId) || placeId <= 0) continue;
                string name = item.TryGetProperty("name", out var title) ? title.GetString() ?? "" : "";
                name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
                if (name.Length == 0) continue;
                if (name.Length > 80) name = name[..80] + "…";
                long players = item.TryGetProperty("playerCount", out var count) && count.TryGetInt64(out long value) ? value : 0;
                long universe = item.TryGetProperty("universeId", out var root2) && root2.TryGetInt64(out long u) ? u : 0;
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
        if (!json.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) return found;
        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("searchQuery", out var query) || query.GetString() is not { Length: > 0 } text) continue;
            text = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (text.Length is > 0 and <= 60 && !found.Contains(text, StringComparer.OrdinalIgnoreCase)) found.Add(text);
            if (found.Count >= 6) break;
        }
        return found;
    }

    private static readonly Dictionary<long, (int? Ping, DateTime At)> PingCache = [];

    /// <summary>
    /// Типичный пинг на серверах игры: медиана пинга, который сообщают её публичные серверы.
    /// Roblox раскрывает адрес сервера только при входе в игру, поэтому замерить свой пинг заранее нельзя.
    /// Список серверов Roblox ограничивает по частоте, поэтому ответ запоминается на 5 минут.
    /// </summary>
    internal static async Task<int?> TypicalPingAsync(long placeId, CancellationToken token)
    {
        lock (PingCache)
        {
            if (PingCache.TryGetValue(placeId, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5))
                return cached.Ping;
        }
        string url = "https://games.roblox.com/v1/games/" + placeId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            "/servers/Public?sortOrder=Desc&limit=100";
        using var json = await GetJsonAsync(url, token).ConfigureAwait(false);
        List<int> pings = [];
        if (json.RootElement.TryGetProperty("data", out var servers) && servers.ValueKind == JsonValueKind.Array)
            foreach (var server in servers.EnumerateArray())
                if (server.TryGetProperty("ping", out var value) && value.TryGetInt32(out int ping) && ping is > 0 and < 2000)
                    pings.Add(ping);
        int? result = pings.Count == 0 ? null : pings.Order().ElementAt(pings.Count / 2);
        lock (PingCache) PingCache[placeId] = (result, DateTime.UtcNow);
        return result;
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

    /// <summary>Открывает Roblox Player на нужной игре. В ссылку попадает только число.</summary>
    internal static void Launch(long placeId)
    {
        if (placeId <= 0) throw new ArgumentOutOfRangeException(nameof(placeId));
        Process.Start(new ProcessStartInfo("roblox://experiences/start?placeId=" +
            placeId.ToString(System.Globalization.CultureInfo.InvariantCulture)) { UseShellExecute = true });
    }
}
