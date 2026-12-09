using Lhamiel.Util;
using Xunit;
using LzhArchiveCreateReport = Kagayoi.UnLhaRe.ArchiveCreateReport;
using LzhArchiveEntry = Kagayoi.UnLhaRe.ArchiveEntry;
using LzhArchiveProgress = Kagayoi.UnLhaRe.ArchiveProgress;
using LzhArchiveSourceEntry = Kagayoi.UnLhaRe.ArchiveSourceEntry;
using LzhCompressionMethod = Kagayoi.UnLhaRe.CompressionMethod;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// LZH 経路の <c>ArchiveExtractor.DetectExtractionConflicts</c> のテスト。
/// backend の境界だけを偽物にして一覧を渡し、実フォルダーと突き合わせた衝突名を全体で比べる。
/// ZIP 側の同種の契約は <see cref="ArchiveExtractorConflictDetectionTests"/> が持つ。
/// </summary>
[Collection("Sequential")]
public sealed class ArchiveExtractorLzhConflictDetectionTests : IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("LzhConflict");
    private readonly ILzhArchiveBackend _previousBackend = LzhArchiveBackendProvider.Current;

    public void Dispose()
    {
        LzhArchiveBackendProvider.Current = _previousBackend;
        _temp.Dispose();
    }

    private string Archive => Path.Combine(_temp.Path, "a.lzh");

    private string Out => Path.Combine(_temp.Path, "out");

    private static LzhArchiveEntry FileEntry(string name, ulong size = 1) => new(name, "-lh0-", size, size, false, 0, 2);

    private static LzhArchiveEntry DirEntry(string name) => new(name, "-lhd-", 0, 0, true, 0, 2);

    private void Archived(params LzhArchiveEntry[] entries) =>
        LzhArchiveBackendProvider.Current = new ListOnlyBackend(entries);

    private string[] Detect(bool normalizeUnicode = true) =>
        [.. ArchiveExtractor.DetectExtractionConflicts(Archive, Out, normalizeUnicode, cancellationToken: TestContext.Current.CancellationToken)
            .Select(g => g.ConflictingName).Order(StringComparer.Ordinal)];

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void ExistingFileWithSameName_IsReportedAsConflict()
    {
        Archived(FileEntry("a.txt"), FileEntry("b.txt"));
        Write(Path.Combine(Out, "a.txt"), "old");

        Assert.Equal(["a.txt"], Detect());
    }

    [Fact]
    public void ConflictGroup_HoldsArchiveSideAndExistingSide()
    {
        Archived(FileEntry("a.txt", size: 4));
        var existing = Path.Combine(Out, "a.txt");
        Write(existing, "old");

        var group = Assert.Single(ArchiveExtractor.DetectExtractionConflicts(Archive, Out, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            [(Archive, "a.txt", 4L), (existing, "a.txt", 3L)],
            group.Entries.Select(e => (e.FullPath, e.RelativePath, e.FileSize)));
    }

    [Fact]
    public void BackslashSeparatedEntryName_IsReportedWithForwardSlashes()
    {
        Archived(FileEntry(@"dir\a.txt"));
        Write(Path.Combine(Out, "dir", "a.txt"), "old");

        Assert.Equal(["dir/a.txt"], Detect());
    }

    [Fact]
    public void NothingExistsInOutput_ReturnsNoConflicts()
    {
        Archived(FileEntry("a.txt"));

        Assert.Empty(Detect());
    }

    [Fact]
    public void ExistingDirectoryWithSameDirectoryEntry_IsMergedWithoutConflict()
    {
        Archived(DirEntry("dir"), FileEntry("dir/new.txt"));
        Directory.CreateDirectory(Path.Combine(Out, "dir"));

        Assert.Empty(Detect());
    }

    [Fact]
    public void DirectoryEntryOverExistingFile_IsReportedAsTypeConflict()
    {
        Archived(DirEntry("clash"), FileEntry("clash/inner.txt"));
        Write(Path.Combine(Out, "clash"), "file");

        Assert.Equal(["clash"], Detect());
    }

    [Fact]
    public void FileEntryOverExistingDirectory_IsReportedAsTypeConflict()
    {
        Archived(FileEntry("clash"));
        Directory.CreateDirectory(Path.Combine(Out, "clash"));

        Assert.Equal(["clash"], Detect());
    }

    [Fact]
    public void IgnoredSystemFileAlreadyExisting_IsNotReported()
    {
        Archived(FileEntry("Thumbs.db"), FileEntry("__MACOSX/a"));
        Write(Path.Combine(Out, "Thumbs.db"), "old");
        Write(Path.Combine(Out, "__MACOSX", "a"), "old");

        Assert.Empty(Detect());
    }

    [Fact]
    public void ParentTraversalEntry_IsSkippedByTheBoundaryGuard()
    {
        Archived(FileEntry("../a.txt"));
        Write(Path.Combine(_temp.Path, "a.txt"), "outside");

        Assert.Empty(Detect());
    }

    [Fact]
    public void DecomposedEntryNameOverExistingDecomposedFile_IsReportedEvenWhenNormalizing()
    {
        // NFC 正規化の ON でも、生の名前（NFD）で残っている既存ファイルとの衝突を取りこぼさない。
        var decomposed = "é.txt";
        Archived(FileEntry(decomposed));
        Write(Path.Combine(Out, decomposed), "old");

        Assert.Equal([decomposed], Detect(normalizeUnicode: true));
    }

    [Fact]
    public void CancelledToken_Throws()
    {
        Archived(FileEntry("a.txt"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => ArchiveExtractor.DetectExtractionConflicts(Archive, Out, cancellationToken: cts.Token));
    }

    private sealed class ListOnlyBackend(IReadOnlyList<LzhArchiveEntry> entries) : ILzhArchiveBackend
    {
        public IReadOnlyList<LzhArchiveEntry> List(
            string archive,
            CancellationToken cancellationToken = default,
            IProgress<LzhArchiveProgress>? progress = null) => entries;

        public void Extract(
            string archive,
            string destination,
            IReadOnlyList<string>? selectedNames,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public LzhArchiveCreateReport Create(
            string output,
            IReadOnlyList<LzhArchiveSourceEntry> entries,
            LzhCompressionMethod method,
            IProgress<LzhArchiveProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
