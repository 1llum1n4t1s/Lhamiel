using System.Text;

namespace Lhamiel.Util;

/// <summary>
/// <c>%LocalAppData%\Lhamiel\.lhaignore</c> ファイルの読み書きを担当する。
///
/// .lhaignore は .gitignore 互換のテキストファイルで、圧縮時の除外パターンを記述する。
/// UI から追加・削除すると当ファイルが直接書き換えられる。
/// 「除外設定ファイルを開く」ボタンでユーザーが直接編集することも想定しているため、
/// 既存のコメント・空行は UI 操作で可能な限り保持する。
/// </summary>
internal static class LhaignoreFile
{
    /// <summary>.lhaignore のフルパス（<c>settings.json</c> と同じディレクトリ）。</summary>
    public static string FilePath { get; } = Path.Combine(Settings.AppDataDirectory, ".lhaignore");

    /// <summary>UI 操作で書き出すヘッダーコメント。</summary>
    public const string HeaderComment =
        "# Lhamiel 圧縮時の除外パターン (.gitignore 互換)\r\n" +
        "# - 1 行 1 パターン。# 始まりはコメント。\r\n" +
        "# - 末尾 / でディレクトリ限定 (例: node_modules/)\r\n" +
        "# - 先頭 / でソースルート相対にアンカー (例: /build)\r\n" +
        "# - *, ?, **, [abc] のグロブが使用可能 (例: *.log, **/cache, [Tt]humbs.db)\r\n" +
        "# - 先頭 ! で否定 (除外対象から再包含)\r\n" +
        "\r\n";

    /// <summary>
    /// 既定の除外パターン（ヘッダーコメント付きの完全な .lhaignore 本文）。
    /// </summary>
    public static string CreateDefaultContent()
    {
        var sb = new StringBuilder(HeaderComment);
        foreach (var p in ArchiveExtractor.IgnoredSystemFiles)
            sb.AppendLine(p);
        foreach (var p in ArchiveExtractor.IgnoredSystemDirectories)
            sb.AppendLine(p + "/");
        return sb.ToString();
    }

    /// <summary>
    /// .lhaignore が無ければ作成する。<paramref name="legacyPatterns"/> が指定されていれば
    /// その内容で初期化する（settings.json からの一回限りのマイグレーション用途）。
    /// </summary>
    /// <returns>ファイルを新規作成した場合 true。</returns>
    public static bool EnsureExists(IEnumerable<string>? legacyPatterns = null)
        => EnsureExistsAt(FilePath, legacyPatterns);

