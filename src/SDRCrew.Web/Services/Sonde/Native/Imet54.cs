using System;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>One report of an InterMet iMet-54 (or iMet-50) radiosonde.</summary>
    public sealed class Imet54Frame
    {
        public string Subtype = "IMET54"; public uint SerialNumber; public string Serial => $"IMET5-{SerialNumber}";
        public int Sequence;                       // seconds since midnight (UTC), as the sonde reports them
        public DateTime TimeUtc; public double TimeOfDaySeconds;
        public double Latitude, Longitude, AltitudeM;
        public double? TemperatureC, HumidityPercent, SensorTemperatureC;
        public ushort Status; public bool CrcOk; public int CorrectedBits;
    }

    /// <summary>
    /// InterMet iMet-54 / iMet-50 receiver: GFSK 4800 baud, 8N1 bytes (start 0, stop 1, most significant bit first), preamble 00 AA ..., sync 24 24 24 24 42,
    /// then 27 blocks of 64 bits, each block interleaved 8x8 and made of eight extended Hamming (8,4) codewords, giving a 108 byte frame.
    /// The field positions and the checks are those of the open description of the frame by rs1729 (the frame layout and the CRC polynomial are facts; the code here is our own).
    /// </summary>
    public sealed class Imet54Receiver
    {
        public event Action<Imet54Frame>? FrameReceived;
        public long Frames { get; private set; }
        /// <summary>Every frame found, after Hamming decoding, before the plausibility checks (diagnostics).</summary>
        public event Action<byte[], int, bool>? RawFrame;       // bytes, corrected bits, errors in the first part

        private const int HeaderBits = 40, FrameBits10 = 2200, FrameBytes = 108, CrcAt = 0x34;
        private readonly FskFramer _framer;

        public Imet54Receiver(double sampleRate)
        {
            // header 00 AA 24 24 as 8N1 bits
            const string hdr = "0000000001" + "0101010101" + "0001001001" + "0001001001";
            ulong sync = 0; foreach (var c in hdr) sync = (sync << 1) | (c == '1' ? 1UL : 0UL);
            _framer = new FskFramer(sampleRate, 4798, sync, HeaderBits, FrameBits10, 4, 6000);
            _framer.Frame += OnBits;
        }

        public void Process(ReadOnlySpan<float> fm) => _framer.Process(fm);

        // extended Hamming (8,4): codeword bytes for the 16 nibbles, and the syndrome columns that point at a single wrong bit
        private static readonly byte[] HamLut = { 0x00, 0x87, 0x99, 0x1E, 0xAA, 0x2D, 0x33, 0xB4, 0x4B, 0xCC, 0xD2, 0x55, 0xE1, 0x66, 0x78, 0xFF };
        private static readonly int[] Syndromes = { 0x9, 0xA, 0xB, 0xC, 0xD, 0xE, 0xF, 0x8 };
        private static readonly int[][] H =
        {
            new[] { 1, 0, 1, 0, 1, 0, 1, 0 }, new[] { 0, 1, 1, 0, 0, 1, 1, 0 }, new[] { 0, 0, 0, 1, 1, 1, 1, 0 }, new[] { 1, 1, 1, 1, 1, 1, 1, 1 },
        };

        /// <summary>Decodes one codeword (bit 0 first); returns 0 = clean, 1 = one bit corrected, 0xF0 = unusable.</summary>
        private static int Hamming(byte[] bits, int at, out int nibble)
        {
            var code = new int[8]; for (var j = 0; j < 8; j++) code[j] = bits[at + j] & 1;
            var syn = 0; for (var i = 0; i < 4; i++) { var s = 0; for (var j = 0; j < 8; j++) s ^= H[i][j] & code[j]; syn |= s << i; }
            var ecc = 0;
            if (syn != 0)
            {
                ecc = -1; for (var j = 0; j < 8; j++) if (syn == Syndromes[j]) { ecc = j + 1; break; }
                if (ecc > 0) code[ecc - 1] ^= 1;
            }
            var b = 0; for (var j = 0; j < 8; j++) b |= code[j] << j;
            nibble = Array.IndexOf(HamLut, (byte)b);
            if (ecc < 0 || nibble < 0) { nibble = 0; return 0xF0; }
            return ecc > 0 ? 1 : 0;
        }

        private static uint CrcOfWords(byte[] f)
        {
            // the CRC-32 (Ethernet polynomial) over the first 52 bytes with every 32 bit word byte-reversed, final XOR 0x63D60875
            var m = new byte[CrcAt]; for (var i = 0; i < CrcAt / 4; i++) for (var j = 0; j < 4; j++) m[4 * i + j] = f[4 * i + 3 - j];
            uint rem = 0;
            foreach (var by in m)
            {
                rem ^= (uint)by << 24;
                for (var j = 0; j < 8; j++) rem = (rem & 0x80000000u) != 0 ? (rem << 1) ^ 0x04C11DB7u : rem << 1;
            }
            return rem ^ 0x63D60875u;
        }

        private static uint U32(byte[] f, int at) => (uint)(f[at] << 24 | f[at + 1] << 16 | f[at + 2] << 8 | f[at + 3]);
        private static int I32(byte[] f, int at) => (int)U32(f, at);
        private static float F32(byte[] f, int at) => BitConverter.Int32BitsToSingle(I32(f, at));

        private void OnBits(byte[] raw, bool inverted)
        {
            // drop the start and stop bit of every 10, skip the 3 remaining header bytes (24 24 42), undo the 8x8 interleave, decode the codewords
            var data = new byte[FrameBits10 * 8 / 10]; var n = 0;
            for (var i = 0; i < FrameBits10; i++) if (i % 10 > 0 && i % 10 < 9) data[n++] = raw[i];
            const int ofs = 24; var len = n - ofs; var blocks = len / 64;
            var de = new byte[blocks * 64];
            for (var b = 0; b < blocks; b++) for (var i = 0; i < 8; i++) for (var j = 0; j < 8; j++) de[64 * b + 8 * j + i] = data[ofs + 64 * b + 8 * i + j];
            var words = blocks * 8; var nib = new int[words]; var errsStd = 0; var corrected = 0; var firstPartBad = false;
            for (var w = 0; w < words; w++)
            {
                var r = Hamming(de, 8 * w, out nib[w]);
                if (r == 1) { corrected++; if (w < 2 * CrcAt) errsStd++; }
                else if (r != 0) { if (w < 2 * CrcAt) firstPartBad = true; }
            }
            var f = new byte[Math.Min(FrameBytes, words / 2)]; for (var j = 0; j < f.Length; j++) f[j] = (byte)(nib[2 * j] << 4 | nib[2 * j + 1]);
            RawFrame?.Invoke(f, corrected, firstPartBad);
            if (firstPartBad || f.Length < 0x2C) return;

            var crcOk = f.Length >= CrcAt + 4 && CrcOfWords(f) == U32(f, CrcAt);
            if (!crcOk && errsStd != 0) return;                      // without a valid CRC the codewords of the first part must all be clean
            var status = (ushort)(f[0x2A] << 8 | f[0x2B]);
            if ((status & 0x30) != 0x30) return;                     // GPS not valid yet

            var r2 = new Imet54Frame { SerialNumber = U32(f, 0), Status = status, CrcOk = crcOk, CorrectedBits = corrected };
            var tms = I32(f, 4);
            if (tms < 0 || tms > 235959999) return;
            var sek = (tms % 100000) / 1e3; var rest = tms / 100000; var min = rest % 100; var hour = rest / 100 % 100;
            if (hour > 23 || min > 59 || sek >= 60) return;
            r2.TimeOfDaySeconds = hour * 3600 + min * 60 + sek; r2.Sequence = (int)(r2.TimeOfDaySeconds + 0.5);
            r2.Latitude = Degrees(I32(f, 8)); r2.Longitude = Degrees(I32(f, 12)); r2.AltitudeM = I32(f, 0x10) / 10.0;
            if (Math.Abs(r2.Latitude) > 90 || Math.Abs(r2.Longitude) > 180 || r2.AltitudeM < -400 || r2.AltitudeM > 60000) return;

            var tRaw = F32(f, 0x1C); var rhRaw = F32(f, 0x20); var trRaw = F32(f, 0x24);
            const int Bad = 0x4E6E6B28;
            double? t = tRaw > -120 && tRaw < 80 && I32(f, 0x1C) != Bad ? tRaw : null;
            double? tr = trRaw > -120 && trRaw < 80 && I32(f, 0x24) != Bad ? trRaw : null;
            double? rh0 = I32(f, 0x20) == Bad ? null : Math.Max(0, Math.Min(100, rhRaw));
            r2.TemperatureC = t; r2.SensorTemperatureC = tr;
            if (t != null && tr != null && rh0 != null) r2.HumidityPercent = Math.Max(0, Math.Min(100, rh0.Value * SatPressure(tr.Value) / SatPressure(t.Value)));
            // an iMet-50 has no PTU and fills the rest of the frame with zeros
            var sum = 0; for (var i = 0x2C; i < 0x52 && i < f.Length; i++) sum += f[i];
            if (sum == 0 && (status & 0xF0F) == 0 && t == null && tr == null && rh0 == null) r2.Subtype = "IMET50";

            var utc = DateTime.UtcNow; var day = new DateTime(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc);
            var tod = day.AddSeconds(r2.TimeOfDaySeconds); if (tod - utc > TimeSpan.FromHours(12)) tod = tod.AddDays(-1); else if (utc - tod > TimeSpan.FromHours(12)) tod = tod.AddDays(1);
            r2.TimeUtc = tod;
            Frames++; FrameReceived?.Invoke(r2);
        }

        /// <summary>Latitude/longitude are sent as degrees and decimal minutes in one integer (dd.mmmmmm scaled by 1e6, the fraction being minutes/100).</summary>
        private static double Degrees(int v) { var d = (int)(v / 1e6); return d + (v / 1e6 - d) * 100.0 / 60.0; }

        /// <summary>Water vapour saturation pressure (Hyland and Wexler), Pa.</summary>
        private static double SatPressure(double c)
        {
            var t = c + 273.15;
            return Math.Exp(-5800.2206 / t + 1.3914993 + 6.5459673 * Math.Log(t) - 4.8640239e-2 * t + 4.1764768e-5 * t * t - 1.4452093e-8 * t * t * t);
        }
    }
}
