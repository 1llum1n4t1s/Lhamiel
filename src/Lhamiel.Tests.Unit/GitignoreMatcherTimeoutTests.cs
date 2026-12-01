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
        // 旧実装はタイムアウトを「不一致」にしていたため、除外したい secret.txt が黙ってアーカイブに入っていた。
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
        // flat 経路でファイルの親ディレクトリを directoryOnly ルールへ照合する分岐もタイムアウト時は除外する。
        var m = GitignoreMatcher.Compile(["secretdir/"]);

        Assert.True(WithTimeoutFor("secret", () => m.IsExcluded("secretdir/a.txt", isDirectory: false)));
    }

    [Fact]
    public void ANegationWithoutATimeoutReincludesTheFile()
    {
        var m = GitignoreMatcher.Compile(["*.key", "!keep.key"]);

        Assert.False(m.IsExcluded("keep.key", isDirectory: false));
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

    // === タイムアウト件数の集計（ログ抑制）(旧 GitignoreMatcherLayeringAndTimeoutLogTests) ===

    [Fact]
    public void RepeatedTimeoutsStayExcluded()
    {
        var m = GitignoreMatcher.Compile(["secret*.txt"]);

        var results = WithTimeoutFor(
            "secret", () => Enumerable.Range(0, 25).Select(i => m.IsExcluded($"secret{i}.txt", isDirectory: false)).ToArray());

        Assert.Equal(Enumerable.Repeat(true, 25), results);
    }

    [Fact]
    public void RepeatedTimeoutsAreCountedPerRule()
    {
        var m = GitignoreMatcher.Compile(["secret*.txt", "*.bak"]);

        WithTimeoutFor("secret", () => Enumerable.Range(0, 25).Count(i => m.IsExcluded($"secret{i}.txt", isDirectory: false)));

        Assert.Equal(25, m.RegexTimeoutCount);
    }

    [Fact]
    public void AnotherPathAddsToTheSameRulesCount()
    {
        var m = GitignoreMatcher.Compile(["secret*.txt", "*.bak"]);

        WithTimeoutFor("secret", () => m.IsExcluded("secret1.txt", isDirectory: false));
        WithTimeoutFor("secret", () => m.IsExcluded("x.bak", isDirectory: false));

        Assert.Equal(2, m.RegexTimeoutCount);
    }

    [Fact]
    public void NoTimeoutCountsNothing()
    {
        var m = GitignoreMatcher.Compile(["secret*.txt"]);

        m.IsExcluded("secret.txt", isDirectory: false);

        Assert.Equal(0, m.RegexTimeoutCount);
    }

    // === ログの節目（10 の累乗件目）===

    [Theory]
    [InlineData(0, false, TestDisplayName = "zero")]
    [InlineData(1, false, TestDisplayName = "one (the detailed log covers it)")]
    [InlineData(9, false, TestDisplayName = "nine")]
    [InlineData(10, true, TestDisplayName = "ten")]
    [InlineData(11, false, TestDisplayName = "eleven")]
    [InlineData(20, false, TestDisplayName = "twenty")]
    [InlineData(99, false, TestDisplayName = "ninety-nine")]
    [InlineData(100, true, TestDisplayName = "one hundred")]
    [InlineData(101, false, TestDisplayName = "one hundred and one")]
    [InlineData(110, false, TestDisplayName = "one hundred and ten")]
    [InlineData(200, false, TestDisplayName = "two hundred")]
    [InlineData(1000, true, TestDisplayName = "one thousand")]
    [InlineData(1_000_000_000, true, TestDisplayName = "ten to the ninth")]
    [InlineData(int.MaxValue, false, TestDisplayName = "the largest count")]
    [InlineData(-10, false, TestDisplayName = "a negative count")]
    public void LogsAggregateOnPowersOfTen(int count, bool expected)
    {
        Assert.Equal(expected, GitignoreMatcher.IsPowerOfTen(count));
    }
}
