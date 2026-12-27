using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LisTalkCam;
using SkiaSharp;

if(args.Length==2 && args[0]=="--make-jpeg"){
    using var bitmap=new SKBitmap(320,240);
    for(int y=0;y<240;y++)for(int x=0;x<320;x++)bitmap.SetPixel(x,y,new SKColor((byte)(x%255),(byte)(y%255),(byte)((x*3+y)%255)));
    using var img=SKImage.FromBitmap(bitmap); using var bytes=img.Encode(SKEncodedImageFormat.Jpeg,80);
    File.WriteAllBytes(args[1],bytes.ToArray());return;
}
// Never the settings, pairings and log of the person running this.
Environment.SetEnvironmentVariable("LISTALK_PROFILE_DIR",Directory.CreateTempSubdirectory("listalkcam-check-").FullName);
void Want(bool actual,string message){if(!actual)throw new Exception(message);Console.WriteLine("PASS "+message);}
void Wait(Func<bool> p,string m)=>Want(SpinWait.SpinUntil(p,3000),m);
if(args.Length>1 && args[0]=="--kotlin-peer"){
    // the real phone code against the real engine: args = java command line, the port is added
    var qa=new AppConfig{DeviceId="qa-pc",Token="qa-only",PairCode="123456",PairCodeExpires=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+600};
    var e=new BridgeEngine(qa,new AppSettings()); var t=e.StartLoopbackFixture();
    var psi=new System.Diagnostics.ProcessStartInfo(args[1]){RedirectStandardOutput=true};
    foreach(var a in args[2..])psi.ArgumentList.Add(a); psi.ArgumentList.Add(t.endpoint.Port.ToString());
    using var java=System.Diagnostics.Process.Start(psi)!; string code="";
    while(java.StandardOutput.ReadLine() is { } line){
        Console.WriteLine(line);
        if(!line.StartsWith("CODE "))continue;
        code=line[5..]; Want(e.AwaitingVerify && e.LastVerifyCode==code,"both ends show the same code");
        Thread.Sleep(150); Want(e.Stats.Rx==0 && qa.PairedPhones.Count==0,"nothing is stored or heard before the codes are compared");
        e.ConfirmVerify(); Want(qa.PairedPhones.ContainsKey("qa-phone"),"confirmed here: paired");
    }
    java.WaitForExit(); Want(java.ExitCode==0 && code!="","Kotlin phone finished");
    Want(e.Stats.Rx==3 && !e.Connected,"three frames counted once each, goodbye understood");
    e.Stop(); return;
}
var cfg=new AppConfig{DeviceId="pc-test",Token=Guid.NewGuid().ToString("N")};
string keyOne=Guid.NewGuid().ToString("N"),keyTwo=Guid.NewGuid().ToString("N");
cfg.PairedPhones["phone-test"]=new AppConfig.PairedPhone{LastIp="127.0.0.1",Key=keyOne};
var settings=new AppSettings();
var engine=new BridgeEngine(cfg,settings);
var transport=engine.StartLoopbackFixture();
using var cts=transport.stop;
using var peer=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));using var other=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
// every test socket has its own channel, as every phone does
var lines=new Dictionary<UdpClient,SecureChannel>();
void Raw(byte[] data,UdpClient? p=null)=>(p??peer).Send(data,data.Length,transport.endpoint);
void Send(byte t,byte[] payload,UdpClient? p=null)=>Raw(lines[p??peer].Seal(Protocol.Pack(t,0,0,payload)),p);
byte[] Receive(UdpClient p){ // the next packet, opened
    while(true){var ep=new IPEndPoint(IPAddress.Any,0);var d=p.Receive(ref ep);
        if(Protocol.TryUnpack(d,out var h,out _)&&h.Type==Protocol.TypeSealed&&h.Seq==lines[p].Sid&&lines[p].Open(d,out _) is { } inside)return inside;}
}
SecureChannel Open(UdpClient p){
    var c=SecureChannel.Call(); Raw(c.First(),p); p.Client.ReceiveTimeout=2500;
    while(true){var ep=new IPEndPoint(IPAddress.Any,0);var d=p.Receive(ref ep);
        if(Protocol.TryUnpack(d,out var h,out var body)&&h.Type==Protocol.TypeKx2&&h.Seq==c.Sid){if(!c.OnSecond(body))throw new Exception("key exchange");break;}}
    return lines[p]=c;
}
void Greet(UdpClient p,Func<SecureChannel,object> hello){var c=Open(p);Raw(c.Third(Protocol.Pack(Protocol.TypeHello,0,0,JsonSerializer.SerializeToUtf8Bytes(hello(c)))),p);}
void Json(byte type,object obj,UdpClient? p=null)=>Send(type,JsonSerializer.SerializeToUtf8Bytes(obj),p);
string ReceiveRequest(){
    peer.Client.ReceiveTimeout=2500;
    while(true){var packet=Receive(peer);
        if(Protocol.TryUnpack(packet,out var h,out var bytes)&&h.Type==Protocol.TypeVideoCtrl){
            using var m=JsonDocument.Parse(bytes.ToArray());
            if(m.RootElement.GetProperty("action").GetString()=="request")return m.RootElement.GetProperty("request").GetString()!;
        }}
}
string Goodbye(UdpClient p){ // the reason given in the next goodbye, and whether the codes are to be compared
    p.Client.ReceiveTimeout=2500;
    while(true){var packet=Receive(p);
        if(Protocol.TryUnpack(packet,out var h,out var bytes)&&h.Type==Protocol.TypeBye){
            using var m=JsonDocument.Parse(bytes.ToArray());return m.RootElement.GetProperty("reason").GetString()!+(m.RootElement.TryGetProperty("compare",out _)?"+compare":"");
        }}
}
(string request,int lost) Got(int pictures){ // the report about the last of this many pictures
    peer.Client.ReceiveTimeout=2500;
    while(true){var packet=Receive(peer);
        if(!Protocol.TryUnpack(packet,out var h,out var bytes)||h.Type!=Protocol.TypeVideoCtrl)continue;
        using var m=JsonDocument.Parse(bytes.ToArray());var o=m.RootElement;
        if(o.GetProperty("action").GetString()=="got"&&o.GetProperty("picture").GetInt32()==pictures-1&&o.GetProperty("tookMs").GetInt64()>=0)
            return (o.GetProperty("request").GetString()!,o.GetProperty("lost").GetInt32());}
}
void Hello()=>Greet(peer,c=>new {deviceId="phone-test",proof=c.Prove(keyOne,"phone"),caps=new[]{Protocol.CapCamera},name="SyntheticPhone"});
var streamId=Guid.NewGuid().ToString();
void Config(string id,UdpClient? p=null)=>Json(Protocol.TypeVideoConfig,new{request=id,streamId,codec="mjpeg",width=320,height=240,fps=12,rotation=90,mirrored=false},p);
var buf=File.ReadAllBytes(args[0]);int pos=0;int Int(){int n=BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pos));pos+=4;return n;}
var frames=Enumerable.Range(0,3).Select(id=>Enumerable.Range(0,Int()).Select(ix=>{int n=Int();var b=buf.AsSpan(pos,n).ToArray();pos+=n;return b;}).ToList()).ToList();
void Frags(string id,IEnumerable<byte[]> list,UdpClient? p=null){foreach(var b in list)Send(Protocol.TypeVideoData,Encoding.ASCII.GetBytes(id).Concat(b).ToArray(),p);}
try{
    Want(!engine.StartVideo(),"no phone: request refused");
    Open(other);
    // what used to be enough: the hash out of a beacon, and another session's proof
    Raw(Protocol.Pack(Protocol.TypeHello,0,0,JsonSerializer.SerializeToUtf8Bytes(new{deviceId="phone-test",tokenHash="00"})));
    var stale=SecureChannel.Call();stale.OnSecond(SecureChannel.Call().Second().AsSpan(16));
    Greet(peer,c=>new{deviceId="phone-test",proof=stale.Prove(keyOne,"phone")});
    Want(Goodbye(peer)=="asking"&&!engine.Connected,"a clear HELLO and a proof from another session do not get in");
    engine.DeclineKnock();
    var liar=SecureChannel.Call();var other2=SecureChannel.Call();Raw(liar.First());
    {var ep=new IPEndPoint(IPAddress.Any,0);byte[] d;do d=peer.Receive(ref ep);while(d[2]!=Protocol.TypeKx2);other2.OnSecond(d.AsSpan(16));}
    var swapped=other2.Third(Protocol.Pack(Protocol.TypePing));BinaryPrimitives.WriteUInt32BigEndian(swapped.AsSpan(4),liar.Sid);Raw(swapped);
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
    var got=Got(1);Want(got.lost==0&&got.request==req,"the phone hears that it has arrived");
    Frags(req,frames[1].Skip(1));Frags(req,frames[2]);Wait(()=>engine.VideoFramesDecoded==2,"missing frame skipped; next JPEG recovers");
    Want(Got(3).lost==1,"and how many did not");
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
    settings.AllowPairedAutoReconnect=true;settings.ReconnectMode="always";cfg.PairedPhones["phone-two"]=new AppConfig.PairedPhone{LastIp="127.0.0.1",Key=keyTwo};
    void HelloTwo()=>Greet(other,c=>new {deviceId="phone-two",proof=c.Prove(keyTwo,"phone"),name="Second"});
    Hello();Wait(()=>engine.Connected,"first phone connected");
    HelloTwo();Want(Goodbye(other)=="asking"&&engine.KnockingPhoneId=="phone-two"&&engine.PeerDeviceId=="phone-test","a second phone has to ask, and learns so");
    for(int i=0;i<20;i++){Raw(Protocol.Pack(Protocol.TypeBye),peer);Send(Protocol.TypePing,Array.Empty<byte>());Send(Protocol.TypeAudio,new byte[960],other);Thread.Sleep(5);}
    Want(engine.Peer!.Port==((IPEndPoint)peer.Client.LocalEndPoint!).Port,"its packets do not pull the sound away");
    engine.DeclineKnock();Want(Goodbye(other)=="declined"&&engine.KnockingPhoneId=="","no is passed on");
    HelloTwo();Wait(()=>engine.KnockingPhoneId=="phone-two","it may ask again");
    while(peer.Available>0){var ep=new IPEndPoint(IPAddress.Any,0);peer.Receive(ref ep);}
    engine.AcceptKnock();Wait(()=>engine.PeerDeviceId=="phone-two","yes switches to it");
    Want(Goodbye(peer)=="user","and the first phone is told");
    engine.RemovePhone("phone-two");HelloTwo();
    Wait(()=>engine.KnockIsPairing&&!engine.Connected,"a removed phone does not get in with its old key");
    Greet(other,c=>new {deviceId="phone-two",qrProof=c.Prove(cfg.Token,"phone")});
    Wait(()=>engine.Connected,"but with a fresh scan");
    Want(!engine.AwaitingVerify&&cfg.PairedPhones["phone-two"].Key==lines[other].PairKey,"a scan needs no second look, and leaves this phone its own key");
    Json(Protocol.TypeBye,new {reason="cancelled"},other);Wait(()=>!cfg.PairedPhones.ContainsKey("phone-two"),"a cancelled pairing leaves nothing behind");
    // a phone that shows its code before it is in: both ends have to confirm, in either order
    object New(SecureChannel c,bool same)=>new{deviceId="phone-new",name="New",compare=same,caps=new[]{Protocol.CapCamera}};
    void Again(UdpClient p,bool same)=>Json(Protocol.TypeHello,New(lines[p],same),p);
    bool In()=>engine.Connected||cfg.PairedPhones.ContainsKey("phone-new");
    Greet(peer,c=>New(c,false));Want(Goodbye(peer)=="asking+compare"&&engine.Comparing is {Agreed:false} q&&q.Code==lines[peer].VerifyCode&&!In(),"a new phone stays outside while the codes are compared");
    Again(peer,true);Goodbye(peer);engine.AcceptKnock();engine.AnswerCodes("000000",true);Thread.Sleep(100);Want(!In(),"its own word is not enough, nor is a code that is not on the screen");
    Greet(other,c=>new{deviceId="phone-other",compare=true});Goodbye(other);Want(engine.Comparing!.Code==lines[peer].VerifyCode,"another phone does not swap the code being compared");
    engine.AnswerCodes(lines[peer].VerifyCode,true);Wait(()=>engine.Connected&&cfg.PairedPhones.TryGetValue("phone-new",out var n)&&n.Key==lines[peer].PairKey,"confirmed there, then here: in and paired");
    Want(!engine.AwaitingVerify&&engine.Comparing is null&&engine.LastVerifyCode=="","and nothing is asked a second time");
    Send(Protocol.TypePing,JsonSerializer.SerializeToUtf8Bytes(new{speaker="muted"}));Wait(()=>engine.PhoneSpeaker=="muted"&&engine.PhoneMic=="","the phone says why it plays nothing");
    Send(Protocol.TypePing,[]);Wait(()=>engine.PhoneSpeaker=="","and when it plays again");
    engine.RemovePhone("phone-new");
    Greet(peer,c=>New(c,false));Goodbye(peer);engine.AnswerCodes(lines[peer].VerifyCode,true);Thread.Sleep(100);
    Want(!In()&&engine.Comparing is {Agreed:true},"confirmed here only: still outside");
    Again(peer,true);Wait(()=>In(),"then there: in");engine.RemovePhone("phone-new");
    Greet(peer,c=>New(c,true));Goodbye(peer);engine.AnswerCodes(lines[peer].VerifyCode,false);
    Want(Goodbye(peer)=="declined"&&!In()&&engine.Comparing is null,"different codes: turned away");
    Greet(peer,c=>New(c,false));Goodbye(peer);Json(Protocol.TypeBye,new{reason="cancelled"});Wait(()=>engine.Comparing is null,"given up at the phone: the question goes away here");
    Greet(peer,c=>new{deviceId="phone-new",compare=false,qrProof=c.Prove(cfg.Token,"phone")});
    Wait(()=>In()&&engine.LastVerifyCode=="","a scan leaves nothing to compare");engine.RemovePhone("phone-new");
    // a 3.2.0 phone, by code: it is let in, but nothing counts until someone here has compared the digits
    cfg.EnsurePairCode();
    void ByCode(string code)=>Greet(other,c=>new{deviceId="phone-two",pairCode=code,caps=new[]{Protocol.CapCamera}});
    ByCode(cfg.PairCode);Wait(()=>engine.AwaitingVerify,"right code: waits for the comparison");
    Want(!engine.StartVideo()&&engine.LastVerifyCode==lines[other].VerifyCode,"no camera meanwhile, same digits on both sides");
    var old=cfg.PairCode;engine.RejectVerify();
    Want(!engine.Connected&&!cfg.PairedPhones.ContainsKey("phone-two")&&!cfg.PairCodeValid,"different digits: out, not stored, code spent");
    cfg.EnsurePairCode();ByCode(cfg.PairCode);Wait(()=>engine.AwaitingVerify,"again");engine.ConfirmVerify();
    Want(cfg.PairedPhones["phone-two"].Key==lines[other].PairKey&&!engine.AwaitingVerify,"same digits: paired with its own key");
    engine.DisconnectSession();var guessed=cfg.PairCode;
    for(int i=0;i<10;i++){ByCode("0"+i.ToString("D5"));Thread.Sleep(20);}
    Wait(()=>cfg.PairCode!=guessed,"ten wrong codes change the code");
} finally {engine.Stop();}

namespace LisTalkCam {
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
