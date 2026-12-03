using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Harmony.Core;
using Harmony.Runtime;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

// Bench only: the user-facing capture path and device preferences are not changed.
[SupportedOSPlatform("windows10.0.20348")]
internal static class WindowsProcessReplayCheck
{
    private const int Rate = 48000;
    private const int Quiet = Rate / 8;
    private const float SendGain = .008f;
    private static readonly float[] Marker = Enumerable.Range(0, Rate/15).Select(i =>
    {
        double t = i / (double)Rate;
        return (float)(.44 * Math.Sin(Math.PI * i / (Rate/15)) * Math.Sin(2*Math.PI*(450*t + 11000*t*t)));
    }).ToArray();

    private sealed record Packet(float[] Mono, long Received, long? Qpc, bool Broken);
    private sealed record At(int Sample, Packet Packet);
    private sealed record Frame(long Published, HarmonyFrame Value, bool Modeled, long? Sequence);

    public static async Task RunAsync(string[] args)
    {
        if (args.Length is not (6 or 7 or 8) || !int.TryParse(args[3],out int regionIndex) || regionIndex < 0 ||
            (args.Length == 8 && args[7] != "--bounded-gain"))
            throw new ArgumentException("Provide preview directory, manifest, track ID, window index, exact virtual render name and output. Optionally pass attenuation with --bounded-gain.");
        double attenuation = 0;
        if (args.Length >= 7 && (!double.TryParse(args[6], NumberStyles.Float, CultureInfo.InvariantCulture, out attenuation) ||
            !double.IsFinite(attenuation) || attenuation is < -60 or > 0))
            throw new ArgumentException("Test media attenuation must be between -60 and 0 dB.");
        var conditioner = args.Length == 8 ? new BoundedReplayGain() : null;
        float mediaGain = (float)Math.Pow(10,attenuation / 20);
        string package = Path.GetFullPath(args[0]);
        string manifest = Path.GetFullPath(args[1]);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        var track = doc.RootElement.GetProperty("tracks").EnumerateArray().Single(t => t.GetProperty("id").GetString()==args[2]);
        var window = track.GetProperty("windows")[regionIndex];
        double start = window.GetProperty("start").GetDouble(), end=window.GetProperty("end").GetDouble();
        double warm = window.TryGetProperty("preroll",out var p) ? p.GetDouble():6.0;
        bool native = track.TryGetProperty("nativeAudio",out var file) && file.ValueKind == JsonValueKind.String;
        string path = Path.Combine(Path.GetDirectoryName(manifest)!,native ? file.GetString()! : track.GetProperty("audio").GetString()!);
        using var pcm = File.OpenRead(path);
        string sha = Convert.ToHexStringLower(SHA256.HashData(pcm));
        if (sha != track.GetProperty(native ? "nativeSha256":"audioSha256").GetString())
            throw new InvalidDataException("The original WAV fingerprint changed.");
        float[] source = ReadStereo(path,start-warm,end);
        string output = Path.GetFullPath(args[5]);
        string timing = output + ".capture.json";
        if (File.Exists(output) || File.Exists(timing)) throw new IOException("Do not overwrite captured evidence.");
        using var devices = new MMDeviceEnumerator();
        // Never fall back to a physical speaker or the user's default endpoint.
        if (!args[4].Contains("VB-Audio Virtual Cable",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select the audited VB-Audio virtual cable endpoint explicitly.");
        using var endpoint = devices.EnumerateAudioEndPoints(DataFlow.Render,DeviceState.Active)
            .Single(d => d.FriendlyName == args[4]);

        using var model = LocalChordModel.TryCreateFromDirectory(package,traceTiming:true)
            ?? throw new InvalidOperationException("The default model package did not create a worker.");
        for (int attempt = 0; attempt < 110 && !model.IsReady; attempt++)
        {
            model.ThrowIfConfigurationRejected();
            await Task.Delay(100);
        }
        model.ThrowIfConfigurationRejected();
        if (!model.IsReady) throw new TimeoutException("The replay model did not warm up.");
        var requests = new List<ChordTiming>();
        var session = new HarmonySession(model, observeChordTiming: requests.Add);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(Rate,2);
        await using var recorder = await new WasapiRecorderBuilder().WithFormat(format).WithBufferLength(50)
            .WithProcessLoopback((uint)Environment.ProcessId,ProcessLoopbackMode.IncludeTargetProcessTree).BuildAsync();
        var pending = Channel.CreateUnbounded<Packet>();
        recorder.DataAvailable += (buffer, flags, _, qpc) =>
        {
            ReadOnlySpan<float> data = MemoryMarshal.Cast<byte,float>(buffer);
            var mono = new float[data.Length/2];
            if (mono.Length == 0) return;
            if (((uint)flags & 2u)==0)
                for (int i=0;i<mono.Length;i++) mono[i]=(data[2*i]+data[2*i+1])*.5f/SendGain;
            long recv=Stopwatch.GetTimestamp();
            long? sourceTime=qpc>0 && ((uint)flags&4u)==0 ? (long)(qpc*(Stopwatch.Frequency/10_000_000d)):null;
            pending.Writer.TryWrite(new(mono,recv,sourceTime,((uint)flags&1u)!=0));
        };
        recorder.RecordingStopped += (_,e) => pending.Writer.TryComplete(e.Exception);
        await using var player = new WasapiPlayerBuilder().WithDevice(endpoint).WithLatency(60).Build();
        player.Init(new StereoSamples(Render(source,mediaGain)).ToWaveProvider());
        var received = new List<float>();
        var packets = new List<At>();
        var frames = new List<Frame>();
        int begin=-1, fed=0, marker=-1, count=source.Length/2, errors=0;
        long origin=0;
        double maxClockError=0.0, maxEndAdjustment=0.0;
        bool first=true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(end-start+warm+12));
        recorder.StartRecording();
        try
        {
            await Task.Delay(350,deadline.Token);
            player.Play();
            await foreach (var packet in pending.Reader.ReadAllAsync(deadline.Token))
            {
                packets.Add(new(received.Count,packet));
                received.AddRange(packet.Mono);
                if (begin < 0)
                {
                    int firstTone=received.FindIndex(y=>Math.Abs(y)>.035);
                    if (firstTone<0 || received.Count<firstTone+Marker.Length+Rate/50) continue;
                    (marker, double similarity) = Find(received,Math.Max(0,firstTone-Rate/40), firstTone+Rate/50);
                    if (similarity < .94) throw new InvalidDataException($"Start pilot did not match ({similarity:F3}).");
                    begin=marker+Marker.Length+Quiet;
                }
                for (;fed<packets.Count;fed++)
                {
                    var pck=packets[fed];
                    int a=Math.Max(begin,pck.Sample), b=Math.Min(begin+count,pck.Sample+pck.Packet.Mono.Length);
                    if (a>=b) continue;
                    if (pck.Packet.Qpc is not long qpc || pck.Packet.Broken)
                    {
                        errors++;
                        continue;
                    }
                    long endTicks=qpc+SampleTicks(b-pck.Sample);
                    if (first) origin=qpc+SampleTicks(begin-pck.Sample);
                    maxClockError=Math.Max(maxClockError, Math.Abs(Stopwatch.GetElapsedTime(origin+SampleTicks(b-begin),endTicks).TotalSeconds));
                    long audioEnd = Math.Min(endTicks, pck.Packet.Received);
                    maxEndAdjustment = Math.Max(maxEndAdjustment, Stopwatch.GetElapsedTime(audioEnd, endTicks).TotalSeconds);
                    var input = new AudioBlock(pck.Packet.Mono[(a-pck.Sample)..(b-pck.Sample)],Rate,pck.Packet.Received,first,audioEnd);
                    first=false;
                    if (session.Push(conditioner?.Push(input) ?? input) is {} value && b-begin >= warm*Rate)
                        frames.Add(new(Stopwatch.GetTimestamp(),value,session.UsedChordModel,session.MatchingChordTimingSequence));
                }
                if (received.Count >= begin+count+Quiet+Marker.Length+Rate/15) break;
            }
        }
        finally
        {
            player.Stop();
            recorder.StopRecording();
        }
        if (begin<0 || origin==0 || errors!=0 || maxClockError>.020 || maxEndAdjustment>.020)
            throw new InvalidDataException($"Invalid WASAPI sample clock: packet errors={errors}, drift={maxClockError:F4}s, end adjustment={maxEndAdjustment:F4}s.");
        int expectedTail=begin+count+Quiet;
        var (tail, tailQuality)=Find(received,expectedTail-Rate/25,expectedTail+Rate/25);
        if (tailQuality<.94 || Math.Abs(tail-expectedTail)>Rate/200)
            throw new InvalidDataException($"The end pilot failed to verify sample alignment: shift={tail-expectedTail}, correlation={tailQuality:F3}.");
        var (agreement,levelRatio,captureRms)=SourceMatch(received,begin,source,mediaGain);
        if (agreement<.97 || Math.Abs(levelRatio-1)>.01 || frames.Count < 10*(end-start) || requests.Count==0)
            throw new InvalidDataException($"Invalid capture: correlation={agreement:F3}, amplitude ratio={levelRatio:F3}, frames={frames.Count}.");
        double AtClock(long ticks)=>start-warm+Stopwatch.GetElapsedTime(origin,ticks).TotalSeconds;
        var outputs=frames.Select(f=>new {
            Time=AtClock(f.Published), Label=f.Value.Chord?.Label??"N", Root=f.Value.Chord?.Root??-1,
            f.Modeled, f.Value.Level, f.Value.HasSignal, Bpm=f.Value.BeatsPerMinute, KeyTonic=f.Value.Key?.Tonic, KeyMinor=f.Value.Key?.Minor,
            CandidateTonic=f.Value.Candidate?.Tonic, CandidateMinor=f.Value.Candidate?.Minor, Signature=f.Value.Signature,
            KeyModeled=false, BeatTime=f.Value.Rhythm is {} rr ? AtClock(rr.BeatTime):(double?)null,
            BeatPeriod=f.Value.Rhythm?.Period, ChordTimingSequence=f.Sequence,
            DownbeatTime=f.Value.Rhythm?.DownbeatTime is long down ? AtClock(down):(double?)null,
            BeatsPerBar=f.Value.Rhythm?.BeatsPerBar
        }).ToArray();
        var timings=requests.Select(q=>new {q.Sequence,AudioEnd=AtClock(q.AudioEnd),Submitted=AtClock(q.Submitted),
            Ready=AtClock(q.Ready),Consumed=AtClock(q.Consumed),q.Candidates,q.Display,q.PreparedCqt,q.PitchViewCount,q.TorchThreads}).ToArray();
        File.WriteAllText(output,JsonSerializer.Serialize(new[]{new {Id=args[2],AudioSha256=sha,Regions=new[]{new {
            Start=start,End=end,Preroll=warm,SampleRate=Rate,Channels=2,Frames=outputs,ChordTimings=timings,ChordRequestPeriod=.25}}}}));
        var audit = new { Capture="WASAPI process loopback excluding other renderers", Render=endpoint.FriendlyName,
            OriginSample=begin, TailShiftSamples=tail-expectedTail, TailCorrelation=tailQuality, SourceCorrelation=agreement,
            MaximumClockErrorSeconds=maxClockError, MaximumEndAdjustmentSeconds=maxEndAdjustment,
            CaptureGain=SendGain, MediaAttenuationDb=attenuation,
            SourceLevelRatio=levelRatio, CapturedAnalysisRms=captureRms, NumberOfOutputs=outputs.Length,
            InputGainMode=conditioner is null ? "off" : "bounded-rms-v1", PeakAppliedGain=conditioner?.PeakAppliedGain ?? 1,
            BoostedBlocks=conditioner?.BoostedBlocks ?? 0 };
        File.WriteAllText(timing,JsonSerializer.Serialize(audit));
        Console.WriteLine(JsonSerializer.Serialize(audit));
    }

    private static long SampleTicks(int n)=>(long)Math.Round(n*(Stopwatch.Frequency/(double)Rate));

    private static float[] ReadStereo(string path,double begin,double end)
    {
        using var wav=new WaveFileReader(path);
        int channels=wav.WaveFormat.Channels;
        if (channels is not (1 or 2)) throw new InvalidDataException("Reference must have a mono or stereo native performance.");
        wav.Position=(long)Math.Round(begin*wav.WaveFormat.SampleRate)*wav.WaveFormat.BlockAlign;
        ISampleProvider samples=wav.ToSampleProvider();
        if (samples.WaveFormat.SampleRate!=Rate) samples=new WdlResamplingSampleProvider(samples,Rate);
        int frames=(int)Math.Round((end-begin)*Rate);
        var original=new float[frames*channels];
        int n=0;
        while(n<original.Length)
        {
            int got=samples.Read(original.AsSpan(n));
            if (got<=0) throw new InvalidDataException("The original window exceeds the WAV.");
            n+=got;
        }
        if (channels==2) return original;
        var stereo=new float[2*frames];
        for (int i=0;i<frames;i++) stereo[2*i]=stereo[2*i+1]=original[i];
        return stereo;
    }

    private static float[] Render(float[] source,float mediaGain)
    {
        var output=new float[source.Length+2*(3*Quiet+2*Marker.Length+Rate/4)];
        int first=2*Quiet, crop=first+Marker.Length+Quiet;
        for (int i=0;i<Marker.Length;i++)
        {
            output[2*(first+i)]=output[2*(first+i)+1]=Marker[i]*SendGain;
            int after=crop+source.Length/2+Quiet+i;
            output[2*after]=output[2*after+1]=Marker[i]*SendGain;
        }
        for (int i=0;i<source.Length;i++) output[2*crop+i]=source[i]*mediaGain*SendGain;
        return output;
    }

    private static (int Index,double Correlation) Find(List<float> wave,int left,int right)
    {
        double Test(int at,int step)
        {
            double ab=0,aa=0,bb=0;
            for (int j=0;j<Marker.Length;j+=step)
            {
                double a=wave[at+j],b=Marker[j];
                ab+=a*b;aa+=a*a;bb+=b*b;
            }
            return aa>0 ? ab/Math.Sqrt(aa*bb) : 0.0;
        }
        int best=-1;
        double corr=-2;
        right=Math.Min(right,wave.Count-Marker.Length);
        for(int i=Math.Max(0,left);i<=right;i+=4)
        {
            double c=Test(i,4);
            if(c>corr){best=i;corr=c;}
        }
        int coarse=best; corr=-2;
        for(int i=Math.Max(left,coarse-5);coarse>=0 && i<=Math.Min(right,coarse+5);i++)
        {
            double c=Test(i,1);
            if(c>corr){best=i;corr=c;}
        }
        return (best,corr);
    }

    private static (double Correlation,double GainRatio,double Rms) SourceMatch(List<float> capture,int offset,float[] stereo,float mediaGain)
    {
        double ab=0,aa=0,bb=0;
        int n=0;
        for(int i=0;i<stereo.Length/2;i+=3)
        {
            double a=capture[offset+i],b=(stereo[2*i]+stereo[2*i+1])*.5*mediaGain;
            ab+=a*b;aa+=a*a;bb+=b*b;
            n++;
        }
        if (aa==0 && bb==0 && n>0) return (1,1,0);
        return aa>0 && bb>0 ? (ab/Math.Sqrt(aa*bb), Math.Sqrt(aa/bb), Math.Sqrt(aa/n)) : (0,0,0);
    }

    private sealed class StereoSamples(float[] data) : ISampleProvider
    {
        private int _offset;
        public WaveFormat WaveFormat { get; }=WaveFormat.CreateIeeeFloatWaveFormat(Rate,2);
        public int Read(Span<float> buffer)
        {
            int n=Math.Min(data.Length-_offset,buffer.Length) & ~1;
            data.AsSpan(_offset,n).CopyTo(buffer);
            _offset+=n;
            return n;
        }
    }
}
