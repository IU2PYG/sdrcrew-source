using System;
using System.IO;

namespace SDRCrew.Web.Services.Codec
{
    /// <summary>
    /// Native MP3 (MPEG-1/2/2.5 Layer III) constant bit rate encoder for 16-bit PCM, mono or stereo. It is a C# port of shine (https://github.com/toots/shine, LGPL-2.0,
    /// derived from the ISO dist10 reference encoder): fixed point polyphase filterbank, MDCT, a bit-count driven quantisation loop and Huffman coding, no psychoacoustic
    /// model. Plenty for recordings of radio audio at 128-192 kbit/s.
    /// </summary>
    public sealed class Mp3Encoder
    {
        private const int GranuleSize = 576, HanSize = 512, SbLimit = 32, MdctHeadroomSteps = 8, MaxStepSize = 45 - MdctHeadroomSteps;

        private sealed class GrInfo
        {
            public int Part23Length, BigValues, Count1, GlobalGain, ScalefacCompress, Region0Count, Region1Count, Preflag, ScalefacScale, Count1TableSelect, Part2Length, SfbLmax, Address1, Address2, Address3, QuantizerStepSize;
            public readonly int[] TableSelect = new int[3];
        }

        private readonly Stream _out; private readonly int _rate, _channels, _bitrate;
        private readonly int _version, _sampleRateIndex, _bitrateIndex, _granules, _modeBits, _sideInfoLen, _wholeSlots; private readonly long _fracSlots; private long _slotLag; private int _padding;
        private int _meanBits, _resvSize;
        private readonly int[][][] _l3Enc; private readonly int[][][][] _sb; private readonly int[][][] _mdct;
        private readonly int[][] _subX = new int[2][]; private readonly int[] _subOff = new int[2];
        private readonly GrInfo[][] _gr;
        private readonly short[] _pending; private int _pendingFrames; private int _resvDrain;
        private readonly int[] _xrabs = new int[GranuleSize]; private int _xrmax; private int[] _xr = null!;
        private ulong _acc; private int _accBits; private readonly MemoryStream _frame = new();
        private bool _finished; private readonly byte[] _carry = new byte[4]; private int _carryLen;

        public Mp3Encoder(Stream output, int sampleRate, int channels, int bitrateKbps)
        {
            if (channels < 1 || channels > 2) throw new ArgumentOutOfRangeException(nameof(channels));
            _out = output; _rate = sampleRate; _channels = channels; _bitrate = bitrateKbps;
            _sampleRateIndex = Array.IndexOf(ShineTables.shine_samplerates, sampleRate); if (_sampleRateIndex < 0) throw new ArgumentException("unsupported sample rate " + sampleRate);
            _version = _sampleRateIndex < 3 ? 3 : _sampleRateIndex < 6 ? 2 : 0;          // MPEG I, II, 2.5 as written in the header
            var vcol = _version == 3 ? 3 : _version == 2 ? 2 : 0; _bitrateIndex = -1;
            for (var i = 0; i < 16; i++) if (ShineTables.shine_bitrates[i][vcol] == bitrateKbps) { _bitrateIndex = i; break; }
            if (_bitrateIndex < 0) throw new ArgumentException("unsupported bit rate " + bitrateKbps);
            _granules = _version == 3 ? 2 : 1; _modeBits = channels == 1 ? 3 : 0;
            var slotsNumerator = (long)_granules * GranuleSize * 1000 * bitrateKbps / 8;
            _wholeSlots = (int)(slotsNumerator / sampleRate); _fracSlots = slotsNumerator % sampleRate; _slotLag = -_fracSlots;
            _sideInfoLen = _granules == 2 ? 8 * (channels == 1 ? 4 + 17 : 4 + 32) : 8 * (channels == 1 ? 4 + 9 : 4 + 17);
            _l3Enc = new int[channels][][]; _sb = new int[channels][][][]; _mdct = new int[channels][][]; _gr = new GrInfo[_granules][];
            for (var c = 0; c < channels; c++)
            {
                _l3Enc[c] = new int[2][]; _mdct[c] = new int[2][]; _sb[c] = new int[3][][];
                for (var g = 0; g < 2; g++) { _l3Enc[c][g] = new int[GranuleSize]; _mdct[c][g] = new int[GranuleSize]; }
                for (var g = 0; g < 3; g++) { _sb[c][g] = new int[18][]; for (var k = 0; k < 18; k++) _sb[c][g][k] = new int[SbLimit]; }
                _subX[c] = new int[HanSize];
            }
            for (var g = 0; g < _granules; g++) { _gr[g] = new GrInfo[channels]; for (var c = 0; c < channels; c++) _gr[g][c] = new GrInfo(); }
            _pending = new short[_granules * GranuleSize * channels];
        }

