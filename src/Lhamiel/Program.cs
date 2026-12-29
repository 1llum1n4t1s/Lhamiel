using Avalonia;
using Lhamiel.Util;
using Velopack;
namespace Lhamiel;

/// <summary>
/// アプリケーションのエントリーポイント
/// </summary>
internal class Program
{
    internal const string CompressionWorkerArgument = "--compression-worker";
    internal const string ExtractionWorkerArgument = "--extraction-worker";
    internal const string SavedPasswordChangedArgument = "--saved-compression-password-changed";
    /// <summary>サイレント更新の適用後に Update.exe から起動され、アイコン復元だけを行って終了するための引数。</summary>
    internal const string RestoreShortcutIconsArgument = "--restore-shortcut-icons";
    internal static bool IsCompressionWorker { get; } =
        Environment.GetCommandLineArgs().Contains(CompressionWorkerArgument, StringComparer.Ordinal);
    internal static bool IsExtractionWorker { get; } =
        Environment.GetCommandLineArgs().Contains(ExtractionWorkerArgument, StringComparer.Ordinal);
    internal static bool IsArchiveWorker => IsCompressionWorker || IsExtractionWorker;

    private const string ShortcutIconRestoreMarkerFileName = ".shortcut-icon-restore-pending";
    private const string ShellContextMenuRefreshMarkerFileName = ".shell-context-menu-refresh-pending";

    /// <summary>
    /// 通常 UI モードの単一インスタンス Mutex 名。
    /// <para>
    /// UI 側（<c>App.OnFrameworkInitializationCompleted</c> の多重起動チェック）と、サイレント更新経路
    /// （<see cref="RunSilentUpdate"/> の UI 並走検知と適用直前の所有権取得）の両方が同じ名前を使う。
    /// 片方だけ変えると並走検知が黙って効かなくなるため、ここに 1 か所で定義する。
    /// 値は既存のリリースと互換を保つため変更しない。
    /// <c>Local\</c> プレフィックスでセッションローカルに限定し、別セッション/別ユーザーによる
    /// Mutex 先取りでのサービス妨害（DoS）を防ぐ。
    /// </para>
    /// </summary>
    internal const string MainWindowSingleInstanceMutexName = @"Local\Lhamiel_MainWindow_SingleInstance";

    /// <summary>
    /// プロセスとショートカットで共有する、現在の配置先に対応した AppUserModelID。
    /// </summary>
    internal static string AppUserModelId => TaskbarIdentity.Current;

