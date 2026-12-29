using System.Formats.Tar;
using System.IO.Compression;
using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 圧縮済み TAR（.tar.gz・.tgz など）を中身まで展開するテスト。
/// </summary>
[Collection("ArchiveProcessor")]
public class CompoundTarExtractionTests : IDisposable
{
    /// <summary>1文字の a.txt だけを入れた TAR を LZMA（.lzma 形式）で圧縮したもの。</summary>
    private const string LzmaTar =
        "XQAAgAD//////////wAwi4qHxA7yl6T4dT3Fqe3Zl6oeZEx1fhulas9UI2lLGWl0BFtMpIybMRSEhIO9WEYlKezASaITJJpI44vi6Ni/nlWApEmGuS1YXWKSYA16LW5VlgeQJnARf///wwqQAA==";

    private readonly IMessageService _originalMessage = ArchiveProcessor.MessageServiceImpl;
    private readonly IUiDispatcher _originalDispatcher = ArchiveProcessor.UiDispatcherImpl;
    private readonly TestDirectory _temp = TestDirectory.Create("CompoundTar");
    private readonly RecordingMessageService _messages = new();

    public CompoundTarExtractionTests()
    {
        ArchiveProcessor.MessageServiceImpl = _messages;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();
    }

    public void Dispose()
    {
        ArchiveProcessor.MessageServiceImpl = _originalMessage;
        ArchiveProcessor.UiDispatcherImpl = _originalDispatcher;
        _temp.Dispose();
    }

    private string Output => Path.Combine(_temp.Path, "out");

    private static byte[] Tar(params string[] names) => Tar("x"u8.ToArray(), names);

