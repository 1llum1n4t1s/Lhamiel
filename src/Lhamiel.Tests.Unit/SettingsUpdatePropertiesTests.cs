using System.Globalization;
using System.Text.Json;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// Settings の更新関連プロパティ（IgnoreUpdateTag / UpdateChannel / UpdateBaseUrl）の
/// SanitizeAfterLoad・JSON 読込の正規化契約のテスト。
/// 既定値とリセットは SettingsDefaultsTests に集約している。
/// </summary>
public class SettingsUpdatePropertiesTests
{
    private static Settings Sanitized(Action<Settings> arrange)
    {
        var settings = new Settings();
        arrange(settings);
        settings.SanitizeAfterLoad();
        return settings;
    }

    // === IgnoreUpdateTag ===

    [Fact]
    public void IgnoreUpdateTag_SurroundingWhitespace_IsTrimmed()
    {
        Assert.Equal("v1.2.3", Sanitized(s => s.IgnoreUpdateTag = "   v1.2.3   ").IgnoreUpdateTag);
    }

    /// <summary>settings.json に <c>"IgnoreUpdateTag": null</c> があると、System.Text.Json は non-nullable string に null を代入する（NRE 防止）。</summary>
    [Fact]
    public void IgnoreUpdateTag_JsonNull_IsNormalizedToEmpty()
    {
        var loaded = JsonSerializer.Deserialize("""{"IgnoreUpdateTag": null}""", AppJsonContext.Default.Settings);
        Assert.NotNull(loaded);

        loaded.SanitizeAfterLoad();

        Assert.Equal(string.Empty, loaded.IgnoreUpdateTag);
    }

    /// <summary>長さの境界。256 は保持、257 から破棄される off-by-one 検出。</summary>
    [Theory]
    [InlineData(256, true)]   // ぎりぎり保持
    [InlineData(257, false)]  // 一文字超過で破棄
    public void IgnoreUpdateTag_BoundaryLength_KeepsOrClears(int length, bool shouldKeep)
    {
        var tag = new string('v', length);

        Assert.Equal(shouldKeep ? tag : string.Empty, Sanitized(s => s.IgnoreUpdateTag = tag).IgnoreUpdateTag);
    }

    /// <summary>制御文字 (\0〜\x1F) を含むタグは空へ正規化される（ログインジェクション防御）。範囲の両端と、直後の空白（制御文字でない）を確かめる。</summary>
    [Theory]
    [InlineData("v1.0.166\0", "")]
    [InlineData("v1.0.166\x1F", "")]
    [InlineData("v1.0.\n166", "")]
    [InlineData("v1.0.166\x20", "v1.0.166")]
    public void IgnoreUpdateTag_ControlCharacters_ClearTheTag(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.IgnoreUpdateTag = input).IgnoreUpdateTag);
    }

    // === UpdateChannel ===

    /// <summary>未知値は release へ。大文字小文字違いは canonical な小文字へ。</summary>
    [Theory]
    [InlineData("../../../evil", "release")]
    [InlineData("", "release")]
    [InlineData("RELEASE", "release")]
    [InlineData("PreRelease", "prerelease")]
    public void UpdateChannel_IsNormalizedToCanonicalChannelOrRelease(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.UpdateChannel = input).UpdateChannel);
    }

    /// <summary>tr-TR でも UpdateChannel の比較が OrdinalIgnoreCase で動くこと（Turkish I 問題の退行検知）。</summary>
    [Fact]
    public void UpdateChannel_UnderTurkishCulture_PrereleaseIsNormalized()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

            Assert.Equal("prerelease", Sanitized(s => s.UpdateChannel = "PRERELEASE").UpdateChannel);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    // === UpdateBaseUrl（[JsonIgnore] + getter-only でハードコード固定） ===

    /// <summary>JSON 経由で書き換えられない（悪意ある攻撃者ホストへの誘導の防御）。</summary>
    [Fact]
    public void UpdateBaseUrl_JsonInjection_IsIgnored()
    {
        const string json = """{"UpdateBaseUrl": "https://evil-attacker.example.com"}""";

        var loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.Settings);

        Assert.Equal("https://lhamiel.kagayoi.com", loaded?.UpdateBaseUrl);
    }

    [Fact]
    public void UpdateBaseUrl_HasNoSetter()
    {
        var property = typeof(Settings).GetProperty(nameof(Settings.UpdateBaseUrl));

        Assert.False(property?.CanWrite);
    }
}
