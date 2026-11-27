using Microsoft.Data.Sqlite;

namespace RoomLink.Core;

public sealed class RoomStore : IAsyncDisposable
{
    private readonly SqliteConnection _db;
    private SqliteTransaction? _transaction;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public Guid DeviceId { get; private set; }
    public int Room { get; }
    public event Action? Changed;

    public RoomStore(string file, int room)
    {
        if (room is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(room));
        Room = room;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
    }

    public async Task InitializeAsync()
    {
        await _db.OpenAsync();
        await ExecuteAsync("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY, device TEXT NOT NULL, room INTEGER NOT NULL,
                sequence INTEGER NOT NULL, logical INTEGER NOT NULL, kind TEXT NOT NULL, group_id TEXT NOT NULL,
                body TEXT NOT NULL, created TEXT NOT NULL, UNIQUE(device,sequence));
            CREATE TABLE IF NOT EXISTS acks(event_id TEXT NOT NULL, peer TEXT NOT NULL, PRIMARY KEY(event_id,peer));
            CREATE TABLE IF NOT EXISTS reads(message_id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS room_owners(room INTEGER PRIMARY KEY, device TEXT NOT NULL UNIQUE);
            """);
        DeviceId = Guid.Parse(await MetaAsync("device") ?? Guid.NewGuid().ToString());
        var storedRoom = await MetaAsync("room");
        if (storedRoom is not null && storedRoom != Room.ToString()) throw new InvalidOperationException("This data folder belongs to a different room.");
        await SetMetaAsync("device", DeviceId.ToString());
        await SetMetaAsync("room", Room.ToString());
        await BindRoomInternalAsync(Room, DeviceId);
    }

    public async Task BindPeerAsync(int room, Guid device)
    {
        if (room is < 1 or > 3 || device == Guid.Empty) throw new InvalidDataException("Invalid room identity.");
        await _gate.WaitAsync();
        try { await BindRoomInternalAsync(room, device); }
        finally { _gate.Release(); }
    }

    public async Task<Dictionary<int, string>> ReadRoomNamesAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var names = new Dictionary<int, string>();
            for (var room = 1; room <= 3; room++) names[room] = RoomNames.Normalize(room, await MetaAsync($"room-name-{room}"));
            return names;
        }
        finally { _gate.Release(); }
    }

    public async Task SaveRoomNameAsync(int room, string name)
    {
        var normalized = RoomNames.Normalize(room, name);
        var changed = false;
        await _gate.WaitAsync();
        try
        {
            var key = $"room-name-{room}";
            if (await MetaAsync(key) != normalized) { await SetMetaAsync(key, normalized); changed = true; }
        }
        finally { _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    private async Task BindRoomInternalAsync(int room, Guid device)
    {
        using var query = Command("SELECT device FROM room_owners WHERE room=$room", ("$room", room));
        var existing = (string?)await query.ExecuteScalarAsync();
        if (existing is not null && existing != device.ToString())
            throw new InvalidOperationException($"Room {room} is already assigned to another computer. Use its original data folder, or choose a different room on the new computer.");
        using var deviceQuery = Command("SELECT room FROM room_owners WHERE device=$device", ("$device", device.ToString()));
        var existingRoom = await deviceQuery.ExecuteScalarAsync();
        if (existingRoom is not null && Convert.ToInt32(existingRoom) != room) throw new InvalidOperationException("A computer cannot represent two different rooms.");
        await ExecuteAsync("INSERT OR IGNORE INTO room_owners(room,device) VALUES($room,$device)", ("$room", room), ("$device", device.ToString()));
    }

    public async Task OpenGroupAsync(string group)
    {
        if (!DailyGroup.TryDate(group, out _)) throw new ArgumentException("Invalid daily group.", nameof(group));
        await MutateAsync(async () =>
        {
            var events = await ReadEventsInternalAsync();
            if (!events.Any(x => x.GroupId == group)) await AppendInternalAsync(EventKinds.GroupOpened, group, "{}");
        });
    }

    public async Task<Guid> CreateWorkAsync(string group, string title, string notes)
    {
        ValidateText(title, notes);
        Guid id = Guid.Empty;
        await MutateAsync(async () =>
        {
            var number = long.Parse(await MetaAsync("work-counter") ?? "0") + 1;
            await SetMetaAsync("work-counter", number.ToString());
            id = (await AppendInternalAsync(EventKinds.WorkCreated, group, WireJson.Write(new WorkCreated($"R{Room}-{number:D3}", title.Trim(), notes.Trim())))).Id;
        });
        return id;
    }

    public async Task UpdateWorkAsync(Guid id, string title, string notes, WorkStatus status)
    {
        ValidateText(title, notes);
        if (!Enum.IsDefined(status)) throw new ArgumentException("Invalid status.", nameof(status));
        await MutateAsync(async () =>
        {
            var snapshot = await SnapshotInternalAsync();
            var item = snapshot.Work.Single(x => x.Id == id);
            if (item.OwnerDevice != DeviceId || item.OwnerRoom != Room) throw new InvalidOperationException("Only the creating room can edit this work item.");
            await AppendInternalAsync(EventKinds.WorkUpdated, item.Groups.OrderDescending().First(), WireJson.Write(new WorkUpdated(id, title.Trim(), notes.Trim(), status)));
        });
    }

    public async Task CarryWorkAsync(string group, IEnumerable<Guid> ids)
    {
        await MutateAsync(async () =>
        {
            var snapshot = await SnapshotInternalAsync();
            foreach (var id in ids.Distinct())
            {
                var item = snapshot.Work.Single(x => x.Id == id);
                if (!item.Groups.Contains(group) && item.Status != WorkStatus.Completed)
                    await AppendInternalAsync(EventKinds.WorkLinked, group, WireJson.Write(new WorkLinked(id)));
            }
        });
    }

    public async Task<Guid> SendMessageAsync(string group, int toRoom, string text)
    {
        if (toRoom is < 1 or > 3 || toRoom == Room || string.IsNullOrWhiteSpace(text) || text.Length > 4000)
            throw new ArgumentException("Select another room and enter a message of up to 4,000 characters.");
        Guid id = Guid.Empty;
        await MutateAsync(async () => id = (await AppendInternalAsync(EventKinds.ChatPosted, group, WireJson.Write(new ChatPosted(toRoom, text.Trim())))).Id);
        return id;
    }

    public async Task EnsureDeliveryReceiptsAsync()
    {
        var changed = false;
        await _gate.WaitAsync();
        try
        {
            using var tx = _transaction = _db.BeginTransaction();
            var snapshot = await SnapshotInternalAsync();
            foreach (var message in snapshot.Messages.Where(x => x.ToRoom == Room && !x.Delivered))
            {
                await AppendInternalAsync(EventKinds.ChatDelivered, message.GroupId, WireJson.Write(new ChatDelivered(message.Id)));
                changed = true;
            }
            tx.Commit();
        }
        finally { _transaction = null; _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    public async Task MarkReadAsync(IEnumerable<Guid> ids)
    {
        await _gate.WaitAsync();
        var changed = false;
        try
        {
            using var tx = _transaction = _db.BeginTransaction();
            foreach (var id in ids) changed |= await ExecuteAsync("INSERT OR IGNORE INTO reads VALUES($id)", ("$id", id.ToString())) > 0;
            tx.Commit();
        }
        finally { _transaction = null; _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    public async Task<StoreSnapshot> SnapshotAsync()
    {
        await _gate.WaitAsync();
        try { return await SnapshotInternalAsync(); }
        finally { _gate.Release(); }
    }

    public async Task<Dictionary<Guid, long>> WatermarksAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var result = new Dictionary<Guid, long>();
            var origins = new List<(Guid Device, long Count, long Maximum)>();
            using (var summary = Command("SELECT device,COUNT(*),MAX(sequence) FROM events GROUP BY device"))
            using (var reader = await summary.ExecuteReaderAsync())
                while (await reader.ReadAsync()) origins.Add((Guid.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetInt64(2)));
            foreach (var origin in origins)
            {
                if (origin.Count == origin.Maximum) { result[origin.Device] = origin.Maximum; continue; }
                long contiguous = 0;
                using var gaps = Command("SELECT sequence FROM events WHERE device=$device ORDER BY sequence", ("$device", origin.Device.ToString()));
                using var reader = await gaps.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var sequence = reader.GetInt64(0);
                    if (sequence != contiguous + 1) break;
                    contiguous = sequence;
                }
                result[origin.Device] = contiguous;
            }
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<List<SyncEvent>> MissingEventsAsync(Dictionary<Guid, long> watermarks, int limit = 64)
    {
        await _gate.WaitAsync();
        try
        {
            var args = new List<(string, object)> { ("$limit", Math.Clamp(limit, 1, 64)) };
            var cases = new List<string>();
            foreach (var (device, sequence) in watermarks)
            {
                var index = cases.Count;
                cases.Add($"WHEN $d{index} THEN $s{index}");
                args.Add(($"$d{index}", device.ToString())); args.Add(($"$s{index}", sequence));
            }
            var condition = cases.Count == 0 ? "" : " WHERE sequence > CASE device " + string.Join(" ", cases) + " ELSE 0 END";
            return await ReadEventsInternalAsync(condition + " ORDER BY device,sequence LIMIT $limit", args.ToArray());
        }
        finally { _gate.Release(); }
    }

    public async Task<int> IngestAsync(IReadOnlyList<SyncEvent> events)
    {
        if (events.Count > 64) throw new InvalidDataException("Event batch is too large.");
        var inserted = 0;
        await _gate.WaitAsync();
        try
        {
            using var tx = _transaction = _db.BeginTransaction();
            foreach (var e in events)
            {
                ValidateEvent(e);
                await BindRoomInternalAsync(e.OriginRoom, e.OriginDevice);
                using var existing = Command("SELECT id FROM events WHERE id=$id OR (device=$device AND sequence=$sequence)", ("$id", e.Id.ToString()), ("$device", e.OriginDevice.ToString()), ("$sequence", e.Sequence));
                var existingId = (string?)await existing.ExecuteScalarAsync();
                if (existingId is not null)
                {
                    using var exact = Command("SELECT 1 FROM events WHERE id=$id AND device=$device AND room=$room AND sequence=$sequence AND logical=$logical AND kind=$kind AND group_id=$group AND body=$body AND created=$created",
                        ("$id", e.Id.ToString()), ("$device", e.OriginDevice.ToString()), ("$room", e.OriginRoom), ("$sequence", e.Sequence), ("$logical", e.LogicalTime),
                        ("$kind", e.Kind), ("$group", e.GroupId), ("$body", e.Body), ("$created", e.CreatedUtc.ToString("O")));
                    if (await exact.ExecuteScalarAsync() is null) throw new InvalidDataException("Conflicting event identity or sequence.");
                    continue;
                }
                inserted += await InsertInternalAsync(e);
                if (e.OriginDevice == DeviceId && e.Kind == EventKinds.WorkCreated)
                {
                    var display = WireJson.Read<WorkCreated>(e.Body).DisplayId;
                    if (long.TryParse(display[(display.IndexOf('-') + 1)..], out var number) && number > long.Parse(await MetaAsync("work-counter") ?? "0"))
                        await SetMetaAsync("work-counter", number.ToString());
                }
            }
            tx.Commit();
        }
        finally { _transaction = null; _gate.Release(); }
        if (inserted > 0) Changed?.Invoke();
        return inserted;
    }

    public async Task<List<Guid>> ConfirmStoredAsync(IReadOnlyList<Guid> ids)
    {
        if (ids.Count > 256) throw new InvalidDataException("Confirmation batch is too large.");
        await _gate.WaitAsync();
        try
        {
            var result = new List<Guid>();
            foreach (var id in ids)
            {
                using var command = Command("SELECT 1 FROM events WHERE id=$id", ("$id", id.ToString()));
                if (await command.ExecuteScalarAsync() is not null) result.Add(id);
            }
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<List<Guid>> UnconfirmedAsync()
    {
        await _gate.WaitAsync();
        try
        {
            using var command = Command("SELECT id FROM events WHERE device=$device AND NOT EXISTS(SELECT 1 FROM acks WHERE event_id=events.id) LIMIT 256", ("$device", DeviceId.ToString()));
            using var reader = await command.ExecuteReaderAsync();
            var result = new List<Guid>();
            while (await reader.ReadAsync()) result.Add(Guid.Parse(reader.GetString(0)));
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task AcknowledgeAsync(Guid peer, IEnumerable<Guid> ids)
    {
        if (peer == DeviceId) return;
        var changed = false;
        await _gate.WaitAsync();
        try
        {
            using var tx = _transaction = _db.BeginTransaction();
            foreach (var id in ids)
                changed |= await ExecuteAsync("INSERT OR IGNORE INTO acks SELECT id,$peer FROM events WHERE id=$id AND device=$device",
                    ("$peer", peer.ToString()), ("$id", id.ToString()), ("$device", DeviceId.ToString())) > 0;
            tx.Commit();
        }
        finally { _transaction = null; _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    private async Task MutateAsync(Func<Task> action)
    {
        await _gate.WaitAsync();
        try
        {
            using var tx = _transaction = _db.BeginTransaction();
            await action();
            tx.Commit();
        }
        finally { _transaction = null; _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task<SyncEvent> AppendInternalAsync(string kind, string group, string body)
    {
        if (!DailyGroup.TryDate(group, out _)) throw new ArgumentException("Invalid daily group.", nameof(group));
        using var sequenceCommand = Command("SELECT COALESCE(MAX(sequence),0)+1 FROM events WHERE device=$device", ("$device", DeviceId.ToString()));
        var sequence = (long)(await sequenceCommand.ExecuteScalarAsync())!;
        using var clockCommand = Command("SELECT COALESCE(MAX(logical),0)+1 FROM events");
        var logical = (long)(await clockCommand.ExecuteScalarAsync())!;
        var e = new SyncEvent(Guid.NewGuid(), DeviceId, Room, sequence, logical, kind, group, body, DateTimeOffset.UtcNow);
        await InsertInternalAsync(e);
        return e;
    }

    private async Task<int> InsertInternalAsync(SyncEvent e) => await ExecuteAsync("""
        INSERT OR IGNORE INTO events VALUES($id,$device,$room,$sequence,$logical,$kind,$group,$body,$created)
        """, ("$id", e.Id.ToString()), ("$device", e.OriginDevice.ToString()), ("$room", e.OriginRoom), ("$sequence", e.Sequence),
        ("$logical", e.LogicalTime), ("$kind", e.Kind), ("$group", e.GroupId), ("$body", e.Body), ("$created", e.CreatedUtc.ToString("O")));

    private async Task<List<SyncEvent>> ReadEventsInternalAsync(string suffix = "", params (string Name, object Value)[] args)
    {
        using var command = Command("SELECT id,device,room,sequence,logical,kind,group_id,body,created FROM events" + suffix, args);
        using var reader = await command.ExecuteReaderAsync();
        var events = new List<SyncEvent>();
        while (await reader.ReadAsync()) events.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetInt32(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), DateTimeOffset.Parse(reader.GetString(8))));
        return events;
    }

    private async Task<StoreSnapshot> SnapshotInternalAsync()
    {
        var replicated = new HashSet<Guid>();
        using (var command = Command("SELECT DISTINCT event_id FROM acks"))
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) replicated.Add(Guid.Parse(reader.GetString(0)));
        var read = new HashSet<Guid>();
        using (var command = Command("SELECT message_id FROM reads"))
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) read.Add(Guid.Parse(reader.GetString(0)));
        return Projection.Build(await ReadEventsInternalAsync(), replicated, read, DeviceId);
    }

    private static void ValidateText(string title, string notes)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200 || notes.Length > 8000)
            throw new ArgumentException("Enter a work name (up to 200 characters) and notes of up to 8,000 characters.");
    }

    private static void ValidateEvent(SyncEvent e)
    {
        if (e.Id == Guid.Empty || e.OriginDevice == Guid.Empty || e.OriginRoom is < 1 or > 3 || e.Sequence < 1 || e.LogicalTime < 1 ||
            !EventKinds.All.Contains(e.Kind) || !DailyGroup.TryDate(e.GroupId, out _) || e.Body.Length > 65536)
            throw new InvalidDataException("Invalid synchronization event.");
        switch (e.Kind)
        {
            case EventKinds.WorkCreated:
                var work = WireJson.Read<WorkCreated>(e.Body);
                ValidateText(work.Title, work.Notes);
                if (!work.DisplayId.StartsWith($"R{e.OriginRoom}-", StringComparison.Ordinal) || work.DisplayId.Length > 32) throw new InvalidDataException("Invalid display ID.");
                break;
            case EventKinds.WorkUpdated:
                var edit = WireJson.Read<WorkUpdated>(e.Body);
                ValidateText(edit.Title, edit.Notes);
                if (edit.WorkId == Guid.Empty || !Enum.IsDefined(edit.Status)) throw new InvalidDataException("Invalid work update.");
                break;
            case EventKinds.WorkLinked:
                if (WireJson.Read<WorkLinked>(e.Body).WorkId == Guid.Empty) throw new InvalidDataException("Invalid work link.");
                break;
            case EventKinds.ChatPosted:
                var message = WireJson.Read<ChatPosted>(e.Body);
                if (message.ToRoom is < 1 or > 3 || message.ToRoom == e.OriginRoom || string.IsNullOrWhiteSpace(message.Text) || message.Text.Length > 4000)
                    throw new InvalidDataException("Invalid chat message.");
                break;
            case EventKinds.ChatDelivered:
                if (WireJson.Read<ChatDelivered>(e.Body).MessageId == Guid.Empty) throw new InvalidDataException("Invalid delivery receipt.");
                break;
        }
    }

    private SqliteCommand Command(string sql, params (string Name, object Value)[] args)
    {
        var command = _db.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        return command;
    }
    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] args)
    {
        using var command = Command(sql, args);
        return await command.ExecuteNonQueryAsync();
    }
    private async Task<string?> MetaAsync(string key)
    {
        using var command = Command("SELECT value FROM meta WHERE key=$key", ("$key", key));
        return (string?)await command.ExecuteScalarAsync();
    }
    private Task<int> SetMetaAsync(string key, string value) => ExecuteAsync("INSERT INTO meta VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=$value", ("$key", key), ("$value", value));
    public async ValueTask DisposeAsync() { await _db.DisposeAsync(); _gate.Dispose(); }
}
