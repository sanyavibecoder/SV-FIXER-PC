using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace ronet111;

public partial class RobloxExtensionWindow : Window
{
    private const uint MonitorDefaultToNearest = 2;

    internal RobloxBrowserProfile? SelectedProfile => BrowserProfiles.SelectedItem as RobloxBrowserProfile;

    internal RobloxExtensionWindow(IReadOnlyList<RobloxBrowserProfile> profiles, string? preferredProfile)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        FolderPath.Text = RobloxExtension.Folder;
        BrowserProfiles.ItemsSource = profiles;
        string? defaultBrowser = RobloxExtension.DefaultBrowserKey();
        BrowserProfiles.SelectedItem = profiles.FirstOrDefault(profile => profile.Key == preferredProfile)
            ?? profiles.FirstOrDefault(profile => profile.BrowserKey == defaultBrowser)
            ?? profiles.FirstOrDefault();
        RefreshControls();
        if (profiles.Count == 0) ShowStatus(BrowserStatus, "Установи Google Chrome или Microsoft Edge, чтобы продолжить.");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Window anchor = Owner ?? this;
        var monitor = MonitorFromWindow(new WindowInteropHelper(anchor).Handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            MaxHeight = (info.WorkBottom - info.WorkTop) / VisualTreeHelper.GetDpi(anchor).DpiScaleY;
    }

    private void SetupChanged(object sender, RoutedEventArgs e)
    {
        if (sender == BrowserProfiles && Installed is not null)
        {
            Installed.IsChecked = false;
            BrowserStatus.Visibility = Visibility.Collapsed;
            ConfirmationStatus.Visibility = Visibility.Collapsed;
        }
        RefreshControls();
    }

    private void RefreshControls()
    {
        if (Installed is null || ContinueButton is null) return;
        var profile = SelectedProfile;
        OpenExtensionsButton.IsEnabled = profile is not null;
        Installed.IsEnabled = profile is not null;
        ContinueButton.IsEnabled = profile is not null && Installed.IsChecked == true;
        bool isEdge = profile?.BrowserKey == "msedge";
        DeveloperModeHint.Text = isEdge ? "Переключатель слева." : "Переключатель вверху справа.";
        LoadExtensionHint.Text = isEdge ? "Нажми «Загрузить распакованное»." : "Нажми «Загрузить распакованное расширение».";
        ReloadExtensionHint.Text = isEdge
            ? "Расширение уже есть? Нажми «Перезагрузить» на его карточке и переходи к шагу 5."
            : "Расширение уже есть? Нажми круглую стрелку на его карточке и переходи к шагу 5.";
    }

    private void OpenExtensions(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } profile || !PrepareFolder(BrowserStatus)) return;
        bool copied = TryCopyFolder();
        try
        {
            profile.Open(profile.ExtensionsPage);
            if (copied) ShowStatus(BrowserStatus, "Путь скопирован. В браузере включи «Режим разработчика».");
        }
        catch (Win32Exception)
        {
            ShowStatus(BrowserStatus,
                $"В профиле «{profile.Name}» набери {profile.ExtensionsPage} в адресной строке и нажми Enter. " +
                (copied ? "Путь к папке уже скопирован." : "Путь к папке можно скопировать из поля выше."));
        }
    }

    private void CopyFolder(object sender, RoutedEventArgs e)
    {
        if (PrepareFolder(BrowserStatus) && TryCopyFolder())
            ShowStatus(BrowserStatus, "Путь скопирован. Он пригодится на шаге 4.");
    }

    private bool TryCopyFolder()
    {
        try
        {
            Clipboard.SetText(RobloxExtension.Folder);
            return true;
        }
        catch (ExternalException)
        {
            FolderDetails.IsExpanded = true;
            ShowStatus(BrowserStatus, "Путь пока не скопирован. Вернись к этому окну и нажми «Скопировать путь» ещё раз или выдели путь и нажми Ctrl+C.");
            FolderPath.Focus();
            FolderPath.SelectAll();
            return false;
        }
    }

    private static bool PrepareFolder(TextBlock status)
    {
        try
        {
            RobloxExtension.PrepareFolder();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus(status, "Не удалось подготовить папку расширения. Проверь доступ к ней и повтори попытку.");
            return false;
        }
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } profile || Installed.IsChecked != true || !PrepareFolder(ConfirmationStatus)) return;
        try { RobloxExtension.SaveSetup(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus(ConfirmationStatus, "Не удалось сохранить выбор браузера. Проверь доступ к папке расширения и повтори попытку.");
            return;
        }
        DialogResult = true;
    }

    private static void ShowStatus(TextBlock status, string message)
    {
        status.Text = message;
        status.Visibility = Visibility.Visible;
        UIElementAutomationPeer.FromElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal int Left, Top, Right, Bottom;
        internal int WorkLeft, WorkTop, WorkRight, WorkBottom;
        internal uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
