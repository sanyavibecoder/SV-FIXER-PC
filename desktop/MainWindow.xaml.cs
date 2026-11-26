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
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private bool applyingRuRoutes;
    private string? ruRoutePath;
    private DateTimeOffset nextRuRouteRefresh;
    private DateTimeOffset nextRuListRefresh;
    private Task? engineWork;
    private string? engineOperation;
    private readonly EngineRecovery recovery = new();
    private readonly BypassHealth bypassHealth = new();
    private bool repairingVideo;
    private DateTimeOffset nextHealthCheck;
    private bool initialized;
    private volatile bool closing;
    private bool canClose;
    // Крестик прячет окно в трей; по-настоящему закрывается только через Quit() (меню трея, обновление, выход из Windows).
    private bool quitting;
    private bool trayHintShown;
    private bool probeRequested;
    private bool intentionalStop;
    private bool restoringStartupDns;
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
    private readonly Stack<(FrameworkElement Page, FrameworkElement Focus)> pageHistory = new();
    private FrameworkElement currentPage = null!;

    public MainWindow()
    {
        InitializeComponent();
        string version = $"Версия {Installation.CurrentVersion}";
        AboutSettingsRow.Content = AboutVersion.Text = InstalledVersion.Text = version;
        InitializeJournal();
        BuildServiceTiles();
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
        PreviewKeyDown += (_, e) =>
        {
            bool back = e.Key == Key.Escape || (e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt);
            if (back && GoBack()) e.Handled = true;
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
        RuDirectDomainsInput.Text = string.Join(Environment.NewLine, profile.RuDirectDomains);
        RobloxDnsSwitch.IsChecked = profile.RobloxDns;
        RuDirectSwitch.IsChecked = profile.RuDirect;
        if (RuRoutes.HasLegacyRoutesThisBoot(DataDirectory))
            AddEvent("[Российские сайты напрямую] Могли остаться маршруты старой версии. Перезагрузи Windows, чтобы их убрать.");
        if (File.Exists(DnsFix.BackupFile(DataDirectory)))
        {
            AddEvent("С прошлого запуска осталась резервная копия DNS. Восстановлю настройки без включения обхода.");
            Loaded += RestoreStartupDns;
        }
        InitializeDiagnostics();
        SelectPage(HomePage);
        initialized = true;
        ShowNetwork();
        RenderState();
        networkTimer.Tick += (_, _) => RefreshNetworkState();
        networkTimer.Start();
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        if (File.Exists(TelegramKeyFile + ".on")) StartTelegram(openApp: false);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        InitializeUpdates();
    }

    private async void RestoreStartupDns(object sender, RoutedEventArgs e)
    {
        Loaded -= RestoreStartupDns;
        if (closing || !File.Exists(DnsFix.BackupFile(DataDirectory))) return;
        restoringStartupDns = true;
        try
        {
            await RunEngineWorkAsync(async token =>
            {
                AddEvent("[Восстановление DNS] Возвращаю настройки после незавершённого сеанса.");
                await engine.RestoreDnsFixAsync(token);
                AddEvent("[Восстановление DNS] Настройки восстановлены; обход не включался.");
            });
        }
        finally
        {
            restoringStartupDns = false;
            if (!closing && File.Exists(DnsFix.BackupFile(DataDirectory)) && engineError is null)
            {
                engineError = "Восстановление DNS не завершено. Открой приложение повторно и подтверди запрос прав Windows.";
                AddEvent("[Восстановление DNS] " + engineError);
            }
            RenderState();
        }
    }

    private static void SetStatusText(TextBlock status, string text)
    {
        if (status.Text == text) return;
        status.Text = text;
        if (status.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>Повторный запуск попросил показать окно.</summary>
    internal void ShowFromOutside()
    {
        ShowFromTray();
        BringToFront();
    }

    /// <summary>Новая версия или удаление попросили выйти: обход останавливается как при выходе из меню трея.</summary>
    internal void QuitFromOutside()
    {
        restartWith = null;
        Quit();
    }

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
        var (failTitle, failDetail) = SummarizeFailures();
        bool failed = failTitle is not null;
        Status.Text = busy ? (restoringStartupDns ? "Восстанавливаю DNS" : "Включаю") : running ?
            failTitle ?? "Обход включён" :
            recovery.Strategy is not null ? "Перезапускаю" : engineError is not null ? "Не получилось" : "Обход выключен";
        Detail.Text = Plain(engineError ?? (busy ? (restoringStartupDns
            ? "Возвращаю настройки сети после прошлого сеанса. Подтверди запрос Windows, если он появится."
            : "Подбираю настройки под твою сеть.") : running ? (checkStop is not null ?
            "Проверяю доступность сервисов." : failed ? failDetail :
            results.Length > 0 ? CheckSummary.Text : "Результатов проверки сервисов пока нет.")
            : "Нажми на маскота, чтобы включить."));
        tray.SetTip((running && !busy ? failTitle : null) ?? "SV FIXER PC");
        ApplyLook(busy || recovery.Strategy is not null ? Look.Busy : running ? (failed ? Look.Warning : Look.On) :
            engineError is not null ? Look.Error : Look.Off);
        ShowServices(running && !busy && recovery.Strategy is null);
        Power.IsEnabled = !busy;
        DomainExceptions.IsEnabled = !busy && !running && recovery.Strategy is null;
        CheckButton.IsEnabled = checkStop is null && !busy;
        RepairVideoButton.IsEnabled = checkStop is null && !busy && current?.Targets.HasFlag(BypassTargets.YouTube) == true;
        CancelChecksButton.IsEnabled = checkStop is not null || repairingVideo;
        CancelChecksButton.Visibility = CancelChecksButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = results.Length != 0 || manualResults.Count != 0;
        ExportButton.Visibility = ExportButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        ManualResultActions.IsEnabled = !busy;
        CancelMainButton.IsEnabled = busy;
        CancelMainButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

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
        string previousPath = routing.Snapshot.PathSignature;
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
            if (changed && previousPath != routing.Snapshot.PathSignature) AddEvent("Сетевой маршрут изменился.");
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
        if (engineStop is null && engine.Current is not null && profile.RuDirect && !applyingRuRoutes)
        {
            var current = routing.Snapshot;
            if (RuRoutes.Needed(current))
            {
                if (recheck || ruRoutePath != current.PathSignature || DateTimeOffset.UtcNow >= nextRuRouteRefresh)
                    _ = ApplyRuRoutesAsync(CancellationToken.None);
            }
            else if (ruRoutePath is not null) _ = RemoveRuRoutesAsync();
        }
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
        if (routing.Refresh())
        {
            bypassHealth.ResetSamples();
            ClearResults();
        }
        ShowNetwork();
        BeginDiagnostics();
    }

    private Uri? WatchUrl()
    {
        string text = VideoUrl.Text.Trim();
        if (text.Length == 0) return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && Diagnostics.IsVideoUrl(uri)) return uri;
        throw new FormatException("Укажи ссылку на видео YouTube или свежий URL запроса googlevideo.com/videoplayback.");
    }

    private async void RepairVideo(object sender, RoutedEventArgs e)
    {
        if (checkStop is not null || engine.Current is not { } current || !current.Targets.HasFlag(BypassTargets.YouTube)) return;
        Uri? watch;
        try { watch = WatchUrl(); }
        catch (FormatException error) { SetPendingCheckSummary(error.Message); return; }
        if (watch is null)
        {
            SetPendingCheckSummary("Вставь ссылку на видео, которое зависает.");
            VideoUrl.Focus();
            return;
        }
        routing.Refresh();
        if (!CanAutoRepair)
        {
            SetPendingCheckSummary("Для восстановления видео нужен автоматический режим и прямой маршрут Windows без активного туннеля.");
            return;
        }
        repairingVideo = true;
        try
        {
            await RunEngineWorkAsync(token => TuneAsync(current.Targets, true, token,
                new HashSet<string> { Diagnostics.YouTubeMedia }, watch), recheckVideo: watch);
        }
        finally
        {
            repairingVideo = false;
            RenderState();
        }
    }

    private async void BeginDiagnostics(bool background = false, Uri? video = null)
    {
        if (closing || checkStop is not null || engineStop is not null) return;
        Uri? watch;
        try { watch = video ?? (background ? null : WatchUrl()); }
        catch (FormatException error) { SetPendingCheckSummary(error.Message); return; }
        var route = routing;
        var network = route.Snapshot;
        var active = engine.Current;
        var targets = active?.Targets ?? Targets;
        if (targets == 0) return;
        using var stop = new CancellationTokenSource();
        checkStop = stop;
        nextHealthCheck = DateTimeOffset.UtcNow.AddSeconds(30);
        probeRequested = true;
        SetPendingCheckSummary("Проверяю доступность сервисов…");
        RenderState();
        IReadOnlySet<string>? repair = null;
        try
        {
            var measured = await new Diagnostics(route).RunSystemAsync(targets, watch, stop.Token, detailed: !background,
                exceptions: active?.DomainExceptions ?? profile.DomainExceptions);
            if (checkStop != stop || stop.IsCancellationRequested || closing) return;
            if (routing != route || route.Snapshot.Signature != network.Signature || engine.Current?.Id != active?.Id)
            {
                ClearResults();
                return;
            }
            results = measured;
            RememberReportRun(measured, background, watch is not null, network.Signature, active?.Id);
            DiagnosticResults.ItemsSource = results.Select(FormatResult).ToArray();
            LogChecks(measured, background);
            SetStatusText(CheckSummary, SummarizeChecks(measured));
            if (background && CanAutoRepair && active is not null)
            {
                // Periodic checks use stable URLs. Expired video links must not initiate a repair.
                repair = bypassHealth.Observe(network.Signature + "|" + active.Id,
                    results.Where(result => result.Scenario != Diagnostics.YouTubeMedia).ToArray());
            }
        }
        catch (OperationCanceledException)
        {
            if (checkStop == stop && !closing) SetPendingCheckSummary("Проверка отменена.");
        }
        catch (Exception error)
        {
            if (checkStop == stop && !closing)
            {
                SetPendingCheckSummary("Не удалось завершить проверку. " + Plain(error.Message));
                AddFailure("Проверка доступности", error);
            }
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
            AddEvent("Повторные сбои проверок " + string.Join(", ", repair) + ". Подбираю другую стратегию.");
            _ = RunEngineWorkAsync(token => TuneAsync(targets, false, token, repair));
        }
    }

    private void CancelChecks(object sender, RoutedEventArgs e)
    {
        if (repairingVideo && engineStop is not null) engineStop.Cancel();
        else CancelChecks();
    }
    private void CancelChecks()
    {
        var stop = checkStop;
        checkStop = null;
        stop?.Cancel();
        if (stop is not null)
        {
            nextHealthCheck = DateTimeOffset.UtcNow.AddSeconds(30);
            SetPendingCheckSummary("Проверка отменена.");
        }
        RenderState();
    }

    private void CancelPowerClickOutsideOrb(object sender, MouseButtonEventArgs e)
    {
        if (!Power.IsMouseCaptured || Keyboard.IsKeyDown(Key.Space) ||
            Power.Template.FindName("OrbHitArea", Power) is not Shapes.Ellipse hitArea ||
            hitArea.RenderedGeometry.FillContains(e.GetPosition(hitArea))) return;

        // ButtonBase checks its rectangular bounds after capturing the mouse.
        e.Handled = true;
        Power.ReleaseMouseCapture();
    }

    private async void ToggleEngine(object sender, RoutedEventArgs e)
    {
        if (engine.Current is not null || recovery.Strategy is not null)
        {
            intentionalStop = true;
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

        intentionalStop = false;
        await RunEngineWorkAsync(async token =>
        {
            profile = profile with { Mode = BypassMode.Automatic, Targets = Targets };
            profiles.Save(profile);
            recovery.Reset();
            await StartEngineAsync(BypassProfiles.WithExceptions(PreferredStrategy(), profile.DomainExceptions ?? []).Id, token);
        });
    }

    // The strategy that last worked on this network, otherwise the general default.
    private EngineStrategy PreferredStrategy()
    {
        routing.Refresh();
        var choices = BypassProfiles.For(Targets);
        var adapter = routing.Snapshot.Direct;
        string? saved = adapter is null ? null : profile.Strategies?.GetValueOrDefault(NetworkProfile.StrategyKey(adapter, Targets));
        var preferred = BypassProfiles.Find(saved?.Split('~', 2)[0]);
        return preferred?.Targets == Targets ? preferred :
            choices.FirstOrDefault(item => item.Family == "fake-split") ?? choices[0];
    }

    private async Task StartEngineAsync(string strategy, CancellationToken token)
    {
        AddEvent($"[Обход] Запрошен запуск стратегии {strategy}; DNS: {profile.RobloxDns}; режим: {ModeName(profile.Mode)}.");
        await engine.StartAsync(strategy, token);
        recovery.Started();
        engineMessage = "Движок запущен.";
        if (profile.RobloxDns) await ApplyRobloxDnsAsync(token);
        await ApplyRuRoutesAsync(token);
        if (engine.Current is null && engine.LastExit is { Unexpected: true } exit && !token.IsCancellationRequested)
        {
            engineError = engineMessage = Plain(exit.Reason);
            recovery.ScheduleAfterExit(strategy);
        }
    }

    private async Task ApplyRuRoutesAsync(CancellationToken token)
    {
        var current = routing.Snapshot;
        if (closing || applyingRuRoutes || !profile.RuDirect || !RuRoutes.Needed(current) || engine.Current is null) return;
        applyingRuRoutes = true;
        ruRoutePath = current.PathSignature;
        var now = DateTimeOffset.UtcNow;
        nextRuRouteRefresh = now.AddMinutes(2);
        try
        {
            if (current.Happ is not null && now >= nextRuListRefresh)
            {
                nextRuListRefresh = now.AddMinutes(30);
                await RuRoutes.EnsureListAsync(DataDirectory, token);
            }
            if (!closing && profile.RuDirect && RuRoutes.Needed(routing.Snapshot) && engine.Current is not null)
                await engine.ApplyRuRoutesAsync(profile.RuDirectDomains, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AddFailure("Обновление маршрутов российских сайтов", error);
        }
        finally
        {
            applyingRuRoutes = false;
            ApplyPendingRuRoutes();
        }
    }

    private void ApplyPendingRuRoutes()
    {
        if (nextRuRouteRefresh == default && engineStop is null) _ = ApplyRuRoutesAsync(CancellationToken.None);
    }

    private async Task RemoveRuRoutesAsync()
    {
        ruRoutePath = null;
        try { await engine.RemoveRuRoutesAsync(); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AddFailure("Восстановление маршрутов", error);
        }
    }

    private async void ToggleRuDirect(object sender, RoutedEventArgs e)
    {
        bool enabled = RuDirectSwitch.IsChecked == true;
        var updated = profile with { RuDirect = enabled };
        try { profiles.Save(updated); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RuDirectSwitch.IsChecked = profile.RuDirect;
            AddEvent("Настройка не сохранена: " + error.Message);
            return;
        }
        profile = updated;
        if (engine.Current is null) return;
        RuDirectSwitch.IsEnabled = false;
        try
        {
            if (enabled && RuRoutes.Needed(routing.Snapshot)) await ApplyRuRoutesAsync(CancellationToken.None);
            else await RemoveRuRoutesAsync();
        }
        finally { RuDirectSwitch.IsEnabled = true; }
    }

    private async Task ApplyRobloxDnsAsync(CancellationToken token)
    {
        try
        {
            await engine.ApplyDnsFixAsync(token);
        }
        // DNS is a bonus: whatever goes wrong here, the bypass itself keeps running.
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AddFailure("Настройка защищённого DNS", error);
        }
    }

    private async Task RestoreRobloxDnsAsync()
    {
        // A failed restore must never keep the bypass from stopping.
        try
        {
            await engine.RestoreDnsFixAsync();
        }
        catch (Exception error)
        {
            AddFailure("Восстановление DNS", error);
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
        IReadOnlySet<string>? repair = null, Uri? watch = null)
    {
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

    private Task RunEngineWorkAsync(Func<CancellationToken, Task> work, Action? failed = null, Uri? recheckVideo = null)
    {
        if (engineStop is not null || closing) return Task.CompletedTask;
        CancelChecks();
        ClearResults();
        bypassHealth.ResetSamples();
        var stop = new CancellationTokenSource();
        string operation = Guid.NewGuid().ToString("N")[..6];
        Volatile.Write(ref engineOperation, operation);
        var duration = Stopwatch.StartNew();
        AddEvent($"[Обход {operation}] Начало операции; текущая стратегия: {engine.Current?.Id ?? "нет"}.");
        engineStop = stop;
        engineError = null;
        engineMessage = "Работаю с движком…";
        if (recheckVideo is not null)
        {
            VideoRepairStatus.Visibility = Visibility.Visible;
            SetStatusText(VideoRepairStatus, "Проверяю загрузку фрагмента видео по TCP и подбираю стратегию…");
        }
        RenderState();
        engineWork = ExecuteAsync();
        return engineWork;

        async Task ExecuteAsync()
        {
            try
            {
                await work(stop.Token);
                AddEvent($"[Обход {operation}] Операция завершена за {duration.ElapsedMilliseconds} мс; стратегия: {engine.Current?.Id ?? "нет"}.");
            }
            catch (OperationCanceledException)
            {
                engineMessage = "Операция отменена.";
                AddEvent($"[Обход {operation}] Отмена после {duration.ElapsedMilliseconds} мс.");
            }
            catch (Exception error)
            {
                engineError = engineMessage = Plain(error.Message);
                AddFailure($"Обход {operation}, {duration.ElapsedMilliseconds} мс", error);
                failed?.Invoke();
            }
            finally
            {
                stop.Dispose();
                engineStop = null;
                ApplyPendingRuRoutes();
                Volatile.Write(ref engineOperation, null);
                if (!closing) ShowNetwork();
                RenderState();
                if (recheckVideo is not null)
                    SetStatusText(VideoRepairStatus, $"Последний подбор для видео в {DateTime.Now:HH:mm}. {engineMessage}");
                if (engine.Current is not null || probeRequested)
                    BeginDiagnostics(background: recheckVideo is null, video: recheckVideo);
            }
        }
    }

    private void CancelEngineWork(object sender, RoutedEventArgs e)
    {
        recovery.Reset();
        engineStop?.Cancel();
    }

    private void OnEngineExit(EngineExit exit) => Dispatcher.BeginInvoke(() =>
    {
        if (closing || intentionalStop || engine.Current is not null) return;
        engineError = Plain(exit.Reason);
        if (engineStop is not null) return;
        recovery.ScheduleAfterExit(exit.Strategy);
        engineMessage = engineError + " " + (recovery.Strategy is null ?
            "Перезапуски закончились, включи обход ещё раз." : "Ожидаю перезапуска.");
        AddEvent(engineMessage);
        RefreshNetworkState(recheck: true);
        RenderState();
    });

    public const string AuthorTelegramUrl = "https://t.me/sanyavibecoder";

    // External links open in the default handler.
    private void OpenLink(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo((string)((Button)sender).Tag) { UseShellExecute = true }); }
        catch (Win32Exception error) { AddEvent("Ссылка не открылась: " + error.Message); }
    }

    private async void ClearEngineCache(object sender, RoutedEventArgs e)
    {
        const string title = "Очистить кэш движка";
        if (closing || !CanClear()) return;
        if (!Dialog.Ask("Удалить подготовленные файлы движка? При следующем включении пакет будет создан заново.",
            title, this)) return;
        // The confirmation pumps dispatcher events, including automatic recovery.
        if (closing || !CanClear()) return;

        ClearEngineCacheButton.IsEnabled = false;
        try
        {
            await RunEngineWorkAsync(async token =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await Task.Run(() => EngineBroker.ClearEngineCacheAsync(App.EngineLauncher, App.PortableLauncher is not null,
                    QueueEvent, timeout.Token));
                engineMessage = "Кэш движка очищен.";
                if (!closing) Dialog.ShowMessage("Кэш очищен. Пакет будет создан при следующем включении обхода.", title, this);
            }, () =>
            {
                if (!closing) Dialog.ShowMessage(engineError ?? "Не удалось очистить кэш движка.", title, this);
            });
        }
        finally { ClearEngineCacheButton.IsEnabled = true; }

        bool CanClear()
        {
            if (engine.Current is null && engineStop is null && recovery.Strategy is null) return true;
            Dialog.ShowMessage("Выключи обход или дождись завершения текущей операции.", title, this);
            return false;
        }
    }

    private void ShowPage(object sender, RoutedEventArgs e)
    {
        var link = (Button)sender;
        (FrameworkElement Page, Button Back)? destination = link.Tag switch
        {
            "Services" => (ServicesPage, SettingsBackButton),
            "RuDirectDomains" => (RuDirectDomainsPage, RuDirectDomainsBackButton),
            "Domains" => (DomainsPage, DomainsBackButton),
            "Diagnostics" => (DiagnosticsPage, DiagnosticsBackButton),
            "Journal" => (JournalPage, JournalBackButton),
            "Support" => (SupportPage, SupportBackButton),
            "Updates" => (UpdatesPage, UpdatesBackButton),
            "About" => (AboutPage, AboutBackButton),
            "Games" => (GamesPage, GamesBackButton),
            _ => null
        };
        if (destination is not { } target || target.Page == currentPage) return;
        if (target.Page == GamesPage && GetRobloxProfile() is null) return;
        pageHistory.Push((currentPage, link));
        SelectPage(target.Page);
        target.Back.Focus();
    }

    private void BackClick(object sender, RoutedEventArgs e) => GoBack();

    private bool GoBack()
    {
        if (currentPage == DomainsPage && !TryCommitDomainExceptions()) return true;
        if (!pageHistory.TryPop(out var previous)) return false;
        SelectPage(previous.Page);
        if (!previous.Focus.Focus() && previous.Page == HomePage) HomeSettingsButton.Focus();
        return true;
    }

    private bool TryCommitDomainExceptions()
    {
        try
        {
            var domains = BypassProfiles.ParseExceptions(DomainExceptions.Text);
            if (!domains.SequenceEqual(profile.DomainExceptions ?? []))
            {
                var updated = profile with { DomainExceptions = domains };
                profiles.Save(updated);
                profile = updated;
            }
            DomainExceptions.Text = string.Join(Environment.NewLine, domains);
            DomainsSaveFailure.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException)
        {
            DomainsSaveFailure.Visibility = Visibility.Visible;
            SetStatusText(DomainsSaveStatus, error is FormatException ? error.Message : "Не удалось сохранить список доменов. Попробуй ещё раз.");
            DomainExceptions.Focus();
            return false;
        }
    }

    private void RuDirectDomainsChanged(object sender, TextChangedEventArgs e)
    {
        if (RuDirectSaveStatus is not null) RuDirectSaveStatus.Visibility = Visibility.Collapsed;
    }

    private void SaveRuDirectDomains(object sender, RoutedEventArgs e)
    {
        string message;
        try
        {
            var domains = RuRoutes.ParseDomains(RuDirectDomainsInput.Text);
            if (!domains.SequenceEqual(profile.RuDirectDomains))
            {
                var updated = profile with { RuDirectDomains = domains };
                profiles.Save(updated);
                profile = updated;
                nextRuRouteRefresh = default;
                ApplyPendingRuRoutes();
            }
            RuDirectDomainsInput.Text = string.Join(Environment.NewLine, domains);
            RuDirectSaveStatus.ClearValue(TextBlock.ForegroundProperty);
            message = "Список сохранён.";
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException)
        {
            RuDirectSaveStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xA1, 0xA1));
            message = error is FormatException ? error.Message : "Не удалось сохранить список доменов. Попробуй ещё раз.";
            RuDirectDomainsInput.Focus();
        }
        RuDirectSaveStatus.Visibility = Visibility.Visible;
        SetStatusText(RuDirectSaveStatus, message);
    }

    private void DiscardDomainChanges(object sender, RoutedEventArgs e)
    {
        DomainExceptions.Text = string.Join(Environment.NewLine, profile.DomainExceptions ?? []);
        GoBack();
    }

    private CancellationTokenSource? gameSearch;

    private void GameQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SearchGames(sender, e);
    }

    // Пауза 400 мс бережёт лимит запросов Roblox. Подсказка может найти игру по началу названия.
    private async void GameQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!initialized || closing) return;
        GameResults.ItemsSource = null;
        await RunGameSearchAsync(GameQuery.Text.Trim(), useSuggestion: true);
    }

    private async void SearchGames(object sender, RoutedEventArgs e) =>
        await RunGameSearchAsync(GameQuery.Text.Trim(), useSuggestion: false);

    private async Task RunGameSearchAsync(string query, bool useSuggestion)
    {
        if (closing) return;
        gameSearch?.Cancel();
        gameSearch = null;
        GameSearchButton.IsEnabled = true;
        if (query.Length == 0)
        {
            GameStatus.Text = "Введи название игры.";
            return;
        }
        if (useSuggestion && query.Length == 1)
        {
            GameStatus.Text = "Введи ещё один символ или нажми «Найти».";
            return;
        }

        using var stop = gameSearch = new CancellationTokenSource();
        var token = stop.Token;
        GameStatus.Text = "Ищу…";
        try
        {
            IReadOnlyList<RobloxGame> found = [];
            if (useSuggestion)
            {
                await Task.Delay(400, token);
                try
                {
                    var suggestions = await RobloxGames.SuggestAsync(query, token);
                    token.ThrowIfCancellationRequested();
                    var best = suggestions.FirstOrDefault(item => item.StartsWith(query, StringComparison.OrdinalIgnoreCase));
                    if (best is not null && !string.Equals(best, query, StringComparison.OrdinalIgnoreCase))
                    {
                        GameSearchButton.IsEnabled = false;
                        found = await RobloxGames.SearchAsync(best, token);
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is (HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)) { }
            }

            token.ThrowIfCancellationRequested();
            if (found.Count == 0)
            {
                GameSearchButton.IsEnabled = false;
                found = await RobloxGames.SearchAsync(query, token);
            }
            token.ThrowIfCancellationRequested();
            GameResults.ItemsSource = found;
            GameStatus.Text = found.Count == 0 ? "Ничего не нашлось. Попробуй другое название." : $"Найдено: {found.Count}";
            GameSearchButton.IsEnabled = true;
            await LoadIconsAsync(found, token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            if (token.IsCancellationRequested) return;
            GameResults.ItemsSource = null;
            GameStatus.Text = "Поиск не сработал. Включи обход и проверь интернет.";
            AddFailure("Поиск игр Roblox", error);
        }
        finally
        {
            if (gameSearch == stop)
            {
                gameSearch = null;
                GameSearchButton.IsEnabled = true;
            }
        }
    }

    private static async Task LoadIconsAsync(IReadOnlyList<RobloxGame> games, CancellationToken token)
    {
        IReadOnlyDictionary<long, Uri> icons;
        try
        {
            icons = await RobloxGames.IconsAsync(games.Select(game => game.UniverseId), token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return;
        }

        await Task.WhenAll(games.Select(LoadIconAsync));

        async Task LoadIconAsync(RobloxGame game)
        {
            if (token.IsCancellationRequested || !icons.TryGetValue(game.UniverseId, out var uri)) return;
            try
            {
                var image = await RobloxGames.LoadIconAsync(uri, token);
                if (!token.IsCancellationRequested) game.Icon = image;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or
                FormatException or NotSupportedException or InvalidOperationException or ArgumentException or COMException) { }
        }
    }

    private RobloxBrowserProfile? GetRobloxProfile()
    {
        var profiles = RobloxExtension.FindProfiles();
        var (saved, isCurrent) = RobloxExtension.ReadSetup();
        var profile = isCurrent && RobloxExtension.IsPrepared ? profiles.FirstOrDefault(profile => profile.Key == saved) : null;
        return profile ?? ShowRobloxSetup(profiles, saved);
    }

    private void ConfigureRobloxExtension(object sender, RoutedEventArgs e) =>
        ShowRobloxSetup(RobloxExtension.FindProfiles(), RobloxExtension.ReadSetup().ProfileKey);

    private RobloxBrowserProfile? ShowRobloxSetup(IReadOnlyList<RobloxBrowserProfile> profiles, string? preferred)
    {
        var setup = new RobloxExtensionWindow(profiles, preferred) { Owner = this };
        if (setup.ShowDialog() != true) return null;
        GameBrowserHelp.Visibility = Visibility.Collapsed;
        return setup.SelectedProfile;
    }

    private void PlayGame(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not RobloxGame game || closing || GetRobloxProfile() is not { } profile) return;
        string address = RobloxExtension.GameAddress(game.PlaceId);
        CopyGameLinkButton.Tag = address;
        GameBrowserHelp.Visibility = Visibility.Visible;
        try
        {
            profile.Open(address);
            SetStatusText(GameBrowserStatus,
                $"Игра открывается в профиле «{profile.DisplayName}». Если панели SV FIXER PC нет, проверь расширение в этом профиле.");
        }
        catch (Win32Exception error)
        {
            AddEvent($"[Ошибка: Запуск браузера для Roblox] Windows {error.NativeErrorCode}");
            SetStatusText(GameBrowserStatus,
                $"Не удалось открыть {profile.BrowserName}. Скопируй ссылку и открой её в профиле с расширением.");
        }
    }

    private void CopyGameLink(object sender, RoutedEventArgs e)
    {
        if (CopyGameLinkButton.Tag is not string address) return;
        try
        {
            Clipboard.SetText(address);
            SetStatusText(GameBrowserStatus, "Ссылка скопирована. Вставь её в адресную строку профиля с расширением.");
        }
        catch (ExternalException)
        {
            SetStatusText(GameBrowserStatus, "Не удалось скопировать ссылку. Попробуй ещё раз.");
        }
    }

    private void SelectPage(FrameworkElement page)
    {
        currentPage = page;
        HomePage.Visibility = page == HomePage ? Visibility.Visible : Visibility.Hidden;
        foreach (var section in new FrameworkElement[]
                 { ServicesPage, RuDirectDomainsPage, DomainsPage, DiagnosticsPage, JournalPage, SupportPage, UpdatesPage, AboutPage, GamesPage })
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

    // YouTube's video tile requires a successful browser playback check.
    private void ShowServices(bool running)
    {
        foreach (var service in services)
        {
            bool works = running && (service.Name switch
            {
                "YouTube" => Passed(Diagnostics.YouTubeSite) &&
                    manualResults.GetValueOrDefault(YouTubePlayback)?.Passed == true,
                "Discord" => Passed(Diagnostics.DiscordGateway),
                "Roblox" => Passed(Diagnostics.RobloxSite) && Passed(Diagnostics.RobloxApi) && Passed(Diagnostics.RobloxAssets),
                _ => false
            }) && !results.Any(result => !result.Unmeasured && !result.Passed && ServiceOf(result.Scenario) == service.Name);
            if (service.Fixed == works) continue;
            service.Fixed = works;
            service.Paint.Color = works ? service.Brand : Broken;
            double scale = works ? 0 : 1;
            service.Cut.ScaleX = scale;
            service.Cut.ScaleY = scale;
        }

        bool Passed(string scenario) => results.Any(result => result.Scenario == scenario && result.Passed);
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
        AddEvent("[Выход] Завершаю сеанс: останавливаю движок и возвращаю настройки DNS.");
        closing = true;
        networkTimer.Stop();
        updateTimer.Stop();
        updateOperation?.Cancel();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        CancelChecks();
        gameSearch?.Cancel();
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
            AddFailure("Завершение приложения", error);
        }
        finally
        {
            AddEvent("[Выход] Обработка завершения окончена.");
            tray.Dispose();
            canClose = true;
            // The engine is stopped by now, so the updated launcher can take over WinDivert.
            if (restartWith is not null)
            {
                try { Process.Start(new ProcessStartInfo(restartWith) { UseShellExecute = true }); }
                catch (Win32Exception error) { AddFailure("Перезапуск после обновления", error); }
            }
            await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background);
        }
    }

    private enum Look { Off, Busy, On, Warning, Error }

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

