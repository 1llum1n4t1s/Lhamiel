using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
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
    private readonly Func<string, long, Avalonia.Controls.Window?, CancellationToken, Task<bool>> _originalEnsureDiskSpace = ArchiveProcessor.EnsureDiskSpaceAsyncImpl;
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
        ArchiveProcessor.EnsureDiskSpaceAsyncImpl = _originalEnsureDiskSpace;
        ArchiveProcessor.AfterOutputBackupForTest = null;
        MessageService.RetainedLocationsShown = false;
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

    [Fact]
    public async Task AFileCreatedAfterTheBackup_IsKeptAndTheOriginalStaysInTheReportedBackup()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        ArchiveProcessor.AfterOutputBackupForTest = path => File.WriteAllText(path, "other process");

        var result = await CompressAsync();

        var backup = Assert.Single(Directory.GetFiles(OutputDirectory, "*.lhamiel-bak-*"));
        Assert.False(result);
        Assert.Equal(("other process", "old archive"), (File.ReadAllText(Archive), File.ReadAllText(backup)));
        Assert.Equal(
            [string.Join(Environment.NewLine,
                App.Text("Error.DuringCompression", App.Text("Error.FileLocked", "result.zip")),
                App.Text("Error.OriginalKeptAt"), backup)],
            _messages.Errors);
        Assert.Equal(_messages.Errors, _messages.KeptOpen);
        Assert.True(MessageService.RetainedLocationsShown);
    }

    [Fact]
    public async Task Merged_AnOriginalLeftInTheBackup_IsReportedInADialogThatSurvivesCancellation()
    {
        PrepareSource();
        File.WriteAllText(MergedArchive, "old archive");
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        ArchiveProcessor.AfterOutputBackupForTest = path => File.WriteAllText(path, "other process");

        Assert.False(await CompressMergedAsync());

        var backup = Assert.Single(Directory.GetFiles(OutputDirectory, "*.lhamiel-bak-*"));
        Assert.EndsWith(backup, Assert.Single(_messages.KeptOpen));
    }

    [Fact]
    public async Task Extraction_AnOriginalThatCouldNotBeRestored_IsReportedInADialogThatStaysOpen()
    {
        PrepareSourceAndExistingArchive();
        var zip = Path.Combine(_temp.Path, "input.zip");
        ZipFile.CreateFromDirectory(Source, zip);
        var backup = Path.Combine(_temp.Path, "original.backup");
        var register = ArchiveExtractor.RegisterTempDirectoryImpl;
        ArchiveExtractor.RegisterTempDirectoryImpl = _ =>
            throw new RetainedBackupException(new InvalidOperationException("cause"), [backup]);
        try
        {
            await ArchiveProcessor.ExtractArchiveAsync(
                zip, Path.Combine(_temp.Path, "extracted"), outputToSameDirectory: false, progressWindow: null,
                cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            ArchiveExtractor.RegisterTempDirectoryImpl = register;
        }

        Assert.EndsWith(backup, Assert.Single(_messages.KeptOpen));
        Assert.True(MessageService.RetainedLocationsShown);
    }

    [Fact]
    public async Task AFileCreatedAfterTheBackup_IsKeptEvenWhenTheStagedOutputIsGone()
    {
        PrepareSourceAndExistingArchive();
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        ArchiveProcessor.AfterOutputBackupForTest = path =>
        {
            File.Delete(Assert.Single(Directory.GetFiles(OutputDirectory, "result.zip", SearchOption.AllDirectories)));
            File.WriteAllText(path, "other process");
        };

        Assert.False(await CompressAsync());

        Assert.Equal("other process", File.ReadAllText(Archive));
    }

    [Fact]
    public async Task Items_TheSameSourceGivenTwice_MakesOneArchive()
    {
        var source = WriteSource("x/a.txt", "x");
        Directory.CreateDirectory(OutputDirectory);
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog();

        await ArchiveProcessor.CompressItemsAsync(
            [source, source.ToUpperInvariant()], OutputDirectory, outputToSameDirectory: false, format: "zip",
            progressWindow: null!, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["a.zip"], OutputEntries);
    }

    [Fact]
    public async Task Merged_TheSameFolderGivenTwice_AddsEachEntryOnce()
    {
        var folder = Path.GetDirectoryName(WriteSource("x/a.txt", "x"))!;
        Directory.CreateDirectory(OutputDirectory);
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog();

        await ArchiveProcessor.CompressMergedAsync(
            [folder, folder + Path.DirectorySeparatorChar], OutputDirectory, outputToSameDirectory: false,
            format: "zip", progressWindow: null, cancellationToken: TestContext.Current.CancellationToken);

        using var zip = ZipFile.OpenRead(Path.Combine(OutputDirectory, "x.zip"));
        Assert.Equal(["x/a.txt"], zip.Entries.Select(e => e.FullName));
    }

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

    [Fact]
    public async Task AcceptingTheOverwriteOfAReadOnlyArchive_LeavesNoBackup()
    {
        PrepareSourceAndExistingArchive();
        File.SetAttributes(Archive, FileAttributes.ReadOnly);
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        var result = await CompressAsync();

        Assert.Equal((true, "result.zip"), (result, string.Join(",", OutputEntries)));
    }

    private string WriteSource(string relativePath, string content)
    {
        var path = Path.Combine(_temp.Path, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Merged_KeepingBothSides_GivesUniqueEntryNames()
    {
        string[] sources = [WriteSource("x/a.txt", "x"), WriteSource("y/a.txt", "y"), WriteSource("z/a_1.txt", "z")];
        Directory.CreateDirectory(OutputDirectory);
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog();

        await ArchiveProcessor.CompressMergedAsync(
            sources, OutputDirectory, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        using var zip = ZipFile.OpenRead(Path.Combine(OutputDirectory, "a.zip"));
        var entries = zip.Entries.Select(e =>
        {
            using var reader = new StreamReader(e.Open());
            return $"{e.FullName}={reader.ReadToEnd()}";
        }).Order(StringComparer.Ordinal);
        Assert.Equal(["a.txt=x", "a_1.txt=z", "a_2.txt=y"], entries);
    }

    [Fact]
    public async Task Items_KeepingBothSides_AvoidsAnotherItemsOutputName()
    {
        string[] sources = [WriteSource("x/a.txt", "x"), WriteSource("y/a.txt", "y"), WriteSource("z/a_1.txt", "z")];
        Directory.CreateDirectory(OutputDirectory);
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog();

        await ArchiveProcessor.CompressItemsAsync(
            sources, OutputDirectory, outputToSameDirectory: false, format: "zip", progressWindow: null!,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["a.zip", "a_1.zip", "a_2.zip"], OutputEntries.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Merged_AFolderNameWithDots_IsKeptAsTheArchiveName()
    {
        var folder = Path.GetDirectoryName(WriteSource("MyApp 1.0.5/a.txt", "a"))!;
        Directory.CreateDirectory(OutputDirectory);

        await ArchiveProcessor.CompressMergedAsync(
            [folder], OutputDirectory, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["MyApp 1.0.5.zip"], OutputEntries);
    }

    [Fact]
    public async Task Item_NamesThatOnlyDifferInUnicodeForm_AreBothKept()
    {
        WriteSource("photos/é.txt", "composed");
        var folder = Path.GetDirectoryName(WriteSource("photos/" + "é".Normalize(System.Text.NormalizationForm.FormD) + ".txt", "decomposed"))!;
        Directory.CreateDirectory(OutputDirectory);
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog();

        Assert.True(await CompressFolderAsync(folder, DirectoryStructureMode.IncludeRoot));

        using var zip = ZipFile.OpenRead(Archive);
        Assert.Equal(["photos/é.txt", "photos/é_1.txt"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Item_AFolderWithNothingToAdd_SaysSoInsteadOfReportingAnAccessFailure()
    {
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(OutputDirectory);

        Assert.False(await CompressFolderAsync(Source, DirectoryStructureMode.ExcludeRoot));

        Assert.Empty(_messages.Errors);
        Assert.Equal([App.Text("Notify.NothingToCompress")], _messages.Infos);
        Assert.Empty(OutputEntries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merged_AFolderWithTheOutputName_IsReplacedOnlyWhenTheUserAgrees(bool allow)
    {
        PrepareSource();
        Directory.CreateDirectory(MergedArchive);
        File.WriteAllText(Path.Combine(MergedArchive, "old.txt"), "old");
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow);

        Assert.Equal(allow, await CompressMergedAsync());

        Assert.Equal((allow, !allow), (File.Exists(MergedArchive), File.Exists(Path.Combine(MergedArchive, "old.txt"))));
        Assert.Empty(_messages.Errors);
    }

    /// <summary>出力と同じ名前のフォルダーが圧縮する対象と重なるとき、同意があっても置き換えず中身を残す。</summary>
    [Theory]
    [InlineData("merged")]
    [InlineData("batch")]
    [InlineData("inside")]
    [InlineData("outer")]
    public async Task AFolderHoldingTheSources_IsNeverReplacedByTheArchive(string layout)
    {
        var text = WriteSource("work/foo.txt", "text");
        var important = WriteSource("work/foo.zip/important.txt", "important");
        var inner = WriteSource("work/foo.zip/foo.txt", "inner");
        var work = Path.GetDirectoryName(text)!;
        var folder = Path.GetDirectoryName(important)!;
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        var token = TestContext.Current.CancellationToken;

        if (layout == "merged")
            Assert.False(await ArchiveProcessor.CompressMergedAsync(
                [text, folder], work, outputToSameDirectory: true, format: "zip", progressWindow: null, cancellationToken: token));
        else if (layout == "batch")
            await ArchiveProcessor.CompressItemsAsync(
                [text, folder], work, outputToSameDirectory: true, format: "zip", progressWindow: null!, cancellationToken: token);
        else
            Assert.False(await ArchiveProcessor.CompressItemAsync(
                layout == "inside" ? inner : work, work, outputToSameDirectory: false, format: "zip", progressWindow: null,
                cancellationToken: token, overrideOutputPath: folder));

        Assert.Equal("important", File.ReadAllText(important));
        Assert.Equal([App.Text("Error.DuringCompression", App.Text("Error.OutputReplacesSource", folder))], _messages.Errors);
    }

    [Fact]
    public async Task Batch_AnArchiveThatIsAlsoASource_IsNotReplaced()
    {
        var text = WriteSource("work/foo.txt", "text");
        var archive = WriteSource("work/foo.zip", "original");
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog();

        await ArchiveProcessor.CompressItemsAsync(
            [text, archive], _temp.Path, outputToSameDirectory: true, format: "zip", progressWindow: null!,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("original", File.ReadAllText(archive));
        Assert.True(File.Exists(Path.Combine(_temp.Path, "work", "foo_1.zip")));
    }

    [Fact]
    public async Task AnArchiveCompressedOntoItself_EndsUpInsideTheNewArchive()
    {
        var archive = WriteSource("work/foo.zip", "original");
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        Assert.True(await ArchiveProcessor.CompressItemAsync(
            archive, _temp.Path, outputToSameDirectory: true, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken));

        using var zip = ZipFile.OpenRead(archive);
        Assert.Equal(("foo.zip", 8L), (Assert.Single(zip.Entries).FullName, zip.Entries[0].Length));
    }

    [Fact]
    public async Task Merged_ASourceAtTheOutputThatIsLeftOutOfTheArchive_IsNotReplaced()
    {
        var archive = WriteSource("work/foo.zip", "original");
        var other = WriteSource("other/foo.zip", "other");
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog(skipPath: archive);

        Assert.False(await ArchiveProcessor.CompressMergedAsync(
            [archive, other], _temp.Path, outputToSameDirectory: true, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("original", File.ReadAllText(archive));
        Assert.Equal([App.Text("Error.DuringCompression", App.Text("Error.OutputReplacesSource", archive))], _messages.Errors);
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("lzh")]
    public async Task Merged_ASourceAtTheOutputThatCannotBeRead_IsNotReplaced(string format)
    {
        var archive = WriteSource("work/foo." + format, "original");
        var other = WriteSource("work/b.txt", "other");
        var file = new FileInfo(archive);
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = file.GetAccessControl();
        security.AddAccessRule(rule);
        file.SetAccessControl(security);
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        try
        {
            Assert.False(await ArchiveProcessor.CompressMergedAsync(
                [archive, other], _temp.Path, outputToSameDirectory: true, format: format, progressWindow: null,
                cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            file = new FileInfo(archive);
            security = file.GetAccessControl();
            security.RemoveAccessRule(rule);
            file.SetAccessControl(security);
        }

        Assert.Equal("original", File.ReadAllText(archive));
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("lzh")]
    public async Task Merged_ASourceAtTheOutputThatVanishesBeforeBeingAdded_FailsTheCompression(string format)
    {
        var archive = WriteSource("work/foo." + format, "original");
        var other = WriteSource("work/b.txt", "other");
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);
        ArchiveProcessor.EnsureDiskSpaceAsyncImpl = (_, _, _, _) =>
        {
            File.Move(archive, archive + ".away");
            return Task.FromResult(true);
        };

        Assert.False(await ArchiveProcessor.CompressMergedAsync(
            [archive, other], _temp.Path, outputToSameDirectory: true, format: format, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(File.Exists(archive));
        Assert.Equal([App.Text("Error.DuringCompression", App.Text("Error.OutputReplacesSource", archive))], _messages.Errors);
    }

    [Fact]
    public async Task Batch_ASourceLeftOutInTheConflictDialog_IsNotReplaced()
    {
        var text = WriteSource("work/foo.txt", "text");
        var archive = WriteSource("work/foo.zip", "original");
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog(skipPath: archive);

        Assert.False(await ArchiveProcessor.CompressItemsAsync(
            [text, archive], _temp.Path, outputToSameDirectory: true, format: "zip", progressWindow: null!,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("original", File.ReadAllText(archive));
    }

    /// <summary>同じフォルダーを、この PC の管理共有を経由した表記へ変える。管理共有へ届かない環境では飛ばす。</summary>
    private static string ThroughShare(string path)
    {
        var share = $@"\\localhost\{path[0]}$\{path[3..]}";
        Assert.SkipUnless(File.Exists(share) || Directory.Exists(share), "この PC の管理共有へ届かない");
        return share;
    }

    [Theory]
    [InlineData("file")]
    [InlineData("same")]
    [InlineData("inside")]
    [InlineData("outer")]
    public async Task ASourceNamedThroughAShare_IsRecognizedAsTheOutput(string layout)
    {
        var first = WriteSource(layout == "file" ? "other/foo.zip" : "work/foo.txt", "text");
        var kept = WriteSource(layout == "file" ? "work/foo.zip" : "work/foo.zip/important.txt", "important");
        var output = Path.Combine(_temp.Path, "work", "foo.zip");
        var source = ThroughShare(layout switch
        {
            "inside" => kept,
            "outer" => Path.GetDirectoryName(output)!,
            _ => output,
        });
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog(skipPath: source);

        await ArchiveProcessor.CompressMergedAsync(
            [first, source], Path.GetDirectoryName(output)!, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("important", File.ReadAllText(kept));
        Assert.Equal([App.Text("Error.DuringCompression", App.Text("Error.OutputReplacesSource", output))], _messages.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOutputNamedInTwoWays_IsReplacedWhenOneOfThemIsArchived(bool archiveAlias)
    {
        var output = WriteSource("work/foo.zip", "original");
        var alias = ThroughShare(output);
        ArchiveProcessor.ConflictDialogImpl = new SelectAllDialog(skipPath: archiveAlias ? output : alias);

        Assert.True(await ArchiveProcessor.CompressMergedAsync(
            [alias, output], Path.GetDirectoryName(output)!, outputToSameDirectory: true, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken));

        using var archive = System.IO.Compression.ZipFile.OpenRead(output);
        using var reader = new StreamReader(Assert.Single(archive.Entries).Open());
        Assert.Equal("original", reader.ReadToEnd());
    }

    /// <summary>共有のルート（ADMIN$ は Windows フォルダー）より上の階層で重なる組み合わせ。</summary>
    [Fact]
    public void AFolderAboveTheShareRoot_ContainsTheSharedPath()
    {
        const string share = @"\\localhost\ADMIN$";
        Assert.SkipUnless(Directory.Exists(share + @"\System32"), "この PC の管理共有へ届かない");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var drive = Path.GetPathRoot(windows)!;

        Assert.True(OutputPathIdentity.IsSameOrInside(drive, share + @"\System32"));
        Assert.True(OutputPathIdentity.IsSameOrInside(drive, share + @"\System32\missing\a.txt"));
        Assert.True(OutputPathIdentity.IsSameOrInside($@"\\localhost\{drive[0]}$", share + @"\System32"));
        Assert.True(OutputPathIdentity.IsSameLocation(Path.Combine(windows, "missing.zip"), share + @"\missing.zip"));
        Assert.False(OutputPathIdentity.IsSameOrInside(Path.Combine(windows, "System32"), share + @"\Fonts"));
        Assert.False(OutputPathIdentity.IsSameOrInside(share + @"\System32", drive));
    }

    [Fact]
    public async Task AnUnrelatedSourceOnAShare_DoesNotBlockTheOverwrite()
    {
        var text = WriteSource("work/foo.txt", "text");
        var output = WriteSource("work/foo.zip", "old");
        var source = ThroughShare(WriteSource("other/foo.zip", "other"));
        ArchiveProcessor.ConflictDialogImpl = new OverwriteDialog(allow: true);

        Assert.True(await ArchiveProcessor.CompressMergedAsync(
            [text, source], Path.GetDirectoryName(text)!, outputToSameDirectory: true, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.NotEqual("old", File.ReadAllText(output));
        Assert.Equal("other", File.ReadAllText(source));
    }

    private Task<bool> CompressFolderAsync(string folder, DirectoryStructureMode mode) =>
        ArchiveProcessor.CompressItemAsync(
            folder, OutputDirectory, outputToSameDirectory: false, format: "zip", progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken, overrideOutputPath: Archive,
            settingsSnapshot: new Settings { DirectoryStructureMode = mode, IsPasswordProtectionEnabled = false });

    private sealed class SelectAllDialog(string? skipPath = null) : IConflictDialogService
    {
        public Task<bool> CanOverwriteFromBackgroundAsync(
            IReadOnlyList<string> sourcePaths, string destinationPath, Window? parentWindow, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<(Models.FileConflictResult result, List<(string fullPath, string relativePath)> selectedFiles)>
            ShowFromBackgroundAsync(List<Models.FileConflictGroup> groups, Window? parentWindow, bool isTwoPane = true, CancellationToken cancellationToken = default)
            => Task.FromResult((
                Models.FileConflictResult.Continue,
                groups.SelectMany(g => g.Entries.Where(e => e.FullPath != skipPath).Select(e => (e.FullPath, g.ConflictingName))).ToList()));
    }

    private sealed class OverwriteDialog(bool allow) : IConflictDialogService
    {
        public Task<bool> CanOverwriteFromBackgroundAsync(
            IReadOnlyList<string> sourcePaths, string destinationPath, Window? parentWindow, CancellationToken cancellationToken = default)
            => Task.FromResult(allow);

        public Task<(Models.FileConflictResult result, List<(string fullPath, string relativePath)> selectedFiles)>
            ShowFromBackgroundAsync(List<Models.FileConflictGroup> groups, Window? parentWindow, bool isTwoPane = true, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