        /// <summary>Samples per channel in one MP3 frame (1152 for MPEG-1, 576 otherwise).</summary>
        public int SamplesPerFrame => _granules * GranuleSize;

        /// <summary>Feeds little-endian 16-bit interleaved PCM.</summary>
        public void Write(byte[] pcm, int offset, int count)
        {
            if (_finished) return;
            var fb = 2 * _channels; var end = offset + count;
            if (_carryLen > 0)
            {
                while (offset < end && _carryLen < fb) _carry[_carryLen++] = pcm[offset++];
                if (_carryLen < fb) return;
                Push(_carry, 0); _carryLen = 0;
            }
            while (end - offset >= fb) { Push(pcm, offset); offset += fb; }
            while (offset < end) _carry[_carryLen++] = pcm[offset++];
        }

        private void Push(byte[] d, int off)
        {
            for (var c = 0; c < _channels; c++) _pending[_pendingFrames * _channels + c] = (short)(d[off + 2 * c] | (d[off + 2 * c + 1] << 8));
            if (++_pendingFrames == SamplesPerFrame) { EncodeFrame(_pending); _pendingFrames = 0; }
        }

        /// <summary>Pads the last frame with silence and flushes the encoder delay so the whole recording can be decoded.</summary>
        public void Finish()
        {
            if (_finished) return;
            if (_pendingFrames > 0) { Array.Clear(_pending, _pendingFrames * _channels, (SamplesPerFrame - _pendingFrames) * _channels); EncodeFrame(_pending); _pendingFrames = 0; }
            var silence = new short[SamplesPerFrame * _channels]; var frames = (528 + 529 + SamplesPerFrame - 1) / SamplesPerFrame;
            for (var i = 0; i < frames; i++) EncodeFrame(silence);
            _finished = true; _out.Flush();
        }

        // ------------------------------------------------------------------ frame

        private static int Mul(int a, int b) => (int)(((long)a * b) >> 32);
        private static int Mulr(int a, int b) => (int)((((long)a * b) + 0x80000000L) >> 32);

        private void EncodeFrame(short[] samples)
        {
            if (_fracSlots != 0)
            {
                _padding = _slotLag <= _fracSlots - _rate ? 1 : 0;
                _slotLag += _padding * (long)_rate - _fracSlots;
            }
            var bitsPerFrame = 8 * (_wholeSlots + _padding);
            _meanBits = (bitsPerFrame - _sideInfoLen) / _granules;
            MdctSub(samples);
            IterationLoop();
            _frame.SetLength(0); _acc = 0; _accBits = 0;
            FormatBitstream();
            _frame.WriteTo(_out);
        }

