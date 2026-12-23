using System.Diagnostics;
using Microsoft.Win32;

namespace AirBridge;

/// <summary>Optional x64 DirectShow output in the same desktop user's session.
/// Consumers can never turn on a phone; only an active preview + user click start publication.</summary>
public sealed class DesktopCameraOutput : IDisposable
{
    private readonly BridgeEngine _engine;
    private readonly object _sync=new();
    private VirtualCameraChannel? _channel;
    private long _published=-1;
    public const string ComponentName="LisTalk.DirectShowCamera.dll";
    private static readonly object ProbeLock=new();
    private static long _nextProbe;
    private static bool _installed;
    // Never gate revocation on prerequisites for starting a new publication.
    internal static bool CanToggle(bool active,bool componentInstalled,bool hasLivePreview)
        => active || (componentInstalled && hasLivePreview);
    public static bool InstalledFiles {
        get {
            if(!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return false;
            lock(ProbeLock) {
                var now=Environment.TickCount64;
                if(now<_nextProbe)return _installed;
                _nextProbe=now+2000;
                try {
                    using var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\CLSID\{6498238A-A223-4EC8-B925-113AF8C52B32}\InprocServer32");
                    var dll=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"LisTalk","Camera",ComponentName);
                    _installed=string.Equals(key?.GetValue(null) as string,dll,StringComparison.OrdinalIgnoreCase) && File.Exists(dll);
                }catch{_installed=false;}
                return _installed;
            }
        }
    }
    public string? Error {get;private set;}
    public bool Active { get { lock(_sync) return _channel!=null; } }
    public DesktopCameraOutput(BridgeEngine engine)=>_engine=engine;
    public bool Start()
    {
        lock(_sync){
            if(_channel!=null)return true;
            if(!_engine.VideoStreaming||!_engine.CameraRequested||
                !_engine.TryGetLatestVideoFrame(-1,out _,out _,out _,out _)){
                Error=Loc.T("先在手机确认共享，等预览出现后再启用。","Approve sharing on the phone and wait for a live preview.");return false;
            }
            if(!InstalledFiles){Error=Loc.T("未安装可选桌面摄像头组件。","The optional desktop camera component is not installed.");return false;}
            try{
                var ch=new VirtualCameraChannel();
                if(!ch.Open(desktopOnly:true)){Error=ch.LastError;ch.Dispose();return false;}
                _published=-1;_channel=ch;Error=null;
                _engine.VideoFrameArrived+=OnFrame;
                // Do not republish the cached preview as fresh. Wait for next decoded frame.
                return true;
            }catch(Exception ex){Error=ex.Message;return false;}
        }
    }
    private void OnFrame(){
        lock(_sync){
            var ch=_channel;var c=_engine.CurrentVideoConfig;if(ch==null||c==null||!_engine.VideoStreaming)return;
            if(!_engine.TryGetLatestVideoFrame(_published,out var bytes,out var w,out var h,out var seq)||bytes==null)return;
            var t=Stopwatch.GetTimestamp();long us=t/Stopwatch.Frequency*1000000L+(t%Stopwatch.Frequency)*1000000L/Stopwatch.Frequency;
            ch.Publish(bytes,w,h,c.Fps,c.Rotation,c.Mirrored,us);_published=seq;
        }
    }
    public void Stop(){lock(_sync){ _engine.VideoFrameArrived-=OnFrame;_channel?.SetActive(false);_channel?.Dispose();_channel=null;}}
    public void Dispose()=>Stop();
}
