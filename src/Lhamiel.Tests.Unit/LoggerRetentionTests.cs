using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// ログ保持期限の判定（<see cref="Logger.ShouldDeleteLogFile"/>）と、その結果に従う削除
/// （<see cref="Logger.CleanupOldLogFiles"/> / <see cref="Logger.CleanupStaleFile"/>）のテスト。
/// docs/agents/testing.md の「LoggerRetentionTests」の項（通常ログと worker ログのローテート、境界日の保持、
/// 緊急ログ・未知の命名形式の除外）を満たす。判定は純粋で、削除は使い捨てフォルダーだけを触る。
/// </summary>
public sealed class LoggerRetentionTests
{
    // カットオフ日の 10/25 は保持され、10/24 以前が期限切れになる。
    private static readonly DateTime Cutoff = new(2026, 10, 25);

    private static bool ShouldDelete(string fileName, string prefix = "Lhamiel") =>
        Logger.ShouldDeleteLogFile(fileName, prefix, Cutoff);

    // ==============================
    // ShouldDeleteLogFile: 削除する
    // ==============================

    [Theory]
    [InlineData("Lhamiel_20261024.log")]
    [InlineData("Lhamiel_20260101.log")]
    [InlineData("Lhamiel_20261024_000.log")]
    [InlineData("Lhamiel_20261024_10.log")]
    public void AnExpiredStandardLog_IsDeleted(string fileName) =>
        Assert.True(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_extraction_1234_20261024.log")]
    [InlineData("Lhamiel_extraction_1234_20261024_001.log")]
    [InlineData("Lhamiel_compression_5678_20261024.log")]
    [InlineData("Lhamiel_compression_5678_20261024_10.log")]
    public void AnExpiredWorkerLog_IsDeleted(string fileName) =>
        Assert.True(ShouldDelete(fileName));

    [Theory]
    [InlineData("My_App_20261024.log")]
    [InlineData("My_App_compression_1234_20261024_0.log")]
    public void AnExpiredLogWithAnUnderscoreInThePrefix_IsDeleted(string fileName) =>
        Assert.True(ShouldDelete(fileName, "My_App"));

    // ==============================
    // ShouldDeleteLogFile: 保持する（境界日・未来）
    // ==============================

    [Theory]
    [InlineData("Lhamiel_20261025.log")]
    [InlineData("Lhamiel_20261025_001.log")]
    [InlineData("Lhamiel_extraction_1234_20261025.log")]
    [InlineData("Lhamiel_extraction_1234_20261025_001.log")]
    [InlineData("Lhamiel_compression_5678_20261025_10.log")]
    public void ALogOnTheCutoffDay_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_20261026.log")]
    [InlineData("Lhamiel_compression_5678_20261026.log")]
    public void ALogAfterTheCutoffDay_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    // ==============================
    // ShouldDeleteLogFile: 保持する（緊急ログ・未知の命名）
    // ==============================

    [Theory]
    [InlineData("Lhamiel_emergency.log")]
    [InlineData("Lhamiel_emergency_1234_20261024.log")]
    public void AnEmergencyLog_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Other_20261024.log")]
    [InlineData("LhamielOther_20261024.log")]
    [InlineData("lhamiel_20261024.log")]
    public void ALogOfAnotherPrefix_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_20261024_backup.log")]
    [InlineData("Lhamiel_20261024_.log")]
    [InlineData("Lhamiel_20261024_001_extra.log")]
    [InlineData("Lhamiel_compression_5678_20261024_1_extra.log")]
    [InlineData("Lhamiel_extraction_20261024.log")]
    [InlineData("Lhamiel_extraction_1234.log")]
    [InlineData("Lhamiel_.log")]
    public void AnUnknownNamingShape_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_20261024.log.bak")]
    [InlineData("Lhamiel_20261024.txt")]
    [InlineData("Lhamiel_20261024")]
    public void ANameWithoutTheLogExtension_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_20261024_-1.log")]
    [InlineData("Lhamiel_20261024_1a.log")]
    [InlineData("Lhamiel_20261024_１.log")]
    [InlineData("Lhamiel_extraction_1234_20261024_x.log")]
    public void ARotationNumberThatIsNotAsciiDigits_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_extraction_0_20261024.log")]
    [InlineData("Lhamiel_extraction_-1234_20261024.log")]
    [InlineData("Lhamiel_extraction_+1234_20261024.log")]
    [InlineData("Lhamiel_extraction_abc_20261024.log")]
    [InlineData("Lhamiel_extraction__20261024.log")]
    [InlineData("Lhamiel_extraction_99999999999_20261024.log")]
    public void AWorkerLogWithAnInvalidProcessId_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Theory]
    [InlineData("Lhamiel_20260230.log")]
    [InlineData("Lhamiel_20261324.log")]
    [InlineData("Lhamiel_2026ab24.log")]
    [InlineData("Lhamiel_2026102.log")]
    [InlineData("Lhamiel_202610244.log")]
    public void ADateThatIsNotARealDay_IsKept(string fileName) =>
        Assert.False(ShouldDelete(fileName));

