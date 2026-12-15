using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The recorder dumps of the Meteor-M satellites in X band (MTVZA-GY radiometer and KMSS MSU-100 cameras): from the soft symbols to the instrument frames and their
    /// pictures. Ported from SatDump's meteor plugin (GPL-3).
    /// </summary>
    public static class MeteorXBand
    {
        public enum Mode { Mtvza, KmssBpsk, KmssQpsk }

        public const int KmssFrame = 60160, MtvzaFrame = 380;
        private static readonly ulong[] KmssBpskSync = { 0xAF5FFF50AA5AA0, 0xAE5EEC61BB7982, 0xAB5BB394EED628 };
        private static readonly ulong[] KmssQpskSync = { 0x3DCD25621E46B8, 0x3FCF0FC03CCC30, 0x3ECE1A912D8974 };

        /// <summary>A frame after a sync word, bit by bit; a new sync word inside a frame ends it (filled with zeros).</summary>
        public sealed class SyncFramer
        {
            private readonly ulong _sync, _mask; private readonly int _syncBits; private readonly byte[] _frame;
            private ulong _shift; private int _at = -1;
            public SyncFramer(ulong sync, int syncBits, int frameBits) { _sync = sync; _syncBits = syncBits; _mask = (1UL << syncBits) - 1; _frame = new byte[frameBits / 8]; }

            private void Push(int bit) { if (bit != 0) _frame[_at >> 3] |= (byte)(0x80 >> (_at & 7)); _at++; }

            public void Feed(ReadOnlySpan<byte> data, List<byte[]> output)
            {
                foreach (var b in data)
                    for (var i = 7; i >= 0; i--)
                    {
                        var bit = b >> i & 1; _shift = (_shift << 1 | (uint)bit) & _mask;
                        if (_at >= 0)
                        {
                            Push(bit);
                            if (_at == _frame.Length * 8) { output.Add((byte[])_frame.Clone()); _at = -1; }
                        }
                        if (_shift != _sync) continue;
                        if (_at >= 0) output.Add((byte[])_frame.Clone());
                        Array.Clear(_frame); _at = 0;
                        for (var k = _syncBits - 1; k >= 0; k--) Push((int)(_sync >> k & 1));
                    }
            }
        }

        /// <summary>The outer frames of the recorder link, searched bit by bit.</summary>
        private sealed class Outer
        {
            private readonly Mode _mode; private readonly int _bits; private readonly List<byte> _data = new(); private bool _synced;
            public Outer(Mode mode) { _mode = mode; _bits = mode == Mode.Mtvza ? 3072 : mode == Mode.KmssBpsk ? 12288 : 24576; }

            private int Byte(int at) { var v = 0; for (var k = 0; k < 8; k++) v = v << 1 | _data[at + k]; return v; }
            private static int Off(int a, int b) => System.Numerics.BitOperations.PopCount((uint)(a ^ b));

            private bool Match(int p)
            {
                if (_mode == Mode.Mtvza)
                {
                    var n = (Byte(p) == 0xB3 ? 1 : 0) + (Byte(p + 384) == 0xE3 ? 1 : 0) + (Byte(p + 768) == 0x75 ? 1 : 0);
                    var zero = _data[p + 1928] == 0; for (var k = 0; k < 7; k++) zero &= _data[p + 1920 + k] == 0;
                    n += zero ? 1 : 0;
                    return n >= (_synced ? 4 : 3);
                }
                int s1, s2 = 0;
                if (_mode == Mode.KmssBpsk)
                {
                    s1 = Off(Byte(p), 0x00) + Off(Byte(p + 8), 0x35); if (s1 >= (_synced ? 6 : 1)) return false;
                    for (var k = 382; k < 386; k++) s2 += Off(Byte(p + 8 * k), 0);
                }
                else
                {
                    int High(int at) => (Byte(p + 8 * at) >> 4) << 4 | Byte(p + 8 * (at + 1)) >> 4;
                    s1 = Off(High(4), 0x00) + Off(High(6), 0x53); if (s1 >= (_synced ? 6 : 1)) return false;
                    for (var k = 192; k < 200; k += 2) s2 += Off(High(k), 0);
                }
                return s2 < (_synced ? 8 : 3);
            }

            public void Feed(byte[] bits, int count, List<byte[]> output)
            {
                for (var i = 0; i < count; i++) _data.Add(bits[i]);
                var p = 0;
                while (p + _bits <= _data.Count)
                {
                    if (!Match(p)) { _synced = false; p++; continue; }
                    var frame = new byte[_bits / 8];
                    for (var k = 0; k < _bits; k++) frame[k >> 3] |= (byte)(_data[p + k] << (7 - (k & 7)));
                    output.Add(frame); _synced = true; p += _bits;
                }
                _data.RemoveRange(0, p);
            }
        }

        private static void Channels(byte[] frame, byte[][] o)
        {
            for (var n = 0; n < 4; n++)
                for (var c = 0; c < KmssFrame / 4; c++)
                {
                    var v = 0;
                    for (var k = 0; k < 4; k++) v = v << 2 | (frame[c * 4 + k] >> (7 - n) & 1) << 1 | frame[c * 4 + k] >> (3 - n) & 1;
                    o[n][c] = (byte)v;
                }
        }

        private static void Right(byte[] a) { Array.Copy(a, 0, a, 1, a.Length - 1); }
        private static void Left(byte[] a) { Array.Copy(a, 1, a, 0, a.Length - 1); }

        /// <summary>Reads soft symbols (signed bytes) and writes the instrument frames; returns how many frames were found.</summary>
        public static int Decode(string softFile, string outFile, Mode mode, Action<string>? progress = null)
        {
            using var f = File.OpenRead(softFile); using var o = File.Create(outFile);
            var found = 0;
            var buffer = new byte[1 << 17]; var channels = new[] { new byte[KmssFrame / 4], new byte[KmssFrame / 4], new byte[KmssFrame / 4], new byte[KmssFrame / 4] };
            var branches = mode == Mode.KmssQpsk ? 2 : 1;
            var outer = new Outer[branches]; var inner = new SyncFramer[branches][];
            for (var b = 0; b < branches; b++)
            {
                outer[b] = new Outer(mode);
                if (mode == Mode.Mtvza) inner[b] = new[] { new SyncFramer(0x38FB456A, 32, 3040) };
                else
                {
                    var sync = mode == Mode.KmssBpsk ? KmssBpskSync : KmssQpskSync;
                    inner[b] = new[] { new SyncFramer(sync[0], 56, 481280), new SyncFramer(sync[1], 56, 481280), new SyncFramer(sync[2], 56, 481280) };
                }
            }
            var last = 0; var previous = 0; var bits = new[] { new byte[buffer.Length], new byte[buffer.Length] };
            var outerFrames = new List<byte[]>(); var frames = new List<byte[]>(); var payload = new List<byte>();
            int n;
            while ((n = f.ReadAtLeast(buffer, buffer.Length, false)) > 1)
            {
                var count = n;
                if (mode != Mode.KmssQpsk)
                {
                    for (var i = 0; i < n; i++) { var bit = (sbyte)buffer[i] > 0 ? 1 : 0; bits[0][i] = (byte)(bit ^ last); last = bit; }     // NRZ-M
                }
                else
                {
                    count = n & ~1;
                    for (var i = 0; i < count; i += 2)
                    {
                        var s = ((sbyte)buffer[i] >= 0 ? 2 : 0) | ((sbyte)buffer[i + 1] >= 0 ? 1 : 0);
                        var d = previous ^ s; var ou = ((s >> 1) ^ (s & 1)) == 1 ? (d & 1) << 1 | d >> 1 : d; previous = s;
                        bits[0][i] = (byte)(ou >> 1); bits[0][i + 1] = (byte)(1 - (ou & 1));
                        bits[1][i + 1] = (byte)(1 - (ou >> 1)); bits[1][i] = (byte)(ou & 1);
                    }
                }
                for (var b = 0; b < branches; b++)
                {
                    outerFrames.Clear(); outer[b].Feed(bits[b], count, outerFrames);
                    payload.Clear();
                    foreach (var x in outerFrames)
                    {
                        if (mode == Mode.Mtvza) for (var k = 0; k < 8; k++) payload.AddRange(x.AsSpan(2 + 48 * k, 46).ToArray());
                        else if (mode == Mode.KmssBpsk) for (var k = 0; k < 8; k++) payload.AddRange(x.AsSpan(2 + 192 * k, 188).ToArray());
                        else
                        {
                            var half = new byte[2][] { new byte[1536], new byte[1536] };
                            for (var k = 0; k < 1536; k++) { half[0][k] = (byte)((x[2 * k] & 0xF0) | x[2 * k + 1] >> 4); half[1][k] = (byte)((x[2 * k] & 15) << 4 | (x[2 * k + 1] & 15)); }
                            var y = new byte[3072];
                            for (var c = 0; c < 384; c++) { Array.Copy(half[0], c * 4, y, c * 8, 4); Array.Copy(half[1], c * 4, y, c * 8 + 4, 4); }
                            for (var k = 0; k < 16; k++) payload.AddRange(y.AsSpan(192 * k + 4, 188).ToArray());
                        }
                    }
                    if (payload.Count == 0) continue;
                    var data = payload.ToArray();
                    if (mode != Mode.KmssBpsk) { var x = mode == Mode.Mtvza ? (byte)0xAA : (byte)0xF0; for (var k = 0; k < data.Length; k++) data[k] ^= x; }
                    for (var type = 0; type < inner[b].Length; type++)
                    {
                        frames.Clear(); inner[b][type].Feed(data, frames);
                        foreach (var frame in frames)
                        {
                            found++;
                            if (mode == Mode.Mtvza) { o.Write(frame); continue; }
                            if (mode == Mode.KmssBpsk)
                            {
                                for (var k = 0; k < frame.Length; k++) frame[k] ^= 0xF0;
                                Channels(frame, channels);
                                if (type == 1) { Right(channels[2]); Right(channels[3]); }
                                if (type == 2) { Right(channels[0]); Right(channels[1]); }
                                foreach (var c in channels) o.Write(c);
                            }
                            else
                            {
                                Array.Copy(frame, 0, frame, 4, frame.Length - 4);
                                Channels(frame, channels);
                                if (type == 0) { Left(channels[1]); Left(channels[3]); }
                                if (type == 1) foreach (var c in channels) Left(c);
                                if (type == 2) { Left(channels[0]); Left(channels[2]); }
                                o.Write(channels[0]); o.Write(channels[2]); o.Write(channels[1]); o.Write(channels[3]);
                            }
                        }
                    }
                }
                progress?.Invoke($"Meteor-M {100.0 * f.Position / Math.Max(1, f.Length):0}%, {found} frames");
            }
            return found;
        }

        /// <summary>The 46 channels of MTVZA-GY (200 pixels a line).</summary>
        public static List<string> MtvzaImages(string framesFile, string outDir, Action<string>? log = null)
        {
            var channels = new List<ushort[]>[46]; var line = new ushort[46][];
            for (var c = 0; c < 46; c++) { channels[c] = new(); line[c] = new ushort[200]; }
            using (var f = File.OpenRead(framesFile))
            {
                var d = new byte[MtvzaFrame];
                while (f.ReadAtLeast(d, d.Length, false) == d.Length)
                {
                    var counter = d[4];
                    if (counter is > 0 and < 51)
                        for (var c = 0; c < 46; c++)
                            for (var p = 0; p < 4; p++) { var at = 10 + p * 92 + c * 2; line[c][(counter - 1) * 4 + p] = (ushort)(d[at] << 8 | d[at + 1]); }
                    if (counter == 51) for (var c = 0; c < 46; c++) { channels[c].Add(line[c]); line[c] = new ushort[200]; }
                }
            }
            var files = new List<string>(); var lines = channels[0].Count; if (lines == 0) return files;
            Directory.CreateDirectory(outDir);
            for (var c = 0; c < 46; c++)
            {
                int low = ushort.MaxValue, high = 0;
                foreach (var row in channels[c]) foreach (var v in row) { if (v < low) low = v; if (v > high) high = v; }
                var pixels = new byte[200 * lines]; var scale = high > low ? 255.0 / (high - low) : 0;
                for (var y = 0; y < lines; y++) for (var x = 0; x < 200; x++) pixels[y * 200 + x] = (byte)((channels[c][y][x] - low) * scale);
                var path = Path.Combine(outDir, $"mtvza_{c + 1}.png"); PngWriter.Save(path, pixels, 200, lines); files.Add(path);
            }
            log?.Invoke($"MTVZA: {lines} righe, 46 canali");
            return files;
        }

        /// <summary>The two KMSS MSU-100 cameras, three channels each, 8000 pixels a line (10 bits).</summary>
        public static List<string> KmssImages(string framesFile, string outDir, Action<string>? log = null)
        {
            var pictures = new MemoryStream[6]; for (var i = 0; i < 6; i++) pictures[i] = new MemoryStream();
            var lines = 0;
            using (var f = File.OpenRead(framesFile))
            {
                var d = new byte[KmssFrame]; var rows = new byte[3][] { new byte[8000], new byte[8000], new byte[8000] };
                static int Word(byte[] d, int at, int index)
                {
                    var bit = (long)index * 10; var p = at + (int)(bit >> 3); var s = (int)(bit & 7);
                    return ((d[p] << 8 | d[p + 1]) >> (6 - s)) & 1023;
                }
                while (f.ReadAtLeast(d, d.Length, false) == d.Length)
                {
                    for (var camera = 0; camera < 2; camera++)
                    {
                        var a = camera * 2 * 15040 + 40; var b = a + 15040;
                        for (var x = 0; x < 4000; x++)
                        {
                            rows[0][2 * x] = (byte)(Word(d, a, 3 * x) >> 2); rows[0][2 * x + 1] = (byte)(Word(d, b, 3 * x + 1) >> 2);
                            rows[1][2 * x] = (byte)(Word(d, a, 3 * x + 1) >> 2); rows[1][2 * x + 1] = (byte)(Word(d, b, 3 * x + 2) >> 2);
                            rows[2][2 * x] = (byte)(Word(d, b, 3 * x) >> 2); rows[2][2 * x + 1] = (byte)(Word(d, a, 3 * x + 2) >> 2);
                        }
                        for (var c = 0; c < 3; c++) pictures[camera * 3 + c].Write(rows[c]);
                    }
                    lines++;
                }
            }
            var files = new List<string>(); if (lines == 0) return files;
            Directory.CreateDirectory(outDir);
            for (var i = 0; i < 6; i++)
            {
                var path = Path.Combine(outDir, $"msu100_{i / 3 + 1}_{i % 3 + 1}.png"); PngWriter.Save(path, pictures[i].ToArray(), 8000, lines); files.Add(path);
            }
            log?.Invoke($"KMSS: {lines} righe, 2 camere");
            return files;
        }
    }
}
