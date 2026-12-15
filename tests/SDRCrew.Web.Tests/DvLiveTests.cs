using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.DigitalVoice;
using Xunit;

namespace SDRCrew.Web.Tests;

// Live helpers for the digital voice tab (skipped unless the environment variables are set): record what the dongle receives on a repeater, then run the native receivers over the file
// and report when the voice arrives, to tell lost bursts (reception) from playback problems.
public class DvLiveTests
{
    [Fact] public async Task Capture_dv()
    {
        var spec = Environment.GetEnvironmentVariable("DV_CAPTURE"); if (string.IsNullOrEmpty(spec)) return;     // "430850000:60:77:0"  (Hz : seconds : ppm : gain tenths dB, 0 = auto)
        var p = spec.Split(':'); var hz = long.Parse(p[0]); var seconds = int.Parse(p[1]); var ppm = int.Parse(p[2]); var gain = int.Parse(p[3]);
        const int rate = 1_152_000; const long offset = 100_000;
        var port = await RtlTcpHub.Instance.EnsureAsync(0);
        using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var stream = client.GetStream();
        void Send(byte c, uint v) { stream.Write(new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }, 0, 5); }
        Send(0x02, rate); Send(0x03, gain > 0 ? 1u : 0u); if (gain > 0) Send(0x04, (uint)gain); Send(0x08, 0); Send(0x09, 0); Send(0x05, (uint)ppm); Send(0x01, (uint)(hz - offset));
        await Task.Delay(500);
        var path = Path.Combine(Environment.GetEnvironmentVariable("DV_OUT") ?? Path.GetTempPath(), $"dv_{hz}.cu8");
        var total = rate * 2 * seconds; var buf = new byte[65536]; var got = 0;
        using (var fs = File.Create(path))
            while (got < total) { var n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, total - got))); if (n <= 0) break; fs.Write(buf, 0, n); got += n; }
        Console.WriteLine($"DVCAPTURE {path} {got} bytes");
    }

    [Fact] public void Replay_dv()
    {
        var path = Environment.GetEnvironmentVariable("DV_REPLAY"); if (string.IsNullOrEmpty(path)) return;
        const int rate = 1_152_000; const int frames = 24_000;
        var down = new ChannelDownconverter(rate, 100_000, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        long outSamples = 0; var audio = new List<(double t, int n)>(); var events = new List<string>(); var pcmAll = new List<short>();
        double Now() => outSamples / 48000.0;
        var pipe = new NativeDvPipeline(l => events.Add($"{Now():0.00}s {l}"), (slot, tgt, src) => events.Add($"{Now():0.00}s CALL slot {slot} tg {tgt} src {src}"), pcm => { audio.Add((Now(), pcm.Length)); pcmAll.AddRange(pcm); });
        var re = new float[frames / 24 + 4]; var im = new float[re.Length]; var buffer = new byte[frames * 2];
        using var fs = File.OpenRead(path);
        while (fs.Read(buffer, 0, buffer.Length) == buffer.Length)
        {
            var n = down.Process(buffer, frames, re, im); outSamples += n;
            pipe.Process(re.AsSpan(0, n), im.AsSpan(0, n));
        }
        var secs = (int)Math.Ceiling(outSamples / 48000.0);
        Console.WriteLine($"DVREPLAY {secs} s, DMR {pipe.DmrFrames}, P25 {pipe.P25Frames}, NXDN {pipe.NxdnFrames}, YSF {pipe.YsfFrames}, DSTAR {pipe.DStarFrames}, M17 {pipe.M17Frames}, audio packets {audio.Count}, voice ms {audio.Sum(a => a.n) / 8}, predicted superframes");
        foreach (var e in events.Take(60)) Console.WriteLine("DVEVENT " + e);
        // voice per second (8 kHz samples): a call is continuous, holes are lost bursts
        var line = "";
        for (var s = 0; s < secs; s++) line += (audio.Where(a => a.t >= s && a.t < s + 1).Sum(a => a.n) / 8).ToString().PadLeft(5);
        Console.WriteLine("DVVOICE ms of voice per second: " + line);
        var wavPath = Path.ChangeExtension(path, ".ours.wav");
        using (var o = new BinaryWriter(File.Create(wavPath)))
        {
            o.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); o.Write(36 + pcmAll.Count * 2); o.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); o.Write(16); o.Write((short)1); o.Write((short)1); o.Write(8000); o.Write(16000); o.Write((short)2); o.Write((short)16);
            o.Write(System.Text.Encoding.ASCII.GetBytes("data")); o.Write(pcmAll.Count * 2); foreach (var v in pcmAll) o.Write(v);
        }
        // what the sound player (GatedSource) would do with this stream: plays once `prebuffer` ms are queued, an underrun goes back to waiting for them
        foreach (var prebuffer in new[] { 240, 120, 60, 0 })
        {
            double queued = 0, last = 0, silent = 0; var primed = prebuffer == 0; var underruns = 0;
            foreach (var (t, n) in audio)
            {
                var dt = (t - last) * 1000; last = t;
                if (dt > 1500) { queued = 0; primed = prebuffer == 0; }      // the end of a call: not an underrun of the call itself
                if (primed) { if (queued >= dt) queued -= dt; else { silent += dt - queued; queued = 0; primed = prebuffer == 0; underruns++; } }
                else if (queued < prebuffer) { /* waiting */ }
                queued += n / 8.0;                        // ms of audio added (8 kHz stereo packets: n samples per channel)
                if (!primed && queued >= prebuffer) primed = true;
            }
            Console.WriteLine($"DVPLAYER prebuffer {prebuffer} ms: underruns {underruns}");
        }
    }
    // Real time, the same chain as the tab (hub -> downconverter -> native receivers): how regularly do the I/Q blocks and the decoded voice arrive? Stalls here would be heard as choppy audio.
    [Fact] public async Task Live_dv_jitter()
    {
        var spec = Environment.GetEnvironmentVariable("DV_LIVE"); if (string.IsNullOrEmpty(spec)) return;     // "430850000:240:77"
        var p = spec.Split(':'); var hz = long.Parse(p[0]); var seconds = int.Parse(p[1]); var ppm = int.Parse(p[2]);
        const int rate = 1_152_000; const int frames = 24_000; const long offset = 100_000;
        var port = await RtlTcpHub.Instance.EnsureAsync(0);
        using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var stream = client.GetStream();
        void Send(byte c, uint v) { stream.Write(new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }, 0, 5); }
        Send(0x02, rate); Send(0x03, 0); Send(0x08, 0); Send(0x09, 0); Send(0x05, (uint)ppm); Send(0x01, (uint)(hz - offset));
        var down = new ChannelDownconverter(rate, offset, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var audioAt = new List<double>(); var audioLen = new List<int>(); var calls = new List<string>();
        var pipe = new NativeDvPipeline(_ => { }, (slot, tgt, src) => calls.Add($"{sw.Elapsed.TotalSeconds:0.0}s tg {tgt} src {src}"), pcm => { audioAt.Add(sw.Elapsed.TotalSeconds); audioLen.Add(pcm.Length); });
        var re = new float[frames / 24 + 4]; var im = new float[re.Length]; var buffer = new byte[frames * 2];
        var readGaps = new List<double>(); var last = sw.Elapsed.TotalSeconds; var procMs = new List<double>();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            var got = 0; while (got < buffer.Length) { var n = await stream.ReadAsync(buffer.AsMemory(got, buffer.Length - got)); if (n <= 0) break; got += n; }
            if (got < buffer.Length) break;
            var now = sw.Elapsed.TotalSeconds; readGaps.Add((now - last) * 1000); last = now;
            var t0 = sw.Elapsed.TotalMilliseconds;
            var m = down.Process(buffer, frames, re, im); pipe.Process(re.AsSpan(0, m), im.AsSpan(0, m));
            procMs.Add(sw.Elapsed.TotalMilliseconds - t0);
        }
        readGaps.Sort(); procMs.Sort();
        Console.WriteLine($"DVJITTER blocks {readGaps.Count}: interval ms median {readGaps[readGaps.Count / 2]:0.0}, p99 {readGaps[(int)(readGaps.Count * 0.99)]:0.0}, max {readGaps[^1]:0.0}, over 60 ms: {readGaps.Count(g => g > 60)}, over 150 ms: {readGaps.Count(g => g > 150)}");
        Console.WriteLine($"DVJITTER processing ms median {procMs[procMs.Count / 2]:0.00}, p99 {procMs[(int)(procMs.Count * 0.99)]:0.00}, max {procMs[^1]:0.00}");
        // gaps of the decoded voice inside a run of voice (a run = packets less than 400 ms apart)
        var gaps = new List<double>(); for (var i = 1; i < audioAt.Count; i++) { var g = (audioAt[i] - audioAt[i - 1]) * 1000; if (g < 400) gaps.Add(g); }
        gaps.Sort();
        if (gaps.Count > 0) Console.WriteLine($"DVJITTER voice packets {audioAt.Count}, gap ms median {gaps[gaps.Count / 2]:0}, p99 {gaps[(int)(gaps.Count * 0.99)]:0}, max {gaps[^1]:0}, over 120 ms: {gaps.Count(g => g > 120)}");
        else Console.WriteLine("DVJITTER no voice packets");
        foreach (var c in calls.Take(15)) Console.WriteLine("DVJITTER call " + c);
        // the sound player: plays when `prebuffer` ms are queued; an underrun waits for `rePrime` ms. Counted inside calls only (packets less than 1.5 s apart).
        foreach (var (prebuffer, rePrime) in new[] { (240, 240), (240, 100) })
        {
            double queued = 0, prev = 0, silent = 0; var primed = false; var underruns = 0;
            for (var i = 0; i < audioAt.Count; i++)
            {
                var dt = (audioAt[i] - prev) * 1000; prev = audioAt[i];
                if (dt > 1500) { queued = 0; primed = false; }
                else if (primed) { if (queued >= dt) queued -= dt; else { silent += dt - queued; queued = 0; primed = false; underruns++; } }
                queued += audioLen[i] / 8.0;
                var need = underruns == 0 ? prebuffer : rePrime;
                if (!primed && queued >= (dt > 1500 || i == 0 ? prebuffer : need)) primed = true;
            }
            Console.WriteLine($"DVJITTER player prebuffer {prebuffer} / re-prime {rePrime}: underruns in calls {underruns}, silence {silent:0} ms");
        }
    }
    // Per 10 seconds: how many superframes start (voice sync found) against how many were expected, and the bursts handed on; shows whether the losses are missed syncs or something else.
    [Fact] public void Analyze_dv()
    {
        var path = Environment.GetEnvironmentVariable("DV_ANALYZE"); if (string.IsNullOrEmpty(path)) return;
        const int rate = 1_152_000; const int frames = 24_000;
        var down = new ChannelDownconverter(rate, 100_000, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        var rx = new SDRCrew.Web.Services.DigitalVoice.Native.DmrReceiver(48000);
        long outSamples = 0; var syncs = new SortedDictionary<int, int>(); var bursts = new SortedDictionary<int, int>(); var data = new SortedDictionary<int, int>();
        rx.VoiceBurstReceived += b => { var k = (int)(outSamples / 48000.0 / 10); bursts[k] = bursts.GetValueOrDefault(k) + 1; if (b.Index == 0) syncs[k] = syncs.GetValueOrDefault(k) + 1; };
        rx.BurstReceived += b => { if (b.Kind == SDRCrew.Web.Services.DigitalVoice.Native.DmrBurstKind.DataSync) { var k = (int)(outSamples / 48000.0 / 10); data[k] = data.GetValueOrDefault(k) + 1; } };
        var re = new float[frames / 24 + 4]; var im = new float[re.Length]; var buffer = new byte[frames * 2];
        using var fs = File.OpenRead(path);
        while (fs.Read(buffer, 0, buffer.Length) == buffer.Length) { var n = down.Process(buffer, frames, re, im); outSamples += n; rx.Process(re.AsSpan(0, n), im.AsSpan(0, n)); }
        var line = "";
        for (var k = 0; k <= (int)(outSamples / 480000); k++) line += $"[{k * 10}s sync {syncs.GetValueOrDefault(k)} bursts {bursts.GetValueOrDefault(k)} data {data.GetValueOrDefault(k)} ] ";
        Console.WriteLine("DVANALYZE " + line + $"");
    }
    // Quality of the vocoder frames: how many carry errors the code could not correct (those are repeated or muted, and are heard as breaks in the speech)
    [Fact] public void Analyze_ambe()
    {
        var path = Environment.GetEnvironmentVariable("DV_AMBE"); if (string.IsNullOrEmpty(path)) return;
        const int rate = 1_152_000; const int frames = 24_000;
        var down = new ChannelDownconverter(rate, 100_000, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        var rx = new SDRCrew.Web.Services.DigitalVoice.Native.DmrReceiver(48000);
        var dec = new SDRCrew.Web.Services.DigitalVoice.Native.AmbePlus2Decoder();
        var status = new int[8]; var errs = new int[16]; var total = 0; long outSamples = 0; var perWindow = new SortedDictionary<int, (int ok, int bad)>();
        rx.VoiceBurstReceived += b =>
        {
            if (b.Privacy == true) return;
            foreach (var f in b.VocoderBits)
            {
                dec.Decode(f); total++; status[Math.Clamp(dec.LastStatus, 0, 7)]++; errs[Math.Clamp(dec.LastErrors, 0, 15)]++;
                var w = (int)(outSamples / 48000.0 / 30); var cur = perWindow.GetValueOrDefault(w);
                perWindow[w] = dec.LastStatus == 0 ? (cur.ok + 1, cur.bad) : (cur.ok, cur.bad + 1);
            }
        };
        var re = new float[frames / 24 + 4]; var im = new float[re.Length]; var buffer = new byte[frames * 2];
        using var fs = File.OpenRead(path);
        while (fs.Read(buffer, 0, buffer.Length) == buffer.Length) { var n = down.Process(buffer, frames, re, im); outSamples += n; rx.Process(re.AsSpan(0, n), im.AsSpan(0, n)); }
        Console.WriteLine($"DVAMBE frames {total}: status normal {status[0]}, erasure {status[2]}, tone {status[3]}, too many errors {status[4]}");
        Console.WriteLine("DVAMBE corrected-errors histogram (Golay, first words): " + string.Join(" ", errs.Select((c, i) => $"{i}:{c}")));
        Console.WriteLine("DVAMBE per 30 s (ok/bad): " + string.Join(" ", perWindow.Select(k => $"{k.Key * 30}s {k.Value.ok}/{k.Value.bad}")));
    }
    // FM discriminator audio (48 kHz mono, 16 bit) of a recording, the input dsd-neo takes as a wav file: the same decoding of the same samples by a reference program.
    [Fact] public void Export_discriminator_wav()
    {
        var path = Environment.GetEnvironmentVariable("DV_EXPORT"); if (string.IsNullOrEmpty(path)) return;
        const int rate = 1_152_000; const int frames = 24_000;
        var down = new ChannelDownconverter(rate, 100_000, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        var re = new float[frames / 24 + 4]; var im = new float[re.Length]; var buffer = new byte[frames * 2]; var pcm = new List<short>();
        float pr = 1, pi = 0;
        using (var fs = File.OpenRead(path))
            while (fs.Read(buffer, 0, buffer.Length) == buffer.Length)
            {
                var n = down.Process(buffer, frames, re, im);
                for (var k = 0; k < n; k++) { var d = Math.Atan2(im[k] * pr - re[k] * pi, re[k] * pr + im[k] * pi); pr = re[k]; pi = im[k]; pcm.Add((short)Math.Clamp(d / 0.33 * 16000, -32000, 32000)); }
            }
        var outPath = Path.ChangeExtension(path, ".disc.wav");
        using (var o = new BinaryWriter(File.Create(outPath)))
        {
            o.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); o.Write(36 + pcm.Count * 2); o.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); o.Write(16); o.Write((short)1); o.Write((short)1); o.Write(48000); o.Write(96000); o.Write((short)2); o.Write((short)16);
            o.Write(System.Text.Encoding.ASCII.GetBytes("data")); o.Write(pcm.Count * 2); foreach (var v in pcm) o.Write(v);
        }
        Console.WriteLine("DVEXPORT " + outPath);
    }
    // The Panadapter's DIG mode as the app runs it: I/Q blocks of 2048 samples at 2.048 MS/s through a small queue to a worker thread. Counts what is dropped on the way and what is decoded.
    [Fact] public async Task Live_panadapter_dv()
    {
        var spec = Environment.GetEnvironmentVariable("PAN_LIVE"); if (string.IsNullOrEmpty(spec)) return;     // "430850000:90:77"
        var p = spec.Split(':'); var hz = long.Parse(p[0]); var seconds = int.Parse(p[1]); var ppm = int.Parse(p[2]);
        const int rate = 2_048_000; const int block = 2048; const long offset = 300_000;
        var port = await RtlTcpHub.Instance.EnsureAsync(0);
        using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var stream = client.GetStream();
        void Send(byte c, uint v) { stream.Write(new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }, 0, 5); }
        Send(0x02, rate); Send(0x03, 0); Send(0x08, 0); Send(0x09, 0); Send(0x05, (uint)ppm); Send(0x01, (uint)(hz - offset));
        var voiceSamples = 0L; var lines = new List<string>();
        var dec = new PanadapterDvDecoder(rate, offset, l => { lock (lines) lines.Add(l); }, pcm => Interlocked.Add(ref voiceSamples, pcm.Length));
        var queue = System.Threading.Channels.Channel.CreateBounded<byte[]>(new System.Threading.Channels.BoundedChannelOptions(64) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
        long written = 0, processed = 0; var procMs = new List<double>();
        var worker = Task.Run(async () => { await foreach (var b in queue.Reader.ReadAllAsync()) { var t0 = System.Diagnostics.Stopwatch.GetTimestamp(); dec.ProcessIq(b, b.Length / 2); procMs.Add(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds); processed++; } });
        var sw = System.Diagnostics.Stopwatch.StartNew(); var buf = new byte[block * 2]; byte[]? acc = null; var accFrames = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            var got = 0; while (got < buf.Length) { var n = await stream.ReadAsync(buf.AsMemory(got, buf.Length - got)); if (n <= 0) break; got += n; }
            if (got < buf.Length) break;
            // gathered into chunks of 32 ms like the app does
            var off = 0; while (off < block) { acc ??= new byte[65536 * 2]; var take = Math.Min(block - off, 65536 - accFrames); Buffer.BlockCopy(buf, off * 2, acc, accFrames * 2, take * 2); accFrames += take; off += take; if (accFrames == 65536) { queue.Writer.TryWrite(acc); acc = null; accFrames = 0; written++; } }
        }
        queue.Writer.TryComplete(); await worker; procMs.Sort();
        Console.WriteLine($"PANDV blocks written {written}, processed {processed}, dropped {written - processed} ({100.0 * (written - processed) / Math.Max(1, written):0.0} %); processing ms median {procMs[procMs.Count / 2]:0.000}, p99 {procMs[(int)(procMs.Count * 0.99)]:0.000}, max {procMs[^1]:0.0}");
        Console.WriteLine($"PANDV frames {dec.Frames}, voice {Interlocked.Read(ref voiceSamples) / 8} ms, events {lines.Count}");
        lock (lines) foreach (var l in lines.Take(8)) Console.WriteLine("PANDV " + l);
    }
}
