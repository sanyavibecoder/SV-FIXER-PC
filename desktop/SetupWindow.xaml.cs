using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace ronet111;

public partial class SetupWindow : Window
{
    private bool closing;
    private bool installing;
    private bool installFinished;
    private double shown;

    /// <summary>true — установка успешно завершена; InstalledExe указывает на установленный exe.</summary>
    internal bool Installed { get; private set; }
    internal string? InstalledExe { get; private set; }

    public SetupWindow()
    {
        InitializeComponent();
        PathBox.Text = Installation.DefaultDirectory;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !installing) Close(); };
        Loaded += (_, _) => FadeIn();
    }

    private void FadeIn()
    {
        var duration = TimeSpan.FromMilliseconds(260);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        var scale = new DoubleAnimation(0.94, 1, duration) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 } };
        Scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scale);
        Scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scale);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (installing) { e.Cancel = true; return; }
        if (closing) return;
        e.Cancel = true;
        closing = true;
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    private void Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.TextBox) DragMove();
    }

    private void PathChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowError(null);

    private void ShowError(string? message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Куда поставить ronet111?" };
        try
        {
            var current = PathBox.Text.Trim();
            if (current.Length > 0 && System.IO.Directory.Exists(current)) dialog.InitialDirectory = current;
        }
        catch { }
        if (dialog.ShowDialog(this) == true) PathBox.Text = WithAppFolder(dialog.FolderName);
    }

    private void DesktopFolderClick(object sender, RoutedEventArgs e) =>
        PathBox.Text = WithAppFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

    private void DefaultFolderClick(object sender, RoutedEventArgs e) => PathBox.Text = Installation.DefaultDirectory;

    /// <summary>Выбранная папка, не называющаяся ronet111, превращается в &lt;папка&gt;\ronet111.</summary>
    private static string WithAppFolder(string picked)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(picked.Trim().Trim('"'));
        if (trimmed.Length == 0) return picked;
        return string.Equals(Path.GetFileName(trimmed), "ronet111", StringComparison.OrdinalIgnoreCase)
            ? trimmed : Path.Combine(trimmed, "ronet111");
    }

    private bool TryResolveDirectory(out string directory)
    {
        directory = "";
        var text = PathBox.Text.Trim().Trim('"');
        if (text.Length == 0) { ShowError("Укажи папку для установки."); return false; }
        try
        {
            if (!Path.IsPathFullyQualified(text)) { ShowError("Нужен полный путь, например C:\\Programs\\ronet111."); return false; }
            var full = Path.GetFullPath(text).TrimEnd('\\', '/');
            var root = Path.GetPathRoot(full)?.TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(full) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            { ShowError("Корень диска не подходит, выбери папку."); return false; }
            if (full.IndexOfAny(Path.GetInvalidPathChars()) >= 0) { ShowError("В пути есть недопустимые символы."); return false; }

            if (File.Exists(full)) { ShowError("Это файл, а не папка."); return false; }
            full = WithAppFolder(full);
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
                ShowError("В эту папку нельзя записывать. Выбери другую, например рабочий стол.");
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

    private void TrackSizeChanged(object sender, SizeChangedEventArgs e) => SetProgress(shown, false);

    private void SetProgress(double fraction, bool animate)
    {
        shown = Math.Clamp(fraction, 0, 1);
        double width = Track.ActualWidth * shown;
        if (animate)
            Fill.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(220))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        else
        {
            Fill.BeginAnimation(WidthProperty, null);
            Fill.Width = width;
        }
        PercentText.Text = shown >= 1 ? "Готово" : $"Устанавливаю… {(int)(shown * 100)}%";
        if (shown >= 1) StatusText.Text = "Готово, запускаю";
    }

    private void SetBusy(bool busy)
    {
        installing = busy;
        FormPanel.IsEnabled = !busy;
        FormPanel.Visibility = busy ? Visibility.Hidden : Visibility.Visible;
        ProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = !busy;
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (installing || !TryResolveDirectory(out var dir)) return;
        bool desktop = DesktopBox.IsChecked == true, start = StartBox.IsChecked == true;

        ShowError(null);
        SetProgress(0, false);
        SetBusy(true);
        var progress = new Progress<double>(v => { if (v > shown) SetProgress(v, true); });
        var status = new Progress<string>(text => { if (!installFinished) StatusText.Text = text; });
        try
        {
            await Task.Run(() => Installation.InstallAsync(dir, desktop, start, progress, CancellationToken.None, status));
            installFinished = true;
            await Task.Delay(50); // дать Progress<T> доставить последние значения
            SetProgress(1, true);
            Installed = true;
            InstalledExe = Installation.InstalledExe;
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
