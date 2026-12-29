using Lhamiel.Util;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// エラー通知を記録するメッセージサービスのスタブ。
/// 並列展開・並列圧縮から同時に呼ばれても記録が壊れないよう、追加時に <see cref="Errors"/> をロックする。
/// 記録の読み取りは処理完了後（単一スレッド）に行う前提。
/// </summary>
internal sealed class RecordingMessageService : IMessageService
{
    /// <summary>ShowError に渡されたメッセージを呼び出し順に保持する。</summary>
    public List<string> Errors { get; } = [];

    /// <summary>ShowInfo に渡されたメッセージを呼び出し順に保持する。</summary>
    public List<string> Infos { get; } = [];

    /// <summary>全体取消でも閉じない案内として依頼されたメッセージ。</summary>
    public List<string> KeptOpen { get; } = [];

    public Task ShowError(string message, string? title = null)
    {
        lock (Errors)
        {
            Errors.Add(message);
            if (MessageService.IsKeepingOpen)
                KeptOpen.Add(message);
        }
        return Task.CompletedTask;
    }

    public Task ShowInfo(string message, string? title = null)
    {
        lock (Infos)
            Infos.Add(message);
        return Task.CompletedTask;
    }
}

/// <summary>
/// UI ディスパッチを呼び出し元スレッドで同期実行するスタブ (headless テスト用)。
/// </summary>
internal sealed class SyncUiDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
    public Task InvokeAsync(Func<Task> callback) => callback();
    public Task<T> InvokeAsync<T>(Func<Task<T>> callback) => callback();
}
