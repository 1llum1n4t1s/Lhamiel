using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 書式項目 <c>{n}</c> / <c>{n,幅}</c> / <c>{n:書式}</c> の引数番号の取り出し（ロケール文言の検査用）。
/// </summary>
internal static class LocalePlaceholders
{
    private static readonly Regex _formatItemPattern =
        new(@"\{(\d+)(?:\s*,\s*-?\d+)?(?::[^{}]*)?\}", RegexOptions.CultureInvariant);

    /// <summary>
    /// ローカライズ値に含まれる書式項目の引数番号の集合を返す。
    /// エスケープされた波括弧 <c>{{</c> / <c>}}</c> は事前に取り除いてから照合する。
    /// </summary>
    internal static SortedSet<int> IndexesOf(string value)
    {
        var unescaped = value.Replace("{{", string.Empty, StringComparison.Ordinal)
            .Replace("}}", string.Empty, StringComparison.Ordinal);
        return new SortedSet<int>(_formatItemPattern.Matches(unescaped)
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
    }
}

/// <summary>
/// テスト出力へコピーした製品のロケール axaml（<c>Locales</c>）を1回だけ読み、各テストへ読み取り専用で渡す。
/// 製品ソースが参照するローカライズキー（<c>App.Text("…")</c> と <c>{DynamicResource Text.*}</c>）の収集もここで1回だけ行う。
/// </summary>
public sealed class LocaleResourceFiles : IAsyncLifetime
{
    private static readonly XNamespace _xamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>C# の <c>App.Text("…")</c> の第 1 引数が文字列リテラルの呼び出し。補間・連結・変数で組み立てるキーは対象外。</summary>
    private static readonly Regex _appTextLiteralPattern =
        new(@"\bApp\.Text\(\s*""((?:[^""\\]|\\.)+)""", RegexOptions.CultureInvariant);

    /// <summary>XAML の <c>{DynamicResource Text.*}</c>（<c>ResourceKey=</c> 指定を含む）参照。</summary>
    private static readonly Regex _xamlDynamicTextPattern =
        new(@"\{DynamicResource\s+(?:ResourceKey\s*=\s*)?(Text\.[^\s},]+)", RegexOptions.CultureInvariant);

    /// <summary>ロケール名（ファイル名の拡張子なし）→ 読み込んだ内容。</summary>
    internal IReadOnlyDictionary<string, LocaleFile> Locales { get; private set; } = new Dictionary<string, LocaleFile>();

    /// <summary>すべてのロケールファイルのキーの和集合。</summary>
    internal IReadOnlySet<string> AllKeys { get; private set; } = new HashSet<string>();

    /// <summary>キー → 参照元ファイル名（C# の <c>App.Text</c> リテラル。キーは "Text." 付き）。</summary>
    internal IReadOnlyDictionary<string, SortedSet<string>> CSharpReferences { get; private set; }
        = new Dictionary<string, SortedSet<string>>();

    /// <summary>キー → 参照元ファイル名（XAML の <c>DynamicResource Text.*</c>）。</summary>
    internal IReadOnlyDictionary<string, SortedSet<string>> XamlReferences { get; private set; }
        = new Dictionary<string, SortedSet<string>>();

    /// <summary>製品プロジェクトのソースディレクトリ（src/Lhamiel）。</summary>
    internal string ProductDirectory { get; private set; } = "";

