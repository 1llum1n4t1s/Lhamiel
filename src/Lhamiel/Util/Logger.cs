using SuperLightLogger;

namespace Lhamiel.Util;

/// <summary>
/// ログレベルを表す列挙型
/// </summary>
public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

/// <summary>
/// ログ初期化設定
/// </summary>
public sealed class LoggerConfig
{
    /// <summary>ログ出力ディレクトリ</summary>
    public required string LogDirectory { get; init; }

    /// <summary>ログファイル名のプレフィックス（例: "MyApp"）</summary>
    public required string FilePrefix { get; init; }

    /// <summary>ローリングサイズ上限（MB）</summary>
    public int MaxSizeMB { get; init; } = 10;

    /// <summary>アーカイブファイルの最大保持数</summary>
    public int MaxArchiveFiles { get; init; } = 10;

    /// <summary>ログファイルの保持日数（0以下の場合は削除しない）</summary>
    public int RetentionDays { get; init; } = 7;
}

/// <summary>
/// SuperLightLoggerを使用した汎用ログ出力クラス
/// </summary>
public static class Logger
{
    private static volatile ILog? _logger;
    private static bool _isConfigured;

    /// <summary>
    /// <see cref="Dispose"/> 済みで、再 <see cref="Initialize"/> されていない状態なら <c>true</c>。
    /// 終了後に遅れて走った処理（アプリ終了時に進行中だった更新チェック等）のログを黙って捨てるために使う。
    /// 未初期化（起動直後の失敗など）とは区別し、未初期化時だけ緊急ログへフォールバックさせる。
    /// </summary>
    private static volatile bool _isShutDown;
    private static readonly Lock _initLock = new();
    private static string _appName = "App";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _redactionTokens = new();

    /// <summary>
    /// 最小ログレベル（これ以上のレベルのログのみ出力）。
    /// RTK レビュー #F-002 対応: Release ビルドでも Info 以上を出力して、
    /// ユーザー環境で「ExtractArchiveAsync 開始」「圧縮完了」等のフロー追跡ログが
    /// 完全に消失する事態を防ぐ。Warning にしたい場合は設定 UI で切替を検討。
    /// </summary>
    private static readonly LogLevel MinLogLevel =
#if DEBUG
        LogLevel.Debug;
#else
        LogLevel.Info;
#endif

    /// <summary>
    /// ユーザー名マスク用の事前コンパイル済みパターン。プロセス起動後の初回参照で 1 回だけ構築する。
    /// <para>
    /// <see cref="Environment.UserName"/> は使わない: 内部で GetUserNameExW (secur32 → LSA への
    /// RPC) を呼び、RDP セッションやドメイン環境で LSA が応答しないと**無期限ブロック**する
    /// (実機で再現・dump で確認済み: ログ 1 行ごとに呼んでいた旧実装では全ログ呼び出しスレッドが
    /// ここに吸い込まれてプロセス全体が凍結し、テストの断続的ハングの原因だった)。
    /// 代わりに環境変数 USERNAME (プロセス環境ブロックの読み取りのみ、ブロック不能) と
    /// プロファイルフォルダ名 (SHGetKnownFolderPath ベース、LSA 非経由) の両方を候補にする。
    /// アカウント名とプロファイルフォルダ名が異なるケース (アカウントリネーム等) も
    /// 両方マスクできるため、旧実装より PII カバレッジも広い。
    /// </para>
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex[] _userNameMaskPatterns = BuildUserNameMaskPatterns();

