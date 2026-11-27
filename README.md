# RoomLink

A Windows desktop widget for three rooms: shared daily work, room-to-room chat and buzz.
Built with C#/.NET 10, WPF, SignalR and SQLite. Runs on the office LAN and saves offline.

## Run on Windows

Open the latest successful run for `main` and download **RoomLink-win-x64** from its
**Artifacts** section. Sign in to GitHub to download it. [Build and test runs](https://github.com/firstsd/roomlink_xeroprint/actions/workflows/build.yml)

Extract the download, then extract the `RoomLink-win-x64.zip` inside. Launch
`RoomLink.exe` from the extracted folder. The runtime is bundled.
[Монгол хэлээр татах, турших заавар](docs/README-WINDOWS-MN.txt)

Choose a different room on each computer. The first PC starts today's group and the
others refresh and join. The setup guide also covers firewall settings, backups, and
room replacement. [Windows setup](docs/README-WINDOWS.txt)

Give each room a name during setup (for example, Front desk, Canon printing, Finishing).
Change it later in Settings or the `RoomName` field in `%LOCALAPPDATA%\RoomLink\settings.json`.
Names are announced to other rooms and cached for offline display; numeric room slots
and work ownership stay stable. The app uses a printer icon in Windows and the tray.

## Build and verify

Install the .NET 10 SDK, then:

```sh
dotnet build RoomLink.sln -c Release
dotnet test tests/RoomLink.Tests/RoomLink.Tests.csproj -c Release
```

Publish a self-contained Windows x64 ZIP:

```powershell
./scripts/Publish.ps1
```

On Linux/macOS, use `bash scripts/publish.sh` (requires Python 3 for ZIP packaging).
Cross-compilation builds WPF but cannot run its UI. See [Windows validation](docs/WINDOWS-VALIDATION.md).

Printer artwork lives in `src/RoomLink.Desktop/Assets/PrinterIcon.xaml`. The committed
multi-resolution ICO is generated from that vector with `scripts/Generate-Icon.ps1`
on Windows; ordinary builds do not require an icon-generation step.

## Architecture

- `RoomLink.Core`: durable SQLite event journal, owner-only work, daily group links,
  chat/delivery/read state, contiguous synchronization cursors and deterministic projections.
- `RoomLink.Network`: UDP endpoint discovery, SignalR peer connections, missing-event
  replay, durable acknowledgments, presence, lobby host transfer and ephemeral buzz.
- `RoomLink.Desktop`: WPF widget/expanded view, dialogs, chat, notifications, tray and settings.
- `RoomLink.Tests`: storage and real TCP tests, plus a child process killed during operation.

Every designated PC is the sole writer for its room's work. Updates are ordered by the
writer's sequence, not wall-clock timestamps. All PCs replicate immutable events, so
disconnected rooms can work independently and later converge. Work-linked and chat
events are additive. The lobby host has no exclusive control over work writes; competing
host announcements resolve deterministically. Consequently network partitions can each
remain usable without requiring a distributed consensus service.

One daily group ID is derived from the fixed team namespace and office date. Carryover
links existing work to another group instead of cloning it. Local read state stays on
the reader's PC. A message is Delivered only after the destination room stores it and
creates a durable receipt. Synced indicates an acknowledgment from another PC.

The peer protocol has a versioned Hello, ReadEvents, ConfirmStored, Acknowledge and Buzz
methods. Events have UUIDs, origin device/room, origin sequence, logical ordering, group,
type and typed payload. Out-of-order gaps are replayed; an identical event is idempotent;
a reused ID/sequence with different content is rejected. New peers are bound to one of
the three persistent room identities. Restoring the original data folder preserves it.

## Limits

One team, three designated PCs, one PC per room, one IPv4 subnet and consistent office
dates/time zones. The app trusts those computers and has no authentication or transport
encryption. All records are replicated locally, including chat; UI filtering is not
cryptographic privacy. A change saved only locally has no second copy until sync occurs.
Historical groups show carried work's latest status and full recorded edit history.

Data schemas are created additively in this initial v1. Future incompatible schema or
wire changes require an explicit migration/protocol version change and compatibility tests.
Do not delete a room's database to resolve an identity conflict: restore its backup or
correct the selected room before that profile joins an existing team.
# roomlink_xeroprint
