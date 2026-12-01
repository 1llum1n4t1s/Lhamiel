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
    // ==============================
    // CanRedactToken: 4 文字未満は登録しない契約の下限
    // ==============================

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
        // PasswordDialog (CompressNew) が受理する最小長のパスワードが必ず redaction の対象になる
        // (UI の最小長と Logger の 4 文字下限の連動契約)。どちらかの定数を変えて崩れると
        // 「マスクされない圧縮パスワード」が生まれる。
        var password = new string('x', Lhamiel.View.PasswordDialog.MinCompressPasswordLength);

        Assert.True(Logger.CanRedactToken(password));
    }

    // ==============================
    // RegisterRedactionToken + ApplyRedaction: 登録と解除
    // ==============================

    [Fact]
    public void NoRegisteredToken_LeavesTheMessageUnchanged() =>
        Assert.Equal("Xdup-token Y", Logger.ApplyRedaction("Xdup-token Y"));

    [Fact]
    public void ATokenOfFourCharacters_IsMasked()
    {
        using var scope = Logger.RegisterRedactionToken("abcd");

        Assert.Equal("X*** Y", Logger.ApplyRedaction("Xabcd Y"));
    }

    [Fact]
    public void ATokenOfThreeCharacters_IsNotRegistered()
    {
        // 短い token を masking すると、その文字を含む通常ログ全体が *** に潰れて障害診断が壊れるため no-op。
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
        // 同一 token を複数 scope が登録した場合、全ての scope が dispose されるまで mask が効く。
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

    // ==============================
    // ApplyRedaction: 複数 token の重なり（取りこぼし防止）
    // ==============================

    [Fact]
    public void OverlappingTokensOfDifferentLength_AreFullyMasked()
    {
        // `abcd` を先に置換すると "***ef" になる問題が、長さに依らず解消されている。
        using var short1 = Logger.RegisterRedactionToken("abcd");
        using var long1 = Logger.RegisterRedactionToken("abcdef");

        Assert.Equal("***", Logger.ApplyRedaction("abcdef"));
    }

    [Fact]
    public void OverlappingTokensOfTheSameLength_AreFullyMasked()
    {
        // `abcd` + `cdef`（message=`abcdef`）。順次 Replace では "***ef" や "ab***" になりうる。
        using var left = Logger.RegisterRedactionToken("abcd");
        using var right = Logger.RegisterRedactionToken("cdef");

        Assert.Equal("***", Logger.ApplyRedaction("abcdef"));
    }

    [Fact]
    public void ATokenOverlappingItself_IsFullyMasked()
    {
        // 自己 overlap する繰り返し token (`aaaa` in `aaaaa`) の最後の `a` が残らない。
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

    // ==============================
    // MaskForDisplay: 利用者向け表示（秘密値 → ***、ユーザー名 → <USER>）
    // ==============================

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
