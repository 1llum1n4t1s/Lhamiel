using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Lhamiel.Util.GitignoreMatcher.IsExcluded"/> の traversalMode（DFS 枝刈り併用）。
/// 各エントリを「自分自身のレベル」だけで照合し、除外の推移性は呼び出し側の DFS 枝刈りが担保する。
/// ディレクトリ否定再包含の結果は実 git（<c>git check-ignore</c>）の挙動と一致する。判定: 純粋関数。
/// </summary>
public class GitignoreMatcherTraversalTests
{
    // 標準 Xcode .gitignore（github/gitignore の Swift/Xcode テンプレートと同型）。
    // `*.xcodeproj/*` で潰し、`!...xcshareddata/` 等で再包含する。
    private const string XcodeGitignore =
        "*.xcworkspace\n*.xcodeproj/*\n!*.xcodeproj/project.pbxproj\n!*.xcodeproj/xcshareddata/\n"
        + "!*.xcodeproj/project.xcworkspace/\n!*.xcworkspace/contents.xcworkspacedata";

    [Theory]
    [InlineData("app.xcodeproj", true, false, TestDisplayName = "the project directory is entered")]
    [InlineData("app.xcodeproj/project.pbxproj", false, false, TestDisplayName = "a file named by a negation")]
    [InlineData("app.xcodeproj/xcshareddata", true, false, TestDisplayName = "a directory re-included by a negation")]
    [InlineData("app.xcodeproj/xcshareddata/xcschemes", true, false, TestDisplayName = "a directory below a re-included directory")]
    [InlineData("app.xcodeproj/xcshareddata/xcschemes/App.xcscheme", false, false, TestDisplayName = "a file below a re-included directory")]
    [InlineData("app.xcodeproj/project.xcworkspace", true, false, TestDisplayName = "a second re-included directory")]
    [InlineData("app.xcodeproj/project.xcworkspace/contents.xcworkspacedata", false, false, TestDisplayName = "a file below the second re-included directory")]
    [InlineData("app.xcodeproj/xcuserdata", true, true, TestDisplayName = "a directory no negation re-includes")]
    [InlineData("app.xcworkspace", true, true, TestDisplayName = "a workspace directory")]
    public void XcodeReinclusion(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(XcodeGitignore, path, isDirectory, traversalMode: true));
    }

    [Theory]
    [InlineData("src", true, false, TestDisplayName = "the re-included directory is entered")]
    [InlineData("src/keep.txt", false, true, TestDisplayName = "a file in it stays excluded")]
    [InlineData("src/sub", true, true, TestDisplayName = "a child directory is pruned")]
    [InlineData("top.txt", false, true, TestDisplayName = "a file outside is excluded")]
    public void AllowList(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded("*\n!src/", path, isDirectory, traversalMode: true));
    }

    [Theory]
    [InlineData("d", true, false, TestDisplayName = "contents glob: the directory is entered")]
    [InlineData("d/a.txt", false, true, TestDisplayName = "contents glob: a direct file is excluded")]
    [InlineData("d/sub", true, false, TestDisplayName = "contents glob: the re-included directory")]
    [InlineData("d/sub/b.txt", false, false, TestDisplayName = "contents glob: a file below the re-included directory")]
    public void ContentsGlobLeavesTheDirectoryEnterable(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded("d/*\n!d/sub/", path, isDirectory, traversalMode: true));
    }

    [Fact]
    public void DirectoryRuleItselfPrunesTheDirectory()
    {
        Assert.True(MatcherRules.Excluded("d/\n!d/sub/", "d", isDirectory: true, traversalMode: true));
    }

    [Theory]
    [InlineData("foo", true, false, TestDisplayName = "the directory is entered")]
    [InlineData("foo/keep", true, false, TestDisplayName = "the re-included directory")]
    [InlineData("foo/keep/k.txt", false, true, TestDisplayName = "a file below it is still matched by the globstar")]
    [InlineData("foo/other", true, true, TestDisplayName = "another directory is pruned")]
    public void GlobstarReinclusion(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded("foo/**\n!foo/keep/", path, isDirectory, traversalMode: true));
    }

    [Theory]
    [InlineData("node_modules", true, true, TestDisplayName = "a directory in the root")]
    [InlineData("a/node_modules", true, true, TestDisplayName = "a nested directory")]
    [InlineData("node_modules", false, false, TestDisplayName = "a file with the directory's name")]
    [InlineData("node_modules/a.js", false, false, TestDisplayName = "a file inside is left to the pruning")]
    public void DirectoryOnlyRule(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded("node_modules/", path, isDirectory, traversalMode: true));
    }

    [Theory]
    [InlineData("build", true, true, TestDisplayName = "a directory")]
    [InlineData("build", false, true, TestDisplayName = "a file")]
    [InlineData("build/out.o", false, false, TestDisplayName = "a descendant is not swept in")]
    public void NameRuleMatchesTheEntryItself(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded("build", path, isDirectory, traversalMode: true));
    }
}
