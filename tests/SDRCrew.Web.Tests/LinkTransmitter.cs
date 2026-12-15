using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;

/// <summary>Our own transmitter for a link of the table: frames -> (Reed-Solomon, randomizer, differential, convolutional code) -> modulation -> 8-bit IQ with noise. SIMULATED ONLY.</summary>
public static class LinkTransmitter
{
    public sealed record Signal(byte[] Cu8, double SampleRate, List<byte[]> Data, byte[] Symbols);

    public static Signal Build(CcsdsLink l, int frames, double esN0Db = 14, int seed = 11)
    {
        if (l.Coding is "ldpc" or "turbo") return Coded(l, frames, esN0Db, seed);
        if (l.Coding == "dvbs") return Dvbs(l, frames, esN0Db, seed, 0);
        var rnd = new Random(seed); var rs = new Ccsds.ReedSolomon(l.Rs239); var sent = new List<byte[]>(); var bits = new List<byte>();
        for (var fr = 0; fr < frames; fr++)
        {
            var cadu = new byte[l.CaduBytes]; rnd.NextBytes(cadu);
            cadu[0] = (byte)(l.Asm >> 24); cadu[1] = (byte)(l.Asm >> 16); cadu[2] = (byte)(l.Asm >> 8); cadu[3] = (byte)l.Asm; cadu[4] = (byte)fr;
            var fill = l.EffectiveFill; var dataLen = l.RsDepth == 0 ? l.CaduBytes - 4 : (255 - rs.Nroots - fill) * l.RsDepth;
            var data = cadu[4..(4 + dataLen)]; sent.Add(data);
            var clean = (byte[])cadu.Clone();
            if (l.Derandomize && l.DerandAfterRs) Ccsds.Randomize(clean.AsSpan(l.DerandStart));
            var air = (byte[])clean.Clone();
            for (var c = 0; c < l.RsDepth; c++)
            {
                var message = new byte[255 - rs.Nroots];
                for (var i = 0; i < message.Length - fill; i++) message[fill + i] = clean[4 + i * l.RsDepth + c];
                var conventional = l.DualBasis ? rs.ToConventional(message) : message;
                var parity = rs.Parity(conventional); if (l.DualBasis) parity = rs.ToDual(parity);
                for (var i = 0; i < parity.Length; i++) air[4 + (message.Length - fill + i) * l.RsDepth + c] = parity[i];
            }
            if (l.Derandomize && !l.DerandAfterRs) Ccsds.Randomize(air.AsSpan(l.DerandStart));
            if (l.Coding == "insat") { var noise = RawLinks.InsatNoise(); for (var i = 4; i < air.Length && i < noise.Length; i++) air[i] ^= noise[i]; }
            for (var i = 0; i < l.CaduBits; i++) bits.Add((byte)((air[i >> 3] >> (7 - (i & 7))) & 1));
        }
        var arr = bits.ToArray();
        if (l.NrzmRails) for (var i = 2; i < arr.Length; i++) arr[i] ^= arr[i - 2];
        byte[] symbols;
        if (l.Coding.StartsWith("fy3")) symbols = FengYun(arr, l.Coding == "fy3mpt");
        else if (!l.Convolutional && l.Quadrature && l.NrzM) symbols = DifferentialQpsk(arr, l.DiffSwap);
        else
        {
            if (l.NrzM) { byte prev = 0; for (var i = 0; i < arr.Length; i++) { prev ^= arr[i]; arr[i] = prev; } }
            symbols = l.Convolutional ? Puncture(Ccsds.Conv.Encode(arr), l.Rate) : arr;
        }
        return Modulate(l, symbols, sent, esN0Db, rnd);
    }

