using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Rtl433Native
{
    /// <summary>
    /// The pulse analyzer of rtl_433 ("-A", pulse_analyzer.c, Tommy Vestermark, GPL-2.0-or-later): histograms of the pulse and gap widths, a guess of the modulation and the
    /// "flex decoder" line that would read it. It returns the text rtl_433 prints, one line per entry.
    /// </summary>
    public static class PulseAnalyzer
    {
        private const int MaxHistBins = 16; private const float Tolerance = 0.2f;

        private struct Bin { public uint Count; public int Sum, Mean, Min, Max; }
        private sealed class Hist { public int Count; public readonly Bin[] Bins = new Bin[MaxHistBins]; }

        private static void Sum(Hist h, IList<int> data, int len, float tolerance)
        {
            for (var n = 0; n < len; n++)
            {
                int bin;
                for (bin = 0; bin < h.Count; bin++)
                {
                    int bn = data[n], bm = h.Bins[bin].Mean;
                    if (Math.Abs(bn - bm) < tolerance * Math.Max(bn, bm))
                    {
                        h.Bins[bin].Count++; h.Bins[bin].Sum += data[n]; h.Bins[bin].Mean = h.Bins[bin].Sum / (int)h.Bins[bin].Count;
                        h.Bins[bin].Min = Math.Min(data[n], h.Bins[bin].Min); h.Bins[bin].Max = Math.Max(data[n], h.Bins[bin].Max);
                        break;
                    }
                }
                if (bin == h.Count && bin < MaxHistBins) { h.Bins[bin] = new Bin { Count = 1, Sum = data[n], Mean = data[n], Min = data[n], Max = data[n] }; h.Count++; }
            }
        }

        private static void DeleteBin(Hist h, int index)
        {
            if (h.Count < 1) return;
            for (var n = index; n < h.Count - 1; n++) h.Bins[n] = h.Bins[n + 1];
            h.Count--; h.Bins[h.Count] = default;
        }

        private static void SortMean(Hist h) { for (var n = 0; n < h.Count - 1; n++) for (var m = n + 1; m < h.Count; m++) if (h.Bins[m].Mean < h.Bins[n].Mean) (h.Bins[m], h.Bins[n]) = (h.Bins[n], h.Bins[m]); }
        private static void SortCount(Hist h) { for (var n = 0; n < h.Count - 1; n++) for (var m = n + 1; m < h.Count; m++) if (h.Bins[m].Count < h.Bins[n].Count) (h.Bins[m], h.Bins[n]) = (h.Bins[n], h.Bins[m]); }

        private static void Fuse(Hist h, float tolerance)
        {
            for (var n = 0; n < h.Count - 1; n++)
                for (var m = n + 1; m < h.Count; m++)
                {
                    int bn = h.Bins[n].Mean, bm = h.Bins[m].Mean;
                    if (Math.Abs(bn - bm) < tolerance * Math.Max(bn, bm))
                    {
                        h.Bins[n].Count += h.Bins[m].Count; h.Bins[n].Sum += h.Bins[m].Sum; h.Bins[n].Mean = h.Bins[n].Sum / (int)h.Bins[n].Count;
                        h.Bins[n].Min = Math.Min(h.Bins[n].Min, h.Bins[m].Min); h.Bins[n].Max = Math.Max(h.Bins[n].Max, h.Bins[m].Max);
                        DeleteBin(h, m); m--;
                    }
                }
        }

        private static int FindBin(Hist h, int width) { for (var n = 0; n < h.Count; n++) if (h.Bins[n].Min <= width && width <= h.Bins[n].Max) return n; return -1; }

        private static string F(string fmt, params object[] a) => string.Format(CultureInfo.InvariantCulture, fmt, a);

        private static void Print(Hist h, int rate, List<string> o)
        {
            for (var n = 0; n < h.Count; n++)
                o.Add(F(" [{0,2}] count: {1,4},  width: {2,4:0} us [{3:0};{4:0}]\t({5,4} S)", n, h.Bins[n].Count, h.Bins[n].Mean * 1e6 / rate, h.Bins[n].Min * 1e6 / rate, h.Bins[n].Max * 1e6 / rate, h.Bins[n].Mean));
        }

        /// <summary>What "rtl_433 -A" prints for one package of pulses. <paramref name="guess"/> is the modulation it names (or the "no clue" texts), for the "unknown signal" list.</summary>
        public static List<string> Analyze(PulseData data, out string guess)
        {
            var o = new List<string>(); guess = "";
            if (data.Num == 0) { o.Add("No pulses detected."); return o; }
            var rate = data.SampleRate; double toMs = 1e3 / rate, toUs = 1e6 / rate; var num = data.Num;
            var periodsPg = new int[num]; var periodsGp = new int[num]; var total = 0;
            for (var n = 0; n < num; n++) { periodsPg[n] = data.Pulse[n] + data.Gap[n]; total += periodsPg[n]; }
            total -= data.Gap[num - 1];
            periodsGp[0] = data.Pulse[0]; for (var n = 1; n < num; n++) periodsGp[n] = data.Pulse[n] + data.Gap[n - 1];

            Hist hp = new(), hg = new(), hpg = new(), hgp = new(), ht = new();
            Sum(hp, data.Pulse, num, Tolerance); Sum(hg, data.Gap, num - 1, Tolerance); Sum(hpg, periodsPg, num - 1, Tolerance); Sum(hgp, periodsGp, num, Tolerance);
            Sum(ht, data.Pulse, num, Tolerance); Sum(ht, data.Gap, num, Tolerance);
            Fuse(hp, Tolerance); Fuse(hg, Tolerance); Fuse(hpg, Tolerance); Fuse(ht, Tolerance);

            o.Add("Analyzing pulses...");
            o.Add(F("Total count: {0,4},  width: {1:0.00} ms\t\t({2,5} S)", num, total * toMs, total));
            o.Add("Pulse width distribution:"); Print(hp, rate, o);
            o.Add("Gap width distribution:"); Print(hg, rate, o);
            o.Add("Pulse+gap period distribution:"); Print(hpg, rate, o);
            o.Add("Gap+pulse period distribution:"); Print(hgp, rate, o);
            o.Add("Timing distribution:"); Print(ht, rate, o);
            var high = Math.Max(1, data.HighEstimate); var low = Math.Max(1, data.LowEstimate);
            var cap = Math.Min(high, 16384);
            double rssi = 10 * Math.Log10(cap) - 42.1442, noise = 10 * Math.Log10(low) - 42.1442, snr = 10 * Math.Log10((double)cap / low);
            o.Add(F("Level estimates [high, low]: {0,6}, {1,6}", data.HighEstimate, data.LowEstimate));
            o.Add(F("RSSI: {0:0.0} dB SNR: {1:0.0} dB Noise: {2:0.0} dB", rssi, snr, noise));
            o.Add(F("Frequency offsets [F1, F2]:  {0,6}, {1,6}\t({2:+0.0;-0.0} kHz, {3:+0.0;-0.0} kHz)", data.FskF1, data.FskF2, (float)data.FskF1 / short.MaxValue * (rate / 2.0 / 1000.0), (float)data.FskF2 / short.MaxValue * (rate / 2.0 / 1000.0)));

            SortMean(hp); SortMean(hg);
            if (hp.Count > 0 && hp.Bins[0].Mean == 0) DeleteBin(hp, 0);      // the FSK initial zero bin
            Modulation? mod = null; double shortW = 0, longW = 0, reset = 0, sync = 0, gapLimit = 0, tol = 0; var fsk = data.Fsk;
            string text;
            if (num == 1) text = "Single pulse detected. Probably Frequency Shift Keying or just noise...";
            else if (hp.Count == 1 && hg.Count == 1) text = "Un-modulated signal. Maybe a preamble...";
            else if (hp.Count == 1 && hg.Count > 1)
            {
                text = "Pulse Position Modulation with fixed pulse width"; mod = Modulation.OokPpm;
                shortW = toUs * hg.Bins[0].Mean; longW = toUs * hg.Bins[1].Mean; gapLimit = toUs * (hg.Bins[1].Max + 1); reset = toUs * (hg.Bins[hg.Count - 1].Max + 1);
            }
            else if (hp.Count == 2 && hg.Count == 1)
            {
                text = "Pulse Width Modulation with fixed gap"; mod = fsk ? Modulation.FskPwm : Modulation.OokPwm;
                shortW = toUs * hp.Bins[0].Mean; longW = toUs * hp.Bins[1].Mean; tol = (longW - shortW) * 0.4; reset = toUs * (hg.Bins[hg.Count - 1].Max + 1);
            }
            else if (hp.Count == 2 && hg.Count == 2 && hpg.Count == 1)
            {
                text = "Pulse Width Modulation with fixed period"; mod = fsk ? Modulation.FskPwm : Modulation.OokPwm;
                shortW = toUs * hp.Bins[0].Mean; longW = toUs * hp.Bins[1].Mean; tol = (longW - shortW) * 0.4; reset = toUs * (hg.Bins[hg.Count - 1].Max + 1);
            }
            else if (hp.Count == 2 && hg.Count == 2 && hpg.Count == 3)
            {
                text = "Manchester coding"; mod = fsk ? Modulation.FskManchesterZeroBit : Modulation.OokManchesterZeroBit;
                shortW = toUs * Math.Min(hp.Bins[0].Mean, hp.Bins[1].Mean); longW = 0; reset = toUs * (hg.Bins[hg.Count - 1].Max + 1);
            }
            else if (hp.Count == 2 && hg.Count >= 3)
            {
                text = "Pulse Width Modulation with multiple packets"; mod = fsk ? Modulation.FskPwm : Modulation.OokPwm;
                shortW = toUs * hp.Bins[0].Mean; longW = toUs * hp.Bins[1].Mean; gapLimit = toUs * (hg.Bins[1].Max + 1); tol = (longW - shortW) * 0.4; reset = toUs * (hg.Bins[hg.Count - 1].Max + 1);
            }
            else if (hp.Count >= 3 && hg.Count >= 3
                && Math.Abs(hp.Bins[1].Mean - 2 * hp.Bins[0].Mean) <= hp.Bins[0].Mean / 8 && Math.Abs(hp.Bins[2].Mean - 3 * hp.Bins[0].Mean) <= hp.Bins[0].Mean / 8
                && Math.Abs(hg.Bins[0].Mean - hp.Bins[0].Mean) <= hp.Bins[0].Mean / 8 && Math.Abs(hg.Bins[1].Mean - 2 * hp.Bins[0].Mean) <= hp.Bins[0].Mean / 8 && Math.Abs(hg.Bins[2].Mean - 3 * hp.Bins[0].Mean) <= hp.Bins[0].Mean / 8)
            {
                text = "Non Return to Zero coding (Pulse Code)"; mod = fsk ? Modulation.FskPcm : Modulation.OokPcm;
                shortW = toUs * hp.Bins[0].Mean; longW = shortW; reset = toUs * hp.Bins[0].Mean * 1024;
            }
            else if (hp.Count == 3)
            {
                text = "Pulse Width Modulation with sync/delimiter"; SortCount(hp);
                int p1 = hp.Bins[1].Mean, p2 = hp.Bins[2].Mean; mod = fsk ? Modulation.FskPwm : Modulation.OokPwm;
                shortW = toUs * Math.Min(p1, p2); longW = toUs * Math.Max(p1, p2); sync = toUs * hp.Bins[0].Mean; reset = toUs * (hg.Bins[hg.Count - 1].Max + 1);
            }
            else text = "No clue...";
            o.Add("Guessing modulation: " + text); guess = text;

            // the RfRaw line, to look at the signal at triq.org
            if (ht.Count <= 8 && ht.Count > 0)
            {
                if (hg.Count <= 2)
                {
                    // no third gap length: one long B1 code
                    var hex = new List<byte> { 0xaa, 0xb1, (byte)ht.Count };
                    for (var b = 0; b < ht.Count; b++) { var w = Math.Max(0, ht.Bins[b].Mean * toUs); var v = (int)(w < ushort.MaxValue ? w : ushort.MaxValue); hex.Add((byte)(v >> 8)); hex.Add((byte)(v & 0xff)); }
                    var ok = true;
                    for (var i = 0; i < num && ok; i++) { var p = FindBin(ht, data.Pulse[i]); var g = FindBin(ht, data.Gap[i]); if (p < 0 || g < 0) { ok = false; break; } hex.Add((byte)(0x80 | (p << 4) | g)); }
                    hex.Add(0x55); if (ok) o.Add("view at https://triq.org/pdv/#" + Convert.ToHexString(hex.ToArray()));
                }
                else
                {
                    // otherwise group as B0 codes: a new group after a gap of the 4th kind (or the last) and longer
                    var limitBin = Math.Min(3, hg.Count - 1); var limit = hg.Bins[limitBin].Min;
                    var groups = new List<List<byte>>(); var i = 0; var ok = true;
                    while (i < num && groups.Count < 32 && ok)
                    {
                        var h = new List<byte> { 0xaa, 0xb0, 0, (byte)ht.Count, 1 };
                        for (var b = 0; b < ht.Count; b++) { var w = Math.Max(0, ht.Bins[b].Mean * toUs); var v = (int)(w < ushort.MaxValue ? w : ushort.MaxValue); h.Add((byte)(v >> 8)); h.Add((byte)(v & 0xff)); }
                        for (; i < num; i++)
                        {
                            var p = FindBin(ht, data.Pulse[i]); var g = FindBin(ht, data.Gap[i]);
                            if (p < 0 || g < 0) { ok = false; break; }
                            h.Add((byte)(0x80 | (p << 4) | g));
                            if (data.Gap[i] >= limit) { i++; break; }
                        }
                        h.Add(0x55); h[2] = (byte)(h.Count - 4 <= 255 ? h.Count - 4 : 0);
                        if (groups.Count > 0 && groups[^1].Count == h.Count && groups[^1].Skip(5).SequenceEqual(h.Skip(5))) groups[^1][4]++;     // the same group again: a repeat
                        else groups.Add(h);
                    }
                    if (ok) { o.Add("view at https://triq.org/pdv/#" + string.Join("+", groups.Select(g => Convert.ToHexString(g.ToArray())))); if (groups.Count >= 32) o.Add(F("Too many pulse groups ({0} pulses missed in rfraw)", num - i)); }
                }
            }

            if (mod is { } m)
            {
                o.Add(F("Attempting demodulation... short_width: {0:0}, long_width: {1:0}, reset_limit: {2:0}, sync_width: {3:0}", shortW, longW, reset, sync));
                string kind = m switch { Modulation.FskPcm => "FSK_PCM", Modulation.OokPpm => "OOK_PPM", Modulation.OokPwm => "OOK_PWM", Modulation.FskPwm => "FSK_PWM", _ => "OOK_MC_ZEROBIT" };
                o.Add(m is Modulation.OokPwm or Modulation.FskPwm
                    ? F("Use a flex decoder with -X 'n=name,m={0},s={1:0},l={2:0},r={3:0},g={4:0},t={5:0},y={6:0}'", kind, shortW, longW, reset, gapLimit, tol, sync)
                    : m == Modulation.OokPpm ? F("Use a flex decoder with -X 'n=name,m={0},s={1:0},l={2:0},g={3:0},r={4:0}'", kind, shortW, longW, gapLimit, reset)
                    : F("Use a flex decoder with -X 'n=name,m={0},s={1:0},l={2:0},r={3:0}'", kind, shortW, longW, reset));
                // the bit rows the slicer makes with those widths
                var copy = new PulseData { SampleRate = rate, Fsk = data.Fsk }; copy.Pulse.AddRange(data.Pulse); copy.Gap.AddRange(data.Gap);
                if (m != Modulation.FskPcm) copy.Gap[num - 1] = (int)(reset / toUs + 1);
                BitBuffer? rows = null;
                var dev = new DeviceDef { Name = "Analyzer Device", Modulation = m, Short = (float)shortW, Long = (float)longW, Reset = (float)reset, Gap = (float)gapLimit, Sync = (float)sync, Tolerance = (float)tol, Decode = bb => { rows = bb; return new List<Rtl433Message>(); } };
                try { Slicers.Run(dev, copy); } catch { }
                if (rows != null)
                    for (var r = 0; r < rows.NumRows; r++)
                    {
                        var bits = rows.BitsPerRow[r]; var sb = new StringBuilder();
                        for (var i = 0; i < (bits + 7) / 8; i++) sb.Append(' ').Append(rows.Bb[r][i].ToString("x2"));
                        o.Add(F("[{0:00}] {{{1,2}}}{2}", r, bits, sb));
                    }
            }
            o.Add("");
            return o;
        }
    }
}
