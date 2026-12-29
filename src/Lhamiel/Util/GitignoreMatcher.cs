using System.Text;
using System.Text.RegularExpressions;

namespace Lhamiel.Util;

/// <summary>
/// .gitignore 互換の除外パターンを評価するマッチャ。
///
/// 対応構文:
/// <list type="bullet">
///   <item><c>#</c> から始まる行はコメント（先頭の <c>\#</c> はリテラル <c>#</c> として扱う）。</item>
///   <item>空行は無視。</item>
///   <item>末尾 <c>/</c> はディレクトリのみマッチ。</item>
///   <item>先頭 <c>/</c> はソースルート直下にアンカー。先頭以外の <c>/</c> もパス相対パターンとして扱う。</item>
///   <item><c>**</c> は 0 個以上のパス区切りを含む任意マッチ（<c>foo/**/bar</c>、<c>**/foo</c>、<c>foo/**</c>）。</item>
///   <item><c>*</c> は <c>/</c> 以外の 0 文字以上、<c>?</c> は <c>/</c> 以外の 1 文字。</item>
///   <item><c>[abc]</c> 文字クラス（gitignore 仕様に従い、先頭の <c>]</c> は文字クラスメンバ扱い）。</item>
///   <item>先頭 <c>!</c> は否定（直前まで除外されていたエントリを再包含）。<c>\!</c> はリテラル。</item>
///   <item>マッチは大小区別なし（Windows ファイルシステム互換）。</item>
/// </list>
///
/// .gitignore の挙動との対応:
/// <list type="bullet">
///   <item>
///     ディレクトリのリインクルード（<c>*.xcodeproj/*</c> + <c>!*.xcodeproj/xcshareddata/</c> のような
///     「中身を潰してから一部ディレクトリを否定で取り戻す」構文）は、<c>traversalMode: true</c> で評価したときに
///     git と同じ結果になる。この経路では各エントリを「自分自身のレベル」だけで照合し、除外の推移性
///     （親が除外なら配下も除外）は呼び出し側の DFS 枝刈り（除外ディレクトリには降りない）が担保する。
///     これにより、否定で再包含されたディレクトリの配下が正しく救われる。
///   </item>
///   <item>
///     <c>traversalMode: false</c>（既定）は単一パスを推移マッチ（<c>foo</c> は <c>foo/bar</c> にも一致）で評価する
///     フラットモード。DFS で枝刈りしない単発ファイル判定向け。
///   </item>
///   <item>パス区切りは <c>/</c> に正規化済みであることを前提とする（呼び出し側で <see cref="NormalizePath"/> を使用）。</item>
/// </list>
///
/// 階層対応:
/// <c>CompileLayered</c> で複数の <c>.gitignore</c> をスコープごとに合成できる。
/// 各 layer は <c>baseRelativePath</c>（source root からの相対）を持ち、その配下のパスにのみ評価される。
/// </summary>
public sealed class GitignoreMatcher
{
    private readonly Layer[] _layers;

    /// <summary>パターンが 0 件のマッチャ（常に <c>false</c> を返す）。</summary>
    public static GitignoreMatcher Empty { get; } = new([]);

    /// <summary>このマッチャに 1 つでもパターンが含まれていれば <c>true</c>。</summary>
    public bool HasRules
    {
        get
        {
            foreach (var layer in _layers)
                if (layer.Rules.Length > 0)
                    return true;
            return false;
        }
    }

    /// <summary>
    /// このマッチャーが持つ規則で発生した正規表現タイムアウトの累計件数（診断・テスト用）。
    /// 規則オブジェクトは派生マッチャーと共有されるため、共有元で発生した件数も含む。
    /// </summary>
    internal int RegexTimeoutCount
    {
        get
        {
            var total = 0;
            foreach (var layer in _layers)
                foreach (var rule in layer.Rules)
                    total += rule.TimeoutCount;
            return total;
        }
    }

    private GitignoreMatcher(Layer[] layers)
    {
        _layers = layers;
    }

    /// <summary>
    /// 行リストから単 layer の <see cref="GitignoreMatcher"/> を構築する（source root スコープ）。
    /// コメント・空行はスキップし、構文エラーのパターンも安全側でスキップする。
    /// </summary>
    public static GitignoreMatcher Compile(IEnumerable<string> lines)
    {
        var rules = CompileRules(lines);
        return rules.Length == 0 ? Empty : new GitignoreMatcher([new Layer(string.Empty, rules)]);
    }

