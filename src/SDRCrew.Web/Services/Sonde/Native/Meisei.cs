using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>One report of a Meisei radiosonde (iMS-100 or RS-11G).</summary>
    public sealed class MeiseiFrame
    {
        public string Subtype = "IMS100";            // "IMS100" or "RS11G"
        public string Serial = "";                   // empty until the calibration fragment holding the serial number has been heard
        public int Counter;                          // the 0.5 s frame counter of the sonde
        public DateTime TimeUtc;
        public double Latitude, Longitude, AltitudeM;
        public double? SpeedMs, Heading, ClimbMs;
        public double? TemperatureC, HumidityPercent;
        public double? FrequencyMHz;                 // transmit frequency written in the calibration data (iMS-100 only)
        public double CalibrationPercent;
    }

    /// <summary>
    /// Meisei radiosonde receiver (iMS-100, RS-11G): the sonde sends 1200 bit/s biphase-S (2400 symbols/s) as FM. Every half second there is one frame of two 300 bit subframes,
    /// each made of a 24 bit header (0x049DCE, 0xFB6230) and six 46 bit BCH(46,34) blocks (g = x^12+x^10+x^8+x^5+x^4+x^3+1, up to two bit errors corrected), every block
    /// carrying two 16 bit words, each followed by a parity bit. The words hold a counter, one 32 bit calibration value per frame (64 of them), the ADC readings of the temperature and
    /// humidity sensors and, in alternate frames, the GPS data. The layout and the sensor calibration follow the open description by rs1729 (facts) and the MIT-licensed sondedump
    /// by dbdexter-dev (read as a reference, code written here).
    /// </summary>
    public sealed class MeiseiReceiver
    {
        public event Action<MeiseiFrame>? FrameReceived;
        public long Frames { get; private set; }
        /// <summary>Every frame found, after the error correction: the 24 words, which of them are good, and the number of blocks that could not be repaired (diagnostics).</summary>
        public event Action<ushort[], bool[], int>? RawFrame;

        private const ulong SyncSymbols = 0xAAA56A659A99UL;             // the first header, 0x049DCE, as it goes over the air (48 symbols)
        private const int SyncBits = 48, FrameSymbols = 1200;
        private readonly FskFramer _framer;

        // calibration collected from the 64 fragments
        private readonly float[] _cal = new float[64]; private ulong _calMask;
        private bool _isIms; private bool _typeKnown;
        private int _adcRef, _adcRhTemp = -1, _adcTemp = -1, _adcRh = -1;
        private DateTime _date = DateTime.MinValue; private double _todSeconds = -1;                // RS-11G: date and time come in different frames
        private double _prevAlt = double.NaN, _prevAltTime = double.NaN;

        public MeiseiReceiver(double sampleRate)
        {
            _framer = new FskFramer(sampleRate, 2400, SyncSymbols, SyncBits, FrameSymbols - SyncBits, 5, 3600);
            _framer.Frame += OnSymbols;
        }

        public void Process(ReadOnlySpan<float> fm) => _framer.Process(fm);

        // ---------------------------------------------------------------- BCH(46,34)

        private const uint Generator = 0x1539;                          // x^12+x^10+x^8+x^5+x^4+x^3+1
        private static readonly Dictionary<int, (int A, int B)> Fix = BuildFix();

        /// <summary>Remainder of a 46 bit word (first bit received = most significant) divided by the generator: 0 for a codeword.</summary>
        public static int Remainder(ulong w)
        {
            for (var i = 45; i >= 12; i--) if (((w >> i) & 1) != 0) w ^= (ulong)Generator << (i - 12);
            return (int)(w & 0xFFF);
        }

        /// <summary>The 46 bit codeword of 34 message bits.</summary>
        public static ulong Encode(ulong message34) { var w = message34 << 12; return w | (ulong)Remainder(w); }

        private static Dictionary<int, (int, int)> BuildFix()
        {
            var d = new Dictionary<int, (int, int)>();
            for (var a = 0; a < 46; a++) d[Remainder(1UL << a)] = (a, -1);
            for (var a = 0; a < 46; a++) for (var b = a + 1; b < 46; b++) { var s = Remainder((1UL << a) | (1UL << b)); d.TryAdd(s, (a, b)); }
            return d;
        }

        /// <summary>Corrects up to two wrong bits; returns the number corrected or -1 when the block cannot be repaired.</summary>
        public static int Correct(ref ulong w)
        {
            var s = Remainder(w); if (s == 0) return 0;
            if (!Fix.TryGetValue(s, out var e)) return -1;
            w ^= 1UL << e.A; if (e.B >= 0) w ^= 1UL << e.B;
            return e.B >= 0 ? 2 : 1;
        }

        // ---------------------------------------------------------------- frame

        private void OnSymbols(byte[] bits, bool inverted)
        {
            // the 48 symbols of the sync word and the rest: one Manchester pair per bit, then the differential (biphase-S) step
            var sym = new byte[FrameSymbols];
            for (var i = 0; i < SyncBits; i++) sym[i] = (byte)((SyncSymbols >> (SyncBits - 1 - i)) & 1);
            Array.Copy(bits, 0, sym, SyncBits, FrameSymbols - SyncBits);
            var m = new byte[FrameSymbols / 2 + 1]; for (var i = 0; i < FrameSymbols / 2; i++) m[i] = sym[2 * i];
            var d = new byte[FrameSymbols / 2]; for (var i = 0; i < d.Length; i++) d[i] = (byte)(m[i] ^ m[i + 1]);
            Decode(d);
        }

        private static ulong Bits(byte[] d, int at, int n) { ulong v = 0; for (var i = 0; i < n; i++) v = (v << 1) | d[at + i]; return v; }

        /// <summary>Decodes the 600 bits of one frame (two subframes).</summary>
        public void Decode(byte[] d)
        {
            // the second subframe must start with its own header: a cheap check that the sync was not a false one
            var h1 = (int)Bits(d, 300, 24); if (System.Numerics.BitOperations.PopCount((uint)(h1 ^ 0xFB6230)) > 4) return;
            var w = new ushort[24]; var ok = new bool[24]; var bad = 0;
            for (var s = 0; s < 2; s++)
                for (var b = 0; b < 6; b++)
                {
                    var at = 300 * s + 24 + 46 * b; var cw = Bits(d, at, 46);
                    var fixedBits = Correct(ref cw); var good = fixedBits >= 0; if (!good) bad++;
                    // block bits, first received first: 16 data, parity, 16 data, parity, 12 check
                    var a = (int)((cw >> 30) & 0xFFFF); var pa = (int)((cw >> 29) & 1); var c = (int)((cw >> 13) & 0xFFFF); var pc = (int)((cw >> 12) & 1);
                    var idx = 12 * s + 2 * b;
                    w[idx] = (ushort)a; w[idx + 1] = (ushort)c;
                    ok[idx] = good && ((System.Numerics.BitOperations.PopCount((uint)a) & 1) == 0 ? 1 : 0) == pa;      // the parity bit is 1 when the number of ones is even
                    ok[idx + 1] = good && ((System.Numerics.BitOperations.PopCount((uint)c) & 1) == 0 ? 1 : 0) == pc;
                }
            RawFrame?.Invoke(w, ok, bad);
            Interpret(w, ok);
        }

        // byte at an offset of the 48 byte data area (word k = bytes 2k, 2k+1)
        private static int By(ushort[] w, int o) => (o & 1) == 0 ? w[o / 2] >> 8 : w[o / 2] & 0xFF;
        private static bool Good(bool[] ok, int firstWord, int lastWord) { for (var i = firstWord; i <= lastWord; i++) if (!ok[i]) return false; return true; }

        private void Interpret(ushort[] w, bool[] ok)
        {
            if (!ok[0]) return;
            var counter = w[0]; var typeWord = ok[7] ? w[7] : -1;
            if (typeWord < 0) return;
            var sub = typeWord >> 8; var kind = typeWord & 0xFF;
            if (kind != 0xC1 && kind != 0xA2) return;
            var ims = kind == 0xC1;
            if (!_typeKnown || _isIms != ims) { _isIms = ims; _typeKnown = true; Array.Clear(_cal); _calMask = 0; _date = DateTime.MinValue; _todSeconds = -1; _prevAlt = double.NaN; }

            // one calibration value per frame, its index being the counter modulo 64
            if (ok[2] && ok[3])
            {
                var f0 = By(w, 4); var f1 = By(w, 5); var f2 = By(w, 6); var f3 = By(w, 7);
                var v = ims ? BitConverter.Int32BitsToSingle(f2 << 24 | f3 << 16 | f0 << 8 | f1) : Mbf(f0, f1, f2, f3);
                var i = counter % 64; _cal[i] = v; _calMask |= 1UL << i;
            }
            // ADC readings (which of them a frame carries depends on the counter)
            if (ok[5]) _adcTemp = w[5];
            var q = counter & 3;
            if (ims)
            {
                if (q == 0) { if (ok[1]) _adcRef = w[1]; if (ok[6]) _adcRh = w[6]; }
                else if (q == 3) { if (ok[1]) _adcRhTemp = w[1]; if (ok[6]) _adcRef = w[6]; }
                else if (ok[6]) _adcRh = w[6];
            }
            else
            {
                if (q == 0 && ok[1]) _adcRef = w[1];
                if (ok[6]) _adcRh = w[6];
            }

            if (ims && sub == 0x30) ImsGps(w, ok, counter);
            else if (!ims && sub == 0x30) RsGps(w, ok, counter);
            else if (!ims && sub == 0x31 && ok[10] && ok[11]) { _todSeconds = (w[10] >> 8 | (w[10] & 0xFF) << 8) / 1000 + By(w, 22) * 3600 + By(w, 23) * 60; }
        }

        private static float Mbf(int f0, int f1, int f2, int f3)
        {
            // Microsoft Binary Format, little endian: mantissa bytes f0..f2 (bit 7 of f2 = sign), exponent f3
            if (f3 == 0) return 0f;
            var mant = (f2 & 0x7F) << 16 | f1 << 8 | f0;
            var v = (1.0 + mant / 8388608.0) * Math.Pow(2, f3 - 129);
            return (float)((f2 & 0x80) != 0 ? -v : v);
        }

        private bool Has(params int[] idx) { foreach (var i in idx) if ((_calMask & (1UL << i)) == 0) return false; return true; }
        private string SerialText() => Has(0) ? (_isIms ? $"IMS{(int)_cal[0]}" : $"RS11G-{(int)_cal[0]}") : "";
        private double CalPercent() => 100.0 * System.Numerics.BitOperations.PopCount(_calMask) / 64;

        private void ImsGps(ushort[] w, bool[] ok, int counter)
        {
            if (!Good(ok, 10, 22) || !Good(ok, 23, 23)) return;
            // checksum of the GPS words: the sum of words 10..22 equals word 23 (modulo 65536)
            var sum = 0; for (var i = 10; i <= 22; i++) sum += w[i]; if ((sum & 0xFFFF) != w[23]) return;
            int Be32(int o) => By(w, o) << 24 | By(w, o + 1) << 16 | By(w, o + 2) << 8 | By(w, o + 3);
            double Nmea(int raw) => (int)(raw / 1e6) + (raw % 1000000) / 60.0 * 100.0 / 1e6;
            var ms = w[10]; var date = w[12];
            var alt = ((By(w, 34) << 16 | By(w, 35) << 8 | By(w, 36)) << 8 >> 8) / 100.0;
            var year = DateTime.UtcNow.Year / 10 * 10 + date % 10; if (year > DateTime.UtcNow.Year) year -= 10;
            DateTime t; try { t = new DateTime(year, (date / 10) % 100, date / 1000, w[11] >> 8, w[11] & 0xFF, 0, DateTimeKind.Utc).AddMilliseconds(ms); } catch { return; }
            var lat = Nmea(Be32(26)); var lon = Nmea(Be32(30));
            if (lat < -90 || lat > 90 || lon < -180 || lon > 180) return;
            var heading = Math.Abs((short)w[21]) / 100.0; var speed = w[22] / 194.3844;
            Emit(t, lat, lon, alt, speed, heading, counter, w);
        }

        private void RsGps(ushort[] w, bool[] ok, int counter)
        {
            if (!Good(ok, 13, 22)) return;
            int Be32(int o) => By(w, o) << 24 | By(w, o + 1) << 16 | By(w, o + 2) << 8 | By(w, o + 3);
            if (ok[23]) { try { _date = new DateTime(0x700 + By(w, 45), By(w, 46), By(w, 47), 0, 0, 0, DateTimeKind.Utc); } catch { /* keep the old date */ } }
            if (_date == DateTime.MinValue || _todSeconds < 0) return;
            var lat = Be32(26) / 1e7; var lon = Be32(30) / 1e7; var alt = Be32(34) / 100.0;
            if (lat < -90 || lat > 90 || lon < -180 || lon > 180) return;
            var speed = w[19] / 100.0; var heading = w[20] / 100.0;
            Emit(_date.AddSeconds(_todSeconds), lat, lon, alt, speed, heading, counter, w);
        }

        private void Emit(DateTime t, double lat, double lon, double alt, double speed, double heading, int counter, ushort[] w)
        {
            var f = new MeiseiFrame
            {
                Subtype = _isIms ? "IMS100" : "RS11G", Serial = SerialText(), Counter = counter, TimeUtc = t, Latitude = lat, Longitude = lon, AltitudeM = alt,
                SpeedMs = speed, Heading = heading, CalibrationPercent = CalPercent(),
            };
            var ts = (t - DateTime.UnixEpoch).TotalSeconds;
            if (!double.IsNaN(_prevAlt) && ts > _prevAltTime && ts - _prevAltTime < 10) f.ClimbMs = (alt - _prevAlt) / (ts - _prevAltTime);
            _prevAlt = alt; _prevAltTime = ts;
            if (_isIms && Has(15)) f.FrequencyMHz = 400 + 0.1 * _cal[15];
            Sensors(f);
            Frames++; FrameReceived?.Invoke(f);
        }

        // ---------------------------------------------------------------- temperature and humidity (calibration as in sondedump; not yet checked against a real flight)

        private void Sensors(MeiseiFrame f)
        {
            if (_adcRef <= 0 || _adcTemp <= 0) return;
            double? t = null;
            if (_isIms && Has(Range(17, 12)) && Has(Range(33, 12)) && Has(53, 54, 55, 56))
            {
                var poly = new double[] { _cal[53] - _cal[56], _cal[54], _cal[55], 0 };
                var tt = FreqToTemp(_adcTemp, _adcRef, poly, Slice(33, 12), Slice(17, 12));
                if (!double.IsNaN(tt)) t = tt + 1;
            }
            else if (!_isIms && Has(Range(17, 11)) && Has(Range(37, 11)) && Has(33, 34, 35, 36))
            {
                var poly = new double[] { _cal[33], _cal[34], _cal[35], _cal[36] };
                var tt = FreqToTemp(_adcTemp, _adcRef, poly, Slice(37, 11), Slice(17, 11));
                if (!double.IsNaN(tt)) t = tt;
            }
            if (t == null || t < -100 || t > 100) return;
            f.TemperatureC = t;
            if (_adcRh > 0 && Has(49, 50, 51, 52))
            {
                var fr = 4.0 * _adcRh / _adcRef; double rh = _cal[49] + _cal[50] * fr + _cal[51] * fr * fr + _cal[52] * fr * fr * fr;
                if (_isIms)
                {
                    if (_adcRhTemp > 0 && Has(53, 54, 55, 56, 57, 58, 59))
                    {
                        var poly = new double[] { _cal[53] - _cal[56], _cal[54], _cal[55], 0 };
                        var ff = 4.0 * _adcRhTemp / _adcRef; var x = 1.0 / (ff - 1.0); var r = poly[0] + poly[1] * x + poly[2] * x * x;
                        var lx = Math.Log(r); var rhT = 1.0 / (_cal[57] * lx * lx * lx + _cal[58] * lx + _cal[59]) - 273.15 + 1;
                        if (!double.IsNaN(rhT)) rh *= SatPressure(rhT) / SatPressure(t.Value);
                    }
                }
                else
                {
                    // temperature correction of the RS-11G humidity sensor (curve fit of the GRUAN TD-5 graphs)
                    double[] k = { 5.79231318e-02, -2.64030081e-03, -1.32089353e-05, 7.15251769e-07, -4.81000481e-04, 1.86628187e+00, -7.69600770e-01 };
                    var tc = (k[0] + k[1] * t.Value + k[2] * t.Value * t.Value + k[3] * t.Value * t.Value * t.Value) * (k[4] + k[5] * rh / 100 + k[6] * rh / 100 * rh / 100);
                    rh += tc * 100;
                }
                if (!double.IsNaN(rh)) f.HumidityPercent = Math.Max(0, Math.Min(100, rh));
            }
        }

        private static int[] Range(int from, int count) { var r = new int[count]; for (var i = 0; i < count; i++) r[i] = from + i; return r; }
        private double[] Slice(int from, int count) { var r = new double[count]; for (var i = 0; i < count; i++) r[i] = _cal[from + i]; return r; }

        private static double SatPressure(double tC) => 6.112 * Math.Exp(17.62 * tC / (243.12 + tC));

        private static double FreqToTemp(double adc, double aref, double[] poly, double[] resistKOhm, double[] temps)
        {
            var fc = 4.0 * adc / aref; var x = 1.0 / (fc - 1.0);
            var r = poly[0] + poly[1] * x + poly[2] * x * x + poly[3] * x * x * x;
            if (!(r > 0)) return double.NaN;
            var lr = new double[resistKOhm.Length]; for (var i = 0; i < lr.Length; i++) { if (!(resistKOhm[i] > 0)) return double.NaN; lr[i] = Math.Log(resistKOhm[i]); }
            return Spline(lr, temps, Math.Log(r));
        }

        /// <summary>Natural cubic spline through (x, y), x increasing; outside the table the end segments are extended linearly.</summary>
        public static double Spline(double[] x, double[] y, double at)
        {
            var n = x.Length; for (var i = 1; i < n; i++) if (!(x[i] > x[i - 1])) return double.NaN;
            var h = new double[n - 1]; for (var i = 0; i < n - 1; i++) h[i] = x[i + 1] - x[i];
            var m = new double[n]; var a = new double[n]; var b = new double[n]; var c = new double[n]; var rhs = new double[n];
            b[0] = 1; b[n - 1] = 1;
            for (var i = 1; i < n - 1; i++) { a[i] = h[i - 1]; b[i] = 2 * (h[i - 1] + h[i]); c[i] = h[i]; rhs[i] = 6 * ((y[i + 1] - y[i]) / h[i] - (y[i] - y[i - 1]) / h[i - 1]); }
            for (var i = 1; i < n; i++) { var k = a[i] / b[i - 1]; b[i] -= k * c[i - 1]; rhs[i] -= k * rhs[i - 1]; }
            m[n - 1] = rhs[n - 1] / b[n - 1]; for (var i = n - 2; i >= 0; i--) m[i] = (rhs[i] - c[i] * m[i + 1]) / b[i];
            if (at <= x[0]) { var s0 = (y[1] - y[0]) / h[0] - h[0] * (2 * m[0] + m[1]) / 6; return y[0] + s0 * (at - x[0]); }
            if (at >= x[n - 1]) { var s1 = (y[n - 1] - y[n - 2]) / h[n - 2] + h[n - 2] * (m[n - 2] + 2 * m[n - 1]) / 6; return y[n - 1] + s1 * (at - x[n - 1]); }
            var j = 0; while (at > x[j + 1]) j++;
            var d1 = x[j + 1] - at; var d0 = at - x[j];
            return m[j] * d1 * d1 * d1 / (6 * h[j]) + m[j + 1] * d0 * d0 * d0 / (6 * h[j]) + (y[j] / h[j] - m[j] * h[j] / 6) * d1 + (y[j + 1] / h[j] - m[j + 1] * h[j] / 6) * d0;
        }
    }
}
