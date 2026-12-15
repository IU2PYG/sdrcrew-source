using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Dsp;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Listens to one amateur-satellite downlink and tries every known frame format at once (<see cref="SatFrames.Formats"/> and the AO-40 FEC code). The signal is FM-demodulated
    /// FSK (a dongle's raw IQ through <see cref="ProcessIq"/>, or the audio of an FM receiver through <see cref="ProcessAudio"/>): symbol clocks at each baud rate feed sync-word framers.
    /// Frames are reported only when their own check (CRC or Reed-Solomon) passed.
    /// </summary>
    public sealed class SatHamLive
    {
        public sealed record Frame(string Satellite, byte[] Data, string Text);
        public event Action<Frame>? FrameDecoded;
        public int FrameCount { get; private set; }

        private sealed class Lane
        {
            public double Baud; public FskSymbolClock Clock = null!;
            public List<SyncFramer> Framers = new(), NrziFramers = new();
            public AmsatEaFramer? Ea; public FskSymbolClock? EaClock; public List<FskSymbolClock>? SkyClocks; public bool PrevBit; public bool KeepSoft; public List<float> Soft = new();
        }
        private readonly List<Lane> _lanes = new(); private readonly ChannelDownconverter? _down; private readonly int _rate;
        private float[] _re = Array.Empty<float>(), _im = Array.Empty<float>(); private float _pr = 1, _pi; private double _mean;
        private readonly Dictionary<string, long> _recent = new(); private long _n;
        private readonly List<FskSymbolClock> _uspClocks = new();
        private readonly List<BpskPacketReceiver> _bpsk = new();
        private const double BpskCarrierHz = 12_000;               // where raw IQ is moved to, as an audio subcarrier, for the BPSK receivers
        private double _bpskPhase;

        /// <summary>Not usable live (they need an audio subcarrier or a different front end) or not yet understood: left out of the bank.</summary>
        private static readonly HashSet<string> Skipped = new() { "S-NET", "NuSat-1", "NGHam 2400", "AAUSAT-4 9600" };

        private SatHamLive(int rate, ChannelDownconverter? down)
        {
            _rate = rate; _down = down;
            foreach (var g in SatFrames.Formats.Where(f => !Skipped.Contains(f.Name)).GroupBy(f => f.Baud))
            {
                if (g.Key * 3 > rate) continue;
                var lane = new Lane { Baud = g.Key };
                foreach (var fmt in g)
                {
                    var f = fmt; var fr = new SyncFramer(fmt.Sync, fmt.SyncBits, fmt.MaxErrors, fmt.TakeBytes, fmt.Decode) { HeadBytes = fmt.HeadBytes, HeadOk = fmt.HeadOk };
                    fr.OnFrame = d => Report(f.Name, d);
                    (fmt.Nrzi ? lane.NrziFramers : lane.Framers).Add(fr);
                }
                _lanes.Add(lane);
            }
            // AO-40 FEC (SMOG-P, ATL-1...): the soft symbols are kept per baud and searched for the interleaved sync vector
            foreach (var baud in new[] { 1250, 2500, 5000 })
            {
                if (baud * 3 > rate) continue;
                var lane = _lanes.FirstOrDefault(x => x.Baud == baud); if (lane == null) { lane = new Lane { Baud = baud }; _lanes.Add(lane); }
                lane.KeepSoft = true;
            }
            // AMSAT-EA (HADES-R/ICM/SA/L, GENESIS-M, MARIA-G, UNNE-1): 200 and 800 bit/s FSK, own framer (sync, scrambler, CRC over the scrambled bytes)
            foreach (var baud in new[] { 200, 800 })
            {
                if (baud * 3 > rate) continue;
                var lane = _lanes.FirstOrDefault(x => x.Baud == baud); if (lane == null) { lane = new Lane { Baud = baud }; _lanes.Add(lane); }
                var ea = new AmsatEaFramer(); ea.OnFrame = f => Report("AMSAT-EA", f.Body, AmsatEa.Describe(f)); lane.Ea = ea;
                lane.EaClock = new FskSymbolClock(rate, baud, 0.75) { OnSymbol = v => ea.PushBit(v > 0) };      // its own clock on the raw audio: a second mean-removal in front of it distorts the long packets
            }
            // Skylink (Foresail-1p and other Aalto-protocol missions): 9600 baud, sync 1ACFFC1D, Golay length, CCSDS whitening, Reed-Solomon (255,223); the frame is a Skylink packet whose telemetry has built-in layouts
            if (9600 * 3 <= rate)
            {
                var lane = _lanes.FirstOrDefault(x => x.Baud == 9600); if (lane == null) { lane = new Lane { Baud = 9600 }; _lanes.Add(lane); }
                // GMSK at 9600 is sensitive to the clock loop settings: 15 clocks (filter width x loop gain), each with its own deframer, together find every frame a single one misses (checked on 3 real recordings)
                lane.SkyClocks = new();
                foreach (var cut in new[] { 0.5, 0.6, 0.75, 0.9, 1.1 })
                {
                    FskSymbolClock? lead = null;                  // one filter per width, shared by the three loop settings
                    foreach (var kp in new[] { 0.01, 0.02, 0.04 })
                    {
                        var de = new Ax100Deframer(Ax100Deframer.SkylinkSync); de.OnFrame = (d, fixedBytes) => Report("Skylink", d, DescribeSkylink(d, fixedBytes));
                        var usp = NewUsp();                       // USP and Geoscan at 9600 share these clocks
                        var geo = new SyncFramer(0x930B51DE, 32, 3, 74, f => SatFrames.Geoscan(f, 72));
                        geo.OnFrame = d => Report("Geoscan", d);
                        var ax = NewAx25(9600); var ax100 = NewAx100(9600);
                        var clk = new FskSymbolClock(rate, 9600, cut) { Kp = kp, Ki = kp * 0.01 }; clk.OnSymbol = v => { de.PushSoft(v); usp.PushSoft(v); geo.PushSoft(v); ax(v); ax100(v); };
                        if (lead == null) { lead = clk; lane.SkyClocks.Add(clk); } else lead.AddFollower(clk);
                    }
                }
            }
            // AX.25 as BPSK (TEVEL and many others), 1200 and 9600 baud
            var spectra = new BpskPacketReceiver.SpectrumCache();
            foreach (var baud in new[] { 1200, 9600 })
            {
                if (baud * 5 > rate) continue;
                var rx = new BpskPacketReceiver(rate, baud) { Spectra = spectra }; var b = baud;
                rx.OnFrame = (d, _) => ReportAx25("AX.25 BPSK " + b, d); _bpsk.Add(rx);
            }
            // AX.25 as FSK at 1200 (G3RUH), 2400 and 4800 baud, and USP (SPUTNIX cubesats) at 2400 and 4800
            foreach (var baud in new[] { 1200, 2400, 4800 })
            {
                if (baud * 3 > rate) continue;
                foreach (var cut in new[] { 0.5, 0.75, 1.1 })
                {
                    FskSymbolClock? lead = null;
                    foreach (var kp in new[] { 0.01, 0.02, 0.04 })
                    {
                        var ax = NewAx25(baud); var ax100 = NewAx100(baud); var usp = baud > 1200 ? NewUsp() : null;
                        var clk = new FskSymbolClock(rate, baud, cut) { Kp = kp, Ki = kp * 0.01, OnSymbol = v => { usp?.PushSoft(v); ax(v); ax100(v); } };
                        if (lead == null) { lead = clk; _uspClocks.Add(clk); } else lead.AddFollower(clk);
                    }
                }
            }
            foreach (var lane in _lanes) { var l = lane; lane.Clock = new FskSymbolClock(rate, lane.Baud, 0.75) { OnSymbol = s => OnSymbol(l, s) }; }
        }

        /// <summary>For FM-demodulated audio at <paramref name="audioRate"/> (a receiver's output, a recording).</summary>
        public static SatHamLive ForAudio(int audioRate) => new(audioRate, null);

        /// <summary>For raw IQ (unsigned 8-bit pairs) of a dongle tuned on the downlink; <paramref name="offsetHz"/> is the signal minus the tuned frequency.</summary>
        public static SatHamLive ForIq(int iqRate, double offsetHz = 0)
        {
            var down = new ChannelDownconverter(iqRate, offsetHz, boxcar: 8, firDecimation: 4, cutoffHz: 12_000, taps: 255);
            return new SatHamLive(down.OutputRate, down);
        }

        public void ProcessIq(byte[] iq, int frames)
        {
            if (_down == null) return;
            for (var off = 0; off < frames; off += 65536)
            {
                var chunk = Math.Min(65536, frames - off); var tmp = new byte[chunk * 2]; Buffer.BlockCopy(iq, off * 2, tmp, 0, tmp.Length);
                var need = chunk / (_down.InputRate / _down.OutputRate) + 8; if (_re.Length < need) { _re = new float[need]; _im = new float[need]; }
                var n = _down.Process(tmp, chunk, _re, _im); var a = new float[n];
                for (var i = 0; i < n; i++)
                {
                    a[i] = (float)Math.Clamp(Math.Atan2(_im[i] * _pr - _re[i] * _pi, _re[i] * _pr + _im[i] * _pi), -1.5, 1.5); _pr = _re[i]; _pi = _im[i];
                }
                Process(a);
                if (_bpsk.Count == 0) continue;
                var sub = new float[n]; var step = 2 * Math.PI * BpskCarrierHz / _rate;
                for (var i = 0; i < n; i++)
                {
                    sub[i] = (float)(_re[i] * Math.Cos(_bpskPhase) - _im[i] * Math.Sin(_bpskPhase));
                    _bpskPhase += step; if (_bpskPhase > Math.PI) _bpskPhase -= 2 * Math.PI;
                }
                foreach (var rx in _bpsk) rx.Process(sub);
            }
        }

        /// <summary>Receiver audio: FM-demodulated for the FSK formats, or an SSB receiver's audio for the BPSK ones (each ignores the other kind).</summary>
        public void ProcessAudio(ReadOnlySpan<float> audio)
        {
            Process(audio);
            foreach (var rx in _bpsk) rx.Process(audio);
        }

        private void Process(ReadOnlySpan<float> audio)
        {
            var x = new float[audio.Length];
            for (var i = 0; i < x.Length; i++) { _mean += (audio[i] - _mean) * 0.0005; x[i] = (float)(audio[i] - _mean); }
            foreach (var lane in _lanes) { if (lane.Framers.Count + lane.NrziFramers.Count > 0 || lane.KeepSoft) lane.Clock.Push(x); lane.EaClock?.Push(audio); if (lane.SkyClocks != null) foreach (var c in lane.SkyClocks) c.Push(audio); }
            foreach (var c in _uspClocks) c.Push(audio);
            _n += audio.Length;
            // AO-40: look for the long frame (5200 symbols) once a window of that size plus margin has been collected, keep the tail so a frame cut by the window is found next time
            foreach (var lane in _lanes.Where(l => l.KeepSoft))
                if (lane.Soft.Count >= 11000)
                {
                    foreach (var f in Ao40Fec.Decode(lane.Soft)) Report(f.Short ? "AO-40 FEC (short)" : "AO-40 FEC", f.Data);
                    lane.Soft.RemoveRange(0, lane.Soft.Count - 5300);
                }
        }

        /// <summary>End of a recording: frames still waiting for their last bytes are tried with what arrived, and the AO-40 window is searched once more.</summary>
        public void Flush()
        {
            foreach (var lane in _lanes)
            {
                foreach (var f in lane.Framers) f.Finish();
                foreach (var f in lane.NrziFramers) f.Finish();
                lane.Ea?.Finish();
                if (lane.KeepSoft) foreach (var f in Ao40Fec.Decode(lane.Soft)) Report(f.Short ? "AO-40 FEC (short)" : "AO-40 FEC", f.Data);
            }
        }

        private void OnSymbol(Lane lane, float s)
        {
            foreach (var f in lane.Framers) f.PushSoft(s);
            if (lane.NrziFramers.Count > 0) { var b = s > 0; var o = b == lane.PrevBit; lane.PrevBit = b; foreach (var f in lane.NrziFramers) f.PushBit(o); }
            if (lane.KeepSoft) lane.Soft.Add(s);
        }

        private void Report(string name, byte[] data, string? text = null)
        {
            var key = name + Convert.ToHexString(data);          // the whole frame: image blocks can differ only far from the start
            if (_recent.TryGetValue(key, out var at) && _n - at < (long)_rate * 8) return;
            _recent[key] = _n;
            if (_recent.Count > 200) foreach (var k in _recent.Where(kv => _n - kv.Value > (long)_rate * 20).Select(kv => kv.Key).ToList()) _recent.Remove(k);
            FrameCount++; FrameDecoded?.Invoke(new Frame(name, data, text ?? Describe(name, data)));
        }

        /// <summary>The two HDLC readings of a symbol stream (with and without the G3RUH descrambler).</summary>
        private Action<float> NewAx25(int baud)
        {
            var plain = new BpskPacketReceiver.Hdlc(false); var scrambled = new BpskPacketReceiver.Hdlc(true); var name = "AX.25 " + baud;
            plain.OnFrame = d => ReportAx25(name, d); scrambled.OnFrame = d => ReportAx25(name, d);
            plain.Accept = LooksLikeAx25; scrambled.Accept = LooksLikeAx25;
            return v => { plain.PushSoft(v); scrambled.PushSoft(v); };
        }

        // With this many deframers on noise a CRC-16 passes by chance now and then: the two addresses must also look like callsigns.
        private void ReportAx25(string name, byte[] d)
        {
            if (!LooksLikeAx25(d)) return;
            var sb = new StringBuilder(name).Append(" · ").Append(Ax25Text.Describe(d));
            foreach (var line in SatTelemetry.Describe(d)) sb.Append((char)10).Append(line);
            Report("AX.25", d, sb.ToString());
        }

        internal static bool LooksLikeAx25(byte[] d)
        {
            if (d.Length < 16) return false;
            for (var i = 0; i < 14; i++)
            {
                if (i is 6 or 13) continue;                        // SSID bytes
                var c = (char)(d[i] >> 1);
                if ((d[i] & 1) != 0 || !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or ' ' or '-')) return false;      // TEVEL writes TVL2-3 as the callsign
            }
            return (d[6] & 1) == 0;
        }

        /// <summary>The two modes of the GomSpace AX100 radios on one symbol stream: ASM + Golay length, and G3RUH-scrambled Reed-Solomon.</summary>
        private Action<float> NewAx100(int baud)
        {
            var golay = new Ax100Deframer(); var rs = new Ax100RsDeframer();
            golay.OnFrame = (d, _) => Report("AX100", d, DescribeAx100("AX100 " + baud, d));
            rs.OnFrame = (d, _) => Report("AX100", d, DescribeAx100("AX100-RS " + baud, d));
            return v => { golay.PushSoft(v); rs.PushSoft(v); };
        }

        private static string DescribeAx100(string name, byte[] d)
        {
            var sb = new StringBuilder(name).Append(" · CSP · ").Append(d.Length).Append(" B · ").Append(Convert.ToHexString(d.Take(24).ToArray()));
            if (d.Length > 24) sb.Append('…');
            foreach (var line in SatTelemetry.DescribeCsp(d)) sb.Append((char)10).Append(line);
            return sb.ToString();
        }

        private UspDeframer NewUsp()
        {
            var usp = new UspDeframer();
            usp.OnFrame = (d, fixedBytes) => Report("USP", d, DescribeUsp(d, fixedBytes));
            return usp;
        }

        private static string DescribeUsp(byte[] d, int fixedBytes)
        {
            var sb = new StringBuilder("USP");
            if (d.Length >= 16) sb.Append(" · ").Append(Ax25Call(d, 7)).Append(" → ").Append(Ax25Call(d, 0));
            sb.Append(" · ").Append(d.Length).Append(" B");
            if (fixedBytes > 0) sb.Append(" · ").Append(fixedBytes).Append(" byte corretti dal Reed-Solomon");
            sb.Append(" · ").Append(Convert.ToHexString(d.Take(24).ToArray())); if (d.Length > 24) sb.Append('…');
            foreach (var line in SatTelemetry.Describe(d)) sb.Append((char)10).Append(line);
            return sb.ToString();
        }

        private static string Ax25Call(byte[] d, int at)
        {
            var call = new string(d.Skip(at).Take(6).Select(b => (b >> 1) is >= 0x20 and < 0x7F ? (char)(b >> 1) : '?').ToArray()).TrimEnd();
            var ssid = (d[at + 6] >> 1) & 15;
            return ssid == 0 ? call : call + "-" + ssid;
        }

        private static string DescribeSkylink(byte[] d, int fixedBytes)
        {
            var id = d.Length > 7 && (d[0] & 7) is >= 3 and <= 7 && d.Length >= 1 + (d[0] & 7) ? new string(d.Skip(1).Take(d[0] & 7).Select(b => b >= 0x20 && b < 0x7F ? (char)b : '?').ToArray()) : "?";
            var sb = new StringBuilder("Skylink · ").Append(id).Append(" · ").Append(d.Length).Append(" B");
            if (d.Length > 7) sb.Append(" · canale virtuale ").Append(d[7] & 3);        // low two bits of the flags byte (the public spec marks the exact bit layout as unsure; on real frames housekeeping is 1, the amateur repeater 3)
            if (fixedBytes > 0) sb.Append(" · ").Append(fixedBytes).Append(" byte corretti dal Reed-Solomon");
            sb.Append(" · ").Append(Convert.ToHexString(d.Take(24).ToArray())); if (d.Length > 24) sb.Append('…');
            foreach (var line in SatTelemetry.Describe(d)) sb.Append((char)10).Append(line);
            return sb.ToString();
        }

        /// <summary>One line for a person: the satellite, the length, then what can be read in the bytes.</summary>
        public static string Describe(string name, byte[] d)
        {
            var sb = new StringBuilder(name).Append(" · ").Append(d.Length).Append(" B · ");
            var text = new string(d.Take(48).Select(b => b >= 0x20 && b < 0x7F ? (char)b : '.').ToArray());
            if (name == "FOSSASAT-2" && d.Length > 11) sb.Append(text, 0, 10).Append(" funzione 0x").Append(d[10].ToString("X2")).Append(" · ");
            else if ((name.StartsWith("BEESAT") || name.StartsWith("Mobitex")) && d.Length >= 8) sb.Append("callsign ").Append(text, 2, 6).Append(" · ");
            sb.Append(Convert.ToHexString(d.Take(24).ToArray())); if (d.Length > 24) sb.Append('…');
            return sb.ToString();
        }
    }
}

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Mono 16-bit WAV files of a receiver's audio, decoded with the <see cref="SatHamLive"/> bank.</summary>
    public static class SatHamAudioFile
    {
        private static bool Read(string path, out float[] audio, out int rate, out int channels)
        {
            audio = Array.Empty<float>(); rate = 0; channels = 0;
            using var fs = System.IO.File.OpenRead(path); var b = new byte[Math.Min(fs.Length, 1 << 20)]; var n = fs.Read(b, 0, b.Length);
            if (n < 44 || b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F') return false;
            var pos = 12; var bits = 0;
            while (pos + 8 <= n)
            {
                var id = Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
                if (id == "fmt ") { channels = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); bits = BitConverter.ToInt16(b, pos + 22); }
                if (id == "data") return channels == 1 && bits == 16 && rate >= 8000;
                pos += 8 + len + (len & 1);
            }
            return false;
        }

        public static bool IsMonoAudio(string path)
        {
            try { return string.Equals(System.IO.Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase) && Read(path, out _, out _, out _); } catch { return false; }
        }

        public static List<string> Decode(string path)
        {
            var all = System.IO.File.ReadAllBytes(path); var pos = 12; var rate = 48000; short[]? pcm = null;
            while (pos + 8 <= all.Length)
            {
                var id = Encoding.ASCII.GetString(all, pos, 4); var len = BitConverter.ToInt32(all, pos + 4);
                if (id == "fmt ") rate = BitConverter.ToInt32(all, pos + 12);
                if (id == "data") { len = Math.Min(len, all.Length - pos - 8); pcm = new short[len / 2]; Buffer.BlockCopy(all, pos + 8, pcm, 0, pcm.Length * 2); break; }
                pos += 8 + len + (len & 1);
            }
            var lines = new List<string>(); if (pcm == null) return lines;
            var audio = new float[pcm.Length]; for (var i = 0; i < audio.Length; i++) audio[i] = pcm[i] / 32768f;
            var live = SatHamLive.ForAudio(rate); live.FrameDecoded += f => lines.Add(f.Text);
            for (var i = 0; i < audio.Length; i += 4800) live.ProcessAudio(new ReadOnlySpan<float>(audio, i, Math.Min(4800, audio.Length - i)));
            live.Flush(); return lines;
        }
    }
}
