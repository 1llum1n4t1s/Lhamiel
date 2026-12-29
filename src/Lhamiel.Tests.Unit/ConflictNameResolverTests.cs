using Lhamiel.Models;
using Lhamiel.Util;
using Lhamiel.View;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// 競合解決の番号付けと行の判定（<see cref="ConflictNameResolver"/> と競合ダイアログの行操作）のテスト。
/// </summary>
public class ConflictNameResolverTests
{
    [Theory]
    [InlineData("name.ext", "", "name_1.ext")]
    [InlineData("name.ext", "NAME_1.EXT", "name_2.ext")]
    [InlineData("dir/name.ext", "dir\\name_1.ext", "dir/name_2.ext")]
    [InlineData("name", "name_1/child.txt", "name_2")]
    [InlineData("sub/", "sub_1", "sub_2/")]
    [InlineData("a.tar.gz", "", "a_1.tar.gz")]
    public void 番号付きの名前は予約名とフォルダー接頭辞を避ける(string path, string reserved, string expected)
    {
        var set = ConflictNameResolver.CreateReservedSet(reserved.Length == 0 ? [] : [reserved]);

        Assert.Equal(expected, ConflictNameResolver.AllocateNumbered(path, set));
    }

    [Theory]
    [InlineData(true, true, "", "a_1.txt")]
    [InlineData(true, false, "", "a.txt")]
    [InlineData(false, true, "", null)]
    [InlineData(false, false, "", null)]
    [InlineData(true, true, "tree", "a_2.txt")]
    [InlineData(true, true, "destination", "a_2.txt")]
    public void 展開の配置名は選んだ側で決まる(bool incoming, bool existing, string taken, string? expected)
    {
        var group = new FileConflictGroup
        {
            ConflictingName = "a.txt",
            Entries =
            [
                new FileConflictEntry(@"C:\temp\a.txt", "a.txt", 1, DateTime.UnixEpoch),
                new FileConflictEntry(@"C:\dest\a.txt", "a.txt", 2, DateTime.UnixEpoch),
            ],
        };
        var selected = new List<string>();
        if (incoming) selected.Add(group.Entries[0].FullPath);
        if (existing) selected.Add(group.Entries[1].FullPath);

        var placements = ConflictNameResolver.PlanExtraction(
            [group], selected, g => g.ConflictingName,
            ConflictNameResolver.CreateReservedSet(taken == "tree" ? ["a_1.txt"] : []),
            name => taken == "destination" && name == "a_1.txt");

        Assert.Equal(expected, placements["a.txt"]);
    }

    [Fact]
    public void 圧縮の選択は全エントリ名が重ならず競合していない組は残る()
    {
        List<(string, string)> scanned =
        [
            (@"C:\x\a.txt", "a.txt"),
            (@"C:\y\a.txt", "a.txt"),
            (@"C:\z\a_1.txt", "a_1.txt"),
            (@"C:\x\a.txt", "x/a.txt"),
        ];
        var conflicts = ArchiveCompressor.DetectConflicts(scanned);

        var merged = ConflictNameResolver.MergeCompressionSelection(
            scanned, conflicts, [(@"C:\x\a.txt", "a.txt"), (@"C:\y\a.txt", "a.txt")]);

        Assert.Equal(["a_1.txt", "x/a.txt", "a.txt", "a_2.txt"], merged.Select(f => f.relativePath));
    }

    [Fact]
    public void 圧縮でほかの項目のフォルダーと同じ名前のファイルには番号が付く()
    {
        var result = ConflictNameResolver.NumberFilesNamedLikeFolders(
        [
            (@"C:\x\LICENSE", "LICENSE"),
            (@"C:\y\license\mit.txt", "license/mit.txt"),
            (@"C:\y\LICENSE_1", "LICENSE_1"),
            (@"C:\x\empty", "empty"),
            (@"C:\y\empty", "empty/"),
            (@"C:\y\other.txt", "other.txt"),
        ]);

        Assert.Equal(
            ["LICENSE_2", "license/mit.txt", "LICENSE_1", "empty_1", "empty/", "other.txt"],
            result.Select(f => f.relativePath));
    }

    [Fact]
    public async Task 取り消した後は確認画面を開かない()
    {
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => FileConflictDialog.ShowFromBackgroundAsync([], null, cancellationToken: cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ArchiveOverwriteDialog.CanOverwriteFromBackgroundAsync([], @"C:\x.zip", null, cancelled));
    }

    private static ConflictRowViewModel Row(string name, string header, DateTime left, DateTime right)
        => new(header, name,
            new ConflictCellViewModel(new FileConflictEntry($@"C:\l\{name}{left.Ticks}", name, 1, left)),
            new ConflictCellViewModel(new FileConflictEntry($@"C:\r\{name}{right.Ticks}", name, 1, right)));

