using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// GitignoreMatcher のテスト共通の補助。規則は行を <c>\n</c> でつないだ 1 つの文字列で書き、
/// 各例が「規則 → 判定対象 → 結果」の表として読めるようにする。
/// </summary>
internal static class MatcherRules
{
    public static GitignoreMatcher Compile(string rules) => GitignoreMatcher.Compile(rules.Split('\n'));

    public static bool Excluded(
        string rules, string path, bool isDirectory = false, bool singleFileMode = false, bool traversalMode = false)
        => Compile(rules).IsExcluded(path, isDirectory, singleFileMode, traversalMode);
}

/// <summary>
/// <see cref="GitignoreMatcher.Compile"/> / <see cref="GitignoreMatcher.CompileLayered(IEnumerable{ValueTuple{string, IEnumerable{string}}})"/>
/// が規則として採用する行と、安全側で捨てる行（<see cref="GitignoreMatcher.HasRules"/> で観測する）。
/// ParseLine・TryBuildRegex の「規則にならない」分岐は公開面のここからだけ届く。
/// </summary>
public class GitignoreMatcherCompileTests
{
    [Theory]
    [InlineData("", TestDisplayName = "an empty line")]
    [InlineData("  ", TestDisplayName = "spaces only")]
    [InlineData("\t\r", TestDisplayName = "a tab and a carriage return")]
    [InlineData("# comment", TestDisplayName = "a comment")]
    [InlineData("!", TestDisplayName = "a lone negation mark")]
    [InlineData("/", TestDisplayName = "a lone slash")]
    [InlineData("//", TestDisplayName = "two slashes")]
    [InlineData("!/", TestDisplayName = "a negated lone slash")]
    [InlineData("[abc", TestDisplayName = "an unterminated character class")]
    [InlineData(@"[a\]", TestDisplayName = "a character class whose end is escaped")]
    [InlineData("[]", TestDisplayName = "an empty character class")]
    [InlineData("[!]", TestDisplayName = "an empty negated character class")]
    [InlineData("[/]", TestDisplayName = "a character class of only a slash")]
    [InlineData("[z-a]", TestDisplayName = "a descending range")]
    public void LinesThatBecomeNoRule(string line)
    {
        Assert.False(GitignoreMatcher.Compile([line]).HasRules);
    }

    [Theory]
    [InlineData("*.log", TestDisplayName = "a glob")]
    [InlineData("\t# tab comment", TestDisplayName = "a hash after a leading tab (the tab is part of the name)")]
    [InlineData(@"\#literal", TestDisplayName = "an escaped hash")]
    [InlineData(@"\!literal", TestDisplayName = "an escaped negation mark")]
    [InlineData("!keep.log", TestDisplayName = "a negation")]
    [InlineData("/build", TestDisplayName = "an anchored name")]
    [InlineData("build/", TestDisplayName = "a directory name")]
    [InlineData("**", TestDisplayName = "a lone double star")]
    [InlineData("[]a]", TestDisplayName = "a class starting with a closing bracket")]
    [InlineData("[a-]", TestDisplayName = "a class ending with a dash")]
    [InlineData(@"[\\-]", TestDisplayName = "a class with a backslash and a dash")]
    public void LinesThatBecomeARule(string line)
    {
        Assert.True(GitignoreMatcher.Compile([line]).HasRules);
    }

    [Fact]
    public void RuleLinesAmongBlankLinesAndComments()
    {
        Assert.True(GitignoreMatcher.Compile(["", "  ", "# comment", "*.log"]).HasRules);
    }

    [Fact]
    public void ARuleAmongBlankLinesAndCommentsStillMatches()
    {
        Assert.True(GitignoreMatcher.Compile(["", "  ", "# comment", "*.log"]).IsExcluded("debug.log", isDirectory: false));
    }

    [Fact]
    public void NoLines()
    {
        Assert.False(GitignoreMatcher.Compile([]).HasRules);
    }

