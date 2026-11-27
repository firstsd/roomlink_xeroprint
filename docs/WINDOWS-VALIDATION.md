# Windows validation

Release targets: Windows 10 22H2 x64 and Windows 11 25H2 x64. Record the actual edition,
build, display scale, runtime version and result for each machine. .NET support depends
on the Windows edition/build; see [Microsoft's OS matrix](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md).

Automated tests run the real SQLite store and TCP/SignalR nodes, including an external
host process terminated abruptly. These verify replication, gaps, duplicate events,
clock skew, ownership, durable local state, carryover, chat delivery and host transfer.
Loopback tests do not establish LAN broadcast or Windows shell compatibility.

## Required native Windows checks

- [ ] Extract the self-contained ZIP on each target OS without a developer SDK installed.
- [ ] First launch chooses Room 1/2/3; reopening remembers identity, position and pin state.
- [ ] First launch/upgrade accepts a room name; config and Settings can rename it without changing ownership.
- [ ] Names update in other rooms and remain visible while offline, including after restart.
- [ ] Printer icon appears in Explorer, the title bar, taskbar and tray at normal/high DPI.
- [ ] First PC auto-joins today. Other PCs discover it and join using Refresh/Join.
- [ ] Verify UDP discovery over the actual wired/Wi-Fi subnet and manual IP fallback.
- [ ] Mix Windows 10 and 11 PCs; verify status updates usually appear within two seconds.
- [ ] Create/edit work; other rooms can view but cannot edit. Search and status filters work.
- [ ] Restart all PCs: work, notes, history and pending messages remain.
- [ ] Abruptly stop the host. Remaining rooms continue, and host changes within ten seconds.
- [ ] Isolate one PC, make its own edits, reconnect: changes converge without duplicates.
- [ ] Chat shows Waiting, Sent, Delivered; unread state persists until conversation is viewed.
- [ ] Buzz plays once without stealing keyboard focus; repeat within ten seconds is blocked.
- [ ] Mute and shake settings work. Tray notification opens the correct conversation/group.
- [ ] Close/minimize keeps sync running. Tray Open restores it; Exit ends its process.
- [ ] Windows sign-in startup setting works for the current user.
- [ ] Sleep/wake and network adapter changes recover automatically.
- [ ] Day rollover offers today's group without silently changing the current view.
- [ ] Selected carryover items retain ID, owner and history; concurrent selection adds no duplicates.
- [ ] Keyboard-only navigation works, including Enter on a work row and Shift+Enter in chat.
- [ ] Check compact/expanded layouts at 100%, 125%, 150%, 200% scaling and across monitors.
- [ ] Remove a monitor, reopen: the caption remains reachable.
- [ ] Measure Release idle CPU, private memory and startup with a representative saved history.

## Recorded execution

See `artifacts/VALIDATION-RESULTS.md` in the source workspace, or `VALIDATION-RESULTS.md`
beside the executable when included, for results from this build.
Checks above remain unverified unless explicitly recorded there. Automated CI on a
Windows Server runner supplements, and does not replace, Windows 10/11 desktop testing.
