using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Lhamiel.View;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
        DialogChrome.InitializeDialog(this);
    }

    public ConfirmDialog(string message, string title) : this()
    {
        Title = title;
        MessageText.Text = message;
    }

    private void YesButton_Click(object? sender, RoutedEventArgs e) => Close(true);

    private void NoButton_Click(object? sender, RoutedEventArgs e) => Close(false);
}
