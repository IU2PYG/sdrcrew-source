using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    /// <summary>A secondary-radar reply of the old kind (Mode A identity or Mode C altitude), as the twelve code bits of its pulses.</summary>
    public sealed class ModeAcReply
    {
        /// <summary>The four octal digits ABCD of the identity code (the "squawk"), as a number 0-7777 written in octal: 0x1234 is NOT used, this is the plain digits, e.g. 7700.</summary>
        public int Squawk { get; init; }
        /// <summary>The same pulses read as a Gillham altitude, feet; null when the pattern is not a valid altitude.</summary>
        public int? AltitudeFt { get; init; }
        public double Level { get; init; }
        public bool Spi { get; init; }
        public DateTime TimeUtc { get; init; } = DateTime.UtcNow;
    }

    /// <summary>The codes of Mode A and C: which pulse is which bit, the squawk digits, and the Gillham (Gray) altitude code.</summary>
    public static class ModeAcCodes
    {
        // The slots after the framing pulse F1, every 1.45 us: C1 A1 C2 A2 C4 A4 X B1 D1 B2 D2 B4 D4, then the framing pulse F2 at 20.3 us.
        // The X position carries no information (SPI, the identification, comes 4.35 us after F2).
        public enum Slot { C1, A1, C2, A2, C4, A4, X, B1, D1, B2, D2, B4, D4 }

        /// <summary>Packs the slot bits into 12 bits: A4 A2 A1 B4 B2 B1 C4 C2 C1 D4 D2 D1, i.e. four octal digits A B C D.</summary>
        public static int PackSquawk(bool[] slots)
        {
            int Digit(Slot b4, Slot b2, Slot b1) => (slots[(int)b4] ? 4 : 0) | (slots[(int)b2] ? 2 : 0) | (slots[(int)b1] ? 1 : 0);
            var a = Digit(Slot.A4, Slot.A2, Slot.A1); var b = Digit(Slot.B4, Slot.B2, Slot.B1);
            var c = Digit(Slot.C4, Slot.C2, Slot.C1); var d = Digit(Slot.D4, Slot.D2, Slot.D1);
            return a * 1000 + b * 100 + c * 10 + d;     // the digits are octal digits written as a decimal-looking number: 7700 means A=7 B=7 C=0 D=0
        }

        /// <summary>
        /// Altitude of a Mode C reply (Gillham code). D2 D4 A1 A2 A4 B1 B2 B4 (D2 first) are a Gray code of the altitude in steps of 500 ft
        /// above -1000 ft; C1 C2 C4 are a five-state code of the offset (-200..+200 ft) whose direction reverses at every other 500 ft step.
        /// Returns null for patterns that are not an altitude (D1 set, C code 000/101/111).
        /// </summary>
        public static int? GillhamAltitude(bool[] slots)
        {
            if (slots[(int)Slot.D1]) return null;
            var gray = 0;
            foreach (var s in new[] { Slot.D2, Slot.D4, Slot.A1, Slot.A2, Slot.A4, Slot.B1, Slot.B2, Slot.B4 })
                gray = (gray << 1) | (slots[(int)s] ? 1 : 0);
            var n = gray;                                         // Gray -> binary
            for (var shift = 1; shift < 8; shift <<= 1) n ^= n >> shift;
            var c = (slots[(int)Slot.C1] ? 4 : 0) | (slots[(int)Slot.C2] ? 2 : 0) | (slots[(int)Slot.C4] ? 1 : 0);
            int step;
            switch (c)
            {
                case 1: step = 0; break;    // 001
                case 3: step = 1; break;    // 011
                case 2: step = 2; break;    // 010
                case 6: step = 3; break;    // 110
                case 4: step = 4; break;    // 100
                default: return null;
            }
            if ((n & 1) == 1) step = 4 - step;                    // odd 500 ft step: reversed
            return n * 500 - 1000 + (step - 2) * 100;
        }

        /// <summary>Inverse of <see cref="GillhamAltitude"/> (for the tests): the slot pattern of an altitude in 100 ft steps.</summary>
        public static bool[] EncodeGillham(int altitudeFt)
        {
            var n = (altitudeFt + 1000 + 250) / 500;
            if (altitudeFt + 1000 + 250 < 0) n--;
            var offset = (altitudeFt - (n * 500 - 1000)) / 100;                 // -2..+2
            var step = offset + 2;
            if ((n & 1) == 1) step = 4 - step;
            var cCode = new[] { 1, 3, 2, 6, 4 }[step];
            var gray = n ^ (n >> 1);
            var slots = new bool[13];
            var order = new[] { Slot.D2, Slot.D4, Slot.A1, Slot.A2, Slot.A4, Slot.B1, Slot.B2, Slot.B4 };
            for (var i = 0; i < 8; i++) slots[(int)order[i]] = ((gray >> (7 - i)) & 1) != 0;
            slots[(int)Slot.C1] = (cCode & 4) != 0; slots[(int)Slot.C2] = (cCode & 2) != 0; slots[(int)Slot.C4] = (cCode & 1) != 0;
            return slots;
        }

        /// <summary>Slots for a squawk written as its four octal digits (e.g. 7700).</summary>
        public static bool[] EncodeSquawk(int squawk)
        {
            var a = squawk / 1000 % 10; var b = squawk / 100 % 10; var c = squawk / 10 % 10; var d = squawk % 10;
            var slots = new bool[13];
            void Set(int digit, Slot b4, Slot b2, Slot b1) { slots[(int)b4] = (digit & 4) != 0; slots[(int)b2] = (digit & 2) != 0; slots[(int)b1] = (digit & 1) != 0; }
            Set(a, Slot.A4, Slot.A2, Slot.A1); Set(b, Slot.B4, Slot.B2, Slot.B1); Set(c, Slot.C4, Slot.C2, Slot.C1); Set(d, Slot.D4, Slot.D2, Slot.D1);
            return slots;
        }

        public static string SquawkMeaning(int squawk) => squawk switch
        {
            7500 => Loc.T("DIROTTAMENTO", "HIJACK"),
            7600 => Loc.T("RADIO GUASTA", "RADIO FAILURE"),
            7700 => Loc.T("EMERGENZA", "EMERGENCY"),
            7000 => Loc.T("VFR (Europa)", "VFR (Europe)"),
            1200 => Loc.T("VFR (USA)", "VFR (USA)"),
            2000 => Loc.T("IFR senza codice assegnato", "IFR, no code assigned"),
            7777 => Loc.T("intercettazione militare", "military intercept"),
            0 => Loc.T("nessun impulso di codice", "no code pulses"),
            _ => "",
        };

        public static bool IsEmergency(int squawk) => squawk is 7500 or 7600 or 7700;
    }

    /// <summary>
    /// Finds secondary-radar replies (Mode A / Mode C) in the 8-bit IQ of a dongle at 2 Msps: two framing pulses 20.3 us apart with up to
    /// twelve code pulses between them on a 1.45 us grid. The pulses are 0.45 us wide, shorter than a sample, so every pulse is measured as the sum of
    /// the two samples it touches. A reply is only reported when the same code is heard twice within a few seconds (a different aircraft's
    /// Mode S burst can never repeat itself that way).
    /// </summary>
    public sealed class ModeAcDetector
    {
        private const double SlotSamples = 2.9;                // 1.45 us at 2 Msps
        private const double F2Samples = 14 * SlotSamples;     // 20.3 us
        private const double SpiSamples = F2Samples + 8.7;     // 4.35 us after F2
        private const int Span = 56;                           // samples looked at ahead of a candidate

        private float[] _mag = new float[1 << 16];
        private int _count;
        private int _pendingI = -1;
        private double _noise = 8;       // mean magnitude of one noise sample
        private struct Pend { public DateTime First, Last; public int Count; }
        private readonly Dictionary<int, Pend> _pending = new();
        private readonly Dictionary<int, DateTime> _lastReport = new();

        public event Action<ModeAcReply>? Reply;
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
        public long Candidates { get; private set; }

        public void Process(byte[] iq, int length)
        {
            if (_mag.Length < _count + length / 2 + 2) Array.Resize(ref _mag, Math.Max(_count + length / 2 + 2, _mag.Length * 2));
            var i = 0;
            if (_pendingI >= 0 && length > 0)
            {
                _mag[_count++] = Magnitude(_pendingI, iq[0]);
                _pendingI = -1; i = 1;
            }
            for (; i + 1 < length; i += 2) _mag[_count++] = Magnitude(iq[i], iq[i + 1]);
            if (i < length) _pendingI = iq[i];

            var m = _mag;
            var last = _count - Span - 2;
            var j = 1;
            for (; j < last; j++)
            {
                // the noise level: slow average of the magnitude, kept low by clipping the strong samples
                _noise += (Math.Min(m[j], _noise * 2) - _noise) * 0.0005;
                var thr = Math.Max(_noise * 6.5, 20);     // a pulse is the sum of two samples: about 2x the noise mean for noise alone
                // rising edge of a framing pulse
                if (m[j] + m[j + 1] < thr || m[j - 1] > 0.45f * (m[j] + m[j + 1])) continue;
                Decode(m, j, thr);
            }
            var keep = _count - j;
            if (keep > 0 && j > 0) Array.Copy(_mag, j, _mag, 0, keep);
            _count = Math.Max(0, keep);
        }

        private static float Magnitude(int i, int q)
        {
            var dx = i - 127.5; var dy = q - 127.5;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        // sum of the two samples that a pulse starting at position t touches
        private static float Pulse(float[] m, double t)
        {
            var k = (int)Math.Floor(t);
            return m[k] + m[k + 1];
        }

        private void Decode(float[] m, int i, double thr)
        {
            var f1 = m[i] + m[i + 1];
            // fractional start of F1 inside sample i: the pulse (0.9 sample long) leaks into i + 1 by phi - 0.1
            var r = m[i + 1] / Math.Max(f1, 1e-6);
            var phi = Math.Clamp(0.1 + 0.9 * r, 0, 0.999);
            var origin = i + phi;
            var f2 = Pulse(m, origin + F2Samples);
            if (f2 < thr * 0.8) return;
            var level = Math.Min(f1, f2);
            if (Math.Max(f1, f2) > level * 3) return;                          // two framing pulses of a reply are of about the same strength
            var slots = new bool[13];
            var ones = 0;
            // a pulse is at least half the framing pulses and well above the noise; an empty slot is clearly below that
            var lo = Math.Max(0.32 * level, 3.0 * _noise);
            var hi = Math.Max(Math.Max(0.5 * level, 3.4 * _noise), lo * 1.1);
            for (var s = 0; s < 13; s++)
            {
                var v = Pulse(m, origin + (s + 1) * SlotSamples);
                if (v >= hi) { if (v > 2.2 * Math.Max(f1, f2)) return; slots[s] = true; ones++; }
                else if (v > lo) return;                                         // neither a pulse nor empty
            }
            if (slots[(int)ModeAcCodes.Slot.X]) return;                          // the X position is never used: a pulse there means this is something else
            // between two pulses of the grid there is a gap of about 1 us: it must be empty (the pulses of a Mode S message are everywhere)
            var gapLimit = Math.Max(0.3 * level, 2.3 * _noise);
            for (var s = 0; s <= 13; s++)
            {
                var k = (int)Math.Ceiling(origin + s * SlotSamples + 0.92);
                if (m[k] > gapLimit) return;
            }
            Candidates++;
            var spi = Pulse(m, origin + SpiSamples) > 0.5 * level;
            var squawk = ModeAcCodes.PackSquawk(slots);
            // a code that is heard twice (a code with one pulse or none: three times) in a few seconds is a reply; once only could be anything
            var now = Clock();
            var reply = new ModeAcReply { Squawk = squawk, AltitudeFt = ModeAcCodes.GillhamAltitude(slots), Level = level, Spi = spi, TimeUtc = now };
            if (_lastReport.TryGetValue(squawk, out var lr) && (now - lr).TotalSeconds < 6)
            {
                _lastReport[squawk] = now;
                Reply?.Invoke(reply);                                            // already confirmed: every further reply counts
            }
            else
            {
                var need = ones <= 1 ? 3 : 2;
                if (_pending.TryGetValue(squawk, out var p) && (now - p.First).TotalSeconds < 6)
                {
                    if ((now - p.Last).TotalMilliseconds > 2) p.Count++;
                    p.Last = now;
                    if (p.Count >= need) { _pending.Remove(squawk); _lastReport[squawk] = now; Reply?.Invoke(reply); }
                    else _pending[squawk] = p;
                }
                else
                {
                    _pending[squawk] = new Pend { First = now, Last = now, Count = 1 };
                    if (_pending.Count > 400) _pending.Clear();
                }
            }
            if (_lastReport.Count > 400) _lastReport.Clear();
        }
    }
}
