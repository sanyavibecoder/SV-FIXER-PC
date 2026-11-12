using System.Reflection;
using System.Windows;
using System.Windows.Input;

namespace ronet111;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = version is null ? "" : $"Версия {version.Major}.{version.Minor}.{version.Build}";
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

}
