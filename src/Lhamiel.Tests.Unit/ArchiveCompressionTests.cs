using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.ArchiveCompressorTestSupport;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// アーカイブ圧縮→展開の往復テスト。
/// 判定: 残す（格納名の文字コード・空フォルダーの印・更新日時が、圧縮した成果物を ArchiveExtractor が展開した結果として
/// 現れることは、実アーカイブの往復でしか証明できない。圧縮側だけの成果物の検証は CompressFilesAsyncTests が持つ）。
/// 設定は settingsOverride で固定し、グローバルな SettingsManager.Instance に依存しない。
/// </summary>
[Collection("Sequential")]
public class ArchiveCompressionTests
{
    private static Task<int> CompressAsync(IEnumerable<string> sources, string archivePath, Format format) =>
        ArchiveCompressor.CompressFilesAsync(
            sources, archivePath, format, null, TestContext.Current.CancellationToken,
            settingsOverride: IncludeRootSettings());

    private static Task ExtractAsync(string archivePath, string extractDir) =>
        ArchiveExtractor.ExtractArchive(archivePath, extractDir, null, null, false, TestContext.Current.CancellationToken);

    private static string[] FilesUnder(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(directory, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    private static string[] DirectoriesUnder(string directory) =>
        [.. Directory.GetDirectories(directory, "*", SearchOption.AllDirectories)
            .Select(d => Path.GetRelativePath(directory, d).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>複数の入力元（個別ファイル 3 つ）を圧縮し、展開後に 3 項目の内容が揃う。</summary>
    [Fact]
    public async Task ThreeFilesInZip()
    {
        using var temp = TestDirectory.Create("ArchiveCompressionTests");
        List<string> files = [];
        for (var i = 1; i <= 3; i++)
        {
            var file = Path.Combine(temp.Path, $"file{i}.txt");
            File.WriteAllText(file, $"Content {i}");
            files.Add(file);
        }
        var archivePath = Path.Combine(temp.Path, "multiple_files.zip");
        var extractDir = Path.Combine(temp.Path, "extracted");

        await CompressAsync(files, archivePath, Format.Zip);
        await ExtractAsync(archivePath, extractDir);

        Assert.Equal(["file1.txt", "file2.txt", "file3.txt"], FilesUnder(extractDir));
        Assert.Equal(
            ["Content 1", "Content 2", "Content 3"],
            new[] { 1, 2, 3 }.Select(i => File.ReadAllText(Path.Combine(extractDir, $"file{i}.txt"))));
    }

    /// <summary>日本語のフォルダー名・ファイル名が ZIP・7z・TAR で往復して保たれる（UTF-8）。</summary>
    [Theory]
    [InlineData(".zip", Format.Zip, TestDisplayName = "zip")]
    [InlineData(".7z", Format.SevenZip, TestDisplayName = "7z")]
    [InlineData(".tar", Format.Tar, TestDisplayName = "tar")]
    public async Task JapaneseNames(string extension, Format format)
    {
        using var temp = TestDirectory.Create("ArchiveCompressionTests");
        var sourceDir = Path.Combine(temp.Path, "日本語フォルダ");
        WriteFiles(sourceDir, "読んでください.txt", "設定ファイル.txt", "サブフォルダ/データ.json", "サブフォルダ/メモ帳.txt");
        var archivePath = Path.Combine(temp.Path, $"日本語テスト{extension}");
        var extractDir = Path.Combine(temp.Path, "extracted");

        await CompressAsync([sourceDir], archivePath, format);
        await ExtractAsync(archivePath, extractDir);

        Assert.Equal(
            [
                "日本語フォルダ/サブフォルダ/データ.json",
                "日本語フォルダ/サブフォルダ/メモ帳.txt",
                "日本語フォルダ/設定ファイル.txt",
                "日本語フォルダ/読んでください.txt",
            ],
            FilesUnder(extractDir));
    }

    /// <summary>空ディレクトリを含むフォルダーの往復で、空ディレクトリ（入れ子を含む）が保たれる。</summary>
    [Theory]
    [InlineData(".zip", Format.Zip, TestDisplayName = "zip")]
    [InlineData(".7z", Format.SevenZip, TestDisplayName = "7z")]
    public async Task EmptyDirectories(string extension, Format format)
    {
        using var temp = TestDirectory.Create("ArchiveCompressionTests");
        var sourceDir = Path.Combine(temp.Path, "source");
        WriteFiles(sourceDir, "HasFiles/test.txt", "root.txt");
        Directory.CreateDirectory(Path.Combine(sourceDir, "EmptyDir"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "EmptyNested", "SubEmpty"));
        var archivePath = Path.Combine(temp.Path, $"empty_dirs_test{extension}");
        var extractDir = Path.Combine(temp.Path, "extracted");

        await CompressAsync([sourceDir], archivePath, format);
        await ExtractAsync(archivePath, extractDir);

        Assert.Equal(
            ["source", "source/EmptyDir", "source/EmptyNested", "source/EmptyNested/SubEmpty", "source/HasFiles"],
            DirectoriesUnder(extractDir));
        Assert.Equal(["source/HasFiles/test.txt", "source/root.txt"], FilesUnder(extractDir));
    }

    /// <summary>
    /// 空ディレクトリのタイムスタンプが往復で保たれる。空ディレクトリは共有の空マーカーディレクトリ経由で追加されるため、
    /// Add 直前のタイムスタンプコピー (TryCopyDirectoryTimestamps) が無いと全て圧縮実行時刻になる。
    /// ディレクトリごとに異なる時刻を設定し、マーカー使い回しでも各値が保たれることを確かめる。
    /// </summary>
    [Fact]
    public async Task EmptyDirectoriesWithDifferentTimestamps()
    {
        using var temp = TestDirectory.Create("ArchiveCompressionTests");
        var sourceDir = Path.Combine(temp.Path, "source");
        var dirA = Path.Combine(sourceDir, "EmptyA");
        var dirB = Path.Combine(sourceDir, "EmptyB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        WriteFiles(sourceDir, "root.txt"); // 空ディレクトリ以外も混在させる
        var timeA = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var timeB = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(dirA, timeA);
        Directory.SetLastWriteTimeUtc(dirB, timeB);
        var archivePath = Path.Combine(temp.Path, "empty_dir_times.7z");
        var extractDir = Path.Combine(temp.Path, "extracted");

        await CompressAsync([sourceDir], archivePath, Format.SevenZip);
        await ExtractAsync(archivePath, extractDir);

        var actualA = Directory.GetLastWriteTimeUtc(Path.Combine(extractDir, "source", "EmptyA"));
        var actualB = Directory.GetLastWriteTimeUtc(Path.Combine(extractDir, "source", "EmptyB"));
        Assert.InRange(actualA, timeA.AddSeconds(-3), timeA.AddSeconds(3));
        Assert.InRange(actualB, timeB.AddSeconds(-3), timeB.AddSeconds(3));
    }
}
