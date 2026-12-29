namespace Lhamiel.Util;

/// <summary>
/// ファイルパスの検証を行うユーティリティクラス
/// </summary>
public static class PathValidator
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³"
    };

    /// <summary>
    /// ファイル名が Windows の予約デバイス名かどうかを判定する。
    /// CON.txt や CON.rules.txt のように拡張子が複数あっても、最初のドットより前を判定する。
    /// </summary>
    internal static bool IsReservedDeviceName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var fileName = Path.GetFileName(path).TrimEnd(' ', '.');
        var firstDot = fileName.IndexOf('.');
        var deviceName = firstDot >= 0 ? fileName[..firstDot] : fileName;
        return ReservedDeviceNames.Contains(deviceName);
    }

    private const int MaxPathLength = 260;
    private const string LongPathPrefix = @"\\?\";
    private const string UncLongPathPrefix = @"\\?\UNC\";

    private static readonly Lazy<HashSet<string>> ProtectedFolders = new(BuildProtectedFolders);

    private static readonly Lazy<HashSet<string>> SystemCriticalSubdirFolders = new(BuildSystemCriticalSubdirFolders);
    private static readonly Lazy<HashSet<string>> SystemCriticalExactFolders = new(BuildSystemCriticalExactFolders);

    private static HashSet<string> BuildProtectedFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specialFolders = new[]
        {
            Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.MyMusic,
            Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos
        };

        foreach (var sf in specialFolders)
        {
            var p = Environment.GetFolderPath(sf);
            if (!string.IsNullOrEmpty(p))
                folders.Add(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            var downloads = Path.Combine(userProfile, "Downloads");
            folders.Add(Path.GetFullPath(downloads).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return folders;
    }

    private static HashSet<string> BuildSystemCriticalSubdirFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var systemFolders = new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.CommonDocuments,
        };

        foreach (var sf in systemFolders)
        {
            var p = Environment.GetFolderPath(sf);
            if (!string.IsNullOrEmpty(p))
                folders.Add(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return folders;
    }

    private static HashSet<string> BuildSystemCriticalExactFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exactFolders = new[]
        {
            Environment.SpecialFolder.UserProfile,
        };

        foreach (var sf in exactFolders)
        {
            var p = Environment.GetFolderPath(sf);
            if (!string.IsNullOrEmpty(p))
                folders.Add(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return folders;
    }

    /// <summary>
    /// パスをレキシカル正規化（Path.GetFullPath）し、可能ならシンボリックリンク/ジャンクションの
    /// 実体解決（Directory.ResolveLinkTarget）も加えた候補集合を返す。
    /// `mklink /J fake desktop` 経由での保護チェック回避を防ぐため、両方を保護判定対象にする。
    /// IsProtectedDirectory / IsSystemCriticalDirectory 双方で同じ正規化を行うため、ここに集約。
    /// 過去はそれぞれが同一ロジックをコピーしており、片方だけ修正するセキュリティ不整合の温床だった。
    /// </summary>
    private static HashSet<string> ResolveNormalizedCandidates(string path)
    {
        var normalizedCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lexical = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        normalizedCandidates.Add(lexical);

        try
        {
            var resolved = Directory.ResolveLinkTarget(lexical, returnFinalTarget: true);
            if (resolved is DirectoryInfo dirInfo && !string.IsNullOrWhiteSpace(dirInfo.FullName))
            {
                normalizedCandidates.Add(dirInfo.FullName
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }
        catch
        {
        }

        return normalizedCandidates;
    }

    /// <summary>
    /// 候補パス集合を、保護フォルダ集合に対して「ドライブルート単独 / 完全一致 / サブディレクトリ」で照合する。
    /// </summary>
    /// <param name="candidates">ResolveNormalizedCandidates が返す候補集合</param>
    /// <param name="protectedSet">保護対象フォルダ集合（完全一致候補）</param>
    /// <param name="matchSubdirectories">true なら `&lt;protectedFolder&gt;\subdir` も保護対象として true を返す</param>
    internal static bool IsAnyCandidateProtected(
        HashSet<string> candidates,
        HashSet<string> protectedSet,
        bool matchSubdirectories)
    {
        foreach (var candidate in candidates)
        {
            var root = Path.GetPathRoot(candidate);
            if (string.Equals(root?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (protectedSet.Contains(candidate))
                return true;

            if (matchSubdirectories)
            {
                foreach (var protectedFolder in protectedSet)
                {
                    if (candidate.StartsWith(protectedFolder + Path.DirectorySeparatorChar,
                                             StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public static bool IsProtectedDirectory(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            var candidates = ResolveNormalizedCandidates(path);
            return IsAnyCandidateProtected(candidates, ProtectedFolders.Value, matchSubdirectories: false);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 「設定値として保存させない」レベルの強い保護判定。
    /// IsProtectedDirectory より範囲を狭め、Desktop / Documents / Downloads などの
    /// 一般的なユーザーコンテンツフォルダは許可する（出力先として正当な選択肢のため）。
    /// 主に settings.json 改竄耐性として、Windows / Program Files / System32 /
    /// ドライブルート / プロファイル根のような OS 構造を出力先設定として防ぐ用途。
    /// シンボリックリンク追跡は IsProtectedDirectory と同じ ResolveNormalizedCandidates を共有する。
    ///
    /// IsProtectedDirectory との差: サブディレクトリ一致を有効化している。
    /// `C:\Windows\System32\drivers` のような OS 内部パスを設定値として禁止するため。
    /// </summary>
    public static bool IsSystemCriticalDirectory(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            var candidates = ResolveNormalizedCandidates(path);
            if (IsAnyCandidateProtected(candidates, SystemCriticalSubdirFolders.Value, matchSubdirectories: true))
                return true;
            if (IsAnyCandidateProtected(candidates, SystemCriticalExactFolders.Value, matchSubdirectories: false))
                return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// パスが MAX_PATH (260) を超える場合に長パスプレフィックス (<c>\\?\</c>) を付与する。
    /// Windows 10 1607+ で <c>longPathAware</c> マニフェストが有効な場合、
    /// .NET の File/Directory API は自動的に長パスを扱えるが、
    /// P/Invoke や一部サードパーティライブラリ経由ではプレフィックスが必要になる場合がある。
    /// </summary>
    internal static string EnsureLongPathPrefix(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        string fullPath;
        try { fullPath = Path.GetFullPath(path); } catch { return path; }

        if (fullPath.Length < MaxPathLength)
            return path;

        if (fullPath.StartsWith(LongPathPrefix, StringComparison.Ordinal))
            return fullPath;

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return UncLongPathPrefix + fullPath[2..];

        return LongPathPrefix + fullPath;
    }
}
