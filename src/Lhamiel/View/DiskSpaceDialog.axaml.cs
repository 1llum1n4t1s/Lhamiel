using Avalonia.Controls;
using Avalonia.Interactivity;
using Lhamiel.Util;

namespace Lhamiel.View;

/// <summary>
/// ディスク容量不足ダイアログ。
/// 容量の確保を促し、「再開」か「キャンセル」を選択させる。
/// </summary>
public partial class DiskSpaceDialog : Window
{
    private readonly long _requiredBytes;
    private readonly string _outputPath;

    public DiskSpaceDialog() : this(0, 0, 0, "") { }

    public DiskSpaceDialog(long requiredBytes, long availableBytes, long shortageBytes, string outputPath)
    {
        _requiredBytes = requiredBytes;
        _outputPath = outputPath;

        InitializeComponent();
        DialogChrome.InitializeDialog(this);

        TitleText.Text = App.Text("DiskSpace.Title");
        RequiredText.Text = DiskSpaceChecker.FormatSize(requiredBytes);
        AvailableText.Text = DiskSpaceChecker.FormatSize(availableBytes);
        ShortageText.Text = $"-{DiskSpaceChecker.FormatSize(shortageBytes)}";
        DriveText.Text = App.Text("DiskSpace.Drive", DiskSpaceChecker.GetDisplayLocation(outputPath));

        Title = App.Text("DiskSpace.Title");
    }

    private void RetryButton_Click(object? sender, RoutedEventArgs e)
    {
        var available = DiskSpaceChecker.GetAvailableSpace(_outputPath);
        if (available >= _requiredBytes)
        {
            Close(true);
            return;
        }

        var shortage = _requiredBytes - available;
        AvailableText.Text = DiskSpaceChecker.FormatSize(available);
        ShortageText.Text = $"-{DiskSpaceChecker.FormatSize(shortage)}";

        Logger.Log($"再開試行: まだ容量不足（空き={DiskSpaceChecker.FormatSize(available)}, 不足={DiskSpaceChecker.FormatSize(shortage)}）");
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
