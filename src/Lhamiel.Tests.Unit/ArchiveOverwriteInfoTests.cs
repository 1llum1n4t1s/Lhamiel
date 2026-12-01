using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

public sealed class ArchiveOverwriteInfoTests : IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("lhamiel-overwrite");

    public void Dispose() => _temp.Dispose();

    private string Bytes(string relative, int length)
    {
        var path = Path.Combine(_temp.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    [Fact]
    public void ScanTotal_CountsNestedAndHiddenFilesAndSingleFiles()
    {
        var dir = Path.Combine(_temp.Path, "d");
        Bytes(Path.Combine("d", "a.bin"), 10);
        File.SetAttributes(Bytes(Path.Combine("d", "sub", "h.bin"), 5), FileAttributes.Hidden);
        var single = Bytes("s.bin", 7);

        var total = ArchiveOverwriteInfo.ScanTotal([dir, single], CancellationToken.None);

        Assert.Equal((22L, 3), (total.Bytes, total.Files));
    }

    [Fact]
    public void ScanTotal_DoesNotFollowDirectoryJunctions()
    {
        Bytes(Path.Combine("target", "t.bin"), 100);
        var dir = Path.Combine(_temp.Path, "src");
        Bytes(Path.Combine("src", "a.bin"), 1);
        // ジャンクションは権限不要で作れる。
        DirectoryJunction.Create(Path.Combine(dir, "link"), Path.Combine(_temp.Path, "target"));

        var total = ArchiveOverwriteInfo.ScanTotal([dir], CancellationToken.None);

        Assert.Equal((1L, 1), (total.Bytes, total.Files));
    }

    [Fact]
    public void ScanTotal_MissingPath_IsSkipped()
    {
        var total = ArchiveOverwriteInfo.ScanTotal([Path.Combine(_temp.Path, "none")], CancellationToken.None);

        Assert.Equal((0L, 0), (total.Bytes, total.Files));
    }

    [Fact]
    public void ScanTotal_EmptyPaths_ReturnsZero()
    {
        var total = ArchiveOverwriteInfo.ScanTotal([], CancellationToken.None);

        Assert.Equal((0L, 0), (total.Bytes, total.Files));
    }

    [Fact]
    public void ScanTotal_CancelledToken_Throws()
    {
        Bytes("a.bin", 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => ArchiveOverwriteInfo.ScanTotal([_temp.Path], cts.Token));
    }
}
