using System.Globalization;
using System.Text.Json;

namespace RoomLink.Core;

public enum WorkStatus { New, InProgress, Pending, Delayed, Completed }

public static class Labels
{
    public static string Status(WorkStatus value) => value == WorkStatus.InProgress ? "In progress" : value.ToString();
}

public static class DailyGroup
{
    public const string Prefix = "roomlink/v1/";
    public static string Id(DateOnly date) => Prefix + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string Today => Id(DateOnly.FromDateTime(DateTime.Now));
    public static bool TryDate(string id, out DateOnly date) =>
        DateOnly.TryParseExact(id.StartsWith(Prefix, StringComparison.Ordinal) ? id[Prefix.Length..] : "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    public static string Name(string id) => TryDate(id, out var date) ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " work" : id;
}

public static class EventKinds
{
    public const string GroupOpened = "group-opened";
    public const string WorkCreated = "work-created";
    public const string WorkUpdated = "work-updated";
    public const string WorkLinked = "work-linked";
    public const string ChatPosted = "chat-posted";
    public const string ChatDelivered = "chat-delivered";
    public static readonly HashSet<string> All = [GroupOpened, WorkCreated, WorkUpdated, WorkLinked, ChatPosted, ChatDelivered];
}

public sealed record SyncEvent(Guid Id, Guid OriginDevice, int OriginRoom, long Sequence, long LogicalTime,
    string Kind, string GroupId, string Body, DateTimeOffset CreatedUtc);
public sealed record WorkCreated(string DisplayId, string Title, string Notes);
public sealed record WorkUpdated(Guid WorkId, string Title, string Notes, WorkStatus Status);
public sealed record WorkLinked(Guid WorkId);
public sealed record ChatPosted(int ToRoom, string Text);
public sealed record ChatDelivered(Guid MessageId);
public sealed record WorkHistory(DateTimeOffset Time, string Description);
public sealed record WorkItem(Guid Id, string DisplayId, Guid OwnerDevice, int OwnerRoom, string Title,
    string Notes, WorkStatus Status, long Revision, IReadOnlySet<string> Groups, IReadOnlyList<WorkHistory> History);
public sealed record ChatMessage(Guid Id, string GroupId, int FromRoom, int ToRoom, string Text,
    DateTimeOffset CreatedUtc, long LogicalTime, bool Replicated, bool Delivered, bool IsRead);
public sealed record StoreSnapshot(IReadOnlyList<string> Groups, IReadOnlyList<WorkItem> Work,
    IReadOnlyList<ChatMessage> Messages, int PendingChanges);

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("Missing event body.");
}
