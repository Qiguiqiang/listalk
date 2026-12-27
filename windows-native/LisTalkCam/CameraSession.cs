using System.Net;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using SkiaSharp;

namespace LisTalkCam;

public sealed partial class BridgeEngine
{
    private volatile IPEndPoint? _confirmedCameraPeer, _cameraEndpoint;
    private volatile string _cameraRequest="", _cameraPhoneId="", _confirmedCameraPhoneId="";
    private volatile string _cameraConfigIdentity="";
    private readonly ConcurrentQueue<(string Request,byte[] Payload,long AtMs)> _cameraQueue=new();
    private long _cameraAskedMs, _cameraRenewedMs, _cameraFpsMark, _cameraOnMs;
    private volatile bool _cameraFromPhone;
    private volatile Func<string>? _cameraNote; // a recipe, not a text: it follows a language switch

    public bool CameraRequested=>_cameraRequest.Length!=0;
    /// <summary>Pictures are arriving.</summary>
    public bool CameraLive { get { lock(_frameLock) return VideoStreaming && _latestFrame!=null; } }
    /// <summary>Pictures in the last second.</summary>
    public int CameraFps {get;private set;}
    /// <summary>What is going on, or why the camera last went off. Empty when there is nothing to say.</summary>
    public string CameraStatus =>
        !CameraRequested ? _cameraNote?.Invoke() ?? "" :
        CameraLive ? "" :
        VideoStreaming && NowMs()-_cameraOnMs>6000 ? Loc.T("手机的摄像头已经打开，但画面传不过来。让手机离路由器近一点，或者换个 Wi-Fi 试试","The phone's camera is on, but its picture does not get through. Move the phone closer to the router, or try another Wi-Fi") :
        VideoStreaming || _cameraFromPhone ? Loc.T("手机正在打开摄像头…","The phone is opening its camera…") :
        Loc.T("请在手机上点「允许」。没看到提示的话，先在手机上打开听说看","Tap Allow on the phone. If nothing shows up there, open LisTalkCam on it first");
    /// <summary>The camera was switched on at the phone.</summary>
    public event Action? CameraOffered;

    public bool StartVideo()
    {
        var ep=_confirmedCameraPeer;
        if(!Connected || ep==null || !ep.Equals(Peer) || !PhoneVideoCapable) {
            _cameraNote=()=>Loc.T("请先连接手机，并把手机上的听说看更新到最新版","Connect a phone with the latest LisTalkCam first"); return false;
        }
        if(AwaitingVerify){ _cameraNote=()=>Loc.T("请先核对验证码","Compare the codes first"); return false; }
        StopVideo();
        _cameraPhoneId=_confirmedCameraPhoneId; _cameraEndpoint=ep; _cameraAskedMs=NowMs();
        _cameraRequest=Guid.NewGuid().ToString("N");
        return RenewVideoRequest();
    }

    /// <summary>Once a second: keep the request alive, and give up when nobody answers it.</summary>
    private void TickCamera()
    {
        CameraFps=(int)(VideoFramesDecoded-_cameraFpsMark); _cameraFpsMark=VideoFramesDecoded;
        if(!CameraRequested) return;
        if(!VideoStreaming && NowMs()-_cameraAskedMs>60_000)
            EndCamera(()=>Loc.T("手机一直没有回应，已取消","The phone did not answer, so the request was cancelled"));
        else if(NowMs()-_cameraRenewedMs>=2000) RenewVideoRequest();
    }
    private void EndCamera(Func<string> why){ StopVideo(); _cameraNote=why; StateChanged?.Invoke(); }

