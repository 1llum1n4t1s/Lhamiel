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
            // ゲートが無い場合に 2 つ目のプロンプトと確実に重なる猶予を作る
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

    // RecordingMessageService / SyncUiDispatcher は TestDoubles.cs の共有実装を使う。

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

    // --- ArchiveExtractor.GetArchiveStructureInfo（実 7z.dll が要る） ---

    [Fact]
    public void GetArchiveStructureInfo_HeaderEncrypted_WithoutPassword_ReportsOpenFailed()
    {
        var info = ArchiveExtractor.GetArchiveStructureInfo(CopyHeaderEncrypted());

        // 構造不明なので ShouldSkipFolderCreation は判定不能 (既定 false)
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

        // ルートフォルダ "data" == アーカイブ名 "data" → フォルダ作成スキップ (Foo/Foo 防止)
        Assert.Equal(
            (false, true, "data", (long)SecretContent.Length),
            (info.OpenFailed, info.ShouldSkipFolderCreation, info.SingleRootItemName, info.TotalUncompressedSize));
    }

    // --- ArchiveExtractor.ExtractArchive ---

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

        Assert.Equal(0, stub.CallCount); // 検証済みパスワードで完結、再ダイアログなし
        Assert.Equal(
            SecretContent,
            await File.ReadAllTextAsync(Path.Combine(outDir, "data", "secret.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractArchive_HeaderVisibleEncrypted_PromptedPassword_InvokesCallback()
    {
        // codex P2 #3386876537: ヘッダ可視の暗号化アーカイブ (パスワード ZIP / he=off 7z) は
        // 展開中の AsyncPasswordQuery が平文パスワードを知る唯一の経路。入力されたパスワードが
        // onPasswordPrompted で呼び出し側に通知される (上位層での redaction 登録に使う)。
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

    // --- ArchiveProcessor.ExtractArchiveAsync（構造解析のパスワード確認フロー） ---

    [Fact]
    public async Task ExtractArchiveAsync_HeaderEncrypted_CancelPrompt_CancelsExtraction()
    {
        // codex P2 #3385210131: 構造解析プロンプトの明示キャンセルは従来経路へ合流せず
        // 展開ごと中止する (合流すると展開中の AsyncPasswordQuery が再ダイアログを出す)。
        var stub = new CountingPasswordDialog(); // null = キャンセルを返す
        ArchiveProcessor.PasswordDialogImpl = stub;
        var outDir = OutputDirectory();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted(), outDir, outputToSameDirectory: false, progressWindow: null));

        Assert.Equal(1, stub.CallCount); // キャンセル後に 2 つ目のダイアログが出ない
        Assert.False(Directory.Exists(outDir)); // 何も展開されていない
    }

    [Fact]
    public async Task ExtractArchiveAsync_ParallelHeaderEncrypted_PromptsAreSerialized()
    {
        // codex P2 #3385210128: バッチ並列で複数の he=on アーカイブが同時に構造解析へ到達しても
        // StructurePasswordPromptGate がプロンプトを 1 つずつに直列化する。
        var stub = new ConcurrencyTrackingPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;

        var t1 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted("in1"), OutputDirectory("out1"), outputToSameDirectory: false, progressWindow: null);
        var t2 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted("in2"), OutputDirectory("out2"), outputToSameDirectory: false, progressWindow: null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);

        // ダイアログが積み重ならない
        Assert.Equal((2, 1), (stub.CallCount, stub.MaxObservedConcurrency));
    }

    [Fact]
    public async Task ExtractArchiveAsync_HeaderEncrypted_ExhaustedWrongPasswords_ShowsErrorNotSilentCancel()
    {
        // codex P2 #3386575724: 構造解析で 3 回パスワードを間違えたら、従来経路の AsyncPasswordQuery で
        // さらに 3 回プロンプトを出さない（CallCount==3 のまま）。結果は「無言キャンセル（OCE）」ではなく
        // 「暗号化/パスワード誤り」エラーとして表示し、失敗（null 戻り）として扱う (#5)。
        var pwdStub = new WrongPasswordDialog();
        var msgStub = new RecordingMessageService();
        ArchiveProcessor.PasswordDialogImpl = pwdStub;
        ArchiveProcessor.MessageServiceImpl = msgStub;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();

        var (outputPath, _) = await ArchiveProcessor.ExtractArchiveAsync(
            CopyHeaderEncrypted(), OutputDirectory(), outputToSameDirectory: false, progressWindow: null);

        Assert.Null(outputPath); // 展開は失敗として扱われる
        Assert.Equal(3, pwdStub.CallCount); // 構造解析の 3 回のみ。展開段の再プロンプト無し
        Assert.Equal(
            [$"{App.Text("ErrorHandler.EncryptedOrWrongPassword")}\n\n{App.Text("ErrorHandler.EncryptedOrWrongPasswordAction")}"],
            msgStub.Errors); // 無言ではなくエラーが表示された
    }

    [Fact]
    public async Task ExtractArchiveAsync_MixedEncryptedBatch_DialogsAreSerialized()
    {
        // codex P2 #3386575715: he=on (構造解析プロンプト) とヘッダ可視の暗号化アーカイブ
        // (展開中の AsyncPasswordQuery プロンプト) が並列バッチで混在しても、
        // ExtractionPasswordDialogGate がダイアログ表示を 1 つずつに直列化する。
        var stub = new ConcurrencyTrackingPasswordDialog();
        ArchiveProcessor.PasswordDialogImpl = stub;

        var t1 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderEncrypted("in1"), OutputDirectory("out1"), outputToSameDirectory: false, progressWindow: null);
        var t2 = ArchiveProcessor.ExtractArchiveAsync(CopyHeaderVisible("in2"), OutputDirectory("out2"), outputToSameDirectory: false, progressWindow: null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);

        // 構造解析側 1 回 + 展開中クエリ側 1 回。経路をまたいでも積み重ならない
        Assert.Equal((2, 1), (stub.CallCount, stub.MaxObservedConcurrency));
    }

    [Fact]
    public async Task ExtractArchiveAsync_HeaderVisibleEncrypted_PromptedPassword_CompletesWithoutErrors()
    {
        // ヘッダ可視の暗号化アーカイブ (パスワード ZIP / he=off 7z) を、展開中プロンプトで
        // 受理されたパスワードで最後まで展開できることの end-to-end 確認。
        // CRC は展開中に 7z.dll が照合する (不一致なら reader.Save が失敗して Errors に出る)
        // ため、Errors が空であること = 全エントリが CRC 検証済みで展開されたことの裏付け。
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
        Assert.Empty(msgStub.Errors); // 展開エラー (CRC 不一致含む) が発生していない
        Assert.Equal(1, pwdStub.CallCount); // 展開中の 1 回のみ (ヘッダ可視なので構造解析プロンプトは不要)
    }
}
