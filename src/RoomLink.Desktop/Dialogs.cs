using System.Windows.Media;
using RoomLink.Core;
using RoomLink.Network;

namespace RoomLink.Desktop;

internal static class DialogUi
{
    public static StackPanel Panel() => new() { Margin = new Thickness(22) };
    public static TextBlock Text(string text, bool heading = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, heading ? 0 : 10, 0, 8), FontSize = heading ? 21 : 13, FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal };
    public static Button Button(string text, RoutedEventHandler click, bool primary = false)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 92, Margin = new Thickness(3, 16, 0, 0) };
        if (primary) button.Style = (Style)System.Windows.Application.Current.FindResource("PrimaryButton");
        button.Click += click;
        return button;
    }
    public static void Configure(Window window, string title, double width = 480, double height = 460)
    {
        window.Title = title;
        window.Width = Math.Min(width, SystemParameters.WorkArea.Width);
        window.Height = Math.Min(height, SystemParameters.WorkArea.Height);
        window.Style = (Style)System.Windows.Application.Current.FindResource(typeof(Window));
        window.MinWidth = 400; window.MinHeight = 350;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.ShowInTaskbar = false;
    }
}

public sealed class SetupWindow : Window
{
    private readonly ComboBox _room = new() { ItemsSource = new[] { "Room 1", "Room 2", "Room 3" }, SelectedIndex = 0 };
    private readonly TextBox _port = new() { Text = "45871" };
    private readonly TextBox _name = new() { MaxLength = RoomNames.MaxLength };
    public int SelectedRoom => _room.SelectedIndex + 1;
    public int SelectedPort { get; private set; }
    public string SelectedRoomName { get; private set; } = "";
    public SetupWindow(int existingRoom = 0, int port = 45871, string? roomName = null)
    {
        DialogUi.Configure(this, existingRoom == 0 ? "Welcome to RoomLink" : "Name your room", 470, 520);
        _room.SelectedIndex = existingRoom == 0 ? 0 : existingRoom - 1;
        _room.IsEnabled = existingRoom == 0;
        _port.Text = port.ToString();
        _name.Text = RoomNames.Normalize(SelectedRoom, roomName);
        System.Windows.Automation.AutomationProperties.SetAutomationId(_name, "SetupRoomName");
        System.Windows.Automation.AutomationProperties.SetName(_name, "Room name");
        _room.SelectionChanged += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_name.Text) || Enumerable.Range(1, 3).Any(r => _name.Text == $"Room {r}"))
                _name.Text = RoomNames.Normalize(SelectedRoom, null);
        };
        var panel = DialogUi.Panel();
        panel.Children.Add(DialogUi.Text("Your printing team", true));
        panel.Children.Add(DialogUi.Text(existingRoom == 0
            ? "Choose a different room slot on each computer, then give this room a name your team recognizes."
            : "Give this room a name your team recognizes. Your existing work stays with this computer."));
        panel.Children.Add(_room);
        panel.Children.Add(DialogUi.Text("Room name · for example, Front desk or Canon printing"));
        panel.Children.Add(_name);
        panel.Children.Add(DialogUi.Text("Local network port · use the same value on all PCs"));
        panel.Children.Add(_port);
        panel.Children.Add(DialogUi.Text("No account or password. Your work stays on the office network."));
        panel.Children.Add(DialogUi.Button("Get started", (_, _) =>
        {
            if (!int.TryParse(_port.Text, out var port) || port is < 1024 or > 65535) { MessageBox.Show(this, "Enter a port from 1024 to 65535."); return; }
            try { SelectedRoomName = RoomNames.Normalize(SelectedRoom, _name.Text); }
            catch (ArgumentException ex) { MessageBox.Show(this, ex.Message); return; }
            SelectedPort = port; DialogResult = true;
        }, true));
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}

public sealed class WorkEditorWindow : Window
{
    private readonly TextBox _title = new() { MaxLength = 200 };
    private readonly TextBox _notes = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100, MaxLength = 8000, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ComboBox _status = new() { ItemsSource = Enum.GetValues<WorkStatus>().Select(s => new StatusChoice(s, Labels.Status(s))).ToArray(), DisplayMemberPath = "Name", SelectedValuePath = "Value" };
    public string WorkTitle => _title.Text;
    public string Notes => _notes.Text;
    public WorkStatus Status => _status.SelectedValue is WorkStatus status ? status : WorkStatus.New;
    public WorkEditorWindow(WorkItem? item, bool canEdit, Func<int, string>? roomName = null)
    {
        DialogUi.Configure(this, item is null ? "Create work" : item.DisplayId + " · Work details", 540, item is null ? 490 : 650);
        var panel = DialogUi.Panel();
        panel.Children.Add(DialogUi.Text(item is null ? "Create work" : item.DisplayId, true));
        if (item is not null) panel.Children.Add(DialogUi.Text($"Created by {roomName?.Invoke(item.OwnerRoom) ?? $"Room {item.OwnerRoom}"}" + (canEdit ? " · You can edit this item" : " · View only")));
        panel.Children.Add(DialogUi.Text("Work name")); panel.Children.Add(_title);
        panel.Children.Add(DialogUi.Text("Notes")); panel.Children.Add(_notes);
        panel.Children.Add(DialogUi.Text("Status")); panel.Children.Add(_status);
        _title.Text = item?.Title ?? ""; _notes.Text = item?.Notes ?? ""; _status.SelectedValue = item?.Status ?? WorkStatus.New;
        System.Windows.Automation.AutomationProperties.SetName(_title, "Work name");
        System.Windows.Automation.AutomationProperties.SetName(_notes, "Work notes");
        System.Windows.Automation.AutomationProperties.SetName(_status, "Work status");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_title, "WorkNameEditor");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_notes, "WorkNotesEditor");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_status, "WorkStatusEditor");
        _title.IsReadOnly = !canEdit; _notes.IsReadOnly = !canEdit; _status.IsEnabled = canEdit && item is not null;
        if (item is not null)
        {
            panel.Children.Add(DialogUi.Text("History"));
            var originalName = $"Room {item.OwnerRoom}";
            var displayName = roomName?.Invoke(item.OwnerRoom) ?? originalName;
            panel.Children.Add(new ListBox { MaxHeight = 130, ItemsSource = item.History.Reverse().Select(h =>
            {
                var description = h.Description == $"Created by {originalName}" ? $"Created by {displayName}"
                    : h.Description.StartsWith(originalName + ":", StringComparison.Ordinal) ? displayName + h.Description[originalName.Length..] : h.Description;
                return $"{h.Time.LocalDateTime:g}  {description}";
            }) });
        }
        var confirm = DialogUi.Button(canEdit ? "Save work" : "Close", (_, _) =>
        {
            if (canEdit && string.IsNullOrWhiteSpace(_title.Text)) { MessageBox.Show(this, "Enter a work name."); _title.Focus(); return; }
            DialogResult = canEdit;
        }, canEdit);
        System.Windows.Automation.AutomationProperties.SetAutomationId(confirm, "WorkEditorConfirm");
        panel.Children.Add(confirm);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += (_, _) => { if (canEdit) _title.Focus(); };
    }
    private sealed record StatusChoice(WorkStatus Value, string Name) { public override string ToString() => Name; }
}

