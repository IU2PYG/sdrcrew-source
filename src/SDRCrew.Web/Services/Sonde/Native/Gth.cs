using System;
using System.Numerics;
using SDRCrew.Web.Services.Dsp;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>One frame of a Huayuntianyi GTH3 / HT03G sonde (the GTH6 batch uses the same layout).</summary>
    public sealed class GthFrame
    {
        public string Serial = ""; public int Sequence;
        public int Hour, Minute; public double Second;
        public double Latitude, Longitude, AltitudeM, SpeedHorizontal, Heading, SpeedVertical;
        public double? TemperatureC, HumidityPercent, PressureHpa;

        /// <summary>The frame carries only the time of day (UTC): the date is the one that puts it closest to <paramref name="nowUtc"/>.</summary>
        public DateTime TimeUtc(DateTime nowUtc)
        {
            var t = nowUtc.Date.AddHours(Hour).AddMinutes(Minute).AddSeconds(Second);
            if (t - nowUtc > TimeSpan.FromHours(12)) t = t.AddDays(-1); else if (nowUtc - t > TimeSpan.FromHours(12)) t = t.AddDays(1);
            return DateTime.SpecifyKind(t, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// GTH radiosondes: 2-level FSK at 2400 baud, bytes sent low bit first. A frame is the preamble 0xAA, the word 2D D4 63, 97 bytes and a CRC-16
    /// (polynomial 0x1021 reflected, start value 0). Layout as documented by the public decoder of the rs1729/RS project (written here independently).
    /// Only frames whose CRC fits are reported.
    /// </summary>
    public sealed class GthReceiver
    {
        public event Action<GthFrame>? FrameReceived;

        private const int DataBytes = 97, Taps = 129;
        private readonly FskFramer _framer;
        // The sonde is only about 7 kHz wide: it gets its own channel filter before the discriminator, much narrower than the one the other types share
        private readonly float[] _h = new float[Taps], _re = new float[2 * Taps], _im = new float[2 * Taps];
        private int _at; private readonly FmDiscriminator _fm = new();
        private readonly float[] _box; private int _bx; private float _bsum;
        private float[] _fi = Array.Empty<float>(), _fq = Array.Empty<float>(), _out = Array.Empty<float>();

        // frequency follower: the narrow filter has to sit on the sonde, which a dongle's error and the cold of the stratosphere move by some kHz
        private const int FftSize = 1024, FftBlocks = 64;
        private readonly Complex[] _block = new Complex[FftSize]; private readonly double[] _power = new double[FftSize];
        private int _fill, _blocks; private readonly double _rate; private double _phase;
        /// <summary>Where the follower has put the channel, Hz from the centre of the input.</summary>
        public double OffsetHz { get; private set; }

        public GthReceiver(double sampleRate)
        {
            _rate = sampleRate;
            var fc = 3700 / sampleRate; double sum = 0;
            for (var i = 0; i < Taps; i++)
            {
                var x = i - (Taps - 1) / 2.0; var v = (Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x)) * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Taps - 1)));
                _h[i] = (float)v; sum += v;
            }
            for (var i = 0; i < Taps; i++) _h[i] = (float)(_h[i] / sum);
            _box = new float[(int)Math.Round(sampleRate / 2400)];                           // one symbol: the matched filter
            // 0x55 0x55 2D D4 63 as bits in the order they are sent (the end of the preamble and the sync word); the frames are not whitened,
            // so the baseline is removed slowly or long runs of equal bits would be eaten
            _framer = new FskFramer(sampleRate, 2400, 0x5555B42BC6UL, 40, (DataBytes + 2) * 8, 3, 20000, dcSymbols: 150) { TrackGain = 0.05 };
            _framer.Frame += (bits, _) => { if (Decode(Pack(bits)) is { } f) FrameReceived?.Invoke(f); };
        }

        /// <summary>The channel (I and Q) with the sonde within 15 kHz of 0 Hz.</summary>
        public void Process(ReadOnlySpan<float> re, ReadOnlySpan<float> im)
        {
            var n = re.Length;
            if (_out.Length != n) { _fi = new float[n]; _fq = new float[n]; _out = new float[n]; }
            for (var i = 0; i < n; i++)
            {
                _block[_fill] = new Complex(re[i], im[i]);
                if (++_fill == FftSize) Measure();
                _phase -= 2 * Math.PI * OffsetHz / _rate; if (_phase < -Math.PI) _phase += 2 * Math.PI; else if (_phase > Math.PI) _phase -= 2 * Math.PI;
                float c = (float)Math.Cos(_phase), s = (float)Math.Sin(_phase);
                _re[_at] = _re[_at + Taps] = re[i] * c - im[i] * s; _im[_at] = _im[_at + Taps] = re[i] * s + im[i] * c;       // twice, so the window is contiguous
                if (++_at == Taps) _at = 0;
                float a = 0, b = 0;
                for (var k = 0; k < Taps; k++) { a += _re[_at + k] * _h[k]; b += _im[_at + k] * _h[k]; }
                _fi[i] = a; _fq[i] = b;
            }
            _fm.Process(_fi, _fq, _out);
            for (var i = 0; i < n; i++) { _bsum += _out[i] - _box[_bx]; _box[_bx] = _out[i]; if (++_bx == _box.Length) _bx = 0; _out[i] = _bsum / _box.Length; }
            _framer.Process(_out);
        }

        // about 0.7 s of spectrum: the strongest 7 kHz within 15 kHz of the centre, and the centre of gravity of what stands over the noise there
        private void Measure()
        {
            _fill = 0;
            for (var i = 0; i < FftSize; i++) _block[i] *= 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize);
            Fft.Forward(_block);
            for (var i = 0; i < FftSize; i++) _power[(i + FftSize / 2) % FftSize] += _block[i].Real * _block[i].Real + _block[i].Imaginary * _block[i].Imaginary;
            if (++_blocks < FftBlocks) return;
            var bin = _rate / FftSize; int half = (int)(3500 / bin), reach = (int)(15000 / bin), mid = FftSize / 2;
            var band = new double[2 * (reach + half) + 1]; Array.Copy(_power, mid - reach - half, band, 0, band.Length);
            Array.Sort(band); var floor = band[band.Length / 4];
            var best = mid; double top = 0;
            for (var c = mid - reach; c <= mid + reach; c++)
            {
                double s = 0; for (var k = c - half; k <= c + half; k++) s += _power[k];
                if (s > top) { top = s; best = c; }
            }
            if (top > 1.5 * floor * (2 * half + 1))
            {
                double w = 0, wf = 0;
                for (var k = best - half; k <= best + half; k++) { var v = Math.Max(0, _power[k] - floor); w += v; wf += v * (k - mid) * bin; }
                if (w > 0) OffsetHz = wf / w;
            }
            Array.Clear(_power); _blocks = 0;
        }

        private static byte[] Pack(byte[] bits)
        {
            var b = new byte[bits.Length / 8];
            for (var i = 0; i < b.Length * 8; i++) b[i >> 3] |= (byte)(bits[i] << (i & 7));
            return b;
        }

        public static int Crc(ReadOnlySpan<byte> d)
        {
            var c = 0;
            foreach (var x in d) { c ^= x; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; }
            return c;
        }

        /// <summary>The bytes after the sync word (data and CRC); null when the CRC does not fit or the values are not a position.</summary>
        public static GthFrame? Decode(byte[] p)
        {
            if (p.Length < DataBytes + 2 || Crc(p.AsSpan(0, DataBytes)) != (p[DataBytes] | (p[DataBytes + 1] << 8))) return null;
            var serial = (uint)((p[4] << 24) | (p[5] << 16) | (p[6] << 8) | p[7]);
            if (serial == 0) return null;                                       // an empty frame also has a CRC of zero
            double lon = BitConverter.ToSingle(p, 13) * 180.0 / Math.PI, lat = BitConverter.ToSingle(p, 17) * 180.0 / Math.PI;
            if (!(Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180)) return null;
            double vn = BitConverter.ToInt16(p, 25) / 100.0, ve = BitConverter.ToInt16(p, 27) / 100.0;
            var temp = BitConverter.ToInt16(p, 81) / 100.0; var hum = BitConverter.ToInt16(p, 85) / 100.0;
            var press = (p[87] | (p[88] << 8) | (p[89] << 16)) / 100.0;
            var heading = Math.Atan2(ve, vn) * 180.0 / Math.PI; if (heading < 0) heading += 360;
            return new GthFrame
            {
                Serial = "GTH-" + serial.ToString("X8"),
                Sequence = (p[94] << 8) | p[95],
                Hour = p[9] & 0x1F, Minute = p[10] & 0x3F, Second = (p[11] | ((p[10] & 0xC0) << 2)) / 10.0,
                Latitude = lat, Longitude = lon, AltitudeM = BitConverter.ToInt32(p, 21) / 10.0,
                SpeedHorizontal = Math.Sqrt(vn * vn + ve * ve), Heading = heading, SpeedVertical = BitConverter.ToInt16(p, 29) / 100.0,
                // -99 and below is what a failed or absent sensor sends
                TemperatureC = temp > -98 && temp < 70 && temp != 0 ? temp : null,
                HumidityPercent = hum > 0 && hum <= 100 ? hum : null,
                PressureHpa = press > 0 && press < 1200 ? press : null,
            };
        }
    }
}