    [Fact]
    public void NoLayers()
    {
        Assert.False(GitignoreMatcher.CompileLayered([]).HasRules);
    }

    [Fact]
    public void LayersWithoutRules()
    {
        Assert.False(GitignoreMatcher.CompileLayered([(string.Empty, new[] { "# c" }), ("src", new[] { "" })]).HasRules);
    }

    [Fact]
    public void ANoRuleMatcherExcludesNothing()
    {
        Assert.False(GitignoreMatcher.Empty.IsExcluded("anything", isDirectory: false));
    }
}

/// <summary>
/// <see cref="GitignoreMatcher.IsExcluded"/> の既定（flat）モードでのパターン構文（ParseLine・TryBuildRegex の結果）。
/// 判定: 純粋関数。各行が規則 1 つと判定対象 1 つの例。
/// </summary>
public class GitignoreMatcherSyntaxTests
{
    [Theory]
    [InlineData("*.log", "a.log", true, TestDisplayName = "star: a file in the root")]
    [InlineData("*.log", "path/b.log", true, TestDisplayName = "star: a file in a subdirectory")]
    [InlineData("*.log", "a/.log", true, TestDisplayName = "star: zero characters before the suffix")]
    [InlineData("*.log", "a.txt", false, TestDisplayName = "star: another suffix")]
    [InlineData("*.log", "a.log.txt", false, TestDisplayName = "star: the suffix is not at the end")]
    [InlineData("a*b", "ab", true, TestDisplayName = "star: matches no character")]
    [InlineData("a*b", "axxb", true, TestDisplayName = "star: matches several characters")]
    [InlineData("a*b", "a/b", false, TestDisplayName = "star: does not cross a slash")]
    [InlineData("file?.txt", "file1.txt", true, TestDisplayName = "question: one digit")]
    [InlineData("file?.txt", "fileA.txt", true, TestDisplayName = "question: one letter")]
    [InlineData("file?.txt", "file.txt", false, TestDisplayName = "question: no character")]
    [InlineData("file?.txt", "file12.txt", false, TestDisplayName = "question: two characters")]
    [InlineData("file?.txt", "file/.txt", false, TestDisplayName = "question: does not match a slash")]
    public void Wildcards(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData(".DS_Store", ".DS_Store", true, TestDisplayName = "a name in the root")]
    [InlineData(".DS_Store", "a/b/c/.DS_Store", true, TestDisplayName = "a name at any depth")]
    [InlineData(".DS_Store", "readme.txt", false, TestDisplayName = "another name")]
    [InlineData(".DS_Store", "my.DS_Store.bak", false, TestDisplayName = "the name inside a longer name")]
    [InlineData("/build", "build", true, TestDisplayName = "a leading slash: the root entry")]
    [InlineData("/build", "build/output.txt", true, TestDisplayName = "a leading slash: a descendant of the root entry")]
    [InlineData("/build", "src/build", false, TestDisplayName = "a leading slash: a deeper entry")]
    [InlineData("doc/manual.txt", "doc/manual.txt", true, TestDisplayName = "a middle slash: from the root")]
    [InlineData("doc/manual.txt", "src/doc/manual.txt", false, TestDisplayName = "a middle slash: below another directory")]
    [InlineData("src/sub/*.log", "src/sub/debug.log", true, TestDisplayName = "a middle slash with a glob: inside")]
    [InlineData("src/sub/*.log", "other/sub/debug.log", false, TestDisplayName = "a middle slash with a glob: outside")]
    [InlineData("a/b", "a/b/c", true, TestDisplayName = "a middle slash: a descendant")]
    public void Anchoring(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("thumbs.db", "Thumbs.db", true, TestDisplayName = "different capitalization")]
    [InlineData("thumbs.db", "THUMBS.DB", true, TestDisplayName = "upper case")]
    [InlineData("thumbs.db", "dir/Thumbs.db", true, TestDisplayName = "different capitalization in a subdirectory")]
    [InlineData("ÄB", "äb", true, TestDisplayName = "a non-ASCII letter in another case")]
    [InlineData("日本語.txt", "日本語.txt", true, TestDisplayName = "a Japanese name")]
    [InlineData("日本語.txt", "日本.txt", false, TestDisplayName = "another Japanese name")]
    [InlineData("a.b", "a.b", true, TestDisplayName = "a dot: the dot")]
    [InlineData("a.b", "axb", false, TestDisplayName = "a dot: another character")]
    [InlineData("a+b", "a+b", true, TestDisplayName = "a plus: the plus")]
    [InlineData("a+b", "aab", false, TestDisplayName = "a plus: repeated letters")]
    [InlineData("a|b", "a|b", true, TestDisplayName = "a pipe: the pipe")]
    [InlineData("a|b", "a", false, TestDisplayName = "a pipe: one alternative")]
    [InlineData("a$", "a$", true, TestDisplayName = "a dollar: the dollar")]
    [InlineData("a$", "a", false, TestDisplayName = "a dollar: without the dollar")]
    [InlineData("a{2}", "a{2}", true, TestDisplayName = "braces: the braces")]
    [InlineData("a{2}", "aa", false, TestDisplayName = "braces: a repeat count")]
    public void CaseAndLiteralCharacters(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData(@"\#literal", "#literal", true, TestDisplayName = "an escaped hash: the hash name")]
    [InlineData(@"\#literal", "literal", false, TestDisplayName = "an escaped hash: without the hash")]
    [InlineData(@"\!literal", "!literal", true, TestDisplayName = "an escaped bang: the bang name")]
    [InlineData(@"\a", "a", true, TestDisplayName = "a backslash before an ordinary letter")]
    [InlineData("*.log  ", "a.log", true, TestDisplayName = "trailing spaces are ignored")]
    [InlineData("*.log\t", "a.log", true, TestDisplayName = "a trailing tab is ignored")]
    [InlineData(" a", " a", true, TestDisplayName = "leading space: a name with the space")]
    [InlineData(" a", "a", false, TestDisplayName = "leading space: a name without the space")]
    public void CommentsEscapesAndWhitespace(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("**/foo", "foo", true, TestDisplayName = "leading: in the root")]
    [InlineData("**/foo", "a/foo", true, TestDisplayName = "leading: one directory deep")]
    [InlineData("**/foo", "a/b/c/foo", true, TestDisplayName = "leading: several directories deep")]
    [InlineData("**/foo", "foobar", false, TestDisplayName = "leading: a longer name")]
    [InlineData("foo/**", "foo/bar", true, TestDisplayName = "trailing: a direct child")]
    [InlineData("foo/**", "foo/sub/bar", true, TestDisplayName = "trailing: a nested file")]
    [InlineData("foo/**", "foo", false, TestDisplayName = "trailing: the directory itself")]
    [InlineData("foo/**", "notfoo/bar", false, TestDisplayName = "trailing: another directory")]
    [InlineData("foo/**", "x/foo/bar", false, TestDisplayName = "trailing: below another directory")]
    [InlineData("foo/**/bar", "foo/bar", true, TestDisplayName = "middle: zero directories")]
    [InlineData("foo/**/bar", "foo/x/bar", true, TestDisplayName = "middle: one directory")]
    [InlineData("foo/**/bar", "foo/a/b/c/bar", true, TestDisplayName = "middle: several directories")]
    [InlineData("foo/**/bar", "foobar", false, TestDisplayName = "middle: the separator is lost")]
    [InlineData("foo/**/bar", "foobar.txt", false, TestDisplayName = "middle: the separator is lost with an extension")]
    [InlineData("foo/**/bar", "xfoo/bar", false, TestDisplayName = "middle: a character before the first name")]
    [InlineData("foo/**/bar", "foo/barx", false, TestDisplayName = "middle: a character after the last name")]
    [InlineData("foo/**/bar", "foo/bar.txt", false, TestDisplayName = "middle: an extension after the last name")]
    [InlineData("**", "a", true, TestDisplayName = "alone: a file in the root")]
    [InlineData("**", "a/b", true, TestDisplayName = "alone: a nested file")]
    [InlineData("/**", "a/b", true, TestDisplayName = "alone after a slash: a nested file")]
    public void Globstar(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("ab**cd", "abcd", true, TestDisplayName = "embedded: no characters between")]
    [InlineData("ab**cd", "abxxxcd", true, TestDisplayName = "embedded: several characters between")]
    [InlineData("ab**cd", "ab/cd", false, TestDisplayName = "embedded: a slash between")]
    [InlineData("ab**cd", "ab/xx/cd", false, TestDisplayName = "embedded: directories between")]
    [InlineData("/ab**cd", "abxcd", true, TestDisplayName = "embedded with a leading slash: one character between")]
    [InlineData("/ab**cd", "ab/cd", false, TestDisplayName = "embedded with a leading slash: a slash between")]
    [InlineData("/ab**cd", "sub/abcd", false, TestDisplayName = "embedded with a leading slash: below a directory")]
    [InlineData("foo**", "foobar", true, TestDisplayName = "trailing without a slash: a longer name")]
    [InlineData("foo**", "foo", true, TestDisplayName = "trailing without a slash: the name")]
    [InlineData("**foo", "xxfoo", true, TestDisplayName = "leading without a slash: a longer name")]
    [InlineData("**foo", "foo", true, TestDisplayName = "leading without a slash: the name")]
    [InlineData("a/**b", "a/xb", true, TestDisplayName = "after a slash without a following slash: in the directory")]
    [InlineData("a/**b", "a/x/b", false, TestDisplayName = "after a slash without a following slash: across a directory")]
    public void DoubleStarsThatAreNotGlobstars(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("[abc].log", "a.log", true, TestDisplayName = "a member")]
    [InlineData("[abc].log", "c.log", true, TestDisplayName = "the last member")]
    [InlineData("[abc].log", "d.log", false, TestDisplayName = "a non-member")]
    [InlineData("[abc].log", "!.log", false, TestDisplayName = "a bang is not a member")]
    [InlineData("[!a].tmp", "b.tmp", true, TestDisplayName = "negated: a non-member")]
    [InlineData("[!a].tmp", "!.tmp", true, TestDisplayName = "negated: a bang is a non-member")]
    [InlineData("[!a].tmp", "a.tmp", false, TestDisplayName = "negated: a member")]
    [InlineData("foo[ab/]bar", "fooabar", true, TestDisplayName = "with a slash member: another member")]
    [InlineData("foo[ab/]bar", "foo/bar", false, TestDisplayName = "with a slash member: the slash")]
    [InlineData("foo[.-0]bar", "foo.bar", true, TestDisplayName = "a range containing a slash: the first end")]
    [InlineData("foo[.-0]bar", "foo0bar", true, TestDisplayName = "a range containing a slash: the last end")]
    [InlineData("foo[.-0]bar", "foo/bar", false, TestDisplayName = "a range containing a slash: the slash")]
    [InlineData("foo[!.-0]bar", "fooXbar", true, TestDisplayName = "a negated range containing a slash: outside")]
    [InlineData("foo[!.-0]bar", "foo.bar", false, TestDisplayName = "a negated range containing a slash: the first end")]
    [InlineData("foo[!.-0]bar", "foo0bar", false, TestDisplayName = "a negated range containing a slash: the last end")]
    [InlineData("foo[!.-0]bar", "foo/bar", false, TestDisplayName = "a negated range containing a slash: the slash")]
    [InlineData("foo[!a]bar", "fooxbar", true, TestDisplayName = "negated: a letter between names")]
    [InlineData("foo[!a]bar", "foo/bar", false, TestDisplayName = "negated: the slash between names")]
    [InlineData("foo[!a]bar", "fooabar", false, TestDisplayName = "negated: the member between names")]
    [InlineData("foo[!/]bar", "fooxbar", true, TestDisplayName = "negated slash: a letter")]
    [InlineData("foo[!/]bar", "foo/bar", false, TestDisplayName = "negated slash: the slash")]
    public void CharacterClasses(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData(@"[a\]b]", "a", true, TestDisplayName = "an escaped bracket: a member before it")]
    [InlineData(@"[a\]b]", "]", true, TestDisplayName = "an escaped bracket: the bracket")]
    [InlineData(@"[a\]b]", "b", true, TestDisplayName = "an escaped bracket: a member after it")]
    [InlineData(@"[a\]b]", "c", false, TestDisplayName = "an escaped bracket: a non-member")]
    [InlineData("[]a]", "]", true, TestDisplayName = "a leading bracket: the bracket")]
    [InlineData("[]a]", "a", true, TestDisplayName = "a leading bracket: another member")]
    [InlineData("[]a]", "b", false, TestDisplayName = "a leading bracket: a non-member")]
    [InlineData("[!]a]", "b", true, TestDisplayName = "a negated leading bracket: a non-member")]
    [InlineData("[!]a]", "]", false, TestDisplayName = "a negated leading bracket: the bracket")]
    [InlineData("[a-]", "-", true, TestDisplayName = "a trailing dash: the dash")]
    [InlineData("[a-]", "a", true, TestDisplayName = "a trailing dash: the letter")]
    [InlineData("[a-]", "b", false, TestDisplayName = "a trailing dash: a non-member")]
    [InlineData("[!a-]", "b", true, TestDisplayName = "a negated trailing dash: a non-member")]
    [InlineData("[!a-]", "-", false, TestDisplayName = "a negated trailing dash: the dash")]
    [InlineData("[!a-]", "a", false, TestDisplayName = "a negated trailing dash: the letter")]
    [InlineData(@"[a\-]", "-", true, TestDisplayName = "an escaped trailing dash: the dash")]
    [InlineData(@"[a\-]", "b", false, TestDisplayName = "an escaped trailing dash: a non-member")]
    [InlineData(@"[\\-]", "-", true, TestDisplayName = "backslashes in an even run before a dash: the dash")]
    [InlineData(@"[\\-]", "a", false, TestDisplayName = "backslashes in an even run before a dash: a non-member")]
    public void CharacterClassEdges(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("[/]", "foo", TestDisplayName = "a slash-only class: a name")]
    [InlineData("[/]", "a/b", TestDisplayName = "a slash-only class: a path")]
    [InlineData("[z-a]", "z", TestDisplayName = "a descending range: its first end")]
    public void DiscardedRulesExcludeNothing(string rules, string path)
    {
        Assert.False(MatcherRules.Excluded(rules, path));
    }
}