        private void MdctSub(short[] samples)
        {
            var pos = new int[2]; var mdctIn = new int[36];
            for (var ch = _channels - 1; ch >= 0; ch--)
            {
                // this channel's samples inside the interleaved block
                pos[ch] = ch;
                for (var gr = 0; gr < _granules; gr++)
                {
                    var mdctEnc = _mdct[ch][gr];
                    for (var k = 0; k < 18; k += 2)
                    {
                        WindowFilterSubband(samples, ref pos[ch], _sb[ch][gr + 1][k], ch);
                        WindowFilterSubband(samples, ref pos[ch], _sb[ch][gr + 1][k + 1], ch);
                        for (var band = 1; band < 32; band += 2) _sb[ch][gr + 1][k + 1][band] *= -1;   // compensate for the inversion in the analysis filter
                    }
                    for (var band = 0; band < 32; band++)
                    {
                        for (var k = 17; k >= 0; k--) { mdctIn[k] = _sb[ch][gr][k][band]; mdctIn[k + 18] = _sb[ch][gr + 1][k][band]; }
                        for (var k = 17; k >= 0; k--)
                        {
                            var sum = 0; var cos = ShineTables.shine_mdct_cosine[k];
                            for (var j = 0; j < 36; j++) sum += Mul(mdctIn[j], cos[j]);
                            mdctEnc[band * 18 + k] = sum;
                        }
                        if (band != 0)
                            for (var k = 0; k < 8; k++)
                            {
                                int are = mdctEnc[band * 18 + k], aim = mdctEnc[(band - 1) * 18 + 17 - k]; int bre = ShineTables.shine_mdct_alias_cs[k], bim = ShineTables.shine_mdct_alias_ca[k];
                                var tre = (int)(((long)are * bre - (long)aim * bim) >> 31); var dim = (int)(((long)are * bim + (long)aim * bre) >> 31);
                                mdctEnc[band * 18 + k] = tre; mdctEnc[(band - 1) * 18 + 17 - k] = dim;
                            }
                    }
                }
                // the last granule becomes the first of the next frame
                for (var k = 0; k < 18; k++) Array.Copy(_sb[ch][_granules][k], _sb[ch][0][k], SbLimit);
            }
        }

        private readonly int[] _y = new int[64];
        private void WindowFilterSubband(short[] buf, ref int pos, int[] s, int ch)
        {
            var x = _subX[ch]; var off = _subOff[ch];
            for (var i = 31; i >= 0; i--) { x[i + off] = buf[pos] * 65536; pos += _channels; }
            for (var i = 63; i >= 0; i--)
            {
                var sum = 0;
                for (var j = 0; j < 8; j++) sum += Mul(x[(off + i + (j << 6)) & (HanSize - 1)], ShineTables.shine_enwindow[i + (j << 6)]);
                _y[i] = sum;
            }
            _subOff[ch] = (off + 480) & (HanSize - 1);
            for (var i = SbLimit - 1; i >= 0; i--)
            {
                var sum = 0; var f = ShineTables.shine_subband_filter[i];
                for (var j = 0; j < 64; j++) sum += Mul(f[j], _y[j]);
                s[i] = sum;
            }
        }

        // ------------------------------------------------------------------ quantisation loop

        private void IterationLoop()
        {
            for (var ch = _channels - 1; ch >= 0; ch--)
                for (var gr = 0; gr < _granules; gr++)
                {
                    var ix = _l3Enc[ch][gr]; _xr = _mdct[ch][gr]; _xrmax = 0;
                    for (var i = GranuleSize - 1; i >= 0; i--) { _xrabs[i] = Math.Abs(_xr[i]); if (_xrabs[i] > _xrmax) _xrmax = _xrabs[i]; }
                    var gi = _gr[gr][ch]; gi.SfbLmax = 21;
                    var maxBits = Math.Min(_meanBits / _channels, 4095);
                    gi.Part23Length = 0; gi.BigValues = 0; gi.Count1 = 0; gi.ScalefacCompress = 0; gi.TableSelect[0] = gi.TableSelect[1] = gi.TableSelect[2] = 0;
                    gi.Region0Count = 0; gi.Region1Count = 0; gi.Part2Length = 0; gi.Preflag = 0; gi.ScalefacScale = 0; gi.Count1TableSelect = 0;
                    if (_xrmax != 0) gi.Part23Length = OuterLoop(maxBits, ix, gi);
                    _resvSize += _meanBits / _channels - gi.Part23Length;
                    gi.GlobalGain = gi.QuantizerStepSize + 210 + MdctHeadroomSteps;
                }
            ResvFrameEnd();
        }

