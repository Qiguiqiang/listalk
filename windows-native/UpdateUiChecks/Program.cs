using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LisTalkCam;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

// Headless Avalonia + local fixtures only: no bridge, LAN discovery, system audio or release upload.
Environment.SetEnvironmentVariable("LISTALK_PROFILE_DIR", Directory.CreateTempSubdirectory("listalkcam-update-").FullName);
AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var status = new TextBlock();
var dispatcher = Dispatcher.UIThread;
static void Check(bool pass, string name) { if (!pass) throw new Exception(name); Console.WriteLine("PASS " + name); }
bool rejected = Task.Run(() => { try { status.Text = "worker"; return false; } catch (InvalidOperationException) { return true; } }).Result;
Check(rejected, "previous thread-pool control write is rejected by Avalonia");

using var server = new TcpListener(IPAddress.Loopback, 0);
server.Start();
string url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/update.json";
Task Serve(string answer, string status = "200 OK") => Task.Run(async () => {
    using var socket = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
    using var s = socket.GetStream();
    using var reader = new StreamReader(s, Encoding.ASCII, leaveOpen: true);
    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
    var body = Encoding.UTF8.GetBytes(answer);
    await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
    await s.WriteAsync(body);
});
UpdateChecker.FetchReport Fetch(string text)
{
    var serving = Serve(text);
    var report = Task.Run(() => UpdateChecker.FetchReportAsync([url])).Result;
    serving.Wait();
    return report;
}
var fake = Serve("""{"version":"99.0.0","url":"http://127.0.0.1/never-used","notes":{"zh":"新功能","en":"New"}}""");
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
Exception? error = null;
bool shown = false;
UpdateChecker.ScheduleStartupCheck(() => true, async () => {
    try {
        Check(dispatcher.CheckAccess(), "startup check begins on dispatcher");
        var report = await UpdateChecker.FetchReportAsync([url]);
        Check(dispatcher.CheckAccess(), "HTTP result returns to dispatcher");
        status.Text = report.Latest?.Version;
        shown = status.Text == "99.0.0" && UpdateChecker.IsNewer(status.Text);
        Loc.ApplySetting("zh"); shown &= report.Latest!.Notes == "新功能";
        Loc.ApplySetting("en"); shown &= report.Latest!.Notes == "New";
    } catch (Exception e) { error = e; } finally { stop.Cancel(); }
}, TimeSpan.FromMilliseconds(15));
dispatcher.MainLoop(stop.Token);
if (error != null) throw error;
fake.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
Check(shown, "new-version text delivered to control after delayed startup, notes follow the interface language");
foreach (var damaged in new[] { "", "[]", "<html></html>", "{}", """{"version":3}""", """{"version":"../../evil"}""", """{"version":"3.2"}""" })
    if (Fetch(damaged) is not { Latest: null, Error.Length: > 0 }) throw new Exception("accepted " + damaged);
string nobody = "http://127.0.0.1:1/update.json", spare = url + "?spare";
var busy = Serve("", "503 Backend.max_conn reached").ContinueWith(_ => Serve("{\"version\":\"99.0.0\"}")).Unwrap();
Check(Task.Run(() => UpdateChecker.FetchReportAsync([url, spare, nobody])).Result is { Latest.Version: "99.0.0", Error: null } answer && answer.Url == spare && busy.Wait(5000),
    "when the first address is busy, the second one has the file");
var there = Serve("{\"version\":\"99.0.0\"}");
Check(Task.Run(() => UpdateChecker.FetchReportAsync([nobody, url])).Result.Latest?.Version == "99.0.0" && there.Wait(5000), "so it has when the first cannot be reached");
var refused = Serve("", "503 Backend.max_conn reached").ContinueWith(_ => Serve("", "403 rate limit exceeded")).Unwrap();
Check(Task.Run(() => UpdateChecker.FetchReportAsync([url, spare])).Result is { Latest: null, HttpStatus: 503, Error.Length: > 0 } && refused.Wait(5000), "when none has it, the first one's answer is the reason given");
Check(UpdateChecker.Manifests is [var first, var second, var third] && first == third && first != second && new[] { first, second }.All(m => m.StartsWith("https://") && m.EndsWith("/update-v3.json")), "there are two addresses to ask");
string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "VERSION"))) root = Path.GetDirectoryName(root) ?? throw new Exception("VERSION not found");
Check(Fetch(File.ReadAllText(Path.Combine(root, "update-v3.json"))) is { Latest: { NotesZh.Length: > 0, NotesEn.Length: > 0 }, Error: null }, "the published file is understood, damaged ones are refused with a reason");
Check(UpdateChecker.ReleasePage("3.2.1") == "https://github.com/Qiguiqiang/listalk/releases/tag/v3.2.1" &&
      UpdateChecker.AndroidPackage("3.2.1") == "https://github.com/Qiguiqiang/listalk/releases/download/v3.2.1/LisTalkCam-3.2.1-Android.apk" &&
      UpdateChecker.WindowsSetup("3.4.0") == "https://github.com/Qiguiqiang/listalk/releases/download/v3.4.0/LisTalkCam-3.4.0-Windows-Setup.exe", "one release holds both packages");
