using System.Xml.Linq;
using Lhamiel.Util;
using Xunit;
using static Lhamiel.Tests.Unit.SettingsTestSupport;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// SettingsManager の保存の安全性: 設定を読めないセッションでは保存しない、保存直前に最新のファイルを読み直す、
/// 保存の失敗・中止でメモリ上の設定をロック内で変更前へ戻す、中止メッセージは理由だけ（接頭辞・パスなし）。
/// 実ユーザーの設定へ触れないよう、注入した読み込み・保存（fake）だけを使う。
/// </summary>
public sealed class SettingsManagerSaveTests
{
    [Fact]
    public void Save_StartedUnreadable_Throws()
    {
        var manager = new SettingsManager(Unreadable(), Loaded, new RecordingSave().Save);

        Assert.Throws<InvalidOperationException>(() => manager.Save());
    }

    [Fact]
    public void MutateAndSave_StartedUnreadable_ThrowsWithoutWritingOrMutating()
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(
            Unreadable(),
            () => Result(new Settings { Theme = "Dark" }, SettingsLoadStatus.Loaded),
            recorder.Save);

        Assert.Throws<InvalidOperationException>(() => manager.MutateAndSave(s => s.IgnoreUpdateTag = "x"));

        Assert.Empty(recorder.Saved);
        Assert.Equal("", manager.Current.IgnoreUpdateTag);
    }

    [Theory]
    [InlineData(true, TestDisplayName = "initial settings were unreadable")]
    [InlineData(false, TestDisplayName = "initial settings were loaded")]
    public void StartedWithUnreadableSettings_ReflectsInitialStatus(bool unreadable)
    {
        var manager = new SettingsManager(unreadable ? Unreadable() : Loaded(), Loaded, _ => { });

        Assert.Equal(unreadable, manager.StartedWithUnreadableSettings);
    }

    [Fact]
    public void MutateAndSave_LatestBecomesUnreadable_ThrowsWithoutWritingOrMutating()
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(
            Result(new Settings { Theme = "Dark" }, SettingsLoadStatus.Loaded), Unreadable, recorder.Save);

        Assert.Throws<InvalidOperationException>(() => manager.MutateAndSave(s => s.IgnoreUpdateTag = "x"));

        Assert.Empty(recorder.Saved);
        Assert.Equal(("", "Dark"), (manager.Current.IgnoreUpdateTag, manager.Current.Theme));
    }

    [Fact]
    public void Save_LatestBecomesUnreadable_ThrowsAndWritesNothing()
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(Loaded(), Unreadable, recorder.Save);

        Assert.Throws<InvalidOperationException>(() => manager.Save());

        Assert.Empty(recorder.Saved);
    }

    [Fact]
    public void MutateAndSave_LatestReadable_SavesTheMemorySettingsWithTheMutation()
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(Loaded(), Loaded, recorder.Save);

        manager.MutateAndSave(s => s.IgnoreUpdateTag = "x");

        var saved = Assert.Single(recorder.Saved);
        Assert.Equal((true, "x"), (ReferenceEquals(manager.Current, saved), saved.IgnoreUpdateTag));
    }

    /// <summary>UI でパスワードを変えていなければ、worker が保存した最新の暗号文を維持する。</summary>
    [Fact]
    public void MutateAndSave_PasswordUntouchedByUi_KeepsTheWorkersLatestPassword()
    {
        var recorder = new RecordingSave();
        byte[] workerPassword = [1, 2, 3];
        var manager = new SettingsManager(
            Loaded(),
            () => Result(new Settings { EncryptedCompressionPassword = workerPassword }, SettingsLoadStatus.Loaded),
            recorder.Save);

        manager.MutateAndSave(s => s.IgnoreUpdateTag = "x");

        Assert.Equal(workerPassword, Assert.Single(recorder.Saved).EncryptedCompressionPassword);
    }

    /// <summary>起動中にファイルが壊れた・消えたときの既定値（null）を、worker の更新と取り違えない。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LatestFileReset_KeepsThePasswordInMemory(bool corrupt)
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(
            Result(new Settings { EncryptedCompressionPassword = [1, 2, 3] }, SettingsLoadStatus.Loaded),
            () => Result(new Settings(), corrupt ? SettingsLoadStatus.CorruptReset : SettingsLoadStatus.Created),
            recorder.Save);

        manager.RefreshSavedCompressionPassword();
        manager.Save();

        Assert.Equal([1, 2, 3], Assert.Single(recorder.Saved).EncryptedCompressionPassword);
    }

    /// <summary>UI でパスワードを変更・消去していれば、worker の最新値で上書きしない。</summary>
    [Fact]
    public void Save_PasswordChangedByUi_KeepsTheUiPassword()
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(
            Result(new Settings { EncryptedCompressionPassword = [4] }, SettingsLoadStatus.Loaded),
            () => Result(new Settings { EncryptedCompressionPassword = [7] }, SettingsLoadStatus.Loaded),
            recorder.Save);
        manager.Mutate(s => s.EncryptedCompressionPassword = [5]);

        manager.Save();

        Assert.Equal([5], Assert.Single(recorder.Saved).EncryptedCompressionPassword);
    }

    [Fact]
    public void Worker_MutateAndSave_LatestUnreadable_ThrowsWithoutSavingOrMutating()
    {
        var recorder = new RecordingSave();
        var manager = new SettingsManager(Loaded(), Unreadable, recorder.Save, isArchiveWorker: true);
        var mutated = false;

        Assert.Throws<InvalidOperationException>(() => manager.MutateAndSave(_ => mutated = true));

        Assert.Equal((false, 0), (mutated, recorder.Saved.Count));
    }

    [Fact]
    public void Worker_MutateAndSave_SavesOnlyTheLatestFileWithTheMutation()
    {
        var recorder = new RecordingSave();
        var latest = new Settings { Theme = "Dark" };
        var manager = new SettingsManager(
            Result(new Settings { Theme = "Light" }, SettingsLoadStatus.Loaded),
            () => Result(latest, SettingsLoadStatus.Loaded),
            recorder.Save,
            isArchiveWorker: true);

        manager.MutateAndSave(s => s.EncryptedCompressionPassword = [9]);

        var saved = Assert.Single(recorder.Saved);
        Assert.Equal((true, "Dark", "09"), (ReferenceEquals(latest, saved), saved.Theme, Convert.ToHexString(saved.EncryptedCompressionPassword!)));
    }

    [Fact]
    public void Worker_MutateAndSave_UpdatesTheMemoryPasswordFromWhatWasSaved()
    {
        var manager = new SettingsManager(
            Result(new Settings { Theme = "Light" }, SettingsLoadStatus.Loaded),
            () => Result(new Settings(), SettingsLoadStatus.Loaded),
            new RecordingSave().Save,
            isArchiveWorker: true);

        manager.MutateAndSave(s => s.EncryptedCompressionPassword = [9]);

        Assert.Equal(("Light", "09"), (manager.Current.Theme, Convert.ToHexString(manager.Current.EncryptedCompressionPassword!)));
    }

    [Fact]
    public void RefreshSavedCompressionPassword_Unreadable_KeepsTheOldPassword()
    {
        byte[] password = [4, 5, 6];
        var manager = new SettingsManager(
            Result(new Settings { EncryptedCompressionPassword = password }, SettingsLoadStatus.Loaded),
            Unreadable,
            new RecordingSave().Save);

        manager.RefreshSavedCompressionPassword();

        Assert.Same(password, manager.Current.EncryptedCompressionPassword);
    }

    [Fact]
    public void RefreshSavedCompressionPassword_Readable_TakesTheLatestPassword()
    {
        var manager = new SettingsManager(
            Result(new Settings { EncryptedCompressionPassword = [4] }, SettingsLoadStatus.Loaded),
            () => Result(new Settings { EncryptedCompressionPassword = [7] }, SettingsLoadStatus.Loaded),
            new RecordingSave().Save);

        manager.RefreshSavedCompressionPassword();

        Assert.Equal([7], manager.Current.EncryptedCompressionPassword);
    }

    [Fact]
    public void MutateAndSave_WriteFails_RestoresEveryPropertyAndKeepsReference()
    {
        var manager = new SettingsManager(Loaded(), Loaded, _ => throw new IOException("disk full"));
        var current = manager.Current;
        var before = Describe(current);

        Assert.Throws<IOException>(() => manager.MutateAndSave(ChangeEveryProperty));

        Assert.Same(current, manager.Current);
        Assert.Equal(before, Describe(manager.Current));
    }

    [Fact]
    public void MutateAndSave_MutatorThrows_RestoresTheSettingsChangedBeforeTheThrow()
    {
        var manager = new SettingsManager(Loaded(), Loaded, new RecordingSave().Save);
        var before = Describe(manager.Current);

        Assert.Throws<InvalidOperationException>(() => manager.MutateAndSave(s =>
        {
            s.Theme = "Dark";
            throw new InvalidOperationException("mutator failed");
        }));

        Assert.Equal(before, Describe(manager.Current));
    }

    [Fact]
    public void MutateAndSave_WriteSucceeds_KeepsTheMutation()
    {
        var manager = new SettingsManager(Loaded(), Loaded, _ => { });
        var expected = new Settings();
        ChangeEveryProperty(expected);

        manager.MutateAndSave(ChangeEveryProperty);

        Assert.Equal(Describe(expected), Describe(manager.Current));
    }

    /// <summary>mutator なしの Save は、AutoSave が先に Mutate で反映した UI の未保存の変更を持つため、失敗しても巻き戻さない。</summary>
    [Fact]
    public void Save_WriteFails_KeepsPendingUiMutation()
    {
        var manager = new SettingsManager(Loaded(), Loaded, _ => throw new IOException("disk full"));
        manager.Mutate(s => s.Theme = "Dark");

        Assert.Throws<IOException>(() => manager.Save());

        Assert.Equal("Dark", manager.Current.Theme);
    }

    [Theory]
    [InlineData(false, TestDisplayName = "Save")]
    [InlineData(true, TestDisplayName = "MutateAndSave")]
    public void FailedSave_KeepsTheWorkersPasswordAdoptedSoALaterOneStillWins(bool withMutator)
    {
        byte[] workerPassword = [7];
        var fail = true;
        var recorder = new RecordingSave();
        var manager = new SettingsManager(
            Result(new Settings { EncryptedCompressionPassword = [4] }, SettingsLoadStatus.Loaded),
            () => Result(new Settings { EncryptedCompressionPassword = workerPassword }, SettingsLoadStatus.Loaded),
            s =>
            {
                if (fail) throw new IOException("disk full");
                recorder.Save(s);
            });

        Assert.Throws<IOException>(() =>
        {
            if (withMutator) manager.MutateAndSave(s => s.IgnoreUpdateTag = "x");
            else manager.Save();
        });
        Assert.Equal([7], manager.Current.EncryptedCompressionPassword);

        fail = false;
        workerPassword = [8];
        manager.Save();

        Assert.Equal([8], Assert.Single(recorder.Saved).EncryptedCompressionPassword);
    }

    private static InvalidOperationException StartupUnreadableAbort()
        => Assert.Throws<InvalidOperationException>(
            () => new SettingsManager(Unreadable(), Loaded, _ => { }).MutateAndSave(_ => { }));

    private static InvalidOperationException FileUnreadableAbort()
        => Assert.Throws<InvalidOperationException>(
            () => new SettingsManager(Loaded(), Unreadable, _ => { }).MutateAndSave(_ => { }));

    /// <summary>
    /// 単体テストでは Application が無く、App.Text は未解決のキー名（"Text.Error.…"）を返す。そのため
    /// App.Text から接頭辞を作ると、メッセージと同じ解決結果同士の比較になり、接頭辞が付いても検査が落ちない。
    /// ここでは未解決のキー名と、製品の ja_JP ロケールファイルの実文言（"{0}" より前）の両方を接頭辞として返す。
    /// </summary>
    private static string[] SaveFailedPrefixes()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var element = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Locales", "ja_JP.axaml"))
            .Descendants()
            .Single(e => (string?)e.Attribute(x + "Key") == "Text.Error.SaveSettingsFailed");
        var template = element.Value;
        var placeholder = template.IndexOf("{0}", StringComparison.Ordinal);
        Assert.True(placeholder > 0, "ja_JP の Error.SaveSettingsFailed に接頭辞と {0} が必要");
        var literalPrefix = template[..placeholder].TrimEnd(' ', ':', '：');
        Assert.NotEmpty(literalPrefix);
        return ["Error.SaveSettingsFailed", literalPrefix];
    }

    [Fact]
    public void SaveAborted_StartupUnreadable_MessageIsTheLocalizedReason()
    {
        Assert.Equal(App.Text("Error.SaveAbortedStartupUnreadable"), StartupUnreadableAbort().Message);
    }

    [Fact]
    public void SaveAborted_FileUnreadable_MessageIsTheLocalizedReason()
    {
        Assert.Equal(App.Text("Error.SaveAbortedFileUnreadable"), FileUnreadableAbort().Message);
    }

    [Fact]
    public void SaveAborted_Messages_CarryNoSaveFailedPrefix()
    {
        var messages = new[] { StartupUnreadableAbort().Message, FileUnreadableAbort().Message };

        var withPrefix = messages.Where(m => SaveFailedPrefixes().Any(prefix => m.Contains(prefix, StringComparison.Ordinal)));

        Assert.Empty(withPrefix);
    }

    [Fact]
    public void SaveAborted_FileUnreadable_KeepsTheCauseAsInnerException()
    {
        Assert.IsType<IOException>(FileUnreadableAbort().InnerException);
    }
}
