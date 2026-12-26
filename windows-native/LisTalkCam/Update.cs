using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;

namespace LisTalkCam;

/// <summary>
/// Looks for a newer version. The phone and the PC are published together under one version number
/// and read the same small file. This end says what it found and opens the download page: the app
/// is a folder the user unpacked, so there is nothing to install.
/// </summary>
public static partial class UpdateChecker
{
    public const string UpdateManifestUrl = "https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update-v3.json";
    private const string Releases = "https://github.com/Qiguiqiang/listalk/releases/";
    public static string CurrentVersion => Protocol.AppVersion;

    // Addresses are put together here from the version number, never taken from the file.
    public static string ReleasePage(string version) => $"{Releases}tag/v{version}";
    public static string AndroidPackage(string version) => $"{Releases}download/v{version}/LisTalkCam-{version}-Android.apk";

    [GeneratedRegex(@"^\d{1,4}\.\d{1,4}\.\d{1,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    // Startup is delayed but controls must be touched on the UI dispatcher.
    // The network request itself is awaited asynchronously; it does not block the window.
    public static void ScheduleStartupCheck(Func<bool> enabled, Func<Task> check, TimeSpan delay) =>
        DispatcherTimer.RunOnce(() => { if (enabled()) _ = check(); }, delay);

    public sealed record UpdateInfo(string Version, string NotesZh, string NotesEn)
    {
        public string Notes => Loc.T(NotesZh, NotesEn);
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
            return new UpdateInfo(version, Str(notes, "zh"), Str(notes, "en"));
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

    public static async Task<FetchReport> FetchReportAsync(string manifestUrl, CancellationToken cancellation = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LisTalkCam-Windows/" + CurrentVersion);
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
