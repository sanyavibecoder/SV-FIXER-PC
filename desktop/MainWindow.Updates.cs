using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace ronet111;

public partial class MainWindow
{
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private UpdateInfo? pendingUpdate;
    private CancellationTokenSource? updateOperation;
    private string? restartWith;

    private void InitializeUpdates()
    {
        if (Updater.Enabled)
        {
            Updater.Cleanup(App.PortableLauncher!);
            updateTimer.Tick += async (_, _) =>
            {
                updateTimer.Interval = TimeSpan.FromHours(6);
                await CheckForUpdatesAsync(manual: false);
            };
            updateTimer.Start();
        }
        else UpdateStatus.Text = "Проверка обновлений недоступна в этой сборке.";
        RenderUpdateActions();
    }

    private async void CheckUpdate(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (closing || !Updater.Enabled || updateOperation is not null || (!manual && pendingUpdate is not null)) return;
        using var stop = new CancellationTokenSource();
        updateOperation = stop;
        try
        {
            RenderUpdateActions();
            SetStatusText(UpdateStatus, "Проверяю обновления…");
            var update = await Updater.CheckAsync(stop.Token);
            if (closing) return;
            bool newVersion = pendingUpdate?.Version != update?.Version;
            pendingUpdate = update;
            if (update is null)
            {
                SetStatusText(UpdateStatus, $"Установлена актуальная версия {Updater.Current}.");
                return;
            }

            string available = $"Доступно обновление {update.Version}";
            SetStatusText(UpdateStatus, available + ".");
            UpdateButton.Content = available;
            UpdateButton.ToolTip = "Открыть настройки обновлений";
            if (newVersion)
            {
                InstallUpdateButton.Content = "Установить обновление";
                AddEvent($"Доступна версия {update.Version}.");
                if (!IsVisible || WindowState == WindowState.Minimized)
                {
                    tray.Show();
                    tray.ShowBalloon("SV FIXER PC", $"Доступна версия {update.Version}. Открой приложение, чтобы обновить.");
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
            or IOException or InvalidDataException or InvalidOperationException)
        {
            if (closing) return;
            Trace.WriteLine($"Проверка обновлений: {error.Message}");
            string detail = error switch
            {
                InvalidDataException => " " + error.Message,
                OperationCanceledException => " Сервер не ответил вовремя.",
                _ => " Не удалось получить сведения о выпуске."
            };
            if (pendingUpdate is { } previous) detail += $" Ранее найдена версия {previous.Version}.";
            SetStatusText(UpdateStatus, "Не удалось проверить обновления." + detail);
        }
        finally
        {
            updateOperation = null;
            if (!closing) RenderUpdateActions();
        }
    }

    private void RenderUpdateActions()
    {
        bool idle = updateOperation is null;
        bool available = pendingUpdate is not null;
        CheckUpdateButton.IsEnabled = Updater.Enabled && idle;
        CheckUpdateButton.Visibility = Updater.Enabled ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdateButton.Style = (Style)FindResource(available ? "SettingsAction" : "SettingsPrimary");
        InstallUpdateButton.IsEnabled = idle;
        UpdateButton.Visibility = InstallUpdateButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateSettingsRow.Content = pendingUpdate is { } update ? $"Доступна версия {update.Version}" :
            Updater.Enabled ? "Проверка и установка новой версии" : "Недоступны в этой сборке";
    }

    private async void InstallUpdate(object sender, RoutedEventArgs e)
    {
        if (closing || updateOperation is not null || pendingUpdate is not { } update ||
            App.PortableLauncher is not { } launcher) return;
        using var stop = new CancellationTokenSource();
        updateOperation = stop;
        try
        {
            RenderUpdateActions();
            InstallUpdateButton.Content = "Скачиваю 0%";
            SetStatusText(UpdateStatus, $"Скачиваю обновление {update.Version}…");
            var progress = new Progress<double>(share =>
            {
                if (updateOperation == stop && !closing) InstallUpdateButton.Content = $"Скачиваю {share:P0}";
            });
            string downloaded = await Updater.DownloadAsync(update, launcher, progress, stop.Token);
            if (closing) return;
            InstallUpdateButton.Content = "Устанавливаю…";
            SetStatusText(UpdateStatus, $"Устанавливаю обновление {update.Version}…");
            Updater.Apply(launcher, downloaded);
            Installation.RecordVersion(update.Version);
            AddEvent($"Обновление {update.Version} установлено, перезапускаю.");
            restartWith = launcher;
            Quit();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            if (closing) return;
            AddEvent("Обновление не установлено: " + error.Message);
            InstallUpdateButton.Content = "Повторить установку";
            SetStatusText(UpdateStatus, $"Не удалось установить обновление {update.Version}. Попробуй ещё раз.");
        }
        finally
        {
            updateOperation = null;
            if (!closing) RenderUpdateActions();
        }
    }
}
