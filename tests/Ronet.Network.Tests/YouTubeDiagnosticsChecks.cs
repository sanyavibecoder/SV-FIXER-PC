using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Ronet.Network;

internal static class YouTubeDiagnosticsChecks
{
    internal static void Run()
    {
        const string watch = "https://www.youtube.com/watch?v=abcDEF_1-23";
        foreach (string url in new[] { watch + "&t=20", "https://youtu.be/abcDEF_1-23?si=example",
            "https://www.youtube.com/shorts/abcDEF_1-23", "https://www.youtube.com/live/abcDEF_1-23" })
            Require(Diagnostics.NormalizeVideoUrl(new Uri(url))?.AbsoluteUri == watch,
                "Playback links must normalize to an HTTPS watch URL without sharing parameters.");

        foreach (string url in new[] { "https://www.youtube.com/watch?other=v=abcDEF_1-23",
            "https://youtu.be.evil.example/abcDEF_1-23", "https://youtu.be/abcDEF_1-23/extra",
            "http://www.youtube.com/watch?v=abcDEF_1-23", "https://user@youtu.be/abcDEF_1-23",
            "https://www.youtube.com:444/watch?v=abcDEF_1-23" })
            Require(!Diagnostics.IsVideoUrl(new Uri(url)), "Invalid or foreign playback links must be rejected.");

        var media = new Uri("https://rr1.googlevideo.com/videoplayback?expire=2000000000&sig=example");
        Require(Diagnostics.NormalizeVideoUrl(media) == media, "Signed media URLs must retain their original query.");

        const string playback = "https://rr1.googlevideo.com/videoplayback?";
        const string audio = playback + "mime=audio%2Fmp4";
        const string unknown = playback + "sig=unknown";
        const string video = playback + "mime=video%2Fwebm";
        const string muxed = playback + "mime=video%2Fmp4";
        Require(Diagnostics.SelectYouTubeVideoUrls(WatchPage(audio, unknown, video, video, muxed), 2)
            .SequenceEqual(new[] { new Uri(video), new Uri(muxed) }),
            "Video candidates must get the available slots even when audio and unknown URLs appear first.");
        Require(Diagnostics.SelectYouTubeVideoUrls(WatchPage(audio, unknown), 2).SequenceEqual(new[] { new Uri(unknown) }),
            "An untyped URL can be checked for a video response when no video URL is declared.");
        Require(Diagnostics.SelectYouTubeVideoUrls(WatchPage(audio), 2).Length == 0,
            "Audio-only watch pages must not provide playback candidates.");

        const int limit = 512 * 1024;
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new ByteArrayContent([]) };
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit)?.Contains("403", StringComparison.Ordinal) == true,
            "Rejected media links must not be used as evidence of a transfer failure.");

        response.StatusCode = HttpStatusCode.PartialContent;
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
        response.Content.Headers.ContentLength = limit;
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is not null,
            "An HTML response must not be measured as media.");
        response.Content.Headers.ContentType = null;
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is not null,
            "A response without a video MIME type must not confirm a video transfer.");
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is not null,
            "Generic binary data is insufficient evidence of a video transfer.");
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit)?.Contains("аудиопоток", StringComparison.Ordinal) == true,
            "A full-sized audio-only response must remain unmeasured and explain how to choose a video request.");

        response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/webm");
        response.Content.Headers.ContentLength = limit - 1;
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is not null,
            "A known short sample must not be used as evidence of a transfer failure.");

        response.Content.Headers.ContentLength = null;
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(8192, 8192 + limit - 2, 2 * limit);
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is not null,
            "A partial response must provide the required range even without Content-Length.");

        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(8192, 8192 + limit - 1, 2 * limit);
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is null,
            "A bounded media response with the expected number of bytes must proceed to transfer measurement.");
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("video/mp4; codecs=\"avc1.640028, mp4a.40.2\"");
        Require(Diagnostics.YouTubeMediaUnavailable(response, limit) is null,
            "A video response containing both video and audio must proceed to transfer measurement.");

        var passed = new ProbeResult(Diagnostics.YouTubeMedia, "test", ProbeStage.Complete, Failure.None,
            TimeSpan.FromMilliseconds(20), DateTimeOffset.UtcNow, "video transferred");
        var unmeasured = Diagnostics.Unchecked(Diagnostics.YouTubeMedia, "test", "stream unavailable");
        var failed = passed with { Stage = ProbeStage.Transfer, Failure = Failure.Timeout };
        Require(Diagnostics.AggregateYouTubeVideoSamples([passed, unmeasured], limit) == unmeasured &&
            Diagnostics.AggregateYouTubeVideoSamples([unmeasured, passed], limit) == unmeasured,
            "A completed stream must not confirm recovery while another selected stream is unmeasured.");
        Require(Diagnostics.AggregateYouTubeVideoSamples([unmeasured, failed, passed], limit) == failed,
            "A measured stream failure must take precedence over an unmeasured stream.");
        var confirmed = Diagnostics.AggregateYouTubeVideoSamples(
            [passed, passed with { Elapsed = TimeSpan.FromMilliseconds(40) }], limit);
        Require(confirmed.Passed && confirmed.Elapsed == TimeSpan.FromMilliseconds(30),
            "Multiple completed streams must produce a successful aggregate with the measured mean duration.");
    }

    private static byte[] WatchPage(params string[] urls) => JsonSerializer.SerializeToUtf8Bytes(
        new { streamingData = new { adaptiveFormats = urls.Select(url => new { url }) } });

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
