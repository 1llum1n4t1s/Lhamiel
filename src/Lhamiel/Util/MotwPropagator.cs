using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security;
namespace Lhamiel.Util;

/// <summary>
/// Mark of the Web (MotW) をアーカイブから展開ファイルに伝播する。
/// 元アーカイブの Zone.Identifier ADS を読み取り、展開先ファイルに書き込む。
/// </summary>
internal static class MotwPropagator
{
    private const string ZoneIdentifierSuffix = ":Zone.Identifier";

    /// <summary>
    /// 元アーカイブの Zone.Identifier を読み取る。存在しない場合は null を返す。
    /// </summary>
    internal static string? ReadZoneIdentifier(string archivePath)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;

        var adsPath = PathValidator.EnsureLongPathPrefix(archivePath) + ZoneIdentifierSuffix;
        try
        {
            if (!File.Exists(adsPath))
                return null;

            var content = File.ReadAllText(adsPath);
            return string.IsNullOrWhiteSpace(content) ? null : content;
        }
        catch (Exception ex)
        {
            Logger.Log($"Zone.Identifier の読み取りに失敗: {archivePath} - {ex.Message}", LogLevel.Warning);
            return null;
        }
    }

    /// <summary>
    /// 展開先ディレクトリ内の全ファイルに Zone.Identifier を書き込む。
    /// 大量ファイル（数千〜数万）の展開で逐次実行すると遅いため、
    /// ProcessorCount に応じた並列度で並列書き込みする。
    /// </summary>
    internal static void PropagateToDirectory(string directoryPath, string zoneIdentifierContent, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directoryPath))
            return;

        var files = new List<string>();
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        var stack = new Stack<string>();
        stack.Push(directoryPath);
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    continue;

                var entries = new FileSystemEnumerable<(string Path, bool IsDirectory, FileAttributes Attributes)>(current,
                    static (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.IsDirectory, entry.Attributes), enumOpts);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ArchiveCompressor.IsExcludedReparseEntry(entry.Path, entry.Attributes, File.GetAttributes))
                        continue;
                    if (entry.IsDirectory)
                        stack.Push(entry.Path);
                    else
                        files.Add(entry.Path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Logger.Log($"MotW 伝播の列挙中にエラー (スキップ): {current} - {ex.Message}", LogLevel.Warning);
            }
        }

        if (files.Count == 0)
            return;

        var maxParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
        var propagatedCount = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxParallelism,
        };

        try
        {
            Parallel.ForEach(files, options, filePath =>
            {
                if (TryWriteZoneIdentifier(filePath, zoneIdentifierContent))
                    Interlocked.Increment(ref propagatedCount);
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (AggregateException aex) when (aex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (propagatedCount > 0)
            Logger.Log($"MotW 伝播完了: {propagatedCount} ファイルに Zone.Identifier を付与 ({directoryPath})");
    }

    /// <summary>
    /// 単一ファイルに Zone.Identifier を書き込む。
    /// </summary>
    internal static bool TryWriteZoneIdentifier(string filePath, string zoneIdentifierContent)
    {
        try
        {
            var attributes = File.GetAttributes(filePath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            var adsPath = PathValidator.EnsureLongPathPrefix(filePath) + ZoneIdentifierSuffix;
            var created = File.GetCreationTimeUtc(filePath);
            var modified = File.GetLastWriteTimeUtc(filePath);
            try
            {
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
                LockedFileRetryPolicy.Execute(() => File.WriteAllText(adsPath, zoneIdentifierContent), filePath);
            }
            finally
            {
                TryRestore(filePath, () =>
                {
                    if (File.GetCreationTimeUtc(filePath) != created)
                        File.SetCreationTimeUtc(filePath, created);
                    if (File.GetLastWriteTimeUtc(filePath) != modified)
                        File.SetLastWriteTimeUtc(filePath, modified);
                });
                TryRestore(filePath, () =>
                {
                    if (File.GetAttributes(filePath) != attributes)
                        File.SetAttributes(filePath, attributes);
                });
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"Zone.Identifier の書き込みに失敗: {filePath} - {ex.Message}", LogLevel.Warning);
            return false;
        }
    }

    private static void TryRestore(string filePath, Action restore)
    {
        try { LockedFileRetryPolicy.Execute(restore, filePath); }
        catch (Exception ex)
        {
            Logger.Log($"Zone.Identifier 書き込み後の日時・属性の復元に失敗: {filePath} - {ex.Message}", LogLevel.Warning);
        }
    }
}
