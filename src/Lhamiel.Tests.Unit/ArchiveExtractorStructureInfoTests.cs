using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <c>ArchiveExtractor.GetArchiveStructureInfo</c> のテスト。
/// ルートフォルダーの有無とアーカイブ名との一致で「アーカイブ名フォルダーの作成を省くか」が決まる。
/// </summary>
[Collection("Sequential")]
public sealed class ArchiveExtractorStructureInfoTests : IClassFixture<ExtractorNativeWarmup>, IDisposable
{
    private readonly TestDirectory _temp = TestDirectory.Create("ExtractStructure");

    public void Dispose() => _temp.Dispose();

    private ArchiveExtractor.ArchiveStructureInfo Info(string zipName, params (string Name, string Content)[] entries)
        => ArchiveExtractor.GetArchiveStructureInfo(ExtractorTestFiles.Zip(Path.Combine(_temp.Path, zipName), entries));

    [Fact]
    public void RootMatchesArchiveName_SkipsFolderCreation()
    {
        var info = Info("TestProject.zip", ("TestProject/file.txt", "x"));

        Assert.Equal((true, "TestProject"), (info.ShouldSkipFolderCreation, info.SingleRootItemName));
    }

    [Fact]
    public void RootDiffersFromArchiveName_DoesNotSkip()
    {
        var info = Info("Archive.zip", ("DifferentName/file.txt", "x"));

        Assert.Equal((false, "DifferentName"), (info.ShouldSkipFolderCreation, info.SingleRootItemName));
    }

    [Fact]
    public void RootMatchesButRootFileExists_DoesNotSkip()
    {
        var info = Info("Project.zip", ("Project/src/main.cs", "code"), ("LICENSE", "MIT"));

        Assert.False(info.ShouldSkipFolderCreation);
    }

    [Fact]
    public void MultipleRootFolders_DoesNotSkip()
    {
        var info = Info("bundle.zip", ("src/main.cs", "code"), ("docs/readme.md", "doc"));

        Assert.Equal((false, null), (info.ShouldSkipFolderCreation, info.SingleRootItemName));
    }

    [Fact]
    public void RootNameCaseDiffers_StillSkips()
    {
        var info = Info("myproject.zip", ("MyProject/file.txt", "data"));

        Assert.True(info.ShouldSkipFolderCreation);
    }

    [Fact]
    public void MacOsxMetadataBesideTheRoot_IsIgnored()
    {
        var info = Info("Proj.zip", ("__MACOSX/._x", "meta"), ("Proj/a.txt", "a"));

        Assert.Equal((true, "Proj"), (info.ShouldSkipFolderCreation, info.SingleRootItemName));
    }

    [Fact]
    public void MissingFile_ReturnsDefaults()
    {
        var info = ArchiveExtractor.GetArchiveStructureInfo(Path.Combine(_temp.Path, "none.zip"));

        Assert.Equal((false, null), (info.ShouldSkipFolderCreation, info.SingleRootItemName));
    }
}
