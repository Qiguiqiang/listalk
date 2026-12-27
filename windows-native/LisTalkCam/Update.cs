using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;

namespace LisTalkCam;

/// <summary>
/// Looks for a newer version. The phone and the PC are published together under one version number
/// and read the same small file. Only the version, the checksums and the notes come from it: the
/// addresses are put together here, so the file cannot point anywhere else.
/// </summary>
public static partial class UpdateChecker
{
#if LOCAL_FEED // to try an update out before it is published: dotnet publish -p:DefineConstants=LOCAL_FEED
    private const string Manifest = "http://127.0.0.1:47740/update-v3.json", SpareManifest = Manifest;
    private const string Releases = "http://127.0.0.1:47740/";
#else
    private const string Manifest = "https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update-v3.json";
    private const string SpareManifest = "https://api.github.com/repos/Qiguiqiang/listalk/contents/update-v3.json";
    private const string Releases = "https://github.com/Qiguiqiang/listalk/releases/";
#endif
    /// <summary>Where to look, in this order. The second address is the same file from GitHub's API, for when the first
    /// is busy or cannot be reached.</summary>
    public static readonly string[] Manifests = [Manifest, SpareManifest, Manifest];
    public static string CurrentVersion => Protocol.AppVersion;

    public static string ReleasePage(string version) => $"{Releases}tag/v{version}";
    public static string AndroidPackage(string version) => $"{Releases}download/v{version}/LisTalkCam-{version}-Android.apk";
    public static string WindowsSetup(string version) => $"{Releases}download/v{version}/LisTalkCam-{version}-Windows-Setup.exe";

    [GeneratedRegex(@"^\d{1,4}\.\d{1,4}\.\d{1,4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();
    [GeneratedRegex(@"^[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Checksum();

    // Startup is delayed but controls must be touched on the UI dispatcher.
    // The network request itself is awaited asynchronously; it does not block the window.
    public static void ScheduleStartupCheck(Func<bool> enabled, Func<Task> check, TimeSpan delay) =>
        DispatcherTimer.RunOnce(() => { if (enabled()) _ = check(); }, delay);

    /// <param name="WindowsSha256">Of the Setup for this PC. Empty if the file names none: then there is only the
    /// download page.</param>
    public sealed record UpdateInfo(string Version, string NotesZh, string NotesEn, string WindowsSha256)
    {
        public string Notes => Loc.T(NotesZh, NotesEn);
        public bool CanInstall => WindowsSha256.Length > 0;
    }

    private static UpdateInfo? Parse(string json)
    {
        static string Str(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            string version = Str(doc.RootElement, "version");
            if (!VersionNumber().IsMatch(version)) return null;
            doc.RootElement.TryGetProperty("notes", out var notes);
            string sha256 = Str(doc.RootElement, "windowsSha256");
            return new UpdateInfo(version, Str(notes, "zh"), Str(notes, "en"), Checksum().IsMatch(sha256) ? sha256 : "");
        }
        catch (JsonException) { return null; }
    }

    /// <summary>What a check came to. It never throws and is never silent: the window shows exactly
    /// one of "up to date", "version x.y.z is available" and "the check failed, because …".</summary>
    public sealed record FetchReport(string Url, int? HttpStatus, UpdateInfo? Latest, string? Error)
    {
        /// <summary>One line for the log.</summary>
        public string Summary => Error is not null
            ? Loc.F("GET {0} → 失败：{1}", "GET {0} → failed: {1}", Url, Error)
            : Loc.F("GET {0} → HTTP {1} · 最新版本 {2}", "GET {0} → HTTP {1} · latest version {2}", Url, HttpStatus, Latest?.Version);
    }

    /// <summary>The file from the first address that has it, or else what the first one said.</summary>
    public static async Task<FetchReport> FetchReportAsync(string[] manifestUrls, CancellationToken cancellation = default)
    {
        FetchReport? failed = null;
        foreach (string url in manifestUrls)
        {
            var report = await AskAsync(url, cancellation);
            if (report.Latest is not null) return report;
            failed ??= report;
        }
        return failed!;
    }

    private static async Task<FetchReport> AskAsync(string manifestUrl, CancellationToken cancellation)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LisTalkCam-Windows/" + CurrentVersion);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.raw+json"); // else the API wraps the file up
            using var resp = await http.GetAsync(manifestUrl, cancellation);
            int code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
                return new FetchReport(manifestUrl, code, null, Loc.F("服务器返回 HTTP {0}", "Server returned HTTP {0}", code));
            var latest = Parse(await resp.Content.ReadAsStringAsync(cancellation));
            return new FetchReport(manifestUrl, code, latest, latest is null ? Loc.Tr("更新信息无法识别") : null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new FetchReport(manifestUrl, null, null, Loc.F("网络不可达：{0}", "Network unreachable: {0}", ex.Message));
        }
    }

    public static bool IsNewerThan(string remoteVersion, string baseline) =>
        Version.TryParse(remoteVersion, out var rv) &&
        Version.TryParse(baseline, out var cv) &&
        rv > cv;

    public static bool IsNewer(string remoteVersion) => IsNewerThan(remoteVersion, CurrentVersion);
}

/// <summary>Gets the Setup of a new version, checks it and hands over to it.</summary>
public static class UpdateInstaller
{
    private const int PartSize = 512 * 1024, Connections = 12, Tries = 40;
    /// <summary>How long to wait for the next bytes, and before asking again. Checks make it shorter.</summary>
    public static TimeSpan Patience = TimeSpan.FromSeconds(15), Pause = TimeSpan.FromSeconds(1);

    private static string Folder => Path.Combine(AppConfig.DirPath, "update");

    public sealed class Progress
    {
        internal long Got;
        public long Done => Interlocked.Read(ref Got);
        /// <summary>0 until the server has said it.</summary>
        public long Size { get; internal set; }
    }

    /// <summary>In small parts, many at a time, each of them continued where it broke off: from some places one
    /// connection to GitHub carries only a few KB a second, and not for long. What comes out is the published file,
    /// byte for byte.</summary>
    public static async Task<string> DownloadAsync(string url, string sha256, Progress progress, CancellationToken cancel)
    {
        Uri start = new(url), from = start; // GitHub passes on to another address, which is good for some minutes
        string file = Path.Combine(Folder, Path.GetFileName(start.LocalPath)), unfinished = file + ".part";
        Directory.CreateDirectory(Folder);
        if (File.Exists(file) && await IsPublishedAsync(file, sha256, cancel)) return file; // from an earlier try

        using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = Patience }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LisTalkCam-Windows/" + UpdateChecker.CurrentVersion);

        async Task<HttpResponseMessage> Ask(RangeHeaderValue? range, CancellationToken quiet)
        {
            using var ask = new HttpRequestMessage(HttpMethod.Get, from);
            ask.Headers.Range = range;
            var answer = await http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, quiet);
            from = answer.IsSuccessStatusCode ? answer.RequestMessage!.RequestUri! : start;
            return answer.EnsureSuccessStatusCode();
        }
        static async Task Insist(Func<CancellationTokenSource, Task> attempt, CancellationToken stop)
        {
            for (int tries = 1; ; tries++)
            {
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop);
                quiet.CancelAfter(Patience);
                try { await attempt(quiet); return; }
                catch (Exception ex) when (!stop.IsCancellationRequested && tries < Tries && !IsFinal(ex)) { await Task.Delay(Pause, stop); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(Loc.T("服务器一直没有回应", "The server does not answer")); }
            }
        }

