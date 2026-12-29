using Avalonia.Controls;
using Cube.FileSystem.SevenZip;
using Lhamiel.Util;
using Lhamiel.View;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 実 7z (パスワード付き) を作るテストのひな形。クラスに 1 回だけ作り、各テストは自分のフォルダーへ
/// コピーして使う（パスワード付き 7z の作成を毎テスト払わず、テスト間の隔離はコピーで保つ）。
/// どちらの 7z も、アーカイブ名と同名のルートフォルダー "data" の中に secret.txt (内容 "hello-he") を 1 つ持つ。
/// </summary>
public sealed class HeaderEncryptedArchiveFixture : IAsyncLifetime
{
    public const string Password = "he-test-password";
    public const string SecretContent = "hello-he";

    private readonly TestDirectory _root = TestDirectory.Create("LhamielHeFixture");

    /// <summary>he=on (ヘッダ暗号化): パスワード無しでは開けない。</summary>
    public string HeaderEncryptedArchive => Path.Combine(_root.Path, "he-on", "data.7z");

    /// <summary>he=off (ヘッダ可視・中身のみ暗号化): 展開中の AsyncPasswordQuery 経路に入る。</summary>
    public string HeaderVisibleArchive => Path.Combine(_root.Path, "he-off", "data.7z");

    public async ValueTask InitializeAsync()
    {
        await CreateAsync("he-on", encryptFileNames: true);
        await CreateAsync("he-off", encryptFileNames: false);
    }

    public ValueTask DisposeAsync()
    {
        _root.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task CreateAsync(string subdirectory, bool encryptFileNames)
    {
        var folder = Path.Combine(_root.Path, subdirectory, "data");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "secret.txt"), SecretContent, TestContext.Current.CancellationToken);

        await ArchiveCompressor.CompressFilesAsync(
            [folder], Path.Combine(_root.Path, subdirectory, "data.7z"), Format.SevenZip,
            cancellationToken: TestContext.Current.CancellationToken,
            settingsOverride: new Settings { DirectoryStructureMode = DirectoryStructureMode.IncludeRoot },
            password: Password, encryptFileNames: encryptFileNames);
    }
}

