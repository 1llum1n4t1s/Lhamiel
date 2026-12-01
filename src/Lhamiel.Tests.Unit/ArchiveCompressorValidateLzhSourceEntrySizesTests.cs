using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveCompressor.ValidateLzhSourceEntrySizes"/>（cognitive 11）。LZH の 1 ファイル上限を、
/// ネイティブ作成の前に実ファイルの長さで確かめる。上限ちょうどの大きさのファイルは SetLength だけで作る
/// （内容は書かない）ため軽い。CompressFilesAsync 経由の拒否は LzhArchiveIntegrationTests が持つ。
/// </summary>
public class ValidateLzhSourceEntrySizesTests
{
    private static readonly long MaxEntryBytes = checked((long)LzhArchiveBackendProvider.CreateLimits.MaxEntryBytes);

    private static string CreateFileOfLength(string directory, string name, long length)
    {
        var path = Path.Combine(directory, name);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.SetLength(length);
        return path;
    }

    [Fact]
    public void NoEntries()
    {
        ArchiveCompressor.ValidateLzhSourceEntrySizes([]);
    }

    [Fact]
    public void AFileOfExactlyTheLimit()
    {
        using var temp = TestDirectory.Create("lhamiel_lzhsize");
        var path = CreateFileOfLength(temp.Path, "limit.bin", MaxEntryBytes);

        ArchiveCompressor.ValidateLzhSourceEntrySizes([(path, "limit.bin")]);
    }

    [Fact]
    public void AFileOneByteOverTheLimit()
    {
        using var temp = TestDirectory.Create("lhamiel_lzhsize");
        var path = CreateFileOfLength(temp.Path, "over.bin", MaxEntryBytes + 1);

        var exception = Assert.Throws<InvalidOperationException>(
            () => ArchiveCompressor.ValidateLzhSourceEntrySizes([(path, @"sub\over.bin")]));

        Assert.Equal(App.Text("Error.LzhEntryTooLarge", "sub/over.bin", 4095UL), exception.Message);
    }

    /// <summary>空フォルダーの印（末尾 '/' または '\'）は、実体が上限を超えていても長さを確かめない。</summary>
    [Theory]
    [InlineData("big/", TestDisplayName = "a slash-terminated name")]
    [InlineData(@"big\", TestDisplayName = "a backslash-terminated name")]
    public void AnEmptyDirectoryMarkerBackedByAnOversizedFile(string relativePath)
    {
        using var temp = TestDirectory.Create("lhamiel_lzhsize");
        var path = CreateFileOfLength(temp.Path, "over.bin", MaxEntryBytes + 1);

        ArchiveCompressor.ValidateLzhSourceEntrySizes([(path, relativePath)]);
    }

    /// <summary>消えた入力は native 側の項目別スキップに任せ、ここでは拒否しない。</summary>
    [Fact]
    public void AFileThatDoesNotExist()
    {
        using var temp = TestDirectory.Create("lhamiel_lzhsize");

        ArchiveCompressor.ValidateLzhSourceEntrySizes([(Path.Combine(temp.Path, "missing.bin"), "missing.bin")]);
    }

    [Fact]
    public void ACancelledToken()
    {
        using var temp = TestDirectory.Create("lhamiel_lzhsize");
        var path = Path.Combine(temp.Path, "a.txt");
        File.WriteAllText(path, "x");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => ArchiveCompressor.ValidateLzhSourceEntrySizes([(path, "a.txt")], cts.Token));
    }
}
