using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveProcessor"/> の展開・圧縮の入口（サービス）のテスト。
/// internal static のスタブ差し替え口（MessageServiceImpl / UiDispatcherImpl / ConflictDialogImpl /
/// EnsureDiskSpaceAsyncImpl）を差し替え、結果と通知（エラー・情報）を確かめる。
/// パスワード解決は <see cref="ArchiveProcessorPasswordTests"/>、he=on アーカイブの流れは
/// <see cref="HeaderEncryptedArchiveTests"/>、複数項目の並列処理は <see cref="ParallelProcessingTests"/> が持つ。
/// </summary>
[Collection("ArchiveProcessor")]
public class ArchiveProcessorTests : IDisposable
{
    private readonly IMessageService _originalMessage;
    private readonly IUiDispatcher _originalDispatcher;
    private readonly IConflictDialogService _originalConflict;
    private readonly Func<string, long, Window?, CancellationToken, Task<bool>> _originalEnsureDiskSpaceAsync;

    public ArchiveProcessorTests()
    {
        _originalMessage = ArchiveProcessor.MessageServiceImpl;
        _originalDispatcher = ArchiveProcessor.UiDispatcherImpl;
        _originalConflict = ArchiveProcessor.ConflictDialogImpl;
        _originalEnsureDiskSpaceAsync = ArchiveProcessor.EnsureDiskSpaceAsyncImpl;
    }

    public void Dispose()
    {
        ArchiveProcessor.MessageServiceImpl = _originalMessage;
        ArchiveProcessor.UiDispatcherImpl = _originalDispatcher;
        ArchiveProcessor.ConflictDialogImpl = _originalConflict;
        ArchiveProcessor.EnsureDiskSpaceAsyncImpl = _originalEnsureDiskSpaceAsync;
    }

    // メッセージサービス・UI ディスパッチャのスタブは TestDoubles.cs の共有実装を使う。

    /// <summary>通知を記録するスタブと同期ディスパッチャを差し込む。</summary>
    private static RecordingMessageService UseRecordingMessages()
    {
        var stub = new RecordingMessageService();
        ArchiveProcessor.MessageServiceImpl = stub;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();
        return stub;
    }

