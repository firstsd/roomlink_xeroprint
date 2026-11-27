namespace RoomLink.Desktop;

internal static class Branding
{
    public static System.Drawing.Icon CreateTrayIcon()
    {
        var uri = new Uri("pack://application:,,,/RoomLink;component/Assets/RoomLink.ico", UriKind.Absolute);
        var resource = System.Windows.Application.GetResourceStream(uri) ?? throw new FileNotFoundException("Printer icon resource is missing.");
        using var stream = resource.Stream;
        using var icon = new System.Drawing.Icon(stream, 32, 32);
        return (System.Drawing.Icon)icon.Clone();
    }
}
