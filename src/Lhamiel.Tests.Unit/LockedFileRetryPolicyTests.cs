using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// LockedFileRetryPolicy のテスト。
/// 「どの例外を一時的なロックとみなすか」は IsTransientLockError の表で、
/// 「何回・どんな待機で再試行するか」は Execute / ExecuteAsync のループで確かめる。
/// 待機は initialDelayMs を 1 にして短くし、本番の既定値（50 ms・6 回）は変えない。
/// </summary>
public class LockedFileRetryPolicyTests
{
    private static IOException Locked(string message = "locked") =>
        new(message) { HResult = WindowsHResults.ErrorSharingViolation };

    // === IsTransientLockError ===

    [Fact]
    public void IsTransientLockError_ASharingViolation()
    {
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(
            new IOException("locked") { HResult = WindowsHResults.ErrorSharingViolation }));
    }

    [Fact]
    public void IsTransientLockError_ALockViolation()
    {
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(
            new IOException("lock violation") { HResult = WindowsHResults.ErrorLockViolation }));
    }

    [Fact]
    public void IsTransientLockError_ASharingViolationOnANonIOException()
    {
        // HResult の判定は例外の型の判定より先に行う。
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(
            new InvalidOperationException("locked") { HResult = WindowsHResults.ErrorSharingViolation }));
    }

    [Fact]
    public void IsTransientLockError_AnIOExceptionWithoutASpecificHResult()
    {
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(new IOException("generic IO error")));
    }

    [Fact]
    public void IsTransientLockError_AnUnauthorizedAccessException()
    {
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(new UnauthorizedAccessException("access denied")));
    }

    [Fact]
    public void IsTransientLockError_ANonIOException()
    {
        Assert.False(LockedFileRetryPolicy.IsTransientLockError(new InvalidOperationException("not transient")));
    }

    [Theory]
    [InlineData(WindowsHResults.ErrorDiskFull, TestDisplayName = "disk full")]
    [InlineData(WindowsHResults.ErrorHandleDiskFull, TestDisplayName = "handle disk full")]
    [InlineData(WindowsHResults.ErrorFilenameExcedRange, TestDisplayName = "file name too long")]
    [InlineData(WindowsHResults.ErrorFileNotFound, TestDisplayName = "file not found")]
    [InlineData(WindowsHResults.ErrorPathNotFound, TestDisplayName = "path not found")]
    [InlineData(WindowsHResults.ErrorFileExists, TestDisplayName = "file exists")]
    [InlineData(WindowsHResults.ErrorAlreadyExists, TestDisplayName = "already exists")]
    [InlineData(WindowsHResults.ErrorCrc, TestDisplayName = "crc")]
    [InlineData(WindowsHResults.ErrorInvalidData, TestDisplayName = "invalid data")]
    [InlineData(WindowsHResults.ErrorBadFormat, TestDisplayName = "bad format")]
    [InlineData(WindowsHResults.ErrorFileCorrupt, TestDisplayName = "file corrupt")]
    [InlineData(WindowsHResults.ErrorDevNotExist, TestDisplayName = "device not exist")]
    [InlineData(WindowsHResults.ErrorNotReady, TestDisplayName = "not ready")]
    [InlineData(WindowsHResults.ErrorBadNetpath, TestDisplayName = "bad network path")]
    [InlineData(WindowsHResults.ErrorNetworkBusy, TestDisplayName = "network busy")]
    public void IsTransientLockError_APermanentIOException(int hResult)
    {
        Assert.False(LockedFileRetryPolicy.IsTransientLockError(new IOException("permanent") { HResult = hResult }));
    }

    [Fact]
    public void IsTransientLockError_ADiskCorruptIOException_TodayIsRetried()
    {
        // 現状の挙動の固定。ErrorDiskCorrupt は WindowsHResults.IsCorrupted に含まれるが、永続エラーの一覧にはない。
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(
            new IOException("disk corrupt") { HResult = WindowsHResults.ErrorDiskCorrupt }));
    }

    [Fact(Skip = "bug: ErrorDiskCorrupt is a corruption error that retrying cannot fix, so it should not be treated as a transient lock")]
    public void IsTransientLockError_ADiskCorruptIOException_ShouldNotBeRetried()
    {
        Assert.False(LockedFileRetryPolicy.IsTransientLockError(
            new IOException("disk corrupt") { HResult = WindowsHResults.ErrorDiskCorrupt }));
    }

    [Theory]
    [InlineData(SevenZipCode.IsNotArc, TestDisplayName = "not an archive")]
    [InlineData(SevenZipCode.WrongPassword, TestDisplayName = "wrong password")]
    public void IsTransientLockError_ASevenZipExceptionThatIsNotALock(SevenZipCode code)
    {
        Assert.False(LockedFileRetryPolicy.IsTransientLockError(new SevenZipException(code)));
    }

    [Theory]
    [InlineData(SevenZipCode.IsNotArc, TestDisplayName = "not an archive")]
    [InlineData(SevenZipCode.WrongPassword, TestDisplayName = "wrong password")]
    public void IsTransientLockError_ASevenZipExceptionWrappingASharingViolation(SevenZipCode code)
    {
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(new SevenZipException(code, Locked())));
    }

    [Fact]
    public void IsTransientLockError_ASevenZipExceptionWithASharingViolationHResult()
    {
        Assert.True(LockedFileRetryPolicy.IsTransientLockError(
            new SevenZipException(SevenZipCode.IsNotArc) { HResult = WindowsHResults.ErrorSharingViolation }));
    }

    [Fact]
    public void IsTransientLockError_APermanentUnauthorizedAccessException()
    {
        Assert.False(LockedFileRetryPolicy.IsTransientLockError(
            new UnauthorizedAccessException("disk full") { HResult = WindowsHResults.ErrorDiskFull }));
    }

    // === Execute ===

    [Fact]
    public void Execute_ALockThatClearsOnTheSecondAttempt()
    {
        var callCount = 0;

        LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            if (callCount == 1)
                throw Locked();
        }, "test", maxAttempts: 3, initialDelayMs: 1);

        Assert.Equal(2, callCount);
    }

    [Fact]
    public void Execute_AnActionThatSucceedsAtOnce()
    {
        var callCount = 0;

        LockedFileRetryPolicy.Execute(() => callCount++, "test", maxAttempts: 3, initialDelayMs: 1);

        Assert.Equal(1, callCount);
    }

    [Fact]
    public void Execute_ALockThatNeverClears()
    {
        var callCount = 0;

        var ex = Assert.Throws<IOException>(() => LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            throw Locked("always locked");
        }, "test", maxAttempts: 3, initialDelayMs: 1));

        Assert.Equal((3, "always locked"), (callCount, ex.Message));
    }

    [Fact]
    public void Execute_ASingleAllowedAttempt()
    {
        var callCount = 0;

        Assert.Throws<IOException>(() => LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            throw Locked();
        }, "test", maxAttempts: 1, initialDelayMs: 1));

        Assert.Equal(1, callCount);
    }

    [Fact]
    public void Execute_ANonTransientException()
    {
        var callCount = 0;

        Assert.Throws<InvalidOperationException>(() => LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            throw new InvalidOperationException("not transient");
        }, "test", maxAttempts: 3, initialDelayMs: 1));

        Assert.Equal(1, callCount);
    }

    [Fact]
    public void Execute_APermanentIOException()
    {
        var callCount = 0;

        Assert.Throws<IOException>(() => LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            throw new IOException("disk full") { HResult = WindowsHResults.ErrorDiskFull };
        }, "test", maxAttempts: 3, initialDelayMs: 1));

        Assert.Equal(1, callCount);
    }

    [Fact]
    public void Execute_ACancelledTokenBeforeTheFirstAttempt()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var callCount = 0;

        Assert.Throws<OperationCanceledException>(() => LockedFileRetryPolicy.Execute(
            () => callCount++, "test", cancellationToken: cts.Token));

        Assert.Equal(0, callCount);
    }

    [Fact]
    public void Execute_ACancellationDuringTheWait()
    {
        // 待機は 10 秒だが、キャンセル済みなら待たずに OperationCanceledException になる。
        using var cts = new CancellationTokenSource();
        var callCount = 0;

        Assert.Throws<OperationCanceledException>(() => LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            cts.Cancel();
            throw Locked();
        }, "test", maxAttempts: 3, initialDelayMs: 10_000, cancellationToken: cts.Token));

        Assert.Equal(1, callCount);
    }

    [Fact]
    public void ExecuteT_ALockThatClearsOnTheSecondAttempt()
    {
        var callCount = 0;

        var result = LockedFileRetryPolicy.Execute(() =>
        {
            callCount++;
            if (callCount == 1)
                throw Locked();
            return "success";
        }, "test", maxAttempts: 3, initialDelayMs: 1);

        Assert.Equal("success", result);
    }

    // === ExecuteAsync ===

    [Fact]
    public async Task ExecuteAsync_ALockThatClearsOnTheSecondAttempt()
    {
        var callCount = 0;

        await LockedFileRetryPolicy.ExecuteAsync(() =>
        {
            callCount++;
            return callCount == 1 ? Task.FromException(Locked()) : Task.CompletedTask;
        }, "test", maxAttempts: 3, initialDelayMs: 1);

        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task ExecuteAsync_ALockThatNeverClears()
    {
        var callCount = 0;

        var ex = await Assert.ThrowsAsync<IOException>(() => LockedFileRetryPolicy.ExecuteAsync(() =>
        {
            callCount++;
            return Task.FromException(Locked("always locked"));
        }, "test", maxAttempts: 3, initialDelayMs: 1));

        Assert.Equal((3, "always locked"), (callCount, ex.Message));
    }

    [Fact]
    public async Task ExecuteAsync_ANonTransientException()
    {
        var callCount = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => LockedFileRetryPolicy.ExecuteAsync(() =>
        {
            callCount++;
            return Task.FromException(new InvalidOperationException("not transient"));
        }, "test", maxAttempts: 3, initialDelayMs: 1));

        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task ExecuteAsync_ACancelledTokenBeforeTheFirstAttempt()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var callCount = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(() => LockedFileRetryPolicy.ExecuteAsync(
            () =>
            {
                callCount++;
                return Task.CompletedTask;
            }, "test", cancellationToken: cts.Token));

        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task ExecuteAsync_ACancellationDuringTheWait()
    {
        // 待機は 10 秒だが、キャンセル済みなら待たずに TaskCanceledException（OperationCanceledException の派生）になる。
        using var cts = new CancellationTokenSource();
        var callCount = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LockedFileRetryPolicy.ExecuteAsync(() =>
        {
            callCount++;
            cts.Cancel();
            return Task.FromException(Locked());
        }, "test", maxAttempts: 3, initialDelayMs: 10_000, cancellationToken: cts.Token));

        Assert.Equal(1, callCount);
    }
}