/// <summary>
/// <see cref="GitignoreMatcher.IsExcluded"/> の既定（flat）モードでの判定の枠組み
/// （パスの正規化・ディレクトリ限定・否定・単一ファイルモード）。判定: 純粋関数。
/// </summary>
public class GitignoreMatcherIsExcludedTests
{
    [Theory]
    [InlineData("*", "", TestDisplayName = "an empty path")]
    [InlineData("*", "/", TestDisplayName = "only a slash")]
    public void PathsWithNoName(string rules, string path)
    {
        Assert.False(MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("a.log", "/a.log", true, TestDisplayName = "a leading slash is dropped")]
    [InlineData(@"src/sub/*.log", @"src\sub\debug.log", true, TestDisplayName = "backslash separators: inside")]
    [InlineData(@"src/sub/*.log", @"other\sub\debug.log", false, TestDisplayName = "backslash separators: outside")]
    public void PathSpelling(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData(@"a\b\c", "a/b/c", TestDisplayName = "backslash separators")]
    [InlineData("a/b/c", "a/b/c", TestDisplayName = "already normalized")]
    public void NormalizePath(string path, string expected)
    {
        Assert.Equal(expected, GitignoreMatcher.NormalizePath(path));
    }

    [Theory]
    [InlineData("node_modules/", "node_modules", true, true, TestDisplayName = "a directory in the root")]
    [InlineData("node_modules/", "a/node_modules", true, true, TestDisplayName = "a nested directory")]
    [InlineData("node_modules/", "node_modules", false, false, TestDisplayName = "a file with the directory's name")]
    [InlineData("node_modules/", "a/node_modules", false, false, TestDisplayName = "a nested file with the directory's name")]
    [InlineData("node_modules/", "node_modules/a.js", false, true, TestDisplayName = "a file inside")]
    [InlineData("node_modules/", "src/node_modules/index.js", false, true, TestDisplayName = "a file inside a nested directory")]
    [InlineData("node_modules/", "node_modules/a/b/c.js", false, true, TestDisplayName = "a file several levels inside")]
    [InlineData("node_modules/", "xnode_modules", true, false, TestDisplayName = "a directory with a longer name")]
    [InlineData("/build/", "build", true, true, TestDisplayName = "anchored: the root directory")]
    [InlineData("/build/", "build/out.o", false, true, TestDisplayName = "anchored: a file inside the root directory")]
    [InlineData("/build/", "src/build", true, false, TestDisplayName = "anchored: a nested directory")]
    [InlineData("/build/", "src/build/out.o", false, false, TestDisplayName = "anchored: a file inside a nested directory")]
    public void DirectoryOnlyRules(string rules, string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path, isDirectory));
    }

    [Theory]
    [InlineData("*.log\n!keep.log", "debug.log", true, TestDisplayName = "negation: a file it does not name")]
    [InlineData("*.log\n!keep.log", "keep.log", false, TestDisplayName = "negation: the file it names")]
    [InlineData("*.log\n!keep.log", "a/keep.log", false, TestDisplayName = "negation: the file in a subdirectory")]
    [InlineData("!keep.log\n*.log", "keep.log", true, TestDisplayName = "negation before the exclusion")]
    [InlineData("*.tmp\n!important.tmp\nimportant.tmp", "important.tmp", true, TestDisplayName = "excluded again after the negation")]
    [InlineData("*.tmp\n!important.tmp\nimportant.tmp", "other.tmp", true, TestDisplayName = "another file of the same suffix")]
    public void Negation(string rules, string path, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path));
    }

    [Theory]
    [InlineData("src", true, false, TestDisplayName = "the directory itself")]
    [InlineData("src/sub", true, true, TestDisplayName = "a child directory")]
    [InlineData("src/sub/inner", true, true, TestDisplayName = "a grandchild directory")]
    [InlineData("src/main.c", false, true, TestDisplayName = "a child file")]
    [InlineData("src/sub/file.c", false, true, TestDisplayName = "a file in a child directory")]
    [InlineData("src/build/obj.o", false, true, TestDisplayName = "a build output")]
    [InlineData("readme.txt", false, true, TestDisplayName = "a file outside")]
    public void NegatedDirectoryRuleOnlyReincludesTheDirectoryItself(string path, bool isDirectory, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded("*\n!src/", path, isDirectory));
    }

    [Theory]
    [InlineData("/build\n*.log", "build", true, false, TestDisplayName = "an anchored name is skipped")]
    [InlineData("/build\n*.log", "build", false, true, TestDisplayName = "an anchored name applies without the mode")]
    [InlineData("/build\n*.log", "debug.log", true, true, TestDisplayName = "an unanchored glob still applies")]
    [InlineData("doc/manual.txt", "doc/manual.txt", true, false, TestDisplayName = "a rule with a middle slash is skipped")]
    [InlineData("/build/", "build/x", true, false, TestDisplayName = "an anchored directory rule is skipped")]
    [InlineData("node_modules/", "C:/foo/node_modules/a.js", true, true, TestDisplayName = "a directory rule matches a parent segment")]
    public void SingleFileMode(string rules, string path, bool singleFileMode, bool expected)
    {
        Assert.Equal(expected, MatcherRules.Excluded(rules, path, singleFileMode: singleFileMode));
    }
}

