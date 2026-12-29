using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Logger.RegisterRedactionToken"/> / <see cref="Logger.ApplyRedaction"/> / <see cref="Logger.CanRedactToken"/> /
/// <see cref="Logger.MaskForDisplay"/> のテスト。平文パスワードをログ・画面へ出さない契約を確かめる。
/// token 集合は static で全テストが共有するため、同一 Collection で直列実行し、各テストは自分の登録を using で必ず解除する。
/// </summary>
[Collection("LoggerRedaction")]
public sealed class LoggerRedactionTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("abcd", true)]
    [InlineData("パスワード", true)]
    public void CanRedactToken_ReportsTheMinimumLength(string? token, bool expected) =>
        Assert.Equal(expected, Logger.CanRedactToken(token));

    [Fact]
    public void MinCompressPasswordLength_PasswordIsAlwaysRedactable()
    {
        var password = new string('x', Lhamiel.View.PasswordDialog.MinCompressPasswordLength);

        Assert.True(Logger.CanRedactToken(password));
    }

    [Fact]
    public void ATokenOfFourCharacters_IsMasked()
    {
        using var scope = Logger.RegisterRedactionToken("abcd");

        Assert.Equal("X*** Y", Logger.ApplyRedaction("Xabcd Y"));
    }

    [Fact]
    public void ATokenOfThreeCharacters_IsNotRegistered()
    {
        using var scope = Logger.RegisterRedactionToken("abc");

        Assert.Equal("Xabc Y", Logger.ApplyRedaction("Xabc Y"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ANullOrEmptyToken_IsNotRegisteredAndItsScopeDisposesSafely(string? token)
    {
        var scope = Logger.RegisterRedactionToken(token);

        var exception = Record.Exception(scope.Dispose);

        Assert.Null(exception);
    }

    [Fact]
    public void ATokenOfJapaneseCharacters_IsMasked()
    {
        using var scope = Logger.RegisterRedactionToken("パスワード1234");

        Assert.Equal("pw=***;", Logger.ApplyRedaction("pw=パスワード1234;"));
    }

    [Fact]
    public void ATokenWithRegexCharacters_IsMatchedLiterally()
    {
        using var scope = Logger.RegisterRedactionToken("p@ss.w*rd");

        Assert.Equal("a *** b", Logger.ApplyRedaction("a p@ss.w*rd b"));
    }

    [Fact]
    public void ACaseDifferentToken_IsNotMasked()
    {
        using var scope = Logger.RegisterRedactionToken("abcd");

        Assert.Equal("ABCD", Logger.ApplyRedaction("ABCD"));
    }

    [Fact]
    public void AnEmptyMessage_IsReturnedAsIs()
    {
        using var scope = Logger.RegisterRedactionToken("abcd");

        Assert.Equal("", Logger.ApplyRedaction(""));
    }

    [Fact]
    public void ATokenAtTheStartAndTheEnd_IsMaskedEachTime()
    {
        using var scope = Logger.RegisterRedactionToken("abcd");

        Assert.Equal("*** and ***", Logger.ApplyRedaction("abcd and abcd"));
    }

    [Fact]
    public void ADisposedScope_StopsMasking()
    {
        var scope = Logger.RegisterRedactionToken("abcd");
        scope.Dispose();

        Assert.Equal("Xabcd Y", Logger.ApplyRedaction("Xabcd Y"));
    }

    [Fact]
    public void ATokenRegisteredTwice_IsMaskedUntilTheLastScopeIsDisposed()
    {
        var first = Logger.RegisterRedactionToken("dup-token");
        using var second = Logger.RegisterRedactionToken("dup-token");
        first.Dispose();

        Assert.Equal("X*** Y", Logger.ApplyRedaction("Xdup-token Y"));
    }

    [Fact]
    public void ATokenRegisteredTwice_IsUnmaskedAfterBothScopesAreDisposed()
    {
        var first = Logger.RegisterRedactionToken("dup-token");
        var second = Logger.RegisterRedactionToken("dup-token");
        first.Dispose();
        second.Dispose();

        Assert.Equal("Xdup-token Y", Logger.ApplyRedaction("Xdup-token Y"));
    }

    [Fact]
    public void ADisposedTwiceScope_ReleasesOnlyOneRegistration()
    {
        var first = Logger.RegisterRedactionToken("dup-token");
        using var second = Logger.RegisterRedactionToken("dup-token");
        first.Dispose();
        first.Dispose();

        Assert.Equal("X*** Y", Logger.ApplyRedaction("Xdup-token Y"));
    }

    [Fact]
    public void OverlappingTokensOfDifferentLength_AreFullyMasked()
    {
        using var short1 = Logger.RegisterRedactionToken("abcd");
        using var long1 = Logger.RegisterRedactionToken("abcdef");

        Assert.Equal("***", Logger.ApplyRedaction("abcdef"));
    }

    [Fact]
    public void OverlappingTokensOfTheSameLength_AreFullyMasked()
    {
        using var left = Logger.RegisterRedactionToken("abcd");
        using var right = Logger.RegisterRedactionToken("cdef");

        Assert.Equal("***", Logger.ApplyRedaction("abcdef"));
    }

    [Fact]
    public void ATokenOverlappingItself_IsFullyMasked()
    {
        using var scope = Logger.RegisterRedactionToken("aaaa");

        Assert.Equal("***", Logger.ApplyRedaction("aaaaa"));
    }

    [Fact]
    public void TokensThatDoNotOverlap_AreMaskedSeparately()
    {
        using var first = Logger.RegisterRedactionToken("alpha");
        using var second = Logger.RegisterRedactionToken("beta");

        Assert.Equal("X*** Y***", Logger.ApplyRedaction("Xalpha Ybeta"));
    }

    [Fact]
    public void AdjacentTokens_CollapseIntoOneMask()
    {
        using var first = Logger.RegisterRedactionToken("food");
        using var second = Logger.RegisterRedactionToken("bark");

        Assert.Equal("***", Logger.ApplyRedaction("foodbark"));
    }

    [Fact]
    public void MaskForDisplay_AnEmptyMessage_IsReturnedAsIs() =>
        Assert.Equal("", Logger.MaskForDisplay(""));

    [Fact]
    public void MaskForDisplay_ARegisteredSecret_BecomesStars()
    {
        using var scope = Logger.RegisterRedactionToken("s3cret-token");

        Assert.Equal("failed: *** here", Logger.MaskForDisplay("failed: s3cret-token here"));
    }

    [Fact]
    public void MaskForDisplay_TheCurrentUserNameAsAPathElement_BecomesUser()
    {
        var userName = Environment.GetEnvironmentVariable("USERNAME");
        Assert.SkipWhen(string.IsNullOrEmpty(userName), "USERNAME が未設定の環境では判定できない");

        Assert.Equal(
            @"C:\Users\<USER>\a.zip を開けません",
            Logger.MaskForDisplay($@"C:\Users\{userName}\a.zip を開けません"));
    }
}
