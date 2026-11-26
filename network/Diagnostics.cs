using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ronet.Network;

public sealed record ProbeResult(string Scenario, string Route, ProbeStage Stage, Failure Failure,
    TimeSpan Elapsed, DateTimeOffset MeasuredAt, string Reason)
{
    public bool Passed => Stage == ProbeStage.Complete;
    public bool Unmeasured => Stage == ProbeStage.Transfer && Failure == Failure.None;
}

public sealed class Diagnostics(Routing routing)
{
    public const string YouTubeSite = "YouTube · сайт";
    public const string YouTubeMedia = "YouTube · медиаданные";
    public const string YouTubeQuic = "YouTube · HTTP/3";
    public const string RobloxApi = "Roblox · API";
    public const string RobloxSite = "Roblox · сайт";
    public const string RobloxAssets = "Roblox · ресурсы";
    public const string DiscordGateway = "Discord · Gateway API";
    public const string TelegramWeb = "Telegram · сайт";
    private const string YouTubeWatchPage = "YouTube · страница видео";
    private const string FreshMediaUrl = "Откройте F12 → Сеть в браузере, обновите страницу и скопируйте URL свежего запроса videoplayback с типом video/ или параметром mime=video.";
    private const int MediaBytes = 32 * 1024;
    // The markers checked below sit in the page head, so the rest of a large page is not downloaded.
    private const int MaxPage = 768 * 1024;

    public Task<ProbeResult[]> RunAsync(bool compareHapp, Uri? watch, CancellationToken token)
        => RunAsync(routing.Snapshot, compareHapp, watch, token);

    internal async Task<ProbeResult[]> RunAsync(NetworkSnapshot network, bool compareHapp, Uri? watch, CancellationToken token)
    {
        var direct = RunOnAsync(network.Direct, "Прямой", watch, token);
        var happ = compareHapp ? RunOnAsync(network.Happ, "Happ", watch, token) :
            Task.FromResult(Array.Empty<ProbeResult>());
        await Task.WhenAll(direct, happ).ConfigureAwait(false);
        return direct.Result.Concat(happ.Result).ToArray();
    }

    public Task<ProbeResult[]> RunOnAsync(Adapter? adapter, string label, Uri? watch, CancellationToken token) =>
        RunOnAsync(adapter, label, watch, token, MediaBytes);

    internal async Task<ProbeResult[]> RunOnAsync(Adapter? adapter, string label, Uri? watch,
        CancellationToken token, int mediaBytes)
    {
        if (adapter is null || (adapter.IPv4 is null && adapter.IPv6 is null))
            return [new("Сетевой интерфейс", label, ProbeStage.Adapter, Failure.NoNetwork, TimeSpan.Zero,
                DateTimeOffset.UtcNow, "Нет активного адаптера с подходящим адресом и маршрутом.")];
        string route = $"{label} · {adapter.Name}";
        var checks = await RunChecksAsync(adapter, route, null, watch, token, mediaBytes).ConfigureAwait(false);
        return [new("Сетевой интерфейс", route, ProbeStage.Complete, Failure.None,
            TimeSpan.Zero, DateTimeOffset.UtcNow,
            $"IP {string.Join(", ", adapter.Addresses)} · шлюзы {string.Join(", ", adapter.Gateways.DefaultIfEmpty("туннель"))}"), ..checks];
    }

    public Task<ProbeResult[]> RunThroughProxyAsync(int port, Uri? watch, CancellationToken token) =>
        RunChecksAsync(null, $"Прокси · 127.0.0.1:{port}", new WebProxy(IPAddress.Loopback.ToString(), port), watch, token);

    public Task<ProbeResult[]> RunSystemAsync(BypassTargets targets, Uri? watch, CancellationToken token,
        bool detailed = false, string[]? exceptions = null) =>
        RunChecksAsync(null, "Маршрут Windows", null, watch, token, 512 * 1024, targets, detailed, exceptions);

