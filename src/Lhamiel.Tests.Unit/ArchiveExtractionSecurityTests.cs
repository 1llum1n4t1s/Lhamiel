using System.Security;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 展開先の境界・Windows 予約名・リンクに関する安全性のテスト
/// （展開公開・リンク拒否の不変条件。docs/design/critical-invariants.md）。
/// </summary>
[Collection("Sequential")]
public sealed class ArchiveExtractionSecurityTests : IClassFixture<ExtractorNativeWarmup>
{
    // ==============================
    // ValidateArchiveEntryPaths（ArchiveReader.Save の前に全 FullName を検証する安全境界）
    // ==============================

    [Theory]
    [InlineData("COM¹", "Validation.PathCheckFailed")]
    [InlineData("nested/NUL.txt", "Validation.PathCheckFailed")]
    // ".." のセグメントは末尾が '.' のため、Windows パスの検査（PathCheckFailed）として拒否される。
    [InlineData("../escape.txt", "Validation.PathCheckFailed")]
    [InlineData("folder/../../escape.txt", "Validation.PathCheckFailed")]
    [InlineData("/absolute.txt", "Error.ZipSlipDetected")]
    [InlineData(@"C:\Windows\x.txt", "Error.ZipSlipDetected")]
    public void ValidateArchiveEntryPaths_RejectsAnUnsafeEntryWithTheMatchingMessage(string entryName, string messageKey)
    {
        using var temp = TestDirectory.Create("EntryPathValidation");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ArchiveExtractor.ValidateArchiveEntryPaths(["safe.txt", entryName], temp.Path));

