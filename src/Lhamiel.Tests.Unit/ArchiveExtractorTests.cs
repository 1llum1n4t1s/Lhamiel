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

    private static Task Extract(string archive, string output, HashSet<string>? skip = null, IReadOnlyList<string>? overwriteCheckPaths = null, bool overwriteConfirmed = false, bool normalizeUnicode = true)
        => ArchiveExtractor.ExtractArchive(
            archive,
            output,
            overwriteConfirmed: overwriteConfirmed,
            cancellationToken: TestContext.Current.CancellationToken,
            overwriteCheckPaths: overwriteCheckPaths,
            skipRelativePaths: skip,
            normalizeUnicode: normalizeUnicode);

    // ==============================
    // ExtractArchive — 展開結果
    // ==============================

    [Fact]
    public async Task ExtractArchive_SingleRootFolder_PublishesTreeUnderArchiveFolder()
    {
        using var temp = TestDirectory.Create("ExtractSingleRoot");
        var zip = Zip(Path.Combine(temp.Path, "ProjectA.zip"),
            ("ProjectA/readme.txt", "Project A Readme"),
            ("ProjectA/files/config.txt", "Configuration"),
            ("ProjectA/files/data/data.txt", "Data content"));
        var baseOutput = Path.Combine(temp.Path, "extract_output");

        // 基準フォルダー + アーカイブ名フォルダを展開先にする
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
    public async Task ExtractArchive_SkipRelativePaths_LeavesOnlyTheSkippedFileOut()
    {
        using var temp = TestDirectory.Create("ExtractSkip");
        var zip = Zip(Path.Combine(temp.Path, "skip.zip"),
            ("a/keep.txt", "keep"),
            ("a/skip.txt", "skip"));
        var output = Path.Combine(temp.Path, "out");

        await Extract(zip, output, skip: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a/skip.txt" });

        Assert.Equal(["a/", "a/keep.txt=keep"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_NfdSkipPath_RemovesRawExtractedFile()
    {
        using var temp = TestDirectory.Create("ExtractNfdSkip");
        var nfdRootName = "é".Normalize(NormalizationForm.FormD);
        var relativePath = $"{nfdRootName}/skip.txt";
        var zip = Zip(Path.Combine(temp.Path, "nfd-skip.zip"), (relativePath, "skip me"));
        var output = Path.Combine(temp.Path, "output");

        await Extract(
            zip,
            output,
            skip: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { relativePath },
            overwriteConfirmed: true);

        Assert.Equal([nfdRootName + "/"], Snapshot(output));
    }

    // ==============================
    // ExtractArchive — 上書きと原子性
    // ==============================

    [Fact]
    public async Task ExtractArchive_OverwriteConfirmed_ReplacesOnlyTheCheckedTarget()
    {
        using var temp = TestDirectory.Create("ExtractOverwrite");
        var zip = Zip(Path.Combine(temp.Path, "ProjectD.zip"), ("ProjectD/README.md", "new"));
        var output = Path.Combine(temp.Path, "out");
        ExtractorTestFiles.Write(Path.Combine(output, "ProjectD", "README.md"), "old");
        ExtractorTestFiles.Write(Path.Combine(output, "ProjectD", "old-only.txt"), "old-only");
        ExtractorTestFiles.Write(Path.Combine(output, "sibling.txt"), "sibling");

        await Extract(zip, output, overwriteCheckPaths: [Path.Combine(output, "ProjectD")], overwriteConfirmed: true);

        Assert.Equal(["ProjectD/", "ProjectD/README.md=new", "sibling.txt=sibling"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_ExistingOutputWithoutCheckPaths_ReplacesTheWholeOutput()
    {
        using var temp = TestDirectory.Create("ExtractOverwriteAll");
        var zip = Zip(Path.Combine(temp.Path, "a.zip"), ("new.txt", "new"));
        var output = Path.Combine(temp.Path, "out");
        ExtractorTestFiles.Write(Path.Combine(output, "old.txt"), "old");

        await Extract(zip, output, overwriteConfirmed: true);

        Assert.Equal(["new.txt=new"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_MoveFailure_RestoresTheBackedUpOriginal()
    {
        using var temp = TestDirectory.Create("ExtractMoveFail");
        var zip = Zip(Path.Combine(temp.Path, "a.zip"), ("a.txt", "new-a"), ("sub/b.txt", "new-b"));
        var output = Path.Combine(temp.Path, "out");
        ExtractorTestFiles.Write(Path.Combine(output, "a.txt"), "orig-a");
        // 退避対象に含めない既存フォルダーがあると、同名フォルダーの移動が失敗する（ファイルより先に処理される）。
        ExtractorTestFiles.Write(Path.Combine(output, "sub", "existing.txt"), "existing");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Extract(
            zip, output, overwriteCheckPaths: [Path.Combine(output, "a.txt")], overwriteConfirmed: true));

        Assert.Equal(["a.txt=orig-a", "sub/", "sub/existing.txt=existing"], Snapshot(output));
    }

    [Fact]
    public async Task ExtractArchive_ProtectedOverwriteTarget_IsRejectedBeforeAnythingIsPublished()
    {
        using var temp = TestDirectory.Create("ExtractProtected");
        var zip = Zip(Path.Combine(temp.Path, "a.zip"), ("new.txt", "new"));
        var output = Path.Combine(temp.Path, "out");
        Directory.CreateDirectory(output);
        // 上書き対象が保護フォルダー（Windows フォルダー）を指すリンクのとき、退避・削除させない。
        var protectedLink = Path.Combine(output, "link");
        DirectoryJunction.Create(protectedLink, Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Extract(zip, output, overwriteCheckPaths: [protectedLink], overwriteConfirmed: true));

        Assert.Equal(
            $"'{protectedLink}' はシステムによって保護されているため、上書き展開できません。別の場所を選択してください。",
            exception.Message);
    }

    // ==============================
    // ExtractArchive — 入力の拒否・キャンセル
    // ==============================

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

    // ==============================
    // ExtractArchive — 共有違反のリトライ
    // ==============================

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

    // ==============================
    // ExtractArchiveAsync
    // ==============================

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

    // ==============================
    // ShouldShowOverwriteDialog
    // ==============================

    /// <summary>
    /// デスクトップに上書き対象のフォルダがない場合、上書き確認ダイアログを表示しないこと（過去の不具合の回帰防止）
    /// </summary>
    [Fact]
    public void ShouldShowOverwriteDialog_OutputExistsButCheckedTargetDoesNot_ReturnsFalse()
    {
        using var temp = TestDirectory.Create("OverwriteDialogMissing");

        // outputPath（親フォルダ＝デスクトップ相当）は存在するが、実際の上書き対象（ProjectD）は存在しない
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
    public void ShouldShowOverwriteDialog_EmptyCheckPaths_ReturnsFalse()
    {
        using var temp = TestDirectory.Create("OverwriteDialogEmpty");

        // 空配列は「親フォルダー直下へ展開するが置換対象なし」を表す。
        Assert.False(ArchiveExtractor.ShouldShowOverwriteDialog(temp.Path, []));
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
