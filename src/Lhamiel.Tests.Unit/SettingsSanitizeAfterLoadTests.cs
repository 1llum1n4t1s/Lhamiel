using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Settings.SanitizeAfterLoad"/> の、パスワード・更新タグ・更新チャンネル以外の値（テーマ・形式・アイコン・
/// 除外ファイル名・出力先・ログ・圧縮レベル・LZH 方式）の矯正。外部から書き換えられ得る settings.json への防御線。
/// パスワード関連は SettingsPasswordTests、更新関連は SettingsUpdatePropertiesTests が持つ。
/// </summary>
public class SettingsSanitizeAfterLoadTests
{
    private static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

    private static Settings Sanitized(Action<Settings> arrange)
    {
        var settings = new Settings();
        arrange(settings);
        settings.SanitizeAfterLoad();
        return settings;
    }

    // === Theme / CompressionFormat / アイコン種別（allow-list + canonical 表記） ===

    [Theory]
    [InlineData("DARK", "Dark")]
    [InlineData("light", "Light")]
    [InlineData("system", "System")]
    [InlineData("HackerGreen", "System")]
    [InlineData("", "System")]
    public void Theme_IsNormalizedToCanonicalCaseOrSystem(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.Theme = input).Theme);
    }

    [Theory]
    [InlineData("PRERELEASE", "prerelease")]
    [InlineData("Release", "release")]
    [InlineData("nightly", "release")]
    [InlineData("", "release")]
    public void UpdateChannel_IsNormalizedToCanonicalCaseOrRelease(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.UpdateChannel = input).UpdateChannel);
    }

    [Theory]
    [InlineData("zip", "ZIP")]
    [InlineData("7Z", "7z")]
    [InlineData("tar", "TAR")]
    [InlineData("lzh", "LZH")]
    [InlineData("LHA", "LZH")] // LHA は LZH の別名。作成形式は LZH に統一する
    [InlineData("lha", "LZH")]
    [InlineData("RAR", "ZIP")] // Lhamiel は RAR を圧縮できない
    [InlineData("", "ZIP")]
    public void CompressionFormat_IsNormalizedToCanonicalFormatOrZip(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.CompressionFormat = input).CompressionFormat);
    }

    [Theory]
    [InlineData("ICE", "Ice")]
    [InlineData("icecube", "IceCube")]
    [InlineData("LEATHER", "Leather")]
    [InlineData("cute", "Cute")]
    [InlineData("MetalBoxArrow", "Classic")]
    [InlineData("", "Classic")]
    public void FileIconVariant_IsNormalizedToCanonicalCaseOrClassic(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.FileIconVariant = input).FileIconVariant);
    }

    [Theory]
    [InlineData("CRYSTAL", "Crystal")]
    [InlineData("legacy", "Legacy")]
    [InlineData("Neon", "Classic")]
    [InlineData("", "Classic")]
    public void AppIconVariant_IsNormalizedToCanonicalCaseOrClassic(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.AppIconVariant = input).AppIconVariant);
    }

    // === 圧縮元内で探す除外ルールファイル名 ===

    [Fact]
    public void SourceIgnoreFileNames_Invalid_RestoresGitignoreDefault()
    {
        var settings = Sanitized(s => s.SourceIgnoreFileNames = ["../outside"]);

        Assert.Equal([".gitignore"], settings.SourceIgnoreFileNames);
    }

    [Fact]
    public void SourceIgnoreFileNames_Empty_RestoresGitignoreDefault()
    {
        var settings = Sanitized(s => s.SourceIgnoreFileNames = []);

        Assert.Equal([".gitignore"], settings.SourceIgnoreFileNames);
    }

    [Fact]
    public void SourceIgnoreFileNames_Valid_AreNormalized()
    {
        var settings = Sanitized(s => s.SourceIgnoreFileNames = [" .lhamielignore ", ".LHAMIELIGNORE", ".gitignore"]);

        Assert.Equal([".lhamielignore", ".gitignore"], settings.SourceIgnoreFileNames);
    }

    // === 出力先（構文の妥当性とシステム重要フォルダーだけを拒否する） ===

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\0path")]
    public void ExtractionOutputDirectory_Unusable_FallsBackToDesktop(string path)
    {
        Assert.Equal(Desktop, Sanitized(s => s.ExtractionOutputDirectory = path).ExtractionOutputDirectory);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\0path")]
    public void CompressionOutputDirectory_Unusable_FallsBackToDesktop(string path)
    {
        Assert.Equal(Desktop, Sanitized(s => s.CompressionOutputDirectory = path).CompressionOutputDirectory);
    }

    /// <summary>
    /// 回帰防止: NAS / USB / リムーバブルドライブ等を出力先にしていて、起動時に未接続でも、設定値は上書きされず保持される。
    /// 旧実装は Directory.Exists で false → Desktop に強制リセットし、その後の AutoSave で永続化まで壊していた。
    /// </summary>
    [Fact]
    public void ExtractionOutputDirectory_OnAnUnmountedDrive_IsPreserved()
    {
        const string path = @"Z:\NonExistent\Path\xyz_not_real";

        Assert.Equal(path, Sanitized(s => s.ExtractionOutputDirectory = path).ExtractionOutputDirectory);
    }

    [Fact]
    public void CompressionOutputDirectory_OnAnUnmountedDrive_IsPreserved()
    {
        const string path = @"Z:\NonExistent\Path\xyz_not_real";

        Assert.Equal(path, Sanitized(s => s.CompressionOutputDirectory = path).CompressionOutputDirectory);
    }

    /// <summary>
    /// 利用者が意図して選んだ Desktop 配下の出力先は起動のたびにリセットされない（Desktop 自身は既定値と同じなので区別できない）。
    /// PathValidator.IsProtectedDirectory は Desktop を含むが、SanitizeAfterLoad はより厳格な IsSystemCriticalDirectory だけを使う設計。
    /// </summary>
    [Fact]
    public void ExtractionOutputDirectory_FolderUnderDesktop_IsPreserved()
    {
        Assert.SkipUnless(Directory.Exists(Desktop), "テスト環境に Desktop フォルダが存在しないためスキップ");
        var custom = Path.Combine(Desktop, "Lhamiel-output");

        Assert.Equal(custom, Sanitized(s => s.ExtractionOutputDirectory = custom).ExtractionOutputDirectory);
    }

    /// <summary>改竄耐性: settings.json を書き換えて Windows フォルダーを出力先にされても、起動時に Desktop へ戻す。</summary>
    [Fact]
    public void ExtractionOutputDirectory_SystemCritical_FallsBackToDesktop()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.SkipUnless(Directory.Exists(windows), "テスト環境に Windows フォルダが存在しないためスキップ");

        Assert.Equal(Desktop, Sanitized(s => s.ExtractionOutputDirectory = windows).ExtractionOutputDirectory);
    }

    [Fact]
    public void CompressionOutputDirectory_SystemCritical_FallsBackToDesktop()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.SkipUnless(Directory.Exists(windows), "テスト環境に Windows フォルダが存在しないためスキップ");

        Assert.Equal(Desktop, Sanitized(s => s.CompressionOutputDirectory = windows).CompressionOutputDirectory);
    }

    // === ログ容量・保持日数の Clamp（1〜200 MB、0〜365 日） ===

    [Theory]
    [InlineData(int.MinValue, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(200, 200)]
    [InlineData(201, 200)]
    [InlineData(int.MaxValue, 200)]
    public void LogMaxSizeMB_IsClampedTo1Through200(int input, int expected)
    {
        Assert.Equal(expected, Sanitized(s => s.LogMaxSizeMB = input).LogMaxSizeMB);
    }

    [Theory]
    [InlineData(int.MinValue, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(365, 365)]
    [InlineData(366, 365)]
    [InlineData(int.MaxValue, 365)]
    public void LogRetentionDays_IsClampedTo0Through365(int input, int expected)
    {
        Assert.Equal(expected, Sanitized(s => s.LogRetentionDays = input).LogRetentionDays);
    }

    // === 圧縮レベル（最近傍の有効値 {0,1,3,5,7,9} へスナップ。同距離は軽い方） ===

    /// <summary>
    /// settings.json 改竄/旧ビルド/手書きで範囲外値が入っても、ArchiveCompressor の (CompressionLevel)int 直キャストに渡る前に
    /// 有効値へ矯正される（VM を通さない CLI/シェル圧縮経路の防御線）。ZIP と 7z の両方が同じ規則で矯正される。
    /// </summary>
    [Theory]
    [InlineData(999, 9)]
    [InlineData(int.MaxValue, 9)]
    [InlineData(-1, 0)]
    [InlineData(int.MinValue, 0)] // Load 時オーバーフロー防御 (改竄 settings.json の最悪値)
    [InlineData(2, 1)]            // 1 と 3 から同距離 → 軽い 1
    [InlineData(4, 3)]
    [InlineData(6, 5)]
    [InlineData(8, 7)]
    [InlineData(7, 7)]            // 有効値はそのまま
    public void CompressionLevels_AreSnappedToTheNearestValidLevel(int input, int expected)
    {
        var settings = Sanitized(s => { s.ZipCompressionLevel = input; s.SevenZipCompressionLevel = input; });

        Assert.Equal((expected, expected), (settings.ZipCompressionLevel, settings.SevenZipCompressionLevel));
    }

    [Fact]
    public void CompressionLevels_ZipAndSevenZipAreSnappedIndependently()
    {
        var settings = Sanitized(s => { s.ZipCompressionLevel = 999; s.SevenZipCompressionLevel = -1; });

        Assert.Equal((9, 0), (settings.ZipCompressionLevel, settings.SevenZipCompressionLevel));
    }

    // === LZH 圧縮方式 ===

    [Theory]
    [InlineData("lh6", "LH6")]
    [InlineData("LH0", "LH0")]
    [InlineData("LH4", "LH5")] // 未対応方式は後方互換の既定 LH5
    [InlineData("", "LH5")]
    public void LzhCompressionMethod_IsNormalizedToCanonicalMethodOrLh5(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.LzhCompressionMethod = input).LzhCompressionMethod);
    }
}
