using System;
using System.IO;
using System.Security.Cryptography;

namespace SDRCrew.Web.Services.Codec
{
    /// <summary>
    /// Native FLAC encoder for 16-bit PCM (replaces ffmpeg's flac writer in the audio recorder). Written from the public FLAC format specification (RFC 9639):
    /// frames of 4096 samples, each channel coded independently with the best of the fixed predictors of order 0..4 (or verbatim), Rice-coded residuals with the
    /// best partition order, CRC-8 / CRC-16, MD5 of the raw samples. When the output stream can seek, the STREAMINFO block (total samples, frame sizes, MD5)
    /// is rewritten at the end; otherwise those fields stay "unknown" (0), which the format allows.
    /// </summary>
    public sealed class FlacEncoder
    {
        private const int BlockSize = 4096;
        private readonly Stream _out; private readonly int _rate, _channels;
        private readonly short[] _pending; private int _pendingFrames;       // interleaved samples waiting for a full block
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private long _total; private long _frameNo; private int _minFrame = int.MaxValue, _maxFrame; private readonly long _infoPos;
        private bool _finished;

        public FlacEncoder(Stream output, int sampleRate, int channels)
        {
            if (channels < 1 || channels > 8) throw new ArgumentOutOfRangeException(nameof(channels));
            _out = output; _rate = sampleRate; _channels = channels; _pending = new short[BlockSize * channels];
            _out.Write(new byte[] { (byte)'f', (byte)'L', (byte)'a', (byte)'C', 0x80, 0, 0, 34 });
            _infoPos = _out.CanSeek ? _out.Position : -1;
            _out.Write(StreamInfo());
        }

        private byte[] StreamInfo()
        {
            var b = new byte[34]; var md5 = _finished ? _md5.GetHashAndReset() : new byte[16];
            b[0] = BlockSize >> 8; b[1] = BlockSize & 255; b[2] = BlockSize >> 8; b[3] = BlockSize & 255;
            var minF = _finished && _minFrame != int.MaxValue ? _minFrame : 0; var maxF = _finished ? _maxFrame : 0;
            b[4] = (byte)(minF >> 16); b[5] = (byte)(minF >> 8); b[6] = (byte)minF; b[7] = (byte)(maxF >> 16); b[8] = (byte)(maxF >> 8); b[9] = (byte)maxF;
            var packed = ((ulong)_rate << 44) | ((ulong)(_channels - 1) << 41) | ((ulong)15 << 36) | (_finished ? (ulong)_total & 0xFFFFFFFFFUL : 0UL);
            for (var i = 0; i < 8; i++) b[10 + i] = (byte)(packed >> (56 - 8 * i));
            Array.Copy(md5, 0, b, 18, 16);
            return b;
        }

        /// <summary>Feeds little-endian 16-bit interleaved PCM.</summary>
        public void Write(byte[] pcm, int offset, int count)
        {
            if (_finished) return;
            _md5.AppendData(pcm, offset, count);
            var fb = 2 * _channels; var end = offset + count;
            if (_carryLen > 0)
            {
                while (offset < end && _carryLen < fb) _carryBuf[_carryLen++] = pcm[offset++];
                if (_carryLen < fb) return;
                PushFrame(_carryBuf, 0); _carryLen = 0;
            }
            while (end - offset >= fb) { PushFrame(pcm, offset); offset += fb; }
            while (offset < end) _carryBuf[_carryLen++] = pcm[offset++];
        }

        private readonly byte[] _carryBuf = new byte[16]; private int _carryLen;

        private void PushFrame(byte[] data, int off)
        {
            for (var c = 0; c < _channels; c++) _pending[_pendingFrames * _channels + c] = (short)(data[off + 2 * c] | (data[off + 2 * c + 1] << 8));
            if (++_pendingFrames == BlockSize) { EncodeBlock(BlockSize); _pendingFrames = 0; }
        }

