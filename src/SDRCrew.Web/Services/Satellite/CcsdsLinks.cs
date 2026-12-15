using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>One downlink as SatDump describes it: the demodulator and the CCSDS frame chain behind it. The table itself is generated (CcsdsLinks.g.cs).</summary>
    public sealed record CcsdsLink(string Id, string Name, double FreqMHz, bool Pm, string Demod, double Baud, double Rolloff, double SubcarrierHz, double PllBw)
    {
        public bool Convolutional { get; init; }
        /// <summary>How the soft symbols are read by the frame decoder: bpsk, bpsk_90, qpsk, oqpsk.</summary>
        public string Constellation { get; init; } = "bpsk";
        public string Rate { get; init; } = "1/2";
        public int CaduBits { get; init; } = 8192;
        public uint Asm { get; init; } = Ccsds.Asm;
        public bool NrzM { get; init; }
        public bool Derandomize { get; init; } = true;
        public bool DerandAfterRs { get; init; }
        public int DerandStart { get; init; } = 4;
        public int RsDepth { get; init; }
        public bool Rs239 { get; init; }
        public bool DualBasis { get; init; } = true;
        public int Fill { get; init; }
        /// <summary>Only frames the Reed-Solomon code could correct are written.</summary>
        public bool RsCheck { get; init; }
        public bool IqInvert { get; init; }
        public bool SwapIq { get; init; }
        public bool DiffSwap { get; init; } = true;
        public string Extension { get; init; } = "cadu";
        /// <summary>NRZ-M applied to the in-phase and quadrature rails one by one before they are interleaved (Aqua).</summary>
        public bool NrzmRails { get; init; }
        /// <summary>"" (convolutional / Reed-Solomon), "ldpc" or "turbo"; the next fields describe those codes.</summary>
        public string Coding { get; init; } = "";
        public string CodeRate { get; init; } = "";
        /// <summary>LDPC: information bits of an AR4JA block; turbo: bytes of the block.</summary>
        public int CodeBlock { get; init; }
        public int Iterations { get; init; }
        /// <summary>Some LDPC links carry their own frames in the decoded bits: their length and marker (0 = none).</summary>
        public int InternalBits { get; init; }
        public uint InternalAsm { get; init; } = Ccsds.Asm;

        /// <summary>Bytes of a frame in the output file, sync marker included.</summary>
        public int CaduBytes => (CaduBits + 7) / 8;
        /// <summary>Lowest IQ sample rate that holds the whole signal.</summary>
        public double MinSampleRate => 2.05 * (Pm ? SubcarrierHz + Baud : Baud);
        /// <summary>Sample rate proposed for a recording: an RTL-SDR one when the signal fits.</summary>
        public double RecordRate
        {
            get { var need = 1.2 * MinSampleRate; return need <= 288_000 ? 288_000 : need <= 1_024_000 ? 1_024_000 : need <= 2_400_000 ? 2_400_000 : Math.Ceiling(need / 1e6) * 1e6; }
        }
        /// <summary>
        /// Virtual fill bytes of each Reed-Solomon codeword. A frame shorter than the full codewords is a shortened code even where the description does not say so;
        /// if that guess is wrong the frame just fails the check and, without <see cref="RsCheck"/>, is written as received, as SatDump does.
        /// </summary>
        public int EffectiveFill => RsDepth == 0 ? 0 : Math.Max(Fill, 255 - (CaduBytes - 4) / RsDepth);
        /// <summary>QPSK or offset QPSK on the air: two soft values per symbol, I then Q.</summary>
        public bool Quadrature => Demod is not ("bpsk" or "fsk");
    }

    public static partial class CcsdsLinks
    {
        public static CcsdsLink? Get(string id) => All.FirstOrDefault(l => l.Id == id);
    }

    /// <summary>
    /// The frame side of a link: soft symbols -> (convolutional code, possibly punctured) -> (differential) -> sync marker -> derandomizer -> Reed-Solomon.
    /// The frame synchroniser, the punctured patterns, the differential QPSK rule and the order of the steps are those of SatDump (GPL-3.0:
    /// <c>ccsds_conv_concat_decoder</c>, <c>ccsds_simple_psk_decoder</c>, <c>BPSK_CCSDS_Deframer</c>, <c>QPSKDiff</c>, <c>depunc.h</c>), so the frames come out as from SatDump.
    /// The receiver does not know how the symbols are paired and oriented, so each possibility is a "case": <see cref="Probe"/> finds the one that gives frames.
    /// </summary>
    public sealed class CcsdsFrameDecoder
    {
        public sealed record Frame(byte[] Data, bool Valid, int Corrected);

        public CcsdsLink Link { get; }
        private readonly Ccsds.ReedSolomon _rs;
        public CcsdsFrameDecoder(CcsdsLink link) { Link = link; _rs = new Ccsds.ReedSolomon(link.Rs239); }

        // which symbols of each period are followed or preceded by an erased one (0 = the symbol alone, 1 = symbol then erasure, 2 = erasure then symbol)
        private static int[] Pattern(string rate) => rate switch
        {
            "2/3" => new[] { 0, 1, 0 },
            "3/4" => new[] { 0, 1, 0, 1 },
            "5/6" => new[] { 0, 1, 0, 1, 2, 1 },
            "7/8" => new[] { 0, 1, 1, 1, 0, 1, 2, 1 },
            _ => Array.Empty<int>(),
        };

        /// <summary>Puts erasures (0) back where the code was punctured. A <paramref name="shift"/> of one period or more starts with an erasure.</summary>
        public static float[] Depuncture(ReadOnlySpan<float> soft, string rate, int shift)
        {
            var p = Pattern(rate); var o = new List<float>(soft.Length * 2 + 2);
            if (shift >= p.Length) o.Add(0);
            for (var i = 0; i < soft.Length; i++)
                switch (p[(i + shift) % p.Length])
                {
                    case 0: o.Add(soft[i]); break;
                    case 1: o.Add(soft[i]); o.Add(0); break;
                    default: o.Add(0); o.Add(soft[i]); break;
                }
            if (o.Count % 2 == 1) o.RemoveAt(o.Count - 1);
            return o.ToArray();
        }

        /// <summary>Every way the symbols may be paired and oriented: bit 0-2 = swap I/Q, invert I, invert Q; the rest = where the pairing starts.</summary>
        public IReadOnlyList<int> Cases()
        {
            int starts, variants;
            if (Link.Convolutional)
            {
                var period = Pattern(Link.Rate).Length; starts = period == 0 ? 2 : 2 * period * (Link.Quadrature ? 2 : 1);
                variants = 8;                                                     // swap and both polarities (the second branch of the code may or may not be inverted)
            }
            else if (!Link.Quadrature) { starts = 1; variants = 1; }              // the synchroniser accepts the inverted marker itself
            else { starts = 2; variants = 8; }
            var list = new List<int>();
            for (var s = 0; s < starts; s++) for (var v = 0; v < variants; v++) list.Add(s << 3 | v);
            return list;
        }

        /// <summary>The bits the synchroniser looks at, for one case.</summary>
        public byte[] Bits(ReadOnlySpan<float> soft, int c)
        {
            var swap = (c & 1) != 0; var flipA = (c & 2) != 0; var flipB = (c & 4) != 0; var start = c >> 3;
            var period = Link.Convolutional ? Pattern(Link.Rate).Length : 0;
            var off = period == 0 ? start & 1 : Link.Quadrature ? start / (2 * period) : 0;       // one soft value later: the other pairing of the rails
            var rotate = Link.IqInvert || Link.SwapIq || Link.Constellation == "bpsk_90";
            var n = (soft.Length - off) / 2 * 2; if (n < 2) return Array.Empty<byte>();
            var v = new float[n];
            var paired = Link.Convolutional || Link.Quadrature;
            for (var i = 0; i < n; i += 2)
            {
                float a = soft[off + i], b = soft[off + i + 1];
                if (rotate) (a, b) = (b, a);
                if (paired) { if (swap) (a, b) = (b, a); if (flipA) a = -a; if (flipB) b = -b; }
                v[i] = a; v[i + 1] = b;
            }
            if (Link.Convolutional)
            {
                var coded = period == 0 ? v : Depuncture(v, Link.Rate, start % (2 * period));
                var bits = Ccsds.Conv.Decode(coded);
                if (Link.NrzM) Differential(bits);
                return bits;
            }
            if (Link.Quadrature && Link.NrzM) return DifferentialQpsk(v, Link.DiffSwap);
            var hard = new byte[n]; for (var i = 0; i < n; i++) hard[i] = (byte)(v[i] > 0 ? 1 : 0);
            if (Link.NrzM) Differential(hard);
            if (Link.NrzmRails) for (var i = hard.Length - 1; i >= 2; i--) hard[i] ^= hard[i - 2];
            return hard;
        }

        private static void Differential(byte[] bits) { for (var i = bits.Length - 1; i > 0; i--) bits[i] ^= bits[i - 1]; }

        // differential QPSK: the two bits of a symbol against those of the one before (SatDump's QPSKDiff)
        public static byte[] DifferentialQpsk(float[] v, bool swap)
        {
            var symbols = v.Length / 2; var o = new byte[Math.Max(0, symbols - 1) * 2];
            for (var k = 1; k < symbols; k++)
            {
                int prev = (v[2 * k - 1] > 0 ? 2 : 0) | (v[2 * k - 2] > 0 ? 1 : 0), cur = (v[2 * k + 1] > 0 ? 2 : 0) | (v[2 * k] > 0 ? 1 : 0);
                int x1 = prev & 2, y1 = prev & 1, x = cur & 2, y = cur & 1;
                var ou = ((x >> 1) ^ y) == 1 ? ((y1 ^ y) << 1) + ((x1 ^ x) >> 1) : (x1 ^ x) + (y1 ^ y);
                o[2 * (k - 1)] = (byte)(swap ? ou & 1 : ou >> 1); o[2 * (k - 1) + 1] = (byte)(swap ? ou >> 1 : ou & 1);
            }
            return o;
        }

        /// <summary>
        /// Frame synchroniser for a marker that may come inverted: exact match to start, a few wrong bits tolerated once it has confirmed itself
        /// (SatDump's <c>BPSK_CCSDS_Deframer</c>). Returns whole frames, the ideal marker included.
        /// </summary>
        public static List<byte[]> Deframe(byte[] bits, int caduBits, uint asm)
        {
            const int NoSync = 2, Syncing = 6, Synced = 12;
            var o = new List<byte[]>(); var bytes = (caduBits + 7) / 8; var frame = new byte[bytes];
            var state = NoSync; var inFrame = false; var inverted = 0; uint shifter = 0; int at = 0, good = 0, bad = 0;
            void Put(int bit) { if (at < bytes * 8 && bit != 0) frame[at >> 3] |= (byte)(0x80 >> (at & 7)); at++; }
            void Start() { Array.Clear(frame); frame[0] = (byte)(asm >> 24); frame[1] = (byte)(asm >> 16); frame[2] = (byte)(asm >> 8); frame[3] = (byte)asm; at = 32; inFrame = true; }
            foreach (var b in bits)
            {
                shifter = shifter << 1 | b;
                if (inFrame)
                {
                    Put(b ^ inverted);
                    if (at == caduBits) o.Add((byte[])frame.Clone());
                    else if (at == caduBits + 31) inFrame = false;
                    continue;
                }
                var wrong = System.Numerics.BitOperations.PopCount(shifter ^ (inverted == 1 ? ~asm : asm));
                if (state == NoSync)
                {
                    if (shifter == asm) { inverted = 0; Start(); state = Syncing; good = bad = 0; }
                    else if (shifter == ~asm) { inverted = 1; Start(); state = Syncing; good = bad = 0; }
                }
                else if (state == Syncing)
                {
                    if (wrong < state) { Start(); bad = 0; if (++good > 10) state = Synced; }
                    else { good = 0; if (++bad > 2) state = NoSync; }
                }
                else if (wrong < state) Start();
                else { good = bad = 0; state = NoSync; }
            }
            return o;
        }

        /// <summary>Derandomizer and Reed-Solomon on one frame, in place.</summary>
        public Frame Finish(byte[] cadu)
        {
            var from = Math.Min(Link.DerandStart, cadu.Length);
            if (Link.Derandomize && !Link.DerandAfterRs) Ccsds.Randomize(cadu.AsSpan(from));
            var valid = true; var errors = 0;
            if (Link.RsDepth > 0 && Link.EffectiveFill < 255 - _rs.Nroots)
                valid = _rs.DecodeShortened(cadu.AsSpan(4), Link.RsDepth, Link.EffectiveFill, Link.DualBasis, out errors);
            if (Link.Derandomize && Link.DerandAfterRs) Ccsds.Randomize(cadu.AsSpan(from));
            return new Frame(cadu, valid, errors);
        }

        /// <summary>All the frames of a stretch of soft symbols, for one case. Frames the code could not correct are kept or not as the link says.</summary>
        public List<Frame> Decode(ReadOnlySpan<float> soft, int c)
        {
            var o = new List<Frame>();
            foreach (var cadu in Deframe(Bits(soft, c), Link.CaduBits, Link.Asm)) { var f = Finish(cadu); if (f.Valid || !Link.RsCheck) o.Add(f); }
            return o;
        }

        private int Score(ReadOnlySpan<float> soft, int c) => Deframe(Bits(soft, c), Link.CaduBits, Link.Asm).Count(cadu => Finish(cadu).Valid);

        /// <summary>The case that gives the most good frames on a short stretch (start, middle or end of the piece), or -1.</summary>
        public int Probe(float[] soft)
        {
            var frameSoft = Link.CaduBits * (Link.Convolutional ? 2 : 1);
            var len = Math.Min(soft.Length, frameSoft * 6);
            // the demodulator may still be locking at the start: also try the middle and the end
            foreach (var at in new[] { 0, Math.Max(0, soft.Length / 2 - len / 2) & ~3, Math.Max(0, soft.Length - len) & ~3 })
            {
                var part = soft.AsSpan(at, Math.Min(len, soft.Length - at)); var best = 0; var bestCase = -1;
                var expected = part.Length / Math.Max(1, frameSoft);
                foreach (var c in Cases())
                {
                    var n = Score(part, c);
                    if (n > best) { best = n; bestCase = c; if (n >= Math.Max(2, expected - 1)) break; }
                }
                // without a check on the frame a single marker could be chance
                if (bestCase >= 0 && (Link.RsDepth > 0 || best >= 2 || expected < 3)) return bestCase;
            }
            return -1;
        }
    }
}
