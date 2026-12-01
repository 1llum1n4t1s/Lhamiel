using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Settings"/> のパスワード保護関連フィールド
/// (<see cref="Settings.IsPasswordProtectionEnabled"/> /
/// <see cref="Settings.PasswordMode"/> /
/// <see cref="Settings.EncryptedCompressionPassword"/>) に対する
/// <see cref="Settings.SanitizeAfterLoad"/> のテストと、実行時だけの EncryptFileNames のスナップショット。
/// 回収（<c>TryRecoverFromJsonDocument</c>）の各フィールドは SettingsRecoveryTests が持つ。
/// </summary>
public class SettingsPasswordTests
{
    private static Settings Sanitized(Action<Settings> arrange)
    {
        var settings = new Settings();
        arrange(settings);
        settings.SanitizeAfterLoad();
        return settings;
    }

    // === PasswordMode ===

    [Fact]
    public void PasswordMode_Unknown_DowngradesToPromptEachTime()
    {
        Assert.Equal("PromptEachTime", Sanitized(s => s.PasswordMode = "GarbageMode").PasswordMode);
    }

    /// <summary>
    /// SupportedPasswordModes のいずれかに含まれる（= 大文字小文字を保ったまま OK）とも誤読されないよう、
    /// SanitizeAfterLoad が正規綴り（PromptEachTime / Remember）へ厳密に揃えることを Assert.Equal で明示する。
    /// </summary>
    [Theory]
    [InlineData("REMEMBER", "Remember")]
    [InlineData("prompteachtime", "PromptEachTime")]
    public void PasswordMode_CaseInsensitive_IsNormalizedToCanonicalSpelling(string input, string expected)
    {
        Assert.Equal(expected, Sanitized(s => s.PasswordMode = input).PasswordMode);
    }

    /// <summary>
    /// 「Remember」を選んで初回圧縮前にアプリを閉じた場合や保存パスワードを削除した直後でも、Remember 選好を保持する
    /// （TryResolveCompressionPasswordAsync が null ciphertext を「初回プロンプト → 保存」として扱うため、PromptEachTime へ巻き戻さない）。
    /// </summary>
    [Fact]
    public void PasswordMode_RememberWithoutCiphertext_StaysRemember()
    {
        var settings = Sanitized(s =>
        {
            s.IsPasswordProtectionEnabled = true;
            s.PasswordMode = "Remember";
            s.EncryptedCompressionPassword = null;
        });

        Assert.Equal("Remember", settings.PasswordMode);
    }

    // === EncryptedCompressionPassword の長さ（上限 4096 バイト） ===

    [Fact]
    public void EncryptedCompressionPassword_JustOverTheLimit_IsDiscarded()
    {
        Assert.Null(Sanitized(s => s.EncryptedCompressionPassword = new byte[4097]).EncryptedCompressionPassword);
    }

    [Fact]
    public void EncryptedCompressionPassword_AtTheLimit_IsPreserved()
    {
        var settings = Sanitized(s => s.EncryptedCompressionPassword = new byte[4096]);

        Assert.Equal(4096, settings.EncryptedCompressionPassword?.Length);
    }

    // === パスワード非対応形式 + 保護 ON の矛盾状態（ZIP・7z だけがパスワード対応） ===

    private static Settings SanitizedWithProtectionOn(string format) => Sanitized(s =>
    {
        s.CompressionFormat = format;
        s.IsPasswordProtectionEnabled = true;
        s.PasswordMode = "Remember";
        s.EncryptedCompressionPassword = [0x01];
    });

    /// <summary>永続層の矛盾状態は load 時に矯正する。残るとシェル/CLI 圧縮が暗号化されたと誤認させるか、圧縮前に失敗する。</summary>
    [Theory]
    [InlineData("TAR")]
    [InlineData("LZH")]
    [InlineData("LHA")]
    public void ProtectionOn_WithPasswordUnsupportedFormat_IsDisabled(string format)
    {
        Assert.False(SanitizedWithProtectionOn(format).IsPasswordProtectionEnabled);
    }

    /// <summary>ZIP/7z へ戻したときのために、PasswordMode は保持する。</summary>
    [Theory]
    [InlineData("TAR")]
    [InlineData("LZH")]
    public void ProtectionOn_WithPasswordUnsupportedFormat_KeepsPasswordMode(string format)
    {
        Assert.Equal("Remember", SanitizedWithProtectionOn(format).PasswordMode);
    }

    /// <summary>ZIP/7z へ戻したときのために、保存済みの暗号文も保持する。</summary>
    [Theory]
    [InlineData("TAR")]
    [InlineData("LZH")]
    public void ProtectionOn_WithPasswordUnsupportedFormat_KeepsCiphertext(string format)
    {
        Assert.Equal([0x01], SanitizedWithProtectionOn(format).EncryptedCompressionPassword);
    }

    [Theory]
    [InlineData("ZIP")]
    [InlineData("7z")]
    [InlineData("zip")] // 形式の正規化後に判定される
    [InlineData("7Z")]
    public void ProtectionOn_WithPasswordSupportedFormat_StaysOn(string format)
    {
        Assert.True(SanitizedWithProtectionOn(format).IsPasswordProtectionEnabled);
    }

    [Fact]
    public void ProtectionOff_WithPasswordUnsupportedFormat_StaysOff()
    {
        var settings = Sanitized(s =>
        {
            s.CompressionFormat = "TAR";
            s.IsPasswordProtectionEnabled = false;
        });

        Assert.False(settings.IsPasswordProtectionEnabled);
    }

    // パスワード欄の既定値とリセットは SettingsDefaultsTests に集約。

    /// <summary>
    /// シェル/IPC 圧縮は FlushPendingAutoSave で in-memory の Settings に同期した EncryptFileNames を CreateSnapshot 経由で読む。
    /// Snapshot (MemberwiseClone) が [JsonIgnore] の実行時のみ選択値を落とさないことを担保する。
    /// </summary>
    [Fact]
    public void Snapshot_PreservesRuntimeOnlyEncryptFileNames()
    {
        var snapshot = new Settings { EncryptFileNames = false }.Snapshot();

        Assert.False(snapshot.EncryptFileNames);
    }
}
