namespace Assister.Satellites;

// Each dedicated host owns one device. Never infer a room from an untrusted
// display name or let two devices use the same output credential.
internal sealed class NativeRoomSettings(string Id, string DisplayName, string AreaId, string Key)
{
    public string DeviceId { get; } = Id;
    public string Name { get; } = DisplayName;
    public string Area { get; } = AreaId;
    public string Token { get; } = Key;

    public static NativeRoomSettings? Find(IConfiguration Configuration, string? DeviceId) =>
        All(Configuration).SingleOrDefault(Room => Room.DeviceId == DeviceId);

    public static IReadOnlyList<NativeRoomSettings> All(IConfiguration Configuration)
    {
        var Rooms = new List<NativeRoomSettings>();
        if (Configuration["OfficeOutput:DeviceId"] is { } Office && !string.IsNullOrWhiteSpace(Office)
            && Configuration["OfficeOutput:Token"] is { Length: >= 32 } Secret)
            Rooms.Add(new(Office, "Office", "office", Secret));

        foreach (var Entry in Configuration.GetSection("NativeRooms").GetChildren())
        {
            if (!Entry.GetValue<bool>("Enabled")) continue;
            if (Entry["DeviceId"] is not { Length: > 0 and <= 119 } Device ||
                Device.Any(C => !char.IsAsciiLetterOrDigit(C) && C is not ('-' or '_' or ':' or '.')) ||
                Entry["Name"]?.Trim() is not { Length: > 0 and <= 128 } Name ||
                Entry["Area"]?.Trim() is not { Length: > 0 and <= 128 } Area ||
                Entry["Token"] is not { Length: >= 32 } Token || string.IsNullOrWhiteSpace(Token) ||
                Rooms.Any(R => R.DeviceId.Equals(Device, StringComparison.OrdinalIgnoreCase) || R.Token == Token))
                throw new InvalidOperationException("A native room requires a unique device ID, name, area and dedicated output token.");
            if (Accepted(Entry)) Rooms.Add(new(Device, Name, Area, Token));
        }
        return Rooms;
    }

    internal static bool Accepted(IConfiguration Section) =>
        Section.GetValue<bool>("PrivateCaptureVerified") && Section.GetValue<bool>("MuteAndDisconnectVerified") &&
        Section.GetValue<bool>("InterruptionVerified") && Section.GetValue<bool>("PlaybackVerified");
}
