using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 処理中の容量監視の判定と、空き容量を問い合わせるフォルダーの解決のテスト。
/// </summary>
public class DiskSpaceMonitorTests
{
    private const long Mib = 1024 * 1024;

    [Theory]
    [InlineData(10 * Mib, 10_000 * Mib, false)]
    [InlineData(10 * Mib - 1, 10_000 * Mib, true)]
    [InlineData(100 * Mib, 0, false)]
    [InlineData(100 * Mib - 1, 0, true)]
    public void 必要量が分かるときは10MiB不明なら100MiBを下限にする(long available, long required, bool expected) =>
        Assert.Equal(expected, DiskSpaceChecker.IsShortageWhileRunning(available, required));

    [Theory]
    [InlineData(@"\\?\Volume{a}\", @"\\?\VOLUME{A}\", true)]
    [InlineData(@"\\?\Volume{a}\", @"\\?\Volume{b}\", false)]
    [InlineData(null, null, false)]
    [InlineData(@"C:\", null, false)]
    public void ボリュームは両方判定できて同じときだけ同一とみなす(string? first, string? second, bool expected) =>
        Assert.Equal(expected, DiskSpaceChecker.IsSameVolume(first, second));

    [Fact]
    public void ジャンクション経由のパスはリンク先のボリュームと場所で判定する()
    {
        using var temp = TestDirectory.Create("VolumeKey");
        var target = Directory.CreateDirectory(Path.Combine(temp.Path, "target")).FullName;
        var link = Path.Combine(temp.Path, "link");
        DirectoryJunction.Create(link, target);

        Assert.NotNull(DiskSpaceChecker.GetVolumeKey(target));
        Assert.Equal(DiskSpaceChecker.GetVolumeKey(target), DiskSpaceChecker.GetVolumeKey(Path.Combine(link, "new")));
        Assert.Equal(Path.GetPathRoot(target), DiskSpaceChecker.GetDisplayLocation(Path.Combine(link, "new")));
    }

    [Fact]
    public void 存在する最も近い祖先フォルダーを返す()
    {
        using var temp = TestDirectory.Create("ExistingAncestor");
        var file = Path.Combine(temp.Path, "file.txt");
        File.WriteAllText(file, "x");

        Assert.Equal(temp.Path, DiskSpaceChecker.FindExistingDirectory(Path.Combine(temp.Path, "a", "b")));
        Assert.Equal(temp.Path, DiskSpaceChecker.FindExistingDirectory(file));
    }
}
