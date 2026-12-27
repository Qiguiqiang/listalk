using LisTalkCam;

// Runs the shipped Windows playback policy without opening any audio or network device.
var jb = new JitterBuffer { TargetMs = 30 };
void Put(uint n) => jb.Push(n, new byte[] { (byte)n });
void Assert(bool value, string why) { if (!value) throw new Exception(why); Console.WriteLine("PASS " + why); }
Put(20); Put(21); Put(22);
Assert(jb.Pop()?[0] == 20 && jb.Pop()?[0] == 21 && jb.Pop()?[0] == 22, "initial playout");
for (int i = 0; i < 50; i++) if (jb.Pop() != null) throw new Exception("expected silence");
Put(23); Put(24); Put(25);
Assert(jb.Pop()?[0] == 23, "source pause does not consume the sender's future sequence numbers");
// A genuine, isolated missing datagram with later frames already present is concealed once.
jb.Reset(); Put(60); Put(62); Put(63);
Assert(jb.Pop()?[0] == 60 && jb.Pop() == null && jb.Pop()?[0] == 62, "single gap concealment");

AudioDeviceInfo Dev(string id, string name, bool loop = false, int score = 0, bool def = false) =>
    new() { Id = id, Name = name, IsLoopback = loop, Score = score, IsDefault = def };
var speaker = Dev("speakers", "Speakers (Realtek)", def: true);
var loop = Dev("loopback:speakers", "Speakers (Realtek) (Loopback)", true, 85);
var mix = Dev("mix", "Stereo Mix", score: 90);
Assert(!new[] {speaker, loop, mix, Dev("l", "CABLE Input (VB-Audio Virtual Cable) (Loopback)", true)}.Any(AudioRoutePolicy.IsVirtual), "a speaker, its loopback and Stereo Mix are no virtual sound card");
Assert(AudioRoutePolicy.IsVirtual(Dev("c", "CABLE Input (VB-Audio Virtual Cable)")) && AudioRoutePolicy.IsVirtual(Dev("v", "Voicemeeter Input")), "a virtual sound card is recognised");
Assert(new[] {"扬声器 (声桥 AirBridge 虚拟音频设备)", "Microphone (SoundRelay)", "扬声器 (听说 LisTalk 虚拟音频设备)"}.All(AudioRoutePolicy.IsTestDriver) &&
       !AudioRoutePolicy.IsTestDriver(speaker.Name) && !AudioRoutePolicy.IsTestDriver("CABLE Output (VB-Audio Virtual Cable)"), "the silent test driver of 2.x is never offered");
Assert(AudioRoutePolicy.Pick(Array.Empty<AudioDeviceInfo>(), null) == null, "empty endpoint list");
Assert(AudioRoutePolicy.Pick(new[] {speaker}, "removed") == null, "missing saved endpoint never falls back silently");
Assert(AudioRoutePolicy.Pick(new[] {speaker}, "speakers") == speaker, "saved device restored on refresh");
Assert(AudioRoutePolicy.Pick(new[] {loop, mix}, null, d => !d.IsLoopback) == mix, "first launch avoids conflicting route");
var cableIn = Dev("cin", "CABLE Input (VB-Audio Virtual Cable)", score: 100); var cableOut = Dev("cout", "CABLE Output (VB-Audio Virtual Cable)", score: 100);
var secondIn = Dev("ain", "CABLE-A Input (VB-Audio Cable A)", score: 85); var secondOut = Dev("aout", "CABLE-A Output (VB-Audio Cable A)", score: 80);
var played = Dev("loopback:speakers", speaker.Name, true, 120, true);
Assert(AudioRoutePolicy.Loops(played, speaker) && AudioRoutePolicy.Loops(cableOut, cableIn) && AudioRoutePolicy.Loops(secondOut, secondIn) &&
       !AudioRoutePolicy.Loops(secondOut, cableIn) && !AudioRoutePolicy.Loops(played, cableIn) && !AudioRoutePolicy.Loops(mix, speaker),
       "listening in on the device a phone is heard on, or on the other end of that cable, is a loop");
Assert(AudioRoutePolicy.Output(new[] {speaker, cableIn}, null) == cableIn && AudioRoutePolicy.Output(new[] {speaker}, null) == null && AudioRoutePolicy.Output(new[] {speaker, cableIn}, "speakers") == speaker,
       "a phone's microphone goes to a virtual sound card, and out loud only when somebody has chosen that");
Assert(AudioRoutePolicy.Input(new[] {cableOut, played, mix}, null, new[] {cableIn}) == played && AudioRoutePolicy.Input(new[] {cableOut, played, mix}, null, new[] {cableIn, speaker}) == mix &&
       AudioRoutePolicy.Input(new[] {played, secondOut}, "aout", new[] {cableIn}) == secondOut, "a phone plays what this PC plays, unless a phone is heard there");

// One version for both ends, and what it means.
string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "VERSION"))) root = Path.GetDirectoryName(root) ?? throw new Exception("VERSION not found");
Assert(Protocol.AppVersion == File.ReadAllText(Path.Combine(root, "VERSION")).Trim() && Protocol.ProtoVersion == 3, "the program knows the released version");
Assert(Protocol.SameLine("3.2.0", "3.2.9") && !Protocol.SameLine("3.2.0", "3.3.0") && !Protocol.SameLine("3.2.0", "4.2.0") && !Protocol.SameLine("", "3.2.0"),
       "fixes fit together, x.y changes need both ends");

string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
Assert(AppConfig.DirPath == Path.Combine(local, "LisTalkCam") && AppSettings.FilePath.StartsWith(AppConfig.DirPath + Path.DirectorySeparatorChar),
       "settings and pairings have a folder of their own");
Assert(new AppSettings() is { LookForUpdates: true, StartOnLogin: false, CloseToTray: false }, "defaults: says when there is an update, starts and stays only when asked");

// Files are only touched where the caller made a throw-away home (XDG_DATA_HOME on Linux).
if (!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LISTALK_DISPOSABLE_PROFILE") == local)
{
    void Write(string folder, string file, string text) { Directory.CreateDirectory(Path.Combine(local, folder)); File.WriteAllText(Path.Combine(local, folder, file), text); }
    const string old = "LisTalk-Windows-Preview-v3";
    Write("AirBridge", "settings.json", "{\"Language\":\"sentinel\"}");
    AppConfig.TakeOverOldFolder();
    Assert(!Directory.Exists(AppConfig.DirPath), "an installed 2.x is not taken over");
    Write(old, "config.json", "{\"device_id\":\"from-3.1\"}");
    Write(old, "settings.json", "{\"Language\":\"en\",\"AutoCheckUpdates\":false}");
    AppConfig.TakeOverOldFolder();
    var c = AppConfig.Load(); var settings = AppSettings.Load();
    Assert(c.DeviceId == "from-3.1" && settings.Language == "en" && settings.LookForUpdates && !Directory.Exists(Path.Combine(local, old)), "settings of 3.1 carry on in the new folder");
    c.EnsureIdentity(); c.Save(); settings.Language = "zh"; settings.Save();
    Write(old, "settings.json", "{\"Language\":\"en\"}");
    AppConfig.TakeOverOldFolder();
    Assert(AppConfig.Load().DeviceId == "from-3.1" && AppSettings.Load().Language == "zh", "taken over once, later changes stay");
    Assert(File.ReadAllText(Path.Combine(local, "AirBridge", "settings.json")) == "{\"Language\":\"sentinel\"}" && Directory.GetFiles(Path.Combine(local, "AirBridge")).Length == 1, "2.x files byte-identical");
}
