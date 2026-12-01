using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Logger.MaskUserNameElements"/>（利用者向け表示用: パス要素として完全一致した名前だけを伏せる）のテスト。
/// 候補名を引数で渡すため、環境（USERNAME・プロファイル名）に依存しない。
/// </summary>
public sealed class LoggerDisplayMaskTests
{
    private static string Mask(string input, params string[] names) =>
        Logger.MaskUserNameElements(input, names);

    [Theory]
    [InlineData(@"C:\Users\alice\a.zip", @"C:\Users\<USER>\a.zip")]
    [InlineData(@"'C:\Users\alice' を開けません", @"'C:\Users\<USER>' を開けません")]
    [InlineData("\"C:\\Users\\alice\"", "\"C:\\Users\\<USER>\"")]
    [InlineData(@"「C:\Users\alice」", @"「C:\Users\<USER>」")]
    [InlineData(@"C:\Users\alice を開けません", @"C:\Users\<USER> を開けません")]
    [InlineData(@"C:\Users\alice, D:\x", @"C:\Users\<USER>, D:\x")]
    [InlineData(@"C:\Users\alice", @"C:\Users\<USER>")]
    [InlineData("C:/Users/alice/x", "C:/Users/<USER>/x")]
    public void AFullPathElement_IsMasked(string input, string expected) =>
        Assert.Equal(expected, Mask(input, "alice"));

    [Fact]
    public void ACaseDifferentPathElement_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\x", Mask(@"C:\Users\ALICE\x", "alice"));

    [Fact]
    public void ANameOfThreeCharacters_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\a.zip", Mask(@"C:\Users\bob\a.zip", "bob"));

    [Fact]
    public void EachOfTwoNames_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\<USER>", Mask(@"C:\Users\alice\bob", "alice", "bob"));

    [Fact]
    public void ANameWithARegexDot_IsMatchedLiterally() =>
        Assert.Equal(@"C:\Users\<USER>\a", Mask(@"C:\Users\a.b\a", "a.b"));

    [Fact]
    public void ADifferentCharacterWhereTheNameHasARegexDot_IsUnchanged() =>
        Assert.Equal(@"C:\Users\axb\a", Mask(@"C:\Users\axb\a", "a.b"));

    [Theory]
    [InlineData(@"C:\Users\alice2\a.zip")]
    [InlineData(@"C:\Users\alice.txt")]
    [InlineData(@"C:\Users\malice\a.zip")]
    [InlineData(@"alice を開けません")]
    public void ANameThatIsNotAWholePathElement_IsUnchanged(string input) =>
        Assert.Equal(input, Mask(input, "alice"));

    [Fact]
    public void AnEmptyInput_IsReturnedAsIs() =>
        Assert.Equal("", Mask("", "alice"));

    [Fact]
    public void NoNames_LeavesTheInputUnchanged() =>
        Assert.Equal(@"C:\Users\alice\a.zip", Mask(@"C:\Users\alice\a.zip"));

    [Fact]
    public void AnEmptyName_IsIgnored() =>
        Assert.Equal(@"C:\Users\<USER>\x", Mask(@"C:\Users\alice\x", "", "alice"));

    [Fact]
    public void AUserNamedUser_KeepsTheUsersFolder() =>
        Assert.Equal(@"C:\Users\", Mask(@"C:\Users\", "User"));
}
