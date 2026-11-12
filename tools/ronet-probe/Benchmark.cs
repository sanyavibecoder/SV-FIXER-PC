using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ronet.Network;

internal static class Benchmark
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private const int Repetitions = 3;

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args is ["benchmark-compare", var left, var right])
                return Compare(left, right);
            if (args.Length is < 2 or > 3 || args[0] != "benchmark" ||
                args[1] is not ("baseline" or "ronet"))
                throw new ArgumentException("Usage: ronet-probe benchmark <baseline|ronet> [YouTube URL]");
            Uri? watch = null;
            if (args.Length == 3 && (!Uri.TryCreate(args[2], UriKind.Absolute, out watch) || !Diagnostics.IsVideoUrl(watch)))
                throw new ArgumentException("Укажите допустимую ссылку для проверки YouTube.");

            var routing = new Routing(new NetworkProfile().ForSystemBypass());
            string signature = routing.Snapshot.Signature;
            var diagnostics = new Diagnostics(routing);
            List<Sample> samples = [];
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; budget.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                for (int i = 1; i <= Repetitions; i++)
                {
                    CheckPath();
                    var measured = await diagnostics.RunSystemAsync(BypassProfiles.All, watch, budget.Token, detailed: true);
                    CheckPath();
                    samples.AddRange(measured.Select(result => new Sample(i, result.Scenario,
                        result.Unmeasured ? "unmeasured" : result.Passed ? "passed" : result.Failure.ToString(),
                        result.Passed ? result.Elapsed.TotalMilliseconds : null, result.Stage.ToString())));
                }
            }
            finally { Console.CancelKeyPress -= cancel; }

            Console.WriteLine(JsonSerializer.Serialize(new Report(2, args[1], Hash(signature),
                watch is null ? null : Hash(watch.AbsoluteUri), DateTimeOffset.UtcNow, samples.ToArray()), Json));
            return 0;

            void CheckPath()
            {
                routing.Refresh();
                if (!routing.Snapshot.HasDirectDefaultPath || routing.Snapshot.Signature != signature)
                    throw new InvalidOperationException("Для замера нужен стабильный прямой маршрут Windows без активного туннеля.");
            }
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or JsonException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    private static int Compare(string leftPath, string rightPath)
    {
        var left = Read(leftPath);
        var right = Read(rightPath);
        if (left.Network != right.Network || left.Media != right.Media || left.Label == right.Label ||
            !left.Samples.Select(item => (item.Run, item.Scenario)).ToHashSet()
                .SetEquals(right.Samples.Select(item => (item.Run, item.Scenario))))
            throw new InvalidOperationException("Для сравнения нужны разные режимы, одна сеть и одинаковые сценарии.");

        Console.WriteLine($"Сценарий | {left.Label}: успехи, медиана | {right.Label}: успехи, медиана");
        foreach (var scenario in left.Samples.Select(item => item.Scenario).Distinct())
            Console.WriteLine($"{scenario} | {Summary(left, scenario)} | {Summary(right, scenario)}");
        return 0;
    }

    private static Report Read(string path)
    {
        var report = JsonSerializer.Deserialize<Report>(File.ReadAllText(path), Json);
        if (report is not { Schema: 2, Samples.Length: > 0 } ||
            report.Samples.GroupBy(item => item.Scenario).Any(group =>
                !group.Select(item => item.Run).Order().SequenceEqual(Enumerable.Range(1, Repetitions))))
            throw new InvalidOperationException($"Некорректный отчёт: {path}");
        return report;
    }

    private static string Summary(Report report, string scenario)
    {
        var measured = report.Samples.Where(item => item.Scenario == scenario && item.Outcome != "unmeasured").ToArray();
        if (measured.Length == 0) return "не измерено";
        var times = measured.Where(item => item.Outcome == "passed" && item.ElapsedMs.HasValue)
            .Select(item => item.ElapsedMs!.Value).Order().ToArray();
        return times.Length == 0 ? $"0/{measured.Length}" :
            $"{times.Length}/{measured.Length}, {(times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2:F0} мс";
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Sample(int Run, string Scenario, string Outcome, double? ElapsedMs, string Stage);
    private sealed record Report(int Schema, string Label, string Network, string? Media, DateTimeOffset RecordedAt,
        Sample[] Samples);
}