    private async Task<ProbeResult[]> RunChecksAsync(Adapter? adapter, string route, IWebProxy? proxy, Uri? watch,
        CancellationToken token, int mediaBytes = MediaBytes, BypassTargets? targets = null, bool detailed = false,
        string[]? exceptions = null)
    {
        var controls = Task.WhenAll(
            CheckAsync("Контроль · Cloudflare", "https://www.cloudflare.com/cdn-cgi/trace", 4096,
                (_, body) => body.Span.IndexOf("colo="u8) >= 0),
            CheckAsync("Контроль · Google", "https://www.gstatic.com/generate_204", 0,
                (response, _) => response.StatusCode == HttpStatusCode.NoContent));
        List<Task<ProbeResult[]>> selected = [];
        if (targets is null || targets.Value.HasFlag(BypassTargets.YouTube)) selected.Add(YouTubeAsync());
        if (targets is null || targets.Value.HasFlag(BypassTargets.Roblox)) selected.Add(RobloxAsync());
        if (targets is null || targets.Value.HasFlag(BypassTargets.Discord)) selected.Add(DiscordAsync());
        if (targets?.HasFlag(BypassTargets.Sites) == true) selected.Add(TelegramAsync());
        var services = Task.WhenAll(selected);
        await Task.WhenAll(controls, services).ConfigureAwait(false);
        return controls.Result.Concat(services.Result.SelectMany(result => result))
            .Where(result => proxy is null || !result.Unmeasured ||
                result.Scenario is YouTubeMedia or RobloxAssets).ToArray();

        Task<ProbeResult> CheckAsync(string scenario, string url, int limit,
            Func<HttpResponseMessage, ReadOnlyMemory<byte>, bool> verify) =>
            CheckEndpointAsync(scenario, new Uri(url), limit, verify);

        Task<ProbeResult> CheckEndpointAsync(string scenario, Uri url, int limit,
            Func<HttpResponseMessage, ReadOnlyMemory<byte>, bool> verify, bool range = false, bool http3 = false,
            SslProtocols tls = SslProtocols.None)
        {
            if (!scenario.StartsWith("Контроль · ", StringComparison.Ordinal) &&
                exceptions?.Any(domain => Routing.Domain(url.IdnHost, domain)) == true)
                return Task.FromResult(Unchecked(scenario, route, "Домен исключён из обработки."));
            return ProbeAsync(adapter, route, scenario, url, limit, verify, token, range, proxy, http3, tls);
        }

        Task<ProbeResult[]> CheckTlsAsync(string service, string url, int limit,
            Func<HttpResponseMessage, ReadOnlyMemory<byte>, bool> verify)
        {
            if (!detailed) return Task.FromResult(Array.Empty<ProbeResult>());
            var endpoint = new Uri(url);
            var tls12 = CheckEndpointAsync($"{service} · TLS 1.2", endpoint, limit, verify, tls: SslProtocols.Tls12);
            var tls13 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)
                ? CheckEndpointAsync($"{service} · TLS 1.3", endpoint, limit, verify, tls: SslProtocols.Tls13)
                : Task.FromResult(Unchecked($"{service} · TLS 1.3", route, "Версия Windows не поддерживает проверку TLS 1.3."));
            return Task.WhenAll(tls12, tls13);
        }

        async Task<ProbeResult[]> TelegramAsync() =>
            [await CheckAsync(TelegramWeb, "https://t.me/telegram", MaxPage, (response, body) =>
                response.Content.Headers.ContentType?.MediaType == "text/html" &&
                body.Span.IndexOf("tgme_"u8) >= 0).ConfigureAwait(false)];

