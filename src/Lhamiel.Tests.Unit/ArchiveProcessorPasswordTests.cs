using Avalonia.Controls;
using Lhamiel.Util;
using Lhamiel.View;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="ArchiveProcessor.TryResolveCompressionPasswordAsync"/> のテスト（サービス。端は fake）。
/// internal static の <see cref="ArchiveProcessor.PasswordDialogImpl"/> /
/// <see cref="ArchiveProcessor.MessageServiceImpl"/> /
/// <see cref="ArchiveProcessor.UiDispatcherImpl"/> をスタブに差し替えて検証する。
///
/// 注: Remember + ciphertext 未保存で入力が確定するケースは <see cref="SettingsManager"/> への副作用
/// (settings.json 書込) を伴うため、ここではテストしない。再プロンプトは必ず「キャンセル」で終わらせ、
/// 保存経路 (MutateAndSave) には到達させない。
/// </summary>
[Collection("ArchiveProcessor")]
public class ArchiveProcessorPasswordTests : IDisposable
{
    private readonly IMessageService _origMsg;
    private readonly IUiDispatcher _origUi;
    private readonly IPasswordDialogService _origPwd;

    public ArchiveProcessorPasswordTests()
    {
        _origMsg = ArchiveProcessor.MessageServiceImpl;
        _origUi = ArchiveProcessor.UiDispatcherImpl;
        _origPwd = ArchiveProcessor.PasswordDialogImpl;
    }

    public void Dispose()
    {
        ArchiveProcessor.MessageServiceImpl = _origMsg;
        ArchiveProcessor.UiDispatcherImpl = _origUi;
        ArchiveProcessor.PasswordDialogImpl = _origPwd;
    }

    // --- スタブ ---

    // メッセージサービス・UI ディスパッチャのスタブは TestDoubles.cs の共有実装を使う。

    private sealed class StubPasswordDialog : IPasswordDialogService
    {
        public string? Plaintext { get; init; }

        /// <summary>
        /// 呼び出しごとに順次返す値 (ZIP ASCII 制約の再プロンプト検証用)。
        /// 設定時は <see cref="Plaintext"/> より優先し、空になったら Plaintext にフォールバックする。
        /// </summary>
        public Queue<string?>? Sequence { get; init; }

        public List<PasswordDialogMode> Calls { get; } = [];
        public List<bool> IsRetryFlags { get; } = [];

        public Task<string?> PromptForPasswordAsync(
            string archiveDisplayName,
            PasswordDialogMode mode,
            bool isRetry,
            Window? parentWindow,
            CancellationToken cancellationToken)
        {
            Calls.Add(mode);
            IsRetryFlags.Add(isRetry);
            var result = Sequence is { Count: > 0 } ? Sequence.Dequeue() : Plaintext;
            return Task.FromResult(result);
        }
    }

    private sealed record Resolved(string? Password, bool EncryptFileNames);

    private static Settings PromptEachTime(bool encryptFileNames = false) => new()
    {
        IsPasswordProtectionEnabled = true,
        PasswordMode = "PromptEachTime",
        EncryptFileNames = encryptFileNames,
    };

    private static Settings Remember(byte[]? ciphertext) => new()
    {
        IsPasswordProtectionEnabled = true,
        PasswordMode = "Remember",
        EncryptedCompressionPassword = ciphertext,
        EncryptFileNames = false,
    };

    /// <summary>fake を差し込んで解決を 1 回呼び、戻り値（解放済みの値の写し）と各 fake を返す。</summary>
    private static async Task<(Resolved? Result, RecordingMessageService Messages)> ResolveAsync(
        Settings settings, StubPasswordDialog dialog, string archiveName = "test.7z", string? format = null)
    {
        var messages = new RecordingMessageService();
        ArchiveProcessor.PasswordDialogImpl = dialog;
        ArchiveProcessor.MessageServiceImpl = messages;
        ArchiveProcessor.UiDispatcherImpl = new SyncUiDispatcher();

        using var state = await ArchiveProcessor.TryResolveCompressionPasswordAsync(
            settings, archiveName, null, TestContext.Current.CancellationToken, format);

        return (state is null ? null : new Resolved(state.Password, state.EncryptFileNames), messages);
    }

    // --- 保護 OFF / 非対応形式 ---

    [Fact]
    public async Task ProtectionOff_ReturnsEmptyState_WithoutPrompt()
    {
        var dialog = new StubPasswordDialog { Plaintext = "should-not-be-asked" };

        var (result, messages) = await ResolveAsync(new Settings { IsPasswordProtectionEnabled = false }, dialog, "test.zip");

        Assert.Equal(new Resolved(null, false), result);
        Assert.Empty(dialog.Calls);
        Assert.Empty(messages.Errors);
    }

