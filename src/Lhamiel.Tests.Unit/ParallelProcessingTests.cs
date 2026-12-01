using System.IO.Compression;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// 複数アーカイブの並列展開・複数項目の並列圧縮 (<see cref="ArchiveProcessor.ExtractArchivesAsync"/> /
/// <see cref="ArchiveProcessor.CompressItemsAsync"/>) のテスト。実ファイルの入出力を伴う。
/// </summary>
[Collection("Sequential")]
public class ParallelProcessingTests
{
    private static readonly string[] _contentFileNames = ["file0.txt", "file1.txt", "file2.txt", "file3.txt", "file4.txt"];

    /// <summary>file0.txt〜file4.txt を持つ ZIP を <paramref name="testDir"/> に作成する。</summary>
    private static string CreateTestZipFile(string testDir, string fileName)
    {
        var zipPath = Path.Combine(testDir, $"{fileName}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        for (var i = 0; i < _contentFileNames.Length; i++)
        {
            var entry = zip.CreateEntry(_contentFileNames[i]);
            using var writer = new StreamWriter(entry.Open());
            writer.Write($"Content {i}");
        }

        return zipPath;
    }

    /// <summary>file0.txt〜file4.txt を持つフォルダーを作成する。</summary>
    private static string CreateTestFolder(string testDir, string folderName)
    {
        var folderPath = Path.Combine(testDir, folderName);
        Directory.CreateDirectory(folderPath);
        for (var i = 0; i < _contentFileNames.Length; i++)
            File.WriteAllText(Path.Combine(folderPath, _contentFileNames[i]), $"Folder content {i}");

        return folderPath;
    }

    private static string[] RelativeFiles(string root)
        => [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .Order(StringComparer.Ordinal)];

    private static string[] RelativeDirectories(string root)
        => [.. Directory.GetDirectories(root)
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal)];

    private static string[] ZipFileEntryNames(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return [.. zip.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name))
            .Select(entry => entry.Name)
            .Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task ExtractArchivesAsync_MultipleFiles_ExtractsEveryEntryIntoItsOwnFolder()
    {
        using var temp = TestDirectory.Create("ParallelProcessingTests");
        string[] zips = [CreateTestZipFile(temp.Path, "archive1"), CreateTestZipFile(temp.Path, "archive2"), CreateTestZipFile(temp.Path, "archive3")];
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(outputDir);

        var results = await ArchiveProcessor.ExtractArchivesAsync(
            zips, outputDir, outputToSameDirectory: false, progressWindow: null!,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            zips.Order(StringComparer.Ordinal),
            results.Select(r => r.SourcePath).Order(StringComparer.Ordinal));
        Assert.Equal(
            [.. new[] { "archive1", "archive2", "archive3" }
                .SelectMany(folder => _contentFileNames.Select(name => Path.Combine(folder, name)))
                .Order(StringComparer.Ordinal)],
            RelativeFiles(outputDir));
    }

    [Fact]
    public async Task ExtractArchivesAsync_EmptyList_ReturnsNoResults()
    {
        using var temp = TestDirectory.Create("ParallelProcessingTests");

        var results = await ArchiveProcessor.ExtractArchivesAsync(
            [], temp.Path, outputToSameDirectory: false, progressWindow: null!,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task ExtractArchivesAsync_WhenTokenCanceled_ThrowsOperationCanceledException()
    {
        using var temp = TestDirectory.Create("ParallelProcessingTests");
        var zipPath = CreateTestZipFile(temp.Path, "archive");
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(outputDir);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveProcessor.ExtractArchivesAsync(
                [zipPath], outputDir, outputToSameDirectory: false, progressWindow: null!,
                cancellationToken: cts.Token));
    }

    [Fact]
    public async Task ExtractArchivesAsync_TwoConcurrentBatches_EachExtractsEveryArchive()
    {
        using var temp = TestDirectory.Create("ParallelProcessingTests");
        string[] zips = [.. Enumerable.Range(0, 3).Select(i => CreateTestZipFile(temp.Path, $"archive{i}"))];
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(outputDir);

        await Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
            ArchiveProcessor.ExtractArchivesAsync(
                zips, Path.Combine(outputDir, $"batch{i}"), outputToSameDirectory: false, progressWindow: null!,
                cancellationToken: TestContext.Current.CancellationToken)));

        string[] expected = ["archive0", "archive1", "archive2"];
        Assert.Equal(expected, RelativeDirectories(Path.Combine(outputDir, "batch0")));
        Assert.Equal(expected, RelativeDirectories(Path.Combine(outputDir, "batch1")));
    }

    [Fact]
    public async Task CompressItemsAsync_MultipleFolders_CreatesOneZipPerFolderHoldingItsFiles()
    {
        using var temp = TestDirectory.Create("ParallelProcessingTests");
        string[] folders = [CreateTestFolder(temp.Path, "folder1"), CreateTestFolder(temp.Path, "folder2"), CreateTestFolder(temp.Path, "folder3")];
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(outputDir);

        var result = await ArchiveProcessor.CompressItemsAsync(
            folders, outputDir, outputToSameDirectory: false, format: "zip", progressWindow: null!,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result);
        string[] zipNames = ["folder1.zip", "folder2.zip", "folder3.zip"];
        Assert.Equal(
            zipNames,
            Directory.GetFiles(outputDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(
            zipNames.Select(_ => _contentFileNames),
            zipNames.Select(name => ZipFileEntryNames(Path.Combine(outputDir, name))));
    }

    [Fact]
    public async Task CompressItemsAsync_WhenTokenCanceled_ThrowsOperationCanceledException()
    {
        using var temp = TestDirectory.Create("ParallelProcessingTests");
        var folder = CreateTestFolder(temp.Path, "folder");
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(outputDir);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveProcessor.CompressItemsAsync(
                [folder], outputDir, outputToSameDirectory: false, format: "zip", progressWindow: null!,
                cancellationToken: cts.Token));
    }
}
