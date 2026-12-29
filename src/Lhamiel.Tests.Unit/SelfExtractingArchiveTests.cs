using Avalonia.Controls;
using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Lhamiel.View;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 自己展開 EXE（MZ で始まるスタブの後ろに書庫が続くファイル）の展開テスト。
/// </summary>
[Collection("ArchiveProcessor")]
public class SelfExtractingArchiveTests(HeaderEncryptedArchiveFixture fixture)
    : IClassFixture<HeaderEncryptedArchiveFixture>, IDisposable
{
    private readonly IMessageService _originalMessage = ArchiveProcessor.MessageServiceImpl;
    private readonly IUiDispatcher _originalDispatcher = ArchiveProcessor.UiDispatcherImpl;
    private readonly IPasswordDialogService _originalPassword = ArchiveProcessor.PasswordDialogImpl;
    private readonly TestDirectory _temp = TestDirectory.Create("SelfExtracting");

    public void Dispose()
    {
        ArchiveProcessor.MessageServiceImpl = _originalMessage;
        ArchiveProcessor.UiDispatcherImpl = _originalDispatcher;
        ArchiveProcessor.PasswordDialogImpl = _originalPassword;
        _temp.Dispose();
    }

    private sealed class FixedPasswordDialog : IPasswordDialogService
    {
        public int CallCount;

        public Task<string?> PromptForPasswordAsync(
            string archiveDisplayName, PasswordDialogMode mode, bool isRetry, Window? parentWindow, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult<string?>(HeaderEncryptedArchiveFixture.Password);
        }
    }

    private string MakeExecutable(string archive)
    {
        var path = Path.Combine(_temp.Path, "setup.exe");
        var stub = new byte[512];
        stub[0] = (byte)'M';
        stub[1] = (byte)'Z';
        File.WriteAllBytes(path, [.. stub, .. File.ReadAllBytes(archive)]);
        return path;
    }

    private async Task<string> ExtractToOutput(string executable)
    {
        var messages = new RecordingMessageService();
        ArchiveProcessor.MessageServiceImpl = messages;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();

        var (outputPath, _) = await ArchiveProcessor.ExtractArchiveAsync(
            executable, Path.Combine(_temp.Path, "out"), outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsSnapshot: new Settings { CreateArchiveNameFolder = true },
            allowSelfExtractingExecutable: true);

        Assert.Empty(messages.Errors);
        return Assert.IsType<string>(outputPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 内側の書庫を展開する(bool sevenZip)
    {
        var source = Path.Combine(_temp.Path, "inner.txt");
        await File.WriteAllTextAsync(source, "inner", TestContext.Current.CancellationToken);
        var archive = Path.Combine(_temp.Path, sevenZip ? "inner.7z" : "inner.zip");
        if (sevenZip)
        {
            await ArchiveCompressor.CompressFilesAsync(
                [source], archive, Format.SevenZip,
                cancellationToken: TestContext.Current.CancellationToken, settingsOverride: new Settings());
        }
        else
        {
            ExtractorTestFiles.Zip(archive, ("inner.txt", "inner"));
        }

        var output = await ExtractToOutput(MakeExecutable(archive));

        Assert.Equal(["inner.txt=inner"], ExtractorTestFiles.Snapshot(output));
    }

    [Fact]
    public async Task ヘッダー暗号化した書庫はPEとして成功せずパスワードを聞いて展開する()
    {
        var executable = MakeExecutable(fixture.HeaderEncryptedArchive);
        var dialog = new FixedPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = dialog;

        Assert.True(ArchiveExtractor.GetArchiveStructureInfo(executable).OpenFailed);
        var output = await ExtractToOutput(executable);

        Assert.Equal(1, dialog.CallCount);
        Assert.Equal(
            HeaderEncryptedArchiveFixture.SecretContent,
            await File.ReadAllTextAsync(
                Path.Combine(output, "data", "secret.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task 書庫を含まないEXEは内部データを出さず非対応として失敗する()
    {
        var executable = Path.Combine(_temp.Path, "plain.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), executable);
        var messages = new RecordingMessageService();
        ArchiveProcessor.MessageServiceImpl = messages;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();
        var dialog = new FixedPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = dialog;
        var output = Path.Combine(_temp.Path, "out");

        var result = await ArchiveProcessor.ExtractArchiveAsync(
            executable, output, outputToSameDirectory: false, progressWindow: null,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsSnapshot: new Settings(), allowSelfExtractingExecutable: true);

        Assert.Null(result.outputPath);
        Assert.Equal(0, dialog.CallCount);
        Assert.StartsWith(App.Text("ErrorHandler.UnsupportedFormat"), Assert.Single(messages.Errors));
        Assert.False(Directory.Exists(output));
    }
}
