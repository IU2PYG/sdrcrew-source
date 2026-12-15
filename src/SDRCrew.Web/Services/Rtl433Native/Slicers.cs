using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Rtl433Native
{
    public enum Modulation { OokPwm, OokPpm, OokPcm, OokManchesterZeroBit, OokDmc, OokPiwmRaw, OokPiwmDc, OokNrzs, OokOsv1, OokRzi, FskPcm, FskPwm, FskManchesterZeroBit, Lora }

    /// <summary>One decoded message: an ordered list of key/value pairs, like the JSON line of rtl_433.</summary>
    public sealed class Rtl433Message : List<KeyValuePair<string, object>>
    {
        /// <summary>The package of pulses this message was read from (for the signal level); null for LoRa and for messages made by hand.</summary>
        public PulseData? Source { get; set; }
        public string Model { get { foreach (var kv in this) if (kv.Key == "model") return Convert.ToString(kv.Value) ?? ""; return this.Count > 0 ? Convert.ToString(this[0].Value) ?? "" : ""; } }
        public Rtl433Message Add(string key, object value) { base.Add(new(key, value)); return this; }
        /// <summary>For the translated decoders: add a field (floats are stored as doubles).</summary>
        public Rtl433Message A(string key, object value) { base.Add(new(key, value is float f ? (double)f : value is sbyte or byte or short or ushort ? Convert.ToInt32(value) : value)); return this; }
        public Rtl433Message AC(bool cond, string key, object value) => cond ? A(key, value) : this;
        public object? Get(string key) { foreach (var kv in this) if (kv.Key == key) return kv.Value; return null; }
    }

    /// <summary>Description of a device decoder: how to slice the pulses into bits (timings in microseconds, as in rtl_433) and the function that reads the bit rows.</summary>
    public sealed class DeviceDef
    {
        public string Name = ""; public Modulation Modulation;
        public float Short, Long, Reset, Gap, Sync, Tolerance;
        public Func<BitBuffer, List<Rtl433Message>> Decode = _ => new();
        public bool Disabled;
        public DeviceDef Clone() => (DeviceDef)MemberwiseClone();
    }

    // Port of the pulse slicers of rtl_433 (Tommy Vestermark, GPL-2.0-or-later).
    public static class Slicers
    {
        private sealed class Samples
        {
            public int Short, Long, Reset, Gap, Sync, Tol; public bool Ok;
            public Samples(DeviceDef d, int rate)
            {
                var spu = rate / 1.0e6f;
                Short = (int)(d.Short * spu); Long = (int)(d.Long * spu); Reset = (int)(d.Reset * spu); Gap = (int)(d.Gap * spu); Sync = (int)(d.Sync * spu); Tol = (int)(d.Tolerance * spu);
                Ok = !((d.Short > 0 && Short <= 0) || (d.Long > 0 && Long <= 0) || (d.Reset > 0 && Reset <= 0) || (d.Gap > 0 && Gap <= 0) || (d.Sync > 0 && Sync <= 0) || (d.Tolerance > 0 && Tol <= 0));
            }
        }

        public static List<Rtl433Message> Run(DeviceDef d, PulseData p)
        {
            var o = new List<Rtl433Message>();
            switch (d.Modulation)
            {
                case Modulation.OokPwm: case Modulation.FskPwm: Pwm(d, p, o); break;
                case Modulation.OokPpm: Ppm(d, p, o); break;
                case Modulation.OokPcm: case Modulation.FskPcm: Pcm(d, p, o); break;
                case Modulation.OokManchesterZeroBit: case Modulation.FskManchesterZeroBit: ManchesterZeroBit(d, p, o); break;
                case Modulation.OokDmc: Dmc(d, p, o); break;
                case Modulation.OokPiwmRaw: PiwmRaw(d, p, o); break;
                case Modulation.OokPiwmDc: PiwmDc(d, p, o); break;
                case Modulation.OokNrzs: Nrzs(d, p, o); break;
                case Modulation.OokOsv1: Osv1(d, p, o); break;
                case Modulation.OokRzi: Rzi(d, p, o); break;
            }
            return o;
        }

        /// <summary>Debug hook: called with every bit buffer before it goes to a decoder.</summary>
        public static Action<DeviceDef, BitBuffer>? Trace;
        private static void Account(DeviceDef d, BitBuffer bits, List<Rtl433Message> o)
        {
            Trace?.Invoke(d, bits);
            List<Rtl433Message> r; try { r = d.Decode(bits); } catch { r = new(); }
            if (r != null) o.AddRange(r);
            bits.Clear();
        }

        private static void Pwm(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return;
            var bits = new BitBuffer();
            int oneL, oneU, zeroL, zeroU, syncL = 0, syncU = 0;
            if (s.Tol > 0)
            {
                oneL = s.Short - s.Tol; oneU = s.Short + s.Tol; zeroL = s.Long - s.Tol; zeroU = s.Long + s.Tol;
                if (s.Sync > 0) { syncL = s.Sync - s.Tol; syncU = s.Sync + s.Tol; }
            }
            else if (s.Sync <= 0) { oneL = 0; oneU = (s.Short + s.Long) / 2 + 1; zeroL = oneU - 1; zeroU = int.MaxValue; }
            else if (s.Sync < s.Short) { syncL = 0; syncU = (s.Sync + s.Short) / 2 + 1; oneL = syncU - 1; oneU = (s.Short + s.Long) / 2 + 1; zeroL = oneU - 1; zeroU = int.MaxValue; }
            else if (s.Sync < s.Long) { oneL = 0; oneU = (s.Short + s.Sync) / 2 + 1; syncL = oneU - 1; syncU = (s.Sync + s.Long) / 2 + 1; zeroL = syncU - 1; zeroU = int.MaxValue; }
            else { oneL = 0; oneU = (s.Short + s.Long) / 2 + 1; zeroL = oneU - 1; zeroU = (s.Long + s.Sync) / 2 + 1; syncL = zeroU - 1; syncU = int.MaxValue; }
            for (var n = 0; n < p.Num; n++)
            {
                var pu = p.Pulse[n];
                if (pu > oneL && pu < oneU) bits.AddBit(1);
                else if (pu > zeroL && pu < zeroU) bits.AddBit(0);
                else if (pu > syncL && pu < syncU) bits.AddSync();
                else if (pu <= oneL) { }
                else bits.AddRow();
                if ((n == p.Num - 1 || p.Gap[n] > s.Reset) && bits.NumRows > 0) Account(d, bits, o);
                else if (s.Gap > 0 && p.Gap[n] > s.Gap && bits.NumRows > 0 && bits.BitsPerRow[bits.NumRows - 1] > 0) bits.AddRow();
            }
        }

        private static void Ppm(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return;
            var bits = new BitBuffer();
            int zeroL, zeroU, oneL, oneU, syncL = 0, syncU = 0;
            if (s.Tol > 0)
            {
                zeroL = s.Short - s.Tol; zeroU = s.Short + s.Tol; oneL = s.Long - s.Tol; oneU = s.Long + s.Tol;
                if (s.Sync > 0) { syncL = s.Sync - s.Tol; syncU = s.Sync + s.Tol; }
            }
            else { zeroL = 0; zeroU = (s.Short + s.Long) / 2 + 1; oneL = zeroU - 1; oneU = s.Gap != 0 ? s.Gap : s.Reset; }
            for (var n = 0; n < p.Num; n++)
            {
                var g = p.Gap[n];
                if (g > zeroL && g < zeroU) bits.AddBit(0);
                else if (g > oneL && g < oneU) bits.AddBit(1);
                else if (g > syncL && g < syncU) bits.AddSync();
                else if (g < s.Reset) bits.AddRow();
                if ((n == p.Num - 1 || g >= s.Reset) && (bits.BitsPerRow[0] > 0 || bits.NumRows > 1)) Account(d, bits, o);
            }
        }


        private static void PiwmRaw(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return;
            var spu = p.SampleRate / 1.0e6f; var fShort = d.Short > 0 ? 1.0f / (d.Short * spu) : 0; var bits = new BitBuffer();
            for (var n = 0; n < p.Num * 2; n++)
            {
                var symbol = Symbol(p, n); var w = (int)(symbol * fShort + 0.5);
                if (symbol > s.Long) bits.AddRow();
                else if (Math.Abs(symbol - w * s.Short) < s.Tol) { for (; w > 0; w--) bits.AddBit(1 - n % 2); }
                else if (symbol < s.Reset && bits.NumRows > 0 && bits.BitsPerRow[bits.NumRows - 1] > 0) bits.AddRow();
                if ((n == p.Num * 2 - 1 || symbol > s.Reset) && bits.NumRows > 0) Account(d, bits, o);
            }
        }

        private static void PiwmDc(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return; var bits = new BitBuffer();
            for (var n = 0; n < p.Num * 2; n++)
            {
                var symbol = Symbol(p, n);
                if (Math.Abs(symbol - s.Short) < s.Tol) bits.AddBit(1);
                else if (Math.Abs(symbol - s.Long) < s.Tol) bits.AddBit(0);
                else if (symbol < s.Reset && bits.NumRows > 0 && bits.BitsPerRow[bits.NumRows - 1] > 0) bits.AddRow();
                if ((n == p.Num * 2 - 1 || symbol > s.Reset) && bits.NumRows > 0) Account(d, bits, o);
            }
        }

        private static void Nrzs(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return; var bits = new BitBuffer(); var limit = s.Short;
            for (var n = 0; n < p.Num; n++)
            {
                if (p.Pulse[n] > limit) { for (var i = 0; i < p.Pulse[n] / limit; i++) bits.AddBit(1); bits.AddBit(0); }
                else if (p.Pulse[n] < limit) bits.AddBit(0);
                if (n == p.Num - 1 || p.Gap[n] >= s.Reset) Account(d, bits, o);
            }
        }

        private static void Osv1(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return; var bits = new BitBuffer();
            var preamble = 0; var manbit = 0; var halfMin = s.Short / 2; var halfMax = s.Short * 3 / 2; var syncMin = 2 * halfMax; int n;
            for (n = 0; n < p.Num; n++)
            {
                if (p.Pulse[n] > halfMin && p.Gap[n] > halfMin) { preamble++; if (p.Gap[n] > halfMax) break; }
                else return;
            }
            if (preamble != 12) return;
            n++; if (n >= p.Num) return;
            if (p.Pulse[n] < syncMin || p.Gap[n] < syncMin) return;
            if (p.Gap[n] > p.Pulse[n]) { manbit ^= 1; if (manbit != 0) bits.AddBit(0); }
            for (n++; n < p.Num; n++)
            {
                manbit ^= 1; if (manbit != 0) bits.AddBit(1);
                if (p.Pulse[n] > halfMax) { manbit ^= 1; if (manbit != 0) bits.AddBit(1); }
                if ((n == p.Num - 1 || p.Gap[n] > s.Reset) && bits.NumRows > 0) { Account(d, bits, o); return; }
                manbit ^= 1; if (manbit != 0) bits.AddBit(0);
                if (p.Gap[n] > halfMax) { manbit ^= 1; if (manbit != 0) bits.AddBit(0); }
            }
        }

        private static void Rzi(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return; var bits = new BitBuffer(); var sBase = s.Long - s.Short; var atStart = true;
            for (var n = 0; n < p.Num; n++)
            {
                var high = p.Pulse[n]; var ones = atStart ? (high + s.Long / 2) / s.Long : (high - sBase + s.Long / 2) / s.Long; atStart = false;
                if (ones < 0) ones = 0;
                for (var k = 0; k < ones; k++) bits.AddBit(1);
                if (p.Gap[n] > s.Reset || n == p.Num - 1)
                {
                    if (bits.BitsPerRow[0] > 0) Account(d, bits, o);
                    bits.Clear(); atStart = true; continue;
                }
                bits.AddBit(0);
            }
        }

        private static int Symbol(PulseData p, int n) => n % 2 == 0 ? p.Pulse[n / 2] : p.Gap[n / 2];

        private static void Dmc(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return;
            var bits = new BitBuffer();
            for (var n = 0; n < p.Num * 2; n++)
            {
                var symbol = Symbol(p, n);
                if (Math.Abs(symbol - s.Short) < s.Tol)
                {
                    bits.AddBit(1);
                    symbol = n + 1 < p.Num * 2 ? Symbol(p, ++n) : 0;
                    if (Math.Abs(symbol - s.Short) > s.Tol)
                    {
                        if (symbol >= s.Reset - s.Tol) n--;
                        else if (bits.NumRows > 0 && bits.BitsPerRow[bits.NumRows - 1] > 0) bits.AddRow();
                    }
                }
                else if (Math.Abs(symbol - s.Long) < s.Tol) bits.AddBit(0);
                else if (symbol >= s.Reset - s.Tol && bits.NumRows > 0) Account(d, bits, o);
            }
        }

        private static void ManchesterZeroBit(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return;
            var bits = new BitBuffer(); var timeSinceLast = 0;
            bits.AddBit(0);
            for (var n = 0; n < p.Num; n++)
            {
                var pu = p.Pulse[n]; var g = p.Gap[n];
                if (s.Tol > 0 && (pu < s.Short - s.Tol || pu > s.Short * 2 + s.Tol || g < s.Short - s.Tol || g > s.Short * 2 + s.Tol))
                {
                    if (pu > s.Short * 1.5 && pu <= s.Short * 2 + s.Tol) bits.AddBit(1);
                    bits.AddRow(); bits.AddBit(0); timeSinceLast = 0;
                }
                else if (pu + timeSinceLast > s.Short * 1.5) { bits.AddBit(1); timeSinceLast = 0; }
                else timeSinceLast += pu;

                if ((n == p.Num - 1 || g > s.Reset) && bits.NumRows > 0)
                {
                    // account_event clears the buffer; the next message starts again with the hardcoded zero
                    Account(d, bits, o); bits.AddBit(0); timeSinceLast = 0;
                }
                else if (g + timeSinceLast > s.Short * 1.5) { bits.AddBit(0); timeSinceLast = 0; }
                else timeSinceLast += g;
            }
        }

        private static void Pcm(DeviceDef d, PulseData p, List<Rtl433Message> o)
        {
            var s = new Samples(d, p.SampleRate); if (!s.Ok) return;
            var fShort = d.Short > 0 ? 1.0f / (d.Short * (p.SampleRate / 1.0e6f)) : 0f; var fLong = d.Long > 0 ? 1.0f / (d.Long * (p.SampleRate / 1.0e6f)) : 0f;
            var bits = new BitBuffer();
            var gapLimit = s.Gap != 0 ? s.Gap : s.Reset; var maxZeros = gapLimit / s.Long; var tol = s.Tol;
            if (tol <= 0) tol = s.Long / 4;
            var minCount = s.Short == s.Long ? 12 : 4; var preambleLen = 0;
            for (var n = 0; s.Short != s.Long && n < p.Num; n++)
            {
                int swidth = 0, lwidth = 0, count = 0;
                while (n < p.Num && p.Pulse[n] >= s.Short - tol && p.Pulse[n] <= s.Short + tol && p.Pulse[n] + p.Gap[n] >= s.Long - tol && p.Pulse[n] + p.Gap[n] <= s.Long + tol)
                { swidth += p.Pulse[n]; lwidth += p.Pulse[n] + p.Gap[n]; count++; n++; }
                if (count >= minCount) { fLong = (float)count / lwidth; fShort = (float)count / swidth; minCount = count; preambleLen = count; }
            }
            int rzs = 0, rzl = 0, rzc = 0;
            for (var n = 0; preambleLen == 0 && s.Short != s.Long && n < p.Num; n++)
                if (p.Pulse[n] >= s.Short - tol && p.Pulse[n] <= s.Short + tol && p.Pulse[n] + p.Gap[n] >= s.Long - tol && p.Pulse[n] + p.Gap[n] <= s.Long + tol) { rzs += p.Pulse[n]; rzl += p.Pulse[n] + p.Gap[n]; rzc++; }
            if (rzc > 8) { fLong = (float)rzc / rzl; fShort = (float)rzc / rzs; }
            for (var n = 0; s.Short == s.Long && n < p.Num; n++)
            {
                var width = 0; var count = 0;
                while (n < p.Num && (int)(p.Pulse[n] * fShort + 0.5) == 1 && (int)(p.Gap[n] * fLong + 0.5) == 1) { width += p.Pulse[n] + p.Gap[n]; count += 2; n++; }
                if (count >= minCount) { fShort = fLong = (float)count / width; minCount = count; preambleLen = count; }
            }
            int nrzw = 0, nrzc = 0;
            for (var n = 0; preambleLen == 0 && s.Short == s.Long && n < p.Num; n++)
            {
                if (p.Pulse[n] >= s.Short - tol && p.Pulse[n] <= s.Short + tol) { nrzw += p.Pulse[n]; nrzc++; }
                if (p.Pulse[n] >= 2 * s.Short - tol && p.Pulse[n] <= 2 * s.Short + tol) { nrzw += p.Pulse[n]; nrzc += 2; }
                if (p.Gap[n] >= s.Long - tol && p.Gap[n] <= s.Long + tol) { nrzw += p.Gap[n]; nrzc++; }
                if (p.Gap[n] >= 2 * s.Long - tol && p.Gap[n] <= 2 * s.Long + tol) { nrzw += p.Gap[n]; nrzc += 2; }
            }
            if (nrzc > 20) fShort = fLong = (float)nrzc / nrzw;
            for (var n = 0; n < p.Num; n++)
            {
                var highs = (int)(p.Pulse[n] * fShort + 0.5f);
                var lows = (int)((p.Gap[n] + s.Short - s.Long) * fLong + 0.5f);
                for (var i = 0; i < highs; i++) bits.AddBit(1);
                lows = Math.Min(lows, maxZeros);
                for (var i = 0; i < lows; i++) bits.AddBit(0);
                if (s.Short != s.Long && Math.Abs(p.Pulse[n] - s.Short) > tol) bits.Clear();
                else if (p.Gap[n] > gapLimit && p.Gap[n] <= s.Reset) bits.AddRow();
                if ((n == p.Num - 1 || p.Gap[n] > s.Reset) && (bits.BitsPerRow[0] > 0 || bits.NumRows > 1)) Account(d, bits, o);
            }
        }
    }
}
