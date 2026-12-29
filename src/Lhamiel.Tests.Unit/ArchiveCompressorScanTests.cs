using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveCompressor.ScanSourceFiles"/>（cognitive 87 のラムダ）の入力形・ディレクトリ構造モード・空フォルダー・
/// 隠し属性・ジャンクション・重複排除・失敗の報告。実ディレクトリを走査するサービス寄りのテストで、
/// 判定: 残す（走査と空フォルダー検出・DFS・祖先の記録は実ファイル系でしか証明できない。除外規則の判定は
/// ShouldExcludeFileTests と GitignoreMatcher*Tests が持つ）。
/// ネストした除外ルールファイルの走査は ScanSourceFilesNestedIgnoreTests、列挙失敗は ArchiveCompressorScanFailureTests。
/// </summary>
public class ScanSourceFilesTests
{
    private static Task<List<(string fullPath, string relativePath)>> ScanAsync(
        string[] sources,
        DirectoryStructureMode mode,
        GitignoreMatcher? matcher = null,
        bool? normalizeUnicode = null,
        bool? includeHiddenAndSystem = null,
        IProgress<ProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        ArchiveCompressor.ScanSourceFiles(
            [.. sources], matcher ?? GitignoreMatcher.Empty, cancellationToken,
            dirModeOverride: mode,
            normalizeUnicodeOverride: normalizeUnicode,
            includeHiddenAndSystemEntriesOverride: includeHiddenAndSystem,
            progress: progress);

    [Fact]
    public async Task ASingleFile()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        WriteFiles(temp.Path, "a.txt");
        var file = Path.Combine(temp.Path, "a.txt");

        var result = await ScanAsync([file], DirectoryStructureMode.IncludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([(file, "a.txt")], result);
    }

    [Fact]
    public async Task ASingleFileThatTheMatcherExcludes()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        WriteFiles(temp.Path, "debug.log");

        var result = await ScanAsync(
            [Path.Combine(temp.Path, "debug.log")], DirectoryStructureMode.IncludeRoot,
            GitignoreMatcher.Compile(["*.log"]), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ASingleFileWithADecomposedNameWhileNormalizing()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var decomposed = "が.txt";
        WriteFiles(temp.Path, decomposed);

        var result = await ScanAsync(
            [Path.Combine(temp.Path, decomposed)], DirectoryStructureMode.IncludeRoot,
            normalizeUnicode: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["が.txt"], result.Select(e => e.relativePath));
    }

    [Fact]
    public async Task ASingleFileWithADecomposedNameWithoutNormalizing()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var decomposed = "が.txt";
        WriteFiles(temp.Path, decomposed);

        var result = await ScanAsync(
            [Path.Combine(temp.Path, decomposed)], DirectoryStructureMode.IncludeRoot,
            normalizeUnicode: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([decomposed], result.Select(e => e.relativePath));
    }

    [Fact]
    public async Task APathThatDoesNotExist()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var missing = Path.Combine(temp.Path, "missing");

        var exception = await Assert.ThrowsAsync<FileNotFoundException>(
            () => ScanAsync([missing], DirectoryStructureMode.IncludeRoot, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(App.Text("Error.PathNotFound", missing), exception.Message);
    }

    [Fact]
    public async Task AFolderListedTwice()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt");

        var result = await ScanAsync([source, source], DirectoryStructureMode.IncludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/a.txt"], RelativePaths(result));
    }

    [Fact]
    public async Task AFolderWithIncludeRoot()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt", "sub/b.txt");

        var result = await ScanAsync([source], DirectoryStructureMode.IncludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/a.txt", "Source/sub/b.txt"], RelativePaths(result));
    }

    [Fact]
    public async Task AFolderWithExcludeRoot()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt", "sub/b.txt");

        var result = await ScanAsync([source], DirectoryStructureMode.ExcludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["a.txt", "sub/b.txt"], RelativePaths(result));
    }

    [Fact]
    public async Task AFolderWithFlat()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt", "sub/b.txt");

        var result = await ScanAsync([source], DirectoryStructureMode.Flat, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["a.txt", "b.txt"], RelativePaths(result));
    }

    [Fact]
    public async Task EmptySubfoldersWithIncludeRoot()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        Directory.CreateDirectory(Path.Combine(source, "EmptyDir"));
        Directory.CreateDirectory(Path.Combine(source, "EmptyNested", "SubEmpty"));
        WriteFiles(source, "HasFiles/test.txt", "root.txt");

