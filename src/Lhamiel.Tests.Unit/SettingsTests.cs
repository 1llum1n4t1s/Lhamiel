using System.Text.Json;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// Settings の小さな契約: .lhaignore の初期化、旧キーの移行、保存形式のキー、スナップショットの深いコピー、対応形式カタログ。
/// 読込み・回収・サニタイズ・除外ファイル名は、それぞれ SettingsLoadFailureTests・SettingsRecoveryTests・
/// SettingsSanitizeAfterLoadTests・SettingsSourceIgnoreFileNamesTests が持つ。
/// </summary>
public class SettingsTests
{
    // 既定値とリセットは SettingsDefaultsTests に集約。

    // === InitializeLhaignore（旧 ExcludedFilePatterns の .lhaignore 移行）===
    // 実ユーザーの .lhaignore に触れないよう、必ず一時ディレクトリのパスを渡す。

    [Fact]
    public void InitializeLhaignore_WhenCreated_ClearsLegacyPatterns()
    {
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        var settings = new Settings { ExcludedFilePatternsLegacy = ["legacy.txt"] };

        Settings.InitializeLhaignore(settings, path);

        Assert.Null(settings.ExcludedFilePatternsLegacy);
    }

    [Fact]
    public void InitializeLhaignore_WhenCreated_WritesLegacyPatternsToFile()
    {
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        var settings = new Settings { ExcludedFilePatternsLegacy = ["legacy.txt"] };

        Settings.InitializeLhaignore(settings, path);

        Assert.Contains("legacy.txt", File.ReadAllLines(path));
    }

    [Fact]
    public void InitializeLhaignore_WhenCreationFails_KeepsLegacyPatterns()
    {
        // 親パスがファイルで .lhaignore を作れない失敗経路。次回 Save で旧値が消えて復元不能に
        // ならないよう、レガシー値を温存すること。
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var blocker = Path.Combine(temp.Path, "blocker");
        File.WriteAllText(blocker, "x");
        var path = Path.Combine(blocker, ".lhaignore");
        List<string> legacy = ["keep-me.txt"];
        var settings = new Settings { ExcludedFilePatternsLegacy = legacy };

        Settings.InitializeLhaignore(settings, path);

        Assert.Same(legacy, settings.ExcludedFilePatternsLegacy);
    }

    [Fact]
    public void InitializeLhaignore_WhenFileAlreadyExists_DoesNotTouchFile()
    {
        // 既存の .lhaignore があれば何もしない（従来どおり）。内容は上書きされない。
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "user-rule/");
        var settings = new Settings { ExcludedFilePatternsLegacy = ["legacy.txt"] };

        Settings.InitializeLhaignore(settings, path);

        Assert.Equal("user-rule/", File.ReadAllText(path));
    }

    [Fact]
    public void InitializeLhaignore_WhenFileAlreadyExists_KeepsLegacyPatterns()
    {
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "user-rule/");
        List<string> legacy = ["legacy.txt"];
        var settings = new Settings { ExcludedFilePatternsLegacy = legacy };

        Settings.InitializeLhaignore(settings, path);

        Assert.Same(legacy, settings.ExcludedFilePatternsLegacy);
    }

    // === MigrateLegacyContextMenuSettings（旧 AddToContextMenu を展開／圧縮の2設定へ）===

    [Fact]
    public void MigrateLegacyContextMenuSettings_CopiesOldValueToBothSettings()
    {
        var settings = new Settings();
        const string json = """{ "AddToContextMenu": true }""";

        var migrated = Settings.MigrateLegacyContextMenuSettings(settings, json);

        Assert.True(migrated);
        Assert.Equal((true, true), (settings.AddExtractToContextMenu, settings.AddCompressToContextMenu));
    }

    [Fact]
    public void MigrateLegacyContextMenuSettings_PreservesExplicitNewValue()
    {
        var settings = new Settings { AddExtractToContextMenu = false };
        const string json = """{ "AddToContextMenu": true, "AddExtractToContextMenu": false }""";

        var migrated = Settings.MigrateLegacyContextMenuSettings(settings, json);

        Assert.True(migrated);
        Assert.Equal((false, true), (settings.AddExtractToContextMenu, settings.AddCompressToContextMenu));
    }

    [Fact]
    public void ContextMenuSettings_SerializationUsesOnlyNewKeys()
    {
        var settings = new Settings
        {
            AddExtractToContextMenu = true,
            AddCompressToContextMenu = false,
        };

        var json = JsonSerializer.Serialize(settings, AppJsonContext.Default.Settings);

        using var document = JsonDocument.Parse(json);
        var contextMenuKeys = document.RootElement.EnumerateObject()
            .Select(p => p.Name)
            .Where(name => name.Contains("ContextMenu", StringComparison.Ordinal));
        Assert.Equal(["AddExtractToContextMenu", "AddCompressToContextMenu"], contextMenuKeys);
    }

    // === Snapshot ===

    [Fact]
    public void Snapshot_SourceIgnoreFileNamesAreDeepCopied()
    {
        var settings = new Settings { SourceIgnoreFileNames = [".lhamielignore", ".gitignore"] };

        var snapshot = settings.Snapshot();
        settings.SourceIgnoreFileNames[0] = ".changed";

        Assert.Equal([".lhamielignore", ".gitignore"], snapshot.SourceIgnoreFileNames);
    }

    // ═══════════════════════════════════════════════════
    // 対応形式カタログ（圧縮 / 展開 / 展開専用）の分類
    // ═══════════════════════════════════════════════════

    /// <summary>
    /// 代表的な形式名が、圧縮カタログに期待どおり含まれる（含まれない）こと。
    /// LHA は展開のみ（圧縮は LZH 表記に統一）。照合は大文字小文字を区別する（カタログは canonical 表記を持つ）。
    /// </summary>
    [Theory]
    [InlineData("ZIP", true)]
    [InlineData("7z", true)]
    [InlineData("TAR", true)]
    [InlineData("LZH", true)]
    [InlineData("LHA", false)]
    [InlineData("RAR", false)]
    [InlineData("zip", false)]
    public void SupportedFormatCatalogs_ClassifyFormatAsExpected(string format, bool compressible)
    {
        Assert.Equal(compressible, Settings.SupportedCompressionFormats.Contains(format));
    }

    /// <summary>圧縮できる形式はすべて展開もできる。「カタログへの形式追加時の分類漏れ」を全要素で検出する。</summary>
    [Fact]
    public void SupportedFormatCatalogs_EveryCompressibleFormatIsExtractable()
    {
        var extractable = ArchiveFormatConstants.SupportedArchiveFormats
            .Select(f => f.Extension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var notExtractable = Settings.SupportedCompressionFormats.Where(f => !extractable.Contains(f));

        Assert.Empty(notExtractable);
    }

    [Fact]
    public void SupportedFormatCatalogs_DefaultCompressionFormatIsCompressible()
    {
        Assert.Contains(new Settings().CompressionFormat, Settings.SupportedCompressionFormats);
    }
}
