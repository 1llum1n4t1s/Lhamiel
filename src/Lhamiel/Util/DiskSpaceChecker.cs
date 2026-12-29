using Avalonia.Controls;
using Avalonia.Threading;
using System.Runtime.InteropServices;

namespace Lhamiel.Util;

/// <summary>
/// ディスク容量チェックユーティリティ。
/// 展開前/圧縮前の事前チェックと、処理中の定期チェックを提供する。
/// </summary>
public static partial class DiskSpaceChecker
{
    /// <summary>
    /// 定期チェックの間隔（秒）
    /// </summary>
    private const int CheckIntervalSeconds = 10;

    /// <summary>
    /// 定期チェックとサイズ不明時の事前チェックに使う最低空き容量閾値（100MB）
    /// </summary>
    private const long MinFreeSpaceThresholdBytes = 100 * 1024 * 1024;

    /// <summary>
    /// 必要量が分かっている処理の途中で、不足とみなす空き容量（10MB）
    /// </summary>
    private const long RunningFreeSpaceThresholdBytes = 10 * 1024 * 1024;

    /// <summary>
    /// 指定されたパスが実際に書き込まれるボリュームの空き容量を取得する。
    /// </summary>
    public static long GetAvailableSpace(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return 0;

            var directory = FindExistingDirectory(path);
            if (directory is null)
                return 0;
            if (!Path.EndsInDirectorySeparator(directory))
                directory += Path.DirectorySeparatorChar;

            if (!GetDiskFreeSpaceExW(directory, out var availableBytes, out _, out _))
            {
                Logger.Log($"空き容量取得失敗: {path}, Win32Error={Marshal.GetLastPInvokeError()}", LogLevel.Warning);
                return 0;
            }

            return availableBytes > long.MaxValue ? long.MaxValue : (long)availableBytes;
        }
        catch (Exception ex)
        {
            Logger.Log($"空き容量取得失敗: {path}, {ex.Message}");
            return 0;
        }
    }

    /// <summary>パス自身か、存在する最も近い祖先のフォルダーを返す。無ければ null。</summary>
    internal static string? FindExistingDirectory(string path)
    {
        var current = Path.GetFullPath(path);
        while (current is not null && !Directory.Exists(current))
            current = Path.GetDirectoryName(current);
        return current;
    }

    /// <summary>
    /// パスが実際に書き込まれるボリュームの識別子。ジャンクションやマウント先は解決後のボリュームになる。
    /// 判定できなければ null。
    /// </summary>
    internal static string? GetVolumeKey(string path)
    {
        try
        {
            if (FindExistingDirectory(path) is not { } directory)
                return null;
            var canonical = OutputPathIdentity.GetCanonicalPath(directory);
            return canonical.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
                ? canonical[..(canonical.IndexOf('}') + 1)]
                : Path.GetPathRoot(canonical);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Logger.Log($"ボリュームを判定できません: {path}, {ex.Message}", LogLevel.Warning);
            return null;
        }
    }

    /// <summary>両方を判定でき、同じ場合だけ true（分からなければ両方を確認させる）。</summary>
    internal static bool IsSameVolume(string? first, string? second)
        => !string.IsNullOrEmpty(first) && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    /// <summary>容量不足の画面に出す場所。途中にリンクがあれば、リンク先のドライブ（無ければリンク自身）。</summary>
    internal static string GetDisplayLocation(string path)
    {
        try
        {
            for (var current = FindExistingDirectory(path); current is not null; current = Path.GetDirectoryName(current))
            {
                var info = new DirectoryInfo(current);
                if (info.LinkTarget is null)
                    continue;
                var root = Path.GetPathRoot(info.ResolveLinkTarget(returnFinalTarget: true)?.FullName);
                return root is [_, ':', ..] ? root : current;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Logger.Log($"リンク先を解決できません: {path}, {ex.Message}", LogLevel.Warning);
        }

        return Path.GetPathRoot(path) ?? "";
    }

    /// <summary>処理中の空き容量が、続行できないほど少ないかを判定する。</summary>
    /// <param name="availableBytes">現在の空き容量</param>
    /// <param name="requiredBytes">処理全体の必要量。0 以下は不明</param>
    internal static bool IsShortageWhileRunning(long availableBytes, long requiredBytes)
    {
        return availableBytes < (requiredBytes > 0 ? RunningFreeSpaceThresholdBytes : MinFreeSpaceThresholdBytes);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(
        string directoryName,
        out ulong freeBytesAvailableToCaller,
        out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    /// <summary>
    /// アーカイブ内の非圧縮サイズ合計を取得する。取得できない場合は -1 を返す。
    /// </summary>
    /// <param name="archivePath">対象アーカイブのパス</param>
    /// <param name="cancellationToken">一覧走査を中止するためのトークン</param>
    public static long GetArchiveUncompressedSize(
        string archivePath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ArchiveExtractor.IsLzhArchivePath(archivePath))
            {
                return ArchiveExtractor.GetArchiveStructureInfo(
                    archivePath,
                    cancellationToken: cancellationToken).TotalUncompressedSize;
            }

            using var nativeGate = NativeArchiveGate.Enter(cancellationToken);
            using var reader = ArchiveReaderFactory.Open(archivePath, password: null);
            long total = 0;
            foreach (var item in reader.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.IsDirectory) continue;
                total = checked(total + (long)item.Length);
            }
            return ArchiveExtractor.ResolveTotalSize(reader.Format, total);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"アーカイブサイズ取得失敗: {archivePath}, {ex.Message}");
            return -1;
        }
    }

    /// <summary>
    /// ソースファイル群の合計サイズを取得する（圧縮時用）。
    /// </summary>
    public static long GetTotalFileSize(IEnumerable<string> filePaths)
    {
        long total = 0;
        var sizeUnknown = false;
        foreach (var path in filePaths)
        {
            try
            {
                var fileInfo = new FileInfo(path);
                if (fileInfo.Exists)
                    total = checked(total + fileInfo.Length);
                else if (Directory.Exists(path))
                    total = checked(total + new DirectoryInfo(path)
                        .EnumerateFiles("*", SearchOption.AllDirectories)
                        .Sum(f => f.Length));
                else
                    sizeUnknown = true;
            }
            catch (Exception ex)
            {
                Logger.Log($"ファイルサイズ取得失敗: {path}, {ex.Message}");
                sizeUnknown = true;
            }
        }
        return sizeUnknown && total < MinFreeSpaceThresholdBytes ? -1 : total;
    }

    /// <summary>
    /// 容量が足りるかチェックし、不足の場合は一時停止ダイアログを表示する。
    /// ユーザーが「再開」を選び、かつ容量が確保されるまでループする。
    /// </summary>
    /// <param name="outputPath">出力先パス</param>
    /// <param name="requiredBytes">必要なバイト数。負数はサイズ不明として最低空き容量を確認する</param>
    /// <param name="parentWindow">親ウィンドウ</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <returns>true=続行可能、false=ユーザーがキャンセル、または画面なしで容量不足</returns>
    public static async Task<bool> EnsureDiskSpaceAsync(
        string outputPath, long requiredBytes, Window? parentWindow, CancellationToken cancellationToken)
    {
        if (requiredBytes == 0) return true;
        if (requiredBytes < 0) requiredBytes = MinFreeSpaceThresholdBytes;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var available = GetAvailableSpace(outputPath);
            if (available >= requiredBytes) return true;

            var shortage = requiredBytes - available;
            Logger.Log($"容量不足: 必要={FormatSize(requiredBytes)}, 空き={FormatSize(available)}, 不足={FormatSize(shortage)}");

            if (parentWindow is null) return false;

            var userChoice = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dialog = new View.DiskSpaceDialog(
                    requiredBytes, available, shortage, outputPath);
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                return await dialog.ShowDialog<bool>(parentWindow);
            });

            if (!userChoice)
            {
                Logger.Log("ユーザーが容量不足でキャンセル");
                return false;
            }

            Logger.Log("ユーザーが再開を選択、容量を再チェック");
        }
    }

    /// <summary>
    /// 処理中の定期ディスク容量チェックを開始する。
    /// 容量不足を検出した場合は事実を記録して <paramref name="operationCts"/> をキャンセルする。
    /// </summary>
    /// <remarks>
    /// 通知は呼び出し側が <see cref="PeriodicCheck.ShortageDetected"/> を見て失敗経路で行う
    /// （7z.dll の処理は途中から再開できないため、ここではダイアログを出さない）。
    /// </remarks>
    /// <returns>定期チェックを停止し、不足の検出を問い合わせるためのオブジェクト</returns>
    internal static PeriodicCheck StartPeriodicCheck(
        string outputPath, long requiredBytes, CancellationTokenSource operationCts)
    {
        var checkCts = new CancellationTokenSource();
        var check = new PeriodicCheck(checkCts);
        var checkToken = checkCts.Token;
        var operationToken = operationCts.Token;

        var checkTask = Task.Run(async () =>
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                checkToken, operationToken);
            try
            {
                while (!linkedCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(CheckIntervalSeconds), linkedCts.Token);

                    var available = GetAvailableSpace(outputPath);
                    if (IsShortageWhileRunning(available, requiredBytes))
                    {
                        Logger.Log($"定期チェックで容量不足を検出: 空き={FormatSize(available)}");
                        check.MarkShortage();
                        operationCts.Cancel();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Log($"定期容量チェックエラー: {ex.Message}");
            }
        });

        check.Attach(checkTask);
        return check;
    }

    /// <summary>
    /// ファイルサイズの表示用文字列（最小単位: KB）
    /// </summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
    };

    /// <summary>
    /// <see cref="StartPeriodicCheck(string, long, CancellationTokenSource)"/> の戻り値。Dispose() で内部の checkCts に Cancel を
    /// 発火させて Task.Run 側のループを停止させる。linkedCts は Task.Run 内で using
    /// 破棄されるので、ここでは checkCts のみ管理する。
    /// <para>
    /// CTS 本体の Dispose は背後タスクの終了を待ってから実行する。呼び出し側が
    /// StartPeriodicCheck 直後に Dispose した場合、Task.Run がまだスケジュール待ちで
    /// checkCts.Token を参照する前に CTS が破棄されると ObjectDisposedException
    /// （未監視）が発生しうるため、ContinueWith で破棄を遅延させる。
    /// </para>
    /// </summary>
    internal sealed class PeriodicCheck(CancellationTokenSource checkCts) : IDisposable
    {
        private Task _checkTask = Task.CompletedTask;
        private volatile bool _shortageDetected;

        /// <summary>監視が容量不足を検出して処理を取り消したか。</summary>
        public bool ShortageDetected => _shortageDetected;

        internal void MarkShortage() => _shortageDetected = true;

        internal void Attach(Task checkTask) => _checkTask = checkTask;

        public void Dispose()
        {
            checkCts.Cancel();
            _ = _checkTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                checkCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
