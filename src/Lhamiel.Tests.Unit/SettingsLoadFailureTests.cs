using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// settings.json の読込み結果の区別（不存在 / 正常 / 破損 / 読取り不能）、旧位置からの引き継ぎ、破損退避の段階、
/// 読めないときに .lhaignore を作らないことを、実ファイルで検証する。
/// 実ユーザーの設定へ触れないよう、パス指定の入口とテスト用の差し替え口（<see cref="Settings.LoadFileHooks"/>）だけを使う。
/// SettingsManager の保存の安全性は SettingsManagerSaveTests が持つ。
/// </summary>
public sealed class SettingsLoadFailureTests : IDisposable
{
    /// <summary>永続的なロックで読めない経路の再試行待ち（本番は 40ms + 80ms）を 1ms に縮める。再試行の回数と結果は本番と同じ。</summary>
    private static readonly Settings.LoadFileHooks FastRetry = new(RetryInitialDelayMs: 1);

    private readonly string _directory = Path.Combine(
        TestEnvironmentIsolation.IsolatedDirectory, "settings-load-" + Guid.NewGuid().ToString("N"));

    public SettingsLoadFailureTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (Exception) { /* 隔離フォルダーごと終了時に片付く */ }
    }

    private string SettingsPath => Path.Combine(_directory, "settings.json");

    private string LegacyPath => Path.Combine(_directory, "legacy", "settings.json");

    private string LhaignorePath => Path.Combine(_directory, "data", ".lhaignore");

    private SettingsLoadResult Load() => Settings.LoadFromPath(SettingsPath, LegacyPath);

    private SettingsLoadResult LoadWithLhaignore()
        => Settings.LoadWithStatusFrom(SettingsPath, LegacyPath, LhaignorePath);

    private static T WithHooks<T>(Settings.LoadFileHooks hooks, Func<T> load)
    {
        Settings.LoadFileHooksForTests.Value = hooks;
        try { return load(); }
        finally { Settings.LoadFileHooksForTests.Value = null; }
    }

    private void WriteSavedSettings(string theme)
    {
        var settings = new Settings { Theme = theme, IgnoreUpdateTag = "keep-me" };
        settings.SaveTo(SettingsPath);
    }

    private void WriteLegacySettings(string theme)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyPath)!);
        new Settings { Theme = theme, IgnoreUpdateTag = "legacy-tag" }.SaveTo(LegacyPath);
    }

    // === 新位置の読込み（不存在 / 正常 / 読めない） ===

    [Fact]
    public void LoadFromPath_MissingFile_ReportsCreated()
    {
        Assert.Equal(SettingsLoadStatus.Created, Load().Status);
    }

    [Fact]
    public void LoadFromPath_MissingFile_WritesTheDefaultsFile()
    {
        Load();

        Assert.True(File.Exists(SettingsPath));
    }

    [Fact]
    public void LoadFromPath_MissingDirectory_CreatesItAndTheFile()
    {
        var nested = Path.Combine(_directory, "not", "yet", "settings.json");

        var result = Settings.LoadFromPath(nested, LegacyPath);

        Assert.Equal((SettingsLoadStatus.Created, true), (result.Status, File.Exists(nested)));
    }

    [Fact]
    public void LoadFromPath_ValidFile_ReturnsLoadedValues()
    {
        WriteSavedSettings("Dark");

        var result = Load();

        Assert.Equal((SettingsLoadStatus.Loaded, "Dark"), (result.Status, result.Settings.Theme));
    }

    [Fact]
    public void LoadFromPath_JsonNull_ReportsLoadedWithDefaults()
    {
        File.WriteAllText(SettingsPath, "null");

        var result = Load();

        Assert.Equal((SettingsLoadStatus.Loaded, "System"), (result.Status, result.Settings.Theme));
    }

    /// <summary>
    /// 恒久的に読めない（他プロセスが排他で開いている）ときは Unreadable でファイルに触れない。実際の待機（再試行 3 回）が長すぎないことも、
    /// 差し替えなしの本番の待機で確かめる唯一のテスト。
    /// </summary>
    [Fact]
    public void LoadFromPath_ExclusivelyLockedFile_IsUnreadableWithinTheRetryBudget()
    {
        WriteSavedSettings("Dark");

        SettingsLoadResult result;
        var stopwatch = Stopwatch.StartNew();
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = Load();
        }
        stopwatch.Stop();

        Assert.Equal((SettingsLoadStatus.Unreadable, true), (result.Status, stopwatch.Elapsed < TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void LoadFromPath_ExclusivelyLockedFile_KeepsTheFileAndReportsAnIoError()
    {
        WriteSavedSettings("Dark");
        var before = File.ReadAllText(SettingsPath);

        SettingsLoadResult result;
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = WithHooks(FastRetry, Load);
        }

        Assert.Equal((before, true), (File.ReadAllText(SettingsPath), result.Error is IOException));
    }

    [Fact]
    public void LoadFromPath_TransientLockReleasedDuringRetry_LoadsNormally()
    {
        WriteSavedSettings("Dark");
        var holder = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None);
        // スレッドプールの混雑に左右されないよう専用スレッドで解放し、開始を確認してから読み込む。
        using var started = new ManualResetEventSlim(false);
        var releaser = new Thread(() =>
        {
            started.Set();
            Thread.Sleep(20);
            holder.Dispose();
        })
        { IsBackground = true };
        releaser.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        var result = Load();
        releaser.Join();

        Assert.Equal((SettingsLoadStatus.Loaded, "Dark"), (result.Status, result.Settings.Theme));
    }

    [Fact]
    public void LoadFromPath_ReadDeniedByAcl_IsUnreadableAndKeepsFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "ACL は Windows 限定");
        WriteSavedSettings("Dark");
        var before = File.ReadAllText(SettingsPath);
        var file = new FileInfo(SettingsPath);
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = file.GetAccessControl();
        security.AddAccessRule(rule);
        file.SetAccessControl(security);
        SettingsLoadResult result;
        try
        {
            result = WithHooks(FastRetry, Load);
        }
        finally
        {
            security = file.GetAccessControl();
            security.RemoveAccessRule(rule);
            file.SetAccessControl(security);
        }

        Assert.Equal(
            (SettingsLoadStatus.Unreadable, typeof(UnauthorizedAccessException), before),
            (result.Status, result.Error?.GetType(), File.ReadAllText(SettingsPath)));
    }

    [Fact]
    public void LoadFromPath_PathIsDirectory_IsUnreadableAndWritesNothing()
    {
        Directory.CreateDirectory(SettingsPath);

        var result = Load();

        Assert.Equal((SettingsLoadStatus.Unreadable, true), (result.Status, Directory.Exists(SettingsPath)));
    }

    // === 旧位置（実行ディレクトリ）からの引き継ぎ ===

    [Fact]
    public void LoadFromPath_LegacyOnly_LoadsTheLegacyValues()
    {
        WriteLegacySettings("Dark");

        var result = Load();

        Assert.Equal((SettingsLoadStatus.Loaded, "Dark"), (result.Status, result.Settings.Theme));
    }

    [Fact]
    public void LoadFromPath_LegacyOnly_MovesTheFileToTheNewLocation()
    {
        WriteLegacySettings("Dark");

        Load();

        Assert.Equal((true, false), (File.Exists(SettingsPath), File.Exists(LegacyPath)));
    }

    [Fact]
    public void LoadFromPath_LegacyReadableButNotMovable_CopiesAtomically()
    {
        WriteLegacySettings("Dark");

        SettingsLoadResult result;
        // 読めるが移動・削除できない形（FileShare.Delete なし）で旧ファイルを開く。
        using (new FileStream(LegacyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = Load();
        }

        Assert.Equal(
            (SettingsLoadStatus.Loaded, "Dark", "legacy-tag", true, 0),
            (result.Status, result.Settings.Theme, result.Settings.IgnoreUpdateTag, File.Exists(LegacyPath),
                Directory.GetFiles(_directory, "*.tmp").Length));
    }

    /// <summary>新位置がある間は旧位置を読まない（旧ファイルが新設定を上書き・再移行しない）。</summary>
    [Fact]
    public void LoadFromPath_NewLocationExistsAndLegacyRemains_NeverRereadsLegacy()
    {
        WriteSavedSettings("Dark");
        WriteLegacySettings("Light");

        Assert.Equal("Dark", Load().Settings.Theme);
    }

    [Fact]
    public void LoadFromPath_LegacyPathIsDirectory_IsUnreadable()
    {
        Directory.CreateDirectory(LegacyPath);

        Assert.Equal(SettingsLoadStatus.Unreadable, Load().Status);
    }

    [Fact]
    public void LoadWithStatusFrom_LegacyExclusivelyLocked_IsUnreadableAndCreatesNothing()
    {
        WriteLegacySettings("Dark");

        SettingsLoadResult result;
        using (new FileStream(LegacyPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = WithHooks(FastRetry, LoadWithLhaignore);
        }

        Assert.Equal(
            (SettingsLoadStatus.Unreadable, false, false, 0),
            (result.Status, File.Exists(SettingsPath), File.Exists(LhaignorePath), Directory.GetFiles(_directory, "*.tmp").Length));
    }

    [Fact]
    public void LoadFromPath_ParentOfNewLocationIsAFile_IsUnreadableAndKeepsLegacy()
    {
        WriteLegacySettings("Dark");
        var blocker = Path.Combine(_directory, "blocker");
        File.WriteAllText(blocker, "x");

        var result = Settings.LoadFromPath(Path.Combine(blocker, "settings.json"), LegacyPath);

        Assert.Equal((SettingsLoadStatus.Unreadable, true), (result.Status, File.Exists(LegacyPath)));
    }

    [Fact]
    public void AdoptLegacySettingsFile_NewLocationCannotBeCreated_ReturnsErrorAndKeepsLegacyContent()
    {
        WriteLegacySettings("Dark");
        var before = File.ReadAllText(LegacyPath);
        // 親フォルダーが無い新位置への作成は、TryCreateNew が本当に例外を投げる。
        var unreachable = Path.Combine(_directory, "missing-parent", "settings.json");

        var error = Settings.AdoptLegacySettingsFile(LegacyPath, unreachable);

        Assert.Equal(
            (true, false, before, 0),
            (error is not null, File.Exists(unreachable), File.ReadAllText(LegacyPath),
                Directory.GetFiles(_directory, "*.tmp", SearchOption.AllDirectories).Length));
    }

    [Fact]
    public void LoadFromPath_AdoptionErrorWithLegacyStillPresent_IsUnreadableAndKeepsLegacy()
    {
        WriteLegacySettings("Dark");

        var result = WithHooks(
            new Settings.LoadFileHooks(AdoptLegacy: (_, _) => new IOException("作成失敗")),
            Load);

        Assert.Equal(
            (SettingsLoadStatus.Unreadable, false, true),
            (result.Status, File.Exists(SettingsPath), File.Exists(LegacyPath)));
    }

    [Fact]
    public void LoadFromPath_AdoptionFailsButNewLocationAppeared_ReadsNewLocation()
    {
        WriteLegacySettings("Dark");

        var result = WithHooks(
            new Settings.LoadFileHooks(AdoptLegacy: (_, settingsPath) =>
            {
                // 失敗した直後に、別プロセスが新位置を作った。
                new Settings { Theme = "Light" }.SaveTo(settingsPath);
                return new IOException("競合");
            }),
            Load);

        Assert.Equal((SettingsLoadStatus.Loaded, "Light"), (result.Status, result.Settings.Theme));
    }

    [Fact]
    public void LoadFromPath_AdoptionFailsAndNeitherLocationExists_CreatesDefaults()
    {
        WriteLegacySettings("Dark");

        var result = WithHooks(
            new Settings.LoadFileHooks(AdoptLegacy: (legacyPath, _) =>
            {
                // 失敗した直後に、旧ファイルも別プロセスに消された。引き継ぐ物は無い。
                File.Delete(legacyPath);
                return new IOException("競合");
            }),
            Load);

        Assert.Equal((SettingsLoadStatus.Created, true), (result.Status, File.Exists(SettingsPath)));
    }

    // === 既定値ファイルの新規作成（競合・失敗） ===

    [Fact]
    public void LoadFromPath_DefaultCreationLosesRace_AdoptsWinnersFileWithSingleCreateAttempt()
    {
        var createAttempts = 0;

        var result = WithHooks(
            new Settings.LoadFileHooks(CreateNew: (path, _) =>
            {
                createAttempts++;
                new Settings { Theme = "Dark" }.SaveTo(path);
                return false;
            }),
            Load);

        Assert.Equal((1, SettingsLoadStatus.Loaded, "Dark"), (createAttempts, result.Status, result.Settings.Theme));
    }

    [Fact]
    public void LoadFromPath_DefaultCreationLosesRaceAndWinnersFileIsUnreadable_IsUnreadable()
    {
        // 勝った側の「ファイル」が読めない（ここではフォルダー）。
        var result = WithHooks(
            new Settings.LoadFileHooks(
                CreateNew: (path, _) =>
                {
                    Directory.CreateDirectory(path);
                    return false;
                },
                RetryInitialDelayMs: 1),
            Load);

        Assert.Equal(SettingsLoadStatus.Unreadable, result.Status);
    }

    [Fact]
    public void LoadFromPath_DefaultCreationLosesRaceAndWinnersFileVanished_CreatesDefaults()
    {
        var result = WithHooks(new Settings.LoadFileHooks(CreateNew: (_, _) => false), Load);

        Assert.Equal(SettingsLoadStatus.Created, result.Status);
    }

    /// <summary>存在しないファイルへの書込み失敗なので既存設定は失われない。起動は既定値で継続する。</summary>
    [Fact]
    public void LoadFromPath_DefaultCreationThrows_StillReportsCreated()
    {
        var result = WithHooks(
            new Settings.LoadFileHooks(CreateNew: (_, _) => throw new IOException("disk full")),
            Load);

        Assert.Equal((SettingsLoadStatus.Created, false), (result.Status, File.Exists(SettingsPath)));
    }

    // === .lhaignore の初期化・移行との順序 ===

    [Fact]
    public void LoadWithStatusFrom_LegacyPatternsWithContextMenuMigration_MigratesPatternsToLhaignore()
    {
        // 旧 AddToContextMenu の移行保存が .lhaignore の初期化より先に走っても、旧パターンを失わない。
        File.WriteAllText(SettingsPath, """{ "AddToContextMenu": true, "ExcludedFilePatterns": ["old.tmp", "foo[1].log"] }""");

        var result = LoadWithLhaignore();

        Assert.Equal(
            (SettingsLoadStatus.Loaded, @"old.tmp|foo\[1\].log"),
            (result.Status, string.Join("|", File.ReadAllLines(LhaignorePath).Where(l => l is "old.tmp" or @"foo\[1\].log"))));
    }

    [Fact]
    public void LoadWithStatusFrom_LegacyPatternsWithContextMenuMigration_ClearsLegacyInMemoryButKeepsJsonUntilNextSave()
    {
        File.WriteAllText(SettingsPath, """{ "AddToContextMenu": true, "ExcludedFilePatterns": ["old.tmp"] }""");

        var result = LoadWithLhaignore();

        Assert.Equal((true, true), (result.Settings.ExcludedFilePatternsLegacy is null, File.ReadAllText(SettingsPath).Contains("old.tmp")));
    }

    [Fact]
    public void LoadWithStatusFrom_PartiallyBrokenFile_RecoversAndMigratesLegacyPatterns()
    {
        File.WriteAllText(SettingsPath, """{ "Theme": 5, "ExcludedFilePatterns": ["old.tmp"] }""");

        var result = LoadWithLhaignore();

        Assert.Equal(
            (SettingsLoadStatus.Loaded, true),
            (result.Status, File.ReadAllLines(LhaignorePath).Contains("old.tmp")));
    }

    [Fact]
    public void LoadWithStatusFrom_LegacyPatternsAndCreationBlocked_KeepsLegacyInMemoryAndJson()
    {
        File.WriteAllText(SettingsPath, """{ "AddToContextMenu": true, "ExcludedFilePatterns": ["old.tmp"] }""");
        // .lhaignore の親パスをファイルにして作成を失敗させる。
        File.WriteAllText(Path.Combine(_directory, "data"), "x");

        var result = LoadWithLhaignore();

        Assert.Equal(
            ("old.tmp", true, false),
            (string.Join("|", result.Settings.ExcludedFilePatternsLegacy ?? []), File.ReadAllText(SettingsPath).Contains("old.tmp"), File.Exists(LhaignorePath)));
    }

    [Fact]
    public void LoadWithStatusFrom_Unreadable_WritesNoLhaignore()
    {
        File.WriteAllText(SettingsPath, """{ "ExcludedFilePatterns": ["old.tmp"] }""");

        SettingsLoadResult result;
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = WithHooks(FastRetry, LoadWithLhaignore);
        }

        Assert.Equal(
            (SettingsLoadStatus.Unreadable, false, false),
            (result.Status, File.Exists(LhaignorePath), Directory.Exists(Path.GetDirectoryName(LhaignorePath))));
    }

    // === 部分的な破損の回収・旧キーの移行・破損の退避 ===

    [Fact]
    public void LoadFromPath_PartiallyBrokenFile_LoadsTheRecoveredValues()
    {
        File.WriteAllText(SettingsPath, """{ "Theme": 5, "Locale": "ja_JP" }""");

        var result = Load();

        Assert.Equal((SettingsLoadStatus.Loaded, "ja_JP"), (result.Status, result.Settings.Locale));
    }

    [Fact]
    public void LoadFromPath_PartiallyBrokenFile_IsNotQuarantined()
    {
        File.WriteAllText(SettingsPath, """{ "Theme": 5, "Locale": "ja_JP" }""");

        Load();

        Assert.Equal((true, 0), (File.Exists(SettingsPath), Directory.GetFiles(_directory, "*.bak").Length));
    }

    [Fact]
    public void LoadFromPath_LegacyContextMenuKey_IsMigratedAndRewrittenWithoutTheOldKey()
    {
        File.WriteAllText(SettingsPath, """{ "AddToContextMenu": true }""");

        var result = Load();

        Assert.Equal(
            (true, true, false),
            (result.Settings.AddExtractToContextMenu, result.Settings.AddCompressToContextMenu,
                File.ReadAllText(SettingsPath).Contains("\"AddToContextMenu\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void LoadFromPath_CorruptJson_ReportsCorruptReset()
    {
        File.WriteAllText(SettingsPath, "{ not json");

        Assert.Equal(SettingsLoadStatus.CorruptReset, Load().Status);
    }

    [Fact]
    public void LoadFromPath_CorruptJson_MovesTheFileToATimestampedBackup()
    {
        File.WriteAllText(SettingsPath, "{ not json");

        Load();

        Assert.Equal(
            (false, 1),
            (File.Exists(SettingsPath), Directory.GetFiles(_directory, "settings.json.corrupt_*.bak").Length));
    }

    [Fact]
    public void QuarantineCorruptSettingsFile_MoveSucceeds_MovesToTimestampedBackup()
    {
        File.WriteAllText(SettingsPath, "{ broken");
        var timestamp = new DateTime(2026, 11, 25, 1, 2, 3, 456);
        var backupPath = SettingsPath + ".corrupt_20261125010203_456.bak";

        var message = Settings.QuarantineCorruptSettingsFile(SettingsPath, timestamp, "元のエラー");

        Assert.Equal(
            (false, "{ broken", $"破損ファイルは {backupPath} に退避済みです"),
            (File.Exists(SettingsPath), File.ReadAllText(backupPath), message));
    }

    [Fact]
    public void QuarantineCorruptSettingsFile_MoveFails_FallsBackToDelete()
    {
        File.WriteAllText(SettingsPath, "{ broken");
        var timestamp = new DateTime(2026, 11, 25, 1, 2, 3, 456);
        // 退避先と同名のフォルダーがあると Move も Copy も失敗する。次の段（Delete）へ進むことを確かめる。
        Directory.CreateDirectory(SettingsPath + ".corrupt_20261125010203_456.bak");

        var message = Settings.QuarantineCorruptSettingsFile(SettingsPath, timestamp, "元のエラー");

        Assert.Equal(
            (false, "破損ファイルを退避できなかったため削除しました（内容は保存されていません）"),
            (File.Exists(SettingsPath), message));
    }
}
