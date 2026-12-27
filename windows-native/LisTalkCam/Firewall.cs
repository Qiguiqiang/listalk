using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Text.RegularExpressions;

namespace LisTalkCam;

/// <summary>
/// Windows Firewall self-check + one-click repair. Without an inbound rule
/// (a Public-profile network, or Windows' own question was dismissed) the PC
/// can beacon out but never receives a single DISCOVER/HELLO: total, silent
/// discovery failure. The app checks at engine start (read-only netsh); if the
/// rule is missing or disabled, the window says so and RepairAsync() creates it
/// behind ONE UAC prompt.
/// </summary>
public sealed partial class FirewallGuard
{
    public const string RuleName = "LisTalkCam UDP 47731";
    /// <summary>Profiles the rule covers (installer + repair agree).</summary>
    public const string RuleProfiles = "private,domain";

    public enum State { Unknown, Ok, RuleMissing }

    public State CurrentState { get; private set; } = State.Unknown;
    public string Detail { get; private set; } = "";
    /// <summary>True when any connected network is in the Public category
    /// (null = could not determine — never guessed).</summary>
    public bool? ActiveProfileIsPublic { get; private set; }
    public DateTime CheckedAtUtc { get; private set; }

    /// <summary>Read-only check: does an enabled inbound allow rule for
    /// UDP 47731 exist under our name? Never throws.</summary>
    public async Task<State> CheckAsync()
    {
        try
        {
            ActiveProfileIsPublic = DetectPublicProfile();
            string output = await RunNetshAsync($"advfirewall firewall show rule name=\"{RuleName}\" verbose");
            bool present = output.Contains(RuleName) || output.Contains(Protocol.Port.ToString());
            if (!present)
            {
                CurrentState = State.RuleMissing;
                Detail = Loc.T("没有这条规则", "no such rule");
            }
            else if (ProgramMoved(output))
            {
                CurrentState = State.RuleMissing;
                Detail = Loc.T("规则属于另一个位置的听说看", "the rule is for a LisTalkCam in another folder");
            }
            else
            {
                var m = Regex.Match(output, @"(?im)^\s*(Enabled|已启用)\s*[:：]\s*(Yes|No|是|否)");
                if (m.Success && (m.Groups[2].Value == "No" || m.Groups[2].Value == "否"))
                {
                    CurrentState = State.RuleMissing;
                    Detail = Loc.T("规则被停用", "the rule is disabled");
                }
                else
                {
                    CurrentState = State.Ok;
                    Detail = "";
                }
            }
        }
        catch (Exception ex)
        {
            CurrentState = State.Unknown;
            Detail = ex.Message;
        }
        CheckedAtUtc = DateTime.UtcNow;
        return CurrentState;
    }

    /// <summary>One-click elevated repair: a single UAC prompt runs one
    /// PowerShell (EncodedCommand — no quoting pitfalls with the CJK
    /// rule name) that deletes any stale rule and adds the correct one,
    /// then the state is re-checked. False = declined/failed; the state
    /// and Detail say which, nothing is hidden.</summary>
    public async Task<bool> RepairAsync()
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            string program = $"program='{exe.Replace("'", "''")}'";
            string add = $"netsh advfirewall firewall add rule name='{RuleName}' dir=in action=allow " +
                $"protocol=UDP localport={Protocol.Port} {program} enable=yes";
            // Dismissing Windows' own question leaves a block rule for this program, and that beats
            // every allow rule. On a public network only private, VPN and mesh addresses get in.
            string script =
                $"netsh advfirewall firewall delete rule name='{RuleName}' | Out-Null; " +
                $"netsh advfirewall firewall delete rule name=all dir=in {program} | Out-Null; " +
                $"{add} profile={RuleProfiles}; " +
                $"{add} profile=public remoteip=LocalSubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,100.64.0.0/10";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo("powershell",
                $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}")
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p is null) { Detail = Loc.T("没能启动", "could not start"); return false; }
            await p.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            // 1223 = the question was answered with no. Either way no rule was changed.
            Detail = ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } ? Loc.T("没有得到管理员同意", "not allowed by an administrator") : ex.Message;
            return false;
        }
        return await CheckAsync() == State.Ok;
    }

    /// <summary>The app's folder can be moved; a rule for its old place does nothing. A path that
    /// netsh prints in another code page cannot be compared and counts as unmoved.</summary>
    private static bool ProgramMoved(string output)
    {
        string exe = Environment.ProcessPath ?? "";
        return exe.Length != 0 && exe.All(char.IsAscii)
            && !output.Contains(exe, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>For the uninstaller, like RemoveRules. netsh finds nothing: it returns 1.</summary>
    public static bool HasRule() => Netsh($"show rule name=\"{RuleName}\"") == 0;

    /// <summary>The rule of this app, and those Windows has made for it when it asked by itself. Needs an administrator.</summary>
    public static void RemoveRules()
    {
        Netsh($"delete rule name=\"{RuleName}\"");
        Netsh($"delete rule name=all dir=in program=\"{Environment.ProcessPath}\"");
    }

    private static int Netsh(string what)
    {
        using var p = Process.Start(new ProcessStartInfo("netsh", "advfirewall firewall " + what) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    private static async Task<string> RunNetshAsync(string args)
    {
        var psi = new ProcessStartInfo("netsh", args)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        string output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return output;
    }

    /// <summary>netfw.h, as far as it is needed here: the first call of its own comes after the four of IDispatch.</summary>
    [GeneratedComInterface, Guid("98325047-C671-4174-8D81-DEFCD3F03186")]
    internal partial interface INetFwPolicy2
    {
        void GetTypeInfoCount();
        void GetTypeInfo();
        void GetIDsOfNames();
        void Invoke();
        int CurrentProfileTypes();
    }
    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid what, nint outer, uint where, in Guid interfaceId, out INetFwPolicy2 policy);

    /// <summary>Active firewall profile types (NET_FW_PROFILE2_PUBLIC = 4). Best-effort: any failure → null.</summary>
    private static bool? DetectPublicProfile()
    {
        try
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(new("E2B3C97F-6AE1-41AC-817A-F6F92166D7DD"), 0, 1 /* in this process */, typeof(INetFwPolicy2).GUID, out var policy));
            return (policy.CurrentProfileTypes() & 4) != 0;
        }
        catch { return null; }
    }
}
