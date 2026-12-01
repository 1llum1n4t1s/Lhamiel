using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// ArchiveCompressor のテストクラス間で共有する補助（圧縮の単位だけが使う。共有補助の TestDirectory は編集しない）。
/// </summary>
internal static class ArchiveCompressorTestSupport
{
    /// <summary>圧縮の既定設定。ユーザー設定（SettingsManager.Instance）に依存しないよう IncludeRoot を明示する。</summary>
    public static Settings IncludeRootSettings() => new() { DirectoryStructureMode = DirectoryStructureMode.IncludeRoot };

    /// <summary><paramref name="root"/> の下に、'/' 区切りの相対パスで指定したファイル（中身 "x"）を作る。</summary>
    public static void WriteFiles(string root, params string[] relativePaths)
    {
        foreach (var relativePath in relativePaths)
        {
            var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    /// <summary>スキャン結果の relativePath を '/' 区切りに揃えて並べ替える（空フォルダーの印は末尾 '/'）。</summary>
    public static string[] RelativePaths(IEnumerable<(string fullPath, string relativePath)> entries) =>
        [.. entries.Select(e => e.relativePath.Replace('\\', '/')).Order(StringComparer.Ordinal)];

    /// <summary>スキャン結果の fullPath を <paramref name="root"/> からの '/' 区切りに揃えて並べ替える。</summary>
    public static string[] FullPathsUnder(string root, IEnumerable<(string fullPath, string relativePath)> entries) =>
        [.. entries
            .Select(e => Path.GetRelativePath(root, e.fullPath).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>アーカイブ内のファイル項目（ディレクトリ以外）の格納名を '/' 区切りで並べて返す。</summary>
    public static string[] ArchiveFileNames(string archivePath, string? password = null)
    {
        using var reader = password is null
            ? new ArchiveReader(archivePath)
            : new ArchiveReader(archivePath, password, new ArchiveOption());
        return [.. reader.Items
            .Where(i => !i.IsDirectory)
            .Select(i => (i.FullName ?? string.Empty).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>アーカイブ内のディレクトリ項目の格納名を '/' 区切り・末尾 '/' なしで並べて返す。</summary>
    public static string[] ArchiveDirectoryNames(string archivePath)
    {
        using var reader = new ArchiveReader(archivePath);
        return [.. reader.Items
            .Where(i => i.IsDirectory)
            .Select(i => (i.FullName ?? string.Empty).Replace('\\', '/').TrimEnd('/'))
            .Order(StringComparer.Ordinal)];
    }
}

/// <summary>
/// Progress&lt;T&gt; と違い SynchronizationContext を介さず同期的に記録する
/// IProgress 実装（報告順序の検証用）。
/// </summary>
internal sealed class SyncRecordingProgress(Action<ProgressInfo> handler) : IProgress<ProgressInfo>
{
    public void Report(ProgressInfo value) => handler(value);
}