        async Task<ProbeResult[]> YouTubeAsync()
        {
            var tlsChecks = CheckTlsAsync("YouTube", "https://www.youtube.com/", MaxPage, IsYouTubePage);
            var siteCheck = CheckAsync(YouTubeSite, "https://www.youtube.com/", MaxPage, IsYouTubePage);
            var quicCheck = targets is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20145) &&
                System.Net.Quic.QuicConnection.IsSupported
                ? CheckEndpointAsync(YouTubeQuic, new Uri("https://www.youtube.com/"), MaxPage,
                    IsYouTubePage, http3: true)
                : Task.FromResult(Unchecked(YouTubeQuic, route, "HTTP/3 доступен для отдельной проверки на совместимой системе."));
            ProbeResult media;
            var video = watch is null ? null : NormalizeVideoUrl(watch);
            if (video is null)
                media = Unchecked(YouTubeMedia, route, "Укажите ссылку на видео или свежий URL запроса видеопотока.");
            else if (IsMediaUrl(video))
                media = await CheckMediaAsync(video).ConfigureAwait(false);
            else
            {
                Uri[] mediaUrls = [];
                var page = await CheckEndpointAsync(YouTubeWatchPage, video, MaxPage,
                    (_, body) => (mediaUrls = SelectYouTubeVideoUrls(body, mediaBytes > MediaBytes ? 2 : 1)).Length > 0)
                    .ConfigureAwait(false);
                media = page.Passed
                    ? await CheckMediaUrlsAsync(mediaUrls).ConfigureAwait(false)
                    : Unchecked(YouTubeMedia, route, page.Unmeasured ? page.Reason :
                        (page.Failure == Failure.Content ? "Со страницы не удалось получить прямой URL видеопотока." :
                            "Не удалось получить страницу видео. " + page.Reason) + " " + FreshMediaUrl);
            }
            return [await siteCheck.ConfigureAwait(false), ..await tlsChecks.ConfigureAwait(false), await quicCheck.ConfigureAwait(false), media, Unchecked("YouTube · устойчивое воспроизведение", route,
                "Откройте видео в браузере, воспроизведите 2 минуты и проверьте перемотку.")];

            static bool IsYouTubePage(HttpResponseMessage response, ReadOnlyMemory<byte> body) =>
                response.Content.Headers.ContentType?.MediaType == "text/html" &&
                (body.Span.IndexOf("ytcfg.set"u8) >= 0 || body.Span.IndexOf("ytInitialData"u8) >= 0);

            async Task<ProbeResult> CheckMediaUrlsAsync(Uri[] urls)
            {
                var samples = await Task.WhenAll(urls.Select(CheckMediaAsync)).ConfigureAwait(false);
                return AggregateYouTubeVideoSamples(samples, mediaBytes);
            }

            async Task<ProbeResult> CheckMediaAsync(Uri uri)
            {
                string? type = MediaUrlType(uri);
                if (IsAudioType(type))
                    return Unchecked(YouTubeMedia, route, "Этот запрос относится к аудиопотоку. " + FreshMediaUrl);
                if (long.TryParse(QueryValue(uri, "expire"), out long expiry) && expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    return Unchecked(YouTubeMedia, route, "Срок действия URL медиазапроса истёк. " + FreshMediaUrl);

                var sample = await CheckEndpointAsync(YouTubeMedia, uri, mediaBytes,
                    (_, body) => body.Length >= mediaBytes, range: true).ConfigureAwait(false);
                // With no video hint, only a response with video headers identifies a failed video transfer.
                if (!IsVideoType(type) && !sample.Passed && !sample.Unmeasured && sample.Stage != ProbeStage.Transfer)
                    return Unchecked(YouTubeMedia, route, "Тип потока не подтверждён. " + sample.Reason + " " + FreshMediaUrl);
                return sample;
            }
        }

        async Task<ProbeResult[]> RobloxAsync()
        {
            var site = await CheckAsync(RobloxSite, "https://www.roblox.com/", MaxPage, (response, body) =>
                response.Content.Headers.ContentType?.MediaType == "text/html" &&
                Text(body).Contains("<title>Roblox", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
            Uri? image = null;
            var api = await CheckAsync(RobloxApi,
                "https://thumbnails.roblox.com/v1/places/gameicons?placeIds=920587237&size=150x150&format=Png&isCircular=false",
                65536, (_, body) =>
                {
                    using var json = JsonDocument.Parse(body);
                    if (!json.RootElement.TryGetProperty("data", out var items) ||
                        items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) return false;
                    var item = items[0];
                    if (item.TryGetProperty("imageUrl", out var url) && url.ValueKind == JsonValueKind.String &&
                        Uri.TryCreate(url.GetString(), UriKind.Absolute, out var parsed) && SafeHttps(parsed, "rbxcdn.com"))
                        image = parsed;
                    return item.TryGetProperty("targetId", out var id) && id.TryGetInt64(out long value) && value == 920587237;
                }).ConfigureAwait(false);
            var assets = image is null ? Unchecked(RobloxAssets, route, "API не вернул URL готового ресурса.") :
                await CheckEndpointAsync(RobloxAssets, image, 128 * 1024,
                    (_, body) => body.Span.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]))
                    .ConfigureAwait(false);
            return [site, api, assets, Unchecked("Roblox · игровой клиент", route,
                "Войдите в игру через Roblox Player и проверьте соединение с сервером.")];
        }

