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
var cfg=new AppConfig{DeviceId="pc-test",Token=Guid.NewGuid().ToString("N")};
cfg.PairedPhones["phone-test"]=new AppConfig.PairedPhone{LastIp="127.0.0.1"};
var settings=new AppSettings();
var engine=new BridgeEngine(cfg,settings);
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
string Goodbye(UdpClient p){ // the reason given in the next goodbye
    p.Client.ReceiveTimeout=2500;
    while(true){var ep=new IPEndPoint(IPAddress.Any,0);var packet=p.Receive(ref ep);
        if(Protocol.TryUnpack(packet,out var h,out var bytes)&&h.Type==Protocol.TypeBye){
            using var m=JsonDocument.Parse(bytes.ToArray());return m.RootElement.GetProperty("reason").GetString()!;
        }}
}
void Hello()=>Json(Protocol.TypeHello,new {deviceId="phone-test",tokenHash=Protocol.TokenHash(cfg.Token),caps=new[]{Protocol.CapCamera},name="SyntheticPhone"});
var streamId=Guid.NewGuid().ToString();
void Config(string id,UdpClient? p=null)=>Json(Protocol.TypeVideoConfig,new{request=id,streamId,codec="mjpeg",width=320,height=240,fps=12,rotation=90,mirrored=false},p);
var buf=File.ReadAllBytes(args[0]);int pos=0;int Int(){int n=BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pos));pos+=4;return n;}
var frames=Enumerable.Range(0,3).Select(id=>Enumerable.Range(0,Int()).Select(ix=>{int n=Int();var b=buf.AsSpan(pos,n).ToArray();pos+=n;return b;}).ToList()).ToList();
void Frags(string id,IEnumerable<byte[]> list,UdpClient? p=null){foreach(var b in list)Send(Protocol.TypeVideoData,Encoding.ASCII.GetBytes(id).Concat(b).ToArray(),p);}
try{
    Want(!engine.StartVideo(),"no phone: request refused");
    Hello();
    Wait(()=>engine.PhoneVideoCapable,"paired HELLO from loopback");
    Want(engine.StartVideo(),"desktop preview entry starts a request");
    var req=ReceiveRequest();Want(req.Length==32&&!engine.VideoStreaming,"phone approval wait has no video");
    Config(req,other);Config(Guid.NewGuid().ToString("N"));Thread.Sleep(100);
    Want(!engine.VideoStreaming,"other endpoint and stale request ignored");
    Config(req);Wait(()=>engine.VideoStreaming,"current paired invitation accepted");
    Frags(req,frames[0].Take(1));Config(req);Config(req);Frags(req,frames[0].Skip(1).Reverse());
    Wait(()=>engine.VideoFramesDecoded==1,"Kotlin JPEG with reordered fragments and duplicate CONFIG decoded");
    Want(engine.TryGetLatestVideoFrame(-1,out var pixels,out int w,out int h,out var idx)&&w==320&&h==240&&pixels!.Length==w*h*4&&pixels.Distinct().Count()>60,"decoded full-size nonblank synthetic BGRA");
    Frags(req,frames[1].Skip(1));Frags(req,frames[2]);Wait(()=>engine.VideoFramesDecoded==2,"missing frame skipped; next JPEG recovers");
    engine.StopVideo();Config(req);Frags(req,frames[2]);Thread.Sleep(100);
    Want(!engine.CameraRequested&&!engine.TryGetLatestVideoFrame(-1,out _,out _,out _,out _),"stop clears image and ignores late packets");

    // switched on at the phone: only the connected phone may offer, and the answer is a request
    Json(Protocol.TypeVideoCtrl,new{action="offer"},other);Thread.Sleep(100);
    Want(!engine.CameraRequested,"offer from another endpoint ignored");
    Json(Protocol.TypeVideoCtrl,new{action="offer"});req=ReceiveRequest();
    Want(engine.CameraRequested&&req.Length==32,"offer from the phone is answered with a request");
    Json(Protocol.TypeVideoCtrl,new{action="state",streaming=false,request=req,reason="camera_error: session rejected"});
    Wait(()=>!engine.CameraRequested&&engine.CameraStatus.Contains("session rejected"),"failure on the phone ends the request and names the cause");

    // sessions: a goodbye and a held phone
    Send(Protocol.TypeBye,Array.Empty<byte>());Wait(()=>!engine.Connected&&engine.EndedByPhone,"goodbye from the phone is not a broken link");
    settings.AllowPairedAutoReconnect=false;settings.ReconnectMode="ask";Hello();
    Wait(()=>engine.KnockingPhoneId=="phone-test","held phone is reported, not silently refused");
    Want(!engine.Connected,"and stays out until someone answers");
    engine.TapConnectStored("phone-test");Wait(()=>engine.Connected&&engine.KnockingPhoneId=="","yes lets its waiting request in");
    engine.DisconnectSession();for(int i=0;i<5;i++)Send(Protocol.TypeAudio,new byte[960]);Thread.Sleep(100);
    Want(!engine.Connected,"sound still in flight does not reopen a closed session");

    // one phone at a time
    settings.AllowPairedAutoReconnect=true;settings.ReconnectMode="always";cfg.PairedPhones["phone-two"]=new AppConfig.PairedPhone{LastIp="127.0.0.1"};
    void HelloTwo()=>Json(Protocol.TypeHello,new {deviceId="phone-two",tokenHash=Protocol.TokenHash(cfg.Token),name="Second"},other);
    Hello();Wait(()=>engine.Connected,"first phone connected");
    HelloTwo();Want(Goodbye(other)=="asking"&&engine.KnockingPhoneId=="phone-two"&&engine.PeerDeviceId=="phone-test","a second phone has to ask, and learns so");
    for(int i=0;i<20;i++){Send(Protocol.TypePing,Array.Empty<byte>());Send(Protocol.TypeAudio,new byte[960],other);Thread.Sleep(5);}
    Want(engine.Peer!.Port==((IPEndPoint)peer.Client.LocalEndPoint!).Port,"its packets do not pull the sound away");
    engine.DeclineKnock();Want(Goodbye(other)=="declined"&&engine.KnockingPhoneId=="","no is passed on");
    HelloTwo();Wait(()=>engine.KnockingPhoneId=="phone-two","it may ask again");
    while(peer.Available>0){var ep=new IPEndPoint(IPAddress.Any,0);peer.Receive(ref ep);}
    engine.AcceptKnock();Wait(()=>engine.PeerDeviceId=="phone-two","yes switches to it");
    Want(Goodbye(peer)=="user","and the first phone is told");
    engine.RemovePhone("phone-two");HelloTwo();
    Wait(()=>engine.KnockIsPairing&&!engine.Connected,"a removed phone does not get in with its old key");
    Json(Protocol.TypeHello,new {deviceId="phone-two",tokenHash=Protocol.TokenHash(cfg.Token),pairQr=true},other);
    Wait(()=>engine.Connected,"but with a fresh scan");
    Json(Protocol.TypeBye,new {reason="cancelled"},other);Wait(()=>!cfg.PairedPhones.ContainsKey("phone-two"),"a cancelled pairing leaves nothing behind");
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
