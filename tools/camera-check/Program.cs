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
    using var java=System.Diagnostics.Process.Start(psi)!; string code=""; PhoneSession? it=null;
    while(java.StandardOutput.ReadLine() is { } line){
        Console.WriteLine(line);
        if(!line.StartsWith("CODE "))continue;
        code=line[5..]; it=e.Phones.Single(); Want(it.AwaitingVerify && e.Comparing?.Code==code,"both ends show the same code");
        Thread.Sleep(150); Want(it.Stats.Rx==0 && qa.PairedPhones.Count==0,"nothing is stored or heard before the codes are compared");
        e.AnswerCodes(code,true); Want(qa.PairedPhones.ContainsKey("qa-phone"),"confirmed here: paired");
    }
    java.WaitForExit(); Want(java.ExitCode==0 && code!="","Kotlin phone finished");
    Want(it!.Stats.Rx==3 && e.Phones.Count==0,"three frames counted once each, goodbye understood");
    e.Stop(); return;
}
var cfg=new AppConfig{DeviceId="pc-test",Token=Guid.NewGuid().ToString("N")};
string keyOne=Guid.NewGuid().ToString("N"),keyTwo=Guid.NewGuid().ToString("N");
cfg.PairedPhones["phone-test"]=new AppConfig.PairedPhone{LastIp="127.0.0.1",Key=keyOne};
var settings=new AppSettings();
var engine=new BridgeEngine(cfg,settings);
var transport=engine.StartLoopbackFixture();
using var cts=transport.stop;
UdpClient Socket()=>new(new IPEndPoint(IPAddress.Loopback,0));
using var peer=Socket();using var other=Socket();
// every test socket has its own channel, as every phone does
var lines=new Dictionary<UdpClient,SecureChannel>();
void Raw(byte[] data,UdpClient? p=null)=>(p??peer).Send(data,data.Length,transport.endpoint);
void Send(byte t,byte[] payload,UdpClient? p=null,uint seq=0,int rate=0)=>Raw(lines[p??peer].Seal(Protocol.Pack(t,seq,0,payload,rateCode:rate)),p);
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
byte[] Next(UdpClient p,byte type){ // what the next packet of this kind carries
    p.Client.ReceiveTimeout=2500;
    while(true)if(Protocol.TryUnpack(Receive(p),out var h,out var bytes)&&h.Type==type)return bytes.ToArray();
}
string ReceiveRequest(UdpClient? p=null,string? camera=null){
    while(true){
        using var m=JsonDocument.Parse(Next(p??peer,Protocol.TypeVideoCtrl));var o=m.RootElement;
        if(o.GetProperty("action").GetString()!="request")continue;
        if((o.TryGetProperty("camera",out var c)?c.GetString():null)!=camera)throw new Exception("camera named "+c);
        return o.GetProperty("request").GetString()!;
    }
}
string Goodbye(UdpClient p){ // the reason given in the next goodbye, and whether the codes are to be compared
    using var m=JsonDocument.Parse(Next(p,Protocol.TypeBye));
    return m.RootElement.GetProperty("reason").GetString()!+(m.RootElement.TryGetProperty("compare",out _)?"+compare":"");
}
(string request,int lost,long tookMs) Got(int pictures,UdpClient? p=null){ // the report about the last of this many pictures
    while(true){
        using var m=JsonDocument.Parse(Next(p??peer,Protocol.TypeVideoCtrl));var o=m.RootElement;
        if(o.GetProperty("action").GetString()=="got"&&o.GetProperty("picture").GetInt32()==pictures-1&&o.GetProperty("tookMs").GetInt64() is >=0 and var took)
            return (o.GetProperty("request").GetString()!,o.GetProperty("lost").GetInt32(),took);}
}
PhoneSession Ph(string id="phone-test")=>engine.Phone(id)??throw new Exception(id+" is not here");
bool On(string id)=>engine.Phone(id) is {Connected:true};
void Hello()=>Greet(peer,c=>new {deviceId="phone-test",proof=c.Prove(keyOne,"phone"),caps=new[]{Protocol.CapCamera},name="SyntheticPhone"});
void HelloTwo()=>Greet(other,c=>new {deviceId="phone-two",proof=c.Prove(keyTwo,"phone"),caps=new[]{Protocol.CapCamera},name="Second"});
var streamId=Guid.NewGuid().ToString();
void Config(string id,UdpClient? p=null)=>Json(Protocol.TypeVideoConfig,new{request=id,streamId,codec="mjpeg",width=320,height=240,fps=12,rotation=90,mirrored=false},p);
var buf=File.ReadAllBytes(args[0]);int pos=0;int Int(){int n=BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pos));pos+=4;return n;}
var frames=Enumerable.Range(0,3).Select(id=>Enumerable.Range(0,Int()).Select(ix=>{int n=Int();var b=buf.AsSpan(pos,n).ToArray();pos+=n;return b;}).ToList()).ToList();
void Frags(string id,IEnumerable<byte[]> list,UdpClient? p=null){foreach(var b in list)Send(Protocol.TypeVideoData,Encoding.ASCII.GetBytes(id).Concat(b).ToArray(),p);}
try{
    Open(other);
    // what used to be enough: the hash out of a beacon, and another session's proof
    Raw(Protocol.Pack(Protocol.TypeHello,0,0,JsonSerializer.SerializeToUtf8Bytes(new{deviceId="phone-test",tokenHash="00"})));
    var stale=SecureChannel.Call();stale.OnSecond(SecureChannel.Call().Second().AsSpan(16));
    Greet(peer,c=>new{deviceId="phone-test",proof=stale.Prove(keyOne,"phone")});
    Want(Goodbye(peer)=="asking"&&!engine.Connected&&engine.Phones.Count==0,"a clear HELLO and a proof from another session do not get in");
    engine.DeclineKnock();
    var liar=SecureChannel.Call();var other2=SecureChannel.Call();Raw(liar.First());
    {var ep=new IPEndPoint(IPAddress.Any,0);byte[] d;do d=peer.Receive(ref ep);while(d[2]!=Protocol.TypeKx2);other2.OnSecond(d.AsSpan(16));}
    var swapped=other2.Third(Protocol.Pack(Protocol.TypePing));BinaryPrimitives.WriteUInt32BigEndian(swapped.AsSpan(4),liar.Sid);Raw(swapped);
    Hello();
    Wait(()=>engine.Phone("phone-test") is {CameraCapable:true},"paired HELLO from loopback");
    Want(Ph().StartVideo(),"desktop preview entry starts a request");
    var req=ReceiveRequest();Want(req.Length==32&&!Ph().CameraStreaming,"phone approval wait has no video");
    Config(req,other);Config(Guid.NewGuid().ToString("N"));Thread.Sleep(100);
    Want(!Ph().CameraStreaming,"other endpoint and stale request ignored");
    Config(req);Wait(()=>Ph().CameraStreaming,"current paired invitation accepted");
    Frags(req,frames[0].Take(1));Config(req);Config(req);Frags(req,frames[0].Skip(1).Reverse());
    Wait(()=>Ph().FramesDecoded==1,"Kotlin JPEG with reordered fragments and duplicate CONFIG decoded");
    long seen=-1;bool whole=false;byte[]? first=null;
    Want(Ph().ReadFrame(ref seen,(p,w,h)=>{first=p;whole=w==320&&h==240&&p.Length==w*h*4&&p.Distinct().Count()>60;})&&whole,"decoded full-size nonblank synthetic BGRA");
    Want(!Ph().ReadFrame(ref seen,(_,_,_)=>{}),"and handed over once");
    var got=Got(1);Want(got.lost==0&&got.request==req,"the phone hears that it has arrived");
    Frags(req,frames[1].Skip(1));Frags(req,frames[2]);Wait(()=>Ph().FramesDecoded==2,"missing frame skipped; next JPEG recovers");
    Want(Got(3).lost==1,"and how many did not");
    Want(Ph().ReadFrame(ref seen,(p,_,_)=>whole=p!=first&&p.Distinct().Count()>60)&&whole,"the next picture does not touch the one before");
    var took=new List<long>(); // of pictures whose last part comes 7 ms after the first
    for(int round=0;round<4;round++){
        streamId=Guid.NewGuid().ToString();Config(req);Thread.Sleep(80);
        for(int i=0;i<3;i++){Frags(req,frames[i].Take(1));var t=System.Diagnostics.Stopwatch.StartNew();while(t.Elapsed.TotalMilliseconds<7)Thread.SpinWait(50);Frags(req,frames[i].Skip(1));took.Add(Got(i+1).tookMs);}
    }
    Want(took.Any(ms=>ms is >4 and <14),$"the phone is told how long a picture took, to the millisecond ({string.Join(", ",took)})");
    Ph().StopVideo();Config(req);Frags(req,frames[2]);Thread.Sleep(100);
    seen=-1;Want(!Ph().CameraRequested&&!Ph().ReadFrame(ref seen,(_,_,_)=>{}),"stop clears image and ignores late packets");

    // switched on at the phone: only the connected phone may offer, and the answer is a request
    Json(Protocol.TypeVideoCtrl,new{action="offer"},other);Thread.Sleep(100);
    Want(!Ph().CameraRequested,"offer from another endpoint ignored");
    Json(Protocol.TypeVideoCtrl,new{action="offer"});req=ReceiveRequest();
    Want(Ph().CameraRequested&&req.Length==32,"offer from the phone is answered with a request");
    Json(Protocol.TypeVideoCtrl,new{action="state",streaming=false,request=req,reason="camera_error: session rejected"});
    Wait(()=>!Ph().CameraRequested&&Ph().CameraStatus.Contains("session rejected"),"failure on the phone ends the request and names the cause");

    // sessions: a goodbye and a held phone
    Send(Protocol.TypeBye,Array.Empty<byte>());Wait(()=>engine.Phones.Count==0,"goodbye from the phone is not a broken link");
    settings.AllowPairedAutoReconnect=false;settings.ReconnectMode="ask";Hello();
    Wait(()=>engine.KnockingPhoneId=="phone-test","held phone is reported, not silently refused");
    Want(!engine.Connected,"and stays out until someone answers");
    engine.TapConnectStored("phone-test");Wait(()=>engine.Connected&&engine.KnockingPhoneId=="","yes lets its waiting request in");
    engine.Disconnect(Ph());for(int i=0;i<5;i++)Send(Protocol.TypeAudio,new byte[960]);Thread.Sleep(100);
    Want(!engine.Connected,"sound still in flight does not reopen a closed session");

    // two ask at the same time: one question after the other
    cfg.PairedPhones["phone-two"]=new AppConfig.PairedPhone{LastIp="127.0.0.1",Key=keyTwo};
    Hello();Goodbye(peer);HelloTwo();Goodbye(other);Hello();Goodbye(peer);
    Want(engine.KnockingPhoneId=="phone-test","the first question stays until it is answered");
    engine.DeclineKnock();Want(Goodbye(peer)=="declined"&&engine.KnockingPhoneId=="phone-two","no is passed on, and the next one has its turn");
    engine.AcceptKnock();Wait(()=>On("phone-two")&&engine.KnockingPhoneId=="","yes lets the second one in");

    // several phones at once, each with its own sound, rate and picture
    settings.AllowPairedAutoReconnect=true;settings.ReconnectMode="always";
    Hello();Wait(()=>On("phone-test")&&On("phone-two"),"a second phone comes in, and the first one stays");
    Send(Protocol.TypeRateReq,[],other,rate:Protocol.Rate24k);Next(other,Protocol.TypeRateAck);
    short[] Tone(double hz)=>Enumerable.Range(0,PhoneSound.Block).Select(i=>(short)(8000*Math.Sin(2*Math.PI*hz*i/PhoneSound.Rate))).ToArray();
    Want(engine.Phones.All(p=>p.Play(Tone(400),.2,Environment.TickCount64)),"this PC's sound goes to both");
    Want(Next(peer,Protocol.TypeAudio).Length==960&&Next(other,Protocol.TypeAudio).Length==480,"at the rate of each one's own network");
    cfg.PairedPhones["phone-two"].Speaker=false;
    Want(Ph().Play(Tone(400),.2,0)&&!Ph("phone-two").Play(Tone(400),.2,0)&&Ph("phone-two").MicOn,"the loudspeaker of one can be switched off alone");
    byte[] Bytes(short[] x){var b=new byte[x.Length*2];Buffer.BlockCopy(x,0,b,0,b.Length);return b;}
    for(uint i=1;i<=12;i++){Send(Protocol.TypeAudio,Bytes(Tone(400)),peer,i);Send(Protocol.TypeAudio,Bytes(Tone(1200))[..480],other,i,Protocol.Rate24k);}
    Wait(()=>Ph().Jb.Count==12&&Ph("phone-two").Jb.Count==12,"both microphones arrive, each in its own buffer");
    var mix=new short[PhoneSound.Block];
    for(int i=0;i<10;i++){foreach(var p in engine.Phones)p.Listen(0);MicMix.Mix(engine.Phones.Select(p=>p.Sound).ToList(),mix);}
    double Loud(double hz){double re=0,im=0;for(int i=0;i<mix.Length;i++){re+=mix[i]*Math.Cos(2*Math.PI*hz*i/PhoneSound.Rate);im+=mix[i]*Math.Sin(2*Math.PI*hz*i/PhoneSound.Rate);}return Math.Sqrt(re*re+im*im)*2/mix.Length;}
    Want(Loud(400)>1000&&Loud(1200)+Loud(600)>1000,$"and both are in the mix ({Loud(400):F0}, {Loud(600):F0}, {Loud(1200):F0})");
    Json(Protocol.TypePing,new{speaker="muted"},other);Wait(()=>Ph("phone-two").SilentSpeaker=="muted"&&Ph().SilentSpeaker=="","what one says about itself does not count for the other");
    Want(Ph("phone-two").CameraNumber==2&&Ph().CameraNumber==1,"each has a virtual camera of its own");
    Want(Ph("phone-two").StartVideo()&&Ph().StartVideo(),"both cameras on");
    string one=ReceiveRequest(),two=ReceiveRequest(other,"LisTalkCam 2");Config(one);Config(two,other);Wait(()=>engine.Phones.All(p=>p.CameraStreaming),"both phones have opened them");
    Frags(two,frames[0],other);Frags(one,frames[0],other);Wait(()=>Ph("phone-two").CameraLive&&!Ph().CameraLive,"a picture belongs to the phone that sent it");
    Frags(one,frames[0]);Wait(()=>Ph().CameraLive,"and the other one follows");Got(1);Got(1,other);
    engine.Disconnect(Ph());Want(Goodbye(peer)=="user"&&engine.Phones is [{Id:"phone-two",CameraLive:true}],"one leaves, and the other goes on");
    Ph("phone-two").StopVideo();Want(Ph("phone-two").CameraNumber==1,"alone, it is the camera people have chosen in their meeting");
    Hello();Wait(()=>On("phone-test"),"back again");Want(Ph("phone-two").CameraNumber==2&&Ph().CameraNumber==1,"and everyone is back in the usual place");
    void Places(int test,int two){cfg.PairedPhones["phone-test"].Camera=test;cfg.PairedPhones["phone-two"].Camera=two;}
    Places(2,3);Want(Ph().CameraNumber==1&&Ph("phone-two").CameraNumber==2,"the phone of the first place never comes back: the others move up, each to a camera of its own");
    Want(Ph("phone-two").StartVideo()&&Ph("phone-two").CameraNumber==2&&Ph().CameraNumber==1,"whoever is switched on first");
    Places(3,2);Want(Ph("phone-two").CameraNumber==2&&Ph().CameraNumber==1,"a camera that is on does not change");
    Ph("phone-two").StopVideo();Want(Ph("phone-two").CameraNumber==1&&Ph().CameraNumber==2,"only then");Places(1,2);
    for(int i=0;i<20;i++){Raw(Protocol.Pack(Protocol.TypeBye),peer);Send(Protocol.TypePing,Array.Empty<byte>());Send(Protocol.TypePing,Array.Empty<byte>(),other);Thread.Sleep(2);}
    Want(On("phone-test")&&On("phone-two")&&Ph().Peer!.Port==((IPEndPoint)peer.Client.LocalEndPoint!).Port,"a goodbye in the clear ends nothing");

    // a link that breaks, and one that is too many
    var lost=Ph("phone-two");lost.Stall();
    Want(!lost.Connected&&engine.Phones.Contains(lost)&&On("phone-test"),"nothing for 5 s: marked as lost, but its card stays");
    settings.AllowPairedAutoReconnect=false;HelloTwo();Wait(()=>lost.Connected&&Ph("phone-two")==lost,"it comes back as the same one, whatever the setting says");settings.AllowPairedAutoReconnect=true;
    var more=Enumerable.Range(3,3).Select(n=>(Id:"phone-"+n,Socket:Socket(),Key:Guid.NewGuid().ToString("N"))).ToList();
    foreach(var m in more)cfg.PairedPhones[m.Id]=new AppConfig.PairedPhone{Key=m.Key};
    void Come(int i)=>Greet(more[i].Socket,c=>new{deviceId=more[i].Id,name=more[i].Id,proof=c.Prove(more[i].Key,"phone")});
    Come(0);Come(1);Wait(()=>engine.Phones.Count(p=>p.Connected)==4,"four phones at once");
    Come(2);Want(Goodbye(more[2].Socket)=="asking"&&engine.KnockIsFull&&!On("phone-5"),"the fifth has to wait, and learns so");
    engine.Disconnect(Ph("phone-3"));Come(2);Wait(()=>On("phone-5")&&engine.KnockingPhoneId=="","until one of them leaves");
    foreach(var m in more){if(engine.Phone(m.Id) is { } p)engine.Disconnect(p);cfg.PairedPhones.Remove(m.Id);m.Socket.Dispose();}

    engine.RemovePhone("phone-two");HelloTwo();
    Wait(()=>engine.KnockIsPairing&&!On("phone-two"),"a removed phone does not get in with its old key");
    Greet(other,c=>new {deviceId="phone-two",qrProof=c.Prove(cfg.Token,"phone")});
    Wait(()=>On("phone-two"),"but with a fresh scan");
    Want(!Ph("phone-two").AwaitingVerify&&cfg.PairedPhones["phone-two"].Key==lines[other].PairKey,"a scan needs no second look, and leaves this phone its own key");
    Json(Protocol.TypeBye,new {reason="cancelled"},other);Wait(()=>!cfg.PairedPhones.ContainsKey("phone-two"),"a cancelled pairing leaves nothing behind");
    engine.Disconnect(Ph());
    // a phone that shows its code before it is in: both ends have to confirm, in either order
    object New(SecureChannel c,bool same)=>new{deviceId="phone-new",name="New",compare=same,caps=new[]{Protocol.CapCamera}};
    void Again(UdpClient p,bool same)=>Json(Protocol.TypeHello,New(lines[p],same),p);
    bool In()=>engine.Connected||cfg.PairedPhones.ContainsKey("phone-new");
    Greet(peer,c=>New(c,false));Want(Goodbye(peer)=="asking+compare"&&engine.Comparing is {Agreed:false} q&&q.Code==lines[peer].VerifyCode&&!In(),"a new phone stays outside while the codes are compared");
    Again(peer,true);Goodbye(peer);engine.AcceptKnock();engine.AnswerCodes("000000",true);Thread.Sleep(100);Want(!In(),"its own word is not enough, nor is a code that is not on the screen");
    Greet(other,c=>new{deviceId="phone-other",compare=true});Goodbye(other);Want(engine.Comparing!.Code==lines[peer].VerifyCode,"another phone does not swap the code being compared");
    engine.AnswerCodes(lines[peer].VerifyCode,true);Wait(()=>engine.Connected&&cfg.PairedPhones.TryGetValue("phone-new",out var n)&&n.Key==lines[peer].PairKey,"confirmed there, then here: in and paired");
    Want(engine.Comparing!.Code==lines[other].VerifyCode&&engine.LastVerifyCode=="","then it is the other one's turn");
    engine.DeclineKnock();Want(!Ph("phone-new").AwaitingVerify&&engine.Comparing is null,"and nothing is asked a second time");
    Send(Protocol.TypePing,JsonSerializer.SerializeToUtf8Bytes(new{speaker="muted"}));Wait(()=>Ph("phone-new") is {SilentSpeaker:"muted",SilentMic:""},"the phone says why it plays nothing");
    Send(Protocol.TypePing,[]);Wait(()=>Ph("phone-new").SilentSpeaker=="","and when it plays again");
    Ph("phone-new").MicOn=false;Greet(peer,c=>new{deviceId="phone-new",qrProof=c.Prove(cfg.Token,"phone")});
    Wait(()=>cfg.PairedPhones["phone-new"].Key==lines[peer].PairKey&&!Ph("phone-new").MicOn,"paired once more, it keeps what was set on its card");
    engine.RemovePhone("phone-new");
    Greet(peer,c=>New(c,false));Goodbye(peer);engine.AnswerCodes(lines[peer].VerifyCode,true);Thread.Sleep(100);
    Want(!In()&&engine.Comparing is {Agreed:true},"confirmed here only: still outside");
    Again(peer,true);Wait(()=>On("phone-new")&&cfg.PairedPhones.ContainsKey("phone-new"),"then there: in");engine.RemovePhone("phone-new");
    Greet(peer,c=>New(c,true));Goodbye(peer);engine.AnswerCodes(lines[peer].VerifyCode,false);
    Want(Goodbye(peer)=="declined"&&!In()&&engine.Comparing is null,"different codes: turned away");
    Greet(peer,c=>New(c,false));Goodbye(peer);Json(Protocol.TypeBye,new{reason="cancelled"});Wait(()=>engine.Comparing is null,"given up at the phone: the question goes away here");
    Greet(peer,c=>new{deviceId="phone-new",compare=false,qrProof=c.Prove(cfg.Token,"phone")});
    Wait(()=>On("phone-new")&&cfg.PairedPhones.ContainsKey("phone-new")&&engine.LastVerifyCode=="","a scan leaves nothing to compare");engine.RemovePhone("phone-new");
    // a 3.2.0 phone, by code: it is let in, but nothing counts until someone here has compared the digits
    cfg.EnsurePairCode();
    void ByCode(string code)=>Greet(other,c=>new{deviceId="phone-two",pairCode=code,caps=new[]{Protocol.CapCamera}});
    bool Waits()=>engine.Phone("phone-two") is {AwaitingVerify:true};
    ByCode(cfg.PairCode);Wait(Waits,"right code: waits for the comparison");
    Want(!Ph("phone-two").StartVideo()&&engine.LastVerifyCode==lines[other].VerifyCode,"no camera meanwhile, same digits on both sides");
    engine.AnswerCodes(lines[other].VerifyCode,false);
    Want(!engine.Connected&&!cfg.PairedPhones.ContainsKey("phone-two")&&!cfg.PairCodeValid,"different digits: out, not stored, code spent");
    cfg.EnsurePairCode();ByCode(cfg.PairCode);Wait(Waits,"again");engine.AnswerCodes(lines[other].VerifyCode,true);
    Want(cfg.PairedPhones["phone-two"].Key==lines[other].PairKey&&!Waits()&&On("phone-two"),"same digits: paired with its own key");
    engine.Disconnect(Ph("phone-two"));var guessed=cfg.PairCode;
    for(int i=0;i<10;i++){ByCode("0"+i.ToString("D5"));Thread.Sleep(20);}
    Wait(()=>cfg.PairCode!=guessed,"ten wrong codes change the code");
} finally {engine.Stop();}