    /// <summary>LDPC and turbo links: marker + randomized codeword. Data holds what the receiver should write after the first four bytes.</summary>
    private static Signal Coded(CcsdsLink l, int frames, double esN0Db, int seed)
    {
        var rnd = new Random(seed); var coder = new CcsdsCodedDecoder(l); var sent = new List<byte[]>(); var bits = new List<byte>();
        void Add(IEnumerable<byte> data) { foreach (var b in data) for (var i = 7; i >= 0; i--) bits.Add((byte)((b >> i) & 1)); }
        byte[] Bits(byte[] data, int count) => Enumerable.Range(0, count).Select(i => (byte)((data[i >> 3] >> (7 - (i & 7))) & 1)).ToArray();
        byte[] Pack(byte[] b) { var o = new byte[b.Length / 8]; for (var i = 0; i < o.Length * 8; i++) o[i >> 3] |= (byte)(b[i] << (7 - (i & 7))); return o; }
        // the information of the inner frames, when the link has them
        var stream = new List<byte>();
        if (l.InternalBits > 0)
            for (var f = 0; stream.Count < frames * 7136; f++)
            {
                var inner = new byte[(l.InternalBits + 7) / 8]; rnd.NextBytes(inner);
                for (var i = 0; i < 4; i++) inner[i] = (byte)(l.InternalAsm >> (24 - 8 * i));
                inner[4] = (byte)f; inner[^1] &= (byte)(0xFF << (inner.Length * 8 - l.InternalBits));
                sent.Add(inner[4..]); stream.AddRange(Bits(inner, l.InternalBits));
            }
        var ldpc = l.Coding == "ldpc" ? new CcsdsLdpc(l.CodeRate, l.CodeBlock) : null;
        var encoder = ldpc == null ? null : new LdpcEncoder(ldpc);
        for (var fr = 0; fr < frames; fr++)
        {
            byte[] word;
            if (ldpc == null)
            {
                var data = new byte[l.CodeBlock]; rnd.NextBytes(data); data[0] = (byte)fr;
                var crc = CcsdsCodedDecoder.Crc(data.AsSpan(0, data.Length - 2)); data[^2] = (byte)(crc >> 8); data[^1] = (byte)crc;
                sent.Add(data);
                word = new CcsdsTurbo(l.CodeRate, l.CodeBlock).Encode(Bits(data, l.CodeBlock * 8));
            }
            else
            {
                var info = l.InternalBits > 0 ? stream.GetRange(fr * ldpc.DataBits, ldpc.DataBits).ToArray() : Enumerable.Range(0, ldpc.DataBits).Select(_ => (byte)rnd.Next(2)).ToArray();
                word = encoder!.Encode(info);
                if (l.InternalBits == 0) { var o = coder.Marker.Concat(Pack(word)).ToArray(); sent.Add(o[4..]); }
            }
            var packed = new byte[(word.Length + 7) / 8];
            for (var i = 0; i < word.Length; i++) packed[i >> 3] |= (byte)(word[i] << (7 - (i & 7)));
            Ccsds.Randomize(packed);
            Add(coder.Marker);
            for (var i = 0; i < word.Length; i++) bits.Add((byte)((packed[i >> 3] >> (7 - (i & 7))) & 1));
        }
        return Modulate(l, bits.ToArray(), sent, esN0Db, rnd);
    }

    /// <summary>Systematic encoder of an LDPC code by elimination over the parity columns. For the tests only.</summary>
    public sealed class LdpcEncoder
    {
        private readonly CcsdsLdpc _code; private readonly List<(int Pivot, ulong[] Row)> _rows = new();
        public LdpcEncoder(CcsdsLdpc code)
        {
            _code = code; var words = (code.Columns + 63) / 64;
            var m = code.Checks.Select(c => { var r = new ulong[words]; foreach (var v in c) r[v >> 6] ^= 1UL << (v & 63); return r; }).ToList();
            for (var col = code.Columns - 1; col >= 0 && m.Count > 0; col--)
            {
                var k = m.FindIndex(r => (r[col >> 6] >> (col & 63) & 1) != 0); if (k < 0) continue;
                var pivot = m[k]; m.RemoveAt(k);
                foreach (var r in m) if ((r[col >> 6] >> (col & 63) & 1) != 0) for (var w = 0; w < words; w++) r[w] ^= pivot[w];
                foreach (var (_, r) in _rows) if ((r[col >> 6] >> (col & 63) & 1) != 0) for (var w = 0; w < words; w++) r[w] ^= pivot[w];
                _rows.Add((col, pivot));
            }
        }

