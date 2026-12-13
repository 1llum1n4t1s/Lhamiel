using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// ロケール関連のテスト。
/// 製品のロケールファイル（<c>Locales/*.axaml</c>、17言語）の整合と、ソースが参照するキーの存在を確かめる。
/// ロケールごとの検査は Theory の1行を1ロケールにして、失敗がどのロケールかを表示名で分かるようにする。
/// </summary>
public class LocaleTests(LocaleResourceFiles resources) : IClassFixture<LocaleResourceFiles>
{
    private const string Baseline = "ja_JP";

    public static TheoryData<string> LocaleNames() => new(LocaleResourceFiles.LocaleNames());

    // ═══════════════════════════════════════════════════
    // サポートするロケールの一覧と表示名
    // ═══════════════════════════════════════════════════

    [Fact]
    public void SupportedLocales_HaveNoDuplicates()
    {
        var duplicates = App.SupportedLocales.GroupBy(l => l).Where(g => g.Count() > 1).Select(g => g.Key);

        Assert.Empty(duplicates);
    }

    [Fact]
    public void LocaleDisplayNames_HaveExactlyTheSupportedLocales()
    {
        Assert.Equal(
            App.SupportedLocales.OrderBy(l => l, StringComparer.Ordinal),
            App.LocaleDisplayNames.Keys.OrderBy(l => l, StringComparer.Ordinal));
    }

    [Fact]
    public void LocaleDisplayNames_AreNotBlank()
    {
        var blank = App.LocaleDisplayNames.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key);

