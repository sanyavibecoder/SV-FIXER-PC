using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace ronet111;

public partial class SetupWindow : Window
{
    private bool installing;
    private bool installFinished;
    private double shown;
    private readonly string? previousDirectory;
    private readonly bool resuming;
    private bool removalRequired;

    internal string? InstalledExe { get; private set; }

    internal SetupWindow(Installation.PreviousInstallation? previous)
    {
        InitializeComponent();
        previousDirectory = previous?.Directory;
        removalRequired = previous?.RequiresRemoval == true;
        PathBox.Text = previousDirectory ?? Installation.DefaultDirectory;
        if (previous?.PendingOptions is { } pending)
        {
            resuming = true;
            DesktopBox.IsChecked = pending.DesktopShortcut;
            StartBox.IsChecked = pending.StartMenuShortcut;
            if (previous.Launcher is not null)
            {
                PathBox.IsReadOnly = true;
                BrowseButton.IsEnabled = false;
                DefaultFolderButton.IsEnabled = false;
            }
        }
        SetOptions(!removalRequired);
        SetRemovalState();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !installing) Close(); };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (installing) e.Cancel = true;
    }

    private void CloseClick(object sender, RoutedEventArgs e) { if (!installing) Close(); }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void PathChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowError(null);

    private void ShowError(string? message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OptionsClick(object sender, RoutedEventArgs e) => SetOptions(OptionsCard.Visibility != Visibility.Visible);

    private void SetOptions(bool open)
    {
        OptionsCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        OptionsButton.Content = open ? "Скрыть параметры" : "Параметры";
    }

    private void SetRemovalState()
    {
        RemoveButton.Visibility = removalRequired ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.Visibility = removalRequired ? Visibility.Collapsed : Visibility.Visible;
        OptionsButton.Visibility = InstallButton.Visibility;
        InstallButton.IsEnabled = !removalRequired;
        if (removalRequired)
            SetupCaption.Text = "Сначала удали предыдущую версию. Установщик закроет её, если она запущена, и сохранит настройки.";
        else if (resuming)
        {
            SetupCaption.Text = "Предыдущая установка прервалась. Продолжи установку, чтобы завершить её.";
            InstallButton.Content = "Продолжить установку";
        }
        else if (previousDirectory is not null)
            SetupCaption.Text = "Оставь прежнюю папку, чтобы использовать сохранённые настройки. Если выберешь другую, данные останутся в прежней папке.";
    }

    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (installing || !removalRequired || previousDirectory is null) return;
        ShowError(null);
        installing = true;
        RemoveButton.IsEnabled = false;
        RemoveButton.Content = "Закрываю и удаляю старую версию…";
        try
        {
            await Task.Run(() => Installation.RemovePreviousInstallation(previousDirectory));
            removalRequired = false;
            SetRemovalState();
            InstallButton.Focus();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            installing = false;
            RemoveButton.Content = "Удалить старую версию";
            RemoveButton.IsEnabled = true;
        }
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Куда поставить SV FIXER PC?" };
        try
        {
            var current = PathBox.Text.Trim();
            if (current.Length > 0 && System.IO.Directory.Exists(current)) dialog.InitialDirectory = current;
        }
        catch { }
        if (dialog.ShowDialog(this) == true) PathBox.Text = WithAppFolder(dialog.FolderName);
    }

    private void DefaultFolderClick(object sender, RoutedEventArgs e) => PathBox.Text = Installation.DefaultDirectory;

    /// <summary>Выбранная папка, не называющаяся SV-FIXER-PC, превращается в &lt;папка&gt;\SV-FIXER-PC.</summary>
    private static string WithAppFolder(string picked)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(picked.Trim().Trim('"'));
        if (trimmed.Length == 0) return picked;
        return string.Equals(Path.GetFileName(trimmed), "SV-FIXER-PC", StringComparison.OrdinalIgnoreCase)
            ? trimmed : Path.Combine(trimmed, "SV-FIXER-PC");
    }

    private bool TryResolveDirectory(out string directory)
    {
        directory = "";
        var text = PathBox.Text.Trim().Trim('"');
        if (text.Length == 0) { ShowError("Укажи папку для установки."); return false; }
        try
        {
            if (!Path.IsPathFullyQualified(text)) { ShowError("Нужен полный путь, например C:\\Programs\\SV-FIXER-PC."); return false; }
            var full = Path.GetFullPath(text).TrimEnd('\\', '/');
            var root = Path.GetPathRoot(full)?.TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(full) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            { ShowError("Корень диска не подходит, выбери папку."); return false; }
            if (full.IndexOfAny(Path.GetInvalidPathChars()) >= 0) { ShowError("В пути есть недопустимые символы."); return false; }

            if (File.Exists(full)) { ShowError("Это файл, а не папка."); return false; }
            if (!Installation.SamePath(full, previousDirectory)) full = WithAppFolder(full);
            if (File.Exists(full)) { ShowError("Это файл, а не папка."); return false; }

            // Проверяем, что в папку можно писать: пробный файл (папку создаём и, если она новая, убираем).
            bool existed = System.IO.Directory.Exists(full);
            string probe = Path.Combine(full, ".write-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                System.IO.Directory.CreateDirectory(full);
                File.WriteAllText(probe, "x");
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowError("В эту папку нельзя записывать. Выбери другую или верни папку по умолчанию.");
                return false;
            }
            finally
            {
                try { if (!existed && !System.IO.Directory.EnumerateFileSystemEntries(full).Any()) System.IO.Directory.Delete(full); } catch { }
            }

            PathBox.Text = full;
            directory = full;
            return true;
        }
        catch (Exception)
        {
            ShowError("Не получилось разобрать путь, проверь его.");
            return false;
        }
    }

    private void SetProgress(double fraction)
    {
        shown = Math.Clamp(fraction, 0, 1);
        Bar.Value = shown;
        PercentText.Text = shown >= 1 ? "Готово" : $"Устанавливаю… {(int)(shown * 100)}%";
        if (shown >= 1) StatusText.Text = "Готово, запускаю";
    }

    private void SetBusy(bool busy)
    {
        installing = busy;
        FormPanel.IsEnabled = !busy;
        FormPanel.Visibility = busy ? Visibility.Hidden : Visibility.Visible;
        ProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = !busy && !removalRequired;
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (installing || removalRequired) return;
        if (!TryResolveDirectory(out var dir)) { SetOptions(true); return; }
        bool desktop = DesktopBox.IsChecked == true, start = StartBox.IsChecked == true;

        ShowError(null);
        SetProgress(0);
        SetBusy(true);
        var progress = new Progress<double>(v => { if (v > shown) SetProgress(v); });
        var status = new Progress<string>(text => { if (!installFinished) StatusText.Text = text; });
        try
        {
            var skippedShortcuts = await Task.Run(() => Installation.InstallAsync(dir, desktop, start, progress, CancellationToken.None, status));
            installFinished = true;
            await Task.Delay(50); // дать Progress<T> доставить последние значения
            SetProgress(1);
            InstalledExe = Installation.InstalledExe;
            if (skippedShortcuts.Count > 0)
                Dialog.ShowMessage("Установка завершена. Не удалось создать ярлыки:\n\n" +
                    string.Join(Environment.NewLine, skippedShortcuts), "Установка SV FIXER PC");
            await Task.Delay(650);
            installing = false;
            Close();
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowError(ex.Message);
        }
    }
}
