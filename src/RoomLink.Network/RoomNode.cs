using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RoomLink.Core;

namespace RoomLink.Network;

public sealed class RoomNode : IAsyncDisposable
{
    private sealed class PeerState(PeerHello hello, string address)
    {
        public PeerHello Hello = hello;
        public string Address = address;
        public long LastSeen;
        public bool Connected;
    }

    private readonly NodeOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Guid, PeerState> _peers = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _connectors = new();
    private readonly ConcurrentDictionary<Guid, HubConnection> _connections = new();
    private readonly ConcurrentDictionary<int, string> _roomNames = new();
    private readonly ConcurrentDictionary<int, long> _buzzSent = new();
    private readonly Dictionary<Guid, long> _buzzReceived = new();
    private readonly object _buzzGate = new();
    private readonly object _hostGate = new();
    private WebApplication? _server;
    private UdpClient? _udp;
    private Task? _broadcastTask;
    private Task? _receiveTask;
    private string[] _groups = [];
    private string? _activeGroup;
    private int _hostRoom;
    private string? _lastError;
    public RoomStore Store { get; }
    public string? ActiveGroup => _activeGroup;
    public int HostRoom { get { lock (_hostGate) return _hostRoom; } }
    public string? LastError => _lastError;
    public event Action? Changed;
    public event Action<BuzzPacket>? BuzzReceived;
    public event Action<string>? Diagnostic;

    public RoomNode(RoomStore store, NodeOptions? options = null)
    {
        Store = store;
        _options = options ?? new();
        if (_options.Port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(options));
        Store.Changed += OnStoreChanged;
    }

