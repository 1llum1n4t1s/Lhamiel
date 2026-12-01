using System.Text;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// シェルの選択リスト（一時フォルダーの GUID トークン付きファイル）の回収。
/// トークンは毎回新しい GUID なので、他のテストや実ユーザーのファイルとは衝突しない。
/// </summary>
public sealed class ShellSelectionFileTests : IDisposable
{
    private readonly string _token = Guid.NewGuid().ToString("N");
    private readonly List<string> _extraFiles = [];

    private string ListPath => ShellSelectionFile.GetPath(_token);

    public void Dispose()
    {
        File.Delete(ListPath);
        foreach (var file in _extraFiles)
            File.Delete(file);
    }

    private void WriteList(string content) => File.WriteAllBytes(ListPath, Encoding.Unicode.GetBytes(content));

    // ── Read: 成功 ──

    [Fact]
    public void Read_APathList_ReturnsPathsInOrderAndConsumesFile()
    {
        WriteList(@"C:\日本語のフォルダー\選択 1.txt" + '\0' + @"D:\b.zip" + '\0');

        var paths = ShellSelectionFile.Read(_token);

        Assert.Equal([@"C:\日本語のフォルダー\選択 1.txt", @"D:\b.zip"], paths);
        Assert.False(File.Exists(ListPath));
    }

    [Fact]
    public void Read_ALargeSelection_PreservesOrderAndConsumesFile()
    {
        var expected = Enumerable.Range(0, 2000).Select(i => $@"C:\日本語のフォルダー\選択 {i}.txt").ToArray();
        WriteList(string.Join('\0', expected) + '\0');

        var paths = ShellSelectionFile.Read(_token);

        Assert.Equal(expected, paths);
        Assert.False(File.Exists(ListPath));
    }

    // ── Read: 拒否 ──

    [Theory]
    [InlineData("../anything")]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcdef.bin")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    public void Read_RejectsNonTokenInput(string token) =>
        Assert.Throws<InvalidDataException>(() => ShellSelectionFile.Read(token));

    [Fact]
    public void Read_WhenFileIsMissing_Throws()
    {
        Assert.Throws<FileNotFoundException>(() => ShellSelectionFile.Read(_token));
    }

    [Theory]
    [InlineData("--compress\0")]
    [InlineData("rel.txt\0")]
    [InlineData("C:\\good.txt\0\0")]
    [InlineData("\0")]
    [InlineData(" \0")]
    [InlineData("C:\\truncated.txt")]
    [InlineData("\uFEFFC:\\bom.txt\0")]
    public void Read_RejectsIncompleteOrNonPathListAndDeletesFile(string content)
    {
        WriteList(content);

        Assert.Throws<InvalidDataException>(() => ShellSelectionFile.Read(_token));

        Assert.False(File.Exists(ListPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Read_RejectsEmptyOrOddSizedFileAndDeletesFile(int length)
    {
        File.WriteAllBytes(ListPath, new byte[length]);

        Assert.Throws<InvalidDataException>(() => ShellSelectionFile.Read(_token));

        Assert.False(File.Exists(ListPath));
    }

    [Fact]
    public void Read_RejectsOversizedListAndDeletesFile()
    {
        using (var stream = File.Create(ListPath))
            stream.SetLength(ShellSelectionFile.MaxBytes + 2);

        Assert.Throws<InvalidDataException>(() => ShellSelectionFile.Read(_token));

        Assert.False(File.Exists(ListPath));
    }

    [Fact]
    public void Read_RejectsReparsePointAndDeletesOnlyLink()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "シェル選択リストは Windows 専用");
        var target = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"Lhamiel-selection-target-{Guid.NewGuid():N}.bin");
        _extraFiles.Add(target);
        File.WriteAllBytes(target, Encoding.Unicode.GetBytes(@"C:\source.txt" + '\0'));
        try { File.CreateSymbolicLink(ListPath, target); }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("この実行ユーザーにはシンボリックリンク作成権限がありません");
        }

        Assert.Throws<InvalidDataException>(() => ShellSelectionFile.Read(_token));

        Assert.False(File.Exists(ListPath));
        Assert.True(File.Exists(target));
    }
}