    /// <summary>
    /// アプリケーションのエントリーポイント。Velopack のブートストラップを実行後、Avalonia を起動する。
    /// --update-check 引数が指定された場合は UI なしでサイレント更新チェックのみ実行する。
    /// </summary>
    [STAThread]
    public static void Main(string[] args)
    {
        CrashHandler.Register();

        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(v =>
            {
                StartupRegistration.Register();
                RefreshShellContextMenuRegistration();
            })
            .OnAfterUpdateFastCallback(v =>
            {
                MarkShortcutIconRestorePending();
                MarkShellContextMenuRefreshPending(GetShellContextMenuRefreshMarkerPath());
                StartupRegistration.Register();
                RefreshShellContextMenuRegistration();
                NotifyShellIconRefresh();
            })
            .OnRestarted(v =>
            {
                if (RestoreSelectedApplicationShortcutIcons())
                    ClearShortcutIconRestorePending();
                else
                    MarkShortcutIconRestorePending();
            })
            .OnBeforeUninstallFastCallback(v => CleanupBeforeUninstall())
            .Run();

        if (args.Length > 0 && args[0] == "--update-check")
        {
            RestoreSelectedApplicationShortcutIconsIfPending();
            RunSilentUpdateCheck();
            return;
        }

        if (args.Length > 0 && args[0] == RestoreShortcutIconsArgument)
        {
            RestoreSelectedApplicationShortcutIconsIfPending();
            Logger.Dispose();
            return;
        }

        if (!IsArchiveWorker)
            RestoreSelectedApplicationShortcutIconsIfPending(retry: false);

        TaskbarIdentity.Apply();
        if (!IsArchiveWorker)
            ShortcutCreator.RefreshKnownApplicationShortcutIdentity();

        RunWithStartupErrorLog(() => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args));
    }

    internal static void RunWithStartupErrorLog(Action run, Action<string, LogLevel>? log = null)
    {
        try
        {
            run();
        }
        catch (Exception ex)
        {
            (log ?? Logger.Log)($"アプリケーション起動エラー: {CrashHandler.FormatExceptionSummary(ex)}", LogLevel.Error);
            throw;
        }
    }

    /// <summary>
    /// インストール／更新で実行ファイルの外部配置先が変わったとき、
    /// Windows 11 の sparse パッケージを現在の場所へ張り直す。
    /// </summary>
    internal static void RefreshShellContextMenuRegistration(
        string? markerPath = null,
        bool? settingsUnreadable = null,
        Func<(bool Extract, bool Compress)>? readSettings = null,
        Func<bool, bool, bool>? setEnabled = null)
    {
        var path = markerPath ?? GetShellContextMenuRefreshMarkerPath();
        MarkShellContextMenuRefreshPending(path);

        if (settingsUnreadable ?? SettingsManager.Instance.StartedWithUnreadableSettings)
        {
            Logger.Log("settings.json を読めなかったため、右クリックメニュー登録の更新を見送りました", LogLevel.Warning);
            return;
        }

        var (extract, compress) = (readSettings ?? ReadContextMenuSettings)();
        if ((setEnabled ?? ShellContextMenu.SetEnabled)(extract, compress))
            DeleteShellContextMenuRefreshMarkers(path);
    }

    private static void MarkShellContextMenuRefreshPending(string markerPath) =>
        WriteMarker(markerPath, "右クリックメニュー再登録マーカーの作成に失敗しました");

    /// <summary>回収中に確保したマーカーの名前（マーカーのパス + この拡張子）。</summary>
    private const string ClaimedMarkerSuffix = ".claimed";

    internal static void DeleteShellContextMenuRefreshMarkers(string markerPath)
    {
        const string failureMessage = "右クリックメニュー再登録マーカーの削除に失敗しました";
        DeleteMarker(markerPath, failureMessage);
        DeleteMarker(markerPath + ClaimedMarkerSuffix, failureMessage);
    }

    /// <summary>
    /// 更新フックが見送った右クリックメニューの再登録を、設定を読めた通常 UI 起動で一度だけ行う。
    /// 適用の前にマーカーを別名へ確保し、適用中に更新フックが書き直した新しいマーカーを消さない。
    /// 成功したとき（または利用者の切替が先に適用済みのとき）だけ確保したマーカーを消し、
    /// 失敗・譲り・例外・確保の失敗では残して次回起動で再試行する。読込不能ならどちらにも触れない。
    /// </summary>
    /// <returns>保留を回収したら true。</returns>
    internal static bool RefreshPendingShellContextMenuRegistration(
        string? markerPath = null,
        bool? settingsUnreadable = null,
        Func<(bool Extract, bool Compress)>? readSettings = null,
        Func<bool, bool, bool>? setEnabled = null)
    {
        var path = markerPath ?? GetShellContextMenuRefreshMarkerPath();
        var claimed = path + ClaimedMarkerSuffix;
        if (!File.Exists(path) && !File.Exists(claimed))
            return false;

        if (settingsUnreadable ?? SettingsManager.Instance.StartedWithUnreadableSettings)
        {
            Logger.Log("settings.json を読めなかったため、右クリックメニュー登録の再登録を見送りました", LogLevel.Warning);
            return false;
        }

        if (File.Exists(path))
        {
            try
            {
                File.Move(path, claimed, overwrite: true);
            }
            catch (Exception ex)
            {
                Logger.LogException("右クリックメニュー再登録マーカーの確保に失敗しました", ex);
                return false;
            }
        }

        var result = ShellContextMenu.RefreshPendingRegistration(
            readSettings ?? ReadContextMenuSettings,
            setEnabled);
        if (result is ShellContextMenu.PendingRefreshResult.Failed or ShellContextMenu.PendingRefreshResult.Busy)
            return false;

        DeleteMarker(claimed, "右クリックメニュー再登録マーカーの削除に失敗しました");
        return true;
    }

    private static (bool Extract, bool Compress) ReadContextMenuSettings()
    {
        var settings = SettingsManager.Instance.Current;
        return (settings.AddExtractToContextMenu, settings.AddCompressToContextMenu);
    }

    /// <summary>
    /// 単一インスタンス Mutex を取得できた直後（<c>App</c>）に呼ぶ。引数なしの通常 UI 起動だけが、
    /// 保留中の再登録を背景で回収する（worker・引数あり・Mutex 取得に失敗したフォールバック起動は除く）。
    /// MSIX 登録は数秒かかり得るため、起動と UI スレッドを塞がない。開始の失敗は起動を妨げない。
    /// </summary>
    internal static void StartPendingShellContextMenuRefresh(string[] args)
    {
        try
        {
            var markerPath = GetShellContextMenuRefreshMarkerPath();
            if (IsArchiveWorker || args.Length != 0
                || (!File.Exists(markerPath) && !File.Exists(markerPath + ClaimedMarkerSuffix)))
                return;

            _ = Task.Run(() =>
            {
                try
                {
                    _ = RefreshPendingShellContextMenuRegistration();
                }
                catch (Exception ex)
                {
                    Logger.LogException("右クリックメニューの再登録で予期しないエラーが発生しました", ex);
                }
            });
        }
        catch (Exception ex)
        {
            Logger.LogException("右クリックメニューの再登録を開始できませんでした", ex);
        }
    }

    /// <summary>
    /// Velopack のアンインストール前フックで、Lhamiel が追加したシェル統合を解除する。
    /// FastCallback 内で完了できるよう、UIを表示せず同期処理だけを実行する。
    /// </summary>
    internal static void CleanupBeforeUninstall(
        Action? unregisterStartup = null,
        Func<bool>? removeContextMenu = null,
        Func<bool>? disassociateAllFileTypes = null,
        Action? clearShellContextMenuRefreshPending = null)
    {
        (clearShellContextMenuRefreshPending ?? (() =>
            DeleteShellContextMenuRefreshMarkers(GetShellContextMenuRefreshMarkerPath())))();
        (unregisterStartup ?? StartupRegistration.Unregister)();
        _ = (removeContextMenu ?? ShellContextMenu.RemoveAll)();
        _ = (disassociateAllFileTypes ?? FileAssociation.DisassociateAllFileTypes)();
    }

    /// <summary>
    /// アップデート適用直後（--veloapp-updated フック）にシェルへアイコン再解決を促す。
    /// Velopack は current/ ディレクトリ差し替え後にタスクバーピンの .lnk を書き換えるが、
    /// Windows 11 のタスクバーが再解決に失敗すると白紙アイコンがアイコンキャッシュに残るため、
    /// SHCNE_ASSOCCHANGED 通知でキャッシュ更新を促す（AUMID 一致設定の補助、best-effort）。
    /// </summary>
    private static void NotifyShellIconRefresh()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            NativeMethods.SHChangeNotify(NativeMethods.SHCNE_ASSOCCHANGED, NativeMethods.SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    /// <summary>
    /// Velopack が更新後に既存ショートカットを実行ファイルのアイコンへ戻した後、
    /// ユーザーが選択しているアプリアイコンを再適用する。
    /// </summary>
    /// <remarks>
    /// <c>OnAfterUpdateFastCallback</c> の実行後に Velopack 自身が .lnk を保存するため、
    /// この処理はショートカット更新後に発火する <c>OnRestarted</c> から呼び出す。
    /// </remarks>
    /// <returns>
    /// すべて復元できたら true。書き込めないショートカットが残ったとき、または設定を読めず
    /// 既定値のアイコンで既存ショートカットを書き換えてしまうため何もしなかったときは false。
    /// </returns>
    internal static bool RestoreSelectedApplicationShortcutIcons(
        Func<string?, bool>? refreshShortcutIcons = null,
        string? appIconVariant = null,
        bool? settingsUnreadable = null,
        bool retry = true)
    {
        if (appIconVariant is null && (settingsUnreadable ?? SettingsManager.Instance.StartedWithUnreadableSettings))
        {
            Logger.Log("settings.json を読めなかったため、ショートカットのアイコン復元を見送りました", LogLevel.Warning);
            return false;
        }

        var variant = Settings.NormalizeAppIconVariant(
            appIconVariant ?? SettingsManager.Instance.Current.AppIconVariant);
        return refreshShortcutIcons is null
            ? ShortcutCreator.RefreshKnownApplicationShortcutIcons(variant, retry)
            : refreshShortcutIcons(variant);
    }

    /// <summary>
    /// Velopack がショートカットを書き戻した後にアイコン復元が必要であることを記録する。
    /// </summary>
    internal static bool MarkShortcutIconRestorePending(string? markerPath = null) =>
        WriteMarker(markerPath ?? GetShortcutIconRestoreMarkerPath(), "ショートカットアイコン復元マーカーの作成に失敗しました");

    /// <summary>
    /// 保留中のアイコン復元を実行する。復元できたときだけマーカーを消し、できなければ次回の起動で再試行する。
    /// </summary>
    internal static bool RestoreSelectedApplicationShortcutIconsIfPending(
        string? markerPath = null,
        Func<string?, bool>? refreshShortcutIcons = null,
        string? appIconVariant = null,
        bool? settingsUnreadable = null,
        bool retry = true)
    {
        var path = markerPath ?? GetShortcutIconRestoreMarkerPath();
        if (!File.Exists(path))
            return false;

        if (!RestoreSelectedApplicationShortcutIcons(refreshShortcutIcons, appIconVariant, settingsUnreadable, retry))
            return false;
        ClearShortcutIconRestorePending(path);
        return true;
    }

    /// <summary>
    /// 復元完了後の保留マーカーを削除する。
    /// </summary>
    internal static void ClearShortcutIconRestorePending(string? markerPath = null) =>
        DeleteMarker(markerPath ?? GetShortcutIconRestoreMarkerPath(), "ショートカットアイコン復元マーカーの削除に失敗しました");

    private static string GetShortcutIconRestoreMarkerPath() =>
        Path.Combine(Settings.AppDataDirectory, ShortcutIconRestoreMarkerFileName);

    private static string GetShellContextMenuRefreshMarkerPath() =>
        Path.Combine(Settings.AppDataDirectory, ShellContextMenuRefreshMarkerFileName);

    private static bool WriteMarker(string path, string failureMessage)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(path, "pending");
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException(failureMessage, ex);
            return false;
        }
    }

    private static void DeleteMarker(string path, string failureMessage)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            Logger.LogException(failureMessage, ex);
        }
    }

    /// <summary>
    /// UI なしでサイレント更新チェックを実行する
    /// Windows ログイン時のスタートアップ (`HKCU\Run` 経由) から呼び出される
    /// </summary>
    /// <remarks>
    /// 適用時は Update.exe がインストール先の全プロセスを強制終了するため、
    /// 動作中の UI・worker があれば適用を見送る。確認とダウンロード（最大10分）の間は Mutex を持たず、
    /// UI の起動を妨げない。適用の直前にだけ <see cref="RunSilentUpdate"/> が Mutex を取って他プロセスを確認する。
    /// 取得済みの更新は、次回のサイレント更新か更新画面の操作時に適用する
    /// （起動時の自動適用は <c>SetAutoApplyOnStartup(false)</c> で無効にしている）。
    /// </remarks>
    private static void RunSilentUpdateCheck()
    {
        _ = SettingsManager.Instance;

        try
        {
            Logger.Log("サイレント更新チェックを開始します。");
            using var gate = new UpdateApplyGate();
            RunSilentUpdate(
                MainWindowSingleInstanceMutexName,
                CheckAndDownloadForSilentUpdate,
                () =>
                {
                    gate.Close();
                    return IsAnotherInstanceRunning();
                });
        }
        catch (Exception ex)
        {
            Logger.LogException("サイレント更新チェック中にエラーが発生しました (適用せず中止)", ex);
        }
        finally
        {
            Logger.Dispose();
        }
    }

    private static Action? CheckAndDownloadForSilentUpdate()
    {
        var result = UpdateChecker.CheckAndDownloadAsync().GetAwaiter().GetResult();

        if (result.Result == UpdateChecker.UpdateResult.Downloaded && result.Info != null && result.Manager != null)
        {
            var manager = result.Manager;
            var info = result.Info;
            Logger.Log("ダウンロード完了。適用の可否を確認します。");
            return () =>
            {
                manager.WaitExitThenApplyUpdates(
                    info, silent: true, restart: true, restartArgs: [RestoreShortcutIconsArgument]);
                Environment.Exit(0);
            };
        }

        Logger.Log($"サイレント更新チェック完了: {result.Result} - {result.Message}");
        return null;
    }

    /// <summary>
    /// 確認とダウンロードは Mutex なしで行い、適用の直前にだけ UI と同じ Mutex の所有権を取って適用する。
    /// </summary>
    /// <param name="mutexName">UI と共有する単一インスタンス Mutex 名</param>
    /// <param name="checkAndDownload">確認とダウンロード。適用が必要なら適用処理を返し、不要なら null</param>
    /// <param name="isAnotherInstanceRunning">自分以外の Lhamiel プロセス（UI・worker）が動作中か</param>
    internal static void RunSilentUpdate(
        string mutexName,
        Func<Action?> checkAndDownload,
        Func<bool> isAnotherInstanceRunning)
    {
        if (Mutex.TryOpenExisting(mutexName, out var running))
        {
            running.Dispose();
            Logger.Log("通常 UI モードが既に起動中のためサイレント更新をスキップします (次回ログイン時に再試行)", LogLevel.Warning);
            return;
        }

        var apply = checkAndDownload();
        if (apply is null)
            return;

        using var guard = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
        if (!createdNew)
        {
            Logger.Log("ダウンロード中に通常 UI モードが起動したため更新の適用を見送ります (次回のサイレント更新または更新画面で適用)", LogLevel.Warning);
            return;
        }

        try
        {
            if (isAnotherInstanceRunning())
            {
                Logger.Log("他の Lhamiel プロセスが動作中のため更新の適用を見送ります (次回のサイレント更新または更新画面で適用)", LogLevel.Warning);
                return;
            }

            Logger.Log("更新を適用します。");
            apply();
        }
        finally
        {
            guard.ReleaseMutex();
        }
    }

    /// <summary>
    /// 自プロセス以外に、同じ実行ファイルの Lhamiel プロセスが動作中かを返す。確認できないときは安全側で true。
    /// </summary>
    internal static bool IsAnotherInstanceRunning()
    {
        var currentPath = Environment.ProcessPath;
        if (currentPath is null)
            return true;

        var selfId = Environment.ProcessId;
        var processName = Path.GetFileNameWithoutExtension(currentPath);
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(processName))
        {
            using (process)
            {
                if (process.Id == selfId)
                    continue;
                try
                {
                    var path = process.MainModule?.FileName;
                    if (string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    const int accessDenied = 5;
                    if (ex.NativeErrorCode != accessDenied || IsInCurrentSession(process))
                        return true;
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        return false;
    }

    internal static bool IsInCurrentSession(System.Diagnostics.Process process)
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        return process.SessionId == current.SessionId;
    }

    /// <summary>
    /// Avaloniaアプリケーションをビルドする
    /// </summary>
    /// <returns>アプリケーションビルダー</returns>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
