using System.Text;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <c>ArchiveExtractor.ExtractArchive</c> / <c>ExtractArchiveAsync</c> / <c>ShouldShowOverwriteDialog</c> のテスト。
/// 実 ZIP を一時フォルダーへ展開して、公開された木を全体で比べる（準備に実ファイルと 7z.dll を使うサービス階層）。
/// </summary>
[Collection("Sequential")]
public class ArchiveExtractorTests : IClassFixture<ExtractorNativeWarmup>
{
    private static string[] Snapshot(string root) => ExtractorTestFiles.Snapshot(root);

    private static string Zip(string path, params (string Name, string Content)[] entries)
        => ExtractorTestFiles.Zip(path, entries);

    private static Task Extract(string archive, string output, IReadOnlyList<string>? overwriteCheckPaths = null)
        => ArchiveExtractor.ExtractArchive(
            archive,
            output,
            cancellationToken: TestContext.Current.CancellationToken,
            overwriteCheckPaths: overwriteCheckPaths);

    [Fact]
    public async Task ExtractArchive_SingleRootFolder_PublishesTreeUnderArchiveFolder()
    {
        using var temp = TestDirectory.Create("ExtractSingleRoot");
        var zip = Zip(Path.Combine(temp.Path, "ProjectA.zip"),
            ("ProjectA/readme.txt", "Project A Readme"),
            ("ProjectA/files/config.txt", "Configuration"),
            ("ProjectA/files/data/data.txt", "Data content"));
        var baseOutput = Path.Combine(temp.Path, "extract_output");

        var output = ArchiveExtractor.ResolveArchiveOutputDirectory(
            ArchiveExtractor.GetBaseOutputDirectory(zip, baseOutput), zip);
        await Extract(zip, output);

        Assert.Equal(
            [
                "ProjectA/",
                "ProjectA/files/",
                "ProjectA/files/config.txt=Configuration",
                "ProjectA/files/data/",
                "ProjectA/files/data/data.txt=Data content",
                "ProjectA/readme.txt=Project A Readme",
            ],
            Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_MultipleRootFolders_PublishesEachRoot()
    {
        using var temp = TestDirectory.Create("ExtractMultiRoot");
        var zip = Zip(Path.Combine(temp.Path, "ProjectB.zip"),
            ("folder1/file1.txt", "File 1"),
            ("folder2/file2.txt", "File 2"));
        var output = ArchiveExtractor.ResolveArchiveOutputDirectory(
            ArchiveExtractor.GetBaseOutputDirectory(zip, Path.Combine(temp.Path, "extract_output")), zip);

        await Extract(zip, output);

        Assert.Equal(
            ["folder1/", "folder1/file1.txt=File 1", "folder2/", "folder2/file2.txt=File 2"],
            Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_MacOsxFolder_IsNotPublished()
    {
        using var temp = TestDirectory.Create("ExtractMacosx");
        var zip = Zip(Path.Combine(temp.Path, "ProjectD.zip"),
            ("__MACOSX/.DS_Store", "macOS metadata"),
            ("ProjectD/README.md", "Project D Readme"),
            ("ProjectD/src/main.txt", "Source content"));
        var output = Path.Combine(temp.Path, "extract_output");

        await Extract(zip, output, overwriteCheckPaths: [Path.Combine(output, "ProjectD")]);

        Assert.Equal(
            ["ProjectD/", "ProjectD/README.md=Project D Readme", "ProjectD/src/", "ProjectD/src/main.txt=Source content"],
            Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_IgnoredSystemFiles_AreNotPublishedAtAnyDepthOrCase()
    {
        using var temp = TestDirectory.Create("ExtractIgnoredFiles");
        var zip = Zip(Path.Combine(temp.Path, "ProjectE.zip"),
            ("ProjectE/README.md", "Project E Readme"),
            ("ProjectE/desktop.ini", "Windows folder metadata"),
            ("ProjectE/Thumbs.db", "Windows thumbnail cache"),
            ("ProjectE/.DS_Store", "macOS folder metadata"),
            ("ProjectE/sub/data.txt", "Data content"),
            ("ProjectE/sub/DESKTOP.INI", "upper-case desktop.ini"));
        var output = Path.Combine(temp.Path, "extract_output");

        await Extract(zip, output);

        Assert.Equal(
            ["ProjectE/", "ProjectE/README.md=Project E Readme", "ProjectE/sub/", "ProjectE/sub/data.txt=Data content"],
            Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_NfdEntryName_IsPublishedAsStored()
    {
        using var temp = TestDirectory.Create("ExtractNfd");
        var nfdRootName = "é".Normalize(NormalizationForm.FormD);
        var zip = Zip(Path.Combine(temp.Path, "nfd.zip"), ($"{nfdRootName}/a.txt", "a"));
        var output = Path.Combine(temp.Path, "output");

        await Extract(zip, output);

        Assert.Equal([nfdRootName + "/", nfdRootName + "/a.txt=a"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_MissingArchive_ThrowsFileNotFound()
    {
        using var temp = TestDirectory.Create("ExtractMissing");
        var missing = Path.Combine(temp.Path, "missing.zip");

        var exception = await Assert.ThrowsAsync<FileNotFoundException>(
            () => Extract(missing, Path.Combine(temp.Path, "out")));

        Assert.Equal(App.Text("Error.ArchiveNotFound", missing), exception.Message);
    }

    [Fact]
    public async Task ExtractArchive_CancelledBeforeStart_ThrowsAndCreatesNoOutput()
    {
        using var temp = TestDirectory.Create("ExtractCancelled");
        var zip = Zip(Path.Combine(temp.Path, "a.zip"), ("a.txt", "a"));
        var output = Path.Combine(temp.Path, "out");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ArchiveExtractor.ExtractArchive(zip, output, cancellationToken: cts.Token));

        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task ExtractArchive_ParentTraversalEntry_IsConfinedInsideOutput()
    {
        using var temp = TestDirectory.Create("ExtractZipSlip");
        var zip = Zip(Path.Combine(temp.Path, "evil.zip"), ("../escaped.txt", "escaped"));
        var output = Path.Combine(temp.Path, "work", "out");
        Directory.CreateDirectory(Path.Combine(temp.Path, "work"));

        await Extract(zip, output);

        Assert.Equal(["out/", "out/escaped.txt=escaped"], Snapshot(Path.Combine(temp.Path, "work")));
    }

    /// <summary>
    /// 圧縮終了直後の自プロセスロックや Defender 瞬間ロックを擬装。
    /// <c>LockedFileRetryPolicy</c> 経由のリトライで救済され、最終的に正しく展開できることを検証する
    /// （以前は <c>SHARING_VIOLATION (0x80070020)</c> で即 throw して展開できなかった）。
    /// ロックは初回の試行より後、最初のリトライ待機（200ms±25%）より前に手放す。
    /// </summary>
    [Fact]
    public async Task ExtractArchive_ArchiveBrieflyLockedAtOpen_RetriesAndSucceeds()
    {
        using var temp = TestDirectory.Create("ExtractLocked");
        var zip = Zip(Path.Combine(temp.Path, "locked.zip"), ("hello.txt", "hello locked world"));
        var output = Path.Combine(temp.Path, "extracted");

        using var gate = new ExtractorBriefLock(zip, holdMilliseconds: 100);
        await Extract(zip, output);
        await gate.Released;

        Assert.Equal(["hello.txt=hello locked world"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchiveAsync_WithoutParentWindow_ExtractsDirectly()
    {
        using var temp = TestDirectory.Create("ExtractAsync");
        var zip = Zip(Path.Combine(temp.Path, "a.zip"), ("a/b.txt", "b"));
        var output = Path.Combine(temp.Path, "out");

        await ArchiveExtractor.ExtractArchiveAsync(zip, output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["a/", "a/b.txt=b"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchiveAsync_CancelledBeforeStart_ThrowsAndCreatesNoOutput()
    {
        using var temp = TestDirectory.Create("ExtractAsyncCancelled");
        var zip = Zip(Path.Combine(temp.Path, "a.zip"), ("a.txt", "a"));
        var output = Path.Combine(temp.Path, "out");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ArchiveExtractor.ExtractArchiveAsync(zip, output, cancellationToken: cts.Token));

        Assert.False(Directory.Exists(output));
    }

    /// <summary>
    /// デスクトップに上書き対象のフォルダがない場合、上書き確認ダイアログを表示しないこと（過去の不具合の回帰防止）
    /// </summary>
    [Fact]
    public void ShouldShowOverwriteDialog_OutputExistsButCheckedTargetDoesNot_ReturnsFalse()
    {
        using var temp = TestDirectory.Create("OverwriteDialogMissing");

        var result = ArchiveExtractor.ShouldShowOverwriteDialog(temp.Path, [Path.Combine(temp.Path, "ProjectD")]);

        Assert.False(result);
    }

    [Fact]
    public void ShouldShowOverwriteDialog_OutputExistsAndNoCheckPaths_ReturnsTrue()
    {
        using var temp = TestDirectory.Create("OverwriteDialogNoPaths");

        Assert.True(ArchiveExtractor.ShouldShowOverwriteDialog(temp.Path, overwriteCheckPaths: null));
    }

    [Fact]
    public void ShouldShowOverwriteDialog_OneOfSeveralCheckPathsExists_ReturnsTrue()
    {
        using var temp = TestDirectory.Create("OverwriteDialogOne");
        var existing = Path.Combine(temp.Path, "existing");
        Directory.CreateDirectory(existing);

        var result = ArchiveExtractor.ShouldShowOverwriteDialog(
            temp.Path,
            [Path.Combine(temp.Path, "nonexistent"), existing, Path.Combine(temp.Path, "another_nonexistent")]);

        Assert.True(result);
    }
}
