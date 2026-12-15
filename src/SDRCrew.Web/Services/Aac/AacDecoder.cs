using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>What an AudioSpecificConfig (or the DAB+ superframe header) says about the stream.</summary>
    public sealed class AacConfig
    {
        public int SampleRateIndex;        // index into SampleRates of the core (AAC-LC) sampling rate
        public int ChannelConfig = 1;      // 1 mono, 2 stereo (others: first CPE/SCE only)
        public bool Frame960;              // frameLengthFlag: 960-sample frames (DAB+)
        public bool Sbr;                   // SBR present (output rate = 2x core)
        public bool Ps;                    // parametric stereo present (mono core -> stereo output)
        public static readonly int[] SampleRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };
        public int CoreRate => SampleRates[SampleRateIndex];
        public int FrameLength => Frame960 ? 960 : 1024;

        /// <summary>Parses an AudioSpecificConfig (AAC LC, optionally with explicit SBR / PS signalling).</summary>
        public static AacConfig FromAudioSpecificConfig(byte[] asc) => FromBitReader(new AacBitReader(asc, 0, asc.Length));

        /// <summary>Same, reading from a bit reader (LATM carries the config inline); leaves the reader after the config.</summary>
        public static AacConfig FromBitReader(AacBitReader br)
        {
            var c = new AacConfig();
            var aot = br.Read(5); if (aot == 31) aot = 32 + br.Read(6);
            var sf = br.Read(4); if (sf == 15) throw new AacException("explicit sample rate not supported");
            c.SampleRateIndex = sf; c.ChannelConfig = br.Read(4);
            if (aot == 5 || aot == 29)
            {
                c.Sbr = true; c.Ps = aot == 29; var esf = br.Read(4); if (esf == 15) br.Read(24);
                aot = br.Read(5); if (aot == 31) aot = 32 + br.Read(6);
            }
            if (aot != 2) throw new AacException("only AAC-LC is supported (object type " + aot + ")");
            c.Frame960 = br.ReadBool();
            if (br.ReadBool()) br.Read(14);
            br.ReadBool();
            return c;
        }
    }

    /// <summary>
    /// Native AAC-LC decoder (ISO/IEC 14496-3): long/short/start/stop windows, sine and KBD shapes, section data, scale factors, PNS, intensity and M/S stereo, TNS,
    /// pulse data, 1024- and 960-sample frames. SBR and PS are handled by <see cref="AacSbrDecoder"/> when the stream carries them.
    /// Huffman codebooks come from JAAD (public domain); everything else is written from the standard.
    /// </summary>
    public sealed class AacDecoder
    {
        internal sealed class Ics
        {
            public int Sequence, Shape, MaxSfb, NumWindows = 1, NumGroups = 1, NumSwb; public int[] GroupLen = new int[8]; public int[] Swb = null!;
            public bool Short => Sequence == 2;
            public int GlobalGain; public int[] Cb = new int[8 * 64]; public int[] SectEnd = new int[8 * 64]; public float[] Sf = new float[8 * 64];
            public int[] Q = null!; public float[] Spec = null!;
            // tns
            public int[] TnsFilters = new int[8]; public int[,] TnsLen = new int[8, 4], TnsOrder = new int[8, 4]; public bool[,] TnsDir = new bool[8, 4]; public float[,][] TnsCoef = new float[8, 4][];
            public bool TnsPresent;
        }

        private readonly AacConfig _cfg; private readonly int _n, _ns; private readonly int[] _swbLong, _swbShort; private readonly int _numSwbLong, _numSwbShort;
        private readonly List<AacFilterbank> _fbs = new(); private int _fbIndex;
        private static readonly float[] Iq = BuildIq(); private static readonly float[] SfScale = BuildSf();
        private uint _noise = 0x1F2E3D4C;
        public AacSbrDecoder? Sbr { get; private set; }
        /// <summary>Number of output channels of the last frame and the output sampling rate.</summary>
        public int OutChannels { get; private set; } public int OutRate => _cfg.Sbr ? _cfg.CoreRate * 2 : _cfg.CoreRate;
        public AacConfig Config => _cfg;
        public string Diag = "";

        public AacDecoder(AacConfig cfg)
        {
            _cfg = cfg; _n = cfg.FrameLength; _ns = _n / 8;
            var sf = Math.Min(cfg.SampleRateIndex, 11);
            _swbLong = cfg.Frame960 ? Swb960[sf] : SfbTables.SWB_OFFSET_LONG_WINDOW[sf]; _numSwbLong = cfg.Frame960 ? Swb960Count[sf] : SfbTables.SWB_LONG_WINDOW_COUNT[sf];
            _swbShort = cfg.Frame960 ? Swb120[sf] : SfbTables.SWB_OFFSET_SHORT_WINDOW[sf]; _numSwbShort = cfg.Frame960 ? Swb120[sf].Length - 1 : SfbTables.SWB_SHORT_WINDOW_COUNT[sf];
            if (cfg.Sbr) Sbr = new AacSbrDecoder(cfg);
        }

        private static float[] BuildIq() { var t = new float[8192 + 1]; for (var i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(i, 4.0 / 3.0); return t; }
        private static float[] BuildSf() { var t = new float[400]; for (var i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(2.0, 0.25 * (i - 200)); return t; }

        private static readonly int[][] Swb960 =
        {
            new[]{0,4,8,12,16,20,24,28,32,36,40,44,48,52,56,64,72,80,88,96,108,120,132,144,156,172,188,212,240,276,320,384,448,512,576,640,704,768,832,896,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,44,48,52,56,64,72,80,88,96,108,120,132,144,156,172,188,212,240,276,320,384,448,512,576,640,704,768,832,896,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,44,48,52,56,64,72,80,88,100,112,124,140,156,172,192,216,240,268,304,344,384,424,464,504,544,584,624,664,704,744,784,824,864,904,944,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,48,56,64,72,80,88,96,108,120,132,144,160,176,196,216,240,264,292,320,352,384,416,448,480,512,544,576,608,640,672,704,736,768,800,832,864,896,928,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,48,56,64,72,80,88,96,108,120,132,144,160,176,196,216,240,264,292,320,352,384,416,448,480,512,544,576,608,640,672,704,736,768,800,832,864,896,928,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,48,56,64,72,80,88,96,108,120,132,144,160,176,196,216,240,264,292,320,352,384,416,448,480,512,544,576,608,640,672,704,736,768,800,832,864,896,928,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,44,52,60,68,76,84,92,100,108,116,124,136,148,160,172,188,204,220,240,260,284,308,336,364,396,432,468,508,552,600,652,704,768,832,896,960},
            new[]{0,4,8,12,16,20,24,28,32,36,40,44,52,60,68,76,84,92,100,108,116,124,136,148,160,172,188,204,220,240,260,284,308,336,364,396,432,468,508,552,600,652,704,768,832,896,960},
            new[]{0,8,16,24,32,40,48,56,64,72,80,88,100,112,124,136,148,160,172,184,196,212,228,244,260,280,300,320,344,368,396,424,456,492,532,572,616,664,716,772,832,896,960},
            new[]{0,8,16,24,32,40,48,56,64,72,80,88,100,112,124,136,148,160,172,184,196,212,228,244,260,280,300,320,344,368,396,424,456,492,532,572,616,664,716,772,832,896,960},
            new[]{0,8,16,24,32,40,48,56,64,72,80,88,100,112,124,136,148,160,172,184,196,212,228,244,260,280,300,320,344,368,396,424,456,492,532,572,616,664,716,772,832,896,960},
            new[]{0,12,24,36,48,60,72,84,96,108,120,132,144,156,172,188,204,220,236,252,268,288,308,328,348,372,396,420,448,476,508,544,580,620,664,712,764,820,880,944,960},
        };
        private static readonly int[] Swb960Count = { 40, 40, 46, 49, 49, 49, 46, 46, 42, 42, 42, 40 };
        private static readonly int[][] Swb120 =
        {
            new[]{0,4,8,12,16,20,24,32,40,48,64,92,120}, new[]{0,4,8,12,16,20,24,32,40,48,64,92,120}, new[]{0,4,8,12,16,20,24,32,40,48,64,92,120},
            new[]{0,4,8,12,16,20,28,36,44,56,68,80,96,112,120}, new[]{0,4,8,12,16,20,28,36,44,56,68,80,96,112,120}, new[]{0,4,8,12,16,20,28,36,44,56,68,80,96,112,120},
            new[]{0,4,8,12,16,20,24,28,36,44,52,64,76,92,108,120}, new[]{0,4,8,12,16,20,24,28,36,44,52,64,76,92,108,120},
            new[]{0,4,8,12,16,20,24,28,32,40,48,60,72,88,108,120}, new[]{0,4,8,12,16,20,24,28,32,40,48,60,72,88,108,120}, new[]{0,4,8,12,16,20,24,28,32,40,48,60,72,88,108,120},
            new[]{0,4,8,12,16,20,24,28,36,44,52,60,72,88,108,120},
        };
        private static readonly int[] TnsMaxLong = { 31, 31, 34, 40, 42, 51, 46, 46, 42, 42, 42, 39, 39 };
        private static readonly int[] TnsMaxShort = { 9, 9, 10, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14 };

        /// <summary>Decodes one raw AAC access unit. Returns the PCM of every output channel (float, int16 scale) at <see cref="OutRate"/>.</summary>
        public float[][] DecodeFrame(byte[] au, int offset, int length)
        {
            var br = new AacBitReader(au, offset, length); var chans = new List<float[]>(); _fbIndex = 0; var sceTags = new List<(int tag, int idx)>();
            AacSbrDecoder.PendingPayload? sbrPayload = null; int lastElementChannels = 0; float[]? lastL = null, lastR = null;
            while (br.BitsLeft >= 3)
            {
                var id = br.Read(3);
                if (id == 7) break;
                switch (id)
                {
                    case 0: case 3:
                        { var tag = br.Read(4); var ics = new Ics(); DecodeIcs(br, ics, false, null); var pcm = Reconstruct(ics); chans.Add(pcm); sceTags.Add((tag, chans.Count - 1)); lastL = pcm; lastR = null; lastElementChannels = 1; break; }
                    case 1:
                        {
                            br.Read(4); var common = br.ReadBool(); var a = new Ics(); var b = new Ics(); bool[]? ms = null; var msMask = 0;
                            if (common)
                            {
                                ReadIcsInfo(br, a); CopyInfo(a, b); msMask = br.Read(2);
                                if (msMask == 3) throw new AacException("reserved MS mask");
                                ms = new bool[a.NumGroups * a.MaxSfb];
                                if (msMask == 1) for (var i = 0; i < ms.Length; i++) ms[i] = br.ReadBool(); else if (msMask == 2) Array.Fill(ms, true);
                            }
                            DecodeIcs(br, a, common, null); DecodeIcs(br, b, common, a);
                            Diag += $"(common{(common ? 1 : 0)} ms{msMask}:{(ms == null ? 0 : ms.Count(x => x))}/{ms?.Length ?? 0})";
                            Stereo(a, b, ms, msMask != 0);
                            var l = Reconstruct(a); var r = Reconstruct(b); chans.Add(l); chans.Add(r); lastL = l; lastR = r; lastElementChannels = 2; break;
                        }
                    case 4: // DSE
                        { br.Read(4); var align = br.ReadBool(); var cnt = br.Read(8); if (cnt == 255) cnt += br.Read(8); if (align) br.ByteAlign(); br.Skip(cnt * 8); break; }
                    case 5: SkipPce(br); break;
                    case 6: { var p = ReadFil(br); if (p != null) sbrPayload = p; break; }
                    case 2: throw new AacException("coupling channel element not supported");
                    default: throw new AacException("bad element");
                }
            }
            if (lastL == null) throw new AacException("no audio element");
            // several single channel elements (e.g. a stereo pair sent as two SCEs): the channel order is given by the element tags, not by the order in the frame
            if (sceTags.Count == chans.Count && chans.Count > 1) { var ord = sceTags.OrderBy(t => t.tag).Select(t => chans[t.idx]).ToList(); chans = ord; }
            var coreCh = chans.ToArray();
            if (Sbr == null && sbrPayload != null) { _cfg.Sbr = true; Sbr = new AacSbrDecoder(_cfg); }
            if (Sbr != null)
            {
                var o = Sbr.Process(coreCh, sbrPayload, lastElementChannels); Diag += "{" + Sbr.PsInfo + "}";
                OutChannels = o.Length; return o;
            }
            OutChannels = coreCh.Length; return coreCh;
        }

        private static void SkipPce(AacBitReader br)
        {
            br.Read(4 + 2 + 4); int nFront = br.Read(4), nSide = br.Read(4), nBack = br.Read(4), nLfe = br.Read(2), nData = br.Read(3), nCc = br.Read(4);
            if (br.ReadBool()) br.Read(4); if (br.ReadBool()) br.Read(4); if (br.ReadBool()) br.Read(3);
            br.Skip((nFront + nSide + nBack) * 5 + nLfe * 4 + nData * 4 + nCc * 5); br.ByteAlign(); var c = br.Read(8); br.Skip(c * 8);
        }

        private AacSbrDecoder.PendingPayload? ReadFil(AacBitReader br)
        {
            var count = br.Read(4); if (count == 15) count += br.Read(8) - 1;
            var bits = count * 8; var start = br.Pos; AacSbrDecoder.PendingPayload? res = null;
            if (bits >= 4)
            {
                var type = br.Read(4);
                if (type == 13 || type == 14) { br.Pos = start; res = new AacSbrDecoder.PendingPayload { Crc = type == 14, Data = ExtractBits(br, bits), Count = count }; }
            }
            br.Pos = start + bits; return res;
        }

        private static byte[] ExtractBits(AacBitReader br, int bits)
        {
            var o = new byte[(bits + 7) / 8]; var save = br.Pos;
            for (var i = 0; i < bits; i++) if (br.ReadBit() != 0) o[i >> 3] |= (byte)(0x80 >> (i & 7));
            br.Pos = save; return o;
        }

        // ----------------------------------------------------------------- individual channel stream

        private void ReadIcsInfo(AacBitReader br, Ics ics)
        {
            br.Read(1); ics.Sequence = br.Read(2); ics.Shape = br.Read(1);
            ics.NumGroups = 1; Array.Clear(ics.GroupLen); ics.GroupLen[0] = 1;
            if (ics.Sequence == 2)
            {
                ics.MaxSfb = br.Read(4);
                for (var i = 0; i < 7; i++) { if (br.ReadBool()) ics.GroupLen[ics.NumGroups - 1]++; else { ics.NumGroups++; ics.GroupLen[ics.NumGroups - 1] = 1; } }
                ics.NumWindows = 8; ics.Swb = _swbShort; ics.NumSwb = _numSwbShort;
            }
            else
            {
                ics.MaxSfb = br.Read(6); ics.NumWindows = 1; ics.Swb = _swbLong; ics.NumSwb = _numSwbLong;
                if (br.ReadBool()) throw new AacException("predictor / LTP data not supported (AAC-LC only)");
            }
            if (ics.MaxSfb > ics.NumSwb) throw new AacException("max_sfb too large");
        }

        private static void CopyInfo(Ics a, Ics b)
        {
            b.Sequence = a.Sequence; b.Shape = a.Shape; b.MaxSfb = a.MaxSfb; b.NumWindows = a.NumWindows; b.NumGroups = a.NumGroups; b.Swb = a.Swb; b.NumSwb = a.NumSwb; Array.Copy(a.GroupLen, b.GroupLen, 8);
        }

        private void DecodeIcs(AacBitReader br, Ics ics, bool common, Ics? first)
        {
            ics.GlobalGain = br.Read(8);
            if (!common) ReadIcsInfo(br, ics);
            ics.Q = new int[_n]; ics.Spec = new float[_n];
            // section data
            var bits = ics.Short ? 3 : 5; var esc = (1 << bits) - 1; var idx = 0;
            Array.Clear(ics.Cb); Array.Clear(ics.SectEnd);
            for (var g = 0; g < ics.NumGroups; g++)
            {
                var k = 0;
                while (k < ics.MaxSfb)
                {
                    var cb = br.Read(4); if (cb == 12) throw new AacException("codebook 12"); var end = k; int incr;
                    while ((incr = br.Read(bits)) == esc) end += incr; end += incr;
                    if (end > ics.MaxSfb) throw new AacException("section too long");
                    for (; k < end; k++) { ics.Cb[idx] = cb; ics.SectEnd[idx++] = end; }
                }
            }
            ReadScaleFactors(br, ics);
            int[]? pulseOff = null, pulseAmp = null; var pulseN = 0;
            if (br.ReadBool())
            {
                if (ics.Short) throw new AacException("pulse data in short window");
                pulseN = br.Read(2) + 1; var startSfb = br.Read(6); if (startSfb >= ics.NumSwb) throw new AacException("pulse sfb");
                pulseOff = new int[pulseN]; pulseAmp = new int[pulseN]; var pos = ics.Swb[startSfb];
                for (var i = 0; i < pulseN; i++) { pos += br.Read(5); pulseOff[i] = pos; pulseAmp[i] = br.Read(4); }
            }
            ics.TnsPresent = br.ReadBool();
            if (ics.TnsPresent) ReadTns(br, ics);
            if (br.ReadBool()) throw new AacException("gain control not supported");
            var cbs = new HashSet<int>(); for (var i = 0; i < ics.NumGroups * ics.MaxSfb; i++) cbs.Add(ics.Cb[i]); Diag += $"<cb {string.Join(',', cbs)} pulse{pulseN}>";
            ReadSpectrum(br, ics, pulseN, pulseOff, pulseAmp);
        }

        internal void ReadScaleFactors(AacBitReader br, Ics ics)
        {
            var gain = ics.GlobalGain; var isPos = 0; var noise = ics.GlobalGain - 90; var firstNoise = true; var idx = 0;
            for (var g = 0; g < ics.NumGroups; g++)
            {
                for (var sfb = 0; sfb < ics.MaxSfb;)
                {
                    var end = ics.SectEnd[idx]; var cb = ics.Cb[idx];
                    if (cb == 0) for (; sfb < end; sfb++, idx++) ics.Sf[idx] = 0;
                    else if (cb == 14 || cb == 15)
                        for (; sfb < end; sfb++, idx++) { isPos += AacHuffman.DecodeScaleFactor(br) - 60; var t = Math.Clamp(isPos, -155, 100); ics.Sf[idx] = SfScale[-t + 200]; }
                    else if (cb == 13)
                        for (; sfb < end; sfb++, idx++)
                        {
                            if (firstNoise) { noise += br.Read(9) - 256; firstNoise = false; } else noise += AacHuffman.DecodeScaleFactor(br) - 60;
                            var t = Math.Clamp(noise, -100, 155); ics.Sf[idx] = SfScale[t + 200];
                        }
                    else
                        for (; sfb < end; sfb++, idx++)
                        {
                            gain += AacHuffman.DecodeScaleFactor(br) - 60; if (gain < 0 || gain > 255 + 100) throw new AacException("scalefactor out of range");
                            ics.Sf[idx] = SfScale[Math.Clamp(gain - 100 + 200, 0, 399)];
                        }
                }
            }
        }

        internal void ReadTns(AacBitReader br, Ics ics)
        {
            int[] bits = ics.Short ? new[] { 1, 4, 3 } : new[] { 2, 6, 5 };
            for (var w = 0; w < ics.NumWindows; w++)
            {
                ics.TnsFilters[w] = br.Read(bits[0]);
                if (ics.TnsFilters[w] == 0) continue;
                var res = br.ReadBit();
                for (var f = 0; f < ics.TnsFilters[w]; f++)
                {
                    ics.TnsLen[w, f] = br.Read(bits[1]); var order = br.Read(bits[2]);
                    if (order > (ics.Short ? 7 : 20)) throw new AacException("TNS order");
                    ics.TnsOrder[w, f] = order;
                    if (order == 0) continue;
                    ics.TnsDir[w, f] = br.ReadBool(); var compress = br.ReadBit(); var len = res + 3 - compress; var table = TnsTables.TNS_TABLES[2 * compress + res];
                    var c = new float[order]; for (var i = 0; i < order; i++) c[i] = -table[br.Read(len)]; // JAAD lists the table with the opposite sign of the standard
                    ics.TnsCoef[w, f] = c;
                }
            }
        }

        private void ReadSpectrum(AacBitReader br, Ics ics, int pulseN, int[]? pulseOff, int[]? pulseAmp)
        {
            var q = ics.Q; var buf = new int[4]; var idx = 0; var groupOff = 0; var wl = ics.Short ? _ns : _n;
            for (var g = 0; g < ics.NumGroups; g++)
            {
                var groupLen = ics.GroupLen[g];
                for (var sfb = 0; sfb < ics.MaxSfb; sfb++, idx++)
                {
                    var cb = ics.Cb[idx]; var start = ics.Swb[sfb]; var width = ics.Swb[sfb + 1] - start;
                    if (cb == 0 || cb >= 13) continue;
                    if (cb == 13) continue; // noise filled later
                    var n = cb >= 5 ? 2 : 4;
                    for (var w = 0; w < groupLen; w++)
                    {
                        var off = groupOff + w * wl + start;
                        for (var k = 0; k < width; k += n) { AacHuffman.DecodeSpectral(br, cb, buf); for (var j = 0; j < n; j++) q[off + k + j] = buf[j]; }
                    }
                }
                groupOff += groupLen * wl;
            }
            for (var i = 0; i < pulseN; i++)
            {
                var k = pulseOff![i]; if (k >= _n) throw new AacException("pulse position");
                if (!InCodedBand(ics, k)) continue; // a pulse outside a coded band is ignored (as the reference decoders do)
                if (q[k] > 0) q[k] += pulseAmp![i]; else q[k] -= pulseAmp![i];
            }
            Dequantize(ics);
        }

        /// <summary>Inverse quantisation (|x|^(4/3)), scale factor application and noise substitution of the integer spectrum <c>ics.Q</c> into <c>ics.Spec</c>.</summary>
        internal void Dequantize(Ics ics)
        {
            var q = ics.Q; var wl = ics.Short ? _ns : _n; var idx = 0; var groupOff = 0;
            for (var g = 0; g < ics.NumGroups; g++)
            {
                var groupLen = ics.GroupLen[g];
                for (var sfb = 0; sfb < ics.MaxSfb; sfb++, idx++)
                {
                    var cb = ics.Cb[idx]; var start = ics.Swb[sfb]; var width = ics.Swb[sfb + 1] - start; var sf = ics.Sf[idx];
                    for (var w = 0; w < groupLen; w++)
                    {
                        var off = groupOff + w * wl + start;
                        if (cb == 0 || cb == 14 || cb == 15) continue;
                        if (cb == 13)
                        {
                            double e = 0;
                            for (var k = 0; k < width; k++) { _noise = _noise * 1664525u + 1013904223u; var v = (float)(int)_noise; ics.Spec[off + k] = v; e += (double)v * v; }
                            var s = (float)(sf / Math.Sqrt(e)); for (var k = 0; k < width; k++) ics.Spec[off + k] *= s;
                        }
                        else for (var k = 0; k < width; k++) { var v = q[off + k]; ics.Spec[off + k] = (v >= 0 ? Iq[Math.Min(v, 8192)] : -Iq[Math.Min(-v, 8192)]) * sf; }
                    }
                }
                groupOff += groupLen * wl;
            }
        }

        private static bool InCodedBand(Ics ics, int k)
        {
            for (var sfb = 0; sfb < ics.MaxSfb; sfb++) if (k >= ics.Swb[sfb] && k < ics.Swb[sfb + 1]) { var cb = ics.Cb[sfb]; return cb != 0 && cb < 13; }
            return false;
        }

        // ----------------------------------------------------------------- stereo tools, TNS, filterbank

        internal void Stereo(Ics a, Ics b, bool[]? ms, bool msPresent)
        {
            var wl = a.Short ? _ns : _n; var idx = 0; var groupOff = 0;
            for (var g = 0; g < a.NumGroups; g++)
            {
                for (var sfb = 0; sfb < a.MaxSfb; sfb++, idx++)
                {
                    var start = a.Swb[sfb]; var width = a.Swb[sfb + 1] - start; var cbr = b.Cb[idx];
                    if (cbr == 14 || cbr == 15)
                    {
                        // intensity stereo: the right channel is the scaled left one
                        var sign = cbr == 14 ? 1f : -1f; if (msPresent && ms![idx]) sign = -sign; var scale = sign * b.Sf[idx];
                        for (var w = 0; w < a.GroupLen[g]; w++) { var off = groupOff + w * wl + start; for (var k = 0; k < width; k++) b.Spec[off + k] = a.Spec[off + k] * scale; }
                    }
                    else if (msPresent && ms![idx] && a.Cb[idx] < 13 && cbr < 13)
                    {
                        for (var w = 0; w < a.GroupLen[g]; w++)
                        {
                            var off = groupOff + w * wl + start;
                            for (var k = 0; k < width; k++) { var l = a.Spec[off + k]; var r = b.Spec[off + k]; a.Spec[off + k] = l + r; b.Spec[off + k] = l - r; }
                        }
                    }
                }
                groupOff += a.GroupLen[g] * wl;
            }
        }

        private void ApplyTns(Ics ics)
        {
            var wl = ics.Short ? _ns : _n; var sfi = Math.Min(_cfg.SampleRateIndex, 12);
            var maxBands = ics.Short ? TnsMaxShort[sfi] : TnsMaxLong[sfi];
            for (var w = 0; w < ics.NumWindows; w++)
            {
                var bottom = ics.NumSwb;
                for (var f = 0; f < ics.TnsFilters[w]; f++)
                {
                    var top = bottom; bottom = Math.Max(top - ics.TnsLen[w, f], 0); var order = ics.TnsOrder[w, f];
                    if (order == 0) continue;
                    var coef = ics.TnsCoef[w, f]; var lpc = new float[order + 1]; lpc[0] = 1;
                    var tmp = new float[order + 1];
                    for (var m = 1; m <= order; m++)
                    {
                        var k = coef[m - 1]; Array.Copy(lpc, tmp, order + 1);
                        for (var i = 1; i < m; i++) lpc[i] = tmp[i] + k * tmp[m - i];
                        lpc[m] = k;
                    }
                    var s0 = ics.Swb[Math.Min(Math.Min(bottom, maxBands), ics.MaxSfb)]; var s1 = ics.Swb[Math.Min(Math.Min(top, maxBands), ics.MaxSfb)];
                    var size = s1 - s0; if (size <= 0) continue;
                    var dir = ics.TnsDir[w, f]; var baseOff = w * wl;
                    for (var m = 0; m < size; m++)
                    {
                        var pos = dir ? s1 - 1 - m : s0 + m; double acc = ics.Spec[baseOff + pos];
                        for (var i = 1; i <= order && i <= m; i++) acc -= lpc[i] * ics.Spec[baseOff + (dir ? pos + i : pos - i)];
                        ics.Spec[baseOff + pos] = (float)acc;
                    }
                }
            }
        }

        // ----------------------------------------------------------------- hooks for the DRM AAC decoder (DrmAacDecoder drives the syntax itself and reuses the rest)

        internal int FrameLength => _n;
        internal int ShortLength => _ns;

        /// <summary>Starts a frame: the next reconstructed channel uses the first filterbank again.</summary>
        internal void BeginFrame() { _fbIndex = 0; Diag = ""; }

        /// <summary>Sets the window / scale factor band geometry of an individual channel stream from its window sequence (the caller has read max_sfb and the grouping).</summary>
        internal void SetWindowGeometry(Ics ics)
        {
            if (ics.Sequence == 2) { ics.NumWindows = 8; ics.Swb = _swbShort; ics.NumSwb = _numSwbShort; }
            else { ics.NumWindows = 1; ics.Swb = _swbLong; ics.NumSwb = _numSwbLong; }
            if (ics.MaxSfb > ics.NumSwb) throw new AacException("max_sfb too large");
        }

        internal float[] Reconstruct(Ics ics)
        {
            Diag += $"[seq{ics.Sequence} sh{ics.Shape} tns{(ics.TnsPresent ? 1 : 0)}]";
            if (ics.TnsPresent) ApplyTns(ics);
            while (_fbs.Count <= _fbIndex) _fbs.Add(new AacFilterbank(_n));
            var fb = _fbs[_fbIndex++]; var pcm = new float[_n];
            fb.Process(ics.Sequence, ics.Shape, ics.Spec, pcm, 0);
            return pcm;
        }
    }
}
