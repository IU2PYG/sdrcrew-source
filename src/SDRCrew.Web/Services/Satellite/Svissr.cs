using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// FengYun-2 S-VISSR (1687.5 MHz, BPSK 660 kbaud, no error correction): NRZ-M, a sync word taken from a pseudo-noise sequence, frames of 44356 bytes with one
    /// image line each (four infrared lines and four visible ones). Follows SatDump's <c>fengyun_svissr_decoder</c> and <c>svissr_reader</c> (GPL-3).
    /// </summary>
    public static class Svissr
    {
        public const int FrameBytes = 44356, FrameBits = FrameBytes * 8;
        public const ulong Sync = 0b0100101110111011101110011001100110010101010101010111111111111111;
        private const int IrWidth = 2291, VisWidth = 9160, Lines = 2501;

        public static byte[] RandomTable()
        {
            var table = new byte[FrameBytes]; var reg = 0b011001110011111; var v = 0;
            for (var i = 0; i < 10000 + FrameBits; i++)
            {
                var bit = ((reg >> 14) ^ (reg >> 13)) & 1; reg = ((reg << 1) | bit) & 0x7FFF;
                if (i < 10000) continue;
                v = (v << 1 | bit) & 0xFF;
                if ((i - 10000) % 8 == 7) table[(i - 10000) / 8] = (byte)v;
            }
            return table;
        }

        /// <summary>The frames of one piece of soft symbols.</summary>
        public static List<CcsdsFrameDecoder.Frame> Decode(float[] soft)
        {
            var bits = new byte[soft.Length]; var last = 0;
            for (var i = 0; i < soft.Length; i++) { var b = soft[i] > 0 ? 1 : 0; bits[i] = (byte)(b ^ last); last = b; }
            var o = new List<CcsdsFrameDecoder.Frame>(); var table = RandomTable(); ulong shifter = 0;
            for (var i = 0; i < bits.Length; i++)
            {
                shifter = shifter << 1 | bits[i];
                if (i < 63 || System.Numerics.BitOperations.PopCount(shifter ^ Sync) > 6) continue;
                if (i + 1 + FrameBits > bits.Length) break;
                var frame = new byte[FrameBytes];
                for (var k = 0; k < FrameBits; k++) frame[k >> 3] |= (byte)(bits[i + 1 + k] << (7 - (k & 7)));
                for (var k = 0; k < FrameBytes; k++) frame[k] = (byte)((k & 1) != 0 ? 0xFF - (table[k] ^ frame[k]) : table[k] ^ frame[k]);
                o.Add(new CcsdsFrameDecoder.Frame(frame, true, 0));
                i += FrameBits; shifter = 0;
            }
            return o;
        }

        public static int Line(ReadOnlySpan<byte> frame) => frame[67] << 8 | frame[68];

        // The documentation sector repeats 25 groups of 2097 bytes (byte 193 numbers them); together they carry, among other things,
        // the calibration block of 25 x 1024 bytes: 64 albedo values for the visible counts and 1024 temperatures for each infrared channel.
        private const int GroupStart = 196, CalibrationOffset = 894, CalibrationBytes = 1024, Groups = 25;

        public sealed class Calibration
        {
            private readonly int[][] _ones = new int[Groups][];
            private readonly int[] _copies = new int[Groups];

            public void Push(ReadOnlySpan<byte> frame)
            {
                var g = frame[193] & 0x1F;
                if (g >= Groups) return;
                var ones = _ones[g] ??= new int[CalibrationBytes * 8];
                var block = frame.Slice(GroupStart + CalibrationOffset, CalibrationBytes);
                for (var i = 0; i < ones.Length; i++) ones[i] += block[i >> 3] >> (7 - (i & 7)) & 1;
                _copies[g]++;
            }

            /// <summary>Albedo of the 64 visible counts and brightness temperature (K) of the 1024 counts of IR1 to IR4; null when a group never arrived or the values are not plausible.</summary>
            public (float[] Visible, float[][] Kelvin)? Tables()
            {
                var block = new byte[Groups * CalibrationBytes];
                for (var g = 0; g < Groups; g++)
                {
                    if (_copies[g] == 0) return null;
                    for (var i = 0; i < CalibrationBytes * 8; i++)
                        if (_ones[g][i] * 2 > _copies[g]) block[g * CalibrationBytes + (i >> 3)] |= (byte)(0x80 >> (i & 7));
                }
                uint Word(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(at));
                var visible = new float[64];
                for (var i = 0; i < 64; i++) visible[i] = Word(256 + i * 4) * 1e-8f;
                var kelvin = new float[4][]; var plausible = 0;
                for (var c = 0; c < 4; c++)
                {
                    kelvin[c] = new float[1024];
                    for (var i = 0; i < 1024; i++)
                    {
                        kelvin[c][i] = Word(1280 + 4096 * c + i * 4) * 1e-3f;
                        if (kelvin[c][i] is > 100 and < 400) plausible++;
                    }
                }
                return plausible > 2048 ? (visible, kelvin) : null;
            }
        }

        /// <summary>A file of frames to pictures: four infrared channels (2291 wide) and the visible one (9160 wide).</summary>
        public static List<string> Images(string framesFile, string outDir, Action<string>? log = null)
        {
            var ir = new byte[4][]; for (var c = 0; c < 4; c++) ir[c] = new byte[IrWidth * Lines];
            var vis = new byte[VisWidth * Lines * 4]; var ir4 = new ushort[IrWidth * Lines]; var calibration = new Calibration(); var got = new bool[Lines]; var top = -1; var count = 0;
            using (var f = File.OpenRead(framesFile))
            {
                var d = new byte[FrameBytes];
                while (f.ReadAtLeast(d, FrameBytes, false) == FrameBytes)
                {
                    calibration.Push(d);
                    var line = Line(d); if (line >= Lines) continue;
                    for (var c = 0; c < 3; c++) { var at = 2551 * (c + 1) + 2; for (var i = 0; i < IrWidth; i++) ir[c][line * IrWidth + i] = (byte)(255 - d[at + i]); }
                    var pos = (20408 * 4 + 57060 * 4 + 6662 * 3) / 8 + 2;
                    for (var i = 0; i < IrWidth; i++) { var v = Value(d, pos, 2, i, 10); ir4[line * IrWidth + i] = (ushort)v; ir[3][line * IrWidth + i] = (byte)Math.Min(255, (1024 - v) >> 2); }
                    for (var run = 0; run < 4; run++)
                    {
                        var at = (20408 * 4 + 57060 * run) / 8 + (run % 2 == 0 ? -1 : 0) + 3; var shift = run % 2 == 0 ? 8 : 4;
                        for (var i = 0; i < VisWidth; i++) vis[(line * 4 + run) * VisWidth + i] = (byte)(Value(d, at, shift, i, 6) << 2);
                    }
                    got[line] = true; top = Math.Max(top, line); count++;
                }
            }
            var files = new List<string>(); if (top < 0) return files;
            Directory.CreateDirectory(outDir);
            var h = top + 1;
            for (var c = 0; c < 4; c++)
            {
                var path = Path.Combine(outDir, $"fy2_ir{c + 1}.png"); PngWriter.Save(path, ir[c].AsSpan(0, IrWidth * h).ToArray(), IrWidth, h); files.Add(path);
            }
            var visible = Path.Combine(outDir, "fy2_vis.png"); PngWriter.Save(visible, vis.AsSpan(0, VisWidth * h * 4).ToArray(), VisWidth, h * 4); files.Add(visible);
            if (calibration.Tables() is var (albedo, kelvin))
            {
                // the tables are indexed by the level as received (10 bits; 8-bit channels are its upper bits)
                var t = new double[IrWidth * h];
                for (var c = 0; c < 4; c++)
                {
                    for (var y = 0; y < h; y++)
                        for (var x = 0; x < IrWidth; x++)
                        {
                            var at = y * IrWidth + x;
                            var k = got[y] ? kelvin[c][c < 3 ? (255 - ir[c][at]) << 2 : ir4[at]] : 0;
                            t[at] = k is > 100 and < 400 ? k : double.NaN;
                        }
                    ProductOutput.Temperature(outDir, $"fy2_ir{c + 1}", t, IrWidth, h, files);
                }
                var a = new byte[VisWidth * h * 4];
                for (var i = 0; i < a.Length; i++) a[i] = (byte)Math.Clamp((int)(albedo[vis[i] >> 2] * 255), 0, 255);
                var albedoPath = Path.Combine(outDir, "fy2_vis_albedo.png"); PngWriter.Save(albedoPath, a, VisWidth, h * 4); files.Add(albedoPath);
            }
            log?.Invoke($"S-VISSR: {count} righe, {files.Count} immagini");
            return files;
        }

        /// <summary>The i-th value of <paramref name="width"/> bits, in the stream that starts <paramref name="shift"/> bits after byte <paramref name="at"/>.</summary>
        private static int Value(byte[] d, int at, int shift, int i, int width)
        {
            var bit = at * 8 + shift + i * width; var v = 0;
            for (var k = 0; k < width; k++, bit++) v = v << 1 | (bit >> 3 < d.Length ? d[bit >> 3] >> (7 - (bit & 7)) & 1 : 0);
            return v;
        }
    }
}
