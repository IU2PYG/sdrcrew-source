using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Reed-Solomon over GF(256) with any field polynomial / first root / primitive element / number of parity bytes (shortened words are zero-padded on the left).</summary>
    public sealed class GfRs
    {
        private readonly int[] _exp = new int[512], _log = new int[256];
        private readonly int _fcr, _prim, _nroots;
        public GfRs(int poly, int fcr, int prim, int nroots)
        {
            _fcr = fcr; _prim = prim; _nroots = nroots; var x = 1;
            for (var i = 0; i < 255; i++) { _exp[i] = x; _log[x] = i; x <<= 1; if ((x & 0x100) != 0) x ^= poly; }
            for (var i = 255; i < 512; i++) _exp[i] = _exp[i - 255];
        }
        private int Mul(int a, int b) => a == 0 || b == 0 ? 0 : _exp[_log[a] + _log[b]];
        private int Div(int a, int b) => a == 0 ? 0 : _exp[(_log[a] - _log[b] + 255) % 255];

        /// <summary>Corrects <paramref name="word"/> (data followed by parity) in place; returns the number of corrected bytes or -1.</summary>
        public int Decode(byte[] word)
        {
            var n = word.Length; if (n > 255 || n <= _nroots) return -1;
            var r = new int[255]; var pad = 255 - n; for (var i = 0; i < n; i++) r[pad + i] = word[i];
            var s = new int[_nroots]; var any = false;
            for (var i = 0; i < _nroots; i++)
            {
                var a = _exp[((_fcr + i) * _prim) % 255]; var v = 0;
                for (var j = 0; j < 255; j++) v = Mul(v, a) ^ r[j];
                s[i] = v; if (v != 0) any = true;
            }
            if (!any) return 0;
            // Berlekamp-Massey
            var lam = new int[_nroots + 1]; var b = new int[_nroots + 1]; lam[0] = 1; b[0] = 1; var L = 0; var m = 1; var bb = 1;
            for (var i = 0; i < _nroots; i++)
            {
                var d = s[i]; for (var j = 1; j <= L; j++) d ^= Mul(lam[j], s[i - j]);
                if (d == 0) { m++; continue; }
                var t = (int[])lam.Clone(); var coef = Div(d, bb);
                for (var j = 0; j + m <= _nroots; j++) lam[j + m] ^= Mul(coef, b[j]);
                if (2 * L <= i) { L = i + 1 - L; b = t; bb = d; m = 1; } else m++;
            }
            if (L > _nroots / 2) return -1;
            // Chien search: positions p (index in r, 0 = first byte) where lambda(alpha^-(prim*(254-p)))==0
            var pos = new List<int>();
            for (var p = 0; p < 255; p++)
            {
                var e = 254 - p; var xinv = _exp[(255 - (e * _prim) % 255) % 255]; var v = 0; var xp = 1;
                for (var j = 0; j <= L; j++) { v ^= Mul(lam[j], xp); xp = Mul(xp, xinv); }
                if (v == 0) pos.Add(p);
            }
            if (pos.Count != L) return -1;
            // error evaluator omega = S(x) * lambda(x) mod x^nroots
            var om = new int[_nroots];
            for (var i = 0; i < _nroots; i++) { var v = 0; for (var j = 0; j <= Math.Min(i, L); j++) v ^= Mul(lam[j], s[i - j]); om[i] = v; }
            foreach (var p in pos)
            {
                if (p < pad) return -1;
                var e = 254 - p; var x = _exp[(e * _prim) % 255]; var xinv = _exp[(255 - (e * _prim) % 255) % 255];
                var num = 0; var xp = 1; for (var j = 0; j < _nroots; j++) { num ^= Mul(om[j], xp); xp = Mul(xp, xinv); }
                var den = 0; xp = 1; for (var j = 1; j <= L; j += 2) { if (j > 1) xp = Mul(xp, Mul(xinv, xinv)); else xp = 1; den ^= Mul(lam[j], xp); }
                // x^(1-fcr*...) factor of Forney for general fcr
                var f = _exp[(int)(((long)e * _prim * (1 - _fcr) % 255 + 255) % 255)];
                if (den == 0) return -1;
                var mag = Mul(Div(num, den), f);
                r[p] ^= mag;
            }
            // verify
            for (var i = 0; i < _nroots; i++)
            {
                var a = _exp[((_fcr + i) * _prim) % 255]; var v = 0; for (var j = 0; j < 255; j++) v = Mul(v, a) ^ r[j]; if (v != 0) return -1;
            }
            for (var i = 0; i < n; i++) word[i] = (byte)r[pad + i];
            return pos.Count;
        }
    }

    public static class SatBits
    {
        public static ushort Crc16(ReadOnlySpan<byte> d, int poly, int init, bool reflect, int xorout)
        {
            var crc = init;
            foreach (var by in d)
            {
                if (reflect)
                {
                    crc ^= by; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ ReverseBits16(poly) : crc >> 1;
                }
                else
                {
                    crc ^= by << 8; for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ poly) & 0xFFFF : (crc << 1) & 0xFFFF;
                }
            }
            return (ushort)((crc ^ xorout) & 0xFFFF);
        }
        private static int ReverseBits16(int v) { var r = 0; for (var i = 0; i < 16; i++) if ((v >> i & 1) != 0) r |= 1 << (15 - i); return r; }

        public static byte ReverseByte(byte b) { var r = 0; for (var i = 0; i < 8; i++) if ((b >> i & 1) != 0) r |= 1 << (7 - i); return (byte)r; }

        /// <summary>Additive PN9 whitener (x^9 + x^5 + 1): the byte sequence a CC1101 / SX126x style radio XORs onto the data (FF E1 1D 9A ED 85 ...), seed 0x1FF.</summary>
        public static byte[] Pn9Bytes(int n)
        {
            var o = new byte[n]; var lfsr = 0x1FF;
            for (var i = 0; i < n; i++)
            {
                var v = 0; for (var b = 0; b < 8; b++) { v |= (lfsr & 1) << b; var nb = ((lfsr >> 0) ^ (lfsr >> 5)) & 1; lfsr = (lfsr >> 1) | (nb << 8); }
                o[i] = (byte)v;
            }
            return o;
        }

        /// <summary>The same PN9 as a bit stream in air order (MSB-first view), started from an arbitrary seed (Si4463 style uses 0x1E1).</summary>
        public static byte[] Pn9Air(int n, int seed)
        {
            var o = new byte[n]; var lfsr = seed;
            for (var i = 0; i < n; i++)
            {
                var v = 0; for (var b = 0; b < 8; b++) { v = (v << 1) | (lfsr & 1); var nb = ((lfsr >> 0) ^ (lfsr >> 5)) & 1; lfsr = (lfsr >> 1) | (nb << 8); }
                o[i] = (byte)v;
            }
            return o;
        }

        /// <summary>CCSDS pseudo-random sequence (FF 48 0E C0 9A 0D 70 BC ...), restarted per frame.</summary>
        public static byte[] CcsdsPn(int n)
        {
            var o = new byte[n]; var sr = 0xFF;
            for (var i = 0; i < n; i++)
            {
                var v = 0; for (var b = 0; b < 8; b++) { var bit = sr & 1; v = (v << 1) | bit; var fb = ((sr >> 0) ^ (sr >> 3) ^ (sr >> 5) ^ (sr >> 7)) & 1; sr = (sr >> 1) | (fb << 7); }
                o[i] = (byte)v;
            }
            return o;
        }
    }

    /// <summary>AFSK on an audio subcarrier (any carrier and tone spacing): mix the carrier to zero, low-pass, differentiate the phase. The output is what an FM discriminator would give, in radians per sample.</summary>
    public static class AfskFront
    {
        public static float[] Discriminate(ReadOnlySpan<float> audio, int rate, double carrier, double cutoffHz, int taps = 255)
        {
            var h = new double[taps]; double sum = 0; var fc = cutoffHz / rate;
            for (var i = 0; i < taps; i++) { var x = i - (taps - 1) / 2.0; var sinc = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x); h[i] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1))); sum += h[i]; }
            for (var i = 0; i < taps; i++) h[i] /= sum;
            var n = audio.Length; var re = new double[n]; var im = new double[n]; var w = -2 * Math.PI * carrier / rate;
            for (var i = 0; i < n; i++) { var ph = w * i; re[i] = audio[i] * Math.Cos(ph); im[i] = audio[i] * Math.Sin(ph); }
            var o = new float[n]; double pr = 1, pi = 0;
            for (var i = taps; i < n; i++)
            {
                double ar = 0, ai = 0; for (var k = 0; k < taps; k++) { ar += re[i - k] * h[k]; ai += im[i - k] * h[k]; }
                o[i] = (float)Math.Atan2(ai * pr - ar * pi, ar * pr + ai * pi); pr = ar; pi = ai;
            }
            return o;
        }
    }

    /// <summary>
    /// Finds a sync word in a stream of hard bits (both polarities), takes a fixed number of bytes after it and hands them to a satellite-specific decoder.
    /// The decoder returns the clean frame or null.
    /// </summary>
    public sealed class SyncFramer
    {
        private readonly ulong _sync; private readonly int _syncBits, _maxErrors, _takeBytes; private readonly Func<byte[], byte[]?> _decode;
        private ulong _w; private int _wAt = int.MinValue;   // the sync-sized window at _wAt
        private readonly List<bool> _bits = new(); private int _scan; // _bits[_scan] is the next bit to test for a sync word
        public Action<byte[]>? OnFrame; public int Frames, SyncHits;
        /// <summary>Optional quick test on the first <see cref="HeadBytes"/> bytes: a false sync is dropped without unpacking a long frame.</summary>
        public Func<byte[], bool>? HeadOk; public int HeadBytes;
        public SyncFramer(ulong sync, int syncBits, int maxErrors, int takeBytes, Func<byte[], byte[]?> decode) { _sync = sync; _syncBits = syncBits; _maxErrors = maxErrors; _takeBytes = takeBytes; _decode = decode; }
        public void PushSoft(float s) => PushBit(s > 0);
        /// <summary>End of the input: frames still waiting for their last bytes are tried with the missing part zero-filled (variable-length formats only need what is there).</summary>
        public void Finish() { for (var i = 0; i < _takeBytes * 8 + 8; i++) PushBit(false); }
        /// <summary>A sync word that turns out not to start a good frame is skipped and the search goes on from the next bit, so a false hit cannot swallow a real frame.</summary>
        public void PushBit(bool bit)
        {
            _bits.Add(bit);
            var mask = _syncBits == 64 ? ulong.MaxValue : (1UL << _syncBits) - 1;
            while (_scan + _syncBits <= _bits.Count)
            {
                if (_wAt != _scan)
                {
                    if (_wAt == _scan - 1) _w = ((_w << 1) | (_bits[_scan + _syncBits - 1] ? 1UL : 0UL)) & mask;
                    else { _w = 0; for (var k = 0; k < _syncBits; k++) _w = (_w << 1) | (_bits[_scan + k] ? 1UL : 0UL); }
                    _wAt = _scan;
                }
                var w = _w;
                var e0 = System.Numerics.BitOperations.PopCount(w ^ _sync); var e1 = System.Numerics.BitOperations.PopCount((~w & mask) ^ _sync);
                if (e0 > _maxErrors && e1 > _maxErrors) { _scan++; continue; }
                var start = _scan + _syncBits; var need = _takeBytes * 8;
                if (_bits.Count < start + need) break; // wait for the rest of the frame
                SyncHits++; var inv = e1 < e0;
                if (HeadOk != null)
                {
                    var head = new byte[HeadBytes];
                    for (var i = 0; i < HeadBytes * 8; i++) if (_bits[start + i] ^ inv) head[i >> 3] |= (byte)(0x80 >> (i & 7));
                    if (!HeadOk(head)) { _scan++; continue; }
                }
                var buf = new byte[_takeBytes];
                for (var i = 0; i < need; i++) if (_bits[start + i] ^ inv) buf[i >> 3] |= (byte)(0x80 >> (i & 7));
                var r = _decode(buf);
                if (r != null) { Frames++; OnFrame?.Invoke(r); _scan = start + need; } else _scan++;
            }
            if (_scan > 4096 && _bits.Count > 8192) { _bits.RemoveRange(0, _scan); _scan = 0; _wAt = int.MinValue; }
        }
    }

    /// <summary>Frame formats of the amateur satellites of the daniestevez recordings, written from the published descriptions of each downlink.</summary>
    public static class SatFrames
    {
        private static readonly GfRs Rs11d_1_16 = new(0x11d, 1, 1, 16), Rs11d_1_32 = new(0x11d, 1, 1, 32), Rs11d_1_4 = new(0x11d, 1, 1, 4);

        public sealed record Format(string Name, double Baud, ulong Sync, int SyncBits, int MaxErrors, int TakeBytes, Func<byte[], byte[]?> Decode, bool Nrzi = false, int HeadBytes = 0, Func<byte[], bool>? HeadOk = null);

        /// <summary>Lucky-7: sync 0x2DD4, 37 bytes, Si4463 PN9 whitening (seed 0x1E1), CRC-16 poly 0x8005 init 0xFFFF big-endian.</summary>
        public static byte[]? Lucky7(byte[] f)
        {
            var w = SatBits.Pn9Air(37, 0x1E1); var d = new byte[37]; for (var i = 0; i < 37; i++) d[i] = (byte)(f[i] ^ w[i]);
            var crc = SatBits.Crc16(d.AsSpan(0, 35), 0x8005, 0xFFFF, false, 0); return crc == ((d[35] << 8) | d[36]) ? d[..35] : null;
        }

        /// <summary>TT-64 (AT03): sync 0x2DD4, 64 bytes, RS(64,48) poly 0x11d first root 1, CRC-16/ARC little-endian on the last 2 of 48.</summary>
        public static byte[]? Tt64(byte[] f)
        {
            var w = (byte[])f.Clone(); if (Rs11d_1_16.Decode(w) < 0) return null; var crc = SatBits.Crc16(w.AsSpan(0, 46), 0x8005, 0, true, 0);
            return crc == (w[46] | (w[47] << 8)) ? w[..46] : null;
        }

        /// <summary>Radios with a CC1101/SX126x style PN9: sync, a length byte, payload, CRC-16 (poly 0x8005 init 0xFFFF big-endian) over length + payload.</summary>
        public static byte[]? Pn9Length(byte[] f, int crcPoly, int crcInit, int crcXor, bool reflectedWhitener = false)
        {
            var w = SatBits.Pn9Bytes(f.Length); if (reflectedWhitener) for (var i = 0; i < w.Length; i++) w[i] = SatBits.ReverseByte(w[i]); var d = new byte[f.Length]; for (var i = 0; i < f.Length; i++) d[i] = (byte)(f[i] ^ w[i]);
            return CheckLength(d, crcPoly, crcInit, crcXor);
        }
        private static byte[]? CheckLength(byte[] d, int poly, int init, int xor)
        {
            var l = d[0]; if (l + 3 > d.Length) return null;
            var crc = SatBits.Crc16(d.AsSpan(0, l + 1), poly, init, false, xor); return crc == ((d[l + 1] << 8) | d[l + 2]) ? d[1..(l + 1)] : null;
        }
        /// <summary>
        /// Geoscan platform cubesats (GFSK 9600): sync 0x930B51DE, then a fixed block of <paramref name="length"/> data bytes and a CRC-16
        /// (poly 0x8005 init 0xFFFF, big-endian), all whitened with the CC11xx PN9 sequence. The data are returned without the CRC.
        /// </summary>
        public static byte[]? Geoscan(byte[] f, int length)
        {
            if (f.Length < length + 2) return null;
            var w = SatBits.Pn9Bytes(length + 2); var d = new byte[length + 2]; for (var i = 0; i < d.Length; i++) d[i] = (byte)(f[i] ^ w[i]);
            return SatBits.Crc16(d.AsSpan(0, length), 0x8005, 0xFFFF, false, 0) == ((d[length] << 8) | d[length + 1]) ? d[..length] : null;
        }

        public static byte[]? Reaktor(byte[] f) => Pn9Length(f, 0x8005, 0xFFFF, 0);

        /// <summary>FOSSASAT-2 (SX126x): sync 0x5555 1212, 258 bytes, PN9 whitening, length byte, CRC-16 poly 0x1021 init 0x1D0F xorout 0xFFFF.</summary>
        public static byte[]? Fossasat(byte[] f) => Pn9Length(f, 0x1021, 0x1D0F, 0xFFFF, true);

        /// <summary>SAT-3CAT-1: sync 0xD391D391, 255 bytes, PN9 whitening, RS(255,223) poly 0x11d first root 1 conventional.</summary>
        public static byte[]? Sat3Cat1(byte[] f)
        {
            var w = SatBits.Pn9Bytes(f.Length); var d = new byte[f.Length]; for (var i = 0; i < f.Length; i++) d[i] = (byte)(f[i] ^ w[i]);
            return Rs11d_1_32.Decode(d) < 0 ? null : d[..223];
        }

        private static readonly byte[] NuSatTable =
        {
            0x1D,0x8B,0x06,0x0C,0x54,0xDF,0x21,0xCB,0x5C,0x74,0xE3,0x15,0x68,0x04,0x41,0x91, 0x7A,0x3D,0x7A,0x81,0x30,0x57,0x1A,0x0A,0x09,0xDB,0x33,0x57,0x1F,0x86,0xEF,0x58,
            0xE0,0x16,0xBD,0x9B,0xA6,0x42,0xFB,0x09,0xD6,0xCB,0xE1,0x27,0x8E,0xE7,0x95,0x1B, 0x46,0x4C,0xEE,0xC3,0x75,0x7D,0xA6,0x1C,0xF2,0x45,0x01,0x00,0xFE,0xAF,0xFD,0x03,
        };
        private static byte Crc8(ReadOnlySpan<byte> d, int poly) { var c = 0; foreach (var b in d) { c ^= b; for (var i = 0; i < 8; i++) c = (c & 0x80) != 0 ? ((c << 1) ^ poly) & 0xFF : (c << 1) & 0xFF; } return (byte)c; }

        /// <summary>NuSat-1: sync 0x01E5AACC, 64 bytes, RS(64,60) poly 0x11d first root 1, then [length][CRC-8][payload scrambled with a fixed table].</summary>
        public static byte[]? NuSat(byte[] f)
        {
            var w = (byte[])f.Clone(); if (Rs11d_1_4.Decode(w) < 0) return null; var n = w[0]; if (n >= 62) return null;
            var p = new byte[n]; for (var i = 0; i < n; i++) p[i] = (byte)(w[2 + i] ^ NuSatTable[i]);
            return Crc8(p, 0x07) == w[1] ? p : null;
        }

        /// <summary>SanoSat-1 (500 baud): sync 0xB42B, 135 bytes: [L][CRC][FFFF0000][payload][CRC-16 poly 0x1021 init 0xFFFF little-endian over L + delimiter + payload]; total L + 5.</summary>
        public static byte[]? SanoSat(byte[] f)
        {
            var l = f[0]; if (l < 4 || l + 5 > f.Length) return null;
            var body = new byte[l + 3]; body[0] = f[0]; Array.Copy(f, 3, body, 1, l + 2 - 2 + 0); // L, FFFF0000, payload
            var crc = SatBits.Crc16(body.AsSpan(0, l + 1), 0x1021, 0xFFFF, false, 0);
            var got = f[l + 3] | (f[l + 4] << 8);
            if (f[3] != 0xFF || f[4] != 0xFF || f[5] != 0 || f[6] != 0 || crc != got) return null;
            return f[7..(l + 3)];
        }

        /// <summary>Swiatowid image downlink (9600): sync 0x5B5BDDDD, 8200 bytes, bits of each byte reversed, [length LE], pieces of 58 bytes RS(58,48) poly 0x11d first root 0.</summary>
        public static byte[]? Swiatowid(byte[] f)
        {
            var r = new byte[f.Length]; for (var i = 0; i < f.Length; i++) r[i] = SatBits.ReverseByte(f[i]);
            var n = r[0] | (r[1] << 8); var plen = n - 8; if (plen < 58 || 2 + plen > r.Length) return null;
            var rs = new GfRs(0x11d, 0, 1, 10); var o = new List<byte>(); var good = 0;
            for (var off = 0; off + 58 <= plen; off += 58)
            {
                var piece = r.AsSpan(2 + off, 58).ToArray(); if (rs.Decode(piece) >= 0) { good++; o.AddRange(piece.Take(48)); }
            }
            return good >= 2 ? o.ToArray() : null;
        }

        /// <summary>ESEO: sync 0x7E7E, up to 257 bytes: reflect bits, crop at the next 0x7E7E, RS(…,16 parity) poly 0x11d first root 1, then HDLC destuff, G3RUH descramble, NRZ-I decode, reflect, CRC-16 poly 0x1021 init 0 big-endian.</summary>
        public static byte[]? Eseo(byte[] f)
        {
            var r = new byte[f.Length]; for (var i = 0; i < f.Length; i++) r[i] = SatBits.ReverseByte(f[i]);
            var end = -1; for (var i = 0; i + 1 < r.Length; i++) if (r[i] == 0x7E && r[i + 1] == 0x7E) { end = i; break; }
            if (end < 20) return null;
            var w = r[..end]; if (Rs11d_1_16.Decode(w) < 0) return null;
            var data = w[..^16];
            // bits MSB first, destuff
            var bits = new List<int>(); var ones = 0;
            foreach (var b in data) for (var k = 7; k >= 0; k--)
                {
                    var bit = b >> k & 1;
                    if (ones == 5) { if (bit == 0) { ones = 0; continue; } return null; }
                    ones = bit == 1 ? ones + 1 : 0; bits.Add(bit);
                }
            var d = new int[bits.Count]; for (var i = 0; i < d.Length; i++) d[i] = bits[i] ^ (i >= 12 ? bits[i - 12] : 0) ^ (i >= 17 ? bits[i - 17] : 0);
            var o = new int[d.Length]; for (var i = 0; i < d.Length; i++) o[i] = d[i] ^ (i > 0 ? d[i - 1] : 0) ^ 1;
            var nb = o.Length / 8; var outb = new byte[nb]; for (var i = 0; i < nb; i++) { var v = 0; for (var k = 0; k < 8; k++) v = (v << 1) | o[i * 8 + k]; outb[i] = SatBits.ReverseByte((byte)v); }
            if (nb < 6) return null; var crc = SatBits.Crc16(outb.AsSpan(0, nb - 2), 0x1021, 0, false, 0);
            return crc == ((outb[nb - 2] << 8) | outb[nb - 1]) ? outb[..(nb - 2)] : null;
        }

        // ---- Mobitex-NX (BEESAT-9, 4800 Bd): sync 0x0EF0, 11-byte header, then 30-byte blocks (descrambled, deinterleaved, (12,8) coded) with a CRC-16 each ----
        private static readonly int[] MobRows = { 0xEC, 0xD3, 0xBA, 0x75 };
        private static int MobFec(int b) { var f = 0; for (var i = 0; i < 4; i++) f |= (System.Numerics.BitOperations.PopCount((uint)(b & MobRows[i])) & 1) << (3 - i); return f; }
        /// <summary>Decodes a 12-bit word (data byte followed by a 4-bit check) fixing a single wrong bit; -1 when it cannot be fixed.</summary>
        private static int MobCorrect(int cw)
        {
            if (MobFec(cw >> 4) == (cw & 0xF)) return cw >> 4;
            for (var i = 0; i < 12; i++) { var t = cw ^ (1 << i); if (MobFec(t >> 4) == (t & 0xF)) return t >> 4; }
            return -1;
        }
        private static bool MobCallsignOk(byte[] h)
        {
            for (var i = 0; i < 6; i++) if (h[i] < 0x20 || h[i] > 0x7E) return false;
            return SatBits.Crc16(h.AsSpan(0, 6), 0x1021, 0, false, 0) == ((h[6] << 8) | h[7]);
        }
        /// <summary>The callsign and its CRC-16 may carry up to two wrong bits: flip them until the CRC fits.</summary>
        private static bool MobFixCallsign(byte[] h)
        {
            var syndrome = MobSyndrome(h); var delta = MobDeltas;
            for (var a = 0; a < 64; a++)
            {
                var sa = syndrome ^ delta[a];
                if (sa == 0 && TryFlip(h, a, -1)) return true;
                for (var b = a + 1; b < 64; b++) if (sa == delta[b] && TryFlip(h, a, b)) return true;
            }
            return false;
        }
        private static int MobSyndrome(byte[] h) => SatBits.Crc16(h.AsSpan(0, 6), 0x1021, 0, false, 0) ^ ((h[6] << 8) | h[7]);
        private static readonly int[] MobDeltas = Enumerable.Range(0, 64).Select(i => { var e = new byte[8]; e[i >> 3] = (byte)(0x80 >> (i & 7)); return MobSyndrome(e); }).ToArray();
        private static bool TryFlip(byte[] h, int a, int b)
        {
            h[a >> 3] ^= (byte)(0x80 >> (a & 7)); if (b >= 0) h[b >> 3] ^= (byte)(0x80 >> (b & 7));
            if (MobCallsignOk(h)) return true;
            h[a >> 3] ^= (byte)(0x80 >> (a & 7)); if (b >= 0) h[b >> 3] ^= (byte)(0x80 >> (b & 7));
            return false;
        }
        private static byte[] MobScrambler(int bytes)
        {
            var o = new byte[bytes]; var st = 0x1FF;
            for (var i = 0; i < bytes; i++) { var v = 0; for (var b = 0; b < 8; b++) { v = (v << 1) | (st & 1); var fb = System.Numerics.BitOperations.PopCount((uint)(st & 0x22)) & 1; st = (st >> 1) | (fb << 9); } o[i] = (byte)v; }
            return o;
        }

        /// <summary>The header test of <see cref="MobitexNx"/>: both control bytes correctable and the callsign CRC fitting (with up to two bit errors).</summary>
        public static bool MobitexHeaderOk(byte[] f)
        {
            if (MobCorrect((f[0] << 4) | (f[2] >> 4)) < 0 || MobCorrect((f[1] << 4) | (f[2] & 0xF)) < 0) return false;
            var hdr = f.AsSpan(3, 8).ToArray(); return MobCallsignOk(hdr) || MobFixCallsign(hdr);
        }

        /// <summary>Returns header (control bytes, callsign) plus every block whose CRC passed: 2 + 6 + for each good block its index and 18 bytes; null if nothing passed.</summary>
        public static byte[]? MobitexNx(byte[] f, int blocks = 32)
        {
            var c0 = MobCorrect((f[0] << 4) | (f[2] >> 4)); var c1 = MobCorrect((f[1] << 4) | (f[2] & 0xF));
            if (c0 < 0 || c1 < 0) return null;
            if (blocks <= 0) blocks = (c0 & 0x1F) + 1; // the block count sits in the first control byte (BEESAT-9 always sends 32)
            if (f.Length < 11 + 30 * blocks) return null;
            var o = new List<byte> { (byte)c0, (byte)c1 }; for (var i = 0; i < 6; i++) o.Add(f[3 + i]);
            var hdr = f.AsSpan(3, 8).ToArray(); if (!MobCallsignOk(hdr) && !MobFixCallsign(hdr)) return null;
            for (var i = 0; i < 6; i++) o[2 + i] = hdr[i];
            var scr = MobScrambler(30 * blocks); var good = 0;
            for (var bl = 0; bl < blocks; bl++)
            {
                var raw = new byte[30]; for (var i = 0; i < 30; i++) raw[i] = (byte)(f[11 + bl * 30 + i] ^ scr[bl * 30 + i]);
                var bits = new int[240]; for (var i = 0; i < 240; i++) bits[i] = raw[i >> 3] >> (7 - (i & 7)) & 1;
                var de = new int[240]; for (var i = 0; i < 240; i++) de[i] = bits[(i % 12) * 20 + i / 12];
                var by = new byte[30]; for (var i = 0; i < 240; i++) by[i >> 3] |= (byte)(de[i] << (7 - (i & 7)));
                var dat = new byte[20]; var ok = true;
                for (var g = 0; g < 10; g++)
                {
                    var b0 = by[3 * g]; var b1 = by[3 * g + 1]; var b2 = by[3 * g + 2];
                    var a = MobCorrect((b0 << 4) | (b1 >> 4)); var b = MobCorrect(((b1 & 0xF) << 8) | b2);
                    if (a < 0 || b < 0) { ok = false; break; } dat[2 * g] = (byte)a; dat[2 * g + 1] = (byte)b;
                }
                if (!ok) continue;
                var crc = SatBits.Crc16(dat.AsSpan(0, 18), 0x1021, 0xFFFF, true, 0xFFFF);
                if (crc != ((dat[18] << 8) | dat[19])) continue;
                good++; o.Add((byte)bl); o.AddRange(dat.Take(18));
            }
            return good > 0 ? o.ToArray() : null;
        }

        private static readonly Ccsds.ReedSolomon CcsdsRs = new();
        /// <summary>AAUSAT-4 (2400/9600): sync "OZ4CUB" (48 bits), 8 symbols skipped, then 1020 or 1996 convolutionally coded symbols (K=7 rate 1/2, CCSDS polynomials), CCSDS scrambler, RS(255,223) shortened to 63 or 124 bytes.</summary>
        public static byte[]? Aausat4(byte[] f)
        {
            // f holds the bits after the sync from the first of the 8 skipped symbols: byte 0 is dropped, the code starts at byte 1
            foreach (var (symbols, bytes) in new[] { (1996, 124), (1020, 63) })
            {
                var nb = (symbols + 7) / 8; if (1 + nb > f.Length) continue;
                var coded = new byte[nb]; Array.Copy(f, 1, coded, 0, nb);
                foreach (var invert in new[] { false, true })
                    foreach (var lsb in new[] { true, false })
                    {
                        var c = (byte[])coded.Clone();
                        if (invert) for (var i = 1; i < symbols; i += 2) c[i >> 3] ^= (byte)(0x80 >> (i & 7)); // the second polynomial is inverted
                        var dec = U482cDeframer.ViterbiHard(c, 0x79, 0x5B, lsb); if (dec == null || dec.Length < bytes) continue;
                        var d = dec[..bytes]; Ccsds.Randomize(d);
                        var k = bytes - 32; var full = new byte[255]; Array.Copy(d, 0, full, 223 - k, bytes);
                        if (CcsdsRs.Decode(full) >= 0 && Ax100Deframer.PaddingIntact(full, 223 - k)) return full[(223 - k)..223];
                    }
            }
            return null;
        }

        private static readonly uint[] NgTags = { 0x3B49CD, 0x4DDA57, 0x76939A, 0x9BB4AE, 0xA0FD63, 0xD66EF9, 0xED269C };
        private static readonly int[] NgSizes = { 47, 79, 111, 159, 191, 223, 255 };
        /// <summary>NGHam (FloripaSat-1): sync 0x5DE62A7E, a 24-bit size tag (nearest of seven), the codeword scrambled with the CCSDS sequence, 16 or 32 Reed-Solomon bytes (dropped, not corrected),
        /// then [flags: padding length in the low 5 bits][payload][CRC-16/X25 big-endian][padding].</summary>
        public static byte[]? NgHam(byte[] f)
        {
            var tag = (uint)((f[0] << 16) | (f[1] << 8) | f[2]); var best = 0; var bd = 99;
            for (var i = 0; i < NgTags.Length; i++) { var d = System.Numerics.BitOperations.PopCount(tag ^ NgTags[i]); if (d < bd) { bd = d; best = i; } }
            if (bd > 4) return null;
            var size = NgSizes[best]; var par = best < 3 ? 16 : 32; if (3 + size > f.Length) return null;
            var cw = new byte[size]; var pn = SatBits.CcsdsPn(size); for (var i = 0; i < size; i++) cw[i] = (byte)(f[3 + i] ^ pn[i]);
            var body = cw[..(size - par)]; var pad = body[0] & 0x1F; var len = body.Length - pad; if (len < 4) return null;
            var crc = SatBits.Crc16(body.AsSpan(0, len - 2), 0x1021, 0xFFFF, true, 0xFFFF);
            return crc == ((body[len - 2] << 8) | body[len - 1]) ? body[1..(len - 2)] : null;
        }

        /// <summary>Astrocast FX.25-like: after a 64-bit sync 255 bytes, bits of each byte reversed, RS(255,223) dual basis, an HDLC frame (flags 0x7E, no bit stuffing removed) with its X.25 CRC.</summary>
        public static byte[]? AstrocastFx25(byte[] f)
        {
            var r = new byte[255]; for (var i = 0; i < 255; i++) r[i] = SatBits.ReverseByte(f[i]);
            var conv = CcsdsRs.ToConventional(r); if (CcsdsRs.Decode(conv) < 0) return null;
            var d = CcsdsRs.ToDual(conv)[..223]; if (d[0] != 0x7E) return null;
            var end = -1; for (var i = 1; i < d.Length; i++) if (d[i] == 0x7E) { end = i; break; }
            if (end < 4) return null;
            var fr = d[1..end]; var crc = SatBits.Crc16(fr.AsSpan(0, fr.Length - 2), 0x1021, 0xFFFF, true, 0xFFFF);
            return crc == (fr[^2] | (fr[^1] << 8)) ? fr[..^2] : null;
        }

        // ---- S-NET (1200 Bd AFSK, 900/2100 Hz): sync 0x04CF5FC8, then 4096 bits: a header of 14 BCH(15,5,7) words, then a PDU coded with BCH(15,11) / (15,7) / (15,5) ----
        private static Dictionary<int, int> BchBook(int gen, int deg, int k)
        {
            var book = new Dictionary<int, int>();
            for (var d = 0; d < 1 << k; d++) { var v = d << deg; var r = v; for (var i = deg + k - 1; i >= deg; i--) if ((r >> i & 1) != 0) r ^= gen << (i - deg); book[v | r] = d; }
            return book;
        }
        private static readonly Dictionary<int, int>[] SnetBooks = { new(), BchBook(0x13, 4, 11), BchBook(0x1D1, 8, 7), BchBook(0x537, 10, 5) };
        private static int BchDecode(int word, int type, int t)
        {
            var best = -1; var bd = 99; foreach (var c in SnetBooks[type].Keys) { var d = System.Numerics.BitOperations.PopCount((uint)(c ^ word)); if (d < bd) { bd = d; best = c; if (d == 0) break; } }
            return bd <= t ? best : -1;
        }
        private static int SnetCrc5(IList<int> bits65)
        {
            var bs = new List<int>(bits65) { 1, 0, 1, 1, 0, 1, 1 }; var by = new int[9]; for (var i = 0; i < 9; i++) { var v = 0; for (var k = 0; k < 8; k++) v = (v << 1) | bs[i * 8 + k]; by[i] = v; }
            Array.Reverse(by); by[4] = by[3]; var c = 0x1F;
            foreach (var b in by) for (var i = 7; i >= 0; i--) { var bit = b >> i & 1; var msb = c >> 4 & 1; c = (c << 1) & 0x1F; if (msb != bit) c ^= 0x15; }
            return c;
        }
        private static int SnetCrc13(byte[] pdu)
        {
            var c = 0x1FFF; for (var j = pdu.Length - 1; j >= 0; j--) for (var i = 7; i >= 0; i--) { var bit = pdu[j] >> i & 1; var msb = c >> 12 & 1; c = (c << 1) & 0x1FFF; if (msb != 0 || bit != 0) c ^= 0x1CF5; }
            return c;
        }

        /// <summary>Returns the PDU of a frame whose header CRC-5 and PDU CRC-13 both pass (frames without a PDU give null).</summary>
        public static byte[]? SNet(byte[] f)
        {
            var bt = new int[f.Length * 8]; for (var i = 0; i < bt.Length; i++) bt[i] = f[i >> 3] >> (7 - (i & 7)) & 1;
            var hb = new List<int>();
            for (var j = 0; j < 14; j++)
            {
                var w = 0; for (var k = 0; k < 15; k++) w |= bt[j + 14 * k] << k;
                var c = BchDecode(w, 3, 3); if (c < 0) return null; for (var k = 14; k >= 10; k--) hb.Add(c >> k & 1);
            }
            int F(int o, int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | hb[o + i]; return v; }
            if (SnetCrc5(hb.GetRange(0, 65)) != F(65, 5)) return null;
            var ait = F(26, 4); var plen = F(42, 10); var crc13 = F(52, 13); if (plen == 0 || ait > 3) return null;
            var pos = 210; var data = new List<int>();
            if (ait == 0) { if (pos + plen * 8 > bt.Length) return null; for (var i = 0; i < plen * 8; i++) data.Add(bt[pos + i]); }
            else
            {
                var k = ait switch { 1 => 11, 2 => 7, _ => 5 }; var t = ait switch { 1 => 1, 2 => 2, _ => 3 }; var perBlock = 16 * k / 8; var nb = (plen + perBlock - 1) / perBlock;
                for (var b = 0; b < nb; b++)
                {
                    if (pos + (b + 1) * 240 > bt.Length) return null;
                    for (var j = 0; j < 16; j++)
                    {
                        var w = 0; for (var kk = 0; kk < 15; kk++) w |= bt[pos + b * 240 + j + 16 * kk] << kk;
                        var c = BchDecode(w, ait, t); if (c < 0) return null; for (var q = 15 - k; q < 15; q++) data.Add(c >> q & 1);
                    }
                }
            }
            var by = new byte[plen]; for (var i = 0; i < plen; i++) { var v = 0; for (var q = 0; q < 8; q++) v |= data[i * 8 + q] << q; by[i] = (byte)v; }
            return SnetCrc13(by) == crc13 ? by : null;
        }

        /// <summary>IDEASSat (9600 FSK, NRZ-I): after a 40-bit sync (UART bytes 41 30 F0 00) 343 UART bytes follow (start 0, 8 bits MSB first, stop 1): nine 40-byte AX.25-like sub-packets of 22 payload bytes;
        /// the 187 payload bytes carry CRC-16/CCITT-FALSE (little-endian) over bytes 4..len-3.</summary>
        public static byte[]? IdeasSat(byte[] f)
        {
            var bits = new int[3430]; for (var i = 0; i < 3430 && (i >> 3) < f.Length; i++) bits[i] = f[i >> 3] >> (7 - (i & 7)) & 1;
            var by = new byte[343]; for (var i = 0; i < 343; i++) { var v = 0; for (var k = 0; k < 8; k++) v = (v << 1) | bits[i * 10 + 1 + k]; by[i] = (byte)v; }
            // by[0..21] = payload of sub-packet 0 (the sync covered its header bytes 13..16), by[22] = flag, then 17 header bytes, so the payload of sub-packet n starts at 40 n
            var payload = new List<byte>();
            for (var sp = 0; sp < 9; sp++) { var o = sp * 40; if (o + 22 > by.Length) break; payload.AddRange(new ArraySegment<byte>(by, o, 22)); }
            if (payload.Count < 198) return null;
            var p = payload.Take(187).ToArray(); var crc = SatBits.Crc16(p.AsSpan(4, p.Length - 6), 0x1021, 0xFFFF, false, 0);
            return crc == (p[^2] | (p[^1] << 8)) ? p[..^2] : null;
        }

        /// <summary>
        /// CCSDS frame after the sync marker 1ACFFC1D (GMSK/BPSK 9600 and similar): 255 bytes, CCSDS pseudo-random sequence, Reed-Solomon (255,223); the word is tried as it is
        /// (conventional basis) and then converted from the dual basis. Returns the 223 data bytes (the transfer frame) or null.
        /// </summary>
        public static byte[]? CcsdsRsFrame(byte[] f)
        {
            if (f.Length < 255) return null; var pn = SatBits.CcsdsPn(255); var w = new byte[255]; for (var i = 0; i < 255; i++) w[i] = (byte)(f[i] ^ pn[i]);
            if (CcsdsRs.Decode((byte[])w.Clone()) >= 0) { var c = (byte[])w.Clone(); CcsdsRs.Decode(c); return c[..223]; }
            var conv = CcsdsRs.ToConventional(w); if (CcsdsRs.Decode(conv) < 0) return null;
            return CcsdsRs.ToDual(conv)[..223];
        }

        public static readonly Format[] Formats =
        {
            new("Lucky-7", 4800, 0x2DD4, 16, 1, 37, Lucky7),
            new("TT-64", 9600, 0x2DD4, 16, 1, 64, Tt64),
            new("Reaktor Hello World", 9600, 0x352E352E, 32, 4, 258, Reaktor),
            new("FOSSASAT-2", 9600, 0x55551212, 32, 0, 258, Fossasat),
            new("SAT-3CAT-1", 9600, 0xD391D391, 32, 4, 255, Sat3Cat1),
            new("NuSat-1", 40000, 0x01E5AACC, 32, 0, 64, NuSat),
            new("SanoSat-1", 500, 0xB42B, 16, 0, 135, SanoSat),
            new("Swiatowid", 9600, 0x5B5BDDDD, 32, 0, 8200, Swiatowid),
            new("ESEO", 9600, 0x7E7E, 16, 0, 257, Eseo),
            new("BEESAT-9", 4800, 0x0EF0, 16, 3, 11 + 30 * 32, f => MobitexNx(f, 32), HeadBytes: 11, HeadOk: MobitexHeaderOk),
            new("Mobitex", 4800, 0x5765, 16, 3, 11 + 30 * 32, f => MobitexNx(f, 0), HeadBytes: 11, HeadOk: MobitexHeaderOk),
            new("Mobitex-NX", 4800, 0x0EF0, 16, 3, 11 + 30 * 32, f => MobitexNx(f, 0), HeadBytes: 11, HeadOk: MobitexHeaderOk),
            new("IDEASSat", 9600, 0x20C6178401UL, 40, 0, 429, IdeasSat, true),
            new("S-NET", 1200, 0x04CF5FC8, 32, 4, 512, SNet),
            new("NGHam 1200", 1200, 0x5DE62A7E, 32, 4, 258, NgHam),
            new("NGHam 2400", 2400, 0x5DE62A7E, 32, 4, 258, NgHam),
            new("Astrocast FX.25 NRZ-I", 1200, 0x75FAC1A358D06476, 64, 8, 255, AstrocastFx25, true),
            new("Astrocast FX.25", 1200, 0x75FAC1A358D06476, 64, 8, 255, AstrocastFx25),
            new("AAUSAT-4 2400", 2400, 0x4F5A34435542, 48, 4, 252, Aausat4),
            new("AAUSAT-4 9600", 9600, 0x4F5A34435542, 48, 4, 252, Aausat4),
            new("CCSDS RS 9600 (ASM 1ACFFC1D)", 9600, 0x1ACFFC1D, 32, 3, 255, CcsdsRsFrame),
        };
    }
}

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AO-40 FEC (AO-73, QO-100, SMOG-P, ATL-1...): the transmitter writes an array row by row and sends it column by column; row 0 is a sync vector (65 bits / 80 rows, or 52 bits / 51 rows).
    /// After deinterleaving: convolutional code K=7 rate 1/2 (CCSDS polynomials), CCSDS scrambler, then two RS(160,128) words interleaved (long: 256 bytes) or one (short: 128 bytes).
    /// </summary>
    public static class Ao40Fec
    {
        private const string SyncLong = "11111110000111011110010110010010000001000100110001011101011011000";
        private static readonly Ccsds.ReedSolomon Rs = new();

        public sealed record Frame(byte[] Data, int Corrected, int Position, bool Short);

        public static List<Frame> Decode(IReadOnlyList<float> soft, int maxSyncErrors = 8)
        {
            var o = new List<Frame>(); var n = soft.Count;
            foreach (var shortFrame in new[] { false, true })
            {
                var rows = shortFrame ? 51 : 80; var cols = shortFrame ? 52 : 65; var total = rows * cols; var sync = SyncLong[..cols];
                var hard = new bool[n]; for (var i = 0; i < n; i++) hard[i] = soft[i] > 0;
                var p = 0;
                while (p + total <= n)
                {
                    var e0 = 0; var e1 = 0;
                    for (var k = 0; k < cols; k++) { var b = hard[p + rows * k]; var t = sync[k] == '1'; if (b != t) e0++; else e1++; }
                    var inv = e1 < e0; var e = Math.Min(e0, e1);
                    if (e > maxSyncErrors) { p++; continue; }
                    var f = TryFrame(soft, p, rows, cols, inv, shortFrame);
                    if (f != null) { o.Add(f); p += total; } else p++;
                }
            }
            return o;
        }

        private static Frame? TryFrame(IReadOnlyList<float> soft, int p, int rows, int cols, bool inv, bool shortFrame)
        {
            var total = rows * cols; var info = shortFrame ? 1280 : 2560; var syms = (info + 6) * 2; // 2572 / 5132
            var de = new float[total]; for (var i = 0; i < total; i++) de[i] = soft[p + rows * (i % cols) + i / cols] * (inv ? -1 : 1);
            var coded = de.AsSpan(cols, syms).ToArray();
            foreach (var swap in new[] { false, true })
                foreach (var flipA in new[] { false, true })
                    foreach (var flipB in new[] { false, true })
                    {
                        var c = (float[])coded.Clone();
                        for (var i = 0; i + 1 < c.Length; i += 2) { var a = c[i]; var b = c[i + 1]; if (swap) (a, b) = (b, a); if (flipA) a = -a; if (flipB) b = -b; c[i] = a; c[i + 1] = b; }
                        var bits = PuncturedConv.Rate12.Decode(c, info);
                        var by = new byte[info / 8]; for (var i = 0; i < by.Length * 8; i++) by[i >> 3] |= (byte)(bits[i] << (7 - (i & 7)));
                        var pn = SatBits.CcsdsPn(by.Length); for (var i = 0; i < by.Length; i++) by[i] ^= pn[i];
                        var words = shortFrame ? 1 : 2; var outb = new byte[words * 128]; var fixedN = 0; var ok = true;
                        for (var w = 0; w < words && ok; w++)
                        {
                            var full = new byte[255]; for (var k = 0; k < 160; k++) full[95 + k] = by[w + words * k];
                            var r = Rs.Decode(full); if (r < 0 || !Ax100Deframer.PaddingIntact(full, 95)) { ok = false; break; }
                            fixedN += r; for (var k = 0; k < 128; k++) outb[w + words * k] = full[95 + k];
                        }
                        if (ok) return new Frame(outb, fixedN, p, shortFrame);
                    }
            return null;
        }
    }
}
