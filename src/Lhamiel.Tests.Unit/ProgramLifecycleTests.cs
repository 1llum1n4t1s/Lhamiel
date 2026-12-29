using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// Velopack のインストール／アンインストールライフサイクル連携テスト。
/// マーカーのパス・設定の読み取り・適用・Mutex 名はすべて引数で注入し、実ユーザーの設定・登録には書き込まない。
/// </summary>
public sealed class ProgramLifecycleTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"Lhamiel-ProgramLifecycle-{Guid.NewGuid():N}");

    private readonly bool _previousAppliedInProcess = ShellContextMenu.AppliedInProcess;

    public ProgramLifecycleTests()
    {
        Directory.CreateDirectory(_directory);
        ShellContextMenu.AppliedInProcess = false;
    }

    public void Dispose()
    {
        ShellContextMenu.AppliedInProcess = _previousAppliedInProcess;
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private string MarkerPath => Path.Combine(_directory, "pending");

    private string ClaimedPath => MarkerPath + ".claimed";

    private static void WritePending(string path) => File.WriteAllText(path, "pending");

    private static InvalidOperationException NotExpected(string message) => new(message);

    [Fact]
    public void MarkShortcutIconRestorePending_CreatesMarker()
    {
        var marked = Program.MarkShortcutIconRestorePending(MarkerPath);

        Assert.True(marked);
        Assert.True(File.Exists(MarkerPath));
    }

    [Fact]
    public void RestoreIfPending_WithMarker_AppliesNormalizedVariantOnceAndClearsMarker()
    {
        string? appliedVariant = null;
        Assert.True(Program.MarkShortcutIconRestorePending(MarkerPath));

        var restored = Program.RestoreSelectedApplicationShortcutIconsIfPending(
            MarkerPath,
            variant =>
            {
                appliedVariant = variant;
                return true;
            },
            "crystal");

        Assert.True(restored);
        Assert.Equal(Settings.AppIconVariantCrystal, appliedVariant);
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void RestoreIfPending_AfterRestoreCleared_DoesNotRestoreAgain()
    {
        Assert.True(Program.MarkShortcutIconRestorePending(MarkerPath));
        Assert.True(Program.RestoreSelectedApplicationShortcutIconsIfPending(
            MarkerPath, _ => true, Settings.AppIconVariantClassic));

        var restoredAgain = Program.RestoreSelectedApplicationShortcutIconsIfPending(
            MarkerPath,
            _ => throw NotExpected("二重復元されました"),
            Settings.AppIconVariantClassic);

        Assert.False(restoredAgain);
    }

    [Fact]
    public void RestoreIfPending_RefreshFails_KeepsMarkerAndRetriesNextStartup()
    {
        Assert.True(Program.MarkShortcutIconRestorePending(MarkerPath));

        var restored = Program.RestoreSelectedApplicationShortcutIconsIfPending(
            MarkerPath, _ => false, Settings.AppIconVariantPrism);

        Assert.False(restored);
        Assert.True(File.Exists(MarkerPath));
        Assert.True(Program.RestoreSelectedApplicationShortcutIconsIfPending(
            MarkerPath, _ => true, Settings.AppIconVariantPrism));
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void CleanupBeforeUninstall_ClearsPendingRefreshFirstThenRemovesStartupContextMenuAndFileAssociations()
    {
        var calls = new List<string>();

        Program.CleanupBeforeUninstall(
            () => calls.Add("startup"),
            () =>
            {
                calls.Add("contextMenu");
                return true;
            },
            () =>
            {
                calls.Add("fileAssociations");
                return true;
            },
            () => calls.Add("pendingRefresh"));

        Assert.Equal(["pendingRefresh", "startup", "contextMenu", "fileAssociations"], calls);
    }

    private bool RefreshPending(
        Func<bool, bool, bool> setEnabled,
        bool settingsUnreadable = false,
        (bool Extract, bool Compress)? settings = null)
    {
        var current = settings ?? (true, true);
        return Program.RefreshPendingShellContextMenuRegistration(
            MarkerPath, settingsUnreadable, () => current, setEnabled);
    }

    [Fact]
    public void RefreshPending_WithoutAnyMarker_ReturnsFalseAndDoesNotApply()
    {
        var calls = 0;

        var collected = RefreshPending((_, _) => { calls++; return true; });

        Assert.False(collected);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void RefreshPending_WithMarker_AppliesCurrentSettingsAndClearsMarkers()
    {
        WritePending(MarkerPath);
        var applied = new List<(bool Extract, bool Compress)>();

        var collected = RefreshPending(
            (extract, compress) => { applied.Add((extract, compress)); return true; },
            settings: (true, false));

        Assert.True(collected);
        Assert.Equal([(true, false)], applied);
        Assert.False(File.Exists(MarkerPath));
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_SettingsUnreadable_KeepsMarkerUnclaimedAndDoesNotApply()
    {
        WritePending(MarkerPath);
        var calls = 0;

        var collected = RefreshPending((_, _) => { calls++; return true; }, settingsUnreadable: true);

        Assert.False(collected);
        Assert.Equal(0, calls);
        Assert.True(File.Exists(MarkerPath));
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_ApplyFails_KeepsClaimedMarkerForNextStartup()
    {
        WritePending(MarkerPath);

        var collected = RefreshPending((_, _) => false);

        Assert.False(collected);
        Assert.False(File.Exists(MarkerPath));
        Assert.True(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_ClaimedMarkerOnly_AppliesAndClearsClaimedMarker()
    {
        WritePending(ClaimedPath);
        var calls = 0;

        var collected = RefreshPending((_, _) => { calls++; return true; });

        Assert.True(collected);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_ClaimedMarkerOnlyAndSettingsUnreadable_TouchesNothing()
    {
        WritePending(ClaimedPath);

        var collected = RefreshPending(
            (_, _) => throw NotExpected("適用されました"), settingsUnreadable: true);

        Assert.False(collected);
        Assert.True(File.Exists(ClaimedPath));
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void RefreshPending_MarkerWrittenDuringApply_SurvivesForNextStartup()
    {
        WritePending(MarkerPath);

        var collected = RefreshPending((_, _) =>
        {
            WritePending(MarkerPath);
            return true;
        });

        Assert.True(collected);
        Assert.True(File.Exists(MarkerPath));
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_MarkerWrittenDuringFailedApply_KeepsBothMarkers()
    {
        WritePending(MarkerPath);

        var collected = RefreshPending((_, _) =>
        {
            WritePending(MarkerPath);
            return false;
        });

        Assert.False(collected);
        Assert.True(File.Exists(MarkerPath));
        Assert.True(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_BothMarkersExist_CollectsThemWithOneApply()
    {
        WritePending(MarkerPath);
        WritePending(ClaimedPath);
        var calls = 0;

        var collected = RefreshPending((_, _) => { calls++; return true; });

        Assert.True(collected);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(MarkerPath));
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshPending_ApplyThrows_PropagatesAndKeepsClaimedMarker()
    {
        WritePending(MarkerPath);

        Assert.Throws<InvalidOperationException>(() => RefreshPending((_, _) => throw NotExpected("失敗")));

        Assert.True(File.Exists(ClaimedPath));
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void RefreshPending_ApplyGateHeldByAnotherThread_YieldsAndKeepsClaimedMarker()
    {
        WritePending(MarkerPath);
        var collected = true;

        ShellContextMenu.RefreshPendingRegistration(
            () => (true, true),
            (_, _) =>
            {
                RunOnDedicatedThread(() => collected = RefreshPending((_, _) => true));
                return true;
            });

        Assert.False(collected);
        Assert.True(File.Exists(ClaimedPath));
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void RefreshPending_ClaimFails_DoesNotApplyAndKeepsMarker()
    {
        WritePending(MarkerPath);
        Directory.CreateDirectory(ClaimedPath);

        var collected = RefreshPending((_, _) => throw NotExpected("適用されました"));

        Assert.False(collected);
        Assert.True(File.Exists(MarkerPath));
    }

    [Fact]
    public void RefreshPending_AfterUserApplied_DoesNotOverwriteWithOldSettingsAndClearsMarker()
    {
        WritePending(MarkerPath);
        ShellContextMenu.AppliedInProcess = true;

        var collected = RefreshPending(
            (_, _) => throw NotExpected("古い設定で上書きされました"), settings: (false, false));

        Assert.True(collected);
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void RefreshPendingRegistration_WhileAnotherApplyIsRunning_YieldsWithoutWaiting()
    {
        var inner = ShellContextMenu.PendingRefreshResult.Applied;

        var outer = ShellContextMenu.RefreshPendingRegistration(
            () => (true, true),
            (_, _) =>
            {
                RunOnDedicatedThread(() => inner = ShellContextMenu.RefreshPendingRegistration(
                    () => (true, true), (_, _) => true));
                return true;
            });

        Assert.Equal(ShellContextMenu.PendingRefreshResult.Applied, outer);
        Assert.Equal(ShellContextMenu.PendingRefreshResult.Busy, inner);
    }

    /// <summary>Task.Run の待機は同じスレッドで実行され得て、ロックの再入になるため専用スレッドを使う。</summary>
    private static void RunOnDedicatedThread(Action action)
    {
        var thread = new Thread(() => action());
        thread.Start();
        thread.Join();
    }

    [Fact]
    public void DeleteShellContextMenuRefreshMarkers_RemovesPendingAndClaimedMarkers()
    {
        WritePending(MarkerPath);
        WritePending(ClaimedPath);

        Program.DeleteShellContextMenuRefreshMarkers(MarkerPath);

        Assert.False(File.Exists(MarkerPath));
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshRegistration_Fails_LeavesTheMarkerForRetry()
    {
        Program.RefreshShellContextMenuRegistration(MarkerPath, false, () => (true, true), (_, _) => false);

        Assert.True(File.Exists(MarkerPath));
    }

    [Fact]
    public void RefreshRegistration_Succeeds_RemovesTheMarkers()
    {
        WritePending(ClaimedPath);

        Program.RefreshShellContextMenuRegistration(MarkerPath, false, () => (true, true), (_, _) => true);

        Assert.False(File.Exists(MarkerPath));
        Assert.False(File.Exists(ClaimedPath));
    }

    [Fact]
    public void RefreshRegistration_MarkerAlreadyExistsWhileRegistering()
    {
        var existed = false;

        Program.RefreshShellContextMenuRegistration(MarkerPath, false, () => (true, false), (_, _) =>
        {
            existed = File.Exists(MarkerPath);
            return true;
        });

        Assert.True(existed);
    }

    [Fact]
    public void RunWithStartupErrorLog_DoesNotLogTheExceptionMessageAndRethrows()
    {
        var logged = new List<(string Message, LogLevel Level)>();

        Assert.Throws<InvalidOperationException>(() => Program.RunWithStartupErrorLog(
            () => throw NotExpected("secret-password"), (message, level) => logged.Add((message, level))));

        var entry = Assert.Single(logged);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains(nameof(InvalidOperationException), entry.Message);
        Assert.DoesNotContain("secret-password", entry.Message);
    }

    private static string NewMutexName() => $@"Local\Lhamiel_Test_{Guid.NewGuid():N}";

    [Fact]
    public void RunSilentUpdate_DuringDownload_DoesNotHoldMutex()
    {
        var name = NewMutexName();
        var created = false;

        Program.RunSilentUpdate(name, () =>
        {
            using var other = new Mutex(true, name, out created);
            return null;
        }, () => false);

        Assert.True(created);
    }

    [Fact]
    public void RunSilentUpdate_MutexTakenByOtherThreadBeforeApply_DoesNotApply()
    {
        var name = NewMutexName();
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var applied = 0;
        var owner = new Thread(() =>
        {
            using var m = new Mutex(true, name, out _);
            acquired.Set();
            release.Wait();
            m.ReleaseMutex();
        });
        try
        {
            Program.RunSilentUpdate(name, () =>
            {
                owner.Start();
                acquired.Wait();
                return () => applied++;
            }, () => false);
        }
        finally
        {
            release.Set();
            owner.Join();
        }

        Assert.Equal(0, applied);
    }

    [Fact]
    public void RunSilentUpdate_AnotherInstanceRunning_DoesNotApply()
    {
        var applied = 0;

        Program.RunSilentUpdate(NewMutexName(), () => () => applied++, () => true);

        Assert.Equal(0, applied);
    }

    [Fact]
    public void RunSilentUpdate_Normal_AppliesOnceWhileHoldingMutexAndReleasesAfter()
    {
        var name = NewMutexName();
        var applied = 0;
        var heldDuringApply = false;

        Program.RunSilentUpdate(name, () => () =>
        {
            applied++;
            heldDuringApply = Mutex.TryOpenExisting(name, out var m);
            m?.Dispose();
        }, () => false);

        Assert.Equal(1, applied);
        Assert.True(heldDuringApply);
        Assert.False(Mutex.TryOpenExisting(name, out var after));
        after?.Dispose();
    }

    [Fact]
    public void RunSilentUpdate_MutexAlreadyExists_DoesNotCheckOrDownload()
    {
        var name = NewMutexName();
        using var ui = new Mutex(true, name, out _);
        var checkCount = 0;

        Program.RunSilentUpdate(name, () =>
        {
            checkCount++;
            return null;
        }, () => false);

        Assert.Equal(0, checkCount);
        ui.ReleaseMutex();
    }
}