Check(UpdateChecker.CurrentVersion == Protocol.AppVersion && !UpdateChecker.IsNewer(UpdateChecker.CurrentVersion) && UpdateChecker.IsNewerThan("3.2.10", "3.2.9"), "versions compare as numbers");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try { UpdateChecker.FetchReportAsync([url], cancelled.Token).GetAwaiter().GetResult(); throw new Exception("cancel misreported"); }
catch (OperationCanceledException) { Console.WriteLine("PASS cancellation is not reported as a network failure"); }

string sum = new('a', 64);
bool Installs(string more) => Fetch("""{"version":"99.0.0" MORE}""".Replace("MORE", more)) is { Latest: { CanInstall: var yes }, Error: null } ? yes : throw new Exception("not offered: " + more);
Check(Installs($",\"windowsSha256\":\"{sum}\"") && !Installs("") && !Installs($",\"windowsSha256\":\"{sum}b\"") && !Installs(",\"windowsSha256\":7"),
    "installs by itself only what has a checksum; anything else is offered on the download page");

// ---- getting the Setup, from a server like GitHub's on a bad day ----
UpdateInstaller.Patience = TimeSpan.FromMilliseconds(700);
UpdateInstaller.Pause = TimeSpan.FromMilliseconds(5);
var setup = RandomNumberGenerator.GetBytes(3_456_789);
string published = Convert.ToHexString(SHA256.HashData(setup)).ToLowerInvariant();
string Get(Shop shop, string sha256, UpdateInstaller.Progress progress, string version = "9.9.1", CancellationToken cancel = default) =>
    Task.Run(() => UpdateInstaller.DownloadAsync($"http://127.0.0.1:{shop.Port}/LisTalkCam-{version}-Windows-Setup.exe", sha256, progress, cancel)).GetAwaiter().GetResult();
using (var shop = new Shop(setup) { Trouble = true })
{
    var progress = new UpdateInstaller.Progress();
    string file = Get(shop, published, progress);
    Check(File.ReadAllBytes(file).AsSpan().SequenceEqual(setup) && progress.Done == setup.Length && progress.Size == setup.Length,
        $"the Setup arrives whole although the server broke off {shop.Broken} times and once said nothing at all");
    Check(shop.MostAtOnce > 3 && shop.Sent < setup.Length * 1.6, $"in parts, up to {shop.MostAtOnce} at a time, going on from where they broke off");
    int asked = shop.Asked;
    Check(Get(shop, published, new()) == file && shop.Asked == asked, "what is here already is not fetched again");
}
using (var shop = new Shop(setup) { Trouble = true, Parts = false })
    Check(File.ReadAllBytes(Get(shop, published, new(), "9.9.2")).AsSpan().SequenceEqual(setup), "a server that knows no parts will do, too");
using (var shop = new Shop(setup))
{
    try { Get(shop, sum, new(), "9.9.3"); throw new Exception("another file was accepted"); }
    catch (InvalidDataException) { }
    string folder = Path.Combine(AppConfig.DirPath, "update");
    Check(!File.Exists(Path.Combine(folder, "LisTalkCam-9.9.3-Windows-Setup.exe")) && File.Exists(Path.Combine(folder, "LisTalkCam-9.9.1-Windows-Setup.exe")), "a file that is not the published one is never called a Setup");
    UpdateInstaller.Tidy();
    Check(Directory.GetFiles(folder).Length == 0, "after an update nothing is left behind");
}
using (var shop = new Shop(null))
{
    try { Get(shop, published, new()); throw new Exception("got what is not there"); }
    catch (HttpRequestException ex) { Check(ex.StatusCode == HttpStatusCode.NotFound && shop.Asked == 1, "a missing file is reported at once"); }
}
using (var shop = new Shop(setup) { Silent = true })
using (var stopIt = new CancellationTokenSource(150))
{
    try { Get(shop, published, new(), cancel: stopIt.Token); throw new Exception("not cancelled"); }
    catch (OperationCanceledException) { Console.WriteLine("PASS a download can be cancelled while nothing arrives"); }
}

