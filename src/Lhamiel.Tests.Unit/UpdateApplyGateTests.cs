using System.Diagnostics;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>更新の適用と、新しい圧縮・展開の開始の排他。</summary>
public sealed class UpdateApplyGateTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(5);
    private readonly string _name = $@"Local\LhamielTest_{Guid.NewGuid():N}";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task Start(Func<bool>? isUpdaterRunning = null, TimeSpan? maxWait = null, CancellationToken? token = null) =>
        UpdateApplyGate.WaitUntilOpenAsync(
            _name, isUpdaterRunning ?? (() => false), Poll, maxWait ?? TimeSpan.FromMinutes(1), token ?? Token);

    [Fact]
    public async Task 閉じている間は開始を待たせ開けば進む()
    {
        using var gate = new UpdateApplyGate(_name);
        gate.Close();
        var start = Start();
        await Task.Delay(50, Token);
        Assert.False(start.IsCompleted);

        gate.Open();
        await start.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(Start().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task 適用側が終了した後も更新プログラムの動作中は待たせる()
    {
        var running = true;
        var start = Start(() => Volatile.Read(ref running));
        await Task.Delay(50, Token);
        Assert.False(start.IsCompleted);

        Volatile.Write(ref running, false);
        await start.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    public async Task 終わらない更新では上限で進み取消では止まる()
    {
        await Start(() => true, TimeSpan.FromMilliseconds(20)).WaitAsync(TimeSpan.FromSeconds(10), Token);

        using var cts = new CancellationTokenSource(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Start(() => true, token: cts.Token));
    }

    [Fact]
    public void 更新プログラムは置き場所まで一致するものだけを動作中とみなす()
    {
        using var temp = TestDirectory.Create();
        var folder = temp.Path;
        var real = Directory.CreateDirectory(Path.Combine(folder, "real")).FullName;
        var link = Path.Combine(folder, "link");
        var updater = Path.Combine(real, "Update.exe");
        var throughLink = Path.Combine(link, "Update.exe");
        var other = Path.Combine(folder, "other", "Update.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), updater);
        DirectoryJunction.Create(link, real);
        try
        {
            Assert.True(File.Exists(throughLink));
            Assert.False(UpdateApplyGate.IsUpdaterRunning([updater]));

            using var process = Process.Start(new ProcessStartInfo(throughLink, "-n 60 127.0.0.1") { CreateNoWindow = true })!;
            try
            {
                Assert.True(UpdateApplyGate.IsUpdaterRunning([other, updater]));
                Assert.True(UpdateApplyGate.IsUpdaterRunning([throughLink]));
                Assert.True(UpdateApplyGate.IsUpdaterRunning([Path.Combine(folder, "another-user", "real", "Update.exe")]));
                Assert.False(UpdateApplyGate.IsUpdaterRunning([other]));
            }
            finally
            {
                process.Kill();
                process.WaitForExit();
            }
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    /// <summary>インストール先に書けない配置では、権限の違う相手が別の場所の Update.exe を使う。</summary>
    [Theory]
    [InlineData(@"C:\Apps\Lhamiel\Update.exe")]
    [InlineData(@"C:\Users\u\AppData\Local\Lhamiel\Update.exe")]
    public void 更新プログラムの候補はどちらの権限から見ても両方の場所を含む(string locatorPath) =>
        Assert.Equal(
            [@"C:\Apps\Lhamiel\Update.exe", @"C:\Users\u\AppData\Local\Lhamiel\Update.exe"],
            UpdateApplyGate.GetUpdaterPaths(locatorPath, @"C:\Apps\Lhamiel", "Lhamiel", @"C:\Users\u\AppData\Local").Order());

    [Fact]
    public void インストールされていないときの候補は実行ファイルの親だけになる() =>
        Assert.Equal([@"C:\Dev\Update.exe"], UpdateApplyGate.GetUpdaterPaths(null, @"C:\Dev", null, @"C:\Local"));

    /// <summary>空きを確かめてから閉じるまでの間に始まった処理は、閉じた後の確認で見つける。</summary>
    [Fact]
    public async Task 閉じる直前に始まった処理があれば開いて待ち直す()
    {
        using var gate = new UpdateApplyGate(_name);
        var closedAtCheck = new List<bool>();
        var notifications = new List<bool>();
        bool[] busy = [false, true, true, false, false];

        await UpdateChecker.WaitUntilIdleAsync(
            () =>
            {
                closedAtCheck.Add(!Start().IsCompleted);
                return busy[closedAtCheck.Count - 1];
            },
            gate, notifications.Add, TimeSpan.FromMilliseconds(1), Token);

        Assert.Equal([false, true, false, false, true], closedAtCheck);
        Assert.Equal([true, false], notifications);
        Assert.False(Start().IsCompleted);
    }

    [Fact]
    public async Task 待機を取りやめたら開いたままにする()
    {
        using var gate = new UpdateApplyGate(_name);
        using var cts = new CancellationTokenSource();
        var notifications = new List<bool>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateChecker.WaitUntilIdleAsync(
            () => true,
            gate,
            waiting =>
            {
                notifications.Add(waiting);
                cts.Cancel();
            },
            TimeSpan.FromMinutes(1), cts.Token));

        Assert.Equal([true, false], notifications);
        Assert.True(Start().IsCompletedSuccessfully);
    }
}