        /// <summary>The transmitted bits (C2: with the two zero bits of padding).</summary>
        public byte[] Encode(byte[] info)
        {
            var full = new ulong[(_code.Columns + 63) / 64];
            for (var i = 0; i < info.Length; i++) if (info[i] != 0) full[(_code.Virtual + i) >> 6] |= 1UL << ((_code.Virtual + i) & 63);
            foreach (var (pivot, row) in _rows)
            {
                ulong x = 0; for (var w = 0; w < full.Length; w++) x ^= full[w] & row[w];
                x &= ~0UL; if ((System.Numerics.BitOperations.PopCount(x) & 1) != 0) full[pivot >> 6] |= 1UL << (pivot & 63);
            }
            var o = new byte[_code.Transmitted];
            for (var i = 0; i < o.Length && _code.Virtual + i < _code.Columns; i++) o[i] = (byte)(full[(_code.Virtual + i) >> 6] >> ((_code.Virtual + i) & 63) & 1);
            return o;
        }
    }

    /// <summary>FengYun: differential pairs, then one convolutional code on each rail (3/4, MPT 1/2 with the two symbols of a pair exchanged).</summary>
    private static byte[] FengYun(byte[] bits, bool mpt)
    {
        var diff = DifferentialQpsk(bits, false); var rails = new byte[2][];
        for (var r = 0; r < 2; r++)
        {
            var coded = Ccsds.Conv.Encode(Enumerable.Range(0, diff.Length / 2).Select(k => diff[2 * k + r]).ToArray()); var o = new List<byte>();
            for (var i = 1; i < coded.Length; i += 2) coded[i] ^= 1;                  // FengYun does not invert the second output
            if (!mpt) for (var i = 0; i + 1 < coded.Length; i += 2) (coded[i], coded[i + 1]) = (coded[i + 1], coded[i]);
            if (mpt) o.AddRange(coded);
            else for (var i = 0; i + 5 < coded.Length; i += 6) { o.Add(coded[i]); o.Add(coded[i + 1]); o.Add(coded[i + 3]); o.Add(coded[i + 4]); }
            rails[r] = o.ToArray();
        }
        var symbols = new byte[2 * rails[0].Length];
        for (var k = 0; k < rails[0].Length; k++) { symbols[2 * k] = rails[0][k]; symbols[2 * k + 1] = rails[1][k]; }
        return symbols;
    }

    /// <summary>DVB-S: dispersal, Reed-Solomon, interleaver, punctured code. Packets after the last wanted one flush the de-interleaver.</summary>
    public static Signal Dvbs(CcsdsLink l, int packets, double esN0Db, int seed, int rate)
    {
        var rnd = new Random(seed); var prbs = DvbSDecoder.Dispersal(); var sent = new List<byte[]>(); var line = new List<byte>();
        var total = packets + 24;
        for (var p = 0; p < total; p++)
        {
            var packet = new byte[188]; rnd.NextBytes(packet); packet[0] = 0x47; packet[1] = (byte)(p >> 8); packet[2] = (byte)p;
            if (p < packets) sent.Add(packet[4..]);
            var block = (byte[])packet.Clone();
            for (var i = 1; i < 188; i++) block[i] ^= prbs[p % 8 * 188 + i - 1];
            if (p % 8 == 0) block[0] = 0xB8;
            line.AddRange(block); line.AddRange(DvbSDecoder.Parity(block));
        }
        var fifo = Enumerable.Range(0, 12).Select(j => new Queue<byte>(new byte[j * 17])).ToArray();
        var bits = new List<byte>();
        for (var i = 0; i < line.Count; i++) { var q = fifo[i % 12]; q.Enqueue(line[i]); var b = q.Dequeue(); for (var k = 7; k >= 0; k--) bits.Add((byte)((b >> k) & 1)); }
        var (x, y) = DvbSDecoder.Pattern(rate); var symbols = new List<byte>(); var reg = 0;
        static int Par(int v) => System.Numerics.BitOperations.PopCount((uint)v) & 1;
        for (var i = 0; i < bits.Count; i++)
        {
            reg = ((reg << 1) | bits[i]) & 0x7F; var k = i % x.Length;
            if (x[k] == '1') symbols.Add((byte)Par(reg & 0x4F));
            if (y[k] == '1') symbols.Add((byte)Par(reg & 0x6D));
        }
        if (symbols.Count % 2 != 0) symbols.Add(0);
        return Modulate(l, symbols.ToArray(), sent, esN0Db, rnd);
    }

