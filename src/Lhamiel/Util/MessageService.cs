using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Lhamiel.View;
namespace Lhamiel.Util;

/// <summary>
/// Lhamiel 共通デザインのメッセージダイアログ表示を一元管理するサービスクラス。
/// </summary>
public static class MessageService
{
    private enum MessageKind
    {
        Error,
        Info,
        Warning,
        Success,
    }

    [ThreadStatic]
    private static bool _keepOpen;

    /// <summary>いま表示を依頼されている案内が、全体取消でも閉じないものか。</summary>
    internal static bool IsKeepingOpen => _keepOpen;

    /// <summary>このプロセスで退避先を案内したか。案内した処理は、取消ではなく失敗として数える。</summary>
    internal static bool RetainedLocationsShown { get; set; }

    /// <summary>
    /// 退避先の案内を、全体取消でも閉じないダイアログとして表示する。
    /// <paramref name="show"/> は、戻る前にこのサービスの表示を呼ぶこと。
    /// </summary>
    internal static Task ShowRetainedLocationsAsync(Func<Task> show)
    {
        RetainedLocationsShown = true;
        var previous = _keepOpen;
        _keepOpen = true;
        try
        {
            return show();
        }
        finally
        {
            _keepOpen = previous;
        }
    }

    /// <summary>
    /// アクティブなウィンドウを取得する
    /// </summary>
    /// <returns>アクティブなウィンドウ、またはnull</returns>
    internal static async Task<Window?> GetActiveWindowAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        if (Dispatcher.UIThread.CheckAccess())
            return GetActiveWindowInternal(desktop);

        return await Dispatcher.UIThread.InvokeAsync(() => GetActiveWindowInternal(desktop));
    }

    /// <summary>
    /// UIスレッド上でアクティブなウィンドウを取得する
    /// </summary>
    private static Window? GetActiveWindowInternal(IClassicDesktopStyleApplicationLifetime desktop)
    {
        return SelectOwnerWindow(desktop.Windows, desktop.MainWindow, w => w.IsActive, w => w.IsVisible);
    }

    /// <summary>
    /// ダイアログの親を選ぶ。表示中の窓だけを対象にし（閉じた窓は非表示）、無ければ null（親なしで表示）。
    /// </summary>
    internal static T? SelectOwnerWindow<T>(
        IEnumerable<T> windows, T? mainWindow, Func<T, bool> isActive, Func<T, bool> isVisible)
        where T : class
        => windows.FirstOrDefault(w => isActive(w) && isVisible(w))
            ?? windows.LastOrDefault(isVisible)
            ?? (mainWindow is not null && isVisible(mainWindow) ? mainWindow : null);

    /// <summary>ダイアログの親にできる MainWindow（閉じた・非表示なら null）。UI スレッドから呼ぶ。</summary>
    internal static Window? GetVisibleMainWindow()
        => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } window }
            ? window
            : null;

    /// <summary>
    /// メッセージボックスを表示する共通処理
    /// </summary>
    private static Task ShowMessageAsync(
        string message,
        string title,
        MessageKind kind,
        LogLevel logLevel = LogLevel.Info,
        bool writeDisplayLog = true)
    {
        if (writeDisplayLog)
            Logger.Log($"{kind}メッセージ表示: {title} - {message}", logLevel);

        var keepOpen = _keepOpen;
        return RunOnUiThreadAsync(async () =>
        {
            var owner = keepOpen ? null : await GetActiveWindowAsync();
            var dialog = new MessageDialog(
                kind == MessageKind.Error ? Logger.MaskForDisplay(message) : message, title)
            {
                KeepsOpenOnGroupCancellation = keepOpen,
                Topmost = keepOpen,
            };
            _ = await dialog.ShowAsync(owner);
        });
    }

    /// <summary>
    /// エラーメッセージを表示
    /// </summary>
    public static Task ShowError(string message, string? title = null)
        => ShowMessageAsync(message, title ?? App.Text("Dialog.Error"), MessageKind.Error, LogLevel.Error);

    /// <summary>
    /// 情報メッセージを表示
    /// </summary>
    public static Task ShowInfo(string message, string? title = null)
        => ShowMessageAsync(message, title ?? App.Text("Dialog.Info"), MessageKind.Info);

    /// <summary>
    /// 例外に基づいてエラーメッセージを表示（LogException で詳細ログを出力済みのため ShowMessageAsync のログは省略）
    /// </summary>
    public static Task ShowException(string context, Exception ex, string? title = null)
    {
        Logger.LogException(context, ex);
        var message = $"{context}\n\n{App.Text("Dialog.Details")}{ex.Message}";
        title ??= App.Text("Dialog.Error");
        return ShowMessageAsync(
            message, title, MessageKind.Error, LogLevel.Error, writeDisplayLog: false);
    }

    /// <summary>
    /// 成功メッセージを表示
    /// </summary>
    public static Task ShowSuccess(string message, string? title = null)
        => ShowMessageAsync(message, title ?? App.Text("Dialog.Completed"), MessageKind.Success);

    /// <summary>
    /// 一時ウィンドウを閉じ終えてからメッセージを表示し、ダイアログが閉じるまで待機する。
    /// </summary>
    internal static async Task ShowAfterClosingAsync(
        Func<Task>? closeTransientWindow,
        Func<Task> showMessage)
    {
        ArgumentNullException.ThrowIfNull(showMessage);

        if (closeTransientWindow != null)
            await closeTransientWindow();

        await showMessage();
    }

    private static Task RunOnUiThreadAsync(Func<Task> action) =>
        RunOnUiThreadAsync(async () =>
        {
            await action();
            return true;
        });

    private static Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return action();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.TrySetResult(await action());
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        return completion.Task;
    }
}
