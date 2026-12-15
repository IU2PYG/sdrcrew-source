using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Lora.Native
{
    /// <summary>One LoRa frame found by the native receiver.</summary>
    public sealed class LoraPacket
    {
        public byte[] Payload = Array.Empty<byte>();
        public bool HasCrc, CrcValid;
        public double SnrDb, Cfo;                 // preamble SNR estimate (dB), carrier offset in bins
        public int SpreadingFactor, BandwidthHz, CodingRate, SyncWord;
        public double FrequencyHz;                // filled in by the multi-channel receiver
    }

    /// <summary>Radix-2 FFT with cached twiddles.</summary>
    internal static class LoraFft
    {
        private static readonly Dictionary<int, Complex[]> Twiddles = new();

        public static void Forward(Complex[] a, int n)
        {
            Complex[] tw; lock (Twiddles) { if (!Twiddles.TryGetValue(n, out tw!)) { tw = new Complex[n / 2]; for (var k = 0; k < n / 2; k++) tw[k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * k / n); Twiddles[n] = tw; } }
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit;
                if (i < j) (a[i], a[j]) = (a[j], a[i]);
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var half = len >> 1; var step = n / len;
                for (var i = 0; i < n; i += len)
                    for (var k = 0; k < half; k++)
                    {
                        var u = a[i + k]; var v = a[i + k + half] * tw[k * step];
                        a[i + k] = u + v; a[i + k + half] = u - v;
                    }
            }
        }
    }

    /// <summary>
    /// LoRa chirp spread spectrum demodulator for one spreading factor / bandwidth / sync word, working on complex baseband at <c>os</c> times the bandwidth.
    /// Chain: preamble detection by dechirping and FFT, fractional carrier and timing estimates from the preamble, network id and 2.25 down chirps for the integer offset,
    /// then symbol demodulation, Gray mapping, diagonal deinterleaving, Hamming decoding, header (explicit) / whitening / CRC-16.
    /// Written from the published description of the LoRa physical layer (Tapparel et al., gr-lora_sdr; Robyns et al.).
    /// </summary>
    public sealed class LoraDemodulator
    {
        public event Action<LoraPacket>? PacketReceived;
        public long Frames { get; private set; }
        /// <summary>Diagnostics: one line per frame start / header (tests and the log).</summary>
        public Action<string>? Trace { get; set; }
        /// <summary>Diagnostics: the strongest FFT bin of every payload symbol of the current frame (when set).</summary>
        public List<int>? DebugBins { get; set; }

        private enum State { Detect, Sync, Payload }
        private const int NetId1 = 0, NetId2 = 1, Down1 = 2, Down2 = 3, Quarter = 4;

        private readonly int _sf, _n, _os, _sps, _bw, _nUpReq, _upUse, _preamble;
        private readonly int _syncWord; private readonly int _sync0, _sync1;
        private readonly Complex[] _up, _down;
        private readonly ushort[] _demapPay, _demapHdr;
        private Complex[] _ring = new Complex[1 << 16]; private int _head, _tail;

        private State _state; private int _symbolCnt; private int _binIdx;
        private readonly int[] _preambUpVals; private readonly Complex[] _preambleRaw, _preambleUp, _inDown, _symbCorr, _cfoCorr, _fftA, _fftB, _cfoFft;
        private readonly double[] _mag;
        private readonly int[] _netIds = new int[2];
        private int _kHat, _downVal, _cfoInt; private double _cfoFrac, _stoFrac, _sfoHat, _sfoCum; private bool _estDone;
        private double _snr, _cfo; private int _detSync;
        private Complex[] _demodDown;

        private int _payloadSymbolCnt, _totalPayloadSymbols, _payCr, _payLen; private bool _receivedHead, _ldro, _isHeader, _payHasCrc;
        private readonly List<double[]> _block = new(); private readonly List<byte> _nibbles = new();
        private readonly List<double[]> _hdrMags = new(), _allMags = new(); private int _rot, _rotGuess;

        /// <summary>Frequency (Hz) of the channel this demodulator listens on; copied into every packet.</summary>
        public double ChannelFrequencyHz { get; set; }
        /// <summary>Carrier frequency (Hz), used to turn the carrier offset into a sampling clock offset.</summary>
        public double CarrierHz { get; set; }

        /// <param name="syncWord">the LoRa sync byte (0x12 private, 0x34 LoRaWAN); 0 accepts any</param>
        public LoraDemodulator(int sf, int bwHz, int os, int syncWord = 0, int preambleLen = 8)
        {
            if (sf < 5 || sf > 12) throw new ArgumentOutOfRangeException(nameof(sf));
            _sf = sf; _n = 1 << sf; _os = os; _sps = _n * os; _bw = bwHz; _syncWord = syncWord; _preamble = preambleLen;
            _sync0 = ((syncWord & 0xF0) >> 4) << 3; _sync1 = (syncWord & 0x0F) << 3;
            _nUpReq = preambleLen - 3; _upUse = _nUpReq - 1;
            _up = new Complex[_n]; _down = new Complex[_n]; BuildUp(_up, 0, _sf); for (var i = 0; i < _n; i++) _down[i] = Complex.Conjugate(_up[i]);
            _demapPay = new ushort[_n]; _demapHdr = new ushort[_n];
            for (var k = 0; k < _n; k++) { var v = (k + _n - 1) % _n; _demapPay[k] = (ushort)(v ^ (v >> 1)); var h = v / 4; _demapHdr[k] = (ushort)(h ^ (h >> 1)); }
            _preambUpVals = new int[_nUpReq]; _preambleRaw = new Complex[_nUpReq * _n]; _preambleUp = new Complex[_nUpReq * _n];
            _inDown = new Complex[_n]; _symbCorr = new Complex[_n]; _cfoCorr = new Complex[_n]; _fftA = new Complex[2 * _n]; _fftB = new Complex[2 * _n];
            _cfoFft = new Complex[_upUse * _n]; _mag = new double[2 * _n]; _demodDown = new Complex[_n];
            ResetState();
        }

        /// <summary>Whether the symbol time is long enough to need low data rate optimisation (more than 16 ms).</summary>
        public bool UsesLdro => (double)_n * 1000.0 / _bw > 16.0;

        private int Avail => _tail - _head;

        /// <summary>Feeds baseband samples (already filtered to the channel, at <c>os</c> times the bandwidth).</summary>
        public void Process(Complex[] samples, int count)
        {
            if (_tail + count > _ring.Length)
            {
                if (_head > 0) { Array.Copy(_ring, _head, _ring, 0, _tail - _head); _tail -= _head; _head = 0; }
                if (_tail + count > _ring.Length) Array.Resize(ref _ring, Math.Max(_ring.Length * 2, _tail + count));
            }
            Array.Copy(samples, 0, _ring, _tail, count); _tail += count;
            Run();
        }

        private static long Mod(long a, long b) => ((a % b) + b) % b;
        private static int RoundAway(double x) => x > 0 ? (int)(x + 0.5) : (int)Math.Ceiling(x - 0.5);

        private static void BuildUp(Complex[] chirp, int id, int sf)
        {
            double n = 1 << sf; var fold = (int)(n - id);
            for (var k = 0; k < (int)n; k++)
            {
                var phase = k < fold ? 2 * Math.PI * (k * (double)k / (2 * n) + ((double)id / n - 0.5) * k) : 2 * Math.PI * (k * (double)k / (2 * n) + ((double)id / n - 1.5) * k);
                chirp[k] = new Complex(Math.Cos(phase), Math.Sin(phase));
            }
        }

        private void ResetState()
        {
            _state = State.Detect; _symbolCnt = 1; _binIdx = 0; _kHat = 0; _stoFrac = 0; _cfoFrac = 0; _cfoInt = 0; _sfoHat = 0; _sfoCum = 0; _estDone = false;
            _downVal = 0; _netIds[0] = _netIds[1] = 0; _payloadSymbolCnt = 0; _totalPayloadSymbols = 0; _receivedHead = false; _ldro = false; _isHeader = true;
            _block.Clear(); _nibbles.Clear(); _hdrMags.Clear(); _allMags.Clear(); _rot = 0; _rotGuess = 0;
        }

        private void Run()
        {
            var need = _sps + 2 * _os;
            while (Avail >= need)
            {
                for (var ii = 0; ii < _n; ii++)
                {
                    long idx = _os / 2 + (long)_os * ii - RoundAway(_stoFrac * _os); if (idx < 0) idx = 0;
                    if (idx >= Avail) return;
                    _inDown[ii] = _ring[_head + idx];
                }
                long consume = _sps;
                switch (_state)
                {
                    case State.Detect: consume = StepDetect(); break;
                    case State.Sync: consume = StepSync(); break;
                    case State.Payload: consume = StepPayload(); break;
                }
                if (consume > 0 && consume <= Avail) _head += (int)consume; else break;
            }
            if (_head > (1 << 17)) { Array.Copy(_ring, _head, _ring, 0, _tail - _head); _tail -= _head; _head = 0; }
        }

        private int ArgMax(Complex[] samples, Complex[] reference)
        {
            for (var i = 0; i < _n; i++) _fftA[i] = samples[i] * reference[i];
            LoraFft.Forward(_fftA, _n);
            double best = -1, total = 0; var idx = 0;
            for (var i = 0; i < _n; i++) { var m = _fftA[i].Real * _fftA[i].Real + _fftA[i].Imaginary * _fftA[i].Imaginary; total += m; if (m > best) { best = m; idx = i; } }
            return total > 0 ? idx : -1;
        }

        private long StepDetect()
        {
            var binNew = ArgMax(_inDown, _down);
            if (binNew >= 0 && Math.Abs(Mod(Math.Abs((long)binNew - _binIdx) + 2, _n) - 2) <= 2)
            {
                if (_symbolCnt == 1 && _binIdx != -1) _preambUpVals[0] = _binIdx;
                _preambUpVals[_symbolCnt] = binNew; Array.Copy(_inDown, 0, _preambleRaw, _n * _symbolCnt, _n); _symbolCnt++;
            }
            else { Array.Copy(_inDown, 0, _preambleRaw, 0, _n); _symbolCnt = 1; }
            _binIdx = binNew;
            if (_symbolCnt == _nUpReq)
            {
                _state = State.Sync; _symbolCnt = NetId1; _estDone = false;
                var counts = new Dictionary<int, int>(); var res = -1; var mx = 0;
                foreach (var v in _preambUpVals) { counts.TryGetValue(v, out var c); counts[v] = ++c; if (c > mx) { mx = c; res = v; } }
                _kHat = res;
                return (long)_os * (_n - _kHat);
            }
            return _sps;
        }

        private double EstimateCfoFrac(int offset)
        {
            var k0 = new int[_upUse]; var k0Mag = new double[_upUse];
            for (var i = 0; i < _upUse; i++)
            {
                for (var j = 0; j < _n; j++) _fftA[j] = _preambleRaw[offset + _n * i + j] * _down[j];
                LoraFft.Forward(_fftA, _n);
                double best = -1; var bi = 0;
                for (var j = 0; j < _n; j++) { _cfoFft[i * _n + j] = _fftA[j]; var m = _fftA[j].Real * _fftA[j].Real + _fftA[j].Imaginary * _fftA[j].Imaginary; if (m > best) { best = m; bi = j; } }
                k0[i] = bi; k0Mag[i] = best;
            }
            var bestSym = 0; for (var i = 1; i < _upUse; i++) if (k0Mag[i] > k0Mag[bestSym]) bestSym = i;
            var idxMax = k0[bestSym]; Complex cum = Complex.Zero;
            for (var i = 0; i < _upUse - 1; i++) cum += _cfoFft[idxMax + _n * i] * Complex.Conjugate(_cfoFft[idxMax + _n * (i + 1)]);
            var cfo = -Math.Atan2(cum.Imaginary, cum.Real) / (2 * Math.PI);
            for (var k = 0; k < _upUse * _n; k++) _preambleUp[k] = _preambleRaw[offset + k] * Complex.FromPolarCoordinates(1, -2 * Math.PI * cfo / _n * k);
            return cfo;
        }

        private double EstimateStoFrac()
        {
            Array.Clear(_mag, 0, _mag.Length);
            for (var i = 0; i < _upUse; i++)
            {
                for (var j = 0; j < _n; j++) _fftB[j] = _preambleUp[_n * i + j] * _down[j];
                for (var j = _n; j < 2 * _n; j++) _fftB[j] = Complex.Zero;
                LoraFft.Forward(_fftB, 2 * _n);
                for (var j = 0; j < 2 * _n; j++) _mag[j] += _fftB[j].Real * _fftB[j].Real + _fftB[j].Imaginary * _fftB[j].Imaginary;
            }
            var k0 = 0; for (var j = 1; j < 2 * _n; j++) if (_mag[j] > _mag[k0]) k0 = j;
            double y1 = _mag[(int)Mod(k0 - 1, 2 * _n)], y0 = _mag[k0], y2 = _mag[(int)Mod(k0 + 1, 2 * _n)];
            var u = 64.0 * _n / 406.5506497; var v = u * 2.4674;
            var wa = (y2 - y1) / (u * (y2 + y1) + v * y0); var ka = wa * _n / Math.PI;
            var kr = ((k0 + ka) / 2.0) % 1.0;
            return kr - (kr > 0.5 ? 1.0 : 0.0);
        }

        private long StepSync()
        {
            if (!_estDone)
            {
                _cfoFrac = EstimateCfoFrac(_n - _kHat); _stoFrac = EstimateStoFrac();
                for (var k = 0; k < _n; k++) _cfoCorr[k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * _cfoFrac / _n * k);
                _estDone = true;
            }
            for (var k = 0; k < _n; k++) _symbCorr[k] = _inDown[k] * _cfoCorr[k];
            _binIdx = ArgMax(_symbCorr, _down);
            switch (_symbolCnt)
            {
                case NetId1:
                    if (_binIdx == 0 || _binIdx == 1 || _binIdx == _n - 1) { /* one more preamble upchirp */ }
                    else { _symbolCnt = NetId2; _netIds[0] = _binIdx; }
                    return _sps;
                case NetId2: _symbolCnt = Down1; _netIds[1] = _binIdx; return _sps;
                case Down1: _symbolCnt = Down2; return _sps;
                case Down2: _downVal = ArgMax(_symbCorr, _up); _symbolCnt = Quarter; return _sps;
                case Quarter: return FinishSync();
            }
            return _sps;
        }

        private long FinishSync()
        {
            _cfoInt = _downVal < _n / 2 ? (int)Math.Floor(_downVal / 2.0) : (int)Math.Floor((_downVal - _n) / 2.0);
            var nid0 = (int)Mod(_netIds[0], _n); var nid1 = (int)Mod(_netIds[1], _n);
            _detSync = (((nid0 + 4) >> 3) & 0xF) << 4 | (((nid1 + 4) >> 3) & 0xF);
            if (_syncWord != 0)
            {
                var d = Math.Min(Mod(nid0 - _sync0, _n), Mod(_sync0 - nid0, _n));
                if (d > 2) { Trace?.Invoke($"sync word rejected: nid=({_netIds[0]},{_netIds[1]}) expected {_sync0}"); ResetState(); return _sps; }
            }
            // sampling clock offset from the carrier offset (both come from the same crystal): chips of drift per symbol
            if (_syncWord != 0) { var r = (int)Mod(nid0 - _sync0, _n); _rotGuess = r <= _n / 2 ? r : r - _n; }
            _sfoHat = CarrierHz > 1e6 ? (_cfoInt + _cfoFrac) * _bw / CarrierHz : 0;
            _stoFrac += _sfoHat * _preamble; if (Math.Abs(_stoFrac) > 0.5) _stoFrac += _stoFrac > 0 ? -1.0 : 1.0;
            _stoFrac += _sfoHat * 4.25;
            _sfoCum = (_stoFrac * _os - RoundAway(_stoFrac * _os)) / _os;
            var du = new Complex[_n]; BuildUp(du, (int)Mod(_cfoInt, _n), _sf);
            for (var i = 0; i < _n; i++) _demodDown[i] = Complex.Conjugate(du[i]) * Complex.FromPolarCoordinates(1, -2 * Math.PI * _cfoFrac / _n * i);
            // SNR from one preamble symbol
            for (var i = 0; i < _n; i++) _fftA[i] = _preambleRaw[i] * _cfoCorr[i] * _down[i];
            LoraFft.Forward(_fftA, _n);
            double tot = 0, sig = 0; for (var i = 0; i < _n; i++) { var m = _fftA[i].Real * _fftA[i].Real + _fftA[i].Imaginary * _fftA[i].Imaginary; tot += m; if (m > sig) sig = m; }
            _snr = tot > sig && sig > 0 ? 10 * Math.Log10(sig / (tot - sig)) : 0; _cfo = _cfoInt + _cfoFrac;
            Trace?.Invoke($"sync: kHat={_kHat} cfoInt={_cfoInt} cfoFrac={_cfoFrac:0.000} sto={_stoFrac:0.000} nid=({_netIds[0]},{_netIds[1]}) down={_downVal} sync=0x{_detSync:X2} snr={_snr:0.0}");
            _state = State.Payload; _payloadSymbolCnt = 0; _receivedHead = false; _ldro = false; _block.Clear(); _nibbles.Clear(); _hdrMags.Clear(); _allMags.Clear(); _rot = _rotGuess; _isHeader = true; _payCr = 4; _payLen = 0; _payHasCrc = true;
            var consume = _sps / 4 + (long)_os * _cfoInt; return consume < 0 ? 0 : consume;
        }

        private long StepPayload()
        {
            long consume = _sps;
            if (_payloadSymbolCnt < 8 || (_payloadSymbolCnt < _totalPayloadSymbols && _receivedHead))
            {
                DemodulateSymbol();
                if (Math.Abs(_sfoCum) > 1.0 / 2.0 / _os) { var sign = _sfoCum >= 0 ? 1 : -1; consume -= sign; _sfoCum -= sign * 1.0 / _os; }
                _sfoCum += _sfoHat; _payloadSymbolCnt++;
            }
            else if (!_receivedHead) consume = 0;
            else { ResetState(); }
            return consume;
        }

        private void DemodulateSymbol()
        {
            var blockSize = 4 + (_isHeader ? 4 : _payCr);
            for (var i = 0; i < _n; i++) _fftA[i] = _inDown[i] * _demodDown[i];
            LoraFft.Forward(_fftA, _n);
            var mag = new double[_n];
            for (var i = 0; i < _n; i++) mag[i] = Math.Sqrt(_fftA[i].Real * _fftA[i].Real + _fftA[i].Imaginary * _fftA[i].Imaginary);
            if (DebugBins != null) { var bi = 0; for (var i = 1; i < _n; i++) if (mag[i] > mag[bi]) bi = i; DebugBins.Add(bi); }
            _allMags.Add(mag); if (_isHeader) _hdrMags.Add(mag);
            _block.Add(Llrs(mag, _isHeader || _ldro, _rot));
            if (_block.Count == blockSize) { DecodeBlock(); _block.Clear(); }
        }

        /// <summary>Soft bit values of one symbol: the constellation is read <paramref name="rot"/> bins away when the peaks sit at a constant offset.</summary>
        private double[] Llrs(double[] mag, bool headerMap, int rot)
        {
            var map = headerMap ? _demapHdr : _demapPay; var llr = new double[_sf];
            for (var i = 0; i < _sf; i++)
            {
                double max1 = -1, max0 = -1;
                for (var k = 0; k < _n; k++) { var v = mag[(int)Mod(k + rot, _n)]; if ((map[k] & (1 << i)) != 0) { if (v > max1) max1 = v; } else if (v > max0) max0 = v; }
                llr[_sf - 1 - i] = max1 - max0;
            }
            return llr;
        }

        // codeword table: index = bit reversed data nibble, value = codeword in the high bits
        private static readonly byte[] CwLut = { 0, 23, 45, 58, 78, 89, 99, 116, 139, 156, 166, 177, 197, 210, 232, 255 };
        private static readonly byte[] CwLutCr5 = { 0, 24, 40, 48, 72, 80, 96, 120, 136, 144, 160, 184, 192, 216, 232, 240 };

        private static byte HammingSoft(double[] llr, int crApp)
        {
            var cwLen = crApp + 4; var best = double.NegativeInfinity; var bi = 0;
            for (var n = 0; n < 16; n++)
            {
                var cw = crApp != 1 ? CwLut[n] : CwLutCr5[n]; double p = 0;
                for (var j = 0; j < cwLen; j++)
                {
                    var bit = ((cw >> (8 - cwLen)) & (1 << (cwLen - 1 - j))) != 0;
                    if ((bit && llr[j] > 0) || (!bit && llr[j] < 0)) p += Math.Abs(llr[j]); else p -= Math.Abs(llr[j]);
                }
                if (p > best) { best = p; bi = n; }
            }
            var d = (CwLut[bi]) >> 4;       // the data nibble is read from the codeword table of cr 4/8 in every case, as the encoder builds it
            if (crApp == 1) d = CwLutCr5[bi] >> 4;
            return (byte)(((d & 1) << 3) | (((d >> 1) & 1) << 2) | (((d >> 2) & 1) << 1) | ((d >> 3) & 1));
        }

        private void DecodeBlock() { _nibbles.AddRange(BlockToNibbles(_block, _isHeader || _ldro ? _sf - 2 : _sf, _isHeader ? 8 : _payCr + 4, _isHeader ? 4 : _payCr, true)); ProcessNibbles(); }

        private List<byte> BlockToNibbles(List<double[]> block, int sfApp, int cwLen, int crApp, bool process)
        {
            var de = new double[sfApp][]; for (var i = 0; i < sfApp; i++) de[i] = new double[8];
            for (var i = 0; i < cwLen; i++) for (var j = 0; j < sfApp; j++) de[(int)Mod(i - j - 1, sfApp)][i] = block[i][_sf - sfApp + j];
            var res = new List<byte>(sfApp); for (var i = 0; i < sfApp; i++) res.Add(HammingSoft(de[i], crApp));
            return res;
        }

        private static int HeaderChecksum(IList<byte> n)
        {
            int B(int v, int k) => (v >> k) & 1;
            var c4 = B(n[0], 3) ^ B(n[0], 2) ^ B(n[0], 1) ^ B(n[0], 0);
            var c3 = B(n[0], 3) ^ B(n[1], 3) ^ B(n[1], 2) ^ B(n[1], 1) ^ B(n[2], 0);
            var c2 = B(n[0], 2) ^ B(n[1], 3) ^ B(n[1], 0) ^ B(n[2], 3) ^ B(n[2], 1);
            var c1 = B(n[0], 1) ^ B(n[1], 2) ^ B(n[1], 0) ^ B(n[2], 2) ^ B(n[2], 1) ^ B(n[2], 0);
            var c0 = B(n[0], 0) ^ B(n[1], 1) ^ B(n[2], 3) ^ B(n[2], 2) ^ B(n[2], 1) ^ B(n[2], 0);
            return (c4 << 4) | (c3 << 3) | (c2 << 2) | (c1 << 1) | c0;
        }

        private void ProcessNibbles()
        {
            if (_isHeader && _nibbles.Count >= 5)
            {
                _payLen = (_nibbles[0] << 4) | _nibbles[1]; _payHasCrc = (_nibbles[2] & 1) != 0; _payCr = _nibbles[2] >> 1;
                if (_payCr < 1) _payCr = 1; if (_payCr > 4) _payCr = 4;
                var chk = ((_nibbles[3] & 1) << 4) | _nibbles[4];
                Trace?.Invoke($"header: len={_payLen} crc={_payHasCrc} cr={_payCr} chk={chk} calc={HeaderChecksum(_nibbles)}");
                if (HeaderChecksum(_nibbles) != chk || _payLen == 0)
                {
                    // the peaks may all sit a few bins away from where the offsets say: try reading the header at a rotation
                    var found = false;
                    foreach (var r in new[] { 1, -1, 2, -2, 3, -3, 0 })
                    {
                        if (r == _rot) continue;
                        var hb = new List<double[]>(); foreach (var m in _hdrMags) hb.Add(Llrs(m, true, r));
                        var nb = BlockToNibbles(hb, _sf - 2, 8, 4, false);
                        if (nb.Count >= 5 && HeaderChecksum(nb) == (((nb[3] & 1) << 4) | nb[4]) && ((nb[0] << 4) | nb[1]) != 0)
                        { _rot = r; _nibbles.Clear(); _nibbles.AddRange(nb); found = true; break; }
                    }
                    if (!found) { ResetState(); return; }
                    Trace?.Invoke($"header rescued at rotation {_rot}");
                    _payLen = (_nibbles[0] << 4) | _nibbles[1]; _payHasCrc = (_nibbles[2] & 1) != 0; _payCr = Math.Clamp(_nibbles[2] >> 1, 1, 4);
                }
                _ldro = UsesLdro;
                var sfm = _sf - 2 * (_ldro ? 1 : 0);
                _totalPayloadSymbols = 8 + (int)Math.Ceiling((2.0 * _payLen - _sf + 2 + 5 + (_payHasCrc ? 4 : 0)) / sfm) * (4 + _payCr);
                _receivedHead = true; _isHeader = false; _nibbles.RemoveRange(0, 5);
            }
            var needed = _payLen * 2 + (_payHasCrc ? 4 : 0);
            if (!_isHeader && _nibbles.Count >= needed) Output();
        }

        public static readonly byte[] Whitening =
        {
            0xFF, 0xFE, 0xFC, 0xF8, 0xF0, 0xE1, 0xC2, 0x85, 0x0B, 0x17, 0x2F, 0x5E, 0xBC, 0x78, 0xF1, 0xE3, 0xC6, 0x8D, 0x1A, 0x34, 0x68, 0xD0, 0xA0, 0x40, 0x80, 0x01, 0x02, 0x04, 0x08, 0x11, 0x23, 0x47,
            0x8E, 0x1C, 0x38, 0x71, 0xE2, 0xC4, 0x89, 0x12, 0x25, 0x4B, 0x97, 0x2E, 0x5C, 0xB8, 0x70, 0xE0, 0xC0, 0x81, 0x03, 0x06, 0x0C, 0x19, 0x32, 0x64, 0xC9, 0x92, 0x24, 0x49, 0x93, 0x26, 0x4D, 0x9B,
            0x37, 0x6E, 0xDC, 0xB9, 0x72, 0xE4, 0xC8, 0x90, 0x20, 0x41, 0x82, 0x05, 0x0A, 0x15, 0x2B, 0x56, 0xAD, 0x5B, 0xB6, 0x6D, 0xDA, 0xB5, 0x6B, 0xD6, 0xAC, 0x59, 0xB2, 0x65, 0xCB, 0x96, 0x2C, 0x58,
            0xB0, 0x61, 0xC3, 0x87, 0x0F, 0x1F, 0x3E, 0x7D, 0xFB, 0xF6, 0xED, 0xDB, 0xB7, 0x6F, 0xDE, 0xBD, 0x7A, 0xF5, 0xEB, 0xD7, 0xAE, 0x5D, 0xBA, 0x74, 0xE8, 0xD1, 0xA2, 0x44, 0x88, 0x10, 0x21, 0x43,
            0x86, 0x0D, 0x1B, 0x36, 0x6C, 0xD8, 0xB1, 0x63, 0xC7, 0x8F, 0x1E, 0x3C, 0x79, 0xF3, 0xE7, 0xCE, 0x9C, 0x39, 0x73, 0xE6, 0xCC, 0x98, 0x31, 0x62, 0xC5, 0x8B, 0x16, 0x2D, 0x5A, 0xB4, 0x69, 0xD2,
            0xA4, 0x48, 0x91, 0x22, 0x45, 0x8A, 0x14, 0x29, 0x52, 0xA5, 0x4A, 0x95, 0x2A, 0x54, 0xA9, 0x53, 0xA7, 0x4E, 0x9D, 0x3B, 0x77, 0xEE, 0xDD, 0xBB, 0x76, 0xEC, 0xD9, 0xB3, 0x67, 0xCF, 0x9E, 0x3D,
            0x7B, 0xF7, 0xEF, 0xDF, 0xBF, 0x7E, 0xFD, 0xFA, 0xF4, 0xE9, 0xD3, 0xA6, 0x4C, 0x99, 0x33, 0x66, 0xCD, 0x9A, 0x35, 0x6A, 0xD4, 0xA8, 0x51, 0xA3, 0x46, 0x8C, 0x18, 0x30, 0x60, 0xC1, 0x83, 0x07,
            0x0E, 0x1D, 0x3A, 0x75, 0xEA, 0xD5, 0xAA, 0x55, 0xAB, 0x57, 0xAF, 0x5F, 0xBE, 0x7C, 0xF9, 0xF2, 0xE5, 0xCA, 0x94, 0x28, 0x50, 0xA1, 0x42, 0x84, 0x09, 0x13, 0x27, 0x4F, 0x9F, 0x3F, 0x7F,
        };

        /// <summary>CRC-16 (CCITT, no initial value) as the LoRa payload uses it.</summary>
        public static ushort Crc16(byte[] data, int len)
        {
            ushort crc = 0;
            for (var i = 0; i < len; i++)
            {
                var b = data[i];
                for (var k = 0; k < 8; k++) { if ((((crc & 0x8000) >> 8) ^ (b & 0x80)) != 0) crc = (ushort)((crc << 1) ^ 0x1021); else crc = (ushort)(crc << 1); b <<= 1; }
            }
            return crc;
        }

        private byte[] Assemble(List<byte> nibbles, out bool crcOk)
        {
            var total = _payLen + (_payHasCrc ? 2 : 0); var bytes = new byte[total];
            for (var i = 0; i < total; i++)
            {
                int lo = nibbles[2 * i], hi = nibbles[2 * i + 1];
                if (i < _payLen) { lo ^= Whitening[i] & 0x0F; hi ^= (Whitening[i] >> 4) & 0x0F; }      // the CRC bytes are not whitened
                bytes[i] = (byte)((hi << 4) | lo);
            }
            crcOk = !_payHasCrc;
            if (_payHasCrc && _payLen >= 2)
            {
                var calc = (ushort)(Crc16(bytes, _payLen - 2) ^ bytes[_payLen - 1] ^ (bytes[_payLen - 2] << 8));
                crcOk = calc == (bytes[_payLen] | (bytes[_payLen + 1] << 8));
            }
            return bytes;
        }

        /// <summary>Decodes the whole frame again from the stored spectra with the constellation read <paramref name="rot"/> bins away (peaks sitting at a constant offset).</summary>
        private byte[]? Redecode(int rot, out bool crcOk)
        {
            crcOk = false; var needed = _payLen * 2 + (_payHasCrc ? 4 : 0);
            if (_allMags.Count < 8) return null;
            var nib = new List<byte>(); nib.AddRange(BlockToNibbles(_allMags.Take(8).Select(m => Llrs(m, true, rot)).ToList(), _sf - 2, 8, 4, false)); nib.RemoveRange(0, 5);
            var pos = 8; var bs = 4 + _payCr;
            while (nib.Count < needed && pos + bs <= _allMags.Count)
            {
                var blk = _allMags.Skip(pos).Take(bs).Select(m => Llrs(m, _ldro, rot)).ToList();
                nib.AddRange(BlockToNibbles(blk, _ldro ? _sf - 2 : _sf, bs, _payCr, false)); pos += bs;
            }
            if (nib.Count < needed) return null;
            return Assemble(nib, out crcOk);
        }

        private void Output()
        {
            var bytes = Assemble(_nibbles, out var crcOk);
            if (!crcOk && _payHasCrc && _payLen >= 2)
            {
                foreach (var r in new[] { 0, 1, -1, 2, -2, 3, -3 })
                {
                    if (r == _rot) continue;
                    var alt = Redecode(r, out var ok);
                    if (alt != null && ok) { bytes = alt; crcOk = true; Trace?.Invoke($"payload rescued at rotation {r}"); break; }
                }
            }
            var payload = new byte[_payLen]; Array.Copy(bytes, payload, _payLen);
            Frames++;
            _nibbles.Clear();
            PacketReceived?.Invoke(new LoraPacket
            {
                Payload = payload, HasCrc = _payHasCrc, CrcValid = crcOk, SnrDb = _snr, Cfo = _cfo, SpreadingFactor = _sf, BandwidthHz = _bw, CodingRate = _payCr, SyncWord = _detSync,
                FrequencyHz = ChannelFrequencyHz,
            });
        }
    }
}
