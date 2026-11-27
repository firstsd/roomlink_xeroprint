namespace RoomLink.Core;

internal static class Projection
{
    public static StoreSnapshot Build(IReadOnlyList<SyncEvent> events, HashSet<Guid> replicated, HashSet<Guid> read, Guid localDevice)
    {
        var groups = events.Select(x => x.GroupId).Distinct().OrderDescending().ToArray();
        var work = new Dictionary<Guid, WorkItem>();
        foreach (var e in events.Where(x => x.Kind == EventKinds.WorkCreated))
        {
            var body = WireJson.Read<WorkCreated>(e.Body);
            work[e.Id] = new(e.Id, body.DisplayId, e.OriginDevice, e.OriginRoom, body.Title, body.Notes,
                WorkStatus.New, e.Sequence, new HashSet<string> { e.GroupId }, [new(e.CreatedUtc, $"Created by Room {e.OriginRoom}")]);
        }
        foreach (var e in events.Where(x => x.Kind == EventKinds.WorkUpdated).OrderBy(x => x.Sequence))
        {
            var body = WireJson.Read<WorkUpdated>(e.Body);
            if (!work.TryGetValue(body.WorkId, out var item) || item.OwnerDevice != e.OriginDevice || item.OwnerRoom != e.OriginRoom || e.Sequence <= item.Revision) continue;
            work[item.Id] = item with { Title = body.Title, Notes = body.Notes, Status = body.Status, Revision = e.Sequence,
                History = [.. item.History, new(e.CreatedUtc, $"Room {e.OriginRoom}: {Labels.Status(body.Status)} · {body.Title}")] };
        }
        foreach (var e in events.Where(x => x.Kind == EventKinds.WorkLinked))
        {
            var body = WireJson.Read<WorkLinked>(e.Body);
            if (work.TryGetValue(body.WorkId, out var item))
                work[item.Id] = item with { Groups = new HashSet<string>(item.Groups) { e.GroupId } };
        }
        var deliveries = events.Where(x => x.Kind == EventKinds.ChatDelivered)
            .Select(x => (Event: x, Body: WireJson.Read<ChatDelivered>(x.Body))).ToLookup(x => x.Body.MessageId);
        var messages = events.Where(x => x.Kind == EventKinds.ChatPosted).Select(e =>
        {
            var body = WireJson.Read<ChatPosted>(e.Body);
            return new ChatMessage(e.Id, e.GroupId, e.OriginRoom, body.ToRoom, body.Text, e.CreatedUtc, e.LogicalTime,
                replicated.Contains(e.Id), deliveries[e.Id].Any(d => d.Event.OriginRoom == body.ToRoom && d.Event.GroupId == e.GroupId), read.Contains(e.Id));
        }).OrderBy(x => x.LogicalTime).ThenBy(x => x.FromRoom).ThenBy(x => x.Id).ToArray();
        return new(groups, work.Values.OrderBy(x => x.DisplayId, StringComparer.Ordinal).ToArray(), messages,
            events.Count(x => x.OriginDevice == localDevice && !replicated.Contains(x.Id)));
    }
}
