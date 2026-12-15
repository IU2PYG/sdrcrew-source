using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Inmarsat-C (STD-C) forward TDM channel: 1200 symbol/s BPSK, frames of 10368 symbols (8.64 s) laid out as 64 rows of [2 unique-word symbols + 160 data symbols];
    /// rows are sent in a permuted order, the data are interleaved column-wise, rate 1/2 K=7 convolutional code, 640 bytes per frame that are bit-reversed and
    /// conditionally complemented in groups of 4 by a short scrambler; the bytes are packets with a one-byte descriptor, a length and a two-byte Fletcher-type checksum.
    /// Written from public descriptions of the channel; the unknown conventions (code pair order and polarity, which scrambler bit complements) are found
    /// on the signal itself: the right combination is the one for which the packet checksums come out valid.
    /// </summary>
    public static class InmarsatC
    {
        public const int FrameSymbols = 10368, Rows = 64, RowSymbols = 162, DataPerRow = 160;
        // unique word, one bit per row, as received with normal polarity
        private static readonly int[] Uw = ParseBits("0000011111101010110011011101101001001110001011110010100011000010");
        private static int[] ParseBits(string s) => s.Select(c => c - '0').ToArray();

        public sealed class Packet { public int Descriptor; public byte[] Data = Array.Empty<byte>(); public bool ChecksumOk; public int FrameNumber; }
        public sealed class Frame { public long SymbolPos; public int Variant; public int ValidPackets; public int Packets; public byte[] Bytes = Array.Empty<byte>(); public List<Packet> List = new(); }

        // ---------------------------------------------------------------- frame sync
        /// <summary>Correlation of the unique word at position <paramref name="p"/>: positive for normal polarity, negative for inverted.</summary>
        public static double Correlate(float[] sym, int p)
        {
            double c = 0;
            for (var j = 0; j < Rows; j++) { var u = Uw[j] == 1 ? 1 : -1; c += u * (sym[p + j * RowSymbols] + sym[p + j * RowSymbols + 1]); }
            return c;
        }

        /// <summary>All frame starts: the best offset modulo the frame length, then every frame on that lattice with the sign that fits (re-aligned within a few symbols).</summary>
        public static List<(int pos, int sign, double score)> Lattice(float[] sym)
        {
            var n = sym.Length; var list = new List<(int, int, double)>();
            var span = (Rows - 1) * RowSymbols + 2;
            if (n < span + 10) return list;
            var best = new double[FrameSymbols];
            for (var p = 0; p + span <= n; p++) best[p % FrameSymbols] += Math.Abs(Correlate(sym, p));
            var off = Array.IndexOf(best, best.Max());
            for (var p0 = off; p0 + span <= n; p0 += FrameSymbols)
            {
                var bp = p0; var bc = 0.0;
                for (var d = -4; d <= 4; d++) { var p = p0 + d; if (p < 0 || p + span > n) continue; var c = Correlate(sym, p); if (Math.Abs(c) > Math.Abs(bc)) { bc = c; bp = p; } }
                list.Add((bp, bc >= 0 ? 1 : -1, Math.Abs(bc)));
            }
            return list;
        }

        // ---------------------------------------------------------------- one frame
        /// <summary>The 10240 soft symbols of one frame in encoder order (de-permuted rows, unique word dropped, de-interleaved column by column); sign 1 = normal polarity.</summary>
        public static float[] Deinterleave(float[] sym, int pos, int sign)
        {
            var matrix = new float[Rows][];
            for (var j = 0; j < Rows; j++)
            {
                var i = j * 39 % 64; matrix[i] = new float[DataPerRow];
                for (var k = 0; k < DataPerRow; k++) matrix[i][k] = sym[pos + j * RowSymbols + 2 + k] * sign;
            }
            var o = new float[Rows * DataPerRow]; var q = 0;
            for (var c = 0; c < DataPerRow; c++) for (var i = 0; i < Rows; i++) o[q++] = matrix[i][c];
            return o;
        }

        private static int Parity(int x) => System.Numerics.BitOperations.PopCount((uint)x) & 1;

        /// <summary>Soft Viterbi for a rate 1/2, K=7 code: starts and ends in state 0; bit 1 of a code symbol corresponds to a positive soft value.</summary>
        public static byte[] Viterbi(float[] soft, int ga, int gb, bool swapPair)
        {
            var steps = soft.Length / 2; var metric = new float[64]; var nm = new float[64];
            Array.Fill(metric, float.NegativeInfinity); metric[0] = 0;
            var from = new byte[steps, 64]; var bit = new byte[steps, 64];
            // the new bit is the most significant bit of the register: state = last 6 bits
            for (var t = 0; t < steps; t++)
            {
                float a = soft[2 * t], b = soft[2 * t + 1]; if (swapPair) (a, b) = (b, a);
                Array.Fill(nm, float.NegativeInfinity);
                for (var st = 0; st < 64; st++)
                {
                    if (float.IsNegativeInfinity(metric[st])) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        var reg = u << 6 | st; var oa = Parity(reg & ga); var ob = Parity(reg & gb);
                        var m = metric[st] + (oa == 1 ? a : -a) + (ob == 1 ? b : -b); var ns = reg >> 1;
                        if (m > nm[ns]) { nm[ns] = m; from[t, ns] = (byte)st; bit[t, ns] = (byte)u; }
                    }
                }
                (metric, nm) = (nm, metric);
            }
            var cur = 0; var bits = new byte[steps];
            for (var t = steps - 1; t >= 0; t--) { bits[t] = bit[t, cur]; cur = from[t, cur]; }
            var bytes = new byte[steps / 8];
            for (var i = 0; i < bytes.Length * 8; i++) bytes[i >> 3] |= (byte)(bits[i] << (7 - (i & 7)));
            return bytes;
        }

        private static byte Rev(byte b) { var r = 0; for (var i = 0; i < 8; i++) if ((b >> i & 1) != 0) r |= 1 << (7 - i); return (byte)r; }

        /// <summary>Bit-reverses every byte and complements groups of four bytes according to the scrambler (register 0x80, output bit 0, feedback bits 0,2,3,4 into bit 7).</summary>
        public static byte[] Descramble(byte[] coded, bool complementOnOne)
        {
            var o = new byte[coded.Length]; var reg = 0x80;
            for (var g = 0; g * 4 + 3 < coded.Length; g++)
            {
                var bit = reg & 1; var flip = complementOnOne ? bit == 1 : bit == 0;
                for (var k = 0; k < 4; k++) { var b = Rev(coded[g * 4 + k]); o[g * 4 + k] = flip ? (byte)~b : b; }
                var fb = (reg ^ reg >> 2 ^ reg >> 3 ^ reg >> 4) & 1; reg = reg >> 1 | fb << 7;
            }
            return o;
        }

        public static bool Checksum(byte[] p, int start, int len)
        {
            if (len < 3) return false;
            int c0 = 0, c1 = 0;
            for (var i = 0; i < len; i++) { var b = i >= len - 2 ? 0 : p[start + i]; c0 = (c0 + b) & 0xFF; c1 = (c1 + c0) & 0xFF; }
            return p[start + len - 2] == ((c0 - c1) & 0xFF) && p[start + len - 1] == ((c1 - 2 * c0) & 0xFF);
        }

        public static List<Packet> Packets(byte[] b)
        {
            var res = new List<Packet>(); var i = 0;
            while (i < b.Length)
            {
                var d = b[i]; if (d == 0) break;
                int len;
                if ((d & 0x80) == 0) len = (d & 0x0F) + 1;
                else if ((d & 0xC0) == 0x80) { if (i + 1 >= b.Length) break; len = b[i + 1] + 2; }
                else break;
                if (len < 3 || i + len > b.Length) break;
                var p = new Packet { Descriptor = d, Data = b.AsSpan(i, len).ToArray(), ChecksumOk = Checksum(b, i, len) };
                if (d == 0x7D && len >= 4) p.FrameNumber = b[i + 2] << 8 | b[i + 3];
                res.Add(p); i += len;
            }
            return res;
        }

        private static readonly (int ga, int gb)[] Polys = { (0x6D, 0x4F), (0x4F, 0x6D), (0x5B, 0x79), (0x79, 0x5B) };    // as written, and bit-reversed (the register order is not known)

        /// <summary>Decodes one frame trying every convention; the one with the most valid packet checksums wins (remembered in <paramref name="variant"/> for the next frames).</summary>
        public static Frame DecodeFrame(float[] sym, int pos, int sign, ref int variant)
        {
            var enc = Deinterleave(sym, pos, sign); Frame? best = null;
            for (var c = 0; c < 32; c++)
            {
                if (variant >= 0 && c != variant) continue;
                var v = c >> 1; var co = (c & 1) == 1;
                var (ga, gb) = Polys[v & 3]; var swap = (v & 4) != 0; var inv = (v & 8) != 0;
                var soft = inv ? enc.Select(x => -x).ToArray() : enc;
                var bytes = Descramble(Viterbi(soft, ga, gb, swap), co); var pk = Packets(bytes);
                var valid = pk.Count(p => p.ChecksumOk);
                if (best == null || valid > best.ValidPackets) best = new Frame { SymbolPos = pos, Variant = c, ValidPackets = valid, Packets = pk.Count, Bytes = bytes, List = pk };
            }
            return best!;
        }

        private static readonly Dictionary<int, (string Name, int AddrLen)> EgcTypes = new()
        {
            [0x00] = ("all ships general call", 3), [0x02] = ("FleetNET group call", 5), [0x04] = ("SafetyNET navigational/met/piracy, rectangular area", 7),
            [0x11] = ("system message", 4), [0x13] = ("SafetyNET coastal warning", 6), [0x14] = ("shore-to-ship distress alert, circular area", 7),
            [0x23] = ("EGC system message", 6), [0x24] = ("SafetyNET circular area warning", 7), [0x31] = ("NAVAREA/METAREA warning", 4),
            [0x33] = ("download group identity", 6), [0x34] = ("SAR coordination, rectangular area", 7), [0x44] = ("SAR coordination, circular area", 7),
            [0x72] = ("FleetNET (chargeable)", 5), [0x73] = ("FleetNET (chargeable) 73", 6),
        };
        private static readonly string[] Priority = { "routine", "safety", "urgency", "distress" };
        private static readonly string[] Regions = { "AOR-W", "AOR-E", "POR", "IOR" };

        /// <summary>A readable line (or lines) for a packet: EGC messages with their text, bulletin board with frame number, region and station, others as hex.</summary>
        public static string Describe(Packet p)
        {
            var d = p.Data; var ok = p.ChecksumOk ? "" : " [checksum errato]";
            switch (p.Descriptor)
            {
                case 0x7D when d.Length >= 9:
                    return $"bulletin board: frame {p.FrameNumber} ({p.FrameNumber * 8.64 / 3600 % 24:0.00} h), regione {Regions[d[7] >> 6]}, stazione terrestre {d[7] & 0x3F}{ok}";
                case 0xB1:
                case 0xB2 when d.Length >= 10:
                    {
                        var type = d[2]; var name = EgcTypes.TryGetValue(type, out var t) ? t.Name : $"tipo 0x{type:X2}"; var al = EgcTypes.TryGetValue(type, out var t2) ? t2.AddrLen : 3;
                        var pres = d[7]; var start = Math.Min(d.Length - 2, 8 + al);
                        var text = pres == 0 ? Ia5(d.AsSpan(start, d.Length - 2 - start)) : Convert.ToHexString(d.AsSpan(start, d.Length - 2 - start));
                        return $"EGC {name}, priorità {Priority[d[3] >> 5 & 3]}, ripetizione {d[3] & 0x1F}, messaggio {d[4] << 8 | d[5]}, pacchetto {d[6]}, indirizzo {Convert.ToHexString(d.AsSpan(8, Math.Min(al, d.Length - 10)))}{ok}\n        testo: {text.Trim().Replace("\n", " | ")}";
                    }
                case 0x6C: return "canale di segnalazione" + ok;
                case 0x81: return "annuncio di canale" + ok;
                case 0x83: return "assegnazione di canale logico" + ok;
                case 0xA8: return "conferma / poll individuale" + ok;
                case 0xAA: return "messaggio indirizzato: " + Ia5(d.AsSpan(5, Math.Max(0, d.Length - 7))) + ok;
                default: return $"descrittore 0x{p.Descriptor:X2}, {d.Length} byte{ok}";
            }
        }

        public sealed record FileResult(int Frames, int Packets, int ValidPackets, IReadOnlyList<EgcMessage> Messages, string Report);

        /// <summary>Decodes a cu8 recording (any length, 60 s pieces with 10 s overlap) of an Inmarsat-C TDM channel; writes stdc.txt (bulletin boards, EGC messages, packets).</summary>
        public static FileResult DecodeCu8(string path, double fs, string outDir, Action<string>? progress = null)
        {
            using var f = File.OpenRead(path); var seg = (int)(60 * fs); var over = (int)(10 * fs); var raw = new byte[seg * 2];
            var allPk = new List<Packet>(); var lines = new List<string>(); var seenPk = new HashSet<string>(); var variant = -1; var frames = 0; var total = f.Length / 2;
            for (long start = 0; start < total - fs * 12; start += seg - over)
            {
                f.Position = start * 2; var n = f.Read(raw, 0, raw.Length) / 2; if (n < fs * 12) break;
                var i = new float[n]; var q = new float[n]; double mi = 0, mq = 0;
                for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; mi += i[k]; mq += q[k]; }
                mi /= n; mq /= n; for (var k = 0; k < n; k++) { i[k] -= (float)mi; q[k] -= (float)mq; }
                var fc = BpskIq.FindCarrier(i, q, (int)fs, n / 8, Math.Min(1 << 18, n / 2));
                var soft = BpskIq.Demodulate(i, q, (int)fs, 1200, fc);
                var sd = Math.Sqrt(soft.Sum(x => (double)x * x) / Math.Max(1, soft.Length)); if (sd <= 0) continue; for (var k = 0; k < soft.Length; k++) soft[k] /= (float)sd;
                foreach (var (p, sign, score) in Lattice(soft))
                {
                    var fr = DecodeFrame(soft, p, sign, ref variant);
                    if (variant < 0 && fr.ValidPackets >= 2) variant = fr.Variant;
                    if (fr.ValidPackets < 2) continue;
                    frames++;
                    foreach (var pk in fr.List) if (seenPk.Add(Convert.ToHexString(pk.Data))) { allPk.Add(pk); if (pk.Descriptor is 0x7D or 0xB1 or 0xB2 or 0xAA) lines.Add(Describe(pk)); }
                }
                progress?.Invoke($"STD-C {100.0 * f.Position / Math.Max(1, f.Length):0}%, {frames} frame");
            }
            var msgs = Reassemble(allPk); var valid = allPk.Count(x => x.ChecksumOk);
            if (frames > 0)
            {
                Directory.CreateDirectory(outDir);
                var all = new List<string>(); all.Add($"Inmarsat-C: {frames} frame, {allPk.Count} pacchetti ({valid} con checksum valido)"); all.Add("");
                foreach (var m in msgs) all.Add($"EGC {m.Type} n.{m.Number}: {m.Text}");
                all.Add(""); all.AddRange(lines);
                File.WriteAllLines(Path.Combine(outDir, "stdc.txt"), all);
            }
            return new FileResult(frames, allPk.Count, valid, msgs, $"STD-C: {frames} frame, {allPk.Count} pacchetti, {msgs.Count} messaggi EGC");
        }

        public sealed class EgcMessage { public string Type = ""; public int Number; public int Priority; public string Address = ""; public int Packets; public int FirstPacket; public string Text = ""; }

        /// <summary>Joins the text of EGC packets that share type, message number and address, in packet-number order (duplicates dropped).</summary>
        public static List<EgcMessage> Reassemble(IEnumerable<Packet> packets)
        {
            var groups = new Dictionary<(int, int, string), SortedDictionary<int, string>>(); var info = new Dictionary<(int, int, string), EgcMessage>();
            foreach (var p in packets)
            {
                var d = p.Data; if (p.Descriptor is not (0xB1 or 0xB2) || !p.ChecksumOk || d.Length < 10 || d[7] != 0) continue;
                var type = d[2]; var al = EgcTypes.TryGetValue(type, out var t) ? t.AddrLen : 3; var start = Math.Min(d.Length - 2, 8 + al);
                var addr = Convert.ToHexString(d.AsSpan(8, Math.Min(al, d.Length - 10))); var key = (type, d[4] << 8 | d[5], addr.Substring(0, Math.Min(4, addr.Length)));
                if (!groups.TryGetValue(key, out var g)) { groups[key] = g = new(); info[key] = new EgcMessage { Type = t.Name ?? $"tipo 0x{type:X2}", Number = key.Item2, Priority = d[3] >> 5 & 3, Address = addr }; }
                g[d[6] * 1000 + g.Count] = Ia5(d.AsSpan(start, d.Length - 2 - start));
            }
            var res = new List<EgcMessage>();
            foreach (var (k, g) in groups) { var m = info[k]; m.Packets = g.Count; m.FirstPacket = g.Keys.First(); m.Text = string.Concat(g.Values).Replace("\n", " ").Trim(); res.Add(m); }
            return res;
        }

        /// <summary>One-byte text of a packet field: IA5 (7 bits) with control characters shown as dots; CR/LF kept.</summary>
        public static string Ia5(ReadOnlySpan<byte> d)
        {
            var sb = new StringBuilder();
            foreach (var x in d) { var c = x & 0x7F; sb.Append(c == 10 || c == 13 ? '\n' : c >= 32 && c < 127 ? (char)c : '.'); }
            return sb.ToString();
        }
    }
}
