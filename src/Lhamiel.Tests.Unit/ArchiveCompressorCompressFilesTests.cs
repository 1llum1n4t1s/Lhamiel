using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveCompressor.CompressFilesAsync"/>（cognitive 7 + Core 16）の公開動作。実 7z.dll で実アーカイブを作り、
/// 成果物（ArchiveReader.Items）・出力ファイルの有無・戻り値（アクセス不能でスキップした件数）・進捗の順序を確かめる。
/// 判定: 残す（圧縮の writer・Save・出力の確定とスキップ処理は、ネイティブ DLL を通した実アーカイブでしか証明できない。
/// パスの計算・除外・衝突の判定は ShouldExcludeFileTests・ScanSourceFilesTests・DetectConflictsTests が持つ）。
/// 設定は settingsOverride で固定し、グローバルな SettingsManager.Instance（他クラスが書き換える）に依存しない。
/// </summary>
public class CompressFilesAsyncTests
{
    private static Task<int> CompressAsync(
        IEnumerable<string> sources,
        string output,
        Format format = Format.Zip,
        IProgress<ProgressInfo>? progress = null,
        List<(string fullPath, string relativePath)>? resolvedFiles = null,
        Settings? settings = null,
        string? password = null,
        CancellationToken cancellationToken = default) =>
        ArchiveCompressor.CompressFilesAsync(
            sources, output, format, progress, cancellationToken,
            resolvedFiles, settings ?? IncludeRootSettings(), password);

    [Fact]
    public async Task NoSourcePaths()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => CompressAsync([], Path.Combine(temp.Path, "out.zip"), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(App.Text("Error.NoFilesToCompress"), exception.Message);
    }

    [Fact]
    public async Task AFolderWithTwoFiles()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt", "sub/b.txt");
        var output = Path.Combine(temp.Path, "out.zip");

