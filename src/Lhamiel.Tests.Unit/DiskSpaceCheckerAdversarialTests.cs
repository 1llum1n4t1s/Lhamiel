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

    // === GetAvailableSpace ===

    [Fact]
    public void GetAvailableSpace_AnEmptyPath()
    {
        Assert.Equal(0, DiskSpaceChecker.GetAvailableSpace(""));
    }

    [Fact]
    public void GetAvailableSpace_AWhitespacePath()
    {
        Assert.Equal(0, DiskSpaceChecker.GetAvailableSpace("   "));
    }

    [Fact]
    public void GetAvailableSpace_ADriveThatDoesNotExist()
    {
        // Z: 固定だと実在する環境で失敗するため、未使用のドライブ文字を動的に選ぶ。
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

    // === GetTotalFileSize ===

    [Fact]
    public void GetTotalFileSize_AnEmptyList()
    {
        Assert.Equal(0, DiskSpaceChecker.GetTotalFileSize([]));
    }

    [Fact]
    public void GetTotalFileSize_AFileAndAMissingFile()
    {
        using var temp = TestDirectory.Create("TotalSizeUnknown");
        var existing = SizedFile(temp.Path, "existing.bin", 10);

        Assert.Equal(-1, DiskSpaceChecker.GetTotalFileSize([existing, MissingFile(temp.Path)]));
    }

    [Fact]
    public void GetTotalFileSize_OnlyAMissingFile()
    {
        using var temp = TestDirectory.Create("TotalSizeMissing");

        Assert.Equal(-1, DiskSpaceChecker.GetTotalFileSize([MissingFile(temp.Path)]));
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
    public void GetTotalFileSize_AFolderWithASubfolder()
    {
        using var temp = TestDirectory.Create("TotalSizeFolder");
        var subDir = Path.Combine(temp.Path, "sub");
        Directory.CreateDirectory(subDir);
        SizedFile(temp.Path, "root.bin", 100);
        SizedFile(subDir, "child.bin", 200);

        Assert.Equal(300, DiskSpaceChecker.GetTotalFileSize([temp.Path]));
    }

    [Fact]
    public void GetTotalFileSize_AFileAndAFolder()
    {
        using var temp = TestDirectory.Create("TotalSizeMixed");
        var standalone = SizedFile(temp.Path, "standalone.txt", 500);
        var innerDir = Path.Combine(temp.Path, "inner");
        Directory.CreateDirectory(innerDir);
        SizedFile(innerDir, "nested.txt", 300);

        Assert.Equal(800, DiskSpaceChecker.GetTotalFileSize([standalone, innerDir]));
    }

    // === GetArchiveUncompressedSize ===

    [Fact]
    public void GetArchiveUncompressedSize_AMissingArchive()
    {
        using var temp = TestDirectory.Create("ArchiveSizeMissing");

        Assert.Equal(-1, DiskSpaceChecker.GetArchiveUncompressedSize(Path.Combine(temp.Path, "missing.7z")));
    }

    [Fact]
    public void GetArchiveUncompressedSize_AnEmptyArchive()
    {
        // 取得失敗の -1 と区別して 0 を返す。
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

    // === EnsureDiskSpaceAsync ===

    [Fact]
    public async Task EnsureDiskSpaceAsync_ZeroBytesRequired()
    {
        Assert.True(await DiskSpaceChecker.EnsureDiskSpaceAsync(Path.GetTempPath(), 0, null, CancellationToken.None));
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
        // 空き容量を取得できないまま「無制限」として続行しない（fail closed）。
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

    // === ArchiveExtractor との接続 ===

    [Fact]
    public async Task ExtractArchiveAsync_UnknownSizeAndAnUnresolvableOutputVolumeStopsBeforeExtracting()
    {
        using var temp = TestDirectory.Create("UnknownSizePreflight");
        // 書庫を開く処理へ進めば FileNotFoundException になるため、事前中止を区別できる。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveExtractor.ExtractArchiveAsync(Path.Combine(temp.Path, "missing.7z"), ""));
    }
}
