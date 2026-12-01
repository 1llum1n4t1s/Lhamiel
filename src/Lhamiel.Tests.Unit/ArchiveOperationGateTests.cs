using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveOperationGate"/> と <see cref="ExtractionDestinationGate"/> のテスト。
/// どちらもプロセス内の static 状態を持つため Sequential で排他実行する。
/// </summary>
[Collection("Sequential")]
public class ArchiveOperationGateTests
{
    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(5);

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), $"lhamiel_gate_{Guid.NewGuid():N}");

    /// <summary>
    /// 先に取得した保持中は 2 つ目が完了せず、解放すると完了することを確かめる。
    /// 競合は取得の同期部分で検出されるため、保持中の <c>IsCompleted</c> は即座に判定できる。
    /// </summary>
    private static async Task AssertSecondWaitsForFirstAsync(
        Func<Task<IDisposable>> enterFirst, Func<Task<IDisposable>> enterSecond)
    {
        var first = await enterFirst();
        try
        {
            var secondTask = enterSecond();
            var completedWhileFirstHeld = secondTask.IsCompleted;

            first.Dispose();
            using var second = await secondTask.WaitAsync(_waitLimit, TestContext.Current.CancellationToken);

            Assert.False(completedWhileFirstHeld);
        }
        finally
        {
            first.Dispose();
        }
    }

    [Fact]
    public async Task ArchiveOperationGate_SecondOperationWaitsForFirst()
    {
        await AssertSecondWaitsForFirstAsync(
            () => ArchiveOperationGate.EnterAsync(TestContext.Current.CancellationToken),
            () => ArchiveOperationGate.EnterAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractionDestinationGate_SamePathWaitsForFirst()
    {
        var destination = Path.Combine(NewRoot(), "same");

        await AssertSecondWaitsForFirstAsync(
            () => ExtractionDestinationGate.EnterAsync(destination, TestContext.Current.CancellationToken),
            () => ExtractionDestinationGate.EnterAsync(destination, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractionDestinationGate_SamePathInDifferentCaseWaitsForFirst()
    {
        var destination = Path.Combine(NewRoot(), "Case");

        await AssertSecondWaitsForFirstAsync(
            () => ExtractionDestinationGate.EnterAsync(destination.ToUpperInvariant(), TestContext.Current.CancellationToken),
            () => ExtractionDestinationGate.EnterAsync(destination.ToLowerInvariant(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractionDestinationGate_ChildOfHeldParentWaitsForFirst()
    {
        var parent = Path.Combine(NewRoot(), "parent");

        await AssertSecondWaitsForFirstAsync(
            () => ExtractionDestinationGate.EnterAsync(parent, TestContext.Current.CancellationToken),
            () => ExtractionDestinationGate.EnterAsync(Path.Combine(parent, "child"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractionDestinationGate_ParentOfHeldChildWaitsForFirst()
    {
        var parent = Path.Combine(NewRoot(), "parent");

        await AssertSecondWaitsForFirstAsync(
            () => ExtractionDestinationGate.EnterAsync(Path.Combine(parent, "child"), TestContext.Current.CancellationToken),
            () => ExtractionDestinationGate.EnterAsync(parent, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractionDestinationGate_DifferentPathsCanProceedConcurrently()
    {
        var testRoot = NewRoot();
        using var first = await ExtractionDestinationGate.EnterAsync(
            Path.Combine(testRoot, "first"),
            TestContext.Current.CancellationToken);

        var secondTask = ExtractionDestinationGate.EnterAsync(
            Path.Combine(testRoot, "second"),
            TestContext.Current.CancellationToken);
        using var second = await secondTask.WaitAsync(_waitLimit, TestContext.Current.CancellationToken);

        Assert.True(secondTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ExtractionDestinationGate_CancelledWhileWaiting_ThrowsAndLeavesPathUsable()
    {
        var destination = Path.Combine(NewRoot(), "cancel");
        var first = await ExtractionDestinationGate.EnterAsync(destination, TestContext.Current.CancellationToken);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var waiter = ExtractionDestinationGate.EnterAsync(destination, cts.Token);
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

            first.Dispose();
            var third = ExtractionDestinationGate.EnterAsync(destination, TestContext.Current.CancellationToken);
            using var thirdHandle = await third.WaitAsync(_waitLimit, TestContext.Current.CancellationToken);
            Assert.True(third.IsCompletedSuccessfully);
        }
        finally
        {
            first.Dispose();
        }
    }

    [Theory]
    [InlineData("", TestDisplayName = "empty")]
    [InlineData("   ", TestDisplayName = "blank")]
    public async Task ExtractionDestinationGate_EmptyPath_Throws(string destination)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ExtractionDestinationGate.EnterAsync(destination, TestContext.Current.CancellationToken));
    }
}
