using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveCompressor.ShouldExcludeFile"/>（cognitive 8）。パスの相対化と matcher への受け渡し方を確かめる純粋関数。
/// 規則そのものの判定は GitignoreMatcher*Tests が持つ。
/// </summary>
public class ShouldExcludeFileTests
{
    [Fact]
    public void AMatcherWithoutRules()
    {
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\folder\debug.log", GitignoreMatcher.Empty));
    }

    [Fact]
    public void ASingleFileThatMatchesAnExtensionRule()
    {
        var matcher = GitignoreMatcher.Compile(["*.log"]);
        Assert.True(ArchiveCompressor.ShouldExcludeFile(@"C:\folder\debug.log", matcher));
    }

    [Fact]
    public void ASingleFileThatMatchesNoRule()
    {
        var matcher = GitignoreMatcher.Compile(["*.log"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\folder\debug.txt", matcher));
    }

    /// <summary>ルートが無い単一ファイル判定では、親フォルダー名のディレクトリ限定ルールも効く。</summary>
    [Fact]
    public void ASingleFileInsideADirectoryNamedByADirectoryRule()
    {
        var matcher = GitignoreMatcher.Compile(["node_modules/"]);
        Assert.True(ArchiveCompressor.ShouldExcludeFile(@"C:\proj\node_modules\a.js", matcher));
    }

    /// <summary>アンカー付きの "/build" はソースルート基準なので、ルートの無い単一ファイルには効かない。</summary>
    [Fact]
    public void ASingleFileUnderAnAnchoredRule()
    {
        var matcher = GitignoreMatcher.Compile(["/build"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\proj\build\a.txt", matcher));
    }

    [Theory]
    [InlineData("", TestDisplayName = "an empty path")]
    [InlineData("/", TestDisplayName = "a bare separator")]
    public void ASingleFilePathWithNothingToMatch(string path)
    {
        var matcher = GitignoreMatcher.Compile(["*"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(path, matcher));
    }

    [Fact]
    public void AFileInsideADirectoryNamedByARuleBelowTheRoot()
    {
        var matcher = GitignoreMatcher.Compile(["__MACOSX"]);
        Assert.True(ArchiveCompressor.ShouldExcludeFile(@"C:\root\__MACOSX\file.txt", matcher, rootDir: @"C:\root"));
    }

    /// <summary>ルート自身は相対パスが "." になり、全件に当たる規則でも除外しない。</summary>
    [Fact]
    public void TheRootItself()
    {
        var matcher = GitignoreMatcher.Compile(["*"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\root", matcher, rootDir: @"C:\root", isDirectory: true));
    }

    [Fact]
    public void AnAnchoredRuleOnAnEntryDirectlyUnderTheRoot()
    {
        var matcher = GitignoreMatcher.Compile(["/build"]);
        Assert.True(ArchiveCompressor.ShouldExcludeFile(@"C:\root\build", matcher, rootDir: @"C:\root", isDirectory: true));
    }

    [Fact]
    public void AnAnchoredRuleOnAnEntryBelowASubdirectory()
    {
        var matcher = GitignoreMatcher.Compile(["/build"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\root\sub\build", matcher, rootDir: @"C:\root", isDirectory: true));
    }

    [Fact]
    public void ADirectoryOnlyRuleOnADirectory()
    {
        var matcher = GitignoreMatcher.Compile(["logs/"]);
        Assert.True(ArchiveCompressor.ShouldExcludeFile(@"C:\root\logs", matcher, rootDir: @"C:\root", isDirectory: true));
    }

    [Fact]
    public void ADirectoryOnlyRuleOnAFileWithTheSameName()
    {
        var matcher = GitignoreMatcher.Compile(["logs/"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\root\logs", matcher, rootDir: @"C:\root", isDirectory: false));
    }

    /// <summary>通常の判定では、除外されたフォルダーの配下も除外される。</summary>
    [Fact]
    public void ADescendantOfAnExcludedDirectory()
    {
        var matcher = GitignoreMatcher.Compile(["build"]);
        Assert.True(ArchiveCompressor.ShouldExcludeFile(@"C:\root\build\out.o", matcher, rootDir: @"C:\root"));
    }

    /// <summary>走査モードでは各エントリを自分自身のレベルだけで判定し、配下の除外は DFS の枝刈りに任せる。</summary>
    [Fact]
    public void ADescendantOfAnExcludedDirectoryInTraversalMode()
    {
        var matcher = GitignoreMatcher.Compile(["build"]);
        Assert.False(ArchiveCompressor.ShouldExcludeFile(@"C:\root\build\out.o", matcher, rootDir: @"C:\root", traversalMode: true));
    }
}