        bool inParts = false;
        await Insist(async quiet =>
        {
            using var answer = await Ask(new RangeHeaderValue(0, 0), quiet.Token);
            inParts = answer.StatusCode == HttpStatusCode.PartialContent;
            progress.Size = (inParts ? answer.Content.Headers.ContentRange?.Length : answer.Content.Headers.ContentLength)
                ?? throw new InvalidDataException(Loc.T("服务器没有说明文件大小", "The server does not say how large the file is"));
        }, cancel);

        long size = progress.Size, partSize = inParts ? PartSize : Math.Max(size, 1);
        using (var to = File.OpenHandle(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous))
            await Parallel.ForEachAsync(Enumerable.Range(0, (int)((size + partSize - 1) / partSize)),
                new ParallelOptions { MaxDegreeOfParallelism = Connections, CancellationToken = cancel }, async (number, stop) =>
            {
                long first = number * partSize, end = Math.Min(first + partSize, size), at = first;
                await Insist(async quiet =>
                {
                    if (!inParts) { Interlocked.Add(ref progress.Got, first - at); at = first; } // all over again
                    using var answer = await Ask(inParts ? new RangeHeaderValue(at, end - 1) : null, quiet.Token);
                    if (inParts && answer.StatusCode != HttpStatusCode.PartialContent) throw new IOException("no part");
                    await using var body = await answer.Content.ReadAsStreamAsync(quiet.Token);
                    var buffer = new byte[64 * 1024];
                    while (at < end)
                    {
                        int n = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - at)), quiet.Token);
                        if (n == 0) throw new EndOfStreamException();
                        await RandomAccess.WriteAsync(to, buffer.AsMemory(0, n), at, stop);
                        at += n;
                        Interlocked.Add(ref progress.Got, n);
                        quiet.CancelAfter(Patience);
                    }
                }, stop);
            });

        if (!await IsPublishedAsync(unfinished, sha256, cancel))
            throw new InvalidDataException(Loc.T("下载到的文件和发布的不一致，没有安装", "The downloaded file is not the published one, so it was not installed"));
        File.Move(unfinished, file, overwrite: true);
        return file;
    }

    /// <summary>Asking again does not help: there is no such file, or no room for it.</summary>
    private static bool IsFinal(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound } or InvalidDataException || ex.HResult == unchecked((int)0x80070070);

    private static async Task<bool> IsPublishedAsync(string file, string sha256, CancellationToken cancel)
    {
        await using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, cancel)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Starts the Setup. As soon as it is ready it asks this program to quit (see Program.OnAskedToQuit), and in
    /// the end it opens the new version. So this returns only if nothing came of it, with the exit code.</summary>
    public static async Task<int> InstallAsync(string setup)
    {
        var start = new ProcessStartInfo(setup) { UseShellExecute = false };
        foreach (var arg in new[] { "/SILENT", "/NOCANCEL", "/RELAUNCH=" + Environment.ProcessPath }) start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!;
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    /// <summary>After the start: what an update has left here is no longer needed.</summary>
    public static void Tidy()
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var setup in Directory.GetFiles(Folder, "LisTalkCam-*-Windows-Setup.exe*"))
            try { File.Delete(setup); } catch (Exception) { /* it is still closing; the next start tries again */ }
    }
}
