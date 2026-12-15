// C# port of the decompression half of EUMETSAT's "Public Wavelet Transform Decompression Library" (CWTDecoder, CWBlock, CVLCDecoder,
// CACDecoder, CACModel, CRBuffer), as shipped with SatDump (plugins/xrit_support/DecompWT).
//
// Copyright 2011-2019, European Organisation for the Exploitation of Meteorological Satellites (EUMETSAT).
// Licensed under the Apache License, Version 2.0 (http://www.apache.org/licenses/LICENSE-2.0).
// Modified: rewritten in C# for SDRCrew; the encoder, the lossless T.4 mode and the quality information are not ported.

using System;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>The wavelet compression of the image segments of Meteosat (MSG) and Elektro-L HRIT files.</summary>
    public static class EumetsatWavelet
    {
        /// <summary>A wavelet segment starts with the marker FF01.</summary>
        public static bool IsWavelet(ReadOnlySpan<byte> data) => data.Length > 8 && data[0] == 0xFF && data[1] == 0x01;

        /// <summary>
        /// Decodes one image segment: <paramref name="width"/> x <paramref name="height"/> samples of <paramref name="bits"/> bits, row by row.
        /// Lines that the damaged tail of a segment does not give are zero. Null when the data are not a segment of that size.
        /// </summary>
        public static ushort[]? Decode(byte[] data, int width, int height, int bits)
        {
            if (!IsWavelet(data) || width <= 0 || height <= 0 || width > 16384 || height > 16384 || bits < 1 || bits > 16) return null;
            try { return new Decoder(data, width, height, bits).Run(); }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or DivideByZeroException or OverflowException) { return null; }
        }

        // ---------------------------------------------------------------- bit reader: 0xFF 0x00 is a stuffed 0xFF, 0xFF followed by anything else is a marker

        private sealed class BitReader
        {
            private readonly byte[] _p; private int _byte; private uint _bits; private byte _in; private int _bitIndex, _marker = -1, _markerOffset;
            public bool ReachedEnd;
            public BitReader(byte[] data) { _p = data; Fill(false); }

            public void Rewind() { _byte = 0; Fill(true); }

            /// <summary>Steps back four bytes and reads again, now with the stuffed bytes removed.</summary>
            public void Resync() { if (_byte >= 4) { _byte -= 4; Fill(false); } }

            private void Fill(bool real)
            {
                _bits = 0; _bitIndex = 0; _in = 0; _marker = -1; _markerOffset = 0; ReachedEnd = false;
                _bits = _in; _bitIndex += 8; _in = _p[_byte];
                while (_bitIndex <= 32) Next(real);
                _bitIndex -= 8;
            }

            private void Next(bool real)
            {
                var wasFf = _in == 0xFF;
                _bits = (_bits << 8) | _in; _bitIndex += 8; _marker -= 8;
                if (_marker < 0 && _markerOffset != 0) { _marker += _markerOffset; _markerOffset = 0; }
                if (_p.Length <= ++_byte) { _in = 0; if (_p.Length + 4 <= _byte) ReachedEnd = true; return; }
                _in = _p[_byte];
                if (!wasFf) return;
                if (_in == 0)
                {
                    if (real) return;
                    if (_p.Length <= ++_byte) { _in = 0; if (_p.Length + 4 <= _byte) ReachedEnd = true; return; }
                    _in = _p[_byte];
                }
                else if (_marker >= 0) _markerOffset = 24 - _marker;
                else _marker = 24;
            }

            public uint Read32() => (_bits << (32 - _bitIndex)) | (uint)(_in >> (_bitIndex - 24));
            public uint ReadN(int n) => (_bits >> (_bitIndex - n)) & ((1u << n) - 1);
            public void Seek(int n) { _bitIndex -= n; while (_bitIndex <= 24) Next(false); }
            public void RealSeek(int n) { _bitIndex -= n; while (_bitIndex <= 24) Next(true); }
            public bool InMarker(int n) => _marker >= 0 && (uint)n > (uint)(_marker - (32 - _bitIndex));
            public void ByteAlign() => Seek(_bitIndex & 7);
            public bool ReadMarker(out ushort code) { ByteAlign(); code = (ushort)ReadN(16); return InMarker(1) && code > 0xFF00; }
        }

        // ---------------------------------------------------------------- adaptive arithmetic decoder

        private sealed class Model
        {
            private const uint MaxFrequency = (1u << 29) - 1;
            private readonly uint _max; private readonly int _n;
            public readonly uint[] Freq, Cum; private readonly int[] _toIndex, _toSymbol;
            public Model(int symbols)
            {
                _n = symbols; _max = Math.Min((uint)symbols << 5, MaxFrequency);
                Freq = new uint[_n + 1]; Cum = new uint[_n + 1]; _toIndex = new int[_n + 1]; _toSymbol = new int[_n + 1];
                for (var i = 0; i <= _n; i++) { Freq[i] = 1; Cum[i] = (uint)(_n - i); _toIndex[i] = i + 1; _toSymbol[i] = i - 1; }
                _toIndex[_n] = _n; _toSymbol[0] = 0; Freq[0] = 0;
            }
            public int Symbol(int index) => _toSymbol[index];
            private void Rescale()
            {
                uint cum = 0;
                for (var i = _n; i >= 0; i--) { Cum[i] = cum; cum += Freq[i] = (Freq[i] + 1) >> 1; }
            }
            public void UpdateMps() { if (Cum[0] >= _max) Rescale(); Freq[1]++; Cum[0]++; }
            public void UpdateLps(int index)
            {
                if (Cum[0] >= _max) Rescale();
                var i = index;
                if (Freq[i] == Freq[i - 1])
                {
                    for (i--; Freq[i] == Freq[i - 1]; i--) { }
                    var symbol = _toSymbol[i]; _toSymbol[i] = _toSymbol[index]; _toSymbol[index] = symbol;
                    _toIndex[symbol] = index; _toIndex[_toSymbol[i]] = i;
                }
                Freq[i]++;
                while (i != 0) Cum[--i]++;
            }
        }

        private sealed class Arithmetic
        {
            private const uint FirstQuarter = 1u << 29;
            private readonly BitReader _buf; private uint _value, _range;
            public bool MarkerReached;
            public Arithmetic(BitReader buf) => _buf = buf;
            public void Start() { MarkerReached = false; _range = 0x80000000; _value = Input(31); }
            private uint Input(int n)
            {
                if (_buf.InMarker(n)) { MarkerReached = true; return 0; }
                var bits = _buf.Read32() >> (32 - n); _buf.Seek(n); return bits;
            }
            private void Update()
            {
                var n = 0;
                do { _range += _range; n++; } while (_range <= FirstQuarter);
                _value <<= n; _value += Input(n);
            }
            public int Symbol(Model model)
            {
                var index = 1; var r = _range / model.Cum[0]; var lps = model.Cum[index] * r;
                while (lps > _value) lps = model.Cum[++index] * r;
                var symbol = model.Symbol(index); _value -= lps;
                if (index == 1) { _range -= lps; model.UpdateMps(); }
                else { _range = model.Freq[index] * r; model.UpdateLps(index); }
                if (_range <= FirstQuarter) Update();
                return symbol;
            }
            public uint Bits(int n)
            {
                _range >>= n; var bits = _value / _range; _value -= bits * _range;
                if (_range <= FirstQuarter) Update();
                return bits;
            }
            public uint Bit()
            {
                _range >>= 1; var bit = _value >= _range ? 1u : 0u; if (bit != 0) _value -= _range;
                if (_range <= FirstQuarter) Update();
                return bit;
            }
        }

        // ---------------------------------------------------------------- coefficients of one block (run length of a quadrant: magnitude class + extra bits)

        private sealed class Coefficients
        {
            private static readonly int[] BitPlanes = { 0, 1, 2, 2, 2, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 4 };
            private static readonly int[] Quadrants = { 0, 0, 0, 2, 3, 0, 2, 3, 5, 6, 0, 2, 3, 5, 6, 9 };
            private readonly Arithmetic _ad; private readonly Model[]?[] _models = new Model[31][]; private Model[] _mod = Array.Empty<Model>();
            private int _bitsCoef, _bitsBitsCoef, _iterations, _lossyPlanes, _lossyQuadrant;
            public Coefficients(Arithmetic ad) => _ad = ad;
            public void Reset() => Array.Clear(_models);

            private void Select(int i)
            {
                if (_models[i] is null)
                {
                    var m = new Model[i + 2]; for (var k = 0; k < m.Length; k++) m[k] = new Model(i + 2);
                    _models[i] = m;
                }
                _mod = _models[i]!;
            }

            private int Coefficient(int context, out int value)
            {
                var m = _ad.Symbol(_mod[context]);
                if (m == 0) value = 0;
                else if (m == 1) value = _ad.Bit() != 0 ? 1 : -1;
                else
                {
                    value = (int)_ad.Bits(m); var mask = 1 << (m - 1);
                    if ((value & mask) == 0) value -= mask + mask - 1;
                }
                return m;
            }

            // the lowest-frequency quadrant: differences along a left-right / right-left scan
            private bool Dc(int[] d, int stride, int w, int h)
            {
                var n = (int)_ad.Bits(_bitsBitsCoef);
                if (n > _bitsCoef) return false;
                if (n == 0) { for (var i = 0; i < h; i++) Array.Clear(d, i * stride, w); return true; }
                Select(n); n++;
                var old = 1 << (n - 2); var context = n;
                for (var y = 0; y < h; y++)
                    for (var j = 0; j < w; j++)
                    {
                        context = (context + Coefficient(context, out var c)) >> 1;
                        d[y * stride + ((y & 1) == 0 ? j : w - 1 - j)] = old += c;
                    }
                return true;
            }

            private bool Quadrant(int[] d, int stride, int x, int y, int w, int h, int level, int quadrant)
            {
                var n = (int)_ad.Bits(_bitsBitsCoef);
                if (n > _bitsCoef) return false;
                var shift = level >= _lossyPlanes ? 0 : _lossyPlanes - level - (quadrant > _lossyQuadrant ? 1 : 0);
                if (n <= shift) { for (var i = y; i < y + h; i++) Array.Clear(d, i * stride + x, w); return true; }
                n -= shift;
                Select(n - 1);
                var context = n;
                for (var row = 0; row < h; row++)
                    for (var j = 0; j < w; j++)
                    {
                        context = (context + Coefficient(context, out var c)) >> 1;
                        d[(y + row) * stride + x + ((row & 1) == 0 ? j : w - 1 - j)] = c << shift;
                    }
                return true;
            }

            private void RefineQuadrant(int[] d, int stride, int x, int y, int w, int h, int level, int quadrant)
            {
                if (_lossyPlanes <= level + 1 + (quadrant > _lossyQuadrant ? 1 : 0)) return;
                var t = (1 << (_lossyPlanes - level - (quadrant > _lossyQuadrant ? 2 : 1))) - 1;
                for (var i = y; i < y + h; i++)
                    for (var k = i * stride + x; k < i * stride + x + w; k++)
                    {
                        var c = d[k];
                        if (c > 0) d[k] = c | t; else if (c < 0) d[k] = -(-c | t);
                    }
            }

            public bool Block(int[] d, int blockW, int blockH, int iterations, int lossy)
            {
                var n = (int)_ad.Bits(5);
                if (n > 29) return false;
                if (n == 0) { Array.Clear(d); return true; }
                if (lossy >= 16) throw new ArgumentException("lossy bit planes");
                var w = blockW >> iterations; var h = blockH >> iterations; var m = iterations; var q = iterations * 3;
                _bitsCoef = n; _bitsBitsCoef = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)n);
                _iterations = iterations; _lossyPlanes = BitPlanes[lossy]; _lossyQuadrant = Quadrants[lossy];
                if (!Dc(d, blockW, w, h)) return false;
                q--;
                for (var k = 0; k < iterations; k++, w <<= 1, h <<= 1, m--)
                {
                    if (!Quadrant(d, blockW, w, 0, w, h, m, q--)) return false;
                    if (!Quadrant(d, blockW, 0, h, w, h, m, q--)) return false;
                    if (!Quadrant(d, blockW, w, h, w, h, m - 1, q--)) return false;
                }
                if (lossy > 1)
                {
                    w = blockW >> _iterations; h = blockH >> _iterations; m = _iterations; q = _iterations * 3 - 1;
                    for (var k = 0; k < _iterations; k++, w <<= 1, h <<= 1, m--)
                    {
                        RefineQuadrant(d, blockW, w, 0, w, h, m, q--);
                        RefineQuadrant(d, blockW, 0, h, w, h, m, q--);
                        RefineQuadrant(d, blockW, w, h, w, h, m - 1, q--);
                    }
                }
                return true;
            }
        }

        // ---------------------------------------------------------------- inverse transforms of one row or column: S, and S with predictor A, B or C

        private static void Inverse(int mode, int[] d, int at, int step, int size, int[] t)
        {
            var half = size >> 1;
            if (mode == 3) PredictC(d, at, step, size);
            if (half == 1)
            {
                var h0 = d[at + step]; var c0 = d[at] + ((h0 + 1) >> 1);
                if (mode is 1 or 2) { d[at] = c0; d[at + step] = c0 - h0; }
                else { d[at + step] = c0 - h0; d[at] = c0; }
                return;
            }
            if (half < 1) return;
            int pl = half, ph = size, pb = size;
            void Emit(int low, int high) { var c = low + ((high + 1) >> 1); t[--pb] = c - high; t[--pb] = c; }
            if (mode is 0 or 3)
            {
                for (var n = 0; n < half; n++) { var h = d[at + --ph * step]; Emit(d[at + --pl * step], h); }
            }
            else
            {
                var l1 = d[at + --pl * step]; var l0 = d[at + --pl * step]; var dl0 = l0 - l1;
                var h1 = d[at + --ph * step] + ((dl0 + 2) >> 2); Emit(l1, h1);
                for (var n = half - 2; n > 0; n--)
                {
                    l1 = l0; l0 = d[at + --pl * step]; var dl1 = dl0; dl0 = l0 - l1;
                    h1 = d[at + --ph * step] + (mode == 1 ? (dl0 + dl1 + 2) >> 2 : (((dl0 + dl1 - h1) << 1) + dl1 + 4) >> 3);
                    Emit(l1, h1);
                }
                h1 = d[at + --ph * step] + ((dl0 + 2) >> 2); Emit(l0, h1);
            }
            for (var n = 0; n < size; n++) d[at + n * step] = t[n];
        }

        // predictor C corrects the high-pass half before the plain S transform
        private static void PredictC(int[] d, int at, int step, int size)
        {
            if (size <= 2) return;
            var half = size >> 1; int pl = half, ph = size;
            var l1 = d[at + --pl * step]; var l0 = d[at + --pl * step]; var dl0 = l0 - l1;
            d[at + --ph * step] += (dl0 + 2) >> 2;
            if (half > 2)
            {
                l1 = l0; l0 = d[at + --pl * step]; var dl1 = dl0; dl0 = l0 - l1;
                for (var n = half - 3; n > 0; n--)
                {
                    l1 = l0; l0 = d[at + --pl * step]; var dl2 = dl1; dl1 = dl0; dl0 = l0 - l1;
                    ph--; var next = d[at + (ph + 1) * step];
                    d[at + ph * step] += (-dl0 + ((((dl1 + (dl2 << 1) - next) << 1) - next) << 1) + 8) >> 4;
                }
                ph--;
                d[at + ph * step] += (((dl0 + dl1 - d[at + (ph + 1) * step]) << 1) + dl1 + 4) >> 3;
            }
            d[at + --ph * step] += (dl0 + 2) >> 2;
        }

        // ---------------------------------------------------------------- the segment: header, blocks, restart markers

        private sealed class Decoder
        {
            private readonly BitReader _buf; private readonly int _w, _h, _max; private readonly ushort[] _image;
            private int _levels, _mode, _lossy; private uint _restart;

            public Decoder(byte[] data, int width, int height, int bits)
            {
                _buf = new BitReader(data); _w = width; _h = height; _max = (1 << bits) - 1; _image = new ushort[width * height];
            }

            public ushort[]? Run()
            {
                _buf.Rewind();
                if (!_buf.ReadMarker(out var marker) || marker != 0xFF01) return null;
                _buf.RealSeek(16);
                _buf.RealSeek(4);                                              // original bits per pixel
                if (_buf.ReadN(16) != (uint)_w) return null; _buf.RealSeek(16);
                if (_buf.ReadN(16) != (uint)_h) return null; _buf.RealSeek(16);
                _levels = (int)_buf.ReadN(2) + 3; _buf.RealSeek(2);
                _mode = (int)_buf.ReadN(2); _buf.RealSeek(2);
                var blockType = (int)_buf.ReadN(2); _buf.RealSeek(2);
                _restart = _buf.ReadN(16); _buf.RealSeek(16);
                _lossy = (int)_buf.ReadN(4); _buf.RealSeek(4);
                _buf.RealSeek(2);
                if (!_buf.ReadMarker(out marker) || marker != 0xFF02) return null;
                _buf.RealSeek(16);
                _buf.Resync();
                if (blockType < 3) Blocks(16 << blockType); else Full();
                return _image;
            }

            private void Transform(int[] d, int blockW, int blockH, int[] tmp)
            {
                for (var it = _levels; it > 0; it--)
                {
                    var w = blockW >> (it - 1); var h = blockH >> (it - 1);
                    for (var x = 0; x < w; x++) Inverse(_mode, d, x, blockW, h, tmp);
                    for (var y = 0; y < h; y++) Inverse(_mode, d, y * blockW, 1, w, tmp);
                }
            }

            private void Put(int[] d, int stride, int x, int y, int w, int h)
            {
                for (var i = 0; i < h; i++)
                    for (var j = 0; j < w; j++) _image[(y + i) * _w + x + j] = (ushort)Math.Clamp(d[i * stride + j], 0, _max);
            }

            private void Blocks(int size)
            {
                var nbW = (_w + size - 1) / size; var nbH = (_h + size - 1) / size; var rW = _w % size; var rH = _h % size;
                var ad = new Arithmetic(_buf); ad.Start();
                var coefficients = new Coefficients(ad);
                var block = new int[size * size]; var tmp = new int[size + 1];
                uint count = 0, markerNum = 0; var good = true; var lastGood = 0;
                for (var bY = 0; bY < nbH; bY++)
                {
                    good = true;
                    var nH = bY == nbH - 1 && rH != 0 ? rH : size;
                    for (var bX = 0; bX < nbW; bX++)
                    {
                        var nW = bX == nbW - 1 && rW != 0 ? rW : size;
                        if (!coefficients.Block(block, size, size, _levels, _lossy) || ad.MarkerReached)
                        {
                            if (good) lastGood = bY * size + nH;
                            good = false;
                            Resync(size, ref markerNum, ref count, ref bX, ref bY, ref lastGood);
                        }
                        else
                        {
                            Transform(block, size, size, tmp);
                            Put(block, size, bX * size, bY * size, nW, nH);
                            count++;
                        }
                        if (_restart != 0 && count == _restart)
                        {
                            count = 0;
                            if (!_buf.ReadMarker(out var marker) || marker != (0xFFE0 | (int)(markerNum & 0xF)))
                            {
                                if (good) lastGood = bY * size + nH;
                                good = false;
                                bX++;
                                if (Resync(size, ref markerNum, ref count, ref bX, ref bY, ref lastGood)) _buf.Seek(16);
                                count = 0;
                            }
                            else _buf.Seek(16);
                            markerNum++;
                            if (bX < nbW - 1 || bY < nbH - 1) ad.Start();
                            coefficients.Reset();
                        }
                        if (bY >= nbH) break;
                    }
                    if (good) lastGood = bY * size + nH;
                    good = true;
                }
                if (lastGood < _h) Array.Clear(_image, lastGood * _w, (_h - lastGood) * _w);
            }

            private short NextMarker()
            {
                _buf.ByteAlign();
                for (; ; )
                {
                    if (_buf.ReadMarker(out var code))
                    {
                        if (code >= 0xFFE0 && code <= 0xFFE0 + 15) return (short)(code & 0xF);
                        if (code == 0xFF03) return -2;
                        _buf.Seek(8);
                    }
                    else
                    {
                        if (_buf.ReachedEnd) return -1;
                        _buf.Seek(8);
                    }
                }
            }

            // after damage: find the next restart marker and blank the blocks in between
            private bool Resync(int size, ref uint markerNum, ref uint count, ref int bX, ref int bY, ref int lastGood)
            {
                var nbW = (uint)((_w + size - 1) / size); var nbH = (uint)((_h + size - 1) / size); var total = nbH * nbW;
                uint newX, newY; int rst = NextMarker();
                if (rst < 0)
                {
                    newX = nbW; newY = nbH - 1;
                    if (_restart > 0) { count = total % _restart; markerNum = total / _restart; } else count = total;
                }
                else
                {
                    rst -= (int)(markerNum % 16);
                    markerNum += (uint)rst;
                    var newTotal = (markerNum + 1) * _restart; if (newTotal > total) newTotal = total;
                    count = _restart;
                    newX = (newTotal - 1) % nbW; newY = (newTotal - 1) / nbW;
                }
                var zero = new int[size * size];
                uint x = (uint)bX, y = (uint)bY;
                for (; x <= newX || y < newY; )
                {
                    if (x * (uint)size >= (uint)_w) { x = 0; y++; }
                    if (y > newY || y >= nbH) break;
                    Put(zero, size, (int)x * size, (int)y * size, Math.Min(_w - (int)x * size, size), Math.Min(_h - (int)y * size, size));
                    x++;
                }
                bX = (int)Math.Min(newX, nbW); bY = (int)Math.Min(newY, nbH);
                lastGood = Math.Min((int)Math.Min(newY, nbH) * size + size, _h);
                return rst >= 0;
            }

            private void Full()
            {
                var ad = new Arithmetic(_buf); ad.Start();
                var step = 1 << _levels; var bW = (_w + step - 1) & -step; var bH = (_h + step - 1) & -step;
                if ((long)bW * bH > 64L * 1024 * 1024) return;
                var block = new int[bW * bH];
                if (!new Coefficients(ad).Block(block, bW, bH, _levels, _lossy) || ad.MarkerReached) return;
                Transform(block, bW, bH, new int[Math.Max(bW, bH) + 1]);
                Put(block, bW, 0, 0, _w, _h);
            }
        }
    }
}
