using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Lhamiel.Util;
using Lhamiel.ViewModels;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// メイン画面まわりの判断。Avalonia の画面は作れないため、取り出した関数で確かめる。
/// </summary>
public class MainWindowBehaviorTests
{
    private sealed record FakeWindow(string Name, bool Active = false, bool Visible = false);

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void NeedsNewMainWindow_WhenMissingOrClosed(bool exists, bool closed, bool expected)
    {
        Assert.Equal(expected, App.NeedsNewMainWindow(exists, closed));
    }

    [Fact]
    public void SelectOwnerWindow_AClosedMainWindow_IsNotAnOwner()
    {
        var closed = new FakeWindow("closed");

        Assert.Null(MessageService.SelectOwnerWindow([], closed, w => w.Active, w => w.Visible));
    }

    [Fact]
    public void SelectOwnerWindow_PrefersTheActiveVisibleWindow()
    {
        var active = new FakeWindow("active", Active: true, Visible: true);
        var last = new FakeWindow("last", Visible: true);

        Assert.Same(active, MessageService.SelectOwnerWindow([active, last], last, w => w.Active, w => w.Visible));
    }

    [Fact]
    public void ReplaceItems_ReplacesEveryElementInPlace()
    {
        var items = new ObservableCollection<FakeWindow> { new("a"), new("b") };
        var actions = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => actions.Add(e.Action);

        MainWindowViewModel.ReplaceItems(items, item => item with { });

        Assert.Equal([NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Replace], actions);
        Assert.Equal(["a", "b"], items.Select(item => item.Name));
    }

    [Fact]
    public void DeferAssociationRestore_MarksAtOnceAndRestoresLater()
    {
        var calls = new List<string>();
        Action? posted = null;

        MainWindowViewModel.DeferAssociationRestore(
            () => calls.Add("mark"), () => calls.Add("restore"), action => posted = action);

        Assert.Equal(["mark"], calls);
        posted!();
        Assert.Equal(["mark", "restore"], calls);
    }

    [Fact]
    public void SaveIgnoredUpdateTag_Success_PublishesAfterSaving()
    {
        var calls = new List<string>();

        App.SaveIgnoredUpdateTag(() => calls.Add("save"), () => calls.Add("publish"), _ => calls.Add("failure"));

        Assert.Equal(["save", "publish"], calls);
    }

    [Fact]
    public void SaveIgnoredUpdateTag_Failure_DoesNotPublish()
    {
        var calls = new List<string>();

        App.SaveIgnoredUpdateTag(
            () => throw new IOException(), () => calls.Add("publish"), _ => calls.Add("failure"));

        Assert.Equal(["failure"], calls);
    }

    [Fact]
    public void StopAcceptingThenSave_CancelsIpcBeforeSaving()
    {
        using var cancellation = new CancellationTokenSource();
        var cancelledWhileSaving = false;

        App.StopAcceptingThenSave(cancellation, () => cancelledWhileSaving = cancellation.IsCancellationRequested);

        Assert.True(cancelledWhileSaving);
    }
}