    private static System.Text.RegularExpressions.Regex[] BuildUserNameMaskPatterns()
    {
        var candidates = new List<string?>(2);
        try
        {
            var envUser = Environment.GetEnvironmentVariable("USERNAME");
            candidates.Add(envUser);

            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var profileLeaf = Path.GetFileName(
                profile.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            candidates.Add(profileLeaf);
        }
        catch
        {
        }

        return BuildUserNameMaskPatterns(candidates);
    }

    /// <summary>
    /// ユーザー名の候補からマスク用パターンを組み立てる (テスト用の入口)。
    /// </summary>
    internal static System.Text.RegularExpressions.Regex[] BuildUserNameMaskPatterns(IEnumerable<string?> candidateNames)
    {
        var candidates = new List<string>(2);
        foreach (var name in candidateNames)
        {
            if (!string.IsNullOrEmpty(name) &&
                !candidates.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(name);
            }
        }

        var patterns = new System.Text.RegularExpressions.Regex[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var name = candidates[i];
            patterns[i] = name.Length < MinRedactionTokenLength
                ? BuildPathElementPattern(name, colonEndsElement: name.Length > 1)
                : new System.Text.RegularExpressions.Regex(
                    System.Text.RegularExpressions.Regex.Escape(name),
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }
        return patterns;
    }

    /// <summary>
    /// ユーザー名を含むパスを <c>&lt;USER&gt;</c> プレースホルダにマスクする。
    /// <c>C:\Users\田中太郎\...</c> のような PII 露出を Logger 経由のサポート ZIP で防ぐ。
    /// RTK レビュー #F-014 対応。多言語ユーザー名にも対応するためユーザー名ベースの単純置換。
    /// </summary>
    private static string MaskUserPath(string input) => MaskUserPath(input, _userNameMaskPatterns);

    internal static string MaskUserPath(string input, System.Text.RegularExpressions.Regex[] patterns)
    {
        if (string.IsNullOrEmpty(input)) return input;
        foreach (var pattern in patterns)
        {
            input = pattern.Replace(input, "<USER>");
        }
        return input;
    }

    /// <summary>
    /// ロガーを初期化する
    /// </summary>
    /// <param name="config">ログ設定</param>
    public static void Initialize(LoggerConfig config)
    {
        if (_isConfigured) return;

        lock (_initLock)
        {
            if (_isConfigured) return;

            _appName = config.FilePrefix;

            Directory.CreateDirectory(config.LogDirectory);
            var logFilePrefix = Program.IsExtractionWorker
                ? $"{config.FilePrefix}_extraction_{Environment.ProcessId}"
                : Program.IsCompressionWorker ? $"{config.FilePrefix}_compression_{Environment.ProcessId}" : config.FilePrefix;

            LogManager.Configure(builder =>
            {
                builder.AddSuperLightFile(opt =>
                {
                    opt.FileName = Path.Combine(config.LogDirectory, $"{logFilePrefix}_${{date:format=yyyyMMdd}}.log");
                    opt.Layout = "${longdate} [${level:uppercase=true}] ${message}${onexception:inner=${newline}${exception:format=tostring}}";
                    opt.ArchiveAboveSize = (long)config.MaxSizeMB * 1024 * 1024;
                    opt.ArchiveFileName = Path.Combine(config.LogDirectory, $"{logFilePrefix}_${{date:format=yyyyMMdd}}_{{#}}.log");
                    opt.ArchiveNumbering = ArchiveNumbering.Sequence;
                    opt.MaxArchiveFiles = config.MaxArchiveFiles;
                    opt.Encoding = System.Text.Encoding.UTF8;
                    opt.MinLevelName = "Trace";
                });

                builder.SetMinimumLevel(ToLevelName(MinLogLevel));
            });

            _logger = LogManager.GetLogger(config.FilePrefix);
            _isShutDown = false;
            _isConfigured = true;
        }

        Log("Logger initialized with SuperLightLogger (File Target)", LogLevel.Debug);

        var logDirectory = config.LogDirectory;
        var filePrefix = config.FilePrefix;
        var retentionDays = config.RetentionDays;
        _ = Task.Run(() =>
        {
            try
            {
                CleanupStaleFile(Path.Combine(logDirectory, "0"));

                CleanupOldLogFiles(logDirectory, filePrefix, retentionDays);
            }
            catch
            {
            }
        });
    }

    /// <summary>
    /// 過去のバグで作成された不要ファイルを削除する
    /// </summary>
    /// <param name="filePath">削除対象のファイルパス</param>
    internal static void CleanupStaleFile(string filePath)
    {
        try
        {
            File.Delete(filePath);
            Log($"不要なファイルを削除しました: {Path.GetFileName(filePath)}", LogLevel.Debug);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 保持期間を超えた古いログファイルを削除する
    /// </summary>
    /// <param name="logDirectory">ログディレクトリ</param>
    /// <param name="filePrefix">ログファイル名のプレフィックス</param>
    /// <param name="retentionDays">保持日数（0以下の場合は削除しない）</param>
    internal static void CleanupOldLogFiles(string logDirectory, string filePrefix, int retentionDays)
    {
        if (retentionDays <= 0) return;

        try
        {
            var cutoffDate = DateTime.Now.Date.AddDays(-retentionDays);
            var logFiles = Directory.EnumerateFiles(logDirectory, $"{filePrefix}_*.log");

            foreach (var file in logFiles)
            {
                try
                {
                    if (ShouldDeleteLogFile(Path.GetFileName(file), filePrefix, cutoffDate))
                    {
                        File.Delete(file);
                        Log($"古いログファイルを削除しました: {Path.GetFileName(file)}", LogLevel.Debug);
                    }
                }
                catch (Exception ex)
                {
                    Log($"ログファイルの削除に失敗しました: {Path.GetFileName(file)} - {ex.Message}", LogLevel.Warning);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"ログファイルのクリーンアップ中にエラーが発生しました: {ex.Message}", LogLevel.Warning);
        }
    }

    /// <summary>
    /// 通常ログと番号付きローテートだけを対象に、ファイル名の日付で保持期限を判定する。
    /// worker の PID は日付と区別し、緊急ログや未知の命名形式は削除対象にしない。
    /// </summary>
    internal static bool ShouldDeleteLogFile(string fileName, string filePrefix, DateTime cutoffDate)
    {
        var prefix = filePrefix + "_";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) ||
            !fileName.EndsWith(".log", StringComparison.Ordinal))
            return false;

        var parts = fileName[prefix.Length..^4].Split('_');
        var dateIndex = 0;
        if (parts[0] is "extraction" or "compression")
        {
            if (parts.Length is not (3 or 4) ||
                !int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var processId) || processId <= 0)
                return false;

            dateIndex = 2;
        }
        else if (parts.Length is not (1 or 2))
        {
            return false;
        }

        if (parts.Length == dateIndex + 2 &&
            (parts[^1].Length == 0 || !parts[^1].All(char.IsAsciiDigit)))
            return false;

        return parts[dateIndex].Length == 8 &&
            DateTime.TryParseExact(parts[dateIndex], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var fileDate) && fileDate < cutoffDate;
    }

    /// <summary>
    /// ログを出力する
    /// </summary>
    /// <param name="message">ログメッセージ</param>
    /// <param name="level">ログレベル（デフォルト: Info）</param>
    public static void Log(string message, LogLevel level = LogLevel.Info)
    {
        if (level < MinLogLevel)
            return;

        WriteToLogger(ApplyRedaction(message), level);
    }

    /// <summary>
    /// 一時的にログ出力からマスクすべき文字列を登録する。返り値の <see cref="IDisposable.Dispose"/> で登録解除される
    /// （<c>using</c> スコープで利用する）。
    /// </summary>
    /// <param name="token">マスク対象文字列（通常はパスワード平文）。4 文字未満・null・空文字列は no-op。</param>
    /// <returns>Dispose で登録解除される <see cref="IDisposable"/>。</returns>
    /// <remarks>
    /// <para>
    /// defense-in-depth: Lhamiel コード自体はパスワードを直接ログに流さない設計だが、ライブラリ例外メッセージや
    /// 将来の改修ミスで混入した場合の保険。性能影響は登録 token が無いとき <c>ConcurrentDictionary&lt;TKey,TValue&gt;.IsEmpty</c>
    /// による即座 return で最小化される。
    /// </para>
    /// <para>
    /// 4 文字以上の token のみ登録する (CLAUDE.md 契約 / CodeRabbit #3382682610)。
    /// 1〜3 文字を登録すると、その文字を含む通常ログやスタックトレース全体が `***` に潰れ、
    /// 障害時の診断性が大きく落ちる。3 文字以下のパスワードは暗号学的にほぼ無価値で
    /// redaction の defense-in-depth 効果も乏しいため、ログ可読性を優先して no-op にする
    /// (「短いパスワードだけ redaction されない」損失より「全ログが *** で潰れる」被害の方が遥かに大きい)。
    /// なお過去の codex #3381905948 で一旦この下限を撤去したが、ログ破壊の副作用が大きく
    /// CLAUDE.md の明文契約とも矛盾するため復元した。
    /// </para>
    /// </remarks>
    public static IDisposable RegisterRedactionToken(string? token)
    {
        if (!CanRedactToken(token))
            return NoopDisposable.Instance;
        _redactionTokens.AddOrUpdate(token!, 1, (_, current) => current + 1);
        return new RedactionScope(token!);
    }

    /// <summary>
    /// redaction の最小トークン長。これ未満の token は over-masking でログ全体を
    /// 破壊するため <see cref="RegisterRedactionToken"/> が no-op になる (上記 remarks 参照)。
    /// </summary>
    internal const int MinRedactionTokenLength = 4;

    /// <summary>
    /// token が <see cref="RegisterRedactionToken"/> でマスク可能な長さかどうかを返す。
    /// false の場合、呼び出し側はその token を含みうるライブラリ例外メッセージ等を
    /// 生ログしないこと (型名 + HResult 等の安全な要約に置き換える契約、codex P2 #3386732834)。
    /// </summary>
    internal static bool CanRedactToken(string? token) =>
        !string.IsNullOrEmpty(token) && token.Length >= MinRedactionTokenLength;

    /// <summary>
    /// 利用者向け表示用のユーザー名パターン。パス要素として完全一致した場合だけ伏せるため、
    /// ログ用の部分一致と違い 4 文字未満の名前も対象にする。Environment.UserName は使わない
    /// (<see cref="_userNameMaskPatterns"/> の remarks 参照)。
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex[] _displayMaskPatterns =
        BuildDisplayMaskPatterns(GetDisplayMaskNames());

    private static List<string> GetDisplayMaskNames()
    {
        var names = new List<string>(2);
        try
        {
            var envUser = Environment.GetEnvironmentVariable("USERNAME");
            if (!string.IsNullOrEmpty(envUser)) names.Add(envUser);

            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var leaf = Path.GetFileName(
                profile.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(leaf) && !names.Contains(leaf, StringComparer.OrdinalIgnoreCase))
                names.Add(leaf);
        }
        catch
        {
        }
        return names;
    }

    private static System.Text.RegularExpressions.Regex[] BuildDisplayMaskPatterns(IEnumerable<string> names)
    {
        var patterns = new List<System.Text.RegularExpressions.Regex>();
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name)) continue;
            patterns.Add(BuildPathElementPattern(name, colonEndsElement: true));
        }
        return [.. patterns];
    }

    private static System.Text.RegularExpressions.Regex BuildPathElementPattern(string name, bool colonEndsElement) =>
        new(
            "(?<=[\\\\/])" + System.Text.RegularExpressions.Regex.Escape(name) +
            "(?=[\\\\/'\"」』”’,;" + (colonEndsElement ? ":" : "") + ")\\]}>、。\\s]|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// 利用者向けエラー表示用のマスク。登録済み秘密値 (<c>***</c>) を伏せた後、
    /// ユーザー名とパス要素として完全一致した箇所だけを <c>&lt;USER&gt;</c> にする。
    /// </summary>
    internal static string MaskForDisplay(string message)
    {
        if (string.IsNullOrEmpty(message)) return message;
        return ReplaceUserNameElements(ApplyRedaction(message), _displayMaskPatterns);
    }

    /// <summary>候補名を指定してパス要素の完全一致だけを <c>&lt;USER&gt;</c> にする (テスト用の入口)。</summary>
    internal static string MaskUserNameElements(string input, IEnumerable<string> names) =>
        string.IsNullOrEmpty(input) ? input : ReplaceUserNameElements(input, BuildDisplayMaskPatterns(names));

    private static string ReplaceUserNameElements(
        string input, System.Text.RegularExpressions.Regex[] patterns)
    {
        foreach (var pattern in patterns)
            input = pattern.Replace(input, "<USER>");
        return input;
    }

    /// <summary>
    /// 内部 redaction ロジック。テストから直接呼べるよう internal で公開する。
    /// 通常ロガー経路 (<see cref="Log"/> / <see cref="LogException"/>) はここを通る。
    /// </summary>
    internal static string ApplyRedaction(string message)
    {
        if (_redactionTokens.IsEmpty || string.IsNullOrEmpty(message)) return message;

        var tokens = new List<string>();
        foreach (var t in _redactionTokens.Keys)
        {
            if (!string.IsNullOrEmpty(t)) tokens.Add(t);
        }
        if (tokens.Count == 0) return message;

        var maskBits = new bool[message.Length];
        var anyHit = false;
        foreach (var t in tokens)
        {
            var idx = 0;
            while (idx <= message.Length - t.Length)
            {
                var hit = message.IndexOf(t, idx, StringComparison.Ordinal);
                if (hit < 0) break;
                anyHit = true;
                for (var i = hit; i < hit + t.Length; i++) maskBits[i] = true;
                idx = hit + 1;
            }
        }
        if (!anyHit) return message;

        var sb = new System.Text.StringBuilder(message.Length);
        var pos = 0;
        while (pos < message.Length)
        {
            if (maskBits[pos])
            {
                sb.Append("***");
                while (pos < message.Length && maskBits[pos]) pos++;
            }
            else
            {
                sb.Append(message[pos]);
                pos++;
            }
        }
        return sb.ToString();
    }

    private sealed class RedactionScope(string token) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
            while (true)
            {
                if (!_redactionTokens.TryGetValue(token, out var current)) return;
                var next = current - 1;
                if (next <= 0)
                {
                    if (_redactionTokens.TryRemove(
                            new KeyValuePair<string, int>(token, current))) return;
                }
                else
                {
                    if (_redactionTokens.TryUpdate(token, next, current)) return;
                }
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>
    /// 例外情報を含むログを出力する（常にErrorレベル）
    /// </summary>
    /// <param name="message">ログメッセージ</param>
    /// <param name="exception">例外オブジェクト</param>
    public static void LogException(string message, Exception exception)
    {
        var logger = _logger;
        if (logger != null)
        {
            var text = BuildExceptionLogText(message, exception, _userNameMaskPatterns);
            try
            {
                logger.Error(text);
            }
            catch (ObjectDisposedException)
            {
            }
            return;
        }

        if (_isShutDown)
            return;

        WriteEmergencyLog(message, exception);
    }

    /// <summary>
    /// 例外付きログの 1 エントリ分の本文を組み立てる。平文 redaction → ユーザーパス mask の順で、
    /// メッセージと <c>exception.ToString()</c> の両方へ適用する。<paramref name="exception"/> が null ならメッセージだけを返す。
    /// </summary>
    internal static string BuildExceptionLogText(
        string message, Exception? exception, System.Text.RegularExpressions.Regex[] userNamePatterns)
    {
        var maskedMessage = MaskUserPath(ApplyRedaction(message), userNamePatterns);
        var maskedException = exception is not null
            ? MaskUserPath(ApplyRedaction(exception.ToString()), userNamePatterns)
            : string.Empty;
        return string.IsNullOrEmpty(maskedException)
            ? maskedMessage
            : $"{maskedMessage}{Environment.NewLine}{maskedException}";
    }

    /// <summary>緊急ログ 1 行分（末尾の改行を含む）を組み立てる。<paramref name="exception"/> は null 不可。</summary>
    internal static string FormatEmergencyLogLine(
        string message, Exception exception, DateTime now, System.Text.RegularExpressions.Regex[] userNamePatterns)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return $"{now:yyyy-MM-dd HH:mm:ss.fff} [ERROR] {BuildExceptionLogText(message, exception, userNamePatterns)}{Environment.NewLine}";
    }

    /// <summary>
    /// _logger 未初期化時の緊急ログ書き込み（外部から呼ぶ用に internal で公開）。
    /// <see cref="Settings.Load"/> の 3 段フォールバックが全失敗したケース等、
    /// Logger.Log すら使えない経路でも最低限の診断情報を残すために使う。
    /// %LocalAppData%\Lhamiel\Lhamiel_emergency.log に追記する。RTK レビュー #F-012 対応。
    /// </summary>
    internal static void WriteEmergencyLog(string message, Exception exception)
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                _appName);
            Directory.CreateDirectory(logDir);
            var path = Path.Combine(logDir, $"{_appName}_emergency.log");
            File.AppendAllText(path, FormatEmergencyLogLine(message, exception, DateTime.Now, _userNameMaskPatterns));
        }
        catch
        {
        }
    }

    /// <summary>
    /// アプリケーション起動時のログを出力する（Debugレベル）
    /// </summary>
    /// <param name="args">コマンドライン引数</param>
    public static void LogStartup(string[] args)
    {
        if (LogLevel.Debug < MinLogLevel) return;

        Log(
            $"""
            === {_appName} 起動ログ ===
            起動時刻: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}
            実行ファイルパス: {Environment.ProcessPath}
            コマンドライン引数の数: {args.Length}
            コマンドライン引数:
            {string.Join(Environment.NewLine, args.Select((a, i) => $"  [{i}]: {a}"))}
            """,
            LogLevel.Debug);
    }

    /// <summary>
    /// ロガーを明示的に終了する（バッファのフラッシュなど）
    /// </summary>
    /// <remarks>
    /// Dispose 後に遅れて <see cref="Log"/> / <see cref="LogException"/> が呼ばれても安全なように、
    /// Shutdown より先に <c>_logger</c> を外す。以降の呼び出しは no-op になり、Shutdown 済みのロガーへ
    /// 書き込んで ObjectDisposedException 等の二次例外を起こさない（アプリ終了時に進行中だった
    /// 更新チェックが後からログを書く経路を想定。終了処理側は UI スレッドで完了を待たない）。
    /// </remarks>
    public static void Dispose()
    {
        lock (_initLock)
        {
            _isShutDown = true;
            _logger = null;
            LogManager.Shutdown();
            _isConfigured = false;
        }
    }

    /// <summary>
    /// SuperLightLogger の ILog にレベル別メソッドでメッセージを書き出す。
    /// ユーザー名マスクを自動で適用する。
    /// </summary>
    private static void WriteToLogger(string message, LogLevel level)
    {
        var logger = _logger;
        if (logger == null) return;

        var augmented = MaskUserPath(message);

        try
        {
            switch (level)
            {
                case LogLevel.Debug:
                    logger.Debug(augmented);
                    break;
                case LogLevel.Info:
                    logger.Info(augmented);
                    break;
                case LogLevel.Warning:
                    logger.Warn(augmented);
                    break;
                case LogLevel.Error:
                    logger.Error(augmented);
                    break;
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// 独自LogLevelをSuperLightLoggerが受け付けるレベル名に変換
    /// </summary>
    private static string ToLevelName(LogLevel level) => level switch
    {
        LogLevel.Debug => "Debug",
        LogLevel.Info => "Info",
        LogLevel.Warning => "Warn",
        LogLevel.Error => "Error",
        _ => "Info"
    };
}
