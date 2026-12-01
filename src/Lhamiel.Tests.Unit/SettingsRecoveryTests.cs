using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.SettingsTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Settings.TryRecoverFromJsonDocument"/>: <c>JsonSerializer</c> が失敗した settings.json から、
/// JsonDocument で個別プロパティを回収する二段階デコード。1 プロパティの型不整合で全設定を失わないための救済。
/// 回収した値はサニタイズ前の生の値のまま返す（サニタイズは SettingsSanitizeAfterLoadTests）。
/// </summary>
public class SettingsRecoveryTests
{
    /// <summary>回収できる前提のテスト用。null なら例外で落とす。</summary>
    private static Settings Recover(string json)
        => Settings.TryRecoverFromJsonDocument(json)
           ?? throw new InvalidOperationException($"回収できませんでした: {json}");

    // === 回収できない文書（null） ===

    [Theory]
    [InlineData("{ not json", TestDisplayName = "broken syntax")]
    [InlineData("", TestDisplayName = "empty text")]
    [InlineData("[1, 2]", TestDisplayName = "root is an array")]
    [InlineData("123", TestDisplayName = "root is a number")]
    [InlineData("\"text\"", TestDisplayName = "root is a string")]
    [InlineData("null", TestDisplayName = "root is null")]
    [InlineData("{}", TestDisplayName = "empty object")]
    [InlineData("""{"Unknown": 1}""", TestDisplayName = "only unknown keys")]
    [InlineData("""{"Theme": 5, "Check4UpdatesOnStartup": "yes"}""", TestDisplayName = "only mistyped keys")]
    [InlineData("""{"AddToContextMenu": "yes"}""", TestDisplayName = "legacy key with a wrong type")]
    public void UnrecoverableDocument_ReturnsNull(string json)
    {
        Assert.Null(Settings.TryRecoverFromJsonDocument(json));
    }

    // === 全プロパティの回収 ===

    /// <summary>JsonSerializer が読む全キーが、型どおりに回収される。キーを足したのに回収が漏れると、ここが落ちる。</summary>
    [Fact]
    public void EveryPersistedProperty_IsRecovered()
    {
        const string json = """
            {
              "Theme": "Dark", "Locale": "ja_JP", "CompressionFormat": "7z",
              "FileIconVariant": "Ice", "AppIconVariant": "Crystal",
              "ExtractionOutputDirectory": "out-x", "CompressionOutputDirectory": "out-c",
              "UpdateChannel": "prerelease", "IgnoreUpdateTag": "v9.9.9",
              "Check4UpdatesOnStartup": false,
              "AddExtractToContextMenu": true, "AddCompressToContextMenu": true,
              "ExtractionOutputToSameDirectory": true, "CompressionOutputToSameDirectory": true,
              "OpenExtractionOutputFolder": false, "CreateArchiveNameFolder": false,
              "OpenCompressionOutputFolder": false, "CompressMultipleAsOne": false,
              "IncludeHiddenAndSystemEntries": false, "VerifyAfterExtraction": false,
              "NormalizeUnicodeFileNames": false, "PropagateMarkOfTheWeb": false,
              "RespectNestedGitignore": true,
              "SourceIgnoreFileNames": [".a", ".b"],
              "LogMaxSizeMB": 42, "LogRetentionDays": 3,
              "ZipCompressionLevel": 9, "SevenZipCompressionLevel": 1,
              "LzhCompressionMethod": "lh7",
              "DirectoryStructureMode": "Flat",
              "IsPasswordProtectionEnabled": true, "PasswordMode": "Remember",
              "EncryptedCompressionPassword": "AQID"
            }
            """;
        var expected = new Settings
        {
            Theme = "Dark",
            Locale = "ja_JP",
            CompressionFormat = "7z",
            FileIconVariant = "Ice",
            AppIconVariant = "Crystal",
            ExtractionOutputDirectory = "out-x",
            CompressionOutputDirectory = "out-c",
            UpdateChannel = "prerelease",
            IgnoreUpdateTag = "v9.9.9",
            Check4UpdatesOnStartup = false,
            AddExtractToContextMenu = true,
            AddCompressToContextMenu = true,
            ExtractionOutputToSameDirectory = true,
            CompressionOutputToSameDirectory = true,
            OpenExtractionOutputFolder = false,
            CreateArchiveNameFolder = false,
            OpenCompressionOutputFolder = false,
            CompressMultipleAsOne = false,
            IncludeHiddenAndSystemEntries = false,
            VerifyAfterExtraction = false,
            NormalizeUnicodeFileNames = false,
            PropagateMarkOfTheWeb = false,
            RespectNestedGitignore = true,
            SourceIgnoreFileNames = [".a", ".b"],
            LogMaxSizeMB = 42,
            LogRetentionDays = 3,
            ZipCompressionLevel = 9,
            SevenZipCompressionLevel = 1,
            LzhCompressionMethod = "lh7",
            DirectoryStructureMode = DirectoryStructureMode.Flat,
            IsPasswordProtectionEnabled = true,
            PasswordMode = "Remember",
            EncryptedCompressionPassword = [1, 2, 3],
        };

        Assert.Equal(Describe(expected), Describe(Recover(json)));
    }