    /// <summary>
    /// 複数の <c>.gitignore</c> 由来 layer を合成した <see cref="GitignoreMatcher"/> を構築する。
    /// 各 layer は <c>baseRelativePath</c>（source root からの相対パス）を持ち、
    /// 評価時はその配下のパスにのみ適用される。layer の評価順は引数順（深い scope を後ろに置けば後勝ち）。
    /// </summary>
    public static GitignoreMatcher CompileLayered(IEnumerable<(string baseRelativePath, IEnumerable<string> lines)> layerSources)
    {
        var layers = new List<Layer>();
        foreach (var (basePath, lines) in layerSources)
        {
            var rules = CompileRules(lines);
            if (rules.Length == 0)
                continue;
            var normalizedBase = NormalizePath(basePath ?? string.Empty).Trim('/');
            layers.Add(new Layer(normalizedBase, rules));
        }
        return layers.Count == 0 ? Empty : new GitignoreMatcher([.. layers]);
    }

    /// <summary>
    /// 既存の <see cref="GitignoreMatcher"/> の layer をベースに、追加 layer を末尾に重ねて
    /// 新しい <see cref="GitignoreMatcher"/> を返す。base の layer が先に評価され、追加 layer が
    /// 後勝ちで評価される（gitignore のスコープ深い後勝ち仕様と整合）。
    /// <para>
    /// `ScanSourceFiles` 側で <c>.lhaignore</c> から既にコンパイル済みの matcher を保持しているケース
    /// （生 lines を持っていない経路）でも、nested <c>.gitignore</c> を後段の layer として加算するために使う。
    /// Codex P2 指摘対応: 旧実装では <c>fallbackMatcher</c> が参照されず global ルールが silent ドロップされていた。
    /// </para>
    /// </summary>
    public static GitignoreMatcher CompileLayered(
        GitignoreMatcher baseMatcher,
        IEnumerable<(string baseRelativePath, IEnumerable<string> lines)> additionalLayerSources)
    {
        ArgumentNullException.ThrowIfNull(baseMatcher);
        ArgumentNullException.ThrowIfNull(additionalLayerSources);

        var layers = new List<Layer>(baseMatcher._layers);
        foreach (var (basePath, lines) in additionalLayerSources)
        {
            var rules = CompileRules(lines);
            if (rules.Length == 0)
                continue;
            var normalizedBase = NormalizePath(basePath ?? string.Empty).Trim('/');
            layers.Add(new Layer(normalizedBase, rules));
        }
        return layers.Count == 0 ? Empty : new GitignoreMatcher([.. layers]);
    }

