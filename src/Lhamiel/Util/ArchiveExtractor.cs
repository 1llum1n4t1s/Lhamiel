using Avalonia.Controls;
using Cube.FileSystem.SevenZip;
using System.Runtime.ExceptionServices;
using System.Security;
using LzhArchiveEntry = Kagayoi.UnLhaRe.ArchiveEntry;
using LzhArchiveNativeException = Kagayoi.UnLhaRe.ArchiveNativeException;
using LzhArchiveProgress = Kagayoi.UnLhaRe.ArchiveProgress;
using LzhArchiveProgressPhase = Kagayoi.UnLhaRe.ArchiveProgressPhase;
namespace Lhamiel.Util;

/// <summary>
/// アーカイブ展開機能
/// </summary>
public static class ArchiveExtractor
{
    private const string FallbackArchiveBaseName = "archive";
    internal const string SelfExtractingExecutableExtension = ".exe";

    /// <summary>
    /// 定数: サポートされている展開形式の一覧
    /// </summary>
    internal static readonly HashSet<string> SupportedExtensions = new(
        ArchiveFormatConstants.SupportedArchiveFormats.Select(static format => "." + format.Extension),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 無視するシステムディレクトリ名（展開時の構造解析・圧縮時の除外で共用）
    /// </summary>
    internal static readonly HashSet<string> IgnoredSystemDirectories = new(StringComparer.OrdinalIgnoreCase) { "__MACOSX" };

    /// <summary>
    /// 無視するシステムファイル名（展開時の構造解析・圧縮時の除外で共用）
    /// </summary>
    internal static readonly HashSet<string> IgnoredSystemFiles = new(StringComparer.OrdinalIgnoreCase) { "desktop.ini", "Thumbs.db", ".DS_Store" };

    /// <summary>展開フィルタ用の統合済みシステム名配列（static で1回だけ生成）</summary>
    private static readonly string[] FilterNames = [.. IgnoredSystemDirectories, .. IgnoredSystemFiles];

    /// <summary>
    /// 圧縮のみの拡張子（単体ではアーカイブでない）。.tar と組み合わせた複合拡張子のみ2段除去する。
    /// 定義は <see cref="ArchiveFormatConstants.CompressionOnlyExtensions"/> を参照する（DRY 統合）。
    /// </summary>
    private static HashSet<string> CompressionOnlyExtensions => ArchiveFormatConstants.CompressionOnlyExtensions;

    /// <summary>
    /// アーカイブファイル名から拡張子を除去したベース名を返す。
    /// 複合コンテナ（.tar.gz, .tar.xz 等）は両方除去し、それ以外は最外の拡張子のみ除去する。
    /// 例: "foo.tar.gz" → "foo", "project.zip" → "project", "foo.rar.zip" → "foo.rar"
    /// </summary>
    internal static string GetArchiveBaseName(string filePath)
    {
        var name = Path.GetFileName(filePath);
        var ext = Path.GetExtension(name);
        if (!string.IsNullOrEmpty(ext)
            && (SupportedExtensions.Contains(ext)
                || string.Equals(ext, SelfExtractingExecutableExtension, StringComparison.OrdinalIgnoreCase)))
        {
            name = Path.GetFileNameWithoutExtension(name);

            if (CompressionOnlyExtensions.Contains(ext))
            {
                var innerExt = Path.GetExtension(name);
                if (string.Equals(innerExt, ".tar", StringComparison.OrdinalIgnoreCase))
                {
                    name = Path.GetFileNameWithoutExtension(name);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.EndsWith('.')
            || name.EndsWith(' ')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || PathValidator.IsReservedDeviceName(name))
        {
            return FallbackArchiveBaseName;
        }

        return name;
    }

    /// <summary>
    /// 基準ディレクトリの直下に、安全なアーカイブ名フォルダを解決する。
    /// </summary>
    internal static string ResolveArchiveOutputDirectory(string baseDirectory, string archivePath)
    {
        var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        var outputPath = Path.GetFullPath(Path.Combine(normalizedBase, GetArchiveBaseName(archivePath)));
        var basePrefix = Path.EndsInDirectorySeparator(normalizedBase)
            ? normalizedBase
            : normalizedBase + Path.DirectorySeparatorChar;

        if (string.Equals(outputPath, normalizedBase, StringComparison.OrdinalIgnoreCase)
            || !outputPath.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException($"Archive output path escaped its base directory: {outputPath}");
        }

        return outputPath;
    }

    /// <summary>
    /// 指定されたファイルがサポートされているアーカイブ形式かどうかを確認する
    /// </summary>
    /// <param name="filePath">確認するファイルのパス</param>
    /// <returns>サポートされている形式の場合はtrue、そうでなければfalse</returns>
    public static bool IsSupportedArchiveType(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return SupportedExtensions.Contains(extension);
    }

    /// <summary>LHA/LZH 拡張子を UnLhaRe 経路へ振り分ける。</summary>
    internal static bool IsLzhArchivePath(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        return extension.Equals(".lzh", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".lha", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 展開直通ルートで受け付ける入力かを判定する。
    /// 通常の対応形式に加え、7z.dll が内部形式を判定できる自己展開形式 EXE を許可する。
    /// </summary>
    internal static bool IsSupportedDirectExtractionType(string filePath) =>
        IsSupportedArchiveType(filePath)
        || string.Equals(
            Path.GetExtension(filePath),
            SelfExtractingExecutableExtension,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 指定されたパス一覧がすべてサポート対象のアーカイブファイルかどうかを判定する。
    /// フォルダや非アーカイブファイルが1つでも含まれていればfalseを返す。
    /// </summary>
    public static bool AreAllSupportedArchives(IEnumerable<string> paths)
    {
        return paths.All(p => File.Exists(p) && IsSupportedArchiveType(p));
    }

    /// <summary>
    /// 基準となる出力ディレクトリを取得（アーカイブ名フォルダを含まない）
    /// </summary>
    /// <param name="archivePath">アーカイブファイルのパス</param>
    /// <param name="defaultOutputDir">デフォルトの出力ディレクトリ</param>
    /// <param name="outputToSameDirectory">同じディレクトリに出力するかどうか</param>
    /// <returns>基準となる出力ディレクトリのパス</returns>
    public static string GetBaseOutputDirectory(string archivePath, string defaultOutputDir, bool outputToSameDirectory = false)
    {
        var directory = Path.GetDirectoryName(archivePath) ?? "";
        var baseDirectory = outputToSameDirectory ? directory : defaultOutputDir;

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = string.IsNullOrWhiteSpace(defaultOutputDir) ? directory : defaultOutputDir;
        }
        return baseDirectory;
    }

    /// <summary>
    /// アーカイブの先頭2階層の解析結果を保持するデータ構造。
    /// record にすることで <c>with</c> 式による部分コピーを可能にし、プロパティ追加時の
    /// コピー漏れバグ（各呼び出し側で全プロパティを列挙するパターン）を防ぐ。
    /// </summary>
    public record ArchiveStructureInfo
    {
        /// <summary>
        /// フォルダ作成をスキップすべきか。
        /// ルートフォルダがアーカイブ名と一致する場合、フォルダを作成すると二重ネストになるためスキップする。
        /// </summary>
        public bool ShouldSkipFolderCreation { get; init; }

        /// <summary>
        /// ルートレベルが単一アイテムの場合、その名前（上書き確認パス精密化用）
        /// </summary>
        public string? SingleRootItemName { get; init; }

        /// <summary>
        /// 展開時に使われた <c>CreateArchiveNameFolder</c> 設定のスナップショット値。
        /// 展開中にユーザーが設定を変更しても、完了後の「開くフォルダ」決定と矛盾しないよう
        /// <see cref="FolderOpener.OpenExtractionResultAsync"/> はここの値を最優先する。
        /// null の場合は呼び出し側が操作の設定スナップショットから渡した値が使われる（現在設定は読み直さない）。
        /// </summary>
        public bool? CapturedCreateArchiveNameFolder { get; init; }

        /// <summary>
        /// アーカイブ内の非圧縮サイズ合計（バイト）。<see cref="GetArchiveStructureInfo"/> が
        /// reader.Items を走査するついでに計算するため、別途 <c>DiskSpaceChecker.GetArchiveUncompressedSize</c>
        /// を呼ぶ必要はない。-1 の場合は未計算（取得失敗または旧経路）。
        /// </summary>
        public long TotalUncompressedSize { get; init; } = -1;

        /// <summary>
        /// ルートレベルの全アイテム名。MotW 伝播で multi-root アーカイブの各アイテムに個別適用するために使用。
        /// </summary>
        public IReadOnlyList<string> RootItemNames { get; init; } = [];

        /// <summary>
        /// アーカイブを開けず構造を解析できなかったことを示す (codex P2 #3384706128)。
        /// 7z のヘッダ暗号化 (he=on) はパスワード無しだと ctor が SevenZipException (IsNotArc) を
        /// 投げ、7z.dll 自体が「暗号化ヘッダ」と「破損」を区別できない (実機確認済み)。
        /// 呼び出し側 (ArchiveProcessor) はこのフラグ + 拡張子 (7z/rar) でパスワード再試行を判断する。
        /// </summary>
        public bool OpenFailed { get; init; }

        /// <summary><see cref="OpenFailed"/> の原因となった形式・暗号由来の例外。</summary>
        internal ExceptionDispatchInfo? OpenError { get; init; }

        /// <summary>自己展開 EXE の構造解析で決まった形式。同じ操作の展開で使う。それ以外は null。</summary>
        public Format? ContainerFormat { get; init; }

        /// <summary>実際に開いた形式。LZH と解析できなかったものは null。</summary>
        internal Format? DetectedFormat { get; init; }
    }

    /// <summary>
    /// アーカイブの構造を一度の解析で取得する
    /// </summary>
    /// <param name="archivePath">アーカイブファイルのパス</param>
    /// <param name="password">ヘッダ暗号化 (he=on) アーカイブを開くためのパスワード (通常は null)</param>
    /// <param name="cancellationToken">LZH の一覧取得を中止するためのトークン</param>
    /// <returns>解析結果を格納したArchiveStructureInfo</returns>
    public static ArchiveStructureInfo GetArchiveStructureInfo(
        string archivePath,
        string? password = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(archivePath))
        {
            return new ArchiveStructureInfo();
        }

        try
        {
            if (IsLzhArchivePath(archivePath))
                return GetLzhArchiveStructureInfo(archivePath, cancellationToken);

            using var nativeGate = NativeArchiveGate.Enter(cancellationToken);
            using var reader = OpenArchiveReaderWithRetry(archivePath, password);
            var structure = ParseArchiveRootLevel(reader);

            var rootFolders = structure.RootFolders;
            var rootFiles = structure.RootFiles;

            var allRootItems = new HashSet<string>(rootFolders, StringComparer.OrdinalIgnoreCase);
            allRootItems.UnionWith(rootFiles);
            var hasSingleRootItem = allRootItems.Count == 1;
            var singleRootItemName = hasSingleRootItem ? allRootItems.FirstOrDefault() : null;

            var archiveName = GetArchiveBaseName(archivePath);

            var shouldSkipFolderCreation = rootFolders.Count == 1 && rootFiles.Count == 0 &&
                string.Equals(rootFolders.First(), archiveName, StringComparison.OrdinalIgnoreCase);

            if (shouldSkipFolderCreation)
                Logger.Log($"アーカイブ名と一致するルートフォルダを検出（フォルダ作成スキップ）: {rootFolders.First()}");

            return new ArchiveStructureInfo
            {
                ShouldSkipFolderCreation = shouldSkipFolderCreation,
                SingleRootItemName = singleRootItemName,
                TotalUncompressedSize = ResolveTotalSize(reader.Format, structure.TotalUncompressedSize),
                RootItemNames = [.. allRootItems],
                ContainerFormat = IsSupportedArchiveType(archivePath) ? null : reader.Format,
                DetectedFormat = reader.Format
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LzhArchiveNativeException) when (IsLzhArchivePath(archivePath))
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log(password is null
                ? $"アーカイブ構造解析エラー: {ex.Message}"
                : $"アーカイブ構造解析エラー (パスワード付き再解析): {ex.GetType().Name} (HResult=0x{ex.HResult:X8})");

            if (FindIoFailure(ex) is { } ioFailure)
                ExceptionDispatchInfo.Throw(ioFailure);

            return new ArchiveStructureInfo { OpenFailed = true, OpenError = ExceptionDispatchInfo.Capture(ex) };
        }
    }

    /// <summary>
    /// 形式・暗号ではなく I/O に起因する失敗なら、その例外を返す。
    /// <see cref="SevenZipException"/> と <see cref="EncryptionException"/> も IOException の派生なので除いて判定する。
    /// </summary>
    private static Exception? FindIoFailure(Exception ex)
    {
        static bool IsIo(Exception e) =>
            e.HResult is WindowsHResults.ErrorSharingViolation or WindowsHResults.ErrorLockViolation
            || e is UnauthorizedAccessException
            || e is IOException and not (SevenZipException or EncryptionException);

        if (ex.InnerException is { } inner && IsIo(inner))
            return inner;
        return IsIo(ex) ? ex : null;
    }

    /// <summary>
    /// アーカイブの先頭2階層の解析結果を保持する内部データ構造
    /// </summary>
    private class ArchiveStructure
    {
        /// <summary>
        /// プロパティ: ルートレベルのフォルダ名のセット
        /// </summary>
        public HashSet<string> RootFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// プロパティ: ルートレベルのファイル名のセット
        /// </summary>
        public HashSet<string> RootFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 非圧縮サイズ合計（バイト）。reader.Items のループで同時集計する。
        /// </summary>
        public long TotalUncompressedSize { get; set; }
    }

    private const string TempDirPrefix = "Lhamiel_";

    /// <summary>
    /// 一時ディレクトリを作成する。suffixで用途を区別する。
    /// </summary>
    internal static string CreateTempDirectory(string suffix, string? basePath = null)
    {
        var dir = Path.Combine(basePath ?? Path.GetTempPath(), $"{TempDirPrefix}{suffix}_{Guid.NewGuid():N}");
        if (!RegisterTempDirectoryImpl(dir))
            throw new InvalidOperationException(App.Text("Error.PreparationFailed"));
        var missingParents = new List<string>();
        for (var parent = Path.GetDirectoryName(dir);
             !string.IsNullOrEmpty(parent) && !Directory.Exists(parent);
             parent = Path.GetDirectoryName(parent))
            missingParents.Add(parent);
        var createdParents = new List<string>();
        try
        {
            for (var index = missingParents.Count - 1; index >= 0; index--)
            {
                if (NativeMethods.CreateDirectoryW(PathValidator.EnsureLongPathPrefix(missingParents[index]), 0))
                    createdParents.Insert(0, missingParents[index]);
            }
            Directory.CreateDirectory(dir);
        }
        catch
        {
            foreach (var parent in createdParents)
            {
                try { Directory.Delete(parent); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            TempCleanup.UnregisterTrackedDirectory(dir);
            throw;
        }
        return dir;
    }

    /// <summary>一時ディレクトリの追跡登録。テストで登録の失敗を再現するための差し替え口。</summary>
    internal static Func<string, bool> RegisterTempDirectoryImpl { get; set; }
        = path => TempCleanup.RegisterTrackedDirectory(path);

    /// <summary>一時ディレクトリの置き場所を決めるときのボリューム判定。テスト用の差し替え口。</summary>
    internal static Func<string, string?> ExtractionVolumeKeyImpl { get; set; } = DiskSpaceChecker.GetVolumeKey;

    /// <summary>
    /// 一時ディレクトリを置く場所の候補を、優先順に返す（どれも使えなければ %TEMP%）。
    /// </summary>
    /// <remarks>
    /// 展開先のボリュームを GUID で特定できない（ネットワーク共有など）ときは、展開先の中を先にする。
    /// 共有内のマウントは親と同じに見えても別ボリュームのことがある。
    /// </remarks>
    /// <param name="outputPath">最終展開先</param>
    /// <param name="canUseOutput">展開先が実在のフォルダーか</param>
    /// <param name="volumeKey">パスが書き込まれるボリュームの識別子</param>
    internal static IReadOnlyList<string> GetExtractionTempBaseCandidates(
        string outputPath, bool canUseOutput, Func<string, string?> volumeKey)
    {
        var candidates = new List<string>(2);
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(outputPath));
        if (!string.IsNullOrEmpty(parent)
            && (!canUseOutput || DiskSpaceChecker.IsSameVolume(volumeKey(parent), volumeKey(outputPath))))
            candidates.Add(parent);
        if (canUseOutput)
        {
            var identified = volumeKey(outputPath)?.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) == true;
            candidates.Insert(identified ? candidates.Count : 0, outputPath);
        }
        return candidates;
    }

    /// <summary>
    /// 展開用の一時ディレクトリを、最終展開先と同じボリュームに作成する。
    /// </summary>
    /// <remarks>
    /// 中身は <see cref="MoveDirectoryContents"/> で展開先へ移動する。<see cref="Directory.Move"/> は
    /// 別ボリュームへは移動できないため、%TEMP% が別ボリュームになる場合は展開を始める前に失敗させる。
    /// </remarks>
    private static string CreateExtractionTempDirectory(string outputPath)
    {
        var canUseOutput = Directory.Exists(outputPath);
        foreach (var baseDir in GetExtractionTempBaseCandidates(outputPath, canUseOutput, ExtractionVolumeKeyImpl))
        {
            try
            {
                return CreateTempDirectory("Extract", baseDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"出力ボリュームへの一時ディレクトリ作成に失敗: {baseDir}, {ex.Message}", LogLevel.Warning);
            }
        }

        var fallback = CreateTempDirectory("Extract");
        if (DiskSpaceChecker.IsSameVolume(ExtractionVolumeKeyImpl(fallback), ExtractionVolumeKeyImpl(outputPath)))
            return fallback;

        Directory.Delete(fallback);
        TempCleanup.UnregisterTrackedDirectory(fallback);
        Logger.Log($"展開先と同じボリュームに一時ディレクトリを作成できません: {outputPath}", LogLevel.Warning);
        throw new InvalidOperationException(App.Text("Error.PreparationFailed"));
    }

    /// <summary>
    /// ディレクトリの直下の全アイテム（サブディレクトリ・ファイル）を宛先に移動する
    /// </summary>
    /// <remarks><c>directories</c>（親が先）と <c>files</c> は、検査済みの <c>sourceDir</c> 配下の全項目。</remarks>
    private static void MoveDirectoryContents(
        string sourceDir, string destDir, IReadOnlyList<string> directories, IReadOnlyList<string> files,
        List<string> placed, List<string> createdDirectories)
    {
        string RootOf(string path)
        {
            var relative = Path.GetRelativePath(sourceDir, path);
            var separator = relative.IndexOf(Path.DirectorySeparatorChar);
            return separator < 0 ? relative : relative[..separator];
        }
        string Moved(string path) => Path.Combine(destDir, Path.GetRelativePath(sourceDir, path));

        var directoriesByRoot = directories.ToLookup(RootOf, StringComparer.OrdinalIgnoreCase);
        var filesByRoot = files.ToLookup(RootOf, StringComparer.OrdinalIgnoreCase);

        foreach (var group in directoriesByRoot)
        {
            var dir = Path.Combine(sourceDir, group.Key);
            var destination = Path.Combine(destDir, group.Key);
            ValidateExtractionDestinationPath(destDir, destination);
            MoveWithRetry(() => Directory.Move(dir, destination), dir);
            createdDirectories.AddRange(group.Select(Moved));
            placed.AddRange(filesByRoot[group.Key].Select(Moved));
            AfterDirectoryMovedForTest?.Invoke(destination);
        }
        foreach (var file in files.Where(file => !directoriesByRoot.Contains(RootOf(file))))
        {
            var destination = Path.Combine(destDir, Path.GetFileName(file));
            ValidateExtractionDestinationPath(destDir, destination);
            MoveWithRetry(() => File.Move(file, destination, overwrite: false), file);
            placed.Add(destination);
        }
    }

    /// <summary>展開先への移動の直前に割り込むテスト用の差し替え口。引数は展開先。</summary>
    internal static Action<string>? BeforePublishForTest { get; set; }

    /// <summary>既存の項目を退避した直後に割り込むテスト用の差し替え口。引数は退避元。</summary>
    internal static Action<string>? AfterBackupForTest { get; set; }

    /// <summary>フォルダーを丸ごと移動した直後に割り込むテスト用の差し替え口。引数は移動先。</summary>
    internal static Action<string>? AfterDirectoryMovedForTest { get; set; }

    private static void MoveWithRetry(Action moveAction, string sourcePath)
        => LockedFileRetryPolicy.Execute(moveAction, sourcePath);

    /// <summary>
    /// パス内に無視対象のシステムディレクトリが含まれるかチェック（ゼロアロケーション）
    /// </summary>
    private static bool ContainsIgnoredDirectory(ReadOnlySpan<char> path)
    {
        while (path.Length > 0)
        {
            var sepIndex = path.IndexOfAny('/', '\\');
            var segment = sepIndex < 0 ? path : path[..sepIndex];
            if (segment.Length > 0)
            {
                foreach (var dir in IgnoredSystemDirectories)
                {
                    if (segment.Equals(dir.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            path = sepIndex < 0 ? [] : path[(sepIndex + 1)..];
        }
        return false;
    }

    /// <summary>
    /// アーカイブのルートレベルのフォルダ・ファイルを解析する
    /// </summary>
    private static ArchiveStructure ParseArchiveRootLevel(ArchiveReader reader)
    {
        var structure = new ArchiveStructure();

        foreach (var item in reader.Items)
        {
            if (!item.IsDirectory)
                structure.TotalUncompressedSize += (long)item.Length;

            var path = item.FullName.AsSpan();

            var firstSep = path.IndexOfAny('/', '\\');
            var rootName = (firstSep < 0 ? path : path[..firstSep]).ToString();
            var hasSubPath = firstSep >= 0 && firstSep < path.Length - 1;

            if (rootName.Length == 0) continue;
            if (IgnoredSystemDirectories.Contains(rootName)) continue;

            if (!item.IsDirectory)
            {
                var lastSep = path.LastIndexOfAny('/', '\\');
                var fileName = lastSep < 0 ? rootName : path[(lastSep + 1)..].ToString();
                if (IgnoredSystemFiles.Contains(fileName)) continue;
            }

            if (!hasSubPath && !item.IsDirectory)
                structure.RootFiles.Add(rootName);
            else
                structure.RootFolders.Add(rootName);
        }

        return structure;
    }

    /// <summary>
    /// パス境界チェックに使う OS 依存の文字列比較モード。
    /// Windows は case-insensitive（NTFS 既定）、Linux/macOS は case-sensitive。
    /// 全プラットフォームで <see cref="StringComparison.OrdinalIgnoreCase"/> を使うと
    /// case-sensitive FS で <c>../output/evil</c> 形の traversal を許してしまうため、
    /// 実ファイルシステムの挙動に合わせた比較を採用する。
    /// </summary>
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// パス境界チェック用に <paramref name="basePath"/> を絶対化 + 末尾セパレータ付与した形に正規化する。
    /// エントリ単位のループで繰り返し正規化するコストを避けるため、ループ外で 1 度だけ呼び出すのが想定用途。
    /// </summary>
    internal static string NormalizeBaseDirectory(string basePath) =>
        Path.GetFullPath(basePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        + Path.DirectorySeparatorChar;

    /// <summary>
    /// 明示された出力ルート配下の既存 reparse point をたどる配置・退避・復元を拒否する。
    /// ルート自体とその上位のリンクは利用者が選んだ出力先として許容する。
    /// 検査と操作の間の非協調な外部変更を原子的に防ぐものではない。
    /// </summary>
    internal static void ValidateExtractionDestinationPath(string outputRoot, string destinationPath, bool includeLeaf = false)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
        var destination = Path.GetFullPath(destinationPath);
        if (string.Equals(root, destination, PathComparison))
            return;
        if (!destination.StartsWith(NormalizeBaseDirectory(root), PathComparison))
            throw new SecurityException($"Extraction destination escaped its output root: {destination}");

        var end = includeLeaf ? destination : Path.GetDirectoryName(destination)!;
        var relative = Path.GetRelativePath(root, end);
        if (relative == ".")
            return;

        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new SecurityException($"Reparse point inside extraction destination is not allowed: {current}");
        }
    }

    /// <summary>
    /// <see cref="NormalizeBaseDirectory"/> で事前正規化したベースディレクトリを使って境界チェックを行う。
    /// アーカイブ内エントリをループ走査する場面では、1 回だけ正規化して本メソッドを繰り返し呼ぶことで
    /// <see cref="Path.GetFullPath(string)"/> の繰り返しコストを避けられる。
    /// </summary>
    /// <param name="normalizedBase">末尾セパレータ付きの絶対パス（<see cref="NormalizeBaseDirectory"/> の戻り値）</param>
    /// <param name="entryName">アーカイブ内のエントリ名（攻撃者制御）</param>
    /// <param name="safeFullPath">境界内に収まる結合済み絶対パス</param>
    /// <param name="normalizeUnicode">NFC 正規化を適用するか（呼び出し元の設定スナップショットから渡す）</param>
    internal static bool TryResolveSafeEntryPathFromNormalized(string normalizedBase, string entryName, out string safeFullPath, bool normalizeUnicode = true)
    {
        safeFullPath = string.Empty;
        if (string.IsNullOrEmpty(entryName)) return false;

        if (entryName.StartsWith('/') || entryName.StartsWith('\\')) return false;
        if (Path.IsPathRooted(entryName)) return false;

        if (entryName.Contains(':')) return false;

        var normalized = entryName
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        if (normalizeUnicode && !normalized.IsNormalized(System.Text.NormalizationForm.FormC))
            normalized = normalized.Normalize(System.Text.NormalizationForm.FormC);

        if (ContainsUnsafeWindowsPathSegment(normalized))
            return false;

        try
        {
            var combined = Path.GetFullPath(normalized, normalizedBase);

            if (!combined.StartsWith(normalizedBase, PathComparison) &&
                !string.Equals(combined, normalizedBase.TrimEnd(Path.DirectorySeparatorChar), PathComparison))
            {
                return false;
            }

            safeFullPath = combined;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ArchiveStructureInfo GetLzhArchiveStructureInfo(
        string archivePath,
        CancellationToken cancellationToken)
    {
        var rootFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalUncompressedSize = 0;

        WaitForSharedArchive(archivePath, cancellationToken);
        LzhArchiveBackendProvider.Current.VisitEntries(
            archivePath,
            entry =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.IsDirectory)
                    totalUncompressedSize = checked(totalUncompressedSize + (long)entry.OriginalSize);

                var path = entry.Name.AsSpan();
                var firstSeparator = path.IndexOfAny('/', '\\');
                var rootName = (firstSeparator < 0 ? path : path[..firstSeparator]).ToString();
                if (rootName.Length == 0 || IgnoredSystemDirectories.Contains(rootName))
                    return;

                var fileName = Path.GetFileName(entry.Name.TrimEnd('/', '\\'));
                if (IgnoredSystemFiles.Contains(fileName))
                    return;

                var hasSubPath = firstSeparator >= 0 && firstSeparator < path.Length - 1;
                if (entry.IsDirectory || hasSubPath)
                    rootFolders.Add(rootName);
                else
                    rootFiles.Add(rootName);
            },
            cancellationToken);

        var allRootItems = new HashSet<string>(rootFolders, StringComparer.OrdinalIgnoreCase);
        allRootItems.UnionWith(rootFiles);
        var singleRootItemName = allRootItems.Count == 1 ? allRootItems.First() : null;
        var archiveName = GetArchiveBaseName(archivePath);
        var shouldSkipFolderCreation = rootFolders.Count == 1
            && rootFiles.Count == 0
            && string.Equals(rootFolders.First(), archiveName, StringComparison.OrdinalIgnoreCase);

        return new ArchiveStructureInfo
        {
            ShouldSkipFolderCreation = shouldSkipFolderCreation,
            SingleRootItemName = singleRootItemName,
            TotalUncompressedSize = totalUncompressedSize,
            RootItemNames = [.. allRootItems]
        };
    }

    /// <summary>
    /// 正規化後のパスを優先し、実体が無い場合だけアーカイブ内の生 Unicode 表現でも
    /// 安全境界を再検証して既存の展開結果を解決する。
    /// </summary>
    internal static bool TryResolveExistingEntryPathFromNormalized(
        string normalizedBase,
        string entryName,
        out string existingPath,
        bool normalizeUnicode = true)
    {
        existingPath = string.Empty;
        if (!TryResolveSafeEntryPathFromNormalized(
                normalizedBase, entryName, out var normalizedPath, normalizeUnicode))
        {
            return false;
        }

        normalizedPath = TrimTrailingSeparators(normalizedPath);
        if (Path.Exists(normalizedPath))
        {
            existingPath = normalizedPath;
            return true;
        }

        if (!normalizeUnicode ||
            !TryResolveSafeEntryPathFromNormalized(
                normalizedBase, entryName, out var rawPath, normalizeUnicode: false))
        {
            return false;
        }

        rawPath = TrimTrailingSeparators(rawPath);
        if (string.Equals(rawPath, normalizedPath, StringComparison.Ordinal) || !Path.Exists(rawPath))
        {
            return false;
        }

        existingPath = rawPath;
        return true;
    }

    /// <summary>
    /// ネイティブ展開を開始する前に、全エントリが指定ディレクトリ内の安全な Windows パスへ
    /// 解決されることを検証する。ArchiveReader.Save を呼ぶ全経路で共有する安全境界。
    /// </summary>
    internal static void ValidateArchiveEntryPaths(
        IEnumerable<string?> entryNames,
        string destinationBase,
        bool normalizeUnicode = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entryNames);

        var normalizedBase = NormalizeBaseDirectory(destinationBase);
        foreach (var entryName in entryNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateArchiveEntryPath(entryName, normalizedBase, normalizeUnicode);
        }
    }

    private static void ValidateArchiveEntryPath(
        string? entryName,
        string normalizedDestinationBase,
        bool normalizeUnicode)
    {
        if (string.IsNullOrEmpty(entryName))
            return;

        if (TryResolveSafeEntryPathFromNormalized(
                normalizedDestinationBase, entryName, out _, normalizeUnicode))
        {
            return;
        }

        Logger.Log($"危険なエントリ名を検出しアーカイブ展開を中止: {entryName}", LogLevel.Warning);
        var normalizedEntryName = entryName
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var messageKey = ContainsUnsafeWindowsPathSegment(normalizedEntryName)
            ? "Validation.PathCheckFailed"
            : "Error.ZipSlipDetected";
        throw new UnsafeArchiveEntryException(App.Text(messageKey, entryName));
    }

    private static bool ContainsUnsafeWindowsPathSegment(string normalizedPath)
    {
        foreach (var segment in normalizedPath.Split(
                     Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.EndsWith(' ') ||
                segment.EndsWith('.') ||
                PathValidator.IsReservedDeviceName(segment))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>LZH を開く前に、他の形式（OpenArchiveReaderWithRetry）と同じ回数だけ共有違反の解消を待つ。</summary>
    private static void WaitForSharedArchive(string archivePath, CancellationToken cancellationToken)
    {
        if (File.Exists(archivePath))
        {
            LockedFileRetryPolicy.Execute(
                () => new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose(),
                archivePath,
                maxAttempts: 3,
                initialDelayMs: 200,
                cancellationToken: cancellationToken);
        }
    }

    private static void ExtractLzhArchiveToDirectory(
        string archivePath,
        string destination,
        bool normalizeUnicode,
        Action<ProgressInfo>? progressCallback,
        CancellationToken cancellationToken)
    {
        Logger.Log($"UnLhaRe展開開始: {archivePath} -> {destination}");
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedDestination = NormalizeBaseDirectory(destination);
        var selectedNames = new List<string>();
        var selectedDirectories = new List<LzhArchiveEntry>();
        WaitForSharedArchive(archivePath, cancellationToken);
        LzhArchiveBackendProvider.Current.VisitEntries(
            archivePath,
            entry =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateArchiveEntryPath(entry.Name, normalizedDestination, normalizeUnicode);
                if (!ShouldExtractLzhEntry(entry))
                    return;

                selectedNames.Add(entry.Name);
                if (entry.IsDirectory && entry.ModifiedAt is not null)
                    selectedDirectories.Add(entry);
            },
            cancellationToken);

        var throttler = new LzhProgressThrottler();
        IProgress<LzhArchiveProgress>? nativeProgress = progressCallback is null
            ? null
            : new InlineProgress<LzhArchiveProgress>(value =>
                ReportLzhExtractionProgress(value, progressCallback, throttler));

        progressCallback?.Invoke(new ProgressInfo(App.Text("Progress.PreparingFiles")));
        LzhArchiveBackendProvider.Current.Extract(
            archivePath,
            destination,
            selectedNames,
            nativeProgress,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        RestoreLzhDirectoryTimestamps(
            selectedDirectories,
            destination,
            normalizeUnicode,
            cancellationToken);
        progressCallback?.Invoke(new ProgressInfo(100, ""));
    }

    private static bool ShouldExtractLzhEntry(LzhArchiveEntry entry)
    {
        var relativePath = entry.Name.Replace('\\', '/');
        var fileName = Path.GetFileName(relativePath.TrimEnd('/'));
        return !IgnoredSystemFiles.Contains(fileName) && !ContainsIgnoredDirectory(relativePath);
    }

    private static void ReportLzhExtractionProgress(
        LzhArchiveProgress value,
        Action<ProgressInfo> progressCallback,
        LzhProgressThrottler throttler)
    {
        if (!throttler.ShouldReport(value))
            return;

        if (value.Phase == LzhArchiveProgressPhase.Prepare)
        {
            progressCallback(new ProgressInfo(App.Text("Progress.PreparingFiles")));
            return;
        }
        if (value.Phase == LzhArchiveProgressPhase.Finalize || value.Total == 0)
        {
            progressCallback(new ProgressInfo(App.Text("Progress.Finalizing")));
            return;
        }

        var percentage = Math.Clamp((int)(value.Completed * 100d / value.Total), 0, 99);
        progressCallback(new ProgressInfo(percentage, ""));
    }

    private static void RestoreLzhDirectoryTimestamps(
        IReadOnlyList<LzhArchiveEntry> selectedEntries,
        string destination,
        bool normalizeUnicode,
        CancellationToken cancellationToken)
    {
        var normalizedBase = NormalizeBaseDirectory(destination);

        var orderedEntries = selectedEntries
            .Where(static entry => entry.IsDirectory && entry.ModifiedAt is not null)
            .OrderByDescending(static entry => entry.Name.Count(c => c is '/' or '\\'));
        foreach (var entry in orderedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryResolveExistingEntryPathFromNormalized(
                    normalizedBase, entry.Name, out var extractedPath, normalizeUnicode))
                continue;

            try
            {
                Directory.SetLastWriteTimeUtc(extractedPath, entry.ModifiedAt!.Value.UtcDateTime);
            }
            catch (Exception ex) when (ex is
                IOException or UnauthorizedAccessException or SecurityException or ArgumentOutOfRangeException)
            {
                Logger.Log(
                    $"LZH展開後のtimestamp復元に失敗しました: {entry.Name}, {ex.Message}",
                    LogLevel.Warning);
            }
        }
    }

    /// <summary>
    /// 末尾のディレクトリ区切り（<c>\</c> / <c>/</c>）を除去する。ルート（例 <c>C:\</c>）を
    /// 削り切って空文字にならないよう、全部消えた場合は元の文字列を返す。
    /// </summary>
    private static string TrimTrailingSeparators(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

    /// <summary>
    /// 上書き確認ダイアログを表示すべきかどうかを判定する（親フォルダ直下展開時は実際に上書きされるパスのみで判定）
    /// </summary>
    /// <param name="outputPath">展開先ディレクトリのパス</param>
    /// <param name="overwriteCheckPaths">上書き確認を行う対象パス（nullの場合はoutputPathで判定。親フォルダ直下展開時は実際に上書きされるパスのみ渡す）</param>
    /// <returns>上書き対象が存在する場合true</returns>
    public static bool ShouldShowOverwriteDialog(string outputPath, IReadOnlyList<string>? overwriteCheckPaths)
    {
        return overwriteCheckPaths is not null
            ? overwriteCheckPaths.Any(Path.Exists)
            : Path.Exists(outputPath);
    }

    /// <summary>
    /// アーカイブを展開する（非同期版）
    /// </summary>
    /// <param name="archivePath">アーカイブファイルのパス</param>
    /// <param name="outputPath">展開先ディレクトリのパス</param>
    /// <param name="progress">進捗コールバック</param>
    /// <param name="parentWindow">親ウィンドウ（上書き確認ダイアログ用）</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <param name="overwriteCheckPaths">上書き確認を行う対象パス（nullの場合はoutputPathで判定）</param>
    /// <param name="progressWindow">進捗表示ウィンドウ（マーキー切替や通知の表示に使う。null なら表示しない）</param>
    /// <param name="precomputedUncompressedSize">構造解析で集計済みの非圧縮サイズ。-1 ならここで再集計する</param>
    /// <param name="normalizeUnicode">展開時にファイル名を Unicode NFC 正規化するか</param>
    /// <param name="knownPassword">構造解析時に検証済みのパスワード (he=on 7z 等)。初回のパスワード要求をダイアログなしでこの値で応答する</param>
    /// <param name="suppressPasswordPrompt">展開中の AsyncPasswordQuery でダイアログを出さずに失敗させるか（構造解析側で既に試行済みの場合の二重プロンプト防止）</param>
    /// <param name="onPasswordPrompted">展開中の AsyncPasswordQuery でユーザーがパスワードを入力するたびに呼ばれるコールバック (7z.dll 由来のスレッドから呼ばれる)。呼び出し側 (ArchiveProcessor) が自身の catch/finally 寿命での redaction 登録と CRC 検証用パスワードの捕捉に使う (codex P2 #3386876537/#3386876542)</param>
    /// <param name="containerFormat">構造解析で決まった自己展開 EXE の形式</param>
    /// <param name="onDestinationResolved">同名ファイルを残して別名のフォルダーへ置いたとき、その場所を受け取る</param>
    /// <returns>一時フォルダ方式で実際に配置したファイルの最終パス。直接展開した場合は <c>null</c></returns>
    public static async Task<IReadOnlyList<string>?> ExtractArchiveAsync(string archivePath, string outputPath, IProgress<ProgressInfo>? progress = null, Window? parentWindow = null, CancellationToken cancellationToken = default, IReadOnlyList<string>? overwriteCheckPaths = null, View.ProgressWindow? progressWindow = null, long precomputedUncompressedSize = -1, bool normalizeUnicode = true, string? knownPassword = null, bool suppressPasswordPrompt = false, Action<string>? onPasswordPrompted = null, Format? containerFormat = null, Action<string>? onDestinationResolved = null)
    {
        Logger.Log($"ExtractArchiveAsync開始: archivePath={archivePath}, outputPath={outputPath}");
        cancellationToken.ThrowIfCancellationRequested();

        var requiredSize = precomputedUncompressedSize >= 0
            ? precomputedUncompressedSize
            : DiskSpaceChecker.GetArchiveUncompressedSize(archivePath, cancellationToken);
        var hasSpace = await DiskSpaceChecker.EnsureDiskSpaceAsync(
            outputPath, requiredSize, parentWindow, cancellationToken);
        if (!hasSpace)
            throw new OperationCanceledException(App.Text("Error.DiskSpaceCancelled"));

        using var extractCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var periodicCheck = StartPeriodicCheckImpl(
            outputPath, requiredSize > 0 ? requiredSize : 0, extractCts);
        var userToken = cancellationToken;
        cancellationToken = extractCts.Token;

        try
        {
            var hasExistingFiles = ShouldShowOverwriteDialog(outputPath, overwriteCheckPaths);

            if (hasExistingFiles && parentWindow != null)
            {
                return await ExtractViaTempFolderAsync(archivePath, outputPath, progress, parentWindow, cancellationToken, progressWindow, normalizeUnicode, knownPassword, suppressPasswordPrompt, onPasswordPrompted, containerFormat, onDestinationResolved);
            }

            await Task.Run(async () =>
            {
                var progressCallback = progress != null ? new Action<ProgressInfo>(p => progress.Report(p)) : null;
                try
                {
                    await ExtractArchive(archivePath, outputPath, progressCallback, parentWindow, cancellationToken, overwriteCheckPaths, normalizeUnicode, knownPassword, suppressPasswordPrompt, onPasswordPrompted, containerFormat, requiredSize);
                }
                finally
                {
                    NativeInteropHelper.KeepAliveCallbacks(progressCallback, progress);
                }
            }, cancellationToken);
            return null;
        }
        catch (OperationCanceledException) when (!userToken.IsCancellationRequested && periodicCheck.ShortageDetected)
        {
            throw CreateDiskFullException();
        }
        catch (RetainedBackupException ex) when (ex.InnerException is OperationCanceledException
            && !userToken.IsCancellationRequested && periodicCheck.ShortageDetected)
        {
            throw new RetainedBackupException(CreateDiskFullException(), ex.RetainedBackups);
        }
    }

    /// <summary>
    /// 圧縮済み TAR（<c>.tar.gz</c>・<c>.tgz</c> など）の外側だけを一時フォルダーへ展開する。
    /// 該当しないとき、または中身が TAR でないときは null を返す（呼び出し側は元のファイルをそのまま展開する）。
    /// </summary>
    /// <remarks>
    /// TAR は元のアーカイブ名から付け直すので、展開先のフォルダー名と二重フォルダーの判定は元の名前と同じ結果になる。
    /// </remarks>
    internal static async Task<StagedTar?> StageInnerTarAsync(
        string archivePath, ArchiveStructureInfo outer, string baseDirectory,
        IProgress<ProgressInfo>? progress, View.ProgressWindow? progressWindow, CancellationToken cancellationToken)
    {
        if (!MayHoldInnerTar(archivePath, outer))
            return null;

        var directory = CreateExtractionTempDirectory(baseDirectory);
        var output = Path.Combine(directory, "outer");
        StagedTar? staged = null;
        try
        {
            await ExtractArchiveAsync(
                archivePath, output, ScaleProgress(progress, 0), progressWindow, cancellationToken,
                overwriteCheckPaths: [], progressWindow, outer.TotalUncompressedSize);

            var files = Directory.GetFiles(output, "*", SearchOption.AllDirectories);
            if (files.Length != 1)
                return null;

            var tarPath = Path.Combine(directory, GetArchiveBaseName(archivePath) + ".tar");
            MoveWithRetry(() => File.Move(files[0], tarPath), files[0]);

            var structure = GetArchiveStructureInfo(tarPath, cancellationToken: cancellationToken);
            if (structure.OpenFailed || structure.DetectedFormat != Format.Tar)
            {
                Logger.Log($"中身が TAR ではないため、そのまま展開します: {archivePath}");
                return null;
            }

            staged = new StagedTar(directory, tarPath, structure);
            return staged;
        }
        finally
        {
            if (staged is null)
                DeleteTempDirectory(directory);
        }
    }

    /// <summary>名前と形式から、外側を展開して中の TAR を調べる対象か。対象なら中身が TAR でなくても2段階で進む。</summary>
    internal static bool MayHoldInnerTar(string archivePath, ArchiveStructureInfo outer) =>
        ArchiveFormatConstants.IsCompoundTar(archivePath)
        && IsSingleStreamFormat(outer.DetectedFormat)
        && outer.SingleRootItemName is not null;

    /// <summary>
    /// 1ファイルだけを圧縮する形式は展開後のサイズを持たないことがあり、その場合ライブラリは0を返す。これを不明（-1）に直す。
    /// </summary>
    internal static long ResolveTotalSize(Format format, long total) =>
        total == 0 && IsSingleStreamFormat(format) ? -1 : total;

    private static bool IsSingleStreamFormat(Format? format) =>
        format is Format.GZip or Format.BZip2 or Format.XZ or Format.Lzma or Format.Lzw or Format.Zstd;

    /// <summary>一時フォルダーに置いた TAR。破棄すると一時フォルダーごと消す。</summary>
    internal sealed class StagedTar(string directory, string tarPath, ArchiveStructureInfo structure) : IDisposable
    {
        public string TarPath { get; } = tarPath;
        public ArchiveStructureInfo Structure { get; } = structure;
        public void Dispose() => DeleteTempDirectory(directory);
    }

    /// <summary>2段階の展開のうち片方の進捗を、全体の半分（<paramref name="offset"/> から50%分）へ写す。</summary>
    internal static IProgress<ProgressInfo>? ScaleProgress(IProgress<ProgressInfo>? progress, int offset)
        => progress is null ? null : new HalfProgress(progress, offset);

    private sealed class HalfProgress(IProgress<ProgressInfo> inner, int offset) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value)
            => inner.Report(value.IsIndeterminate ? value : value with { Percentage = offset + value.Percentage / 2 });
    }

    private static void DeleteTempDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                TempCleanup.DeleteDirectorySafely(directory);
                Logger.Log($"一時フォルダ削除完了: {directory}");
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"一時フォルダ削除失敗: {ex.Message}");
        }
        if (!Directory.Exists(directory))
            TempCleanup.UnregisterTrackedDirectory(directory);
    }

    /// <summary>展開中の容量監視。テストで不足の検出を再現するための差し替え口。</summary>
    internal static Func<string, long, CancellationTokenSource, DiskSpaceChecker.PeriodicCheck> StartPeriodicCheckImpl { get; set; }
        = DiskSpaceChecker.StartPeriodicCheck;

    /// <summary>監視による取り消しは利用者の取消ではないので、失敗として通知できる容量不足の例外にする。</summary>
    private static IOException CreateDiskFullException() =>
        new(App.Text("ErrorHandler.DiskFull"), WindowsHResults.ErrorDiskFull);

    /// <summary>
    /// 一時フォルダ方式で展開する。
    /// ①一時フォルダに全展開 → ②衝突検出 → ③ダイアログ表示 → ④選択結果に基づいて移動
    /// </summary>
    private static async Task<IReadOnlyList<string>> ExtractViaTempFolderAsync(string archivePath, string outputPath, IProgress<ProgressInfo>? progress, Window parentWindow, CancellationToken cancellationToken, View.ProgressWindow? progressWindow, bool normalizeUnicode = true, string? knownPassword = null, bool suppressPasswordPrompt = false, Action<string>? onPasswordPrompted = null, Format? containerFormat = null, Action<string>? onDestinationResolved = null)
    {
        var tempBaseDir = File.Exists(outputPath) ? (Path.GetDirectoryName(outputPath) ?? Path.GetTempPath()) : outputPath;
        var tempDir = CreateTempDirectory("Temp", tempBaseDir);
        Logger.Log($"一時フォルダ方式: tempDir={tempDir}");

        try
        {
            progressWindow?.SetNotice(App.Text("Progress.ConflictNotice"));

            await Task.Run(async () =>
            {
                var progressCallback = progress != null ? new Action<ProgressInfo>(p => progress.Report(p)) : null;
                try
                {
                    await ExtractArchive(archivePath, tempDir, progressCallback, null, cancellationToken, [], normalizeUnicode, knownPassword, suppressPasswordPrompt, onPasswordPrompted, containerFormat);
                }
                finally
                {
                    NativeInteropHelper.KeepAliveCallbacks(progressCallback, progress);
                }
            }, cancellationToken);

            progressWindow?.ClearNotice();
            cancellationToken.ThrowIfCancellationRequested();

            var conflicts = DetectFileSystemConflicts(tempDir, outputPath, cancellationToken);
            Dictionary<string, string?>? placements = null;

            if (conflicts.Count > 0)
            {
                var seenKinds = CaptureExistingKinds(conflicts);

                Logger.Log($"一時展開後のファイル衝突: {conflicts.Count}件");

                var (result, selectedFiles) = await View.FileConflictDialog.ShowFromBackgroundAsync(conflicts, parentWindow, cancellationToken: cancellationToken);
                if (result == Models.FileConflictResult.Cancel)
                {
                    Logger.Log("ユーザーが展開をキャンセル");
                    throw new OperationCanceledException(App.Text("Error.UserCancelledExtraction"));
                }

                placements = PlanPlacements(tempDir, outputPath, conflicts, selectedFiles.Select(f => f.fullPath), cancellationToken, seenKinds);
                var skipCount = placements.Values.Count(name => name is null);
                if (skipCount > 0)
                    Logger.Log($"ユーザーが {skipCount} 件のファイルをスキップ指定");
            }

            progressWindow?.SetIndeterminate(App.Text("Progress.MovingFiles"));
            try
            {
                return await MoveExtractedFilesAsync(tempDir, outputPath, placements, cancellationToken, onDestinationResolved);
            }
            finally
            {
                progressWindow?.UpdateProgress(100);
            }
        }
        finally
        {
            DeleteTempDirectory(tempDir);
        }
    }

    /// <summary>
    /// ファイルシステム上の2つのディレクトリを比較して衝突を検出する。
    /// </summary>
    internal static List<Models.FileConflictGroup> DetectFileSystemConflicts(
        string sourceDir, string destDir, CancellationToken cancellationToken = default)
    {
        var conflicts = new List<Models.FileConflictGroup>();

        if (!Directory.Exists(sourceDir))
            return conflicts;

        if (File.Exists(destDir))
        {
            var fileInfo = new FileInfo(destDir);
            var destName = Path.GetFileName(destDir);
            conflicts.Add(new Models.FileConflictGroup
            {
                ConflictingName = destName,
                Entries =
                [
                    new Models.FileConflictEntry(sourceDir, destName, 0, Directory.GetLastWriteTime(sourceDir)),
                    new Models.FileConflictEntry(destDir, destName, fileInfo.Length, fileInfo.LastWriteTime)
                ]
            });
            return conflicts;
        }

        if (!Directory.Exists(destDir))
            return conflicts;

        var sourceEntries = EnumerateExtractionEntriesSafely(sourceDir, cancellationToken).ToList();
        foreach (var (sourceFile, isDirectory) in sourceEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(sourceDir, sourceFile).Replace('\\', '/');
            var destFile = Path.Combine(destDir, relativePath.Replace('/', Path.DirectorySeparatorChar));

            FileAttributes destAttrs;
            try { destAttrs = new FileInfo(destFile).Attributes; }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if ((int)destAttrs == -1) continue;
            if (isDirectory && (destAttrs & FileAttributes.Directory) != 0) continue;

            var fileName = Path.GetFileName(relativePath);
            if (IgnoredSystemFiles.Contains(fileName)) continue;
            if (ContainsIgnoredDirectory(relativePath)) continue;

            var sourceSize = isDirectory ? 0 : new FileInfo(sourceFile).Length;

            long destSize;
            DateTime destLastWrite;
            if ((destAttrs & FileAttributes.Directory) != 0)
            {
                destSize = 0;
                destLastWrite = Directory.GetLastWriteTime(destFile);
            }
            else
            {
                var destInfo = new FileInfo(destFile);
                destSize = destInfo.Length;
                destLastWrite = destInfo.LastWriteTime;
            }

            var archiveEntry = new Models.FileConflictEntry(
                sourceFile, relativePath, sourceSize, File.GetLastWriteTime(sourceFile));
            var existingEntry = new Models.FileConflictEntry(
                destFile, relativePath, destSize, destLastWrite);

            conflicts.Add(new Models.FileConflictGroup
            {
                ConflictingName = relativePath,
                Entries = [archiveEntry, existingEntry]
            });
        }

        return conflicts;
    }

    /// <summary>
    /// 競合ダイアログの選択から配置表を作る（キーは相対パス。宛先自体がファイルの競合は空文字）。
    /// </summary>
    internal static Dictionary<string, string?> PlanPlacements(
        string sourceDir,
        string destDir,
        IReadOnlyList<Models.FileConflictGroup> conflicts,
        IEnumerable<string> selectedFullPaths,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, ExistingKind>? seenKinds = null)
    {
        seenKinds ??= CaptureExistingKinds(conflicts);
        var rootIsFile = File.Exists(destDir);
        var baseDir = rootIsFile ? Path.GetDirectoryName(destDir) ?? "" : destDir;
        var (directories, files) = EnumerateExtractionTreeSafely(sourceDir, cancellationToken);
        var reserved = ConflictNameResolver.CreateReservedSet(
            rootIsFile ? [] : directories.Concat(files).Select(path => Path.GetRelativePath(sourceDir, path)));
        string KeyOf(Models.FileConflictGroup conflict) => rootIsFile ? "" : conflict.ConflictingName;
        var placements = new ExtractionPlacements(ConflictNameResolver.PlanExtraction(
            conflicts,
            selectedFullPaths,
            KeyOf,
            reserved,
            name => Path.Exists(Path.Combine(baseDir, name))));
        foreach (var conflict in conflicts)
            placements.ExistingKinds[KeyOf(conflict)] = seenKinds[conflict.Entries[1].FullPath];
        return placements;
    }

    /// <summary>競合の既存側の種類。</summary>
    internal enum ExistingKind { Missing, File, Directory, Link }

    /// <summary>配置表と、利用者が判断した時点の既存側の種類。</summary>
    private sealed class ExtractionPlacements(IDictionary<string, string?> placements)
        : Dictionary<string, string?>(placements, StringComparer.OrdinalIgnoreCase)
    {
        public Dictionary<string, ExistingKind> ExistingKinds { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal static Dictionary<string, ExistingKind> CaptureExistingKinds(
        IReadOnlyList<Models.FileConflictGroup> conflicts)
        => conflicts.Select(conflict => conflict.Entries[1].FullPath)
            .ToDictionary(path => path, ProbeKind, StringComparer.OrdinalIgnoreCase);

    private static ExistingKind ProbeKind(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.ReparsePoint) ? ExistingKind.Link
                : attributes.HasFlag(FileAttributes.Directory) ? ExistingKind.Directory
                : ExistingKind.File;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ExistingKind.Missing;
        }
    }

    /// <summary>
    /// 一時フォルダの内容を最終展開先へ配置する（既存出力は退避 → 全件成功で破棄 / 失敗で復元）。
    /// 退避・復元の回帰テストから直接呼べるよう internal で公開する。
    /// </summary>
    /// <remarks>
    /// <c>placements</c> は競合した相対パスの配置名（<c>null</c> は置かない、同じ名前は置換）。
    /// 表にないものは元の名前で置き、宛先が実在すれば失敗にする。
    /// </remarks>
    /// <returns>配置したファイルの最終パス。</returns>
    internal static Task<IReadOnlyList<string>> MoveExtractedFilesAsync(string sourceDir, string destDir, IReadOnlyDictionary<string, string?>? placements, CancellationToken cancellationToken, Action<string>? onDestinationResolved = null)
    {
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            var backupPaths = new List<(string Original, string Backup)>();
            var placed = new List<string>();
            var createdDirectories = new List<string>();
            try
            {
                MoveExtractedFilesCore(sourceDir, destDir, placements, backupPaths, placed, createdDirectories, cancellationToken, onDestinationResolved);
            }
            catch (Exception ex)
            {
                var retained = RestoreFromBackup(backupPaths, destDir, placed, createdDirectories);
                if (retained.Count == 0)
                    throw;
                throw new RetainedBackupException(ex, retained);
            }

            DiscardBackups(backupPaths, destDir);
            return placed;
        }, cancellationToken);
    }

    /// <summary>
    /// 一時フォルダの内容を最終展開先へ配置する本体。置換を決めた宛先は削除・上書きせず
    /// <paramref name="backupPaths"/> へ退避し、成功時の破棄と失敗時の復元は呼び出し側が担う。
    /// </summary>
    private static void MoveExtractedFilesCore(
        string sourceDir,
        string destDir,
        IReadOnlyDictionary<string, string?>? placements,
        List<(string Original, string Backup)> backupPaths,
        List<string> placed,
        List<string> createdDirectories,
        CancellationToken cancellationToken,
        Action<string>? onDestinationResolved)
    {
        var decisions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in placements ?? new Dictionary<string, string?>())
            decisions[key] = value;

        static InvalidOperationException UnapprovedTarget(string path)
        {
            Logger.Log($"上書きを決めていない項目が宛先にあるため中止します: {path}", LogLevel.Warning);
            return new InvalidOperationException(App.Text("Error.PreparationFailed"));
        }

        void CreateTracked(string directory)
        {
            if (Directory.Exists(directory))
                return;
            Directory.CreateDirectory(directory);
            createdDirectories.Add(directory);
        }

        void EnsureSameKind(string key, string target)
        {
            if (placements is ExtractionPlacements planned
                && planned.ExistingKinds.TryGetValue(key, out var seen)
                && ProbeKind(target) is var now
                && now != ExistingKind.Missing && now != seen)
                throw UnapprovedTarget(target);
        }

        if (decisions.TryGetValue("", out var rootDecision))
        {
            if (rootDecision is { Length: 0 })
                EnsureSameKind("", destDir);
            else if (!File.Exists(destDir))
                throw UnapprovedTarget(destDir);
        }
        if (File.Exists(destDir))
        {
            if (!decisions.TryGetValue("", out var rootName))
                throw UnapprovedTarget(destDir);

            if (rootName is null)
            {
                Logger.Log($"宛先ファイルを保持（ユーザー選択）: {destDir}");
                return;
            }

            if (rootName.Length == 0)
            {
                MoveExistingToBackup(destDir, backupPaths, destDir);
            }
            else
            {
                var parent = Path.GetDirectoryName(destDir) ?? "";
                if (!TryResolveSafeEntryPathFromNormalized(
                        NormalizeBaseDirectory(parent), rootName, out var renamedDir, normalizeUnicode: false))
                    throw new SecurityException($"Extracted directory escaped its destination: {rootName}");
                ValidateExtractionDestinationPath(parent, renamedDir);
                if (Path.Exists(renamedDir))
                    throw UnapprovedTarget(renamedDir);
                destDir = renamedDir;
                onDestinationResolved?.Invoke(renamedDir);
            }
        }
        CreateTracked(destDir);

        var (sourceDirectories, sourceFiles) = EnumerateExtractionTreeSafely(sourceDir, cancellationToken);
        var normalizedDest = NormalizeBaseDirectory(destDir);

        var keptAsFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string ParentOf(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];
        static bool IsIgnored(string path) =>
            IgnoredSystemFiles.Contains(Path.GetFileName(path)) || ContainsIgnoredDirectory(path);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Retarget(string path)
        {
            var parent = ParentOf(path);
            return renamed.TryGetValue(parent, out var target) ? target + path[parent.Length..] : path;
        }

        foreach (var sourceSubDir in sourceDirectories)
        {
            var relDir = Path.GetRelativePath(sourceDir, sourceSubDir).Replace('\\', '/');
            var decided = decisions.TryGetValue(relDir, out var placement);
            if (keptAsFile.Contains(ParentOf(relDir)) || (decided && placement is null))
            {
                keptAsFile.Add(relDir);
                continue;
            }
            var targetDir = Retarget(relDir);
            var underRenamed = !string.Equals(targetDir, relDir, StringComparison.Ordinal);
            var numbered = !underRenamed && decided
                && !string.Equals(placement, relDir, StringComparison.OrdinalIgnoreCase);
            if (numbered)
                targetDir = placement!;
            if (!TryResolveSafeEntryPathFromNormalized(
                    normalizedDest,
                    targetDir,
                    out var destSubDir,
                    normalizeUnicode: false))
                throw new SecurityException($"Extracted directory escaped its destination: {relDir}");
            if (decided && !numbered && !underRenamed)
                EnsureSameKind(relDir, destSubDir);
            ValidateExtractionDestinationPath(destDir, destSubDir, includeLeaf: true);
            if (numbered || underRenamed)
            {
                if (numbered && Path.Exists(destSubDir))
                    throw UnapprovedTarget(destSubDir);
                renamed[relDir] = targetDir;
            }
            if (File.Exists(destSubDir))
            {
                if (decided && !underRenamed)
                    MoveExistingToBackup(destSubDir, backupPaths, destDir);
                else if (IsIgnored(relDir))
                {
                    keptAsFile.Add(relDir);
                    continue;
                }
                else
                    throw UnapprovedTarget(destSubDir);
            }
            CreateTracked(destSubDir);
        }

        foreach (var sourceFile in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relativePath = Path.GetRelativePath(sourceDir, sourceFile).Replace('\\', '/');

            if (keptAsFile.Contains(ParentOf(relativePath)))
                continue;

            var targetPath = Retarget(relativePath);
            var approved = false;
            if (decisions.TryGetValue(relativePath, out var placement))
            {
                if (placement is null)
                    continue;
                if (string.Equals(targetPath, relativePath, StringComparison.Ordinal))
                {
                    approved = string.Equals(placement, relativePath, StringComparison.OrdinalIgnoreCase);
                    if (!approved)
                        targetPath = placement;
                }
            }

            if (!TryResolveSafeEntryPathFromNormalized(
                    normalizedDest,
                    targetPath,
                    out var destFile,
                    normalizeUnicode: false))
                throw new SecurityException($"Extracted file escaped its destination: {relativePath}");
            if (approved)
                EnsureSameKind(relativePath, destFile);
            ValidateExtractionDestinationPath(destDir, destFile);
            var destFileDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destFileDir))
                CreateTracked(destFileDir);