        Assert.Empty(blank);
    }

    [Fact]
    public void LocaleFiles_AreExactlyTheSupportedLocales()
    {
        Assert.Equal(
            App.SupportedLocales.OrderBy(l => l, StringComparer.Ordinal),
            resources.Locales.Keys.OrderBy(l => l, StringComparer.Ordinal));
    }

    // ═══════════════════════════════════════════════════
    // ロケールファイルごとの整合（1行1ロケール）
    // ═══════════════════════════════════════════════════

    [Theory]
    [MemberData(nameof(LocaleNames))]
    public void ALocaleFile_HasEveryKeyOfTheOtherLocales(string locale)
    {
        var keys = resources.Locales[locale].Entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);

        var missing = resources.AllKeys.Except(keys).Order(StringComparer.Ordinal);

        Assert.Empty(missing);
    }

    [Theory]
    [MemberData(nameof(LocaleNames))]
    public void ALocaleFile_HasNoEmptyValues(string locale)
    {
        var emptyKeys = resources.Locales[locale].Entries
            .Where(e => string.IsNullOrWhiteSpace(e.Value))
            .Select(e => e.Key);

        Assert.Empty(emptyKeys);
    }

    [Theory]
    [MemberData(nameof(LocaleNames))]
    public void ALocaleFile_HasNoDuplicateKeys(string locale)
    {
        var duplicates = resources.Locales[locale].Entries
            .GroupBy(e => e.Key)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);

        Assert.Empty(duplicates);
    }

    /// <summary>
    /// 全キーについて、ロケールの書式プレースホルダー番号の集合が基準ロケール ja_JP と一致すること。
    /// 番号が欠けると引数が表示されず、余分な番号は App.Text の string.Format で FormatException になる。
    /// キーの欠落自体は <see cref="ALocaleFile_HasEveryKeyOfTheOtherLocales"/> が検出するため、ここでは両方にあるキーだけを比べる。
    /// 書式指定子（:N0 等）はロケールごとに変えてよいので、引数番号だけを比較する。
    /// </summary>
    [Theory]
    [MemberData(nameof(LocaleNames))]
    public void ALocaleFile_HasTheSamePlaceholderIndexesAsJaJp(string locale)
    {
        var baseline = resources.Locales[Baseline].Values;

        var mismatches = resources.Locales[locale].Values
            .Where(kv => baseline.ContainsKey(kv.Key))
            .Select(kv => (kv.Key, Expected: LocalePlaceholders.IndexesOf(baseline[kv.Key]), Actual: LocalePlaceholders.IndexesOf(kv.Value)))
            .Where(x => !x.Expected.SetEquals(x.Actual))
            .Select(x => $"{x.Key}: ja_JP {{{string.Join(",", x.Expected)}}} / {locale} {{{string.Join(",", x.Actual)}}}")
            .Order(StringComparer.Ordinal);

        Assert.Empty(mismatches);
    }

    // ═══════════════════════════════════════════════════
    // 書式プレースホルダー検査が素通りしないことの確認（基準ロケール側）
    // ═══════════════════════════════════════════════════

    [Fact]
    public void JaJp_HasKeysWithPlaceholders()
    {
        var withPlaceholders = resources.Locales[Baseline].Values.Values
            .Count(v => LocalePlaceholders.IndexesOf(v).Count > 0);

        Assert.True(withPlaceholders > 0, "基準側にプレースホルダーを持つキーが 1 件もありません（抽出処理の誤り）");
    }

    [Fact]
    public void JaJp_LzhEntryTooLarge_HasThePathAndLimitPlaceholders()
    {
        // LZH 項目上限メッセージはパスと上限の 2 引数（{0}, {1}）を持つ。各ロケールの一致は上の Theory が検査する。
        Assert.Equal([0, 1], LocalePlaceholders.IndexesOf(resources.Locales[Baseline].Values["Text.Error.LzhEntryTooLarge"]));
    }

    // ═══════════════════════════════════════════════════
    // ソースから参照されるキーの存在確認
    // ═══════════════════════════════════════════════════

    // 抽出件数の下限: 正規表現やパス解決の誤りで 0 件になり、検査が素通りするのを防ぐ。
    // （2026-11 時点で C# 約 150 件・XAML 約 140 件の異なるキーを参照している）
    [Fact]
    public void CSharpSources_ReferenceEnoughLiteralTextKeysToBeChecked()
    {
        Assert.True(resources.CSharpReferences.Count >= 100,
            $"App.Text のリテラルキーの抽出件数が少なすぎます: {resources.CSharpReferences.Count}");
    }

    [Fact]
    public void XamlSources_ReferenceEnoughDynamicTextKeysToBeChecked()
    {
        Assert.True(resources.XamlReferences.Count >= 100,
            $"XAML の DynamicResource Text.* の抽出件数が少なすぎます: {resources.XamlReferences.Count}");
    }

    /// <summary>
    /// ソースの <c>App.Text("…")</c> リテラルが参照するキーが基準ロケール ja_JP.axaml に存在すること。
    /// 存在しないキーは実行時に未翻訳のキー名表示や例外になる。動的に組み立てるキー（補間・連結・三項演算子・変数）は対象外。
    /// </summary>
    [Fact]
    public void CSharpTextKeys_ExistInJaJp()
    {
        var missing = MissingFromJaJp(resources.CSharpReferences);

        Assert.Empty(missing);
    }

    /// <summary>XAML の <c>DynamicResource Text.*</c> が参照するキーが基準ロケール ja_JP.axaml に存在すること。</summary>
    [Fact]
    public void XamlTextKeys_ExistInJaJp()
    {
        var missing = MissingFromJaJp(resources.XamlReferences);

        Assert.Empty(missing);
    }

    /// <summary>
    /// 保存済みロケールが無いときの OS 言語からの判定。中国語は言語部分だけでは配列順の先頭に倒れるため、
    /// 字体（Hant / Hans）か地域で簡体・繁体を分ける。
    /// </summary>
    [Theory]
    [InlineData("zh-CN", "zh_CN")]
    [InlineData("zh-TW", "zh_TW")]
    [InlineData("zh-Hans", "zh_CN")]
    [InlineData("zh-SG", "zh_CN")]
    [InlineData("zh-Hant", "zh_TW")]
    [InlineData("zh-HK", "zh_TW")]
    [InlineData("zh-MO", "zh_TW")]
    [InlineData("ja-JP", "ja_JP")]
    [InlineData("de-AT", "de_DE")]
    [InlineData("sv-SE", "en_US")]
    public void DetectDefaultLocale_MapsTheOsCultureToASupportedLocale(string cultureName, string expected)
    {
        var detected = App.DetectDefaultLocale(new System.Globalization.CultureInfo(cultureName));

        Assert.Equal(expected, detected);
    }

    private IEnumerable<string> MissingFromJaJp(IReadOnlyDictionary<string, SortedSet<string>> references)
    {
        var jaJpKeys = resources.Locales[Baseline].Entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        return references
            .Where(kv => !jaJpKeys.Contains(kv.Key))
            .Select(kv => $"{kv.Key} ← {string.Join(", ", kv.Value)}")
            .Order(StringComparer.Ordinal);
    }
}
