using System.ComponentModel;

using VelopackUpdateDialog;

namespace Lhamiel.Models;

/// <summary>
/// VelopackUpdateDialog.Avalonia が要求する文字列セット (<see cref="IUpdateDialogStrings"/>) を、
/// Lhamiel の Locale ResourceDictionary (Text.SelfUpdate.* / Text.Close) 経由で動的に解決する実装。
/// <para>
/// Property getter で毎回 <see cref="App.Text(string)"/> を呼ぶため、
/// ユーザーが設定で言語を切り替えた時、<see cref="NotifyLocaleChanged"/> を呼べば
/// 開いている VelopackUpdateDialog の XAML バインディングも即時に再評価され翻訳が反映される。
/// 呼ばなくても次回ダイアログ表示時には最新の翻訳が反映される（getter ベースの動的解決）。
/// </para>
/// <para>
/// Locale キーは <c>src/Lhamiel/Resources/Locales/en_US.axaml</c> の <c>Text.SelfUpdate.*</c> と <c>Text.Close</c> に対応。
/// キーはリテラルで書くため、LocaleTests が存在しないキーをテストで検出する。
/// </para>
/// </summary>
public sealed class LhamielUpdateStrings : IUpdateDialogStrings, INotifyPropertyChanged
{
    /// <summary>シングルトン インスタンス。</summary>
    public static LhamielUpdateStrings Instance { get; } = new();

    private LhamielUpdateStrings()
    {
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 言語切替時にホスト側 (例: <see cref="App.SetLocale(string)"/>) から呼ぶことで、
    /// 全プロパティの再評価を XAML バインディングに通知する。
    /// PropertyName=null は INotifyPropertyChanged の「全プロパティ更新」シグナル。
    /// </summary>
    public void NotifyLocaleChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    /// <inheritdoc />
    public string Title => App.Text("SelfUpdate.Title");

    /// <summary>
    /// 更新の適用が、動作中の圧縮・展開の終了を待っているか。待つ間は見出しをその案内に替える。UI スレッドで設定する。
    /// </summary>
    internal bool IsWaitingForOperations
    {
        get => _isWaitingForOperations;
        set
        {
            if (_isWaitingForOperations == value) return;
            _isWaitingForOperations = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvailableHeader)));
        }
    }

    private bool _isWaitingForOperations;

    /// <inheritdoc />
    public string AvailableHeader => _isWaitingForOperations
        ? App.Text("SelfUpdate.WaitingForOperations")
        : App.Text("SelfUpdate.Available");

    /// <inheritdoc />
    public string DownloadAndInstall => App.Text("SelfUpdate.DownloadAndInstall");

    /// <inheritdoc />
    public string IgnoreThisVersion => App.Text("SelfUpdate.IgnoreThisVersion");

    /// <inheritdoc />
    public string UpToDateMessage => App.Text("SelfUpdate.UpToDate");

    /// <inheritdoc />
    public string ErrorHeader => App.Text("SelfUpdate.Error");

    /// <inheritdoc />
    public string Close => App.Text("Close");

    /// <inheritdoc />
    public string CheckingMessage => App.Text("SelfUpdate.Checking");
}
