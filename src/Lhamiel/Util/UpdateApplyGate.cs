using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Velopack.Locators;

namespace Lhamiel.Util;

/// <summary>
/// 更新の適用と、新しい圧縮・展開の開始を排他にするプロセス間の印。
/// 適用する側は閉じてから動作中の処理を確かめ、開始する側はプロセスとして見える状態になってから印を確かめる。
/// この順序により、適用の判定をすり抜けて始まる処理が無くなる。
/// </summary>
/// <remarks>
/// 適用の開始後は自プロセスが終了して印も消えるため、続きは Update.exe の動作中かどうかで判定する。
/// Update.exe は自プロセスの終了前に起動されるので、間は空かない。
/// </remarks>
internal sealed partial class UpdateApplyGate(string name = UpdateApplyGate.DefaultName) : IDisposable
{
    private const string DefaultName = @"Local\Lhamiel_UpdateApplying";
    private const string UpdaterFileName = "Update.exe";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Update.exe が終わらないときに、圧縮・展開を始められなくなるのを防ぐ上限。</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    private readonly Lock _lock = new();
    private EventWaitHandle? _closed;

    public void Close()
    {
        lock (_lock)
            _closed ??= new EventWaitHandle(false, EventResetMode.ManualReset, name);
    }

    public void Open()
    {
        lock (_lock)
        {
            _closed?.Dispose();
            _closed = null;
        }
    }

    public void Dispose() => Open();

    /// <summary>更新の適用中なら、終わるか取りやめられるまで待つ。適用が進めば、このプロセスは待っている間に終了される。</summary>
    internal static Task WaitUntilOpenAsync(CancellationToken cancellationToken) =>
        WaitUntilOpenAsync(DefaultName, IsUpdaterRunning, PollInterval, MaxWait, cancellationToken);

    internal static async Task WaitUntilOpenAsync(
        string name, Func<bool> isUpdaterRunning, TimeSpan pollInterval, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var logged = false;
        while (IsClosed(name) || isUpdaterRunning())
        {
            if (!logged)
                Logger.Log("更新の適用中のため、圧縮・展開の開始を待ちます。", LogLevel.Warning);
            logged = true;
            if (Stopwatch.GetElapsedTime(started) >= maxWait)
            {
                Logger.Log("更新の適用が終わらないため、待たずに圧縮・展開を始めます。", LogLevel.Warning);
                return;
            }
            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>印があるか。管理者として動く適用側の印は通常権限から開けないが、存在はしているので閉とみなす。</summary>
    private static bool IsClosed(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var handle))
                return false;
            handle.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsUpdaterRunning()
    {
        var locator = VelopackLocator.IsCurrentSet ? VelopackLocator.Current : null;
        return IsUpdaterRunning(GetUpdaterPaths(
            locator?.UpdateExePath,
            locator?.RootAppDir ?? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)),
            locator?.AppId,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
    }

    /// <summary>
    /// 適用に使われうる Update.exe の場所をすべて返す。Velopack は、インストール先へ書けるかを自プロセスの権限で判断して
    /// 場所を選ぶため、適用側と開始側の権限が違うと <paramref name="locatorPath"/> だけでは一致しない。
    /// </summary>
    internal static string[] GetUpdaterPaths(string? locatorPath, string? rootDirectory, string? appId, string localAppData)
    {
        string?[] candidates =
        [
            locatorPath,
            string.IsNullOrEmpty(rootDirectory) ? null : Path.Combine(rootDirectory, UpdaterFileName),
            string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(localAppData)
                ? null : Path.Combine(localAppData, appId, UpdaterFileName),
        ];
        return candidates.OfType<string>().Where(path => path.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary><paramref name="updaterPaths"/> のどれかが動作中か。管理者権限で動くものも見分ける。</summary>
    /// <remarks>
    /// 別の管理者アカウントで昇格した更新は場所を読めないので、同じセッションのものは安全側で動作中とみなす。
    /// 別アカウントの相手は LocalAppData が違うため、配置フォルダーの名前が同じなら一致とみなす。
    /// </remarks>
    internal static bool IsUpdaterRunning(string[] updaterPaths)
    {
        HashSet<string>? expected = null;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(UpdaterFileName)))
        {
            using (process)
            {
                var path = GetImagePath(process.Id, out var accessDenied);
                if (path is null)
                {
                    if (accessDenied && Program.IsInCurrentSession(process))
                        return true;
                    continue;
                }

                expected ??= updaterPaths.Select(ResolvePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (expected.Contains(ResolvePath(path)))
                    return true;

                if (updaterPaths.Any(candidate => HasSameFolderName(candidate, path)) && Program.IsInCurrentSession(process))
                    return true;
            }
        }
        return false;
    }

    private static bool HasSameFolderName(string first, string second) =>
        Path.GetFileName(Path.GetDirectoryName(first)) is { Length: > 0 } name
        && string.Equals(name, Path.GetFileName(Path.GetDirectoryName(second)), StringComparison.OrdinalIgnoreCase);

    /// <summary>ジャンクション経由の配置でも一致するよう、比べる両辺を実パスへそろえる。</summary>
    private static string ResolvePath(string path)
    {
        try
        {
            return OutputPathIdentity.GetCanonicalPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>
    /// 実行ファイルのパスを返す。<see cref="Process.MainModule"/> は管理者権限のプロセスを通常権限から読めないため使わない。
    /// </summary>
    private static string? GetImagePath(int processId, out bool accessDenied)
    {
        const uint processQueryLimitedInformation = 0x1000;
        const int errorAccessDenied = 5;
        using var handle = OpenProcess(processQueryLimitedInformation, false, processId);
        accessDenied = handle.IsInvalid && Marshal.GetLastPInvokeError() == errorAccessDenied;
        if (handle.IsInvalid)
            return null;

        var buffer = new char[32768];
        var length = buffer.Length;
        return QueryFullProcessImageName(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, [Out] char[] imageName, ref int size);
}
