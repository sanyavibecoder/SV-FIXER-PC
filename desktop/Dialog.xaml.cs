using System.Windows;

namespace ronet111;

/// <summary>Маленькое окно в стиле приложения вместо MessageBox: OK либо Да/Нет.</summary>
public partial class Dialog : Window
{
    private bool result;

    private Dialog(string title, string message, bool question)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        if (question) return;
        // Только «OK»: одна кнопка на всю ширину.
        NoButton.Visibility = Visibility.Collapsed;
        System.Windows.Controls.Grid.SetColumn(YesButton, 0);
        System.Windows.Controls.Grid.SetColumnSpan(YesButton, 3);
        YesButton.Content = "OK";
        YesButton.IsCancel = true;
    }

    /// <summary>Сообщение с кнопкой OK.</summary>
    internal static void ShowMessage(string message, string title = "SV FIXER PC", Window? owner = null) =>
        Run(new Dialog(title, message, false), owner);

    /// <summary>Вопрос Да/Нет; true — «Да». По умолчанию и по Esc — «Нет».</summary>
    internal static bool Ask(string message, string title = "SV FIXER PC", Window? owner = null) =>
        Run(new Dialog(title, message, true), owner);

    private static bool Run(Dialog dialog, Window? owner)
    {
        if (owner is { IsVisible: true }) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowDialog();
        return dialog.result;
    }

    private void YesClick(object sender, RoutedEventArgs e) { result = true; Close(); }
    private void NoClick(object sender, RoutedEventArgs e) => Close();
}
