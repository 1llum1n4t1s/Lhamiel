using System.Text;
using Lhamiel.Util;
using Lhamiel.ViewModels;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="LhaignoreFile.EscapeGitignoreLiteral"/>（旧 ExcludedFilePatterns のリテラル名を gitignore のリテラルへ）。
/// Codex P2 (legacy literal escape) の回帰防止を含む。
/// </summary>
public class EscapeGitignoreLiteralTests
{
    [Theory]
    [InlineData("foo.txt", "foo.txt", TestDisplayName = "a plain file name")]
    [InlineData("a*b?c", @"a\*b\?c", TestDisplayName = "wildcards in the middle")]
    [InlineData("foo[1].txt", @"foo\[1\].txt", TestDisplayName = "a character class")]
    [InlineData(@"path\file", @"path\\file", TestDisplayName = "a backslash")]
    [InlineData("a/b", "a/b", TestDisplayName = "a path separator")]
    [InlineData("日本語[1].txt", @"日本語\[1\].txt", TestDisplayName = "non-ASCII text with a bracket")]
    [InlineData("!important.txt", @"\!important.txt", TestDisplayName = "a leading bang")]
    [InlineData("#literal-hash.txt", @"\#literal-hash.txt", TestDisplayName = "a leading hash")]
    [InlineData("!", @"\!", TestDisplayName = "a lone bang")]
    [InlineData("!#x", @"\!#x", TestDisplayName = "a leading bang then a hash")]
    [InlineData("important!", "important!", TestDisplayName = "a trailing bang")]
    [InlineData("v1.0#alpha", "v1.0#alpha", TestDisplayName = "a hash in the middle")]
    [InlineData("", "", TestDisplayName = "an empty string")]
    [InlineData(null, null, TestDisplayName = "null")]
    public void Escapes(string? input, string? expected)
    {
        Assert.Equal(expected, LhaignoreFile.EscapeGitignoreLiteral(input!));
    }
}

/// <summary><see cref="LhaignoreFile.ExtractPatterns"/>（UI 表示用にパターン本体だけを取り出す）。</summary>
public class ExtractPatternsTests
{
    [Fact]
    public void NoLines()
    {
        Assert.Equal([], LhaignoreFile.ExtractPatterns([]));
    }

    [Fact]
    public void OnlyCommentsAndBlankLines()
    {
        Assert.Equal([], LhaignoreFile.ExtractPatterns(["# header", "", "   ", "\t"]));
    }

    [Fact]
    public void PatternsAreKeptInFileOrder()
    {
        Assert.Equal(["b", "a"], LhaignoreFile.ExtractPatterns(["b", "# c", "a"]));
    }

    [Fact]
    public void APatternWithSurroundingWhitespace()
    {
        Assert.Equal(["a.log"], LhaignoreFile.ExtractPatterns(["  a.log\t"]));
    }

    [Fact]
    public void AnIndentedComment()
    {
        Assert.Equal([], LhaignoreFile.ExtractPatterns(["   # indented"]));
    }

    [Fact]
    public void ADuplicateInAnotherCase()
    {
        Assert.Equal(["Thumbs.db"], LhaignoreFile.ExtractPatterns(["Thumbs.db", "thumbs.DB"]));
    }

    [Fact]
    public void ANegatedPattern()
    {
        Assert.Equal(["*.log", "!keep.log"], LhaignoreFile.ExtractPatterns(["*.log", "!keep.log"]));
    }

    [Fact]
    public void AnEscapedHashIsNotAComment()
    {
        Assert.Equal([@"\#literal"], LhaignoreFile.ExtractPatterns([@"\#literal"]));
    }
}

/// <summary><see cref="LhaignoreFile.LinesWithPatternAppended"/>（UI からの追記後の行リスト）。</summary>
public class LinesWithPatternAppendedTests
{
    [Fact]
    public void ToNoLines()
    {
        Assert.Equal(["b"], LhaignoreFile.LinesWithPatternAppended([], "b"));
    }

    [Fact]
    public void AfterAPatternLine()
    {
        Assert.Equal(["a", "", "b"], LhaignoreFile.LinesWithPatternAppended(["a"], "b"));
    }

