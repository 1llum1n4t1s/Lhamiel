using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveCompressor.ScanSourceFiles"/> のネストした除外ルールファイル（.gitignore・SourceIgnoreFileNames の候補）の走査。
/// 優先順位の継承、枝刈り、ディレクトリ否定の再包含、圧縮元ルート名とパターンの照合を実ディレクトリで確かめる。
/// 判定: 残す（各フォルダーの除外ルールファイルの探索・優先順位の継承・枝刈りは DFS の配線で、実ディレクトリでしか証明できない。
/// 規則の判定そのものは GitignoreMatcher*Tests が持つ）。
/// </summary>
public class ScanSourceFilesNestedIgnoreTests
{
    /// <summary><paramref name="source"/> を IncludeRoot で走査し、'/' 区切りの相対パスを返す（先頭は "Source/"）。</summary>
    private static async Task<string[]> ScanNestedAsync(
        string source,
        GitignoreMatcher? matcher = null,
        bool respectNestedGitignore = true,
        IReadOnlyList<string>? globalIgnoreLines = null,
        IReadOnlyList<string>? sourceIgnoreFileNames = null) =>
        RelativePaths(await ArchiveCompressor.ScanSourceFiles(
            [source],
            matcher ?? GitignoreMatcher.Empty,
            cancellationToken: TestContext.Current.CancellationToken,
            dirModeOverride: DirectoryStructureMode.IncludeRoot,
            respectNestedGitignore: respectNestedGitignore,
            globalIgnoreLines: globalIgnoreLines ?? [],
            sourceIgnoreFileNames: sourceIgnoreFileNames));

    private static string NewSource(TestDirectory temp) => Path.Combine(temp.Path, "Source");

