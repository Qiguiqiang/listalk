using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AirBridge;
using SkiaSharp;

if(args.Length==2 && args[0]=="--make-jpeg"){
    using var bitmap=new SKBitmap(320,240);
    for(int y=0;y<240;y++)for(int x=0;x<320;x++)bitmap.SetPixel(x,y,new SKColor((byte)(x%255),(byte)(y%255),(byte)((x*3+y)%255)));
    using var img=SKImage.FromBitmap(bitmap); using var bytes=img.Encode(SKEncodedImageFormat.Jpeg,80);
    File.WriteAllBytes(args[1],bytes.ToArray());return;
}
void Want(bool actual,string message){if(!actual)throw new Exception(message);Console.WriteLine("PASS "+message);}
void Wait(Func<bool> p,string m)=>Want(SpinWait.SpinUntil(p,3000),m);
Want(DesktopCameraOutput.CanToggle(true,false,false), "desktop output can always be stopped even if component and preview disappear");
Want(!DesktopCameraOutput.CanToggle(false,false,true), "missing component prevents starting publication");
Want(!DesktopCameraOutput.CanToggle(false,true,false), "missing live preview prevents starting publication");
Want(DesktopCameraOutput.CanToggle(false,true,true), "installed component and live preview enable starting");
var cfg=new AppConfig{DeviceId="pc-test",Token=Guid.NewGuid().ToString("N")};
cfg.PairedPhones["phone-test"]=new AppConfig.PairedPhone{LastIp="127.0.0.1"};
var engine=new BridgeEngine(cfg,new AppSettings());
var transport=engine.StartLoopbackFixture();
using var cts=transport.stop;
using var peer=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));using var other=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
void Send(byte t,byte[] payload,UdpClient? p=null){var data=Protocol.Pack(t,0,0,payload);(p??peer).Send(data,data.Length,transport.endpoint);}
void Json(byte type,object obj,UdpClient? p=null)=>Send(type,JsonSerializer.SerializeToUtf8Bytes(obj),p);
string ReceiveRequest(){
    peer.Client.ReceiveTimeout=2500;
    while(true){var ep=new IPEndPoint(IPAddress.Any,0);var packet=peer.Receive(ref ep);
        if(Protocol.TryUnpack(packet,out var h,out var bytes)&&h.Type==Protocol.TypeVideoCtrl){
            using var m=JsonDocument.Parse(bytes.ToArray());
            if(m.RootElement.GetProperty("action").GetString()=="request")return m.RootElement.GetProperty("request").GetString()!;
        }}
}
var streamId=Guid.NewGuid().ToString();
void Config(string id,UdpClient? p=null)=>Json(Protocol.TypeVideoConfig,new{request=id,streamId,codec="mjpeg",width=320,height=240,fps=12,rotation=90,mirrored=false},p);
var buf=File.ReadAllBytes(args[0]);int pos=0;int Int(){int n=BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pos));pos+=4;return n;}
var frames=Enumerable.Range(0,3).Select(id=>Enumerable.Range(0,Int()).Select(ix=>{int n=Int();var b=buf.AsSpan(pos,n).ToArray();pos+=n;return b;}).ToList()).ToList();
void Frags(string id,IEnumerable<byte[]> list,UdpClient? p=null){foreach(var b in list)Send(Protocol.TypeVideoData,Encoding.ASCII.GetBytes(id).Concat(b).ToArray(),p);}
try{
    Want(!engine.StartVideo(),"no phone: request refused");
    Json(Protocol.TypeHello,new {deviceId="phone-test",tokenHash=Protocol.TokenHash(cfg.Token),caps=new[]{"camera-consent-jpeg1"},name="SyntheticPhone"});
    Wait(()=>engine.PhoneVideoCapable,"paired HELLO from loopback");
    Want(engine.StartVideo(),"desktop preview entry starts a request");
    var req=ReceiveRequest();Want(req.Length==32&&!engine.VideoStreaming,"phone approval wait has no video");
    Config(req,other);Config(Guid.NewGuid().ToString("N"));Thread.Sleep(100);
    Want(!engine.VideoStreaming,"other endpoint and stale request ignored");
    Config(req);Wait(()=>engine.VideoStreaming,"current paired invitation accepted");
    Frags(req,frames[0].Take(1));Config(req);Config(req);Frags(req,frames[0].Skip(1).Reverse());
    Wait(()=>engine.VideoFramesDecoded==1,"Kotlin JPEG with reordered fragments and duplicate CONFIG decoded");
    Want(engine.TryGetLatestVideoFrame(-1,out var pixels,out int w,out int h,out var idx)&&w==320&&h==240&&pixels!.Length==w*h*4&&pixels.Distinct().Count()>60,"decoded full-size nonblank synthetic BGRA");
    int ww=2,hh=1;byte[] orientation={1,0,0,255,2,0,0,255};var dst=CameraOrientation.Apply(orientation,ref ww,ref hh,90,false);
    Want(ww==1&&hh==2&&dst[0]==1&&dst[4]==2,"upright portrait geometry");
    Frags(req,frames[1].Skip(1));Frags(req,frames[2]);Wait(()=>engine.VideoFramesDecoded==2,"missing frame skipped; next JPEG recovers");
    engine.StopVideo();Config(req);Frags(req,frames[2]);Thread.Sleep(100);
    Want(!engine.CameraRequested&&!engine.TryGetLatestVideoFrame(-1,out _,out _,out _,out _),"stop clears image and ignores late packets");
} finally {engine.Stop();}

namespace AirBridge {
 public sealed partial class BridgeEngine {
    // Compile-time-only staging: bind loopback and run production loops, never start
    // discovery/broadcast/audio devices or persist real account configuration.
    public (IPEndPoint endpoint,CancellationTokenSource stop) StartLoopbackFixture(){
        _udp=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));Running=true;_cts=new CancellationTokenSource();
        var token=_cts.Token;Task.Run(()=>RecvLoop(token));Task.Run(()=>VideoLoop(token));
        return ((IPEndPoint)_udp.Client.LocalEndPoint!,_cts);
    }
 }
}
