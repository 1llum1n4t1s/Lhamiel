using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="TempCleanup.RegisterTrackedDirectory"/> / <see cref="TempCleanup.UnregisterTrackedDirectory"/> /
/// <see cref="TempCleanup.CleanupTrackedDirectories"/>（manifest で追跡した一時ディレクトリの掃除）のテスト。
/// manifest のパスと「現在時刻」は引数で渡せるため、使い捨てフォルダーの中だけで完結し、%TEMP% 直下は走査しない。
/// 稼働中の worker が持つ lease は <see cref="TempCleanup.OpenDirectoryLease"/> で再現する。
/// </summary>
public sealed class TrackedTempCleanupTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDirectory _temp = TestDirectory.Create("TrackedTempCleanup");

    public void Dispose() => _temp.Dispose();

    private string Manifest => Path.Combine(_temp.Path, "tracked.txt");

    private string[] ManifestLines() => File.ReadAllLines(Manifest);

    private static string GeneratedName() => $"Lhamiel_Temp_{Guid.NewGuid():N}";

    /// <summary>自動生成名のディレクトリを作り、最終更新を <paramref name="age"/> 前にする。</summary>
    private string CreateGenerated(TimeSpan age)
    {
        var path = Path.Combine(_temp.Path, GeneratedName());
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "payload.txt"), "temporary");
        Directory.SetLastWriteTimeUtc(path, Now - age);
        return path;
    }

    private void WriteManifest(params string[] entries) => File.WriteAllLines(Manifest, entries);

    [Fact]
    public void Register_ANewDirectory_ReturnsTrueAndIsWrittenToTheManifest()
    {
        var directory = CreateGenerated(TimeSpan.Zero);

        Assert.True(TempCleanup.RegisterTrackedDirectory(directory, Manifest));
        Assert.Equal([directory], ManifestLines());
    }

    [Fact]
    public void Register_TheSameDirectoryTwice_IsWrittenOnce()
    {
        var directory = CreateGenerated(TimeSpan.Zero);
        TempCleanup.RegisterTrackedDirectory(directory, Manifest);

        TempCleanup.RegisterTrackedDirectory(directory, Manifest);

        Assert.Equal([directory], ManifestLines());
    }

    [Fact]
    public void Register_ARelativePath_IsStoredFullyQualified()
    {
        var relative = Path.Combine($"relative-{Guid.NewGuid():N}", GeneratedName());

        TempCleanup.RegisterTrackedDirectory(relative, Manifest);

        Assert.Equal([Path.GetFullPath(relative)], ManifestLines());
    }

    [Fact]
    public void Register_AnotherDirectory_KeepsTheExistingEntriesInOrder()
    {
        var first = Path.Combine(_temp.Path, "Lhamiel_Temp_b");
        var second = Path.Combine(_temp.Path, "Lhamiel_Temp_A");
        TempCleanup.RegisterTrackedDirectory(first, Manifest);

        TempCleanup.RegisterTrackedDirectory(second, Manifest);

        Assert.Equal([second, first], ManifestLines());
    }

    [Fact]
    public void Register_AnInvalidPath_ReturnsFalseAndWritesNoManifest()
    {
        Assert.False(TempCleanup.RegisterTrackedDirectory("bad\0path", Manifest));
        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public async Task Register_WhileTheManifestIsBrieflyLocked_Succeeds()
    {
        var first = CreateGenerated(TimeSpan.Zero);
        var second = CreateGenerated(TimeSpan.Zero);
        TempCleanup.RegisterTrackedDirectory(first, Manifest);
        var handle = new FileStream(Manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Delay(200, TestContext.Current.CancellationToken)
            .ContinueWith(_ => handle.Dispose(), TaskScheduler.Default);

        var registered = TempCleanup.RegisterTrackedDirectory(second, Manifest);
        await release;

        Assert.True(registered);
        Assert.Equal(new[] { first, second }.Order(StringComparer.OrdinalIgnoreCase), ManifestLines());
    }

    [Fact]
    public void Unregister_ARegisteredDirectory_IsRemovedAndTheOthersStay()
    {
        var kept = Path.Combine(_temp.Path, "Lhamiel_Temp_kept");
        var removed = Path.Combine(_temp.Path, "Lhamiel_Temp_removed");
        WriteManifest(kept, removed);

        TempCleanup.UnregisterTrackedDirectory(removed, Manifest);

        Assert.Equal([kept], ManifestLines());
    }

    [Fact]
    public void Unregister_TheLastEntry_DeletesTheManifest()
    {
        var only = Path.Combine(_temp.Path, "Lhamiel_Temp_only");
        WriteManifest(only);

        TempCleanup.UnregisterTrackedDirectory(only, Manifest);

        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public void Unregister_AnUnknownDirectory_LeavesTheManifestAsItIs()
    {
        var known = Path.Combine(_temp.Path, "Lhamiel_Temp_known");
        WriteManifest(known);

        TempCleanup.UnregisterTrackedDirectory(Path.Combine(_temp.Path, "Lhamiel_Temp_other"), Manifest);

        Assert.Equal([known], ManifestLines());
    }

    [Fact]
    public void Unregister_WithoutAManifest_CreatesNone()
    {
        TempCleanup.UnregisterTrackedDirectory(Path.Combine(_temp.Path, "Lhamiel_Temp_x"), Manifest);

        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public void Unregister_AnInvalidPath_DoesNotThrow()
    {
        var exception = Record.Exception(() => TempCleanup.UnregisterTrackedDirectory("bad\0path", Manifest));

        Assert.Null(exception);
    }

    [Fact]
    public void Cleanup_AnOldRegisteredDirectory_IsDeletedAndCounted()
    {
        var tracked = CreateGenerated(TimeSpan.FromHours(1));
        var untracked = CreateGenerated(TimeSpan.FromHours(1));
        WriteManifest(tracked);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(tracked));
        Assert.True(Directory.Exists(untracked));
        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public void Cleanup_ADirectoryAtTheMinimumAge_IsDeleted()
    {
        var tracked = CreateGenerated(TimeSpan.FromMinutes(30));
        WriteManifest(tracked);

        TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.False(Directory.Exists(tracked));
    }

    [Fact]
    public void Cleanup_ADirectoryJustUnderTheMinimumAge_IsKept()
    {
        var tracked = CreateGenerated(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        WriteManifest(tracked);

        TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.True(Directory.Exists(tracked));
    }

    [Fact]
    public void Cleanup_AFreshDirectory_IsKeptAndStaysInTheManifestForRetry()
    {
        var tracked = CreateGenerated(TimeSpan.Zero);
        WriteManifest(tracked);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.Equal([tracked], ManifestLines());
    }

    [Fact]
    public void Cleanup_ANameThatIsNotGenerated_IsLeftAloneAndForgotten()
    {
        var userData = Path.Combine(_temp.Path, "UserData");
        Directory.CreateDirectory(userData);
        Directory.SetLastWriteTimeUtc(userData, Now - TimeSpan.FromDays(7));
        WriteManifest(userData);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.True(Directory.Exists(userData));
        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public void Cleanup_ARelativeEntry_IsNeverTouchedAndForgotten()
    {
        var relative = Path.Combine($"relative-{Guid.NewGuid():N}", GeneratedName());
        Directory.CreateDirectory(relative);
        try
        {
            Directory.SetLastWriteTimeUtc(relative, Now - TimeSpan.FromDays(7));
            WriteManifest(relative);

            var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

            Assert.Equal(0, deleted);
            Assert.True(Directory.Exists(relative));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(relative)!, recursive: true);
        }
    }

    [Fact]
    public void Cleanup_AMissingDirectory_IsForgotten()
    {
        WriteManifest(Path.Combine(_temp.Path, GeneratedName()));

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public void Cleanup_AnEntryOnADetachedDrive_StaysInTheManifest()
    {
        var drives = Directory.GetLogicalDrives();
        var letter = "ZYXWVUTSRQPONMLKJIHGFEDBA".First(c => !drives.Contains($@"{c}:\", StringComparer.OrdinalIgnoreCase));
        var entry = Path.Combine($@"{letter}:\out", GeneratedName());
        WriteManifest(entry);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.Equal([entry], ManifestLines());
    }

    [Fact]
    public void Cleanup_AnEntryOnAnUnreachableShare_StaysInTheManifest()
    {
        var entry = Path.Combine($@"\\127.0.0.1\LhamielNoShare{Guid.NewGuid():N}\out", GeneratedName());
        WriteManifest(entry);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.Equal([entry], ManifestLines());
    }

    [Fact]
    public void Cleanup_WaitingForAnUnreachableRoot_DoesNotBlockRegistration()
    {
        var entry = Path.Combine(@"\\unreachable\share", GeneratedName());
        WriteManifest(entry);
        var added = CreateGenerated(TimeSpan.Zero);
        var registered = false;

        TempCleanup.CleanupTrackedDirectories(Manifest, Now, isRootReachable: _ =>
        {
            registered = Task.Run(() => TempCleanup.RegisterTrackedDirectory(added, Manifest)).Wait(TimeSpan.FromSeconds(20));
            return false;
        });

        Assert.True(registered);
        Assert.Equal(new[] { entry, added }.Order(), ManifestLines().Order());
        TempCleanup.UnregisterTrackedDirectory(added, Manifest);
    }

    [Fact]
    public void Cleanup_WithoutAManifest_DeletesNothingAndCreatesNone()
    {
        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.False(File.Exists(Manifest));
    }

    [Fact]
    public void Cleanup_ADirectoryWhoseOwnerIsAlive_IsKeptAndStaysInTheManifest()
    {
        var tracked = CreateGenerated(TimeSpan.FromHours(1));
        WriteManifest(tracked);
        using var ownerLease = TempCleanup.OpenDirectoryLease(tracked);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.True(Directory.Exists(tracked));
        Assert.Equal([tracked], ManifestLines());
    }

    [Fact]
    public void Cleanup_ADirectoryThatCannotBeDeleted_StaysInTheManifestForRetry()
    {
        var tracked = CreateGenerated(TimeSpan.FromHours(1));
        WriteManifest(tracked);
        using var openFile = new FileStream(
            Path.Combine(tracked, "payload.txt"), FileMode.Open, FileAccess.Read, FileShare.None);

        var deleted = TempCleanup.CleanupTrackedDirectories(Manifest, Now);

        Assert.Equal(0, deleted);
        Assert.Equal([tracked], ManifestLines());
    }
}

/// <summary>
/// <see cref="TempCleanup.CleanupOrphanedTempDirectories"/> が %TEMP% 直下を根に掃除する配線のテスト。
/// 判定そのもの（名前・経過時間・lease）は根を引数に取る <see cref="TempCleanup.CleanRoot"/> のテストが持つため、
/// 共有の %TEMP% を走査するのはここ 1 件だけにして、[Collection("Sequential")] で排他実行する。
/// </summary>
[Collection("Sequential")]
public sealed class TempCleanupOrphanedDirectoryTests
{
    [Fact]
    public void AnOldGeneratedDirectoryInTheTempRoot_IsDeleted()
    {
        var oldDir = Path.Combine(Path.GetTempPath(), $"Lhamiel_Temp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(oldDir);
        Directory.SetLastWriteTimeUtc(oldDir, DateTime.UtcNow.AddHours(-1));
        try
        {
            TempCleanup.CleanupOrphanedTempDirectories();

            Assert.False(Directory.Exists(oldDir));
        }
        finally
        {
            try { if (Directory.Exists(oldDir)) Directory.Delete(oldDir, recursive: true); } catch { }
        }
    }
}
