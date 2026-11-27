using System.Net;
using System.Net.Sockets;
using RoomLink.Core;
using RoomLink.Network;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace RoomLink.Tests;

internal sealed class Rig : IAsyncDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "RoomLinkTests", Guid.NewGuid().ToString("N"));
    private readonly List<RoomStore> _stores = [];
    private readonly List<RoomNode> _nodes = [];
    private readonly Dictionary<RoomStore, string> _paths = [];
    public async Task<RoomStore> StoreAsync(int room)
    {
        var path = Path.Combine(Folder, "room" + room + ".db");
        var store = new RoomStore(path, room);
        await store.InitializeAsync();
        _stores.Add(store); _paths[store] = path;
        return store;
    }
    public async Task<RoomStore> RestartAsync(RoomStore store)
    {
        var room = store.Room;
        var path = _paths[store];
        await store.DisposeAsync(); _stores.Remove(store);
        var replacement = new RoomStore(path, room); await replacement.InitializeAsync();
        _stores.Add(replacement); _paths[replacement] = path;
        return replacement;
    }
    public async Task<RoomNode> NodeAsync(RoomStore store, int? port = null, string? roomName = null)
    {
        var node = new RoomNode(store, new(port ?? FreePort(), Discovery: false, LoopbackOnly: true, RoomName: roomName));
        await node.StartAsync(); _nodes.Add(node); return node;
    }
    public async Task StopNodeAsync(RoomNode node) { await node.DisposeAsync(); _nodes.Remove(node); }
    public async Task ExchangeAsync(RoomStore a, RoomStore b)
    {
        foreach (var (from, to) in new[] { (a, b), (b, a) })
        {
            while (true)
            {
                var batch = await from.MissingEventsAsync(await to.WatermarksAsync());
                if (batch.Count == 0) break;
                await to.IngestAsync(batch);
                await from.AcknowledgeAsync(to.DeviceId, batch.Select(e => e.Id));
            }
        }
    }
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port;
    }
    public static async Task UntilAsync(Func<Task<bool>> condition, string because, int seconds = 15)
    {
        var timeout = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < timeout) { if (await condition()) return; await Task.Delay(80); }
        Assert.Fail("Timed out: " + because);
    }
    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes) await node.DisposeAsync();
        foreach (var store in _stores) await store.DisposeAsync();
        try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch (IOException) { }
    }
}