    private static Rule[] CompileRules(IEnumerable<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var raw in lines)
        {
            var rule = ParseLine(raw);
            if (rule is not null)
                rules.Add(rule);
        }
        return [.. rules];
    }

    /// <summary>
    /// パスをマッチャ用に <c>/</c> 区切りへ正規化する（Windows の <c>\</c> を <c>/</c> に置換）。
    /// 入力が既に <c>/</c> 区切りの場合はそのまま返す。
    /// </summary>
    public static string NormalizePath(string path) =>
        path.IndexOf('\\') >= 0 ? path.Replace('\\', '/') : path;

    /// <summary>
    /// 指定された相対パスが除外対象か判定する。
    /// </summary>
    /// <param name="relativePath">ソースルートからの相対パス（<c>/</c> 区切り推奨。先頭の <c>/</c> 不要）。</param>
    /// <param name="isDirectory">対象がディレクトリの場合は <c>true</c>。</param>
    /// <param name="singleFileMode">
    /// 単一ファイル判定用のフラグ。<c>true</c> を渡すとアンカードルール（先頭 <c>/</c> や中間 <c>/</c> を持つルール）を
    /// スキップする。<c>relativePath</c> がファイル名のみで「ルートからの相対構造」が無い場合に使う。
    /// </param>
    /// <param name="traversalMode">
    /// DFS 枝刈りと併用する走査モード。<c>true</c> のとき各エントリを「自分自身のレベル」だけで照合し、
    /// 親→子孫への推移マッチを行わない（除外の推移性は呼び出し側の DFS 枝刈りが担保する）。これにより
    /// 中間ディレクトリの否定再包含（<c>*.xcodeproj/*</c> + <c>!*.xcodeproj/xcshareddata/</c> など）が git と同じく
    /// 配下を救えるようになる。<c>false</c>（既定）は従来どおりの推移マッチ（フラットモード）。
    /// </param>
    public bool IsExcluded(string relativePath, bool isDirectory, bool singleFileMode = false, bool traversalMode = false)
    {
        if (_layers.Length == 0)
            return false;

        var normalized = NormalizePath(relativePath).TrimStart('/');
        if (normalized.Length == 0)
            return false;

        var matchOverride = MatchOverrideForTests.Value;
        var excluded = false;
        foreach (var layer in _layers)
        {
            if (!TryGetLayerLocalPath(normalized, layer.BaseRelativePath, out var localPath))
                continue;

            foreach (var rule in layer.Rules)
            {
                if (singleFileMode && rule.Anchored)
                    continue;

                if (traversalMode)
                {
                    var regexForMatch = rule.ExactPathRegex ?? rule.Regex;
                    if (rule.DirectoryOnly)
                    {
                        if (isDirectory && SafeIsMatch(rule, regexForMatch, localPath, rule.Negated, matchOverride))
                            excluded = !rule.Negated;
                    }
                    else if (SafeIsMatch(rule, regexForMatch, localPath, rule.Negated, matchOverride))
                    {
                        excluded = !rule.Negated;
                    }
                    continue;
                }

                if (rule.DirectoryOnly)
                {
                    if (isDirectory)
                    {
                        var regexToUse = rule.Negated && rule.ExactPathRegex is not null
                            ? rule.ExactPathRegex
                            : rule.Regex;
                        if (SafeIsMatch(rule, regexToUse, localPath, rule.Negated, matchOverride))
                            excluded = !rule.Negated;
                    }
                    else if (!rule.Negated)
                    {
                        var lastSlash = localPath.LastIndexOf('/');
                        if (lastSlash > 0)
                        {
                            var parentDir = localPath[..lastSlash];
                            if (SafeIsMatch(rule, rule.Regex, parentDir, negated: false, matchOverride))
                                excluded = true;
                        }
                    }
                }
                else
                {
                    if (SafeIsMatch(rule, rule.Regex, localPath, rule.Negated, matchOverride))
                        excluded = !rule.Negated;
                }
            }
        }
        return excluded;
    }

    /// <summary>
    /// <paramref name="normalized"/> が <paramref name="basePath"/> のスコープ内なら、
    /// base からの相対パスを <paramref name="localPath"/> に格納して <c>true</c> を返す。
    /// base が空文字なら無条件に <c>true</c>。
    /// </summary>
    private static bool TryGetLayerLocalPath(string normalized, string basePath, out string localPath)
    {
        if (basePath.Length == 0)
        {
            localPath = normalized;
            return true;
        }

        if (normalized.Length == basePath.Length
            && normalized.Equals(basePath, StringComparison.OrdinalIgnoreCase))
        {
            localPath = string.Empty;
            return false;
        }
        if (normalized.Length > basePath.Length
            && normalized.StartsWith(basePath, StringComparison.OrdinalIgnoreCase)
            && normalized[basePath.Length] == '/')
        {
            localPath = normalized[(basePath.Length + 1)..];
            return true;
        }

        localPath = string.Empty;
        return false;
    }

    private static Rule? ParseLine(string raw)
    {
        var line = raw.TrimEnd(' ', '\t', '\r');
        if (line.Length == 0)
            return null;

        var i = 0;

        if (line[0] == '#')
            return null;

        var negated = false;
        if (line[0] == '!')
        {
            negated = true;
            i = 1;
            if (i >= line.Length)
                return null;
        }
        else if (line[0] == '\\' && line.Length >= 2 && (line[1] == '#' || line[1] == '!'))
        {
            i = 1;
        }

        var body = line[i..];
        if (body.Length == 0)
            return null;

        var directoryOnly = false;
        if (body[^1] == '/')
        {
            directoryOnly = true;
            body = body[..^1];
            if (body.Length == 0)
                return null;
        }

        var anchored = false;
        if (body[0] == '/')
        {
            anchored = true;
            body = body[1..];
            if (body.Length == 0)
                return null;
        }
        else if (body.Contains('/'))
        {
            anchored = true;
        }

        var endsWithDoubleStar = false;
        if (body == "**")
        {
            body = string.Empty;
            endsWithDoubleStar = true;
        }
        else if (body.EndsWith("/**", StringComparison.Ordinal))
        {
            body = body[..^3];
            endsWithDoubleStar = true;
        }

        var regex = TryBuildRegex(body, anchored, endsWithDoubleStar, exactMatch: false);
        if (regex is null)
            return null;

        Regex? exactRegex = null;
        if (!endsWithDoubleStar)
        {
            exactRegex = TryBuildRegex(body, anchored, endsWithDoubleStar, exactMatch: true);
        }

        return new Rule(regex, exactRegex, negated, directoryOnly, anchored);
    }

    private static Regex? TryBuildRegex(string pattern, bool anchored, bool endsWithDoubleStar, bool exactMatch)
    {
        var sb = new StringBuilder();
        sb.Append('^');
        if (!anchored)
        {
            sb.Append("(?:.*/)?");
        }

        var i = 0;
        while (i < pattern.Length)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    var prevIsBoundary = i == 0 || pattern[i - 1] == '/';
                    var nextIsBoundary = i + 2 >= pattern.Length || pattern[i + 2] == '/';

                    if (prevIsBoundary && nextIsBoundary)
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;

                        if (i < pattern.Length && pattern[i] == '/')
                            i++;
                    }
                    else
                    {
                        sb.Append("[^/]*");
                        i += 2;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                    i++;
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else if (c == '[')
            {
                var contentStart = i + 1;
                var negated = contentStart < pattern.Length && pattern[contentStart] == '!';
                if (negated)
                    contentStart++;

                var searchFrom = (contentStart < pattern.Length && pattern[contentStart] == ']')
                    ? contentStart + 1
                    : contentStart;
                var end = -1;
                for (var j = searchFrom; j < pattern.Length; j++)
                {
                    if (pattern[j] == '\\' && j + 1 < pattern.Length)
                    {
                        j++;
                        continue;
                    }
                    if (pattern[j] == ']')
                    {
                        end = j;
                        break;
                    }
                }
                if (end < 0)
                    return null;

                var classBody = pattern[contentStart..end];

                if (negated)
                {
                    sb.Append("[^");
                    sb.Append(EscapeTrailingDash(classBody));
                    if (!classBody.Contains('/'))
                        sb.Append('/');
                    sb.Append(']');
                }
                else
                {
                    var clean = classBody.Contains('/')
                        ? classBody.Replace("/", string.Empty)
                        : classBody;
                    if (clean.Length == 0)
                    {
                        return null;
                    }

                    if (clean.Contains(']'))
                    {
                        sb.Append('[');
                        sb.Append(clean);
                        sb.Append(']');
                    }
                    else
                    {
                        sb.Append('[');
                        sb.Append(EscapeTrailingDash(clean));
                        sb.Append("-[/]]");
                    }
                }
                i = end + 1;
            }
            else if (c == '\\' && i + 1 < pattern.Length)
            {
                AppendEscaped(sb, pattern[i + 1]);
                i += 2;
            }
            else
            {
                AppendEscaped(sb, c);
                i++;
            }
        }

        if (endsWithDoubleStar)
        {
            if (pattern.Length == 0)
                sb.Append(".+$");
            else
                sb.Append("/.+$");
        }
        else if (exactMatch)
        {
            sb.Append('$');
        }
        else
        {
            sb.Append("(?:/.*)?$");
        }

        try
        {
            return new Regex(
                sb.ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// テスト専用: <see cref="SafeIsMatch"/> の照合処理を差し替えるフック。
    /// <para>
    /// 実際の正規表現タイムアウト（100ms）を CI で安定して誘発するのは難しいため、テストから
    /// <see cref="RegexMatchTimeoutException"/> を決定的に投げさせてタイムアウト時の倒し方を検証する。
    /// <see cref="AsyncLocal{T}"/> にしているのは、並列実行される他テストの照合へ影響させないため
    /// （設定したテストの実行フロー内でだけ有効）。本番コードでは常に <c>null</c>。
    /// </para>
    /// </summary>
    internal static readonly AsyncLocal<Func<Regex, string, bool>?> MatchOverrideForTests = new();

    /// <summary>
    /// <see cref="Regex.IsMatch(string)"/> を <see cref="RegexMatchTimeoutException"/> 安全に実行する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// タイムアウト時は「除外側」に倒す。除外ルール（<paramref name="negated"/>=<c>false</c>）は
    /// 一致扱い（<c>true</c>）にして対象を除外し、否定（再包含）ルール（<paramref name="negated"/>=<c>true</c>）は
    /// 不一致扱い（<c>false</c>）にして再包含を行わない。traversalMode のディレクトリ枝刈りでも同じ向きになり、
    /// 除外ディレクトリには降りない。
    /// </para>
    /// <para>
    /// 旧実装は常に「不一致」を返していたため、除外ルールのタイムアウトで除外したいファイルが黙って
    /// アーカイブへ入る（fail-open 除外漏れ）一方、否定ルールでは再包含だけ外れ、パスごとに結果が不揃いになっていた。
    /// 除外漏れは秘密ファイル等の意図しない同梱に直結するため、「含めるべきものが欠ける」側を選ぶ。
    /// 欠けた事実は Warning ログ（パターンと入力を含む）で診断できる。
    /// </para>
    /// <para>
    /// ログは規則単位で抑制する。ReDoS を起こす規則は走査中の全エントリでタイムアウトし得るため、
    /// 毎回詳細を出すと 1 エントリあたり最大 100ms の照合に加えてログ I/O が積み重なり、ログも肥大化する。
    /// 各規則の初回だけ詳細（パターン・入力・例外メッセージ）を出し、以降は件数だけを数えて
    /// 累計が 10・100・1000…（10 の累乗）に達したときに集計ログを出す。判定（除外側に倒す）は毎回同じ。
    /// 規則オブジェクトは <c>CompileLayered(baseMatcher, ...)</c>
    /// で派生したマッチャー間でも共有されるため、フォルダーごとに派生するマッチャーでも初回ログは 1 回に収まる。
    /// </para>
    /// </remarks>
    /// <param name="rule">照合中の規則。タイムアウト件数の集計先。</param>
    /// <param name="regex">照合する正規表現（規則の通常 Regex または ExactPathRegex）。</param>
    /// <param name="input">照合対象の layer 相対パス。</param>
    /// <param name="negated">呼び出し元のルールが否定（<c>!</c> 始まり）なら <c>true</c>。タイムアウト時の倒し方を決める。</param>
    /// <param name="matchOverride"><see cref="IsExcluded"/> の先頭で一度だけ読んだテスト用フック（本番は <c>null</c>）。</param>
    private static bool SafeIsMatch(Rule rule, Regex regex, string input, bool negated, Func<Regex, string, bool>? matchOverride)
    {
        try
        {
            return matchOverride is null ? regex.IsMatch(input) : matchOverride(regex, input);
        }
        catch (RegexMatchTimeoutException ex)
        {
            var fallback = !negated;
            var count = rule.RecordTimeout();
            if (count == 1)
            {
                Logger.Log(
                    $"Gitignore パターンの正規表現マッチがタイムアウトしました（ReDoS 防御）。除外側に倒します: " +
                    $"pattern='{regex}', negated={negated}, treatedAsMatch={fallback}, input='{input}', {ex.Message}" +
                    "（同じパターンの以降のタイムアウトは件数のみ集計して記録します）",
                    LogLevel.Warning);
            }
            else if (IsPowerOfTen(count))
            {
                Logger.Log(
                    $"Gitignore パターンの正規表現マッチのタイムアウトが累計 {count} 件に達しました（詳細ログは抑制中、除外側に倒しています）: " +
                    $"pattern='{regex}', negated={negated}",
                    LogLevel.Warning);
            }
            return fallback;
        }
    }

    /// <summary>
    /// タイムアウト集計ログを出す節目（10, 100, 1000, …）かどうか。初回（1）は詳細ログ側で扱う。
    /// </summary>
    internal static bool IsPowerOfTen(int count)
    {
        if (count < 10)
            return false;
        while (count % 10 == 0)
            count /= 10;
        return count == 1;
    }

    /// <summary>
    /// 正規表現メタ文字のみエスケープする。<see cref="Regex.Escape(string)"/> は string アロケが必要なので
    /// パフォーマンス・コード意図の両面で個別判定にする。
    /// </summary>
    private static void AppendEscaped(StringBuilder sb, char c)
    {
        if (c is '.' or '*' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '^' or '$' or '+' or '|' or '\\')
            sb.Append('\\');
        sb.Append(c);
    }

    /// <summary>
    /// 文字クラス本体が末尾にリテラルの <c>-</c> を持つ場合、<c>\-</c> にエスケープして返す。
    /// 後続に subtraction（<c>-[/]</c>）や <c>/</c> を連結すると、末尾 <c>-</c> が
    /// 降順レンジ（例 <c>a--[/]</c> = a→-、<c>a-/</c> = a→/）と解釈されて
    /// .NET regex パーサが <see cref="ArgumentException"/> を投げ、ルールが丸ごと破棄されて
    /// 除外漏れ（fail-open）になるのを防ぐ。既に <c>\-</c> でエスケープ済みの場合は二重化しない。
    /// </summary>
    private static string EscapeTrailingDash(string classBody)
    {
        if (classBody.Length == 0 || classBody[^1] != '-')
            return classBody;
        var backslashCount = 0;
        for (var i = classBody.Length - 2; i >= 0 && classBody[i] == '\\'; i--)
            backslashCount++;
        if (backslashCount % 2 == 1)
            return classBody;
        return classBody[..^1] + "\\-";
    }

    /// <param name="Regex">通常マッチ用の regex (末尾 <c>(?:/.*)?$</c> 付きで descendant も巻き込む)。flat 経路で使用。</param>
    /// <param name="ExactPathRegex">
    /// globstar 以外のルールで生成される、対象パスそのものだけを exact match する regex (末尾 <c>$</c> のみ、
    /// descendant を巻き込まない)。<c>traversalMode</c>（DFS 枝刈り併用）で各エントリを自身レベルだけ照合し、
    /// 親パターンの子孫への推移マッチを断つために使う。これにより git 仕様どおり、中間ディレクトリの否定再包含
    /// （<c>*.xcodeproj/*</c> + <c>!*.xcodeproj/xcshareddata/</c> 等）で配下ファイルが正しく救われる。
    /// <para>
    /// flat 経路の negated + directoryOnly でも「対象ディレクトリそのものだけ再包含」に流用する（Codex P2 指摘対応:
    /// <c>*</c> + <c>!src/</c> の allow-list 構成で、再包含された <c>src</c> 配下の <c>src/sub</c> 等が枝刈りされ続け、
    /// 配下ファイルがアーカイブに入らないようにする）。globstar（<c>foo/**</c>）は <c>/</c> を跨ぐのが正しいので
    /// 生成されず（<c>null</c>）、traversal でも通常 Regex を使う。
    /// </para>
    /// </param>
    /// <param name="Negated">否定ルール（<c>!</c> 始まり）かどうか。マッチしたエントリを再包含する。</param>
    /// <param name="DirectoryOnly">ディレクトリ限定ルール（末尾 <c>/</c>）かどうか。</param>
    /// <param name="Anchored">アンカー付きルール（先頭 <c>/</c> や中間 <c>/</c> を含む）かどうか。layer の base 基準で照合する。</param>
    private sealed record Rule(Regex Regex, Regex? ExactPathRegex, bool Negated, bool DirectoryOnly, bool Anchored)
    {
        private int _timeoutCount;

        /// <summary>タイムアウトを 1 件記録し、記録後の累計件数を返す（1 なら初回）。</summary>
        public int RecordTimeout() => Interlocked.Increment(ref _timeoutCount);

        /// <summary>これまでのタイムアウト累計件数。</summary>
        public int TimeoutCount => Volatile.Read(ref _timeoutCount);
    }

    /// <summary>
    /// 1 つの <c>.gitignore</c> ファイル（または <c>.lhaignore</c>）のスコープを表す layer。
    /// <see cref="BaseRelativePath"/> は source root からの相対パス（<c>/</c> 正規化済み・前後 <c>/</c> なし）。
    /// 空文字なら source root スコープを意味する。
    /// </summary>
    private sealed record Layer(string BaseRelativePath, Rule[] Rules);
}