    [Fact]
    public void AfterABlankLine()
    {
        Assert.Equal(["# header", "", "b"], LhaignoreFile.LinesWithPatternAppended(["# header", ""], "b"));
    }

    [Fact]
    public void AfterAWhitespaceOnlyLine()
    {
        Assert.Equal(["a", "  ", "b"], LhaignoreFile.LinesWithPatternAppended(["a", "  "], "b"));
    }

    [Fact]
    public void AnExistingPattern()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternAppended(["a", "b"], "b"));
    }

    [Fact]
    public void AnExistingPatternInAnotherCase()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternAppended(["Thumbs.db"], "thumbs.DB"));
    }

    [Fact]
    public void AnExistingPatternWithSurroundingWhitespace()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternAppended(["  b\t"], "b"));
    }

    [Fact]
    public void ThePatternOnlyInAComment()
    {
        Assert.Equal(["# b", "", "b"], LhaignoreFile.LinesWithPatternAppended(["# b"], "b"));
    }

    [Fact]
    public void TheNegatedFormOfAnExistingPattern()
    {
        Assert.Equal(["b", "", "!b"], LhaignoreFile.LinesWithPatternAppended(["b"], "!b"));
    }
}

/// <summary><see cref="LhaignoreFile.LinesWithPatternRemoved"/>（UI からの削除後の行リスト）。</summary>
public class LinesWithPatternRemovedTests
{
    [Fact]
    public void NoLines()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternRemoved([], "a"));
    }

    [Fact]
    public void AMissingPattern()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternRemoved(["a", "b"], "c"));
    }

    [Fact]
    public void AnExistingPatternBetweenCommentsAndBlankLines()
    {
        Assert.Equal(
            ["# header", "", "b"],
            LhaignoreFile.LinesWithPatternRemoved(["# header", "", "a", "b"], "a"));
    }

    [Fact]
    public void AnExistingPatternInAnotherCase()
    {
        Assert.Equal([], LhaignoreFile.LinesWithPatternRemoved(["Thumbs.db"], "thumbs.DB"));
    }

    [Fact]
    public void AnExistingPatternWithSurroundingWhitespace()
    {
        Assert.Equal(["b"], LhaignoreFile.LinesWithPatternRemoved(["  a\t", "b"], "a"));
    }

    [Fact]
    public void EveryDuplicateOfThePattern()
    {
        Assert.Equal(["b"], LhaignoreFile.LinesWithPatternRemoved(["a", "b", "A"], "a"));
    }

    [Fact]
    public void ACommentThatReadsLikeThePattern()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternRemoved(["#a"], "#a"));
    }

    [Fact]
    public void ThePatternOnlyAsPartOfALongerLine()
    {
        Assert.Null(LhaignoreFile.LinesWithPatternRemoved(["a/b"], "a"));
    }
}

/// <summary>.lhaignore の読み書きに失敗した場合の扱い。実ファイルのロックで確かめる。</summary>
public class LhaignoreFileAccessTests
{
    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public void ReadLinesAt_MissingFile_IsEmpty()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");

