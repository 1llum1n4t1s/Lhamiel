using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>worker 要求へ渡す入力パスの正規化。</summary>
public sealed class CompressionWorkerLauncherTests
{
    [Theory]
    [InlineData(@"C:\foo\", @"C:\foo")]
    [InlineData(@"C:\foo/", @"C:\foo")]
    [InlineData(@"C:\foo", @"C:\foo")]
    [InlineData(@"C:\", @"C:\")]
    public void NormalizeSourcePath_TrimsTheTrailingSeparatorButKeepsTheDriveRoot(string input, string expected) =>
        Assert.Equal(expected, CompressionWorkerLauncher.NormalizeSourcePath(input));

    [Fact]
    public void CompleteExtraction_KeepsAFailureEvenWhenTheGroupWasCancelled()
    {
        var result = CompressionWorkerLauncher.CompleteExtraction(
            [ArchiveWorkerOutcome.Cancelled, ArchiveWorkerOutcome.Failed], new CancellationToken(canceled: true));

        Assert.Equal((ArchiveWorkerOutcome.Failed, 1, 1), (result.Outcome, result.FailedCount, result.CancelledCount));
    }

    [Fact]
    public void CompleteExtraction_PropagatesTheGroupCancellationWhenNothingFailed() =>
        Assert.Throws<OperationCanceledException>(() => CompressionWorkerLauncher.CompleteExtraction(
            [ArchiveWorkerOutcome.Succeeded, ArchiveWorkerOutcome.Cancelled], new CancellationToken(canceled: true)));
}
