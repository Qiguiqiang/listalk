using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LisTalkCam;

/// <summary>
/// Announces this PC by mDNS as "_airbridge._udp" on port 47731, TXT: deviceId, name, os, port, app. Windows answers for
/// us, on every adapter and through a firewall rule of its own. That is all there is to it: phones look for PCs and
/// announce nothing themselves.
/// </summary>
public sealed unsafe partial class MdnsAdvertiser(string deviceId) : IDisposable
{
    public const string ServiceType = "_airbridge._udp"; // from an earlier name; phones look for it

    private Func<string> _status = () => Loc.Tr("未启动");
    public string Status => _status(); // computed: re-renders in the current UI language on every read (board item #2)
    public event Action<string>? Log;

    // DNS_SERVICE_REGISTER_REQUEST (windns.h)
    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public uint Version, Adapter; // 0: all of them
        public nint Service;
        public delegate* unmanaged<uint, nint, nint, void> Done;
        public nint Context, Credentials;
        public int Unicast;
    }
    [LibraryImport("dnsapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint DnsServiceConstructInstance(string service, string host, nint ip4, nint ip6, ushort port, ushort priority, ushort weight, uint count, string[] keys, string[] values);
    [LibraryImport("dnsapi.dll")] private static partial void DnsServiceFreeInstance(nint service);
    [LibraryImport("dnsapi.dll")] private static partial int DnsServiceRegister(Request* request, nint cancel);
    [LibraryImport("dnsapi.dll")] private static partial int DnsServiceDeRegister(Request* request, nint cancel);
    private const int Pending = 9506; // DNS_REQUEST_PENDING: it goes on by itself

    private static MdnsAdvertiser? _asked;
    private Request* _request; // Windows goes on using it, so it stays until this program ends

    public void Start()
    {
        string[] keys = ["deviceId", "name", "os", "port", "app"], values = [deviceId, Environment.MachineName, "Windows", $"{Protocol.Port}", "AirBridge"];
        _request = (Request*)NativeMemory.AllocZeroed((nuint)sizeof(Request));
        _request->Version = 1;
        _request->Service = DnsServiceConstructInstance($"LisTalkCam-{deviceId}.{ServiceType}.local", Environment.MachineName + ".local",
            0, 0, Protocol.Port, 0, 0, (uint)keys.Length, keys, values);
        _request->Done = &Done;
        _asked = this;
        int answer = DnsServiceRegister(_request, 0);
        if (answer != Pending) Tell(answer);
    }

    [UnmanagedCallersOnly]
    private static void Done(uint answer, nint context, nint service)
    {
        if (service != 0) DnsServiceFreeInstance(service);
        _asked?.Tell((int)answer);
    }

    private void Tell(int answer)
    {
        _status = answer == 0 ? () => Loc.F("已广播 {0}（deviceId={1}）", "Broadcasting {0} (deviceId={1})", ServiceType, deviceId)
            : () => Loc.F("启动失败：{0}", "Start failed: {0}", new Win32Exception(answer).Message);
        Log?.Invoke($"[mDNS] {Status}");
    }

    public void Dispose()
    {
        _asked = null;
        if (_request is not null) DnsServiceDeRegister(_request, 0);
    }
}

/// <summary>Start with Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run, value "LisTalkCam".
/// An installed 2.x uses the value "AirBridge", which is left alone.</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LisTalkCam";
    /// <summary>Start without showing the window.</summary>
    public const string TrayArg = "--tray";

    public static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsWindows() || AppConfig.IsTestProfile) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length > 0) key.SetValue(ValueName, $"\"{exe}\" {TrayArg}");
            }
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch { /* registry unavailable — setting stays persisted in settings.json */ }
    }

    public static string? Current()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }
}
