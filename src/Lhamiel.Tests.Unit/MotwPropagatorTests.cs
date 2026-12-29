using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// MotwPropagator のテスト。Zone.Identifier ADS の読み書きと、展開ツリー外へ書かないことを実ファイルで検証する。
/// </summary>
public sealed class MotwPropagatorTests : IDisposable
{
    private const string ZoneContent = "[ZoneTransfer]\r\nZoneId=3\r\n";
    private const string Ads = ":Zone.Identifier";

    private readonly TestDirectory _temp = TestDirectory.Create("lhamiel_motw");

    public void Dispose() => _temp.Dispose();

    private string Make(string relative, string content = "x")
    {
        var path = Path.Combine(_temp.Path, relative);
        ExtractorTestFiles.Write(path, content);
        return path;
    }

    private static string? ReadAds(string file) => File.Exists(file + Ads) ? File.ReadAllText(file + Ads) : null;

    [Fact]
    public void ReadZoneIdentifier_FileWithAds_ReturnsContent()
    {
        var file = Make("test_with_ads.zip");
        File.WriteAllText(file + Ads, ZoneContent);

        Assert.Equal(ZoneContent, MotwPropagator.ReadZoneIdentifier(file));
    }

    [Fact]
    public void ReadZoneIdentifier_FileWithoutAds_ReturnsNull()
    {
        Assert.Null(MotwPropagator.ReadZoneIdentifier(Make("plain.zip")));
    }

    [Fact]
    public void ReadZoneIdentifier_WhitespaceOnlyAds_ReturnsNull()
    {
        var file = Make("blank.zip");
        File.WriteAllText(file + Ads, " \r\n");

        Assert.Null(MotwPropagator.ReadZoneIdentifier(file));
    }

    [Fact]
    public void ReadZoneIdentifier_MissingFile_ReturnsNull()
    {
        Assert.Null(MotwPropagator.ReadZoneIdentifier(Path.Combine(_temp.Path, "missing.zip")));
    }

    [Fact]
    public void PropagateToDirectory_WritesToAllFilesAtEveryDepth()
    {
        var file1 = Make("file1.txt");
        var file2 = Make("file2.txt");
        var file3 = Make(Path.Combine("subdir", "file3.txt"));
        var file4 = Make(Path.Combine("subdir", "deep", "file4.txt"));

        MotwPropagator.PropagateToDirectory(_temp.Path, ZoneContent);

        Assert.Equal([ZoneContent, ZoneContent, ZoneContent, ZoneContent], new[] { file1, file2, file3, file4 }.Select(ReadAds));
    }

    [Fact]
    public void PropagateToDirectory_MissingDirectory_DoesNothing()
    {
        var exception = Record.Exception(() => MotwPropagator.PropagateToDirectory(Path.Combine(_temp.Path, "none"), ZoneContent));

        Assert.Null(exception);
    }

    [Fact]
    public void PropagateToDirectory_JunctionInTree_DoesNotWriteOutsideTheTree()
    {
        var outside = Make(Path.Combine("outside", "victim.txt"));
        var inside = Make(Path.Combine("tree", "inside.txt"));
        DirectoryJunction.Create(Path.Combine(_temp.Path, "tree", "link"), Path.Combine(_temp.Path, "outside"));

        MotwPropagator.PropagateToDirectory(Path.Combine(_temp.Path, "tree"), ZoneContent);

        Assert.Equal([ZoneContent, null], new[] { inside, outside }.Select(ReadAds));
    }

    [Fact]
    public void PropagateToDirectory_RootIsJunction_WritesNothing()
    {
        var outside = Make(Path.Combine("outside", "victim.txt"));
        var link = Path.Combine(_temp.Path, "rootlink");
        DirectoryJunction.Create(link, Path.Combine(_temp.Path, "outside"));

        MotwPropagator.PropagateToDirectory(link, ZoneContent);

        Assert.Null(ReadAds(outside));
    }

    [Fact]
    public void PropagateToDirectory_CancelledToken_Throws()
    {
        Make("a.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => MotwPropagator.PropagateToDirectory(_temp.Path, ZoneContent, cts.Token));
    }

    [Fact]
    public void TryWriteZoneIdentifier_RegularFile_WritesAndReturnsTrue()
    {
        var file = Make("a.txt");

        var written = MotwPropagator.TryWriteZoneIdentifier(file, ZoneContent);

        Assert.Equal((true, ZoneContent), (written, ReadAds(file)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryWriteZoneIdentifier_KeepsTheTimestampAndAttributes(bool readOnly)
    {
        var file = Make("keep.txt");
        var modified = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, modified);
        if (readOnly) File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        var attributes = File.GetAttributes(file);
        try
        {
            var written = MotwPropagator.TryWriteZoneIdentifier(file, ZoneContent);

            Assert.Equal((true, ZoneContent), (written, ReadAds(file)));
            Assert.Equal((modified, attributes), (File.GetLastWriteTimeUtc(file), File.GetAttributes(file)));
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
    }

    [Fact]
    public void TryWriteZoneIdentifier_MissingFile_ReturnsFalse()
    {
        Assert.False(MotwPropagator.TryWriteZoneIdentifier(Path.Combine(_temp.Path, "none.txt"), ZoneContent));
    }

    [Fact]
    public void TryWriteZoneIdentifier_DirectoryJunction_ReturnsFalseAndWritesNothing()
    {
        var outside = Make(Path.Combine("outside", "victim.txt"));
        var link = Path.Combine(_temp.Path, "link");
        DirectoryJunction.Create(link, Path.Combine(_temp.Path, "outside"));

        var written = MotwPropagator.TryWriteZoneIdentifier(link, ZoneContent);

        Assert.Equal((false, null), (written, ReadAds(outside)));
    }
}
