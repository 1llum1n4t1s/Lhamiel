namespace Lhamiel.Util;

/// <summary>
/// 競合解決で使う番号付き名前（name_1.ext、name_2.ext …）の割り当て。
/// 予約名は区切りを <c>/</c> にそろえ、親フォルダーの接頭辞も含めて大文字小文字を区別せず照合する。
/// </summary>
internal static class ConflictNameResolver
{
    /// <summary>指定パスとそのフォルダー接頭辞を含む予約名集合を作る。</summary>
    internal static HashSet<string> CreateReservedSet(IEnumerable<string> paths)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
            Reserve(reserved, path);
        return reserved;
    }

    private static void Reserve(HashSet<string> reserved, string path)
    {
        for (var name = Normalize(path); name.Length > 0; name = name[..Math.Max(0, name.LastIndexOf('/'))])
            reserved.Add(name);
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

    /// <summary>
    /// 予約名と重ならない番号付きの名前を割り当てて予約する。フォルダー部分と末尾の区切りは保つ。
    /// </summary>
    /// <param name="path">元の名前（相対パスまたは絶対パス）。</param>
    /// <param name="reserved">予約名・割当済みの名前。</param>
    /// <param name="exists">予約名以外で使用中かどうか（展開先の実在など）。</param>
    internal static string AllocateNumbered(string path, HashSet<string> reserved, Func<string, bool>? exists = null)
    {
        var body = path.TrimEnd('/', '\\');
        var cut = body.LastIndexOfAny(['/', '\\']) + 1;
        var (stem, extension) = ArchiveCompressor.SplitStemAndExtension(body[cut..]);
        for (var number = 1; ; number++)
        {
            var candidate = $"{body[..cut]}{stem}_{number}{extension}{path[body.Length..]}";
            if (reserved.Contains(Normalize(candidate)) || exists?.Invoke(candidate) == true)
                continue;
            Reserve(reserved, candidate);
            return candidate;
        }
    }

    /// <summary>
    /// 走査結果の競合エントリを、選択されたエントリで置き換える。同じ名前で複数選ばれた分は番号を付ける。
    /// </summary>
    internal static List<(string fullPath, string relativePath)> MergeCompressionSelection(
        IReadOnlyList<(string fullPath, string relativePath)> scanned,
        IReadOnlyList<Models.FileConflictGroup> conflicts,
        IReadOnlyList<(string fullPath, string relativePath)> selected)
    {
        var conflicting = new HashSet<string>(
            conflicts.SelectMany(g => g.Entries.Select(e => $"{e.FullPath}|{e.RelativePath}")),
            StringComparer.OrdinalIgnoreCase);
        var result = scanned.Where(f => !conflicting.Contains($"{f.fullPath}|{f.relativePath}")).ToList();

        var reserved = CreateReservedSet(result.Select(f => f.relativePath)
            .Concat(conflicts.Select(g => g.ConflictingName)));
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fullPath, relativePath) in selected)
            result.Add((fullPath, assigned.Add(relativePath) ? relativePath : AllocateNumbered(relativePath, reserved)));
        return result;
    }

    /// <summary>
    /// ほかの項目のフォルダー名と同じ名前のファイルに番号を付ける。
    /// 同じ名前がファイルとフォルダーの両方になる書庫は、Windows でそのまま展開できないため。
    /// </summary>
    internal static List<(string fullPath, string relativePath)> NumberFilesNamedLikeFolders(
        List<(string fullPath, string relativePath)> files)
    {
        static bool IsFolder(string path) => path.EndsWith('/') || path.EndsWith('\\');

        var folders = CreateReservedSet(files.Select(f =>
            IsFolder(f.relativePath) ? f.relativePath : Path.GetDirectoryName(f.relativePath) ?? ""));
        bool Clashes(string path) => !IsFolder(path) && folders.Contains(Normalize(path));
        if (!files.Exists(f => Clashes(f.relativePath)))
            return files;

        var reserved = CreateReservedSet(files.Select(f => f.relativePath));
        return files.ConvertAll(f => Clashes(f.relativePath)
            ? (f.fullPath, AllocateNumbered(f.relativePath, reserved))
            : f);
    }

    /// <summary>
    /// 展開の競合ごとの配置名を決める。値が <c>null</c> なら書庫側を置かず既存を残す。
    /// </summary>
    /// <param name="conflicts">各グループの 1 件目が書庫側、2 件目が既存側。</param>
    /// <param name="selected">ダイアログで選ばれた側の fullPath。</param>
    /// <param name="keyOf">競合を配置表のキーへ変換する。</param>
    /// <param name="reserved">展開ツリー内の全相対パス。</param>
    /// <param name="exists">展開先に実在するか（キーを受け取る）。</param>
    internal static Dictionary<string, string?> PlanExtraction(
        IReadOnlyList<Models.FileConflictGroup> conflicts,
        IEnumerable<string> selected,
        Func<Models.FileConflictGroup, string> keyOf,
        HashSet<string> reserved,
        Func<string, bool> exists)
    {
        var chosen = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        var placements = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var conflict in conflicts)
        {
            var incoming = conflict.Entries[0].FullPath;
            var existing = conflict.Entries[1].FullPath;
            var key = keyOf(conflict);
            if (!chosen.Contains(incoming))
                placements[key] = null;
            else if (!chosen.Contains(existing))
                placements[key] = key;
            else
                placements[key] = AllocateNumbered(key.Length > 0 ? key : conflict.ConflictingName, reserved, exists);
        }
        return placements;
    }
}