    [Theory]
    [InlineData("TAR", "test.tar", TestDisplayName = "TAR")]
    [InlineData("LZH", "test.lzh", TestDisplayName = "LZH")]
    public async Task PasswordUnsupportedFormat_WithProtectionOn_SkipsPassword_WithoutPrompt(
        string format, string archiveName)
    {
        // 明示 `--format TAR/LZH` (シェル/CLI) は ZIP/7z 用の保護選好が ON のままでも到達する正規経路。
        // throw すると「ZIP の保護設定を OFF にしないと圧縮できない」誤爆になるため、
        // UI ドロップ経路 (VM の強制 false) と同じく「保護なし」へ coerce し、プロンプトも出さない。
        // 「非 null password が圧縮バックエンドに届く」本物のバグは ArchiveCompressor の fail-loud guard が検知する。
        var dialog = new StubPasswordDialog { Plaintext = "should-not-be-asked" };

        var (result, messages) = await ResolveAsync(PromptEachTime(), dialog, archiveName, format);

        Assert.Equal(new Resolved(null, false), result);
        Assert.Empty(dialog.Calls);
        Assert.Empty(messages.Errors);
    }

    // --- PromptEachTime ---

    [Fact]
    public async Task PromptEachTime_UserEntersPassword_ReturnsResolvedState()
    {
        var dialog = new StubPasswordDialog { Plaintext = "mypassword" };

        var (result, messages) = await ResolveAsync(PromptEachTime(encryptFileNames: true), dialog);

        Assert.Equal(new Resolved("mypassword", true), result);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
        Assert.Empty(messages.Errors);
    }

    [Fact]
    public async Task PromptEachTime_UserCancels_ReturnsNull()
    {
        var dialog = new StubPasswordDialog { Plaintext = null };

        var (result, messages) = await ResolveAsync(PromptEachTime(), dialog, "test.zip");

        Assert.Null(result);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
        Assert.Empty(messages.Errors);
    }

    // --- Remember ---

    [Fact]
    public async Task Remember_ValidCiphertext_DecryptsAndReturns_WithoutPrompt()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var dialog = new StubPasswordDialog { Plaintext = "SHOULD-NOT-BE-CALLED" };

        var (result, messages) = await ResolveAsync(
            Remember(CompressionPasswordSession.Protect("saved-password-42")), dialog);

