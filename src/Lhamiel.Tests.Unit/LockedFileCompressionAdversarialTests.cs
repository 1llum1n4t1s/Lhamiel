using System.Text;
using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// ロック中ファイル（書き込み中・FileShare.Read で開かれたまま）を含む圧縮処理に対する嫌がらせテスト。
/// プロセスがファイルをロックしたまま圧縮できるか、かつ一時ファイルが残らないかを検証する。
/// 「ロック入力」の同値クラスを代表させるため、1MB ラウンドトリップ・書き込み中・事前キャンセル・
/// 通常ファイルとの混在・Flat モードの 5 件に絞っている。
/// 判定: 残す（他プロセスが握ったままのファイルを 7z.dll が読めることは、実ファイルのロックと実アーカイブでしか証明できない）。
/// FileShare.None で握られた（読めず、スキップされる）ファイルは CompressFilesAsyncTests が持つ。
/// </summary>
[Collection("Sequential")]
public class LockedFileCompressionAdversarialTests
{
    /// <summary>テスト前後で SevenZip_* 一時ディレクトリが増えていないことを確認する。</summary>
    private static string[] SnapshotLhamielTempDirs() =>
        Directory.GetDirectories(Path.GetTempPath(), "SevenZip_*");

    private static void AssertNoNewLhamielTempDirs(string[] snapshot)
    {
        var leaked = Directory.GetDirectories(Path.GetTempPath(), "SevenZip_*").Except(snapshot);
        Assert.Empty(leaked);
    }

    private static Task<int> CompressAsync(
        IEnumerable<string> sources, string archivePath, CancellationToken cancellationToken, Settings? settings = null) =>
        ArchiveCompressor.CompressFilesAsync(
            sources, archivePath, Format.Zip, null, cancellationToken,
            settingsOverride: settings ?? IncludeRootSettings());

