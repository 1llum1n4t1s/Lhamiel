using Avalonia.Controls;
using Cube.FileSystem.SevenZip;
using Lhamiel.View;
using LzhArchiveNativeException = Kagayoi.UnLhaRe.ArchiveNativeException;
namespace Lhamiel.Util;

/// <summary>
/// 圧縮パスワード解決結果（<see cref="ArchiveProcessor.TryResolveCompressionPasswordAsync"/> の戻り値）。
/// <para>
/// <see cref="RedactionScope"/> は <see cref="Logger.RegisterRedactionToken"/> の戻り IDisposable を保持しており、
/// このオブジェクト自体を <c>using</c> で受けると、解決直後から後段の log 経路 (削除確認・ディスク容量・scan 等) で
/// 平文パスワードが自動マスクされる (CodeRabbit #3381138424 対応)。
/// </para>
/// </summary>
internal sealed record PasswordResolutionState(string? Password, bool EncryptFileNames) : IDisposable
{
    internal IDisposable? RedactionScope { get; init; }

    public void Dispose() => RedactionScope?.Dispose();
}

/// <summary>
/// アーカイブ処理を共通化するクラス
/// </summary>
public static class ArchiveProcessor
{
    internal static IMessageService MessageServiceImpl { get; set; } = new DefaultMessageService();
    internal static IUiDispatcher UiDispatcherImpl { get; set; } = new DefaultUiDispatcher();
    internal static IConflictDialogService ConflictDialogImpl { get; set; } = new DefaultConflictDialogService();
    internal static IPasswordDialogService PasswordDialogImpl { get; set; } = new DefaultPasswordDialogService();
    internal static Func<string, long, Window?, CancellationToken, Task<bool>> EnsureDiskSpaceAsyncImpl { get; set; }
        = DiskSpaceChecker.EnsureDiskSpaceAsync;

    /// <summary>
    /// ヘッダ暗号化 (he=on) 構造解析のパスワードプロンプトをプロセス全体で 1 つに直列化するゲート。
    /// バッチ展開は IoBoundParallelism (2〜4) 並列でタスクを回すため、複数の he=on アーカイブが
    /// 同時に構造解析へ到達するとモーダルダイアログが積み重なる (codex P2 #3385210128)。
    /// 展開中の AsyncPasswordQuery が NativeArchiveGate で自然に直列化されるのと同等の体験に揃える。
    /// NativeArchiveGate 自体は GetArchiveStructureInfo 内部で取得される (非リエントラント) ため
    /// 流用できない。取得順は常に「本ゲート → NativeArchiveGate (一時取得)」の一方向のみで、
    /// 逆順取得は存在しないためデッドロックしない。
    /// </summary>
    private static readonly SemaphoreSlim StructurePasswordPromptGate = new(1, 1);

    /// <summary>
    /// 展開系パスワードダイアログの「表示そのもの」をプロセス全体で 1 つに直列化する葉ゲート。
    /// 構造解析プロンプト (本クラス) と展開中の AsyncPasswordQuery プロンプト (ArchiveExtractor)
    /// は別経路のため、StructurePasswordPromptGate だけでは he=on アーカイブと通常の暗号化
    /// アーカイブが混在するバッチでモーダルが積み重なる (codex P2 #3386575715)。
    /// 取得規約: <b>保持中に他のゲートを取得しない (葉)</b>。取得順は
    /// StructurePasswordPromptGate → NativeArchiveGate → 本ゲート の一貫階層
    /// (構造プロンプトはダイアログ後に本ゲートを解放してから NativeArchiveGate 配下の再解析へ、
    /// 展開中プロンプトは NativeArchiveGate 保持中に本ゲートを取得) のためデッドロックしない。
    /// </summary>
    internal static readonly SemaphoreSlim ExtractionPasswordDialogGate = new(1, 1);

    /// <summary>
    /// 展開用パスワード入力ダイアログを、プロセス内ゲート → プロセス間ゲートの順で直列化して表示する。
    /// 構造解析中のプロンプトと展開中のプロンプトで共有する。保持中に他のゲートを取得しない葉ゲートなので、
    /// 呼び出し側は NativeArchiveGate を保持していてもよい（取得順は NativeArchiveGate → 本ゲートの一方向）。
    /// </summary>
    /// <returns>入力されたパスワード。キャンセルされたら null。</returns>
    internal static async Task<string?> PromptForExtractionPasswordAsync(
        string archiveName, bool isRetry, Window? parentWindow, CancellationToken cancellationToken)
    {
        await ExtractionPasswordDialogGate.WaitAsync(cancellationToken);
        try
        {
            using var processDialogGate = await CrossProcessResourceGate.EnterMetadataAsync(
                Path.Combine(Settings.AppDataDirectory, "extraction-password-dialog"), cancellationToken);
            return await PasswordDialogImpl.PromptForPasswordAsync(
                archiveName, View.PasswordDialogMode.Extract, isRetry, parentWindow, cancellationToken);
        }
        finally
        {
            ExtractionPasswordDialogGate.Release();
        }
    }

