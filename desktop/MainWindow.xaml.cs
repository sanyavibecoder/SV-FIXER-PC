using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Ronet.Network;
using Shapes = System.Windows.Shapes;

namespace ronet111;

public partial class MainWindow : Window
{

    private static readonly string DataDirectory = App.DataDirectory;
    // Address changes arrive as events; the timer only drives recovery and health checks.
    private readonly DispatcherTimer networkTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool refreshing;
    private bool rendered;
    private readonly Profiles profiles = new(DataDirectory);
    private readonly EngineManager engine;
    private readonly TrayIcon tray;
    private NetworkProfile profile = new NetworkProfile().ForSystemBypass();
    private Routing routing = null!;
    private string? engineError;
    private CancellationTokenSource? checkStop;
    private CancellationTokenSource? engineStop;
    private int? adapterRestartIndex;
    private Task? engineWork;
    private readonly EngineRecovery recovery = new();
    private readonly BypassHealth bypassHealth = new();
    private DateTimeOffset nextHealthCheck;
    private bool initialized;
    private bool closing;
    private bool canClose;
    // Крестик прячет окно в трей; по-настоящему закрывается только через Quit() (меню трея, обновление, выход из Windows).
    private bool quitting;
    private bool trayHintShown;
    private bool probeRequested;
    private ProbeResult[] results = [];
    private readonly Dictionary<string, string> manualResults = [];
    private static readonly Color DotOff = Color.FromRgb(0x8A, 0x8A, 0x90);
    private static readonly Color DotOn = Color.FromRgb(0x5B, 0x9B, 0xFF);
    private static readonly Color DotWarning = Color.FromRgb(0xF5, 0xB0, 0x41);
    private Look? look;
    private static readonly Color Broken = Color.FromRgb(0x4A, 0x4A, 0x52);
    private readonly List<ServiceTile> services = [];
    private const BypassTargets Targets = BypassTargets.YouTube | BypassTargets.Discord | BypassTargets.Roblox;
    private static readonly string TelegramKeyFile = Path.Combine(DataDirectory, "telegram.key");
    private TelegramBridge? telegram;
    private string engineMessage = "";
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private UpdateInfo? pendingUpdate;
    private string? restartWith;

