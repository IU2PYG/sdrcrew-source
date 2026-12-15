using System;
using System.Collections.Generic;
using SDRCrew.Web.Models.Dab;

namespace SDRCrew.Web.Services.Dab
{
    // Live, per-CIF MSC decode state for ONE selected sub-channel - the same pipeline
    // DabEngine.DecodeAudioAsync runs against a file (deinterleave -> EEP/UEP deconvolve ->
    // energy dispersal -> 5-CIF superframe -> Reed-Solomon -> AAC access-unit extraction ->
    // LATM framing, all individually cross-validated against dab-cmdline - README
    // "Aggiornamento 22/23"), factored out so the live ReadLoop can feed it one CIF at a time as
    // the tuner streams, instead of only being usable against a pre-recorded file.
    public class DabMscLiveDecoder
    {
        private readonly DabTimeDeinterleaver _deinterleaver;
        private readonly bool[]? _indexTable;
        private readonly int _infoBits;
        private readonly int _bitRate;
        private readonly int _startCu;
        private readonly int _lengthCu;
        private readonly DabReedSolomon _rs = new(8, 0x11D, 0, 1, 10);
        private readonly byte[] _superframeBytes;
        private int _blockFillIndex;
        private int _blocksInBuffer;

        /// <summary>Diagnostics: CIFs fed, superframes decoded and superframes rejected by the Reed-Solomon check.</summary>
        public int CifsPushed { get; private set; }
        public int SuperframesOk { get; private set; }
        public int SuperframesFailed { get; private set; }
        public string Trace { get; private set; } = "";

        // superframe alignment: once found it is kept through a couple of bad superframes, because it moves only when CIFs are lost
        private bool _aligned; private int _misses; private int _auCount;
        /// <summary>Duration, in 48 kHz samples, of each lost frame reported by PushCif as an empty array.</summary>
        public int LostFrameSamples { get; private set; }
        /// <summary>CIFs were skipped: look for the superframe start again.</summary>
        public void LoseAlignment() { _aligned = false; _misses = 0; _blocksInBuffer = Math.Min(_blocksInBuffer, 4); }

        private bool _lastWasOk; private int _okRun; private double _emaMean;
        public bool IsValid { get; }
        /// <summary>Classic DAB (MPEG Layer II): each CIF carries one complete audio frame (no Reed-Solomon superframe); PushCif returns that frame as it is.</summary>
        public bool IsMp2 { get; }
        /// <summary>A packet mode data sub-channel: PushCif returns the decoded bytes of each CIF as they are.</summary>
        public bool IsData { get; }
        public DabAudioStreamParams? StreamParams { get; private set; }

        // PAD bytes (DLS/MOT Slideshow) from the access units produced by the most recent
        // PushCif call - empty on almost every call (PAD is per-AU and optional), read by
        // DabEngine's live loop right after PushCif returns, same pattern as StreamParams.
        public List<byte[]> LastPadFragments { get; } = new();

        public DabMscLiveDecoder(DabSubChannelInfo sub, bool mp2 = false, bool data = false)
        {
            IsMp2 = mp2;
            IsData = data;
            _bitRate = sub.BitRateKbps;
            _startCu = sub.StartAddrCu;
            _lengthCu = sub.LengthCu;
            _indexTable = sub.ShortForm
                ? DabMscProtection.BuildUepIndexTable(_bitRate, sub.ProtLevel, out _infoBits)
                : DabMscProtection.BuildEepIndexTable(_bitRate, sub.ProtLevel, out _infoBits);
            IsValid = _indexTable != null;
            _deinterleaver = new DabTimeDeinterleaver(_lengthCu * 64);
            _superframeBytes = new byte[(_bitRate / 8) * 120];
        }

