using System;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>One report of a Meteomodem M10 or M20 radiosonde.</summary>
    public sealed class M10Frame
    {
        public string Model = "M10"; public string Serial = ""; public int Sequence;
        public DateTime? TimeUtc; public int? Satellites;
        public double? Latitude, Longitude, AltitudeM, SpeedHorizontal, Heading, SpeedVertical, TemperatureC, HumidityPercent, BatteryV;
        public bool HasPosition => Latitude.HasValue && Longitude.HasValue && AltitudeM.HasValue && (Satellites ?? 1) > 0;
    }

    /// <summary>
    /// Meteomodem M10 / M20 receiver (GFSK 9600 baud, Manchester coded, sync 66666666B366, frames of 1664 raw bits, scrambled, CRC-16 over the frame): the frame layouts, the conversions and the thermistor
    /// model follow the open description in sondedump (MIT licence, Copyright 2023 dbdexter-dev).
    /// </summary>
    public sealed class M10Receiver
    {
        public event Action<M10Frame>? FrameReceived;
        public long Frames { get; private set; }
        public long Syncs { get; private set; }
        /// <summary>Every frame found, descrambled, before the CRC check (diagnostics).</summary>
        public event Action<byte[]>? RawFrame;
        private readonly FskFramer _framer;

        public M10Receiver(double sampleRate)
        {
            _framer = new FskFramer(sampleRate, 9600, 0x66666666B366UL, 48, 1664 - 48, 4, 7500);
            _framer.Frame += OnBits;
        }

        public void Process(ReadOnlySpan<float> fm) => _framer.Process(fm);

        private static ushort CrcStep(int c, int b)
        {
            var c1 = c & 0xFF;
            b = (b >> 1) | ((b & 1) << 7); b ^= (b >> 2) & 0xFF;
            var t6 = (c & 1) ^ ((c >> 2) & 1) ^ ((c >> 4) & 1); var t7 = ((c >> 1) & 1) ^ ((c >> 3) & 1) ^ ((c >> 5) & 1);
            var t = (c & 0x3F) | (t6 << 6) | (t7 << 7);
            var s = (c >> 7) & 0xFF; s ^= (s >> 2) & 0xFF;
            var c0 = b ^ t ^ s;
            return (ushort)(((c1 << 8) | c0) & 0xFFFF);
        }

        /// <summary>Checks the CRC-16 of a descrambled frame (layout: 3 sync bytes, length, type, data..., CRC); the length byte counts from itself to the end.</summary>
        public static bool CrcOk(byte[] f)
        {
            int len = f[3]; if (len < 4 || 3 + len + 1 > f.Length) return false;
            var crcAt = 3 + len - 1; int crc = 0;
            for (var i = 3; i < crcAt; i++) crc = CrcStep(crc, f[i]);
            return crc == ((f[crcAt] << 8) | f[crcAt + 1]);
        }

        private void OnBits(byte[] raw, bool inverted)
        {
            Syncs++;
            var f = new byte[104];                                   // 3 sync bytes (not needed), then the Manchester decoded rest
            for (var i = 0; i < 808; i++) { var bit = raw[2 * i + 1]; f[3 + i / 8] = (byte)((f[3 + i / 8] << 1) | bit); }
            // descramble
            byte top = 0;
            for (var i = 3; i < f.Length; i++) { var tmp = (byte)(f[i] << 7); f[i] ^= (byte)(0xFF ^ (top | (f[i] >> 1))); top = tmp; }
            RawFrame?.Invoke(f);
            if (!CrcOk(f)) return;
            M10Frame? r = f[4] switch { 0x9F => ParseM10(f), 0x20 => ParseM20(f), _ => null };
            if (r == null) return;
            Frames++; FrameReceived?.Invoke(r);
        }

        private static int LeapSeconds(DateTime gps) => gps >= new DateTime(2017, 1, 1) ? 18 : gps >= new DateTime(2015, 7, 1) ? 17 : gps >= new DateTime(2012, 7, 1) ? 16 : 15;
        private static DateTime Utc(int week, double seconds) { var gps = new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc).AddDays(week * 7).AddSeconds(seconds); return gps.AddSeconds(-LeapSeconds(gps)); }
        private static int I32(byte[] f, int at) => f[at] << 24 | f[at + 1] << 16 | f[at + 2] << 8 | f[at + 3];
        private static short I16(byte[] f, int at) => (short)(f[at] << 8 | f[at + 1]);

        private static void Speed(M10Frame r, double east, double north, double up)
        {
            r.SpeedHorizontal = Math.Sqrt(east * east + north * north); r.SpeedVertical = up;
            var hd = Math.Atan2(east, north) * 180 / Math.PI; r.Heading = hd < 0 ? hd + 360 : hd;
        }

        /// <summary>The thermistor in series (and in parallel) with fixed resistors, measured by a 12 bit ADC; the range index selects the resistors.</summary>
        private static double? Ntc(int adc, int range, double beta)
        {
            const double r0 = 15000, t0 = 273.15; var rinf = r0 * Math.Exp(-beta / t0);
            double[] bias = { 12.1e3, 36.5e3, 475e3}, par = { double.MaxValue, 330e3, 2e6 };
            var p = adc / 4095.0; double res;
            if (range == 0) res = p * bias[0] / (1 - p);
            else if (range == 1 || range == 2) res = p * bias[range] * par[range] / (par[range] - p * (bias[range] + par[range]));
            else res = rinf;
            var tK = beta / Math.Log(res / rinf) - 273.15;
            return double.IsNaN(tK) || double.IsInfinity(tK) ? null : tK;
        }

        private static M10Frame ParseM10(byte[] f)
        {
            var r = new M10Frame { Model = "M10" };
            var s0 = (f[96 + 2] >> 4) * 100 + (f[96 + 2] & 0xF); var s1 = f[96]; var s2 = f[96 + 3] | f[96 + 4] << 8;
            r.Serial = $"M10-{s0:000}-{s1}-{s2 >> 13}{s2 & 0x1FFF:0000}"; r.Sequence = f[101];
            r.Satellites = f[33]; var week = f[35] << 8 | f[36]; var ms = (uint)I32(f, 13);
            r.TimeUtc = week > 0 ? Utc(week, ms / 1000.0) : null;
            r.Latitude = I32(f, 17) * 360.0 / 4294967296.0; r.Longitude = I32(f, 21) * 360.0 / 4294967296.0; r.AltitudeM = I32(f, 25) / 1e3;
            Speed(r, I16(f, 9) / 200.0, I16(f, 7) / 200.0, I16(f, 11) / 200.0);
            var adc = (f[66] | f[67] << 8) & 0xFFF; r.TemperatureC = Ntc(adc, Math.Max(0, (int)(sbyte)f[65]), 3100);
            if (r.TemperatureC is { } t)
            {
                double refc = f[53] | f[54] << 8 | f[55] << 16, counts = f[56] | f[57] << 8 | f[58] << 16;
                if (refc > 0) r.HumidityPercent = Math.Max(0, Math.Min(100, (counts * (1.0 - 400e-6 * t) / refc - 0.8955) / 0.002));
            }
            r.BatteryV = (f[72] | f[73] << 8) / 4096.0 * 28.2;
            return r;
        }

        private static M10Frame ParseM20(byte[] f)
        {
            var r = new M10Frame { Model = "M20" };
            // the serial is three fields of 7, 3 and 14 bits (checked against the reference decoder: M20-911-2-00269)
            var raw = f[23] << 16 | f[22] << 8 | f[21]; var a = raw & 0x7F; var b = ((raw >> 7) & 0x7) + 1; var c = raw >> 10;      // the middle digit counts from 1 (one recording only: not confirmed on others)
            r.Serial = $"M20-{a / 12}{a % 12 + 1:00}-{b}-{c:00000}"; r.Sequence = f[24];
            var week = f[29] << 8 | f[30]; var sec = f[18] << 16 | f[19] << 8 | f[20];
            r.TimeUtc = week > 0 ? Utc(week, sec) : null;
            r.Latitude = I32(f, 31) / 1e6; r.Longitude = I32(f, 35) / 1e6; r.AltitudeM = (f[11] << 16 | f[12] << 8 | f[13]) / 1e2;
            Speed(r, I16(f, 16) / 100.0, I16(f, 14) / 100.0, I16(f, 27) / 100.0);
            var rawT = f[7] | f[8] << 8; r.TemperatureC = Ntc(rawT & 0xFFF, rawT >> 12, 3450);
            return r;
        }
    }
}