/// <summary>
/// <see cref="GitignoreMatcher.CompileLayered(IEnumerable{ValueTuple{string, IEnumerable{string}}})"/> で重ねた
/// 階層（<c>.gitignore</c> のスコープ）ごとの判定。判定: 純粋関数。
/// </summary>
public class GitignoreMatcherLayeredTests
{
    private static GitignoreMatcher Layered(params (string? Base, string[] Lines)[] layers)
        => GitignoreMatcher.CompileLayered(layers.Select(l => (l.Base!, (IEnumerable<string>)l.Lines)));

    [Theory]
    [InlineData("foo.lha", false, true, TestDisplayName = "the root layer: in the root")]
    [InlineData("src/repo/foo.lha", false, true, TestDisplayName = "the root layer: inside the nested scope")]
    [InlineData("src/repo/debug.log", false, true, TestDisplayName = "the nested layer: in its scope")]
    [InlineData("src/repo/sub/debug.log", false, true, TestDisplayName = "the nested layer: below its scope")]
    [InlineData("debug.log", false, false, TestDisplayName = "the nested layer: outside it in the root")]
    [InlineData("src/other/debug.log", false, false, TestDisplayName = "the nested layer: outside it in another directory")]
    [InlineData("src/repo", true, false, TestDisplayName = "the nested layer: the scope directory itself")]
    [InlineData("src/repository/debug.log", false, false, TestDisplayName = "the nested layer: a directory sharing the name prefix")]
    [InlineData("SRC/Repo/debug.log", false, true, TestDisplayName = "the nested layer: another capitalization of the scope")]
    public void RuleScopes(string path, bool isDirectory, bool expected)
    {
        var m = Layered((string.Empty, ["*.lha"]), ("src/repo", ["*.log"]));

        Assert.Equal(expected, m.IsExcluded(path, isDirectory));
    }