    [Fact]
    public void 隠した行は一括チェックと結果に含まれず見出しは表示中の行へ移る()
    {
        var day = new DateTime(2020, 1, 1);
        var identical = Row("a.txt", "a.txt", day, day);
        identical.ShowGroupCheckBox = true;
        var different = Row("a.txt", "", day, day.AddDays(1));
        List<ConflictRowViewModel> rows = [identical, different];
        identical.GroupRows = different.GroupRows = rows;

        FileConflictDialog.SkipIdenticalRows(rows, skip: true);
        different.IsGroupSelected = true;
        FileConflictDialog.SetAllInColumn(rows, isLeft: true, isChecked: true);

        Assert.Equal((false, true), (identical.Left!.IsSelected, different.Left!.IsSelected));
        Assert.Equal(("a.txt", true), (different.FileName, different.ShowGroupCheckBox));
        Assert.Equal(2, FileConflictDialog.SelectFiles(rows).Count);
    }

    /// <summary>圧縮の衝突。同じ数字は同じ日付のファイル。結果は選ばれたファイルの番号（0始まり）。</summary>
    [Theory]
    [InlineData("11", new[] { 0 }, false)]
    [InlineData("111", new[] { 0 }, false)]
    [InlineData("121", new[] { 0 }, true)]
    [InlineData("1212", new[] { 0, 1 }, true)]
    [InlineData("123", new int[0], true)]
    public void 圧縮で同じファイルを飛ばすと先頭の1件だけ残る(string days, int[] kept, bool visible)
    {
        var (rows, cells) = CompressionGroup(days);

        FileConflictDialog.SkipDuplicates(rows, skip: true);

        Assert.Equal(
            kept.Select(i => cells[i].Entry.FullPath),
            FileConflictDialog.SelectFiles(rows).Select(f => f.fullPath));
        Assert.Equal(visible, rows.Any(r => r.IsVisible));
    }

    [Fact]
    public void 飛ばしたファイルは一括チェックで戻らず解除すると選べる()
    {
        var (rows, cells) = CompressionGroup("121");

        FileConflictDialog.SkipDuplicates(rows, skip: true);
        rows[0].IsGroupSelected = true;
        Assert.Equal([true, true, false], cells.Select(c => c.IsSelected));

        FileConflictDialog.SkipDuplicates(rows, skip: false);
        rows[0].IsGroupSelected = false;
        rows[0].IsGroupSelected = true;
        Assert.Equal([true, true, true], cells.Select(c => c.IsSelected));
        Assert.All(rows, r => Assert.True(r.IsVisible));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void すべて残すと同じファイルを飛ばす設定でも番号を付けて全部入る(bool skipFirst)
    {
        var (rows, cells) = CompressionGroup("112");
        FileConflictDialog.SkipDuplicates(rows, skipFirst);

        FileConflictDialog.KeepAll(rows);

        var scanned = cells.Select(c => (c.Entry.FullPath, c.Entry.RelativePath)).ToList();
        var group = new FileConflictGroup { ConflictingName = "a.txt", Entries = [.. cells.Select(c => c.Entry)] };
        Assert.Equal(
            ["a.txt", "a_1.txt", "a_2.txt"],
            ConflictNameResolver.MergeCompressionSelection(scanned, [group], FileConflictDialog.SelectFiles(rows))
                .Select(f => f.relativePath));
    }

    [Fact]
    public void 日付が同じでもフォルダーは同じとみなさない()
    {
        using var temp = TestDirectory.Create("ConflictFolders");
        var cells = new[] { "a", "b" }.Select(name => new ConflictCellViewModel(new FileConflictEntry(
            Directory.CreateDirectory(Path.Combine(temp.Path, name)).FullName, "x.zip", 0, DateTime.UnixEpoch))).ToList();
        var row = new ConflictRowViewModel("x.zip", "x.zip", cells[0], cells[1]);
        row.GroupRows = [row];

        FileConflictDialog.SkipDuplicates([row], skip: true);

        Assert.True(row.IsVisible);
        Assert.All(cells, c => Assert.False(c.IsSkipped));
    }

    private static (List<ConflictRowViewModel> Rows, List<ConflictCellViewModel> Cells) CompressionGroup(string days)
    {
        var cells = days.Select((day, i) => new ConflictCellViewModel(new FileConflictEntry(
            $@"Z:\missing\{i}\a.txt", "a.txt", 1, new DateTime(2020, 1, day - '0')))).ToList();
        var rows = cells.Chunk(2)
            .Select((pair, i) => new ConflictRowViewModel(i == 0 ? "a.txt" : "", "a.txt", pair[0], pair.ElementAtOrDefault(1)))
            .ToList();
        rows[0].ShowGroupCheckBox = true;
        foreach (var row in rows)
            row.GroupRows = rows;
        return (rows, cells);
    }
}
