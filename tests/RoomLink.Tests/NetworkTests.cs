using System.Diagnostics;
using RoomLink.Core;
using RoomLink.Network;
using Xunit;

namespace RoomLink.Tests;

public sealed class NetworkTests
{
    private static readonly string Day = DailyGroup.Id(new DateOnly(2026, 11, 11));
    private static async Task ConnectAsync(params RoomNode[] nodes)
    {
        foreach (var node in nodes)
            foreach (var peer in nodes.Where(p => p != node)) node.ConnectTo("127.0.0.1", (await peer.HelloAsync()).Port);
        await Rig.UntilAsync(() => Task.FromResult(nodes.All(n => nodes.Where(other => other != n)
            .All(other => n.Peers.Any(p => p.Connected && p.Hello.DeviceId == other.Store.DeviceId)))), "all peer connections");
    }

    [Fact]
    public async Task CustomNamesPropagateAndRenamePreservesWorkIdentityAndOwnership()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2);
        var n1 = await rig.NodeAsync(one, roomName: "Front desk");
        var n2 = await rig.NodeAsync(two, roomName: "Canon printing");
        await n1.JoinAsync(Day); await n2.JoinAsync(Day); await ConnectAsync(n1, n2);
        Assert.Equal("Canon printing", n1.NameFor(2));
        Assert.Equal("Front desk", n2.NameFor(1));
        var id = await one.CreateWorkAsync(Day, "Print order", "");
        await n1.RenameAsync("  Reception  ");
        await Rig.UntilAsync(async () => n2.NameFor(1) == "Reception" && (await two.SnapshotAsync()).Work.Any(w => w.Id == id), "name and work propagated");
        var work = Assert.Single((await two.SnapshotAsync()).Work);
        Assert.Equal("R1-001", work.DisplayId);
        Assert.Equal(1, work.OwnerRoom);
        Assert.Equal(one.DeviceId, work.OwnerDevice);
        await Assert.ThrowsAsync<InvalidOperationException>(() => two.UpdateWorkAsync(id, "Other room", "", WorkStatus.Completed));
    }

    [Fact]
    public async Task CustomNamesSurviveRestartWhileOtherRoomIsOffline()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2);
        var originalId = one.DeviceId;
        var n1 = await rig.NodeAsync(one, roomName: "受付");
        var n2 = await rig.NodeAsync(two, roomName: "Canon printing");
        await ConnectAsync(n1, n2);
        await rig.StopNodeAsync(n2); await rig.StopNodeAsync(n1);
        one = await rig.RestartAsync(one);
        n1 = await rig.NodeAsync(one);
        Assert.Equal(originalId, one.DeviceId);
        Assert.Equal("受付", n1.NameFor(1));
        Assert.Equal("Canon printing", n1.NameFor(2));
        Assert.Empty(n1.Peers);
        Assert.Empty(await one.MissingEventsAsync([])); // Names do not create or renumber work events.
    }

    [Fact]
    public async Task LegacyRoomAnnouncementDoesNotEraseCachedCustomName()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1);
        var node = await rig.NodeAsync(one);
        var device = Guid.NewGuid();
        var port = Rig.FreePort();
        await node.AcceptHelloAsync(new(1, device, 2, port, null, 0, [], RoomName: "Production"), "127.0.0.1");
        var legacy = WireJson.Read<PeerHello>(WireJson.Write(new { protocol = 1, deviceId = device, room = 2, port, hostRoom = 0, groups = Array.Empty<string>() }));
        await node.AcceptHelloAsync(legacy, "127.0.0.1");
        Assert.Equal("Production", node.NameFor(2));
        Assert.Equal("Production", (await one.ReadRoomNamesAsync())[2]);
    }

    [Fact]
    public async Task ConcurrentStartsConvergeAndWorkReplicatesWithinTwoSeconds()
    {
        await using var rig = new Rig();
        var stores = new[] { await rig.StoreAsync(1), await rig.StoreAsync(2), await rig.StoreAsync(3) };
        var nodes = new[] { await rig.NodeAsync(stores[0]), await rig.NodeAsync(stores[1]), await rig.NodeAsync(stores[2]) };
        await Task.WhenAll(nodes.Select(n => n.JoinAsync(Day)));
        await ConnectAsync(nodes);
        await Rig.UntilAsync(() => Task.FromResult(nodes.All(n => n.HostRoom == 1)), "single agreed host");
        var timer = Stopwatch.StartNew();
        await Task.WhenAll(stores.Select(s => s.CreateWorkAsync(Day, "Work from " + s.Room, "")));
        await Rig.UntilAsync(async () => (await Task.WhenAll(stores.Select(s => s.SnapshotAsync()))).All(s => s.Work.Count == 3), "all work replicated", 3);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"Replication took {timer.Elapsed}.");
        foreach (var store in stores)
        {
            var snapshot = await store.SnapshotAsync();
            Assert.Single(snapshot.Groups);
            Assert.Equal(3, snapshot.Work.Select(w => w.DisplayId).Distinct().Count());
        }
    }

    [Fact]
    public async Task ExistingHostIsRetainedThenTransfersAndReturningNodeCatchesUp()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2); var three = await rig.StoreAsync(3);
        var n3 = await rig.NodeAsync(three); await n3.JoinAsync(Day);
        var n1 = await rig.NodeAsync(one); var n2 = await rig.NodeAsync(two);
        n1.ConnectTo("127.0.0.1", (await n3.HelloAsync()).Port);
        n2.ConnectTo("127.0.0.1", (await n3.HelloAsync()).Port);
        await Rig.UntilAsync(() => Task.FromResult(new[] { n1, n2, n3 }.All(n => n.Peers.Count(p => p.Connected) == 2)), "one manual address discovers the complete mesh");
        await n1.JoinAsync(Day); await n2.JoinAsync(Day);
        await Rig.UntilAsync(() => Task.FromResult(n1.HostRoom == 3 && n2.HostRoom == 3 && n3.HostRoom == 3), "original host retained");
        var old = await three.CreateWorkAsync(Day, "From original host", "");
        await Rig.UntilAsync(async () => (await one.SnapshotAsync()).Work.Any(w => w.Id == old) && (await two.SnapshotAsync()).Work.Any(w => w.Id == old), "host work copied");
        var port3 = (await n3.HelloAsync()).Port;
        await rig.StopNodeAsync(n3);
        var timer = Stopwatch.StartNew();
        await Rig.UntilAsync(() => Task.FromResult(n1.HostRoom == 1 && n2.HostRoom == 1), "host transfer", 10);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10));
        await one.CreateWorkAsync(Day, "After takeover", "");
        await three.UpdateWorkAsync(old, "Offline host edit", "Waiting to sync", WorkStatus.Delayed);
        n3 = await rig.NodeAsync(three, port3); await n3.JoinAsync(Day);
        await Rig.UntilAsync(async () => (await three.SnapshotAsync()).Work.Count == 2 &&
            (await one.SnapshotAsync()).Work.Single(w => w.Id == old).Status == WorkStatus.Delayed, "returning host converges");
        await Rig.UntilAsync(() => Task.FromResult(n3.HostRoom == 1), "returning host accepts current host");
    }

    [Fact]
    public async Task IsolatedRoomQueuesWorkAndChatAndDeliversAfterReconnection()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2);
        var n1 = await rig.NodeAsync(one); await n1.JoinAsync(Day);
        var id = await one.CreateWorkAsync(Day, "Offline work", "");
        await one.UpdateWorkAsync(id, "Offline work", "Updated", WorkStatus.Pending);
        var message = await one.SendMessageAsync(Day, 2, "Are you available?");
        Assert.False(Assert.Single((await one.SnapshotAsync()).Messages).Delivered);
        var n2 = await rig.NodeAsync(two); await n2.JoinAsync(Day);
        // Only one manual connection is entered; the reverse connection is learned automatically.
        n1.ConnectTo("127.0.0.1", (await n2.HelloAsync()).Port);
        await Rig.UntilAsync(async () => (await two.SnapshotAsync()).Work.SingleOrDefault(w => w.Id == id)?.Status == WorkStatus.Pending &&
            (await one.SnapshotAsync()).Messages.Single(m => m.Id == message).Delivered, "offline work and chat delivered");
        await Rig.UntilAsync(async () => (await one.SnapshotAsync()).PendingChanges == 0, "durable acknowledgments");
    }

    [Fact]
    public async Task BuzzIsDeliveredOnceAndSenderCooldownIsEnforced()
    {
        await using var rig = new Rig();
        var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2);
        var n1 = await rig.NodeAsync(one); var n2 = await rig.NodeAsync(two);
        await n1.JoinAsync(Day); await n2.JoinAsync(Day); await ConnectAsync(n1, n2);
        await Rig.UntilAsync(() => Task.FromResult(n1.CanBuzz(2)), "buzz available");
        var count = 0; n2.BuzzReceived += _ => Interlocked.Increment(ref count);
        await n1.SendBuzzAsync(2);
        await Rig.UntilAsync(() => Task.FromResult(count == 1), "buzz delivered");
        await Assert.ThrowsAsync<InvalidOperationException>(() => n1.SendBuzzAsync(2));
        var duplicate = new BuzzPacket(Guid.NewGuid(), 1, 2, Day);
        n2.ReceiveBuzz(await n1.HelloAsync(), duplicate); n2.ReceiveBuzz(await n1.HelloAsync(), duplicate);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task AbruptHostProcessKillPreservesReplicasAndAllowsTakeover()
    {
        await using var rig = new Rig();
        var hostPort = Rig.FreePort();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var harness = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../RoomLink.NodeHarness/bin", configuration, "net10.0/RoomLink.NodeHarness.dll"));
        Assert.True(File.Exists(harness), harness);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(harness); start.ArgumentList.Add(Path.Combine(rig.Folder, "process-host.db")); start.ArgumentList.Add(hostPort.ToString());
        using var process = Process.Start(start)!;
        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("READY", line);
            var one = await rig.StoreAsync(1); var two = await rig.StoreAsync(2);
            var n1 = await rig.NodeAsync(one); var n2 = await rig.NodeAsync(two);
            n1.ConnectTo("127.0.0.1", hostPort); n2.ConnectTo("127.0.0.1", hostPort);
            await Rig.UntilAsync(async () => (await one.SnapshotAsync()).Work.Count == 1 && (await two.SnapshotAsync()).Work.Count == 1, "process host work replicated");
            await n1.JoinAsync(Day); await n2.JoinAsync(Day); await ConnectAsync(n1, n2);
            await Rig.UntilAsync(() => Task.FromResult(n1.HostRoom == 3 && n2.HostRoom == 3), "process host selected");
            process.Kill(entireProcessTree: true); await process.WaitForExitAsync();
            await Rig.UntilAsync(() => Task.FromResult(n1.HostRoom == 1 && n2.HostRoom == 1), "takeover after abrupt kill", 10);
            await one.SendMessageAsync(Day, 2, "Still working");
            await Rig.UntilAsync(async () => (await one.SnapshotAsync()).Messages.Single().Delivered, "chat after process kill");
            await using var restored = new RoomStore(Path.Combine(rig.Folder, "process-host.db"), 3);
            await restored.InitializeAsync();
            Assert.Equal("Durable process work", Assert.Single((await restored.SnapshotAsync()).Work).Title);
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }
}
