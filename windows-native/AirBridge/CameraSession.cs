using System.Net;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using SkiaSharp;

namespace AirBridge;

public sealed partial class BridgeEngine
{
    private volatile IPEndPoint? _confirmedCameraPeer, _cameraEndpoint;
    private volatile string _cameraRequest="", _cameraPhoneId="", _confirmedCameraPhoneId="";
    private volatile string _cameraConfigIdentity="";
    private readonly ConcurrentQueue<(string Request,byte[] Payload)> _cameraQueue=new();
    public string CameraStatus {get;private set;}="";
    public DesktopCameraOutput? DesktopOutput {get;set;}
    public bool CameraRequested=>_cameraRequest.Length!=0;

    public bool StartVideo(string quality="preview")
    {
        var ep=_confirmedCameraPeer;
        if(!Connected || ep==null || !ep.Equals(Peer) || !PhoneVideoCapable) {
            CameraStatus=Loc.T("请连接支持摄像头共享的新版手机端。","Connect an updated phone that supports camera sharing."); return false;
        }
        StopVideo();
        _cameraPhoneId=_confirmedCameraPhoneId; _cameraEndpoint=ep;
        _cameraRequest=Guid.NewGuid().ToString("N");
        CameraStatus=Loc.T("请在手机点「摄像头」并确认这台电脑。","Tap Camera on the phone and confirm this computer.");
        return RenewVideoRequest();
    }
    private bool CameraPeerMatches(IPEndPoint ep)=>Connected && CameraRequested && ep.Equals(Peer) && ep.Equals(_cameraEndpoint) && ep.Equals(_confirmedCameraPeer) && _cameraPhoneId==_confirmedCameraPhoneId;
    public bool RenewVideoRequest()
    {
        var ep=_cameraEndpoint;
        if(ep==null || !CameraPeerMatches(ep)){ StopVideo(); return false; }
        return Send(Protocol.TypeVideoCtrl,JsonBytes(new {action="request",request=_cameraRequest}),0,0,RateCode,ep);
    }
    public void StopVideo()
    {
        var ep=_cameraEndpoint; var id=_cameraRequest;
        lock(_frameLock) {
            _cameraRequest=""; _cameraEndpoint=null; _cameraConfigIdentity="";
            CurrentVideoConfig=null; VideoStreaming=false; _latestFrame=null;
        }
        if(ep!=null && id.Length!=0)
            Send(Protocol.TypeVideoCtrl,JsonBytes(new {action="stop",request=id}),0,0,RateCode,ep);
        DesktopOutput?.Stop(); VirtualCamera?.Stop();
        while(_cameraQueue.TryDequeue(out _)){}
    }
    private void AcceptCameraState(byte[] payload){
        var o=ParseJson(payload); if(Str(o,"request")!=_cameraRequest || Str(o,"action")!="state") return;
        if(o.TryGetValue("streaming",out var el) && el.ValueKind==JsonValueKind.True) return;
        var reason=Str(o,"reason");
        if(reason=="awaiting_phone_approval")return;
        StopVideo();
        CameraStatus=reason.Length>0?reason:Loc.T("手机已停止共享。","The phone stopped sharing.");
    }
    private void AcceptCameraConfig(byte[] payload){
        var o=ParseJson(payload); var id=Str(o,"request"); var generation=Str(o,"streamId");
        int N(string k)=>o.TryGetValue(k,out var el) && el.ValueKind==JsonValueKind.Number && el.TryGetInt32(out int v)?v:0;
        int w=N("width"),h=N("height"),fps=N("fps"),rot=N("rotation");
        if(Str(o,"codec")!="mjpeg" || !Guid.TryParse(generation,out _) || w is <160 or >1280 || h is <120 or >960 || fps is <1 or >30 || rot is not (0 or 90 or 180 or 270))return;
        lock(_frameLock){
            if(id.Length==0 || id!=_cameraRequest || _cameraConfigIdentity==generation)return;
            CurrentVideoConfig=new VideoStreamConfig(w,h,fps,rot,o.TryGetValue("mirrored",out var m)&&m.ValueKind==JsonValueKind.True,Str(o,"lensFacing"),null);
            _cameraConfigIdentity=generation; VideoStreaming=true;
        }
        CameraStatus=Loc.T("已收到手机配置，正在等画面。","Phone ready; waiting for the first frame.");
        StateChanged?.Invoke();
    }
    private void AcceptCameraPacket(byte[] pkt){
        var id=_cameraRequest;
        if(id.Length!=32||!VideoStreaming||pkt.Length is <43 or >1450||!pkt.AsSpan(0,32).SequenceEqual(Encoding.ASCII.GetBytes(id)) || _cameraQueue.Count>=600)return;
        _cameraQueue.Enqueue((id,pkt[32..])); Interlocked.Increment(ref _videoPacketsReceived);
    }
    private void VideoLoop(CancellationToken ct){
        var reasm=new VideoReassembler(maxAuBytes:250000);
        string session=""; int dropped=0;
        while(!ct.IsCancellationRequested && Running){
            var id=_cameraRequest; var config=CurrentVideoConfig;
            var generation=id+_cameraConfigIdentity;
            if(session!=generation){ reasm.Reset(); dropped=0; session=generation; }
            bool work=false;
            if(_cameraQueue.TryDequeue(out var msg)){
                work=true;
                if(msg.Request==id && config!=null && VideoPackets.TryParseFrag(msg.Payload,out var f,out var d) && f.Codec==1){
                    foreach(var au in reasm.Offer(f.FrameId,f.FragIndex,f.FragCount,true,d,NowMs())) PublishCameraFrame(id,config,au);
                }
            }
            if(config!=null)foreach(var au in reasm.Expire(NowMs())) PublishCameraFrame(id,config,au);
            VideoFramesDropped+=reasm.DroppedFrames-dropped; dropped=reasm.DroppedFrames;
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
        VideoFramesDecoded++; VideoFrameArrived?.Invoke();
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
