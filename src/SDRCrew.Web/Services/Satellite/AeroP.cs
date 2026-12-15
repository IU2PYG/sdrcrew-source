using System;
using System.Collections.Generic;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Inmarsat Aero P channel at 10.5 kbit/s (OQPSK, 5250 symbols/s on each of the two branches, frames of 5250 bits = 0.5 s). Per frame: a 32-bit unique word
    /// 0xE15AE893 on each branch (seen with either polarity), a 16-bit header (format, superframe marker, the frame counter twice), 178 filler bits, and
    /// 4992 coded bits: a 64 x 78 block interleaver (rows read in the order 27 i mod 64), convolutional code rate 1/2, K = 7, polynomials 109 and 79 without
    /// inversion, a 15-bit additive scrambler, and 2496 information bits = 26 signal units of 12 bytes (10 bytes + CRC-16, X.25 form, LSB first).
    /// The protocol constants are those described for the open decoder JAERO (facts only, no code taken); the chain was verified on a real recording.
    /// </summary>
    public static class AeroP
    {
        public const uint UniqueWord = 0xE15AE893;
        public const int FrameBitsPerBranch = 2625;

        public sealed record Frame(int Position, int Header, int ValidUnits, IReadOnlyList<byte[]> Units);

        public static double Correlate(IReadOnlyList<float> x, int p)
        {
            double c = 0; for (var k = 0; k < 32; k++) c += (((UniqueWord >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(x[p + k]); return c;
        }

        /// <summary>Finds frame starts: positions where both branches show the unique word (any polarity) with at most <paramref name="maxErrors"/> bit errors each.</summary>
        public static List<(int pos, int sign0, int sign1)> FindFrames(IReadOnlyList<float> x0, IReadOnlyList<float> x1, int maxErrors = 6)
        {
            var o = new List<(int, int, int)>(); var min = 32 - 2 * maxErrors;
            for (var p = 0; p + 32 < x0.Count && p + 34 < x1.Count; p++)
            {
                var a = Correlate(x0, p); if (Math.Abs(a) < min) continue;
                double best = 0; for (var d = -2; d <= 2; d++) { if (p + d < 0) continue; var b = Correlate(x1, p + d); if (Math.Abs(b) > Math.Abs(best)) best = b; }
                if (Math.Abs(best) >= min) o.Add((p, Math.Sign(a), Math.Sign(best)));
            }
            return o;
        }

        private static byte[]? _scr;
        private static byte[] Scrambler()
        {
            if (_scr != null) return _scr;
            var o = new byte[2600]; var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
            for (var i = 0; i < o.Length; i++) { var fb = st[0] ^ st[14]; o[i] = (byte)fb; for (var k = 14; k > 0; k--) st[k] = st[k - 1]; st[0] = fb; }
            return _scr = o;
        }

        private static int Crc16(byte[] d, int off, int len)
        {
            var c = 0xFFFF;
            for (var i = 0; i < len; i++) { c ^= d[off + i]; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; }
            return c ^ 0xFFFF;
        }

        /// <summary>Decodes the frame whose unique word starts at <paramref name="p"/> on the two branches; <paramref name="sign0"/>/<paramref name="sign1"/> undo the branch polarities.</summary>
        public static Frame? Decode(IReadOnlyList<float> x0, IReadOnlyList<float> x1, int p, int sign0, int sign1)
        {
            if (p + 32 + 2593 > x0.Count || p + 32 + 2593 > x1.Count) return null;
            var vals = new float[5186];
            for (var k = 0; k < 2593; k++) { vals[2 * k] = x0[p + 32 + k] * sign0; vals[2 * k + 1] = x1[p + 32 + k] * sign1; }
            var header = 0; for (var i = 0; i < 16; i++) header = (header << 1) | (vals[i] > 0 ? 1 : 0);
            var coded = new float[4992]; Array.Copy(vals, 16 + 178, coded, 0, 4992);
            var d = new float[4992];
            for (var c = 0; c < 78; c++) for (var i = 0; i < 64; i++) d[c * 64 + i] = coded[(27 * i % 64) * 78 + c];
            var v = new float[4992];
            for (var i = 0; i + 1 < 4992; i += 2) { v[i] = d[i]; v[i + 1] = -d[i + 1]; }      // the shared decoder inverts its second branch, this code does not
            var bits = Ccsds.Conv.Decode(v); var scr = Scrambler();
            var n = Math.Min(bits.Length, 2496); var bytes = new byte[n / 8];
            for (var i = 0; i < bytes.Length; i++) { var x = 0; for (var k = 0; k < 8; k++) x |= (bits[i * 8 + k] ^ scr[i * 8 + k]) << k; bytes[i] = (byte)x; }
            var units = new List<byte[]>(); var ok = 0;
            for (var s = 0; s + 12 <= bytes.Length; s += 12)
            {
                var u = bytes.AsSpan(s, 12).ToArray();
                if (Crc16(bytes, s, 10) == (u[10] | (u[11] << 8))) { ok++; units.Add(u); }
            }
            return new Frame(p, header, ok, units);
        }
    }

    /// <summary>
    /// Signal units to messages: an ISU (type 0x71: AES id, GES id, queue/reference numbers, a sequence number that counts the following units, the number of
    /// octets in the last one, 2 data bytes) followed by SSUs (top two bits of byte 0 set, sequence number in the rest, 8 data bytes each). A reassembled block that begins
    /// FF FF and ends with ETX/ETB is an ACARS message: mode, 7-byte aircraft registration, TAK, 2-byte label, block id, text; every byte carries odd parity in bit 7.
    /// </summary>
    public sealed class AeroMessages
    {
        public sealed record Message(string Aes, int Ges, string Registration, string Mode, string Label, string BlockId, string Text, string Hex, bool Acars);
        private readonly List<byte> _buf = new(); private int _expect = -1, _last; private string _aes = ""; private int _ges, _qr;
        public Action<Message>? OnMessage;
        public int Messages;

        public void Feed(byte[] su)
        {
            if (su.Length < 12) return;
            if (su[0] == 0x71)
            {
                _aes = Convert.ToHexString(su, 1, 3); _ges = su[4]; _qr = su[5]; var seq = su[6] & 0x3F; _last = su[7] >> 4;
                _buf.Clear();
                if (seq == 0) { _buf.AddRange(su.Skip(8).Take(Math.Min(2, _last + 1))); Finish(); _expect = -1; }
                else { _buf.Add(su[8]); _buf.Add(su[9]); _expect = seq; }
            }
            else if ((su[0] & 0xC0) == 0xC0 && _expect > 0)
            {
                var seq = su[0] & 0x3F;
                if (su[1] != _qr || seq != _expect - 1) { _expect = -1; _buf.Clear(); return; }
                var take = seq == 0 ? Math.Min(8, _last + 1) : 8;
                _buf.AddRange(su.Skip(2).Take(take)); _expect = seq;
                if (seq == 0) { Finish(); _expect = -1; }
            }
        }

        private void Finish()
        {
            var b = _buf.ToArray(); _buf.Clear(); Messages++;
            string Clean(int from, int n) => new string(b.Skip(from).Take(n).Select(x => (char)(x & 0x7F)).Select(c => c == 0x7F ? '␡' : c).ToArray());
            if (b.Length >= 16 && b[0] == 0xFF && b[1] == 0xFF)
            {
                var reg = Clean(4, 7).TrimStart('.'); var label = Clean(12, 2); var text = "";
                if (b[15] == 0x02 && b.Length > 21) text = new string(b.Skip(16).Take(b.Length - 21).Select(x => (char)(x & 0x7F)).Select(c => c < 32 && c != 10 && c != 13 ? '.' : c).ToArray());
                OnMessage?.Invoke(new Message(_aes, _ges, reg, ((char)(b[3] & 0x7F)).ToString(), label, ((char)(b[14] & 0x7F)).ToString(), text, Convert.ToHexString(b), true));
            }
            else OnMessage?.Invoke(new Message(_aes, _ges, "", "", "", "", "", Convert.ToHexString(b), false));
        }
    }

    /// <summary>Decodes a recording (I/Q interleaved) of an Aero 10.5k P channel with the demodulator run at several carrier-loop bandwidths: slips of the loop are what spoil a frame, and which bandwidth avoids them depends on the signal.</summary>
    public static class AeroPReceiver
    {
        public sealed record Result(IReadOnlyList<AeroP.Frame> Frames, IReadOnlyList<AeroMessages.Message> Messages, int FramesFound);

        public static Result Decode(float[] iq, int sampleRate, Action<string>? log = null)
        {
            var best = new SortedDictionary<int, AeroP.Frame>(); var found = 0;
            foreach (var bw in new[] { 0.0015, 0.01, 0.02, 0.04, 0.006, 0.03 })
            {
                var demod = new LrptDemod(sampleRate, 5250, 0.6, bw); var soft = new List<float>(); demod.Push(iq, soft);
                var x0 = new List<float>(soft.Count / 2); var x1 = new List<float>(soft.Count / 2);
                for (var i = 0; i + 1 < soft.Count; i += 2) { x0.Add(Math.Clamp(soft[i], -1f, 1f)); x1.Add(Math.Clamp(soft[i + 1], -1f, 1f)); }
                var frames = AeroP.FindFrames(x0, x1, 8); found = Math.Max(found, frames.Count); var ok = 0;
                foreach (var (p, a, b) in frames)
                {
                    var f = AeroP.Decode(x0, x1, p, a, b); if (f == null || f.ValidUnits == 0) continue;
                    ok++; var slot = (int)Math.Round(p / 2625.0);                       // one frame every 2625 values per branch
                    if (!best.TryGetValue(slot, out var old) || f.ValidUnits > old.ValidUnits) best[slot] = f;
                }
                log?.Invoke($"larghezza anello {bw}: {frames.Count} trame trovate, {ok} decodificate");
            }
            var msgs = new List<AeroMessages.Message>(); var m = new AeroMessages { OnMessage = msgs.Add };
            foreach (var f in best.Values) foreach (var u in f.Units) m.Feed(u);
            return new Result(best.Values.ToList(), msgs, found);
        }

        /// <summary>Decodes a cu8 recording in 120 s pieces (messages cut at a piece boundary are lost); writes aero.txt with the messages and returns them.</summary>
        public static (int Frames, IReadOnlyList<AeroMessages.Message> Messages) DecodeCu8(string path, int sampleRate, string outDir, Action<string>? progress = null)
        {
            using var f = System.IO.File.OpenRead(path); var seg = 120 * sampleRate; var raw = new byte[seg * 2]; var frames = 0; var msgs = new List<AeroMessages.Message>();
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < sampleRate * 5) break;
                var iq = new float[2 * n]; for (var k = 0; k < 2 * n; k++) iq[k] = (raw[k] - 127.5f) / 127.5f;
                var r = Decode(iq, sampleRate); frames += r.Frames.Count; msgs.AddRange(r.Messages);
                progress?.Invoke($"Aero {100.0 * f.Position / Math.Max(1, f.Length):0}%, {frames} trame, {msgs.Count} messaggi");
            }
            if (frames > 0)
            {
                System.IO.Directory.CreateDirectory(outDir); var lines = new List<string> { $"Inmarsat Aero 10,5k: {frames} trame, {msgs.Count} messaggi", "" };
                foreach (var m in msgs) lines.Add($"AES {m.Aes} GES {m.Ges} {m.Registration} mod {m.Mode} etichetta {m.Label} blocco {m.BlockId}{(m.Acars ? "" : " [non ACARS]")}: " + (m.Acars ? m.Text.Replace("\r", " ").Replace("\n", " ") : m.Hex));
                System.IO.File.WriteAllLines(System.IO.Path.Combine(outDir, "aero.txt"), lines);
            }
            return (frames, msgs);
        }
    }
}
