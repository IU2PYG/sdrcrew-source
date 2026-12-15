using System;
using SDRCrew.Web.Services.Satellite;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>One report of a Lockheed Martin LMS6 (403 MHz) radiosonde.</summary>
    public sealed class Lms6Frame
    {
        public uint SerialNumber; public string Serial => $"LMS6-{SerialNumber}";
        public int Sequence; public long GpsTowMs; public DateTime TimeUtc;
        public double Latitude, Longitude, AltitudeM, SpeedHorizontal, Heading, SpeedVertical;
        public int ReedSolomonErrors;
    }

    /// <summary>
    /// LMS6 receiver: GFSK 4800 baud, rate 1/2 convolutional code (K=7, polynomials 171 and 133 octal, the second output inverted), blocks of 4 sync bytes 58 F3 3F B8 and a Reed-Solomon
    /// (255,223) CCSDS codeword (bytes in reverse order), carrying 223 byte frames that start with 24 54 00 00 and end in a CRC-16. Layout as in the open description by rs1729 (facts only; code is ours).
    /// </summary>
    public sealed class Lms6Receiver
    {
        public event Action<Lms6Frame>? FrameReceived;
        public long Frames { get; private set; }
        /// <summary>Every 223 byte frame, with whether its CRC is good (diagnostics).</summary>
        public event Action<byte[], bool>? RawFrame;

        private const string RawHeader = "0101011000001000" + "0001110010010111" + "0001101010100111" + "0011110100111110";
        private const int FrameLen = 223, CwLen = 255, CwBits = (CwLen + 1) * 16;
        private readonly FskFramer _framer; private readonly byte[] _hdr = new byte[64];
        private readonly Ccsds.ReedSolomon _rs = new();
        private readonly byte[] _frame = new byte[FrameLen]; private int _frmPos = -1;

        public Lms6Receiver(double sampleRate)
        {
            ulong sync = 0; for (var i = 0; i < 64; i++) { var b = RawHeader[i] == '1' ? 1 : 0; _hdr[i] = (byte)b; sync = (sync << 1) | (ulong)b; }
            _framer = new FskFramer(sampleRate, 4800, sync, 64, CwBits, 8, 6000);
            _framer.Frame += OnBits;
        }

        public void Process(ReadOnlySpan<float> fm) => _framer.Process(fm);

        private static ushort Crc16(byte[] f, int len)
        {
            int rem = 0;
            for (var i = 0; i < len; i++)
            {
                rem ^= f[i] << 8;
                for (var j = 0; j < 8; j++) rem = (rem & 0x8000) != 0 ? ((rem << 1) ^ 0x1021) & 0xFFFF : (rem << 1) & 0xFFFF;
            }
            return (ushort)rem;
        }

        private void OnBits(byte[] raw, bool inverted)
        {
            // soft values for the shared CCSDS Viterbi decoder: its pair is (133, 171 inverted), ours is (171, 133 inverted), so the two symbols swap places and flip
            var total = 64 + raw.Length; var soft = new float[total];
            for (var i = 0; i < total; i++) { var b = i < 64 ? _hdr[i] : raw[i - 64]; soft[i] = b == 1 ? 1f : -1f; }
            var sv = new float[total];
            for (var t = 0; t < total / 2; t++) { sv[2 * t] = -soft[2 * t + 1]; sv[2 * t + 1] = -soft[2 * t]; }
            var bits = Ccsds.Conv.Decode(sv); var nbytes = bits.Length / 8; var bytes = new byte[nbytes];
            for (var i = 0; i < nbytes; i++) { var v = 0; for (var k = 0; k < 8; k++) v |= bits[8 * i + k] << k; bytes[i] = (byte)v; }   // least significant bit first
            if (nbytes < 4 + CwLen || bytes[0] != 0x58 || bytes[1] != 0xF3 || bytes[2] != 0x3F || bytes[3] != 0xB8) return;
            var cw = new byte[CwLen]; for (var j = 0; j < CwLen; j++) cw[CwLen - 1 - j] = bytes[4 + j];
            var errs = _rs.Decode(cw);
            if (errs < 0) { _frmPos = -1; return; }
            var data = new byte[CwLen]; for (var j = 0; j < CwLen; j++) data[j] = cw[CwLen - 1 - j];
            var pos = 0;
            while (pos < FrameLen)
            {
                if (_frmPos < 0)
                {
                    if (pos + 3 < CwLen && data[pos] == 0x24 && data[pos + 1] == 0x54 && data[pos + 2] == 0x00 && (data[pos + 3] == 0x00 || data[pos + 3] == 0x05)) _frmPos = 0;
                    else { pos++; continue; }
                }
                _frame[_frmPos++] = data[pos++];
                if (_frmPos == FrameLen) { _frmPos = -1; Complete(errs); }
            }
        }

        private static uint U32(byte[] f, int at) => (uint)(f[at] << 24 | f[at + 1] << 16 | f[at + 2] << 8 | f[at + 3]);
        private static double V24(byte[] f, int at) { var v = f[at] << 16 | f[at + 1] << 8 | f[at + 2]; if (v > 0x7FFFFF) v -= 0x1000000; return v / 1e3; }

        private void Complete(int rsErrors)
        {
            var f = _frame; var crcOk = Crc16(f, 221) == (f[221] << 8 | f[222]);
            RawFrame?.Invoke((byte[])f.Clone(), crcOk);
            if (!crcOk || f[5] == 0 && f[6] == 0 && f[7] == 0) return;
            const double B60B60 = (1 << 30) / 90.0;
            var r = new Lms6Frame { SerialNumber = U32(f, 4) & 0xFFFFFF, Sequence = f[8] << 8 | f[9], GpsTowMs = U32(f, 10), ReedSolomonErrors = rsErrors };
            r.Latitude = (int)U32(f, 18) / B60B60; r.Longitude = (int)U32(f, 22) / B60B60; r.AltitudeM = (int)U32(f, 26) / 1000.0;
            var ve = V24(f, 30); var vn = V24(f, 33); var vu = V24(f, 36);
            r.SpeedHorizontal = Math.Sqrt(ve * ve + vn * vn); r.SpeedVertical = vu; var hd = Math.Atan2(ve, vn) * 180 / Math.PI; r.Heading = hd < 0 ? hd + 360 : hd;
            if (Math.Abs(r.Latitude) > 90 || Math.Abs(r.Longitude) > 180 || r.AltitudeM < -200 || r.AltitudeM > 60000 || r.GpsTowMs / 1000 >= 7 * 86400) return;
            r.TimeUtc = TowToUtc(r.GpsTowMs);
            Frames++; FrameReceived?.Invoke(r);
        }

        /// <summary>The frame has only the time of the GPS week: the week is taken as the one that puts the time closest to now (leap seconds: 18).</summary>
        private static DateTime TowToUtc(long towMs)
        {
            var epoch = new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc); var nowGps = DateTime.UtcNow.AddSeconds(18);
            var week = (int)Math.Floor((nowGps - epoch).TotalDays / 7);
            DateTime Cand(int w) => epoch.AddDays(7.0 * w).AddMilliseconds(towMs);
            var best = Cand(week); foreach (var w in new[] { week - 1, week + 1 }) if (Math.Abs((Cand(w) - nowGps).TotalSeconds) < Math.Abs((best - nowGps).TotalSeconds)) best = Cand(w);
            return best.AddSeconds(-18);
        }
    }
}
