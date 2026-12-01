using System.Security;
using System.Text.RegularExpressions;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// 一時フォルダ方式の最終配置（<c>ArchiveExtractor.MoveExtractedFilesAsync</c>）と、通常展開の上書き準備
/// （<c>ArchiveExtractor.PrepareExistingTargetsForOverwrite</c>）が
/// DESIGN.md の不変条件「Existing outputs use backup/restore semantics」を守ることの回帰テスト。
/// <para>
/// この経路は既存衝突がある GUI 展開のすべてが通る。以前は既存ファイルを
/// <c>File.Move(overwrite: true)</c> で即上書きし、宛先ファイル・ディレクトリ衝突は
/// <c>File.Delete</c> / <c>Directory.Delete(recursive)</c> で消していたため、途中で
/// 失敗すると上書き済みの原本を復元できなかった（実質データ損失）。
/// </para>
/// <para>
/// 「途中で失敗」は、後続の宛先を保護フォルダー（Windows フォルダー）を指すジャンクションにして起こす。
/// 共有違反の失敗は <c>LockedFileRetryPolicy</c> が約 1.5 秒リトライしてから失敗するが、
/// 復元の契約は失敗の種類に依らない（例外種別で絞らず全件を戻す）ため、待たずに決定的に失敗する経路を使う。
/// </para>
/// </summary>
[Collection("Sequential")]
public class ExtractionOverwriteAtomicityTests
{
    private static void Write(string path, string content) => ExtractorTestFiles.Write(path, content);

    private static string[] Snapshot(string root) => ExtractorTestFiles.Snapshot(root);

    /// <summary>置き換えようとすると保護フォルダー判定で失敗するリンク（Windows フォルダーへのジャンクション）を作る。</summary>
    private static void CreateProtectedLink(string linkPath)
        => DirectoryJunction.Create(linkPath, Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    [Fact]
    public async Task 移動成功時_既存は置き換わりバックアップが残らない()
    {
        using var temp = TestDirectory.Create("MoveAtomicOk");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(Path.Combine(src, "sub", "b.txt"), "new-b");
        Write(Path.Combine(dst, "a.txt"), "orig-a");
        Write(Path.Combine(dst, "sub", "b.txt"), "orig-b");

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken);

        Assert.Equal(["a.txt=new-a", "sub/", "sub/b.txt=new-b"], Snapshot(dst));
    }

