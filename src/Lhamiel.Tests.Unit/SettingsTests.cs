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
    [Fact]
    public void InitializeLhaignore_WhenCreated_WritesLegacyPatternsAndClearsThem()
    {
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        var settings = new Settings { ExcludedFilePatternsLegacy = ["legacy.txt"] };

        Settings.InitializeLhaignore(settings, path);

        Assert.Null(settings.ExcludedFilePatternsLegacy);
        Assert.Contains("legacy.txt", File.ReadAllLines(path));
    }

    [Fact]
    public void InitializeLhaignore_WhenCreationFails_KeepsLegacyPatterns()
    {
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
    public void InitializeLhaignore_WhenFileAlreadyExists_KeepsTheFileAndLegacyPatterns()
    {
        using var temp = TestDirectory.Create("Lhamiel_settings_lhaignore");
        var path = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(path, "user-rule/");
        List<string> legacy = ["legacy.txt"];
        var settings = new Settings { ExcludedFilePatternsLegacy = legacy };

        Settings.InitializeLhaignore(settings, path);

        Assert.Same(legacy, settings.ExcludedFilePatternsLegacy);
        Assert.Equal("user-rule/", File.ReadAllText(path));
    }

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

    [Fact]
    public void Snapshot_SourceIgnoreFileNamesAreDeepCopied()
    {
        var settings = new Settings { SourceIgnoreFileNames = [".lhamielignore", ".gitignore"] };

        var snapshot = settings.Snapshot();
        settings.SourceIgnoreFileNames[0] = ".changed";

        Assert.Equal([".lhamielignore", ".gitignore"], snapshot.SourceIgnoreFileNames);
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
}