public sealed class CarryWindow : Window
{
    private readonly List<(CheckBox Box, Guid Id)> _items = [];
    public Guid[] Selected => _items.Where(x => x.Box.IsChecked == true).Select(x => x.Id).ToArray();
    public CarryWindow(IEnumerable<WorkItem> work, bool otherRoomsOffline)
    {
        DialogUi.Configure(this, "Start today’s work", 520, 520);
        var panel = DialogUi.Panel();
        panel.Children.Add(DialogUi.Text("Bring unfinished work forward", true));
        panel.Children.Add(DialogUi.Text("Choose items for today. Their creating room, status, notes, ID and history stay with them."));
        if (otherRoomsOffline) panel.Children.Add(DialogUi.Text("Showing the latest saved copy. Offline rooms may have changes waiting to sync."));
        var list = new StackPanel();
        foreach (var item in work)
        {
            var box = new CheckBox { Content = $"{item.DisplayId} · {item.Title} · {Labels.Status(item.Status)}", Margin = new Thickness(4, 8, 4, 8) };
            list.Children.Add(box); _items.Add((box, item.Id));
        }
        if (_items.Count == 0) list.Children.Add(DialogUi.Text("No unfinished work in the saved history."));
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        panel.Children.Add(DialogUi.Button("Start today’s group", (_, _) => DialogResult = true, true));
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}

public sealed class GroupWindow : Window
{
    private readonly RoomNode _node;
    private readonly ListBox _list = new() { MinHeight = 120, DisplayMemberPath = "Name" };
    private readonly TextBox _ip = new() { ToolTip = "Example: 192.168.1.20 or 192.168.1.20:45871" };
    private readonly TextBlock _notice = DialogUi.Text("");
    public string? SelectedGroup { get; private set; }
    public bool StartToday { get; private set; }
    public GroupWindow(RoomNode node)
    {
        _node = node;
        DialogUi.Configure(this, "Join a work group", 510, 580);
        var panel = DialogUi.Panel();
        panel.Children.Add(DialogUi.Text("Join your team", true));
        panel.Children.Add(DialogUi.Text("Select a daily group. Previous days open for viewing."));
        panel.Children.Add(_list);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(DialogUi.Button("Refresh", async (_, _) => await RefreshAsync()));
        actions.Children.Add(DialogUi.Button("Join", (_, _) => { if (_list.SelectedItem is GroupChoice group) { SelectedGroup = group.Id; DialogResult = true; } }, true));
        panel.Children.Add(actions);
        panel.Children.Add(DialogUi.Text("Can’t see another room? Enter its local IPv4 address."));
        panel.Children.Add(_ip);
        panel.Children.Add(DialogUi.Button("Connect by IP", async (_, _) =>
        {
            try
            {
                var parts = _ip.Text.Trim().Split(':');
                _node.ConnectTo(parts[0], parts.Length == 2 ? int.Parse(parts[1]) : null);
                _notice.Text = "Connecting… If no group appears, check the address, port and Windows Firewall.";
                await Task.Delay(1500); await RefreshAsync();
            }
            catch (Exception ex) { _notice.Text = ex.Message; }
        }));
        panel.Children.Add(_notice);
        panel.Children.Add(DialogUi.Button("Start / resume today", (_, _) => { StartToday = true; DialogResult = true; }));
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) => await RefreshAsync();
    }
    private async Task RefreshAsync()
    {
        var snapshot = await _node.Store.SnapshotAsync();
        var groups = snapshot.Groups.Concat(_node.Peers.Where(p => p.Connected).SelectMany(p => p.Hello.Groups)).Distinct().OrderDescending()
            .Select(g => new GroupChoice(g, DailyGroup.Name(g) + (_node.Peers.Any(p => p.Connected && p.Hello.Groups.Contains(g)) ? " · On the network" : " · Saved locally"))).ToArray();
        _list.ItemsSource = groups;
        _list.SelectedItem = groups.FirstOrDefault(x => x.Id == DailyGroup.Today) ?? groups.FirstOrDefault();
        if (groups.Length == 0) _notice.Text = "No groups found yet. Start today’s group to work locally.";
    }
    private sealed record GroupChoice(string Id, string Name) { public override string ToString() => Name; }
}