    [Fact]
    public async Task 移動途中で失敗_先に上書きした原本が復元される()
    {
        using var temp = TestDirectory.Create("MoveAtomicFail");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        // 列挙順で 01 が先、99 が後になるよう命名する
        Write(Path.Combine(src, "01_first.txt"), "new-first");
        Write(Path.Combine(src, "99_protected"), "new-protected");
        Write(Path.Combine(dst, "01_first.txt"), "orig-first");
        CreateProtectedLink(Path.Combine(dst, "99_protected"));

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken));

        // 先に処理された 01_first.txt の原本が戻っていること（ここが以前は失われていた）
        Assert.Equal(["01_first.txt=orig-first", "99_protected@"], Snapshot(dst));
    }

    [Fact]
    public async Task スキップ指定した既存ファイルは退避されず残る()
    {
        using var temp = TestDirectory.Create("MoveAtomicSkip");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "keep.txt"), "new-keep");
        Write(Path.Combine(src, "replace.txt"), "new-replace");
        Write(Path.Combine(dst, "keep.txt"), "orig-keep");
        Write(Path.Combine(dst, "replace.txt"), "orig-replace");

        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep.txt" };
        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, skip, TestContext.Current.CancellationToken);

        // 宛先ディレクトリ全体を退避する実装だと keep.txt が失われる
        Assert.Equal(["keep.txt=orig-keep", "replace.txt=new-replace"], Snapshot(dst));
    }

    [Fact]
    public async Task 読み取り専用の既存ファイルも退避して置き換えられる()
    {
        using var temp = TestDirectory.Create("MoveAtomicRo");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "ro.txt"), "new-ro");
        var target = Path.Combine(dst, "ro.txt");
        Write(target, "orig-ro");
        File.SetAttributes(target, FileAttributes.ReadOnly);

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken);

        // ReadOnly のまま退避したバックアップも破棄できていること（残っていれば一覧に出る）
        Assert.Equal(["ro.txt=new-ro"], Snapshot(dst));
    }

    [Fact]
    public async Task 宛先ディレクトリをファイルで置き換える衝突_失敗時にディレクトリが復元される()
    {
        using var temp = TestDirectory.Create("MoveAtomicDirClash");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        // 01_clash は「宛先がディレクトリ・ソースがファイル」のパス型衝突（列挙順で先に処理される）
        Write(Path.Combine(src, "01_clash"), "new-clash-as-file");
        Write(Path.Combine(src, "99_protected"), "new-protected");
        Write(Path.Combine(dst, "01_clash", "inner.txt"), "orig-inner");
        CreateProtectedLink(Path.Combine(dst, "99_protected"));

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken));

        // 以前は Directory.Delete(recursive: true) で消していたため、この木ごと戻らなかった
        Assert.Equal(["01_clash/", "01_clash/inner.txt=orig-inner", "99_protected@"], Snapshot(dst));
    }

    [Fact]
    public async Task 宛先がファイルのパス型衝突_ディレクトリに置き換わり原本は破棄される()
    {
        using var temp = TestDirectory.Create("MoveAtomicDestFile");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(dst, "orig-dst-as-file");

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken);

        Assert.Equal(["dst/", "dst/a.txt=new-a", "src/"], Snapshot(temp.Path));
    }

    [Fact]
    public async Task 宛先がファイルでスキップ指定_既存ファイルは置き換わらず残る()
    {
        using var temp = TestDirectory.Create("MoveAtomicDestFileSkip");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(dst, "orig-dst-as-file");

        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dst" };
        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, skip, TestContext.Current.CancellationToken);

        Assert.Equal(["dst=orig-dst-as-file", "src/", "src/a.txt=new-a"], Snapshot(temp.Path));
    }

    [Fact]
    public async Task 空ディレクトリも宛先に作られる()
    {
        using var temp = TestDirectory.Create("MoveAtomicEmptyDir");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Directory.CreateDirectory(Path.Combine(src, "empty", "nested"));

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken);

        Assert.Equal(["empty/", "empty/nested/"], Snapshot(dst));
    }

    [Fact]
    public async Task 展開ツリーの中にリンクがある_公開前に拒否され既存もリンク先も変わらない()
    {
        using var temp = TestDirectory.Create("MoveAtomicSourceLink");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        var outside = Path.Combine(temp.Path, "outside");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(Path.Combine(dst, "a.txt"), "orig-a");
        Write(Path.Combine(outside, "x.txt"), "preserve");
        DirectoryJunction.Create(Path.Combine(src, "link"), outside);

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken));

        Assert.Equal(["a.txt=orig-a"], Snapshot(dst));
        Assert.Equal(["x.txt=preserve"], Snapshot(outside));
    }

    [Fact]
    public async Task 展開ツリーの一時ルート自体がリンク_公開前に拒否されリンク先は変わらない()
    {
        using var temp = TestDirectory.Create("MoveAtomicSourceRootLink");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        var outside = Path.Combine(temp.Path, "outside");
        Write(Path.Combine(outside, "x.txt"), "preserve");
        DirectoryJunction.Create(src, outside);

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken));

        Assert.Equal(["x.txt=preserve"], Snapshot(outside));
    }

    [Fact]
    public async Task 宛先の配下にリンクがある_公開前に拒否されリンク先は変わらない()
    {
        using var temp = TestDirectory.Create("MoveAtomicDestLink");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        var outside = Path.Combine(temp.Path, "outside");
        Write(Path.Combine(src, "sub", "b.txt"), "new-b");
        Write(Path.Combine(outside, "x.txt"), "preserve");
        Directory.CreateDirectory(dst);
        DirectoryJunction.Create(Path.Combine(dst, "sub"), outside);

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, null, TestContext.Current.CancellationToken));

        Assert.Equal(["x.txt=preserve"], Snapshot(outside));
    }

    [Fact]
    public void 上書き準備_指定した既存パスを退避して元の場所を空ける()
    {
        using var temp = TestDirectory.Create("PrepareMovesExisting");
        var dst = Path.Combine(temp.Path, "dst");
        var target = Path.Combine(dst, "a.txt");
        Write(target, "orig-a");

        var backups = ArchiveExtractor.PrepareExistingTargetsForOverwrite([target], dst, CancellationToken.None);

        var (original, backup) = Assert.Single(backups);
        Assert.Equal(target, original);
        Assert.Matches("^" + Regex.Escape(target) + @"\.Lhamiel_backup_[0-9a-f]{32}$", backup);
        Assert.Equal([Path.GetFileName(backup) + "=orig-a"], Snapshot(dst));
    }

    [Fact]
    public void 上書き準備_存在しない指定パスは退避しない()
    {
        using var temp = TestDirectory.Create("PrepareMissing");
        var dst = Path.Combine(temp.Path, "dst");
        Directory.CreateDirectory(dst);

        var backups = ArchiveExtractor.PrepareExistingTargetsForOverwrite(
            [Path.Combine(dst, "none.txt")], dst, CancellationToken.None);

        Assert.Empty(backups);
    }

    [Fact]
    public void 上書き準備_指定パスが無ければ出力先そのものを退避する()
    {
        using var temp = TestDirectory.Create("PrepareOutputRoot");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(dst, "a.txt"), "orig-a");

        var backups = ArchiveExtractor.PrepareExistingTargetsForOverwrite(null, dst, CancellationToken.None);

        var (original, _) = Assert.Single(backups);
        Assert.Equal(dst, original);
    }

    [Fact]
    public void 上書き準備_途中で失敗_先に退避した原本が復元される()
    {
        using var temp = TestDirectory.Create("PrepareFail");
        var dst = Path.Combine(temp.Path, "dst");
        var outside = Path.Combine(temp.Path, "outside");
        var first = Path.Combine(dst, "a.txt");
        Write(first, "orig-a");
        Write(Path.Combine(outside, "inner.txt"), "preserve");
        DirectoryJunction.Create(Path.Combine(dst, "link"), outside);

        // 2 件目はリンクの内側を指すので、退避の前に拒否される。
        Assert.Throws<InvalidOperationException>(() => ArchiveExtractor.PrepareExistingTargetsForOverwrite(
            [first, Path.Combine(dst, "link", "inner.txt")], dst, CancellationToken.None));

        Assert.Equal(["a.txt=orig-a", "link@"], Snapshot(dst));
        Assert.Equal(["inner.txt=preserve"], Snapshot(outside));
    }

    [Fact]
    public void 既存対象の退避直後にキャンセル_原本が復元される()
    {
        using var temp = TestDirectory.Create("MoveAtomicCancel");
        var dst = Path.Combine(temp.Path, "dst");
        var target = Path.Combine(dst, "existing.txt");
        Write(target, "original");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            ArchiveExtractor.PrepareExistingTargetsForOverwrite([target], dst, cts.Token));

        Assert.Equal(["existing.txt=original"], Snapshot(dst));
    }
}
