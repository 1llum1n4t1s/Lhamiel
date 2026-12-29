using Avalonia.Controls;
using Lhamiel.Util;
using Lhamiel.View;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 展開に失敗したときの案内の分類と、展開中の監視・競合で失敗させる経路のテスト。
/// </summary>
[Collection("ArchiveProcessor")]
public class ArchiveExtractionFailureTests : IDisposable
{
    private readonly IMessageService _originalMessage = ArchiveProcessor.MessageServiceImpl;
    private readonly IUiDispatcher _originalDispatcher = ArchiveProcessor.UiDispatcherImpl;
    private readonly IPasswordDialogService _originalPassword = ArchiveProcessor.PasswordDialogImpl;
    private readonly Func<string, long, CancellationTokenSource, DiskSpaceChecker.PeriodicCheck> _originalMonitor =
        ArchiveExtractor.StartPeriodicCheckImpl;
    private readonly TestDirectory _temp = TestDirectory.Create("ExtractFailure");
    private readonly RecordingMessageService _messages = new();
    private readonly CancellingPasswordDialog _password = new();

    public ArchiveExtractionFailureTests()
    {
        ArchiveProcessor.MessageServiceImpl = _messages;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();
        ArchiveProcessor.PasswordDialogImpl = _password;
    }

    public void Dispose()
    {
        ArchiveProcessor.MessageServiceImpl = _originalMessage;
        ArchiveProcessor.UiDispatcherImpl = _originalDispatcher;
        ArchiveProcessor.PasswordDialogImpl = _originalPassword;
        ArchiveExtractor.StartPeriodicCheckImpl = _originalMonitor;
        ArchiveExtractor.BeforePublishForTest = null;
        ArchiveExtractor.AfterBackupForTest = null;
        ArchiveExtractor.AfterDirectoryMovedForTest = null;
        ArchiveExtractor.ExtractionVolumeKeyImpl = DiskSpaceChecker.GetVolumeKey;
        _temp.Dispose();
    }

    private sealed class CancellingPasswordDialog : IPasswordDialogService
    {
        public int CallCount;

        public Task<string?> PromptForPasswordAsync(
            string archiveDisplayName, PasswordDialogMode mode, bool isRetry, Window? parentWindow, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult<string?>(null);
        }
    }

    private Task<(string? outputPath, ArchiveExtractor.ArchiveStructureInfo? structureInfo)> Extract(string archive) =>
        ArchiveProcessor.ExtractArchiveAsync(
            archive, Path.Combine(_temp.Path, "out"), outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsSnapshot: new Settings());

    private void AssertSingleError(string messageKey) =>
        Assert.StartsWith(App.Text(messageKey), Assert.Single(_messages.Errors));

    [Fact]
    public async Task 破損したZIPは破損の案内になる()
    {
        var zip = Path.Combine(_temp.Path, "broken.zip");
        await File.WriteAllBytesAsync(zip, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4, 5, 6, 7, 8], TestContext.Current.CancellationToken);

        var result = await Extract(zip);