    [Theory]
    [InlineData("debug.log", true, TestDisplayName = "a file the deeper layer does not name")]
    [InlineData("src/repo/debug.log", true, TestDisplayName = "another file inside the deeper scope")]
    [InlineData("src/repo/keep.log", false, TestDisplayName = "the file the deeper layer re-includes")]
    [InlineData("src/other/keep.log", true, TestDisplayName = "the same name outside the deeper scope")]
    public void DeeperLayerWins(string path, bool expected)
    {
        var m = Layered((string.Empty, ["*.log"]), ("src/repo", ["!keep.log"]));

        Assert.Equal(expected, m.IsExcluded(path, isDirectory: false));
    }

    [Theory]
    [InlineData("src/repo/build", true, true, TestDisplayName = "the anchored name in its scope")]
    [InlineData("src/repo/build/x.o", false, true, TestDisplayName = "a file below the anchored name")]
    [InlineData("build", true, false, TestDisplayName = "the same name in the root")]
    [InlineData("src/other/build", true, false, TestDisplayName = "the same name in another directory")]
    public void AnchoredRuleIsLocalToItsLayer(string path, bool isDirectory, bool expected)
    {
        var m = Layered((string.Empty, []), ("src/repo", ["/build"]));

        Assert.Equal(expected, m.IsExcluded(path, isDirectory));
    }

    [Fact]
    public void ABaseWithBackslashesAndTrailingSeparators()
    {
        var m = Layered((@"src\repo\", ["*.log"]));

        Assert.True(m.IsExcluded("src/repo/a.log", isDirectory: false));
    }

    [Fact]
    public void ANullBaseIsTheRoot()
    {
        var m = Layered((null, ["*.log"]));

        Assert.True(m.IsExcluded("a/b.log", isDirectory: false));
    }
}
