using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.SettingsTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// Settings の既定値、ResetToDefaults の網羅、旧 ExcludedFilePatterns の保持。
/// 既定値の正本はここにだけ書く（SanitizeAfterLoad・回収・パスワードの各テストは既定値を再確認しない）。
/// </summary>
public class SettingsDefaultsTests
{
    /// <summary>公開プロパティをすべて並べる。プロパティを足すと、このテストが落ちて既定値の決定を促す。</summary>
    private static Dictionary<string, string> ExpectedDefaults()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        return new Dictionary<string, string>
        {
            ["Theme"] = "System",
            ["Locale"] = "",
            ["CompressionFormat"] = "ZIP",
            ["FileIconVariant"] = "Classic",
            ["AppIconVariant"] = "Classic",
            ["ExtractionOutputDirectory"] = desktop,
            ["CompressionOutputDirectory"] = desktop,
            ["ExtractionOutputToSameDirectory"] = "False",
            ["CompressionOutputToSameDirectory"] = "False",
            ["UpdateBaseUrl"] = "https://lhamiel.kagayoi.com",
            ["UpdateChannel"] = "release",
            ["Check4UpdatesOnStartup"] = "True",
            ["AddExtractToContextMenu"] = "False",
            ["AddCompressToContextMenu"] = "False",
            ["IgnoreUpdateTag"] = "",
            ["OpenExtractionOutputFolder"] = "True",
            ["CreateArchiveNameFolder"] = "True",
            ["OpenCompressionOutputFolder"] = "True",
            ["CompressMultipleAsOne"] = "True",
            ["DirectoryStructureMode"] = "IncludeRoot",
            ["IncludeHiddenAndSystemEntries"] = "True",
            ["LogMaxSizeMB"] = "10",
            ["LogRetentionDays"] = "7",
            ["ZipCompressionLevel"] = "5",
            ["SevenZipCompressionLevel"] = "5",
            ["LzhCompressionMethod"] = "LH5",
            ["VerifyAfterExtraction"] = "True",
            ["NormalizeUnicodeFileNames"] = "True",
            ["PropagateMarkOfTheWeb"] = "True",
            ["RespectNestedGitignore"] = "False",
            ["SourceIgnoreFileNames"] = ".gitignore",
            ["IsPasswordProtectionEnabled"] = "False",
            ["PasswordMode"] = "PromptEachTime",
            ["EncryptedCompressionPassword"] = "(null)",
            ["EncryptFileNames"] = "True",
        };
    }

    [Fact]
    public void NewSettings_HasTheDocumentedDefaults()
    {
        Assert.Equal(ExpectedDefaults(), Describe(new Settings()));
    }

    /// <summary>
    /// 全プロパティを既定値と違う値にしてからリセットし、新規インスタンスと同じに戻ること。
    /// v1.0.160 で導入 → 同 ver 取り下げ → 再リリースで再導入した際の、ResetToDefaults の漏れ修正の回帰もここで検出する。
    /// </summary>
    [Fact]
    public void ResetToDefaults_AfterChangingEveryProperty_EqualsNewSettings()
    {
        var settings = new Settings();
        ChangeEveryProperty(settings);

        settings.ResetToDefaults();

        Assert.Equal(Describe(new Settings()), Describe(settings));
    }

    [Fact]
    public void ExcludedFilePatternsLegacy_EmptyArrayIsPreserved()
    {
        // 旧 settings.json で `ExcludedFilePatterns: []` (意図的に空) を持つユーザーが
        // アップグレードした際、空配列が null 扱いされてデフォルト除外パターンに置き換わると
        // 「ユーザーが意図的に除外なし」設定を壊してしまうので、setter は空配列も保持する。
        // (Codex P1 指摘の回帰テスト)
        var settings = new Settings { ExcludedFilePatternsLegacy = [] };

        Assert.Equal(0, settings._legacyExcludedFilePatterns?.Count);
    }
}
