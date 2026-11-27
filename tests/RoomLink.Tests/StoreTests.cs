using RoomLink.Core;
using Xunit;

namespace RoomLink.Tests;

public sealed class StoreTests
{
    private static readonly string Day = DailyGroup.Id(new DateOnly(2026, 11, 11));

    [Fact]
    public async Task LocalWorkSurvivesRestartWithIdentityHistoryAndCounter()
    {
        await using var rig = new Rig();
        var store = await rig.StoreAsync(1);
        await store.OpenGroupAsync(Day);
        var id = await store.CreateWorkAsync(Day, "Order", "Pack carefully");
        await store.UpdateWorkAsync(id, "Order 104", "Ready for packing", WorkStatus.InProgress);
        var device = store.DeviceId;
        store = await rig.RestartAsync(store);
        var snapshot = await store.SnapshotAsync();
        var item = Assert.Single(snapshot.Work);
        Assert.Equal(device, store.DeviceId);
        Assert.Equal(id, item.Id);
        Assert.Equal("Order 104", item.Title);
        Assert.Equal("Ready for packing", item.Notes);
        Assert.Equal(WorkStatus.InProgress, item.Status);
        Assert.Equal(2, item.History.Count);
        Assert.True(snapshot.PendingChanges > 0);
        await store.CreateWorkAsync(Day, "Second", "");
        Assert.Equal(new[] { "R1-001", "R1-002" }, (await store.SnapshotAsync()).Work.Select(w => w.DisplayId));
    }