    [Fact]
    public void AnExpiredLogOfAnotherPrefix_IsKept() =>
        Assert.False(ShouldDelete("Lhamiel_20261024.log", "My_App"));

    // ==============================
    // CleanupOldLogFiles: 実ファイルの削除
    // ==============================

    private static readonly DateTime Today = DateTime.Now.Date;

    private static string StandardLog(int daysAgo) => $"Lhamiel_{Today.AddDays(-daysAgo):yyyyMMdd}.log";

    private static string WorkerLog(string kind, int daysAgo, string suffix = "") =>
        $"Lhamiel_{kind}_1234_{Today.AddDays(-daysAgo):yyyyMMdd}{suffix}.log";

    private static string Touch(TestDirectory directory, string fileName)
    {
        var path = Path.Combine(directory.Path, fileName);
        File.WriteAllText(path, "log");
        return path;
    }

    [Fact]
    public void CleanupOldLogFiles_AnExpiredStandardLog_IsDeleted()
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var expired = Touch(directory, StandardLog(8));

        Logger.CleanupOldLogFiles(directory.Path, "Lhamiel", retentionDays: 7);

        Assert.False(File.Exists(expired));
    }

    [Fact]
    public void CleanupOldLogFiles_ALogOnTheCutoffDay_IsKept()
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var onCutoff = Touch(directory, StandardLog(7));

        Logger.CleanupOldLogFiles(directory.Path, "Lhamiel", retentionDays: 7);

        Assert.True(File.Exists(onCutoff));
    }

    [Fact]
    public void CleanupOldLogFiles_ExpiredWorkerLogsAndRotations_AreDeleted()
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var names = new[]
        {
            WorkerLog("extraction", 8),
            WorkerLog("extraction", 8, "_001"),
            WorkerLog("compression", 8),
            $"Lhamiel_{Today.AddDays(-8):yyyyMMdd}_000.log",
        };
        foreach (var name in names)
            Touch(directory, name);

        Logger.CleanupOldLogFiles(directory.Path, "Lhamiel", retentionDays: 7);

        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void CleanupOldLogFiles_AnEmergencyLogAndUnknownNames_AreKept()
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var keep = new[]
        {
            "Lhamiel_emergency.log",
            $"Lhamiel_{Today.AddDays(-30):yyyyMMdd}_backup.log",
            $"Lhamiel_{Today.AddDays(-30):yyyyMMdd}.log.bak",
        };
        foreach (var name in keep)
            Touch(directory, name);

        Logger.CleanupOldLogFiles(directory.Path, "Lhamiel", retentionDays: 7);

        Assert.Equal(
            keep.Order(StringComparer.Ordinal),
            Directory.GetFiles(directory.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CleanupOldLogFiles_ARetentionOfZeroOrLess_DeletesNothing(int retentionDays)
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var old = Touch(directory, StandardLog(400));

        Logger.CleanupOldLogFiles(directory.Path, "Lhamiel", retentionDays);

        Assert.True(File.Exists(old));
    }

    [Fact]
    public void CleanupOldLogFiles_ALockedExpiredLog_DoesNotStopTheOthers()
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var locked = Touch(directory, StandardLog(10));
        var other = Touch(directory, StandardLog(9));
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        Logger.CleanupOldLogFiles(directory.Path, "Lhamiel", retentionDays: 7);

        Assert.False(File.Exists(other));
    }

    [Fact]
    public void CleanupOldLogFiles_AMissingDirectory_DoesNotThrow()
    {
        using var directory = TestDirectory.Create("LoggerRetention");

        var exception = Record.Exception(() =>
            Logger.CleanupOldLogFiles(Path.Combine(directory.Path, "missing"), "Lhamiel", retentionDays: 7));

        Assert.Null(exception);
    }

    // ==============================
    // CleanupStaleFile
    // ==============================

    [Fact]
    public void CleanupStaleFile_AnExistingFile_IsDeleted()
    {
        using var directory = TestDirectory.Create("LoggerRetention");
        var stale = Touch(directory, "0");

        Logger.CleanupStaleFile(stale);

        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void CleanupStaleFile_AMissingFile_DoesNotThrow()
    {
        using var directory = TestDirectory.Create("LoggerRetention");

        var exception = Record.Exception(() => Logger.CleanupStaleFile(Path.Combine(directory.Path, "0")));

        Assert.Null(exception);
    }
}
