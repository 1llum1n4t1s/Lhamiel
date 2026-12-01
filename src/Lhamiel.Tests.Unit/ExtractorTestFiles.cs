using System.IO.Compression;
using Lhamiel.Util;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// クラス単位のウォームアップ。7z.dll の初回ロードは数百 ミリ秒かかり、最初に archive を開くテストだけが払ってしまう。
/// どのテストが最初でもよいよう、テストの前にここで 1 回払う。リトライ待機を測るテストが初回ロードに巻き込まれることも防ぐ。
/// </summary>
public sealed class ExtractorNativeWarmup
{
    public ExtractorNativeWarmup()
    {
        using var temp = TestDirectory.Create("ExtractorWarmup");
        var zip = ExtractorTestFiles.Zip(Path.Combine(temp.Path, "warm.zip"), ("warm.txt", "warm"));
        ArchiveExtractor.GetArchiveStructureInfo(zip);
    }
}

/// <summary>
/// ファイルを排他で開いて、指定時間だけ保持してから手放す（圧縮直後の自プロセスロックや Defender の瞬間ロックの擬装）。
/// 手放す前に <see cref="Dispose"/> されても、テストの失敗でハンドルが残らない。
/// </summary>
internal sealed class ExtractorBriefLock : IDisposable
{
    private readonly FileStream _holder;

    /// <summary>ロックを手放したときに完了する。</summary>
    public Task Released { get; }

    public ExtractorBriefLock(string path, int holdMilliseconds)
    {
        _holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Released = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(holdMilliseconds, CancellationToken.None);
            }
            finally
            {
                _holder.Dispose();
            }
        });
    }

    public void Dispose() => _holder.Dispose();
}

/// <summary>
/// 展開系テスト（ArchiveExtractor・MotwPropagator ほか）が共有する、ZIP の作成とフォルダー木の書き出し。
/// </summary>
internal static class ExtractorTestFiles
{
    /// <summary>
    /// ZIP を作る。名前が <c>/</c> で終わるエントリはディレクトリエントリになる（内容は無視する）。
    /// </summary>
    public static string Zip(string zipPath, params (string Name, string Content)[] entries)
    {
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            if (name.EndsWith('/'))
                continue;
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
        return zipPath;
    }

    /// <summary>親フォルダーを作ってからテキストを書く。</summary>
    public static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// フォルダー木を 1 本の一覧にする（比較用）。ディレクトリは <c>名前/</c>、ファイルは <c>名前=内容</c>、
    /// リパースポイントは <c>名前@</c> で中へ入らない。順序は序数比較。
    /// </summary>
    public static string[] Snapshot(string root)
    {
        var lines = new List<string>();
        Collect(root, root, lines);
        lines.Sort(StringComparer.Ordinal);
        return [.. lines];
    }

    private static void Collect(string root, string directory, List<string> lines)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                lines.Add(relative + "@");
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                lines.Add(relative + "/");
                Collect(root, entry, lines);
            }
            else
            {
                lines.Add(relative + "=" + File.ReadAllText(entry));
            }
        }
    }
}