    public MainWindow()
    {
        InitializeComponent();
        BuildServiceTiles();
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
        SourceInitialized += (_, _) => RoundCorners();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || HomePage.Visibility == Visibility.Visible) return;
            // Check and Journal live inside Settings, so Escape steps back one level.
            SelectPage(ServicesPage.Visibility == Visibility.Visible ? HomePage : ServicesPage);
        };
        tray = new TrayIcon("SV FIXER PC", () => Dispatcher.BeginInvoke(ShowFromTray), () => Dispatcher.BeginInvoke(Quit));
        // A process started from another one can get a minimized first show; it must not vanish into the tray.
        Loaded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!rendered && WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        });
        ContentRendered += (_, _) =>
        {
            rendered = true;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            BringToFront();
            // Startup leaves XAML parsing and JIT pages behind; hand them back once the window has settled.
            var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            settle.Tick += (_, _) =>
            {
                settle.Stop();
                if (!closing) ReleaseMemory();
            };
            settle.Start();
        };
        StateChanged += (_, _) =>
        {
            if (!rendered && WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
                return;
            }
            // Окно вернули с панели задач: значок в трее, показанный ради уведомления, больше не нужен.
            if (WindowState != WindowState.Minimized && IsVisible) tray.Hide();
        };
        // Выход из Windows закрывает приложение по-настоящему, а не прячет его в трей.
        Application.Current.SessionEnding += (_, _) => quitting = true;
        engine = new(App.EngineStorage, App.BundledEngine, QueueEvent, App.EngineLauncher, App.PortableLauncher is not null);
        engine.Exited += OnEngineExit;
        try { profile = profiles.Load().ForSystemBypass(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            AddEvent($"Профиль не загружен: {error.Message}");
        }

        routing = new(profile);
        DomainExceptions.Text = string.Join(Environment.NewLine, profile.DomainExceptions ?? []);
        RobloxDnsSwitch.IsChecked = profile.RobloxDns;
        RuDirectSwitch.IsChecked = profile.RuDirect;
        // Only a power cut or a killed helper leaves public DNS behind; it is put back on the next stop of the bypass.
        if (DnsFix.Pending(DnsFix.BackupFile(DataDirectory)))
            AddEvent("С прошлого раза остался мой DNS. Включи и выключи обход, и я верну твой DNS.");
        ManualChoice.ItemsSource = new ManualScenario[]
        {
            new("Видео на YouTube", "Включи любое видео в браузере на пару минут и перемотай его."),
            new("Игра в Roblox", "Зайди в любую игру через Roblox Player."),
            new("Вход в Discord", "Открой Discord и список каналов."),
            new("Голос в Discord", "Зайди в голосовой канал и проверь, что тебя слышно и ты слышишь."),
            new("Telegram", "Открой Telegram и пролистай пару чатов.")
        };
        ManualChoice.SelectedIndex = 0;
        SelectPage(HomePage);
        initialized = true;
        ShowNetwork();
        RenderState();
        networkTimer.Tick += (_, _) => RefreshNetworkState();
        networkTimer.Start();
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        if (File.Exists(TelegramKeyFile + ".on")) StartTelegram(openApp: false);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        if (Updater.Enabled)
        {
            Updater.Cleanup(App.PortableLauncher!);
            updateTimer.Tick += (_, _) => CheckForUpdates();
            updateTimer.Start();
        }
    }

    // First check shortly after start, then every six hours.
    private async void CheckForUpdates()
    {
        updateTimer.Interval = TimeSpan.FromHours(6);
        if (closing || pendingUpdate is not null) return;
        UpdateInfo? update;
        try { update = await Updater.CheckAsync(CancellationToken.None); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException)
        {
            Trace.WriteLine($"Проверка обновлений: {error.Message}");
            return;
        }
        if (update is null || closing) return;
        pendingUpdate = update;
        UpdateButton.Content = $"Доступно обновление {update.Version}";
        UpdateButton.ToolTip = "Нажми, чтобы скачать и установить";
        UpdateButton.Visibility = Visibility.Visible;
        AddEvent($"Доступна версия {update.Version}.");
        // Окно спрятано в трей или свёрнуто на панель задач: показываем значок в трее и уведомление.
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            tray.Show();
            tray.ShowBalloon("SV FIXER PC", $"Доступна версия {update.Version}. Открой приложение, чтобы обновить.");
        }
    }

    private async void InstallUpdate(object sender, RoutedEventArgs e)
    {
        if (pendingUpdate is not { } update || App.PortableLauncher is not { } launcher) return;
        UpdateButton.IsEnabled = false;
        UpdateButton.Content = "Скачиваю 0%";
        var progress = new Progress<double>(share => UpdateButton.Content = $"Скачиваю {share:P0}");
        try
        {
            string downloaded = await Updater.DownloadAsync(update, launcher, progress, CancellationToken.None);
            UpdateButton.Content = "Устанавливаю…";
            Updater.Apply(launcher, downloaded);
            Installation.RecordVersion(update.Version);
            AddEvent($"Обновление {update.Version} установлено, перезапускаю.");
            restartWith = launcher;
            Quit();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            AddEvent("Обновление не установлено: " + error.Message);
            UpdateButton.Content = "Не вышло. Повторить";
            UpdateButton.IsEnabled = true;
        }
    }

    /// <summary>Повторный запуск попросил показать окно.</summary>
    internal void ShowFromOutside()
    {
        ShowFromTray();
        BringToFront();
    }

    /// <summary>Новая версия или удаление попросили выйти: обход останавливается как при выходе из меню трея.</summary>
    internal void QuitFromOutside() => Quit();

    private void ShowFromTray()
    {
        if (closing) return;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        tray.Hide();
    }

    private void RenderState()
    {
        if (!initialized || closing) return;
        var current = engine.Current;
        bool busy = engineStop is not null;
        bool running = current is not null;
        bool measured = results.Any(result => !result.Unmeasured && !result.Scenario.StartsWith("Контроль · ", StringComparison.Ordinal));
        bool failed = results.Any(result => !result.Unmeasured && !result.Passed);
        var (failTitle, failDetail) = SummarizeFailures();
        Status.Text = busy ? "Включаю" : running ?
            (measured && failed ? failTitle : "Обход включён") :
            recovery.Strategy is not null ? "Перезапускаю" : engineError is not null ? "Не получилось" : "Обход выключен";
        Detail.Text = Plain(engineError ?? (busy ? "Подбираю настройки под твою сеть." : running ? (measured ?
            (failed ? failDetail + " " : "") + CheckSummary.Text :
            "Всё работает в фоне. Если что-то перестанет открываться, я подберу другие настройки.") : "Нажми на маскота, чтобы включить."));
        tray.SetTip(running && !busy && measured && failed ? failTitle : "SV FIXER PC");
        ApplyLook(busy || recovery.Strategy is not null ? Look.Busy : running ? (failed ? Look.Warning : Look.On) :
            engineError is not null ? Look.Error : Look.Off);
        ShowServices(running && !busy && recovery.Strategy is null);
        Power.IsEnabled = !busy;
        DomainExceptions.IsEnabled = !busy && !running && recovery.Strategy is null;
        CheckButton.IsEnabled = checkStop is null && !busy;
        CancelChecksButton.IsEnabled = checkStop is not null;
        ExportButton.IsEnabled = results.Length != 0 || manualResults.Count != 0;
        CancelMainButton.IsEnabled = busy;
        CancelMainButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    // Names the failed services and parts so the status says what is broken, not just that something is.
    private (string Title, string Detail) SummarizeFailures()
    {
        var failures = results.Where(result => !result.Unmeasured && !result.Passed &&
            !result.Scenario.StartsWith("Контроль · ", StringComparison.Ordinal)).ToArray();
        if (failures.Length == 0) return ("Не всё открывается", "");
        var groups = failures.GroupBy(result => ServiceOf(result.Scenario)).ToArray();
        string title = groups.Length switch
        {
            1 => "Не открывается: " + groups[0].Key,
            2 => "Не открывается: " + groups[0].Key + ", " + groups[1].Key,
            _ => $"Не открывается: {groups[0].Key} и ещё {groups.Length - 1}"
        };
        var detail = groups.Select(group => group.Key + ": " + string.Join(", ", group
            .GroupBy(result => PartName(result.Scenario) + " (" + ReasonName(result.Failure) + ")")
            .Select(part => part.Key).Distinct())).ToArray();
        return (title, string.Join("; ", detail) + ".");
    }

    private static string ServiceOf(string scenario)
    {
        int at = scenario.IndexOf(" · ", StringComparison.Ordinal);
        return at > 0 ? scenario[..at] : scenario;
    }

    private static string PartName(string scenario)
    {
        string part = scenario.IndexOf(" · ", StringComparison.Ordinal) is var at and >= 0 ? scenario[(at + 3)..] : scenario;
        return scenario switch
        {
            Diagnostics.RobloxAssets => "картинки и иконки",
            Diagnostics.RobloxApi => "API картинок",
            Diagnostics.DiscordGateway => "Gateway (соединение приложения)",
            Diagnostics.YouTubeMedia => "видео",
            Diagnostics.YouTubeQuic => "HTTP/3",
            _ => part switch
            {
                "медиаданные" => "видео",
                "страница видео" => "страница видео",
                "голос" => "голос",
                _ => part
            }
        };
    }

    private static string ReasonName(Failure failure) => failure switch
    {
        Failure.NoNetwork => "нет сети",
        Failure.Dns => "ошибка DNS",
        Failure.Timeout => "таймаут",
        Failure.Refused => "соединение сброшено",
        Failure.Certificate => "ошибка сертификата",
        Failure.Tls => "ошибка TLS",
        Failure.Http => "ошибка HTTP",
        Failure.Content => "неверный ответ",
        _ => "сбой"
    };

    private void ShowNetwork()
    {
        var network = routing.Snapshot;
        DirectCheck.Text = network.Direct is { } direct ? direct.Name : "Не найдено";
        PathCheck.Text = network.HasDirectDefaultPath ? "Напрямую" :
            "Через VPN или туннель. Обход работает, но автоподбор на это время выключен.";
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => RefreshNetworkState());

    // Adapter enumeration takes tens of milliseconds, so it runs off the UI thread.
    private async void RefreshNetworkState(bool recheck = false)
    {
        if (closing || refreshing) return;
        refreshing = true;
        bool changed;
        try { changed = await Task.Run(routing.Refresh); }
        finally { refreshing = false; }
        if (closing) return;
        ShowNetwork();
        if (changed || recheck)
        {
            bypassHealth.ResetSamples();
            CancelChecks();
            ClearResults();
            if (changed) AddEvent("Сетевой маршрут изменился.");
            if (engine.Current is not null || probeRequested) BeginDiagnostics(background: true);
        }

        if (engineStop is null && recovery.BeginIfDue(routing.Snapshot.Direct is not null) is { } strategy)
        {
            _ = RunEngineWorkAsync(token => StartEngineAsync(strategy, token), () => recovery.StartFailed(strategy));
        }
        // winws is bound to one adapter (--wf-iface); follow the direct adapter when it changes, once per index.
        if (engineStop is null && !closing && recovery.Strategy is null && engine.Current is { } running &&
            routing.Snapshot.Direct?.IPv4 is > 0 and var directIndex && directIndex != engine.BoundInterfaceIndex &&
            adapterRestartIndex != directIndex)
        {
            adapterRestartIndex = directIndex;
            AddEvent("Сменился сетевой адаптер, перезапускаю обход.");
            _ = RunEngineWorkAsync(async token =>
            {
                await engine.StopAsync();
                await StartEngineAsync(running.Id, token);
            }, () => recovery.StartFailed(running.Id));
        }
        else if (routing.Snapshot.Direct?.IPv4 == engine.BoundInterfaceIndex) adapterRestartIndex = null;
        if (engine.Current is not null && DateTimeOffset.UtcNow >= nextHealthCheck &&
            (CanAutoRepair || results.Any(result => !result.Unmeasured && !result.Passed)))
            BeginDiagnostics(background: true);
    }

    private bool CanAutoRepair => profile.Mode == BypassMode.Automatic && routing.Snapshot.HasDirectDefaultPath;

    private void RefreshNetwork(object sender, RoutedEventArgs e) => RefreshNetworkState(recheck: true);
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(() => RefreshNetworkState(recheck: true));
    }


    private void CheckServices(object sender, RoutedEventArgs e)
    {
        routing.Refresh();
        ShowNetwork();
        BeginDiagnostics();
    }

    private Uri? WatchUrl()
    {
        string text = VideoUrl.Text.Trim();
        if (text.Length == 0) return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && Diagnostics.IsVideoUrl(uri)) return uri;
        throw new FormatException("Укажи адрес YouTube /watch или свежий запрос googlevideo.com/videoplayback.");
    }

    private async void BeginDiagnostics(bool background = false)
    {
        if (closing || checkStop is not null || engineStop is not null) return;
        Uri? watch;
        try { watch = background ? null : WatchUrl(); }
        catch (FormatException error) { CheckSummary.Text = error.Message; return; }
        string signature = routing.Snapshot.Signature;
        var active = engine.Current;
        var targets = active?.Targets ?? Targets;
        if (targets == 0) return;
        using var stop = new CancellationTokenSource();
        checkStop = stop;
        nextHealthCheck = DateTimeOffset.UtcNow.AddSeconds(30);
        probeRequested = true;
        CheckSummary.Text = "Проверяю…";
        RenderState();
        IReadOnlySet<string>? repair = null;
        try
        {
            var measured = await new Diagnostics(routing).RunSystemAsync(targets, watch, stop.Token, detailed: !background,
                exceptions: active?.DomainExceptions ?? profile.DomainExceptions);
            if (routing.Snapshot.Signature != signature || engine.Current?.Id != active?.Id ||
                checkStop != stop || stop.IsCancellationRequested || closing) return;
            results = measured;
            DiagnosticResults.ItemsSource = results.Select(FormatResult).ToArray();
            bool controls = results.Any(result => result.Scenario.StartsWith("Контроль · ", StringComparison.Ordinal) && result.Passed);
            CheckSummary.Text = controls ? $"Проверено в {DateTime.Now:HH:mm}." :
                "Интернет не отвечает: не открылись даже Cloudflare и Google.";
            if (background && CanAutoRepair && active is not null)
            {
                // Periodic checks use stable URLs. Expired video links must not initiate a repair.
                repair = bypassHealth.Observe(signature + "|" + active.Id,
                    results.Where(result => result.Scenario != Diagnostics.YouTubeMedia).ToArray());
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (checkStop == stop && !closing) CheckSummary.Text = Plain(error.Message);
        }
        finally
        {
            if (checkStop == stop)
            {
                checkStop = null;
                nextHealthCheck = DateTimeOffset.UtcNow.AddSeconds(
                    results.Any(result => !result.Unmeasured && !result.Passed) ? 45 : 300);
                RenderState();
            }
        }
        if (repair is not null)
        {
            AddEvent("Снова не открывается: " + string.Join(", ", repair) + ". Подбираю другую стратегию.");
            _ = RunEngineWorkAsync(token => TuneAsync(targets, false, token, repair));
        }
    }

    // Network messages use " · " as a separator; on screen it reads better as plain punctuation.
    private static string Plain(string text)
    {
        int first = text.IndexOf(" · ", StringComparison.Ordinal);
        if (first >= 0) text = text[..first] + ": " + text[(first + 3)..].Replace(" · ", ", ");
        return text.Replace(" — ", ", ").Replace("—", ",").Replace("  /  ", ", ");
    }

    private static string FormatResult(ProbeResult result)
    {
        string stage = result.Stage switch
        {
            ProbeStage.Adapter => "адаптера",
            ProbeStage.Dns => "DNS",
            ProbeStage.Tcp => "TCP",
            ProbeStage.Proxy => "CONNECT",
            ProbeStage.Quic => "QUIC",
            ProbeStage.Tls => "TLS",
            ProbeStage.Http => "HTTP",
            ProbeStage.Content => "содержимого",
            ProbeStage.Transfer => "передачи",
            _ => ""
        };
        string failure = result.Failure switch
        {
            Failure.Timeout => "тайм-аут",
            Failure.Refused => "отказ подключения",
            Failure.Certificate => "ошибка сертификата",
            Failure.Unknown => "причину определить не удалось",
            _ => ""
        };
        string outcome = result.Passed ? "работает" : result.Unmeasured ? "не проверено" :
            $"сбой на этапе {stage}" + (failure.Length == 0 ? "" : $", {failure}");
        return $"{Plain(result.Scenario)} ({Plain(result.Route)}): {outcome}, {result.Elapsed.TotalMilliseconds:F0} мс\n{Plain(result.Reason)}";
    }

    private void CancelChecks(object sender, RoutedEventArgs e) => CancelChecks();
    private void CancelChecks()
    {
        var stop = checkStop;
        checkStop = null;
        stop?.Cancel();
        if (stop is not null)
        {
            nextHealthCheck = DateTimeOffset.UtcNow.AddSeconds(30);
            CheckSummary.Text = "Проверка отменена.";
        }
        RenderState();
    }

    private void ClearResults()
    {
        results = [];
        manualResults.Clear();
        ShowManualResult();
        DiagnosticResults.ItemsSource = null;
        CheckSummary.Text = "Проверять можно и с выключенным обходом.";
        RenderState();
    }

    private void ExportDiagnostics(object sender, RoutedEventArgs e)
    {
        var report = new
        {
            SchemaVersion = 1,
            ExportedAt = DateTimeOffset.UtcNow,
            DnsMode = "Windows",
            DirectDefaultPath = routing.Snapshot.HasDirectDefaultPath,
            Strategy = engine.Current?.Id.Split('~', 2)[0],
            EngineVersion = engine.Current?.Version,
            Results = results.Select(result => new
            {
                result.Scenario,
                result.Route,
                Stage = result.Stage.ToString(),
                Failure = result.Failure.ToString(),
                result.Passed,
                result.Unmeasured,
                ElapsedMs = result.Elapsed.TotalMilliseconds,
                result.MeasuredAt,
                result.Reason
            }).ToArray(),
            Manual = new Dictionary<string, string>(manualResults)
        };
        var picker = new SaveFileDialog { FileName = "sv-fixer-pc-diagnostics.json", Filter = "JSON (*.json)|*.json" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(picker.FileName, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            CheckSummary.Text = "Отчёт сохранён.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CheckSummary.Text = $"Отчёт не сохранён: {error.Message}";
        }
    }

    // Отчёт для поддержки: обычный текст, собранный приложением и очищенный в SupportReport.
    // Сверху короткий итог с готовыми выводами, ниже факты, по которым их можно перепроверить.
    private async Task<string> BuildSupportReportAsync()
    {
        var network = routing.Snapshot;
        bool running = engine.Current is not null;
        bool dnsApplied = DnsFix.Pending(DnsFix.BackupFile(DataDirectory));
        string[] hosts = ["www.youtube.com", "tr.rbxcdn.com", "discord.com"];

        // Живые проверки DNS прямо сейчас: системный DNS (что видят браузер и Roblox) и каждый DoH-сервер напрямую.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var system = hosts.Select(async host =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                var addresses = await System.Net.Dns.GetHostAddressesAsync(host, budget.Token);
                int v4 = addresses.Count(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                return (host, ok: v4 > 0, text: $"{host}: {(v4 > 0 ? $"есть адрес IPv4 ({v4})" : "нет адреса IPv4")}, {clock.ElapsedMilliseconds} мс");
            }
            catch (Exception error) when (error is System.Net.Sockets.SocketException or OperationCanceledException)
            {
                string why = error is OperationCanceledException ? "нет ответа за 6 с" : error.Message.TrimEnd('.');
                return (host, ok: false, text: $"{host}: ошибка, {why}, {clock.ElapsedMilliseconds} мс");
            }
        }).ToArray();
        var doh = DnsForwarder.ProbeAsync("tr.rbxcdn.com", budget.Token);
        var systemDns = await Task.WhenAll(system);
        string[] dohLines;
        try { dohLines = await doh; }
        catch (OperationCanceledException) { dohLines = ["нет ответа за 6 с"]; }

        var summary = new List<string>();
        if (!running) summary.Add("Обход выключен. Проверки ниже сделаны без обхода, сбои YouTube, Discord и DNS в этом случае ожидаемы. Сними отчёт при включённом обходе.");
        if (network.Happ is not null) summary.Add("Включён Happ: трафик идёт через VPN, защищённый DNS не включается.");
        if (running && profile.RobloxDns && !dnsApplied) summary.Add("Защищённый DNS включён в настройках, но не применён. Причина в журнале (строка «DNS ... не изменён»).");
        if (!profile.RobloxDns) summary.Add("Защищённый DNS выключен в настройках: адреса сайтов отдаёт DNS провайдера.");
        var broken = systemDns.Where(item => !item.ok).Select(item => item.host).ToArray();
        if (broken.Length > 0)
            summary.Add($"Системный DNS сейчас не даёт адрес: {string.Join(", ", broken)}." +
                (running && dnsApplied ? " Защищённый DNS при этом применён, смотри раздел «DNS сейчас»." : ""));
        if (dohLines.All(line => !line.Contains("работает", StringComparison.Ordinal)))
            summary.Add("Ни один DoH-сервер не ответил: сеть блокирует DNS по HTTPS, защищённый DNS здесь не поможет.");
        var failed = results.Where(result => !result.Passed && !result.Unmeasured).Select(result => Plain(result.Scenario)).ToArray();
        summary.Add(failed.Length == 0 ? (!results.Any() ? "Проверки ещё не запускались." : "Все измеренные проверки прошли.")
            : "Не прошли: " + string.Join("; ", failed) + ".");

        var app = new List<string>
        {
            "Версия: " + Installation.CurrentVersion,
            "Windows: " + RuntimeInformation.OSDescription,
            "Время отчёта: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture),
            "Запущено от администратора: " + (Environment.IsPrivilegedProcess ? "да" : "нет"),
            "Установлено: " + (Installation.InstalledExe is { } installed ? "да, " + installed : "нет, запуск без установки"),
            "Запущенный файл: " + (App.PortableLauncher ?? Environment.ProcessPath ?? "-"),
            "Обход: " + (running ? "включён" : "выключен"),
            "Стратегия: " + (engine.Current?.Id.Split('~', 2)[0] ?? "-") + ", режим " + ModeName(profile.Mode),
            "Движок: " + (engine.Current?.Version ?? "-") + (engine.BoundInterfaceIndex is { } bound ? ", привязан к интерфейсу #" + bound : ""),
            "Сообщение: " + (engineMessage.Length > 0 ? engineMessage : "-"),
            "Ошибка: " + (engineError ?? "нет")
        };
        var net = new List<string>(network.ReportLines())
        {
            "Защищённый DNS: " + (!profile.RobloxDns ? "выключен в настройках" :
                dnsApplied ? "применён (адаптер смотрит на 127.0.0.1)" : running ? "включён, но не применён" : "включится вместе с обходом")
        };
        var dns = new List<string> { "Системный DNS (так видят сайты браузер и Roblox):" };
        dns.AddRange(systemDns.Select(item => "  " + item.text));
        dns.Add("DoH-серверы напрямую, запрос tr.rbxcdn.com:");
        dns.AddRange(dohLines.Select(line => "  " + line));
        var checks = results.Select(result =>
            $"{Plain(result.Scenario)}: " +
            (result.Passed ? "прошло" : result.Unmeasured ? "не измерено" : $"СБОЙ на этапе {StageName(result.Stage)} ({ReasonName(result.Failure)})") +
            (result.Elapsed > TimeSpan.Zero ? $", {result.Elapsed.TotalMilliseconds:0} мс" : "") +
            $", проверено в {result.MeasuredAt.ToLocalTime():HH:mm:ss}" +
            $". {Plain(result.Reason)}");
        var manual = manualResults.Select(pair => Plain(pair.Key) + ": " + pair.Value);
        var journal = Events.Items.Cast<object>().Select(item => item.ToString() ?? "");
        return SupportReport.Build(
        [
            ("Итог", summary), ("Приложение", app), ("Сеть", net), ("DNS сейчас", dns), ("Проверки", checks),
            ("Ручные отметки", manual), ("Журнал", journal)
        ]);

        static string Plain(string text) => text.Replace(" · ", ", ");
    }

    private static string ModeName(BypassMode mode) => mode switch
    {
        BypassMode.Automatic => "автоматический",
        BypassMode.Standard => "стандартный",
        BypassMode.Compatibility => "совместимость",
        BypassMode.Extended => "расширенный",
        _ => "ручной"
    };

    private static string StageName(ProbeStage stage) => stage switch
    {
        ProbeStage.Adapter => "выбора адаптера",
        ProbeStage.Dns => "DNS",
        ProbeStage.Tcp => "TCP-соединения",
        ProbeStage.Tls => "TLS",
        ProbeStage.Http => "HTTP",
        ProbeStage.Content => "проверки содержимого",
        ProbeStage.Transfer => "загрузки",
        ProbeStage.Proxy => "прокси",
        ProbeStage.Quic => "QUIC",
        _ => stage.ToString()
    };

    private async void CopyReport(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(await BuildSupportReportAsync());
            Dialog.ShowMessage("Вставь его в сообщение разработчику.", "Отчёт скопирован", this);
        }
        catch (Exception error) when (error is COMException or ExternalException)
        {
            Dialog.ShowMessage(error.Message + " Нажми «Сохранить» и отправь файл.", "Не получилось скопировать", this);
        }
    }

    private async void SaveReport(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { FileName = "SV-FIXER-PC-report.txt", Filter = "Текст (*.txt)|*.txt" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            string report = await BuildSupportReportAsync();
            File.WriteAllText(picker.FileName, report, new System.Text.UTF8Encoding(false));
            Dialog.ShowMessage("Это обычный текстовый файл, личные данные скрыты.", "Отчёт сохранён", this);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Dialog.ShowMessage(error.Message, "Отчёт не сохранён", this);
        }
    }

    private void ShowManualResult(object sender, SelectionChangedEventArgs e) => ShowManualResult();

    private void ShowManualResult()
    {
        if (ManualChoice.SelectedItem is not ManualScenario scenario) return;
        ManualInstructions.Text = scenario.Instructions;
        ManualStatus.Text = manualResults.GetValueOrDefault(scenario.Name, "Не проверено");
    }

    private void SaveManualResult(object sender, RoutedEventArgs e)
    {
        if (ManualChoice.SelectedItem is not ManualScenario scenario) return;
        string outcome = $"{((Button)sender).Content}, отмечено в {DateTime.Now:HH:mm}";
        manualResults[scenario.Name] = outcome;
        ShowManualResult();
        RenderState();
        AddEvent($"{scenario.Name}: {outcome}");
    }

    private async void ToggleEngine(object sender, RoutedEventArgs e)
    {
        if (engine.Current is not null || recovery.Strategy is not null)
        {
            recovery.Reset();
            await RunEngineWorkAsync(async _ =>
            {
                await RestoreRobloxDnsAsync();
                await RemoveRuRoutesAsync();
                await engine.StopAsync();
                engineMessage = "Обход выключен.";
                AddEvent("Обход выключен кнопкой.");
            });
            return;
        }

        await RunEngineWorkAsync(async token =>
        {
            var exceptions = BypassProfiles.ParseExceptions(DomainExceptions.Text);
            profile = profile with { Mode = BypassMode.Automatic, Targets = Targets, DomainExceptions = exceptions };
            profiles.Save(profile);
            recovery.Reset();
            await StartEngineAsync(BypassProfiles.WithExceptions(PreferredStrategy(), exceptions).Id, token);
        });
    }

    // The strategy that last worked on this network, otherwise the general default.
    private EngineStrategy PreferredStrategy()
    {
        routing.Refresh();
        var choices = BypassProfiles.For(Targets);
        var adapter = routing.Snapshot.Direct;
        string? saved = adapter is null ? null : profile.Strategies?.GetValueOrDefault(NetworkProfile.StrategyKey(adapter, Targets));
        return choices.FirstOrDefault(item => item.Id == BypassProfiles.Find(saved)?.Id) ??
            choices.FirstOrDefault(item => item.Family == "fake-split") ?? choices[0];
    }

    private async Task StartEngineAsync(string strategy, CancellationToken token)
    {
        await engine.StartAsync(strategy, token);
        recovery.Started();
        engineMessage = "Движок запущен.";
        if (profile.RobloxDns && routing.Snapshot is { Direct: not null, Happ: null }) await ApplyRobloxDnsAsync(token);
        if (profile.RuDirect && routing.Snapshot.Happ is not null) await ApplyRuRoutesAsync(token);
    }

    // Банки и МТС не пускают заграничные адреса: пока Happ включён, российские сети идут мимо туннеля.
    private async Task ApplyRuRoutesAsync(CancellationToken token)
    {
        try
        {
            if (!await RuRoutes.EnsureListAsync(DataDirectory, token))
            {
                AddEvent("Список сетей России не скачался, маршруты не добавлены.");
                return;
            }
            await engine.ApplyRuRoutesAsync(token);
            AddEvent("Российские сайты идут напрямую, мимо VPN. При выключении обхода маршруты уберу.");
        }
        // Маршруты нужны только как бонус: что бы ни случилось, сам обход продолжает работать.
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AddEvent("Российские сайты напрямую: не включено. " + error.Message);
        }
    }

    private async Task RemoveRuRoutesAsync()
    {
        try { await engine.RemoveRuRoutesAsync(); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Trace.WriteLine($"Маршруты России не убраны: {error.Message}");
        }
    }

    private async void ToggleRuDirect(object sender, RoutedEventArgs e)
    {
        bool enabled = RuDirectSwitch.IsChecked == true;
        profile = profile with { RuDirect = enabled };
        try { profiles.Save(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AddEvent("Настройка не сохранена: " + error.Message); }
        if (engine.Current is null) return;
        RuDirectSwitch.IsEnabled = false;
        try
        {
            if (enabled && routing.Snapshot.Happ is not null) await ApplyRuRoutesAsync(CancellationToken.None);
            else await RemoveRuRoutesAsync();
        }
        finally { RuDirectSwitch.IsEnabled = true; }
    }

    // Roblox images come from rbxcdn.com, which the provider's DNS often breaks; public DNS fixes them while the bypass runs.
    private async Task ApplyRobloxDnsAsync(CancellationToken token)
    {
        try
        {
            await engine.ApplyDnsFixAsync(token);
            AddEvent("Защищённый DNS включён: YouTube и картинки Roblox больше не зависят от DNS провайдера. При выключении верну твой DNS.");
        }
        // DNS is a bonus: whatever goes wrong here, the bypass itself keeps running.
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AddEvent("DNS для картинок Roblox не изменён. " + error.Message);
        }
    }

    private async Task RestoreRobloxDnsAsync()
    {
        // A failed restore must never keep the bypass from stopping.
        try
        {
            bool applied = DnsFix.Pending(DnsFix.BackupFile(DataDirectory));
            await engine.RestoreDnsFixAsync();
            if (applied) AddEvent("Защищённый DNS выключен, вернул DNS провайдера.");
        }
        catch (Exception error)
        {
            AddEvent("Не получилось вернуть DNS. " + error.Message);
        }
    }

    private async void ToggleRobloxDns(object sender, RoutedEventArgs e)
    {
        bool enabled = RobloxDnsSwitch.IsChecked == true;
        profile = profile with { RobloxDns = enabled };
        try { profiles.Save(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AddEvent($"Настройка не сохранена: {error.Message}"); }
        if (engineStop is not null || engine.Current is null) return;
        RobloxDnsSwitch.IsEnabled = false;
        try
        {
            if (enabled) await ApplyRobloxDnsAsync(CancellationToken.None);
            else await RestoreRobloxDnsAsync();
        }
        finally { RobloxDnsSwitch.IsEnabled = true; }
    }

    private async Task TuneAsync(BypassTargets targets, bool extended, CancellationToken token,
        IReadOnlySet<string>? repair = null)
    {
        Uri? watch = repair is null && targets.HasFlag(BypassTargets.YouTube) ? WatchUrl() : null;
        routing.Refresh();
        var adapter = routing.Snapshot.Direct;
        string? key = adapter is null ? null : NetworkProfile.StrategyKey(adapter, targets);
        var preferred = key is null ? null : profile.Strategies?.GetValueOrDefault(key) ??
            profile.Strategies?.GetValueOrDefault(adapter!.NetworkKey);
        if (adapter is not null && BypassProfiles.Find(preferred) is { } cached &&
            (cached.Targets != targets || !profile.IsValidated(adapter, cached, DateTimeOffset.UtcNow)))
            preferred = null;
        var tuner = new StrategyTuner(engine, routing, QueueEvent);
        var result = await tuner.TuneAsync(targets, preferred, watch, extended, token, repair, profile.DomainExceptions);
        if (result.Strategy is { } id && adapter is not null && key is not null)
        {
            var strategy = BypassProfiles.Find(id) ?? throw new InvalidOperationException("Неизвестная стратегия подбора.");
            var strategies = new Dictionary<string, string>(profile.Strategies ?? []);
            var validations = new Dictionary<string, StrategyValidation>(profile.Validations ?? []);
            strategies[key] = id;
            validations[key] = profile.Validate(adapter, strategy, DateTimeOffset.UtcNow);
            var updated = profile with { Strategies = strategies, Validations = validations };
            recovery.Started();
            profiles.Save(updated);
            profile = updated;
        }
        engineMessage = Plain(result.Explanation);
        AddEvent(result.Explanation);
    }

    private Task RunEngineWorkAsync(Func<CancellationToken, Task> work, Action? failed = null)
    {
        if (engineStop is not null || closing) return Task.CompletedTask;
        CancelChecks();
        ClearResults();
        bypassHealth.ResetSamples();
        var stop = new CancellationTokenSource();
        engineStop = stop;
        engineError = null;
        engineMessage = "Работаю с движком…";
        RenderState();
        engineWork = ExecuteAsync();
        return engineWork;

        async Task ExecuteAsync()
        {
            try { await work(stop.Token); }
            catch (OperationCanceledException) { engineMessage = "Операция отменена."; }
            catch (Exception error)
            {
                engineError = engineMessage = Plain(error.Message);
                AddEvent(error.Message);
                failed?.Invoke();
            }
            finally
            {
                stop.Dispose();
                engineStop = null;
                if (!closing) ShowNetwork();
                RenderState();
                if (engine.Current is not null || probeRequested) BeginDiagnostics(background: true);
            }
        }
    }

    private void CancelEngineWork(object sender, RoutedEventArgs e)
    {
        recovery.Reset();
        engineStop?.Cancel();
    }

    private void OnEngineExit(string strategy, int code) => Dispatcher.BeginInvoke(() =>
    {
        if (closing || engineStop is not null || engine.Current is not null) return;
        recovery.ScheduleAfterExit(strategy);
        engineMessage = $"Движок остановился с кодом {code}. " + (recovery.Strategy is null ?
            "Перезапуски закончились, включи обход ещё раз." : "Сейчас перезапущу.");
        AddEvent(engineMessage);
        RefreshNetworkState(recheck: true);
        RenderState();
    });

    private void ShowInfo(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // Author channel and donation page open in the default browser (or Telegram for t.me).
    private void OpenLink(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo((string)((Button)sender).Tag) { UseShellExecute = true }); }
        catch (Win32Exception error) { AddEvent("Ссылка не открылась: " + error.Message); }
    }

    private void QueueEvent(string message) => Dispatcher.BeginInvoke(() => { if (!closing) AddEvent(message); });

    private void AddEvent(string message)
    {
        if (Events.Items.Count >= 200) Events.Items.RemoveAt(Events.Items.Count - 1);
        Events.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}   {Plain(message)}");
    }

    private void ClearEvents(object sender, RoutedEventArgs e) => Events.Items.Clear();

    private void ShowPage(object sender, RoutedEventArgs e) => SelectPage(((Button)sender).Tag switch
    {
        "Services" => ServicesPage,
        "Diagnostics" => DiagnosticsPage,
        "Journal" => JournalPage,
        "Games" => GamesPage,
        _ => HomePage
    });

    private CancellationTokenSource? gameSearch;

    private void GameQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SearchGames(sender, e);
    }

    // Игры появляются по мере ввода: после паузы 400 мс берём лучшую подсказку Roblox ("mur" -> "murder mystery 2")
    // и ищем по ней, поэтому популярная игра оказывается первой. Пауза бережёт лимит запросов Roblox.
    private async void GameQueryChanged(object sender, TextChangedEventArgs e)
    {
        gameSearch?.Cancel();
        var stop = gameSearch = new CancellationTokenSource();
        string typed = GameQuery.Text.Trim();
        if (typed.Length < 2) { GameSearchButton.IsEnabled = true; return; }
        try
        {
            await Task.Delay(400, stop.Token);
            string query = typed;
            try
            {
                var suggestions = await RobloxGames.SuggestAsync(typed, stop.Token);
                if (suggestions.FirstOrDefault(item => item.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) is { } best)
                    query = best;
            }
            catch (Exception error) when (error is HttpRequestException or JsonException) { }
            await RunGameSearchAsync(query, stop);
        }
        catch (OperationCanceledException) { }
    }

    private async void SearchGames(object sender, RoutedEventArgs e)
    {
        string query = GameQuery.Text.Trim();
        if (query.Length == 0) { GameStatus.Text = "Введи название игры."; return; }
        gameSearch?.Cancel();
        var stop = gameSearch = new CancellationTokenSource();
        await RunGameSearchAsync(query, stop);
    }

    private async Task RunGameSearchAsync(string query, CancellationTokenSource stop)
    {
        GameSearchButton.IsEnabled = false;
        GameStatus.Text = "Ищу…";
        try
        {
            var found = await RobloxGames.SearchAsync(query, stop.Token);
            if (stop.IsCancellationRequested) return;
            GameResults.ItemsSource = found;
            GameStatus.Text = found.Count == 0 ? "Ничего не нашлось. Попробуй другое название." : $"Найдено: {found.Count}";
            _ = LoadIconsAsync(found, stop.Token);
            _ = LoadPingsAsync(found, stop.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            if (stop.IsCancellationRequested) return;
            GameResults.ItemsSource = null;
            GameStatus.Text = "Поиск не сработал. Включи обход и проверь интернет.";
            AddEvent("Поиск игр Roblox: " + error.Message);
        }
        finally { if (gameSearch == stop) GameSearchButton.IsEnabled = true; }
    }

    private static async Task LoadIconsAsync(IReadOnlyList<RobloxGame> games, CancellationToken token)
    {
        try
        {
            var icons = await RobloxGames.IconsAsync(games.Select(game => game.UniverseId), token).ConfigureAwait(true);
            foreach (var game in games)
            {
                if (!icons.TryGetValue(game.UniverseId, out var uri)) continue;
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = uri;
                image.DecodePixelWidth = 96;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                game.Icon = image;
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException) { }
    }

    // Пинг для первых трёх игр по очереди: Roblox быстро отвечает 429 на частые запросы списка серверов.
    private static async Task LoadPingsAsync(IReadOnlyList<RobloxGame> games, CancellationToken token)
    {
        foreach (var game in games.Take(3))
        {
            try { game.Ping = await RobloxGames.TypicalPingAsync(game.PlaceId, token).ConfigureAwait(true); }
            catch (OperationCanceledException) { return; } // начали новый поиск
            catch (Exception error) when (error is HttpRequestException or JsonException) { return; }
        }
    }

    private void PlayGame(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not long placeId) return;
        try { RobloxGames.Launch(placeId); }
        catch (Win32Exception error)
        {
            Dialog.ShowMessage(error.Message, "Roblox Player не открылся", this);
        }
    }

    private void SelectPage(FrameworkElement page)
    {
        HomePage.Visibility = page == HomePage ? Visibility.Visible : Visibility.Hidden;
        foreach (var section in new FrameworkElement[] { ServicesPage, DiagnosticsPage, JournalPage, GamesPage })
            section.Visibility = section == page ? Visibility.Visible : Visibility.Collapsed;
    }

    // The services the bypass opens, sitting on the orb ring at 8, 12 and 4 o'clock.
    // Grey and cut through until the bypass works for them; then they are mended one by one.
    private static readonly (string Name, Color Brand, string Glyph)[] ServiceGlyphs =
    [
        ("YouTube", Color.FromRgb(0xFF, 0x33, 0x33), "M 23.498 6.186 a 3.016 3.016 0 0 0 -2.122 -2.136 C 19.505 3.545 12 3.545 12 3.545 s -7.505 0 -9.377 .505 A 3.017 3.017 0 0 0 .502 6.186 C 0 8.07 0 12 0 12 s 0 3.93 .502 5.814 a 3.016 3.016 0 0 0 2.122 2.136 c 1.871 .505 9.376 .505 9.376 .505 s 7.505 0 9.377 -.505 a 3.015 3.015 0 0 0 2.122 -2.136 C 24 15.93 24 12 24 12 s 0 -3.93 -.502 -5.814 z M 9.545 15.568 V 8.432 L 15.818 12 l -6.273 3.568 z"),
        ("Discord", Color.FromRgb(0x58, 0x65, 0xF2), "M 20.317 4.3698 a 19.7913 19.7913 0 0 0 -4.8851 -1.5152 .0741 .0741 0 0 0 -.0785 .0371 c -.211 .3753 -.4447 .8648 -.6083 1.2495 -1.8447 -.2762 -3.68 -.2762 -5.4868 0 -.1636 -.3933 -.4058 -.8742 -.6177 -1.2495 a .077 .077 0 0 0 -.0785 -.037 19.7363 19.7363 0 0 0 -4.8852 1.515 .0699 .0699 0 0 0 -.0321 .0277 C .5334 9.0458 -.319 13.5799 .0992 18.0578 a .0824 .0824 0 0 0 .0312 .0561 c 2.0528 1.5076 4.0413 2.4228 5.9929 3.0294 a .0777 .0777 0 0 0 .0842 -.0276 c .4616 -.6304 .8731 -1.2952 1.226 -1.9942 a .076 .076 0 0 0 -.0416 -.1057 c -.6528 -.2476 -1.2743 -.5495 -1.8722 -.8923 a .077 .077 0 0 1 -.0076 -.1277 c .1258 -.0943 .2517 -.1923 .3718 -.2914 a .0743 .0743 0 0 1 .0776 -.0105 c 3.9278 1.7933 8.18 1.7933 12.0614 0 a .0739 .0739 0 0 1 .0785 .0095 c .1202 .099 .246 .1981 .3728 .2924 a .077 .077 0 0 1 -.0066 .1276 12.2986 12.2986 0 0 1 -1.873 .8914 .0766 .0766 0 0 0 -.0407 .1067 c .3604 .698 .7719 1.3628 1.225 1.9932 a .076 .076 0 0 0 .0842 .0286 c 1.961 -.6067 3.9495 -1.5219 6.0023 -3.0294 a .077 .077 0 0 0 .0313 -.0552 c .5004 -5.177 -.8382 -9.6739 -3.5485 -13.6604 a .061 .061 0 0 0 -.0312 -.0286 z M 8.02 15.3312 c -1.1825 0 -2.1569 -1.0857 -2.1569 -2.419 0 -1.3332 .9555 -2.4189 2.157 -2.4189 1.2108 0 2.1757 1.0952 2.1568 2.419 0 1.3332 -.9555 2.4189 -2.1569 2.4189 z m 7.9748 0 c -1.1825 0 -2.1569 -1.0857 -2.1569 -2.419 0 -1.3332 .9554 -2.4189 2.1569 -2.4189 1.2108 0 2.1757 1.0952 2.1568 2.419 0 1.3332 -.946 2.4189 -2.1568 2.4189 Z"),
        ("Roblox", Color.FromRgb(0xF2, 0xF2, 0xF3), "M18.926 23.998 0 18.892 5.075 .002 24 5.108 Z M15.348 10.09 10.066 8.637 8.652 13.91 13.934 15.363 Z")
    ];

    private void BuildServiceTiles()
    {
        const double Size = 40, Ring = 86, Centre = 136;
        double[] angles = [150, 270, 30];
        var surface = (Brush)FindResource("Surface");
        foreach (var ((name, brand, glyph), angle) in ServiceGlyphs.Zip(angles))
        {
            var paint = new SolidColorBrush(Broken);
            var pop = new ScaleTransform(1, 1, Size / 2, Size / 2);
            var cut = new ScaleTransform(1, 1, 30, 10);
            // A gap in the surface colour with a thin grey line inside reads as a crack through the logo.
            var crack = new Canvas { RenderTransform = cut, IsHitTestVisible = false };
            foreach (var (stroke, thickness) in new[] { (surface, 6.0), ((Brush)FindResource("TextSecondary"), 2.0) })
                crack.Children.Add(new Shapes.Line
                {
                    X1 = 10, Y1 = 30, X2 = 30, Y2 = 10, Stroke = stroke, StrokeThickness = thickness,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                });
            var face = new Grid { Width = Size, Height = Size };
            face.Children.Add(new Shapes.Path { Data = Geometry.Parse(glyph), Fill = paint, Width = 18, Height = 18, Stretch = Stretch.Uniform });
            face.Children.Add(crack);
            var tile = new Border
            {
                Child = face, Background = surface, BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13), RenderTransform = pop
            };
            AutomationProperties.SetName(tile, name);
            double radians = angle * Math.PI / 180;
            Canvas.SetLeft(tile, Centre + Ring * Math.Cos(radians) - Size / 2);
            Canvas.SetTop(tile, Centre + Ring * Math.Sin(radians) - Size / 2);
            ServiceIcons.Children.Add(tile);
            services.Add(new ServiceTile(name, brand, paint, pop, cut));
        }
    }

    // A service counts as fixed while the bypass runs and no measured check for it has failed.
    private void ShowServices(bool running)
    {
        foreach (var service in services)
        {
            bool works = running && !results.Any(result => !result.Unmeasured && !result.Passed &&
                result.Scenario.StartsWith(service.Name, StringComparison.Ordinal));
            if (service.Fixed == works) continue;
            service.Fixed = works;
            service.Paint.Color = works ? service.Brand : Broken;
            double scale = works ? 0 : 1;
            service.Cut.ScaleX = scale;
            service.Cut.ScaleY = scale;
        }
    }

    private void ApplyLook(Look next)
    {
        if (look == next) return;
        look = next;
        bool awake = next is Look.On or Look.Busy or Look.Warning;
        Color color = next switch { Look.On or Look.Busy => DotOn, Look.Warning or Look.Error => DotWarning, _ => DotOff };
        RingBrush.Color = next == Look.Off ? Color.FromRgb(0x2A, 0x2A, 0x30) : color;
        Glow.Opacity = next is Look.On or Look.Busy ? 1 : 0;

        // Asleep: shades up on the forehead, closed eyes, Zzz. Awake: shades down and a smile.
        ShadesShift.Y = awake ? 0 : -110;
        Eyes.Opacity = Flat.Opacity = Zzz.Opacity = awake ? 0 : 1;
        Smile.Opacity = awake ? 1 : 0;
    }

    private void BringToFront()
    {
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void OnVisibilityChanged()
    {
        SetEfficiencyMode(!IsVisible);
        networkTimer.Interval = TimeSpan.FromSeconds(IsVisible ? 15 : 30);
        if (!IsVisible) Dispatcher.BeginInvoke(TrimMemory, DispatcherPriority.ApplicationIdle);
    }

    // In the tray the window needs none of its rendering caches; give the memory back to Windows.
    private void TrimMemory()
    {
        if (IsVisible || closing) return;
        ReleaseMemory();
    }

    private static void ReleaseMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: true);
        _ = SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);

    // Windows 11 efficiency mode (EcoQoS) for the hidden window; winws runs in its own process and is not affected.
    private static void SetEfficiencyMode(bool enabled)
    {
        var state = new PowerThrottlingState { Version = 1, ControlMask = 1, StateMask = enabled ? 1u : 0u };
        _ = SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, uint size);

    private void ToggleTelegram(object sender, RoutedEventArgs e)
    {
        if (TelegramSwitch.IsChecked == true) StartTelegram(openApp: true);
        else _ = StopTelegramAsync();
    }

    private void StartTelegram(bool openApp)
    {
        try
        {
            telegram ??= new TelegramBridge(TelegramBridge.DefaultDomain, TelegramSecret(), QueueEvent);
            if (!telegram.IsRunning) telegram.Start();
            File.WriteAllText(TelegramKeyFile + ".on", "");
            if (openApp) OpenTelegram(this, new RoutedEventArgs());
            else TelegramState.Text = "Прокси работает";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            _ = telegram?.DisposeAsync();
            telegram = null;
            TelegramState.Text = Plain(error.Message);
        }
        TelegramSwitch.IsChecked = telegram is not null;
        TelegramOpen.Visibility = telegram is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task StopTelegramAsync()
    {
        var bridge = telegram;
        telegram = null;
        try { File.Delete(TelegramKeyFile + ".on"); } catch (IOException) { }
        TelegramState.Text = "Прокси выключен";
        TelegramOpen.Visibility = Visibility.Collapsed;
        if (bridge is not null) await bridge.DisposeAsync();
    }

    // Adds the local proxy to Telegram Desktop through its tg:// link.
    private void OpenTelegram(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(TelegramBridge.Link(TelegramSecret())) { UseShellExecute = true });
            TelegramState.Text = "Прокси работает. В Telegram нажми «Подключить»";
        }
        catch (Win32Exception)
        {
            TelegramState.Text = "Telegram Desktop не установлен";
        }
    }

    private static byte[] TelegramSecret()
    {
        try
        {
            if (File.Exists(TelegramKeyFile)) return Convert.FromHexString(File.ReadAllText(TelegramKeyFile).Trim());
        }
        catch (FormatException) { }
        var secret = TelegramBridge.NewSecret();
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(TelegramKeyFile, Convert.ToHexString(secret).ToLower(CultureInfo.InvariantCulture));
        return secret;
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void Quit()
    {
        quitting = true;
        Close();
    }

    // WindowStyle=None loses the Windows 11 rounded corners; ask DWM for them back.
    private void RoundCorners()
    {
        int preference = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref preference, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (canClose || e.Cancel) return;
        e.Cancel = true;
        if (!quitting)
        {
            tray.Show();
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                tray.ShowBalloon("SV FIXER PC", "Работает в фоне. Открыть или выйти можно в меню значка у часов.");
            }
            return;
        }
        if (closing) return;
        closing = true;
        networkTimer.Stop();
        updateTimer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        CancelChecks();
        engineStop?.Cancel();
        try
        {
            if (engineWork is not null) await engineWork;
            await RemoveRuRoutesAsync();
            await engine.DisposeAsync();
            if (telegram is not null) await telegram.DisposeAsync();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException)
        {
            Trace.WriteLine($"Ошибка завершения SV FIXER PC: {error.Message}");
        }
        finally
        {
            tray.Dispose();
            canClose = true;
            // The engine is stopped by now, so the updated launcher can take over WinDivert.
            if (restartWith is not null)
            {
                try { Process.Start(new ProcessStartInfo(restartWith) { UseShellExecute = true }); }
                catch (Win32Exception error) { Trace.WriteLine($"Перезапуск после обновления: {error.Message}"); }
            }
            await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background);
        }
    }

    private enum Look { Off, Busy, On, Warning, Error }
    private sealed record ManualScenario(string Name, string Instructions);

    private sealed class ServiceTile(string name, Color brand, SolidColorBrush paint, ScaleTransform pop, ScaleTransform cut)
    {
        public string Name { get; } = name;
        public Color Brand { get; } = brand;
        public SolidColorBrush Paint { get; } = paint;
        public ScaleTransform Pop { get; } = pop;
        public ScaleTransform Cut { get; } = cut;
        public bool Fixed { get; set; }
    }
}

