namespace RoomLink.Core;

public static class RoomNames
{
    public const int MaxLength = 40;

    public static string Normalize(int room, string? name)
    {
        if (room is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(room));
        if (string.IsNullOrWhiteSpace(name)) return $"Room {room}";
        var trimmed = name.Trim();
        if (trimmed.Length > MaxLength || trimmed.Any(char.IsControl))
            throw new ArgumentException($"Use a room name of up to {MaxLength} characters, without line breaks or control characters.", nameof(name));
        return trimmed;
    }
}
