using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Links whose frames are not CCSDS: NOAA GAC and DSB, GOES-N sensor data (SD) and MDL, INSAT-3D imager. Each follows the SatDump decoder of the same name (GPL-3)
    /// and writes the same frame file.
    /// </summary>
    public static class RawLinks
    {
        private static byte[] Hard(float[] soft)
        {
            var bits = new byte[soft.Length];
            for (var i = 0; i < soft.Length; i++) bits[i] = (byte)(soft[i] > 0 ? 1 : 0);
            return bits;
        }

        private static void NrzM(byte[] bits)
        {
            var last = 0;
            for (var i = 0; i < bits.Length; i++) { var b = bits[i]; bits[i] = (byte)(b ^ last); last = b; }
        }

        /// <summary>Fixed-length frames that start with a sync word of up to 32 bits, either polarity, with a few wrong bits allowed. The sync word stays in the frame.</summary>
        private static List<byte[]> Frames(byte[] bits, int frameBits, uint sync, int syncBits, int errors)
        {
            var o = new List<byte[]>(); var mask = syncBits == 32 ? uint.MaxValue : (1u << syncBits) - 1; uint s = 0;
            for (var i = 0; i < bits.Length; i++)
            {
                s = s << 1 | bits[i];
                if (i < syncBits - 1) continue;
                var wrong = System.Numerics.BitOperations.PopCount((s & mask) ^ sync);
                if (wrong > errors && wrong < syncBits - errors) continue;
                var at = i - syncBits + 1; if (at + frameBits > bits.Length) break;
                var flip = wrong > errors ? 1 : 0;
                var frame = new byte[(frameBits + 7) / 8];
                for (var k = 0; k < frameBits; k++) frame[k >> 3] |= (byte)((bits[at + k] ^ flip) << (7 - (k & 7)));
                o.Add(frame); i = at + frameBits - 1; s = 0;
            }
            return o;
        }

        private static List<CcsdsFrameDecoder.Frame> Wrap(List<byte[]> frames)
        {
            var o = new List<CcsdsFrameDecoder.Frame>(); foreach (var f in frames) o.Add(new CcsdsFrameDecoder.Frame(f, true, 0)); return o;
        }

        // ---- NOAA GAC: 33270-bit minor frames (the same words as HRPT) under a pseudo-noise sequence that starts at bit 60
        public const int GacBits = 33270; public const uint GacSync = 0xA116FD71;

        public static byte[] GacNoise()
        {
            var o = new byte[4159];
            for (var i = 0; i < 4159 * 8 - 60; i++) { var bit = i + 60; o[bit / 8] = (byte)(o[bit / 8] << 1 | (Sequences.Gac[i % 1023] - '0')); }
            return o;
        }

        public static List<CcsdsFrameDecoder.Frame> Gac(float[] soft)
        {
            var frames = Frames(Hard(soft), GacBits, GacSync, 32, 3); var noise = GacNoise();
            foreach (var f in frames) for (var i = 0; i < f.Length; i++) f[i] ^= noise[i];
            return Wrap(frames);
        }

        // ---- NOAA DSB: split phase (two chips a bit), 104-byte frames starting with 0xEDE2
        public static List<CcsdsFrameDecoder.Frame> Dsb(float[] chips)
        {
            // which chip starts a bit: the pairing where the two halves disagree more
            double even = 0, odd = 0;
            for (var i = 0; i + 2 < chips.Length; i += 2) { even += Math.Abs(chips[i] - chips[i + 1]); odd += Math.Abs(chips[i + 1] - chips[i + 2]); }
            var from = even >= odd ? 0 : 1;
            var bits = new byte[Math.Max(0, (chips.Length - from) / 2)];
            for (var i = 0; i < bits.Length; i++) bits[i] = (byte)(chips[from + 2 * i] - chips[from + 2 * i + 1] > 0 ? 1 : 0);
            return Wrap(Frames(bits, 104 * 8, 0xEDE2, 16, 1));
        }

        // ---- GOES-N SD: NRZ-M, 480-bit frames with a 14-bit sync, an XOR sequence
        public static readonly byte[] SdNoise =
        {
            0xad, 0x43, 0xc4, 0x7e, 0x31, 0x6c, 0x28, 0xae, 0xde, 0x63, 0xd0, 0x93, 0x2f, 0x10, 0xf0, 0x07, 0xc2, 0x0e, 0x8c, 0xdf, 0x6b, 0x12, 0xe1, 0x83, 0x27, 0x56, 0xe3, 0x92, 0xa3, 0xb3,
            0xbb, 0xfd, 0x6e, 0x7b, 0x1a, 0xa7, 0x90, 0xb2, 0x37, 0x5e, 0xa5, 0x81, 0x36, 0xd2, 0x06, 0xca, 0xcc, 0x7e, 0x73, 0x5c, 0xb4, 0x05, 0xd3, 0x8a, 0x69, 0x87, 0x04, 0x5f, 0x29, 0x22,
        };
        public const uint SdSync = 0b10101101010000;

        public static List<CcsdsFrameDecoder.Frame> Sd(float[] soft)
        {
            var bits = Hard(soft); NrzM(bits);
            var frames = Frames(bits, 480, SdSync, 14, 1);
            foreach (var f in frames) for (var i = 0; i < 60; i++) f[i] ^= SdNoise[i];
            return Wrap(frames);
        }

        /// <summary>SD frame file to pictures (visible and four infrared channels), following <c>sd_imager_reader</c>.</summary>
        public static List<string> SdImages(string framesFile, string outDir, Action<string>? log = null)
        {
            const int Width = 21072, Quarter = Width / 4;
            var vis = new List<byte[]>(); var ir = new[] { new List<byte[]>(), new List<byte[]>(), new List<byte[]>(), new List<byte[]>() };
            var files = new List<string>(); var scan = new List<ushort[]>(); var last = new ushort[10]; var number = 0; var lines = 0;
            void Save()
            {
                if (lines > 10)
                {
                    Directory.CreateDirectory(outDir); number++;
                    void Write(string name, List<byte[]> rows, int width)
                    {
                        var px = new byte[width * rows.Count]; for (var y = 0; y < rows.Count; y++) Array.Copy(rows[y], 0, px, y * width, width);
                        var path = Path.Combine(outDir, $"sd{number}_{name}.png"); PngWriter.Save(path, px, width, rows.Count); files.Add(path);
                    }
                    Write("vis", vis, Width); for (var c = 0; c < 4; c++) Write($"ir{c + 1}", ir[c], Quarter);
                    log?.Invoke($"GOES SD: immagine {number}, {lines} righe");
                }
                vis.Clear(); foreach (var l in ir) l.Clear(); lines = 0;
            }
            using (var f = File.OpenRead(framesFile))
            {
                var d = new byte[60]; var w = new ushort[48];
                while (f.ReadAtLeast(d, 60, false) == 60)
                {
                    for (var i = 0; i < 48; i++) { var bit = i * 10; var v = 0; for (var k = 0; k < 10; k++, bit++) v = v << 1 | (d[bit >> 3] >> (7 - (bit & 7)) & 1); w[i] = (ushort)v; }
                    var type = w[1] & 31;
                    Array.Copy(last, 1, last, 0, 9); last[9] = (ushort)type;
                    var common = 0; var best = 0;
                    foreach (var a in last) { var n = 0; foreach (var b in last) if (a == b) n++; if (n > best) { best = n; common = a; } }
                    if (common == 16 && lines > 10) Save(); else if (common == 16) { vis.Clear(); foreach (var l in ir) l.Clear(); lines = 0; }
                    if (type == 21 && common == 0)
                    {
                        var shifted = ((w[3] >> 6) & 1) != 0; var x = shifted ? (20917 - 70 + 12 - 3 - 8 - 7 * 4) / 4 : 0;
                        var v = new byte[8][]; for (var i = 0; i < 8; i++) v[i] = new byte[Width];
                        var r = new byte[4][][]; for (var c = 0; c < 4; c++) r[c] = new[] { new byte[Quarter], new byte[Quarter] };
                        foreach (var block in scan)
                        {
                            if (x * 4 + 3 < Width)
                                for (var b = 0; b < 4; b++) { var col = shifted ? x * 4 + 3 - b : x * 4 + b; for (var row = 0; row < 8; row++) v[row][col] = (byte)(block[b * 12 + 9 - row] >> 2); }
                            if (x < Quarter)
                                for (var c = 0; c < 4; c++) { r[c][1][x] = (byte)(255 - (block[c * 12 + 10] >> 2)); r[c][0][x] = (byte)(255 - (block[c * 12 + (c == 3 ? 10 : 11)] >> 2)); }
                            x = Math.Max(0, shifted ? x - 1 : x + 1);
                        }
                        vis.AddRange(v); for (var c = 0; c < 4; c++) ir[c].AddRange(r[c]);
                        lines++; scan.Clear();
                    }
                    if (common == 26) scan.Add((ushort[])w.Clone());
                }
            }
            Save();
            return files;
        }

        // ---- GOES-N MDL: QPSK, 464-byte frames found by correlation in any of the eight arrangements; the bytes are written inverted
        public const uint MdlSync = 0b00010111110101111001100100000u << 3;

        public static List<CcsdsFrameDecoder.Frame> Mdl(float[] soft)
        {
            var best = new List<byte[]>();
            for (var v = 0; v < 8; v++)
            {
                var bits = new byte[soft.Length & ~1];
                for (var i = 0; i < bits.Length; i += 2)
                {
                    float a = soft[i], b = soft[i + 1];
                    if ((v & 4) != 0) (a, b) = (b, a);
                    if ((v & 1) != 0) a = -a;
                    if ((v & 2) != 0) b = -b;
                    bits[i] = (byte)(a > 0 ? 1 : 0); bits[i + 1] = (byte)(b > 0 ? 1 : 0);
                }
                var frames = Frames(bits, 464 * 8, MdlSync >> 3, 29, 2);
                if (frames.Count > best.Count) best = frames;
            }
            foreach (var f in best) for (var i = 0; i < f.Length; i++) f[i] ^= 0xFF;
            return Wrap(best);
        }

        // ---- SPINO: sync 0x2EFC9827, a header with the size in bytes 16-17 (little endian), CRC-16 (XMODEM); written as SatDump does, with a CCSDS marker and the length
        public static List<CcsdsFrameDecoder.Frame> Spino(float[] soft)
        {
            var bits = Hard(soft); var o = new List<CcsdsFrameDecoder.Frame>(); uint s = 0;
            byte Byte(int at) { var v = 0; for (var k = 0; k < 8; k++) v = v << 1 | bits[at + k]; return (byte)v; }
            for (var i = 0; i < bits.Length; i++)
            {
                s = s << 1 | bits[i];
                if (s != 0x2EFC9827) continue;
                var from = i + 1; if (from + 18 * 8 > bits.Length) break;
                var size = Byte(from + 16 * 8) | Byte(from + 17 * 8) << 8; var total = size + 16;
                if (total < 20 || total > 4096 || from + total * 8 > bits.Length) continue;
                var data = new byte[total]; for (var k = 0; k < total; k++) data[k] = Byte(from + 8 * k);
                var crc = 0; for (var k = 0; k < total - 2; k++) { crc ^= data[k] << 8; for (var b = 0; b < 8; b++) crc = (crc & 0x8000) != 0 ? (crc << 1 ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF; }
                if (crc != (data[total - 2] | data[total - 1] << 8)) continue;
                var framed = new byte[6 + total]; framed[0] = 0x1A; framed[1] = 0xCF; framed[2] = 0xFC; framed[3] = 0x1D; framed[4] = (byte)(total >> 8); framed[5] = (byte)total; data.CopyTo(framed, 6);
                o.Add(new CcsdsFrameDecoder.Frame(framed, true, 0));
            }
            return o;
        }

        // ---- Oceansat-2: differential QPSK, 92220-byte frames after a 34-bit sync word, a 2047-bit sequence; the OCM imager inside
        public const int OceansatBytes = 92220; private const ulong OceansatSync = 0b0000000111111011111000010011001101;

        public static byte[] OceansatNoise()
        {
            var o = new byte[OceansatBytes];
            byte Mask(int at) { var v = 0; for (var k = 0; k < 8; k++) v = v << 1 | (Sequences.Oceansat[(int)((at * 8L + k) % 2047)] - '0'); return (byte)v; }
            for (var i = 0; i < OceansatBytes; i++) o[i] = (byte)(0xFF - Mask(i < 59 ? i + 2047 - 59 : i - 59));
            return o;
        }

        public static List<CcsdsFrameDecoder.Frame> Oceansat(float[] soft)
        {
            var best = new List<byte[]>(); var frameBits = OceansatBytes * 8;
            foreach (var swapped in new[] { false, true })       // both ways round, as SatDump does
            {
                var bits = new byte[soft.Length & ~1]; var previous = 0;
                for (var i = 0; i < bits.Length; i += 2)
                {
                    bool a = soft[i] > 0, b = soft[i + 1] > 0; var s = a ? b ? 0 : 3 : b ? 1 : 2;
                    if (swapped) s = s >> 1 | (s & 1) << 1;
                    var d = (s - previous) & 3; previous = s; bits[i] = (byte)(d >> 1); bits[i + 1] = (byte)(d & 1);
                }
                var frames = new List<byte[]>(); ulong shifter = 0;
                for (var i = 0; i < bits.Length; i++)
                {
                    shifter = (shifter << 1 | bits[i]) & 0x3FFFFFFFF;
                    if (System.Numerics.BitOperations.PopCount(shifter ^ OceansatSync) > 2) continue;
                    var from = i - 33; if (from < 0) continue; if (from + frameBits > bits.Length) break;
                    var frame = new byte[OceansatBytes];
                    for (var k = 0; k < frameBits; k++) frame[k >> 3] |= (byte)(bits[from + k] << (7 - (k & 7)));
                    frames.Add(frame); i = from + frameBits - 1; shifter = 0;
                }
                if (frames.Count > best.Count) best = frames;
            }
            var noise = OceansatNoise();
            foreach (var f in best) for (var i = 0; i < f.Length; i++) f[i] ^= noise[i];
            return Wrap(best);
        }

        /// <summary>The eight OCM channels (4072 pixels of 12 bits) from a file of Oceansat-2 frames.</summary>
        public static List<string> OcmImages(string framesFile, string outDir, Action<string>? log = null)
        {
            const int Width = 4072;
            var channels = new MemoryStream[8]; for (var c = 0; c < 8; c++) channels[c] = new MemoryStream();
            var lines = 0;
            using (var f = File.OpenRead(framesFile))
            {
                var d = new byte[OceansatBytes]; var row = new byte[Width];
                while (f.ReadAtLeast(d, OceansatBytes, false) == OceansatBytes)
                {
                    const int Start = 1889 + 964 * 15 + 2;
                    for (var c = 0; c < 8; c++)
                    {
                        for (var x = 0; x < Width; x++)
                        {
                            var v = x * 10 + c; var at = Start + v / 2 * 3;
                            var value = (v & 1) == 0 ? d[at] << 4 | d[at + 1] >> 4 : (d[at + 1] & 15) << 8 | d[at + 2];
                            row[x] = (byte)(value >> 4);
                        }
                        channels[c].Write(row);
                    }
                    lines++;
                }
            }
            var files = new List<string>(); if (lines == 0) return files;
            Directory.CreateDirectory(outDir);
            for (var c = 0; c < 8; c++) { var path = Path.Combine(outDir, $"ocm_{c + 1}.png"); PngWriter.Save(path, channels[c].ToArray(), Width, lines); files.Add(path); }
            log?.Invoke($"OCM: {lines} righe, 8 canali");
            return files;
        }

        // ---- ORBCOMM S band ("STX"): 600-byte frames behind a 24-bit sync word, inverted or not; the bytes go out with their bits reversed, as SatDump does
        public const int StxBytes = 600; private const uint StxSync = 0xA6159F;

        public static List<CcsdsFrameDecoder.Frame> Stx(float[] soft)
        {
            var bits = Hard(soft); var o = new List<byte[]>(); uint s = 0; const int Length = StxBytes * 8;
            for (var i = 0; i < bits.Length; i++)
            {
                s = (s << 1 | bits[i]) & 0xFFFFFF;
                var errors = System.Numerics.BitOperations.PopCount(s ^ StxSync);
                if (errors > 1 && errors < 23) continue;
                var from = i - 23; var invert = errors >= 23 ? 1 : 0;
                if (from < 0 || from + Length > bits.Length) continue;
                var frame = new byte[StxBytes];
                for (var k = 0; k < Length; k++) frame[k >> 3] |= (byte)((bits[from + k] ^ invert) << (k & 7));
                o.Add(frame); i = from + Length - 1; s = 0;
            }
            return Wrap(o);
        }

        // ---- INSAT-3D imager: rate 1/2 code, NRZ-M, 4320000-bit frames (the decoded bits come from the caller)
        public const uint InsatSync = 0x0EB8CEC1; public const int InsatBytes = 540000;

        public static byte[] InsatNoise()
        {
            var o = new byte[InsatBytes];
            for (var i = 0; i < InsatBytes * 8; i++) o[i / 8] = (byte)(o[i / 8] << 1 | (Sequences.Insat[(i + 353) % 1023] - '0'));
            return o;
        }
    }
}
