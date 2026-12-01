using Lhamiel.Models;
using Lhamiel.ViewModels;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// 関連付けの適用結果の判定（<see cref="MainWindowViewModel.SyncAssociations"/>）。
/// レジストリや実際の関連付けには触れず、操作を差し替えて確認する。
/// </summary>
public class MainWindowViewModelAssociationTests
{
    private static FileAssociationItem Item(string extension, bool isAssociated)
        => new() { Extension = extension, IsAssociated = isAssociated };

    /// <summary>適用した操作を "associate:拡張子" / "disassociate:拡張子" の呼び出し順で返す。</summary>
    private static (bool AnyFailed, List<string> Calls) Sync(
        FileAssociationItem[] items,
        Dictionary<string, bool> currentStatus,
        bool refreshAssociatedIcons = false,
        Func<string, bool>? associateResult = null,
        Func<string, bool>? disassociateResult = null)
    {
        var calls = new List<string>();
        var anyFailed = MainWindowViewModel.SyncAssociations(
            items,
            currentStatus,
            refreshAssociatedIcons,
            e => { calls.Add("associate:" + e); return associateResult?.Invoke(e) ?? true; },
            e => { calls.Add("disassociate:" + e); return disassociateResult?.Invoke(e) ?? true; });
        return (anyFailed, calls);
    }

    [Fact]
    public void NoItems()
    {
        var (anyFailed, calls) = Sync([], new Dictionary<string, bool>());

        Assert.False(anyFailed);
        Assert.Empty(calls);
    }

    [Fact]
    public void AnAssociatedItemThatIsNotRegistered()
    {
        var (anyFailed, calls) = Sync([Item("zip", true)], new Dictionary<string, bool> { ["zip"] = false });

        Assert.False(anyFailed);
        Assert.Equal(["associate:zip"], calls);
    }

    [Fact]
    public void AnAssociatedItemThatIsAlreadyRegistered()
    {
        var (anyFailed, calls) = Sync([Item("zip", true)], new Dictionary<string, bool> { ["zip"] = true });

        Assert.False(anyFailed);
        Assert.Empty(calls);
    }

    [Fact]
    public void AnAssociatedItemThatIsAlreadyRegistered_WhenRefreshing()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", true)], new Dictionary<string, bool> { ["zip"] = true }, refreshAssociatedIcons: true);

        Assert.False(anyFailed);
        Assert.Equal(["associate:zip"], calls);
    }

    [Fact]
    public void AnUnassociatedItemThatIsStillRegistered()
    {
        var (anyFailed, calls) = Sync([Item("zip", false)], new Dictionary<string, bool> { ["zip"] = true });

        Assert.False(anyFailed);
        Assert.Equal(["disassociate:zip"], calls);
    }

    [Fact]
    public void AnUnassociatedItemThatIsStillRegistered_WhenRefreshing()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", false)], new Dictionary<string, bool> { ["zip"] = true }, refreshAssociatedIcons: true);

        Assert.False(anyFailed);
        Assert.Equal(["disassociate:zip"], calls);
    }

    [Fact]
    public void AnUnassociatedItemThatIsNotRegistered()
    {
        var (anyFailed, calls) = Sync([Item("zip", false)], new Dictionary<string, bool> { ["zip"] = false });

        Assert.False(anyFailed);
        Assert.Empty(calls);
    }

    [Fact]
    public void AnUnassociatedItemThatIsNotRegistered_WhenRefreshing()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", false)], new Dictionary<string, bool> { ["zip"] = false }, refreshAssociatedIcons: true);

        Assert.False(anyFailed);
        Assert.Empty(calls);
    }

    [Fact]
    public void AnAssociatedItemMissingFromTheStatus()
    {
        var (anyFailed, calls) = Sync([Item("zip", true)], []);

        Assert.False(anyFailed);
        Assert.Equal(["associate:zip"], calls);
    }

    [Fact]
    public void AnUnassociatedItemMissingFromTheStatus()
    {
        var (anyFailed, calls) = Sync([Item("zip", false)], []);

        Assert.False(anyFailed);
        Assert.Empty(calls);
    }

    [Fact]
    public void ManyItemsWhereOnlyTheDifferencesAreApplied()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", true), Item("7z", false), Item("lzh", true)],
            new Dictionary<string, bool> { ["zip"] = false, ["7z"] = true, ["lzh"] = true });

        Assert.False(anyFailed);
        Assert.Equal(["associate:zip", "disassociate:7z"], calls);
    }

    [Fact]
    public void AssociateFails()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", true)],
            new Dictionary<string, bool> { ["zip"] = false },
            associateResult: _ => false);

        Assert.True(anyFailed);
        Assert.Equal(["associate:zip"], calls);
    }

    [Fact]
    public void DisassociateFails()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", false)],
            new Dictionary<string, bool> { ["zip"] = true },
            disassociateResult: _ => false);

        Assert.True(anyFailed);
        Assert.Equal(["disassociate:zip"], calls);
    }

    [Fact]
    public void AFailureDoesNotStopTheLaterItems()
    {
        var (anyFailed, calls) = Sync(
            [Item("zip", true), Item("7z", true)],
            new Dictionary<string, bool> { ["zip"] = false, ["7z"] = false },
            associateResult: e => e != "zip");

        Assert.True(anyFailed);
        Assert.Equal(["associate:zip", "associate:7z"], calls);
    }

    [Fact]
    public void AFailureIsKeptWhenALaterItemSucceeds()
    {
        var (anyFailed, _) = Sync(
            [Item("zip", true), Item("7z", false)],
            new Dictionary<string, bool> { ["zip"] = false, ["7z"] = true },
            associateResult: _ => false);

        Assert.True(anyFailed);
    }
}