    private static byte[] Tar(byte[] content, params string[] names)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, leaveOpen: true))
        {
            foreach (var name in names)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
        }
        return stream.ToArray();
    }

    private string GZip(string name, byte[] content)
    {
        var path = Path.Combine(_temp.Path, name);
        using var gzip = new GZipStream(File.Create(path), CompressionMode.Compress);
        gzip.Write(content);
        return path;
    }

    private Task<(string? outputPath, ArchiveExtractor.ArchiveStructureInfo? structureInfo)> Extract(
        string archive, bool createFolder = true) =>
        ArchiveProcessor.ExtractArchiveAsync(
            archive, Output, outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsSnapshot: new Settings { CreateArchiveNameFolder = createFolder });

    [Theory]
    [InlineData("pkg.tar.gz", "a.txt", true, "pkg/|pkg/a.txt=x")]
    [InlineData("pkg.tgz", "a.txt", true, "pkg/|pkg/a.txt=x")]
    [InlineData("pkg.tgz", "pkg/a.txt", true, "pkg/|pkg/a.txt=x")]
    [InlineData("pkg.tar.gz", "a.txt", false, "a.txt=x")]
    public async Task 中のTARまで展開し一時物を残さない(string name, string entry, bool createFolder, string expected)
    {
        var result = await Extract(GZip(name, Tar(entry)), createFolder);

        Assert.Empty(_messages.Errors);
        Assert.NotNull(result.outputPath);
        Assert.Equal(expected.Split('|'), ExtractorTestFiles.Snapshot(Output));
        Assert.Equal(["out", name], Directory.EnumerateFileSystemEntries(_temp.Path).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData(Format.BZip2, "pkg.tbz2")]
    [InlineData(Format.XZ, "pkg.tar.xz")]
    public async Task ほかの圧縮形式でも中のTARまで展開する(Format format, string name)
    {
        var tar = Path.Combine(_temp.Path, "inner.tar");
        await File.WriteAllBytesAsync(tar, Tar("a.txt"), TestContext.Current.CancellationToken);
        var archive = Path.Combine(_temp.Path, name);
        await ArchiveCompressor.CompressFilesAsync(
            [tar], archive, format,
            cancellationToken: TestContext.Current.CancellationToken, settingsOverride: new Settings());

        await Extract(archive);

        Assert.Empty(_messages.Errors);
        Assert.Equal(["pkg/", "pkg/a.txt=x"], ExtractorTestFiles.Snapshot(Output));
    }

    /// <summary>LZMA の既定の辞書（8MiB）はライブラリの署名判定に当たらない。</summary>
    [Fact]
    public async Task TLZも中のTARまで展開する()
    {
        var archive = Path.Combine(_temp.Path, "pkg.tlz");
        await File.WriteAllBytesAsync(archive, Convert.FromBase64String(LzmaTar), TestContext.Current.CancellationToken);

        await Extract(archive);

        Assert.Empty(_messages.Errors);
        Assert.Equal(["pkg/", "pkg/a.txt=x"], ExtractorTestFiles.Snapshot(Output));
    }

    /// <summary>最大ビット数が16以外の LZW はライブラリの署名判定に当たらない。</summary>
    [Fact]
    public async Task TZも中のTARまで展開する()
    {
        var archive = Path.Combine(_temp.Path, "pkg.tz");
        await File.WriteAllBytesAsync(archive, NineBitLzw(Tar("a.txt")), TestContext.Current.CancellationToken);

        await Extract(archive);

        Assert.Empty(_messages.Errors);
        Assert.Equal(["pkg/", "pkg/a.txt=x"], ExtractorTestFiles.Snapshot(Output));
    }

    /// <summary>辞書を使わない compress 形式（最大12ビット）。符号の幅が9ビットから広がる前に、辞書の消去（符号256）を入れる。</summary>
    private static byte[] NineBitLzw(byte[] content)
    {
        int[] codes = [.. content.Chunk(199).SelectMany(chunk => chunk.Select(value => (int)value).Append(256)).SkipLast(1)];
        var bits = new byte[(codes.Length * 9 + 7) / 8];
        for (var i = 0; i < codes.Length; i++)
        {
            var position = i * 9;
            var code = codes[i] << (position % 8);
            bits[position / 8] |= (byte)code;
            bits[position / 8 + 1] |= (byte)(code >> 8);
        }
        return [0x1F, 0x9D, 0x8C, .. bits];
    }

    [Theory]
    [InlineData("build/other.tar")]
    [InlineData("pkg.tar/pkg.tar")]
    public async Task GZIPに記録された名前にフォルダーがあっても中のTARまで展開する(string storedName)
    {
        var archive = GZip("pkg.tgz", Tar("a.txt"));
        var bytes = await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken);
        bytes[3] |= 0x08;
        await File.WriteAllBytesAsync(
            archive, [.. bytes[..10], .. System.Text.Encoding.ASCII.GetBytes(storedName), 0, .. bytes[10..]],
            TestContext.Current.CancellationToken);

        await Extract(archive);

        Assert.Empty(_messages.Errors);
        Assert.Equal(["pkg/", "pkg/a.txt=x"], ExtractorTestFiles.Snapshot(Output));
    }

    [Fact]
    public void 展開後のサイズを持たない形式は不明として扱う()
    {
        var archive = Path.Combine(_temp.Path, "pkg.tlz");
        File.WriteAllBytes(archive, Convert.FromBase64String(LzmaTar));

        Assert.Equal(-1, ArchiveExtractor.GetArchiveStructureInfo(archive).TotalUncompressedSize);
        Assert.Equal(-1, DiskSpaceChecker.GetArchiveUncompressedSize(archive));
    }

    [Theory]
    [InlineData("note.tgz")]
    [InlineData("a.txt.gz")]
    public async Task 中身がTARでなければそのまま出す(string name)
    {
        await Extract(GZip(name, "plain text"u8.ToArray()));

        Assert.Empty(_messages.Errors);
        Assert.EndsWith("=plain text", ExtractorTestFiles.Snapshot(Output)[^1]);
    }

    [Fact]
    public async Task 中身がTARでなくても進捗は戻らない()
    {
        var archive = GZip("pkg.tgz", Enumerable.Repeat((byte)'x', 20_000_000).ToArray());
        var progress = new RecordingProgress();

        await ArchiveProcessor.ExtractArchiveAsync(
            archive, Output, outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken, individualProgress: progress,
            settingsSnapshot: new Settings());

        Assert.Empty(_messages.Errors);
        Assert.Contains(progress.Percentages, percentage => percentage > 50);
        Assert.Equal(progress.Percentages.Order(), progress.Percentages);
    }

    private sealed class RecordingProgress : IProgress<ProgressInfo>
    {
        public List<double> Percentages { get; } = [];

        public void Report(ProgressInfo value)
        {
            if (!value.IsIndeterminate)
                lock (Percentages) Percentages.Add(value.Percentage);
        }
    }

    [Fact]
    public async Task 名前だけTGZの非圧縮TARも展開する()
    {
        var path = Path.Combine(_temp.Path, "pkg.tgz");
        await File.WriteAllBytesAsync(path, Tar("a.txt"), TestContext.Current.CancellationToken);

        await Extract(path);

        Assert.Equal(["pkg/", "pkg/a.txt=x"], ExtractorTestFiles.Snapshot(Output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 外側か中のTARが途中で切れていれば何も残さず失敗する(bool cutOuter)
    {
        var tar = Tar(new byte[8192], "a.txt");
        var archive = GZip("bad.tar.gz", cutOuter ? tar : tar[..^4096]);
        if (cutOuter)
        {
            var bytes = await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(archive, bytes[..(bytes.Length / 2)], TestContext.Current.CancellationToken);
        }

        var result = await Extract(archive);

        Assert.Null(result.outputPath);
        Assert.Single(_messages.Errors);
        Assert.DoesNotContain(
            Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories), path => path != archive);
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(_temp.Path, "Lhamiel_*", SearchOption.AllDirectories), _ => true);
    }
}