    /// <summary>@adversarial @category boundary @severity high。1MB のロック中ファイルの内容がラウンドトリップで一致する（大サイズコピー時のデータ損失なし）。</summary>
    [Fact]
    public async Task LockedFile_1MB_ContentPreservedAfterRoundTrip()
    {
        var snapshot = SnapshotLhamielTempDirs();
        using var temp = TestDirectory.Create("LockedFileAdversarialTest");
        var content = new byte[1024 * 1024];
        new Random(42).NextBytes(content);  // シード固定で再現可能
        var srcFile = Path.Combine(temp.Path, "large_locked.bin");
        File.WriteAllBytes(srcFile, content);
        var archivePath = Path.Combine(temp.Path, "out.zip");
        var extractDir = Path.Combine(temp.Path, "extracted");
        Directory.CreateDirectory(extractDir);

        // ファイルを排他ロック中に圧縮
        await using (var lockStream = new FileStream(srcFile, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            await CompressAsync([srcFile], archivePath, TestContext.Current.CancellationToken);
        }

        await ArchiveExtractor.ExtractArchive(archivePath, extractDir, null, null, false, TestContext.Current.CancellationToken);
        var extractedFile = Assert.Single(Directory.GetFiles(extractDir, "*.bin", SearchOption.AllDirectories));
        Assert.Equal(content, File.ReadAllBytes(extractedFile));
        AssertNoNewLhamielTempDirs(snapshot);
    }

    /// <summary>@adversarial @category concurrency @severity medium。ロック中ファイルに別スレッドが書き込み続けている間も圧縮できる（書き込み中スナップショット）。</summary>
    [Fact]
    public async Task LockedFile_ActivelyWrittenFile_CanBeCompressed()
    {
        var snapshot = SnapshotLhamielTempDirs();
        using var temp = TestDirectory.Create("LockedFileAdversarialTest");
        var srcFile = Path.Combine(temp.Path, "active_write.log");
        File.WriteAllText(srcFile, "initial content");
        var archivePath = Path.Combine(temp.Path, "out.zip");
        using var writeCts = new CancellationTokenSource();
        using var fileOpenedSignal = new SemaphoreSlim(0, 1);
#pragma warning disable xUnit1051 // writeTask は writeCts で独立管理するため TestContext.CT は不使用
        var writeTask = Task.Run(async () =>
        {
            try
            {
                // FileShare.ReadWrite: 他プロセスの読み書きを許可しつつファイルを占有（NLog の典型的なパターン）。
                // ただし 7z.dll の FileShare.Read オープンとは非互換なため、ロック検出の対象になる。
                await using var fs = new FileStream(srcFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                fileOpenedSignal.Release(); // ファイルが開かれたことを通知
                while (!writeCts.Token.IsCancellationRequested)
                {
                    fs.Seek(0, SeekOrigin.End);
                    var bytes = Encoding.UTF8.GetBytes($"\nline at {DateTime.Now:HH:mm:ss.fff}");
                    await fs.WriteAsync(bytes, writeCts.Token);
                    await Task.Delay(5, writeCts.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
#pragma warning restore xUnit1051
        try
        {
            // write タスクがファイルを開くまで待機してから圧縮（競合を防ぐ）
            await fileOpenedSignal.WaitAsync(TestContext.Current.CancellationToken);

            await CompressAsync([srcFile], archivePath, TestContext.Current.CancellationToken);
        }
        finally
        {
            // 書き込みスレッドを止めてファイルハンドルを解放してから後始末（TestDirectory の削除を成功させる）。
            writeCts.Cancel();
            await writeTask;
        }

        Assert.Equal(["active_write.log"], ArchiveFileNames(archivePath));
        AssertNoNewLhamielTempDirs(snapshot);
    }

    /// <summary>@adversarial @category resource @severity critical。キャンセル済みトークンで呼んだ場合、一時ファイルが残らず出力ファイルも残らない。</summary>
    [Fact]
    public async Task LockedFile_PreCancelledToken_NoTempFilesAndNoOutputLeft()
    {
        var snapshot = SnapshotLhamielTempDirs();
        using var temp = TestDirectory.Create("LockedFileAdversarialTest");
        var srcFile = Path.Combine(temp.Path, "file.txt");
        File.WriteAllText(srcFile, "hello");
        var archivePath = Path.Combine(temp.Path, "out.zip");
        await using var lockStream = new FileStream(srcFile, FileMode.Open, FileAccess.Write, FileShare.Read);
        using var cts = new CancellationTokenSource();
        cts.Cancel();  // 事前キャンセル

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CompressAsync([srcFile], archivePath, cts.Token));

        Assert.False(File.Exists(archivePath), "キャンセル後に出力ファイルが残っている");
        AssertNoNewLhamielTempDirs(snapshot);
    }

    /// <summary>@adversarial @category state @severity medium。ロック中ファイルと通常ファイルが混在する場合、両方がアーカイブに含まれる。</summary>
    [Fact]
    public async Task LockedFile_MixedWithNormalFiles_BothIncludedInArchive()
    {
        var snapshot = SnapshotLhamielTempDirs();
        using var temp = TestDirectory.Create("LockedFileAdversarialTest");
        var srcDir = Path.Combine(temp.Path, "src");
        WriteFiles(srcDir, "locked.txt", "normal.txt");
        var archivePath = Path.Combine(temp.Path, "out.zip");
        await using var lockStream = new FileStream(
            Path.Combine(srcDir, "locked.txt"), FileMode.Open, FileAccess.Write, FileShare.Read);

        await CompressAsync([srcDir], archivePath, TestContext.Current.CancellationToken);

        Assert.Equal(["src/locked.txt", "src/normal.txt"], ArchiveFileNames(archivePath));
        AssertNoNewLhamielTempDirs(snapshot);
    }

    /// <summary>@adversarial @category type @severity medium。ロック中ファイルを Flat モードで圧縮すると相対パスにスラッシュが含まれない（サブフォルダが消えてファイル名だけになる）。</summary>
    [Fact]
    public async Task LockedFile_FlatMode_RelativePathHasNoSlash()
    {
        var snapshot = SnapshotLhamielTempDirs();
        using var temp = TestDirectory.Create("LockedFileAdversarialTest");
        var srcDir = Path.Combine(temp.Path, "src");
        WriteFiles(srcDir, "sub/flat_locked.txt");
        var archivePath = Path.Combine(temp.Path, "out.zip");
        await using var lockStream = new FileStream(
            Path.Combine(srcDir, "sub", "flat_locked.txt"), FileMode.Open, FileAccess.Write, FileShare.Read);

        await CompressAsync(
            [srcDir], archivePath, TestContext.Current.CancellationToken,
            new Settings { DirectoryStructureMode = DirectoryStructureMode.Flat });

        Assert.Equal(["flat_locked.txt"], ArchiveFileNames(archivePath));
        AssertNoNewLhamielTempDirs(snapshot);
    }
}
