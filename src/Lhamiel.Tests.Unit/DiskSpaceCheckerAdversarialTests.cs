using System.IO.Compression;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// DiskSpaceChecker の嫌がらせテスト。容量の取得失敗は 0 や -1 の安全側へ倒し、空き容量が不明なまま続行しないことを確かめる。
/// <para>
/// 未テスト: StartPeriodicCheck（10 秒間隔の待機・静的な GetAvailableSpace に依存し、時計を差し替える口がない）と、
/// EnsureDiskSpaceAsync の親ウィンドウありの経路（Avalonia のダイアログが要る）。
/// </para>
/// </summary>
public class DiskSpaceCheckerAdversarialTests
{
    /// <summary>サイズ不明の項目があっても、判明分がこの値以上ならその値を返す閾値（100 MiB）。</summary>
    private const long MinFreeSpaceThresholdBytes = 100L * 1024 * 1024;

    private static string SizedFile(string directory, string name, long length)
    {
        var path = Path.Combine(directory, name);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        stream.SetLength(length);
        return path;
    }

    private static string MissingFile(string directory) => Path.Combine(directory, $"missing-{Guid.NewGuid():N}.txt");

    [Fact]
    public void GetAvailableSpace_AnEmptyPath()
    {
        Assert.Equal(0, DiskSpaceChecker.GetAvailableSpace(""));
    }

    [Fact]
    public void GetAvailableSpace_ADriveThatDoesNotExist()
    {
        var inUse = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        char? unused = null;
        for (var c = 'Z'; c >= 'D'; c--)
        {
            if (!inUse.Contains(c))
            {
                unused = c;
                break;
            }
        }
        Assert.SkipWhen(unused is null, "未使用のドライブ文字が無い");

        Assert.Equal(0, DiskSpaceChecker.GetAvailableSpace($"{unused}:\\NonExistent\\Path"));
    }

    [Fact]
    public void GetAvailableSpace_ThePathOfAnExistingFolder()
    {
        Assert.True(DiskSpaceChecker.GetAvailableSpace(Path.GetTempPath()) > 0);
    }

    [Fact]
    public void GetTotalFileSize_AnEmptyList()
    {
        Assert.Equal(0, DiskSpaceChecker.GetTotalFileSize([]));
    }

    [Fact]
    public void GetTotalFileSize_KnownSizeJustBelowTheFloorAndAMissingFile()
    {
        using var temp = TestDirectory.Create("TotalSizeBelowFloor");
        var existing = SizedFile(temp.Path, "existing.bin", MinFreeSpaceThresholdBytes - 1);

        Assert.Equal(-1, DiskSpaceChecker.GetTotalFileSize([existing, MissingFile(temp.Path)]));
    }

    [Fact]
    public void GetTotalFileSize_KnownSizeExactlyAtTheFloorAndAMissingFile()
    {
        using var temp = TestDirectory.Create("TotalSizeAtFloor");
        var existing = SizedFile(temp.Path, "existing.bin", MinFreeSpaceThresholdBytes);

        Assert.Equal(MinFreeSpaceThresholdBytes, DiskSpaceChecker.GetTotalFileSize([existing, MissingFile(temp.Path)]));
    }

    [Fact]
    public void GetTotalFileSize_AFileAndAFolder()
    {
        using var temp = TestDirectory.Create("TotalSizeMixed");
        var standalone = SizedFile(temp.Path, "standalone.txt", 500);
        var innerDir = Path.Combine(temp.Path, "inner");
        var subDir = Path.Combine(innerDir, "sub");
        Directory.CreateDirectory(subDir);
        SizedFile(innerDir, "nested.txt", 300);
        SizedFile(subDir, "child.bin", 200);

        Assert.Equal(1000, DiskSpaceChecker.GetTotalFileSize([standalone, innerDir]));
    }

    [Fact]
    public void GetArchiveUncompressedSize_AMissingArchive()
    {
        using var temp = TestDirectory.Create("ArchiveSizeMissing");

        Assert.Equal(-1, DiskSpaceChecker.GetArchiveUncompressedSize(Path.Combine(temp.Path, "missing.7z")));
    }

    [Fact]
    public void GetArchiveUncompressedSize_AnEmptyArchive()
    {
        using var temp = TestDirectory.Create("ArchiveSizeEmpty");
        var empty = Path.Combine(temp.Path, "empty.zip");
        using (new ZipArchive(File.Create(empty), ZipArchiveMode.Create)) { }

        Assert.Equal(0, DiskSpaceChecker.GetArchiveUncompressedSize(empty));
    }

    [Fact]
    public void GetArchiveUncompressedSize_TwoFilesAndAFolderEntry()
    {
        using var temp = TestDirectory.Create("ArchiveSizeSum");
        var archive = Path.Combine(temp.Path, "sample.zip");
        using (var zip = new ZipArchive(File.Create(archive), ZipArchiveMode.Create))
        {
            foreach (var (name, length) in new[] { ("a.txt", 10), ("dir/b.txt", 20) })
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(new byte[length]);
            }
            zip.CreateEntry("empty-dir/");
        }

        Assert.Equal(30, DiskSpaceChecker.GetArchiveUncompressedSize(archive));
    }

    [Fact]
    public void GetArchiveUncompressedSize_ACancelledToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            DiskSpaceChecker.GetArchiveUncompressedSize("any.zip", cts.Token));
    }

    [Fact]
    public async Task EnsureDiskSpaceAsync_OneByteRequired()
    {
        Assert.True(await DiskSpaceChecker.EnsureDiskSpaceAsync(Path.GetTempPath(), 1, null, CancellationToken.None));
    }

    [Fact]
    public async Task EnsureDiskSpaceAsync_UnknownSizeWithFreeSpace()
    {
        Assert.True(await DiskSpaceChecker.EnsureDiskSpaceAsync(Path.GetTempPath(), -1, null, CancellationToken.None));
    }

    [Fact]
    public async Task EnsureDiskSpaceAsync_MoreThanTheVolumeHoldsWithoutAWindow()
    {
        Assert.False(await DiskSpaceChecker.EnsureDiskSpaceAsync(
            Path.GetTempPath(), long.MaxValue, null, CancellationToken.None));
    }

    [Fact]
    public async Task EnsureDiskSpaceAsync_UnknownSizeAndAnUnresolvableVolume()
    {
        Assert.False(await DiskSpaceChecker.EnsureDiskSpaceAsync("", -1, null, CancellationToken.None));
    }

    [Fact]
    public async Task EnsureDiskSpaceAsync_ACancelledToken()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DiskSpaceChecker.EnsureDiskSpaceAsync(Path.GetTempPath(), 1, null, cts.Token));
    }

    [Fact]
    public async Task ExtractArchiveAsync_UnknownSizeAndAnUnresolvableOutputVolumeStopsBeforeExtracting()
    {
        using var temp = TestDirectory.Create("UnknownSizePreflight");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveExtractor.ExtractArchiveAsync(Path.Combine(temp.Path, "missing.7z"), ""));
    }
}