        var skipped = await CompressAsync([source], output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, skipped);
        Assert.Equal(["Source/a.txt", "Source/sub/b.txt"], ArchiveFileNames(output));
    }

    [Fact]
    public async Task AnExistingOutputIsReplaced()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        WriteFiles(temp.Path, "new.txt");
        var output = Path.Combine(temp.Path, "out.zip");
        File.WriteAllText(output, "not an archive");

        await CompressAsync([Path.Combine(temp.Path, "new.txt")], output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["new.txt"], ArchiveFileNames(output));
    }

    /// <summary>出力先が圧縮元フォルダーの中でも、作成中・完成後のアーカイブ自身は圧縮対象に入らない。</summary>
    [Fact]
    public async Task AnOutputInsideTheSourceFolder()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "a.txt");
        var output = Path.Combine(source, "out.zip");

        await CompressAsync([source], output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/a.txt"], ArchiveFileNames(output));
    }

    [Fact]
    public async Task AFolderStructureWithFlat()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "sub/flat.txt");
        var output = Path.Combine(temp.Path, "out.zip");

        await CompressAsync(
            [source], output, settings: new Settings { DirectoryStructureMode = DirectoryStructureMode.Flat },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["flat.txt"], ArchiveFileNames(output));
    }

    /// <summary>
    /// 走査で「空」と判定されたフォルダー（実体には除外ファイルだけが残る）を実フォルダーのまま writer.Add に渡すと、
    /// ライブラリの AddRecursive が再走査して除外ファイルを復活させていた（RTK レビュー #1 EMPTY-DIR-LEAK）。
    /// 空のマーカー経由の追加でこれが起きないことを、生成アーカイブの ArchiveReader.Items で確かめる。
    /// </summary>
    [Fact]
    public async Task AnEmptyFolderEntryWhoseRealFolderStillHoldsExcludedFiles()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "keep.txt", "logs/secret.log");
        var output = Path.Combine(temp.Path, "out.zip");
        List<(string fullPath, string relativePath)> resolved =
        [
            (Path.Combine(source, "keep.txt"), "Source/keep.txt"),
            (Path.Combine(source, "logs"), "Source/logs/"),
        ];

        await CompressAsync([source], output, resolvedFiles: resolved, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Source/keep.txt"], ArchiveFileNames(output));
        Assert.Equal(["Source/logs"], ArchiveDirectoryNames(output).Where(n => n.EndsWith("logs", StringComparison.Ordinal)));
    }

    /// <summary>空フォルダーの印は追跡対象の staging 内に作り、処理後に残さない。staging が無ければ %TEMP% に作る。</summary>
    [Fact]
    public async Task TheEmptyFolderMarkerStaysInsideTheStagingDirectory()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var staging = Directory.CreateDirectory(Path.Combine(temp.Path, $"Lhamiel_Temp_{Guid.NewGuid():N}")).FullName;
        var output = Path.Combine(staging, "out.zip");

        var inStaging = ArchiveCompressor.CreateEmptyDirectoryMarker(output);
        var direct = ArchiveCompressor.CreateEmptyDirectoryMarker(Path.Combine(temp.Path, "out.zip"));
        Directory.Delete(inStaging);
        Directory.Delete(direct);

        Assert.Equal(staging, Path.GetDirectoryName(inStaging));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Path.GetDirectoryName(direct));

        var empty = Directory.CreateDirectory(Path.Combine(temp.Path, "Source", "Empty")).FullName;
        await ArchiveCompressor.CompressFilesCoreAsync(
            [empty], output, Format.Zip, cancellationToken: TestContext.Current.CancellationToken,
            resolvedFiles: [(empty, "Empty/")], settingsOverride: IncludeRootSettings());

        Assert.Equal([output], Directory.GetFileSystemEntries(staging));
        Assert.Equal(["Empty"], ArchiveDirectoryNames(output));
    }

    /// <summary>FileShare.None で他プロセスが握るファイル（Visual Studio の .vsidx 等）は、ライブラリが AccessException を投げる。1 件で全体を止めず、残りで続ける。</summary>
    [Fact]
    public async Task AFileLockedWithFileShareNone()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "readable.txt", "locked.bin");
        using var lockHandle = new FileStream(
            Path.Combine(source, "locked.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var output = Path.Combine(temp.Path, "out.zip");

        var skipped = await CompressAsync([source], output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, skipped);
        Assert.Equal(["Source/readable.txt"], ArchiveFileNames(output));
    }

    [Fact]
    public async Task AFileLockedWithFileShareNoneWhilePasswordProtected()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "readable.txt", "locked.bin");
        using var lockHandle = new FileStream(
            Path.Combine(source, "locked.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var output = Path.Combine(temp.Path, "out.zip");

        var skipped = await CompressAsync([source], output, password: "secret-pass", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, skipped);
        Assert.Equal(["Source/readable.txt"], ArchiveFileNames(output, "secret-pass"));
    }

    [Fact]
    public async Task APasswordProtectedFolderWithNothingLocked()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        WriteFiles(source, "readable.txt");
        var output = Path.Combine(temp.Path, "out.zip");

        var skipped = await CompressAsync([source], output, password: "secret-pass", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, skipped);
    }

    /// <summary>
    /// 進捗 100% 張り付き対策の表示契約（528k ファイル / 60GB の実測で 100% 表示のまま数分固まって見えた問題）。
    /// 仕上げ表示（IsIndeterminate）が最終報告より前にあり、その後は確定パーセンテージが混ざらず、最終報告は確定 100%。
    /// </summary>
    [Fact]
    public async Task TheProgressReportsFinalizingBeforeTheFinal100()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "Source");
        for (var i = 0; i < 5; i++)
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(source).FullName, $"file{i}.txt"), new string('a', 1000));
        var reports = new List<ProgressInfo>();
        var recorder = new SyncRecordingProgress(info => { lock (reports) reports.Add(info); });

        await CompressAsync([source], Path.Combine(temp.Path, "out.zip"), progress: recorder, cancellationToken: TestContext.Current.CancellationToken);

        ProgressInfo[] snapshot;
        lock (reports) snapshot = [.. reports];
        var finalizing = App.Text("Progress.Finalizing");
        var firstFinalizing = Array.FindIndex(snapshot, i => i.IsIndeterminate && i.Status == finalizing);
        Assert.Equal(new ProgressInfo(100, ""), snapshot[^1]);
        Assert.InRange(firstFinalizing, 0, snapshot.Length - 2);
        Assert.All(snapshot[(firstFinalizing + 1)..^1], info => Assert.True(info.IsIndeterminate));
    }

    /// <summary>
    /// writer.Save が出力を開いた後に中断（キャンセル／7z 例外）されると書きかけの出力が残る不具合の回帰テスト。
    /// Save 中に届くバイト進捗でキャンセルし、実際に Save へ入ったこと（cancelledDuringSave）を確かめたうえで出力が残らないことを検証する。
    /// </summary>
    [Fact]
    public async Task CancellationWhileSavingDeletesThePartialOutput()
    {
        using var temp = TestDirectory.Create("lhamiel_compress");
        var source = Path.Combine(temp.Path, "src");
        Directory.CreateDirectory(source);
        var payload = new byte[4 * 1024 * 1024];
        new Random(42).NextBytes(payload);
        File.WriteAllBytes(Path.Combine(source, "a.bin"), payload);
        var output = Path.Combine(temp.Path, "out.zip");
        using var cts = new CancellationTokenSource();
        var cancelledDuringSave = false;
        var progress = new SyncRecordingProgress(info =>
        {
            if (cancelledDuringSave) return;
            if (!info.IsIndeterminate && info.Status.Length == 0)
            {
                cancelledDuringSave = true;
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CompressAsync([source], output, progress: progress, cancellationToken: cts.Token));

        Assert.True(cancelledDuringSave, "Save 中の進捗に到達せずキャンセルが発火していない（テストが何も検証していない）");
        Assert.False(File.Exists(output), $"部分ファイルが残っている: {output}");
    }
}