    public async Task StartAsync()
    {
        foreach (var (room, name) in await Store.ReadRoomNamesAsync()) _roomNames[room] = name;
        if (_options.RoomName is not null) await RenameAsync(_options.RoomName);
        _groups = (await Store.SnapshotAsync()).Groups.ToArray();
        await Store.EnsureDeliveryReceiptsAsync();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(_options.LoopbackOnly ? IPAddress.Loopback : IPAddress.Any, _options.Port));
        builder.Services.AddSingleton(this);
        builder.Services.AddSignalR(o => { o.MaximumReceiveMessageSize = 8 * 1024 * 1024; o.EnableDetailedErrors = false; });
        _server = builder.Build();
        _server.Use(async (context, next) =>
        {
            if (!LanAddresses.IsLocal(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
            await next(context);
        });
        _server.MapHub<SyncHub>("/sync");
        await _server.StartAsync(_stop.Token);
        if (_options.Discovery)
        {
            _udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            _udp.Client.ExclusiveAddressUse = false;
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _options.Port));
            _receiveTask = ReceiveDiscoveryAsync();
        }
        _broadcastTask = PulseAsync();
    }

    public async Task JoinAsync(string group)
    {
        await Store.OpenGroupAsync(group);
        lock (_hostGate) { _activeGroup = group; _hostRoom = 0; }
        RecalculateHost();
        Changed?.Invoke();
    }

    public Task<PeerHello> HelloAsync() => Task.FromResult(new PeerHello(1, Store.DeviceId, Store.Room, _options.Port,
        _activeGroup, HostRoom, _groups, Peers.Where(p => p.Connected).Select(p => new PeerEndpoint(p.Hello.DeviceId, p.Address, p.Hello.Port)).ToArray(), NameFor(Store.Room)));

    public string NameFor(int room) => _roomNames.TryGetValue(room, out var name) ? name : RoomNames.Normalize(room, null);

    public async Task RenameAsync(string name)
    {
        var normalized = RoomNames.Normalize(Store.Room, name);
        await Store.SaveRoomNameAsync(Store.Room, normalized);
        _roomNames[Store.Room] = normalized;
        Changed?.Invoke();
    }

    public IReadOnlyList<PeerView> Peers => _peers.Values.Select(p => new PeerView(p.Hello, p.Address,
        p.Connected && !Expired(p.LastSeen))).ToArray();

    public async Task AcceptHelloAsync(PeerHello hello, string address)
    {
        if (hello.Protocol != 1 || hello.DeviceId == Store.DeviceId || hello.Room is < 1 or > 3 || hello.Port is < 1024 or > 65535 ||
            hello.Groups.Length > 5000 || (hello.KnownPeers?.Length ?? 0) > 2 || hello.Groups.Any(g => !DailyGroup.TryDate(g, out _)) ||
            hello.ActiveGroup is not null && !DailyGroup.TryDate(hello.ActiveGroup, out _)) throw new InvalidDataException("Incompatible room announcement.");
        var advertisedName = hello.RoomName is null ? null : RoomNames.Normalize(hello.Room, hello.RoomName);
        await Store.BindPeerAsync(hello.Room, hello.DeviceId);
        var nameChanged = false;
        // Only the room's own TCP announcement updates its label. Older clients omit it.
        if (advertisedName is not null)
        {
            var name = advertisedName;
            if (NameFor(hello.Room) != name)
            {
                await Store.SaveRoomNameAsync(hello.Room, name);
                _roomNames[hello.Room] = name;
                nameChanged = true;
            }
        }
        var peer = _peers.GetOrAdd(hello.DeviceId, _ => new PeerState(hello, address));
        var changed = nameChanged || !peer.Connected || peer.Hello.ActiveGroup != hello.ActiveGroup || peer.Hello.HostRoom != hello.HostRoom ||
            !peer.Hello.Groups.SequenceEqual(hello.Groups);
        peer.Hello = hello;
        peer.Address = address;
        peer.LastSeen = Stopwatch.GetTimestamp();
        peer.Connected = true;
        RecalculateHost();
        if (changed) Changed?.Invoke();
        // A manual connection is sufficient: learn and connect to the reverse endpoint too.
        if (IPAddress.TryParse(address, out var ip) && LanAddresses.IsLocal(ip)) ConnectTo(ip.ToString(), hello.Port);
        // A single manually entered address must discover the other room too, without relying on UDP.
        foreach (var endpoint in hello.KnownPeers ?? [])
            if (endpoint.DeviceId != Store.DeviceId && endpoint.Port is >= 1024 and <= 65535 &&
                IPAddress.TryParse(endpoint.Address, out var knownIp) && knownIp.AddressFamily == AddressFamily.InterNetwork && LanAddresses.IsLocal(knownIp))
                ConnectTo(knownIp.ToString(), endpoint.Port);
    }

    public void ConnectTo(string address, int? port = null)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || !LanAddresses.IsLocal(ip))
            throw new ArgumentException("Enter an IPv4 address on this local network.", nameof(address));
        var targetPort = port ?? _options.Port;
        if (targetPort is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var endpoint = $"http://{ip}:{targetPort}/sync";
        if (_stop.IsCancellationRequested) return;
        // ConcurrentDictionary may invoke its factory more than once. Lazy prevents orphaned duplicate connections.
        _ = _connectors.GetOrAdd(endpoint, _ => new Lazy<Task>(() => Task.Run(() => ConnectLoopAsync(endpoint, ip.ToString()), _stop.Token))).Value;
    }

    private async Task ConnectLoopAsync(string endpoint, string address)
    {
        Guid peerId = Guid.Empty;
        while (!_stop.IsCancellationRequested)
        {
            await using var connection = new HubConnectionBuilder().WithUrl(endpoint).Build();
            try
            {
                await connection.StartAsync(_stop.Token);
                while (!_stop.IsCancellationRequested && connection.State == HubConnectionState.Connected)
                {
                    var hello = await connection.InvokeAsync<PeerHello>("Hello", await HelloAsync(), _stop.Token);
                    if (hello.DeviceId == Store.DeviceId) return;
                    await AcceptHelloAsync(hello, address);
                    peerId = hello.DeviceId;
                    _connections[peerId] = connection;
                    for (var batch = 0; batch < 8; batch++)
                    {
                        var events = await connection.InvokeAsync<List<SyncEvent>>("ReadEvents", await Store.WatermarksAsync(), _stop.Token);
                        if (events.Count == 0) break;
                        var inserted = await Store.IngestAsync(events);
                        await connection.InvokeAsync("Acknowledge", events.Select(e => e.Id).ToList(), _stop.Token);
                        await Store.EnsureDeliveryReceiptsAsync();
                        if (events.Count < 64 || inserted == 0) break;
                    }
                    var pending = await Store.UnconfirmedAsync();
                    if (pending.Count > 0)
                    {
                        var stored = await connection.InvokeAsync<List<Guid>>("ConfirmStored", pending, _stop.Token);
                        await Store.AcknowledgeAsync(peerId, stored);
                    }
                    await Task.Delay(_options.Heartbeat ?? TimeSpan.FromMilliseconds(600), _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { Report($"Connection to {endpoint}: {ex.Message}"); }
            finally
            {
                if (peerId != Guid.Empty && _connections.TryGetValue(peerId, out var current) && ReferenceEquals(current, connection))
                    _connections.TryRemove(peerId, out _);
            }
            try { await Task.Delay(1000, _stop.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveDiscoveryAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var packet = await _udp!.ReceiveAsync(_stop.Token);
                if (packet.Buffer.Length > 60000 || !LanAddresses.IsLocal(packet.RemoteEndPoint.Address)) continue;
                var hello = WireJson.Read<PeerHello>(Encoding.UTF8.GetString(packet.Buffer));
                if (hello.DeviceId == Store.DeviceId || hello.Protocol != 1 || hello.Port is < 1024 or > 65535) continue;
                // UDP only locates endpoints. TCP Hello establishes identity and liveness.
                ConnectTo(packet.RemoteEndPoint.Address.ToString(), hello.Port);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { Report($"Discovery: {ex.Message}"); }
        }
    }

    private async Task PulseAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var expired = false;
                foreach (var peer in _peers.Values)
                    if (peer.Connected && Expired(peer.LastSeen)) { peer.Connected = false; expired = true; }
                RecalculateHost();
                if (expired) Changed?.Invoke();
                if (_udp is not null)
                {
                    var payload = Encoding.UTF8.GetBytes(WireJson.Write(await HelloAsync()));
                    if (payload.Length <= 60000)
                        foreach (var broadcast in LanAddresses.Broadcasts())
                        {
                            try { await _udp.SendAsync(payload, new IPEndPoint(broadcast, _options.Port), _stop.Token); }
                            catch (SocketException ex) { Diagnostic?.Invoke($"Discovery broadcast: {ex.SocketErrorCode}"); }
                        }
                }
                await Task.Delay(_options.Heartbeat ?? TimeSpan.FromSeconds(1), _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { Report(ex.Message); try { await Task.Delay(1000, _stop.Token); } catch (OperationCanceledException) { break; } }
        }
    }

    private bool Expired(long lastSeen) => Stopwatch.GetElapsedTime(lastSeen) >= (_options.PeerTimeout ?? TimeSpan.FromSeconds(6));

    private void RecalculateHost()
    {
        var changed = false;
        lock (_hostGate)
        {
            if (_activeGroup is null) return;
            var peers = Peers.Where(p => p.Connected && p.Hello.ActiveGroup == _activeGroup).Select(p => p.Hello).ToArray();
            var participants = peers.Select(p => p.Room).Append(Store.Room).ToHashSet();
            var claims = peers.Select(p => p.HostRoom).Append(_hostRoom).Where(participants.Contains).ToArray();
            var selected = claims.Length > 0 ? claims.Min() : participants.Min();
            if (_hostRoom != selected) { _hostRoom = selected; changed = true; }
        }
        if (changed) Changed?.Invoke();
    }

    public bool CanBuzz(int room) => _activeGroup is not null && Peers.Any(p => p.Hello.Room == room && p.Connected && p.Hello.ActiveGroup == _activeGroup) &&
        (!_buzzSent.TryGetValue(room, out var last) || Stopwatch.GetElapsedTime(last) >= TimeSpan.FromSeconds(10));

    public async Task SendBuzzAsync(int room)
    {
        if (!CanBuzz(room)) throw new InvalidOperationException("This room must be connected to the same group. Wait ten seconds between buzzes.");
        var peer = Peers.First(p => p.Hello.Room == room && p.Connected);
        if (!_connections.TryGetValue(peer.Hello.DeviceId, out var connection) || connection.State != HubConnectionState.Connected)
            throw new InvalidOperationException("The room is reconnecting. Try again shortly.");
        _buzzSent[room] = Stopwatch.GetTimestamp();
        await connection.InvokeAsync("Buzz", new BuzzPacket(Guid.NewGuid(), Store.Room, room, _activeGroup!), _stop.Token);
        Changed?.Invoke();
    }

    public void ReceiveBuzz(PeerHello peer, BuzzPacket packet)
    {
        if (packet.Id == Guid.Empty || packet.FromRoom != peer.Room || packet.ToRoom != Store.Room || packet.GroupId != _activeGroup) return;
        lock (_buzzGate)
        {
            foreach (var old in _buzzReceived.Where(x => Stopwatch.GetElapsedTime(x.Value) > TimeSpan.FromMinutes(1)).Select(x => x.Key).ToArray()) _buzzReceived.Remove(old);
            if (!_buzzReceived.TryAdd(packet.Id, Stopwatch.GetTimestamp())) return;
        }
        BuzzReceived?.Invoke(packet);
    }

    private async void OnStoreChanged()
    {
        try { _groups = (await Store.SnapshotAsync()).Groups.ToArray(); Changed?.Invoke(); }
        catch (Exception ex) when (_stop.IsCancellationRequested || ex is ObjectDisposedException) { }
    }

    private void Report(string message)
    {
        // Keep routine retry failures in the diagnostic log; identity/protocol errors also reach the UI.
        Diagnostic?.Invoke(message);
        if (message.Contains("already assigned", StringComparison.OrdinalIgnoreCase) || message.Contains("Incompatible", StringComparison.OrdinalIgnoreCase))
        { _lastError = message; Changed?.Invoke(); }
    }

    internal void IdentityConflict(string message) { _lastError = message; Changed?.Invoke(); }

    public async ValueTask DisposeAsync()
    {
        Store.Changed -= OnStoreChanged;
        await _stop.CancelAsync();
        _udp?.Dispose();
        var tasks = _connectors.Values.Select(t => t.Value).Concat(new[] { _broadcastTask, _receiveTask }.OfType<Task>()).ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        if (_server is not null) { await _server.StopAsync(); await _server.DisposeAsync(); }
        _stop.Dispose();
    }
}