        private int OuterLoop(int maxBits, int[] ix, GrInfo gi)
        {
            gi.QuantizerStepSize = BinSearchStepSize(maxBits, ix, gi);
            gi.Part2Length = 0;                       // no scale factors are sent (all zero, slen 0)
            var huffBits = maxBits - gi.Part2Length;
            var bits = InnerLoop(ix, huffBits, gi);
            gi.Part23Length = gi.Part2Length + bits;
            return gi.Part23Length;
        }

        private int InnerLoop(int[] ix, int maxBits, GrInfo gi)
        {
            int bits;
            if (maxBits < 0) gi.QuantizerStepSize--;
            do
            {
                while (Quantize(ix, ++gi.QuantizerStepSize) > 8192) { }
                CalcRunlen(ix, gi);
                bits = Count1Bitcount(ix, gi);
                Subdivide(gi);
                BigvTabSelect(ix, gi);
                bits += BigvBitcount(ix, gi);
            } while (bits > maxBits && gi.QuantizerStepSize < MaxStepSize);
            return bits;
        }

        private int BinSearchStepSize(int desiredRate, int[] ix, GrInfo gi)
        {
            var next = -120; var count = 120; int bit;
            do
            {
                var half = count / 2;
                if (Quantize(ix, next + half) > 8192) bit = 100000;
                else { CalcRunlen(ix, gi); bit = Count1Bitcount(ix, gi); Subdivide(gi); BigvTabSelect(ix, gi); bit += BigvBitcount(ix, gi); }
                if (bit < desiredRate) count = half; else { next += half; count -= half; }
            } while (count > 1);
            return next;
        }

        private static int Pow34(uint x)
        {
            var cube = (ulong)x * x * x; ulong low = 0, high = 8192;
            while (low < high) { var mid = (low + high + 1) / 2; if (mid * mid * mid * mid <= cube) low = mid; else high = mid - 1; }
            return (int)low;
        }

        private int Quantize(int[] ix, int stepsize)
        {
            if (stepsize > 0)
            {
                var fraction = (ulong)ShineTables.shine_steptab_fraction[stepsize]; var mx = 0;
                for (var i = 0; i < GranuleSize; i++)
                {
                    var ln = (int)(((ulong)_xrabs[i] * fraction + (1UL << 62)) >> 63);
                    ix[i] = ShineTables.shine_int2idx[ln]; if (mx < ix[i]) mx = ix[i];
                }
                return mx;
            }
            var scalei = ShineTables.shine_steptabi[stepsize + 127]; int max;
            if (Mulr(_xrmax, scalei) > 165140) max = 16384;
            else
            {
                max = 0;
                for (var i = 0; i < GranuleSize; i++)
                {
                    var ln = Mulr(Math.Abs(_xr[i]), scalei);
                    ix[i] = ln < 10000 ? ShineTables.shine_int2idx[ln] : Pow34((uint)ln);
                    if (max < ix[i]) max = ix[i];
                }
            }
            return max;
        }

        private static void CalcRunlen(int[] ix, GrInfo gi)
        {
            var i = GranuleSize;
            for (; i > 1 && ix[i - 1] == 0 && ix[i - 2] == 0; i -= 2) { }
            gi.Count1 = 0;
            for (; i > 3; i -= 4)
                if (ix[i - 1] <= 1 && ix[i - 2] <= 1 && ix[i - 3] <= 1 && ix[i - 4] <= 1) gi.Count1++; else break;
            gi.BigValues = i >> 1;
        }

        private static int Count1Bitcount(int[] ix, GrInfo gi)
        {
            int sum0 = 0, sum1 = 0; var i = gi.BigValues << 1;
            for (var k = 0; k < gi.Count1; i += 4, k++)
            {
                int v = ix[i], w = ix[i + 1], x = ix[i + 2], y = ix[i + 3]; var p = v + (w << 1) + (x << 2) + (y << 3);
                var sign = (v != 0 ? 1 : 0) + (w != 0 ? 1 : 0) + (x != 0 ? 1 : 0) + (y != 0 ? 1 : 0);
                sum0 += sign + Huff[32].Len[p]; sum1 += sign + Huff[33].Len[p];
            }
            if (sum0 < sum1) { gi.Count1TableSelect = 0; return sum0; }
            gi.Count1TableSelect = 1; return sum1;
        }

