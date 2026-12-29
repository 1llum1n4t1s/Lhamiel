using System.Buffers;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
namespace Lhamiel.Util;

/// <summary>
/// アプリケーション間通信（IPC）を制御するサービス
/// </summary>
public static class IpcService
{
    /// <summary>
    /// パイプ名（アプリ × セッションごとに一意）。
    /// SessionId を含めることで、同一ユーザーが console + RDP の複数セッションで同時起動した際に
    /// 各セッションが独自の IPC エンドポイントを持ち、引数 handoff が別セッションへ流れる事故を防ぐ。
    /// Mutex 側も <c>Local\</c> プレフィックスでセッションスコープ化されているので、Mutex と
    /// IPC のスコープを揃える狙いもある。
    /// </summary>
    private static readonly string PipeName =
        $"Lhamiel_IpcPipe_S{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    /// <summary>
    /// クライアント接続の総タイムアウト（ミリ秒）。
    /// サーバー側がパイプ再生成中の瞬間に接続が拒否されるケースに備えてリトライする。
    /// </summary>
    private const int ConnectTotalTimeoutMs = 2000;

    private const int SendTimeoutMs = 2000;

    /// <summary>
    /// 単一接続試行のタイムアウト（ミリ秒）
    /// </summary>
    private const int ConnectAttemptTimeoutMs = 500;

    /// <summary>
    /// パイプ排出待ち（WaitForPipeDrain）のタイムアウト（ミリ秒）。
    /// 受信側（既存インスタンス）がハングしている場合に第 2 インスタンスの起動 UI が
    /// 無期限ブロックされるのを防ぐ。ローカル Named Pipe の drain は通常即時完了する。
    /// </summary>
    private const int PipeDrainTimeoutMs = 1000;

    /// <summary>
    /// サーバー側リクエスト読み取りタイムアウト（ミリ秒）。
    /// クライアントが接続だけして送信せず居座るケースで、IPC サーバーが他の起動を
    /// 受け付けられなくなるのを防ぐ。
    ///
    /// 制約: 必ず ConnectTotalTimeoutMs より小さい値にすること。逆転すると、
    /// 同一ユーザー権限のバグったプロセスが「接続だけして送らない」を高速ループした際、
    /// 正規の 2 番目インスタンスが ConnectTotalTimeoutMs 内にサーバーに到達できず
    /// 起動失敗する経路が成立する。
    /// </summary>
    private const int RequestReadTimeoutMs = 1500;

    /// <summary>
    /// IPC リクエストの JSON 読み取り上限（バイト）。
    ///
    /// 1MB に設定する根拠:
    ///   - ユーザーが日本語等の非 ASCII パス（UTF-8 で 1 文字 3 バイト）を持つファイルを多数選んだ場合、
    ///     JSON エスケープと UTF-8 expansion で数十〜数百 KB は容易に超える。例: 100 ファイル × 平均
    ///     パス長 100 文字（日本語）→ 30KB 以上。エクスプローラから一括ドロップで 200 ファイル超える
    ///     ケースもあり、64KB は実用上きつい。
    ///   - LOH 境界（85KB）を超えるが、IPC 送信は「2 番目のインスタンス起動時のみ」=
    ///     ユーザー操作起動の数百 ms に 1 回。ArrayPool が長期生存させて再利用するため、
    ///     LOH コストは IPC 頻度を考えれば無視できる。
    ///   - 一方、悪意ある同一ユーザープロセスからのメモリ枯渇 DoS には依然として上限としての意味があり、
    ///     1MB を超える「巨大 JSON」は確実に弾けるので攻撃面の防御は維持される。
    /// </summary>
    private const int MaxRequestJsonBytes = 1024 * 1024;

    /// <summary>
    /// 引数を既存のインスタンスに送信する。
    /// 接続失敗時は少し待ってリトライする（サーバー側のパイプ再生成の隙間に落ちるのを避けるため）。
    /// </summary>
    /// <param name="args">送信するコマンドライン引数</param>
    /// <param name="cancellationToken">
    /// 呼び出し側の Cancellation Token。アプリ終了時等の早期打ち切りに使う。
    /// 省略時は <see cref="CancellationToken.None"/> で、<see cref="ConnectTotalTimeoutMs"/> の
    /// 接続期限と送信期限で制御される。
    /// </param>
    /// <returns>送信に成功した場合は true</returns>
    public static Task<bool> SendArgsToExistingInstanceAsync(string[] args, CancellationToken cancellationToken = default) =>
        SendArgsToExistingInstanceAsync(args, PipeName, cancellationToken);

    internal static Task<bool> SendArgsToExistingInstanceAsync(string[] args, Action<uint> onConnected, CancellationToken cancellationToken = default) =>
        SendArgsToExistingInstanceAsync(args, PipeName, cancellationToken, onConnected);

    internal static Task<bool> SendArgsToExistingInstanceAsync(string[] args, string pipeName, CancellationToken cancellationToken = default) =>
        SendArgsToExistingInstanceAsync(args, pipeName, cancellationToken, null);

