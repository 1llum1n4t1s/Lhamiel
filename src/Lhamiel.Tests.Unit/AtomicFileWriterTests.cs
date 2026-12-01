using System.Text;
using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// AtomicFileWriter（settings.json / .lhaignore 共通の「一時ファイル → フラッシュ → Move」書込み）のテスト。
/// 実ファイルの上書き・ロック・同名フォルダーの挙動は実ファイルシステムだけが証明できるため、実ファイルで確かめる。
/// 上書き Move の再試行待機は retryInitialDelayMs で短くし、本番の既定値（50 ms・6 回）は変えない。
/// </summary>
public sealed class AtomicFileWriterTests
{
    private const int ShortRetryDelayMs = 1;

    /// <summary>書込み先と同じフォルダーに残った一時ファイル（命名 {dest}.{GUID}.tmp）。</summary>
    private static string[] LeftoverTempFiles(string destination) =>
        Directory.GetFiles(Path.GetDirectoryName(destination)!, Path.GetFileName(destination) + ".*.tmp");

    // === WriteAllText ===

    [Fact]
    public void WriteAllText_ANoBomUtf8Document()
    {
        using var temp = TestDirectory.Create("AtomicWriteNoBom");
        var dest = Path.Combine(temp.Path, "settings.json");

        AtomicFileWriter.WriteAllText(dest, "{\"Theme\":\"日本語\"}", new UTF8Encoding(false));

        // File.WriteAllText(path, content) と同じバイト列（BOM なし）。
        Assert.Equal(
            [0x7B, 0x22, 0x54, 0x68, 0x65, 0x6D, 0x65, 0x22, 0x3A, 0x22, 0xE6, 0x97, 0xA5, 0xE6, 0x9C, 0xAC, 0xE8, 0xAA, 0x9E, 0x22, 0x7D],
            File.ReadAllBytes(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }

    [Fact]
    public void WriteAllText_ADestinationThatIsAFolder()
    {
        // 書込み先が同名フォルダーだと Move（上書き）が失敗し、再試行の上限後に例外が伝わる。
        using var temp = TestDirectory.Create("AtomicWriteFolder");
        var dest = Path.Combine(temp.Path, "settings.json");
        Directory.CreateDirectory(dest);

        var ex = Record.Exception(() =>
            AtomicFileWriter.WriteAllText(dest, "x", new UTF8Encoding(false), ShortRetryDelayMs));

        Assert.True(ex is IOException or UnauthorizedAccessException, $"unexpected: {ex?.GetType()}");
        Assert.True(Directory.Exists(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }

    [Fact]
    public async Task WriteAllText_ADestinationLockedBrieflyByAnotherProcess()
    {
        // .lhaignore にも settings.json と同じ再試行が掛かる。AV / 外部エディタが一瞬掴んでいても、解放後の再試行で書き込める。
        using var temp = TestDirectory.Create("AtomicWriteLocked");
        var dest = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(dest, "old");
        var holder = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
            await holder.DisposeAsync();
        }, TestContext.Current.CancellationToken);
        try
        {
            AtomicFileWriter.WriteAllText(dest, "new", Encoding.UTF8, retryInitialDelayMs: 40);
        }
        finally
        {
            await release;
            await holder.DisposeAsync();
        }

        Assert.Equal("new", File.ReadAllText(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }

    // === TryCreateNew（.lhaignore の原子的な初回作成） ===

    [Fact]
    public void TryCreateNew_AMissingFile()
    {
        using var temp = TestDirectory.Create("AtomicCreateMissing");
        var dest = Path.Combine(temp.Path, ".lhaignore");

        var created = AtomicFileWriter.TryCreateNew(dest, "日本", Encoding.UTF8);

        Assert.True(created);
        // File.WriteAllText(path, content, Encoding.UTF8) と同じバイト列（BOM あり）。
        Assert.Equal([0xEF, 0xBB, 0xBF, 0xE6, 0x97, 0xA5, 0xE6, 0x9C, 0xAC], File.ReadAllBytes(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }

    [Fact]
    public void TryCreateNew_AnExistingFile()
    {
        // 存在確認から作成までの間に別プロセス・外部エディタが先に作った「作成競合に負けた」状態。
        // 相手の内容を上書きせず、自分の一時ファイルも残さない。
        using var temp = TestDirectory.Create("AtomicCreateLost");
        var dest = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(dest, "user-content");

        var created = AtomicFileWriter.TryCreateNew(dest, "default-content", Encoding.UTF8);

        Assert.False(created);
        Assert.Equal("user-content", File.ReadAllText(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }

    [Fact]
    public void TryCreateNew_AnExistingFileThatIsLocked()
    {
        // 既存ファイルは置き換え対象ではないので、ロック中でも再試行せず「作成済み」として false を返す。
        using var temp = TestDirectory.Create("AtomicCreateLocked");
        var dest = Path.Combine(temp.Path, ".lhaignore");
        File.WriteAllText(dest, "user-content");
        bool created;
        using (new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            created = AtomicFileWriter.TryCreateNew(dest, "default-content", Encoding.UTF8);
        }

        Assert.False(created);
        Assert.Equal("user-content", File.ReadAllText(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }

    [Fact]
    public void TryCreateNew_ADestinationThatIsAFolder()
    {
        // 既存「ファイル」ではない失敗（同名フォルダー）は競合負けではなく、例外として呼び出し側へ返す。
        using var temp = TestDirectory.Create("AtomicCreateFolder");
        var dest = Path.Combine(temp.Path, ".lhaignore");
        Directory.CreateDirectory(dest);

        var ex = Record.Exception(() => AtomicFileWriter.TryCreateNew(dest, "x", Encoding.UTF8));

        Assert.True(ex is IOException or UnauthorizedAccessException, $"unexpected: {ex?.GetType()}");
        Assert.True(Directory.Exists(dest));
        Assert.Empty(LeftoverTempFiles(dest));
    }
}
