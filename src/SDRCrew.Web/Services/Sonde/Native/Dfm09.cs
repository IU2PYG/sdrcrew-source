using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>What the DFM sonde has told so far (a position needs several frames: each carries one measurement sub-frame and two GPS sub-frames).</summary>
    public sealed class DfmFrame
    {
        public string Serial = ""; public int Sequence;
        public double? Latitude, Longitude, AltitudeM, Speed, Heading, Climb, TemperatureC;
        public DateTime? TimeUtc; public int HammingCorrections;
        public bool HasPosition => Latitude.HasValue && Longitude.HasValue && AltitudeM.HasValue;
    }

    /// <summary>
    /// Graw DFM-06/09/17 receiver (GFSK 2500 baud, Manchester coded, frames of 560 raw bits that start with the word 9A995A55 = 45CF after decoding, interleaved 7x8 and 13x8, extended Hamming (8,4)).
    /// Frame layout and field formats follow the open description in sondedump (MIT licence, Copyright 2023 dbdexter-dev).
    /// </summary>
    public sealed class Dfm09Receiver
    {
        public event Action<DfmFrame>? FrameReceived;
        public long Frames { get; private set; }

        private const int RawBits = 560, SyncBits = 32;
        private readonly FskFramer _framer;
        private readonly uint[] _calib = new uint[16];
        private int _serialChannel; private ulong _rawSerial; private string _serial = "";
        private double? _lat, _lon, _alt, _speed, _heading, _climb, _temp; private int _seq, _year, _month, _day, _hour, _minute; private double _seconds; private bool _hasDate;

        public Dfm09Receiver(double sampleRate)
        {
            _framer = new FskFramer(sampleRate, 2500, 0x9A995A55UL, SyncBits, RawBits - SyncBits, 3, 2500);
            _framer.Frame += OnBits;
        }

        public void Process(ReadOnlySpan<float> fm) => _framer.Process(fm);

        private static int Parity(int x) { var r = 0; while (x != 0) { x &= x - 1; r++; } return r & 1; }

        private static int Hamming(byte[] data, int start, int len)
        {
            var masks = new[] { 0xAA, 0x66, 0x1E, 0xFF }; var errs = 0;
            for (var i = start; i < start + len; i++)
            {
                var pos = 0; for (var j = 0; j < 4; j++) pos += (1 << j) * Parity(data[i] & masks[j]);
                if (pos > 7) return -1;
                if (pos != 0) { errs++; data[i] ^= (byte)(1 << (8 - pos)); }
            }
            return errs;
        }

        private void OnBits(byte[] raw, bool inverted)
        {
            // Manchester: the second bit of each pair is the data bit; 264 bits = 33 bytes after the two sync bytes
            var dec = new byte[2 + 33]; dec[0] = 0x45; dec[1] = 0xCF;
            for (var i = 0; i < 264; i++) { var bit = raw[2 * i + 1]; dec[2 + i / 8] = (byte)((dec[2 + i / 8] << 1) | bit); }
            // deinterleave: 7 bytes of measurements, 26 of GPS
            var f = new byte[35]; f[0] = dec[0]; f[1] = dec[1];
            Deinterleave(dec, 2, f, 2, 7, 7); Deinterleave(dec, 9, f, 9, 26, 13);
            var e1 = Hamming(f, 2, 7); var e2 = Hamming(f, 9, 26);
            if (e1 < 0 || e2 < 0 || e1 + e2 > 8) return;
            // take the high nibble of each byte pair: 3 data bytes of the measurement sub-frame, 6 of each GPS sub-frame
            var ptuType = f[2] >> 4; var ptu = new byte[3]; for (var i = 0; i < 3; i++) ptu[i] = (byte)((f[2 + 1 + 2 * i] & 0xF0) | (f[2 + 2 + 2 * i] >> 4));
            var gpsType0 = f[9 + 12] >> 4; var g0 = new byte[6]; for (var i = 0; i < 6; i++) g0[i] = (byte)((f[9 + 2 * i] & 0xF0) | (f[9 + 2 * i + 1] >> 4));
            var gpsType1 = f[9 + 25] >> 4; var g1 = new byte[6]; for (var i = 0; i < 6; i++) g1[i] = (byte)((f[9 + 13 + 2 * i] & 0xF0) | (f[9 + 13 + 2 * i + 1] >> 4));
            if (ptuType == 0 && ptu.All0() && gpsType0 == 0 && g0.All0() && g1.All0()) return;
            var any = false;
            Ptu(ptuType, ptu); any |= Gps(gpsType0, g0) | Gps(gpsType1, g1);
            if (!any) return;
            var fr = new DfmFrame
            {
                Serial = _serial, Sequence = _seq, Latitude = _lat, Longitude = _lon, AltitudeM = _alt, Speed = _speed, Heading = _heading, Climb = _climb, TemperatureC = _temp, HammingCorrections = e1 + e2,
                TimeUtc = _hasDate ? SafeTime() : null,
            };
            Frames++; FrameReceived?.Invoke(fr);
        }

        private static void Deinterleave(byte[] src, int srcAt, byte[] dst, int dstAt, int len, int ways)
        {
            var tmp = new byte[len];
            for (var i = 0; i < len; i++) for (var j = 0; j < 8; j++)
            {
                var idx = (i * 8 + j) % ways + (i - i % ways);
                if (idx >= len) continue;
                tmp[idx] = (byte)((tmp[idx] << 1) | ((src[srcAt + i] >> (7 - j)) & 1));
            }
            Array.Copy(tmp, 0, dst, dstAt, len);
        }

        private static uint Merge(byte[] d, int at, int bytes) { uint v = 0; for (var i = 0; i < bytes; i++) v = (v << 8) | d[at + i]; return v; }

        private void Ptu(int type, byte[] d)
        {
            var ch = Merge(d, 0, 3);
            if (type < 16) _calib[type] = ch;
            if ((ch & 0xFFFF) == 0) _serialChannel = type + 1;
            if (type == 0)
            {
                double Raw(uint v) => (v & 0xFFFFF) / (double)(1 << (int)(v >> 20));
                uint rawT = _calib[0], r1 = _calib[3], r2 = _calib[4];
                if (rawT != 0 && r1 != 0 && r2 != 0)
                {
                    var g = Raw(r2) / 220e3; var r = (Raw(rawT) - Raw(r1)) / g;
                    if (r > 0) _temp = 1.0 / (1 / (25 + 273.15) + 1 / 3260.0 * Math.Log(r / 5.0e3)) - 273.15;
                }
            }
            else if (type == _serialChannel && type != 1)
            {
                if (type == 6) _serial = "D" + ch.ToString("X6");
                else
                {
                    var idx = 3 - (int)(ch & 0xF); var shard = (ch >> 4) & 0xFFFF;
                    if (idx >= 0 && idx < 4)
                    {
                        _rawSerial &= ~(0xFFFFUL << (16 * idx)); _rawSerial |= (ulong)shard << (16 * idx);
                        if ((ch & 0xF) == 0) { var s = _rawSerial; while (s != 0 && (s & 0xFFFF) == 0) s >>= 16; _serial = "D" + s.ToString("00000000"); }
                    }
                }
            }
        }

        private bool Gps(int type, byte[] d)
        {
            switch (type)
            {
                case 0: _seq = d[3]; return false;
                case 1: _seconds = Merge(d, 4, 2) / 1000.0; return false;
                case 2: _lat = (int)Merge(d, 0, 4) / 1e7; _speed = Merge(d, 4, 2) / 100.0; return false;
                case 3: _lon = (int)Merge(d, 0, 4) / 1e7; _heading = Merge(d, 4, 2) / 100.0; return false;
                case 4: _alt = (int)Merge(d, 0, 4) / 100.0; _climb = (short)Merge(d, 4, 2) / 100.0; return true;
                case 8:
                    var raw = Merge(d, 0, 4);
                    _year = (int)((raw >> 20) & 0xFFF); _month = (int)((raw >> 16) & 0xF); _day = (int)((raw >> 11) & 0x1F); _hour = (int)((raw >> 6) & 0x1F); _minute = (int)(raw & 0x3F); _hasDate = true; return false;
                default: return false;
            }
        }

        private DateTime? SafeTime()
        {
            try { return new DateTime(_year, _month, _day, _hour, _minute, 0, DateTimeKind.Utc).AddSeconds(_seconds); } catch { return null; }
        }
    }

    internal static class ByteExt { public static bool All0(this byte[] b) { foreach (var x in b) if (x != 0) return false; return true; } }
}
