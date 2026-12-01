using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <c>ArchiveCompressor.ScanSourceFiles</c> が <c>globalIgnoreLines</c>（.lhaignore の行）を二重に積まなくなったこと
/// （旧 GitignoreMatcherLayeringAndTimeoutLogTests）の確認。実際のディレクトリ走査の結果が、
/// 行を渡す経路と matcher だけを渡す経路の両方で同じ一覧になることを実ファイル系で確かめる。
/// 判定: 残す（走査・空フォルダーの印・ネストした .gitignore との合成は実ディレクトリでしか証明できない。
/// 規則の判定そのものは GitignoreMatcher*Tests の純粋関数のテストが持つ）。
/// </summary>
public class GitignoreMatcherScanTests
{
    /// <summary>否定・ディレクトリ限定・アンカー・globstar を混ぜた .lhaignore 相当の規則。</summary>
    private static readonly string[] MixedRules =
    [
        "*.log",
        "!keep.log",
        "build/",
        "/root-only.txt",
        "docs/**/draft*.md",
        "*.tmp",
        "!important.tmp",
        "important.tmp",
    ];

    private static readonly string[] SourceFiles =
    [
        "a.log", "keep.log", "sub/keep.log", "build/out.bin", "root-only.txt",
        "sub/root-only.txt", "docs/x/draft1.md", "docs/final.md", "important.tmp", "other.tmp", "plain.txt",
    ];

    private static async Task<string[]> ScanAsync(IReadOnlyList<string>? globalIgnoreLines)
    {
        using var temp = TestDirectory.Create("lhamiel_layer");
        foreach (var file in SourceFiles)
        {
            var path = Path.Combine(temp.Path, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        // ネストした .gitignore も 1 つ置き、layer 合成の経路を通す。
        File.WriteAllText(Path.Combine(temp.Path, "sub", ".gitignore"), "!root-only.txt\n");

        var entries = await ArchiveCompressor.ScanSourceFiles(
            [temp.Path], GitignoreMatcher.Compile(MixedRules), TestContext.Current.CancellationToken,
            dirModeOverride: DirectoryStructureMode.IncludeRoot,
            respectNestedGitignore: true,
            globalIgnoreLines: globalIgnoreLines);

        var rootName = Path.GetFileName(temp.Path);
        return [.. entries
            .Select(e => e.relativePath[(rootName.Length + 1)..].Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];
    }

    // 除外・否定再包含・ディレクトリ限定・アンカー・globstar の結果。docs/x/ は中身が全部除外された空フォルダーの印。
    private static readonly string[] ExpectedScan =
    [
        "docs/final.md", "docs/x/", "keep.log", "plain.txt", "sub/.gitignore", "sub/keep.log", "sub/root-only.txt",
    ];

    [Fact]
    public async Task ScanWithGlobalIgnoreLines()
    {
        Assert.Equal(ExpectedScan, await ScanAsync(MixedRules));
    }

    [Fact]
    public async Task ScanWithTheMatcherOnly()
    {
        Assert.Equal(ExpectedScan, await ScanAsync(null));
    }
}