        private static readonly int[][] SubdvTable =
        {
            new[]{0,0}, new[]{0,0}, new[]{0,0}, new[]{0,0}, new[]{0,0}, new[]{0,1}, new[]{1,1}, new[]{1,1}, new[]{1,2}, new[]{2,2}, new[]{2,3}, new[]{2,3},
            new[]{3,4}, new[]{3,4}, new[]{3,4}, new[]{4,5}, new[]{4,5}, new[]{4,6}, new[]{5,6}, new[]{5,6}, new[]{5,7}, new[]{6,7}, new[]{6,7},
        };

        private void Subdivide(GrInfo gi)
        {
            if (gi.BigValues == 0) { gi.Region0Count = 0; gi.Region1Count = 0; return; }
            var sfb = ShineTables.shine_scale_fact_band_index[_sampleRateIndex]; var bigRegion = 2 * gi.BigValues; var anz = 0;
            while (sfb[anz] < bigRegion) anz++;
            int thiscount;
            for (thiscount = SubdvTable[anz][0]; thiscount != 0; thiscount--) if (sfb[thiscount + 1] <= bigRegion) break;
            gi.Region0Count = thiscount; gi.Address1 = sfb[thiscount + 1];
            var baseIdx = gi.Region0Count + 1;
            for (thiscount = SubdvTable[anz][1]; thiscount != 0; thiscount--) if (sfb[baseIdx + thiscount + 1] <= bigRegion) break;
            gi.Region1Count = thiscount; gi.Address2 = sfb[baseIdx + thiscount + 1]; gi.Address3 = bigRegion;
        }

        private void BigvTabSelect(int[] ix, GrInfo gi)
        {
            gi.TableSelect[0] = gi.TableSelect[1] = gi.TableSelect[2] = 0;
            if (gi.Address1 > 0) gi.TableSelect[0] = ChooseTable(ix, 0, gi.Address1);
            if (gi.Address2 > gi.Address1) gi.TableSelect[1] = ChooseTable(ix, gi.Address1, gi.Address2);
            if (gi.BigValues << 1 > gi.Address2) gi.TableSelect[2] = ChooseTable(ix, gi.Address2, gi.BigValues << 1);
        }

        private static int IxMax(int[] ix, int begin, int end) { var m = 0; for (var i = begin; i < end; i++) if (m < ix[i]) m = ix[i]; return m; }

        private static int ChooseTable(int[] ix, int begin, int end)
        {
            var max = IxMax(ix, begin, end); if (max == 0) return 0;
            int c0 = 0, c1 = 0, s0, s1;
            if (max < 15)
            {
                for (var i = 13; i >= 0; i--) if (Huff[i].XLen > max) { c0 = i; break; }
                s0 = CountBit(ix, begin, end, c0);
                switch (c0)
                {
                    case 2: s1 = CountBit(ix, begin, end, 3); if (s1 <= s0) c0 = 3; break;
                    case 5: s1 = CountBit(ix, begin, end, 6); if (s1 <= s0) c0 = 6; break;
                    case 7: s1 = CountBit(ix, begin, end, 8); if (s1 <= s0) { c0 = 8; s0 = s1; } s1 = CountBit(ix, begin, end, 9); if (s1 <= s0) c0 = 9; break;
                    case 10: s1 = CountBit(ix, begin, end, 11); if (s1 <= s0) { c0 = 11; s0 = s1; } s1 = CountBit(ix, begin, end, 12); if (s1 <= s0) c0 = 12; break;
                    case 13: s1 = CountBit(ix, begin, end, 15); if (s1 <= s0) c0 = 15; break;
                }
            }
            else
            {
                max -= 15;
                for (var i = 15; i < 24; i++) if (Huff[i].LinMax >= max) { c0 = i; break; }
                for (var i = 24; i < 32; i++) if (Huff[i].LinMax >= max) { c1 = i; break; }
                s0 = CountBit(ix, begin, end, c0); s1 = CountBit(ix, begin, end, c1);
                if (s1 < s0) c0 = c1;
            }
            return c0;
        }

