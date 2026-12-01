using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 一時コピー廃止後の直接パス圧縮に対する嫌がらせテスト。
/// 全ファイルを事前コピーしていたフローを廃止し、元パスを直接 writer.Add() に渡す
/// 方式に変更したことで新たに露出した攻撃面をカバーする。
/// 判定: 残す（元パスを 7z.dll へ直接渡した結果と、ライブラリの一時ディレクトリ（SevenZip_*）が残らないことは、
/// 実アーカイブを作る経路でしか証明できない）。
/// </summary>
[Collection("Sequential")]
public class DirectPathCompressionAdversarialTests
{
    /// <summary>テスト前後で SevenZip_* 一時ディレクトリが増えていないことを確認する。</summary>
    private static string[] SnapshotTempDirs() =>
        Directory.GetDirectories(Path.GetTempPath(), "SevenZip_*");

    private static void AssertNoLeakedTempDirs(string[] snapshot)
    {
        var leaked = Directory.GetDirectories(Path.GetTempPath(), "SevenZip_*").Except(snapshot);
        Assert.Empty(leaked);
    }

    private static Task<int> CompressAsync(
        IEnumerable<string> sources, string archivePath, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null) =>
        ArchiveCompressor.CompressFilesAsync(
            sources, archivePath, Format.Zip, progress, cancellationToken,
            settingsOverride: IncludeRootSettings());

    // ==============================
    // 境界値・極端入力
    // ==============================

    /// <summary>@adversarial @category boundary @severity high。空ファイル（0 バイト）を直接パスで圧縮してもクラッシュしない。以前はコピー時に特殊処理していたが、直接パスでは 7z.dll に直接渡される。</summary>
    [Fact]
    public async Task ZeroByteFile_DirectPath_CompressesWithoutCrash()
    {
        var snapshot = SnapshotTempDirs();
        using var temp = TestDirectory.Create("DirectPathAdversarial");
        var emptyFile = Path.Combine(temp.Path, "empty.txt");
        File.WriteAllBytes(emptyFile, []);
        var archivePath = Path.Combine(temp.Path, "out.zip");

        await CompressAsync([emptyFile], archivePath, TestContext.Current.CancellationToken);

        Assert.Equal(["empty.txt"], ArchiveFileNames(archivePath));
        AssertNoLeakedTempDirs(snapshot);
    }

    /// <summary>@adversarial @category boundary @severity medium。読み取り専用ファイルを直接パスで圧縮してもクラッシュしない。</summary>
    [Fact]
    public async Task ReadOnlyFile_DirectPath_CompressesWithoutCrash()
    {
        var snapshot = SnapshotTempDirs();
        using var temp = TestDirectory.Create("DirectPathAdversarial");
        var file = Path.Combine(temp.Path, "readonly.txt");
        File.WriteAllText(file, "読み取り専用テスト");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var archivePath = Path.Combine(temp.Path, "out.zip");

        try
        {
            await CompressAsync([file], archivePath, TestContext.Current.CancellationToken);

            Assert.Equal(["readonly.txt"], ArchiveFileNames(archivePath));
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal); // 後始末のために読み取り専用を解除
        }
        AssertNoLeakedTempDirs(snapshot);
    }

    // ==============================
    // 並行性・レースコンディション
    // ==============================

    /// <summary>
    /// @adversarial @category concurrency @severity high。ファイルを追加している途中（Save の前）にキャンセルされても、
    /// 出力が残らず一時ディレクトリが残留しない（ライブラリ側の UpdateCallback.Dispose() で確実に削除されることを検証）。
    /// 準備フェーズの進捗（1 件目）で同期的にキャンセルするので、タイミングに依存しない。
    /// </summary>
    [Fact]
    public async Task CancellationDuringCompression_NoTempDirLeak()
    {
        var snapshot = SnapshotTempDirs();
        using var temp = TestDirectory.Create("DirectPathAdversarial");
        List<string> files = [];
        for (var i = 0; i < 3; i++)
        {
            var file = Path.Combine(temp.Path, $"file_{i}.bin");
            File.WriteAllBytes(file, new byte[10 * 1024]);
            files.Add(file);
        }
        var archivePath = Path.Combine(temp.Path, "out.zip");
        using var cts = new CancellationTokenSource();
        var preparing = App.Text("Progress.PreparingCompression", 1, 3);
        var progress = new SyncRecordingProgress(info =>
        {
            if (info.Status == preparing)
                cts.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CompressAsync(files, archivePath, cts.Token, progress));

        Assert.False(File.Exists(archivePath), "キャンセル後に不完全なアーカイブが残っている");
        AssertNoLeakedTempDirs(snapshot);
    }

    // ==============================
    // 状態遷移の矛盾
    // ==============================

    // 走査後のファイル消失は FileDeletionTimingTests.DeletedBeforeAdd_SkippedAndArchiveCreated が検証する。

    /// <summary>
    /// @adversarial @category state @severity medium。空のディレクトリのみを圧縮した場合、root 自身を空ディレクトリエントリとして含む
    /// 有効なアーカイブを作る (codex P2 #3384620482)。走査時のディレクトリ一覧は子ディレクトリだけを含むため、
    /// root マーカーを追加しないと addedCount==0 guard が「全ソースアクセス不能」という誤ったエラーで中止していた。
    /// addedCount==0 guard は「スキャン後に全ファイルが消えた」等の本当に空のケース専用 (FileDeletionTimingTests.AllFilesDeleted_ThrowsInvalidOperation)。
    /// </summary>
    [Fact]
    public async Task EmptyDirectoryOnly_CreatesArchiveWithRootDirEntry()
    {
        using var temp = TestDirectory.Create("DirectPathAdversarial");
        var emptySubDir = Path.Combine(temp.Path, "empty_folder");
        Directory.CreateDirectory(emptySubDir);
        var archivePath = Path.Combine(temp.Path, "out.zip");

        await CompressAsync([emptySubDir], archivePath, TestContext.Current.CancellationToken);

        Assert.Equal(["empty_folder"], ArchiveDirectoryNames(archivePath));
    }

    // ==============================
    // 環境異常・カオステスト
    // ==============================

    /// <summary>@adversarial @category chaos @severity high。出力先ディレクトリが存在しない場合に自動作成される。</summary>
    [Fact]
    public async Task OutputDirDoesNotExist_CreatesAutomatically()
    {
        using var temp = TestDirectory.Create("DirectPathAdversarial");
        var file = Path.Combine(temp.Path, "test.txt");
        File.WriteAllText(file, "テスト");
        var archivePath = Path.Combine(temp.Path, "non", "existent", "path", "out.zip");

        await CompressAsync([file], archivePath, TestContext.Current.CancellationToken);

        Assert.Equal(["test.txt"], ArchiveFileNames(archivePath));
    }
}
