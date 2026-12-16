using System.Collections.Specialized;
using CANDesk.App.ViewModels;
using Xunit;

namespace CANDesk.Core.Tests;

public sealed class BusyOperationTrackerTests
{
    [Fact]
    public void BeginAndDispose_TogglesBusyStateAndClearsMetadata()
    {
        var tracker = new BusyOperationTracker();
        Assert.False(tracker.IsBusy);
        Assert.False(tracker.HasDetail);

        using (tracker.Begin("Loading CAN Database...", "vehicle.dbc"))
        {
            Assert.True(tracker.IsBusy);
            Assert.Equal("Loading CAN Database...", tracker.Title);
            Assert.Equal("vehicle.dbc", tracker.Detail);
            Assert.True(tracker.HasDetail);
        }

        Assert.False(tracker.IsBusy);
        Assert.Empty(tracker.Title);
        Assert.Empty(tracker.Detail);
        Assert.False(tracker.HasDetail);
    }

    [Fact]
    public void NestedAndOutOfOrderScopes_RemainBusyUntilAllComplete()
    {
        var tracker = new BusyOperationTracker();
        var outer = tracker.Begin("Outer", "a.dbc");
        var inner = tracker.Begin("Inner", "b.dbc");

        Assert.True(tracker.IsBusy);
        Assert.Equal("Inner", tracker.Title);

        // Disposing outer early must still keep inner active and visible.
        outer.Dispose();
        Assert.True(tracker.IsBusy);
        Assert.Equal("Inner", tracker.Title);

        // Repeated dispose is a no-op.
        outer.Dispose();
        Assert.True(tracker.IsBusy);

        inner.Dispose();
        Assert.False(tracker.IsBusy);
        Assert.Empty(tracker.Title);
    }

    [Fact]
    public void BulkObservableCollection_ReplaceAllRaisesSingleResetNotification()
    {
        var collection = new BulkObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, args) => events.Add(args.Action);

        collection.ReplaceAll(Enumerable.Range(1, 500));

        Assert.Equal(500, collection.Count);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
    }
}
