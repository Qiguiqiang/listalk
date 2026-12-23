namespace AirBridge;

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }          // endpoint id; loopback entries are "loopback:<renderId>"
    public required string Name { get; init; }
    public required bool IsLoopback { get; init; }
    public int Score { get; init; }
    internal LisTalkRole NativeRole { get; init; }
    public bool IsDefault { get; init; }
    public override string ToString() => Name;
}

// Ranking a source for capture and detecting an installed virtual device
// are different questions: every ordinary speaker has a WASAPI loopback.
public static class AudioRoutePolicy
{
    public enum Inventory { None, Branded, ThirdParty }
    public static Inventory Detect(IEnumerable<AudioDeviceInfo> endpoints)
    {
        bool thirdParty = false;
        foreach (var d in endpoints.Where(d => !d.IsLoopback))
        {
            var n = d.Name.ToLowerInvariant();
            if (n.Contains("listalk") || n.Contains("听说") || n.Contains("声桥") ||
                n.Contains("airbridge") || n.Contains("声音接力") || n.Contains("soundrelay"))
                return Inventory.Branded;
            thirdParty |= n.Contains("vb-audio") || n.Contains("vb-cable") ||
                n.Contains("cable input") || n.Contains("cable output") ||
                n.Contains("voicemeeter") || n.Contains("blackhole") ||
                n.Contains("phoneaudiobridge") || n.Contains("phone-mic") || n.Contains("phone_mic");
        }
        return thirdParty ? Inventory.ThirdParty : Inventory.None;
    }

    // If an explicitly saved endpoint disappeared, do not silently open a
    // different (possibly physical) microphone or route to a real speaker.
    public static AudioDeviceInfo? Pick(IEnumerable<AudioDeviceInfo> devices, string? savedId,
                                        Func<AudioDeviceInfo, bool>? preferred = null)
    {
        var all = devices.ToList();
        if (!string.IsNullOrEmpty(savedId)) return all.FirstOrDefault(d => d.Id == savedId);
        var pool = preferred is null ? all : all.Where(preferred).ToList();
        if (pool.Count == 0) pool = all; // an existing conflicting route is still guarded at capture
        return pool.Where(d => d.Score > 0).OrderByDescending(d => d.Score).FirstOrDefault()
            ?? pool.FirstOrDefault(d => d.IsDefault) ?? pool.FirstOrDefault();
    }
    public static bool CanOpen(bool serviceRunning, AudioDeviceInfo? input, AudioDeviceInfo? output) =>
        serviceRunning && input != null && output != null;
}