        public void Finish()
        {
            if (_finished) return;
            if (_pendingFrames > 0) { EncodeBlock(_pendingFrames); _pendingFrames = 0; }
            _finished = true;
            if (_infoPos >= 0) { var end = _out.Position; _out.Position = _infoPos; _out.Write(StreamInfo()); _out.Position = end; }
            _out.Flush();
        }

        // ---------------------------------------------------------------- frame encoding

        private sealed class Bits
        {
            public byte[] Buf = new byte[1 << 16]; public int Len; private ulong _acc; private int _n;
            public void Put(ulong v, int bits)
            {
                while (bits > 0)
                {
                    var take = Math.Min(bits, 32); var part = (v >> (bits - take)) & ((1UL << take) - 1); bits -= take;
                    _acc = (_acc << take) | part; _n += take;
                    while (_n >= 8) { _n -= 8; if (Len == Buf.Length) Array.Resize(ref Buf, Buf.Length * 2); Buf[Len++] = (byte)(_acc >> _n); }
                    _acc &= (1UL << _n) - 1;
                }
            }
            public void Unary(uint q) { while (q >= 32) { Put(0, 32); q -= 32; } Put(1, (int)q + 1); }
            public void Align() { if (_n > 0) Put(0, 8 - _n); }
            public int BitCount => Len * 8 + _n;
        }

        private void EncodeBlock(int n)
        {
            var bw = new Bits();
            // header
            bw.Put(0x3FFE, 14); bw.Put(0, 1); bw.Put(0, 1);                        // sync, reserved, fixed block size
            var sizeCode = n == BlockSize ? 12 : n <= 256 ? 6 : 7;
            bw.Put((ulong)sizeCode, 4); bw.Put(0, 4);                              // block size code, sample rate "from STREAMINFO"
            bw.Put((ulong)(_channels - 1), 4); bw.Put(4, 3); bw.Put(0, 1);         // independent channels, 16 bit, reserved
            PutUtf8(bw, (ulong)_frameNo);
            if (sizeCode == 6) bw.Put((ulong)(n - 1), 8); else if (sizeCode == 7) bw.Put((ulong)(n - 1), 16);
            bw.Put(Crc8(bw.Buf, bw.Len), 8);

            var x = new int[n];
            for (var c = 0; c < _channels; c++)
            {
                for (var i = 0; i < n; i++) x[i] = _pending[i * _channels + c];
                EncodeSubframe(bw, x, n);
            }
            bw.Align(); bw.Put(Crc16(bw.Buf, bw.Len), 16);
            _out.Write(bw.Buf, 0, bw.Len);
            _minFrame = Math.Min(_minFrame, bw.Len); _maxFrame = Math.Max(_maxFrame, bw.Len);
            _frameNo++; _total += n;
        }

        private static void PutUtf8(Bits bw, ulong v)
        {
            if (v < 0x80) { bw.Put(v, 8); return; }
            var extra = v < 0x800 ? 1 : v < 0x10000 ? 2 : v < 0x200000 ? 3 : v < 0x4000000 ? 4 : v < 0x80000000UL ? 5 : 6;
            bw.Put((ulong)((0xFF00 >> (extra + 1)) & 0xFF) | (v >> (6 * extra)), 8);
            for (var i = extra - 1; i >= 0; i--) bw.Put(0x80 | ((v >> (6 * i)) & 0x3F), 8);
        }