    /// <summary>ロケールファイルのディレクトリ。テスト出力へコピーした製品のファイルを読む。</summary>
    internal static string LocalesDirectory
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "Locales");
            return Directory.Exists(dir) ? dir : throw new DirectoryNotFoundException("Locales ディレクトリが見つかりません");
        }
    }

    /// <summary>ロケールファイルのロケール名（ファイル名の拡張子なし）を並べて返す。テストデータの列挙用。</summary>
    internal static string[] LocaleNames() => Directory.GetFiles(LocalesDirectory, "*.axaml")
        .Select(f => Path.GetFileNameWithoutExtension(f))
        .Order(StringComparer.Ordinal)
        .ToArray();

    public ValueTask InitializeAsync()
    {
        var locales = new Dictionary<string, LocaleFile>(StringComparer.Ordinal);
        foreach (var name in LocaleNames())
            locales[name] = LocaleFile.Load(Path.Combine(LocalesDirectory, name + ".axaml"));
        Locales = locales;
        AllKeys = locales.Values.SelectMany(l => l.Entries.Select(e => e.Key)).ToHashSet(StringComparer.Ordinal);

        var productDir = Path.Combine(GetRepositoryRoot(), "src", "Lhamiel");
        ProductDirectory = productDir;
        var localesSourceDir = Path.Combine(productDir, "Resources", "Locales") + Path.DirectorySeparatorChar;
        CSharpReferences = CollectReferences(productDir, "*.cs", _appTextLiteralPattern, keyPrefix: "Text.", excludedDir: null);
        XamlReferences = CollectReferences(productDir, "*.axaml", _xamlDynamicTextPattern, keyPrefix: "", excludedDir: localesSourceDir);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static Dictionary<string, SortedSet<string>> CollectReferences(
        string productDir, string searchPattern, Regex pattern, string keyPrefix, string? excludedDir)
    {
        var references = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var file in EnumerateProductSources(productDir, searchPattern))
        {
            if (excludedDir != null && file.StartsWith(excludedDir, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (Match m in pattern.Matches(File.ReadAllText(file)))
            {
                var key = keyPrefix + m.Groups[1].Value;
                if (!references.TryGetValue(key, out var set))
                    references[key] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add(Path.GetFileName(file));
            }
        }

        return references;
    }

    /// <summary>製品プロジェクト配下のソースファイルを列挙する（bin / obj の生成物は除外）。</summary>
    private static IEnumerable<string> EnumerateProductSources(string productDir, string searchPattern)
    {
        var excludedDirs = new[]
        {
            Path.Combine(productDir, "bin") + Path.DirectorySeparatorChar,
            Path.Combine(productDir, "obj") + Path.DirectorySeparatorChar,
        };
        return Directory.EnumerateFiles(productDir, searchPattern, SearchOption.AllDirectories)
            .Where(f => !excludedDirs.Any(d => f.StartsWith(d, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f, StringComparer.Ordinal);
    }

    /// <summary>
    /// リポジトリルート（Lhamiel.slnx と src/Lhamiel/Lhamiel.csproj を持つディレクトリ）を求める。
    /// テストは --artifacts-path 等でリポジトリ外の出力先から実行されることがあるため、
    /// まずコンパイル時のこのソースファイルの位置（CallerFilePath）から上方向に探し、
    /// PathMap 等でその位置が実在しない場合はテスト出力先と作業ディレクトリから探す。
    /// 見つからなければ例外で失敗させる（スキップはしない）。
    /// </summary>
    private static string GetRepositoryRoot([CallerFilePath] string sourceFilePath = "")
    {
        var starts = new[]
        {
            string.IsNullOrEmpty(sourceFilePath) ? null : Path.GetDirectoryName(sourceFilePath),
            AppContext.BaseDirectory,
            Environment.CurrentDirectory,
        };
        foreach (var start in starts)
        {
            if (string.IsNullOrEmpty(start) || !Directory.Exists(start))
                continue;
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Lhamiel.slnx"))
                    && File.Exists(Path.Combine(dir.FullName, "src", "Lhamiel", "Lhamiel.csproj")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException(
            $"リポジトリルート（Lhamiel.slnx）が見つかりません。source={sourceFilePath}, base={AppContext.BaseDirectory}, cwd={Environment.CurrentDirectory}");
    }

    /// <summary>1つのロケール axaml の x:Key と値（出現順。重複キーもそのまま持つ）。</summary>
    internal sealed class LocaleFile
    {
        private LocaleFile(KeyValuePair<string, string>[] entries)
        {
            Entries = entries;
            Values = entries.GroupBy(e => e.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);
        }

        /// <summary>出現順の x:Key と値。重複キーもそのまま持つ。</summary>
        internal IReadOnlyList<KeyValuePair<string, string>> Entries { get; }

        /// <summary>キー → 値（重複キーは後勝ち）。</summary>
        internal IReadOnlyDictionary<string, string> Values { get; }

        internal static LocaleFile Load(string axamlPath) => new(
            XDocument.Load(axamlPath).Descendants()
                .Select(e => (Key: e.Attribute(_xamlNamespace + "Key")?.Value, e.Value))
                .Where(e => e.Key != null)
                .Select(e => new KeyValuePair<string, string>(e.Key!, e.Value))
                .ToArray());
    }
}