        Assert.Empty(LhaignoreFile.ReadLinesAt(Path.Combine(temp.Path, "sub", ".lhaignore")));
    }

    [Fact]
    public void ReadLinesAt_LockedFile_Throws()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "a");
        using var held = Lock(path);

        Assert.Throws<IOException>(() => LhaignoreFile.ReadLinesAt(path, maxAttempts: 1));
    }

    [Fact]
    public void TryReadExcludedPatterns_LockedFile_IsNull()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "a");
        using var held = Lock(path);

        Assert.Null(MainWindowViewModel.TryReadExcludedPatterns(path));
    }

    [Fact]
    public void TryReadExcludedPatterns_MissingFile_IsEmpty()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");

        Assert.Equal([], MainWindowViewModel.TryReadExcludedPatterns(Path.Combine(temp.Path, ".lhaignore")));
    }

    [Theory]
    [InlineData("append")]
    [InlineData("remove")]
    [InlineData("reset")]
    public void TryUpdateLhaignore_LockedFile_ReturnsTheFailureAndKeepsTheContent(string operation)
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "a");

        Exception? failure;
        using (Lock(path))
        {
            failure = MainWindowViewModel.TryUpdateLhaignore(() =>
            {
                if (operation == "append") LhaignoreFile.AppendPatternAt(path, "b");
                else if (operation == "remove") LhaignoreFile.RemovePatternAt(path, "a");
                else LhaignoreFile.ResetToDefaultsAt(path);
            });
        }

        Assert.NotNull(failure);
        Assert.Equal("a", File.ReadAllText(path));
    }

    [Fact]
    public void AppendPatternAt_WhenTheFileCannotBeCreated_Fails()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var blocker = Path.Combine(temp.Path, "blocker");
        File.WriteAllText(blocker, "x");

        var failure = MainWindowViewModel.TryUpdateLhaignore(
            () => LhaignoreFile.AppendPatternAt(Path.Combine(blocker, ".lhaignore"), "b"));

        Assert.NotNull(failure);
    }

    [Fact]
    public void RemovePatternAt_MissingFile_SucceedsWithoutCreatingIt()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");

        LhaignoreFile.RemovePatternAt(path, "a");

        Assert.False(File.Exists(path));
    }
}

/// <summary>
/// <see cref="LhaignoreFile.EnsureExistsAt"/>（原子的な初回作成）。
/// 実ユーザーの %LocalAppData%\Lhamiel\.lhaignore に触れないよう、必ず一時ディレクトリのパスを渡す。
/// 判定: 残す（BOM・一時ファイルの残骸・既存ファイルの保護は実ファイル系でしか証明できない）。
/// 取り出した純粋関数がない（旧パターンの変換は <c>EnsureExistsAt</c> の中にあり、取り出すと cccc基準以下で
/// 速いテストを書けないため押し下げ不可）。
/// </summary>
public class LhaignoreFileEnsureExistsAtTests
{
    private const string DefaultContent =
        $"{LhaignoreFile.HeaderComment}desktop.ini\r\nThumbs.db\r\n.DS_Store\r\n__MACOSX/\r\n";

    [Fact]
    public void WhenMissing_CreatesTheDefaultContentWithBomAndNoTemporaryFile()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, "sub", ".lhaignore");

        var created = LhaignoreFile.EnsureExistsAt(path, legacyPatterns: null);

        Assert.True(created);
        Assert.Equal(DefaultContent, File.ReadAllText(path, Encoding.UTF8));
        Assert.Equal(Encoding.UTF8.GetPreamble(), File.ReadAllBytes(path)[..3]);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void WithLegacyPatterns_WritesThemEscaped()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");

        var created = LhaignoreFile.EnsureExistsAt(path, ["foo[1].txt", "Thumbs.db"]);

        Assert.True(created);
        Assert.Equal(
            $"{LhaignoreFile.HeaderComment}foo\\[1\\].txt\r\nThumbs.db\r\n",
            File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void WithLegacyPatterns_SkipsBlankAndNullEntriesAndTrims()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");

        LhaignoreFile.EnsureExistsAt(path, ["  ", "", null!, "  a.log\t"]);

        Assert.Equal($"{LhaignoreFile.HeaderComment}a.log\r\n", File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void WithAnEmptyLegacyList_WritesTheHeaderOnly()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");

        var created = LhaignoreFile.EnsureExistsAt(path, []);

        Assert.True(created);
        Assert.Equal(LhaignoreFile.HeaderComment, File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void WhenTheFileExists_ReturnsFalseAndKeepsItWithoutATemporaryFile()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "user-rule/");

        Assert.False(LhaignoreFile.EnsureExistsAt(path, ["legacy"]));
        Assert.Equal("user-rule/", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void WhenTheParentIsAFile_ReturnsFalseAndCreatesNothing()
    {
        using var temp = TestDirectory.Create("Lhamiel_lhaignore");
        var blocker = Path.Combine(temp.Path, "blocker");
        File.WriteAllText(blocker, "x");

        Assert.False(LhaignoreFile.EnsureExistsAt(Path.Combine(blocker, ".lhaignore"), legacyPatterns: null));
        Assert.Equal([blocker], Directory.GetFileSystemEntries(temp.Path));
    }
}
