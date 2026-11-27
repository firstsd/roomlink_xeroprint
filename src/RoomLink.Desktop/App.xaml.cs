using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using RoomLink.Core;
using RoomLink.Network;

namespace RoomLink.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? _instance;
    public static string DataFolder { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoomLink");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var profileIndex = Array.IndexOf(e.Args, "--data-dir");
        if (profileIndex >= 0 && profileIndex + 1 < e.Args.Length) DataFolder = Path.GetFullPath(e.Args[profileIndex + 1]);
        Directory.CreateDirectory(DataFolder);
        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception.ToString());
            MessageBox.Show(args.Exception.Message, "RoomLink", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        var profileKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DataFolder.ToUpperInvariant())))[..16];
        _instance = new Mutex(true, "Local\\RoomLink-" + profileKey, out var first);
        if (!first) { MessageBox.Show("RoomLink is already running. Open it from the system tray.", "RoomLink"); Shutdown(); return; }
        RoomStore? store = null;
        RoomNode? node = null;
        try
        {
            var settings = AppSettings.Load();
            if (settings.Room == 0 || string.IsNullOrWhiteSpace(settings.RoomName))
            {
                var choose = new SetupWindow(settings.Room, settings.Port, settings.RoomName);
                if (choose.ShowDialog() != true) { Shutdown(); return; }
                settings.Room = choose.SelectedRoom;
                settings.Port = choose.SelectedPort;
                settings.RoomName = choose.SelectedRoomName;
                settings.Save();
            }
            store = new RoomStore(Path.Combine(DataFolder, "roomlink.db"), settings.Room);
            await store.InitializeAsync();
            var localTest = e.Args.Contains("--loopback-only");
            node = new RoomNode(store, new(settings.Port, Discovery: !localTest, LoopbackOnly: localTest, RoomName: settings.RoomName));
            node.Diagnostic += Log;
            await node.StartAsync();
            for (var i = 0; i + 1 < e.Args.Length; i++)
                if (e.Args[i] == "--peer")
                {
                    var parts = e.Args[++i].Split(':');
                    node.ConnectTo(parts[0], parts.Length == 2 ? int.Parse(parts[1]) : settings.Port);
                }
            var window = new MainWindow(store, node, settings);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            MessageBox.Show("RoomLink could not start.\n\n" + ex.Message + "\n\nCheck that the network port is free and the data folder is writable. See README-WINDOWS.txt for troubleshooting.", "RoomLink", MessageBoxButton.OK, MessageBoxImage.Error);
            if (node is not null) await node.DisposeAsync();
            if (store is not null) await store.DisposeAsync();
            Shutdown(1);
        }
    }

    public static void Log(string message)
    {
        try
        {
            lock (typeof(App))
            {
                var path = Path.Combine(DataFolder, "roomlink.log");
                if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Debug.WriteLine(message);
    }

    protected override void OnExit(ExitEventArgs e) { _instance?.Dispose(); base.OnExit(e); }
}

public sealed class AppSettings
{
    public int Room { get; set; }
    public string RoomName { get; set; } = "";
    public int Port { get; set; } = 45871;
    public double Width { get; set; } = 540;
    public double Height { get; set; } = 680;
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Pinned { get; set; }
    public bool Muted { get; set; }
    public bool Expanded { get; set; }
    public bool Shake { get; set; } = true;
    private static string FilePath => Path.Combine(App.DataFolder, "settings.json");
    public static AppSettings Load()
    {
        if (!File.Exists(FilePath)) return new();
        var value = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        if (value.Room is < 0 or > 3 || value.Port is < 1024 or > 65535) throw new InvalidDataException("Invalid settings.json. Correct its room or port before starting.");
        if (value.Room != 0 && !string.IsNullOrWhiteSpace(value.RoomName)) value.RoomName = RoomNames.Normalize(value.Room, value.RoomName);
        return value;
    }
    public void Save()
    {
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(FilePath + ".tmp", FilePath, true);
    }
}
