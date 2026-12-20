using System.Collections.ObjectModel;
using L4D2Mods.Core.Collections;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ObservableCollectionSyncTests
{
    [Fact]
    public void Sync_keeps_surviving_item_instances_and_only_moves_inserts_removes()
    {
        var a = new object();
        var b = new object();
        var c = new object();
        var d = new object();
        var target = new ObservableCollection<object> { a, b, c };
        var changes = new List<string>();
        target.CollectionChanged += (_, e) => changes.Add($"{e.Action}:{e.OldItems?.Count ?? 0}:{e.NewItems?.Count ?? 0}");

        target.SyncWith(new[] { b, d, a });

        Assert.Equal(new[] { b, d, a }, target);
        Assert.Same(b, target[0]);
        Assert.DoesNotContain(changes, x => x.StartsWith("Reset", StringComparison.Ordinal));
        Assert.Contains(changes, x => x.StartsWith("Remove", StringComparison.Ordinal));
        Assert.Contains(changes, x => x.StartsWith("Add", StringComparison.Ordinal));
    }

    [Fact]
    public void Sync_to_same_prefix_does_not_clear_or_remove_items()
    {
        var target = new ObservableCollection<string> { "a", "b", "c" };
        var changes = new List<string>();
        target.CollectionChanged += (_, e) => changes.Add(e.Action.ToString());

        target.SyncWith(new[] { "a", "b" });

        Assert.Equal(new[] { "a", "b" }, target);
        Assert.Equal(new[] { "Remove" }, changes);
    }

    [Fact]
    public void Sync_to_empty_removes_everything()
    {
        var target = new ObservableCollection<string> { "a", "b" };

        target.SyncWith(Array.Empty<string>());

        Assert.Empty(target);
    }
}