/// <summary>
/// he=on (ヘッダ暗号化) 7z の構造解析・展開・CRC 検証フローのテスト (codex P2 #3384706128)。
/// 7z.dll はヘッダ暗号化アーカイブをパスワード無しで開くと ctor で SevenZipException
/// (IsNotArc) を投げ「破損」と区別できない (実機確認済み)。このため:
/// - <see cref="ArchiveExtractor.GetArchiveStructureInfo"/> は OpenFailed=true を返し、
///   呼び出し側 (ArchiveProcessor) がパスワード確認 → password 付き再解析を行う
/// - 検証済みパスワードは knownPassword として展開・CRC 検証へ引き回され、再ダイアログを防ぐ
/// PasswordDialogImpl を差し替えるため ArchiveProcessor コレクションで排他実行。
/// </summary>
[Collection("ArchiveProcessor")]
public class HeaderEncryptedArchiveTests(HeaderEncryptedArchiveFixture fixture)
    : IClassFixture<HeaderEncryptedArchiveFixture>, IDisposable
{
    private const string Password = HeaderEncryptedArchiveFixture.Password;
    private const string SecretContent = HeaderEncryptedArchiveFixture.SecretContent;

    private readonly IPasswordDialogService _origPwd = ArchiveProcessor.PasswordDialogImpl;
    private readonly IMessageService _origMsg = ArchiveProcessor.MessageServiceImpl;
    private readonly IUiDispatcher _origUi = ArchiveProcessor.UiDispatcherImpl;
    private readonly TestDirectory _temp = TestDirectory.Create("LhamielHeTests");

    public void Dispose()
    {
        ArchiveProcessor.PasswordDialogImpl = _origPwd;
        ArchiveProcessor.MessageServiceImpl = _origMsg;
        ArchiveProcessor.UiDispatcherImpl = _origUi;
        _temp.Dispose();
    }

    /// <summary>
    /// 展開ダイアログ呼び出しを記録するスタブ。null (キャンセル) を返す。
    /// knownPassword が正しく機能していればこのスタブは一度も呼ばれない。
    /// </summary>
    private sealed class CountingPasswordDialog : IPasswordDialogService
    {
        public int CallCount;

        public Task<string?> PromptForPasswordAsync(
            string archiveDisplayName,
            PasswordDialogMode mode,
            bool isRetry,
            Window? parentWindow,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult<string?>(null);
        }
    }

    /// <summary>
    /// 常に間違ったパスワードを返すスタブ (呼び出し回数を記録)。
    /// 構造解析の試行上限テストで「上限後に展開段の再プロンプトが出ない」ことの検証に使う。
    /// </summary>
    private sealed class WrongPasswordDialog : IPasswordDialogService
    {
        public int CallCount;

        public Task<string?> PromptForPasswordAsync(
            string archiveDisplayName,
            PasswordDialogMode mode,
            bool isRetry,
            Window? parentWindow,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult<string?>("definitely-wrong-password");
        }
    }

    /// <summary>
    /// 同時に開いているプロンプト数を追跡するスタブ。一定時間保持してから null (キャンセル) を返す。
    /// StructurePasswordPromptGate が機能していれば MaxObservedConcurrency は 1 を超えない。
    /// </summary>
    private sealed class ConcurrencyTrackingPasswordDialog : IPasswordDialogService
    {
        private int _active;
        public int CallCount;
        public int MaxObservedConcurrency;

        public async Task<string?> PromptForPasswordAsync(
            string archiveDisplayName,
            PasswordDialogMode mode,
            bool isRetry,
            Window? parentWindow,
            CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _active);
            int seen;
            while (now > (seen = Volatile.Read(ref MaxObservedConcurrency)))
                Interlocked.CompareExchange(ref MaxObservedConcurrency, now, seen);
            Interlocked.Increment(ref CallCount);
            await Task.Delay(150, cancellationToken);
            Interlocked.Decrement(ref _active);
            return null;
        }
    }

    /// <summary>
    /// 常に正しいパスワードを返すスタブ (呼び出し回数を記録)。
    /// 展開中 AsyncPasswordQuery 経路の成功パターン検証に使う。
    /// </summary>
    private sealed class CorrectPasswordDialog : IPasswordDialogService
    {
        public int CallCount;

        public Task<string?> PromptForPasswordAsync(
            string archiveDisplayName,
            PasswordDialogMode mode,
            bool isRetry,
            Window? parentWindow,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult<string?>(Password);
        }
    }

    /// <summary>ひな形の 7z をこのテスト専用のフォルダーへコピーする（同名 "data.7z"。<paramref name="slot"/> でフォルダーを分ける）。</summary>
    private string CopyArchive(string fixtureArchive, string slot = "in")
    {
        var directory = Path.Combine(_temp.Path, slot);
        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, "data.7z");
        File.Copy(fixtureArchive, copy);
        return copy;
    }

    private string CopyHeaderEncrypted(string slot = "in") => CopyArchive(fixture.HeaderEncryptedArchive, slot);

    private string CopyHeaderVisible(string slot = "in") => CopyArchive(fixture.HeaderVisibleArchive, slot);

    private string OutputDirectory(string slot = "out") => Path.Combine(_temp.Path, slot);

    [Fact]
    public void GetArchiveStructureInfo_HeaderEncrypted_WithoutPassword_ReportsOpenFailed()
    {
        var info = ArchiveExtractor.GetArchiveStructureInfo(CopyHeaderEncrypted());

        Assert.Equal((true, false), (info.OpenFailed, info.ShouldSkipFolderCreation));
    }

    [Fact]
    public void GetArchiveStructureInfo_HeaderEncrypted_WithWrongPassword_ReportsOpenFailed()
    {
        var info = ArchiveExtractor.GetArchiveStructureInfo(CopyHeaderEncrypted(), "wrong-password");

        Assert.Equal((true, false), (info.OpenFailed, info.ShouldSkipFolderCreation));
    }

    [Fact]
    public void GetArchiveStructureInfo_HeaderEncrypted_WithPassword_DetectsFolderNameMatch()
    {
        var info = ArchiveExtractor.GetArchiveStructureInfo(CopyHeaderEncrypted(), Password);

        Assert.Equal(
            (false, true, "data", (long)SecretContent.Length),
            (info.OpenFailed, info.ShouldSkipFolderCreation, info.SingleRootItemName, info.TotalUncompressedSize));
    }

    [Fact]
    public async Task ExtractArchive_WithKnownPassword_ExtractsWithoutDialog()
    {
        var stub = new CountingPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;
        var outDir = OutputDirectory();

        await ArchiveExtractor.ExtractArchive(
            CopyHeaderEncrypted(), outDir,
            cancellationToken: TestContext.Current.CancellationToken,
            knownPassword: Password);

        Assert.Equal(0, stub.CallCount);
        Assert.Equal(
            SecretContent,
            await File.ReadAllTextAsync(Path.Combine(outDir, "data", "secret.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractArchive_HeaderVisibleEncrypted_PromptedPassword_InvokesCallback()
    {
        var stub = new CorrectPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;
        var prompted = new List<string>();
        var outDir = OutputDirectory();

        await ArchiveExtractor.ExtractArchive(
            CopyHeaderVisible(), outDir,
            cancellationToken: TestContext.Current.CancellationToken,
            onPasswordPrompted: pw => { lock (prompted) prompted.Add(pw); });

        Assert.Equal([Password], prompted);
        Assert.Equal(1, stub.CallCount);
        Assert.Equal(
            SecretContent,
            await File.ReadAllTextAsync(Path.Combine(outDir, "data", "secret.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractArchiveAsync_HeaderEncrypted_CancelPrompt_CancelsExtraction()
    {
        var stub = new CountingPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;
        var outDir = OutputDirectory();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted(), outDir, outputToSameDirectory: false, progressWindow: null));

        Assert.Equal(1, stub.CallCount);
        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task ExtractArchiveAsync_ParallelHeaderEncrypted_PromptsAreSerialized()
    {
        var stub = new ConcurrencyTrackingPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;

        var t1 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted("in1"), OutputDirectory("out1"), outputToSameDirectory: false, progressWindow: null);
        var t2 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted("in2"), OutputDirectory("out2"), outputToSameDirectory: false, progressWindow: null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);

        Assert.Equal((2, 1), (stub.CallCount, stub.MaxObservedConcurrency));
    }

    [Fact]
    public async Task ExtractArchiveAsync_HeaderEncrypted_ExhaustedWrongPasswords_ShowsErrorNotSilentCancel()
    {
        var pwdStub = new WrongPasswordDialog();
        var msgStub = new RecordingMessageService();
        ArchiveProcessor.PasswordDialogImpl = pwdStub;
        ArchiveProcessor.MessageServiceImpl = msgStub;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();

        var (outputPath, _) = await ArchiveProcessor.ExtractArchiveAsync(
            CopyHeaderEncrypted(), OutputDirectory(), outputToSameDirectory: false, progressWindow: null);

        Assert.Null(outputPath);
        Assert.Equal(3, pwdStub.CallCount);
        Assert.Equal(
            [$"{App.Text("ErrorHandler.EncryptedOrWrongPassword")}\n\n{App.Text("ErrorHandler.EncryptedOrWrongPasswordAction")}"],
            msgStub.Errors);
    }

    [Fact]
    public async Task ExtractArchiveAsync_MixedEncryptedBatch_DialogsAreSerialized()
    {
        var stub = new ConcurrencyTrackingPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;

        var t1 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted("in1"), OutputDirectory("out1"), outputToSameDirectory: false, progressWindow: null);
        var t2 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderVisible("in2"), OutputDirectory("out2"), outputToSameDirectory: false, progressWindow: null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);

        Assert.Equal((2, 1), (stub.CallCount, stub.MaxObservedConcurrency));
    }

    [Fact]
    public async Task ExtractArchiveAsync_HeaderVisibleEncrypted_PromptedPassword_CompletesWithoutErrors()
    {
        var pwdStub = new CorrectPasswordDialog();
        var msgStub = new RecordingMessageService();
        ArchiveProcessor.PasswordDialogImpl = pwdStub;
        ArchiveProcessor.MessageServiceImpl = msgStub;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();
        var outDir = OutputDirectory();

        var (outputPath, _) = await ArchiveProcessor.ExtractArchiveAsync(
            CopyHeaderVisible(), outDir, outputToSameDirectory: false, progressWindow: null);

        Assert.Equal(outDir, outputPath);
        Assert.Equal(
            SecretContent,
            await File.ReadAllTextAsync(Path.Combine(outDir, "data", "secret.txt"), TestContext.Current.CancellationToken));
        Assert.Empty(msgStub.Errors);
        Assert.Equal(1, pwdStub.CallCount);
    }
}
