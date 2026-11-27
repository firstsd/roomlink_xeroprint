using System.ComponentModel;
using System.Diagnostics;
using System.Media;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RoomLink.Core;
using RoomLink.Network;
using Forms = System.Windows.Forms;

namespace RoomLink.Desktop;

public partial class MainWindow : Window
{
    private readonly RoomStore _store;
    private readonly RoomNode _node;
    private readonly AppSettings _settings;
    private readonly Forms.NotifyIcon _tray;
    private readonly System.Drawing.Icon _trayIcon;
    private readonly DispatcherTimer _timer;
    private readonly RoomRow[] _roomRows = Enumerable.Range(1, 3).Select(r => new RoomRow(r)).ToArray();
    private readonly RoomChoice[] _chatRooms;
    private StoreSnapshot? _snapshot;
    private bool _ready;
    private bool _refreshing;
    private bool _refreshAgain;
    private bool _exiting;
    private bool _closeNoticeShown;
    private int? _notificationRoom;
    private string? _notificationGroup;
    private readonly HashSet<Guid> _notifiedMessages = [];
    private string? _workSignature;
    private string? _chatSignature;

    public MainWindow(RoomStore store, RoomNode node, AppSettings settings)
    {
        _store = store; _node = node; _settings = settings;
        InitializeComponent();
        Rooms.DataContext = _roomRows;
        Width = Math.Max(MinWidth, Math.Min(settings.Width, SystemParameters.WorkArea.Width));
        Height = Math.Max(MinHeight, Math.Min(settings.Height, SystemParameters.WorkArea.Height));
        if (settings.Left is double left && settings.Top is double top)
        {
            // Keep the caption reachable after a monitor is removed or display scaling changes.
            Left = Math.Clamp(left, SystemParameters.VirtualScreenLeft, Math.Max(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width));
            Top = Math.Clamp(top, SystemParameters.VirtualScreenTop, Math.Max(SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height));
        }
        Topmost = settings.Pinned;
        PinButton.Content = Topmost ? "Unpin" : "Pin";
        ExpandButton.Content = settings.Expanded ? "Compact" : "Expand";
        StatusFilter.ItemsSource = new[] { new FilterChoice(null, "All statuses") }.Concat(Enum.GetValues<WorkStatus>().Select(s => new FilterChoice(s, Labels.Status(s))));
        StatusFilter.SelectedIndex = 0;
        _chatRooms = Enumerable.Range(1, 3).Where(r => r != store.Room).Select(r => new RoomChoice(r, _node.NameFor(r))).ToArray();
        ChatRoom.ItemsSource = _chatRooms;
        ChatRoom.SelectedIndex = 0;
        _trayIcon = Branding.CreateTrayIcon();
        _tray = new Forms.NotifyIcon { Icon = _trayIcon, Text = TrayText($"RoomLink · {_node.NameFor(store.Room)}"), Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open RoomLink", null, (_, _) => Dispatcher.Invoke(Restore));
        menu.Items.Add("Mute buzz", null, (_, _) => Dispatcher.Invoke(() => { _settings.Muted = !_settings.Muted; _settings.Save(); }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(async () => await ExitAsync()));
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => Dispatcher.Invoke(Restore);
        _tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(async () =>
        {
            Restore();
            if (_notificationGroup is string group && group != _node.ActiveGroup) await _node.JoinAsync(group);
            if (_notificationRoom is int room) OpenChat(room);
        });
        _node.Changed += RequestRefresh;
        _node.BuzzReceived += OnBuzz;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { UpdateRooms(); DayBanner.Visibility = _node.ActiveGroup != DailyGroup.Today ? Visibility.Visible : Visibility.Collapsed; };
        Loaded += OnLoaded;
        Activated += (_, _) => RequestRefresh();
        Closing += OnClosing;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Delay(2000);
            var remoteToday = _node.Peers.Any(p => p.Connected && p.Hello.Groups.Contains(DailyGroup.Today));
            _ready = true;
            if (remoteToday) await ChooseGroupAsync();
            if (_node.ActiveGroup is null) await StartTodayAsync();
            _timer.Start();
            RequestRefresh();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void RequestRefresh()
    {
        if (_exiting || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(async () =>
        {
            if (_exiting) return;
            _refreshAgain = true;
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                while (_refreshAgain && !_exiting)
                {
                    _refreshAgain = false;
                    await RefreshAsync();
                }
            }
            catch (Exception ex) { App.Log(ex.ToString()); SyncStatus.Text = ex.Message; }
            finally { _refreshing = false; }
        });
    }

    private async Task RefreshAsync()
    {
        _snapshot = await _store.SnapshotAsync();
        GroupLabel.Text = _node.ActiveGroup is string group ? DailyGroup.Name(group) + $" · {_node.NameFor(_store.Room)}" : "Choose a work group";
        GroupButton.ToolTip = GroupLabel.Text;
        var current = _node.ActiveGroup == DailyGroup.Today;
        CreateButton.IsEnabled = current;
        SendButton.IsEnabled = current;
        MessageInput.IsEnabled = current;
        DayBanner.Visibility = current ? Visibility.Collapsed : Visibility.Visible;
        FilterWork();
        UpdateRooms();
        UpdateChat();
        SyncStatus.Text = _node.LastError ?? (_snapshot.PendingChanges > 0
            ? $"Saved locally · {_snapshot.PendingChanges} changes waiting to sync"
            : "Synced · Copied to another room");
        if (!_node.Peers.Any(p => p.Connected)) SyncStatus.Text += " · Working offline";
        var unread = _snapshot.Messages.Where(m => m.ToRoom == _store.Room && !m.IsRead).ToArray();
        ChatTab.Header = unread.Length > 0 ? $"Chat · {unread.Length}" : "Chat";
        Title = unread.Length > 0 ? $"RoomLink ({unread.Length}) · {_node.NameFor(_store.Room)}" : $"RoomLink · {_node.NameFor(_store.Room)}";
        _tray.Text = TrayText($"RoomLink · {_node.NameFor(_store.Room)} · {unread.Length} unread");
        foreach (var message in unread.Where(m => _notifiedMessages.Add(m.Id)))
        {
            if (!(IsActive && Tabs.SelectedIndex == 1 && SelectedChatRoom == message.FromRoom && _node.ActiveGroup == message.GroupId))
                Notify($"{_node.NameFor(message.FromRoom)} sent a message", message.Text, message.FromRoom, message.GroupId);
        }
        if (IsActive && Tabs.SelectedIndex == 1 && SelectedChatRoom is int room)
        {
            var visible = unread.Where(m => m.FromRoom == room && m.GroupId == _node.ActiveGroup).Select(m => m.Id).ToArray();
            if (visible.Length > 0) await _store.MarkReadAsync(visible);
        }
    }

    private void FilterWork()
    {
        if (_snapshot is null || !IsInitialized) return;
        var filter = (StatusFilter.SelectedItem as FilterChoice)?.Status;
        var query = SearchBox.Text?.Trim() ?? "";
        var items = _snapshot.Work.Where(w => _node.ActiveGroup is string g && w.Groups.Contains(g) &&
            (filter is null || w.Status == filter) && w.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).Select(w => new WorkRow(w)).ToArray();
        var signature = string.Join("|", items.Select(w => $"{w.Item.Id}:{w.Item.Revision}"));
        if (_workSignature != signature) { WorkTable.ItemsSource = items; _workSignature = signature; }
        EmptyWork.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyWork.Text = query.Length > 0 || filter is not null ? "No work matches this filter." : "No work yet. Create the first item for your team.";
    }

    private void UpdateRooms()
    {
        if (!_ready || _exiting) return;
        foreach (var row in _roomRows)
        {
            var room = row.Room;
            var self = room == _store.Room;
            var peer = _node.Peers.FirstOrDefault(p => p.Hello.Room == room && p.Connected);
            var sameGroup = peer?.Hello.ActiveGroup == _node.ActiveGroup && _node.ActiveGroup is not null;
            var name = _node.NameFor(room);
            var label = self ? $"{name} · You" : peer is null ? $"{name} · Offline" : sameGroup ? $"{name} · Online" : $"{name} · Other group";
            if (_node.HostRoom == room && (self || sameGroup)) label += " · Hosting";
            row.Update(label, self || peer is not null ? "#22A579" : "#A8B2C4", !self, !self && _node.CanBuzz(room));
        }
        foreach (var choice in _chatRooms) choice.UpdateName(_node.NameFor(choice.Room));
    }

    private int? SelectedChatRoom => ChatRoom.SelectedValue is int room ? room : null;
    private void UpdateChat()
    {
        if (_snapshot is null || SelectedChatRoom is not int room) return;
        var messages = _snapshot.Messages.Where(m => m.GroupId == _node.ActiveGroup &&
            (m.FromRoom == _store.Room && m.ToRoom == room || m.FromRoom == room && m.ToRoom == _store.Room)).Select(m => new ChatRow(m, _store.Room, _node.NameFor(m.FromRoom))).ToArray();
        var signature = _node.ActiveGroup + ":" + room + ":" + _node.NameFor(room) + ":" + string.Join("|", messages.Select(m => $"{m.Message.Id}:{m.Message.Replicated}:{m.Message.Delivered}"));
        if (_chatSignature == signature) return;
        _chatSignature = signature;
        var wasAtEnd = Messages.Items.Count == 0 || Messages.SelectedIndex == Messages.Items.Count - 1;
        var oldCount = Messages.Items.Count;
        Messages.ItemsSource = messages;
        if (messages.Length > 0 && (wasAtEnd || oldCount != messages.Length)) Messages.ScrollIntoView(messages[^1]);
    }

    private async Task StartTodayAsync()
    {
        var today = DailyGroup.Today;
        var snapshot = await _store.SnapshotAsync();
        if (!snapshot.Groups.Contains(today) && !_node.Peers.Any(p => p.Connected && p.Hello.Groups.Contains(today)))
        {
            var unfinished = snapshot.Work.Where(w => w.Status != WorkStatus.Completed && !w.Groups.Contains(today) && w.Groups.Any(g => string.CompareOrdinal(g, today) < 0)).ToArray();
            Guid[] selected = [];
            if (unfinished.Length > 0)
            {
                var dialog = new CarryWindow(unfinished, _node.Peers.Count(p => p.Connected) < 2) { Owner = this };
                if (dialog.ShowDialog() == true) selected = dialog.Selected;
            }
            await _node.JoinAsync(today);
            await _store.CarryWorkAsync(today, selected);
        }
        else await _node.JoinAsync(today);
        RequestRefresh();
    }

    private async Task ChooseGroupAsync()
    {
        var dialog = new GroupWindow(_node) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.StartToday) await StartTodayAsync();
        else if (dialog.SelectedGroup is string group) await _node.JoinAsync(group);
        RequestRefresh();
    }

    private async void ChooseGroup_Click(object sender, RoutedEventArgs e) { if (_ready) try { await ChooseGroupAsync(); } catch (Exception ex) { ShowError(ex); } }
    private async void Today_Click(object sender, RoutedEventArgs e) { try { await StartTodayAsync(); } catch (Exception ex) { ShowError(ex); } }
    private async void CreateWork_Click(object sender, RoutedEventArgs e)
    {
        if (_node.ActiveGroup != DailyGroup.Today) return;
        var dialog = new WorkEditorWindow(null, true) { Owner = this };
        if (dialog.ShowDialog() == true)
            try { await _store.CreateWorkAsync(_node.ActiveGroup, dialog.WorkTitle, dialog.Notes); }
            catch (Exception ex) { ShowError(ex); }
    }

    private async Task OpenWorkAsync()
    {
        if (WorkTable.SelectedItem is not WorkRow row) return;
        var canEdit = row.Item.OwnerDevice == _store.DeviceId && _node.ActiveGroup == DailyGroup.Today;
        var dialog = new WorkEditorWindow(row.Item, canEdit, _node.NameFor) { Owner = this };
        if (dialog.ShowDialog() == true)
            try { await _store.UpdateWorkAsync(row.Item.Id, dialog.WorkTitle, dialog.Notes, dialog.Status); }
            catch (Exception ex) { ShowError(ex); }
    }

    private async void WorkTable_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        DependencyObject? current = source;
        while (current is not null && current is not DataGridRow)
            current = current is Visual ? VisualTreeHelper.GetParent(current) : (current as FrameworkContentElement)?.Parent;
        if (current is DataGridRow) await OpenWorkAsync();
    }
    private async void WorkTable_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; await OpenWorkAsync(); } }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => FilterWork();
    private void Search_Changed(object sender, TextChangedEventArgs e) => FilterWork();
    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (_ready && ReferenceEquals(e.Source, Tabs)) RequestRefresh(); }
    private void ChatRoom_Changed(object sender, SelectionChangedEventArgs e) { if (_ready) RequestRefresh(); }
    private void RoomChat_Click(object sender, RoutedEventArgs e) { if (((Button)sender).Tag is int room) OpenChat(room); }
    private void OpenChat(int room) { ChatRoom.SelectedValue = room; Tabs.SelectedIndex = 1; MessageInput.Focus(); RequestRefresh(); }
    private async void RoomBuzz_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is int room) try { await _node.SendBuzzAsync(room); UpdateRooms(); } catch (Exception ex) { ShowError(ex); }
    }
    private async void Send_Click(object sender, RoutedEventArgs e) => await SendAsync();
    private async void MessageInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { e.Handled = true; await SendAsync(); }
    }
    private async Task SendAsync()
    {
        if (SelectedChatRoom is not int room || _node.ActiveGroup != DailyGroup.Today || string.IsNullOrWhiteSpace(MessageInput.Text)) return;
        try { await _store.SendMessageAsync(_node.ActiveGroup, room, MessageInput.Text); MessageInput.Clear(); MessageInput.Focus(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void OnBuzz(BuzzPacket packet)
    {
        if (_exiting || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(async () =>
        {
            if (!_settings.Muted) SystemSounds.Exclamation.Play();
            Notify($"Buzz from {_node.NameFor(packet.FromRoom)}", "Click to open the conversation.", packet.FromRoom, packet.GroupId);
            if (_settings.Shake && IsVisible && WindowState == WindowState.Normal)
            {
                var originalLeft = Left;
                foreach (var delta in new[] { -5, 5, -4, 4, 0 }) { Left = originalLeft + delta; await Task.Delay(55); }
                Left = originalLeft;
            }
        });
    }
    private void Notify(string title, string text, int room, string group)
    {
        _notificationRoom = room;
        _notificationGroup = group;
        _tray.ShowBalloonTip(4000, title, text.Length > 180 ? text[..180] + "…" : text, Forms.ToolTipIcon.Info);
    }
    private void Pin_Click(object sender, RoutedEventArgs e) { Topmost = !Topmost; PinButton.Content = Topmost ? "Unpin" : "Pin"; SaveWindowSettings(); }
    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        _settings.Expanded = !_settings.Expanded;
        WindowState = WindowState.Normal;
        Width = Math.Min(_settings.Expanded ? 1050 : 540, SystemParameters.WorkArea.Width);
        Height = Math.Min(_settings.Expanded ? 780 : 680, SystemParameters.WorkArea.Height);
        ExpandButton.Content = _settings.Expanded ? "Compact" : "Expand";
        SaveWindowSettings();
    }
    private void Options_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var settings = new MenuItem { Header = "Settings…" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(settings, "OpenSettings");
        settings.Click += (_, _) => ShowSettings(); menu.Items.Add(settings);
        var carry = new MenuItem { Header = "Bring unfinished work into today…" };
        carry.Click += async (_, _) =>
        {
            try
            {
                var snapshot = await _store.SnapshotAsync();
                var dialog = new CarryWindow(snapshot.Work.Where(w => w.Status != WorkStatus.Completed && !w.Groups.Contains(DailyGroup.Today)), _node.Peers.Count(p => p.Connected) < 2) { Owner = this };
                if (dialog.ShowDialog() == true) { await _node.JoinAsync(DailyGroup.Today); await _store.CarryWorkAsync(DailyGroup.Today, dialog.Selected); }
            }
            catch (Exception ex) { ShowError(ex); }
        }; menu.Items.Add(carry);
        var folder = new MenuItem { Header = "Open data and logs folder" };
        folder.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", App.DataFolder) { UseShellExecute = true }); menu.Items.Add(folder);
        menu.Items.Add(new Separator());
        var exit = new MenuItem { Header = "Exit RoomLink" }; exit.Click += async (_, _) => await ExitAsync(); menu.Items.Add(exit);
        menu.PlacementTarget = (Button)sender; menu.IsOpen = true;
    }
    private void ShowSettings()
    {
        var dialog = new Window { Owner = this };
        DialogUi.Configure(dialog, "RoomLink settings", 480, 590);
        var panel = DialogUi.Panel();
        panel.Children.Add(DialogUi.Text("Room settings", true));
        panel.Children.Add(DialogUi.Text("Room name · visible to everyone"));
        var name = new TextBox { Text = _node.NameFor(_store.Room), MaxLength = RoomNames.MaxLength };
        System.Windows.Automation.AutomationProperties.SetName(name, "Room name");
        System.Windows.Automation.AutomationProperties.SetAutomationId(name, "SettingsRoomName");
        panel.Children.Add(name);
        var mute = new CheckBox { Content = "Mute buzz sound", IsChecked = _settings.Muted, Margin = new Thickness(0, 12, 0, 8) };
        var shake = new CheckBox { Content = "Shake the window on buzz", IsChecked = _settings.Shake, Margin = new Thickness(0, 8, 0, 8) };
        using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        var startupWasEnabled = run?.GetValue("RoomLink") is not null;
        var startup = new CheckBox { Content = "Start RoomLink when I sign in to Windows", IsChecked = startupWasEnabled, Margin = new Thickness(0, 8, 0, 8) };
        panel.Children.Add(mute); panel.Children.Add(shake); panel.Children.Add(startup);
        panel.Children.Add(DialogUi.Text("Network port · takes effect after restarting RoomLink"));
        var port = new TextBox { Text = _settings.Port.ToString() }; panel.Children.Add(port);
        panel.Children.Add(DialogUi.Text("Local addresses: " + string.Join(", ", LanAddresses.Interfaces().Select(i => i.Address.ToString()))));
        panel.Children.Add(DialogUi.Button("Save settings", async (_, _) =>
        {
            if (!int.TryParse(port.Text, out var number) || number is < 1024 or > 65535) { MessageBox.Show(dialog, "Enter a port from 1024 to 65535."); return; }
            try
            {
                var roomName = RoomNames.Normalize(_store.Room, name.Text);
                if ((startup.IsChecked == true) != startupWasEnabled)
                {
                    using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                    if (startup.IsChecked == true) key.SetValue("RoomLink", "\"" + Environment.ProcessPath + "\""); else key.DeleteValue("RoomLink", false);
                }
                _settings.RoomName = roomName; _settings.Port = number; _settings.Muted = mute.IsChecked == true; _settings.Shake = shake.IsChecked == true;
                SaveWindowSettings();
                await _node.RenameAsync(roomName);
                dialog.DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message); }
        }, true));
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.ShowDialog();
    }

    private void SaveWindowSettings()
    {
        if (WindowState == WindowState.Normal) { _settings.Width = Width; _settings.Height = Height; _settings.Left = Left; _settings.Top = Top; }
        _settings.Pinned = Topmost; _settings.Save();
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true; SaveWindowSettings(); Hide();
        if (!_closeNoticeShown) { _tray.ShowBalloonTip(3000, "RoomLink is still running", "Work and chat keep syncing. Open RoomLink or Exit from the tray icon.", Forms.ToolTipIcon.Info); _closeNoticeShown = true; }
    }
    private void Restore() { Show(); WindowState = WindowState.Normal; Activate(); }
    private async Task ExitAsync()
    {
        if (_exiting) return;
        SaveWindowSettings(); _exiting = true; _timer.Stop();
        _node.Changed -= RequestRefresh; _node.BuzzReceived -= OnBuzz;
        _tray.Visible = false; _tray.Dispose(); _trayIcon.Dispose(); Hide();
        try { await _node.DisposeAsync(); await _store.DisposeAsync(); }
        catch (Exception ex) { App.Log(ex.ToString()); }
        Close(); System.Windows.Application.Current.Shutdown();
    }
    private void ShowError(Exception ex) { App.Log(ex.ToString()); MessageBox.Show(this, ex.Message, "RoomLink", MessageBoxButton.OK, MessageBoxImage.Information); }
    private static string TrayText(string text) => text.Length <= 63 ? text : text[..62] + "…";

    private sealed record FilterChoice(WorkStatus? Status, string Name) { public override string ToString() => Name; }
    private sealed class RoomChoice(int room, string name) : INotifyPropertyChanged
    {
        public int Room => room;
        public string Name { get; private set; } = name;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void UpdateName(string value)
        {
            if (Name == value) return;
            Name = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
        public override string ToString() => Name;
    }
    private sealed class RoomRow(int room) : INotifyPropertyChanged
    {
        public int Room => room;
        public string ChatId => "ChatRoom" + room;
        public string BuzzId => "BuzzRoom" + room;
        public string Label { get; private set; } = $"Room {room}";
        public string Dot { get; private set; } = "#A8B2C4";
        public bool OtherRoom { get; private set; }
        public bool CanBuzz { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Update(string label, string dot, bool otherRoom, bool canBuzz)
        {
            if (Label == label && Dot == dot && OtherRoom == otherRoom && CanBuzz == canBuzz) return;
            Label = label; Dot = dot; OtherRoom = otherRoom; CanBuzz = canBuzz;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
        public override string ToString() => Label;
    }
    private sealed record WorkRow(WorkItem Item)
    {
        public override string ToString() => $"{DisplayId}, {Title}, {StatusText}";
        public string DisplayId => Item.DisplayId;
        public string Title => Item.Title;
        public string StatusText => Labels.Status(Item.Status);
        public string StatusColor => Item.Status switch { WorkStatus.InProgress => "#DBEAFE", WorkStatus.Pending => "#FEF3C7", WorkStatus.Delayed => "#FEE2E2", WorkStatus.Completed => "#D1FAE5", _ => "#E8ECF3" };
        public string StatusForeground => Item.Status switch { WorkStatus.InProgress => "#1D4ED8", WorkStatus.Pending => "#92400E", WorkStatus.Delayed => "#B91C1C", WorkStatus.Completed => "#065F46", _ => "#475569" };
    }
    private sealed record ChatRow(ChatMessage Message, int OwnRoom, string FromName)
    {
        public override string ToString() => $"{Sender}: {Text}. {Footer}";
        public string Sender => Message.FromRoom == OwnRoom ? "You" : FromName;
        public string Text => Message.Text;
        public string Background => Message.FromRoom == OwnRoom ? "#EFF5FF" : "#F3F5F8";
        public string Footer => Message.CreatedUtc.LocalDateTime.ToString("t") + (Message.FromRoom == OwnRoom ? " · " + (Message.Delivered ? "Delivered" : Message.Replicated ? "Sent" : "Waiting") : "");
    }
}
