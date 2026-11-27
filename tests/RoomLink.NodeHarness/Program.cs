using RoomLink.Core;
using RoomLink.Network;

await using var store = new RoomStore(args[0], 3);
await store.InitializeAsync();
var day = DailyGroup.Id(new DateOnly(2026, 11, 11));
await using var node = new RoomNode(store, new(int.Parse(args[1]), Discovery: false, LoopbackOnly: true));
await node.StartAsync();
await node.JoinAsync(day);
await store.CreateWorkAsync(day, "Durable process work", "Saved before process kill");
Console.WriteLine("READY");
await Task.Delay(Timeout.Infinite);