        private static int BigvBitcount(int[] ix, GrInfo gi)
        {
            var bits = 0; int t;
            if ((t = gi.TableSelect[0]) != 0) bits += CountBit(ix, 0, gi.Address1, t);
            if ((t = gi.TableSelect[1]) != 0) bits += CountBit(ix, gi.Address1, gi.Address2, t);
            if ((t = gi.TableSelect[2]) != 0) bits += CountBit(ix, gi.Address2, gi.Address3, t);
            return bits;
        }

        private static int CountBit(int[] ix, int start, int end, int table)
        {
            if (table == 0) return 0;
            var h = Huff[table]; var ylen = h.YLen; var linbits = h.LinBits; var sum = 0;
            if (table > 15)
            {
                for (var i = start; i < end; i += 2)
                {
                    int x = ix[i], y = ix[i + 1];
                    if (x > 14) { x = 15; sum += linbits; }
                    if (y > 14) { y = 15; sum += linbits; }
                    sum += h.Len[x * ylen + y]; if (x != 0) sum++; if (y != 0) sum++;
                }
            }
            else
                for (var i = start; i < end; i += 2) { int x = ix[i], y = ix[i + 1]; sum += h.Len[x * ylen + y]; if (x != 0) sum++; if (y != 0) sum++; }
            return sum;
        }

        private void ResvFrameEnd()
        {
            _resvDrain = 0;
            if (_channels == 2 && (_meanBits & 1) != 0) _resvSize += 1;
            var over = _resvSize; if (over < 0) over = 0; _resvSize -= over;   // the reservoir is disabled (ResvMax = 0)
            var stuffing = over; var rem = _resvSize % 8;
            if (rem != 0) { stuffing += rem; _resvSize -= rem; }
            if (stuffing == 0) return;
            var g0 = _gr[0][0];
            if (g0.Part23Length + stuffing < 4095) g0.Part23Length += stuffing;
            else
            {
                for (var gr = 0; gr < _granules; gr++)
                    for (var ch = 0; ch < _channels; ch++)
                    {
                        var gi = _gr[gr][ch]; if (stuffing == 0) break;
                        var extra = 4095 - gi.Part23Length; var take = Math.Min(extra, stuffing); gi.Part23Length += take; stuffing -= take;
                    }
                _resvDrain = stuffing;
            }
        }

        // ------------------------------------------------------------------ Huffman tables

        private sealed class HuffTab
        {
            public int XLen, YLen, LinBits, LinMax; public ushort[]? Code; public byte[]? Len;
            public HuffTab(int x, int y, int lb, int lm, ushort[]? c, byte[]? l) { XLen = x; YLen = y; LinBits = lb; LinMax = lm; Code = c; Len = l; }
        }

