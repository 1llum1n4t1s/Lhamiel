using Cube.FileSystem.SevenZip;
using System.IO.Enumeration;
using System.Security;
using CompressionMethod = Cube.FileSystem.SevenZip.CompressionMethod;
using LzhArchiveProgress = Kagayoi.UnLhaRe.ArchiveProgress;
using LzhArchiveProgressPhase = Kagayoi.UnLhaRe.ArchiveProgressPhase;
using LzhArchiveCreateEntryStatus = Kagayoi.UnLhaRe.ArchiveCreateEntryStatus;
using LzhArchiveSourceEntry = Kagayoi.UnLhaRe.ArchiveSourceEntry;
using LzhCompressionMethod = Kagayoi.UnLhaRe.CompressionMethod;

namespace Lhamiel.Util;

/// <summary>
/// アーカイブ圧縮機能
/// </summary>
public static class ArchiveCompressor
{
    /// <summary>
    /// ライブラリが書き込み可能な全形式（Settings.SupportedCompressionFormats はUI選択肢のサブセット）
    /// </summary>
    internal static readonly HashSet<string> WritableFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "7z", "tar", "gz", "bz2", "xz", "lzh", "lha"
    };

    /// <summary>
    /// ファイルシステム上の絶対パス（fullPath）比較に使う OS 依存コンパラ。
    /// Windows は NTFS 既定で case-insensitive、Linux/macOS は case-sensitive なので、
    /// OrdinalIgnoreCase 固定にすると case-sensitive FS 上で `A.txt` と `a.txt` が
    /// 同一視されて別ファイルを取りこぼす/誤マージする問題が起きる。
    /// </summary>
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// <see cref="PathPairComparer"/> のステートレスな共有インスタンス。
    /// <see cref="DeduplicateByIdentity"/> のようなホットパスで毎回 new すると
    /// 無駄なアロケーションになるため、<see cref="PathComparer"/> と同じく静的にキャッシュする。
    /// </summary>
    private static readonly PathPairComparer DefaultPathPairComparer = new(PathComparer);

    /// <summary>
    /// スキャン・準備フェーズの経過テキスト (マーキー表示) を更新する最小間隔（ミリ秒）。
    /// パーセンテージと違い単調増加判定が使えないため、時間スロットルのみで UI 負荷を抑える。
    /// </summary>
    internal const int ProgressTextIntervalMs = 200;

    /// <summary>
    /// 圧縮ファイル名を取得する
    /// </summary>
    /// <param name="sourcePath">圧縮対象のパス</param>
    /// <param name="extension">圧縮形式の拡張子</param>
    /// <param name="outputDirectory">出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <returns>圧縮ファイルのパス</returns>
    public static string GetCompressedFileName(string sourcePath, string extension, string outputDirectory = "", bool outputToSameDirectory = false)
    {
        var directory = outputToSameDirectory
            ? GetSourceDirectory(sourcePath)
            : outputDirectory;

        var trimmedPath = Path.TrimEndingDirectorySeparator(sourcePath);
        var name = Path.GetFileName(trimmedPath) is { Length: > 0 } leaf ? leaf : GetRootName(sourcePath);
        var fileName = Directory.Exists(sourcePath) ? name : (Path.GetFileNameWithoutExtension(trimmedPath) is { Length: > 0 } stem ? stem : name);

        var lowerExtension = extension.ToLowerInvariant();

        return Path.Combine(directory, $"{fileName}.{lowerExtension}");
    }

    /// <summary>「元と同じ場所」の出力先。ドライブや共有フォルダーの直下そのものなら、その中を返す。</summary>
    internal static string GetSourceDirectory(string sourcePath)
        => Path.GetDirectoryName(sourcePath) is { Length: > 0 } directory ? directory : Path.GetPathRoot(sourcePath) ?? "";

    /// <summary>ルートを表す名前（<c>D:\</c> は <c>D</c>、<c>\\server\share</c> は <c>share</c>）。</summary>
    private static string GetRootName(string sourcePath)
        => (Path.GetPathRoot(sourcePath) ?? "").Split(['\\', '/', ':'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";

    /// <summary>
    /// アーカイブ内の相対パス。<paramref name="parentDir"/> が null（ルートをフォルダーごと格納する）なら、
    /// ルートを表す名前のフォルダーに入れる。
    /// </summary>
    internal static string GetEntryRelativePath(string? parentDir, string sourcePath, string path)
    {
        if (parentDir is not null)
            return Path.GetRelativePath(parentDir, path);
        var relative = Path.GetRelativePath(sourcePath, path);
        return relative == "." ? GetRootName(sourcePath) : Path.Combine(GetRootName(sourcePath), relative);
    }

    /// <summary>
    /// 設定文字列の圧縮形式を Format enum に直接変換する
    /// </summary>
    /// <param name="format">圧縮形式の文字列（"ZIP", "7z", "TAR" など）</param>
    /// <returns>対応する Format enum 値</returns>
    public static Format ParseFormat(string format) => format.ToUpperInvariant() switch
    {
        "ZIP" => Format.Zip,
        "7Z" => Format.SevenZip,
        "TAR" => Format.Tar,
        "LZH" or "LHA" => Format.Lzh,
        "GZ" => Format.GZip,
        "BZ2" => Format.BZip2,
        "XZ" => Format.XZ,
        _ => Format.Zip
    };

    /// <summary>
    /// ファイルを圧縮する
    /// </summary>
    /// <param name="sourcePaths">圧縮するファイル・フォルダのパス</param>
    /// <param name="outputPath">出力アーカイブのパス</param>
    /// <param name="format">圧縮形式</param>
    /// <param name="progress">進捗レポータ。<see cref="ArchiveExtractor.ExtractArchiveAsync"/> と同じ <see cref="IProgress{T}"/> 契約に統一。</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="resolvedFiles">衝突解決済みのファイルリスト（指定時はsourcePathsのスキャンをスキップ）</param>
    /// <param name="settingsOverride">使用する設定のスナップショット（並列処理時の race を避けるため呼び出し側で明示）</param>
    /// <param name="password">圧縮パスワード（null または空文字列でパスワード保護なし）。
    /// ZIP は AES-256 (WinZip AE-2) を強制、7z は AES-256 をライブラリ既定で使用。
    /// LZH/TAR/GZ/BZ2/XZ では非 null を渡すと <see cref="InvalidOperationException"/> を投げる。</param>
    /// <param name="encryptFileNames">7z 形式でアーカイブ内ファイル名（ヘッダ）も暗号化するか（<c>-mhe=on</c> 相当）。
    /// ZIP では仕様上ヘッダ暗号化が存在しないので無視される。<paramref name="password"/> が null/空のときは無視される。</param>
    /// <returns>アクセス不能または消失でスキップしたファイル数。SevenZip 経路は <c>AccessException</c> と追加時の不在、
    /// LZH 経路は UnLhaRe の項目別作成結果から集計する。パスワード保護圧縮で
    /// 「アーカイブに含まれず平文のまま残ったファイルがある」ことを呼び出し側が UI 警告
    /// できるようにする (codex P2 #3386876544)。</returns>
    public static async Task<int> CompressFilesAsync(IEnumerable<string> sourcePaths, string outputPath, Format format, IProgress<ProgressInfo>? progress = null, CancellationToken cancellationToken = default, List<(string fullPath, string relativePath)>? resolvedFiles = null, Settings? settingsOverride = null, string? password = null, bool encryptFileNames = true)
    {
        if (format == Format.Lzh && (File.Exists(outputPath) || Directory.Exists(outputPath)))
            throw new Kagayoi.UnLhaRe.ArchiveNativeException(1, Kagayoi.UnLhaRe.ArchiveErrorKind.Exists,
                $"destination already exists: {outputPath}");
        var plan = CompressionOutputRegistry.Plan.Create(outputPath);
        using var outputRegistration = CompressionOutputRegistry.Register([plan], cancellationToken);
        try
        {
            plan.Prepare();
            var skipped = await CompressFilesCoreAsync(sourcePaths, plan.TemporaryPath, format, progress,
                cancellationToken, resolvedFiles, settingsOverride, password, encryptFileNames);
            cancellationToken.ThrowIfCancellationRequested();
            try { File.Move(plan.TemporaryPath, plan.FinalPath, overwrite: format != Format.Lzh); }
            catch (IOException ex) when (format == Format.Lzh &&
                ((ex.HResult & 0xffff) is 80 or 183 || File.Exists(plan.FinalPath) || Directory.Exists(plan.FinalPath)))
            {
                throw new Kagayoi.UnLhaRe.ArchiveNativeException(1, Kagayoi.UnLhaRe.ArchiveErrorKind.Exists,
                    $"destination already exists: {plan.FinalPath}");
            }
            return skipped;
        }
        finally { plan.Cleanup(); }
    }

    internal static async Task<int> CompressFilesCoreAsync(IEnumerable<string> sourcePaths, string outputPath, Format format, IProgress<ProgressInfo>? progress = null, CancellationToken cancellationToken = default, List<(string fullPath, string relativePath)>? resolvedFiles = null, Settings? settingsOverride = null, string? password = null, bool encryptFileNames = true)
    {
        var sourceList = sourcePaths.ToList();
        if (sourceList.Count == 0)
        {
            throw new ArgumentException(App.Text("Error.NoFilesToCompress"));
        }

        if (format == Format.Lzh && !string.IsNullOrEmpty(password))
            throw new InvalidOperationException(App.Text("Error.PasswordNotSupportedByFormat", "LZH"));

        using var passwordRedactionScope = Logger.RegisterRedactionToken(password);

        var outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var settings = settingsOverride ?? SettingsManager.Instance.CreateSnapshot();
        string[] lhaignoreLines = [];
        var ignoreMatcher = GitignoreMatcher.Empty;
        var scanFailures = new ScanFailureCounter();
        if (resolvedFiles is null)
        {
            lhaignoreLines = LhaignoreFile.ReadLines();
            ignoreMatcher = GitignoreMatcher.Compile(lhaignoreLines);
        }

        var outputCreated = false;
        var inaccessibleSkipped = 0;
        string? emptyDirMarker = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (resolvedFiles is null)
                progress?.Report(new ProgressInfo(App.Text("Progress.ScanningFiles", 0)));
            var filesToCompress = resolvedFiles ?? await ScanSourceFiles(
                sourceList,
                ignoreMatcher,
                cancellationToken,
                settings.DirectoryStructureMode,
                settings.NormalizeUnicodeFileNames,
                settings.IncludeHiddenAndSystemEntries,
                respectNestedGitignore: settings.RespectNestedGitignore,
                globalIgnoreLines: lhaignoreLines,
                sourceIgnoreFileNames: settings.SourceIgnoreFileNames,
                progress: progress,
                scanFailures: scanFailures);

            Logger.Log($"圧縮対象のファイル総数: {filesToCompress.Count}個");

            if (format == Format.Lzh)
            {
                inaccessibleSkipped = await CompressLzhAsync(
                    filesToCompress,
                    outputPath,
                    ResolveLzhCompressionMethod(settings.LzhCompressionMethod),
                    progress,
                    cancellationToken) + scanFailures.Count;
                Logger.Log(
                    $"LZH圧縮完了: {outputPath}（要求{filesToCompress.Count}件、スキップ{inaccessibleSkipped}件）");
                return inaccessibleSkipped;
            }

            progress?.Report(new ProgressInfo(0, App.Text("Compressor.Processing")));

            Logger.Log("圧縮処理を開始します");

            try
            {
                using var nativeGate = await NativeArchiveGate.EnterAsync(cancellationToken);

                await Task.Run(() =>
                {
                    using var writer = CreateArchiveWriter(format, settings, password, encryptFileNames);

                    var addedCount = 0;
                    inaccessibleSkipped = scanFailures.Count;
                    var processedCount = 0;
                    var lastPrepareReportTick = 0L;
                    foreach (var (fullPath, relativePath) in filesToCompress)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        processedCount++;
                        var nowTick = Environment.TickCount64;
                        if (nowTick - lastPrepareReportTick >= ProgressTextIntervalMs)
                        {
                            lastPrepareReportTick = nowTick;
                            progress?.Report(new ProgressInfo(
                                App.Text("Progress.PreparingCompression", processedCount, filesToCompress.Count)));
                        }
                        if (relativePath.EndsWith('/'))
                        {
                            emptyDirMarker ??= CreateEmptyDirectoryMarker(outputPath);
                            TryCopyDirectoryTimestamps(fullPath, emptyDirMarker);
                            writer.Add(emptyDirMarker, relativePath);
                            addedCount++;
                            continue;
                        }
                        if (!File.Exists(fullPath))
                        {
                            inaccessibleSkipped++;
                            Logger.Log($"ファイルが見つかりません（スキップ）: {fullPath}");
                            continue;
                        }
                        try
                        {
                            writer.Add(fullPath, relativePath);
                            addedCount++;
                        }
                        catch (AccessException ex)
                        {
                            inaccessibleSkipped++;
                            Logger.Log(
                                $"ファイルにアクセスできません（スキップ）: {fullPath} - {ex.Message}",
                                LogLevel.Warning);
                        }
                    }
                    if (inaccessibleSkipped > 0)
                    {
                        Logger.Log(
                            $"アクセス不能でスキップしたファイル: {inaccessibleSkipped}個（ログを確認してください）",
                            LogLevel.Warning);
                    }

                    if (addedCount == 0)
                    {
                        throw new InvalidOperationException(App.Text("Error.AllSourcesInaccessible"));
                    }

                    var throttler = new ProgressThrottler();

                    var dataStarted = false;
                    var zeroReported = false;
                    var finalizing = false;
                    using var reportProgress = new CancellableProgress<Report>(report =>
                    {
                        if (finalizing) return;
                        if (!dataStarted && report.State == ProgressState.Prepare && report.TotalCount > 0)
                        {
                            var nowTick = Environment.TickCount64;
                            if (nowTick - lastPrepareReportTick >= ProgressTextIntervalMs)
                            {
                                lastPrepareReportTick = nowTick;
                                progress?.Report(new ProgressInfo(
                                    App.Text("Progress.PreparingCompression", report.Count, report.TotalCount)));
                            }
                            return;
                        }
                        var percentage = (int)(report.GetRatio() * 100);
                        if (percentage >= 100)
                        {
                            finalizing = true;
                            progress?.Report(new ProgressInfo(App.Text("Progress.Finalizing")));
                            return;
                        }
                        dataStarted = true;
                        if (percentage == 0)
                        {
                            if (zeroReported) return;
                            zeroReported = true;
                        }
                        if (throttler.ShouldReport(percentage))
                            progress?.Report(new ProgressInfo(percentage, ""));
                    }, cancellationToken);

                    outputCreated = true;

                    writer.Save(outputPath, reportProgress);

                    cancellationToken.ThrowIfCancellationRequested();

                    if (!finalizing)
                    {
                        finalizing = true;
                        progress?.Report(new ProgressInfo(App.Text("Progress.Finalizing")));
                    }

                    NativeInteropHelper.KeepAliveCallbacks(writer, reportProgress, progress);
                }, cancellationToken);

                progress?.Report(new ProgressInfo(100, ""));
            }
            catch (Exception ex)
            {
                Logger.Log($"圧縮処理実行中にエラーが発生しました: {ex.Message}");
                throw;
            }

            Logger.Log($"圧縮完了: {outputPath}（{filesToCompress.Count}個のファイル）");
            return inaccessibleSkipped;
        }
        catch (OperationCanceledException oce) when (!cancellationToken.IsCancellationRequested && oce.InnerException is not null)
        {
            Logger.Log($"非キャンセル要因の中断を検出、内部例外へ昇格: {oce.InnerException.Message}");
            TryDeletePartialOutput(outputPath, outputCreated, "圧縮エラー");
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(oce.InnerException);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDeletePartialOutput(outputPath, outputCreated, "キャンセル");
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"圧縮でエラーが発生しました: {ex.Message}");
            TryDeletePartialOutput(outputPath, outputCreated, "圧縮エラー");
            throw;
        }
        finally
        {
            if (emptyDirMarker is not null)
                FileOperations.CleanupTemporaryPath(emptyDirMarker, m => Logger.Log(m, LogLevel.Warning));
        }
    }

    /// <summary>UnLhaRe を使って LZH アーカイブを作成する。</summary>
    private static async Task<int> CompressLzhAsync(
        IReadOnlyList<(string fullPath, string relativePath)> filesToCompress,
        string outputPath,
        LzhCompressionMethod compressionMethod,
        IProgress<ProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        ValidateLzhSourceEntrySizes(filesToCompress, cancellationToken);

        var entries = new List<LzhArchiveSourceEntry>(filesToCompress.Count);
        foreach (var (fullPath, relativePath) in filesToCompress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archiveName = relativePath.Replace('\\', '/');
            entries.Add(new LzhArchiveSourceEntry(fullPath, archiveName));
        }

        if (entries.Count == 0)
            throw new InvalidOperationException(App.Text("Error.AllSourcesInaccessible"));

        var throttler = new LzhProgressThrottler();
        IProgress<LzhArchiveProgress>? nativeProgress = progress is null
            ? null
            : new InlineProgress<LzhArchiveProgress>(value =>
                ReportLzhCompressionProgress(value, progress, throttler));

        progress?.Report(new ProgressInfo(App.Text("Progress.PreparingFiles")));
        var report = await Task.Run(
            () => LzhArchiveBackendProvider.Current.Create(
                outputPath,
                entries,
                compressionMethod,
                nativeProgress,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        progress?.Report(new ProgressInfo(100, ""));
        var skippedEntries = report.Entries
            .Where(static entry => entry.Status == LzhArchiveCreateEntryStatus.Skipped)
            .ToArray();
        foreach (var skipped in skippedEntries)
        {
            var detail = string.IsNullOrWhiteSpace(skipped.Error)
                ? skipped.Name
                : $"{skipped.Name}: {skipped.Error}";
            Logger.Log($"アクセスできない圧縮元をスキップ: {detail}", LogLevel.Warning);
        }
        return skippedEntries.Length;
    }

    /// <summary>Settings の文字列値を UnLhaRe の圧縮方式へ変換する。</summary>
    internal static LzhCompressionMethod ResolveLzhCompressionMethod(string? method) =>
        Settings.NormalizeLzhCompressionMethod(method) switch
        {
            "LH0" => LzhCompressionMethod.Stored,
            "LH5" => LzhCompressionMethod.Lh5,
            "LH6" => LzhCompressionMethod.Lh6,
            "LH7" => LzhCompressionMethod.Lh7,
            _ => LzhCompressionMethod.Lh5,
        };

    /// <summary>
    /// 現行 LZH encoder が1項目をメモリ上で処理するため、native作成を開始する前に
    /// 1ファイル上限を明示する。取得不能・消失はUnLhaReの項目別スキップ契約へ委ねる。
    /// native側の再検査はTOCTOU防止のため維持する。
    /// </summary>
    internal static void ValidateLzhSourceEntrySizes(
        IReadOnlyList<(string fullPath, string relativePath)> filesToCompress,
        CancellationToken cancellationToken = default)
    {
        var maxEntryBytes = LzhArchiveBackendProvider.CreateLimits.MaxEntryBytes;
        var maxEntryMiB = maxEntryBytes / (1024UL * 1024UL);

        foreach (var (fullPath, relativePath) in filesToCompress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (relativePath.EndsWith('/') || relativePath.EndsWith('\\'))
            {
                continue;
            }

            try
            {
                var file = new FileInfo(fullPath);
                if (!file.Exists)
                    continue;
                if ((ulong)file.Length <= maxEntryBytes)
                    continue;

                throw new InvalidOperationException(
                    App.Text("Error.LzhEntryTooLarge", relativePath.Replace('\\', '/'), maxEntryMiB));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }
    }

    private static void ReportLzhCompressionProgress(
        LzhArchiveProgress value,
        IProgress<ProgressInfo> progress,
        LzhProgressThrottler throttler)
    {
        if (!throttler.ShouldReport(value))
            return;

        if (value.Phase == LzhArchiveProgressPhase.Prepare)
        {
            progress.Report(new ProgressInfo(
                App.Text("Progress.PreparingCompression", value.Completed, value.Total)));
            return;
        }
        if (value.Phase == LzhArchiveProgressPhase.Finalize || value.Total == 0)
        {
            progress.Report(new ProgressInfo(App.Text("Progress.Finalizing")));
            return;
        }

        var percentage = Math.Clamp((int)(value.Completed * 100d / value.Total), 0, 99);
        progress.Report(new ProgressInfo(percentage, ""));
    }

    /// <summary>
    /// 空ディレクトリエントリ追加用の「空のマーカーディレクトリ」を作成して返す。
    /// 出力先が追跡対象の staging なら、強制終了で残っても一緒に掃除されるようその中に作り、それ以外は %TEMP% に作る。
    /// 中身が常に空であることが重要（<see cref="ArchiveWriter.Add(string, string)"/> に渡すと
    /// ライブラリが src を再走査するため、実ディレクトリではなく空マーカーを使うことで
    /// 除外済みファイルの混入を防ぐ）。
    /// </summary>
    internal static string CreateEmptyDirectoryMarker(string outputPath)
    {
        var parent = Path.GetDirectoryName(outputPath);
        var root = parent is not null && TempCleanup.IsLhamielAutoGenerated(Path.GetFileName(parent))
            ? parent : Path.GetTempPath();
        var dir = Path.Combine(root, $"Lhamiel_emptydir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 空ディレクトリマーカーに元ディレクトリのタイムスタンプをコピーする（best-effort）。
    /// マーカー方式ではマーカー自身のメタデータがアーカイブに保存されるため、コピーしないと
    /// 空ディレクトリの更新日時が圧縮実行時刻になってしまう。コピー失敗はアーカイブの内容
    /// 自体には影響しないため、警告ログのみ残して続行する。
    /// </summary>
    private static void TryCopyDirectoryTimestamps(string sourceDir, string markerDir)
    {
        try
        {
            Directory.SetCreationTimeUtc(markerDir, Directory.GetCreationTimeUtc(sourceDir));
            Directory.SetLastWriteTimeUtc(markerDir, Directory.GetLastWriteTimeUtc(sourceDir));
        }
        catch (Exception ex)
        {
            Logger.Log(
                $"空ディレクトリのタイムスタンプコピーに失敗（マーカーの時刻で続行）: {sourceDir} - {ex.Message}",
                LogLevel.Warning);
        }
    }

    /// <summary>
    /// 圧縮中断時の書きかけ出力ファイルを掃除する best-effort ヘルパ。
    /// <paramref name="outputCreated"/> が false（writer.Save まで到達していない）のときは何もしない。
    /// File.Delete 自身が失敗（device not exist 等）した場合は警告ログだけ残して呑む。
    /// </summary>
    private static void TryDeletePartialOutput(string outputPath, bool outputCreated, string reason)
    {
        if (!outputCreated || !File.Exists(outputPath))
            return;
        try
        {
            File.Delete(outputPath);
            Logger.Log($"{reason}時の部分ファイルを削除しました: {outputPath}");
        }
        catch (Exception ex)
        {
            Logger.Log($"{reason}時の部分ファイル削除に失敗しました: {outputPath}, {ex.Message}", LogLevel.Warning);
        }
    }

    /// <summary>
    /// ソースパスからファイルリストを構築する（まとめ圧縮の前段階）。
    /// 戻り値は (fullPath, relativePath) のリスト。衝突解決はまだ行われない。
    /// </summary>
    public static async Task<List<(string fullPath, string relativePath)>> ScanSourceFiles(
        List<string> sourceList, GitignoreMatcher matcher, CancellationToken cancellationToken = default,
        DirectoryStructureMode? dirModeOverride = null, bool? normalizeUnicodeOverride = null,
        bool? includeHiddenAndSystemEntriesOverride = null,
        bool respectNestedGitignore = false,
        IReadOnlyList<string>? globalIgnoreLines = null,
        IReadOnlyList<string>? sourceIgnoreFileNames = null,
        IProgress<ProgressInfo>? progress = null,
        ScanFailureCounter? scanFailures = null)
    {
        var filesToCompress = new List<(string fullPath, string relativePath)>();
        var lastScanReportTick = 0L;
        long inspectedCount = 0;
        void ReportScanProgress(bool inspected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inspected) inspectedCount++;
            var now = Environment.TickCount64;
            if (lastScanReportTick == 0 || now - lastScanReportTick >= ProgressTextIntervalMs)
            {
                lastScanReportTick = now;
                progress?.Report(new ProgressInfo(App.Text("Progress.ScanningFiles", inspectedCount)));
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        var dirMode = dirModeOverride ?? SettingsManager.Instance.Current.DirectoryStructureMode;
        var normalizeUnicode = normalizeUnicodeOverride ?? SettingsManager.Instance.NormalizeUnicodeFileNames;
        var includeHiddenAndSystemEntries = includeHiddenAndSystemEntriesOverride
            ?? SettingsManager.Instance.Current.IncludeHiddenAndSystemEntries;

        var normalizedIgnoreNames = Settings.TryNormalizeSourceIgnoreFileNames(
            sourceIgnoreFileNames ?? Settings.CreateDefaultSourceIgnoreFileNames(), out var names)
            ? names : Settings.CreateDefaultSourceIgnoreFileNames();
        var baseMatcher = respectNestedGitignore && globalIgnoreLines is { Count: > 0 }
            ? GitignoreMatcher.Compile(globalIgnoreLines)
            : matcher;

        return await Task.Run(() =>
        {
            var outputIdentity = OutputPathIdentity.CreateResolver(sourceList);
            using var scan = CompressionOutputRegistry.BeginScan(cancellationToken);
            var explicitFiles = new HashSet<string>(sourceList.Where(File.Exists).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            foreach (var sourcePath in sourceList)
            {
                ReportScanProgress(true);

                if (File.Exists(sourcePath))
                {
                    if (!ShouldExcludeFile(sourcePath, matcher, rootDir: null, isDirectory: false))
                    {
                        filesToCompress.Add((sourcePath, NormalizeNfc(Path.GetFileName(sourcePath), normalizeUnicode)));
                    }
                }
                else if (Directory.Exists(sourcePath))
                {
                    Logger.Log($"ディレクトリをスキャン中: {sourcePath}");

                    var directories = dirMode == DirectoryStructureMode.Flat ? null : new List<string>();
                    var enumerationFailures = new DirectoryEnumerationFailures();
                    var files = EnumerateSourceFiles(sourcePath, baseMatcher, includeHiddenAndSystemEntries,
                        respectNestedGitignore, normalizedIgnoreNames, directories, ReportScanProgress, scan.Initial, outputIdentity,
                        enumerationFailures);
                    var parentDir = dirMode == DirectoryStructureMode.IncludeRoot
                        ? Path.GetDirectoryName(sourcePath)
                        : sourcePath;

                    var directoriesWithFiles = directories is null
                        ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    var fileCount = 0;
                    foreach (var file in files)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var relativePath = NormalizeNfc(
                            dirMode == DirectoryStructureMode.Flat
                                ? Path.GetFileName(file)
                                : GetEntryRelativePath(parentDir, sourcePath, file),
                            normalizeUnicode);
                        filesToCompress.Add((file, relativePath));

                        if (directoriesWithFiles is not null)
                        {
                            var fileDir = Path.GetDirectoryName(file);
                            while (fileDir != null && fileDir.Length >= sourcePath.Length)
                            {
                                if (!directoriesWithFiles.Add(fileDir)) break;
                                fileDir = Path.GetDirectoryName(fileDir);
                            }
                        }

                        fileCount++;
                    }

                    if (directoriesWithFiles is not null)
                    {
                        foreach (var failedDir in enumerationFailures.Paths)
                        {
                            var dir = failedDir;
                            while (dir != null && dir.Length >= sourcePath.Length)
                            {
                                if (!directoriesWithFiles.Add(dir)) break;
                                dir = Path.GetDirectoryName(dir);
                            }
                        }
                    }

                    var emptyDirCount = 0;
                    if (directories is not null && directoriesWithFiles is not null)
                    {
                        foreach (var emptyDir in directories)
                        {
                            ReportScanProgress(false);
                            if (directoriesWithFiles.Contains(emptyDir)) continue;
                            var relativePath = NormalizeNfc(GetEntryRelativePath(parentDir, sourcePath, emptyDir), normalizeUnicode);
                            filesToCompress.Add((emptyDir, relativePath + "/"));
                            emptyDirCount++;
                        }

                        if (emptyDirCount > 0)
                            Logger.Log($"空ディレクトリ: {emptyDirCount}個を追加");
                    }

                    if (scanFailures is not null)
                        scanFailures.Count += enumerationFailures.Count;
                    if (enumerationFailures.Count > 0)
                    {
                        Logger.Log(
                            $"列挙・判定できなかった項目: {enumerationFailures.Count}個（スキップ数に合算します）: {sourcePath}",
                            LogLevel.Warning);
                    }
                    if (fileCount == 0 && emptyDirCount == 0 && dirMode == DirectoryStructureMode.IncludeRoot
                        && enumerationFailures.Count == 0)
                    {
                        var rootRelative = NormalizeNfc(GetEntryRelativePath(parentDir, sourcePath, sourcePath), normalizeUnicode);
                        filesToCompress.Add((sourcePath, rootRelative + "/"));
                        Logger.Log($"空ディレクトリをルートエントリとして追加: {sourcePath}");
                    }

                    Logger.Log($"スキャン完了: {fileCount}個のファイルが見つかりました");
                }
                else
                {
                    throw new FileNotFoundException(App.Text("Error.PathNotFound", sourcePath));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ProgressInfo(App.Text("Progress.ScanningFiles", inspectedCount)));
            cancellationToken.ThrowIfCancellationRequested();
            var exclusions = scan.Finish();
            filesToCompress.RemoveAll(entry => !explicitFiles.Contains(Path.GetFullPath(entry.fullPath)) && exclusions.Contains(outputIdentity.GetKey(entry.fullPath)));
            return DeduplicateByIdentity(filesToCompress);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static (string path, int candidateIndex)? FindFirstSourceIgnoreFile(
        string directory,
        IReadOnlyList<string> sourceIgnoreFileNames,
        int maxCandidateIndex)
    {
        var lastCandidateIndex = Math.Min(maxCandidateIndex, sourceIgnoreFileNames.Count - 1);
        for (var candidateIndex = 0; candidateIndex <= lastCandidateIndex; candidateIndex++)
        {
            var fileName = sourceIgnoreFileNames[candidateIndex];
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path))
                return (path, candidateIndex);
        }

        return null;
    }

    /// <summary>
    /// 除外ルールファイルを読む。無ければ null。読めないまま続けると除外したはずのファイルが
    /// アーカイブに入るため、再試行しても読めなければ例外で圧縮を中止する。
    /// </summary>
    private static string[]? ReadIgnoreFileLines(string path)
    {
        try
        {
            return LockedFileRetryPolicy.Execute(() => File.ReadAllLines(path), path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string NormalizeNfc(string path, bool enabled)
    {
        if (!enabled || path.IsNormalized(System.Text.NormalizationForm.FormC))
            return path;
        return path.Normalize(System.Text.NormalizationForm.FormC);
    }

    /// <summary>
    /// (fullPath, relativePath) ペアで同一のエントリを除去する。順序は維持し、先勝ち。
    /// fullPath 部分は OS 依存（Windows=ignore case / Linux=case sensitive）、
    /// relativePath 部分も同じコンパラで判定する（Windows 上では `A/` と `a/` が同じ
    /// アーカイブエントリ扱いになる既存セマンティクスを維持）。
    /// </summary>
    /// <remarks>
    /// 旧実装は `"{fullPath}|{relativePath}"` の文字列結合をキーにしていたが、`|` は
    /// Linux/macOS では正当なファイル名文字になりうるため、例えば `("a","b|c")` と
    /// `("a|b","c")` がキー衝突してしまう。ValueTuple + <see cref="PathPairComparer"/>
    /// に置き換えて衝突を構造的に回避する。
    /// </remarks>
    private static List<(string fullPath, string relativePath)> DeduplicateByIdentity(
        List<(string fullPath, string relativePath)> files)
    {
        if (files.Count <= 1) return files;

        var seen = new HashSet<(string fullPath, string relativePath)>(DefaultPathPairComparer);
        var result = new List<(string fullPath, string relativePath)>(files.Count);
        var skipped = 0;
        foreach (var entry in files)
        {
            if (seen.Add(entry))
                result.Add(entry);
            else
                skipped++;
        }

        if (skipped > 0)
            Logger.Log($"同一 (fullPath, relativePath) の重複 {skipped} 件を除去しました");
        return result;
    }

    /// <summary>
    /// (fullPath, relativePath) ValueTuple に対して OS 依存のパス比較を適用する
    /// <see cref="IEqualityComparer{T}"/> 実装。
    /// </summary>
    private sealed class PathPairComparer(StringComparer comparer) : IEqualityComparer<(string fullPath, string relativePath)>
    {
        public bool Equals((string fullPath, string relativePath) x, (string fullPath, string relativePath) y) =>
            comparer.Equals(x.fullPath, y.fullPath) && comparer.Equals(x.relativePath, y.relativePath);

        public int GetHashCode((string fullPath, string relativePath) obj) =>
            HashCode.Combine(
                comparer.GetHashCode(obj.fullPath ?? string.Empty),
                comparer.GetHashCode(obj.relativePath ?? string.Empty));
    }

    /// <summary>
    /// ファイルリストから衝突グループを検出する。
    /// 衝突がない場合は空リストを返す。
    /// </summary>
    /// <remarks>
    /// FileInfo は同一 fullPath に対して 1 回だけ構築して使い回すことで、重複 stat syscall を回避する。
    /// </remarks>
    public static List<Models.FileConflictGroup> DetectConflicts(List<(string fullPath, string relativePath)> files)
    {
        var fileInfoCache = new Dictionary<string, (long length, DateTime lastWrite)>(PathComparer);
        (long length, DateTime lastWrite) GetInfo(string fullPath)
        {
            if (fileInfoCache.TryGetValue(fullPath, out var cached)) return cached;
            var info = new FileInfo(fullPath);
            var value = info.Exists
                ? (info.Length, info.LastWriteTime)
                : (0L, DateTime.MinValue);
            fileInfoCache[fullPath] = value;
            return value;
        }

        var groups = files
            .GroupBy(f => f.relativePath, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1 && g
                .Select(f => f.fullPath)
                .Distinct(PathComparer)
                .Skip(1)
                .Any())
            .Select(g => new Models.FileConflictGroup
            {
                ConflictingName = g.Key,
                Kind = Models.ConflictKind.CompressionList,
                Entries = g.Select(f =>
                {
                    var (len, lastWrite) = GetInfo(f.fullPath);
                    return new Models.FileConflictEntry(f.fullPath, f.relativePath, len, lastWrite);
                }).ToList()
            })
            .ToList();

        return groups;
    }

    /// <summary>
    /// ArchiveWriterを作成する（スレッド数制御 + パスワード保護対応）
    /// </summary>
    /// <param name="format">圧縮形式</param>
    /// <param name="settings">設定オブジェクト</param>
    /// <param name="password">パスワード（null/空でパスワード保護なし）</param>
    /// <param name="encryptFileNames">7z でファイル名（ヘッダ）も暗号化するか（<c>-mhe=on</c> 相当）。ZIP では仕様上不可能なので無視。</param>
    /// <param name="maxThreads">最大スレッド数（0または負の値で自動設定）</param>
    /// <returns>ArchiveWriterインスタンス</returns>
    /// <exception cref="InvalidOperationException">LZH/TAR/GZ/BZ2/XZ で <paramref name="password"/> を指定した場合（これらの形式は暗号化非対応）。</exception>
    private static ArchiveWriter CreateArchiveWriter(Format format, Settings settings, string? password = null, bool encryptFileNames = true, int maxThreads = -1)
    {
        var threadCount = Math.Clamp(
            maxThreads > 0 ? maxThreads : Environment.ProcessorCount,
            1,
            Environment.ProcessorCount);

        var hasPassword = !string.IsNullOrEmpty(password);

        if (format == Format.SevenZip)
        {
            var customParameters = new Dictionary<string, string>();
            if (hasPassword && encryptFileNames)
                customParameters["he"] = "on";

            var options = new CompressionOption
            {
                CompressionLevel = (CompressionLevel)settings.SevenZipCompressionLevel,
                CompressionMethod = CompressionMethod.Lzma2,
                ThreadCount = threadCount,
                Password = hasPassword ? password! : string.Empty,
                CustomParameters = customParameters
            };
            return new ArchiveWriter(format, options);
        }
        if (format == Format.Zip)
        {
            if (hasPassword && ContainsNonAscii(password!))
                throw new InvalidOperationException(App.Text("Error.ZipPasswordAsciiOnly"));

            var options = new CompressionOption
            {
                CompressionLevel = (CompressionLevel)settings.ZipCompressionLevel,
                CompressionMethod = CompressionMethod.Deflate,
                ThreadCount = threadCount,
                CodePage = CodePage.Utf8,
                Password = hasPassword ? password! : string.Empty,
                EncryptionMethod = hasPassword ? EncryptionMethod.Aes256 : EncryptionMethod.Default
            };
            if (hasPassword && options.EncryptionMethod != EncryptionMethod.Aes256)
                throw new InvalidOperationException("ZIP encryption must be AES-256 (defense-in-depth check).");
            return new ArchiveWriter(format, options);
        }

        if (hasPassword)
            throw new InvalidOperationException(App.Text("Error.PasswordNotSupportedByFormat", format.ToString()));
        return new ArchiveWriter(format);
    }

    /// <summary>
    /// 文字列に ASCII 範囲外 (U+0080 以上) の文字が含まれるかを判定する。
    /// </summary>
    /// <remarks>
    /// ZIP パスワードの ASCII 制約検証用 (同梱 7-Zip 26.00 が ZIP 作成時に
    /// 非 ASCII パスワードを E_INVALIDARG で拒否する upstream regression への対応)。
    /// <see cref="ArchiveProcessor"/> の入力時検証と <see cref="CreateArchiveWriter"/> の
    /// fail-fast guard の両方から使う。
    /// </remarks>
    internal static bool ContainsNonAscii(string value)
    {
        foreach (var c in value)
        {
            if (c > '\x7F') return true;
        }
        return false;
    }

    /// <summary>
    /// 指定されたパスが除外対象か判定する。<paramref name="rootDir"/> が null の場合は単一ファイルモードで
    /// パス全体を <see cref="GitignoreMatcher"/> に照合する（ファイル名だけでなく、親ディレクトリの
    /// セグメントも directoryOnly ルールで判定される）。<paramref name="rootDir"/> が指定されたときは
    /// <see cref="Path.GetRelativePath(string, string)"/> で相対パス化して照合する。
    /// </summary>
    /// <param name="path">チェックするパス（絶対 or 相対）</param>
    /// <param name="matcher"><see cref="GitignoreMatcher"/>（.lhaignore および各 .gitignore から構築済）</param>
    /// <param name="rootDir">ソースルート（指定時は path をルート相対化）。<c>null</c> で単一ファイルモード</param>
    /// <param name="isDirectory">対象がディレクトリの場合は <c>true</c></param>
    /// <param name="traversalMode">
    /// DFS 枝刈りと併用する走査モード。<c>true</c> のとき各エントリを「自分自身のレベル」だけで照合し、
    /// 除外の推移性は DFS 側の枝刈りに委ねる（中間ディレクトリの否定再包含を git 同等に扱うため）。
    /// 単発ファイル判定など DFS を伴わない呼び出しは <c>false</c>（既定）。
    /// </param>
    /// <returns>除外すべき場合は <c>true</c></returns>
    internal static bool ShouldExcludeFile(string path, GitignoreMatcher matcher, string? rootDir = null, bool isDirectory = false, bool traversalMode = false)
    {
        if (!matcher.HasRules)
            return false;

        string relative;
        bool singleFileMode;
        if (rootDir is null)
        {
            relative = GitignoreMatcher.NormalizePath(path).TrimStart('/');
            if (string.IsNullOrEmpty(relative))
                return false;
            singleFileMode = true;
        }
        else
        {
            relative = Path.GetRelativePath(rootDir, path);
            if (relative == "." || string.IsNullOrEmpty(relative))
                return false;
            singleFileMode = false;
        }

        return matcher.IsExcluded(GitignoreMatcher.NormalizePath(relative), isDirectory, singleFileMode, traversalMode);
    }

    /// <summary>
    /// 複合拡張子（.tar.gz 等）を考慮してファイル名をステムと拡張子に分割する。
    /// 例: "archive.tar.gz" → ("archive", ".tar.gz")
    ///      "photo.jpg"      → ("photo", ".jpg")
    ///      "Makefile"       → ("Makefile", "")
    ///      ".gitignore"     → ("", ".gitignore")
    /// </summary>
    internal static (string stem, string extension) SplitStemAndExtension(string fileName)
    {
        foreach (var compoundExt in ArchiveFormatConstants.CompoundTarExtensions)
        {
            if (fileName.EndsWith(compoundExt, StringComparison.OrdinalIgnoreCase) && fileName.Length > compoundExt.Length)
            {
                return (fileName[..^compoundExt.Length], fileName[^compoundExt.Length..]);
            }
        }

        var ext = Path.GetExtension(fileName);
        var stem = ext.Length > 0 ? fileName[..^ext.Length] : fileName;
        return (stem, ext);
    }

    /// <summary>
    /// 各フォルダーを一度だけ列挙し、その分岐の除外ルールを読みながらファイルを返す。
    /// 訪問済みフォルダーは空ディレクトリ判定へ再利用する。
    /// </summary>
    private static IEnumerable<string> EnumerateSourceFiles(
        string root, GitignoreMatcher baseMatcher, bool includeHiddenAndSystemEntries,
        bool respectNestedGitignore, IReadOnlyList<string> sourceIgnoreFileNames,
        List<string>? directories, Action<bool> reportProgress, CompressionOutputRegistry.Exclusions outputExclusions,
        OutputPathIdentity.Resolver outputIdentity, DirectoryEnumerationFailures failures)
    {
        var enumOpts = CreateNonRecursiveEnumerationOptions(includeHiddenAndSystemEntries);
        var stack = new Stack<(string path, GitignoreMatcher matcher, int priority)>();
        stack.Push((root, baseMatcher, sourceIgnoreFileNames.Count - 1));

        while (stack.TryPop(out var frame))
        {
            reportProgress(false);
            var matcher = frame.matcher;
            var priority = frame.priority;
            if (respectNestedGitignore)
            {
                var selection = FindFirstSourceIgnoreFile(frame.path, sourceIgnoreFileNames, priority);
                if (selection is { } selected)
                {
                    priority = selected.candidateIndex;
                    var lines = ReadIgnoreFileLines(selected.path);
                    if (lines is { Length: > 0 })
                    {
                        var relativeDir = Path.GetRelativePath(root, frame.path);
                        matcher = GitignoreMatcher.CompileLayered(matcher,
                            [(relativeDir == "." ? string.Empty : relativeDir, lines)]);
                    }
                }
            }

            IEnumerator<(string Path, bool IsDirectory, bool IsReparsePoint)> enumerator;
            try
            {
                enumerator = new FileSystemEnumerable<(string Path, bool IsDirectory, bool IsReparsePoint)>(frame.path,
                    static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory,
                        (entry.Attributes & FileAttributes.ReparsePoint) != 0), enumOpts).GetEnumerator();
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.Log($"アクセス権限がありません: {frame.path}, {ex.Message}");
                failures.Record(frame.path);
                continue;
            }
            catch (IOException ex)
            {
                Logger.Log($"ファイル取得中にI/Oエラー: {frame.path}, {ex.Message}");
                failures.Record(frame.path);
                continue;
            }
            using var entries = enumerator;
            while (true)
            {
                reportProgress(false);
                (string Path, bool IsDirectory, bool IsReparsePoint) entry;
                try
                {
                    if (!entries.MoveNext()) break;
                    entry = entries.Current;
                }
                catch (UnauthorizedAccessException ex)
                {
                    Logger.Log($"アクセス権限がありません: {frame.path}, {ex.Message}");
                    failures.Record(frame.path);
                    break;
                }
                catch (IOException ex)
                {
                    Logger.Log($"ファイル取得中にI/Oエラー: {frame.path}, {ex.Message}");
                    failures.Record(frame.path);
                    break;
                }

                reportProgress(true);
                if (outputExclusions.Contains(outputIdentity.GetKey(entry.Path))) continue;
                if (ShouldExcludeFile(entry.Path, matcher, root, entry.IsDirectory, traversalMode: true))
                    continue;
                if (entry.IsReparsePoint)
                {
                    var check = CheckReparseEntry(entry.Path, File.GetAttributes);
                    if (check == ReparseEntryCheck.Unreadable) failures.Record(entry.Path);
                    if (check != ReparseEntryCheck.Include) continue;
                }
                if (entry.IsDirectory)
                {
                    directories?.Add(entry.Path);
                    stack.Push((entry.Path, matcher, priority));
                }
                else
                {
                    yield return entry.Path;
                }
            }
        }
    }

    internal enum ReparseEntryCheck { Include, Exclude, Unreadable }

    /// <summary>列挙した項目をリンクとして対象外にするか（判定できない項目も対象外）。</summary>
    internal static bool IsExcludedReparseEntry(
        string path, FileAttributes enumerated, Func<string, FileAttributes> getAttributes)
        => enumerated.HasFlag(FileAttributes.ReparsePoint)
            && CheckReparseEntry(path, getAttributes) != ReparseEntryCheck.Include;

    /// <summary>
    /// 列挙の属性に ReparsePoint がある項目を、パスの属性で判定し直す。クラウドのプレースホルダーは
    /// 列挙にだけ ReparsePoint が付くので対象にし、リンク・ジャンクションは除外する。
    /// </summary>
    internal static ReparseEntryCheck CheckReparseEntry(string path, Func<string, FileAttributes> getAttributes)
    {
        try
        {
            return (getAttributes(path) & FileAttributes.ReparsePoint) != 0
                ? ReparseEntryCheck.Exclude : ReparseEntryCheck.Include;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Logger.Log($"属性を判定できないため除外します: {path}, {ex.Message}", LogLevel.Warning);
            return ReparseEntryCheck.Unreadable;
        }
    }

    /// <summary>
    /// <see cref="ScanSourceFiles"/> で列挙できなかったフォルダー数（属性を判定できなかった項目を含む）を呼び出し元へ返す集計。
    /// <para>
    /// 列挙に失敗したフォルダーの中身はアーカイブに入らないため、呼び出し元はこの件数を
    /// アクセス不能スキップ数（パスワード保護時に利用者へ通知する値）へ合算する。
    /// スキャンは 1 本の Task 内で逐次に行い、呼び出し元は await 後に読むので同期は不要。
    /// </para>
    /// </summary>
    public sealed class ScanFailureCounter
    {
        /// <summary>列挙に失敗したフォルダー数（開始時の失敗と列挙途中の失敗の合計）。</summary>
        public int Count { get; internal set; }
    }

    /// <summary>1 つのソースルートの走査で列挙に失敗したフォルダーの記録。</summary>
    private sealed class DirectoryEnumerationFailures
    {
        private readonly List<string> _paths = [];

        /// <summary>列挙に失敗したフォルダー数（開始時・途中の失敗を 1 フォルダーにつき 1 件）。</summary>
        public int Count => _paths.Count;

        /// <summary>列挙に失敗したフォルダーのパス（中身が不明なので空フォルダー扱いにしない）。</summary>
        public IReadOnlyList<string> Paths => _paths;

        public void Record(string directory) => _paths.Add(directory);
    }

    private static EnumerationOptions CreateNonRecursiveEnumerationOptions(bool includeHiddenAndSystemEntries) => new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = includeHiddenAndSystemEntries
            ? 0
            : FileAttributes.Hidden | FileAttributes.System,
    };



}