        private static void EncodeSubframe(Bits bw, int[] x, int n)
        {
            var constant = true; for (var i = 1; i < n; i++) if (x[i] != x[0]) { constant = false; break; }
            if (constant) { bw.Put(0, 8); bw.Put((ulong)(x[0] & 0xFFFF), 16); return; }

            var bestOrder = -1; var bestBits = long.MaxValue; int[]? bestRes = null; int bestPart = 0; int[]? bestParams = null;
            var maxOrder = Math.Min(4, n - 1);
            for (var order = 0; order <= maxOrder; order++)
            {
                var res = Residual(x, n, order);
                var (bits, part, ps) = BestRice(res, n, order);
                if (bits < bestBits) { bestBits = bits; bestOrder = order; bestRes = res; bestPart = part; bestParams = ps; }
            }
            var verbatimBits = 16L * n;
            if (bestParams == null || 8 + 16L * bestOrder + bestBits >= 8 + verbatimBits)
            {
                bw.Put(1 << 1, 8); for (var i = 0; i < n; i++) bw.Put((ulong)(x[i] & 0xFFFF), 16); return;
            }
            bw.Put((ulong)((8 + bestOrder) << 1), 8);
            for (var i = 0; i < bestOrder; i++) bw.Put((ulong)(x[i] & 0xFFFF), 16);
            bw.Put(0, 2); bw.Put((ulong)bestPart, 4);
            var parts = 1 << bestPart; var per = n >> bestPart; var pos = 0;
            for (var p = 0; p < parts; p++)
            {
                var cnt = p == 0 ? per - bestOrder : per; var k = bestParams[p]; bw.Put((ulong)k, 4);
                for (var i = 0; i < cnt; i++)
                {
                    var r = bestRes![pos++]; var u = r >= 0 ? (uint)r << 1 : ((uint)(-r) << 1) - 1;
                    bw.Unary(u >> k); if (k > 0) bw.Put(u & ((1u << k) - 1), k);
                }
            }
        }

        private static int[] Residual(int[] x, int n, int order)
        {
            var r = new int[n - order];
            for (var i = order; i < n; i++)
            {
                int pred = order switch
                {
                    0 => 0, 1 => x[i - 1], 2 => 2 * x[i - 1] - x[i - 2],
                    3 => 3 * x[i - 1] - 3 * x[i - 2] + x[i - 3], _ => 4 * x[i - 1] - 6 * x[i - 2] + 4 * x[i - 3] - x[i - 4]
                };
                r[i - order] = x[i] - pred;
            }
            return r;
        }

        // picks the Rice partition order and the parameters of each partition that cost fewest bits; returns (bits incl. partition header, order, params), null params if no valid choice
        private static (long, int, int[]?) BestRice(int[] res, int n, int order)
        {
            long best = long.MaxValue; var bestPart = 0; int[]? bestPs = null;
            for (var po = 0; po <= 4; po++)
            {
                var parts = 1 << po; if ((n & (parts - 1)) != 0) break;
                var per = n >> po; if (per <= order) break;
                var ps = new int[parts]; long total = 6; var pos = 0; var ok = true;
                for (var p = 0; p < parts; p++)
                {
                    var cnt = p == 0 ? per - order : per; long sum = 0;
                    for (var i = 0; i < cnt; i++) { var r = res[pos + i]; sum += r >= 0 ? (long)r << 1 : ((long)(-r) << 1) - 1; }
                    long bestP = long.MaxValue; var bestK = 0;
                    for (var k = 0; k <= 14; k++)
                    {
                        // exact cost: sum over samples of (u >> k) + 1 + k
                        long cost = 4 + (long)cnt * (k + 1);
                        for (var i = 0; i < cnt; i++) { var r = res[pos + i]; var u = r >= 0 ? (long)r << 1 : ((long)(-r) << 1) - 1; cost += u >> k; }
                        if (cost < bestP) { bestP = cost; bestK = k; }
                    }
                    pos += cnt; ps[p] = bestK; total += bestP;
                    if (bestP > (1L << 40)) ok = false;
                }
                if (ok && total < best) { best = total; bestPart = po; bestPs = ps; }
            }
            return (best, bestPart, bestPs);
        }

        private static byte Crc8(byte[] b, int len)
        {
            uint c = 0; for (var i = 0; i < len; i++) { c ^= b[i]; for (var k = 0; k < 8; k++) c = (c & 0x80) != 0 ? (c << 1) ^ 0x07 : c << 1; c &= 0xFF; }
            return (byte)c;
        }

        private static ushort Crc16(byte[] b, int len)
        {
            uint c = 0; for (var i = 0; i < len; i++) { c ^= (uint)b[i] << 8; for (var k = 0; k < 8; k++) c = (c & 0x8000) != 0 ? (c << 1) ^ 0x8005 : c << 1; c &= 0xFFFF; }
            return (ushort)c;
        }
    }
}
