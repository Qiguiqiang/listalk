using System.Net;
using System.Net.Sockets;
using System.Text;
using LisTalkCam;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

// Headless Avalonia + local fixtures only: no bridge, LAN discovery, system audio or release upload.
AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var status = new TextBlock();
var dispatcher = Dispatcher.UIThread;
static void Check(bool pass, string name) { if (!pass) throw new Exception(name); Console.WriteLine("PASS " + name); }
bool rejected = Task.Run(() => { try { status.Text = "worker"; return false; } catch (InvalidOperationException) { return true; } }).Result;
Check(rejected, "previous thread-pool control write is rejected by Avalonia");

using var server = new TcpListener(IPAddress.Loopback, 0);
server.Start();
string url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/update.json";
Task Serve(string answer) => Task.Run(async () => {
    using var socket = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
    using var s = socket.GetStream();
    using var reader = new StreamReader(s, Encoding.ASCII, leaveOpen: true);
    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
    var body = Encoding.UTF8.GetBytes(answer);
    await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
    await s.WriteAsync(body);
});
UpdateChecker.FetchReport Fetch(string text)
{
    var serving = Serve(text);
    var report = Task.Run(() => UpdateChecker.FetchReportAsync(url)).Result;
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
        var report = await UpdateChecker.FetchReportAsync(url);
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
string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "VERSION"))) root = Path.GetDirectoryName(root) ?? throw new Exception("VERSION not found");
Check(Fetch(File.ReadAllText(Path.Combine(root, "update-v3.json"))) is { Latest: { NotesZh.Length: > 0, NotesEn.Length: > 0 }, Error: null }, "the published file is understood, damaged ones are refused with a reason");
Check(UpdateChecker.ReleasePage("3.2.1") == "https://github.com/Qiguiqiang/listalk/releases/tag/v3.2.1" &&
      UpdateChecker.AndroidPackage("3.2.1") == "https://github.com/Qiguiqiang/listalk/releases/download/v3.2.1/LisTalkCam-3.2.1-Android.apk", "one release holds both packages");
Check(UpdateChecker.CurrentVersion == Protocol.AppVersion && !UpdateChecker.IsNewer(UpdateChecker.CurrentVersion) && UpdateChecker.IsNewerThan("3.2.10", "3.2.9"), "versions compare as numbers");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try { UpdateChecker.FetchReportAsync(url, cancelled.Token).GetAwaiter().GetResult(); throw new Exception("cancel misreported"); }
catch (OperationCanceledException) { Console.WriteLine("PASS cancellation is not reported as a network failure"); }


Check(DeviceRowInteraction.IsCurrent(true, "id1", "id1") && !DeviceRowInteraction.IsCurrent(true, "id1", "id2") &&
      !DeviceRowInteraction.IsCurrent(false, "id1", "id1"), "distinct devices never share the streaming badge");
var pair = new Button();
Loc.ApplySetting("en");
DeviceRowInteraction.ShowPairRequested(pair, TimeSpan.FromMilliseconds(15));
Check(!pair.IsEnabled, "PC-first request prevents immediate double-tap");
using var retryWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
watch.Tick += (_, _) => { if (pair.IsEnabled) retryWait.Cancel(); };
watch.Start(); dispatcher.MainLoop(retryWait.Token); watch.Stop();
Check(pair.IsEnabled && pair.Content as string == "Retry pairing", "unanswered pair request becomes explicitly retryable even when the list never changes");
