using AirBridge;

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
Assert(AudioRoutePolicy.Detect(new[] {speaker, loop, mix}) == AudioRoutePolicy.Inventory.None, "physical loopback and Stereo Mix not marked as a virtual cable");
Assert(AudioRoutePolicy.Detect(new[] {loop, Dev("c", "CABLE Input (VB-Audio Virtual Cable)")}) == AudioRoutePolicy.Inventory.ThirdParty, "real cable detected");
Assert(AudioRoutePolicy.Detect(new[] {Dev("ab", "AirBridge Wave Microphone")}) == AudioRoutePolicy.Inventory.Branded, "legacy branded device detected");
Assert(AudioRoutePolicy.Pick(Array.Empty<AudioDeviceInfo>(), null) == null, "empty endpoint list");
Assert(AudioRoutePolicy.Pick(new[] {speaker}, "removed") == null, "missing saved endpoint never falls back silently");
Assert(AudioRoutePolicy.Pick(new[] {speaker}, "speakers") == speaker, "saved device restored on refresh");
Assert(AudioRoutePolicy.Pick(new[] {loop, mix}, null, d => !d.IsLoopback) == mix, "first launch avoids conflicting route");
Assert(!AudioRoutePolicy.CanOpen(false, mix, speaker) && !AudioRoutePolicy.CanOpen(true, null, speaker) && AudioRoutePolicy.CanOpen(true, mix, speaker), "service stop and incomplete routes never open audio");

#if LISTALK_PORTABLE_PREVIEW
// Run with a dedicated scratch XDG_DATA_HOME on Linux. Never create a fake
// installed profile on a user's machine. On Windows we only assert the paths.
string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
string old = Path.Combine(local, "AirBridge");
Assert(Protocol.AppVersion == "3.2.0" && Protocol.ProtoVersion == 3, "v3 identity and encrypted wire protocol");
Assert(AppConfig.DirPath == Path.Combine(local, "LisTalk-Windows-Preview-v3") &&
       AppSettings.FilePath.StartsWith(AppConfig.DirPath + Path.DirectorySeparatorChar), "pairing and settings have distinct preview storage");
Assert(!new AppSettings().AutoCheckUpdates && !new AppSettings().StartOnLogin && !new AppSettings().CloseToTray,
       "preview defaults: no installer checks, no startup entry, close exits");
if (!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LISTALK_DISPOSABLE_PROFILE") == local &&
    Directory.Exists(old) && File.ReadAllText(Path.Combine(old,"settings.json")) == "{\"Language\":\"sentinel\"}") {
    string before = File.ReadAllText(Path.Combine(old,"config.json"));
    var c=AppConfig.Load(); var settings=AppSettings.Load();
    Assert(c.DeviceId!="legacy-test-identity" && settings.Language!="sentinel", "legacy profile not imported");
    c.EnsureIdentity();c.Save();settings.Language="en";settings.Save();
    Assert(AppConfig.Load().DeviceId==c.DeviceId && AppSettings.Load().Language=="en" &&
           File.ReadAllText(Path.Combine(old,"config.json"))==before &&
           File.ReadAllText(Path.Combine(old,"settings.json"))=="{\"Language\":\"sentinel\"}" &&
           Directory.GetFiles(old).Length==2, "preview edits survive reload; legacy sentinels byte-identical");
}
#endif
