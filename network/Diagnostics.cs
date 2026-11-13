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
            var site = await siteCheck.ConfigureAwait(false);
            ProbeResult media;
            if (watch is null || !IsVideoUrl(watch))
                media = Unchecked(YouTubeMedia, route, "Укажите ссылку на видео или свежий URL медиазапроса.");
            else if (IsMediaUrl(watch))
                media = await CheckMediaAsync(watch).ConfigureAwait(false);
            else
            {
                Uri[] mediaUrls = [];
                var page = await CheckEndpointAsync("YouTube · страница видео", watch, MaxPage,
                    (_, body) => (mediaUrls = FindMediaUrls(body).Distinct().Take(mediaBytes > MediaBytes ? 2 : 1).ToArray()).Length > 0)
                    .ConfigureAwait(false);
                media = page.Passed
                    ? await CheckMediaUrlsAsync(mediaUrls).ConfigureAwait(false)
                    : page.Stage == ProbeStage.Content
                        ? Unchecked(YouTubeMedia, route, "Страница не предоставила прямой URL медиа. Вставьте свежий запрос videoplayback из вкладки «Сеть» браузера.")
                        : page with { Scenario = YouTubeMedia, Reason = "Страница видео · " + page.Reason };
            }
            return [site, ..await tlsChecks.ConfigureAwait(false), await quicCheck.ConfigureAwait(false), media, Unchecked("YouTube · устойчивое воспроизведение", route,
                "Откройте видео в браузере, воспроизведите 2 минуты и проверьте перемотку.")];

            static bool IsYouTubePage(HttpResponseMessage response, ReadOnlyMemory<byte> body) =>
                response.Content.Headers.ContentType?.MediaType == "text/html" &&
                (body.Span.IndexOf("ytcfg.set"u8) >= 0 || body.Span.IndexOf("ytInitialData"u8) >= 0);

            async Task<ProbeResult> CheckMediaUrlsAsync(Uri[] urls)
            {
                var samples = await Task.WhenAll(urls.Select(CheckMediaAsync)).ConfigureAwait(false);
                return samples.FirstOrDefault(sample => !sample.Passed) ?? samples[0] with
                {
                    Elapsed = TimeSpan.FromTicks((long)samples.Average(sample => sample.Elapsed.Ticks)),
                    Reason = $"Проверено медиапотоков: {samples.Length}, по {mediaBytes} байт."
                };
            }

            Task<ProbeResult> CheckMediaAsync(Uri uri) => CheckEndpointAsync(YouTubeMedia, uri, mediaBytes,
                (response, body) => body.Length >= mediaBytes && response.Content.Headers.ContentType?.MediaType
                    is { } type && (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                                    type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)),
                range: true);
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

    public static bool IsVideoUrl(Uri uri) => IsMediaUrl(uri) || (SafeHttps(uri, "youtube.com") &&
        uri.AbsolutePath == "/watch" && uri.Query.Contains("v=", StringComparison.Ordinal));

    private static bool IsMediaUrl(Uri uri) => SafeHttps(uri, "googlevideo.com") && uri.AbsolutePath == "/videoplayback";

    private static string DnsHint(string host, SocketException error) =>
        $"DNS не вернул адрес {host} ({error.Message.TrimEnd('.')}). Похоже, DNS провайдера ломает имя: включите «Защищённый DNS».";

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
                stage = ProbeStage.Tls;
                return new NetworkStream(socket, ownsSocket: true);
            };
        else if (proxy is null && !http3)
            // Same connection as the default handler, but it tells a TCP failure from a reset during the TLS handshake.
            handler.ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false); }
                catch (SocketException error) when (error.SocketErrorCode is SocketError.HostNotFound or
                    SocketError.NoData or SocketError.TryAgain)
                {
                    // ConnectAsync resolves the name itself, so a DNS failure lands here and not as NameResolutionError.
                    socket.Dispose();
                    throw new RouteException(ProbeStage.Dns, Failure.Dns, DnsHint(context.DnsEndPoint.Host, error));
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
                stage = ProbeStage.Tls;
                return new NetworkStream(socket, ownsSocket: true);
            };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (http3)
        {
            request.Version = HttpVersion.Version30;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0 Safari/537.36");
        if (range) request.Headers.Range = new(0, limit - 1);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);
            string status = $"HTTP {(int)response.StatusCode}";
            if (!response.IsSuccessStatusCode)
                return Result(ProbeStage.Http, Failure.Http, status + " " + response.ReasonPhrase);

            stage = range ? ProbeStage.Transfer : ProbeStage.Content;
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            // Pages are read up to 768 KB; a pooled buffer keeps those off the large object heap.
            byte[] body = ArrayPool<byte>.Shared.Rent(limit);
            try
            {
                int bytes = await stream.ReadAtLeastAsync(body.AsMemory(0, limit), limit, false, budget.Token).ConfigureAwait(false);
                if (!verify(response, body.AsMemory(0, bytes)))
                    return Result(stage, Failure.Content, $"{status} · ожидаемое содержимое не подтверждено ({bytes} байт).");
                return Result(ProbeStage.Complete, Failure.None, $"{status} · {bytes} байт");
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

        ProbeResult Result(ProbeStage at, Failure failure, string reason) =>
            new(scenario, route, at, failure, timer.Elapsed, DateTimeOffset.UtcNow, reason);
    }

    private static string Text(ReadOnlyMemory<byte> body) => Encoding.UTF8.GetString(body.Span);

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
