using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// ログ用のユーザー名マスク（<see cref="Logger.BuildUserNameMaskPatterns(IEnumerable{string?})"/> と
/// <see cref="Logger.MaskUserPath(string, System.Text.RegularExpressions.Regex[])"/>）のテスト。
/// 4文字以上は名前の出現をすべて、3文字以下はパス要素の完全一致だけを <c>&lt;USER&gt;</c> にする。環境変数には依存しない。
/// </summary>
public sealed class LoggerUserNameMaskTests
{
    private static string Mask(string input, params string?[] names) =>
        Logger.MaskUserPath(input, Logger.BuildUserNameMaskPatterns(names));

    [Fact]
    public void ANameInAPath_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\a.zip", Mask(@"C:\Users\alice\a.zip", "alice"));

    [Fact]
    public void ACaseDifferentName_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\a.zip", Mask(@"C:\Users\ALICE\a.zip", "alice"));

    [Fact]
    public void EveryOccurrence_IsMasked() =>
        Assert.Equal("<USER> and <USER>", Mask("alice and Alice", "alice"));

    [Fact]
    public void ANameInsideAWord_IsMasked() =>
        Assert.Equal("m<USER>", Mask("malice", "alice"));

    [Fact]
    public void ANonAsciiName_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\a.zip", Mask(@"C:\Users\田中太郎\a.zip", "田中太郎"));

    [Fact]
    public void ANameOfExactlyFourCharacters_IsMasked() =>
        Assert.Equal(@"C:\Users\<USER>\x", Mask(@"C:\Users\Dave\x", "Dave"));

    [Fact]
    public void ANameOfThreeCharacters_IsMaskedOnlyAsAPathElement() =>
        Assert.Equal(
            @"C:\Users\<USER>\x Bob Bobby C:\Bobby\x",
            Mask(@"C:\Users\Bob\x Bob Bobby C:\Bobby\x", "Bob"));

    [Fact]
    public void AOneCharacterNameEqualToTheDriveLetter_DoesNotMaskTheDrive() =>
        Assert.Equal(@"\\?\C:\Users\<USER>\x", Mask(@"\\?\C:\Users\c\x", "c"));

    [Fact]
    public void ANameWithARegexDot_IsMatchedLiterally() =>
        Assert.Equal("<USER>-x", Mask("a.bc-x", "a.bc"));

    [Fact]
    public void ADifferentCharacterWhereTheNameHasARegexDot_IsUnchanged() =>
        Assert.Equal("axbc-x", Mask("axbc-x", "a.bc"));

    [Fact]
    public void EachOfTwoNames_IsMasked() =>
        Assert.Equal("<USER> <USER>", Mask("alice carol", "alice", "carol"));

    [Fact]
    public void TheSameNameInTwoCases_MakesOnePattern() =>
        Assert.Single(Logger.BuildUserNameMaskPatterns(["alice", "ALICE"]));

    [Fact]
    public void NullAndEmptyCandidates_MakeNoPattern() =>
        Assert.Empty(Logger.BuildUserNameMaskPatterns([null, ""]));

    [Fact]
    public void AnEmptyInput_IsReturnedAsIs() =>
        Assert.Equal("", Mask("", "alice"));

    [Fact]
    public void NoPatterns_LeavesTheInputUnchanged() =>
        Assert.Equal("alice", Mask("alice"));
}
