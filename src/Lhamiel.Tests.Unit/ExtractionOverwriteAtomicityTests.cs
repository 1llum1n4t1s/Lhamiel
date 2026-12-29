using System.Security;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// 一時フォルダ方式の最終配置（<c>ArchiveExtractor.MoveExtractedFilesAsync</c>）が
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

    /// <summary>競合画面で置換を決めた項目の配置表。</summary>
    private static Dictionary<string, string?> Replace(params string[] keys)
        => keys.ToDictionary(key => key, key => (string?)key);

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

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, Replace("a.txt", "sub/b.txt"), TestContext.Current.CancellationToken);

        Assert.Equal(["a.txt=new-a", "sub/", "sub/b.txt=new-b"], Snapshot(dst));
    }

    [Fact]
    public async Task 移動途中で失敗_先に上書きした原本が復元される()
    {
        using var temp = TestDirectory.Create("MoveAtomicFail");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "01_first.txt"), "new-first");
        Write(Path.Combine(src, "99_protected"), "new-protected");
        Write(Path.Combine(dst, "01_first.txt"), "orig-first");
        CreateProtectedLink(Path.Combine(dst, "99_protected"));

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, Replace("01_first.txt", "99_protected"), TestContext.Current.CancellationToken));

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

        var skip = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["keep.txt"] = null, ["replace.txt"] = "replace.txt" };
        var placed = await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, skip, TestContext.Current.CancellationToken);

        Assert.Equal(["keep.txt=orig-keep", "replace.txt=new-replace"], Snapshot(dst));
        Assert.Equal([Path.Combine(dst, "replace.txt")], placed);
    }

    /// <summary>競合検出 → 選択 → 配置表 → 配置を通す。<paramref name="select"/> は各競合で (書庫側, 既存側) を選ぶ。</summary>
    private static async Task<IReadOnlyList<string>> ResolveAndMove(
        string src, string dst, Func<string, (bool Incoming, bool Existing)> select)
    {
        var conflicts = ArchiveExtractor.DetectFileSystemConflicts(src, dst);
        var selected = new List<string>();
        foreach (var conflict in conflicts)
        {
            var (incoming, existing) = select(conflict.ConflictingName);
            if (incoming) selected.Add(conflict.Entries[0].FullPath);
            if (existing) selected.Add(conflict.Entries[1].FullPath);
        }

        var placements = ArchiveExtractor.PlanPlacements(src, dst, conflicts, selected, TestContext.Current.CancellationToken);
        return await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, placements, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task 両方選択_既存を残して番号付きで置き他の競合も失わない()
    {
        using var temp = TestDirectory.Create("MoveKeepBoth");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(Path.Combine(src, "a_1.txt"), "new-a1");
        Write(Path.Combine(dst, "a.txt"), "orig-a");
        Write(Path.Combine(dst, "a_1.txt"), "orig-a1");
        Write(Path.Combine(dst, "other.txt"), "orig-other");

        var placed = await ResolveAndMove(src, dst, name => (true, name == "a.txt"));

        Assert.Equal(["a.txt=orig-a", "a_1.txt=new-a1", "a_2.txt=new-a", "other.txt=orig-other"], Snapshot(dst));
        Assert.Equal(["a_1.txt", "a_2.txt"], placed.Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true, false, new[] { "dir/", "dir/x.txt=new-x" })]
    [InlineData(true, true, new[] { "dir=orig-file", "dir_1/", "dir_1/x.txt=new-x" })]
    [InlineData(false, true, new[] { "dir=orig-file" })]
    public async Task 書庫のフォルダーと同名の既存ファイル(bool incoming, bool existing, string[] expected)
    {
        using var temp = TestDirectory.Create("MoveDirOverFile");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "dir", "x.txt"), "new-x");
        Write(Path.Combine(dst, "dir"), "orig-file");

        await ResolveAndMove(src, dst, _ => (incoming, existing));

        Assert.Equal(expected, Snapshot(dst));
    }

    [Fact]
    public async Task 入れ子のフォルダーと既存ファイルで両方選択_番号付きの名前の下へ配下を置く()
    {
        using var temp = TestDirectory.Create("MoveNestedDirBoth");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a", "dir", "sub", "y.txt"), "new-y");
        Directory.CreateDirectory(Path.Combine(src, "a", "dir", "empty"));
        Write(Path.Combine(src, "a", "dir_1", "z.txt"), "new-z");
        Write(Path.Combine(dst, "a", "dir"), "orig-file");

        var placed = await ResolveAndMove(src, dst, _ => (true, true));

        Assert.Equal(
            [
                "a/", "a/dir=orig-file", "a/dir_1/", "a/dir_1/z.txt=new-z",
                "a/dir_2/", "a/dir_2/empty/", "a/dir_2/sub/", "a/dir_2/sub/y.txt=new-y",
            ],
            Snapshot(dst));
        Assert.Contains(Path.Combine(dst, "a", "dir_2", "sub", "y.txt"), placed);
    }

    [Fact]
    public async Task 配置表に無い宛先が現れていたら置換せず失敗にして元へ戻す()
    {
        using var temp = TestDirectory.Create("MoveLateFile");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(Path.Combine(src, "b.txt"), "new-b");
        Write(Path.Combine(src, "c", "c.txt"), "new-c");
        Write(Path.Combine(dst, "a.txt"), "orig-a");
        Write(Path.Combine(dst, "b.txt"), "late-b");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            src, dst, Replace("A.TXT"), TestContext.Current.CancellationToken));

        Assert.Equal(["a.txt=orig-a", "b.txt=late-b"], Snapshot(dst));
    }

    [Theory]
    [InlineData("a.txt", "a_1.txt")]
    [InlineData("dir", "dir_1/late.txt")]
    [InlineData(null, "dst")]
    public async Task 計画の後に使われた名前は置換せず失敗にする(string? conflict, string late)
    {
        using var temp = TestDirectory.Create("MoveLateName");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, conflict == "dir" ? Path.Combine("dir", "x.txt") : "a.txt"), "new");
        if (conflict is not null)
            Write(Path.Combine(dst, conflict), "orig");

        var conflicts = ArchiveExtractor.DetectFileSystemConflicts(src, dst);
        var placements = ArchiveExtractor.PlanPlacements(src, dst, conflicts,
            conflicts.SelectMany(c => c.Entries.Select(e => e.FullPath)).ToList(), TestContext.Current.CancellationToken);
        var lateFile = conflict is null ? dst : Path.Combine(dst, late);
        Write(lateFile, "late");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            src, dst, placements, TestContext.Current.CancellationToken));

        Assert.Equal("late", File.ReadAllText(lateFile));
        if (conflict is not null)
            Assert.Equal("orig", File.ReadAllText(Path.Combine(dst, conflict)));
    }

    [Theory]
    [InlineData("file", false, "directory")]
    [InlineData("file", false, "link")]
    [InlineData("directory", false, "file")]
    [InlineData("file", true, "directory")]
    [InlineData("root", true, "directory")]
    public async Task 置換を決めた後に種類が変わった宛先は置換せず中止する(string before, bool incomingFolder, string after)
    {
        using var temp = TestDirectory.Create("MoveKindChanged");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        var outside = Path.Combine(temp.Path, "outside");
        Write(Path.Combine(outside, "x.txt"), "preserve");
        Write(incomingFolder ? Path.Combine(src, "item", "new.txt") : Path.Combine(src, "item"), "new");
        var target = before == "root" ? dst : Path.Combine(dst, "item");
        if (before == "directory")
            Write(Path.Combine(target, "old.txt"), "orig");
        else
            Write(target, "orig");

        var conflicts = ArchiveExtractor.DetectFileSystemConflicts(src, dst);
        var placements = ArchiveExtractor.PlanPlacements(src, dst, conflicts,
            conflicts.Select(c => c.Entries[0].FullPath).ToList(), TestContext.Current.CancellationToken);
        if (before == "directory")
            Directory.Delete(target, true);
        else
            File.Delete(target);
        if (after == "file")
            Write(target, "late");
        else if (after == "link")
            DirectoryJunction.Create(target, outside);
        else
            Write(Path.Combine(target, "late.txt"), "late");
        var changed = Snapshot(temp.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            src, dst, placements, TestContext.Current.CancellationToken));

        Assert.Equal(changed, Snapshot(temp.Path));
    }

    [Fact]
    public async Task 除外対象の既存は失敗にせず残しフォルダー同士は統合する()
    {
        using var temp = TestDirectory.Create("MoveIgnoredExisting");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "Thumbs.db"), "new-thumbs");
        Write(Path.Combine(src, "__MACOSX", "m.txt"), "new-mac");
        Write(Path.Combine(src, "sub", "b.txt"), "new-b");
        Write(Path.Combine(dst, "Thumbs.db"), "orig-thumbs");
        Write(Path.Combine(dst, "__MACOSX"), "orig-mac");
        Write(Path.Combine(dst, "sub", "a.txt"), "orig-a");

        await ResolveAndMove(src, dst, _ => (false, true));

        Assert.Equal(
            ["Thumbs.db=orig-thumbs", "__MACOSX=orig-mac", "sub/", "sub/a.txt=orig-a", "sub/b.txt=new-b"],
            Snapshot(dst));
    }

    [Fact]
    public async Task 宛先がファイルで両方選択_既存を残して別名のフォルダーへ置く()
    {
        using var temp = TestDirectory.Create("MoveDestFileBoth");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "a.txt"), "new-a");
        Write(dst, "orig-dst-as-file");

        await ResolveAndMove(src, dst, _ => (true, true));

        Assert.Equal(["dst=orig-dst-as-file", "dst_1/", "dst_1/a.txt=new-a", "src/"], Snapshot(temp.Path));
    }

    [Fact]
    public void 退避物が一時的にロックされていても破棄する()
    {
        using var temp = TestDirectory.Create("DiscardLocked");
        var original = Path.Combine(temp.Path, "a.txt");
        var backup = original + ".backup";
        Write(backup, "old");
        using var held = new ExtractorBriefLock(backup, 60);

        ArchiveExtractor.DiscardBackups([(original, backup)], temp.Path);

        Assert.False(File.Exists(backup));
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

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, Replace("ro.txt"), TestContext.Current.CancellationToken);

        Assert.Equal(["ro.txt=new-ro"], Snapshot(dst));
    }

    [Fact]
    public async Task 宛先ディレクトリをファイルで置き換える衝突_失敗時にディレクトリが復元される()
    {
        using var temp = TestDirectory.Create("MoveAtomicDirClash");
        var src = Path.Combine(temp.Path, "src");
        var dst = Path.Combine(temp.Path, "dst");
        Write(Path.Combine(src, "01_clash"), "new-clash-as-file");
        Write(Path.Combine(src, "99_protected"), "new-protected");
        Write(Path.Combine(dst, "01_clash", "inner.txt"), "orig-inner");
        CreateProtectedLink(Path.Combine(dst, "99_protected"));

        await Assert.ThrowsAsync<SecurityException>(
            () => ArchiveExtractor.MoveExtractedFilesAsync(src, dst, Replace("01_clash", "99_protected"), TestContext.Current.CancellationToken));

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

        await ArchiveExtractor.MoveExtractedFilesAsync(src, dst, Replace(""), TestContext.Current.CancellationToken);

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

        var skip = new Dictionary<string, string?> { [""] = null };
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
}
