using System;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    public enum SbandModulation { Bpsk, Qpsk, Oqpsk }

    /// <summary>
    /// The link parameters of one S-band science downlink: modulation, symbol rate, which pieces of the CCSDS chain are present and the frame length.
    /// Values come from the public descriptions of the downlinks; none of them has been checked against a real baseband recording (only against our own simulated transmitter).
    /// </summary>
    public sealed record SbandMission(string Id, string Name, double FreqMHz, SbandModulation Mod, double Baud, double Rolloff, bool Viterbi, bool NrzM, bool Derandomize, int RsDepth, int FrameBytes, uint Asm, string Pipeline);

    /// <summary>
    /// Generic receiver for the S-band science downlinks that send CCSDS frames: from a complex baseband recording (BPSK or QPSK) to a file of frames
    /// (<c>.cadu</c>: marker + data, the Reed-Solomon parity bytes written as zeros) that the instrument decoders already open. The demodulators are the ones of the GOES HRIT
    /// (BPSK) and MetOp AHRPT (QPSK) receivers;  Offset QPSK (MATS) uses the Meteor LRPT demodulator, whose carrier loop works on the two rails. The pairing, order and polarity of
    /// the symbols are found by the frame search, as in the other receivers.
    /// </summary>
    public static class SbandReceiver
    {
        private const uint CcsdsAsm = Ccsds.Asm;

        public static readonly SbandMission[] Missions =
        {
            new("hinode_dump", "Hinode, dump 262 ksym/s", 2256.22, SbandModulation.Bpsk, 262_000, 0.6, false, false, true, 4, 1024, CcsdsAsm, "hinode_s_dump"),
            new("hinode_tlm", "Hinode, telemetria 65,6 ksym/s", 2256.22, SbandModulation.Bpsk, 65_600, 0.6, true, false, true, 4, 1024, CcsdsAsm, ""),
            new("wsfm", "WSF-M", 2252.5, SbandModulation.Bpsk, 400_000, 0.5, true, true, true, 4, 1024, CcsdsAsm, "wsf_m_db"),
            new("cloudsat", "CloudSat", 2217.5, SbandModulation.Bpsk, 1_000_000, 0.5, false, true, false, 0, 402, 0x04B3E375, ""),
            new("coriolis", "Coriolis / WindSat", 2221.5, SbandModulation.Bpsk, 512_000, 0.5, true, false, false, 0, 1024, 0x352EF853, "coriolis_db"),
            new("mats", "MATS", 2214.0, SbandModulation.Oqpsk, 1_562_000, 0.25, false, false, true, 5, 1279, CcsdsAsm, "mats_dump"),
            new("calipso", "CALIPSO", 2268.5, SbandModulation.Qpsk, 839_000, 0.5, false, false, true, 5, 1279, CcsdsAsm, ""),
            new("elektro_hrit", "Elektro-L HRIT", 1691.0, SbandModulation.Oqpsk, 1_150_000, 0.5, true, false, true, 4, 1024, CcsdsAsm, "elektro_hrit"),   // L band: same chain, parameters as published by SatDump
        };

        public static SbandMission? ByPipeline(string pipeline) => string.IsNullOrEmpty(pipeline) ? null : Missions.FirstOrDefault(m => m.Pipeline == pipeline);

        public sealed record Result(int Frames, int Corrected, string Case, string? CaduPath);

        /// <summary>Complex samples of a recording in one of the usual file formats, scaled to about +-1.</summary>
        public static bool ReadSamples(Stream f, string format, int count, out float[] re, out float[] im, out int got)
        {
            var bps = format switch { "cs16" => 4, "cf32" => 8, _ => 2 };
            var raw = new byte[count * bps]; var n = f.ReadAtLeast(raw, raw.Length, throwOnEndOfStream: false) / bps; got = n;
            re = new float[n]; im = new float[n];
            for (var k = 0; k < n; k++)
                switch (format)
                {
                    case "cs16": re[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; im[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; break;
                    case "cf32": re[k] = BitConverter.ToSingle(raw, 8 * k); im[k] = BitConverter.ToSingle(raw, 8 * k + 4); break;
                    case "cs8": re[k] = (sbyte)raw[2 * k] / 128f; im[k] = (sbyte)raw[2 * k + 1] / 128f; break;
                    default: re[k] = (raw[2 * k] - 127.5f) / 127.5f; im[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; break;
                }
            return n > 0;
        }

        /// <summary>Soft symbols of one piece of recording: one per symbol for BPSK, I and Q alternating for QPSK / offset QPSK.</summary>
        public static float[] Demodulate(float[] re, float[] im, double fs, SbandMission m)
        {
            if (m.Mod == SbandModulation.Bpsk)
            {
                var n = re.Length; var carrier = BpskIq.FindCarrier(re, im, fs, n / 8, Math.Min(1 << 20, n / 2));
                return BpskIq.Demodulate(re, im, fs, m.Baud, carrier);
            }
            if (m.Mod == SbandModulation.Oqpsk)
            {
                // offset QPSK: the carrier loop of the Meteor LRPT receiver (Costas on the two rails, Gardner timing); no residual carrier line to track
                // the carrier and timing loops lock reliably only with a whole number of samples per symbol (found with our simulated transmitter), so the piece is resampled to 4 per symbol first
                var fo = 4 * m.Baud; if (Math.Abs(fs / m.Baud - Math.Round(fs / m.Baud)) > 1e-6 || fs / m.Baud < 3) { (re, im) = Resample(re, im, fs, fo); fs = fo; }
                var iq = new float[re.Length * 2]; for (var i = 0; i < re.Length; i++) { iq[2 * i] = re[i]; iq[2 * i + 1] = im[i]; }
                var d = new LrptDemod(fs, m.Baud, m.Rolloff, 0.0007) { TrackResidualLine = false, HandOverToMixer = false, FastFilter = true }; d.SetCoarseOffset(LrptDemod.EstimateOffset(iq.AsSpan(0, Math.Min(iq.Length, 1 << 20)), fs, lineSearch: false)); var o = new List<float>(re.Length / 2);
                for (var at = 0; at < iq.Length; at += 1 << 16) d.Push(iq.AsSpan(at, Math.Min(1 << 16, iq.Length - at)), o);
                return o.ToArray();
            }
            return AhrptNative.Demodulate(re, im, fs, m.Baud, m.Rolloff);
        }

        /// <summary>Soft symbols of one piece for a link of the SatDump table.</summary>
        public static float[] Demodulate(float[] re, float[] im, double fs, CcsdsLink l)
        {
            if (l.Pm) return PmDemod.Demodulate(re, im, fs, l.Baud, l.Rolloff, l.SubcarrierHz);
            // the demodulators want a few samples per symbol: much faster recordings are brought down, very slow ones up
            if (fs / l.Baud > 12 || fs / l.Baud < 2) { var fo = (fs < 2 * l.Baud ? 2 : 4) * l.Baud; (re, im) = Resample(re, im, fs, fo); fs = fo; }
            switch (l.Demod)
            {
                case "fsk":
                    return FskSoft.Demodulate(re, im, fs, l.Baud);
                case "bpsk":
                    var n = re.Length; var carrier = BpskIq.FindCarrier(re, im, fs, n / 8, Math.Min(1 << 20, n / 2));
                    return BpskIq.Demodulate(re, im, fs, l.Baud, carrier, rrcAlpha: l.Rolloff, fast: true);
                case "oqpsk":
                    var fo4 = 4 * l.Baud; if (Math.Abs(fs - fo4) > 1e-3) { (re, im) = Resample(re, im, fs, fo4); fs = fo4; }
                    var iq = new float[re.Length * 2]; for (var i = 0; i < re.Length; i++) { iq[2 * i] = re[i]; iq[2 * i + 1] = im[i]; }
                    var d = new LrptDemod(fs, l.Baud, l.Rolloff, Math.Clamp(l.PllBw, 0.001, 0.005)) { TrackResidualLine = false, HandOverToMixer = false, FastFilter = true };
                    d.SetCoarseOffset(LrptDemod.EstimateOffset(iq.AsSpan(0, Math.Min(iq.Length, 1 << 20)), fs, lineSearch: false));
                    var o = new List<float>(re.Length / 2);
                    for (var at = 0; at < iq.Length; at += 1 << 16) d.Push(iq.AsSpan(at, Math.Min(1 << 16, iq.Length - at)), o);
                    return o.ToArray();
                default:
                    return AhrptNative.Demodulate(re, im, fs, l.Baud, l.Rolloff, followClock: true);
            }
        }

        /// <summary>Windowed-sinc resampling of complex samples from <paramref name="fs"/> to <paramref name="fo"/> (low-pass at the lower of the two Nyquist frequencies).</summary>
        public static (float[] Re, float[] Im) Resample(float[] re, float[] im, double fs, double fo)
        {
            var step = fs / fo; var cut = Math.Min(1.0, fo / fs); const int Lobes = 8; var half = (int)Math.Ceiling(Lobes / cut); var taps = 2 * half;
            var n = (int)((re.Length - 1) / step); var or = new float[n]; var oi = new float[n];
            // the filter weights for Phases positions between two input samples, computed once: working them out for every output sample took most of the decoding time
            var Phases = Math.Clamp(4_000_000 / taps, 64, 4096); var table = new float[(Phases + 1) * taps];
            for (var p = 0; p <= Phases; p++)
            {
                double sw = 0; var row = table.AsSpan(p * taps, taps);
                for (var q = 0; q < taps; q++)
                {
                    var d = q - half + 1 - (double)p / Phases; var x = d * cut;
                    var w = (x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x)) * (0.5 + 0.5 * Math.Cos(Math.PI * d / half)); row[q] = (float)w; sw += w;
                }
                for (var q = 0; q < taps; q++) row[q] = (float)(row[q] / sw);
            }
            for (var k = 0; k < n; k++)
            {
                var t = k * step; var c = (int)t; var row = table.AsSpan((int)((t - c) * Phases + 0.5) * taps, taps); var first = c - half + 1; float sr = 0, si = 0;
                if (first >= 0 && first + taps <= re.Length)
                {
                    var q = 0; var w = System.Numerics.Vector<float>.Count;
                    if (taps >= w)
                    {
                        var vr = System.Numerics.Vector<float>.Zero; var vi = System.Numerics.Vector<float>.Zero;
                        for (; q + w <= taps; q += w)
                        {
                            var v = new System.Numerics.Vector<float>(row.Slice(q, w));
                            vr += v * new System.Numerics.Vector<float>(re, first + q); vi += v * new System.Numerics.Vector<float>(im, first + q);
                        }
                        sr = System.Numerics.Vector.Dot(vr, System.Numerics.Vector<float>.One); si = System.Numerics.Vector.Dot(vi, System.Numerics.Vector<float>.One);
                    }
                    for (; q < taps; q++) { sr += row[q] * re[first + q]; si += row[q] * im[first + q]; }
                }
                else
                {   // at the two ends only part of the filter has samples: rescale by what is there
                    float sw = 0;
                    for (var q = 0; q < taps; q++) { var j = first + q; if (j < 0 || j >= re.Length) continue; sr += row[q] * re[j]; si += row[q] * im[j]; sw += row[q]; }
                    if (sw != 0) { sr /= sw; si /= sw; }
                }
                or[k] = sr; oi[k] = si;
            }
            return (or, oi);
        }

        private static CcsdsConcatDecoder NewDecoder(SbandMission m, bool dual) => new()
        {
            Asm = m.Asm, Derandomize = m.Derandomize, PostDifferential = m.NrzM, DualBasis = dual,
            Depth = m.RsDepth > 1 ? m.RsDepth : 1, NoRs = m.RsDepth == 0, FrameSize = m.RsDepth == 0 ? m.FrameBytes - 4 : 223,
        };

        private static List<CcsdsConcatDecoder.Result> Frames(CcsdsConcatDecoder d, IReadOnlyList<float> soft, SbandMission m)
            => m.Viterbi ? d.Decode(soft) : d.DecodeUncoded(soft, m.Mod != SbandModulation.Bpsk);

        // finds the Reed-Solomon basis and the symbol pairing on a short stretch of the piece (start, then middle): trying every case on the whole piece is very slow
        private static (CcsdsConcatDecoder? Decoder, int[]? Cases, bool Dual) Probe(SbandMission m, float[] soft)
        {
            var len = Math.Min(soft.Length, m.FrameBytes * 8 * (m.Viterbi ? 2 : 1) * 6);
            foreach (var at in new[] { 0, Math.Max(0, soft.Length / 2 - len / 2) & ~3 })
            {
                var part = new ArraySegment<float>(soft, at, Math.Min(len, soft.Length - at));
                foreach (var dual in m.RsDepth == 0 ? new[] { false } : new[] { false, true })
                {
                    var d = NewDecoder(m, dual); var r = Frames(d, part, m);
                    if (r.Count > 0) { d.Cases = new[] { r[0].Case }; return (d, d.Cases, dual); }
                }
            }
            return (null, null, false);
        }

        // two cores are left to the rest of the computer, and each piece being decoded takes some hundreds of megabytes
        private static int Workers => (int)Math.Clamp(Math.Min(Environment.ProcessorCount - 2L, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 3 / 600_000_000), 1, 8);

        private static Task<T> Background<T>(Func<T> work)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() => { try { result.SetResult(work()); } catch (Exception ex) { result.SetException(ex); } }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
            return result.Task;
        }

        /// <summary>One frame as it goes in a frame file: marker, data, parity bytes (zeros: the decoders do not use them).</summary>
        public static byte[] FileFrame(SbandMission m, byte[] data)
        {
            var o = new byte[m.FrameBytes];
            o[0] = (byte)(m.Asm >> 24); o[1] = (byte)(m.Asm >> 16); o[2] = (byte)(m.Asm >> 8); o[3] = (byte)m.Asm;
            Array.Copy(data, 0, o, 4, Math.Min(data.Length, o.Length - 4)); return o;
        }

        /// <summary>What differs between the two families of links: the demodulator and the frame search. <c>State</c> is how the symbols were found to be paired.</summary>
        private interface ILayer
        {
            string Name { get; }
            float[] Demodulate(float[] re, float[] im, double fs);
            (object? State, string Text) Probe(float[] soft);
            /// <summary>Frames ready for the file, with the number of corrected bytes.</summary>
            List<(byte[] Data, int Corrected)> Frames(float[] soft, object state);
        }

        private sealed class MissionLayer : ILayer
        {
            private readonly SbandMission _m;
            public MissionLayer(SbandMission m) => _m = m;
            public string Name => _m.Name;
            public float[] Demodulate(float[] re, float[] im, double fs) => SbandReceiver.Demodulate(re, im, fs, _m);
            public (object? State, string Text) Probe(float[] soft)
            {
                var (d, cases, dual) = SbandReceiver.Probe(_m, soft);
                return d == null ? (null, "") : ((cases![0], dual), $"caso {cases[0]}, base {(dual ? "duale" : "convenzionale")}");
            }
            public List<(byte[] Data, int Corrected)> Frames(float[] soft, object state)
            {
                var (c, dual) = ((int, bool))state; var d = NewDecoder(_m, dual); d.Cases = new[] { c };
                return SbandReceiver.Frames(d, soft, _m).Select(f => (FileFrame(_m, f.Data), f.Corrected)).ToList();
            }
        }

        private sealed class LinkLayer : ILayer
        {
            private readonly CcsdsLink _l;
            public LinkLayer(CcsdsLink l) => _l = l;
            public string Name => _l.Name;
            public float[] Demodulate(float[] re, float[] im, double fs) => SbandReceiver.Demodulate(re, im, fs, _l);
            public (object? State, string Text) Probe(float[] soft)
            {
                if (_l.Coding == "ax25") return (Ax25Link.Decode(soft).Count > 0 ? 0 : (object?)null, "G3RUH, NRZI, AX.25");
                if (Raw(_l.Coding, soft) is { } raw) return (raw.Count > 0 ? 0 : (object?)null, _l.Coding);
                var c = _l.Coding == "dvbs" ? DvbSDecoder.Probe(soft) : _l.Coding.StartsWith("fy3") ? new FengYunDecoder(_l).Probe(soft) : _l.Coding is "ldpc" or "turbo" ? new CcsdsCodedDecoder(_l).Probe(soft) : new CcsdsFrameDecoder(_l).Probe(soft);
                return c < 0 ? (null, "") : (c, $"caso {c}");
            }
            public List<(byte[] Data, int Corrected)> Frames(float[] soft, object state)
                => (Raw(_l.Coding, soft) ?? (_l.Coding == "dvbs" ? DvbSDecoder.Decode(soft, (int)state) : _l.Coding.StartsWith("fy3") ? new FengYunDecoder(_l).Decode(soft, (int)state)
                    : _l.Coding is "ldpc" or "turbo" ? new CcsdsCodedDecoder(_l).Decode(soft, (int)state) : Scrambled(_l, new CcsdsFrameDecoder(_l).Decode(soft, (int)state)))).Select(f => (f.Data, f.Corrected)).ToList();
        }

        /// <summary>
        /// Decodes a recording of any length in pieces: the way the symbols are paired is found on the first piece that gives frames, a frame cut at the end of a
        /// piece is picked up again from the next piece (which starts earlier), and the frames are written to <paramref name="outCadu"/>.
        /// </summary>
        public static Result DecodeFile(string path, string format, double fs, SbandMission m, string outCadu, double segSec = 3, Action<string>? progress = null, Action<string>? log = null)
        {
            var bitsPerSym = m.Mod == SbandModulation.Bpsk ? 1.0 : 2.0; var codeRate = m.Viterbi ? 0.5 : 1.0;
            return Run(new MissionLayer(m), path, format, fs, m.FrameBytes * 8 / (bitsPerSym * codeRate) / m.Baud, outCadu, segSec, progress, log, LockSeconds(m.Baud));
        }

        /// <summary>The same for a link of the SatDump table: the frames are written as SatDump writes them.</summary>
        public static Result DecodeFile(string path, string format, double fs, CcsdsLink link, string outCadu, double segSec = 3, Action<string>? progress = null, Action<string>? log = null)
        {
            if (link.Coding is "ldpc" or "turbo")
            {
                var air = new CcsdsCodedDecoder(link).AirSymbols;
                return Run(new LinkLayer(link), path, format, fs, air / (link.Quadrature ? 2.0 : 1.0) / link.Baud, outCadu, segSec, progress, log, LockSeconds(link.Baud));
            }
            if (link.Coding == "dvbs")       // the de-interleaver holds 11 packets back: a piece must overlap by more than that
                return Run(new LinkLayer(link), path, format, fs, 24 * DvbSDecoder.Coded * 8 / link.Baud, outCadu, segSec, progress, log, LockSeconds(link.Baud));
            if (link.Coding is "s2" or "s2cadu") return DvbS2Links.Decode(link, path, format, fs, outCadu, progress, log);
            if (link.Coding == "dump") return Dump(link, path, format, fs, outCadu, progress);
            if (link.Coding == "kanopus")
            {
                var softFile = outCadu + ".soft";
                try { Dump(link, path, format, fs, softFile, progress); return new Result(Kanopus.Decode(softFile, outCadu, progress), 0, "Kanopus-V", outCadu); }
                finally { File.Delete(softFile); }
            }
            if (link.Coding.StartsWith("meteor", StringComparison.Ordinal))
            {
                var softFile = outCadu + ".soft";
                try
                {
                    Dump(link, path, format, fs, softFile, progress);
                    var mode = link.Coding == "meteor_mtvza" ? MeteorXBand.Mode.Mtvza : link.Coding == "meteor_kmss" ? MeteorXBand.Mode.KmssBpsk : MeteorXBand.Mode.KmssQpsk;
                    return new Result(MeteorXBand.Decode(softFile, outCadu, mode, progress), 0, "Meteor-M", outCadu);
                }
                finally { File.Delete(softFile); }
            }
            if (link.Coding == "ham") return Ham(link, path, format, fs, outCadu, progress);
            var rawBits = link.Coding switch
            {   // the frame length of the formats that are not CCSDS (bits on air; MDL: the two bits of a symbol)
                "ax25" => 8200, "svissr" => Svissr.FrameBits, "gvar" => Gvar.FrameBits, "gac" => RawLinks.GacBits, "dsb" => 2 * 104 * 8, "sd" => 480, "mdl" => 464 * 4, "spino" => 8 * 300, "oceansat" => RawLinks.OceansatBytes * 4, "stx" => 4800, _ => 0
            };
            if (rawBits > 0) return Run(new LinkLayer(link), path, format, fs, rawBits / link.Baud, outCadu, segSec, progress, log, LockSeconds(link.Baud));
            if (link.Coding.StartsWith("fy3"))
                return Run(new LinkLayer(link), path, format, fs, 8192 / (link.Coding == "fy3mpt" ? 1.0 : 1.5) / link.Baud, outCadu, segSec, progress, log, LockSeconds(link.Baud));
            var rate = !link.Convolutional ? 1.0 : link.Rate switch { "2/3" => 2 / 3.0, "3/4" => 0.75, "5/6" => 5 / 6.0, "7/8" => 7 / 8.0, _ => 0.5 };
            return Run(new LinkLayer(link), path, format, fs, link.CaduBits / ((link.Quadrature ? 2.0 : 1.0) * rate) / link.Baud, outCadu, segSec, progress, log, LockSeconds(link.Baud));
        }

        /// <summary>Time a fresh demodulator needs to lock: a number of symbols, not more than a quarter of a second.</summary>
        /// <summary>A link SatDump only demodulates: the soft symbols are saved as signed bytes (its <c>.soft</c> files).</summary>
        private static Result Dump(CcsdsLink link, string path, string format, double fs, string outFile, Action<string>? progress)
        {
            var layer = new LinkLayer(link); var segN = (int)(2 * fs); var backN = (int)(LockSeconds(link.Baud) * fs);
            using var f = File.OpenRead(path); var bps = format switch { "cs16" => 4, "cf32" => 8, _ => 2 };
            using var o = File.Create(outFile); long written = 0; var total = f.Length / bps;
            for (long start = 0; start < total - 1024; start += segN)
            {
                var back = start > 0 ? backN : 0; f.Position = (start - back) * bps;
                if (!ReadSamples(f, format, segN + back, out var re, out var im, out var n) || n <= back) break;
                var soft = layer.Demodulate(re, im, fs);
                // the symbols of the overlap were written with the previous piece (pairs stay pairs)
                var skip = (int)((long)soft.Length * back / n) & ~1;
                double sum = 0; foreach (var v in soft) sum += Math.Abs(v); var gain = sum > 0 ? 64 * soft.Length / sum : 0;
                var bytes = new byte[soft.Length - skip];
                for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(sbyte)Math.Clamp(soft[skip + i] * gain, -127, 127);
                o.Write(bytes); written += bytes.Length;
                progress?.Invoke($"{layer.Name} {100.0 * f.Position / f.Length:0}%");
            }
            return new Result((int)(written / 8192), 0, "soft", outFile);
        }

        /// <summary>The formats that need no search of the arrangement, or null.</summary>
        private static List<CcsdsFrameDecoder.Frame>? Raw(string coding, float[] soft) => coding switch
        {
            "ax25" => Ax25Link.Decode(soft), "svissr" => Svissr.Decode(soft), "gvar" => Gvar.Decode(soft), "gac" => RawLinks.Gac(soft), "dsb" => RawLinks.Dsb(soft),
            "sd" => RawLinks.Sd(soft), "mdl" => RawLinks.Mdl(soft), "spino" => RawLinks.Spino(soft), "oceansat" => RawLinks.Oceansat(soft), "stx" => RawLinks.Stx(soft), _ => null
        };

        /// <summary>INSAT frames carry their own sequence on everything after the sync word.</summary>
        private static List<CcsdsFrameDecoder.Frame> Scrambled(CcsdsLink link, List<CcsdsFrameDecoder.Frame> frames)
        {
            if (link.Coding != "insat") return frames;
            var noise = RawLinks.InsatNoise();
            foreach (var f in frames) for (var i = 4; i < f.Data.Length && i < noise.Length; i++) f.Data[i] ^= noise[i];
            return frames;
        }

        /// <summary>Small satellites (Geoscan platform, Lucky-7): the FM demodulated signal goes to the amateur-satellite packet bank; packets are written as text.</summary>
        private static Result Ham(CcsdsLink link, string path, string format, double fs, string outFile, Action<string>? progress)
        {
            const int Audio = 48_000;
            using var f = File.OpenRead(path); var bps = format switch { "cs16" => 4, "cf32" => 8, _ => 2 };
            var lines = new List<string>(); var bank = SatHamLive.ForAudio(Audio);
            bank.FrameDecoded += x => lines.Add($"{x.Satellite}  {Convert.ToHexString(x.Data)}  {x.Text}");
            var chunk = (int)(10 * fs); float pr = 1, pi = 0; var total = f.Length / bps;
            while (ReadSamples(f, format, chunk, out var re, out var im, out var n) && n > 1024)
            {
                if (Math.Abs(fs - Audio) > 1) (re, im) = Resample(re, im, fs, Audio);
                var a = new float[re.Length];
                for (var i = 0; i < a.Length; i++) { a[i] = (float)Math.Clamp(Math.Atan2(im[i] * pr - re[i] * pi, re[i] * pr + im[i] * pi), -1.5, 1.5); pr = re[i]; pi = im[i]; }
                bank.ProcessAudio(a);
                progress?.Invoke($"{link.Name} {100.0 * f.Position / f.Length:0}%, {lines.Count} pacchetti");
            }
            bank.Flush();
            File.WriteAllLines(outFile, lines);
            return new Result(lines.Count, 0, "FM", outFile);
        }

        private static double LockSeconds(double baud) => Math.Clamp(300_000 / baud, 0.02, 0.25);

        private static Result Run(ILayer layer, string path, string format, double fs, double frameSec, string outCadu, double segSec, Action<string>? progress, Action<string>? log, double lockSec)
        {
            segSec = Math.Max(Math.Min(frameSec * 40, Math.Max(frameSec * 12, 8)), Math.Min(segSec, 20e6 / fs));       // about 20 million samples a piece, and at least 40 frames
            // each piece starts with a fresh demodulator: it overlaps the previous one long enough to lock again and to hold a whole frame (repeated frames are dropped)
            var segN = (int)(segSec * fs); var backN = (int)(Math.Min(Math.Max(frameSec * 1.5, lockSec), segSec / 3) * fs);
            using var f = File.OpenRead(path); var bps = format switch { "cs16" => 4, "cf32" => 8, _ => 2 };
            using var o = File.Create(outCadu);
            object? state = null; var frames = 0; var corrected = 0; var caseText = "";
            var prev = new Dictionary<string, int>(); var total = f.Length / bps;
            // once the code is known the pieces are independent: they are decoded on several cores and written in the order of the recording
            var workers = Workers; var running = new Queue<(Task<(List<(byte[] Data, int Corrected)> Frames, object? State)> Task, double Done)>();

            // only the first frames of a piece can repeat the last ones of the previous piece (identical filler frames are common: they are counted, not just remembered)
            var overlap = (int)Math.Ceiling(backN / fs / frameSec) + 2;
            void Write(List<(byte[] Data, int Corrected)> found, double done)
            {
                var tail = new Dictionary<string, int>();
                for (var i = 0; i < found.Count; i++)
                {
                    var fr = found[i];
                    // S-VISSR frames have no error correction and start alike: the line number identifies them
                    // GVAR: the block header (with its time and number) identifies the frame
                    var key = fr.Data.Length == Gvar.FrameBytes ? Convert.ToHexString(fr.Data, 8, 30) : fr.Data.Length == Svissr.FrameBytes ? Svissr.Line(fr.Data).ToString() : Convert.ToHexString(fr.Data, 0, Math.Min(fr.Data.Length, 52)) + fr.Data.Length;
                    if (i >= found.Count - overlap) tail[key] = tail.GetValueOrDefault(key) + 1;
                    if (i < overlap && prev.TryGetValue(key, out var seen) && seen > 0) { prev[key] = seen - 1; continue; }
                    o.Write(fr.Data, 0, fr.Data.Length); frames++; corrected += fr.Corrected;
                }
                prev = tail;
                progress?.Invoke($"{layer.Name} {done:0}%, {frames} frame");
            }
            void Collect()
            {
                var (task, done) = running.Dequeue(); var r = task.GetAwaiter().GetResult();
                if (r.State != null) state = r.State;
                Write(r.Frames, done);
            }

            var tooShort = (long)Math.Min(fs * 0.05, 8192);
            for (long start = 0; start < total - tooShort; start += segN)
            {
                f.Position = Math.Max(0, start - backN) * bps;
                if (!ReadSamples(f, format, segN + (start > 0 ? backN : 0), out var re, out var im, out var n) || n < tooShort) break;
                var done = 100.0 * f.Position / f.Length;
                if (state == null)
                {
                    var soft = layer.Demodulate(re, im, fs);
                    (state, caseText) = layer.Probe(soft);
                    if (state == null) { progress?.Invoke($"{layer.Name}: nessun frame ({done:0}%)"); continue; }
                    log?.Invoke($"{layer.Name}: codice trovato ({caseText})");
                    Write(layer.Frames(soft, state), done);
                    continue;
                }
                var known = state; var pieceRe = re; var pieceIm = im;
                running.Enqueue((Background(() => Piece(layer, pieceRe, pieceIm, fs, known)), done));
                if (running.Count >= workers) Collect();
            }
            while (running.Count > 0) Collect();
            return new Result(frames, corrected, caseText, frames > 0 ? outCadu : null);
        }

        private static (List<(byte[] Data, int Corrected)> Frames, object? State) Piece(ILayer layer, float[] re, float[] im, double fs, object state)
        {
            var soft = layer.Demodulate(re, im, fs); var found = layer.Frames(soft, state);
            // the symbol pairing of a piece can differ from the first one's: when the remembered case finds nothing, look at all of them again
            if (found.Count == 0)
            {
                var again = layer.Probe(soft);
                if (again.State != null) return (layer.Frames(soft, again.State), again.State);
            }
            return (found, null);
        }
    }
}