    /// <summary>S-VISSR: sync word, randomized frame, NRZ-M. The line number sits in bytes 67-68.</summary>
    public static Signal SvissrFrames(CcsdsLink l, int frames, double esN0Db, int seed)
    {
        var rnd = new Random(seed); var table = Svissr.RandomTable(); var sent = new List<byte[]>(); var bits = new List<byte>();
        for (var f = 0; f < frames; f++)
        {
            var frame = new byte[Svissr.FrameBytes]; rnd.NextBytes(frame); frame[67] = 0; frame[68] = (byte)(100 + f); sent.Add(frame);
            for (var i = 0; i < 3000; i++) bits.Add((byte)rnd.Next(2));
            for (var i = 63; i >= 0; i--) bits.Add((byte)(Svissr.Sync >> i & 1));
            for (var k = 0; k < frame.Length; k++)
            {
                var v = (byte)((k & 1) != 0 ? (0xFF - frame[k]) ^ table[k] : frame[k] ^ table[k]);
                for (var i = 7; i >= 0; i--) bits.Add((byte)(v >> i & 1));
            }
        }
        var line = new byte[bits.Count]; byte last = 0;
        for (var i = 0; i < line.Length; i++) line[i] = last = (byte)(last ^ bits[i]);
        return Modulate(l, line, sent, esN0Db, rnd);
    }

    /// <summary>2-FSK, deviation a quarter of the bit rate times the modulation index 0.7, four samples a bit, a little off frequency.</summary>
    public static Signal Fsk(CcsdsLink l, byte[] s, List<byte[]> sent, double esN0Db, Random rnd)
    {
        const int Sps = 4; var n = s.Length * Sps; var cu8 = new byte[2 * n];
        var sigma = Math.Sqrt(Sps / Math.Pow(10, esN0Db / 10) / 2); double phase = 0;
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        for (var i = 0; i < n; i++)
        {
            phase += 2 * Math.PI * ((s[i / Sps] != 0 ? 0.35 : -0.35) + 0.02) / Sps;
            cu8[2 * i] = (byte)Math.Clamp(127.5 + 35 * (Math.Cos(phase) + sigma * Gauss()), 0, 255);
            cu8[2 * i + 1] = (byte)Math.Clamp(127.5 + 35 * (Math.Sin(phase) + sigma * Gauss()), 0, 255);
        }
        return new Signal(cu8, Sps * l.Baud, sent, s);
    }