    [Fact]
    public async Task MissingGapsDuplicateBatchesAndClockSkewConvergeInOriginSequence()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var two = await rig.StoreAsync(2);
        await one.OpenGroupAsync(Day);
        var id = await one.CreateWorkAsync(Day, "Prepare", "");
        await one.UpdateWorkAsync(id, "Prepare", "First", WorkStatus.InProgress);
        await one.UpdateWorkAsync(id, "Prepare", "Latest", WorkStatus.Delayed);
        var events = await one.MissingEventsAsync([]);
        events = events.Select(e => e with { CreatedUtc = DateTimeOffset.UtcNow.AddDays(-e.Sequence * 3) }).ToList();
        await two.IngestAsync([events[^1]]);
        Assert.Equal(0, (await two.WatermarksAsync())[one.DeviceId]);
        await two.IngestAsync(events.AsEnumerable().Reverse().ToList());
        Assert.Equal(0, await two.IngestAsync(events));
        var item = Assert.Single((await two.SnapshotAsync()).Work);
        Assert.Equal("Latest", item.Notes);
        Assert.Equal(WorkStatus.Delayed, item.Status);
        Assert.Equal(3, item.History.Count);
        Assert.Equal(4, (await two.WatermarksAsync())[one.DeviceId]);
    }

    [Fact]
    public async Task OtherRoomCannotEditLocallyOrOverwriteThroughReceivedEvent()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var two = await rig.StoreAsync(2);
        var id = await one.CreateWorkAsync(Day, "Owned by one", "");
        await two.IngestAsync(await one.MissingEventsAsync([]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => two.UpdateWorkAsync(id, "Changed", "", WorkStatus.Completed));
        var foreign = new SyncEvent(Guid.NewGuid(), two.DeviceId, 2, 1, 200, EventKinds.WorkUpdated, Day,
            WireJson.Write(new WorkUpdated(id, "Foreign update", "", WorkStatus.Completed)), DateTimeOffset.UtcNow);
        await one.IngestAsync([foreign]);
        var work = Assert.Single((await one.SnapshotAsync()).Work);
        Assert.Equal("Owned by one", work.Title);
        Assert.Equal(WorkStatus.New, work.Status);
    }

    [Fact]
    public async Task CarryoverLinksSameItemWithoutDuplicatesAndPreservesOwnership()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var two = await rig.StoreAsync(2);
        var id = await one.CreateWorkAsync(Day, "Unfinished", "Note");
        var completed = await one.CreateWorkAsync(Day, "Finished", "");
        await one.UpdateWorkAsync(completed, "Finished", "", WorkStatus.Completed);
        await two.IngestAsync(await one.MissingEventsAsync([]));
        var tomorrow = DailyGroup.Id(new DateOnly(2026, 11, 12));
        await one.OpenGroupAsync(tomorrow);
        await two.OpenGroupAsync(tomorrow);
        await one.CarryWorkAsync(tomorrow, [id, completed, id]);
        await two.CarryWorkAsync(tomorrow, [id]);
        await rig.ExchangeAsync(one, two);
        var items = (await two.SnapshotAsync()).Work;
        Assert.Equal(2, items.Count);
        var carried = items.Single(w => w.Id == id);
        Assert.Equal(1, carried.OwnerRoom);
        Assert.Equal("Note", carried.Notes);
        Assert.Equal(2, carried.Groups.Count);
        Assert.DoesNotContain(tomorrow, items.Single(w => w.Id == completed).Groups);
        await one.UpdateWorkAsync(id, "Unfinished", "Updated today", WorkStatus.InProgress);
        await rig.ExchangeAsync(one, two);
        Assert.Equal(WorkStatus.InProgress, (await two.SnapshotAsync()).Work.Single(w => w.Id == id).Status);
    }

    [Fact]
    public async Task ChatWaitsThenSendsThenDeliversOnlyWhenRecipientStoresIt()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var two = await rig.StoreAsync(2);
        var three = await rig.StoreAsync(3);
        var id = await one.SendMessageAsync(Day, 2, "Progress?");
        var message = Assert.Single((await one.SnapshotAsync()).Messages);
        Assert.False(message.Replicated);
        Assert.False(message.Delivered);
        await rig.ExchangeAsync(one, three);
        message = Assert.Single((await one.SnapshotAsync()).Messages);
        Assert.True(message.Replicated);
        Assert.False(message.Delivered);
        await three.EnsureDeliveryReceiptsAsync();
        await rig.ExchangeAsync(one, three);
        Assert.False(Assert.Single((await one.SnapshotAsync()).Messages).Delivered);
        await rig.ExchangeAsync(three, two);
        await two.EnsureDeliveryReceiptsAsync();
        await rig.ExchangeAsync(one, two);
        Assert.True(Assert.Single((await one.SnapshotAsync()).Messages).Delivered);
        Assert.False(Assert.Single((await two.SnapshotAsync()).Messages).IsRead);
        await two.MarkReadAsync([id]);
        two = await rig.RestartAsync(two);
        Assert.True(Assert.Single((await two.SnapshotAsync()).Messages).IsRead);
    }

    [Fact]
    public async Task InvalidBatchRollsBackAllEventsAndRoomBindings()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var two = await rig.StoreAsync(2);
        await one.CreateWorkAsync(Day, "Valid", "");
        var good = Assert.Single(await one.MissingEventsAsync([]));
        var bad = good with { Id = Guid.NewGuid(), Sequence = 2, Kind = "invalid" };
        await Assert.ThrowsAsync<InvalidDataException>(() => two.IngestAsync([good, bad]));
        Assert.Empty((await two.SnapshotAsync()).Work);
        Assert.Empty(await two.WatermarksAsync());
        await two.BindPeerAsync(1, Guid.NewGuid()); // Rolled-back first event did not claim Room 1.
    }

    [Fact]
    public async Task DuplicateRoomAssignmentIsRejected()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => one.BindPeerAsync(1, Guid.NewGuid()));
    }

    [Fact]
    public async Task ReusedEventIdentityWithDifferentContentIsRejected()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var two = await rig.StoreAsync(2);
        await one.CreateWorkAsync(Day, "Original", "");
        var e = Assert.Single(await one.MissingEventsAsync([]));
        await two.IngestAsync([e]);
        await Assert.ThrowsAsync<InvalidDataException>(() => two.IngestAsync([e with { Body = WireJson.Write(new WorkCreated("R1-001", "Different", "")) }]));
    }

    [Fact]
    public async Task CatchingUpFromRestoredBackupAdvancesOwnDisplayCounter()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        await one.CreateWorkAsync(Day, "First", "");
        var backup = await one.MissingEventsAsync([]);
        // A replica supplies work created after the restored backup.
        var later = new SyncEvent(Guid.NewGuid(), one.DeviceId, 1, 2, 2, EventKinds.WorkCreated, Day,
            WireJson.Write(new WorkCreated("R1-002", "Later", "")), DateTimeOffset.UtcNow);
        await one.IngestAsync([later]);
        await one.CreateWorkAsync(Day, "After recovery", "");
        Assert.Equal(new[] { "R1-001", "R1-002", "R1-003" }, (await one.SnapshotAsync()).Work.Select(w => w.DisplayId));
        Assert.Single(backup);
    }

    [Fact]
    public async Task BatchedReplayMovesBeyond64EventsForMultipleOrigins()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2); var three = await rig.StoreAsync(3);
        for (var i = 0; i < 90; i++)
        {
            await one.CreateWorkAsync(Day, "One " + i, "");
            await two.CreateWorkAsync(Day, "Two " + i, "");
        }
        await rig.ExchangeAsync(one, two);
        await rig.ExchangeAsync(two, three);
        Assert.Equal(180, (await three.SnapshotAsync()).Work.Count);
        Assert.Equal(90, (await three.WatermarksAsync())[one.DeviceId]);
        Assert.Equal(90, (await three.WatermarksAsync())[two.DeviceId]);
        Assert.Empty(await two.MissingEventsAsync(await three.WatermarksAsync()));
    }
}
