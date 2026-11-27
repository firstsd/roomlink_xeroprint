using Microsoft.AspNetCore.SignalR;
using RoomLink.Core;

namespace RoomLink.Network;

public sealed class SyncHub(RoomNode node) : Hub
{
    public async Task<PeerHello> Hello(PeerHello hello)
    {
        try { await node.AcceptHelloAsync(hello, Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString() ?? ""); }
        catch (InvalidOperationException ex) { node.IdentityConflict(ex.Message); throw new HubException(ex.Message); }
        Context.Items["peer"] = hello;
        return await node.HelloAsync();
    }

    private PeerHello RequirePeer() => Context.Items.TryGetValue("peer", out var peer) && peer is PeerHello hello
        ? hello : throw new HubException("Connect with Hello first.");

    public Task<List<SyncEvent>> ReadEvents(Dictionary<Guid, long> watermarks)
    {
        RequirePeer();
        if (watermarks.Count > 3) throw new HubException("Invalid synchronization cursor.");
        return node.Store.MissingEventsAsync(watermarks);
    }

    public Task<List<Guid>> ConfirmStored(List<Guid> ids) { RequirePeer(); return node.Store.ConfirmStoredAsync(ids); }
    public Task Acknowledge(List<Guid> ids)
    {
        if (ids.Count > 256) throw new HubException("Acknowledgment batch is too large.");
        return node.Store.AcknowledgeAsync(RequirePeer().DeviceId, ids);
    }
    public void Buzz(BuzzPacket packet) => node.ReceiveBuzz(RequirePeer(), packet);
}
