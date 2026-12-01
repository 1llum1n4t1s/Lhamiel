using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="CrashHandler.FormatExceptionSummary"/> のテスト。
/// ダンプの添付テキストとログへ残す要約で、例外メッセージ（パスワードが含まれ得る）は出さず、
/// 型・HResult・スタックだけを残す契約を確かめる。スローしていない例外はスタックが空なので、期待値を全文で書ける。
/// </summary>
public sealed class CrashHandlerExceptionSummaryTests
{
    [Fact]
    public void APlainException_IsItsTypeAndHResultOnly() =>
        Assert.Equal(
            "System.Exception (HResult=0x80131500)\n",
            CrashHandler.FormatExceptionSummary(new Exception("secret-message")));

    [Fact]
    public void AThrownException_IncludesItsStackTrace()
    {
        var thrown = Record.Exception((Action)(() => throw new InvalidOperationException("secret-message")));
        Assert.NotNull(thrown);

        Assert.Equal(
            $"System.InvalidOperationException (HResult=0x80131509)\n{thrown.StackTrace}",
            CrashHandler.FormatExceptionSummary(thrown));
    }

    [Fact]
    public void AnExceptionWithAnInnerException_AppendsTheInnerOneWithoutMessages() =>
        Assert.Equal(
            "System.IO.IOException (HResult=0x80131620)\n\nInnerException: System.Exception (HResult=0x80131500)\n",
            CrashHandler.FormatExceptionSummary(new IOException("secret-outer", new Exception("secret-inner"))));

    [Fact]
    public void AnAggregateException_AppendsEachInnerExceptionOnce() =>
        Assert.Equal(
            "System.AggregateException (HResult=0x80131500)\n"
                + "\nInnerException: System.InvalidOperationException (HResult=0x80131509)\n"
                + "\nInnerException: System.IO.IOException (HResult=0x80131620)\n",
            CrashHandler.FormatExceptionSummary(new AggregateException(
                "secret-outer", new InvalidOperationException("secret-1"), new IOException("secret-2"))));

    [Fact]
    public void ANestedAggregateException_IsSummarisedRecursively() =>
        Assert.Equal(
            "System.AggregateException (HResult=0x80131500)\n"
                + "\nInnerException: System.AggregateException (HResult=0x80131500)\n"
                + "\nInnerException: System.InvalidOperationException (HResult=0x80131509)\n",
            CrashHandler.FormatExceptionSummary(new AggregateException(
                new AggregateException(new InvalidOperationException("secret")))));

    [Fact]
    public void AnAggregateExceptionWithoutInnerExceptions_IsItsTypeAndHResultOnly() =>
        Assert.Equal(
            "System.AggregateException (HResult=0x80131500)\n",
            CrashHandler.FormatExceptionSummary(new AggregateException("secret")));
}
