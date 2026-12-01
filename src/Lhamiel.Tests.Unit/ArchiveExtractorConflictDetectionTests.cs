using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <c>ArchiveExtractor.DetectExtractionConflicts</c> のテスト。
/// 実 ZIP と実フォルダーを突き合わせ、衝突した名前の一覧を全体で比べる。
/// </summary>
[Collection("Sequential")]
public sealed class ArchiveExtractorConflictDetectionTests : IClassFixture<ExtractorNativeWarmup>, IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("ExtractConflict");

    public void Dispose() => _temp.Dispose();

    private string ZipOf(params (string Name, string Content)[] entries)
        => ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "a.zip"), entries);

    private string Out => Path.Combine(_temp.Path, "out");

    private string[] Detect(string zip, bool normalizeUnicode = true)
        => [.. ArchiveExtractor.DetectExtractionConflicts(zip, Out, normalizeUnicode, cancellationToken: TestContext.Current.CancellationToken)
            .Select(g => g.ConflictingName).Order(StringComparer.Ordinal)];

    [Fact]
    public void ExistingFileWithSameName_IsReportedAsConflict()
    {
        var zip = ZipOf(("a.txt", "new"), ("b.txt", "new"));
        ExtractorTestFiles.Write(Path.Combine(Out, "a.txt"), "old");

        Assert.Equal(["a.txt"], Detect(zip));
    }

    [Fact]
    public void ConflictGroup_HoldsArchiveSideAndExistingSide()
    {
        var zip = ZipOf(("a.txt", "new!"));
        var existing = Path.Combine(Out, "a.txt");
        ExtractorTestFiles.Write(existing, "old");

        var group = Assert.Single(ArchiveExtractor.DetectExtractionConflicts(zip, Out, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            [(zip, "a.txt", 4L), (existing, "a.txt", 3L)],
            group.Entries.Select(e => (e.FullPath, e.RelativePath, e.FileSize)));
    }

    [Fact]
    public void NothingExistsInOutput_ReturnsNoConflicts()
    {
        Assert.Empty(Detect(ZipOf(("a.txt", "new"))));
    }

    [Fact]
    public void ExistingDirectoryWithSameDirectoryEntry_IsMergedWithoutConflict()
    {
        var zip = ZipOf(("dir/", ""), ("dir/new.txt", "new"));
        Directory.CreateDirectory(Path.Combine(Out, "dir"));

        Assert.Empty(Detect(zip));
    }

    [Fact]
    public void DirectoryEntryOverExistingFile_IsReportedAsTypeConflict()
    {
        var zip = ZipOf(("clash/", ""), ("clash/inner.txt", "x"));
        ExtractorTestFiles.Write(Path.Combine(Out, "clash"), "file");

        Assert.Equal(["clash"], Detect(zip));
    }

    [Fact]
    public void FileEntryOverExistingDirectory_IsReportedAsTypeConflict()
    {
        var zip = ZipOf(("clash", "file"));
        Directory.CreateDirectory(Path.Combine(Out, "clash"));

        Assert.Equal(["clash"], Detect(zip));
    }

    [Fact]
    public void IgnoredSystemFileAlreadyExisting_IsNotReported()
    {
        var zip = ZipOf(("Thumbs.db", "x"), ("__MACOSX/a", "x"));
        ExtractorTestFiles.Write(Path.Combine(Out, "Thumbs.db"), "old");
        ExtractorTestFiles.Write(Path.Combine(Out, "__MACOSX", "a"), "old");

        Assert.Empty(Detect(zip));
    }

    [Fact]
    public void ParentTraversalEntry_IsSkippedByTheBoundaryGuard()
    {
        // 7z ライブラリは ".." を取り除いた名前を返す。取り除かれた名前は出力先の内側として比較される。
        var zip = ZipOf(("../a.txt", "new"));
        ExtractorTestFiles.Write(Path.Combine(_temp.Path, "a.txt"), "outside");

        Assert.Empty(Detect(zip));
    }

    [Fact]
    public void UnreadableArchive_ReturnsNoConflicts()
    {
        var broken = Path.Combine(_temp.Path, "broken.zip");
        File.WriteAllText(broken, "not an archive");

        Assert.Empty(Detect(broken));
    }

    [Fact]
    public void CancelledToken_Throws()
    {
        var zip = ZipOf(("a.txt", "new"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => ArchiveExtractor.DetectExtractionConflicts(zip, Out, cancellationToken: cts.Token));
    }
}