        Assert.Null(result.outputPath);
        AssertSingleError("ErrorHandler.Corrupted");
    }

    [Theory]
    [InlineData("locked.zip")]
    [InlineData("locked.7z")]
    public async Task 排他ロック中の書庫はパスワードを聞かず使用中の案内になる(string name)
    {
        var archive = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, name), ("a.txt", "a"));
        using var holder = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await Extract(archive);

        Assert.Null(result.outputPath);
        Assert.Equal(0, _password.CallCount);
        AssertSingleError("ErrorHandler.FileInUse");
    }

    [Fact]
    public async Task 展開中の容量不足は取消ではなく失敗として通知する()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "full.zip"), ("a.txt", "a"));
        var real = _originalMonitor;
        ArchiveExtractor.StartPeriodicCheckImpl = (outputPath, required, cts) =>
        {
            if (!outputPath.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase))
                return real(outputPath, required, cts);
            var check = new DiskSpaceChecker.PeriodicCheck(new CancellationTokenSource());
            check.MarkShortage();
            cts.Cancel();
            return check;
        };

        var results = await ArchiveProcessor.ExtractArchivesAsync(
            [zip], Path.Combine(_temp.Path, "out"), outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(results);
        AssertSingleError("ErrorHandler.DiskFull");
    }

    [Fact]
    public async Task 展開中に現れた出力先は確認なしに置き換えない()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "late.zip"), ("a.txt", "new"));
        var output = Path.Combine(_temp.Path, "late");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
            zip, output,
            progressCallback: _ => ExtractorTestFiles.Write(Path.Combine(output, "other.txt"), "keep"),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["other.txt=keep"], ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public async Task 確認していない既存の出力先は置き換えない()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "exists.zip"), ("a.txt", "new"));
        var output = Path.Combine(_temp.Path, "exists");
        ExtractorTestFiles.Write(Path.Combine(output, "a.txt"), "keep");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
            zip, output, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["a.txt=keep"], ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public async Task 確認対象の一覧に後から現れた項目は置き換えない()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "root.zip"), ("a.txt", "new"));
        var output = Path.Combine(_temp.Path, "parent");
        Directory.CreateDirectory(output);
        var target = Path.Combine(output, "a.txt");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
            zip, output,
            progressCallback: _ => ExtractorTestFiles.Write(target, "keep"),
            cancellationToken: TestContext.Current.CancellationToken,
            overwriteCheckPaths: [target]));

        Assert.Equal(["a.txt=keep"], ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public async Task 退避の後に現れたファイルは上書きせず失敗にする()
    {
        var source = Path.Combine(_temp.Path, "src");
        var output = Path.Combine(_temp.Path, "parent");
        var target = Path.Combine(output, "a.txt");
        ExtractorTestFiles.Write(Path.Combine(source, "a.txt"), "new");
        ExtractorTestFiles.Write(target, "original");
        ArchiveExtractor.AfterBackupForTest = path =>
        {
            if (path == target) ExtractorTestFiles.Write(target, "late");
        };

        var error = await Assert.ThrowsAsync<RetainedBackupException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            source, output, new Dictionary<string, string?> { ["a.txt"] = "a.txt" },
            TestContext.Current.CancellationToken));

        Assert.Equal("late", File.ReadAllText(target));
        var backup = Assert.Single(Directory.GetFiles(output, "*.Lhamiel_backup_*"));
        Assert.Equal([backup], error.RetainedBackups);
        Assert.Equal("original", File.ReadAllText(backup));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 退避物が見えなくなったら復元できなかった場所を知らせる(bool isDirectory)
    {
        var source = Path.Combine(_temp.Path, "src");
        var output = Path.Combine(_temp.Path, "parent");
        var target = Path.Combine(output, "item");
        ExtractorTestFiles.Write(Path.Combine(source, "item"), "new");
        ExtractorTestFiles.Write(isDirectory ? Path.Combine(target, "old.txt") : target, "original");
        string? backup = null;
        ArchiveExtractor.AfterBackupForTest = path =>
        {
            if (path != target) return;
            backup = Assert.Single(Directory.GetFileSystemEntries(output, "item.Lhamiel_backup_*"));
            Directory.Move(backup, Path.Combine(_temp.Path, "hidden"));
            throw new IOException("disconnected");
        };

        var error = await Assert.ThrowsAsync<RetainedBackupException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            source, output, new Dictionary<string, string?> { ["item"] = "item" },
            TestContext.Current.CancellationToken));

        Assert.Equal([backup!], error.RetainedBackups);
        Assert.EndsWith(backup!, ArchiveErrorHandler.AnalyzeError(error, "a.zip", output).Details);
    }

    [Fact]
    public async Task ロールバックは移動したフォルダー内の他の項目を消さない()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "tree.zip"), ("dir/sub/a.txt", "new"), ("b.txt", "new-b"));
        var output = Path.Combine(_temp.Path, "parent");
        var folder = Path.Combine(output, "dir");
        Directory.CreateDirectory(output);
        ArchiveExtractor.AfterDirectoryMovedForTest = destination =>
        {
            if (destination != folder) return;
            ExtractorTestFiles.Write(Path.Combine(folder, "other.txt"), "keep");
            ExtractorTestFiles.Write(Path.Combine(output, "b.txt"), "late");
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
            zip, output,
            cancellationToken: TestContext.Current.CancellationToken,
            overwriteCheckPaths: [folder, Path.Combine(output, "b.txt")]));

        Assert.Equal(App.Text("Error.MoveFailed"), error.Message);
        Assert.Equal(["b.txt=late", "dir/", "dir/other.txt=keep"], ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public void 親の無い展開先と別ボリュームの親では展開先の中に一時フォルダーを置く()
    {
        static string? SameVolume(string path) => @"\\?\Volume{v}";
        var parent = Path.Combine(_temp.Path, "parent");
        var output = Path.Combine(parent, "out");

        Assert.Equal([parent, output], ArchiveExtractor.GetExtractionTempBaseCandidates(output, true, SameVolume));
        Assert.Equal([parent], ArchiveExtractor.GetExtractionTempBaseCandidates(output, false, SameVolume));
        Assert.Equal([output], ArchiveExtractor.GetExtractionTempBaseCandidates(output, true, path => path));
        Assert.Equal([@"C:\"], ArchiveExtractor.GetExtractionTempBaseCandidates(@"C:\", true, SameVolume));
        Assert.Equal([@"\\server\share"], ArchiveExtractor.GetExtractionTempBaseCandidates(@"\\server\share", true, SameVolume));
    }

    [Fact]
    public void ボリュームを特定できない展開先では親より展開先の中を先にする()
    {
        var parent = Path.Combine(_temp.Path, "parent");
        var output = Path.Combine(parent, "out");

        Assert.Equal([output, parent], ArchiveExtractor.GetExtractionTempBaseCandidates(output, true, _ => @"\\server\share\"));
        Assert.Equal([parent], ArchiveExtractor.GetExtractionTempBaseCandidates(output, false, _ => @"\\server\share\"));
        Assert.Equal([output], ArchiveExtractor.GetExtractionTempBaseCandidates(output, true, _ => null));
    }

    /// <summary>親を別ボリュームに見せて、一時フォルダーを展開先の中に置かせる。</summary>
    private void PlaceTempInside(string output) =>
        ArchiveExtractor.ExtractionVolumeKeyImpl = path =>
            path.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase)
                ? (path.StartsWith(output, StringComparison.OrdinalIgnoreCase) ? "output" : "other")
                : DiskSpaceChecker.GetVolumeKey(path);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 展開先の中の一時フォルダーは展開結果に含めず後始末する(bool failDuringMove)
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "inside.zip"), ("dir/a.txt", "new"), ("b.txt", "new-b"));
        var output = Path.Combine(_temp.Path, "parent");
        ExtractorTestFiles.Write(Path.Combine(output, "old.txt"), "keep");
        PlaceTempInside(output);
        var tempsInside = 0;
        ArchiveExtractor.BeforePublishForTest = path =>
        {
            if (path == output) tempsInside = Directory.GetDirectories(output, "Lhamiel_Extract_*").Length;
        };
        ArchiveExtractor.AfterDirectoryMovedForTest = destination =>
        {
            if (failDuringMove && destination == Path.Combine(output, "dir"))
                ExtractorTestFiles.Write(Path.Combine(output, "b.txt"), "late");
        };

        var extract = () => ArchiveExtractor.ExtractArchive(
            zip, output, cancellationToken: TestContext.Current.CancellationToken,
            overwriteCheckPaths: [Path.Combine(output, "dir"), Path.Combine(output, "b.txt")]);
        if (failDuringMove)
            Assert.Equal(App.Text("Error.MoveFailed"), (await Assert.ThrowsAsync<InvalidOperationException>(extract)).Message);
        else
            await extract();

        Assert.Equal(1, tempsInside);
        string[] expected = failDuringMove
            ? ["b.txt=late", "old.txt=keep"]
            : ["b.txt=new-b", "dir/", "dir/a.txt=new", "old.txt=keep"];
        Assert.Equal(expected, ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public async Task 別ボリュームの一時フォルダーしか作れないときは展開前に失敗する()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "temp.zip"), ("a.txt", "new"));
        var blocker = Path.Combine(_temp.Path, "blocker");
        File.WriteAllText(blocker, "file");
        ArchiveExtractor.ExtractionVolumeKeyImpl = path =>
            path.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase) ? "output" : "temp";
        var extracted = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
            zip, Path.Combine(blocker, "out"), progressCallback: _ => extracted = true,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(App.Text("Error.PreparationFailed"), error.Message);
        Assert.False(extracted);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData("dst_1", true)]
    [InlineData("dst_1", false)]
    public async Task 既存ファイルを残す決定の後に宛先が変わったら配置しない(string? decision, bool becameFolder)
    {
        var source = Path.Combine(_temp.Path, "src");
        var destination = Path.Combine(_temp.Path, "dst");
        ExtractorTestFiles.Write(Path.Combine(source, "a.txt"), "a");
        if (becameFolder)
            Directory.CreateDirectory(destination);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            source, destination, new Dictionary<string, string?> { [""] = decision },
            TestContext.Current.CancellationToken));

        Assert.False(File.Exists(Path.Combine(destination, "a.txt")));
        Assert.False(Path.Exists(Path.Combine(_temp.Path, "dst_1")));
    }

    [Fact]
    public async Task 既存対象の退避直後にキャンセル_原本が復元される()
    {
        var source = Path.Combine(_temp.Path, "src");
        var output = Path.Combine(_temp.Path, "parent");
        var first = Path.Combine(output, "a.txt");
        ExtractorTestFiles.Write(Path.Combine(source, "a.txt"), "new-a");
        ExtractorTestFiles.Write(Path.Combine(source, "b.txt"), "new-b");
        ExtractorTestFiles.Write(first, "orig-a");
        using var cts = new CancellationTokenSource();
        ArchiveExtractor.AfterBackupForTest = path =>
        {
            if (path == first) cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            source, output, new Dictionary<string, string?> { ["a.txt"] = "a.txt" }, cts.Token));

        Assert.Equal(["a.txt=orig-a"], ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public async Task 配置を取り消して戻せなかった原本の場所を知らせる()
    {
        var source = Path.Combine(_temp.Path, "src");
        var output = Path.Combine(_temp.Path, "parent");
        var first = Path.Combine(output, "a.txt");
        ExtractorTestFiles.Write(Path.Combine(source, "a.txt"), "new");
        ExtractorTestFiles.Write(Path.Combine(source, "b.txt"), "new-b");
        ExtractorTestFiles.Write(first, "original");
        using var cts = new CancellationTokenSource();
        string? backup = null;
        ArchiveExtractor.AfterBackupForTest = path =>
        {
            if (path != first) return;
            backup = Assert.Single(Directory.GetFiles(output, "a.txt.Lhamiel_backup_*"));
            File.Move(backup, Path.Combine(_temp.Path, "hidden"));
            cts.Cancel();
        };

        var error = await Assert.ThrowsAsync<RetainedBackupException>(() => ArchiveExtractor.MoveExtractedFilesAsync(
            source, output, new Dictionary<string, string?> { ["a.txt"] = "a.txt" }, cts.Token));

        Assert.Equal([backup!], error.RetainedBackups);
        Assert.IsType<OperationCanceledException>(error.InnerException);
        var info = ArchiveErrorHandler.AnalyzeError(error, "a.zip", output);
        Assert.Equal(App.Text("Progress.Cancelled"), info.Message);
        Assert.EndsWith(backup!, info.Details);
    }

    [Fact]
    public async Task 追跡登録に失敗したら一時フォルダーを作らず別の場所も試さない()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "track.zip"), ("a.txt", "new"));
        var output = Path.Combine(_temp.Path, "parent");
        var real = ArchiveExtractor.RegisterTempDirectoryImpl;
        var attempts = 0;
        ArchiveExtractor.RegisterTempDirectoryImpl = path =>
        {
            if (!path.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase))
                return real(path);
            attempts++;
            return false;
        };
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
                zip, output, cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal(App.Text("Error.PreparationFailed"), error.Message);
        }
        finally
        {
            ArchiveExtractor.RegisterTempDirectoryImpl = real;
        }

        Assert.Equal(1, attempts);
        Assert.Empty(Directory.GetDirectories(_temp.Path, "Lhamiel_*", SearchOption.AllDirectories));
    }

    [Fact]
    public void 一時フォルダーを作れなければ追跡登録を残さない()
    {
        var blocker = Path.Combine(_temp.Path, "blocker");
        File.WriteAllText(blocker, "file");
        var real = ArchiveExtractor.RegisterTempDirectoryImpl;
        string? registered = null;
        ArchiveExtractor.RegisterTempDirectoryImpl = path =>
        {
            if (path.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase))
                registered = path;
            return real(path);
        };
        try
        {
            Assert.ThrowsAny<IOException>(() => ArchiveExtractor.CreateTempDirectory("Extract", blocker));
        }
        finally
        {
            ArchiveExtractor.RegisterTempDirectoryImpl = real;
        }

        Assert.NotNull(registered);
        var manifest = Path.Combine(Settings.AppDataDirectory, "tracked-temp-directories.txt");
        Assert.DoesNotContain(registered, File.Exists(manifest) ? File.ReadAllLines(manifest) : []);
    }

    [Fact]
    public async Task 追跡登録に失敗したら展開先の親フォルダーも作らない()
    {
        var zip = ExtractorTestFiles.Zip(Path.Combine(_temp.Path, "parent.zip"), ("a.txt", "new"));
        var missing = Path.Combine(_temp.Path, "missing");
        var real = ArchiveExtractor.RegisterTempDirectoryImpl;
        ArchiveExtractor.RegisterTempDirectoryImpl = path =>
            !path.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase) && real(path);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => ArchiveExtractor.ExtractArchive(
                zip, Path.Combine(missing, "out"), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            ArchiveExtractor.RegisterTempDirectoryImpl = real;
        }

        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void 一時フォルダーの作成が途中で失敗したら作った親を残さない()
    {
        var made = Path.Combine(_temp.Path, "made");

        Assert.ThrowsAny<IOException>(() =>
            ArchiveExtractor.CreateTempDirectory("Extract", Path.Combine(made, new string('a', 300))));

        Assert.False(Directory.Exists(made));
        Assert.True(Directory.Exists(_temp.Path));
    }

    [Fact]
    public async Task 同名ファイルを残して別名へ置いた場所を返す()
    {
        var source = Path.Combine(_temp.Path, "src");
        var destination = Path.Combine(_temp.Path, "dst");
        ExtractorTestFiles.Write(Path.Combine(source, "a.txt"), "a");
        ExtractorTestFiles.Write(destination, "existing");
        string? resolved = null;

        await ArchiveExtractor.MoveExtractedFilesAsync(
            source, destination, new Dictionary<string, string?> { [""] = "dst_1" },
            TestContext.Current.CancellationToken, path => resolved = path);

        Assert.Equal(Path.Combine(_temp.Path, "dst_1"), resolved);
    }
}
