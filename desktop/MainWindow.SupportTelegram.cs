using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace ronet111;

public partial class MainWindow
{
    private const string SupportTelegramUser = "sanyaromatic";
    private static readonly string SupportReportDirectory = Path.Combine(App.DataDirectory, "support-reports");
    private string? supportReportPath;

    private async void PrepareSupportReport(object sender, RoutedEventArgs e) =>
        await RunSupportReportActionAsync(async report =>
        {
            Directory.CreateDirectory(SupportReportDirectory);
            string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string path = Path.Combine(SupportReportDirectory, $"SV-FIXER-PC-report-{timestamp}.txt");
            await File.WriteAllTextAsync(path, report, new UTF8Encoding(false));
            supportReportPath = path;
            SupportTelegramActions.Visibility = Visibility.Visible;
            if (!closing) OpenReportChat(path);
        }, "Не удалось подготовить отчёт");

    private async Task RunSupportReportActionAsync(Func<string, Task> useReport, string failureTitle)
    {
        if (closing || !PrepareSupportReportButton.IsEnabled) return;
        PrepareSupportReportButton.IsEnabled = false;
        SupportReportStatus.Visibility = Visibility.Visible;
        SetStatusText(SupportReportStatus, "Собираю отчёт…");
        SupportReportActions.IsEnabled = false;

        try
        {
            string report = await BuildSupportReportAsync();
            if (!closing) await useReport(report);
        }
        catch (Exception error)
        {
            SetStatusText(SupportReportStatus, failureTitle + ".");
            if (!closing) Dialog.ShowMessage(error.Message, failureTitle, this);
        }
        finally
        {
            PrepareSupportReportButton.IsEnabled = true;
            SupportReportActions.IsEnabled = true;
        }
    }

    private void OpenSupportTelegram(object sender, RoutedEventArgs e)
    {
        if (FindSupportReport() is { } path) OpenReportChat(path);
    }

    private void OpenReportChat(string path)
    {
        bool copied;
        try
        {
            Clipboard.SetFileDropList(new StringCollection { path });
            copied = true;
        }
        catch (ExternalException) { copied = false; }

        string chat = TryOpenSupportTelegram() ? $"В чате @{SupportTelegramUser}" :
            $"Открой чат @{SupportTelegramUser} вручную. Затем";
        string attach = copied ? "вставь файл через Ctrl+V. Если вставка недоступна, нажми «Показать файл» и прикрепи его вручную." :
            "прикрепи файл вручную через «Показать файл».";
        SetStatusText(SupportReportStatus, $"Отчёт готов. {chat} {attach} Нажми «Отправить» в Telegram.");
    }

    private static bool TryOpenSupportTelegram()
    {
        try
        {
            try
            {
                Process.Start(new ProcessStartInfo($"tg://resolve?domain={SupportTelegramUser}") { UseShellExecute = true });
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                Process.Start(new ProcessStartInfo($"https://t.me/{SupportTelegramUser}") { UseShellExecute = true });
            }
            return true;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private string? FindSupportReport()
    {
        if (supportReportPath is { } path && File.Exists(path)) return path;
        SetStatusText(SupportReportStatus, "Файл отчёта недоступен. Нажми «Отправить отчёт админу», чтобы собрать его заново.");
        return null;
    }

    private void ShowSupportReportFile(object sender, RoutedEventArgs e)
    {
        if (FindSupportReport() is not { } path) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Dialog.ShowMessage($"Открой этот файл вручную.\n\n{path}", "Не удалось показать файл", this);
        }
    }

    private async void CopyReport(object sender, RoutedEventArgs e) =>
        await RunSupportReportActionAsync(report =>
        {
            Clipboard.SetText(report);
            SetStatusText(SupportReportStatus, "Текст отчёта скопирован.");
            return Task.CompletedTask;
        }, "Не удалось скопировать отчёт");

    private async void SaveReport(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { FileName = "SV-FIXER-PC-report.txt", Filter = "Текст (*.txt)|*.txt" };
        if (picker.ShowDialog(this) != true) return;
        await RunSupportReportActionAsync(async report =>
        {
            await File.WriteAllTextAsync(picker.FileName, report, new UTF8Encoding(false));
            SetStatusText(SupportReportStatus, "Отчёт сохранён.");
        }, "Не удалось сохранить отчёт");
    }
}