    private static void WriteText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task ARuleFileAppliesOnlyBelowItsFolder()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, "repoA", ".gitignore"), "*.log");
        WriteFiles(source, "repoA/debug.log", "repoA/keep.txt", "repoB/debug.log");

        var result = await ScanNestedAsync(source);

        Assert.Equal(
            ["Source/repoA/.gitignore", "Source/repoA/keep.txt", "Source/repoB/debug.log"],
            result);
    }

    [Fact]
    public async Task ARuleFileIsIgnoredWhenNestedRulesAreNotRespected()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, ".gitignore"), "*.log");
        WriteFiles(source, "debug.log");

        var result = await ScanNestedAsync(source, respectNestedGitignore: false);

        Assert.Equal(["Source/.gitignore", "Source/debug.log"], result);
    }

    [Fact]
    public async Task ARootRuleFilePrunesAFolderBeforeItsNestedRuleFileIsRead()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, ".gitignore"), "vendor/\n");
        WriteText(Path.Combine(source, "vendor", ".gitignore"), "!keep.txt\n");
        WriteFiles(source, "vendor/lib.txt", "vendor/keep.txt", "app.txt");

        var result = await ScanNestedAsync(source);

        Assert.Equal(["Source/.gitignore", "Source/app.txt"], result);
    }

    [Fact]
    public async Task AFolderPrunedByTheMatcherIsNeverSearchedForRuleFiles()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, "ignored", ".gitignore"), "*.txt");
        WriteFiles(source, "ignored/data.txt", "kept/doc.txt");

        var result = await ScanNestedAsync(source, GitignoreMatcher.Compile(["ignored/"]), globalIgnoreLines: ["ignored/"]);

        Assert.Equal(["Source/kept/doc.txt"], result);
    }

    [Fact]
    public async Task AHigherPriorityRuleFileIsInheritedByDescendants()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, ".lhamielignore"), "*.tmp");
        WriteText(Path.Combine(source, ".gitignore"), "*.log");
        WriteText(Path.Combine(source, "child", ".gitignore"), "*.log");
        WriteFiles(source, "root.tmp", "root.log", "child/child.log", "child/child.txt");

        var result = await ScanNestedAsync(source, sourceIgnoreFileNames: [".lhamielignore", ".gitignore"]);

        Assert.Equal(
            [
                "Source/.gitignore",
                "Source/.lhamielignore",
                "Source/child/.gitignore",
                "Source/child/child.log",
                "Source/child/child.txt",
                "Source/root.log",
            ],
            result);
    }

    [Fact]
    public async Task AHigherPriorityRuleFileTakesOverWithinOneBranch()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, ".gitignore"), "*.log");
        WriteText(Path.Combine(source, "custom", ".lhamielignore"), "!keep.log");
        WriteText(Path.Combine(source, "custom", "child", ".gitignore"), "*.txt");
        WriteText(Path.Combine(source, "legacy", ".gitignore"), "*.txt");
        WriteFiles(
            source,
            "root.log", "custom/keep.log", "custom/debug.log", "custom/child/note.txt", "legacy/note.txt");

        var result = await ScanNestedAsync(source, sourceIgnoreFileNames: [".lhamielignore", ".gitignore"]);

        Assert.Equal(
            [
                "Source/.gitignore",
                "Source/custom/.lhamielignore",
                "Source/custom/child/.gitignore",
                "Source/custom/child/note.txt",
                "Source/custom/keep.log",
                "Source/legacy/.gitignore",
            ],
            result);
    }

    [Fact]
    public async Task AnEmptyHigherPriorityRuleFileSuppressesTheFallback()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, ".lhamielignore"), string.Empty);
        WriteText(Path.Combine(source, ".gitignore"), "*.log");
        WriteText(Path.Combine(source, "child", ".gitignore"), "*.log");
        WriteFiles(source, "debug.log", "child/debug.log");

        var result = await ScanNestedAsync(source, sourceIgnoreFileNames: [".lhamielignore", ".gitignore"]);

        Assert.Equal(
            [
                "Source/.gitignore",
                "Source/.lhamielignore",
                "Source/child/.gitignore",
                "Source/child/debug.log",
                "Source/debug.log",
            ],
            result);
    }

    /// <summary>読み込めない除外ルールファイルは、除外したはずのファイルを含めないよう走査を中止する。</summary>
    [Fact]
    public async Task ARuleFileThatCannotBeRead()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        var ruleFile = Path.Combine(source, ".gitignore");
        WriteText(ruleFile, "*.log");
        WriteFiles(source, "debug.log");
        using var exclusiveHandle = new FileStream(ruleFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var exception = await Assert.ThrowsAsync<IOException>(() => ScanNestedAsync(source));

        Assert.Contains(ruleFile, exception.Message);
    }

    [Fact]
    public async Task ARuleFileThatIsLockedBriefly()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        var ruleFile = Path.Combine(source, ".gitignore");
        WriteText(ruleFile, "*.log");
        WriteFiles(source, "debug.log");
        var exclusiveHandle = new FileStream(ruleFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Delay(200, TestContext.Current.CancellationToken)
            .ContinueWith(_ => exclusiveHandle.Dispose(), TaskScheduler.Default);

        var result = await ScanNestedAsync(source);
        await release;

        Assert.Equal(["Source/.gitignore"], result);
    }

    /// <summary>不正な候補名を含む指定は丸ごと捨て、既定の .gitignore を使う。</summary>
    [Fact]
    public async Task AnInvalidRuleFileNameFallsBackToTheDefault()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, ".gitignore"), "*.log");
        WriteFiles(source, "debug.log", "keep.txt");

        var result = await ScanNestedAsync(source, sourceIgnoreFileNames: [@"..\evil"]);

        Assert.Equal(["Source/.gitignore", "Source/keep.txt"], result);
    }

    [Fact]
    public async Task ADirectoryReincludedByANegationKeepsItsSharedFiles()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, "macos", ".gitignore"), string.Join('\n',
        [
            "*.xcworkspace",
            "*.xcodeproj/*",
            "!*.xcodeproj/project.pbxproj",
            "!*.xcodeproj/xcshareddata/",
            "!*.xcodeproj/project.xcworkspace/",
            "!*.xcworkspace/contents.xcworkspacedata",
            "**/xcshareddata/WorkspaceSettings.xcsettings",
        ]));
        WriteFiles(
            source,
            "macos/app.xcodeproj/project.pbxproj",
            "macos/app.xcodeproj/xcshareddata/xcschemes/App.xcscheme",
            "macos/app.xcodeproj/xcshareddata/WorkspaceSettings.xcsettings",
            "macos/app.xcodeproj/project.xcworkspace/contents.xcworkspacedata");

        var result = await ScanNestedAsync(source);

        Assert.Equal(
            [
                "Source/macos/.gitignore",
                "Source/macos/app.xcodeproj/project.pbxproj",
                "Source/macos/app.xcodeproj/project.xcworkspace/contents.xcworkspacedata",
                "Source/macos/app.xcodeproj/xcshareddata/xcschemes/App.xcscheme",
            ],
            result);
    }

    /// <summary>`*` と `!src/` の許可リストでは、再包含した src の配下の子フォルダーは枝刈りされ、配下のファイルは混入しない。</summary>
    [Fact]
    public async Task AnAllowListThatReincludesOneFolder()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var source = NewSource(temp);
        WriteText(Path.Combine(source, "proj", ".gitignore"), string.Join('\n', ["/*", "!/src/"]));
        WriteFiles(source, "proj/top.txt", "proj/src/keep.txt", "proj/src/sub/file.txt");

        var result = await ScanNestedAsync(source);

        Assert.Equal(["Source/proj/src/keep.txt", "Source/proj/src/sub/file.txt"], result);
    }

    /// <summary>ユーザーが明示指定したルートは、anchored の "/build" で除外されて空アーカイブにならない。</summary>
    [Fact]
    public async Task ARootNamedByAnAnchoredRule()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var build = Path.Combine(temp.Path, "build");
        WriteFiles(build, "artifact.txt", "log.txt");

        var result = await ArchiveCompressor.ScanSourceFiles(
            [build], GitignoreMatcher.Compile(["/build"]),
            cancellationToken: TestContext.Current.CancellationToken,
            dirModeOverride: DirectoryStructureMode.IncludeRoot,
            respectNestedGitignore: false);

        Assert.Equal(["build/artifact.txt", "build/log.txt"], RelativePaths(result));
    }

    /// <summary>ユーザーが明示指定したルートは、"node_modules/" のディレクトリ限定ルールでも空にならない。</summary>
    [Fact]
    public async Task ARootNamedByADirectoryRule()
    {
        using var temp = TestDirectory.Create("lhamiel_nested");
        var nodeModules = Path.Combine(temp.Path, "node_modules");
        WriteFiles(nodeModules, "package.json");

        var result = await ArchiveCompressor.ScanSourceFiles(
            [nodeModules], GitignoreMatcher.Compile(["node_modules/"]),
            cancellationToken: TestContext.Current.CancellationToken,
            dirModeOverride: DirectoryStructureMode.IncludeRoot,
            respectNestedGitignore: false);

        Assert.Equal(["node_modules/package.json"], RelativePaths(result));
    }
}