            if (Path.Exists(destFile))
            {
                if (!approved)
                {
                    if (IsIgnored(relativePath))
                        continue;
                    throw UnapprovedTarget(destFile);
                }

                if (Directory.Exists(destFile) && PathValidator.IsProtectedDirectory(destFile))
                    throw new SecurityException($"Protected directory cannot be replaced by an extracted file: {destFile}");
                MoveExistingToBackup(destFile, backupPaths, destDir);
            }

            MoveWithRetry(() => File.Move(sourceFile, destFile, overwrite: false), sourceFile);
            placed.Add(destFile);
        }
    }

    /// <summary>
    /// 退避済みバックアップを破棄する（移動が全件成功したときだけ呼ぶ）。
    /// 削除に失敗したものは残して手動復旧の余地を残し、警告ログに留める。
    /// </summary>
    internal static void DiscardBackups(List<(string Original, string Backup)> backups, string outputRoot)
    {
        foreach (var (original, backupPath) in backups)
        {
            try
            {
                ValidateExtractionDestinationPath(outputRoot, original);
                RemoveReadOnlyAttributes(backupPath);
                LockedFileRetryPolicy.Execute(() =>
                {
                    if (Directory.Exists(backupPath))
                        Directory.Delete(backupPath, true);
                    else if (File.Exists(backupPath))
                        File.Delete(backupPath);
                }, backupPath, maxAttempts: 3);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"バックアップの削除に失敗しました（手動削除可能）: {backupPath}, {ex.Message}", LogLevel.Warning);
            }
        }
    }

    internal static (IReadOnlyList<string> Directories, IReadOnlyList<string> Files)
        EnumerateExtractionTreeSafely(string rootDirectory, CancellationToken cancellationToken = default)
    {
        var directories = new List<string>();
        var files = new List<string>();
        foreach (var entry in EnumerateExtractionEntriesSafely(rootDirectory, cancellationToken))
            (entry.IsDirectory ? directories : files).Add(entry.Path);

        return (directories, files);
    }

    private static IEnumerable<(string Path, bool IsDirectory)> EnumerateExtractionEntriesSafely(
        string rootDirectory, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };
        var stack = new Stack<string>();
        stack.Push(rootDirectory);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new SecurityException($"Reparse point in extracted archive is not allowed: {current}");
            foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new SecurityException($"Reparse point in extracted archive is not allowed: {entry}");

                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (isDirectory)
                    stack.Push(entry);
                yield return (entry, isDirectory);
            }
        }
    }

    /// <summary>
    /// 構造解析用の ArchiveReader を共有違反時にリトライして開く。
    /// </summary>
    /// <param name="archivePath">アーカイブファイルのパス</param>
    /// <param name="password">ヘッダ暗号化アーカイブを開くパスワード。通常は null</param>
    /// <returns>生成された <see cref="ArchiveReader"/></returns>
    private static ArchiveReader OpenArchiveReaderWithRetry(
        string archivePath,
        string? password) =>
        LockedFileRetryPolicy.Execute(
            () => ArchiveReaderFactory.Open(archivePath, password),
            archivePath,
            maxAttempts: 3,
            initialDelayMs: 200,
            cancellationToken: CancellationToken.None);

    /// <summary>
    /// <see cref="ArchiveReader"/> の生成（内部で <c>FormatFactory.From(string)</c> がアーカイブを
    /// 排他オープンする）が「使用中（SHARING_VIOLATION）」例外で失敗するケースを救済する。
    ///
    /// よくある原因:
    /// <list type="bullet">
    ///   <item>圧縮終了直後で 7z 自身がまだファイルを掴んでいる</item>
    ///   <item>Windows Defender / Windows Indexer / Explorer プレビューが瞬間的にロック中</item>
    ///   <item>クラウドストレージ同期クライアントが書き込み完了直後にハッシュ計算でロック</item>
    /// </list>
    ///
    /// これらは数百 ms 以内に解放されることが多いので、<see cref="LockedFileRetryPolicy.Execute{T}"/>
    /// で指数バックオフリトライする（3 回 / 200ms→400ms）。永続的ロックや破損ファイルは
    /// <see cref="LockedFileRetryPolicy.IsTransientLockError"/> が false を返すので即時 throw される。
    ///
    /// 同期版を使う理由: 旧実装は内側の <c>Task.Run</c> で reader を生成し、呼び出し側は
    /// <c>await</c> の継続スレッドで <c>Save</c> / <c>Dispose</c> していたため、生成と使用が
    /// 別のスレッドプールスレッドに分かれていた。ライブラリ (1llum1n4t1s.Sevenzip) の契約は
    /// 1.0.84 で「同時に触るスレッドは常に 1 つ」へ緩和され、<see cref="NativeArchiveGate"/> で
    /// 直列化していればスレッドを跨いでも合法になったが、同期化しておくと reader の全寿命が
    /// 1 スレッドに収まって追いやすく、<c>Task</c> 割り当てと async ステートマシンも 1 つ減る。
    /// 呼び出し元は既に <c>Task.Run</c> 配下（<see cref="ExtractArchiveAsync"/> 参照）で、直後の
    /// <c>reader.Save</c> が同じスレッドを長時間占有するため、ここでブロックしても問題ない。
    /// リトライ待機も <see cref="System.Threading.Thread.Sleep(int)"/> 直呼びではなく
    /// <see cref="WaitHandle"/> ベースのキャンセル対応版なので、CT の応答性は落ちない。
    /// </summary>
    /// <param name="archivePath">アーカイブファイルのパス</param>
    /// <param name="passwordQuery">パスワード要求時に呼ばれるコールバック</param>
    /// <param name="extractOption">展開オプション</param>
    /// <param name="containerFormat">構造解析で決めた自己展開 EXE 内の形式。通常は null</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <returns>生成された <see cref="ArchiveReader"/></returns>
    private static ArchiveReader OpenArchiveReaderWithRetry(
        string archivePath,
        AsyncPasswordQuery passwordQuery,
        ArchiveOption extractOption,
        Format? containerFormat,
        CancellationToken cancellationToken) =>
        LockedFileRetryPolicy.Execute(
            () => ArchiveReaderFactory.Open(archivePath, passwordQuery, extractOption, containerFormat),
            archivePath,
            maxAttempts: 3,
            initialDelayMs: 200,
            cancellationToken: cancellationToken);

    public static async Task ExtractArchive(string archivePath, string outputPath, Action<ProgressInfo>? progressCallback = null, Window? parentWindow = null, CancellationToken cancellationToken = default, IReadOnlyList<string>? overwriteCheckPaths = null, bool normalizeUnicode = true, string? knownPassword = null, bool suppressPasswordPrompt = false, Action<string>? onPasswordPrompted = null, Format? containerFormat = null, long requiredSize = -1)
    {
        Logger.Log($"ExtractArchive開始: archivePath={archivePath}, outputPath={outputPath}");

        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException(App.Text("Error.ArchiveNotFound", archivePath));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (ShouldShowOverwriteDialog(outputPath, overwriteCheckPaths))
            throw new InvalidOperationException(App.Text("Error.PreparationFailed"));

        var tempOutputPath = CreateExtractionTempDirectory(outputPath);

        using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        DiskSpaceChecker.PeriodicCheck? tempPeriodicCheck = null;
        var callerToken = cancellationToken;
        cancellationToken = innerCts.Token;

        var passwordAcquisitionCancelled = 0;

        var promptedPasswordRedactions = new List<IDisposable>();
        var hasUnredactablePromptedPassword = false;

        bool HasUnredactablePasswordInScope()
        {
            bool prompted;
            lock (promptedPasswordRedactions)
            {
                prompted = hasUnredactablePromptedPassword;
            }
            return (knownPassword is not null && !Logger.CanRedactToken(knownPassword)) || prompted;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!DiskSpaceChecker.IsSameVolume(
                    DiskSpaceChecker.GetVolumeKey(tempOutputPath), DiskSpaceChecker.GetVolumeKey(outputPath)))
            {
                if (!await DiskSpaceChecker.EnsureDiskSpaceAsync(tempOutputPath, requiredSize, parentWindow, cancellationToken))
                    throw new OperationCanceledException(App.Text("Error.DiskSpaceCancelled"), callerToken);
                tempPeriodicCheck = StartPeriodicCheckImpl(tempOutputPath, Math.Max(0, requiredSize), innerCts);
            }

            var extractOption = new ArchiveOption { Filter = Filter.From(FilterNames) };

            var archiveName = Path.GetFileName(archivePath);
            var attemptCount = 0;
            const int MaxPasswordAttempts = 3;
            var passwordQuery = new AsyncPasswordQuery(async _ =>
            {
                var currentAttempt = System.Threading.Interlocked.Increment(ref attemptCount);
                var isRetry = currentAttempt > 1;

                if (currentAttempt == 1 && knownPassword is not null)
                {
                    return knownPassword;
                }

                if (suppressPasswordPrompt)
                {
                    Logger.Log("構造解析でパスワード試行上限に達しているため、追加ダイアログなしで展開を中止します", LogLevel.Warning);
                    System.Threading.Interlocked.Exchange(ref passwordAcquisitionCancelled, 1);
                    return string.Empty;
                }

                if (currentAttempt > MaxPasswordAttempts)
                {
                    Logger.Log($"パスワード入力上限（{MaxPasswordAttempts}回）を超えたため展開を中止します", LogLevel.Warning);
                    System.Threading.Interlocked.Exchange(ref passwordAcquisitionCancelled, 1);
                    return string.Empty;
                }

                var pw = await ArchiveProcessor.PromptForExtractionPasswordAsync(
                    archiveName, isRetry, parentWindow, cancellationToken);
                if (pw is null)
                {
                    System.Threading.Interlocked.Exchange(ref passwordAcquisitionCancelled, 1);
                    return string.Empty;
                }
                lock (promptedPasswordRedactions)
                {
                    promptedPasswordRedactions.Add(Logger.RegisterRedactionToken(pw));
                    if (!Logger.CanRedactToken(pw))
                        hasUnredactablePromptedPassword = true;
                }
                onPasswordPrompted?.Invoke(pw);
                return pw;
            }, cancellationToken);

            if (IsLzhArchivePath(archivePath))
            {
                ExtractLzhArchiveToDirectory(
                    archivePath,
                    tempOutputPath,
                    normalizeUnicode,
                    progressCallback,
                    cancellationToken);
            }
            else
            {
                using var nativeGate = await NativeArchiveGate.EnterAsync(cancellationToken);
                using var reader = OpenArchiveReaderWithRetry(archivePath, passwordQuery, extractOption, containerFormat, cancellationToken);
                Logger.Log($"一時ディレクトリへの展開処理開始: {archivePath} -> {tempOutputPath}");

                ValidateArchiveEntryPaths(
                    reader.Items.Select(static item => item.FullName),
                    tempOutputPath,
                    normalizeUnicode,
                    cancellationToken);

                var throttler = progressCallback != null ? new ProgressThrottler() : null;
                using var progress = new CancellableProgress<Report>(report =>
                {
                    if (progressCallback is null || throttler is null) return;
                    var percentage = (int)(report.GetRatio() * 100);
                    if (throttler.ShouldReport(percentage))
                        progressCallback(new ProgressInfo(percentage, ""));
                }, cancellationToken);

                try
                {
                    reader.Save(tempOutputPath, progress);
                }
                catch (EncryptionException) when (System.Threading.Volatile.Read(ref passwordAcquisitionCancelled) == 1)
                {
                    Logger.Log("パスワード入力がキャンセルされたため展開を中止します");
                    throw CreatePasswordCancelledOce(cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                progressCallback?.Invoke(new ProgressInfo(100, ""));

                NativeInteropHelper.KeepAliveCallbacks(progress, progressCallback);

                NativeInteropHelper.KeepAliveCallbacks(reader);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var (stagedDirectories, stagedFiles) = EnumerateExtractionTreeSafely(tempOutputPath, cancellationToken);

            Logger.Log($"一時ディレクトリから最終展開先へ移動します: {tempOutputPath} -> {outputPath}");
            if (ShouldShowOverwriteDialog(outputPath, overwriteCheckPaths))
                throw new InvalidOperationException(App.Text("Error.PreparationFailed"));

            var placed = new List<string>();
            var createdDirectories = new List<string>();
            try
            {
                BeforePublishForTest?.Invoke(outputPath);
                if (!Directory.Exists(outputPath))
                {
                    Directory.CreateDirectory(outputPath);
                    createdDirectories.Add(outputPath);
                }

                Logger.Log("一時ディレクトリの内容を最終展開先に移動します");
                MoveDirectoryContents(tempOutputPath, outputPath, stagedDirectories, stagedFiles, placed, createdDirectories);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"一時ディレクトリの内容移動に失敗しました: {ex.Message}");
                RemovePlaced(placed, createdDirectories);
                throw new InvalidOperationException(App.Text("Error.MoveFailed"), ex);
            }

            Logger.Log($"アーカイブ展開完了: {archivePath} -> {outputPath}");

        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && tempPeriodicCheck?.ShortageDetected == true)
        {
            throw CreateDiskFullException();
        }
        catch (Exception ex) when ((ex is EncryptionException or SevenZipException
                || (ex is OperationCanceledException { InnerException: null } libraryOce
                    && !libraryOce.Data.Contains(PasswordCancelledOceDataKey)
                    && !cancellationToken.IsCancellationRequested))
            && System.Threading.Volatile.Read(ref passwordAcquisitionCancelled) == 1)
        {
            Logger.Log("パスワード取得が中止されたため展開を中止します");
            throw CreatePasswordCancelledOce(cancellationToken);
        }
        catch (OperationCanceledException oce) when (!cancellationToken.IsCancellationRequested && oce.InnerException is not null)
        {
            if (!HasUnredactablePasswordInScope())
                Logger.Log($"非キャンセル要因の中断を検出、内部例外へ昇格: {oce.InnerException.Message}");
            else
                Logger.Log($"非キャンセル要因の中断を検出、内部例外へ昇格 (パスワード付き・詳細抑止): {oce.InnerException.GetType().Name} (HResult=0x{oce.InnerException.HResult:X8})");
            ExceptionDispatchInfo.Throw(oce.InnerException);
        }
        catch (OperationCanceledException)
        {
            Logger.Log("展開処理がキャンセルされました");
            throw;
        }
        catch (Exception ex)
        {
            var errorInfo = ArchiveErrorHandler.AnalyzeError(ex, archivePath, outputPath);
            if (!HasUnredactablePasswordInScope())
            {
                Logger.Log($"アーカイブ展開でエラーが発生しました: {errorInfo.Message}");
                Logger.Log($"エラー詳細: {errorInfo.Details}");
            }
            else
            {
                Logger.Log($"アーカイブ展開でエラーが発生しました (パスワード付き・詳細抑止): {ex.GetType().Name} (HResult=0x{ex.HResult:X8})");
            }

            throw;
        }
        finally
        {
            tempPeriodicCheck?.Dispose();

            try
            {
                if (Directory.Exists(tempOutputPath))
                    TempCleanup.DeleteDirectorySafely(tempOutputPath);
            }
            catch (Exception ex)
            {
                Logger.Log($"一時展開ディレクトリの最終掃除に失敗しました（手動削除可能）: {tempOutputPath}, {ex.Message}", LogLevel.Warning);
            }
            if (!Directory.Exists(tempOutputPath))
                TempCleanup.UnregisterTrackedDirectory(tempOutputPath);

            lock (promptedPasswordRedactions)
            {
                foreach (var scope in promptedPasswordRedactions)
                    scope.Dispose();
                promptedPasswordRedactions.Clear();
            }
        }
    }


    /// <summary>
    /// 既存のファイルまたはディレクトリを退避用バックアップパスへ移動する（原子性のため削除せず移動）
    /// </summary>
    /// <param name="path">退避対象のパス（ファイルまたはディレクトリ）</param>
    /// <param name="backups">退避元と退避先のペアを追加するリスト</param>
    /// <param name="outputRoot">利用者が指定した最終出力ルート（配下の既存リンクを検査する境界）</param>
    private static void MoveExistingToBackup(string path, List<(string Original, string Backup)> backups, string outputRoot)
    {
        ValidateExtractionDestinationPath(outputRoot, path);
        var isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path))
            return;

        var backupPath = path + ".Lhamiel_backup_" + Guid.NewGuid().ToString("N");
        Logger.Log($"既存の項目を退避します: {path} -> {backupPath}");
        try
        {
            if (isDirectory)
            {
                RemoveReadOnlyAttributes(path);
                MoveWithRetry(() => Directory.Move(path, backupPath), path);
            }
            else
            {
                MoveWithRetry(() => File.Move(path, backupPath), path);
            }
        }
        catch when (Path.Exists(backupPath))
        {
            backups.Add((path, backupPath));
            throw;
        }
        backups.Add((path, backupPath));
        AfterBackupForTest?.Invoke(path);
    }

    /// <summary>
    /// 「パスワード関連でキャンセルされた」ことを示すマーカー キー。
    /// OCE.Data に乗せて呼び出し側 (<see cref="ArchiveProcessor"/>) に区別可能なシグナルを伝える。
    /// <see cref="DiskSpaceChecker"/> の <c>extractCts.Cancel()</c> 由来 OCE と判別するための
    /// sentinel (CodeRabbit レビュー指摘)。
    /// </summary>
    internal const string PasswordCancelledOceDataKey = "Lhamiel.PasswordCancelled";

    /// <summary>
    /// パスワード関連キャンセル用の OCE を <see cref="PasswordCancelledOceDataKey"/> sentinel 付きで生成する。
    /// </summary>
    private static OperationCanceledException CreatePasswordCancelledOce(CancellationToken cancellationToken)
    {
        var oce = new OperationCanceledException(App.Text("Error.UserCancelledExtraction"), cancellationToken);
        oce.Data[PasswordCancelledOceDataKey] = true;
        return oce;
    }

    /// <summary>
    /// 退避済みバックアップを元のパスへ戻す（移動段で失敗したときのロールバック）。
    /// 退避だけ実装して復元が無いと、上書き展開が移動段でコケたとき原本が
    /// <c>.Lhamiel_backup_&lt;guid&gt;</c> サイドファイルに退避されたまま宛先が空/部分になり、
    /// ユーザーは「失敗＝元のまま」と誤認したまま原本を失う（実質データ損失）。
    /// 今回置いたもの（<paramref name="placed"/>）と作ったフォルダーだけを取り除いてからバックアップを戻す。
    /// 他のプロセスが作ったものは消さない。復元できなかったバックアップは保持し、手動復旧の余地を残す。
    /// </summary>
    /// <returns>元へ戻せず残した退避物のパス。</returns>
    private static List<string> RestoreFromBackup(
        List<(string Original, string Backup)> backups,
        string outputRoot,
        IReadOnlyList<string>? placed = null,
        IReadOnlyList<string>? createdDirectories = null)
    {
        RemovePlaced(placed ?? [], createdDirectories ?? []);
        var retained = new List<string>();

        for (var index = backups.Count - 1; index >= 0; index--)
        {
            var (original, backup) = backups[index];
            try
            {
                ValidateExtractionDestinationPath(outputRoot, original);

                if (!Path.Exists(original))
                {
                    var isDirectory = Directory.Exists(backup);
                    if (isDirectory || File.Exists(backup))
                    {
                        if (isDirectory)
                            MoveWithRetry(() => Directory.Move(backup, original), backup);
                        else
                            MoveWithRetry(() => File.Move(backup, original), backup);
                        Logger.Log($"バックアップから復元しました: {backup} -> {original}");
                    }
                    else
                    {
                        retained.Add(backup);
                        Logger.Log($"バックアップが見つからず復元できませんでした: {backup} -> {original}", LogLevel.Warning);
                    }
                }
                else
                {
                    retained.Add(backup);
                    Logger.Log($"元の場所に別の項目があるため復元を見送りました（バックアップは保持）: {backup}", LogLevel.Warning);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                if (ex is not SecurityException && Path.Exists(original) && !Path.Exists(backup))
                {
                    Logger.Log($"バックアップから復元しました（例外の後に確認）: {backup} -> {original} ({ex.Message})", LogLevel.Warning);
                    continue;
                }
                retained.Add(backup);
                Logger.Log($"バックアップからの復元に失敗しました（手動復旧可能）: {backup} -> {original} ({ex.Message})", LogLevel.Warning);
            }
        }

        return retained;
    }

    /// <summary>
    /// ロールバックで、今回置いたファイルと、今回作って空になったフォルダーを取り除く。
    /// フォルダーは再帰削除しない（他のプロセスが中に作ったものを消さないため）。
    /// </summary>
    private static void RemovePlaced(IReadOnlyList<string> placed, IReadOnlyList<string> createdDirectories)
    {
        static void TryRemove(string path, Action remove)
        {
            try
            {
                LockedFileRetryPolicy.Execute(remove, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"復元前の残骸除去に失敗しました: {path} ({ex.Message})", LogLevel.Warning);
            }
        }

        for (var index = placed.Count - 1; index >= 0; index--)
        {
            var path = placed[index];
            TryRemove(path, () =>
            {
                if (!File.Exists(path))
                    return;
                RemoveReadOnlyAttributes(path);
                File.Delete(path);
            });
        }

        for (var index = createdDirectories.Count - 1; index >= 0; index--)
        {
            var path = createdDirectories[index];
            TryRemove(path, () =>
            {
                var directory = new DirectoryInfo(path);
                if (!directory.Exists || directory.EnumerateFileSystemInfos().Any())
                    return;
                directory.Attributes &= ~FileAttributes.ReadOnly;
                directory.Delete();
            });
        }
    }

    /// <summary>
    /// ファイルまたはディレクトリの読み取り専用属性を削除する
    /// </summary>
    /// <param name="path">対象のファイルまたはディレクトリパス</param>
    internal static void RemoveReadOnlyAttributes(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var fileInfo = new FileInfo(path);
                if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return;
                if (fileInfo.Attributes.HasFlag(FileAttributes.ReadOnly))
                    fileInfo.Attributes &= ~FileAttributes.ReadOnly;
            }
            else if (Directory.Exists(path))
            {
                var dirInfo = new DirectoryInfo(path);
                if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return;
                RemoveReadOnlyAttributesIterative(dirInfo);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Logger.Log($"読み取り専用属性の削除処理でエラーが発生しました: {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// 指定されたディレクトリとその内容に対して、反復的に読み取り専用属性を解除します
    /// </summary>
    /// <param name="dirInfo">対象ディレクトリの DirectoryInfo インスタンス</param>
    private static void RemoveReadOnlyAttributesIterative(DirectoryInfo dirInfo)
    {
        if (!dirInfo.Exists) return;

        var stack = new Stack<DirectoryInfo>();
        stack.Push(dirInfo);

        while (stack.Count > 0)
        {
            var currentDir = stack.Pop();

            try
            {
                if (ArchiveCompressor.IsExcludedReparseEntry(currentDir.FullName, currentDir.Attributes, File.GetAttributes))
                    continue;
                if (currentDir.Attributes.HasFlag(FileAttributes.ReadOnly))
                    currentDir.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"ディレクトリ属性変更失敗: {currentDir.FullName}: {ex.Message}");
            }

            try
            {
                foreach (var file in currentDir.GetFiles())
                {
                    try
                    {
                        if (ArchiveCompressor.IsExcludedReparseEntry(file.FullName, file.Attributes, File.GetAttributes))
                            continue;
                        if (file.Attributes.HasFlag(FileAttributes.ReadOnly))
                            file.Attributes &= ~FileAttributes.ReadOnly;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                    {
                        Logger.Log($"ファイル属性変更エラー（無視）: {file.FullName}: {ex.Message}", LogLevel.Warning);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"ディレクトリアクセスエラー（ファイル属性変更中）: {currentDir.FullName}: {ex.Message}", LogLevel.Warning);
            }

            try
            {
                foreach (var subDir in currentDir.GetDirectories())
                {
                    if (!ArchiveCompressor.IsExcludedReparseEntry(subDir.FullName, subDir.Attributes, File.GetAttributes))
                        stack.Push(subDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"サブディレクトリアクセスエラー: {currentDir.FullName}: {ex.Message}", LogLevel.Warning);
            }
        }
    }
}

/// <summary>危険なエントリ名の拒否。書庫の破損とは区別して分類する。</summary>
internal sealed class UnsafeArchiveEntryException(string message) : InvalidOperationException(message);