    internal static async Task<bool> SendArgsToExistingInstanceAsync(string[] args, string pipeName, CancellationToken cancellationToken, Action<uint>? onConnected)
    {
        var startedAt = Environment.TickCount64;
        var attempt = 0;
        const int InitialRetryDelayMs = 50;
        const int MaxRetryDelayMs = 400;
        var retryDelayMs = InitialRetryDelayMs;
        while (!cancellationToken.IsCancellationRequested &&
               Environment.TickCount64 - startedAt < ConnectTotalTimeoutMs)
        {
            attempt++;
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", pipeName, PipeDirection.Out,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(ConnectAttemptTimeoutMs, cancellationToken);

                if (onConnected is not null && OperatingSystem.IsWindows())
                {
                    if (NativeMethods.GetNamedPipeServerProcessId(client.SafePipeHandle, out var serverPid))
                        onConnected(serverPid);
                    else
                        Logger.Log($"IPC 所有 PID の取得に失敗しました: {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}", LogLevel.Warning);
                }

                var json = JsonSerializer.Serialize(args, AppJsonContext.Default.StringArray);
                var buffer = Encoding.UTF8.GetBytes(json);

                if (buffer.Length > MaxRequestJsonBytes)
                {
                    Logger.Log(
                        $"IPC 送信ペイロードが上限 {MaxRequestJsonBytes} バイトを超過 ({buffer.Length} bytes)。" +
                        "サーバー側でも破棄されるため送信せずに失敗扱いとします。",
                        LogLevel.Warning);
                    return false;
                }

                using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sendTimeout.CancelAfter(SendTimeoutMs);
                await client.WriteAsync(buffer, sendTimeout.Token);

                await client.FlushAsync(sendTimeout.Token);
                try
                {
                    await Task.Run(client.WaitForPipeDrain, cancellationToken)
                        .WaitAsync(TimeSpan.FromMilliseconds(PipeDrainTimeoutMs), cancellationToken);
                }
                catch (TimeoutException)
                {
                    Logger.Log(
                        $"IPC WaitForPipeDrain が {PipeDrainTimeoutMs}ms でタイムアウト（受信側ハング？）。送信は完了済みのため起動継続。",
                        LogLevel.Warning);
                }
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Logger.Log("IPC引数送信がキャンセルされました", LogLevel.Debug);
                return false;
            }
            catch (OperationCanceledException)
            {
                Logger.Log($"IPC 送信が {SendTimeoutMs}ms 以内に完了しませんでした。", LogLevel.Warning);
                return false;
            }
            catch (TimeoutException)
            {
                try { await Task.Delay(retryDelayMs, cancellationToken); }
                catch (OperationCanceledException) { return false; }
                retryDelayMs = Math.Min(retryDelayMs * 2, MaxRetryDelayMs);
            }
            catch (IOException ex)
            {
                Logger.Log($"IPC送信リトライ({attempt}回目): {ex.Message}");
                try { await Task.Delay(retryDelayMs, cancellationToken); }
                catch (OperationCanceledException) { return false; }
                retryDelayMs = Math.Min(retryDelayMs * 2, MaxRetryDelayMs);
            }
            catch (Exception ex)
            {
                Logger.Log($"IPC引数送信エラー: {ex.Message}");
                return false;
            }
        }

        if (cancellationToken.IsCancellationRequested)
            Logger.Log("IPC引数送信がキャンセルされました（ループ離脱時）", LogLevel.Debug);
        else
            Logger.Log("IPC引数送信に失敗しました（タイムアウト到達）", LogLevel.Warning);
        return false;
    }

    /// <summary>
    /// IPCサーバーを開始し、引数の受信を待機する
    /// </summary>
    /// <param name="onArgsReceived">引数を受信したときに呼び出されるアクション</param>
    /// <param name="cancellationToken">キャンセル用トークン</param>
    public static Task StartServerAsync(Action<string[]> onArgsReceived, CancellationToken cancellationToken) =>
        StartServerAsync(onArgsReceived, PipeName, cancellationToken);

    internal static async Task StartServerAsync(Action<string[]> onArgsReceived, string pipeName, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken);
                failures = 0;

                var buffer = ArrayPool<byte>.Shared.Rent(MaxRequestJsonBytes);
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readCts.CancelAfter(RequestReadTimeoutMs);
                    try
                    {
                        var totalRead = 0;
                        while (totalRead < MaxRequestJsonBytes)
                        {
                            var n = await server.ReadAsync(buffer.AsMemory(totalRead, MaxRequestJsonBytes - totalRead), readCts.Token);
                            if (n == 0) break;
                            totalRead += n;
                        }

                        var overflowed = false;
                        if (totalRead == MaxRequestJsonBytes)
                        {
                            var probeBuffer = new byte[1];
                            var probeRead = await server.ReadAsync(probeBuffer, readCts.Token);
                            if (probeRead > 0)
                            {
                                overflowed = true;
                                Logger.Log(
                                    $"IPC リクエストが上限 {MaxRequestJsonBytes} バイトを超過したためリクエストを破棄します。" +
                                    "クライアント側でも事前 size チェックを行い handoff を諦める設計になっています。",
                                    LogLevel.Warning);
                            }
                        }

                        if (!overflowed && totalRead > 0)
                        {
                            var args = JsonSerializer.Deserialize(buffer.AsSpan(0, totalRead), AppJsonContext.Default.StringArray);
                            if (args != null)
                            {
                                if (Array.Exists(args, static argument => argument is null))
                                    throw new InvalidDataException("IPC 引数に null 要素が含まれています。");
                                onArgsReceived(args);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        Logger.Log(
                            $"IPC リクエスト読み取りが {RequestReadTimeoutMs}ms でタイムアウト（送信なし）。次接続待ちに進む。",
                            LogLevel.Warning);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.LogException("IPC リクエスト処理に失敗（次接続待ちに進む）", ex);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }

                if (server.IsConnected)
                {
                    server.Disconnect();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    if (failures == 0)
                        Logger.Log($"IPCサーバーエラー（回復するまで再試行し、同じ失敗は記録しない）: {ex.Message}", LogLevel.Warning);
                    await Task.Delay(Math.Min(100 << Math.Min(failures++, 6), 5000), cancellationToken);
                }
            }
        }
    }
}
