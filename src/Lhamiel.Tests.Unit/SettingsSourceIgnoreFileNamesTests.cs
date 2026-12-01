using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// <see cref="Settings.TryNormalizeSourceIgnoreFileNames"/>（と、その中の名前の妥当性判定）。
/// 圧縮元内で探す除外ルールファイル名を、Trim・大小無視の重複除去・安全な単純ファイル名だけへ正規化する。
/// </summary>
public class SettingsSourceIgnoreFileNamesTests
{
    /// <summary>成否と、出力の名前を <c>|</c> で繋いだ文字列（失敗時は空）を返す。</summary>
    private static (bool Success, string Names) Normalize(IEnumerable<string>? input)
    {
        var success = Settings.TryNormalizeSourceIgnoreFileNames(input, out var names);
        return (success, string.Join("|", names));
    }

    // === 正規化 ===

    [Fact]
    public void NamesWithPaddingAndDuplicates_KeepPriorityOrder()
    {
        var result = Normalize([" .lhamielignore ", ".gitignore", ".LHAMIELIGNORE", ""]);

        Assert.Equal((true, ".lhamielignore|.gitignore"), result);
    }

    [Fact]
    public void DuplicatesDifferingOnlyInCase_KeepTheFirstSpelling()
    {
        var result = Normalize([".Gitignore", ".GITIGNORE"]);

        Assert.Equal((true, ".Gitignore"), result);
    }

    [Fact]
    public void BlankEntries_AreSkipped()
    {
        var result = Normalize(["", "   ", ".gitignore"]);

        Assert.Equal((true, ".gitignore"), result);
    }

    // === 失敗（false、出力は空） ===

    [Fact]
    public void NullList_IsRejected()
    {
        Assert.Equal((false, ""), Normalize(null));
    }

    [Fact]
    public void ListWithANullEntry_IsRejected()
    {
        Assert.Equal((false, ""), Normalize([".gitignore", null!]));
    }

    [Fact]
    public void EmptyList_IsRejected()
    {
        Assert.Equal((false, ""), Normalize([]));
    }

    [Fact]
    public void OnlyBlankEntries_IsRejected()
    {
        Assert.Equal((false, ""), Normalize(["", "  "]));
    }

    [Fact]
    public void ValidNameBesideAnInvalidOne_RejectsTheWholeList()
    {
        Assert.Equal((false, ""), Normalize([".gitignore", "../outside"]));
    }

    // === 件数の上限（16） ===

    private static string[] Distinct(int count) => [.. Enumerable.Range(0, count).Select(i => $"rules{i}.ignore")];

    [Fact]
    public void SixteenNames_AreAccepted()
    {
        var names = Distinct(Settings.MaxSourceIgnoreFileNames);

        Assert.Equal((true, string.Join("|", names)), Normalize(names));
    }

    [Fact]
    public void SeventeenNames_AreRejected()
    {
        Assert.Equal((false, ""), Normalize(Distinct(Settings.MaxSourceIgnoreFileNames + 1)));
    }

    /// <summary>重複は件数に数えない（17 件目が既出の名前なら 16 件のまま通る）。</summary>
    [Fact]
    public void SeventeenthNameThatIsADuplicate_DoesNotCountTowardTheLimit()
    {
        var sixteen = Distinct(Settings.MaxSourceIgnoreFileNames);

        Assert.Equal((true, string.Join("|", sixteen)), Normalize(sixteen.Append("RULES0.IGNORE")));
    }

    // === 名前の妥当性（単純なファイル名だけ） ===

    [Theory]
    [InlineData("../rules")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("dir/rules")]
    [InlineData(@"dir\rules")]
    [InlineData("*.ignore")]
    [InlineData("rule?")]
    [InlineData("rules.")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("NUL.txt")]
    [InlineData("CON.rules.txt")]
    [InlineData("COM1")]
    [InlineData("LPT9.ignore")]
    public void UnsafeName_IsRejected(string name)
    {
        Assert.False(Normalize([name]).Success);
    }

    [Fact]
    public void NameOverTheLengthLimit_IsRejected()
    {
        var name = new string('a', Settings.MaxSourceIgnoreFileNameLength + 1);

        Assert.False(Normalize([name]).Success);
    }

    [Fact]
    public void NameAtTheLengthLimit_IsAccepted()
    {
        var name = new string('a', Settings.MaxSourceIgnoreFileNameLength);

        Assert.True(Normalize([name]).Success);
    }

    [Theory]
    [InlineData(".gitignore")]
    [InlineData(".lhamielignore")]
    [InlineData("rules.ignore")]
    [InlineData(".con")]      // 先頭のピリオドの dotfile は予約名にならない
    [InlineData("CONSOLE")]   // 予約名で始まるだけの名前
    [InlineData("COM10")]
    public void SafeName_IsAccepted(string name)
    {
        Assert.Equal((true, name), Normalize([name]));
    }

    /// <summary>末尾の空白は Trim で落ちてから判定される（空白付きの名前を「末尾が空白」として拒否しない）。</summary>
    [Fact]
    public void NameWithTrailingSpace_IsTrimmedThenAccepted()
    {
        Assert.Equal((true, "rules"), Normalize(["rules "]));
    }
}