    private static void CreateZip(string archivePath, string entryName, string content)
    {
        using var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    // --- ExtractArchiveAsync ---

    [Fact]
    public async Task ExtractArchiveAsync_NonExistentFile_ShowsFileNotFound()
    {
        var stub = UseRecordingMessages();

        var result = await ArchiveProcessor.ExtractArchiveAsync(
            @"C:\fake1.zip", @"C:\temp", outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal<(string?, bool)>((null, true), (result.outputPath, result.structureInfo is null));
        Assert.Equal([App.Text("Error.FileNotFound", @"C:\fake1.zip")], stub.Errors);
    }

    [Fact]
    public async Task ExtractArchiveAsync_UnsupportedExtension_ShowsUnsupportedFormat()
    {
        using var temp = TestDirectory.Create("ArchiveProcessorTests");
        var path = Path.Combine(temp.Path, "notes.txt");
        await File.WriteAllTextAsync(path, "plain text", TestContext.Current.CancellationToken);
        var stub = UseRecordingMessages();

        var result = await ArchiveProcessor.ExtractArchiveAsync(
            path, Path.Combine(temp.Path, "output"), outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal<(string?, bool)>((null, true), (result.outputPath, result.structureInfo is null));
        Assert.Equal([App.Text("Error.UnsupportedFormat", ".txt")], stub.Errors);
    }

    [Fact]
    public async Task ExtractArchiveAsync_NfdRootName_PropagatesMarkOfTheWebToRawExtractedPath()
    {
        using var temp = TestDirectory.Create("ArchiveProcessorMotwTests");
        UseRecordingMessages();
        var archivePath = Path.Combine(temp.Path, "nfd.zip");
        var nfdRootName = "é".Normalize(NormalizationForm.FormD);
        CreateZip(archivePath, $"{nfdRootName}/app.exe", "test executable");
        const string zoneContent = "[ZoneTransfer]\r\nZoneId=3\r\n";
        await File.WriteAllTextAsync(archivePath + ":Zone.Identifier", zoneContent, TestContext.Current.CancellationToken);
        var outputDirectory = Path.Combine(temp.Path, "output");
        var settings = new Settings
        {
            CreateArchiveNameFolder = false,
            NormalizeUnicodeFileNames = true,
            PropagateMarkOfTheWeb = true,
        };

        var (outputPath, _) = await ArchiveProcessor.ExtractArchiveAsync(
            archivePath, outputDirectory, outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken, settingsSnapshot: settings);

        Assert.Equal(outputDirectory, outputPath);
        var extractedFile = Path.Combine(outputDirectory, nfdRootName, "app.exe");
        Assert.Equal(
            zoneContent,
            await File.ReadAllTextAsync(extractedFile + ":Zone.Identifier", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractArchiveAsync_StructureOpenStillFailsAfterRetries_DoesNotExtractWithEmptyStructure()
    {
        using var temp = TestDirectory.Create("ArchiveProcessorStructureTests");
        var stub = UseRecordingMessages();
        var archivePath = Path.Combine(temp.Path, "locked.zip");
        CreateZip(archivePath, "locked/hello.txt", "hello");
        var outputDirectory = Path.Combine(temp.Path, "output");

        var holder = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.None);
        var unlocker = Task.Run(async () =>
        {
            try
            {
                // 構造解析の 3 試行は ±25% ジッタ込みでも最大 750ms
                //（初回直後 + 150～250ms + 300～500ms）で開始されるため、全試行が
                // 確実に失敗した後で解除する。従来実装なら、その直後の展開側リトライ中に
                // ロックが解除され、空の構造情報のまま展開だけ成功する回帰を検出できる。
                await Task.Delay(1000, CancellationToken.None);
            }
            finally
            {
                holder.Dispose();
            }
        });

        try
        {
            var result = await ArchiveProcessor.ExtractArchiveAsync(
                archivePath, outputDirectory, outputToSameDirectory: false, progressWindow: null,
                cancellationToken: TestContext.Current.CancellationToken,
                settingsSnapshot: new Settings { CreateArchiveNameFolder = false });

            Assert.Equal<(string?, bool)>((null, true), (result.outputPath, result.structureInfo is null));
            Assert.Single(stub.Errors);
            Assert.False(Directory.Exists(outputDirectory));
        }
        finally
        {
            holder.Dispose();
            await unlocker;
        }
    }

    // --- ExtractArchivesAsync ---

    [Fact]
    public async Task ExtractArchivesAsync_AllNonExistent_ShowsFileNotFoundForEachFile()
    {
        var stub = UseRecordingMessages();
        string[] files = [@"C:\fake1.zip", @"C:\fake2.7z", @"C:\fake3.tar"];

        var results = await ArchiveProcessor.ExtractArchivesAsync(
            files, @"C:\temp", false, null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(results);
        Assert.Equal(
            files.Select(file => App.Text("Error.FileNotFound", file)).Order(StringComparer.Ordinal),
            stub.Errors.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ExtractArchivesAsync_OneMissingOneValid_ReportsOnlyTheExtractedOne()
    {
        using var temp = TestDirectory.Create("ArchiveProcessorBatchTests");
        var stub = UseRecordingMessages();
        var valid = Path.Combine(temp.Path, "valid.zip");
        CreateZip(valid, "valid/hello.txt", "hello");
        var missing = Path.Combine(temp.Path, "missing.zip");
        var outputDir = Path.Combine(temp.Path, "output");

        var results = await ArchiveProcessor.ExtractArchivesAsync(
            [valid, missing], outputDir, false, null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([valid], results.Select(r => r.SourcePath));
        Assert.Equal([App.Text("Error.FileNotFound", missing)], stub.Errors);
    }

    // --- CompressItemAsync ---

    [Fact]
    public async Task CompressItemAsync_NonExistentSource_ShowsFolderNotFound()
    {
        var stub = UseRecordingMessages();

        var result = await ArchiveProcessor.CompressItemAsync(
            @"C:\non_existent_folder_12345", @"C:\temp", false, "zip", null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal([App.Text("Error.FolderNotFound", @"C:\non_existent_folder_12345")], stub.Errors);
    }

    [Fact]
    public async Task CompressItemAsync_UnsupportedFormat_ShowsUnsupportedCompression()
    {
        using var temp = TestDirectory.Create("ArchiveProcessorFormatTests");
        var stub = UseRecordingMessages();

        var result = await ArchiveProcessor.CompressItemAsync(
            temp.Path, @"C:\temp", false, "rar", null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal([App.Text("Error.UnsupportedCompression", "rar")], stub.Errors);
    }

    [Fact]
    public async Task CompressItemAsync_DiskEstimateUsesOnlyFilesSelectedByIgnoreRules()
    {
        using var temp = TestDirectory.Create("ArchiveProcessorCapacityTests");
        var sourceDir = Path.Combine(temp.Path, "source");
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(outputDir);
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "included.bin"), new byte[37], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "excluded.bin"), new byte[4096], TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, ".gitignore"), "*\n!included.bin\n", TestContext.Current.CancellationToken);

        long? requiredBytes = null;
        ArchiveProcessor.EnsureDiskSpaceAsyncImpl = (_, bytes, _, _) =>
        {
            requiredBytes = bytes;
            // 容量確認の直後に中止し、ネイティブ圧縮はこのテストでは実行しない。
            return Task.FromResult(false);
        };
        var settings = new Settings
        {
            DirectoryStructureMode = DirectoryStructureMode.IncludeRoot,
            RespectNestedGitignore = true,
            SourceIgnoreFileNames = [".gitignore"],
            IncludeHiddenAndSystemEntries = true,
            IsPasswordProtectionEnabled = false,
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ArchiveProcessor.CompressItemAsync(
                sourceDir, outputDir, outputToSameDirectory: false, format: "zip", progressWindow: null,
                cancellationToken: TestContext.Current.CancellationToken, settingsSnapshot: settings));

        Assert.Equal(37L, requiredBytes);
    }

    // 競合解決後に圧縮対象が 0 件になったときは、黙って終わらず通知する（キャンセルは通知しない）。

    [Theory]
    [InlineData(false, TestDisplayName = "nothing selected: notifies")]
    [InlineData(true, TestDisplayName = "cancelled: stays silent")]
    public async Task CompressItemAsync_NoFilesAfterConflictResolution_NotifiesOrStaysSilentOnCancel(bool cancel)
    {
        using var temp = TestDirectory.Create("ArchiveProcessorNoFilesTests");
        var sourceDir = Path.Combine(temp.Path, "source");
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(Path.Combine(sourceDir, "a"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "b"));
        Directory.CreateDirectory(outputDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "a", "same.txt"), "a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "b", "same.txt"), "b", TestContext.Current.CancellationToken);
        var stub = UseRecordingMessages();
        ArchiveProcessor.ConflictDialogImpl = new NoSelectionConflictDialog(cancel);

        var result = await ArchiveProcessor.CompressItemAsync(
            sourceDir, outputDir, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsSnapshot: new Settings
            {
                DirectoryStructureMode = DirectoryStructureMode.Flat,
                IsPasswordProtectionEnabled = false,
            });

        Assert.False(result);
        Assert.Equal(cancel ? Array.Empty<string>() : [App.Text("Notify.NothingToCompress")], stub.Infos);
        Assert.Empty(stub.Errors);
        Assert.Empty(Directory.GetFiles(outputDir));
    }

    // --- CompressItemsAsync ---

    [Fact]
    public async Task CompressItemsAsync_AllNonExistent_ShowsFolderNotFoundForEachPath()
    {
        var stub = UseRecordingMessages();
        string[] paths = [@"C:\nonexist_a", @"C:\nonexist_b"];

        var result = await ArchiveProcessor.CompressItemsAsync(
            paths, @"C:\temp", false, "zip", null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(
            paths.Select(path => App.Text("Error.FolderNotFound", path)).Order(StringComparer.Ordinal),
            stub.Errors.Order(StringComparer.Ordinal));
    }

    // --- CompressMergedAsync ---

    [Fact]
    public async Task CompressMergedAsync_EmptyPaths_ReturnsFalseWithoutNotification()
    {
        var stub = UseRecordingMessages();

        var result = await ArchiveProcessor.CompressMergedAsync(
            [], @"C:\temp", false, "zip", null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Empty(stub.Errors);
    }

    [Fact]
    public async Task CompressMergedAsync_UnsupportedFormat_ShowsUnsupportedCompression()
    {
        var stub = UseRecordingMessages();

        var result = await ArchiveProcessor.CompressMergedAsync(
            [@"C:\anything.txt"], @"C:\temp", false, "rar", null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal([App.Text("Error.UnsupportedCompression", "rar")], stub.Errors);
    }

    [Theory]
    [InlineData(false, TestDisplayName = "nothing selected: notifies")]
    [InlineData(true, TestDisplayName = "cancelled: stays silent")]
    public async Task CompressMergedAsync_NoFilesAfterConflictResolution_NotifiesOrStaysSilentOnCancel(bool cancel)
    {
        using var temp = TestDirectory.Create("ArchiveProcessorNoFilesMergedTests");
        var outputDir = Path.Combine(temp.Path, "output");
        Directory.CreateDirectory(Path.Combine(temp.Path, "a"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "b"));
        Directory.CreateDirectory(outputDir);
        var first = Path.Combine(temp.Path, "a", "same.txt");
        var second = Path.Combine(temp.Path, "b", "same.txt");
        await File.WriteAllTextAsync(first, "a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(second, "b", TestContext.Current.CancellationToken);
        var stub = UseRecordingMessages();
        ArchiveProcessor.ConflictDialogImpl = new NoSelectionConflictDialog(cancel);

        var result = await ArchiveProcessor.CompressMergedAsync(
            [first, second], outputDir, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(cancel ? Array.Empty<string>() : [App.Text("Notify.NothingToCompress")], stub.Infos);
        Assert.Empty(stub.Errors);
        Assert.Empty(Directory.GetFiles(outputDir));
    }

    /// <summary>競合ダイアログで 1 件も選ばない（または Cancel を選ぶ）スタブ。</summary>
    private sealed class NoSelectionConflictDialog(bool cancel) : IConflictDialogService
    {
        public Task<bool> CanOverwriteFromBackgroundAsync(
            IReadOnlyList<string> sourcePaths, string destinationPath, Window? parentWindow)
            => Task.FromResult(true);

        public Task<(Models.FileConflictResult result, List<(string fullPath, string relativePath)> selectedFiles)>
            ShowFromBackgroundAsync(List<Models.FileConflictGroup> groups, Window? parentWindow, bool isTwoPane = true)
            => Task.FromResult((
                cancel ? Models.FileConflictResult.Cancel : Models.FileConflictResult.Continue,
                new List<(string fullPath, string relativePath)>()));
    }
}
