using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace ronet111;

internal sealed record RobloxGame(long PlaceId, string Name, string Players);

/// <summary>Поиск любой игры Roblox через публичный поиск сайта и запуск через roblox://.</summary>
internal static class RobloxGames
{
    private const int MaxResults = 25;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    internal static async Task<IReadOnlyList<RobloxGame>> SearchAsync(string query, CancellationToken token)
    {
        query = query.Trim();
        if (query.Length is 0 or > 60) return [];
        string url = "https://apis.roblox.com/search-api/omni-search?searchQuery=" + Uri.EscapeDataString(query) +
            "&sessionId=" + Guid.NewGuid() + "&pageType=all";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("SV-FIXER-PC");
        using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        return Parse(json.RootElement);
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
                games.Add(new(placeId, name, players > 0 ? $"{players:N0} онлайн".Replace(' ', ' ') : "никого онлайн"));
                if (games.Count >= MaxResults) return games;
            }
        }
        return games;
    }

    /// <summary>Открывает Roblox Player на нужной игре. В ссылку попадает только число.</summary>
    internal static void Launch(long placeId)
    {
        if (placeId <= 0) throw new ArgumentOutOfRangeException(nameof(placeId));
        Process.Start(new ProcessStartInfo("roblox://experiences/start?placeId=" +
            placeId.ToString(System.Globalization.CultureInfo.InvariantCulture)) { UseShellExecute = true });
    }
}