// Bound to all addresses, as in the app: it answers at each of them, from the one that was asked (UdpFrom). A packet
// that names its source really leaves through that adapter, so only another machine could show more than this.
{
    var wide=new BridgeEngine(new AppConfig{DeviceId="pc-wide"},new AppSettings());var at=wide.StartLoopbackFixture(IPAddress.Any);
    var own=System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==System.Net.NetworkInformation.OperationalStatus.Up)
        .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(a=>a.Address).Where(a=>a.AddressFamily==AddressFamily.InterNetwork).ToList();
    foreach(var asked in own){
        using var far=new UdpClient(new IPEndPoint(asked,0));far.Client.ReceiveTimeout=2500;var ask=Protocol.Pack(Protocol.TypeDiscover,0,0,"{}"u8);
        far.Send(ask,ask.Length,new IPEndPoint(asked,at.endpoint.Port));
        var from=new IPEndPoint(IPAddress.Any,0);far.Receive(ref from);
        if(!from.Address.Equals(asked))throw new Exception($"asked {asked}, answered by {from.Address}");
    }
    Want(own.Count>0,$"it answers at each of this machine's {own.Count} addresses, from the one that was asked");
    wide.Stop();
}

namespace LisTalkCam {
 public sealed partial class BridgeEngine {
    // Compile-time-only staging: bind loopback and run the production receive loop, never start
    // discovery/broadcast/audio devices or persist real account configuration.
    public (IPEndPoint endpoint,CancellationTokenSource stop) StartLoopbackFixture(IPAddress? at=null){
        _udp=new UdpClient(new IPEndPoint(at??IPAddress.Loopback,0));_udp.Client.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.PacketInformation,true);
        Running=true;_cts=new CancellationTokenSource();
        var token=_cts.Token;Task.Run(()=>RecvLoop(token));
        return (new IPEndPoint(IPAddress.Loopback,((IPEndPoint)_udp.Client.LocalEndPoint!).Port),_cts);
    }
 }
 public sealed partial class PhoneSession {
    /// <summary>As if nothing had come for a while.</summary>
    public void Stall(){_lastRxUtc=DateTime.UtcNow.AddSeconds(-6);Tick();}
 }
}
