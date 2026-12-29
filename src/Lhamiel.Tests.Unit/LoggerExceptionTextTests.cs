using System.Text.RegularExpressions;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 例外付きログの本文（<see cref="Logger.BuildExceptionLogText"/>）、緊急ログ 1 行（<see cref="Logger.FormatEmergencyLogLine"/>）の
/// テスト。平文パスワードと利用者のパスを、メッセージにも
/// <c>exception.ToString()</c> にも出さない契約を確かめる。redaction token の static 集合を使うため、
/// <see cref="LoggerRedactionTests"/> と同じ Collection で直列実行する。
/// </summary>
[Collection("LoggerRedaction")]
public sealed class LoggerExceptionTextTests
{
    private static readonly Regex[] NoUserNames = [];
    private static readonly Regex[] Alice = Logger.BuildUserNameMaskPatterns(["alice"]);

    private static readonly string NewLine = Environment.NewLine;

    [Fact]
    public void BuildExceptionLogText_WithoutAnException_IsTheMessage() =>
        Assert.Equal("failed", Logger.BuildExceptionLogText("failed", null, NoUserNames));

    [Fact]
    public void BuildExceptionLogText_WithAnException_AppendsItsTextOnANewLine() =>
        Assert.Equal(
            $"failed{NewLine}System.InvalidOperationException: boom",
            Logger.BuildExceptionLogText("failed", new InvalidOperationException("boom"), NoUserNames));

    [Fact]
    public void BuildExceptionLogText_ASecretInTheMessage_IsMasked()
    {
        using var scope = Logger.RegisterRedactionToken("s3cret-token");

        Assert.Equal(
            "password=***",
            Logger.BuildExceptionLogText("password=s3cret-token", null, NoUserNames));
    }

    [Fact]
    public void BuildExceptionLogText_ASecretInTheExceptionMessage_IsMasked()
    {
        using var scope = Logger.RegisterRedactionToken("s3cret-token");

        Assert.Equal(
            $"failed{NewLine}System.IO.IOException: bad ***",
            Logger.BuildExceptionLogText("failed", new IOException("bad s3cret-token"), NoUserNames));
    }

    [Fact]
    public void BuildExceptionLogText_AUserNameInTheMessage_IsMasked() =>
        Assert.Equal(
            @"cannot open C:\Users\<USER>\a.zip",
            Logger.BuildExceptionLogText(@"cannot open C:\Users\alice\a.zip", null, Alice));

    [Fact]
    public void BuildExceptionLogText_AUserNameInTheExceptionText_IsMasked() =>
        Assert.Equal(
            $"failed{NewLine}System.IO.IOException: cannot open C:\\Users\\<USER>\\a.zip",
            Logger.BuildExceptionLogText(
                "failed", new IOException(@"cannot open C:\Users\alice\a.zip"), Alice));

    [Fact]
    public void BuildExceptionLogText_ASecretContainingTheUserName_IsRedactedBeforeTheUserNameIsMasked()
    {
        using var scope = Logger.RegisterRedactionToken("alice-secret");

        Assert.Equal(
            "password=***",
            Logger.BuildExceptionLogText("password=alice-secret", null, Alice));
    }

    private static readonly DateTime LoggedAt = new(2026, 12, 2, 10, 20, 30, 456);

    [Fact]
    public void FormatEmergencyLogLine_IsATimestampedErrorLineEndingWithANewLine() =>
        Assert.Equal(
            $"2026-12-02 10:20:30.456 [ERROR] failed{NewLine}System.Exception: boom{NewLine}",
            Logger.FormatEmergencyLogLine("failed", new Exception("boom"), LoggedAt, NoUserNames));

    [Fact]
    public void FormatEmergencyLogLine_ASecretAndAUserName_AreMasked()
    {
        using var scope = Logger.RegisterRedactionToken("s3cret-token");

        Assert.Equal(
            $"2026-12-02 10:20:30.456 [ERROR] *** is ***{NewLine}System.IO.IOException: C:\\Users\\<USER>\\a.zip is ***{NewLine}",
            Logger.FormatEmergencyLogLine(
                "s3cret-token is s3cret-token",
                new IOException(@"C:\Users\alice\a.zip is s3cret-token"),
                LoggedAt,
                Alice));
    }

    [Fact]
    public void FormatEmergencyLogLine_ANullException_Throws() =>
        Assert.Throws<ArgumentNullException>(() =>
            Logger.FormatEmergencyLogLine("failed", null!, LoggedAt, NoUserNames));
}
