using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>Constants of the Vaisala RS41 downlink (GFSK 4800 baud, bytes sent least significant bit first, frame XORed with a 64 byte mask, two interleaved Reed-Solomon codewords).</summary>
    public static class Rs41Tables
    {
        public const int BaudRate = 4800;
        public const int HeaderLength = 8, ParityPerCodeword = 24, StandardLength = 320, MaxLength = 518, DataStart = 0x38;

        /// <summary>The mask the whole frame (header included) is XORed with: byte i with Mask[i % 64].</summary>
        public static readonly byte[] Mask =
        {
            0x96, 0x83, 0x3E, 0x51, 0xB1, 0x49, 0x08, 0x98, 0x32, 0x05, 0x59, 0x0E, 0xF9, 0x44, 0xC6, 0x26,
            0x21, 0x60, 0xC2, 0xEA, 0x79, 0x5D, 0x6D, 0xA1, 0x54, 0x69, 0x47, 0x0C, 0xDC, 0xE8, 0x5C, 0xF1,
            0xF7, 0x76, 0x82, 0x7F, 0x07, 0x99, 0xA2, 0x2C, 0x93, 0x7C, 0x30, 0x63, 0xF5, 0x10, 0x2E, 0x61,
            0xD0, 0xBC, 0xB4, 0xB6, 0x06, 0xAA, 0xF4, 0x23, 0x78, 0x6E, 0x3B, 0xAE, 0xBF, 0x7B, 0x4C, 0xC1,
        };

        /// <summary>The header as it goes on the air (already masked).</summary>
        public static readonly byte[] AirHeader = { 0x10, 0xB6, 0xCA, 0x11, 0x22, 0x96, 0x12, 0xF8 };
    }

    /// <summary>Reed-Solomon (255,231) over GF(2^8), polynomial 0x11D, roots alpha^0..alpha^23, used by the RS41 as two interleaved codewords.</summary>
    public static class Rs41Rs
    {
        private static readonly byte[] Exp = new byte[512]; private static readonly int[] Log = new int[256];

        static Rs41Rs()
        {
            var x = 1;
            for (var i = 0; i < 255; i++) { Exp[i] = (byte)x; Log[x] = i; x <<= 1; if ((x & 0x100) != 0) x ^= 0x11D; }
            for (var i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
        }

        public static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];
        private static byte Div(byte a, byte b) => a == 0 ? (byte)0 : Exp[(Log[a] + 255 - Log[b]) % 255];
        private static byte Pow(int e) => Exp[((e % 255) + 255) % 255];

        /// <summary>The generator polynomial, lowest power first (25 coefficients).</summary>
        public static byte[] Generator()
        {
            var g = new byte[] { 1 };
            for (var r = 0; r < 24; r++)
            {
                var ng = new byte[g.Length + 1]; var root = Pow(r);
                for (var i = 0; i < g.Length; i++) { ng[i + 1] ^= g[i]; ng[i] ^= Mul(g[i], root); }
                g = ng;
            }
            return g;
        }

        /// <summary>The 24 parity bytes (index 0 = lowest power) of the data bytes (data[0] is the coefficient of x^24).</summary>
        public static byte[] Parity(byte[] data)
        {
            var g = Generator(); var rem = new byte[24 + data.Length];
            for (var j = 0; j < data.Length; j++) rem[24 + j] = data[j];
            for (var i = rem.Length - 1; i >= 24; i--)
            {
                var c = rem[i]; if (c == 0) continue;
                for (var k = 0; k <= 24; k++) rem[i - 24 + k] ^= Mul(c, g[k]);
            }
            return rem[..24];
        }

        /// <summary>Corrects a codeword in place: <paramref name="c"/> holds the 24 parity bytes then the data bytes (coefficient index = array index). Returns the number of corrected bytes or -1.</summary>
        public static int Decode(byte[] c)
        {
            var s = new byte[24]; var any = false;
            for (var k = 0; k < 24; k++)
            {
                byte acc = 0; for (var i = c.Length - 1; i >= 0; i--) acc = (byte)(Mul(acc, Pow(k)) ^ c[i]);
                s[k] = acc; if (acc != 0) any = true;
            }
            if (!any) return 0;
            // Berlekamp-Massey
            var lam = new byte[25]; lam[0] = 1; var b = new byte[25]; b[0] = 1; var l = 0; var m = 1; byte bb = 1;
            for (var n = 0; n < 24; n++)
            {
                byte d = s[n]; for (var j = 1; j <= l; j++) d ^= Mul(lam[j], s[n - j]);
                if (d == 0) { m++; continue; }
                var t = (byte[])lam.Clone(); var coef = Div(d, bb);
                for (var j = 0; j + m <= 24; j++) lam[j + m] ^= Mul(coef, b[j]);
                if (2 * l <= n) { l = n + 1 - l; b = t; bb = d; m = 1; } else m++;
            }
            if (l > 12) return -1;
            var locs = new List<int>();
            for (var i = 0; i < c.Length; i++)
            {
                byte v = 0; var xinv = Pow(-i); byte pw = 1;
                for (var j = 0; j <= l; j++) { v ^= Mul(lam[j], pw); pw = Mul(pw, xinv); }
                if (v == 0) locs.Add(i);
            }
            if (locs.Count != l) return -1;
            var omega = new byte[24];
            for (var i = 0; i < 24; i++) { byte a = 0; for (var j = 0; j <= i && j <= l; j++) a ^= Mul(lam[j], s[i - j]); omega[i] = a; }
            foreach (var i in locs)
            {
                var xinv = Pow(-i); byte num = 0, pw = 1;
                for (var j = 0; j < 24; j++) { num ^= Mul(omega[j], pw); pw = Mul(pw, xinv); }
                byte den = 0; pw = 1;                                                      // derivative of lambda at xinv: odd terms
                for (var j = 1; j <= l; j += 2) { den ^= Mul(lam[j], pw); pw = Mul(pw, Mul(xinv, xinv)); }
                if (den == 0) return -1;
                c[i] ^= Mul(Div(num, den), Pow(i));                                        // X^(1-b) with b = 0
            }
            for (var k = 0; k < 24; k++)
            {
                byte acc = 0; for (var i = c.Length - 1; i >= 0; i--) acc = (byte)(Mul(acc, Pow(k)) ^ c[i]);
                if (acc != 0) return -1;
            }
            return locs.Count;
        }

        /// <summary>Corrects a whole descrambled frame (both interleaved codewords); returns the number of corrected bytes, or -1 when one of them cannot be corrected.</summary>
        public static int CorrectFrame(byte[] frame, int length)
        {
            var dataBytes = (length - Rs41Tables.DataStart) / 2; var total = 0;
            for (var cw = 0; cw < 2; cw++)
            {
                var c = new byte[24 + dataBytes];
                for (var i = 0; i < 24; i++) c[i] = frame[Rs41Tables.HeaderLength + 24 * cw + i];
                for (var j = 0; j < dataBytes; j++) c[24 + j] = frame[Rs41Tables.DataStart + 2 * j + cw];
                var r = Decode(c); if (r < 0) return -1; total += r;
                for (var i = 0; i < 24; i++) frame[Rs41Tables.HeaderLength + 24 * cw + i] = c[i];
                for (var j = 0; j < dataBytes; j++) frame[Rs41Tables.DataStart + 2 * j + cw] = c[24 + j];
            }
            return total;
        }
    }

    /// <summary>What one RS41 frame told: identity, time, position, velocity, and which parts passed their checks.</summary>
    public sealed class Rs41Frame
    {
        public string Serial = ""; public int FrameNumber; public int Length;
        public bool ReedSolomonOk; public int Corrected;
        public bool StatusOk, GpsInfoOk, GpsPosOk;
        public int GpsWeek; public long GpsTowMs; public DateTime? TimeUtc;
        public double? Latitude, Longitude, AltitudeM, SpeedHorizontal, Heading, SpeedVertical;
        public int? Satellites; public double? BatteryV; public double? FrequencyMHz; public int CalibrationIndex = -1;
        public byte[] Raw = Array.Empty<byte>();
        /// <summary>The 16 calibration bytes of this frame's sub-frame (the full table is spread over 51 frames).</summary>
        public byte[]? CalibrationBytes;
        /// <summary>The raw sensor block (type 0x7A) of this frame, when its CRC was right.</summary>
        public byte[]? Ptu;
        public double? TemperatureC, HumidityPercent, PressureHpa;
        public bool HasPosition => GpsPosOk && Latitude.HasValue && Longitude.HasValue;
    }

    public static class Rs41Parser
    {
        public static ushort Crc(ReadOnlySpan<byte> d)
        {
            uint crc = 0xFFFF;
            foreach (var b in d) { crc ^= (uint)b << 8; for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF; }
            return (ushort)crc;
        }

        private static int LeapSeconds(DateTime gps) => gps >= new DateTime(2017, 1, 1) ? 18 : gps >= new DateTime(2015, 7, 1) ? 17 : gps >= new DateTime(2012, 7, 1) ? 16 : 15;

        /// <summary>Reads a descrambled (and, if possible, corrected) frame: a chain of blocks (type, length, data, CRC-16 little endian) from offset 0x39.</summary>
        public static Rs41Frame Parse(byte[] f, int length)
        {
            var r = new Rs41Frame { Length = length, Raw = f[..length] };
            var p = Rs41Tables.DataStart + 1;
            while (p + 4 <= length)
            {
                var type = f[p]; var n = f[p + 1];
                if (p + 2 + n + 2 > length) break;
                var data = f.AsSpan(p + 2, n); var ok = Crc(data) == (f[p + 2 + n] | f[p + 3 + n] << 8);
                if (ok)
                {
                    switch (type)
                    {
                        case 0x79 when n >= 0x28:
                            r.StatusOk = true; r.FrameNumber = data[0] | data[1] << 8; r.Serial = System.Text.Encoding.ASCII.GetString(data.Slice(2, 8)).TrimEnd('\0', ' ');
                            r.BatteryV = data[10] / 10.0; r.CalibrationIndex = data[23]; r.CalibrationBytes = data.Slice(24, 16).ToArray();
                            if (r.CalibrationIndex == 0) { var k0 = data[26]; var k1 = data[27]; r.FrequencyMHz = (400000 + (k0 / 256.0 + k1) * 40) / 1000.0; }
                            break;
                        case 0x7A when n >= 41: r.Ptu = data.ToArray(); break;
                        case 0x7C when n >= 6:
                            r.GpsInfoOk = true; r.GpsWeek = data[0] | data[1] << 8; r.GpsTowMs = (uint)(data[2] | data[3] << 8 | data[4] << 16 | data[5] << 24);
                            var gps = new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(r.GpsWeek * 7).AddMilliseconds(r.GpsTowMs);
                            r.TimeUtc = gps.AddSeconds(-LeapSeconds(gps)); break;
                        case 0x7B when n >= 21:
                            r.GpsPosOk = true;
                            double X = BitConverter.ToInt32(data.Slice(0, 4)) / 100.0, Y = BitConverter.ToInt32(data.Slice(4, 4)) / 100.0, Z = BitConverter.ToInt32(data.Slice(8, 4)) / 100.0;
                            double vx = BitConverter.ToInt16(data.Slice(12, 2)) / 100.0, vy = BitConverter.ToInt16(data.Slice(14, 2)) / 100.0, vz = BitConverter.ToInt16(data.Slice(16, 2)) / 100.0;
                            r.Satellites = data[18];
                            Geodetic(X, Y, Z, r, vx, vy, vz); break;
                    }
                }
                p += n + 4;
            }
            return r;
        }

        private static void Geodetic(double x, double y, double z, Rs41Frame r, double vx, double vy, double vz)
        {
            const double a = 6378137.0, f = 1 / 298.257223563, e2 = f * (2 - f);
            var lon = Math.Atan2(y, x); var p = Math.Sqrt(x * x + y * y); var lat = Math.Atan2(z, p * (1 - e2)); double h = 0;
            for (var i = 0; i < 8; i++)
            {
                var s = Math.Sin(lat); var N = a / Math.Sqrt(1 - e2 * s * s); h = p / Math.Cos(lat) - N; lat = Math.Atan2(z, p * (1 - e2 * N / (N + h)));
            }
            r.Latitude = lat * 180 / Math.PI; r.Longitude = lon * 180 / Math.PI; r.AltitudeM = h;
            double sl = Math.Sin(lat), cl = Math.Cos(lat), so = Math.Sin(lon), co = Math.Cos(lon);
            var east = -so * vx + co * vy; var north = -sl * co * vx - sl * so * vy + cl * vz; var up = cl * co * vx + cl * so * vy + sl * vz;
            r.SpeedHorizontal = Math.Sqrt(east * east + north * north); r.SpeedVertical = up;
            var hd = Math.Atan2(east, north) * 180 / Math.PI; r.Heading = hd < 0 ? hd + 360 : hd;
        }
    }

    /// <summary>
    /// The calibration table of one sonde (51 fragments of 16 bytes, one per frame, so it is complete after 51 s) and the conversion of the raw sensor values to temperature,
    /// humidity and pressure. Field layout and formulas follow the open description in sondedump (MIT licence, Copyright 2023 dbdexter-dev), itself based on the work of einergehtnochrein (ra-firmware).
    /// </summary>
    public sealed class Rs41Calibration
    {
        public const int Fragments = 51, FragmentSize = 16;
        private readonly byte[]?[] _frag = new byte[Fragments][];
        public int Count => _frag.Count(f => f != null);
        public bool Complete => Count == Fragments;

        public void Add(int index, byte[] data) { if (index >= 0 && index < Fragments && data.Length == FragmentSize) _frag[index] = data; }

        private byte[] Table() => _frag.SelectMany(f => f!).ToArray();
        private static float F(byte[] t, int offset) => BitConverter.ToSingle(t, offset);

        /// <summary>The serial number written in the table itself (it must agree with the one in the status blocks).</summary>
        public string? Serial() => Complete ? System.Text.Encoding.ASCII.GetString(Table(), 13, 8).TrimEnd('\0', ' ') : null;

        private static double Adc(byte[] p, int at) => p[at] | p[at + 1] << 8 | p[at + 2] << 16;

        private static double SatPressure(double tempC)
        {
            var t = tempC + 273.15; var coeffs = new[] { -0.493158, 1.0 + 4.6094296e-3, -1.3746454e-5, 1.2743214e-8 }; double T = 0;
            for (var i = coeffs.Length - 1; i >= 0; i--) { T *= t; T += coeffs[i]; }
            var p = Math.Exp(-5800.2206 / T + 1.3914993 + 6.5459673 * Math.Log(T) - 4.8640239e-2 * T + 4.1764768e-5 * T * T - 1.4452093e-8 * T * T * T);
            return p / 100.0;
        }

        /// <summary>Fills temperature, humidity and pressure of the frame from its raw sensor block; false when the table is not complete yet or the block is missing.</summary>
        public bool Apply(Rs41Frame fr)
        {
            if (!Complete || fr.Ptu == null) return false;
            var t = Table(); var p = fr.Ptu;
            double tMain = Adc(p, 0), tR1 = Adc(p, 3), tR2 = Adc(p, 6);
            double? temp = null;
            if (tR2 - tR1 != 0)
            {
                var raw = (tMain - tR1) / (tR2 - tR1); double t0 = F(t, 61), t1 = F(t, 65);
                var rT = (t0 + (t1 - t0) * raw) * F(t, 89);
                var uncal = F(t, 77) + F(t, 81) * rT + F(t, 85) * rT * rT;
                double cal = 0; for (var i = 6; i > 0; i--) { cal *= uncal; cal += F(t, 89 + 4 * i); }
                temp = cal + uncal;
            }
            double? thUncal = null;
            double hMain = Adc(p, 9), hR1 = Adc(p, 12), hR2 = Adc(p, 15), thMain = Adc(p, 18), thR1 = Adc(p, 21), thR2 = Adc(p, 24);
            if (thR2 - thR1 != 0 && F(t, 61) != 0 && F(t, 65) != 0)
            {
                var raw = (thMain - thR1) / (thR2 - thR1); double t0 = F(t, 61), t1 = F(t, 65);
                var rT = (t0 + raw * (t1 - t0)) * F(t, 305);
                thUncal = F(t, 293) + F(t, 297) * rT + F(t, 301) * rT * rT;
            }
            if (hR2 - hR1 != 0 && thUncal is { } thu && temp is { } tt)
            {
                double rhTemp = 0; for (var i = 6; i > 0; i--) { rhTemp *= thu; rhTemp += F(t, 305 + 4 * i); }
                rhTemp += thu;
                var raw = (hMain - hR1) / (hR2 - hR1); double c0 = F(t, 69), c1 = F(t, 73);
                var cRaw = c0 + raw * (c1 - c0); var cCal = (cRaw / F(t, 117) - 1) * F(t, 121);
                rhTemp = (rhTemp - 20) / 180; double rh = 0, f1 = 1;
                for (var i = 0; i < 7; i++) { double f2 = 1; for (var j = 0; j < 6; j++) { rh += f1 * f2 * F(t, 125 + 4 * (i * 6 + j)); f2 *= rhTemp; } f1 *= cCal; }
                rh = rh * SatPressure(thu) / SatPressure(tt);
                fr.HumidityPercent = Math.Max(0, Math.Min(100, rh));
            }
            fr.TemperatureC = temp;
            double pMain = Adc(p, 27), pR1 = Adc(p, 30), pR2 = Adc(p, 33);
            if (pR2 - pR1 != 0 && pMain != 0)
            {
                var pt = BitConverter.ToInt16(p, 39) / 100.0; double K(int i) => F(t, 606 + 4 * i);
                var adc = (pMain - pR1) / (pR2 - pR1);
                var poly = new[]
                {
                    K(0) + K(7) * pt + K(11) * pt * pt + K(15) * pt * pt * pt, K(1) + K(8) * pt + K(12) * pt * pt + K(16) * pt * pt * pt, K(2) + K(9) * pt + K(13) * pt * pt + K(17) * pt * pt * pt,
                    K(3) + K(10) * pt + K(14) * pt * pt, K(4), K(5),
                };
                adc = K(6) / adc; double pr = 0, pw = 1;
                for (var i = 0; i < 6; i++) { pr += poly[i] * pw; pw *= adc; }
                fr.PressureHpa = pr;
            }
            return temp.HasValue;
        }
    }

    /// <summary>
    /// RS41 receiver: from FM-demodulated samples (any rate of at least about 4 samples per symbol) it finds the header at the best of several symbol phases, in either polarity,
    /// reads the frame, undoes the mask, corrects the Reed-Solomon codewords and reads the blocks.
    /// </summary>
    public sealed class Rs41Receiver
    {
        public event Action<Rs41Frame>? FrameReceived;
        public long Frames { get; private set; }
        public int HeaderTolerance { get; set; } = 6;
        private readonly Dictionary<string, Rs41Calibration> _calibration = new();

        private const int Phases = 8;
        private readonly double _sps; private readonly List<float> _y = new(); private long _base;
        private readonly double[] _next = new double[Phases]; private readonly ulong[] _sr = new ulong[Phases]; private readonly long[] _count = new long[Phases];
        private readonly float _lpA; private float _lp, _dc; private readonly float _dcA;
        private static readonly ulong HeaderBits = Pattern();
        private struct Candidate { public double Start; public bool Inverted; public double Metric; }
        private readonly List<Candidate> _pending = new(); private double _blockedUntil; private double _firstMatchAt = -1;

        public Rs41Receiver(double sampleRate)
        {
            _sps = sampleRate / Rs41Tables.BaudRate;
            if (_sps < 3) throw new ArgumentException("at least 3 samples per symbol are needed");
            _lpA = (float)(1 - Math.Exp(-2 * Math.PI * 3600 / sampleRate));          // low pass at about 3.6 kHz
            _dcA = (float)(1 - Math.Exp(-1 / (8 * _sps)));                           // the average level over some 8 symbols
            for (var j = 0; j < Phases; j++) _next[j] = _sps * j / Phases;
        }

        private static ulong Pattern()
        {
            ulong p = 0; foreach (var b in Rs41Tables.AirHeader) for (var i = 0; i < 8; i++) p = (p << 1) | (ulong)((b >> i) & 1);
            return p;
        }

        public void Process(ReadOnlySpan<float> fm)
        {
            foreach (var v in fm)
            {
                _lp += _lpA * (v - _lp); _dc += _dcA * (_lp - _dc);
                _y.Add(_lp - _dc);
            }
            Detect(); Finish(); Trim();
        }

        private float At(double pos)
        {
            var i = (long)Math.Floor(pos) - _base; var f = (float)(pos - Math.Floor(pos));
            if (i < 0 || i + 1 >= _y.Count) return 0;
            return _y[(int)i] * (1 - f) + _y[(int)i + 1] * f;
        }

        private void Detect()
        {
            var end = _base + _y.Count - 2;
            for (var j = 0; j < Phases; j++)
            {
                while (_next[j] < end)
                {
                    var pos = _next[j]; _next[j] += _sps;
                    _sr[j] = (_sr[j] << 1) | (At(pos) > 0 ? 1UL : 0UL); _count[j]++;
                    if (_count[j] < 64 || pos < _blockedUntil) continue;
                    var diff = _sr[j] ^ HeaderBits; var errs = System.Numerics.BitOperations.PopCount(diff);
                    bool inv; if (errs <= HeaderTolerance) inv = false; else if (errs >= 64 - HeaderTolerance) inv = true; else continue;
                    // the eye opening at the header: mean absolute level at this phase's sample points
                    double m = 0; for (var k = 1; k <= 64; k++) m += Math.Abs(At(pos - (k - 1) * _sps));
                    _pending.Add(new Candidate { Start = pos + _sps, Inverted = inv, Metric = m / 64 });
                }
            }
        }

        private void Finish()
        {
            // one chunk of samples may hold several frames: take the candidates group by group (all phases of one frame match within a symbol or so)
            var end = _base + _y.Count - 2;
            while (_pending.Count > 0)
            {
                var first = _pending.Min(c => c.Start);
                if (end < first + 3 * _sps) return;                                     // the other phases of this header may still match
                var group = _pending.Where(c => c.Start <= first + 3 * _sps).ToList();
                var best = group.OrderByDescending(c => c.Metric).First();
                var need = best.Start + (Rs41Tables.MaxLength - Rs41Tables.HeaderLength) * 8 * _sps + _sps;
                if (end < need) return;
                _pending.RemoveAll(c => c.Start <= first + 3 * _sps);
                _blockedUntil = best.Start + 2400 * _sps;                               // the rest of this frame cannot hold another header
                _pending.RemoveAll(c => c.Start < _blockedUntil);
                var frame = ReadFrame(best);
                if (frame != null) { Frames++; FrameReceived?.Invoke(frame); }
            }
            _firstMatchAt = -1;
        }

        private Rs41Frame? ReadFrame(Candidate c)
        {
            var f = new byte[Rs41Tables.MaxLength];
            Array.Copy(Rs41Tables.AirHeader, f, 8);
            var pos = c.Start;
            for (var i = Rs41Tables.HeaderLength; i < f.Length; i++)
            {
                var v = 0;
                for (var b = 0; b < 8; b++) { var bit = At(pos) > 0 ? 1 : 0; if (c.Inverted) bit ^= 1; v |= bit << b; pos += _sps; }
                f[i] = (byte)v;
            }
            for (var i = 0; i < f.Length; i++) f[i] ^= Rs41Tables.Mask[i % 64];
            var length = f[Rs41Tables.DataStart] == 0xF0 ? Rs41Tables.MaxLength : Rs41Tables.StandardLength;
            var fixedBytes = Rs41Rs.CorrectFrame(f, length);
            var r = Rs41Parser.Parse(f, length); r.ReedSolomonOk = fixedBytes >= 0; r.Corrected = Math.Max(fixedBytes, 0);
            if (!r.StatusOk && !r.GpsPosOk && !r.GpsInfoOk) return null;
            if (r.StatusOk && r.Serial.Length > 0 && r.CalibrationBytes != null)
            {
                if (!_calibration.TryGetValue(r.Serial, out var cal)) _calibration[r.Serial] = cal = new Rs41Calibration();
                if (r.ReedSolomonOk) cal.Add(r.CalibrationIndex, r.CalibrationBytes);
                cal.Apply(r);
            }
            return r;
        }

        private void Trim()
        {
            var keep = (long)Math.Floor(_next.Min()) - (long)(130 * _sps);
            if (_pending.Count > 0) keep = Math.Min(keep, (long)(_pending.Min(c => c.Start) - 70 * _sps));
            var drop = (int)Math.Max(0, keep - _base);
            if (drop > 50000) { _y.RemoveRange(0, drop); _base += drop; }
        }
    }

    /// <summary>Quadrature FM discriminator: the phase step between consecutive IQ samples.</summary>
    public sealed class FmDiscriminator
    {
        private float _pr, _pi;
        public void Process(ReadOnlySpan<float> re, ReadOnlySpan<float> im, float[] output)
        {
            for (var i = 0; i < re.Length; i++)
            {
                var dr = re[i] * _pr + im[i] * _pi; var di = im[i] * _pr - re[i] * _pi;
                output[i] = (float)Math.Atan2(di, dr); _pr = re[i]; _pi = im[i];
            }
        }
    }
}