        Assert.Equal(new Resolved("saved-password-42", false), result);
        Assert.Empty(dialog.Calls);
        Assert.Empty(messages.Errors);
    }

    [Fact]
    public async Task Remember_GarbageCiphertext_NotifiesDecryptFailed_ThenReprompts()
    {
        // ciphertext がガベージ → 復号失敗 → 通知後に再プロンプト。再プロンプトの結果を保存する
        // MutateAndSave 経路は SettingsManager.Instance に副作用が出るので、キャンセル (null) させて到達させない。
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var garbage = new byte[64];
        for (var i = 0; i < garbage.Length; i++) garbage[i] = (byte)(i * 11 + 5);
        var dialog = new StubPasswordDialog { Plaintext = null };

        var (result, messages) = await ResolveAsync(Remember(garbage), dialog, "test.zip");

        Assert.Null(result);
        Assert.Equal([App.Text("Notify.SavedPasswordDecryptFailed")], messages.Errors);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
    }

    [Fact]
    public async Task Remember_SavedPasswordBelowMinLength_NotifiesTooShort_ThenReprompts()
    {
        // codex P2 #3390183195: 4 文字フロア導入前のビルドで保存された 1〜3 文字のパスワードは
        // redaction 不能のまま圧縮スコープに入るため、復号できても使用せず通知 + 再プロンプトで移行する。
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var dialog = new StubPasswordDialog { Plaintext = null };

        var (result, messages) = await ResolveAsync(Remember(CompressionPasswordSession.Protect("ab1")), dialog);

        Assert.Null(result);
        Assert.Equal([App.Text("Notify.SavedPasswordTooShort", PasswordDialog.MinCompressPasswordLength)], messages.Errors);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
    }

    [Fact]
    public async Task Remember_NoCiphertextSaved_PromptsWithoutErrorNotification()
    {
        // ciphertext 未保存 (初回 Remember 利用) なので、復号失敗の通知は出さない。
        var dialog = new StubPasswordDialog { Plaintext = null };

        var (result, messages) = await ResolveAsync(Remember(null), dialog);

        Assert.Null(result);
        Assert.Empty(messages.Errors);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
    }

    // --- ZIP ASCII パスワード制約 (同梱 7-Zip 26.00 の upstream regression 対応) ---

    [Fact]
    public async Task PromptEachTime_ZipHint_NonAsciiPassword_RepromptedThenAccepted()
    {
        // 1 回目に日本語パスワード → エラー通知 + isRetry=true で再プロンプト → 2 回目の ASCII を採用。
        var dialog = new StubPasswordDialog { Sequence = new Queue<string?>(["にほんごパスワード", "ascii-pass"]) };

        var (result, messages) = await ResolveAsync(PromptEachTime(), dialog, "test.zip", "ZIP");

        Assert.Equal(new Resolved("ascii-pass", false), result);
        Assert.Equal([false, true], dialog.IsRetryFlags);
        Assert.Equal([App.Text("Error.ZipPasswordAsciiOnly")], messages.Errors);
    }

    [Fact]
    public async Task PromptEachTime_ZipHint_LowercaseFormat_IsStillValidated()
    {
        var dialog = new StubPasswordDialog { Sequence = new Queue<string?>(["にほんご", "ascii-pass"]) };

        var (result, _) = await ResolveAsync(PromptEachTime(), dialog, "test.zip", "zip");

        Assert.Equal(new Resolved("ascii-pass", false), result);
    }

    [Fact]
    public async Task PromptEachTime_ZipHint_CancelAfterRejectedPassword_ReturnsNull()
    {
        var dialog = new StubPasswordDialog { Sequence = new Queue<string?>(["にほんご", null]) };

        var (result, messages) = await ResolveAsync(PromptEachTime(), dialog, "test.zip", "ZIP");

        Assert.Null(result);
        Assert.Equal([false, true], dialog.IsRetryFlags);
        Assert.Equal([App.Text("Error.ZipPasswordAsciiOnly")], messages.Errors);
    }

    [Fact]
    public async Task PromptEachTime_ZipHint_PersistentNonAscii_AbortsAfterFiveAttempts()
    {
        // 非 ASCII 入力が続く場合は上限 (5 回) でキャンセル扱いにして無限ループを防ぐ。
        var dialog = new StubPasswordDialog { Plaintext = "ずっと日本語" };

        var (result, messages) = await ResolveAsync(PromptEachTime(), dialog, "test.zip", "ZIP");

        Assert.Null(result);
        Assert.Equal([false, true, true, true, true], dialog.IsRetryFlags);
        Assert.Equal(Enumerable.Repeat(App.Text("Error.ZipPasswordAsciiOnly"), 5), messages.Errors);
    }

    [Fact]
    public async Task PromptEachTime_SevenZipHint_NonAsciiPassword_AcceptedWithoutValidation()
    {
        // 7z は非 ASCII パスワードで正常動作するため検証しない (ライブラリ実機確認済み)。
        var dialog = new StubPasswordDialog { Plaintext = "にほんごパスワード" };

        var (result, messages) = await ResolveAsync(PromptEachTime(), dialog, "test.7z", "7z");

        Assert.Equal(new Resolved("にほんごパスワード", false), result);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
        Assert.Empty(messages.Errors);
    }

    [Fact]
    public async Task Remember_SavedNonAsciiPassword_ZipHint_NotifiesAndPromptsTemporaryPassword()
    {
        // 保存済みパスワードが非 ASCII + ZIP → 通知して一時パスワードを再プロンプト。
        // 7z 用に有効な保存値は上書きしない (MutateAndSave に到達しないこともこの経路の仕様)。
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var dialog = new StubPasswordDialog { Plaintext = "temp-ascii" };

        var (result, messages) = await ResolveAsync(
            Remember(CompressionPasswordSession.Protect("にほんごパスワード")), dialog, "test.zip", "ZIP");

        Assert.Equal(new Resolved("temp-ascii", false), result);
        Assert.Equal([App.Text("Notify.SavedPasswordZipAsciiOnly")], messages.Errors);
        Assert.Equal([PasswordDialogMode.CompressNew], dialog.Calls);
    }

    [Fact]
    public async Task Remember_SavedNonAsciiPassword_SevenZipHint_UsedDirectly()
    {
        // 7z なら保存済みの非 ASCII パスワードをそのまま使う (プロンプト・通知なし)。
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "DPAPI は Windows 限定");
        var dialog = new StubPasswordDialog { Plaintext = "SHOULD-NOT-BE-CALLED" };

        var (result, messages) = await ResolveAsync(
            Remember(CompressionPasswordSession.Protect("にほんごパスワード")), dialog, "test.7z", "7z");

        Assert.Equal(new Resolved("にほんごパスワード", false), result);
        Assert.Empty(dialog.Calls);
        Assert.Empty(messages.Errors);
    }
}
