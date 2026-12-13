using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Lhamiel.Util;
using Lhamiel.View;
using System.Diagnostics;
using System.Globalization;
namespace Lhamiel;

internal enum CommandLineOperation
{
    Automatic,
    Extract,
    Compress,
}

internal readonly record struct CommandLineRequest(
    string CompressionFormat,
    CommandLineOperation Operation,
    string[] FilePaths);

/// <summary>
/// App.xaml の相互作用ロジック
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// アプリケーションインスタンス管理用の Mutex
    /// </summary>
    private static Mutex? _instanceMutex;

    /// <summary>
    /// IPC サーバーのキャンセル用トークンソース
    /// </summary>
    private CancellationTokenSource? _ipcCts;
    private IDisposable? _workerWindowOpenedSubscription;
    private CancellationTokenRegistration _workerCancellationRegistration;

    // UI スレッド上で、実行中とゲート待機中の CLI / IPC 要求をまとめて管理する。
    private int _pendingCommandLineRequests;
    private ShutdownMode _commandLineShutdownMode;
    private bool _commandLineLifetimeHeld;
    private ArchiveWorkerOutcome _commandLineOutcome;
    private int _pendingIpcDispatches;

    /// <summary>
    /// 現在アクティブなロケール辞書
    /// </summary>
    private IResourceProvider? _activeLocale;

    /// <summary>
    /// サポートされているロケール一覧
    /// </summary>
    public static readonly string[] SupportedLocales =
    [
        "en_US", "ja_JP", "zh_CN", "zh_TW", "de_DE", "fr_FR", "es_ES",
        "it_IT", "pt_BR", "ru_RU", "uk_UA", "id_ID", "fil_PH", "ta_IN", "ko_KR",
        "la_VA", "sa_IN"
    ];

    /// <summary>
    /// ロケール表示名（ネイティブ言語名）
    /// </summary>
    public static readonly Dictionary<string, string> LocaleDisplayNames = new()
    {
        ["en_US"] = "English",
        ["ja_JP"] = "日本語",
        ["zh_CN"] = "简体中文",
        ["zh_TW"] = "繁體中文",
        ["de_DE"] = "Deutsch",
        ["fr_FR"] = "Français",
        ["es_ES"] = "Español",
        ["it_IT"] = "Italiano",
        ["pt_BR"] = "Português (Brasil)",
        ["ru_RU"] = "Русский",
        ["uk_UA"] = "Українська",
        ["id_ID"] = "Bahasa Indonesia",
        ["fil_PH"] = "Tagalog",
        ["ta_IN"] = "தமிழ்",
        ["ko_KR"] = "한국어",
        ["la_VA"] = "Latina",
        ["sa_IN"] = "संस्कृतम्"
    };

    /// <summary>
    /// XAML の初期化
    /// </summary>
    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// コンストラクタ
    /// </summary>
    public App()
    {
        InitializeComponent();

        // SettingsManager を先に初期化（コンストラクタ内で Logger.Initialize も実行される）
        var settings = SettingsManager.Instance.CreateSnapshot();

        // テーマ設定を適用
        RequestedThemeVariant = GetThemeVariant(settings.Theme);

        // ロケール設定を適用（コンストラクタ内では Application.Current が未設定のため this を直接使用）
        var locale = string.IsNullOrEmpty(settings.Locale) ? DetectDefaultLocale() : settings.Locale;
        ApplyLocale(locale);

        // 7z.dll をプロセスに固定して、アンロード時のクラッシュを防止
        NativeLibraryManager.Initialize();

    }

    /// <summary>
    /// アプリケーション起動時の処理
    /// </summary>
    public override async void OnFrameworkInitializationCompleted()
    {
        // 1. UIスレッド（画面操作など）で発生した未処理の例外をキャッチする
        // Avaloniaでは例外ハンドリングは別の方法で行う

        // 2. 未観察タスク例外と、プロセスを終了する未処理例外は Program.Main で登録済みの CrashHandler が処理する

        try
        {
            // メソッド冒頭でコマンドライン引数を一度取得
            var startupArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();

            // 独立した圧縮 worker は、通常画面の単一インスタンスや IPC に参加しない。
            if (!Program.IsArchiveWorker)
            {
                // メインウィンドウの多重起動チェック。
                // Local\ プレフィックスでセッションローカルに限定し、別セッション/別ユーザーによる
                // Mutex 先取りでのサービス妨害（DoS）を防ぐ。
                // 名前は Program のサイレント更新経路と共有する定数（片方だけ変わらないよう 1 か所で定義）。
                const string mutexName = Program.MainWindowSingleInstanceMutexName;

                try
                {
                    _instanceMutex = new Mutex(true, mutexName, out var createdNew);

                    if (!createdNew)
                    {
                        // 既に起動しているインスタンスがある場合
                        Logger.Log("アプリケーションは既に起動しています。既存のインスタンスをアクティブ化します。");

                        // 引数の有無に関わらず IPC を送る。空配列 = 「メイン画面を表示して前面化して」という
                        // 活性化要求として既存インスタンスに伝わる。関連付け / アイコンドロップ起動の圧縮中は
                        // 既存インスタンスに MainWindow が存在しないため、この経路だけがメイン画面を生成・表示できる。
                        Logger.Log(startupArgs.Length > 0
                            ? "コマンドライン引数を既存のインスタンスに送信します。"
                            : "活性化要求（引数なし）を既存のインスタンスに送信します。");
                        // 受信側（既存インスタンス）は自分のカレントディレクトリでパスを解決してしまうため、
                        // 送信側のカレントディレクトリ基準でパス引数だけを絶対化してから転送する。
                        var forwardArgs = AbsolutizeForwardedPathArgs(startupArgs, Environment.CurrentDirectory);
                        var forwarded = await IpcService.SendArgsToExistingInstanceAsync(forwardArgs, ActivateExistingInstance);
                        HandleIpcForwardResult(
                            forwarded,
                            () => NativeMethods.ShowErrorMessageBox(
                                App.Text("Error.IpcForwardFailed"),
                                App.Text("Dialog.Error")));

                        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                        {
                            // 同期で Shutdown すると StartWithClassicDesktopLifetime と競合するため、
                            // Dispatcher 上で後続に実行して初期化が正常に返るようにする
                            Dispatcher.UIThread.Post(() =>
                            {
                                try
                                {
                                    desktop.Shutdown();
                                }
                                catch (InvalidOperationException)
                                {
                                }
                            });
                        }
                        return;
                    }

                    // 単一インスタンスを確保できた通常起動だけ、更新フックが見送った右クリックメニュー登録を背景で回収する。
                    Program.StartPendingShellContextMenuRefresh(startupArgs);
                }
                catch (Exception ex)
                {
                    // Mutex 作成自体に失敗（ACL 拒否 / リソース枯渇 / AV 干渉等）。
                    // 単一インスタンス保証は失われるが、起動を拒否するとユーザーが詰まるためフォールバック起動。
                    // ⚠️ _instanceMutex が null のまま fall-through するので、後続経路の `_instanceMutex?.ReleaseMutex()` が
                    // no-op になることを許容している（RTK レビュー #B1-006 対応で明示化）。
                    _instanceMutex = null;
                    Logger.LogException("Mutex 初期化エラー（単一インスタンス保証なしで起動継続）", ex);
                }

                // 初回起動時は IPC サーバーを開始して後続インスタンスからの引数を待機
                _ipcCts = new CancellationTokenSource();
                // fire-and-forget で捨てた Task が予期せぬ例外で黙って停止すると
                // シングルインスタンス引継ぎが機能しなくなるため、ContinueWith でログ出力
                _ = IpcService.StartServerAsync(OnArgsReceived, _ipcCts.Token)
                    .ContinueWith(
                        t => Logger.LogException("IPCサーバーが予期せず停止しました", t.Exception!),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);
            }

            // 前回の実行で残存した一時ディレクトリを掃除する（OneDrive 同期フォルダや中断時対策）
            if (!Program.IsArchiveWorker)
                _ = Task.Run(() => Util.TempCleanup.CleanupOrphanedTempDirectories());

            base.OnFrameworkInitializationCompleted();
            InitializeWorkerCancellation();

#if DEBUG
            // デバッグモード: CRDebugger を初期化（ダイアログプレビュー機能付き）
            Util.DebugHelper.InitializeCRDebugger();
#endif

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopLifecycle)
            {
                desktopLifecycle.Exit += (_, _) => OnApplicationExiting();
            }

            Logger.LogStartup(startupArgs);

            CommandLineRequest commandLineRequest;
            try
            {
                commandLineRequest = ParseCommandLineArgs(startupArgs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                if (Program.IsArchiveWorker) Environment.ExitCode = (int)ArchiveWorkerOutcome.Failed;
                Logger.LogException("シェルの選択リストを読み込めませんでした", ex);
                await MessageService.ShowError(App.Text("Error.DuringProcessing", ex.Message));
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime failedLifetime)
                    TryShutdownSafely(failedLifetime);
                return;
            }
            if (commandLineRequest.FilePaths.Length > 0)
            {
                // 関連付けから起動：更新チェックは行わず、プログレスバー画面のみ表示
                await ProcessCommandLineFiles(
                    commandLineRequest.FilePaths,
                    commandLineRequest.CompressionFormat,
                    commandLineRequest.Operation);
            }
            else
            {
                // メイン画面起動
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                {
                    // 起動直後は Avalonia が desktop.MainWindow を自動表示するため showExplicitly:false。
                    if (!EnsureMainWindowShown(lifetime, showExplicitly: false))
                    {
                        TryShutdownSafely(lifetime);
                        return;
                    }

                    // メイン画面の起動が成功したら、Settings.Check4UpdatesOnStartup が true なら
                    // バックグラウンドで Velopack 自動更新チェックを実行する。
                    // Check4Update 内部で Dispatcher.UIThread.InvokeAsync しているため、
                    // MainWindow.Show が走り終わってからダイアログが乗る順序になる。
                    if (SettingsManager.Instance.Current.Check4UpdatesOnStartup)
                        Check4Update(manually: false);
                }
            }
        }
        catch (Exception ex)
        {
            // 起動自体の失敗は表示済みの操作失敗と分け、親へ異常終了として返す。
            if (Program.IsArchiveWorker) Environment.ExitCode = 1;
            // 起動エラーの記録は Logger.LogException に一本化する（マスク・redaction・ローテートを通すため）。
            // 以前は %LocalAppData%\Lhamiel\error.log へ直書きしていたが、その書込み自体が失敗すると
            // 後続の Shutdown 処理まで到達しない上、ユーザーパスがマスクされないまま残っていた。
            try
            {
                Logger.LogException("OnFrameworkInitializationCompleted でエラー", ex);
            }
            catch
            {
            }

            // Dispatcher がシャットダウン済みなら Shutdown を呼ばない。
            // 判定は Dispatcher の ShutdownStarted 状態を参照し、ロケール依存の
            // メッセージ文字列マッチを使わない。
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
            {
                TryShutdownSafely(lifetime);
            }
        }
    }

    /// <summary>
    /// Dispatcher シャットダウン済みなどを考慮して安全に Shutdown を試行する。
    /// InvalidOperationException を型ベースで catch することで、ロケール依存の
    /// メッセージ文字列マッチ（ex.Message.Contains("Dispatcher")）を回避する。
    /// </summary>
    /// <param name="lifetime">デスクトップライフタイム</param>
    private static void TryShutdownSafely(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        try
        {
            lifetime.Shutdown();
        }
        catch (InvalidOperationException)
        {
            // Dispatcher がシャットダウン中 / 終了済みだった場合の想定内例外。
            // ロケール依存の文字列マッチは信頼できないため、型のみで判定する。
            try { Logger.Log("Shutdown をスキップ（Dispatcher が既にシャットダウン中）", LogLevel.Warning); } catch { }
        }
    }

    /// <summary>
    /// 既に起動しているメインウィンドウインスタンスをアクティブ化する
    /// </summary>
    private static void ActivateExistingInstance(uint serverPid)
    {
        try
        {
            if (serverPid == 0 || serverPid == (uint)Environment.ProcessId || serverPid > int.MaxValue) return;
            using var currentProcess = Process.GetCurrentProcess();
            using var owner = Process.GetProcessById((int)serverPid);
            if (owner.HasExited || owner.SessionId != currentProcess.SessionId) return;
            if (!NativeMethods.AllowSetForegroundWindow(serverPid))
                Logger.Log($"IPC 所有者への前面化許可が得られませんでした: PID={serverPid}", LogLevel.Warning);
            else
                Logger.Log($"IPC 所有者へ前面化を許可しました: PID={serverPid}");
            // ハンドル未生成の親も IPC 受信後の画面生成で権限を使用できる。
        }
        catch (Exception ex)
        {
            // 接続直後の終了競合・セッション取得失敗でも handoff の送信を妨げない。
            Logger.LogException("IPC 所有者への前面化許可に失敗しました", ex);
        }
    }

    /// <summary>
    /// コマンドライン引数を解析して圧縮形式とファイルパスのリストを返す
    /// </summary>
    /// <remarks>
    /// `--format` 引数値は <see cref="Settings.SupportedCompressionFormats"/> の allow-list で
    /// 検証する。未知の文字列を渡されても下流の Logger.Log にそのまま到達してログインジェクション
    /// （改行混入による SIEM 誤検知等）に繋がる経路を塞ぐ。allow-list 外は "default" にフォールバック。
    /// </remarks>
    internal static CommandLineRequest ParseCommandLineArgs(string[] args)
    {
        var compressionFormat = "default";
        var operation = CommandLineOperation.Automatic;
        var filePaths = new List<string>();

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case ShellSelectionFile.Argument:
                    if (index + 1 >= args.Length)
                        throw new InvalidDataException("Missing shell selection token.");
                    filePaths.AddRange(ShellSelectionFile.Read(args[++index]));
                    break;
                case "--extract":
                    operation = CommandLineOperation.Extract;
                    break;
                case "--compress":
                    operation = CommandLineOperation.Compress;
                    break;
                case CompressionWorkerLauncher.RequestArgument:
                    if (!Program.IsArchiveWorker || index + 1 >= args.Length)
                        throw new InvalidDataException("Compression request requires a worker.");
                    index++;
                    var workerRequest = CompressionWorkerLauncher.CurrentRequest
                        ?? throw new InvalidDataException("Compression request is unavailable.");
                    filePaths.AddRange(workerRequest.SourcePaths);
                    compressionFormat = workerRequest.CompressionFormat;
                    operation = workerRequest.IsExtraction ? CommandLineOperation.Extract : CommandLineOperation.Compress;
                    break;
                case "--format" when index + 1 < args.Length:
                    var requestedFormat = args[++index];
                    compressionFormat = string.Equals(requestedFormat, "LHA", StringComparison.OrdinalIgnoreCase)
                        ? "LZH"
                        : Array.Find(Settings.SupportedCompressionFormats,
                            format => string.Equals(format, requestedFormat, StringComparison.OrdinalIgnoreCase))
                          ?? "default";
                    break;
                default:
                    if (!args[index].StartsWith("--", StringComparison.Ordinal))
                        filePaths.Add(args[index]);
                    break;
            }
        }

        return new CommandLineRequest(compressionFormat, operation, [.. filePaths]);
    }

    /// <summary>
    /// 既存インスタンスへ IPC 転送する前に、パス引数（非オプション引数）だけを
    /// 送信側のカレントディレクトリ基準で絶対パスへ変換した新しい配列を返す。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 受信側は <see cref="ParseCommandLineArgs"/> でパスを未解決のまま収集し、その後の
    /// <c>File.Exists</c> や <c>CompressionWorkerLauncher</c> の <c>Path.GetFullPath</c> を
    /// 「受信側プロセスの」カレントディレクトリで評価する。2 つ目のインスタンスを別ディレクトリから
    /// 相対パス付きで起動すると、別のファイルを指したり見つからなかったりするため、送信側で確定させる。
    /// </para>
    /// <para>
    /// 判定規則は <see cref="ParseCommandLineArgs"/> と一致させる（どちらかを変えるときは両方を直すこと）:
    /// <c>--shell-selection</c> の直後のトークン、worker 要求引数の直後の値、
    /// <c>--format</c> の直後の値（後続がある場合のみ）はオプション値なので変更しない。
    /// <c>--</c> で始まる引数はオプションとしてそのまま転送する。それ以外がパス引数。
    /// </para>
    /// <para>
    /// 絶対化に失敗する文字列（空文字・不正文字など）は元の値のまま転送し、受信側の既存の
    /// 存在確認・エラー処理に委ねる（転送そのものは失敗させない）。
    /// </para>
    /// </remarks>
    /// <param name="args">送信側のコマンドライン引数（実行ファイル名を除く）。</param>
    /// <param name="baseDirectory">相対パスの基準にする送信側のカレントディレクトリ（絶対パス）。</param>
    internal static string[] AbsolutizeForwardedPathArgs(string[] args, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrEmpty(baseDirectory);

        var result = (string[])args.Clone();
        for (var index = 0; index < result.Length; index++)
        {
            switch (result[index])
            {
                case ShellSelectionFile.Argument:
                case CompressionWorkerLauncher.RequestArgument:
                    // 直後のトークン / 要求 ID はパスではないため読み飛ばす（不足時はそのまま転送し、
                    // 受信側の ParseCommandLineArgs が従来どおり不正入力として扱う）。
                    index++;
                    break;
                case "--format" when index + 1 < result.Length:
                    // 形式名はパスではない。ParseCommandLineArgs と同じく後続がある場合だけ値を消費する。
                    index++;
                    break;
                default:
                    if (!result[index].StartsWith("--", StringComparison.Ordinal))
                        result[index] = TryGetFullPath(result[index], baseDirectory);
                    break;
            }
        }

        return result;

        static string TryGetFullPath(string path, string basePath)
        {
            // 既に完全修飾されたパス（\\?\ 付き長パスや UNC を含む）は送信側の値をそのまま渡す。
            // GetFullPath の正規化（.. の畳み込み等）で利用者の指定を変えないため。
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathFullyQualified(path))
                return path;
            try
            {
                // ドライブ相対（"C:foo"）やルート相対（"\foo"）も含め、送信側の基準で確定させる。
                return Path.GetFullPath(path, basePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return path;
            }
        }
    }

    /// <summary>
    /// コマンドライン経由の複数ファイル処理。まとめ圧縮設定に応じて分岐する。
    /// </summary>
    private async Task ProcessCommandLineFiles(
        string[] filePaths,
        string compressionFormat = "default",
        CommandLineOperation operation = CommandLineOperation.Automatic)
    {
        _pendingCommandLineRequests++;
        if (!_commandLineLifetimeHeld && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _commandLineOutcome = ArchiveWorkerOutcome.Succeeded;
            _commandLineShutdownMode = desktop.ShutdownMode;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _commandLineLifetimeHeld = true;
        }

        try
        {
            if (!Program.IsArchiveWorker
                && await TryRunArchiveWorkersAsync(filePaths, compressionFormat, operation))
                return;

            if (_pendingCommandLineRequests > 1)
                Logger.Log($"先行する展開処理の完了を待機します（CLI / IPC 要求: {_pendingCommandLineRequests} 件）。");

            // 各操作の終了ではなく、ゲート待機中の要求も含めた全要求の完了時に終了する。
            await ProcessCommandLineFilesCore(filePaths, compressionFormat, operation, shouldShutdown: false);
        }
        catch (OperationCanceledException)
        {
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Cancelled);
            Logger.Log("コマンドライン要求がキャンセルされました");
        }
        catch (Exception ex)
        {
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);
            Logger.LogException("コマンドライン要求の処理に失敗しました", ex);
            await MessageService.ShowError(App.Text("Error.DuringProcessing", ex.Message));
        }
        finally
        {
            _pendingCommandLineRequests--;
            ScheduleCommandLineCompletion();
        }
    }

    private async Task<bool> TryRunArchiveWorkersAsync(
        string[] filePaths, string compressionFormat, CommandLineOperation operation)
    {
        var validPaths = filePaths.Where(path => File.Exists(path)
            || (operation != CommandLineOperation.Extract && Directory.Exists(path))).ToArray();
        if (validPaths.Length != filePaths.Length)
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);
        if (validPaths.Length == 0)
            return false;

        ViewModels.MainWindowViewModel.Current?.FlushPendingAutoSave();
        var settings = SettingsManager.Instance.CreateSnapshot();
        if (operation == CommandLineOperation.Extract
            || (operation == CommandLineOperation.Automatic && compressionFormat == "default"
                && ArchiveExtractor.AreAllSupportedArchives(validPaths)))
        {
            await RunExtractionWorkersAsync(validPaths, settings);
            return true;
        }
        if (operation == CommandLineOperation.Automatic && compressionFormat == "default"
            && !settings.CompressMultipleAsOne && validPaths.Length > 1)
        {
            // 自動判定の個別処理では、従来どおりアーカイブだけを展開する。
            // 展開も書庫ごとの worker へ渡し、圧縮と並行して処理する。
            var extractionPaths = validPaths.Where(path => File.Exists(path) && ArchiveExtractor.IsSupportedArchiveType(path)).ToArray();
            var extractionSet = extractionPaths.ToHashSet(StringComparer.Ordinal);
            var compressionPaths = validPaths.Where(path => !extractionSet.Contains(path)).ToArray();
            var compression = CompressionWorkerLauncher.RunAsync(compressionPaths, compressionFormat, settings);
            if (extractionPaths.Length > 0)
                await Task.WhenAll(compression, RunExtractionWorkersAsync(extractionPaths, settings));
            else
                await compression;
            RecordCommandLineOutcome((await compression).Outcome);
        }
        else
            RecordCommandLineOutcome((await CompressionWorkerLauncher.RunAsync(validPaths, compressionFormat, settings)).Outcome);
        return true;
    }

    private async Task RunExtractionWorkersAsync(string[] filePaths, Settings settings)
    {
        if (filePaths.Length == 1)
        {
            RecordCommandLineOutcome((await CompressionWorkerLauncher.RunExtractionAsync(filePaths, settings)).Outcome);
            return;
        }

        await RunWithProgressWindowAsync(async (progressWindow, cancellationToken) =>
        {
            var progress = new Progress<int>(completed =>
                progressWindow.UpdateProgress(completed * 100 / filePaths.Length));
            var result = await CompressionWorkerLauncher.RunExtractionAsync(filePaths, settings, cancellationToken, progress);
            RecordCommandLineOutcome(result.Outcome);
        }, App.Text("Progress.Extracting"), "Error.DuringExtraction", shouldShutdown: false, targetPaths: filePaths, cancelAll: true);
    }

    private void InitializeWorkerCancellation()
    {
        if (!Program.IsExtractionWorker) return;
        var token = CompressionWorkerLauncher.WorkerCancellationToken;
        // 共通取消は、token を受け取らない衝突・容量ダイアログも終了させる。
        // 取消後に開くダイアログも対象にし、親の全 worker 完了待ちを止めない。
        _workerWindowOpenedSubscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (token.IsCancellationRequested && window is not ProgressWindow)
                Dispatcher.UIThread.Post(window.Close);
        });
        _workerCancellationRegistration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var window in desktop.Windows.ToArray())
                    if (window is not ProgressWindow) window.Close();
            }
        }));
    }

    private void ScheduleCommandLineCompletion()
    {
        if (!_commandLineLifetimeHeld || _pendingCommandLineRequests != 0)
            return;

        // 無効パスだけの初回要求も、Avalonia の初期化が返った後に終了する。
        Dispatcher.UIThread.Post(() =>
        {
            if (!_commandLineLifetimeHeld || _pendingCommandLineRequests != 0
                || Volatile.Read(ref _pendingIpcDispatches) != 0)
                return;

            _commandLineLifetimeHeld = false;
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                try
                {
                    // 引数なし起動で表示したメイン画面があれば、そのまま常駐する。
                    ShutdownIfNeeded(shouldShutdown: true);
                }
                finally
                {
                    desktop.ShutdownMode = _commandLineShutdownMode;
                }
            }
        });
    }

    private void RecordCommandLineOutcome(ArchiveWorkerOutcome outcome)
    {
        // 複数要求の一部失敗を後続の成功・取消で上書きしない。
        if (outcome == ArchiveWorkerOutcome.Failed || _commandLineOutcome == ArchiveWorkerOutcome.Succeeded)
            _commandLineOutcome = outcome;
    }

    private static ArchiveWorkerOutcome GetUnsuccessfulOperationOutcome()
    {
        // CloseSafe も進捗画面の token を取り消すため、null/false はそれで分類しない。
        // 操作の OCE は別途扱い、共通取消は画面とは独立した named event だけで確認する。
        return CompressionWorkerLauncher.WorkerCancellationToken.IsCancellationRequested
            ? ArchiveWorkerOutcome.Cancelled : ArchiveWorkerOutcome.Failed;
    }

    private async Task ProcessCommandLineFilesCore(
        string[] filePaths,
        string compressionFormat,
        CommandLineOperation operation,
        bool shouldShutdown)
    {
        if (TryFinishEmptyCommandLineRequest(filePaths.Length, shouldShutdown, ScheduleShutdownIfNeeded))
            return;

        // 起動時 CLI と常駐インスタンスの IPC は同じ入口を通る。先行するドロップ操作も含めて
        // トップレベル操作をキュー化し、進捗ウィンドウ・上書き確認・最終移動を重ねない。
        using var operationGate = await ArchiveOperationGate.EnterAsync();

        // codex P2 #3384706125: VM の AutoSave は 300ms デバウンスされるため、設定パネル操作の
        // 直後にシェル/IPC 経由で圧縮・展開が始まると、下の CreateSnapshot が変更前の古い設定を
        // 掴むことがある (ドロップ経路は VM が直接スナップショットを押し下げるのに対し、この経路は
        // 永続層だけを見る)。スナップショット取得前に保留中の AutoSave をフラッシュして揃える。
        // 起動時 CLI・IPC ハンドラ (FromCurrentSynchronizationContext) とも UI スレッドで呼ばれる。
        // 初回起動の CLI 経路では MainWindow 未生成 (Current=null) だが、その場合は
        // デバウンス中の変更も存在しないので no-op で正しい。
        ViewModels.MainWindowViewModel.Current?.FlushPendingAutoSave();

        // 単一ファイルの場合は従来の処理
        if (filePaths.Length == 1)
        {
            await ProcessCommandLineFile(filePaths[0], compressionFormat, operation, shouldShutdown);
            return;
        }

        // 有効なパスのみ収集
        var validPaths = new List<string>();
        foreach (var path in filePaths)
        {
            if (File.Exists(path) || (operation != CommandLineOperation.Extract && Directory.Exists(path)))
                validPaths.Add(path);
            else if (operation == CommandLineOperation.Extract && Directory.Exists(path))
                Logger.Log($"展開直通ルートではフォルダを処理できません: {path}");
            else
                Logger.Log($"指定されたパスが存在しません: {path}");
        }

        if (validPaths.Count != filePaths.Length)
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);

        if (TryFinishEmptyCommandLineRequest(validPaths.Count, shouldShutdown, ScheduleShutdownIfNeeded))
            return;

        var settings = SettingsManager.Instance.CreateSnapshot();

        // すべてアーカイブで圧縮形式未指定なら個別展開
        if (operation == CommandLineOperation.Extract)
        {
            await ProcessMultipleExtractions(
                validPaths.ToArray(), settings, shouldShutdown, allowSelfExtractingExecutable: true);
        }
        else if (operation == CommandLineOperation.Automatic
                 && compressionFormat == "default"
                 && ArchiveExtractor.AreAllSupportedArchives(validPaths))
        {
            await ProcessMultipleExtractions(validPaths.ToArray(), settings, shouldShutdown);
        }
        else
        {
            // アーカイブ以外が混在 or 通常ファイルのみ → 圧縮
            var format = ResolveCompressionFormat(compressionFormat, settings);

            if (settings.CompressMultipleAsOne && validPaths.Count > 1)
            {
                await ProcessMergedCompression(validPaths.ToArray(), settings, format, shouldShutdown);
            }
            else if (CompressionWorkerLauncher.CurrentRequest?.ProcessAsBatch == true)
            {
                await ProcessBatchCompression(validPaths.ToArray(), settings, format, shouldShutdown);
            }
            else
            {
                for (var i = 0; i < validPaths.Count; i++)
                {
                    var isLast = i == validPaths.Count - 1;
                    await ProcessCommandLineFile(validPaths[i], compressionFormat, operation, isLast && shouldShutdown);
                }
            }
        }
    }

    internal static bool HandleIpcForwardResult(bool forwarded, Action notifyFailure)
    {
        if (forwarded)
            return true;

        notifyFailure();
        return false;
    }

    /// <summary>
    /// 処理可能なパスが無い CLI 要求を完了し、自己終了経路なら明示的にシャットダウンする。
    /// IPC 経路は <paramref name="shouldShutdown"/> が false のため常駐を維持する。
    /// </summary>
    internal static bool TryFinishEmptyCommandLineRequest(
        int processablePathCount,
        bool shouldShutdown,
        Action<bool> scheduleShutdownIfNeeded)
    {
        if (processablePathCount != 0)
            return false;

        scheduleShutdownIfNeeded(shouldShutdown);
        return true;
    }

    /// <summary>
    /// コマンドライン処理の共通テンプレート。ProgressWindow のセットアップ・クリーンアップ・
    /// エラーハンドリング・シャットダウン制御を一元管理する。
    /// </summary>
    private async Task RunWithProgressWindowAsync(
        Func<ProgressWindow, CancellationToken, Task> operation,
        string operationName, string errorResourceKey, bool shouldShutdown, IReadOnlyList<string> targetPaths, bool cancelAll = false)
    {
        ProgressWindow? progressWindow = null;

        try
        {
            (progressWindow, var cancellationTokenSource, var cancelHandler) = SetupProgressWindow(operationName, targetPaths, cancelAll);

            using (cancellationTokenSource)
            {
                try
                {
                    progressWindow.CancelRequested += cancelHandler;
                    progressWindow.Show();
                    progressWindow.Activate();
                    await Task.Yield();

                    await operation(progressWindow, cancellationTokenSource.Token);
                }
                finally
                {
                    progressWindow.CancelRequested -= cancelHandler;
                }
            }

            // ファイルマネージャー起動 (operation 内で await 済み) が完了してから ProgressWindow を閉じる。
            // 全 CLI / IPC 要求の完了までは自動シャットダウンしない (ArchiveProcessor が
            // 既に閉じていれば CloseSafe は no-op)。
            progressWindow.CloseSafe();
            ShutdownIfNeeded(shouldShutdown);
        }
        catch (OperationCanceledException)
        {
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Cancelled);
            Logger.Log($"{operationName}がキャンセルされました");
            progressWindow?.CloseSafe();
            ShutdownIfNeeded(shouldShutdown);
        }
        catch (Exception ex)
        {
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);
            Logger.LogException($"{operationName}でエラーが発生", ex);
            try
            {
                await MessageService.ShowAfterClosingAsync(
                    progressWindow is null ? null : () => progressWindow.CloseSafeAsync(),
                    () => MessageService.ShowError(App.Text(errorResourceKey, ex.Message)));
            }
            finally
            {
                ShutdownIfNeeded(shouldShutdown);
            }
        }
    }

    /// <summary>
    /// 複数のアーカイブファイルを個別に展開する
    /// </summary>
    private Task ProcessMultipleExtractions(
        string[] filePaths,
        Settings settings,
        bool shouldShutdown = true,
        bool allowSelfExtractingExecutable = false)
    {
        Logger.Log($"コマンドラインから複数ファイル展開を開始: {filePaths.Length}個のファイル");
        return RunWithProgressWindowAsync(async (progressWindow, ct) =>
        {
            var extractionResults = await ArchiveProcessor.ExtractArchivesAsync(
                filePaths, settings.ExtractionOutputDirectory, settings.ExtractionOutputToSameDirectory,
                progressWindow, ct, allowSelfExtractingExecutable: allowSelfExtractingExecutable);

            if (extractionResults.Count != filePaths.Length)
                RecordCommandLineOutcome(GetUnsuccessfulOperationOutcome());

            if (extractionResults.Count > 0)
            {
                Logger.Log($"複数ファイル展開が完了しました: {extractionResults.Count}/{filePaths.Length}個成功");
                if (settings.OpenExtractionOutputFolder)
                {
                    // ファイルマネージャー起動を並行で投げて Task.WhenAll でまとめて待つ。await することで
                    // 直後の ShutdownIfNeeded より前に全フォルダの起動が完了する (自己終了する
                    // CLI 経路でのシャットダウン競合を解消、v1.0.171 回帰の修正)。順次 await だと
                    // アーカイブ数ぶん起動が直列化してシャットダウンが遅れるため並行化する (gemini)。
                    var openTasks = new List<Task>();
                    foreach (var (_, outputPath, structureInfo) in extractionResults)
                        openTasks.Add(FolderOpener.OpenExtractionResultAsync(outputPath, structureInfo, settings.CreateArchiveNameFolder));
                    await Task.WhenAll(openTasks);
                }
            }
            else
            {
                Logger.Log("複数ファイル展開処理がすべて失敗しました");
            }
        }, App.Text("Progress.Extracting"), "Error.DuringExtraction", shouldShutdown, targetPaths: filePaths, cancelAll: true);
    }

    /// <summary>
    /// 複数ファイルをまとめて1つのアーカイブに圧縮
    /// </summary>
    private Task ProcessMergedCompression(string[] sourcePaths, Settings settings, string format, bool shouldShutdown = true)
    {
        Logger.Log($"コマンドラインからまとめ圧縮を開始: {sourcePaths.Length}個の対象、形式={format}");
        return RunWithProgressWindowAsync(async (progressWindow, ct) =>
        {
            var success = await ArchiveProcessor.CompressMergedAsync(
                sourcePaths, settings.CompressionOutputDirectory, settings.CompressionOutputToSameDirectory,
                format, progressWindow, ct);

            if (success)
            {
                Logger.Log("まとめ圧縮処理が完了しました");
                if (settings.OpenCompressionOutputFolder)
                {
                    var baseDir = settings.CompressionOutputToSameDirectory
                        ? Path.GetDirectoryName(sourcePaths[0]) ?? ""
                        : settings.CompressionOutputDirectory;
                    // await して ShutdownIfNeeded より前にファイルマネージャー起動を完了させる (v1.0.171 回帰の修正)。
                    await FolderOpener.OpenFolderAsync(baseDir);
                }
            }
            else
            {
                RecordCommandLineOutcome(GetUnsuccessfulOperationOutcome());
                Logger.Log("まとめ圧縮処理が失敗しました");
            }
        }, App.Text("Progress.Compressing"), "Error.DuringCompression", shouldShutdown, targetPaths: sourcePaths, cancelAll: true);
    }

    /// <summary>
    /// コマンドラインで指定されたファイルまたはフォルダの処理を実行（単一ファイル）
    /// </summary>
    /// <param name="path">処理するファイルまたはフォルダのパス</param>
    /// <param name="compressionFormat">圧縮形式（"default"の場合は展開、具体的な形式の場合は圧縮）</param>
    /// <param name="operation">自動判定、展開直通、圧縮直通の処理ルート。</param>
    /// <param name="shouldShutdown">処理終了後にアプリケーションを終了するかどうか</param>
    private async Task ProcessCommandLineFile(
        string path,
        string compressionFormat = "default",
        CommandLineOperation operation = CommandLineOperation.Automatic,
        bool shouldShutdown = true)
    {
        try
        {
            Logger.Log($"コマンドラインから処理を開始: {path}, 圧縮形式: {compressionFormat}, 終了フラグ: {shouldShutdown}");

            // パスが存在するかチェック
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);
                Logger.Log($"指定されたパスが存在しません: {path}");
                await MessageService.ShowAfterClosingAsync(
                    closeTransientWindow: null,
                    () => MessageService.ShowError(App.Text("Error.FolderNotFound", path)));
                ShutdownIfNeeded(shouldShutdown);
                return;
            }

            // 設定を読み込み
            var settings = SettingsManager.Instance.CreateSnapshot();

            if (operation == CommandLineOperation.Extract)
            {
                if (!File.Exists(path))
                {
                    Logger.Log($"展開直通ルートではファイルだけを処理できます: {path}");
                    await MessageService.ShowAfterClosingAsync(
                        closeTransientWindow: null,
                        () => MessageService.ShowError(App.Text("Error.UnsupportedFormat", Path.GetExtension(path))));
                    ShutdownIfNeeded(shouldShutdown);
                    return;
                }

                Logger.Log($"展開直通ルートでファイルを展開します: {path}");
                await ProcessFileExtraction(path, settings, shouldShutdown, allowSelfExtractingExecutable: true);
                return;
            }

            // ファイルかフォルダかを判定して適切な処理を実行
            if (File.Exists(path))
            {
                // アーカイブファイル形式かどうかを判定
                if (ArchiveExtractor.IsSupportedArchiveType(path))
                {
                    // アーカイブファイルの場合
                    if (operation != CommandLineOperation.Compress && compressionFormat == "default")
                    {
                        // 圧縮形式が指定されていない場合は展開処理を実行
                        Logger.Log($"アーカイブファイルを展開処理します: {path}");
                        await ProcessFileExtraction(path, settings, shouldShutdown);
                    }
                    else
                    {
                        // 圧縮形式が指定されている場合は、アーカイブファイルそのものを圧縮
                        Logger.Log($"アーカイブファイルを{compressionFormat}で圧縮処理します: {path}");
                        await ProcessCompression(path, settings, compressionFormat, shouldShutdown);
                    }
                }
                else
                {
                    // 通常ファイルの場合は圧縮処理を実行
                    Logger.Log($"ファイルを圧縮処理します: {path}");
                    await ProcessCompression(path, settings, compressionFormat, shouldShutdown);
                }
            }
            else if (Directory.Exists(path))
            {
                // フォルダの場合は圧縮処理を実行
                Logger.Log($"フォルダを圧縮処理します: {path}");
                await ProcessCompression(path, settings, compressionFormat, shouldShutdown);
            }
        }
        catch (Exception ex)
        {
            RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);
            Logger.LogException("コマンドライン処理でエラーが発生", ex);
            try
            {
                await MessageService.ShowAfterClosingAsync(
                    closeTransientWindow: null,
                    () => MessageService.ShowError(App.Text("Error.DuringProcessing", ex.Message)));
            }
            finally
            {
                ShutdownIfNeeded(shouldShutdown);
            }
        }
    }

    /// <summary>
    /// 画面から受け付けた複数入力を、共通のパスワードとキャンセル単位で圧縮する。
    /// </summary>
    private async Task ProcessBatchCompression(string[] sourcePaths, Settings settings, string format, bool shouldShutdown)
    {
        await RunWithProgressWindowAsync(async (progressWindow, cancellationToken) =>
        {
            // UI の 1 ドロップは 1 バッチ。衝突の事前解決・1 回のパスワード入力・全体取消を維持する。
            var success = await ArchiveProcessor.CompressItemsAsync(
                sourcePaths, settings.CompressionOutputDirectory, settings.CompressionOutputToSameDirectory,
                format, progressWindow, cancellationToken, closeWindowOnCompletion: true,
                reportAllSucceeded: allSucceeded =>
                {
                    if (!allSucceeded) RecordCommandLineOutcome(ArchiveWorkerOutcome.Failed);
                });
            if (!success)
                RecordCommandLineOutcome(GetUnsuccessfulOperationOutcome());
            if (success && settings.OpenCompressionOutputFolder)
            {
                var outputDirectories = settings.CompressionOutputToSameDirectory
                    ? sourcePaths.Select(path => Path.GetDirectoryName(path))
                        .Select(dir => string.IsNullOrEmpty(dir) ? settings.CompressionOutputDirectory : dir)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                    : [settings.CompressionOutputDirectory];
                foreach (var directory in outputDirectories)
                    await FolderOpener.OpenFolderAsync(directory);
            }
        }, App.Text("Progress.Compressing"), "Error.DuringCompression", shouldShutdown, targetPaths: sourcePaths, cancelAll: true);
    }

    /// <summary>圧縮形式を解決する。"default" の場合は設定値を使用する。</summary>
    private static string ResolveCompressionFormat(string compressionFormat, Settings settings)
    {
        return compressionFormat == "default" ? settings.CompressionFormat : compressionFormat;
    }

    /// <summary>
    /// ProgressWindow を初期化し、キャンセル処理をセットアップする
    /// </summary>
    /// <param name="operationType">操作タイプ（"展開"、"圧縮"など）</param>
    /// <param name="targetPaths">受付時の処理対象パス</param>
    /// <param name="cancelAll">全対象をまとめて取消する操作かどうか</param>
    /// <returns>(progressWindow, cts, cancelHandler)</returns>
    private static (ProgressWindow progressWindow, CancellationTokenSource cts, EventHandler cancelHandler) SetupProgressWindow(string operationType, IReadOnlyList<string> targetPaths, bool cancelAll)
    {
        var progressWindow = new ProgressWindow(operationType);
        progressWindow.SetOperationTarget(targetPaths, cancelAll);
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null && desktop.MainWindow != progressWindow)
            progressWindow.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        else
            progressWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(CompressionWorkerLauncher.WorkerCancellationToken);
        EventHandler cancelHandler = (_, _) =>
        {
            try
            {
                if (!cts.IsCancellationRequested)
                    cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // CTSが既に破棄されている場合は無視
            }
        };
        return (progressWindow, cts, cancelHandler);
    }

    /// <summary>
    /// ファイルの展開処理を実行
    /// </summary>
    private Task ProcessFileExtraction(
        string filePath,
        Settings settings,
        bool shouldShutdown = true,
        bool allowSelfExtractingExecutable = false)
    {
        return RunWithProgressWindowAsync(async (progressWindow, ct) =>
        {
            var (finalOutputPath, structureInfo) = await ArchiveProcessor.ExtractArchiveAsync(
                filePath, settings.ExtractionOutputDirectory, settings.ExtractionOutputToSameDirectory,
                progressWindow, ct, allowSelfExtractingExecutable: allowSelfExtractingExecutable);

            if (finalOutputPath != null)
            {
                Logger.Log("ファイル展開処理が完了しました");
                if (settings.OpenExtractionOutputFolder)
                    // await して ShutdownIfNeeded より前にファイルマネージャー起動を完了させる (v1.0.171 回帰の修正)。
                    await FolderOpener.OpenExtractionResultAsync(finalOutputPath, structureInfo, settings.CreateArchiveNameFolder);
            }
            else
            {
                RecordCommandLineOutcome(GetUnsuccessfulOperationOutcome());
                Logger.Log("ファイル展開処理が失敗しました");
            }
        }, App.Text("Progress.Extracting"), "Error.DuringExtraction", shouldShutdown, targetPaths: [filePath]);
    }

    /// <summary>
    /// ファイルまたはフォルダの圧縮処理を実行
    /// </summary>
    private Task ProcessCompression(string sourcePath, Settings settings, string compressionFormat = "default", bool shouldShutdown = true)
    {
        var format = ResolveCompressionFormat(compressionFormat, settings);
        return RunWithProgressWindowAsync(async (progressWindow, ct) =>
        {
            var success = await ArchiveProcessor.CompressItemAsync(
                sourcePath, settings.CompressionOutputDirectory, settings.CompressionOutputToSameDirectory,
                format, progressWindow, null, ct);

            if (success)
            {
                Logger.Log("圧縮処理が完了しました");
                if (settings.OpenCompressionOutputFolder)
                {
                    var finalOutputPath = ArchiveCompressor.GetCompressedFileName(
                        sourcePath, format, settings.CompressionOutputDirectory, settings.CompressionOutputToSameDirectory);
                    var directoryToOpen = Path.GetDirectoryName(finalOutputPath);
                    if (directoryToOpen != null)
                        // await して ShutdownIfNeeded より前にファイルマネージャー起動を完了させる (v1.0.171 回帰の修正)。
                        await FolderOpener.OpenFolderAsync(directoryToOpen);
                }
            }
            else
            {
                RecordCommandLineOutcome(GetUnsuccessfulOperationOutcome());
                Logger.Log("圧縮処理が失敗しました");
            }
        }, App.Text("Progress.Compressing"), "Error.DuringCompression", shouldShutdown, targetPaths: [sourcePath]);
    }

    /// <summary>
    /// 条件に応じてアプリケーションを終了する
    /// </summary>
    /// <param name="shouldShutdown">終了フラグ</param>
    private void ShutdownIfNeeded(bool shouldShutdown)
    {
        if (shouldShutdown && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var hasVisibleWindow = desktop.Windows.OfType<Window>().Any(w => w.IsVisible);
            if (!hasVisibleWindow)
            {
                // MainWindow のある通常 UI は終了せず、自己終了する CLI / worker だけに返す。
                Environment.ExitCode = (int)_commandLineOutcome;
                desktop.Shutdown((int)_commandLineOutcome);
            }
        }
    }

    /// <summary>
    /// Avalonia のメインループ開始前でも安全に終了できるよう、Dispatcher の後続へ Shutdown を予約する。
    /// 起動初期化中に同期 Shutdown すると StartCore が停止済み Dispatcher へ入り例外になる。
    /// </summary>
    private void ScheduleShutdownIfNeeded(bool shouldShutdown)
    {
        if (!shouldShutdown || ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        Dispatcher.UIThread.Post(() => TryShutdownSafely(desktop));
    }

    /// <summary>
    /// IPC 経由で引数を受信したときの処理
    /// </summary>
    /// <param name="args">受信した引数</param>
    private void OnArgsReceived(string[] args)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 受信済みだが UI スレッドでまだ処理していない要求も、終了判定から守る。
            Interlocked.Increment(ref _pendingIpcDispatches);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Logger.Log("IPC経由でコマンドライン引数を受信しました。");

                    if (args is [Program.SavedPasswordChangedArgument])
                    {
                        ViewModels.MainWindowViewModel.Current?.FlushPendingAutoSave();
                        SettingsManager.Instance.RefreshSavedCompressionPassword();
                        ViewModels.MainWindowViewModel.RaiseSavedPasswordExternallyChanged();
                        return;
                    }

                    if (args.Length == 0)
                    {
                        EnsureMainWindowShown(desktop, showExplicitly: true);
                        return;
                    }

                    CommandLineRequest request;
                    try
                    {
                        request = ParseCommandLineArgs(args);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
                    {
                        Logger.LogException("シェルの選択リストを読み込めませんでした", ex);
                        _ = MessageService.ShowError(App.Text("Error.DuringProcessing", ex.Message));
                        return;
                    }

                    // 操作フラグだけの起動も、初回起動と同じくメイン画面を表示する。
                    if (request.FilePaths.Length == 0)
                    {
                        EnsureMainWindowShown(desktop, showExplicitly: true);
                        return;
                    }

                    // 起動時と同じ入口で圧縮・展開を独立 worker へ渡す。
                    _ = ProcessCommandLineFiles(
                        request.FilePaths,
                        request.CompressionFormat,
                        request.Operation).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                            Logger.LogException("IPC経由の処理でエラーが発生", t.Exception!);
                    }, TaskScheduler.FromCurrentSynchronizationContext());
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingIpcDispatches);
                    ScheduleCommandLineCompletion();
                }
            });
        }
    }

    /// <summary>
    /// メインウィンドウを確実に表示・前面化する。存在しなければ生成する。
    /// 起動時（引数なし）と、IPC 経由の活性化要求の両方から共用される。
    /// </summary>
    /// <param name="desktop">デスクトップライフタイム</param>
    /// <param name="showExplicitly">
    /// 新規生成した MainWindow を明示的に Show + 前面化するか。
    /// 起動直後（OnFrameworkInitializationCompleted 内）は Avalonia が自動表示するため false、
    /// ライフタイム開始後（IPC 受信時など）は自動表示されないため true を渡す。
    /// </param>
    /// <returns>メインウィンドウが利用可能（生成成功 or 既存）なら true、生成失敗なら false</returns>
    private bool EnsureMainWindowShown(IClassicDesktopStyleApplicationLifetime desktop, bool showExplicitly)
    {
        // メインウィンドウが未生成（headless な関連付け圧縮中インスタンスなど）の場合は生成する。
        if (desktop.MainWindow == null)
        {
            try
            {
                desktop.MainWindow = new MainWindow();
            }
            catch (Exception windowEx)
            {
                Logger.LogException("メインウィンドウの作成に失敗しました（グラフィックス初期化などの可能性）", windowEx);
                return false;
            }

            // 起動直後（OnFrameworkInitializationCompleted 内）は Avalonia が desktop.MainWindow を
            // 自動表示するため、二重 Show を避けて showExplicitly:false で早期 return する。
            // ライフタイム開始後（IPC 受信時など）は自動表示されないため、以降の Show + 前面化を行う。
            if (!showExplicitly)
            {
                NotifySettingsUnreadableOnce();
                return true;
            }
        }

        // 既存 or 生成直後のメインウィンドウを復元・前面化する。
        var window = desktop.MainWindow!;
        if (!window.IsVisible)
            window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
        window.Focus();

        // 第 2 インスタンスが AllowSetForegroundWindow で前面化権を付与済みの前提で、
        // 自プロセスのウィンドウハンドルに対して明示的に SetForegroundWindow を撃つ。
        // Avalonia の Activate だけでは環境によってフォアグラウンドロックで空振りするため、
        // ネイティブ呼び出しを併用して確実に前面化する。
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero)
            NativeMethods.SetForegroundWindow(handle);

        NotifySettingsUnreadableOnce();
        return true;
    }

    private bool _settingsUnreadableNotified;

    /// <summary>
    /// 起動時に settings.json を読めなかった UI セッションで、保存されないことを1回だけ警告する。
    /// メインウィンドウを出す経路（EnsureMainWindowShown）だけから呼ぶため、CLI・worker・サイレント更新確認では出ない。
    /// 起動順・終了判定を止めないよう、待たずにウィンドウ表示後へ投げる。
    /// </summary>
    private void NotifySettingsUnreadableOnce()
    {
        if (_settingsUnreadableNotified || !SettingsManager.Instance.StartedWithUnreadableSettings)
            return;

        _settingsUnreadableNotified = true;
        Dispatcher.UIThread.Post(() => _ = MessageService.ShowError(App.Text("Error.SettingsUnreadableStartup")));
    }


    /// <summary>自動更新チェックのタイムアウト（自動チェックのみ適用、手動チェックは無制限）。</summary>
    /// <remarks>
    /// UI 経路のため <see cref="UpdateChecker.CheckTimeoutMs"/> (10 秒、サイレント CLI 経路) より
    /// 長めに取る。Velopack の半開き TCP / DNS 異常で長時間ロックされるのを防ぐ。
    /// </remarks>
    private static readonly TimeSpan AutomaticUpdateCheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>更新チェック中かどうかのアトミックフラグ（0=未実行, 1=実行中）。</summary>
    /// <remarks>
    /// 起動時自動チェック (Check4Update(false)) と設定タブの「アップデート確認」ボタン
    /// (Check4Update(true)) が同時に走らないように先勝ち排他する。
    /// Interlocked.CompareExchange で原子的に状態遷移するため lock 不要。
    /// </remarks>
    private static int _isCheckingUpdate;

    /// <summary>
    /// 更新チェックが進行中かどうかを ViewModel / 他ロジックから観測するための public 読み取りプロパティ。
    /// 値は <see cref="_isCheckingUpdate"/> をロックフリーで読む（実行中: true / 未実行: false）。
    /// </summary>
    public static bool IsUpdateCheckInProgress =>
        Interlocked.CompareExchange(ref _isCheckingUpdate, 0, 0) == 1;

    /// <summary>更新チェックの進行状態が変化したときに発火するイベント (true=開始 / false=終了)。</summary>
    /// <remarks>
    /// 起動時自動チェックと手動チェック (アップデート確認ボタン) の両経路から発火する。
    /// MainWindowViewModel はこれを購読して IsCheckingUpdate を駆動し、ボタンの IsEnabled を制御する。
    /// ハンドラはバックグラウンドスレッドから呼ばれる可能性があるため、UI 更新は購読側で
    /// Dispatcher.UIThread に marshal すること。
    /// </remarks>
    public static event Action<bool>? UpdateCheckStateChanged;

    /// <summary>更新チェック開始の試行。0→1 への遷移に成功した場合のみ true を返し、イベントを発火する。</summary>
    private static bool TryBeginUpdateCheck()
    {
        if (Interlocked.CompareExchange(ref _isCheckingUpdate, 1, 0) != 0)
            return false;
        RaiseUpdateCheckStateChanged(true);
        return true;
    }

    /// <summary>更新チェック終了。1→0 への遷移に成功した場合のみイベントを発火する（多重呼出に対して冪等）。</summary>
    private static void EndUpdateCheck()
    {
        if (Interlocked.CompareExchange(ref _isCheckingUpdate, 0, 1) == 1)
            RaiseUpdateCheckStateChanged(false);
    }

    /// <summary>イベント発火時のハンドラ例外を握りつぶしてフラグ管理を巻き戻さないためのラッパー。</summary>
    private static void RaiseUpdateCheckStateChanged(bool inProgress)
    {
        try { UpdateCheckStateChanged?.Invoke(inProgress); }
        catch (Exception ex) { Logger.LogException("UpdateCheckStateChanged ハンドラで例外", ex); }
    }

    /// <summary>
    /// GitHubリリースから最新バージョンを確認し、更新がある場合は VelopackUpdateDialog.Avalonia の
    /// <see cref="VelopackUpdateDialog.UpdateDialogWindow"/> でダウンロード / 適用までを誘導する。
    /// </summary>
    /// <param name="manually">
    /// true: 手動チェック（最新版でも結果ダイアログを残す、無視タグは無視）。
    /// false: 自動チェック（更新がある場合のみ表示、<see cref="Settings.IgnoreUpdateTag"/> と一致したら何も表示しない）。
    /// </param>
    public static void Check4Update(bool manually = false)
    {
        // 進行中フラグの先勝ちで二重起動を防止する（起動時自動チェック / 手動チェック 両経路に共通）。
        // 並走中は UI 側の「アップデート確認」ボタンが UpdateCheckStateChanged 経由で IsEnabled=false に
        // 落ちるため、ユーザーは押せない → サイレント return しても操作不可で違和感が出ない。
        if (!TryBeginUpdateCheck())
        {
            return;
        }

        // InvokeAsync 自体が Dispatcher shutdown 中に同期例外を投げると _isCheckingUpdate が
        // 1 のまま固着するため、try/catch でガード + ContinueWith で fallback リセットを敷く。
        try
        {
            var op = Dispatcher.UIThread.InvokeAsync(async () =>
            {
                try
                {
                    // UpdateManager 組み立ては UpdateChecker.TryBuildUpdateManager に集約 (DRY)。
                    // サイレント経路 (Program.cs --update-check) と同一の組み立てロジックを共有する。
                    var settings = SettingsManager.Instance.CreateSnapshot();
                    var built = UpdateChecker.TryBuildUpdateManager(settings);
                    if (built is null)
                    {
                        Logger.Log("更新元リポジトリが未設定のため自動更新チェックをスキップします。", LogLevel.Warning);
                        // 手動チェック時はサイレント return すると「ボタン押しても何も起きない」に見えるため
                        // ユーザーに理由を明示する。
                        if (manually)
                            await MessageService.ShowInfo(App.Text("Update.RepoNotConfigured"));
                        return;
                    }
                    var (mgr, baseUrl, channel) = built.Value;
                    var isPrerelease = channel.Equals("prerelease", StringComparison.OrdinalIgnoreCase);

                    if (!mgr.IsInstalled)
                    {
                        // IsInstalled=false は (1) `dotnet run` 等の開発実行、または
                        // (2) Velopack manifest 破損 / 手動 ZIP 配置 / current/ シンボリックリンク欠損 のいずれか。
                        // サポート時の切り分けのため ProcessPath を併記する。
                        Logger.Log(
                            $"Velopack の IsInstalled=false のため自動更新チェックをスキップ (開発実行 or manifest 破損の可能性): ProcessPath={Environment.ProcessPath ?? "(unknown)"}",
                            LogLevel.Warning);
                        // 手動チェック時はサイレント return すると「ボタン押しても何も起きない」に見えるため
                        // 開発環境スキップである旨を明示する。
                        if (manually)
                            await MessageService.ShowInfo(App.Text("Update.DevSkip"));
                        return;
                    }

                    // VelopackUpdateDialog.Avalonia 1.0.3 の IgnoredTagName を使用する。
                    // パッケージ側の ShowAsync 自動チェック分岐が「Available && tag != IgnoredTagName」のときだけ
                    // Window を開くので、ホスト側で UpToDate / Failed / IgnoredTag 一致を先回り判定する必要はない。
                    // 手動チェック (manualCheck:true) では IgnoredTagName を無視して常に最新を表示する。
                    var options = new VelopackUpdateDialog.UpdateDialogOptions
                    {
                        Strings = Models.LhamielUpdateStrings.Instance,
                        IgnoredTagName = SettingsManager.Instance.Current.IgnoreUpdateTag,
                    };
                    options.VersionIgnored += tag =>
                        Dispatcher.UIThread.Post(() =>
                        {
                            // MutateAndSave で atomic にする (Mutate と Save の間に別 thread が割り込まない)。
                            // Save 失敗時のメモリは SettingsManager が変更前へ戻すので、ここでは通知する
                            // ("スキップしたのに次回再表示" のサイレント失効を防ぐ)。
                            try
                            {
                                SettingsManager.Instance.MutateAndSave(s => s.IgnoreUpdateTag = tag);
                                Logger.Log($"IgnoreUpdateTag を保存: {tag}", LogLevel.Warning);
                            }
                            catch (Exception saveEx)
                            {
                                Logger.LogException("IgnoreUpdateTag の保存に失敗", saveEx);
                                _ = MessageService.ShowError(App.Text("Error.SaveSettingsFailed", saveEx.Message));
                            }
                        });
                    options.ErrorOccurred += ex =>
                        // フルスタックトレースは、サポートへ共有されうるログに含まれる懸念
                        // (内部 URL / プロキシ情報 / 例外チェーンが露出)。要点のみ Warning で記録する。
                        Logger.Log(
                            $"Velopack 更新失敗: {ex.GetType().Name}: {ex.Message}",
                            LogLevel.Warning);

                    var owner = (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

                    Logger.Log(
                        $"Velopack 自動更新チェック開始: manually={manually}, baseUrl={baseUrl}, channel={(isPrerelease ? "prerelease" : "release")}",
                        LogLevel.Warning);

                    // VelopackUpdateDialog.Avalonia 1.0.3 の ShowAsync が自動分岐で
                    // 「Available && tag != IgnoredTagName」のときだけ Window を開く。
                    // UpToDate / Failed / IgnoredTag 一致はパッケージ側で内部処理されダイアログは開かない。
                    // 手動チェック (manualCheck:true) では IgnoredTagName を無視して常に最新を表示する。
                    //
                    // タイムアウトは自動チェックのみ 30 秒で設定する。
                    // Velopack の半開き TCP / DNS 異常で長時間ロックされるのを防ぐ。
                    // 手動チェックはユーザーが待てる前提で無制限（Close で中断可）。
                    CancellationToken cancelToken = CancellationToken.None;
                    CancellationTokenSource? autoCts = null;
                    if (!manually)
                    {
                        autoCts = new CancellationTokenSource(AutomaticUpdateCheckTimeout);
                        cancelToken = autoCts.Token;
                    }

                    try
                    {
                        using var dialogAppearance = View.UpdateDialogAppearance.Observe();
                        await VelopackUpdateDialog.UpdateDialogWindow.ShowAsync(
                            owner, mgr, options, manualCheck: manually, cancelToken);
                    }
                    catch (OperationCanceledException)
                    {
                        Logger.Log(
                            $"自動更新チェックがタイムアウトしました（{AutomaticUpdateCheckTimeout.TotalSeconds:F0} 秒）: baseUrl={baseUrl}, channel={(isPrerelease ? "prerelease" : "release")}",
                            LogLevel.Warning);
                        return;
                    }
                    finally
                    {
                        autoCts?.Dispose();
                        // Velopack の UpdateManager が IDisposable を実装している場合の Dispose。
                        // タイムアウト時の HttpClient リーク防止 + 確実なリソース解放のため。
                        (mgr as IDisposable)?.Dispose();
                    }

                    Logger.Log(
                        $"Velopack 自動更新チェック完了: manually={manually}",
                        LogLevel.Warning);
                }
                catch (Exception e)
                {
                    Logger.LogException("更新チェック失敗", e);
                }
                finally
                {
                    EndUpdateCheck();
                }
            });

            // InvokeAsync の DispatcherOperation がキャンセル / 失敗で lambda が走らなかった場合の
            // _isCheckingUpdate フォールバックリセット。Dispatcher shutdown 中の OperationCanceledException
            // でも stuck しないようにする。
            // EndUpdateCheck() 自体が 1→0 への CAS なので、通常 finally と二重で呼ばれても冪等。
            _ = op.ContinueWith(t =>
            {
                if (IsUpdateCheckInProgress)
                {
                    EndUpdateCheck();
                    if (t.IsFaulted)
                        Logger.LogException("Check4Update の DispatcherOperation が異常終了", t.Exception!);
                    else if (t.IsCanceled)
                        Logger.Log("Check4Update の DispatcherOperation がキャンセルされました", LogLevel.Warning);
                }
            }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            // InvokeAsync 呼び出し自体の同期例外 (Dispatcher shutdown 中など)。
            EndUpdateCheck();
            Logger.LogException("Check4Update の InvokeAsync 呼び出しに失敗", ex);
        }
    }

    /// <summary>
    /// アプリケーション終了時の処理
    /// </summary>
    public void OnApplicationExiting()
    {
        Logger.Log("アプリケーション終了");

        // 進行中の Check4Update は待たずに終了する。
        // 旧実装はここ（Exit イベント = UI スレッド）で Thread.Sleep(50) を最大 2 秒繰り返していたが、
        // Check4Update の async ラムダは UI の同期コンテキストで await しており、finally の EndUpdateCheck も
        // ContinueWith の保険も UI スレッドの再開が前提なので、UI スレッドを塞ぐ待機は必ず 2 秒満了し、
        // 「Logger.Dispose 前の完結待ち」も達成できなかった。
        // 終了後に更新チェック側がログを書いても安全なように、Logger.Dispose 後の Log / LogException は
        // Logger 側で no-op にしている（Logger.Dispose の remarks 参照）。
        if (IsUpdateCheckInProgress)
            Logger.Log("更新チェック進行中のまま終了します（完了は待ちません）", LogLevel.Warning);

        // debounce 中の設定保存をフラッシュ（設定変更直後の終了でもロストしない）
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } mainWindow }
            && mainWindow.DataContext is ViewModels.MainWindowViewModel vm)
        {
            // 右クリックメニューの登録が進行中なら、保存する設定と登録状態が食い違わないよう上限付きで待つ。
            vm.CompleteContextMenuRegistrationBeforeExit();
            vm.FlushPendingAutoSave();
        }

        // CTS の安全な破棄（ObjectDisposedException を無視）
        TryCancelAndDispose(_ipcCts);
        _workerCancellationRegistration.Dispose();
        _workerWindowOpenedSubscription?.Dispose();
        CompressionWorkerLauncher.ReleaseWorkerCancellation();

        // Mutex の安全な解放と破棄
        try
        {
            _instanceMutex?.ReleaseMutex();
            Logger.Log("Mutex をリリースしました");
        }
        catch (Exception ex) when (ex is ApplicationException or ObjectDisposedException)
        {
        }

        try
        {
            _instanceMutex?.Dispose();
            Logger.Log("Mutex を破棄しました");
        }
        catch (ObjectDisposedException)
        {
        }

        Logger.Dispose();
    }

    /// <summary>
    /// CancellationTokenSource を安全にキャンセルして破棄する（ObjectDisposedException を無視）
    /// </summary>
    private static void TryCancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// テーマ文字列から ThemeVariant を取得する
    /// </summary>
    /// <param name="theme">テーマ名（"System", "Dark", "Light"）</param>
    private static ThemeVariant GetThemeVariant(string theme) => theme switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default // "System" → OS追従
    };

    /// <summary>
    /// テーマを切り替える
    /// </summary>
    /// <param name="theme">テーマ名（"System", "Dark", "Light"）</param>
    public static void SetTheme(string theme)
    {
        if (Current is not App app)
            return;

        app.RequestedThemeVariant = GetThemeVariant(theme);
    }

    /// <summary>
    /// ロケールを切り替える（静的メソッド。Application.Current 経由でアクセス）
    /// </summary>
    /// <param name="localeKey">ロケールキー（"ja_JP", "en_US" など）</param>
    public static void SetLocale(string localeKey)
    {
        if (Current is App app)
            app.ApplyLocale(localeKey);
    }

    /// <summary>現在アクティブなロケールキー。</summary>
    private string? _activeLocaleKey;

    /// <summary>
    /// 選択ロケールのみ <c>Resources.MergedDictionaries</c> に挿入する。
    /// 辞書自体は App.axaml の ResourceInclude で登録し、Native AOT / compiled XAML でも
    /// ビルド成果物に含まれるようにする。
    /// </summary>
    /// <param name="localeKey">ロケールキー（"ja_JP", "en_US" など）</param>
    private void ApplyLocale(string localeKey)
    {
        if (string.IsNullOrEmpty(localeKey)) return;
        if (string.Equals(_activeLocaleKey, localeKey, StringComparison.OrdinalIgnoreCase)) return;

        if (Resources[localeKey] is not IResourceProvider targetLocale)
        {
            Util.Logger.Log($"未登録のロケールが指定されました: {localeKey}", Util.LogLevel.Warning);
            return;
        }

        if (_activeLocale != null)
            Resources.MergedDictionaries.Remove(_activeLocale);

        Resources.MergedDictionaries.Add(targetLocale);
        _activeLocale = targetLocale;
        _activeLocaleKey = localeKey;

        // VelopackUpdateDialog 等の動的 binding 経路に locale 変更を通知する。
        // 既に開いているダイアログが存在する場合に getter を再評価させて即時翻訳反映する目的。
        // 新規ダイアログは次回オープン時に getter が動的解決するので必須ではないが、UX 統一のため呼ぶ。
        Models.LhamielUpdateStrings.Instance.NotifyLocaleChanged();
    }

    /// <summary>
    /// キーからフォーマット文字列を取得する共通ヘルパ（リテラル \n 展開込み）。
    /// </summary>
    private static string GetLocalizedFormat(string key)
    {
        var fullKey = string.Concat("Text.", key);
        string? fmt = null;

        // アクティブロケールから直接検索（MergedDictionaries経由のFindResourceより確実）
        if (Current is App app && app._activeLocale != null)
        {
            app._activeLocale.TryGetResource(fullKey, null, out var value);
            fmt = value as string;
        }

        // フォールバック: Application全体のリソースから検索
        if (string.IsNullOrWhiteSpace(fmt) && Current?.TryFindResource(fullKey, out var fallback) == true)
            fmt = fallback as string;

        if (string.IsNullOrWhiteSpace(fmt))
            return fullKey;

        if (fmt.Contains("\\n", StringComparison.Ordinal))
            fmt = fmt.Replace("\\n", "\n");

        return fmt;
    }

    /// <summary>
    /// 引数なしのローカライズ済みテキスト取得（0 アロケーションの hot path 向け）
    /// </summary>
    public static string Text(string key) => GetLocalizedFormat(key);

    /// <summary>
    /// 引数 1 つのローカライズ済みテキスト取得（params アロケーションを避ける）
    /// </summary>
    public static string Text(string key, object? arg0)
    {
        var fmt = GetLocalizedFormat(key);
        return string.Format(fmt, arg0);
    }

    /// <summary>
    /// 引数 2 つのローカライズ済みテキスト取得（params アロケーションを避ける）
    /// </summary>
    public static string Text(string key, object? arg0, object? arg1)
    {
        var fmt = GetLocalizedFormat(key);
        return string.Format(fmt, arg0, arg1);
    }

    /// <summary>
    /// リソースからローカライズ済みテキストを取得する（可変引数版。3 引数以上や配列経由の呼び出し向け）
    /// </summary>
    /// <param name="key">リソースキー（"Text." プレフィックスなし）</param>
    /// <param name="args">フォーマット引数</param>
    /// <returns>ローカライズ済み文字列</returns>
    public static string Text(string key, params object[] args)
    {
        var fmt = GetLocalizedFormat(key);
        if (args.Length == 0)
            return fmt;

        return string.Format(fmt, args);
    }

    /// <summary>
    /// システムのカルチャからデフォルトロケールを検出する
    /// </summary>
    public static string DetectDefaultLocale() => DetectDefaultLocale(CultureInfo.CurrentUICulture);

    internal static string DetectDefaultLocale(CultureInfo culture)
    {
        var name = culture.Name.Replace('-', '_');

        // 完全一致
        if (SupportedLocales.Contains(name))
            return name;

        // 中国語は言語部分だけで決めると配列順の先頭（zh_CN）になるため、字体（Hant / Hans）か地域で簡体・繁体を分ける
        var lang = culture.TwoLetterISOLanguageName;
        if (string.Equals(lang, "zh", StringComparison.OrdinalIgnoreCase))
        {
            var parts = culture.Name.Split('-');
            if (parts.Contains("Hant", StringComparer.OrdinalIgnoreCase)) return "zh_TW";
            if (parts.Contains("Hans", StringComparer.OrdinalIgnoreCase)) return "zh_CN";
            return parts.Any(p => p.Equals("TW", StringComparison.OrdinalIgnoreCase)
                    || p.Equals("HK", StringComparison.OrdinalIgnoreCase)
                    || p.Equals("MO", StringComparison.OrdinalIgnoreCase))
                ? "zh_TW"
                : "zh_CN";
        }

        // 言語部分のみで一致（例: "ja" → "ja_JP"）
        var match = SupportedLocales.FirstOrDefault(l => l.StartsWith(lang + "_", StringComparison.OrdinalIgnoreCase));
        return match ?? "en_US";
    }
}

