ROOMLINK 1.1 — YOUR PRINTING TEAM

QUICK START
1. Extract the entire ZIP into a permanent folder on each Windows PC.
   Keep RoomLink.exe together with every DLL and runtime file beside it.
2. Run RoomLink.exe. The .NET runtime is bundled; no separate installation is needed.
3. Choose a different room slot on each computer: Room 1, Room 2, Room 3.
   Give it a name such as Front desk, Canon printing or Finishing.
   Leave port 45871 unchanged on all three PCs.
4. The first computer creates/resumes today's work group and joins automatically.
   If previous unfinished work exists, choose which items to bring forward.
5. On the other PCs, select today's group and click Join.

ROOM NAMES AND CONFIGURATION
Names appear in the room list, chat, work details/history and buzz notifications.
Change your room's name through Options (...) > Settings > Room name > Save settings.
The new name appears on connected computers automatically. Offline rooms show the
last saved name until they reconnect. Names can contain up to 40 characters.

You can also Exit RoomLink and edit %LOCALAPPDATA%\RoomLink\settings.json, then reopen:
  "Room": 1,
  "RoomName": "Canon printing",
  "Port": 45871
See settings.example.json for a minimal complete example. RoomName is the friendly
display name; keep the numeric Room slot unchanged after setup. Renaming preserves
work ownership, IDs, chat history and the computer's identity. On upgrading from v1.0,
the app asks for a room name once; existing records stay in place.

The printer icon is used by the executable, title bar, taskbar, tray and app header.

WINDOWS FIREWALL AND NETWORK
Allow RoomLink on your trusted office Private or Domain network when Windows asks.
If your network is managed, ask IT to allow inbound TCP and UDP 45871 for RoomLink.exe,
with RemoteAddress LocalSubnet and Profile Private,Domain. The port is configurable
in Settings; restart the app after changing it. Use the same port on all PCs for discovery.
No router port forwarding, internet access, or cloud service is required.

Optional administrator PowerShell commands (replace the EXE path first):
  New-NetFirewallRule -DisplayName 'RoomLink TCP' -Direction Inbound -Action Allow -Program 'C:\Apps\RoomLink\RoomLink.exe' -Protocol TCP -LocalPort 45871 -RemoteAddress LocalSubnet -Profile Private,Domain
  New-NetFirewallRule -DisplayName 'RoomLink UDP' -Direction Inbound -Action Allow -Program 'C:\Apps\RoomLink\RoomLink.exe' -Protocol UDP -LocalPort 45871 -RemoteAddress LocalSubnet -Profile Private,Domain

If discovery is blocked, open the group selector, enter another room's IPv4 address,
and click Connect by IP, then Refresh. Settings shows this PC's local addresses.
For a different port, enter address:port, for example 192.168.1.20:45872.
All PCs must be on the same IPv4 LAN/subnet, without Wi-Fi client isolation.
The app accepts connections from local subnets and loopback addresses only.

WORK AND CHAT
- Click Create work. A name is required; notes are optional.
- Select a work row for notes and history. Only its creating room can edit it.
- Use New, In progress, Pending, Delayed, Completed. The owner can change status freely.
- Chat opens the selected room's conversation in the current daily group.
- Enter sends a message. Shift+Enter adds a new line.
- Waiting = stored on this PC. Sent = copied to another PC. Delivered = the receiving
  room saved it. Delivered does not mean someone has read it.
- Buzz needs the other room to be online in the same group. It plays once and has a
  ten-second cooldown. Sound and window shake can be adjusted in Settings.
- Expand changes the widget into a large table; Pin keeps it above other windows.
- Closing or minimizing keeps RoomLink running in the tray. Use the tray or Options >
  Exit RoomLink to stop it. The tray icon's double-click reopens the window.

OFFLINE WORK AND HOST TRANSFER
Each PC keeps a local database and communicates directly with both other rooms.
The original host coordinates the lobby. If it disappears, the lowest-numbered
reachable room takes over in approximately six seconds.
An isolated PC can create/update its own work and queue messages. Pending changes
survive restart. They synchronize when another room reconnects.
Saved locally means a change currently has only this PC's confirmed copy.
Synced means at least one other PC confirmed durable storage; this is not an offsite backup.

DAILY GROUPS
There is one group per office date. Keep all three computers' clocks/time zones aligned.
Unfinished items selected at day start keep their ID, owner, notes, history and status.
Older groups can be viewed, and carried work shows its latest state in every linked group.
At midnight the current view stays open, with an Open today banner. Previous dates
are view-only. Options > Bring unfinished work into today can add items missed earlier.
Chat history belongs to each daily group; it is not carried forward.

DATA, BACKUP AND REPLACEMENT COMPUTERS
Data is stored in %LOCALAPPDATA%\RoomLink:
  settings.json   Room slot/name, port and window preferences
  roomlink.db     SQLite records, events, chat, receipts and read state
  roomlink.log    Rotating local diagnostic log
The same Windows user/profile should run RoomLink on a room's designated computer.
For a backup, Exit RoomLink, then copy the entire RoomLink data folder.
To replace a room PC, stop the old instance, restore its complete data folder to the
replacement PC, then start RoomLink. The device identity in that database is preserved.
If restoring an older backup, reconnect and let synchronization finish before making
new work or sending messages; unseen writes from the original device must arrive first.
Do not run the original and restored copy at the same time.
Another fresh installation cannot claim an already registered room identity.
Use a different room during initial setup, or restore the original room's data.
For an update, Exit the old app from the tray before replacing its program files.
The separate data folder and existing work are preserved.

TRUST MODEL
This first version is for three trusted office computers. It has no passwords or
cryptographic identity verification. Room ownership is enforced by the application.
Records, including room-to-room chat, are replicated to all three databases; the chat
interface displays only conversations involving the current room. Do not expose the
port to the internet or treat room chats as confidential from the other PCs' owners.

TROUBLESHOOTING
If startup fails, check the log, writable data folder and port availability.
The roomlink.log file is accessible through Options > Open data and logs folder.
After sleep, keep the app open: connections retry automatically.
If Windows blocks the downloaded ZIP, check its source, then use ZIP Properties >
Unblock before extracting. This development build is not code-signed.
See WINDOWS-VALIDATION.md for the supported test targets and checks still requiring
your Windows 10/11 computers. Compatibility is not claimed for every Windows build.

DEVELOPER / ISOLATED TEST PROFILES
  RoomLink.exe --data-dir C:\Temp\RoomLinkRoom1 --loopback-only --peer 127.0.0.1:45872
--data-dir uses a separate local profile. --loopback-only disables LAN discovery and
binds only to localhost; --peer can be repeated. Normal users do not need these options.
