using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// ロケール文言の書式項目の引数番号の取り出し（<see cref="LocalePlaceholders.IndexesOf"/>）。
/// <see cref="LocaleTests"/> のプレースホルダー検査が空振りしないことの根拠になる。
/// </summary>
public class LocalePlaceholdersTests
{
    [Theory]
    [InlineData("", new int[0])]
    [InlineData("プレースホルダーなし {name} { 0 }", new int[0])]
    [InlineData("{1} の次に {0} と {0}", new[] { 0, 1 })]
    [InlineData("{10}", new[] { 10 })]
    [InlineData("{0:N0} {1,5} {2,-5:N2}", new[] { 0, 1, 2 })]
    [InlineData("{{0}}", new int[0])]
    [InlineData("{{{0}}}", new[] { 0 })]
    public void Indexes(string value, int[] expected)
    {
        Assert.Equal(expected, LocalePlaceholders.IndexesOf(value));
    }
}