        async Task<ProbeResult[]> DiscordAsync()
        {
            const string gatewayUrl = "https://discord.com/api/v10/gateway";
            var tlsChecks = CheckTlsAsync("Discord", gatewayUrl, 16384, VerifyGateway);
            var gateway = await CheckAsync(DiscordGateway, gatewayUrl, 16384, VerifyGateway).ConfigureAwait(false);
            return [gateway, ..await tlsChecks.ConfigureAwait(false),
                Unchecked("Discord · авторизация и соединение приложения", route, "Войдите в Discord Desktop и откройте список каналов."),
                Unchecked("Discord · голос", route, "Подключитесь к голосовому каналу и проверьте звук в обе стороны.")];

            static bool VerifyGateway(HttpResponseMessage _, ReadOnlyMemory<byte> body)
            {
                using var json = JsonDocument.Parse(body);
                return json.RootElement.TryGetProperty("url", out var value) && value.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url) &&
                    url.Scheme == "wss" && url.IdnHost == "gateway.discord.gg";
            }
        }
    }

    public static bool IsVideoUrl(Uri uri) => NormalizeVideoUrl(uri) is not null;

    internal static Uri? NormalizeVideoUrl(Uri uri)
    {
        if (IsMediaUrl(uri)) return uri;
        string? id = null;
        if (SafeHttps(uri, "youtu.be")) id = uri.AbsolutePath.TrimStart('/');
        else if (SafeHttps(uri, "youtube.com"))
        {
            if (uri.AbsolutePath == "/watch") id = QueryValue(uri, "v");
            else if (uri.AbsolutePath.Split('/') is ["", "shorts" or "live", var pathId]) id = pathId;
        }
        return id is { Length: 11 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? new Uri($"https://www.youtube.com/watch?v={id}") : null;
    }

    private static string? QueryValue(Uri uri, string name) => uri.Query.TrimStart('?').Split('&')
        .FirstOrDefault(parameter => parameter.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    private static string? MediaUrlType(Uri uri) => QueryValue(uri, "mime") is { } value ? Uri.UnescapeDataString(value) : null;
    private static bool IsAudioType(string? type) => type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;
    private static bool IsVideoType(string? type) => type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsMediaUrl(Uri uri) => SafeHttps(uri, "googlevideo.com") && uri.AbsolutePath == "/videoplayback";

    internal static string? YouTubeMediaUnavailable(HttpResponseMessage response, int limit)
    {
        if (!response.IsSuccessStatusCode)
            return $"HTTP {(int)response.StatusCode} · CDN не предоставил медиапоток. " + FreshMediaUrl;

        var headers = response.Content.Headers;
        string? type = headers.ContentType?.MediaType;
        if (IsAudioType(type)) return "CDN вернул аудиопоток. " + FreshMediaUrl;
        if (!IsVideoType(type)) return "CDN не подтвердил тип видеопотока. " + FreshMediaUrl;
        if (headers.ContentLength is long length && length < limit ||
            headers.ContentRange is { From: long from, To: long to } && to - from < limit - 1)
            return $"Медиазапрос вернул слишком короткий диапазон для проверки ({limit} байт). " + FreshMediaUrl;
        return null;
    }

    private static async Task<IPAddress[]> ResolveSystemAsync(string host, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, budget.Token).ConfigureAwait(false);
            if (addresses.Length != 0) return addresses;
            throw new RouteException(ProbeStage.Dns, Failure.Dns, $"Системный DNS не вернул адрес {host}.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RouteException(ProbeStage.Dns, Failure.Timeout, $"Истекло время разрешения имени {host} (системный DNS).");
        }
        catch (SocketException error)
        {
            token.ThrowIfCancellationRequested();
            throw new RouteException(ProbeStage.Dns, error.SocketErrorCode == SocketError.TimedOut ? Failure.Timeout : Failure.Dns,
                $"Системный DNS не вернул адрес {host} ({error.SocketErrorCode}). В отчёте поддержки сравните ответы системного DNS, локального DoH и внешних DoH-серверов.", error);
        }
    }

    public static ProbeResult Unchecked(string scenario, string route, string reason) =>
        new(scenario, route, ProbeStage.Transfer, Failure.None, TimeSpan.Zero, DateTimeOffset.UtcNow, reason);

    private async Task<ProbeResult> ProbeAsync(Adapter? adapter, string route, string scenario, Uri url,
        int limit, Func<HttpResponseMessage, ReadOnlyMemory<byte>, bool> verify, CancellationToken stop, bool range = false,
        IWebProxy? proxy = null, bool http3 = false, SslProtocols tls = SslProtocols.None)
    {
        var timer = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(TimeSpan.FromSeconds(16));
        ProbeStage stage = http3 ? ProbeStage.Quic : proxy is null ? ProbeStage.Tcp : ProbeStage.Proxy;
        string? destination = null;
        SslPolicyErrors certificate = SslPolicyErrors.None;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = tls,
                RemoteCertificateValidationCallback = (_, _, _, errors) =>
                {
                    certificate = errors;
                    return errors == SslPolicyErrors.None;
                }
            },
            PlaintextStreamFilter = (context, _) =>
            {
                stage = ProbeStage.Http;
                return ValueTask.FromResult(context.PlaintextStream);
            }
        };
        if (adapter is not null)
            handler.ConnectCallback = async (context, token) =>
            {
                Socket socket = await routing.ConnectOnAsync(adapter, context.DnsEndPoint.Host,
                    context.DnsEndPoint.Port, token).ConfigureAwait(false);
                return Connected(socket);
            };
        else if (proxy is null && !http3)
            handler.ConnectCallback = async (context, token) =>
            {
                stage = ProbeStage.Dns;
                string host = context.DnsEndPoint.Host;
                var addresses = await ResolveSystemAsync(host, token).ConfigureAwait(false);
                stage = ProbeStage.Tcp;
                var socket = await TcpConnectionRace.ConnectAsync(host, context.DnsEndPoint.Port, addresses,
                    TcpConnectionRace.ConnectSystemAsync, token).ConfigureAwait(false);
                return Connected(socket, addresses[0]);
            };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (http3)
        {
            request.Version = HttpVersion.Version30;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0 Safari/537.36");
        if (range)
        {
            request.Version = HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            request.Headers.Range = new(0, limit - 1);
        }
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);
            string status = $"HTTP {(int)response.StatusCode}";
            if (range && YouTubeMediaUnavailable(response, limit) is { } unavailable)
                return Result(ProbeStage.Transfer, Failure.None, unavailable);
            if (!response.IsSuccessStatusCode)
                return Result(ProbeStage.Http, Failure.Http, scenario == YouTubeWatchPage ? status : status + " " + response.ReasonPhrase);

            stage = range ? ProbeStage.Transfer : ProbeStage.Content;
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            // Pages are read up to 768 KB; a pooled buffer keeps those off the large object heap.
            byte[] body = ArrayPool<byte>.Shared.Rent(limit);
            try
            {
                int bytes = await stream.ReadAtLeastAsync(body.AsMemory(0, limit), limit, false, budget.Token).ConfigureAwait(false);
                if (!verify(response, body.AsMemory(0, bytes)))
                    return Result(stage, Failure.Content, $"{status} · ожидаемое содержимое не подтверждено ({bytes} байт).");
                return Result(ProbeStage.Complete, Failure.None, $"{status} · {bytes} байт" + (range ? " видео по TCP" : ""));
            }
            finally { ArrayPool<byte>.Shared.Return(body); }
        }
        catch (Exception) when (stop.IsCancellationRequested) { throw new OperationCanceledException(stop); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return Result(stage, Failure.Timeout, "Истёк общий лимит проверки. Причина сбоя не определена.");
        }
        catch (HttpRequestException error) when (error.InnerException is RouteException)
        {
            var cause = (RouteException)error.InnerException!;
            return Result(cause.Stage, cause.Failure, cause.Message);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            return Result(ProbeStage.Dns, Failure.Dns, error.GetBaseException().Message);
        }
        catch (HttpRequestException error) when (certificate != SslPolicyErrors.None)
        {
            return Result(ProbeStage.Tls, Failure.Certificate, $"{certificate} · {error.GetBaseException().Message}");
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return Result(ProbeStage.Tls, Failure.Tls, error.GetBaseException().Message);
        }
        catch (HttpRequestException error) when (proxy is not null && error.HttpRequestError == HttpRequestError.ProxyTunnelError)
        {
            return Result(ProbeStage.Proxy, Failure.Refused, "Локальный прокси не установил CONNECT. Подробности маршрута в журнале.");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException && stage == ProbeStage.Content)
        {
            return Result(stage, Failure.Content, "Ответ не соответствует ожидаемому формату.");
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            return Result(stage, Failure.Unknown, error.GetBaseException().Message);
        }

        ProbeResult Result(ProbeStage at, Failure failure, string reason)
        {
            if ((range || scenario == YouTubeWatchPage) && url.Query.Length > 1)
                reason = reason.Replace(url.AbsoluteUri, url.IdnHost, StringComparison.Ordinal)
                    .Replace(url.Query[1..], "[скрыто]", StringComparison.Ordinal);
            return new(scenario, route, at, failure, timer.Elapsed, DateTimeOffset.UtcNow,
                destination is null ? reason : $"{reason} · {destination}");
        }

        NetworkStream Connected(Socket socket, IPAddress? preferred = null)
        {
            if (socket.RemoteEndPoint is IPEndPoint remote)
            {
                string family = remote.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6";
                string fallback = preferred is not null && !preferred.Equals(remote.Address) ? " · резервный адрес" : "";
                destination = $"{url.IdnHost} · {family} {remote}{fallback}";
            }
            stage = ProbeStage.Tls;
            return new NetworkStream(socket, ownsSocket: true);
        }
    }

    private static string Text(ReadOnlyMemory<byte> body) => Encoding.UTF8.GetString(body.Span);

    internal static Uri[] SelectYouTubeVideoUrls(ReadOnlyMemory<byte> body, int limit)
    {
        var sources = FindMediaUrls(body).Distinct().Select(uri => (Uri: uri, Type: MediaUrlType(uri))).ToArray();
        var videos = sources.Where(source => IsVideoType(source.Type)).Take(limit).Select(source => source.Uri).ToArray();
        return videos.Length > 0 ? videos : sources.Where(source => !IsAudioType(source.Type))
            .Take(limit).Select(source => source.Uri).ToArray();
    }

    internal static ProbeResult AggregateYouTubeVideoSamples(ProbeResult[] samples, int mediaBytes) =>
        samples.FirstOrDefault(sample => !sample.Passed && !sample.Unmeasured) ??
        samples.FirstOrDefault(sample => sample.Unmeasured) ?? samples[0] with
        {
            Elapsed = TimeSpan.FromTicks((long)samples.Average(sample => sample.Elapsed.Ticks)),
            Reason = $"Загружено по TCP фрагментов видео: {samples.Length}, по {mediaBytes} байт."
        };

    private static IEnumerable<Uri> FindMediaUrls(ReadOnlyMemory<byte> body)
    {
        foreach (Match match in Regex.Matches(Text(body), "\"url\"\\s*:\\s*(\"https:[^\"]+\")",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
        {
            string? value;
            try { value = JsonSerializer.Deserialize<string>(match.Groups[1].Value); }
            catch (JsonException) { continue; }
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsMediaUrl(uri))
                yield return uri;
        }
    }

    private static bool SafeHttps(Uri uri, string domain) => uri.IsAbsoluteUri && uri.Scheme == "https" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && Routing.Domain(uri.IdnHost, domain);
}