    /// <summary>
    /// 設定の <see cref="Settings.IsPasswordProtectionEnabled"/> / <see cref="Settings.PasswordMode"/> /
    /// <see cref="Settings.EncryptedCompressionPassword"/> を元に圧縮パスワードを解決する。
    /// <para>
    /// 戻り値:
    /// <list type="bullet">
    /// <item><description>保護 OFF: <see cref="PasswordResolutionState"/>(Password=null, EncryptFileNames=false)。</description></item>
    /// <item><description>保護 ON で解決成功: <see cref="PasswordResolutionState"/>(Password=平文, EncryptFileNames=設定値)。</description></item>
    /// <item><description>保護 ON でユーザーキャンセル: <c>null</c>。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <c>PasswordMode="Remember"</c> + 保存済み ciphertext あり: DPAPI 復号を試み、成功すればそれを使う。
    /// 失敗 (別ユーザー/PC コピー等) や ciphertext 未保存のときは <see cref="PasswordDialogMode.CompressNew"/>
    /// で再プロンプトし、入力された平文を新たな ciphertext として永続化する。
    /// </para>
    /// <para>
    /// <c>PasswordMode="PromptEachTime"</c>: 毎回 <see cref="PasswordDialogMode.CompressNew"/> で入力。
    /// 設定は変更しない。
    /// </para>
    /// </summary>
    internal static async Task<PasswordResolutionState?> TryResolveCompressionPasswordAsync(
        Settings settings,
        string archiveDisplayName,
        Window? parentWindow,
        CancellationToken cancellationToken,
        string? formatHint = null)
    {
        if (!settings.IsPasswordProtectionEnabled)
            return new PasswordResolutionState(null, false);

        if (formatHint is { } fmt
            && !string.Equals(fmt, "ZIP", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fmt, "7z", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Log($"{fmt} はパスワード保護非対応のため、保護設定をスキップして圧縮を続行します", LogLevel.Info);
            return new PasswordResolutionState(null, false);
        }

        var encryptFileNames = settings.EncryptFileNames;
        var isZip = formatHint is { } zipFmt && string.Equals(zipFmt, "ZIP", StringComparison.OrdinalIgnoreCase);
        string? plaintext;

        if (string.Equals(settings.PasswordMode, "Remember", StringComparison.Ordinal))
        {
            plaintext = CompressionPasswordSession.TryUnprotect(settings.EncryptedCompressionPassword);

            var savedTooShort = plaintext is not null && plaintext.Length < View.PasswordDialog.MinCompressPasswordLength;
            if (savedTooShort)
            {
                plaintext = null;
                await UiDispatcherImpl.InvokeAsync(() =>
                    MessageServiceImpl.ShowError(
                        App.Text("Notify.SavedPasswordTooShort", View.PasswordDialog.MinCompressPasswordLength)));
            }

            var savedUnusableForZip = plaintext is not null && isZip && ArchiveCompressor.ContainsNonAscii(plaintext);
            if (savedUnusableForZip)
            {
                plaintext = null;
                await UiDispatcherImpl.InvokeAsync(() =>
                    MessageServiceImpl.ShowError(App.Text("Notify.SavedPasswordZipAsciiOnly")));
            }

            if (plaintext is null)
            {
                if (!savedUnusableForZip && !savedTooShort && settings.EncryptedCompressionPassword is { Length: > 0 })
                {
                    await UiDispatcherImpl.InvokeAsync(() =>
                        MessageServiceImpl.ShowError(App.Text("Notify.SavedPasswordDecryptFailed")));
                }

                plaintext = await PromptCompressionPasswordAsync(
                    archiveDisplayName, isZip, parentWindow, cancellationToken);
                if (plaintext is null) return null;

                if (savedUnusableForZip)
                {
                    Logger.Log("ZIP 用の一時パスワードを使用します (保存済みパスワードは変更しません)", LogLevel.Info);
                    return new PasswordResolutionState(plaintext, encryptFileNames)
                    {
                        RedactionScope = Logger.RegisterRedactionToken(plaintext),
                    };
                }

                try
                {
                    var ciphertext = CompressionPasswordSession.Protect(plaintext);
                    await UiDispatcherImpl.InvokeAsync(() =>
                    {
                        ViewModels.MainWindowViewModel.Current?.FlushPendingAutoSave();
                        return Task.CompletedTask;
                    });
                    var saved = false;
                    SettingsManager.Instance.MutateAndSave(s =>
                    {
                        if (s.IsPasswordProtectionEnabled
                            && string.Equals(s.PasswordMode, "Remember", StringComparison.Ordinal))
                        {
                            s.EncryptedCompressionPassword = ciphertext;
                            saved = true;
                        }
                    });
                    if (saved)
                    {
                        ViewModels.MainWindowViewModel.RaiseSavedPasswordExternallyChanged();
                        if (Program.IsCompressionWorker)
                            await IpcService.SendArgsToExistingInstanceAsync([Program.SavedPasswordChangedArgument]);
                    }
                    else
                    {
                        Logger.Log("パスワード入力中に Remember モードが解除されたため保存をスキップ (今回の圧縮には使用)", LogLevel.Info);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"パスワードの DPAPI 暗号化保存に失敗 (圧縮は継続): {ex.Message}", LogLevel.Warning);
                }
            }
        }
        else
        {
            plaintext = await PromptCompressionPasswordAsync(
                archiveDisplayName, isZip, parentWindow, cancellationToken);
            if (plaintext is null) return null;
        }

        return new PasswordResolutionState(plaintext, encryptFileNames)
        {
            RedactionScope = Logger.RegisterRedactionToken(plaintext),
        };
    }

    private const int MaxZipPasswordAttempts = 5;

    /// <summary>
    /// 圧縮パスワードのプロンプトを表示し、ZIP のときは ASCII 制約を検証して再プロンプトする。
    /// </summary>
    /// <remarks>
    /// 同梱 7-Zip 26.00 は ZIP 作成時に非 ASCII パスワードを E_INVALIDARG で拒否する
    /// (upstream regression)。ZIP のときは入力直後に検証してエラー通知 + 再プロンプトし、
    /// ユーザーがその場で打ち直せるようにする。再入力は <see cref="MaxZipPasswordAttempts"/>
    /// 回まで (同じ非対応入力が続く場合の無限ループ防止)、超過時はキャンセル扱いで null を返す。
    /// 7z は非 ASCII パスワードでも正常動作するため検証しない。
    /// </remarks>
    /// <returns>確定したパスワード平文。キャンセルまたは試行上限超過で null。</returns>
    /// <remarks>
    /// internal: 設定パネルの「パスワード変更」(MainWindowViewModel.ChangeSavedPasswordAsync) も
    /// 同じ ZIP ASCII 検証を通すために共用する (codex P2 #3384761806)。
    /// </remarks>
    internal static async Task<string?> PromptCompressionPasswordAsync(
        string archiveDisplayName, bool isZip, Window? parentWindow, CancellationToken cancellationToken)
    {
        var isRetry = false;
        for (var attempt = 0; attempt < MaxZipPasswordAttempts; attempt++)
        {
            var plaintext = await PasswordDialogImpl.PromptForPasswordAsync(
                archiveDisplayName, PasswordDialogMode.CompressNew, isRetry, parentWindow, cancellationToken);
            if (plaintext is null) return null;

            if (!isZip || !ArchiveCompressor.ContainsNonAscii(plaintext))
                return plaintext;

            await UiDispatcherImpl.InvokeAsync(() =>
                MessageServiceImpl.ShowError(App.Text("Error.ZipPasswordAsciiOnly")));
            isRetry = true;
        }

        Logger.Log("ZIP 非対応文字を含むパスワード入力が上限回数を超えたため圧縮を中止します", LogLevel.Warning);
        return null;
    }

    /// <summary>
    /// アーカイブファイルの展開処理を実行
    /// </summary>
    /// <param name="filePath">展開するファイルのパス</param>
    /// <param name="outputDir">出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <param name="progressWindow">進行状況ウィンドウ</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="individualProgress">個別ファイルの進捗報告（並列処理時は空のProgressで無効化）</param>
    /// <param name="closeWindowOnCompletion">完了時に進捗ウィンドウを閉じるかどうか</param>
    /// <param name="settingsSnapshot">設定のスナップショット（バッチ処理時に呼び出し側で 1 回だけ取得して渡すと、各ファイルごとのロック競合＆アロケを削減できる）</param>
    /// <param name="allowSelfExtractingExecutable">展開直通ルートで自己展開形式 EXE を許可するかどうか。</param>
    public static async Task<(string? outputPath, ArchiveExtractor.ArchiveStructureInfo? structureInfo)> ExtractArchiveAsync(string filePath, string outputDir, bool outputToSameDirectory, ProgressWindow? progressWindow, CancellationToken cancellationToken = default, IProgress<ProgressInfo>? individualProgress = null, bool closeWindowOnCompletion = true, Settings? settingsSnapshot = null, bool allowSelfExtractingExecutable = false)
    {
        Logger.Log($"ArchiveProcessor.ExtractArchiveAsync開始: filePath={filePath}, outputDir={outputDir}, outputToSameDirectory={outputToSameDirectory}");

        if (!File.Exists(filePath))
        {
            Logger.Log($"指定されたファイルが存在しません: {filePath}");
            if (closeWindowOnCompletion) progressWindow?.CloseSafe();
            await MessageServiceImpl.ShowError(App.Text("Error.FileNotFound", filePath));
            return (null, null);
        }

        return await Task.Run(async () =>
        {
            string? outputPath = null;
            ArchiveExtractor.ArchiveStructureInfo? structureInfo = null;
            IDisposable? knownPasswordRedaction = null;
            string? knownPassword = null;
            var structurePromptExhausted = false;
            var promptedPasswordRedactions = new List<IDisposable>();
            var hasUnredactablePromptedPassword = false;
            void OnPasswordPrompted(string pw)
            {
                lock (promptedPasswordRedactions)
                {
                    promptedPasswordRedactions.Add(Logger.RegisterRedactionToken(pw));
                    if (!Logger.CanRedactToken(pw))
                        hasUnredactablePromptedPassword = true;
                }
            }
            try
            {
                var progress = individualProgress;
                if (progress == null && progressWindow != null)
                {
                    progress = new Progress<ProgressInfo>(info =>
                        ArchiveProgressHelper.DispatchProgress(progressWindow, info));
                }

                var extension = Path.GetExtension(filePath).ToLowerInvariant();

                if (!ArchiveExtractor.SupportedExtensions.Contains(extension)
                    && !(allowSelfExtractingExecutable
                         && ArchiveExtractor.IsSupportedDirectExtractionType(filePath)))
                {
                    Logger.Log($"サポートされていないファイル形式です: {extension}");
                    if (closeWindowOnCompletion) progressWindow?.CloseSafe();
                    await UiDispatcherImpl.InvokeAsync(() => MessageServiceImpl.ShowError(App.Text("Error.UnsupportedFormat", extension)));
                    return (null, null);
                }

                var baseDirectory = ArchiveExtractor.GetBaseOutputDirectory(filePath, outputDir, outputToSameDirectory);

                var rawStructureInfo = ArchiveExtractor.GetArchiveStructureInfo(
                    filePath,
                    cancellationToken: cancellationToken);

                var openError = rawStructureInfo.OpenError;
                var canRecoverWithPassword = extension is ".7z" or ".rar"
                    || (extension == ArchiveExtractor.SelfExtractingExecutableExtension
                        && openError?.SourceException is EncryptionException
                            or SevenZipException { Code: SevenZipCode.WrongPassword });
                if (rawStructureInfo.OpenFailed && canRecoverWithPassword)
                {
                    const int MaxStructurePasswordAttempts = 3;
                    var archiveDisplayName = Path.GetFileName(filePath);
                    await StructurePasswordPromptGate.WaitAsync(cancellationToken);
                    try
                    {
                        for (var attempt = 1; attempt <= MaxStructurePasswordAttempts; attempt++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var pw = await PromptForExtractionPasswordAsync(
                                archiveDisplayName, attempt > 1, progressWindow, cancellationToken);
                            if (pw is null)
                            {
                                Logger.Log("ヘッダ暗号化解析のパスワード入力がキャンセルされたため展開を中止します");
                                throw new OperationCanceledException(App.Text("Error.UserCancelledExtraction"), cancellationToken);
                            }

                            using var attemptRedaction = Logger.RegisterRedactionToken(pw);
                            ArchiveExtractor.ArchiveStructureInfo retried;
                            try
                            {
                                retried = ArchiveExtractor.GetArchiveStructureInfo(filePath, pw, cancellationToken);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                if (ex is UnauthorizedAccessException)
                                    throw new UnauthorizedAccessException();
                                throw new IOException(App.Text("ErrorHandler.IOError"), ex.HResult);
                            }
                            if (!retried.OpenFailed)
                            {
                                rawStructureInfo = retried;
                                knownPassword = pw;
                                Logger.Log("検証済みパスワードでアーカイブ構造を再解析しました");
                                break;
                            }
                        }
                    }
                    finally
                    {
                        StructurePasswordPromptGate.Release();
                    }

                    if (knownPassword is null)
                    {
                        structurePromptExhausted = true;
                        Logger.Log($"パスワードでアーカイブ構造を解析できませんでした (展開中の再プロンプトは抑止): {archiveDisplayName}", LogLevel.Warning);
                    }
                }
                else if (rawStructureInfo.OpenFailed)
                {
                    Logger.Log($"アーカイブ構造を解析できないため展開を中止します: {Path.GetFileName(filePath)}", LogLevel.Warning);
                    openError?.Throw();
                    throw new IOException(App.Text("ErrorHandler.IOError"));
                }

                var hasTwoStages = ArchiveExtractor.MayHoldInnerTar(filePath, rawStructureInfo);
                using var stagedTar = await ArchiveExtractor.StageInnerTarAsync(
                    filePath, rawStructureInfo, baseDirectory, progress, progressWindow, cancellationToken);
                var extractionPath = filePath;
                if (stagedTar is not null)
                {
                    extractionPath = stagedTar.TarPath;
                    rawStructureInfo = stagedTar.Structure;
                }
                if (hasTwoStages)
                    progress = ArchiveExtractor.ScaleProgress(progress, 50);

                knownPasswordRedaction = Logger.RegisterRedactionToken(knownPassword);
                var snapshot = settingsSnapshot ?? SettingsManager.Instance.CreateSnapshot();
                var createFolder = snapshot.CreateArchiveNameFolder;
                structureInfo = rawStructureInfo with
                {
                    CapturedCreateArchiveNameFolder = createFolder,
                };

                if (!createFolder)
                {
                    outputPath = baseDirectory;
                    Logger.Log($"フォルダ作成OFF: baseDirectoryに直接展開 -> {outputPath}");
                }
                else if (structureInfo.ShouldSkipFolderCreation)
                {
                    outputPath = baseDirectory;
                    Logger.Log($"フォルダ作成スキップ（二重ネスト防止）: {outputPath}");
                }
                else
                {
                    outputPath = ArchiveExtractor.ResolveArchiveOutputDirectory(baseDirectory, filePath);
                    Logger.Log($"フォルダ作成ON: {outputPath}");
                }

                using var destinationGate = await ExtractionDestinationGate.EnterAsync(outputPath, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                IReadOnlyList<string>? overwriteCheckPaths = null;
                if (outputPath == baseDirectory)
                {
                    overwriteCheckPaths = structureInfo.RootItemNames
                        .Select(rootName => Path.Combine(outputPath, rootName))
                        .ToArray();
                }

                var resolvedOutputPath = outputPath;

                var placedFiles = await ArchiveExtractor.ExtractArchiveAsync(extractionPath, outputPath,
                    progress,
                    progressWindow,
                    cancellationToken,
                    overwriteCheckPaths,
                    progressWindow,
                    structureInfo.TotalUncompressedSize,
                    snapshot.NormalizeUnicodeFileNames,
                    knownPassword,
                    structurePromptExhausted,
                    OnPasswordPrompted,
                    structureInfo.ContainerFormat,
                    destination => resolvedOutputPath = destination);
                outputPath = resolvedOutputPath;

                if (snapshot.PropagateMarkOfTheWeb && outputPath != null && structureInfo != null)
                {
                    UiDispatcherImpl.Post(() => progressWindow?.SetIndeterminate(App.Text("Progress.ApplyingSecurityMark")));
                    var zoneId = MotwPropagator.ReadZoneIdentifier(filePath);
                    if (zoneId != null)
                    {
                        var capturedOutputPath = outputPath;
                        var capturedRootNames = structureInfo.RootItemNames;
                        var capturedNormalize = snapshot.NormalizeUnicodeFileNames;
                        await Task.Run(() =>
                        {
                            if (placedFiles != null)
                            {
                                var options = new ParallelOptions
                                {
                                    MaxDegreeOfParallelism = ArchiveProgressHelper.IoBoundParallelism,
                                };
                                Parallel.ForEach(placedFiles, options, file => MotwPropagator.TryWriteZoneIdentifier(file, zoneId));
                                return;
                            }

                            var normalizedMotwBase = ArchiveExtractor.NormalizeBaseDirectory(capturedOutputPath);
                            foreach (var rootName in capturedRootNames)
                            {
                                if (!ArchiveExtractor.TryResolveExistingEntryPathFromNormalized(
                                        normalizedMotwBase, rootName, out var rootItemPath, capturedNormalize))
                                {
                                    Logger.Log($"MotW 伝播対象の展開実体を解決できませんでした: {rootName}", LogLevel.Warning);
                                    continue;
                                }
                                if (Directory.Exists(rootItemPath))
                                    MotwPropagator.PropagateToDirectory(rootItemPath, zoneId, CancellationToken.None);
                                else if (File.Exists(rootItemPath))
                                    MotwPropagator.TryWriteZoneIdentifier(rootItemPath, zoneId);
                            }
                        }, CancellationToken.None);
                    }
                }

                if (closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                return (outputPath, structureInfo);
            }
            catch (OperationCanceledException oce) when (
                structurePromptExhausted
                && !cancellationToken.IsCancellationRequested
                && oce.Data.Contains(ArchiveExtractor.PasswordCancelledOceDataKey))
            {
                Logger.Log($"暗号化アーカイブのパスワードを解決できなかったため展開に失敗しました: {filePath}", LogLevel.Warning);
                if (closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                await UiDispatcherImpl.InvokeAsync(() =>
                    MessageServiceImpl.ShowError(
                        $"{App.Text("ErrorHandler.EncryptedOrWrongPassword")}\n\n{App.Text("ErrorHandler.EncryptedOrWrongPasswordAction")}",
                        App.Text("Error.ExtractionTitle")));
                return ((string?)null, (ArchiveExtractor.ArchiveStructureInfo?)null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                bool promptedUnredactable;
                lock (promptedPasswordRedactions)
                {
                    promptedUnredactable = hasUnredactablePromptedPassword;
                }
                var sanitizeDetails =
                    (knownPassword is not null && !Logger.CanRedactToken(knownPassword)) || promptedUnredactable;
                if (!sanitizeDetails)
                    Logger.LogException($"展開処理でエラーが発生: {filePath}", ex);
                else
                    Logger.Log($"展開処理でエラーが発生 (パスワード付き・詳細抑止): {filePath} - {ex.GetType().Name} (HResult=0x{ex.HResult:X8})", LogLevel.Error);
                var errorInfo = ArchiveErrorHandler.AnalyzeError(ex, filePath, outputPath ?? string.Empty);
                var dialogDetails = FormatExtractionErrorDetails(ex, errorInfo, sanitizeDetails);
                if (closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                await UiDispatcherImpl.InvokeAsync(() =>
                    ShowFailureAsync(
                        ex,
                        $"{errorInfo.Message}\n\n{App.Text("Dialog.Details")}{dialogDetails}",
                        App.Text("Error.ExtractionTitle")));
                return ((string?)null, (ArchiveExtractor.ArchiveStructureInfo?)null);
            }
            finally
            {
                if (closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                knownPasswordRedaction?.Dispose();
                lock (promptedPasswordRedactions)
                {
                    foreach (var scope in promptedPasswordRedactions)
                        scope.Dispose();
                    promptedPasswordRedactions.Clear();
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 展開失敗のダイアログに出す詳細。<paramref name="sanitize"/> なら例外文を型名と HResult に置き換えるが、
    /// 退避先は利用者が原本を取り戻すために残す。
    /// </summary>
    internal static string FormatExtractionErrorDetails(Exception ex, ArchiveErrorInfo errorInfo, bool sanitize)
    {
        if (!sanitize)
            return errorInfo.Details;
        var retained = ex as RetainedBackupException;
        var cause = retained?.InnerException ?? ex;
        var summary = $"{cause.GetType().Name} (HResult=0x{cause.HResult:X8})";
        return retained?.AppendLocations(summary) ?? summary;
    }

    /// <summary>
    /// 複数のアーカイブファイルの展開処理を実行（並列処理対応）
    /// </summary>
    /// <param name="filePaths">展開するファイルのパスの配列</param>
    /// <param name="outputDir">出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <param name="progressWindow">進行状況ウィンドウ</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="closeWindowOnCompletion">完了時に進捗ウィンドウを閉じるかどうか</param>
    /// <param name="allowSelfExtractingExecutable">展開直通ルートで自己展開形式 EXE を許可するかどうか。</param>
    /// <returns>成功したアーカイブのソースパス、展開先パス、構造情報のリスト。すべて失敗した場合は空のリスト</returns>
    public static async Task<List<(string SourcePath, string OutputPath, ArchiveExtractor.ArchiveStructureInfo StructureInfo)>> ExtractArchivesAsync(string[] filePaths, string outputDir, bool outputToSameDirectory, ProgressWindow? progressWindow, CancellationToken cancellationToken = default, bool closeWindowOnCompletion = true, bool allowSelfExtractingExecutable = false)
    {
        var results = new List<(string SourcePath, string OutputPath, ArchiveExtractor.ArchiveStructureInfo StructureInfo)>();
        try
        {
            var totalCount = filePaths.Length;
            var successCount = 0;
            var failedFiles = new List<string>();
            var lockObject = new Lock();

            var maxDegreeOfParallelism = ArchiveProgressHelper.IoBoundParallelism;
            using var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

            Logger.Log($"複数ファイル展開開始: {totalCount}個のファイル、最大並列度={maxDegreeOfParallelism}");

            var sharedSettings = SettingsManager.Instance.CreateSnapshot();

            var sharedThrottler = new ProgressThrottler();

            var tasks = filePaths.Select(async (filePath, index) =>
            {
                var acquired = false;
                try
                {
                    await semaphore.WaitAsync(cancellationToken);
                    acquired = true;
                    cancellationToken.ThrowIfCancellationRequested();

                    var mappedProgress = ArchiveProgressHelper.CreateMappedProgress(
                        totalCount, lockObject, () => successCount + failedFiles.Count, progressWindow, sharedThrottler);

                    var extractResult = await ExtractArchiveAsync(filePath, outputDir, outputToSameDirectory, progressWindow, cancellationToken, individualProgress: mappedProgress, closeWindowOnCompletion: false, settingsSnapshot: sharedSettings, allowSelfExtractingExecutable: allowSelfExtractingExecutable);
                    var finalOutputPath = extractResult.outputPath;
                    var structureInfo = extractResult.structureInfo;

                    var progressToReport = 0;

                    lock (lockObject)
                    {
                        if (finalOutputPath != null && structureInfo != null)
                        {
                            successCount++;
                            results.Add((filePath, finalOutputPath, structureInfo));
                        }
                        else
                        {
                            failedFiles.Add(Path.GetFileName(filePath));
                        }

                        progressToReport = (int)((double)(successCount + failedFiles.Count) / totalCount * 100);
                    }

                    UiDispatcherImpl.Post(() =>
                        progressWindow?.UpdateProgress(progressToReport));
                }
                catch (OperationCanceledException)
                {
                    Logger.Log($"ファイル展開がキャンセルされました: {filePath}");
                }
                catch (Exception ex)
                {
                    Logger.LogException($"ファイル展開でエラーが発生: {filePath}", ex);
                    lock (lockObject)
                    {
                        failedFiles.Add(Path.GetFileName(filePath));
                    }
                }
                finally
                {
                    if (acquired) semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            cancellationToken.ThrowIfCancellationRequested();

            if (closeWindowOnCompletion)
            {
                progressWindow?.CloseSafe();
            }
            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogException("複数ファイル展開処理でエラーが発生", ex);
            if (closeWindowOnCompletion)
            {
                progressWindow?.CloseSafe();
            }
            await UiDispatcherImpl.InvokeAsync(() => MessageServiceImpl.ShowError(App.Text("Error.DuringExtraction", ex.Message)));

            return results;
        }
    }

    /// <summary>
    /// ファイルまたはフォルダの圧縮処理を実行
    /// </summary>
    /// <param name="sourcePath">圧縮する対象（ファイルまたはフォルダ）のパス</param>
    /// <param name="outputDir">出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <param name="format">圧縮形式</param>
    /// <param name="progressWindow">進行状況ウィンドウ（nullの場合はUI更新を行わない）</param>
    /// <param name="progressReporter">外部からの進捗報告用（並列処理時などに使用）</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="closeWindowOnCompletion">完了時に進捗ウィンドウを閉じるかどうか</param>
    /// <param name="overrideOutputPath">出力パスを明示的に指定する場合（衝突回避で事前計算済みのパス）</param>
    /// <param name="settingsSnapshot">設定のスナップショット（バッチ処理時に呼び出し側で 1 回だけ取得して渡すと、各ファイルごとのロック競合＆アロケを削減できる）</param>
    /// <param name="resolvedPasswordState">バッチ呼び出し側で解決済みのパスワード状態。<c>null</c> なら内部で <see cref="TryResolveCompressionPasswordAsync"/> を呼んで解決する（単発呼び出し時の経路）。</param>
    /// <param name="outputPlan">バッチ全体で登録済みの出力計画。単発では内部で作成する。</param>
    /// <param name="batchSourcePaths">利用者が指定した全対象（競合画面で外したものも含む）。出力がほかの対象を上書きしないかを調べる。単発では省く。</param>
    /// <returns>処理が成功した場合はtrue、そうでなければfalse</returns>
    internal static async Task<bool> CompressItemAsync(string sourcePath, string outputDir, bool outputToSameDirectory, string format, ProgressWindow? progressWindow, IProgress<ProgressInfo>? progressReporter = null, CancellationToken cancellationToken = default, bool closeWindowOnCompletion = true, string? overrideOutputPath = null, Settings? settingsSnapshot = null, PasswordResolutionState? resolvedPasswordState = null, CompressionOutputRegistry.Plan? outputPlan = null, IReadOnlyList<string>? batchSourcePaths = null)
    {
        Logger.Log($"ArchiveProcessor.CompressItemAsync開始: sourcePath={sourcePath}, outputDir={outputDir}, outputToSameDirectory={outputToSameDirectory}, format={format}");

        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            Logger.Log($"指定された対象が存在しません: {sourcePath}");
            if (progressReporter == null && closeWindowOnCompletion) progressWindow?.CloseSafe();
            await MessageServiceImpl.ShowError(App.Text("Error.FolderNotFound", sourcePath));
            return false;
        }

        if (!ArchiveCompressor.WritableFormats.Contains(format))
        {
            Logger.Log($"サポートされていない圧縮形式です: {format}");
            if (progressReporter == null && closeWindowOnCompletion) progressWindow?.CloseSafe();
            await MessageServiceImpl.ShowError(App.Text("Error.UnsupportedCompression", format));
            return false;
        }

        using var linkedCts = progressWindow != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, progressWindow.GetCancellationToken())
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var actualCancellationToken = linkedCts.Token;

        var outputPath = overrideOutputPath ?? ArchiveCompressor.GetCompressedFileName(sourcePath, format, outputDir, outputToSameDirectory);
        var ownsOutputRegistration = outputPlan is null;
        outputPlan ??= CompressionOutputRegistry.Plan.Create(outputPath);
        using var outputRegistration = ownsOutputRegistration
            ? CompressionOutputRegistry.Register([outputPlan], actualCancellationToken) : null;
        using var destinationGate = await ExtractionDestinationGate.EnterAsync(outputPath, actualCancellationToken);
        using var outputGate = await CrossProcessResourceGate.EnterAsync(outputPath, actualCancellationToken);
        var targetExists = File.Exists(outputPath) || Directory.Exists(outputPath);
        var tempOutputPath = outputPlan.TemporaryPath;

        return await Task.Run(async () =>
        {
            PasswordResolutionState? passwordStateForCleanup = null;
            try
            {
                Logger.Log($"圧縮処理を開始: {sourcePath}");

                var settings = settingsSnapshot ?? SettingsManager.Instance.CreateSnapshot();

                if (targetExists)
                {
                    Logger.Log($"出力先が既に存在します: {outputPath}");
                    EnsureOutputDoesNotReplaceSources(outputPath, [sourcePath], batchSourcePaths ?? [sourcePath]);

                    var canOverwrite = await ConflictDialogImpl.CanOverwriteFromBackgroundAsync([sourcePath], outputPath, progressWindow, actualCancellationToken);
                    Logger.Log($"上書き確認ダイアログ結果: canOverwrite={canOverwrite}");

                    if (!canOverwrite)
                    {
                        Logger.Log("ユーザーが圧縮処理をキャンセルしました");
                        return false;
                    }
                }

                var ownsPasswordState = resolvedPasswordState is null;
                var passwordState = resolvedPasswordState
                    ?? await TryResolveCompressionPasswordAsync(settings, Path.GetFileName(outputPath), progressWindow, actualCancellationToken, format);
                if (passwordState is null)
                {
                    Logger.Log("ユーザーがパスワード入力をキャンセルしたため圧縮を中止します");
                    return false;
                }
                passwordStateForCleanup = ownsPasswordState ? passwordState : null;

                if (targetExists && PathValidator.IsProtectedDirectory(outputPath))
                {
                    Logger.Log($"圧縮上書き: 保護されたパスへの削除を拒否: {outputPath}", LogLevel.Warning);
                    throw new InvalidOperationException(App.Text("Error.ProtectedDirectory", outputPath));
                }

                outputPlan.Prepare();

                IProgress<ProgressInfo> compressionProgress = progressReporter
                    ?? new Progress<ProgressInfo>(info => ArchiveProgressHelper.DispatchProgress(progressWindow, info));

                Logger.Log($"ArchiveCompressor.CompressFilesAsyncを呼び出し: sourcePath={sourcePath}, outputPath={outputPath}, format={format}");

                var parsedFormat = ArchiveCompressor.ParseFormat(format);

                var lhaignoreLines = LhaignoreFile.ReadLines();
                var ignoreMatcher = GitignoreMatcher.Compile(lhaignoreLines);
                var scanFailures = new ArchiveCompressor.ScanFailureCounter();
                compressionProgress.Report(new ProgressInfo(App.Text("Progress.ScanningFiles", 0)));
                List<(string fullPath, string relativePath)> resolvedFiles = await ArchiveCompressor.ScanSourceFiles(
                    [sourcePath],
                    ignoreMatcher,
                    actualCancellationToken,
                    dirModeOverride: settings.DirectoryStructureMode,
                    normalizeUnicodeOverride: settings.NormalizeUnicodeFileNames,
                    includeHiddenAndSystemEntriesOverride: settings.IncludeHiddenAndSystemEntries,
                    respectNestedGitignore: settings.RespectNestedGitignore,
                    globalIgnoreLines: lhaignoreLines,
                    sourceIgnoreFileNames: settings.SourceIgnoreFileNames,
                    progress: compressionProgress,
                    scanFailures: scanFailures);
                ThrowIfNothingWasReadable(resolvedFiles, scanFailures);

                var conflicts = ArchiveCompressor.DetectConflicts(resolvedFiles);
                if (conflicts.Count > 0)
                {
                    var (result, selectedFiles) = await ConflictDialogImpl.ShowFromBackgroundAsync(
                        conflicts, progressWindow, isTwoPane: false, actualCancellationToken);
                    if (result == Models.FileConflictResult.Cancel)
                        return false;

                    resolvedFiles = ConflictNameResolver.MergeCompressionSelection(resolvedFiles, conflicts, selectedFiles);
                }

                if (resolvedFiles.Count == 0)
                {
                    Logger.Log("圧縮: 対象のファイルが0件のため何も作成しません");
                    await NotifyNothingToCompressAsync(
                        progressReporter == null && closeWindowOnCompletion ? progressWindow : null);
                    return false;
                }
                resolvedFiles = ConflictNameResolver.NumberFilesNamedLikeFolders(resolvedFiles);

                compressionProgress.Report(new ProgressInfo(App.Text("Progress.CheckingDiskSpace")));
                var estimatedSize = DiskSpaceChecker.GetTotalFileSize(
                    resolvedFiles
                        .Where(f => !f.relativePath.EndsWith("/", StringComparison.Ordinal))
                        .Select(f => f.fullPath));
                if (estimatedSize != 0)
                {
                    var hasSpace = await EnsureDiskSpaceAsyncImpl(
                        outputPath, estimatedSize, progressWindow, actualCancellationToken);
                    if (!hasSpace)
                        throw new OperationCanceledException(App.Text("Error.DiskSpaceCancelled"));
                }

                var inaccessibleSkipped = await ArchiveCompressor.CompressFilesCoreAsync(
                    [sourcePath], tempOutputPath, parsedFormat, compressionProgress, actualCancellationToken,
                    resolvedFiles, settingsOverride: settings,
                    password: passwordState.Password, encryptFileNames: passwordState.EncryptFileNames)
                    + scanFailures.Count;

                CommitStagedOutput(tempOutputPath, outputPath, outputPlan, targetExists, "圧縮");
                Logger.Log($"圧縮処理が完了: {sourcePath} -> {outputPath}");

                if (progressReporter == null && closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }

                if (passwordState.Password is not null && inaccessibleSkipped > 0)
                {
                    await UiDispatcherImpl.InvokeAsync(() =>
                        MessageServiceImpl.ShowError(
                            App.Text("Notify.PartialSkipWithPassword", inaccessibleSkipped),
                            Path.GetFileName(outputPath)));
                }

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogException($"圧縮処理でエラーが発生: {sourcePath}", ex);
                if (progressReporter == null && closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                await UiDispatcherImpl.InvokeAsync(() =>
                    ShowFailureAsync(ex, FormatCompressionErrorMessage(ex, outputPath)));
                return false;
            }
            finally
            {
                if (progressReporter == null && closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                passwordStateForCleanup?.Dispose();
                outputPlan.Cleanup();
            }
        }, actualCancellationToken);
    }

    /// <summary>
    /// 個別圧縮時の出力パス衝突を検出し、衝突があればダイアログで確認する。
    /// ユーザーが非選択にしたソースは除外され、複数選択は自動リネームされる。
    /// </summary>
    /// <returns>解決後の (sourcePaths, outputPaths) ペア。キャンセル時は空配列</returns>
    private static async Task<(string[] sourcePaths, string[] outputPaths)> ResolveOutputPathConflictsWithDialog(
        string[] sourcePaths, string outputDir, bool outputToSameDirectory, string format, ProgressWindow? progressWindow,
        CancellationToken cancellationToken)
    {
        var entries = sourcePaths.Select(sp => new
        {
            SourcePath = sp,
            OutputPath = ArchiveCompressor.GetCompressedFileName(sp, format, outputDir, outputToSameDirectory)
        }).ToList();

        var conflictGroups = entries
            .GroupBy(e => e.OutputPath, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();

        if (conflictGroups.Count == 0)
        {
            return (sourcePaths, entries.Select(e => e.OutputPath).ToArray());
        }

        var dialogGroups = conflictGroups.Select(g =>
        {
            var outputName = Path.GetFileName(g.Key);
            return new Models.FileConflictGroup
            {
                ConflictingName = outputName,
                Entries = g.Select(e =>
                {
                    var info = File.Exists(e.SourcePath) ? new FileInfo(e.SourcePath) : null;
                    var dirInfo = Directory.Exists(e.SourcePath) ? new DirectoryInfo(e.SourcePath) : null;
                    return new Models.FileConflictEntry(
                        e.SourcePath,
                        outputName,
                        info?.Length ?? 0,
                        info?.LastWriteTime ?? dirInfo?.LastWriteTime ?? DateTime.MinValue);
                }).ToList()
            };
        }).ToList();

        Logger.Log($"個別圧縮の出力パス衝突を検出: {conflictGroups.Count}グループ");

        var (result, selectedFiles) = await ConflictDialogImpl.ShowFromBackgroundAsync(
            dialogGroups, progressWindow, isTwoPane: false, cancellationToken);
        if (result == Models.FileConflictResult.Cancel)
            return ([], []);

        var conflictingSourcePaths = new HashSet<string>(
            conflictGroups.SelectMany(g => g.Select(e => e.SourcePath)),
            StringComparer.OrdinalIgnoreCase);

        var outputBySource = entries.DistinctBy(e => e.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(e => e.SourcePath, e => e.OutputPath, StringComparer.OrdinalIgnoreCase);
        var reserved = ConflictNameResolver.CreateReservedSet(entries.Select(e => e.OutputPath));
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fullPath, _) in selectedFiles)
        {
            var output = outputBySource[fullPath];
            selectedOutputs[fullPath] = assigned.Add(output) ? output : ConflictNameResolver.AllocateNumbered(output, reserved);
        }

        var resolvedSources = new List<string>();
        var resolvedOutputs = new List<string>();

        foreach (var entry in entries)
        {
            if (!conflictingSourcePaths.Contains(entry.SourcePath))
            {
                resolvedSources.Add(entry.SourcePath);
                resolvedOutputs.Add(entry.OutputPath);
            }
            else if (selectedOutputs.TryGetValue(entry.SourcePath, out var output))
            {
                resolvedSources.Add(entry.SourcePath);
                resolvedOutputs.Add(output);
            }
        }

        return (resolvedSources.ToArray(), resolvedOutputs.ToArray());
    }

    /// <summary>
    /// 複数のファイルまたはフォルダの圧縮処理を実行（並列処理対応）
    /// </summary>
    /// <param name="sourcePaths">圧縮する対象（ファイルまたはフォルダ）のパスの配列</param>
    /// <param name="outputDir">出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <param name="format">圧縮形式</param>
    /// <param name="progressWindow">進行状況ウィンドウ</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="closeWindowOnCompletion">完了時に進捗ウィンドウを閉じるかどうか</param>
    /// <param name="reportAllSucceeded">既存の成功出力あり判定とは別に、全項目が成功したかを通知する。</param>
    /// <returns>成功した出力が1つ以上ある場合はtrue、そうでなければfalse</returns>
    public static async Task<bool> CompressItemsAsync(string[] sourcePaths, string outputDir, bool outputToSameDirectory, string format, ProgressWindow progressWindow, CancellationToken cancellationToken = default, bool closeWindowOnCompletion = true, Action<bool>? reportAllSucceeded = null)
    {
        PasswordResolutionState? batchPasswordForCleanup = null;
        try
        {
            sourcePaths = DistinctSources(sourcePaths);
            var totalCount = sourcePaths.Length;
            var successCount = 0;
            var failedPaths = new List<string>();
            var lockObject = new Lock();

            using var linkedCts = progressWindow != null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, progressWindow.GetCancellationToken())
                : null;
            var actualCancellationToken = linkedCts?.Token ?? cancellationToken;

            var maxDegreeOfParallelism = ArchiveProgressHelper.IoBoundParallelism;
            using var semaphore = new SemaphoreSlim(maxDegreeOfParallelism);

            Logger.Log($"複数対象圧縮開始: {totalCount}個の対象、並列制限={maxDegreeOfParallelism}、形式={format}");

            var (resolvedSourcePaths, resolvedOutputPaths) = await ResolveOutputPathConflictsWithDialog(
                sourcePaths, outputDir, outputToSameDirectory, format, progressWindow, actualCancellationToken);

            if (resolvedSourcePaths.Length == 0)
            {
                Logger.Log("出力パス衝突の解決がキャンセルされたか、全てスキップされました");
                if (closeWindowOnCompletion) progressWindow?.CloseSafe();
                return false;
            }

            totalCount = resolvedSourcePaths.Length;
            var outputPlans = resolvedOutputPaths.Select(CompressionOutputRegistry.Plan.Create).ToArray();
            using var batchOutputRegistration = CompressionOutputRegistry.Register(outputPlans, actualCancellationToken);

            var sharedThrottler = new ProgressThrottler();

            var sharedSettings = SettingsManager.Instance.CreateSnapshot();

            var firstArchiveName = Path.GetFileName(resolvedOutputPaths[0]);
            var batchDisplayName = totalCount > 1
                ? $"{firstArchiveName} (+{totalCount - 1})"
                : firstArchiveName;
            var batchPasswordState = await TryResolveCompressionPasswordAsync(
                sharedSettings, batchDisplayName, progressWindow, actualCancellationToken, format);
            if (batchPasswordState is null)
            {
                Logger.Log("バッチ圧縮: ユーザーがパスワード入力をキャンセルしたため中止します");
                if (closeWindowOnCompletion) progressWindow?.CloseSafe();
                return false;
            }
            batchPasswordForCleanup = batchPasswordState;

            var tasks = resolvedSourcePaths.Select(async (sourcePath, index) =>
            {
                var acquired = false;
                try
                {
                    await semaphore.WaitAsync(actualCancellationToken);
                    acquired = true;
                    actualCancellationToken.ThrowIfCancellationRequested();

                    var innerProgress = ArchiveProgressHelper.CreateMappedProgress(
                        totalCount, lockObject, () => successCount + failedPaths.Count, progressWindow, sharedThrottler);

                    var success = await CompressItemAsync(sourcePath, outputDir, outputToSameDirectory, format, progressWindow, innerProgress, actualCancellationToken, closeWindowOnCompletion: false, overrideOutputPath: resolvedOutputPaths[index], settingsSnapshot: sharedSettings, resolvedPasswordState: batchPasswordState, outputPlan: outputPlans[index], batchSourcePaths: sourcePaths);

                    var completedProgress = 0;

                    lock (lockObject)
                    {
                        if (success)
                        {
                            successCount++;
                        }
                        else
                        {
                            failedPaths.Add(Path.GetFileName(sourcePath));
                        }

                        completedProgress = (int)((double)(successCount + failedPaths.Count) / totalCount * 100);
                    }

                    UiDispatcherImpl.Post(() =>
                        progressWindow?.UpdateProgress(completedProgress));
                }
                catch (OperationCanceledException)
                {
                    Logger.Log($"圧縮がキャンセルされました: {sourcePath}");
                }
                catch (Exception ex)
                {
                    Logger.LogException($"圧縮でエラーが発生: {sourcePath}", ex);
                    lock (lockObject)
                    {
                        failedPaths.Add(Path.GetFileName(sourcePath));
                    }
                }
                finally
                {
                    if (acquired) semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            actualCancellationToken.ThrowIfCancellationRequested();

            reportAllSucceeded?.Invoke(successCount == totalCount);
            if (successCount == totalCount)
            {
                Logger.Log($"複数対象圧縮完了: {successCount}/{totalCount}個の圧縮に成功");

                if (closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                return true;
            }
            Logger.Log($"複数対象圧縮完了: {successCount}成功, {totalCount - successCount}失敗");

            if (closeWindowOnCompletion)
            {
                progressWindow?.CloseSafe();
            }
            return successCount > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogException("複数対象圧縮処理でエラーが発生", ex);
            if (closeWindowOnCompletion)
            {
                progressWindow?.CloseSafe();
            }
            await UiDispatcherImpl.InvokeAsync(() => MessageServiceImpl.ShowError(App.Text("Error.DuringCompression", ex.Message)));

            return false;
        }
        finally
        {
            batchPasswordForCleanup?.Dispose();
        }
    }

    /// <summary>既存出力を退避した直後（配置の直前）に割り込むテスト用の差し替え口。引数は最終パス。</summary>
    internal static Action<string>? AfterOutputBackupForTest { get; set; }

    /// <summary>同じ入力が複数回渡されても出力が1つになるように、フルパス（大文字小文字は無視）の重複を除く。</summary>
    private static string[] DistinctSources(string[] sourcePaths)
        => [.. sourcePaths.DistinctBy(
            path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// 既存の出力を置き換えると圧縮する対象を失う組み合わせを、上書き確認の前に失敗にする。
    /// 出力と重なる場所は走査から外れるため、置き換えた後は書庫にもディスクにも中身が残らない。
    /// </summary>
    /// <param name="outputPath">既に存在する最終パス。</param>
    /// <param name="archivedPaths">この書庫に入る対象。直接指定したファイルは出力と同じパスでも書庫に入るため、置き換えを許す。</param>
    /// <param name="allSourcePaths">同時に圧縮する全対象。</param>
    private static void EnsureOutputDoesNotReplaceSources(
        string outputPath, IReadOnlyList<string> archivedPaths, IReadOnlyList<string> allSourcePaths)
    {
        var replacesFolder = Directory.Exists(outputPath);
        foreach (var sourcePath in replacesFolder ? allSourcePaths : allSourcePaths.Except(archivedPaths))
        {
            if (replacesFolder
                    ? OutputPathIdentity.IsSameOrInside(outputPath, sourcePath) || OutputPathIdentity.IsSameOrInside(sourcePath, outputPath)
                    : OutputPathIdentity.IsSameLocation(outputPath, sourcePath))
            {
                Logger.Log($"圧縮上書き: 圧縮する対象と重なる出力の置き換えを拒否: {outputPath}", LogLevel.Warning);
                throw new InvalidOperationException(App.Text("Error.OutputReplacesSource", outputPath));
            }
        }
    }

    /// <summary>
    /// 出力と同じパスの対象が、除外・選択・読み取り失敗で書庫に入らないなら失敗にする。置き換えると中身が残らないため。
    /// </summary>
    /// <param name="outputPath">既に存在する最終パス。</param>
    /// <param name="sourcePaths">まとめる全対象。</param>
    /// <param name="resolvedFiles">書庫へ入れると決めた項目。</param>
    /// <param name="skippedCount">書庫へ入れる途中で読めずに飛ばした件数。どの項目かは区別できないため、1件でもあれば失敗に倒す。</param>
    private static void EnsureSourceAtOutputIsArchived(
        string outputPath, string[] sourcePaths, List<(string fullPath, string relativePath)> resolvedFiles, int skippedCount = 0)
    {
        // フォルダー番号は複製したディスクどうしで一致しうる。置き換えを許すのは、実パスかサイズと更新日時も一致するときだけにする。
        bool IsOutputItself(string path)
        {
            if (string.Equals(OutputPathIdentity.GetCanonicalPath(path), OutputPathIdentity.GetCanonicalPath(outputPath),
                    StringComparison.OrdinalIgnoreCase))
                return true;
            var (file, output) = (new FileInfo(path), new FileInfo(outputPath));
            return file.Exists && output.Exists && file.Length == output.Length && file.LastWriteTimeUtc == output.LastWriteTimeUtc;
        }

        var sources = sourcePaths.Where(path => OutputPathIdentity.IsSameLocation(path, outputPath))
            .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sources.Count == 0
            || (skippedCount == 0 && resolvedFiles.Exists(file =>
                sources.Contains(Path.GetFullPath(file.fullPath)) && IsOutputItself(file.fullPath))))
            return;
        Logger.Log($"まとめ圧縮上書き: 書庫に入らない対象の置き換えを拒否: {outputPath}", LogLevel.Warning);
        throw new InvalidOperationException(App.Text("Error.OutputReplacesSource", outputPath));
    }

    /// <summary>
    /// 圧縮に成功した一時出力を最終パスへ配置する。既存の出力があるときは、成功して初めて破壊する atomic swap にする。
    /// 既存対象（ファイルまたはフォルダー）をバックアップへ退避してから配置し、失敗したら最終パスが空いている場合に退避を戻す。
    /// 単体圧縮とまとめ圧縮で同じ契約を共有する。
    /// </summary>
    /// <param name="tempPath">圧縮済みの一時出力（<see cref="CompressionOutputRegistry.Plan.TemporaryPath"/>）。</param>
    /// <param name="outputPath">最終パス。</param>
    /// <param name="outputPlan">退避先（<see cref="CompressionOutputRegistry.Plan.BackupPath"/>）を持つ計画。</param>
    /// <param name="targetExists">処理開始時点で最終パスに何かが存在していたか。</param>
    /// <param name="logLabel">ログ文言の種別（「圧縮」または「まとめ圧縮」）。</param>
    /// <exception cref="InvalidOperationException">入れ替えに失敗したとき（ファイルロックとして報告する）。</exception>
    /// <exception cref="RetainedBackupException">入れ替えに失敗し、元の出力を戻せなかったとき。</exception>
    private static void CommitStagedOutput(
        string tempPath, string outputPath, CompressionOutputRegistry.Plan outputPlan, bool targetExists, string logLabel)
    {
        static void MoveOutput(string source, string destination) => LockedFileRetryPolicy.Execute(() =>
        {
            if (Directory.Exists(source))
                Directory.Move(source, destination);
            else
                File.Move(source, destination);
        }, source);

        static void DeleteOutput(string path) => LockedFileRetryPolicy.Execute(() =>
        {
            if (File.Exists(path))
            {
                ArchiveExtractor.RemoveReadOnlyAttributes(path);
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                TempCleanup.DeleteDirectorySafely(path);
            }
        }, path);

        if (!targetExists)
        {
            MoveOutput(tempPath, outputPath);
            return;
        }

        string? backupPath = null;
        string? retainedBackup = null;
        try
        {
            var backupCandidate = outputPlan.BackupPath;
            if (Directory.Exists(outputPath) || File.Exists(outputPath))
            {
                try
                {
                    MoveOutput(outputPath, backupCandidate);
                }
                catch when (Path.Exists(backupCandidate))
                {
                    backupPath = backupCandidate;
                    throw;
                }
                backupPath = backupCandidate;
            }
            AfterOutputBackupForTest?.Invoke(outputPath);
            MoveOutput(tempPath, outputPath);
            try
            {
                if (backupPath is not null) DeleteOutput(backupPath);
            }
            catch (Exception cleanupEx)
            {
                Logger.Log($"バックアップ削除に失敗 (圧縮成功): {backupPath} ({cleanupEx.Message})", LogLevel.Warning);
            }
            Logger.Log($"既存対象を{logLabel}成功後に置き換えました: {outputPath}");
        }
        catch (Exception ex)
        {
            Logger.Log($"{logLabel} atomic swap 失敗: {tempPath} -> {outputPath} ({ex.Message})", LogLevel.Warning);
            try
            {
                if (backupPath is not null)
                {
                    if (!Path.Exists(outputPath))
                    {
                        MoveOutput(backupPath, outputPath);
                    }
                    else
                    {
                        retainedBackup = backupPath;
                        Logger.Log($"バックアップ復元不能: outputPath に別の項目があるため、bak={backupPath} を維持", LogLevel.Error);
                    }
                }
            }
            catch (Exception restoreEx)
            {
                if (!Path.Exists(outputPath) || Path.Exists(backupPath))
                {
                    retainedBackup = backupPath;
                    Logger.Log($"バックアップ復元失敗: {backupPath} -> {outputPath} ({restoreEx.Message})", LogLevel.Error);
                }
                else
                {
                    Logger.Log($"バックアップから復元しました（例外の後に確認）: {backupPath} -> {outputPath} ({restoreEx.Message})", LogLevel.Warning);
                }
            }
            var failure = new InvalidOperationException(App.Text("Error.FileLocked", Path.GetFileName(outputPath)), ex);
            if (retainedBackup is not null)
                throw new RetainedBackupException(failure, [retainedBackup]);
            throw failure;
        }
    }

    /// <summary>
    /// 複数のファイル・フォルダを1つのアーカイブにまとめて圧縮する
    /// </summary>
    /// <param name="sourcePaths">圧縮する対象のパスの配列</param>
    /// <param name="outputDir">出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <param name="format">圧縮形式</param>
    /// <param name="progressWindow">進行状況ウィンドウ</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="closeWindowOnCompletion">完了時に進捗ウィンドウを閉じるかどうか</param>
    /// <returns>処理が成功した場合はtrue</returns>
    public static async Task<bool> CompressMergedAsync(string[] sourcePaths, string outputDir, bool outputToSameDirectory, string format, ProgressWindow? progressWindow, CancellationToken cancellationToken = default, bool closeWindowOnCompletion = true)
    {
        if (sourcePaths.Length == 0) return false;

        Logger.Log($"まとめ圧縮開始: {sourcePaths.Length}個の対象を1つのアーカイブに圧縮、形式={format}");

        if (!ArchiveCompressor.WritableFormats.Contains(format))
        {
            Logger.Log($"サポートされていない圧縮形式です: {format}");
            if (closeWindowOnCompletion) progressWindow?.CloseSafe();
            await MessageServiceImpl.ShowError(App.Text("Error.UnsupportedCompression", format));
            return false;
        }

        sourcePaths = DistinctSources(sourcePaths);

        var baseDir = outputToSameDirectory
            ? ArchiveCompressor.GetSourceDirectory(sourcePaths[0])
            : outputDir;

        var outputPath = ArchiveCompressor.GetCompressedFileName(sourcePaths[0], format, baseDir);

        using var linkedCts = progressWindow != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, progressWindow.GetCancellationToken())
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var actualCancellationToken = linkedCts.Token;

        var outputPlan = CompressionOutputRegistry.Plan.Create(outputPath);
        using var outputRegistration = CompressionOutputRegistry.Register([outputPlan], actualCancellationToken);
        using var destinationGate = await ExtractionDestinationGate.EnterAsync(outputPath, actualCancellationToken);
        using var outputGate = await CrossProcessResourceGate.EnterAsync(outputPath, actualCancellationToken);
        var targetExists = File.Exists(outputPath) || Directory.Exists(outputPath);
        var tempMergedOutputPath = outputPlan.TemporaryPath;

        return await Task.Run(async () =>
        {
            PasswordResolutionState? mergedPasswordForCleanup = null;
            try
            {
                var settings = SettingsManager.Instance.CreateSnapshot();

                if (targetExists)
                {
                    EnsureOutputDoesNotReplaceSources(outputPath, sourcePaths, sourcePaths);
                    var canOverwrite = await ConflictDialogImpl.CanOverwriteFromBackgroundAsync(sourcePaths, outputPath, progressWindow, actualCancellationToken);
                    if (!canOverwrite)
                    {
                        Logger.Log("ユーザーがまとめ圧縮をキャンセルしました");
                        return false;
                    }
                }

                var mergedPasswordState = await TryResolveCompressionPasswordAsync(
                    settings, Path.GetFileName(outputPath), progressWindow, actualCancellationToken, format);
                if (mergedPasswordState is null)
                {
                    Logger.Log("まとめ圧縮: ユーザーがパスワード入力をキャンセルしました");
                    return false;
                }
                mergedPasswordForCleanup = mergedPasswordState;

                if (targetExists && PathValidator.IsProtectedDirectory(outputPath))
                {
                    Logger.Log($"まとめ圧縮上書き: 保護されたパスへの削除を拒否: {outputPath}", LogLevel.Warning);
                    throw new InvalidOperationException(App.Text("Error.ProtectedDirectory", outputPath));
                }

                outputPlan.Prepare();

                IProgress<ProgressInfo> progress = new Progress<ProgressInfo>(info =>
                    ArchiveProgressHelper.DispatchProgress(progressWindow, info));

                var lhaignoreLines = LhaignoreFile.ReadLines();
                var ignoreMatcher = GitignoreMatcher.Compile(lhaignoreLines);
                var scanFailures = new ArchiveCompressor.ScanFailureCounter();
                progress.Report(new ProgressInfo(App.Text("Progress.ScanningFiles", 0)));
                var scannedFiles = await ArchiveCompressor.ScanSourceFiles(
                    sourcePaths.ToList(), ignoreMatcher, actualCancellationToken,
                    dirModeOverride: settings.DirectoryStructureMode,
                    normalizeUnicodeOverride: settings.NormalizeUnicodeFileNames,
                    includeHiddenAndSystemEntriesOverride: settings.IncludeHiddenAndSystemEntries,
                    respectNestedGitignore: settings.RespectNestedGitignore,
                    globalIgnoreLines: lhaignoreLines,
                    sourceIgnoreFileNames: settings.SourceIgnoreFileNames,
                    progress: progress,
                    scanFailures: scanFailures);
                ThrowIfNothingWasReadable(scannedFiles, scanFailures);

                var conflicts = ArchiveCompressor.DetectConflicts(scannedFiles);
                List<(string fullPath, string relativePath)> resolvedFiles;

                if (conflicts.Count > 0)
                {
                    Logger.Log($"ファイル名の衝突を検出: {conflicts.Count}グループ");

                    var (result, selectedFiles) = await ConflictDialogImpl.ShowFromBackgroundAsync(
                        conflicts, progressWindow, isTwoPane: false, actualCancellationToken);
                    if (result == Models.FileConflictResult.Cancel)
                    {
                        Logger.Log("ユーザーが競合解決をキャンセルしました");
                        return false;
                    }

                    resolvedFiles = ConflictNameResolver.MergeCompressionSelection(scannedFiles, conflicts, selectedFiles);
                }
                else
                {
                    resolvedFiles = scannedFiles;
                }

                if (resolvedFiles.Count == 0)
                {
                    Logger.Log("まとめ圧縮: 解決済みファイルが0件のためスキップ");
                    await NotifyNothingToCompressAsync(closeWindowOnCompletion ? progressWindow : null);
                    return false;
                }
                if (targetExists)
                    EnsureSourceAtOutputIsArchived(outputPath, sourcePaths, resolvedFiles);
                resolvedFiles = ConflictNameResolver.NumberFilesNamedLikeFolders(resolvedFiles);

                var estimatedMergeSize = DiskSpaceChecker.GetTotalFileSize(
                    resolvedFiles
                        .Where(f => !f.relativePath.EndsWith("/", StringComparison.Ordinal))
                        .Select(f => f.fullPath));
                if (estimatedMergeSize != 0)
                {
                    var hasSpace = await EnsureDiskSpaceAsyncImpl(
                        outputPath, estimatedMergeSize, progressWindow, actualCancellationToken);
                    if (!hasSpace)
                        throw new OperationCanceledException(App.Text("Error.DiskSpaceCancelled"));
                }

                var parsedFormat = ArchiveCompressor.ParseFormat(format);
                var skippedCount = await ArchiveCompressor.CompressFilesCoreAsync(
                    sourcePaths, tempMergedOutputPath, parsedFormat, progress, actualCancellationToken,
                    resolvedFiles, settingsOverride: settings,
                    password: mergedPasswordState.Password, encryptFileNames: mergedPasswordState.EncryptFileNames);
                var inaccessibleSkipped = skippedCount + scanFailures.Count;
                if (targetExists)
                    EnsureSourceAtOutputIsArchived(outputPath, sourcePaths, resolvedFiles, skippedCount);

                CommitStagedOutput(tempMergedOutputPath, outputPath, outputPlan, targetExists, "まとめ圧縮");
                Logger.Log($"まとめ圧縮完了: {outputPath}（{resolvedFiles.Count}個のファイル）");

                if (mergedPasswordState.Password is not null && inaccessibleSkipped > 0)
                {
                    if (closeWindowOnCompletion)
                        progressWindow?.CloseSafe();
                    await UiDispatcherImpl.InvokeAsync(() =>
                        MessageServiceImpl.ShowError(
                            App.Text("Notify.PartialSkipWithPassword", inaccessibleSkipped),
                            Path.GetFileName(outputPath)));
                }

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogException("まとめ圧縮でエラーが発生", ex);
                if (closeWindowOnCompletion)
                {
                    progressWindow?.CloseSafe();
                }
                await UiDispatcherImpl.InvokeAsync(() =>
                    ShowFailureAsync(ex, FormatCompressionErrorMessage(ex, outputPath)));
                return false;
            }
            finally
            {
                if (closeWindowOnCompletion)
                    progressWindow?.CloseSafe();
                mergedPasswordForCleanup?.Dispose();
                outputPlan.Cleanup();
            }
        }, actualCancellationToken);
    }

    /// <summary>走査で1件も得られず、読めない対象があったなら失敗として知らせる。</summary>
    /// <exception cref="InvalidOperationException">走査結果が0件で、1件以上の対象を読めなかったとき。</exception>
    private static void ThrowIfNothingWasReadable(
        List<(string fullPath, string relativePath)> scannedFiles, ArchiveCompressor.ScanFailureCounter scanFailures)
    {
        if (scannedFiles.Count == 0 && scanFailures.Count > 0)
            throw new InvalidOperationException(App.Text("Error.AllSourcesInaccessible"));
    }

    /// <summary>
    /// 圧縮対象が 0 件になりアーカイブを作成しなかったことを通知する。
    /// 進捗ウィンドウを先に閉じ、ダイアログの背面隠れを防ぐ。
    /// </summary>
    /// <param name="windowToClose">先に閉じる進捗ウィンドウ（閉じない場合は null）。</param>
    private static async Task NotifyNothingToCompressAsync(ProgressWindow? windowToClose)
    {
        windowToClose?.CloseSafe();
        await UiDispatcherImpl.InvokeAsync(() =>
            MessageServiceImpl.ShowInfo(App.Text("Notify.NothingToCompress")));
    }

    /// <summary>失敗を表示する。退避先を含むときは、全体取消でも閉じない案内にする。</summary>
    private static Task ShowFailureAsync(Exception ex, string message, string? title = null)
        => ex is RetainedBackupException
            ? MessageService.ShowRetainedLocationsAsync(() => MessageServiceImpl.ShowError(message, title))
            : MessageServiceImpl.ShowError(message, title);

    /// <summary>圧縮時の例外を、利用者が対処できる分類と詳細へ整形する。</summary>
    internal static string FormatCompressionErrorMessage(Exception ex, string outputPath)
    {
        if (ex is RetainedBackupException retained)
            return retained.AppendLocations(FormatCompressionErrorMessage(retained.InnerException!, outputPath));
        if (ex is not LzhArchiveNativeException lzhException)
            return App.Text("Error.DuringCompression", ex.Message);

        var errorInfo = ArchiveErrorHandler.AnalyzeLzhCreateError(lzhException, outputPath);
        var detail = string.Join(
            Environment.NewLine,
            new[] { errorInfo.Message, errorInfo.Details, errorInfo.RecommendedAction }
                .Where(static value => !string.IsNullOrWhiteSpace(value)));
        return App.Text("Error.DuringCompression", detail);
    }
}