        private static readonly HuffTab[] Huff =
        {
            new(0,0,0,0,null,null), new(2,2,0,0,ShineTables.t1HB,ShineTables.t1l), new(3,3,0,0,ShineTables.t2HB,ShineTables.t2l), new(3,3,0,0,ShineTables.t3HB,ShineTables.t3l),
            new(0,0,0,0,null,null), new(4,4,0,0,ShineTables.t5HB,ShineTables.t5l), new(4,4,0,0,ShineTables.t6HB,ShineTables.t6l), new(6,6,0,0,ShineTables.t7HB,ShineTables.t7l),
            new(6,6,0,0,ShineTables.t8HB,ShineTables.t8l), new(6,6,0,0,ShineTables.t9HB,ShineTables.t9l), new(8,8,0,0,ShineTables.t10HB,ShineTables.t10l),
            new(8,8,0,0,ShineTables.t11HB,ShineTables.t11l), new(8,8,0,0,ShineTables.t12HB,ShineTables.t12l), new(16,16,0,0,ShineTables.t13HB,ShineTables.t13l),
            new(0,0,0,0,null,null), new(16,16,0,0,ShineTables.t15HB,ShineTables.t15l),
            new(16,16,1,1,ShineTables.t16HB,ShineTables.t16l), new(16,16,2,3,ShineTables.t16HB,ShineTables.t16l), new(16,16,3,7,ShineTables.t16HB,ShineTables.t16l),
            new(16,16,4,15,ShineTables.t16HB,ShineTables.t16l), new(16,16,6,63,ShineTables.t16HB,ShineTables.t16l), new(16,16,8,255,ShineTables.t16HB,ShineTables.t16l),
            new(16,16,10,1023,ShineTables.t16HB,ShineTables.t16l), new(16,16,13,8191,ShineTables.t16HB,ShineTables.t16l),
            new(16,16,4,15,ShineTables.t24HB,ShineTables.t24l), new(16,16,5,31,ShineTables.t24HB,ShineTables.t24l), new(16,16,6,63,ShineTables.t24HB,ShineTables.t24l),
            new(16,16,7,127,ShineTables.t24HB,ShineTables.t24l), new(16,16,8,255,ShineTables.t24HB,ShineTables.t24l), new(16,16,9,511,ShineTables.t24HB,ShineTables.t24l),
            new(16,16,11,2047,ShineTables.t24HB,ShineTables.t24l), new(16,16,13,8191,ShineTables.t24HB,ShineTables.t24l),
            new(1,16,0,0,ShineTables.t32HB,ShineTables.t32l), new(1,16,0,0,ShineTables.t33HB,ShineTables.t33l),
        };

        // ------------------------------------------------------------------ bitstream

        private void PutBits(uint val, int n)
        {
            if (n == 0) return;
            _acc = (_acc << n) | (val & (n == 32 ? 0xFFFFFFFFu : (1u << n) - 1)); _accBits += n;
            while (_accBits >= 8) { _accBits -= 8; _frame.WriteByte((byte)(_acc >> _accBits)); }
            _acc &= (1UL << _accBits) - 1;
        }

        private int BitCount => (int)_frame.Length * 8 + _accBits;

        private void FormatBitstream()
        {
            for (var ch = 0; ch < _channels; ch++)
                for (var gr = 0; gr < _granules; gr++)
                { var pi = _l3Enc[ch][gr]; var pr = _mdct[ch][gr]; for (var i = 0; i < GranuleSize; i++) if (pr[i] < 0 && pi[i] > 0) pi[i] = -pi[i]; }
            EncodeSideInfo();
            EncodeMainData();
        }

        private void EncodeSideInfo()
        {
            PutBits(0x7ff, 11); PutBits((uint)_version, 2); PutBits(1, 2); PutBits(1, 1);       // sync, version, layer III, no CRC
            PutBits((uint)_bitrateIndex, 4); PutBits((uint)(_sampleRateIndex % 3), 2); PutBits((uint)_padding, 1); PutBits(0, 1);
            PutBits((uint)_modeBits, 2); PutBits(0, 2); PutBits(0, 1); PutBits(1, 1); PutBits(0, 2);   // mode, mode_ext, copyright, original, emphasis
            if (_version == 3) { PutBits(0, 9); PutBits(0, _channels == 2 ? 3 : 5); }
            else { PutBits(0, 8); PutBits(0, _channels == 2 ? 2 : 1); }
            if (_version == 3) for (var ch = 0; ch < _channels; ch++) for (var b = 0; b < 4; b++) PutBits(0, 1);   // scfsi
            for (var gr = 0; gr < _granules; gr++)
                for (var ch = 0; ch < _channels; ch++)
                {
                    var gi = _gr[gr][ch];
                    PutBits((uint)gi.Part23Length, 12); PutBits((uint)gi.BigValues, 9); PutBits((uint)gi.GlobalGain, 8);
                    PutBits((uint)gi.ScalefacCompress, _version == 3 ? 4 : 9); PutBits(0, 1);
                    for (var r = 0; r < 3; r++) PutBits((uint)gi.TableSelect[r], 5);
                    PutBits((uint)gi.Region0Count, 4); PutBits((uint)gi.Region1Count, 3);
                    if (_version == 3) PutBits((uint)gi.Preflag, 1);
                    PutBits((uint)gi.ScalefacScale, 1); PutBits((uint)gi.Count1TableSelect, 1);
                }
        }

