using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.SettingsTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// SettingsManager.MutateAndSave の「変更 → 保存」が、並行呼び出しの間でも 1 つのアトミックな単位であること。
/// 並行性は注入した保存（fake）に対して検証するので、ファイル I/O を使わない。
/// SettingsManager.Instance を使うのは、本番の配線が実ファイルへ書くことを確かめる 1 件だけ。
/// </summary>
[Collection("Sequential")]
public class SettingsManagerMutateAndSaveTests
{
    private const int Threads = 100;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lock")]
    private static extern ref Lock LockField(SettingsManager manager);

    /// <summary>保存の瞬間のタグを記録する fake。保存を少し引き延ばして（Yield）、他の変更が割り込める隙を作る。</summary>
    private sealed class TagRecordingSave
    {
        public ConcurrentQueue<string> TagsAtSave { get; } = new();

        public void Save(Settings settings)
        {
            Thread.Yield();
            TagsAtSave.Enqueue(settings.IgnoreUpdateTag);
        }
    }

    private static async Task<(List<string> Written, ConcurrentBag<Exception> Failures, TagRecordingSave Save)> RunAsync(
        CancellationToken cancellationToken)
    {
        var save = new TagRecordingSave();
        var manager = new SettingsManager(Loaded(), Loaded, save.Save);
        var barrier = new TaskCompletionSource();
        var failures = new ConcurrentBag<Exception>();
        var written = new ConcurrentBag<string>();

        var tasks = Enumerable.Range(0, Threads).Select(i => Task.Run(async () =>
        {
            await barrier.Task.WaitAsync(cancellationToken);
            try
            {
                var tag = $"v1.0.{i:D4}";
                manager.MutateAndSave(s => s.IgnoreUpdateTag = tag);
                written.Add(tag);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }, cancellationToken)).ToArray();

        barrier.SetResult();
        await Task.WhenAll(tasks).WaitAsync(cancellationToken);
        return ([.. written], failures, save);
    }

    /// <summary>
    /// 変更と保存が同じロックの中で走る（CreateSnapshot・Mutate・Save と直列化され、変更と保存の間に他の変更が割り込まない）。
    /// 同時に取る別のプロセス間ミューテックスが排他を肩代わりして、並行実行の結果には現れないため、ロックの保持を直接確かめる。
    /// </summary>
    [Fact]
    public void MutateAndSave_RunsTheMutatorAndTheSaveUnderTheSettingsLock()
    {
        var held = new List<bool>();
        SettingsManager? manager = null;
        manager = new SettingsManager(Loaded(), Loaded, _ => held.Add(LockField(manager!).IsHeldByCurrentThread));

        manager.MutateAndSave(_ => held.Add(LockField(manager).IsHeldByCurrentThread));

        Assert.Equal([true, true], held);
    }

    /// <summary>
    /// 本番の配線（SettingsManager.Instance の既定の読み込み・保存が実ファイルを指す）の唯一の確認。
    /// 保存先は TestEnvironmentIsolation が使い捨てフォルダーへ差し替えている。シングルトンの状態を共有するため
    /// [Collection("Sequential")] で排他実行し、finally で IgnoreUpdateTag を元の値へ戻す。
    /// </summary>
    [Fact]
    public void MutateAndSave_OnTheSingleton_WritesTheSettingsFile()
    {
        var manager = SettingsManager.Instance;
        var originalTag = manager.Current.IgnoreUpdateTag;
        try
        {
            manager.MutateAndSave(s => s.IgnoreUpdateTag = "v-singleton");

            var onDisk = Settings.LoadFromPath(
                Path.Combine(Settings.AppDataDirectory, "settings.json"),
                Path.Combine(TestEnvironmentIsolation.IsolatedDirectory, "no-legacy", "settings.json"));
            Assert.Equal("v-singleton", onDisk.Settings.IgnoreUpdateTag);
        }
        finally
        {
            try { manager.MutateAndSave(s => s.IgnoreUpdateTag = originalTag); }
            catch (Exception) { /* 元へ戻せなくても隔離フォルダーごと終了時に片付く */ }
        }
    }

    /// <summary>100 並列スレッドが MutateAndSave を呼んでも、全員が例外なく完走する。</summary>
    [Fact(Timeout = 30000)]
    public async Task ConcurrentMutateAndSave_AllCallsComplete()
    {
        var run = await RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal((0, Threads), (run.Failures.Count, run.Written.Count));
    }

    /// <summary>保存の瞬間のタグが、各呼び出しの書いた値と 1 対 1 で一致する（変更と保存の間に他の変更が割り込まない＝更新の取りこぼしがない）。</summary>
    [Fact(Timeout = 30000)]
    public async Task ConcurrentMutateAndSave_EachSaveSeesItsOwnMutation()
    {
        var run = await RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(run.Written.Order(), run.Save.TagsAtSave.Order());
    }
}