        // cifRaw: one full CIF's worth of raw (pre-quantized) differential values, 55296 doubles,
        // in the same block-major [real 0..1535, imag 0..1535] per-symbol layout DabEngine
        // already uses for both FIC and file-based MSC decode - this sub-channel's own slice is
        // extracted internally via startCu/lengthCu. Returns any LATM-wrapped AAC access units
        // produced this CIF (almost always none - only non-empty once every 5 CIFs, and only when
        // that superframe's Reed-Solomon correction succeeds).
        public List<byte[]> PushCif(double[] cifRaw)
        {
            var result = new List<byte[]>();
            LastPadFragments.Clear();
            if (_indexTable == null) return result;
            CifsPushed++;

            var fragment = new double[_lengthCu * 64];
            System.Array.Copy(cifRaw, _startCu * 64, fragment, 0, fragment.Length);
            if (Environment.GetEnvironmentVariable("DAB_LOG_MSC") == "1")
            {
                double sum = 0; for (var i = 0; i < fragment.Length; i++) sum += Math.Abs(fragment[i]);
                var mean = sum / fragment.Length;
                if (_emaMean == 0) _emaMean = mean;
                if (mean < 0.6 * _emaMean || mean > 1.6 * _emaMean) Console.WriteLine($"[DAB msc] cif {CifsPushed}: level {mean:F3} vs usual {_emaMean:F3}");
                else _emaMean = 0.95 * _emaMean + 0.05 * mean;
            }
            var soft = DabEngine.QuantizeSoftBits(fragment);
            var deinterleaved = _deinterleaver.Push(soft);
            if (deinterleaved == null) return result; // still filling the 16-CIF interleaver history

            var decoded = DabMscProtection.Deconvolve(deinterleaved, _indexTable, _infoBits, out _);
            DabEnergyDispersal.Descramble(decoded, 0, decoded.Length);

            var nbytesPerCif = 24 * _bitRate / 8;
            for (var i = 0; i < nbytesPerCif; i++)
            {
                byte b = 0;
                for (var bit = 0; bit < 8; bit++) b = (byte)((b << 1) | decoded[i * 8 + bit]);
                _superframeBytes[(IsMp2 || IsData ? 0 : _blockFillIndex * nbytesPerCif) + i] = b;
            }
            if (IsData)
            {
                result.Add(_superframeBytes.AsSpan(0, nbytesPerCif).ToArray());
                return result;
            }
            if (IsMp2)
            {
                // one 24 ms logical frame = one MP2 frame, starting right at the first byte of the CIF's slice
                var frame = new byte[nbytesPerCif];
                Array.Copy(_superframeBytes, 0, frame, 0, nbytesPerCif);
                var good = frame[0] == 0xFF && (frame[1] & 0xF0) == 0xF0;
                if (good) SuperframesOk++; else SuperframesFailed++;
                if (Trace.Length < 600) Trace += good ? '.' : 'x';
                if (good) result.Add(frame);
                else if (SuperframesOk > 0) { LostFrameSamples = 1152; result.Add(Array.Empty<byte>()); }
                return result;
            }
            _blocksInBuffer++;
            _blockFillIndex = (_blockFillIndex + 1) % 5;

            if (_blocksInBuffer < 5) return result;

            var superframeStart = _blockFillIndex * nbytesPerCif;
            var rsDims = _bitRate / 8;
            var outVector = new byte[rsDims * 110];
            var rsIn = new byte[120];
            for (var j = 0; j < rsDims; j++)
            {
                for (var k = 0; k < 120; k++)
                    rsIn[k] = _superframeBytes[(superframeStart + j + k * rsDims) % (rsDims * 120)];
                var rsOut = new byte[110];
                // a codeword beyond repair costs only the access units it touches (their CRC tells), not the whole superframe: take it as received
                var ler = _rs.Decode(rsIn, rsOut, 135);
                for (var k = 0; k < 110; k++) outVector[j + k * rsDims] = ler < 0 ? rsIn[k] : rsOut[k];
            }

            // the fire code tells whether these five CIFs are a superframe (all zeroes would pass it too)
            var isStart = (outVector[3] != 0 || outVector[4] != 0) && DabFirecode.Check(outVector, 0);
            if (!isStart)
            {
                if (_aligned && _misses < 2)
                {
                    // same alignment, this superframe is simply bad: drop it whole and keep its time
                    _misses++; _blocksInBuffer = 0;
                    if (_auCount > 0) { LostFrameSamples = 5760 / _auCount; for (var i = 0; i < _auCount; i++) result.Add(Array.Empty<byte>()); }
                }
                else { _aligned = false; _blocksInBuffer = 4; } // shift one CIF and look again
                SuperframesFailed++; if (Trace.Length < 600) Trace += 'x';
                if (Environment.GetEnvironmentVariable("DAB_LOG_MSC") == "1" && _lastWasOk) Console.WriteLine($"[DAB msc] cif {CifsPushed}: superframe failed after {_okRun} good");
                _lastWasOk = false; _okRun = 0;
                return result;
            }

            _blocksInBuffer = 0; _aligned = true; _misses = 0;
            var usable = DabSuperframeParser.ExtractAccessUnits(outVector, out _).Count; // for the counters: a header alone is not a good superframe
            if (usable > 0) SuperframesOk++; else SuperframesFailed++;
            if (Trace.Length < 600) Trace += usable > 0 ? '.' : 'x';
            if (Environment.GetEnvironmentVariable("DAB_LOG_MSC") == "1" && !_lastWasOk) Console.WriteLine($"[DAB msc] cif {CifsPushed}: superframe ok again");
            _lastWasOk = true; _okRun++;
            var aus = DabSuperframeParser.ExtractAccessUnits(outVector, out var sp, keepLost: true);
            StreamParams = sp;
            _auCount = aus.Count;
            if (_auCount > 0) LostFrameSamples = 5760 / _auCount;
            foreach (var au in aus)
            {
                if (au.Frame.Length == 0) { result.Add(Array.Empty<byte>()); continue; }
                result.Add(DabAacFramer.BuildLatmFrame(au.Frame.Length, sp, au.Frame));
                if (au.Pad != null) LastPadFragments.Add(au.Pad);
            }
            return result;
        }
    }
}
