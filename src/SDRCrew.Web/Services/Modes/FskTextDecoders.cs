using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// NOAA / EAS SAME alerts (47 CFR 11.31): 520.83 baud AFSK (mark 2083.3 Hz, space 1562.5 Hz), 16 preamble bytes 0xAB, then the header
    /// ZCZC-ORG-EEE-PSSCCC+TTTT-JJJHHMM-LLLLLLLL- as 7-bit ASCII (least significant bit first), sent three times, and NNNN at the end.
    /// </summary>
    public sealed class EasSameDecoder : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        private readonly AfskSlicer _slicer = new(1822.9, 520.83, 700);
        private static readonly Regex HeaderRx = new(@"^-[A-Z]{3}-[A-Z0-9]{3}(-\d{6})+\+\d{4}-\d{7}-[A-Za-z0-9/ ]{1,8}-$", RegexOptions.Compiled);
        private readonly uint[] _reg = new uint[AfskSlicer.Phases];
        private readonly StringBuilder?[] _collect = new StringBuilder?[AfskSlicer.Phases];
        private readonly int[] _bits = new int[AfskSlicer.Phases];
        private string _last = ""; private DateTime _lastAt;

        public EasSameDecoder() { _slicer.OnBit = OnBit; Info?.Invoke("EAS SAME · " + Loc.T("in ascolto…", "listening…")); }

        public void Feed(ReadOnlySpan<short> pcm8k) => _slicer.Feed(pcm8k);

        private void OnBit(int ph, byte bit, long at)
        {
            // the first bit received is the least significant bit of its character: the register fills from the top
            _reg[ph] = (_reg[ph] >> 1) | ((uint)bit << 31);
            var sb = _collect[ph];
            if (sb == null)
            {
                if (_reg[ph] == 0x435A435A) { _collect[ph] = new StringBuilder(); _bits[ph] = 0; }       // "ZCZC" (the first bit is the lowest bit of the first character)
                else if (_reg[ph] == 0x4E4E4E4E) Emit("NNNN");
                return;
            }
            if (++_bits[ph] < 8) return;
            _bits[ph] = 0;
            var c = (int)(_reg[ph] >> 24) & 0xFF;
            if (c < 32 || c > 126) { _collect[ph] = null; return; }
            sb.Append((char)c);
            if (sb.Length > 270) { _collect[ph] = null; return; }
            if (c == '-' && HeaderRx.IsMatch(sb.ToString())) { Emit("ZCZC" + sb); _collect[ph] = null; }
        }

        private void Emit(string msg)
        {
            // three copies of every message are sent: show each once
            if (msg == _last && (DateTime.UtcNow - _lastAt).TotalSeconds < 8) { _lastAt = DateTime.UtcNow; return; }
            _last = msg; _lastAt = DateTime.UtcNow;
            Text?.Invoke($"[{DateTime.UtcNow:HH:mm:ss}] EAS: {msg}\n");
            Info?.Invoke("EAS: " + msg);
        }

        public void Dispose() { }
    }

    /// <summary>
    /// A 1200 baud asynchronous (8N1) byte stream on the two tones of Bell 202 (1200/2200 Hz) or V.23 (1300/2100 Hz): the higher tone is a 0. Eight bit-timing phases run in parallel; the one
    /// that gives the most good bytes and the fewest framing errors is the one that is read.
    /// </summary>
    internal sealed class Uart1200
    {
        private readonly AfskSlicer _slicer = new(1700, 1200, 1500);
        private readonly int[] _state = new int[AfskSlicer.Phases], _nbits = new int[AfskSlicer.Phases], _acc = new int[AfskSlicer.Phases];
        private readonly double[] _score = new double[AfskSlicer.Phases];
        public int BestPhase { get; private set; }
        /// <summary>A byte from a phase: (phase, byte). Only bytes of the best phase are handed on through <see cref="Byte"/>.</summary>
        public event Action<int, byte>? AnyByte;
        public event Action<byte>? Byte;

        public Uart1200() { _slicer.OnBit = OnBit; }
        public void Feed(ReadOnlySpan<short> pcm) => _slicer.Feed(pcm);

        private void OnBit(int ph, byte raw, long at)
        {
            var bit = raw == 0 ? 1 : 0;                       // mark (the lower tone) is a 1
            switch (_state[ph])
            {
                case 0: if (bit == 0) { _state[ph] = 1; _nbits[ph] = 0; _acc[ph] = 0; } break;
                case 1:
                    _acc[ph] |= bit << _nbits[ph];
                    if (++_nbits[ph] == 8) _state[ph] = 2;
                    break;
                case 2:
                    if (bit == 1)
                    {
                        _score[ph] = _score[ph] * 0.995 + 1;
                        AnyByte?.Invoke(ph, (byte)_acc[ph]);
                        if (ph == BestPhase) Byte?.Invoke((byte)_acc[ph]);
                    }
                    else _score[ph] = _score[ph] * 0.995 - 3;
                    _state[ph] = 0;
                    var best = 0; for (var i = 1; i < AfskSlicer.Phases; i++) if (_score[i] > _score[best]) best = i;
                    if (_score[best] > _score[BestPhase] + 2) BestPhase = best;
                    break;
            }
        }
    }

    /// <summary>UFSK 1200: a raw 1200 baud 8N1 FSK byte stream (1200/2200 Hz) shown as text; bytes that are not printable appear as [0xNN].</summary>
    public sealed class Ufsk1200Decoder : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        private readonly Uart1200 _uart = new();
        private int _col;

        public Ufsk1200Decoder()
        {
            _uart.Byte += b =>
            {
                var s = b is 10 or 13 ? "\n" : b >= 32 && b < 127 ? ((char)b).ToString() : $"[0x{b:X2}]";
                Text?.Invoke(s); _col = s == "\n" ? 0 : _col + s.Length; if (_col > 100) { Text?.Invoke("\n"); _col = 0; }
            };
            Info?.Invoke("UFSK 1200 · " + Loc.T("in ascolto…", "listening…"));
        }

        public void Feed(ReadOnlySpan<short> pcm8k) => _uart.Feed(pcm8k);
        public void Dispose() { }
    }

    /// <summary>
    /// Caller identification on the telephone line (CLIP, ETSI EN 300 659-1 and the Bellcore form): a 1200 baud byte stream (Bell 202 1200/2200 Hz or V.23 1300/2100 Hz) that opens with the
    /// channel seizure (alternating bits) and a mark signal, then message type 0x04 (single data) or 0x80 (multiple data), a length, the parameters and a checksum that makes the sum
    /// of all the bytes zero. Date and time, number and name are shown.
    /// </summary>
    public sealed class ClipDecoder : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        private readonly Uart1200 _uart = new();
        private readonly List<byte>[] _buf = new List<byte>[AfskSlicer.Phases];
        private string _last = ""; private DateTime _lastAt;

        public ClipDecoder()
        {
            for (var i = 0; i < _buf.Length; i++) _buf[i] = new List<byte>();
            _uart.AnyByte += (ph, b) => Push(ph, b);
            Info?.Invoke("CLIP · " + Loc.T("in ascolto…", "listening…"));
        }

        public void Feed(ReadOnlySpan<short> pcm8k) => _uart.Feed(pcm8k);

        private void Push(int ph, byte b)
        {
            var l = _buf[ph]; l.Add(b);
            if (l.Count > 400) l.RemoveRange(0, 200);
            for (var i = Math.Max(0, l.Count - 300); i + 3 <= l.Count; i++)
            {
                if (l[i] != 0x04 && l[i] != 0x80) continue;
                var len = l[i + 1]; var total = len + 3;               // type, length, data, checksum
                if (len < 2 || i + total > l.Count) continue;
                var sum = 0; for (var k = i; k < i + total; k++) sum += l[k];
                if ((sum & 0xFF) != 0) continue;
                Message(l.GetRange(i, total).ToArray());
                l.Clear(); return;
            }
        }

        private void Message(byte[] m)
        {
            var parts = new List<string>();
            string Ascii(int from, int n) => new string(m.Skip(from).Take(n).Select(c => c >= 32 && c < 127 ? (char)c : '?').ToArray());
            string DateTimeText(string s) => s.Length == 8 && s.All(char.IsDigit) ? $"{s[2..4]}/{s[0..2]} {s[4..6]}:{s[6..8]}" : s;
            if (m[0] == 0x04)
            {
                var data = Ascii(2, m[1]);
                if (data.Length >= 8) { parts.Add(DateTimeText(data[..8])); if (data.Length > 8) parts.Add(Loc.T("numero ", "number ") + data[8..]); }
            }
            else
            {
                var i = 2; var end = 2 + m[1];
                while (i + 2 <= end)
                {
                    var t = m[i]; var n = m[i + 1]; if (i + 2 + n > end) break;
                    var v = Ascii(i + 2, n);
                    parts.Add(t switch { 0x01 => DateTimeText(v), 0x02 => Loc.T("numero ", "number ") + v, 0x03 => Loc.T("chiamato ", "called ") + v, 0x04 => Loc.T("numero non disponibile (", "number unavailable (") + v + ")", 0x07 => Loc.T("nome ", "name ") + v, 0x08 => Loc.T("nome non disponibile (", "name unavailable (") + v + ")", _ => $"[{t:X2}] {v}" });
                    i += 2 + n;
                }
            }
            var line = "CLIP: " + string.Join(" · ", parts);
            if (line == _last && (DateTime.UtcNow - _lastAt).TotalSeconds < 3) return;
            _last = line; _lastAt = DateTime.UtcNow;
            Text?.Invoke($"[{DateTime.UtcNow:HH:mm:ss}] {line}\n"); Info?.Invoke(line);
        }

        public void Dispose() { }
    }

    /// <summary>
    /// FMS (the German BOS Funkmeldesystem): 1200 baud FFSK, 1 = 1200 Hz and 0 = 1800 Hz; twelve 1 bits, the synchronisation byte 0x1A, then 48 bits: service, state, place, vehicle, status,
    /// build stage, direction, short information and 7 check bits. The fields are read with the first received bit as the lowest bit of every nibble; the check polynomial is x^7+x^6+x^2+1.
    /// Not yet checked against a real transmission.
    /// </summary>
    public sealed class FmsDecoder : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        private readonly AfskSlicer _slicer = new(1500, 1200, 1000);
        private readonly uint[] _sync = new uint[AfskSlicer.Phases];
        private readonly List<int>?[] _tele = new List<int>?[AfskSlicer.Phases];
        private string _last = ""; private DateTime _lastAt;
        private static readonly string[] Services = { "?", "Polizei", "BGS", "BKA", "Zoll", "THW", "Feuerwehr", "Hilfsorg.", "Bundeswehr", "Rotes Kreuz", "Johanniter", "Malteser", "ASB", "DLRG", "Rettungsdienst", "BOS" };

        public FmsDecoder() { _slicer.OnBit = OnBit; Info?.Invoke("FMS · " + Loc.T("in ascolto…", "listening…")); }
        public void Feed(ReadOnlySpan<short> pcm8k) => _slicer.Feed(pcm8k);

        private void OnBit(int ph, byte raw, long at)
        {
            var bit = raw == 0 ? 1 : 0;                                   // 1800 Hz (above the centre) is a 0, 1200 Hz a 1
            if (_tele[ph] is { } t)
            {
                t.Add(bit);
                if (t.Count == 48) { _tele[ph] = null; Telegram(t); }
                return;
            }
            _sync[ph] = ((_sync[ph] << 1) | (uint)bit) & 0x7FFFF;
            if (_sync[ph] == 0x7FF1A) _tele[ph] = new List<int>(48);
        }

        /// <summary>The 7 check bits of the 40 information bits (generator x^7+x^6+x^2+1, the information bits first).</summary>
        public static int Crc7(IReadOnlyList<int> info40)
        {
            var reg = 0;
            foreach (var b in info40)
            {
                var fb = ((reg >> 6) & 1) ^ b;
                reg = (reg << 1) & 0x7F;
                if (fb == 1) reg ^= 0x45;                                  // x^6+x^2+1
            }
            return reg;
        }

        private static int Nibble(IReadOnlyList<int> t, int at) => t[at] | (t[at + 1] << 1) | (t[at + 2] << 2) | (t[at + 3] << 3);

        private void Telegram(List<int> t)
        {
            var service = Nibble(t, 0); var state = Nibble(t, 4); var place = (Nibble(t, 8) << 4) | Nibble(t, 12);
            var veh = $"{Nibble(t, 16):X}{Nibble(t, 20):X}{Nibble(t, 24):X}{Nibble(t, 28):X}"; var status = Nibble(t, 32);
            var stage = t[36]; var dir = t[37]; var tki = t[38] | (t[39] << 1);
            var crc = 0; for (var i = 0; i < 7; i++) crc = (crc << 1) | t[40 + i];
            var ok = Crc7(t.Take(40).ToList()) == crc;
            var hex = new StringBuilder(); for (var i = 0; i < 48; i += 4) hex.Append(Nibble(t, i).ToString("x"));
            var line = $"FMS: {Services[service]} · {Loc.T("Land", "state")} {state:X} · {Loc.T("Ort", "place")} {place:X2} · {Loc.T("Veicolo", "vehicle")} {veh} · {Loc.T("Stato", "status")} {status:X} · {(dir == 1 ? "LST→FZG" : "FZG→LST")} · {Loc.T("Stadio", "stage")} {stage} · TKI {new[] { "I", "II", "III", "IV" }[tki]} · {hex} {(ok ? "(CRC ok)" : "(CRC ?)")}";
            if (line == _last && (DateTime.UtcNow - _lastAt).TotalSeconds < 2) return;
            _last = line; _lastAt = DateTime.UtcNow;
            Text?.Invoke($"[{DateTime.UtcNow:HH:mm:ss}] {line}\n"); Info?.Invoke(line);
        }

        public void Dispose() { }
    }
}