    /// <summary>
    /// <see cref="EnsureExists"/> の本体。テストから実ユーザーの .lhaignore に触れずに検証できるよう、
    /// 作成先パスを引数で受け取る（製品コードは常に <see cref="FilePath"/> を渡す）。
    /// </summary>
    /// <remarks>
    /// 作成は <see cref="AtomicFileWriter.TryCreateNew"/> で「一時ファイル → フラッシュ → 上書きしない Move」の
    /// 原子的な初回作成にする。途中で失敗しても中途半端な .lhaignore が残らず、存在確認から作成までの間に
    /// 別プロセス・外部エディタが先に作った場合はその内容を上書きせず false を返す（作成済み扱い）。
    /// それ以外の失敗は従来どおりログを残して false を返す。呼び出し側（<see cref="Settings"/> の Load）は
    /// 戻り値 true（このメソッドが作成した）のときだけ旧 ExcludedFilePatterns を捨て、false のときは
    /// 移行できていないため温存する。
    /// </remarks>
    /// <param name="filePath">作成先の .lhaignore の絶対パス。</param>
    /// <param name="legacyPatterns">旧 settings.json の ExcludedFilePatterns（移行時のみ）。</param>
    /// <returns>このメソッドがファイルを新規作成した場合 true。</returns>
    internal static bool EnsureExistsAt(string filePath, IEnumerable<string>? legacyPatterns)
    {
        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            if (File.Exists(filePath))
                return false;

            string content;
            if (legacyPatterns is null)
            {
                content = CreateDefaultContent();
            }
            else
            {
                var sb = new StringBuilder(HeaderComment);
                foreach (var p in legacyPatterns)
                {
                    var trimmed = (p ?? string.Empty).Trim();
                    if (trimmed.Length == 0)
                        continue;
                    // Codex P2 指摘対応: 旧 ExcludedFilePatterns はリテラルなパス成分名だったが、
                    // .lhaignore は gitignore 仕様で評価されるため、`*` / `?` / `[` / `]` / `\` /
                    // 先頭 `!` / 先頭 `#` を含むリテラル名はメタ文字として再解釈されてしまう。
                    // 例: 旧設定で `foo[1].txt` を除外していたユーザは、移行後 character class
                    // 扱いとなりリテラル `foo[1].txt` がマッチしなくなる。escape して仕様変更を防ぐ。
                    sb.AppendLine(EscapeGitignoreLiteral(trimmed));
                }
                content = sb.ToString();
            }
            // BOM 付き UTF-8（Encoding.UTF8 のプリアンブル）は従来の File.WriteAllText と同じ。
            // 既存ファイルがあれば上書きせず false（作成競合に負けた = 作成済み）。
            return AtomicFileWriter.TryCreateNew(filePath, content, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            LogWarning($".lhaignore の初期化に失敗しました: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 旧 ExcludedFilePatterns のリテラル文字列を gitignore で「メタ文字を含まないリテラル」と
    /// して扱われる形にエスケープする。
    /// <para>
    /// gitignore メタ文字: <c>*</c> / <c>?</c> / <c>[</c> / <c>]</c> / <c>\</c> をバックスラッシュ
    /// でエスケープ。先頭 <c>!</c>（否定）と先頭 <c>#</c>（コメント）も同様にエスケープする。
    /// パス区切り <c>/</c> はリテラルでも gitignore でも path 構造を表すので escape しない
    /// （旧 ExcludedFilePatterns は basename 想定なので通常 <c>/</c> は含まないが、含まれていた
    /// 場合はそのまま path 相対 anchored 扱いとして転写する）。
    /// </para>
    /// </summary>
    internal static string EscapeGitignoreLiteral(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;
        var sb = new StringBuilder(input.Length + 4);
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            // 先頭の '!' / '#' は gitignore で特別な意味を持つので escape
            if (i == 0 && (c == '!' || c == '#'))
            {
                sb.Append('\\');
                sb.Append(c);
                continue;
            }
            // wildcard / character class / escape 文字
            if (c is '*' or '?' or '[' or ']' or '\\')
            {
                sb.Append('\\');
                sb.Append(c);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// .lhaignore の生の行リストを返す。ファイルが無い場合は空配列。
    /// </summary>
    public static string[] ReadLines()
    {
        try
        {
            return File.Exists(FilePath) ? File.ReadAllLines(FilePath, Encoding.UTF8) : [];
        }
        catch (Exception ex)
        {
            LogWarning($".lhaignore の読み込みに失敗しました: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// UI 表示用に、コメント・空行を除いたパターン本体だけを返す。
    /// 重複・前後空白は除去するが、否定（<c>!</c> 始まり）はそのまま表示する。
    /// </summary>
    public static List<string> ReadPatterns() => ExtractPatterns(ReadLines());

    /// <summary>
    /// 行リストから UI 表示用のパターン本体だけを取り出す（コメント・空行を除き、大文字小文字を無視した重複を除く）。
    /// </summary>
    internal static List<string> ExtractPatterns(IEnumerable<string> lines)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (seen.Add(line))
                result.Add(line);
        }
        return result;
    }

    /// <summary>
    /// パターンをファイル末尾に追記する。既に同じパターンが（コメント以外で）あれば追記しない。
    /// </summary>
    public static void AppendPattern(string pattern)
    {
        var normalized = (pattern ?? string.Empty).Trim();
        if (normalized.Length == 0)
            return;

        try
        {
            EnsureExists();
            // EnsureExists 完了後はファイルが存在する前提で読み込む。読み取り直前で別プロセスが消した
            // 場合は FileNotFoundException が飛ぶが、catch で受けて Logger に警告を出すので安全側に倒す。
            var lines = File.ReadAllLines(FilePath, Encoding.UTF8);

            var updated = LinesWithPatternAppended(lines, normalized);
            if (updated is not null)
                WriteLinesAtomically(updated);
        }
        catch (Exception ex)
        {
            LogWarning($".lhaignore への追記に失敗しました: {ex.Message}");
        }
    }

    /// <summary>
    /// <paramref name="lines"/> の末尾へ <paramref name="normalizedPattern"/>（前後空白除去済み・非空）を追記した行リストを返す。
    /// コメント以外に同じパターン（大文字小文字を無視）が既にあれば追記せず <c>null</c> を返す。
    /// </summary>
    internal static List<string>? LinesWithPatternAppended(IReadOnlyList<string> lines, string normalizedPattern)
    {
        foreach (var raw in lines)
        {
            var existing = raw.Trim();
            if (existing.Length == 0 || existing[0] == '#')
                continue;
            if (string.Equals(existing, normalizedPattern, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        var updated = new List<string>(lines);
        // 末尾に空行が無ければ 1 行入れて視認性を確保（ヘッダーコメント直後を除く）
        if (updated.Count > 0 && updated[^1].Trim().Length > 0)
            updated.Add(string.Empty);
        updated.Add(normalizedPattern);
        return updated;
    }

    /// <summary>
    /// パターンに完全一致する行を削除する（コメント・空行は保持）。
    /// </summary>
    public static void RemovePattern(string pattern)
    {
        var normalized = (pattern ?? string.Empty).Trim();
        if (normalized.Length == 0 || !File.Exists(FilePath))
            return;

        try
        {
            var lines = File.ReadAllLines(FilePath, Encoding.UTF8);
            var updated = LinesWithPatternRemoved(lines, normalized);
            if (updated is not null)
                WriteLinesAtomically(updated);
        }
        catch (Exception ex)
        {
            LogWarning($".lhaignore からの削除に失敗しました: {ex.Message}");
        }
    }

    /// <summary>
    /// <paramref name="lines"/> から <paramref name="normalizedPattern"/>（前後空白除去済み・非空）に完全一致する行
    /// （大文字小文字を無視。コメント・空行は対象外）をすべて除いた行リストを返す。一致する行が無ければ <c>null</c>。
    /// </summary>
    internal static List<string>? LinesWithPatternRemoved(IEnumerable<string> lines, string normalizedPattern)
    {
        var updated = lines.ToList();
        var changed = false;
        for (var i = updated.Count - 1; i >= 0; i--)
        {
            var existing = updated[i].Trim();
            if (existing.Length == 0 || existing[0] == '#')
                continue;
            if (string.Equals(existing, normalizedPattern, StringComparison.OrdinalIgnoreCase))
            {
                updated.RemoveAt(i);
                changed = true;
            }
        }
        return changed ? updated : null;
    }

    /// <summary>
    /// .lhaignore をデフォルト内容で上書きする。
    /// </summary>
    public static void ResetToDefaults()
    {
        try
        {
            WriteAtomically(CreateDefaultContent());
        }
        catch (Exception ex)
        {
            LogWarning($".lhaignore の初期化に失敗しました: {ex.Message}");
        }
    }

    /// <summary>Warning ログを残す。Logger 未初期化などでログ自体が失敗しても呼び出し元へ伝えない。</summary>
    private static void LogWarning(string message)
    {
        try { Logger.Log(message, LogLevel.Warning); }
        catch { /* Logger 未初期化のケース */ }
    }

    /// <summary>
    /// 文字列をそのまま <c>.lhaignore</c> へ原子的に書き込む（tmp + flush + rename）。
    /// <para>
    /// 実体は settings.json と共通の <see cref="AtomicFileWriter"/>。一時ファイル名は従来どおり
    /// <c>.lhaignore.{GUID}.tmp</c> の一意名（固定 `.tmp` だと、別の UI 操作や外部エディタの保存と
    /// temp ファイルが衝突して片方の更新を潰すリスクがある）。上書き Move には settings.json と同じ
    /// LockedFileRetryPolicy を適用し、外部エディタ・AV が一瞬掴んだ程度の一時ロックでは失敗させない。
    /// エンコーディングは旧実装の <c>File.WriteAllText(..., Encoding.UTF8)</c> と同じ BOM 付き UTF-8 を維持する。
    /// </para>
    /// </summary>
    private static void WriteAtomically(string content)
    {
        Directory.CreateDirectory(Settings.AppDataDirectory);
        AtomicFileWriter.WriteAllText(FilePath, content, Encoding.UTF8);
    }

    /// <summary>
    /// 行リストを <see cref="WriteAtomically"/> 経由で <c>.lhaignore</c> に書き出す。
    /// 書込み中にプロセスが落ちても <c>.lhaignore</c> は旧内容のまま残るのでデータロスを防げる。
    /// 圧縮実行毎の読み直しと UI の追加・削除が同時に走るケースで「途中状態の空ファイル」を読まれない保証も得られる。
    /// </summary>
    private static void WriteLinesAtomically(IList<string> lines)
    {
        // 最終行にも改行を付ける（UNIX/Windows ツールとの互換性のため CRLF）
        var content = string.Join("\r\n", lines) + "\r\n";
        WriteAtomically(content);
    }
}