        var result = await ScanAsync([source], DirectoryStructureMode.IncludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "Source/EmptyDir/",
                "Source/EmptyNested/",
                "Source/EmptyNested/SubEmpty/",
                "Source/HasFiles/test.txt",
                "Source/root.txt",
            ],
            RelativePaths(result));
    }

    [Fact]
    public async Task AnEmptySubfolderWithFlat()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        Directory.CreateDirectory(Path.Combine(source, "EmptyDir"));
        WriteFiles(source, "test.txt");

        var result = await ScanAsync([source], DirectoryStructureMode.Flat, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["test.txt"], RelativePaths(result));
    }

    /// <summary>空のルートは IncludeRoot ならルート自身を空フォルダーとして残し、ExcludeRoot では相対パスが "." になるため残さない。</summary>
    [Fact]
    public async Task AnEmptyRootWithExcludeRoot()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Empty");
        Directory.CreateDirectory(source);

        var result = await ScanAsync([source], DirectoryStructureMode.ExcludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result);
    }

    /// <summary>中身がすべて除外された入れ子のフォルダーは、祖先まで含めて空フォルダーとして残る。</summary>
    [Fact]
    public async Task AFolderWhoseFilesAreAllExcluded()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "keep.txt", "logs/secret.log");

        var result = await ScanAsync(
            [source], DirectoryStructureMode.IncludeRoot, GitignoreMatcher.Compile(["*.log"]),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/keep.txt", "Source/logs/"], RelativePaths(result));
    }

    [Fact]
    public async Task AHiddenFolderWhenHiddenEntriesAreIncluded()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt", ".git/config");
        File.SetAttributes(Path.Combine(source, ".git"), FileAttributes.Directory | FileAttributes.Hidden);

        var result = await ScanAsync(
            [source], DirectoryStructureMode.IncludeRoot, includeHiddenAndSystem: true,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/.git/config", "Source/a.txt"], RelativePaths(result));
    }

    [Fact]
    public async Task AHiddenFolderWhenHiddenEntriesAreExcluded()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt", ".git/config");
        File.SetAttributes(Path.Combine(source, ".git"), FileAttributes.Directory | FileAttributes.Hidden);

        var result = await ScanAsync(
            [source], DirectoryStructureMode.IncludeRoot, includeHiddenAndSystem: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/a.txt"], RelativePaths(result));
    }

    /// <summary>ジャンクションは辿らない（自己参照のループと、ツリー外のファイルの混入を防ぐ）。</summary>
    [Fact]
    public async Task AJunctionToAFolderOutsideTheSource()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt");
        WriteFiles(temp.Path, "Outside/secret.txt");
        DirectoryJunction.Create(Path.Combine(source, "link"), Path.Combine(temp.Path, "Outside"));

        var result = await ScanAsync([source], DirectoryStructureMode.IncludeRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/a.txt"], RelativePaths(result));
    }

    /// <summary>
    /// 列挙の属性にだけ ReparsePoint が付く項目（クラウドのプレースホルダー）は、パスの属性に無ければ格納する。
    /// リンクは除外し、判定できなければ除外して失敗に数える。
    /// </summary>
    [Fact]
    public void AnEntryEnumeratedAsAReparsePointIsCheckedAgainByItsPath()
    {
        ArchiveCompressor.ReparseEntryCheck[] results =
        [
            ArchiveCompressor.CheckReparseEntry("placeholder", _ => FileAttributes.Archive),
            ArchiveCompressor.CheckReparseEntry("link", _ => FileAttributes.Directory | FileAttributes.ReparsePoint),
            ArchiveCompressor.CheckReparseEntry("denied", _ => throw new UnauthorizedAccessException()),
        ];

        Assert.Equal(
            [
                ArchiveCompressor.ReparseEntryCheck.Include,
                ArchiveCompressor.ReparseEntryCheck.Exclude,
                ArchiveCompressor.ReparseEntryCheck.Unreadable,
            ],
            results);
    }

    /// <summary>MotW 伝播・読み取り専用解除・合計サイズの走査が共有する判定。</summary>
    [Theory]
    [InlineData(FileAttributes.Directory, FileAttributes.Directory, false)]
    [InlineData(FileAttributes.ReparsePoint, FileAttributes.Archive, false)]
    [InlineData(FileAttributes.ReparsePoint, FileAttributes.ReparsePoint, true)]
    public void OnlyARealLinkIsExcluded(FileAttributes enumerated, FileAttributes byPath, bool expected) =>
        Assert.Equal(expected, ArchiveCompressor.IsExcludedReparseEntry("item", enumerated, _ => byPath));

    [Fact]
    public async Task TheFinalProgressReportCountsEveryInspectedEntry()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt");
        var statuses = new List<string>();
        var progress = new SyncRecordingProgress(info => statuses.Add(info.Status));

        await ScanAsync([source], DirectoryStructureMode.IncludeRoot, progress: progress, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(App.Text("Progress.ScanningFiles", 2L), statuses[^1]);
    }

    [Fact]
    public async Task ACancelledToken()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ScanAsync([source], DirectoryStructureMode.IncludeRoot, cancellationToken: cts.Token));
    }

    /// <summary>進捗の報告中に届いたキャンセルが、走査を中断して伝わる。</summary>
    [Fact]
    public async Task CancellationRequestedWhileTheProgressIsReported()
    {
        using var temp = TestDirectory.Create("lhamiel_scan");
        var source = Path.Combine(temp.Path, "Source");
        Directory.CreateDirectory(Path.Combine(source, "empty", "child"));
        using var cts = new CancellationTokenSource();
        var progress = new SyncRecordingProgress(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ScanAsync([source], DirectoryStructureMode.IncludeRoot, progress: progress, cancellationToken: cts.Token));
    }
}
