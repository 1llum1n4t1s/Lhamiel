using System.IO.Compression;
using Avalonia.Controls;
using Lhamiel.Util;
using Xunit;
namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveProcessor.CompressItemAsync"/> と <see cref="ArchiveProcessor.CompressMergedAsync"/> が既存の出力アーカイブを置き換える流れ（上書き確認・一時出力からの入れ替え）のテスト。
/// 入口の検証・競合解決・容量確認は <see cref="ArchiveProcessorTests"/> が持つ。
/// </summary>
[Collection("ArchiveProcessor")]
public sealed class ArchiveProcessorOverwriteTests : IDisposable
{
    private readonly IMessageService _originalMessage = ArchiveProcessor.MessageServiceImpl;
    private readonly IUiDispatcher _originalDispatcher = ArchiveProcessor.UiDispatcherImpl;
    private readonly IConflictDialogService _originalConflict = ArchiveProcessor.ConflictDialogImpl;
    private readonly TestDirectory _temp = TestDirectory.Create("CompressOverwrite");
    private readonly RecordingMessageService _messages = new();

    public ArchiveProcessorOverwriteTests()
    {
        ArchiveProcessor.MessageServiceImpl = _messages;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();
    }

    public void Dispose()
    {
        ArchiveProcessor.MessageServiceImpl = _originalMessage;
        ArchiveProcessor.UiDispatcherImpl = _originalDispatcher;
        ArchiveProcessor.ConflictDialogImpl = _originalConflict;
        _temp.Dispose();
    }

    private string Source => Path.Combine(_temp.Path, "source");

    private string OutputDirectory => Path.Combine(_temp.Path, "output");

    private string Archive => Path.Combine(OutputDirectory, "result.zip");

    private string[] OutputEntries => [.. Directory.GetFileSystemEntries(OutputDirectory).Select(Path.GetFileName).Cast<string>()];

    private string PrepareSourceAndExistingArchive()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "a.txt"), "new content");
        Directory.CreateDirectory(OutputDirectory);
        File.WriteAllText(Archive, "old archive");
        return Archive;
    }

    private Task<bool> CompressAsync() =>
        ArchiveProcessor.CompressItemAsync(
            Source, OutputDirectory, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            overrideOutputPath: Archive,
            settingsSnapshot: new Settings
            {
                DirectoryStructureMode = DirectoryStructureMode.IncludeRoot,
                IsPasswordProtectionEnabled = false,
            });

    [Fact]
    public async Task DecliningTheOverwrite_ReturnsFalse()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: false);

        Assert.False(await CompressAsync());
    }

    [Fact]
    public async Task DecliningTheOverwrite_KeepsTheExistingArchive()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: false);

        await CompressAsync();

        Assert.Equal("old archive", File.ReadAllText(Archive));
    }

    [Fact]
    public async Task DecliningTheOverwrite_LeavesNothingElseInTheOutputFolder()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: false);

        await CompressAsync();

        Assert.Equal(["result.zip"], OutputEntries);
    }

    [Fact]
    public async Task AcceptingTheOverwrite_ReturnsTrue()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        Assert.True(await CompressAsync());
    }

    [Fact]
    public async Task AcceptingTheOverwrite_ReplacesTheArchiveWithTheNewContent()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        await CompressAsync();

        using var zip = ZipFile.OpenRead(Archive);
        Assert.Equal(["source/a.txt"], zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task AcceptingTheOverwrite_LeavesNoStagingOrBackupInTheOutputFolder()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        await CompressAsync();

        Assert.Equal(["result.zip"], OutputEntries);
    }

    [Fact]
    public async Task AnExistingArchiveHeldOpenByAnotherProcess_ReturnsFalse()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        using var held = new FileStream(Archive, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.False(await CompressAsync());
    }

    [Fact]
    public async Task AnExistingArchiveHeldOpenByAnotherProcess_KeepsItIntact()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        var held = new FileStream(Archive, FileMode.Open, FileAccess.Read, FileShare.None);

        await CompressAsync();
        held.Dispose();

        Assert.Equal("old archive", File.ReadAllText(Archive));
    }

    [Fact]
    public async Task AnExistingArchiveHeldOpenByAnotherProcess_LeavesNothingElseInTheOutputFolder()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        var held = new FileStream(Archive, FileMode.Open, FileAccess.Read, FileShare.None);

        await CompressAsync();
        held.Dispose();

        Assert.Equal(["result.zip"], OutputEntries);
    }

    [Fact]
    public async Task AnExistingArchiveHeldOpenByAnotherProcess_ReportsTheFileAsLocked()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        using var held = new FileStream(Archive, FileMode.Open, FileAccess.Read, FileShare.None);

        await CompressAsync();

        Assert.Equal(
            [App.Text("Error.DuringCompression", App.Text("Error.FileLocked", "result.zip"))],
            _messages.Errors);
    }

    // --- まとめ圧縮（CompressMergedAsync）: 単体圧縮と同じ入れ替えの契約 ---

    private string MergedArchive => Path.Combine(OutputDirectory, "source.zip");

    private Task<bool> CompressMergedAsync() =>
        ArchiveProcessor.CompressMergedAsync(
            [Source], OutputDirectory, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

    private void PrepareSource()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "a.txt"), "new content");
        Directory.CreateDirectory(OutputDirectory);
    }

    [Fact]
    public async Task Merged_AcceptingTheOverwriteOfAnExistingArchive_ReplacesItAndLeavesNothingElse()
    {
        PrepareSource();
        File.WriteAllText(MergedArchive, "old archive");
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        var result = await CompressMergedAsync();

        using var zip = ZipFile.OpenRead(MergedArchive);
        Assert.Equal((true, "source.zip", true), (result, string.Join(",", OutputEntries), zip.Entries.Any(e => e.Name == "a.txt")));
    }

    [Fact]
    public async Task Merged_AnExistingArchiveHeldOpenByAnotherProcess_KeepsItIntactAndLeavesNothingElse()
    {
        PrepareSource();
        File.WriteAllText(MergedArchive, "old archive");
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        bool result;
        string content;
        using (new FileStream(MergedArchive, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await CompressMergedAsync();
        }
        content = File.ReadAllText(MergedArchive);

        Assert.Equal((false, "old archive", "source.zip"), (result, content, string.Join(",", OutputEntries)));
    }

    private sealed class OverwriteDialog(bool allow) : IConflictDialogService
    {
        public Task<bool> CanOverwriteFromBackgroundAsync(
            IReadOnlyList<string> sourcePaths, string destinationPath, Window? parentWindow)
            => Task.FromResult(allow);

        public Task<(Models.FileConflictResult result, List<(string fullPath, string relativePath)> selectedFiles)>
            ShowFromBackgroundAsync(List<Models.FileConflictGroup> groups, Window? parentWindow, bool isTwoPane = true)
            => throw new NotSupportedException();
    }
}
