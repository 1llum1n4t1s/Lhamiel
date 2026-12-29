using System.Text.RegularExpressions;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="GitignoreMatcher"/> の正規表現タイムアウト（ReDoS 防御）時の倒し方を検証する。判定: 純粋関数。
/// <para>
/// 方針: タイムアウトは「除外側」に倒す。除外ルールは一致扱い（除外）、否定（再包含）ルールは不一致扱い
/// （再包含しない）。flat 経路・traversalMode（DFS 枝刈り）の両方で同じ向きになることを確認する。
/// </para>
/// <para>
/// 実際の 100ms タイムアウトは環境依存で不安定なため、<see cref="GitignoreMatcher.MatchOverrideForTests"/>
/// で特定パターンの照合だけ <see cref="RegexMatchTimeoutException"/> を決定的に投げさせる。
/// フックは <see cref="AsyncLocal{T}"/> なので並列実行される他テストには影響しない。
/// タイムアウト時の Warning ログ（初回の詳細と 10 の累乗件目の集計）は、ログの差し替え口が無く未検証。
/// </para>
/// </summary>
public sealed class GitignoreMatcherTimeoutTests
{
    /// <summary>
    /// 正規表現文字列に <paramref name="marker"/> を含むルールの照合だけタイムアウトさせ、
    /// それ以外は通常どおり照合するフックを設定して <paramref name="body"/> を実行し、その結果を返す。
    /// </summary>
    private static T WithTimeoutFor<T>(string marker, Func<T> body)
    {
        GitignoreMatcher.MatchOverrideForTests.Value = (regex, input) =>
        {
            if (regex.ToString().Contains(marker, StringComparison.Ordinal))
                throw new RegexMatchTimeoutException(input, regex.ToString(), TimeSpan.FromMilliseconds(100));
            return regex.IsMatch(input);
        };
        try
        {
            return body();
        }
        finally
        {
            GitignoreMatcher.MatchOverrideForTests.Value = null;
        }
    }

    [Theory]
    [InlineData("secret.txt", TestDisplayName = "a file in the root")]
    [InlineData("sub/secret-2.txt", TestDisplayName = "a file in a subdirectory")]
    public void AnExcludeRuleThatTimesOutExcludesTheFile(string path)
    {
        var m = GitignoreMatcher.Compile(["secret*.txt"]);

        Assert.True(WithTimeoutFor("secret", () => m.IsExcluded(path, isDirectory: false)));
    }

    [Theory]
    [InlineData("secretdir", true, TestDisplayName = "a directory")]
    [InlineData("secret.txt", false, TestDisplayName = "a file")]
    public void AnExcludeRuleThatTimesOutPrunesInTraversalMode(string path, bool isDirectory)
    {
        var m = GitignoreMatcher.Compile(["secretdir/", "secret*.txt"]);

        Assert.True(WithTimeoutFor("secret", () => m.IsExcluded(path, isDirectory, traversalMode: true)));
    }

    [Fact]
    public void ADirectoryRuleThatTimesOutExcludesTheFilesBelow()
    {
        var m = GitignoreMatcher.Compile(["secretdir/"]);

        Assert.True(WithTimeoutFor("secret", () => m.IsExcluded("secretdir/a.txt", isDirectory: false)));
    }

    [Theory]
    [InlineData(false, TestDisplayName = "flat mode")]
    [InlineData(true, TestDisplayName = "traversal mode")]
    public void ANegationThatTimesOutDoesNotReinclude(bool traversalMode)
    {
        var m = GitignoreMatcher.Compile(["*.key", "!keep.key"]);

        Assert.True(WithTimeoutFor("keep", () => m.IsExcluded("keep.key", isDirectory: false, traversalMode: traversalMode)));
    }

    [Theory]
    [InlineData("other.key", true, TestDisplayName = "an excluded file")]
    [InlineData("other.txt", false, TestDisplayName = "a file no rule names")]
    public void ARuleThatDoesNotTimeOutIsUnaffected(string path, bool expected)
    {
        var m = GitignoreMatcher.Compile(["*.key", "!keep.key"]);

        Assert.Equal(expected, WithTimeoutFor("keep", () => m.IsExcluded(path, isDirectory: false)));
    }

    [Fact]
    public void ANegatedDirectoryRuleWithoutATimeoutReincludesTheDirectory()
    {
        var m = GitignoreMatcher.Compile(["*", "!keepdir/"]);

        Assert.False(m.IsExcluded("keepdir", isDirectory: true, traversalMode: true));
    }

    [Theory]
    [InlineData(false, TestDisplayName = "flat mode")]
    [InlineData(true, TestDisplayName = "traversal mode")]
    public void ANegatedDirectoryRuleThatTimesOutDoesNotReinclude(bool traversalMode)
    {
        var m = GitignoreMatcher.Compile(["*", "!keepdir/"]);

        Assert.True(WithTimeoutFor("keepdir", () => m.IsExcluded("keepdir", isDirectory: true, traversalMode: traversalMode)));
    }

    [Fact]
    public void RepeatedTimeoutsStayExcludedAndAreCountedPerRule()
    {
        var m = GitignoreMatcher.Compile(["secret*.txt", "*.bak"]);

        var results = WithTimeoutFor(
            "secret", () => Enumerable.Range(0, 25).Select(i => m.IsExcluded($"secret{i}.txt", isDirectory: false)).ToArray());

        Assert.Equal(Enumerable.Repeat(true, 25), results);
        Assert.Equal(25, m.RegexTimeoutCount);
    }

    [Fact]
    public void NoTimeoutCountsNothing()
    {
        var m = GitignoreMatcher.Compile(["secret*.txt"]);

        m.IsExcluded("secret.txt", isDirectory: false);

        Assert.Equal(0, m.RegexTimeoutCount);
    }

    [Theory]
    [InlineData(0, false, TestDisplayName = "zero")]
    [InlineData(1, false, TestDisplayName = "one (the detailed log covers it)")]
    [InlineData(10, true, TestDisplayName = "ten")]
    [InlineData(100, true, TestDisplayName = "one hundred")]
    [InlineData(110, false, TestDisplayName = "one hundred and ten")]
    [InlineData(int.MaxValue, false, TestDisplayName = "the largest count")]
    public void LogsAggregateOnPowersOfTen(int count, bool expected)
    {
        Assert.Equal(expected, GitignoreMatcher.IsPowerOfTen(count));
    }
}