    private bool CameraPeerMatches(IPEndPoint ep)=>Connected && CameraRequested && ep.Equals(Peer) && ep.Equals(_cameraEndpoint) && ep.Equals(_confirmedCameraPeer) && _cameraPhoneId==_confirmedCameraPhoneId;
    public bool RenewVideoRequest()
    {
        var ep=_cameraEndpoint;
        if(ep==null || !CameraPeerMatches(ep)){ StopVideo(); return false; }
        _cameraRenewedMs=NowMs();
        return Send(Protocol.TypeVideoCtrl,JsonBytes(new {action="request",request=_cameraRequest}),0,0,RateCode,ep);
    }
    public void StopVideo()
    {
        var ep=_cameraEndpoint; var id=_cameraRequest;
        lock(_frameLock) {
            _cameraRequest=""; _cameraEndpoint=null; _cameraConfigIdentity="";
            CurrentVideoConfig=null; VideoStreaming=false; _latestFrame=null;
        }
        _cameraFromPhone=false; _cameraNote=null;
        if(ep!=null && id.Length!=0)
            Send(Protocol.TypeVideoCtrl,JsonBytes(new {action="stop",request=id}),0,0,RateCode,ep);
        DesktopCamera?.Stop();
        while(_cameraQueue.TryDequeue(out _)){}
    }
    private void HandleCameraControl(byte[] payload,IPEndPoint addr){
        var o=ParseJson(payload); var action=Str(o,"action");
        if(action=="offer"){ AcceptCameraOffer(addr); return; }
        if(action!="state" || !CameraPeerMatches(addr) || Str(o,"request")!=_cameraRequest) return;
        if(o.TryGetValue("streaming",out var el) && el.ValueKind==JsonValueKind.True) return;
        var reason=Str(o,"reason");
        if(reason!="awaiting_phone_approval") EndCamera(()=>CameraEndText(reason));
    }
    /// <summary>The camera was switched on at the phone. Our request is the answer to
    /// that tap; the phone opens its camera for it without asking a second time.</summary>
    private void AcceptCameraOffer(IPEndPoint addr){
        if(!Connected || !PhoneVideoCapable || !addr.Equals(Peer) || !addr.Equals(_confirmedCameraPeer)) return;
        if(CameraRequested){ RenewVideoRequest(); return; } // the offer repeats until the phone sees a request
        if(!StartVideo()) return;
        _cameraFromPhone=true;
        EmitLog(Loc.T($"[摄像头] {PeerName} 在手机上打开了摄像头", $"[Camera] Switched on at {PeerName}"));
        CameraOffered?.Invoke(); StateChanged?.Invoke();
    }
    private static string CameraEndText(string reason)=>reason switch {
        "" => Loc.T("手机上关闭了摄像头","The camera was switched off on the phone"),
        "declined" => Loc.T("手机上选择了拒绝","Not allowed on the phone"),
        "no_permission" => Loc.T("手机没有给听说看相机权限","LisTalkCam has no camera permission on the phone"),
        "left_app" => Loc.T("手机离开了听说看，摄像头已自动关闭","The phone left LisTalkCam, so its camera went off"),
        "moved" => Loc.T("手机改为共享给另一台电脑","The phone is now sharing with another PC"),
        "camera_in_use" => Loc.T("手机的摄像头正被其他应用占用","Another app is using the phone camera"),
        "no_camera" => Loc.T("这台手机没有可用的摄像头","This phone has no usable camera"),
        "camera_error" => Loc.T("手机的摄像头打开失败，请再试一次","The phone could not open its camera. Try again"),
        // The phone adds the cause after a colon.
        _ => Loc.F("手机的摄像头打开失败，请再试一次（{0}）","The phone could not open its camera. Try again ({0})",reason.Replace("camera_error: ","")),
    };
    private void AcceptCameraConfig(byte[] payload){
        var o=ParseJson(payload); var id=Str(o,"request"); var generation=Str(o,"streamId");
        int N(string k)=>o.TryGetValue(k,out var el) && el.ValueKind==JsonValueKind.Number && el.TryGetInt32(out int v)?v:0;
        int w=N("width"),h=N("height"),fps=N("fps"),rot=N("rotation");
        if(Str(o,"codec")!="mjpeg" || !Guid.TryParse(generation,out _) || w is <160 or >1280 || h is <120 or >960 || fps is <1 or >30 || rot is not (0 or 90 or 180 or 270))return;
        lock(_frameLock){
            if(id.Length==0 || id!=_cameraRequest || _cameraConfigIdentity==generation)return;
            CurrentVideoConfig=new VideoStreamConfig(w,h,fps,rot,o.TryGetValue("mirrored",out var m)&&m.ValueKind==JsonValueKind.True,Str(o,"lensFacing"),null);
            _cameraConfigIdentity=generation;
            if(!VideoStreaming) _cameraOnMs=NowMs();
            VideoStreaming=true;
        }
        StateChanged?.Invoke();
    }
    private void AcceptCameraPacket(byte[] pkt){
        var id=_cameraRequest;
        if(id.Length!=32||!VideoStreaming||pkt.Length is <43 or >1450||!pkt.AsSpan(0,32).SequenceEqual(Encoding.ASCII.GetBytes(id)) || _cameraQueue.Count>=600)return;
        _cameraQueue.Enqueue((id,pkt[32..],NowMs())); Interlocked.Increment(ref _videoPacketsReceived);
    }
    private void VideoLoop(CancellationToken ct){
        var reasm=new VideoReassembler(maxBytes:250000);
        string session="", told=""; int dropped=0, done=-1, lost=0;
        while(!ct.IsCancellationRequested && Running){
            var id=_cameraRequest; var config=CurrentVideoConfig;
            var generation=id+_cameraConfigIdentity;
            if(session!=generation){ reasm.Reset(); dropped=0; done=-1; session=generation; }
            if(told!=id){ told=id; lost=0; }
            bool work=false;
            if(_cameraQueue.TryDequeue(out var msg)){
                work=true;
                if(msg.Request==id && config!=null && VideoPackets.TryParseFrag(msg.Payload,out var f,out var d) && f.Codec==1
                    && reasm.Offer(f.FrameId,f.FragIndex,f.FragCount,d,msg.AtMs) is { } jpeg) PublishCameraFrame(id,config,jpeg);
            }
            else reasm.Expire(NowMs());
            VideoFramesDropped+=reasm.DroppedFrames-dropped; lost+=reasm.DroppedFrames-dropped; dropped=reasm.DroppedFrames;
            // The phone sends no more than what gets through: tell it how far this end has come.
            if(reasm.Done!=done){
                done=reasm.Done;
                if(id.Length!=0 && done>=0 && _cameraEndpoint is { } phone)
                    Send(Protocol.TypeVideoCtrl,JsonBytes(new {action="got",request=id,picture=done,lost,tookMs=reasm.TookMs}),0,0,RateCode,phone);
            }
            if(!work)ct.WaitHandle.WaitOne(5);
        }
    }
    private void PublishCameraFrame(string id,VideoStreamConfig c,byte[] jpeg){
        VideoAccessUnits++;
        var pixels=DecodeCameraJpeg(jpeg,c.Width,c.Height); if(pixels==null){VideoFramesDropped++;return;}
        lock(_frameLock){
            if(!VideoStreaming||id!=_cameraRequest||CurrentVideoConfig!=c)return;
            _latestFrame=pixels; _latestFrameW=c.Width; _latestFrameH=c.Height; _latestFrameIndex=++_videoFrameSeq;
        }
        VideoFramesDecoded++;
        DesktopCamera?.Publish(pixels,c.Width,c.Height,c);
        VideoFrameArrived?.Invoke();
    }
    internal static byte[]? DecodeCameraJpeg(byte[] bytes,int w,int h){
        if(w is <160 or >1280 || h is <120 or >960 || bytes.Length is <4 or >250000)return null;
        try {
            using var data=SKData.CreateCopy(bytes); using var codec=SKCodec.Create(data);
            if(codec==null || codec.EncodedFormat!=SKEncodedImageFormat.Jpeg || codec.Info.Width!=w||codec.Info.Height!=h)return null;
            using var bmp=new SKBitmap(new SKImageInfo(w,h,SKColorType.Bgra8888,SKAlphaType.Opaque));
            if(codec.GetPixels(bmp.Info,bmp.GetPixels())!=SKCodecResult.Success) return null;
            return bmp.Bytes;
        } catch(Exception){return null;}
    }
}
