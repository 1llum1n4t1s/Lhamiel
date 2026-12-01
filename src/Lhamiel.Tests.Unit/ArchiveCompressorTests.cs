using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

// cccc 基準（max 5 以下・正規表現なし）の純粋関数。新しいケースは足さず、既存の検証だけを残す。
// ParseFormat max 2 / GetCompressedFileName max 5 / DetectConflicts max 2。

/// <summary>
/// ParseFormat は未知値を無言で ZIP にするため、書込み可能一覧だけが増えると
/// 中身が ZIP の .lzh などを作る。一覧への包含と ParseFormat の戻り値を対で確かめる。
/// </summary>
public class ParseFormatTests
{
    [Theory]
    [InlineData("ZIP", Format.Zip)]
    [InlineData("7z", Format.SevenZip)]
    [InlineData("TAR", Format.Tar)]
    [InlineData("LZH", Format.Lzh)]
    [InlineData("lha", Format.Lzh)]
    [InlineData("gz", Format.GZip)]
    [InlineData("bz2", Format.BZip2)]
    [InlineData("xz", Format.XZ)]
    public void AWritableFormatName(string input, Format expected)
    {
        Assert.Contains(input, ArchiveCompressor.WritableFormats);
        Assert.Equal(expected, ArchiveCompressor.ParseFormat(input));
    }
}

public class GetCompressedFileNameTests
{
    /// <summary>ドットファイル名フォルダ（.cursor）は GetFileName がそのまま使われ、".zip" だけの名前にならない。</summary>
    [Fact]
    public void ADotFolder()
    {
        var result = ArchiveCompressor.GetCompressedFileName(@"C:\project\.cursor", "zip", @"C:\output");
        Assert.Equal(Path.Combine(@"C:\output", ".cursor.zip"), result);
    }
}

public class DetectConflictsTests
{
    /// <summary>大文字小文字のみが異なる相対パスは、同じ格納名として衝突扱いになる（OrdinalIgnoreCase）。</summary>
    [Fact]
    public void RelativePathsThatDifferOnlyInCase()
    {
        List<(string fullPath, string relativePath)> files =
        [
            (@"C:\a\File.TXT", "File.TXT"),
            (@"C:\b\file.txt", "file.txt"),
        ];

        var groups = ArchiveCompressor.DetectConflicts(files);

        var group = Assert.Single(groups);
        Assert.Equal(
            [@"C:\a\File.TXT", @"C:\b\file.txt"],
            group.Entries.Select(e => e.FullPath));
    }
}

/// <summary>
/// ZIP 作成時の非 ASCII パスワード拒否（CreateArchiveWriter の guard）と ArchiveProcessor の入力時検証が使う判定。
/// ContainsNonAscii は max 3 で cccc 基準以下のため、元のテストの検証だけを例ごとに分けて残す。
/// </summary>
public class ContainsNonAsciiTests
{
    [Fact]
    public void EveryPrintableAsciiCharacter()
    {
        Assert.False(ArchiveCompressor.ContainsNonAscii("abc XYZ 012 !\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~"));
    }

    [Fact]
    public void TheDeleteCharacterAt0x7F()
    {
        Assert.False(ArchiveCompressor.ContainsNonAscii("\x7F"));
    }

    [Theory]
    [InlineData("ｐａｓｓｗｏｒｄ", TestDisplayName = "full-width letters")]
    [InlineData("ぱすわーど", TestDisplayName = "hiragana")]
    [InlineData("café", TestDisplayName = "an accented latin letter")]
    [InlineData("пароль", TestDisplayName = "cyrillic letters")]
    public void CharactersAbove0x7F(string value)
    {
        Assert.True(ArchiveCompressor.ContainsNonAscii(value));
    }
}
