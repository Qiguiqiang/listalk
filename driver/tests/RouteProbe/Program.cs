using AirBridge;
using NAudio.CoreAudioApi;
using NAudio.Wave;
// QA only. No device installation, default-device changes, files or retained audio.
// Scores 50 ms windows. An absent/silent callback must NOT make the denominator
// smaller: the live playback interval is three seconds (60 expected windows).
sealed class Detector {
    readonly double[][] cos, sin;
    readonly double[] re, im;
    readonly int window;
    int n, pendingGap, longestInteriorGap;
    public int Good { get; private set; }
    public int Leaks { get; private set; }
    public Detector(int rate, double target, params double[] reject) {
        window = rate/20;
        var hz = new[] {target}.Concat(reject).ToArray();
        cos = hz.Select(h => Enumerable.Range(0,window).Select(i => Math.Cos(2*Math.PI*i*h/rate)).ToArray()).ToArray();
        sin = hz.Select(h => Enumerable.Range(0,window).Select(i => Math.Sin(2*Math.PI*i*h/rate)).ToArray()).ToArray();
        re = new double[hz.Length]; im = new double[hz.Length];
    }
    public void Sample(float value) {
        for(int j=0;j<re.Length;j++){re[j]+=value*cos[j][n];im[j]+=value*sin[j][n];}
        if(++n != window) return;
        double own=2*Math.Sqrt(re[0]*re[0]+im[0]*im[0])/window, other=0;
        for(int j=1;j<re.Length;j++) other=Math.Max(other,2*Math.Sqrt(re[j]*re[j]+im[j]*im[j])/window);
        if(own>0.005 && other<own*0.032) {
            if(Good>0) longestInteriorGap=Math.Max(longestInteriorGap,pendingGap);
            Good++; pendingGap=0;
        } else {
            if(Good>0) pendingGap++;
            if(other>0.005) Leaks++;
        }
        n=0;Array.Clear(re);Array.Clear(im);
    }
    public bool Pass => Good>=54 && longestInteriorGap<=3 && Leaks<=2;
    public override string ToString() => $"clean={Good}/60, worstInteriorGapMs={50*longestInteriorGap}, crossfeed={Leaks}";
}
sealed class StereoDetector {
    readonly Detector left,right;
    public StereoDetector(int rate,int l,int r,int foreignL,int foreignR) {
        left=new(rate,l,r,foreignL,foreignR);right=new(rate,r,l,foreignL,foreignR);
    }
    public void Sample(float l,float r){left.Sample(l);right.Sample(r);}
    public bool Pass => left.Pass && right.Pass;
    public override string ToString() => $"L[{left}] R[{right}]";
}
sealed class Tone(int leftHz,int rightHz) : IWaveProvider {
    public WaveFormat WaveFormat {get;}=new(48000,16,2);
    long n;
    public int Read(byte[] b,int offset,int count) {
        if ((count%4)!=0) throw new InvalidOperationException("Unaligned playback");
        for(int i=offset;i<offset+count;i+=4,n++) {
            short l=(short)(3500*Math.Sin(2*Math.PI*leftHz*n/48000));
            short r=(short)(3500*Math.Sin(2*Math.PI*rightHz*n/48000));
            b[i]=(byte)l;b[i+1]=(byte)(l>>8);b[i+2]=(byte)r;b[i+3]=(byte)(r>>8);
        }
        return count;
    }
}
class Program {
    static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");
    static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00aa00389b71");
    static StereoDetector Meter(WasapiCapture c, int l,int r,int foreignL,int foreignR) {
        WaveFormat f=c.WaveFormat;
        bool fp=f.Encoding==WaveFormatEncoding.IeeeFloat || f is WaveFormatExtensible e && e.SubFormat==FloatSubtype;
        bool pcm=f.Encoding==WaveFormatEncoding.Pcm || f is WaveFormatExtensible p && p.SubFormat==PcmSubtype;
        if(f.SampleRate<8000 || f.SampleRate%20!=0 || f.Channels!=2 || f.BlockAlign!=2*(f.BitsPerSample/8) ||
          !(fp && f.BitsPerSample==32 || pcm && (f.BitsPerSample==16 || f.BitsPerSample==24 || f.BitsPerSample==32)))
            throw new InvalidOperationException("Select a two-channel shared-mode format for this stereo acceptance test: "+f);
        var meter=new StereoDetector(f.SampleRate,l,r,foreignL,foreignR);
        c.DataAvailable+=(_,e)=>{
            var b=e.Buffer;
            for(int i=0; i+f.BlockAlign<=e.BytesRecorded;i+=f.BlockAlign) {
                float Val(int at) => fp ? BitConverter.ToSingle(b,at) : f.BitsPerSample switch {
                    16 => BitConverter.ToInt16(b,at)/32768f, 32 => BitConverter.ToInt32(b,at)/2147483648f,
                    _ => ((b[at]<<8)|(b[at+1]<<16)|(b[at+2]<<24))/2147483648f };
                meter.Sample(Val(i),Val(i+f.BitsPerSample/8));
            }
        };
        return meter;
    }
    static bool Self() {
        bool Run(string kind) {
           const int rate=48000;
           var d=new StereoDetector(rate,600,800,1000,1200);
           var tone=new Tone(600,800);var block=new byte[480*4];
           for(int k=0;k<300;k++) {
               tone.Read(block,0,block.Length);
               for(int i=0;i<480;i++) {
                   float l=BitConverter.ToInt16(block,4*i)/32768f,r=BitConverter.ToInt16(block,4*i+2)/32768f;
                   if(kind=="silent") l=r=0;
                   if(kind=="right missing") r=0;
                   if(kind=="swapped") (l,r)=(r,l);
                   if(kind=="mixed") r+=l;
                   if(kind=="wrong route") l=(float)(.1*Math.Sin(2*Math.PI*(k*480+i)*1000/rate));
                   if((kind=="1.2s middle gap"&&k>=90&&k<210)||(kind=="0.3s middle gap"&&k>=90&&k<120)) l=r=0;
                   if(kind=="1.2s lost callbacks"&&k>=90&&k<210) continue;
                   d.Sample(l,r);
               }
           }
           bool expected=kind=="healthy";
           Console.WriteLine($"{(d.Pass==expected?"PASS":"FAIL")} {kind}: {d} => accepted={d.Pass}, expected={expected}");
           return d.Pass==expected;
        }
        return new[]{"healthy","silent","right missing","swapped","mixed","wrong route","1.2s middle gap","0.3s middle gap","1.2s lost callbacks"}.Select(Run).ToArray().All(v=>v);
    }
    static int Main(string[] args) {
       if(args.SequenceEqual(new[]{"--self-test"})) {bool ok=Self(); Console.WriteLine(ok?"PASS stereo detector and dropout regressions":"FAIL"); return ok?0:2;}
       if(!args.SequenceEqual(new[]{"--test-virtual-endpoints"})||!OperatingSystem.IsWindows()) {
          Console.Error.WriteLine("Windows x64 only. Close other audio apps and LisTalk. --test-virtual-endpoints plays four distinct synthetic channel tones on LisTalk virtual endpoints for three seconds and measures only frequency levels. No files, physical microphone, or default changes. --self-test is offline.");return 2;
       }
       try {
           using var en=new MMDeviceEnumerator();
           var devices=en.EnumerateAudioEndPoints(DataFlow.All,DeviceState.Active).ToList();
           try {
               MMDevice One(LisTalkRole role,DataFlow flow)=>devices.Single(d=>d.DataFlow==flow && DriverRouteRoles.Read(d)==role);
               var mic=One(LisTalkRole.Microphone,DataFlow.Capture);
               var feed=One(LisTalkRole.MicrophoneFeed,DataFlow.Render);
               var speaker=One(LisTalkRole.Speaker,DataFlow.Render);
               using var capture=new WasapiCapture(mic);
               using var loop=new WasapiLoopbackCapture(speaker);
               using var toMic=new WasapiOut(feed,AudioClientShareMode.Shared,true,40);
               using var toSpeaker=new WasapiOut(speaker,AudioClientShareMode.Shared,true,40);
               var m=Meter(capture,600,800,1000,1200);var l=Meter(loop,1000,1200,600,800);
               toMic.Init(new Tone(600,800));toSpeaker.Init(new Tone(1000,1200));
               using var stopped=new CountdownEvent(2);
               Exception? e1=null,e2=null;
               capture.RecordingStopped+=(_,e)=>{e1=e.Exception;stopped.Signal();};
               loop.RecordingStopped+=(_,e)=>{e2=e.Exception;stopped.Signal();};
               capture.StartRecording();loop.StartRecording();Thread.Sleep(300);
               toMic.Play();toSpeaker.Play();Thread.Sleep(3000);
               toMic.Stop();toSpeaker.Stop();capture.StopRecording();loop.StopRecording();
               if(!stopped.Wait(4000)||e1!=null||e2!=null) throw new Exception("Capture did not finish cleanly",e1??e2);
               Console.WriteLine($"mic receives feed: {m}; speaker loopback: {l}");
               bool ok=m.Pass && l.Pass; Console.WriteLine(ok?"PASS both routes / isolation":"FAIL signal / isolation");return ok?0:1;
           } finally { foreach(var d in devices) d.Dispose(); }
       } catch(Exception e) { Console.Error.WriteLine($"FAIL (no fallback): {e.Message}");return 1; }
    }
}