        Assert.Equal(App.Text(messageKey, entryName), ex.Message);
    }

    [Fact]
    public void ValidateArchiveEntryPaths_AcceptsSafeAndEmptyEntryNames()
    {
        using var temp = TestDirectory.Create("EntryPathValidation");

        ArchiveExtractor.ValidateArchiveEntryPaths(["a.txt", "dir/b.txt", null, ""], temp.Path);
    }

    // ==============================
    // TryResolveSafeEntryPath
    // ==============================

    [Theory]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("nested/COM1.bin")]
    [InlineData(@"nested\LPT9\file.txt")]
    [InlineData("COM¹")]
    [InlineData("nested/LPT³.log")]
    [InlineData("file.")]
    [InlineData("file ")]
    [InlineData("folder./file.txt")]
    [InlineData("folder /file.txt")]
    [InlineData("folder/../safe.txt")]
    [InlineData("../escape.txt")]
    [InlineData("/absolute.txt")]
    [InlineData(@"\\server\share\x.txt")]
    [InlineData(@"C:\Windows\x.txt")]
    [InlineData("file.txt:stream")]
    [InlineData("")]
    public void TryResolveSafeEntryPath_RejectsEscapingAndAliasedEntries(string entryName)
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");

        Assert.False(ArchiveExtractor.TryResolveSafeEntryPath(temp.Path, entryName, out _));
    }

    [Theory]
    [InlineData("normal.txt")]
    [InlineData("nested/file.txt")]
    [InlineData(".git/config")]
    [InlineData("COM10.txt")]
    [InlineData("LPT0")]
    [InlineData("file.name")]
    [InlineData("nested/")]
    public void TryResolveSafeEntryPath_AllowsUnambiguousSegments(string entryName)
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");

        Assert.True(ArchiveExtractor.TryResolveSafeEntryPath(temp.Path, entryName, out var resolved));
        Assert.StartsWith(temp.Path, resolved, StringComparison.OrdinalIgnoreCase);
    }

    // ==============================
    // ValidateExtractionDestinationPath
    // ==============================

    [Fact]
    public void ValidateExtractionDestinationPath_PlainPathInsideRoot_Passes()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        Directory.CreateDirectory(Path.Combine(temp.Path, "a"));

        var exception = Record.Exception(() => ArchiveExtractor.ValidateExtractionDestinationPath(
            temp.Path, Path.Combine(temp.Path, "a", "b.txt"), includeLeaf: true));

        Assert.Null(exception);
    }

    [Fact]
    public void ValidateExtractionDestinationPath_RootItself_Passes()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");

        var exception = Record.Exception(() => ArchiveExtractor.ValidateExtractionDestinationPath(temp.Path, temp.Path));

        Assert.Null(exception);
    }

    [Fact]
    public void ValidateExtractionDestinationPath_OutsideRoot_Throws()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var root = Path.Combine(temp.Path, "root");
        Directory.CreateDirectory(root);

        Assert.Throws<SecurityException>(() => ArchiveExtractor.ValidateExtractionDestinationPath(
            root, Path.Combine(temp.Path, "root-sibling", "x.txt")));
    }

    [Fact]
    public void ValidateExtractionDestinationPath_LinkAmongParents_Throws()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var root = Path.Combine(temp.Path, "root");
        Directory.CreateDirectory(Path.Combine(temp.Path, "target"));
        Directory.CreateDirectory(root);
        DirectoryJunction.Create(Path.Combine(root, "link"), Path.Combine(temp.Path, "target"));

        Assert.Throws<SecurityException>(() => ArchiveExtractor.ValidateExtractionDestinationPath(
            root, Path.Combine(root, "link", "x.txt")));
    }

    [Fact]
    public void ValidateExtractionDestinationPath_LinkAsLeaf_ThrowsOnlyWhenLeafIsIncluded()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var root = Path.Combine(temp.Path, "root");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(Path.Combine(temp.Path, "target"));
        Directory.CreateDirectory(root);
        DirectoryJunction.Create(link, Path.Combine(temp.Path, "target"));

        var withoutLeaf = Record.Exception(() => ArchiveExtractor.ValidateExtractionDestinationPath(root, link));

        Assert.Null(withoutLeaf);
        Assert.Throws<SecurityException>(() => ArchiveExtractor.ValidateExtractionDestinationPath(root, link, includeLeaf: true));
    }

    // ==============================
    // ExtractArchive
    // ==============================

    [Theory]
    [InlineData("NUL")]
    [InlineData("COM¹")]
    public async Task ExtractArchive_LibrarySanitizedReservedEntry_UsesEscapedFileName(string entryName)
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var archive = ExtractorTestFiles.Zip(Path.Combine(temp.Path, "sanitized.zip"), (entryName, "sanitized"));
        var output = Path.Combine(temp.Path, "output");

        await ArchiveExtractor.ExtractArchive(archive, output, cancellationToken: TestContext.Current.CancellationToken);

        var extracted = Assert.Single(Directory.GetFiles(output, "*", SearchOption.AllDirectories));
        Assert.Equal("_" + entryName, Path.GetFileName(extracted));
        Assert.Equal("sanitized", await File.ReadAllTextAsync(extracted, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractArchive_BackupCleanupDoesNotFollowDirectoryJunction()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var targetFile = Path.Combine(temp.Path, "target", "preserve.txt");
        var output = Path.Combine(temp.Path, "output");
        var archive = ExtractorTestFiles.Zip(Path.Combine(temp.Path, "payload.zip"), ("new.txt", "new"));
        ExtractorTestFiles.Write(targetFile, "preserve");
        Directory.CreateDirectory(output);
        File.SetAttributes(targetFile, File.GetAttributes(targetFile) | FileAttributes.ReadOnly);
        DirectoryJunction.Create(Path.Combine(output, "link"), Path.Combine(temp.Path, "target"));

        try
        {
            await ArchiveExtractor.ExtractArchive(
                archive, output, overwriteConfirmed: true, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(
                (true, FileAttributes.ReadOnly),
                (File.Exists(targetFile), File.GetAttributes(targetFile) & FileAttributes.ReadOnly));
        }
        finally
        {
            ClearReadOnly(targetFile);
        }
    }

    // ==============================
    // RemoveReadOnlyAttributes
    // ==============================

    [Fact]
    public void RemoveReadOnlyAttributes_DoesNotFollowRootDirectoryJunction()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var targetFile = Path.Combine(temp.Path, "target", "preserve.txt");
        ExtractorTestFiles.Write(targetFile, "preserve");
        File.SetAttributes(targetFile, File.GetAttributes(targetFile) | FileAttributes.ReadOnly);
        var junction = Path.Combine(temp.Path, "link");
        DirectoryJunction.Create(junction, Path.Combine(temp.Path, "target"));

        try
        {
            ArchiveExtractor.RemoveReadOnlyAttributes(junction);

            Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(targetFile) & FileAttributes.ReadOnly);
        }
        finally
        {
            ClearReadOnly(targetFile);
        }
    }

    [Fact]
    public void RemoveReadOnlyAttributes_ClearsReadOnlyInsideARegularTree()
    {
        using var temp = TestDirectory.Create("ExtractionSecurity");
        var file = Path.Combine(temp.Path, "tree", "sub", "ro.txt");
        ExtractorTestFiles.Write(file, "ro");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

        ArchiveExtractor.RemoveReadOnlyAttributes(Path.Combine(temp.Path, "tree"));

        Assert.Equal((FileAttributes)0, File.GetAttributes(file) & FileAttributes.ReadOnly);
    }

    private static void ClearReadOnly(string file)
    {
        if (File.Exists(file))
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
    }
}