    /// <summary>AX.25: HDLC with bit stuffing, NRZI, G3RUH scrambler.</summary>
    public static Signal Ax25(CcsdsLink l, int packets, double esN0Db, int seed)
    {
        var rnd = new Random(seed); var sent = new List<byte[]>(); var bits = new List<byte>();
        void Flag() { foreach (var c in "01111110") bits.Add((byte)(c - '0')); }
        for (var i = 0; i < 40; i++) Flag();
        for (var p = 0; p < packets; p++)
        {
            var data = new byte[100]; rnd.NextBytes(data); sent.Add(data);
            var crc = Ax25Link.Crc(data); var ones = 0;
            foreach (var b in data.Append((byte)crc).Append((byte)(crc >> 8)))
                for (var i = 0; i < 8; i++)
                {
                    var bit = (byte)(b >> i & 1); bits.Add(bit);
                    ones = bit == 1 ? ones + 1 : 0;
                    if (ones == 5) { bits.Add(0); ones = 0; }
                }
            for (var i = 0; i < 6; i++) Flag();
        }
        var line = new byte[bits.Count]; byte level = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (bits[i] == 0) level ^= 1;
            line[i] = (byte)(level ^ (i >= 12 ? line[i - 12] : 0) ^ (i >= 17 ? line[i - 17] : 0));
        }
        return Modulate(l, line, sent, esN0Db, rnd);
    }

    /// <summary>GVAR: sync word, randomized frames back to back, NRZ-S.</summary>
    public static Signal GvarFrames(CcsdsLink l, int frames, double esN0Db, int seed)
    {
        var rnd = new Random(seed); var table = Gvar.RandomTable(); var sent = new List<byte[]>(); var bits = new List<byte>();
        for (var i = 0; i < 20000; i++) bits.Add((byte)rnd.Next(2));
        for (var f = 0; f < frames; f++)
        {
            var frame = new byte[Gvar.FrameBytes]; rnd.NextBytes(frame);
            for (var k = 0; k < 8; k++) frame[k] = (byte)(Gvar.Sync >> (56 - 8 * k));
            sent.Add((byte[])frame.Clone());
            Gvar.Derandomize(frame, table);
            foreach (var b in frame) for (var i = 7; i >= 0; i--) bits.Add((byte)(b >> i & 1));
        }
        for (var i = 0; i < 4000; i++) bits.Add((byte)rnd.Next(2));
        var line = new byte[bits.Count]; byte level = 0;
        for (var i = 0; i < line.Length; i++) line[i] = level = (byte)(level ^ (1 ^ bits[i]));
        return Modulate(l, line, sent, esN0Db, rnd);
    }

    /// <summary>GAC, DSB, SD and MDL frames as they go on air.</summary>
    public static Signal Raw(CcsdsLink l, int frames, double esN0Db, int seed)
    {
        var rnd = new Random(seed); var sent = new List<byte[]>(); var bits = new List<byte>();
        void Bits(uint value, int n) { for (var i = n - 1; i >= 0; i--) bits.Add((byte)(value >> i & 1)); }
        for (var i = 0; i < 4000; i++) bits.Add((byte)rnd.Next(2));
        var frameBits = l.Coding switch { "gac" => RawLinks.GacBits, "dsb" => 832, "sd" => 480, _ => 3712 };
        var noise = l.Coding == "gac" ? RawLinks.GacNoise() : null;
        for (var f = 0; f < frames; f++)
        {
            var data = new byte[(frameBits + 7) / 8]; rnd.NextBytes(data);
            var (sync, syncBits) = l.Coding switch { "gac" => (RawLinks.GacSync, 32), "dsb" => (0xEDE2u, 16), "sd" => (RawLinks.SdSync, 14), _ => (RawLinks.MdlSync >> 3, 29) };
            for (var k = 0; k < syncBits; k++)
            {
                var bit = (sync >> (syncBits - 1 - k)) & 1; var mask = 0x80 >> (k & 7);
                data[k >> 3] = (byte)(bit != 0 ? data[k >> 3] | mask : data[k >> 3] & ~mask);
            }
            if (frameBits % 8 != 0) data[^1] &= (byte)(0xFF << (8 - frameBits % 8));
            if (l.Coding == "mdl") sent.Add(data.Select(b => (byte)~b).ToArray()); else sent.Add((byte[])data.Clone());
            if (noise != null) sent[^1][^1] ^= (byte)(noise[^1] & 3);        // the two padding bits are scrambled too
            var air = (byte[])data.Clone();
            if (noise != null) for (var i = 0; i < air.Length; i++) air[i] = (byte)(data[i] ^ noise[i]);   // the sync word is under the sequence's zeros
            for (var k = 0; k < frameBits; k++) bits.Add((byte)(air[k >> 3] >> (7 - (k & 7)) & 1));
        }
        for (var i = 0; i < 4000; i++) bits.Add((byte)rnd.Next(2));
        var line = bits.ToArray();
        if (l.Coding == "sd") { byte level = 0; for (var i = 0; i < line.Length; i++) line[i] = level = (byte)(level ^ bits[i]); }
        if (l.Coding == "dsb") line = bits.SelectMany(b => new[] { b, (byte)(1 - b) }).ToArray();
        return Modulate(l, line, sent, esN0Db, rnd);
    }

    private static byte[] Puncture(byte[] full, string rate)
    {
        var p = rate switch { "2/3" => new[] { 0, 1, 0 }, "3/4" => new[] { 0, 1, 0, 1 }, "5/6" => new[] { 0, 1, 0, 1, 2, 1 }, "7/8" => new[] { 0, 1, 1, 1, 0, 1, 2, 1 }, _ => null };
        if (p == null) return full;
        var o = new List<byte>(); var at = 0;
        for (var i = 0; at + 1 < full.Length; i++)
            switch (p[i % p.Length])
            {
                case 0: o.Add(full[at++]); break;
                case 1: o.Add(full[at]); at += 2; break;
                default: o.Add(full[at + 1]); at += 2; break;
            }
        return o.ToArray();
    }

    private static byte[] DifferentialQpsk(byte[] bits, bool swap)
    {
        var o = new byte[bits.Length + 2]; var v = new float[4]; byte pa = 0, pb = 0;
        for (var k = 0; k + 1 < bits.Length; k += 2)
        {
            for (var cur = 0; cur < 4; cur++)
            {
                v[0] = pa; v[1] = pb; v[2] = cur & 1; v[3] = cur >> 1;
                for (var i = 0; i < 4; i++) v[i] = v[i] > 0 ? 1 : -1;
                var got = CcsdsFrameDecoder.DifferentialQpsk(v, swap);
                if (got[0] == bits[k] && got[1] == bits[k + 1]) { pa = (byte)(cur & 1); pb = (byte)(cur >> 1); break; }
            }
            o[k + 2] = pa; o[k + 3] = pb;
        }
        return o;
    }

    private static Signal Modulate(CcsdsLink l, byte[] s, List<byte[]> sent, double esN0Db, Random rnd)
    {
        if (l.Demod == "fsk") return Fsk(l, s, sent, esN0Db, rnd);
        var quad = !l.Pm && l.Demod != "bpsk"; var swapped = l.IqInvert || l.SwapIq || l.Constellation == "bpsk_90";
        var nsym = quad ? s.Length / 2 : s.Length; const int Span = 8;
        var fs = l.Pm ? Math.Max(8 * l.Baud, 5 * (l.SubcarrierHz + l.Baud)) : 4 * l.Baud;
        var n = (int)((nsym + 2 * Span) / l.Baud * fs); var beta = Math.Clamp(l.Rolloff, 0.05, 1);
        double Sym(int k, int rail) => (quad ? s[2 * k + (swapped ? 1 - rail : rail)] : s[k]) == 0 ? -1 : 1;
        // pulse shaping from a table of the root-raised-cosine
        const int Res = 512; var pulse = new double[(2 * Span + 2) * Res + 1];
        for (var i = 0; i < pulse.Length; i++) pulse[i] = BpskIq.Rrc((i - (Span + 1) * Res) / (double)Res, beta);
        double P(double t) { var i = (int)Math.Round((t + Span + 1) * Res); return i < 0 || i >= pulse.Length ? 0 : pulse[i]; }
        var I = new double[n]; var Q = new double[n]; var half = l.Demod == "oqpsk" && quad ? 0.5 : 0;
        for (var i = 0; i < n; i++)
        {
            var t = i * l.Baud / fs - Span / 2.0 - 0.37; var k0 = (int)Math.Floor(t); double a = 0, b = 0;
            for (var k = k0 - Span; k <= k0 + Span + 1; k++) { if (k < 0 || k >= nsym) continue; a += Sym(k, 0) * P(t - k); if (quad) b += Sym(k, 1) * P(t - half - k); }
            I[i] = a; Q[i] = b;
        }
        var offset = 0.002 * l.Baud;
        if (l.Pm)
        {
            double rms = 0; for (var i = 0; i < n; i++) rms += I[i] * I[i]; rms = Math.Sqrt(rms / n);
            for (var i = 0; i < n; i++)
            {
                var m = I[i] / rms; if (l.SubcarrierHz > 0) m *= 1.414 * Math.Cos(2 * Math.PI * l.SubcarrierHz * i / fs);
                var ph = 0.65 * m; I[i] = Math.Cos(ph); Q[i] = Math.Sin(ph);
            }
        }
        double power = 0; for (var i = 0; i < n; i++) power += I[i] * I[i] + Q[i] * Q[i]; power /= n;
        // noise per component for the wanted energy per symbol (for PM only the data sidebands carry it)
        var useful = l.Pm ? power * 0.4 : power;
        var sigma = Math.Sqrt(useful * (fs / l.Baud) / Math.Pow(10, esN0Db / 10) / 2);
        var gain = 0.3 / Math.Sqrt(power + 2 * sigma * sigma) * 127.5; var raw = new byte[n * 2];
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        for (var i = 0; i < n; i++)
        {
            var ph = 0.7 + 2 * Math.PI * offset * i / fs; var c = Math.Cos(ph); var sn = Math.Sin(ph);
            var re = I[i] * c - Q[i] * sn + sigma * Gauss(); var im = I[i] * sn + Q[i] * c + sigma * Gauss();
            raw[2 * i] = (byte)Math.Clamp(127.5 + gain * re, 0, 255); raw[2 * i + 1] = (byte)Math.Clamp(127.5 + gain * im, 0, 255);
        }
        return new Signal(raw, fs, sent, s);
    }
}
