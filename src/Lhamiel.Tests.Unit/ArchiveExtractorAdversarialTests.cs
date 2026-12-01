using Lhamiel.Util;
using System.Security;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// ArchiveExtractor の静的ユーティリティメソッドに対する嫌がらせテスト（境界値・極端入力）。
/// アーカイブ構造の判定は <see cref="ArchiveExtractorStructureInfoTests"/> にある。
/// </summary>
public class ArchiveExtractorAdversarialTests
{
    [Fact]
    public void EnumerateExtractionTreeSafely_DirectorySymlinkIsRejectedWithoutFollowingTarget()
    {
        using var temp = TestDirectory.Create("Lhamiel-ReparseTest");
        var source = Path.Combine(temp.Path, "source");
        var outsideFile = Path.Combine(temp.Path, "outside", "outside.txt");
        ExtractorTestFiles.Write(outsideFile, "preserve");
        Directory.CreateDirectory(source);
        DirectoryJunction.Create(Path.Combine(source, "link"), Path.Combine(temp.Path, "outside"));

        Assert.Throws<SecurityException>(() => ArchiveExtractor.EnumerateExtractionTreeSafely(source));

        Assert.Equal("preserve", File.ReadAllText(outsideFile));
    }

    // ==============================
    // 境界値 — GetBaseOutputDirectory
    // ==============================

    /// <summary>
    /// outputToSameDirectory=true でアーカイブパスにディレクトリがない → defaultOutputDir にフォールバック
    /// （Path.GetDirectoryName("test.zip") は "" で、空白なら既定の出力先を使う）。
    /// </summary>
    [Fact]
    public void GetBaseOutputDirectory_RootArchive_SameDirectory_FallsBackToDefault()
    {
        var result = ArchiveExtractor.GetBaseOutputDirectory("test.zip", @"C:\output", outputToSameDirectory: true);

        Assert.Equal(@"C:\output", result);
    }

    // ==============================
    // 境界値 — SupportedExtensions
    // ==============================

    /// <summary>
    /// SupportedExtensions が文書化された 19 形式と完全一致する（展開・関連付けの公開互換）。
    /// 先頭ドット・小文字の書式も同時に固定される。
    /// </summary>
    [Fact]
    public void SupportedExtensions_ExactlyMatchesDocumentedFormats()
    {
        string[] expected =
        [
            ".zip", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".tbz", ".lzma", ".tlz",
            ".xz", ".txz", ".rar", ".lzh", ".lha", ".cab", ".arj", ".z", ".tz",
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), ArchiveExtractor.SupportedExtensions.Order(StringComparer.Ordinal));
    }

    // ==============================
    // 境界値・極端入力 — GetArchiveBaseName
    // ==============================

    /// <summary>複合拡張子・重複拡張子・大文字・ドット多数・未知拡張子・空入力の変換。</summary>
    [Theory]
    [InlineData("data.tar.gz", "data")]
    [InlineData("backup.tar.xz", "backup")]
    [InlineData("archive.tar.bz2", "archive")]
    [InlineData("files.tar.lzma", "files")]
    [InlineData("foo.rar.zip", "foo.rar")]
    [InlineData("data.gz", "data")]
    [InlineData("my.project.v2.1.zip", "my.project.v2.1")]
    [InlineData("DATA.TAR.GZ", "DATA")]
    [InlineData("readme.txt", "readme.txt")]
    [InlineData("setup.exe", "setup")]
    [InlineData(".", "archive")]
    [InlineData("", "archive")]
    public void GetArchiveBaseName_RemovesOnlyArchiveExtensions(string fileName, string expected)
    {
        Assert.Equal(expected, ArchiveExtractor.GetArchiveBaseName(fileName));
    }

    [Fact]
    public void DirectExtraction_SelfExtractingExecutableIsAcceptedButNotAnArchiveType()
    {
        Assert.Equal((true, false), (ArchiveExtractor.IsSupportedDirectExtractionType("setup.exe"), ArchiveExtractor.IsSupportedArchiveType("setup.exe")));
    }

    /// <summary>
    /// 特殊名・予約名から作る出力フォルダは基準自身や親、デバイス名へ解決させない。
    /// </summary>
    [Theory]
    [InlineData("...zip")]
    [InlineData("..tar.gz")]
    [InlineData("...tar.gz")]
    [InlineData("CON.zip")]
    [InlineData("CON.rules.zip")]
    [InlineData("name..zip")]
    public void GetArchiveBaseName_UnsafeOutputName_UsesSafeFallback(string archiveName)
    {
        Assert.Equal("archive", ArchiveExtractor.GetArchiveBaseName(archiveName));
    }

    /// <summary>
    /// アーカイブ由来の出力先は常に基準ディレクトリの子になる。
    /// </summary>
    [Theory]
    [InlineData("...zip")]
    [InlineData("..tar.gz")]
    [InlineData("...tar.gz")]
    [InlineData("CON.zip")]
    [InlineData(".zip")]
    public void ResolveArchiveOutputDirectory_UnsafeArchiveName_StaysInsideBase(string archiveName)
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "Lhamiel-OutputBase-" + archiveName.Length);

        var result = ArchiveExtractor.ResolveArchiveOutputDirectory(baseDirectory, archiveName);

        Assert.Equal(Path.Combine(Path.GetFullPath(baseDirectory), "archive"), result);
    }
}
