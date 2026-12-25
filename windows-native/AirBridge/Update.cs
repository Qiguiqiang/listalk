using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Threading;

namespace AirBridge;

/// <summary>
/// Online update (v2 requirement). The app checks a fixed update manifest on
/// startup (background, non-blocking) and via 设置 → 检查更新：
///   GET {UpdateManifestUrl} -> { "windows": { "version", "url", "sha256", "notes" } }
/// If the manifest version is newer than CurrentVersion, the user sees the
/// release notes; on confirm the NSIS installer is downloaded to %TEMP%, its
/// SHA-256 is verified against the manifest, and ONLY a verified file is
/// launched (it upgrades in place); the app then exits. A hash mismatch
/// aborts with an error dialog and the downloaded file is deleted — an
/// unverified file is never executed.
/// </summary>
public static class UpdateChecker
{
#if !LISTALK_PORTABLE_PREVIEW
    public const string UpdateManifestUrl = "https://raw.githubusercontent.com/Qiguiqiang/listalk/main/update.json";
    public const string CurrentVersion = "2.3.2";
#else
    public const string UpdateManifestUrl = ""; // Offline preview: never read the installer/update feed.
    public const string CurrentVersion = "3.0.0";
#endif

    // Startup is delayed but controls must be touched on the UI dispatcher.
    // The network request itself is awaited asynchronously; it does not block the window.
    public static void ScheduleStartupCheck(Func<bool> enabled, Func<Task> check, TimeSpan delay) =>
        DispatcherTimer.RunOnce(() => { if (enabled()) _ = check(); }, delay);

    public sealed record UpdateInfo(string Version, string Url, string Sha256, string Notes);
    public sealed record ManifestInfo(UpdateInfo? Windows, UpdateInfo? Android);

    private static UpdateInfo? ParseEntry(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var w)) return null;
        string version = w.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
        string url = w.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        string sha = w.TryGetProperty("sha256", out var s) ? s.GetString() ?? "" : "";
        string notes = w.TryGetProperty("notes", out var n) ? n.GetString() ?? "" : "";
        if (version.Length == 0 || url.Length == 0) return null;
        return new UpdateInfo(version, url, sha, notes);
    }

    /// <summary>Fetches the manifest and parses BOTH the "windows" and the "android" entries.</summary>
    public static async Task<ManifestInfo?> FetchAsync(string manifestUrl)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AirBridge/2.3.2");
        string json = await http.GetStringAsync(manifestUrl);
        using var doc = JsonDocument.Parse(json);
        return new ManifestInfo(ParseEntry(doc.RootElement, "windows"), ParseEntry(doc.RootElement, "android"));
    }

    /// <summary>
    /// Full check report (v2.2 defect B): never throws, never silent —
    /// returns the URL tried, the HTTP status, the parsed manifest, and a
    /// plain-language error. The UI renders exactly one outcome from it:
    /// 已是最新版本 / 发现新版本 x.y.z / 检查失败：&lt;reason&gt;.
    /// </summary>
    public sealed record FetchReport(string Url, int? HttpStatus, ManifestInfo? Manifest, string? Error)
    {
        /// <summary>One-line diagnostics summary (URL + HTTP status + manifest versions).</summary>
        public string Summary => Error is not null
            ? Loc.F("GET {0} → 失败：{1}", "GET {0} → failed: {1}", Url, Error)
            : Loc.F("GET {0} → HTTP {1} · windows={2} · android={3}", "GET {0} → HTTP {1} · windows={2} · android={3}", Url, HttpStatus, Manifest?.Windows?.Version ?? Loc.T("无", "none"), Manifest?.Android?.Version ?? Loc.T("无", "none"));
    }

    public static async Task<FetchReport> FetchReportAsync(string manifestUrl, CancellationToken cancellation = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AirBridge/2.3.2");
            using var resp = await http.GetAsync(manifestUrl, cancellation);
            int code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
                return new FetchReport(manifestUrl, code, null, Loc.F("服务器返回 HTTP {0}", "Server returned HTTP {0}", code));
            string json = await resp.Content.ReadAsStringAsync(cancellation);
            try
            {
                using var doc = JsonDocument.Parse(json);
                var manifest = new ManifestInfo(ParseEntry(doc.RootElement, "windows"), ParseEntry(doc.RootElement, "android"));
                if (manifest.Windows is null && manifest.Android is null)
                    return new FetchReport(manifestUrl, code, null, Loc.Tr("更新清单无效（内容无法解析）"));
                return new FetchReport(manifestUrl, code, manifest, null);
            }
            catch (JsonException)
            {
                return new FetchReport(manifestUrl, code, null, Loc.Tr("更新清单无效（内容无法解析）"));
            }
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

    public static bool IsNewer(string remoteVersion) =>
        Version.TryParse(remoteVersion, out var rv) &&
        Version.TryParse(CurrentVersion, out var cv) &&
        rv > cv;

    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null)
    {
        string dest = Path.Combine(Path.GetTempPath(), $"LisTalk-Setup-{info.Version}.exe");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AirBridge/2.3.2");
        using var resp = await http.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? -1;
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = File.Create(dest);
        var buf = new byte[81920];
        long done = 0; int read;
        while ((read = await src.ReadAsync(buf)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read));
            done += read;
            if (total > 0) progress?.Report(done * 100.0 / total);
        }
        return dest;
    }

    /// <summary>SHA-256 gate. Returns true only when the file hash matches the manifest value.</summary>
    public static async Task<bool> VerifySha256Async(string filePath, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex)) return false;
        await using var fs = File.OpenRead(filePath);
        byte[] hash = await SHA256.HashDataAsync(fs);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }
}