    // === 型不整合の 1 プロパティだけを飛ばし、残りは回収する ===

    /// <summary>どの JSON にも <c>"Locale": "x"</c> を添える（回収できる値が 1 件も無いと文書ごと null になるため）。</summary>
    [Theory]
    [InlineData("""{"Locale":"x","Theme":123}""", "Theme", "System", TestDisplayName = "string property holding a number")]
    [InlineData("""{"Locale":"x","Theme":null}""", "Theme", "System", TestDisplayName = "string property holding null")]
    [InlineData("""{"Locale":"x","Check4UpdatesOnStartup":"yes"}""", "Check4UpdatesOnStartup", "True", TestDisplayName = "bool property holding a string")]
    [InlineData("""{"Locale":"x","Check4UpdatesOnStartup":1}""", "Check4UpdatesOnStartup", "True", TestDisplayName = "bool property holding a number")]
    [InlineData("""{"Locale":"x","LogMaxSizeMB":"5"}""", "LogMaxSizeMB", "10", TestDisplayName = "int property holding a string")]
    [InlineData("""{"Locale":"x","LogMaxSizeMB":1.5}""", "LogMaxSizeMB", "10", TestDisplayName = "int property holding a fraction")]
    [InlineData("""{"Locale":"x","LogMaxSizeMB":3000000000}""", "LogMaxSizeMB", "10", TestDisplayName = "int property holding a number beyond Int32")]
    [InlineData("""{"Locale":"x","SourceIgnoreFileNames":".a"}""", "SourceIgnoreFileNames", ".gitignore", TestDisplayName = "array property holding a string")]
    [InlineData("""{"Locale":"x","SourceIgnoreFileNames":[".a",1]}""", "SourceIgnoreFileNames", ".gitignore", TestDisplayName = "array property with a non-string item")]
    [InlineData("""{"Locale":"x","DirectoryStructureMode":99}""", "DirectoryStructureMode", "IncludeRoot", TestDisplayName = "enum property holding an undefined number")]
    [InlineData("""{"Locale":"x","DirectoryStructureMode":"nope"}""", "DirectoryStructureMode", "IncludeRoot", TestDisplayName = "enum property holding an unknown name")]
    [InlineData("""{"Locale":"x","DirectoryStructureMode":true}""", "DirectoryStructureMode", "IncludeRoot", TestDisplayName = "enum property holding a bool")]
    [InlineData("""{"Locale":"x","EncryptedCompressionPassword":"!!not-base64"}""", "EncryptedCompressionPassword", "(null)", TestDisplayName = "ciphertext that is not Base64")]
    [InlineData("""{"Locale":"x","EncryptedCompressionPassword":123}""", "EncryptedCompressionPassword", "(null)", TestDisplayName = "ciphertext holding a number")]
    public void MistypedProperty_IsSkippedAndKeepsItsDefault(string json, string property, string expectedValue)
    {
        Assert.Equal(expectedValue, Describe(Recover(json))[property]);
    }

