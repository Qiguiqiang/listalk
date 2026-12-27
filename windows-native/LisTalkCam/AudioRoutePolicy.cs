namespace LisTalkCam;

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }          // endpoint id; loopback entries are "loopback:<renderId>"
    public required string Name { get; init; }
    public required bool IsLoopback { get; init; }
    public int Score { get; init; }
    public bool IsDefault { get; init; }
    public override string ToString() => Name;
}

public static class AudioRoutePolicy
{
    private static readonly string[] TestDriver = { "listalk", "听说", "声桥", "airbridge", "声音接力", "soundrelay" };
    private static readonly string[] VirtualCards = { "vb-audio", "vb-cable", "cable input", "cable output", "voicemeeter", "blackhole" };
    private static bool Has(string name, string[] any) => any.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>The audio driver that 2.x could install, under any of its names. What is played to
    /// it goes nowhere and what it records is a test tone, so its two devices are never offered.</summary>
    public static bool IsTestDriver(string name) => Has(name, TestDriver);

    /// <summary>A sound card that hands what is played to it on to other apps, as a microphone.
    /// Every ordinary speaker has a loopback, but only this app sees that one.</summary>
    public static bool IsVirtual(AudioDeviceInfo d) => !d.IsLoopback && Has(d.Name, VirtualCards);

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

    /// <summary>Where a phone's microphone goes: to the device chosen for it, else to a virtual sound card, where other
    /// apps can pick it up. Never out loud unless somebody wants that: with the phone beside the loudspeaker it howls.</summary>
    public static AudioDeviceInfo? Output(IEnumerable<AudioDeviceInfo> outputs, string? chosen) =>
        Pick(string.IsNullOrEmpty(chosen) ? outputs.Where(IsVirtual) : outputs, chosen);

    /// <summary>What a phone plays: the device chosen for it, else the sound of this PC. Not one that would also
    /// carry what the phones say, as long as there is another.</summary>
    public static AudioDeviceInfo? Input(IEnumerable<AudioDeviceInfo> inputs, string? chosen, IReadOnlyCollection<AudioDeviceInfo> heardOn) =>
        Pick(inputs, chosen, d => !heardOn.Any(o => Loops(d, o)));

    /// <summary>Does recording from [input] also record what is played to [output]? Either it listens in on that very
    /// device, or the two are the ends of one virtual cable. A phone's microphone would come back to it (defect 5b).</summary>
    public static bool Loops(AudioDeviceInfo input, AudioDeviceInfo output) =>
        input.IsLoopback ? input.Id == "loopback:" + output.Id
        : IsOtherEnd(input, output) || Has(input.Name, ["cable output"]) && Has(output.Name, ["cable input"]);

    /// <summary>What is played to "CABLE Input" is recorded from "CABLE Output".</summary>
    public static bool IsOtherEnd(AudioDeviceInfo input, AudioDeviceInfo output) =>
        !input.IsLoopback && output.Name.Contains("Input") && input.Name == output.Name.Replace("Input", "Output");
}