var pair = new Button();
Loc.ApplySetting("en");
DeviceRowInteraction.ShowPairRequested(pair, TimeSpan.FromMilliseconds(15));
Check(!pair.IsEnabled, "PC-first request prevents immediate double-tap");
using var retryWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
watch.Tick += (_, _) => { if (pair.IsEnabled) retryWait.Cancel(); };
watch.Start(); dispatcher.MainLoop(retryWait.Token); watch.Stop();
Check(pair.IsEnabled && pair.Content as string == "Retry pairing", "unanswered pair request becomes explicitly retryable even when the list never changes");

/// <summary>One file. Passes on to another address first, as GitHub does.</summary>
sealed class Shop : IDisposable
{
    private readonly TcpListener _door = new(IPAddress.Loopback, 0);
    private readonly byte[]? _file;
    private int _served, _now;
    public int Port { get; }
    /// <summary>Knows Range.</summary>
    public bool Parts { get; init; } = true;
    /// <summary>Breaks off every third answer, and leaves one without any.</summary>
    public bool Trouble { get; init; }
    public bool Silent { get; init; }
    public int Asked, Broken, MostAtOnce;
    public long Sent;

    public Shop(byte[]? file)
    {
        _file = file;
        _door.Start();
        Port = ((IPEndPoint)_door.LocalEndpoint).Port;
        _ = Task.Run(async () => { while (true) { var guest = await _door.AcceptTcpClientAsync(); _ = Task.Run(() => Serve(guest)); } });
    }

    private async Task Serve(TcpClient guest)
    {
        using var _ = guest;
        try
        {
            var s = guest.GetStream();
            using var reader = new StreamReader(s, Encoding.ASCII, leaveOpen: true);
            string request = await reader.ReadLineAsync() ?? "", range = "";
            while (await reader.ReadLineAsync() is { Length: > 0 } line) if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) range = line;
            Interlocked.Increment(ref Asked);
            Task Say(string head) => s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {head}\r\nConnection: close\r\n\r\n")).AsTask();
            if (Silent) { await Task.Delay(5000); return; }
            if (_file is null) { await Say("404 Not Found\r\nContent-Length: 0"); return; }
            if (!request.Contains("/elsewhere")) { await Say("302 Found\r\nLocation: /elsewhere\r\nContent-Length: 0"); return; }
            int turn = Interlocked.Increment(ref _served), from = 0, to = _file.Length - 1;
            var part = Regex.Match(range, @"bytes=(\d+)-(\d+)");
            if (Parts && part.Success) { from = int.Parse(part.Groups[1].Value); to = int.Parse(part.Groups[2].Value); }
            await Say(Parts && part.Success ? $"206 Partial Content\r\nContent-Range: bytes {from}-{to}/{_file.Length}\r\nContent-Length: {to - from + 1}" : $"200 OK\r\nContent-Length: {_file.Length}");
            if (to == from) { await s.WriteAsync(_file.AsMemory(from, 1)); return; }
            int now = Interlocked.Increment(ref _now);
            lock (_door) MostAtOnce = Math.Max(MostAtOnce, now);
            try
            {
                if (Trouble && turn == 5) { await Task.Delay(2000); return; }
                bool breaks = Trouble && (Parts ? turn % 3 == 0 : turn < 4);
                int length = breaks ? (to - from + 1) / 2 : to - from + 1;
                await Task.Delay(20);
                await s.WriteAsync(_file.AsMemory(from, length));
                Interlocked.Add(ref Sent, length);
                if (breaks) Interlocked.Increment(ref Broken);
            }
            finally { Interlocked.Decrement(ref _now); }
        }
        catch (IOException) { /* the guest has left */ }
    }
    public void Dispose() => _door.Stop();
}