        private void EncodeMainData()
        {
            for (var gr = 0; gr < _granules; gr++)
                for (var ch = 0; ch < _channels; ch++) HuffmanCodeBits(_l3Enc[ch][gr], _gr[gr][ch]);   // scale factors are all zero with slen 0: nothing to send
            for (var bits = _resvDrain; bits > 0; bits -= 32) PutBits(0, Math.Min(bits, 32));
        }

        private void HuffmanCodeBits(int[] ix, GrInfo gi)
        {
            var sfb = ShineTables.shine_scale_fact_band_index[_sampleRateIndex];
            var bits0 = BitCount; var bigvalues = gi.BigValues << 1;
            var idx = gi.Region0Count + 1; var region1Start = sfb[idx]; idx += gi.Region1Count + 1; var region2Start = sfb[idx];
            for (var i = 0; i < bigvalues; i += 2)
            {
                var t = gi.TableSelect[(i >= region1Start ? 1 : 0) + (i >= region2Start ? 1 : 0)];
                if (t != 0) HuffmanCode(t, ix[i], ix[i + 1]);
            }
            var h = Huff[gi.Count1TableSelect + 32]; var count1End = bigvalues + (gi.Count1 << 2);
            for (var i = bigvalues; i < count1End; i += 4) Count1Code(h, ix[i], ix[i + 1], ix[i + 2], ix[i + 3]);
            var bits = BitCount - bits0; bits = gi.Part23Length - gi.Part2Length - bits;
            if (bits > 0) { var words = bits / 32; var rem = bits % 32; while (words-- > 0) PutBits(~0u, 32); if (rem != 0) PutBits((1u << rem) - 1, rem); }
        }

        private static uint AbsSign(ref int x) { if (x > 0) return 0; x = -x; return 1; }

        private void Count1Code(HuffTab h, int v, int w, int x, int y)
        {
            var sv = AbsSign(ref v); var sw = AbsSign(ref w); var sx = AbsSign(ref x); var sy = AbsSign(ref y);
            var p = v + (w << 1) + (x << 2) + (y << 3); PutBits(h.Code![p], h.Len![p]);
            uint code = 0; var cbits = 0;
            if (v != 0) { code = sv; cbits = 1; }
            if (w != 0) { code = (code << 1) | sw; cbits++; }
            if (x != 0) { code = (code << 1) | sx; cbits++; }
            if (y != 0) { code = (code << 1) | sy; cbits++; }
            PutBits(code, cbits);
        }

        private void HuffmanCode(int tableSelect, int x, int y)
        {
            var sx = AbsSign(ref x); var sy = AbsSign(ref y); var h = Huff[tableSelect]; var ylen = h.YLen;
            if (tableSelect > 15)
            {
                uint linx = 0, liny = 0; var lb = h.LinBits;
                if (x > 14) { linx = (uint)(x - 15); x = 15; }
                if (y > 14) { liny = (uint)(y - 15); y = 15; }
                var idx = x * ylen + y; uint code = h.Code![idx]; var cbits = h.Len![idx]; uint ext = 0; var xbits = 0;
                if (x > 14) { ext |= linx; xbits += lb; }
                if (x != 0) { ext <<= 1; ext |= sx; xbits += 1; }
                if (y > 14) { ext <<= lb; ext |= liny; xbits += lb; }
                if (y != 0) { ext <<= 1; ext |= sy; xbits += 1; }
                PutBits(code, cbits); PutBits(ext, xbits);
            }
            else
            {
                var idx = x * ylen + y; uint code = h.Code![idx]; int cbits = h.Len![idx];
                if (x != 0) { code <<= 1; code |= sx; cbits += 1; }
                if (y != 0) { code <<= 1; code |= sy; cbits += 1; }
                PutBits(code, cbits);
            }
        }
    }
}
