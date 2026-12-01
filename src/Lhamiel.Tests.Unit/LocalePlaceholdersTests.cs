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
    [InlineData("プレースホルダーなし", new int[0])]
    [InlineData("{0}", new[] { 0 })]
    [InlineData("{0} を {1} へ", new[] { 0, 1 })]
    [InlineData("{1} の次に {0}", new[] { 0, 1 })]
    [InlineData("{0} と {0}", new[] { 0 })]
    [InlineData("{2}", new[] { 2 })]
    [InlineData("{10}", new[] { 10 })]
    [InlineData("{0:N0}", new[] { 0 })]
    [InlineData("{0,5}", new[] { 0 })]
    [InlineData("{0,-5:N2}", new[] { 0 })]
    [InlineData("{{0}}", new int[0])]
    [InlineData("{{{0}}}", new[] { 0 })]
    [InlineData("{name}", new int[0])]
    [InlineData("{ 0 }", new int[0])]
    public void Indexes(string value, int[] expected)
    {
        Assert.Equal(expected, LocalePlaceholders.IndexesOf(value));
    }
}