    [Fact]
    public void MistypedProperty_DoesNotStopOtherPropertiesFromBeingRecovered()
    {
        var recovered = Recover("""{"Theme": 123, "LzhCompressionMethod": "lh6"}""");

        Assert.Equal("lh6", recovered.LzhCompressionMethod);
    }

    // === 列挙型（名前は大文字小文字を区別せず、数値は定義済みのものだけ） ===

    [Theory]
    [InlineData("""{"DirectoryStructureMode":"flat"}""", DirectoryStructureMode.Flat, TestDisplayName = "name in lower case")]
    [InlineData("""{"DirectoryStructureMode":"ExcludeRoot"}""", DirectoryStructureMode.ExcludeRoot, TestDisplayName = "canonical name")]
    [InlineData("""{"DirectoryStructureMode":1}""", DirectoryStructureMode.ExcludeRoot, TestDisplayName = "defined number")]
    [InlineData("""{"DirectoryStructureMode":"2"}""", DirectoryStructureMode.Flat, TestDisplayName = "number as a string")]
    public void DirectoryStructureMode_IsRecovered(string json, DirectoryStructureMode expected)
    {
        Assert.Equal(expected, Recover(json).DirectoryStructureMode);
    }

    // === 旧キー ===

    /// <summary>旧キー AddToContextMenu は MigrateLegacyContextMenuSettings が新2設定へ移す。回収件数に数え、他の不整合があっても ON/OFF を失わない。</summary>
    [Fact]
    public void LegacyContextMenuKey_AloneCountsAsRecovered()
    {
        Assert.NotNull(Settings.TryRecoverFromJsonDocument("""{"AddToContextMenu": true}"""));
    }

    // === 旧 ExcludedFilePatterns（.lhaignore への移行用にキャッシュする） ===

    [Fact]
    public void LegacyPatterns_EmptyArray_IsKeptAsIntentionalNoExclusions()
    {
        var recovered = Recover("""{"Locale":"x","ExcludedFilePatterns":[]}""");

        Assert.Equal(0, recovered._legacyExcludedFilePatterns?.Count);
    }

    [Fact]
    public void LegacyPatterns_Strings_AreKept()
    {
        var recovered = Recover("""{"Locale":"x","ExcludedFilePatterns":["a.tmp","b.log"]}""");

        Assert.Equal(["a.tmp", "b.log"], recovered._legacyExcludedFilePatterns);
    }

    [Fact]
    public void LegacyPatterns_MixedWithNonStrings_KeepsOnlyTheStrings()
    {
        var recovered = Recover("""{"Locale":"x","ExcludedFilePatterns":["a.tmp",1]}""");

        Assert.Equal(["a.tmp"], recovered._legacyExcludedFilePatterns);
    }

    /// <summary>要素はあったが文字列が 1 件も無い配列は破損とみなし、回収しない（.lhaignore の既定パターンに任せる）。</summary>
    [Fact]
    public void LegacyPatterns_NoStringAtAll_IsTreatedAsCorrupt()
    {
        var recovered = Recover("""{"Locale":"x","ExcludedFilePatterns":[123,true]}""");

        Assert.Null(recovered._legacyExcludedFilePatterns);
    }

    [Fact]
    public void LegacyPatterns_NotAnArray_IsIgnored()
    {
        var recovered = Recover("""{"Locale":"x","ExcludedFilePatterns":"a.tmp"}""");

        Assert.Null(recovered._legacyExcludedFilePatterns);
    }
}
