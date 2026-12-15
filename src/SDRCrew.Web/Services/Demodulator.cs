using System;
using System.Collections.Generic;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // Software demodulator (AM/NFM/WFM/USB/LSB/CW) that runs on the exact same raw IQ stream
    // SpectrumEngine already captures for the waterfall FFT - this is what lets the spectrum
    // view actually be listened to on a single dongle, instead of needing a second one running
    // a separate rtl_fm process.
    //
    // Narrow modes (AM, NFM, SSB, CW) share one front end: the 2.048 MS/s stream is averaged down to a
    // 32 kS/s complex signal (a 64-sample boxcar is the anti-alias filter), then everything else - channel
    // filter, detector, audio filter - runs at that low rate where a 2-pole filter is actually selective
    // (a one-pole filter at 2 MS/s barely touches anything, and the old decimate-without-averaging folded
    // the whole band's noise into the audio: NFM was unintelligible). Audio leaves at 8 kS/s. WFM keeps its
    // own wide path.
    public class Demodulator
    {
        public const int InputSampleRateHz = 2_048_000;
        private const int NarrowOutputRateHz = 8_000;
        // Wfm needs a higher output Nyquist to carry broadcast-quality (up to ~15kHz) audio;
        // 32kHz divides 2.048MHz evenly (decimate-by-64) and gives 16kHz of headroom.
        private const int WfmOutputRateHz = 32_000;

        // The input rate is 2.048 MS/s unless the receiver was asked for a lower one (1.024 MS/s: less USB traffic and CPU);
        // the channel rate stays 32 kS/s, only the decimation changes (64 at 2.048 MS/s, 32 at 1.024 MS/s).
        private int _inputRate;
        private int _chanDecim;                                           // input rate -> 32 kS/s
        private double _chanRate;
        private double _deemphasisAlpha;

        public Demodulator(int inputRateHz = InputSampleRateHz) => SetInputRate(inputRateHz);

        /// <summary>Changes the rate of the IQ the demodulator is fed (2.048 or 1.024 MS/s); call it while no block is being processed.</summary>
        public void SetInputRate(int inputRateHz)
        {
            _inputRate = inputRateHz;
            _chanDecim = Math.Max(1, inputRateHz / WfmOutputRateHz);
            _chanRate = inputRateHz / (double)_chanDecim;
            _deemphasisAlpha = Alpha(1.0 / (2 * Math.PI * 50e-6));
            _accI = _accQ = 0; _accCount = 0; _decimationCounter = 0; ResetCic();
            _filterBandwidth = -1;                                        // the channel filters are recomputed for the new rate
        }

        private const int AudioDecimation = 4;                            // 32 kS/s -> 8 kS/s

        private DemodMode _mode = DemodMode.Wfm;

        // ---- WFM path state ----
        private double _lpI, _lpQ;
        private double _prevI = 1, _prevQ;
        private double _deemphasis;
        private int _decimationCounter;

        // ---- narrow path state ----
        private double _accI, _accQ;                                      // (kept for the reset code; the narrow path decimates with the CIC below)
        private int _accCount;
        // 3rd-order CIC decimator (input rate -> 32 kS/s): much better rejection of the neighbouring channels than a plain average,
        // which folded the adjacent channels' noise into the audio. Integer arithmetic that wraps on purpose (that is how a CIC works).
        private long _ci1, _ci2, _ci3, _cq1, _cq2, _cq3, _cdI1, _cdI2, _cdI3, _cdQ1, _cdQ2, _cdQ3;
        private readonly Biquad _chI = new(), _chQ = new(), _audio = new();
        private readonly Biquad _chI2 = new(), _chQ2 = new(), _audio2 = new();   // second stages: steeper channel and anti-alias filters
        private readonly SsbFftFilter _ssb = new();
        private readonly Biquad _chI3 = new(), _chQ3 = new(), _chI4 = new(), _chQ4 = new();   // 3rd and 4th stages of the SSB / CW / FSK sideband filter
        private double _hp2In, _hp2Out, _nfmDeemph, _toneM1, _toneM2, _toneW;
        private void ResetCic() { _ci1 = _ci2 = _ci3 = _cq1 = _cq2 = _cq3 = _cdI1 = _cdI2 = _cdI3 = _cdQ1 = _cdQ2 = _cdQ3 = 0; _accCount = 0; }
        private double _mixPhase;
        private double _ncoPrevI = 1, _ncoPrevQ;
        private double _dcPrevIn, _dcPrevOut;
        private double _hpPrevIn, _hpPrevOut;
        private double _agcGain = 1, _agcPeak;
        private int _audioCount;
        private double _filterBandwidth = -1;

        // ---- AF DSP: Notch / Contour / Noise Blanker / DNR - the same four controls a real HF rig
        // (e.g. Yaesu FT-891/FT-991) offers next to the S-meter. Notch and Contour are both biquads
        // (see Biquad.SetNotch/SetPeaking below); Noise Blanker and DNR are their own small classes
        // further down since neither is a plain filter.
        private readonly Biquad _notch = new(), _contour = new();
        private readonly NoiseBlanker _noiseBlanker = new();
        private readonly AdaptiveNoiseReducer _dnr = new();
        private double _notchHz = -1; // last frequency the biquad was actually computed for (-1 = never)
        private double _contourHz = -1, _contourGainDb = double.NaN;

        public bool NotchEnabled { get; set; }
        private double _notchFrequencyHz = 1_000;
        public double NotchFrequencyHz
        {
            get => _notchFrequencyHz;
            set => _notchFrequencyHz = Math.Clamp(value, 100, 3_000);
        }

        public bool ContourEnabled { get; set; }
        private double _contourFrequencyHz = 1_600; // Yaesu's own manual suggests ~1600Hz as a good starting point
        public double ContourFrequencyHz
        {
            get => _contourFrequencyHz;
            set => _contourFrequencyHz = Math.Clamp(value, 300, 3_000);
        }
        private double _contourGainSettingDb = -12;
        public double ContourGainDb
        {
            get => _contourGainSettingDb;
            set => _contourGainSettingDb = Math.Clamp(value, -20, 20);
        }

        // 0 = off, 1-10 like the real thing.
        public int NoiseBlankerLevel { get => _noiseBlanker.Level; set => _noiseBlanker.Level = Math.Clamp(value, 0, 10); }
        public int DnrLevel { get => _dnr.Level; set => _dnr.Level = Math.Clamp(value, 0, 10); }

        // Neural noise suppression (RNNoise), narrow modes only: 0 = off, 1..10 = how much of the cleaned audio is mixed in (10 = all).
        // The cleaned audio runs about NeuralDelay samples late, so the dry part of the mix is delayed by the same amount.
        private const int NeuralDelay = 246;
        private NeuralDenoiser? _neural;
        private readonly double[] _neuralDry = new double[NeuralDelay];
        private int _neuralDryPos;
        private int _neuralLevel;
        public int NeuralLevel
        {
            get => _neuralLevel;
            set
            {
                _neuralLevel = Math.Clamp(value, 0, 10);
                if (_neuralLevel > 0 && _neural == null && NeuralDenoiser.IsAvailable) { try { _neural = new NeuralDenoiser(); } catch { } }
            }
        }
        /// <summary>When set, every output sample is also added here as it was before the neural noise suppression (that is what speech-to-text should hear).</summary>
        public List<short>? RawTap;
        /// <summary>When set, the NFM discriminator output (Hz of deviation, 32 kS/s, before the audio filters) is appended here for the CTCSS/DCS analyser.</summary>
        public List<float>? ToneTap;
        public bool NeuralAvailable => NeuralDenoiser.IsAvailable;

        private double ApplyNeural(double a)
        {
            if (_neuralLevel <= 0 || _neural == null || _mode == DemodMode.Wfm) return a;
            var wet = _neural.Process(a);
            var dry = _neuralDry[_neuralDryPos]; _neuralDry[_neuralDryPos] = a; _neuralDryPos = (_neuralDryPos + 1) % NeuralDelay;
            var m = _neuralLevel / 10.0;
            return dry * (1 - m) + wet * m;
        }

        public int CurrentOutputSampleRateHz => _mode == DemodMode.Wfm ? WfmOutputRateHz : NarrowOutputRateHz;

        // Channel bandwidth in Hz (the width of the pre-detection filter); 0 = the mode's default.
        public int BandwidthHz { get; set; }
        // Set by the squelch logic (SpectrumEngine); when closed the audio is faded to silence.
        public volatile bool SquelchOpen = true;

        // Carrier-loss mute (narrow FM, only while a squelch is in use): the squelch itself is decided from a spectrum computed 25 times a second, so when a
        // transmission ends the receiver spends up to 40-50 ms producing the burst of noise a narrow-FM discriminator makes without a carrier before the gate
        // shuts. The power of the channel is watched here, sample by sample: when it falls far below what it was a moment ago the audio is muted at once.
        public volatile bool CarrierMute;
        private double _cmFast, _cmPeak;
        private bool _carrierLost;
        private long _cmClock, _cmLostSince;
        private double _squelchGain = 1;

        // Typical receiver filter widths per mode (SDR#, SDRuno, SDRplay and ham transceiver presets): SSB voice 2.7 kHz, CW 500 Hz,
        // AM 9 kHz (the broadcast channel spacing in Europe; 10 kHz in the Americas), NFM 12.5 kHz (the channel step of PMR / ham FM),
        // broadcast FM 200 kHz (occupied width about 180-200 kHz; keeps stereo and RDS).
        public static int DefaultBandwidthHz(DemodMode mode) => mode switch
        {
            DemodMode.Am or DemodMode.AmSync => 9_000,
            DemodMode.Nfm => 12_500,
            DemodMode.Wfm => 200_000,
            DemodMode.Cw or DemodMode.Fsk => 500,
            _ => 2_700, // Usb / Lsb voice passband
        };

        // CW / FSK only: the passband is centred ShiftHz away from the tuned frequency (negative = below), and the
        // signal found there is beaten to an audio tone of CwPitchHz. Lets the user zero-beat a station without retuning.
        public int ShiftHz { get; set; }
        public int CwPitchHz { get; set; } = 700;
        private double _shiftPhase;

        public int EffectiveBandwidthHz => BandwidthHz > 0 ? BandwidthHz : DefaultBandwidthHz(_mode);

        public void SetMode(DemodMode mode)
        {
            _mode = mode;
            // fresh detector state for the new mode
            _lpI = _lpQ = 0; _prevI = 1; _prevQ = 0; _deemphasis = 0; _decimationCounter = 0;
            _accI = _accQ = 0; _accCount = 0; ResetCic();
            _chI.Reset(); _chQ.Reset(); _audio.Reset(); _chI2.Reset(); _chQ2.Reset(); _audio2.Reset(); _chI3.Reset(); _chQ3.Reset(); _chI4.Reset(); _chQ4.Reset(); _ssb.Reset(); _wfm.Reset();
            _hp2In = _hp2Out = _nfmDeemph = _toneM1 = _toneM2 = _toneW = 0;
            _mixPhase = 0; _ncoPrevI = 1; _ncoPrevQ = 0;
            _dcPrevIn = _dcPrevOut = _hpPrevIn = _hpPrevOut = 0;
            _agcGain = 1; _agcPeak = 0; _audioCount = 0;
            _filterBandwidth = -1;
            _notch.Reset(); _contour.Reset(); _noiseBlanker.Reset(); _dnr.Reset();
            _neural?.Reset(); Array.Clear(_neuralDry); _neuralDryPos = 0;
            _notchHz = -1; _contourHz = -1; _contourGainDb = double.NaN;
        }

        // Appends decimated 16-bit PCM samples (at CurrentOutputSampleRateHz) to pcmOut,
        // consuming one block of raw offset-binary IQ bytes in the same [I0,Q0,I1,Q1,...]
        // layout SpectrumEngine already reads off rtl_tcp for the FFT.
        private float[] _in = Array.Empty<float>();
        private readonly WfmDemod _wfm = new();
        private readonly List<double> _wfmAudio = new(512);

        /// <summary>Unsigned 8-bit interleaved IQ (what the receivers deliver). Converted to the +-1 floats everything below works on.</summary>
        public void Process(byte[] iqBytes, int sampleCount, List<short> pcmOut)
        {
            if (_in.Length < 2 * sampleCount) _in = new float[2 * sampleCount];
            const float k = 1f / 127.5f;
            for (var i = 0; i < 2 * sampleCount; i++) _in[i] = (iqBytes[i] - 127.5f) * k;
            ProcessFloat(_in, sampleCount, pcmOut);
        }

        /// <summary>Interleaved IQ already as floats (+-1 is full scale): the receivers that deliver more than 8 bits come here without losing the extra resolution.</summary>
        public void ProcessFloat(float[] x, int sampleCount, List<short> pcmOut)
        {
            if (_mode == DemodMode.Wfm) ProcessWfm(x, sampleCount, pcmOut);
            else ProcessNarrow(x, sampleCount, pcmOut);
        }

        // ---------------------------------------------------------------- WFM (see WfmDemod)
        private void ProcessWfm(float[] x, int sampleCount, List<short> pcmOut)
        {
            _wfmAudio.Clear();
            _wfm.Process(x, sampleCount, _inputRate, EffectiveBandwidthHz, _wfmAudio);
            var gateTarget = SquelchOpen ? 1.0 : 0.0;
            foreach (var a in _wfmAudio)
            {
                _squelchGain += (gateTarget - _squelchGain) * 0.05; // ~10 ms fade: no clicks
                var clamped = Math.Max(-1.0, Math.Min(1.0, a * 0.225 * _squelchGain));   // 0.225: the old gain (0.6 * 3) for the phase step of 2.048 MS/s, now taken at 256 kS/s
                pcmOut.Add((short)(clamped * short.MaxValue));
            }
        }

        // ---------------------------------------------------------------- AM / NFM / SSB / CW
        private void ProcessNarrow(float[] x, int sampleCount, List<short> pcmOut)
        {
            EnsureFilters();
            for (var i = 0; i < sampleCount; i++)
            {
                // x is +-1: scaled to 16320 (= 255 * 64) per unit, which for an 8-bit input is exactly the old (byte - 127.5) * 2 times 64
                long xi = (long)Math.Round(x[i * 2] * 16320.0), xq = (long)Math.Round(x[i * 2 + 1] * 16320.0);
                long ti, tq;
                unchecked
                {
                    _ci1 += xi; _ci2 += _ci1; _ci3 += _ci2;
                    _cq1 += xq; _cq2 += _cq1; _cq3 += _cq2;
                    if (++_accCount < _chanDecim) continue;
                    _accCount = 0;
                    var c1 = _ci3 - _cdI1; _cdI1 = _ci3; var c2 = c1 - _cdI2; _cdI2 = c1; ti = c2 - _cdI3; _cdI3 = c2;
                    var d1 = _cq3 - _cdQ1; _cdQ1 = _cq3; var d2 = d1 - _cdQ2; _cdQ2 = d1; tq = d2 - _cdQ3; _cdQ3 = d2;
                }
                var cicNorm = 1.0 / (16320.0 * _chanDecim * (double)_chanDecim * _chanDecim);
                var zi = ti * cicNorm;
                var zq = tq * cicNorm;

                // Noise Blanker runs here, on the wide (still-unfiltered) IF signal, on purpose: a
                // real "IF NB" catches an impulse before the narrow channel filter smears its energy
                // out in time into a longer, harder-to-remove click. Running it after Detect() on the
                // audio would be an "AF NB" and much less effective for exactly that reason.
                _noiseBlanker.Process(ref zi, ref zq);

                var a = Detect(zi, zq);
                a = _audio2.Process(_audio.Process(a)); // audio low-pass (two stages, 3.5 kHz) before the last decimation
                if (++_audioCount < AudioDecimation) continue;
                _audioCount = 0;

                // AF DSP chain, same order as a real rig's receive audio path: Notch (a specific
                // known heterodyne) -> Contour (broad tone shaping) -> DNR (residual broadband hiss).
                EnsureAfFilters();
                if (NotchEnabled) a = _notch.Process(a);
                if (ContourEnabled) a = _contour.Process(a);
                var rawA = a;
                a = ApplyNeural(a);
                a = _dnr.Process(a);

                // opens quickly (don't clip the first syllable), closes a little more gently: a soft tail instead of a hard chop
                var gateOpen = SquelchOpen && !_carrierLost;
                _squelchGain += ((gateOpen ? 1.0 : 0.0) - _squelchGain) * (gateOpen ? 0.15 : _carrierLost ? 0.35 : 0.04);
                RawTap?.Add((short)(Math.Max(-1.0, Math.Min(1.0, rawA * _squelchGain)) * short.MaxValue));
                var clamped = Math.Max(-1.0, Math.Min(1.0, a * _squelchGain));
                pcmOut.Add((short)(clamped * short.MaxValue));
            }
        }

        /// <summary>Low cut of an SSB passband, Hz above the carrier (none for a very narrow one).</summary>
        private static int SsbGapHz(int bw) => bw >= 1000 ? 150 : 0;

        private void EnsureFilters()
        {
            var bw = EffectiveBandwidthHz;
            if (bw == _filterBandwidth) return;
            _filterBandwidth = bw;
            // Channel low-pass: half the bandwidth (the passband is +-BW/2 around DC); SSB filters a
            // BW-wide passband shifted to DC, so the same BW/2 cutoff applies. Limited by the 32 kS/s rate.
            var cutoff = Math.Clamp(bw / 2.0, 40, _chanRate * 0.45);
            // SSB: the passband starts SsbLowCutHz above the carrier (a voice has nothing there), which leaves a gap before the other sideband
            // for the filter to fall in: a plain 2-pole low-pass rejected the opposite sideband by only about 10 dB, so USB and LSB sounded alike
            if (_mode == DemodMode.Usb || _mode == DemodMode.Lsb) cutoff = Math.Clamp((bw - SsbGapHz(bw)) / 2.0, 40, _chanRate * 0.45);
            _chI.SetLowPass(cutoff, _chanRate);
            _chQ.SetLowPass(cutoff, _chanRate);
            _chI2.SetLowPass(cutoff, _chanRate);
            _chQ2.SetLowPass(cutoff, _chanRate);
            _chI3.SetLowPass(cutoff, _chanRate);
            _chQ3.SetLowPass(cutoff, _chanRate);
            _chI4.SetLowPass(cutoff, _chanRate);
            _chQ4.SetLowPass(cutoff, _chanRate);
            _audio.SetLowPass(3_500, _chanRate);
            _audio2.SetLowPass(3_500, _chanRate);
        }

        // Recomputes the Notch/Contour biquads only when their frequency/gain actually changed -
        // same "don't redo a coefficient calculation every sample" idea as EnsureFilters() above.
        private void EnsureAfFilters()
        {
            if (NotchEnabled && _notchFrequencyHz != _notchHz)
            {
                _notchHz = _notchFrequencyHz;
                // Q=10: narrow and deep, meant to null out one specific heterodyne/carrier, not shape a range.
                _notch.SetNotch(_notchHz, 10, NarrowOutputRateHz);
            }
            if (ContourEnabled && (_contourFrequencyHz != _contourHz || _contourGainSettingDb != _contourGainDb))
            {
                _contourHz = _contourFrequencyHz; _contourGainDb = _contourGainSettingDb;
                // Q=1.2: broad, shapes a good third of the passband rather than nulling a single tone.
                _contour.SetPeaking(_contourHz, 1.2, _contourGainDb, NarrowOutputRateHz);
            }
        }

        // One complex sample at 32 kS/s -> one audio sample at 32 kS/s.
        private double Detect(double zi, double zq)
        {
            switch (_mode)
            {
                case DemodMode.Nfm:
                {
                    // two channel filter stages (steeper skirts: the neighbouring channels stay out)
                    var fi = _chI2.Process(_chI.Process(zi));
                    var fq = _chQ2.Process(_chQ.Process(zq));
                    var cross = _ncoPrevI * fq - _ncoPrevQ * fi;
                    var dot = _ncoPrevI * fi + _ncoPrevQ * fq;
                    _ncoPrevI = fi; _ncoPrevQ = fq;
                    if (CarrierMute)
                    {
                        _cmClock++;
                        _cmFast += (fi * fi + fq * fq - _cmFast) * (1.0 / (0.0008 * _chanRate));        // the channel's power, over about 0.8 ms
                        _cmPeak = Math.Max(_cmFast, _cmPeak * Math.Exp(-1.0 / (0.25 * _chanRate)));       // what it was a moment ago (held, then fading over ~1 s)
                        if (!_carrierLost) { if (_cmPeak > 1e-9 && _cmFast < _cmPeak * 0.12) { _carrierLost = true; _cmLostSince = _cmClock; } }
                        // back when the power comes up again, or when the squelch has had time to decide that a carrier is there
                        else if (_cmFast > _cmPeak * 0.4 || (SquelchOpen && _cmClock - _cmLostSince > 0.2 * _chanRate)) _carrierLost = false;
                    }
                    else { _carrierLost = false; _cmPeak = _cmFast = 0; }
                    // phase step per sample, scaled so a 3 kHz deviation (ham / PMR voice peaks are 2.5-3 kHz) reads about 0.8
                    var audio = Math.Atan2(cross, dot) * (_chanRate / (2 * Math.PI * 3_000)) * 0.8;
                    ToneTap?.Add((float)(audio * (3_000 / 0.8)));
                    // Sub-audible tones (CTCSS 67-250 Hz) out of the speaker: two high-pass stages at about 300 Hz
                    var hp = audio - _hpPrevIn + 0.9428 * _hpPrevOut;
                    _hpPrevIn = audio; _hpPrevOut = hp;
                    var hp2 = hp - _hp2In + 0.9428 * _hp2Out;
                    _hp2In = hp; _hp2Out = hp2;
                    // De-emphasis, 6 dB per octave above 300 Hz: two-way radios pre-emphasise the treble, and the FM discriminator also makes its
                    // noise rise with frequency; without this the sound is thin and hissy. The gain makes it unity near 1.2 kHz.
                    _nfmDeemph += NfmDeemphAlpha(_chanRate) * (hp2 - _nfmDeemph);
                    // A steady tone (the CW identification of a repeater, a beacon, data tones) is not speech: the voice de-emphasis would make it
                    // dull and weak. The mean/rms ratio of the audio over ~50 ms tells them apart: 0.90 for a pure sine, 0.80 for noise,
                    // 0.5-0.7 for speech. While a tone is detected the audio goes through flat, with a short fade between the two.
                    var aw = 1.0 / (0.05 * _chanRate);
                    _toneM1 += aw * (Math.Abs(hp2) - _toneM1);
                    _toneM2 += aw * (hp2 * hp2 - _toneM2);
                    var rms = Math.Sqrt(_toneM2);
                    var tonal = rms > 0.08 && _toneM1 / rms > 0.86;
                    _toneW += ((tonal ? 1.0 : 0.0) - _toneW) * (tonal ? 1.0 / (0.03 * _chanRate) : 1.0 / (0.2 * _chanRate));
                    var voice = _nfmDeemph * 4.12;
                    return Math.Tanh(voice + (hp2 - voice) * _toneW);   // soft limiter instead of hard clipping on the peaks
                }
                case DemodMode.Am:
                {
                    var fi = _chI.Process(zi);
                    var fq = _chQ.Process(zq);
                    var env = Math.Sqrt(fi * fi + fq * fq);
                    var y = env - _dcPrevIn + 0.998 * _dcPrevOut; // remove the carrier
                    _dcPrevIn = env; _dcPrevOut = y;
                    // AM voice peaks only reach the AGC target, which is why AM sounded much quieter than FM (about 0.8): a higher
                    // target for AM, with the same soft limiter as FM so a modulation peak cannot clip.
                    return Math.Tanh(Agc(y, AmAgcTarget));
                }
                case DemodMode.Cw:
                case DemodMode.Fsk:
                {
                    if (_probe != null && !_probeReady) { _probe[_probeN++] = new System.Numerics.Complex(zi, zq); if (_probeN == _probe.Length) _probeReady = true; }
                    // move the wanted carrier (tuned frequency + ShiftHz) to DC, narrow low-pass, then beat it up to the audio pitch
                    var sh = ShiftHz;
                    if (sh != 0)
                    {
                        var (c1, s1) = ShiftOsc(sh);
                        var ri = zi * c1 + zq * s1;     // z * e^{-j w t}
                        var rq = zq * c1 - zi * s1;
                        zi = ri; zq = rq;
                    }
                    var fi = _chI2.Process(_chI.Process(zi));
                    var fq = _chQ2.Process(_chQ.Process(zq));
                    // the beat frequency is tied to the tuned frequency, not to the moved passband: the pitch of a carrier stays the same
                    // while the offset (a passband shift, as the PBT of a radio) moves the window over it
                    var (c, s) = Osc(Math.Clamp(CwPitchHz, 300, 1500) + sh);   // CwPitchHz holds the pitch of the active mode (CW or FSK)
                    return Agc(fi * c - fq * s);
                }
                default: // Usb / Lsb
                {
                    // the wanted sideband is picked in the frequency domain, the opposite half of the spectrum being cut at the carrier (SsbFftFilter);
                    // the passband runs from a small gap above the carrier to the bandwidth, both moved together by the PBT (ShiftHz)
                    var bwHz = EffectiveBandwidthHz;
                    var gap = SsbGapHz(bwHz);
                    var pbt = Math.Max(ShiftHz, -gap);
                    _ssb.Configure(_mode == DemodMode.Usb, gap + pbt, Math.Min(bwHz + pbt, _chanRate * 0.45), _chanRate);
                    return Agc(_ssb.Process(zi, zq));
                }
            }
        }

        private static double NfmDeemphAlpha(double rate) { var x = 2 * Math.PI * 300 / rate; return x / (1 + x); }

        // cos/sin of a phase that advances at freqHz (32 kS/s domain); the same value is used for shift and unshift.
        private (double c, double s) Osc(double freqHz)
        {
            var step = 2 * Math.PI * freqHz / _chanRate;
            var c = Math.Cos(_mixPhase);
            var s = Math.Sin(_mixPhase);
            _mixPhase += step;
            if (_mixPhase > Math.PI) _mixPhase -= 2 * Math.PI;
            else if (_mixPhase < -Math.PI) _mixPhase += 2 * Math.PI;
            return (c, s);
        }

        private (double c, double s) ShiftOsc(double freqHz)
        {
            var c = Math.Cos(_shiftPhase);
            var s = Math.Sin(_shiftPhase);
            _shiftPhase += 2 * Math.PI * freqHz / _chanRate;
            if (_shiftPhase > Math.PI) _shiftPhase -= 2 * Math.PI;
            else if (_shiftPhase < -Math.PI) _shiftPhase += 2 * Math.PI;
            return (c, s);
        }

        // ---- carrier probe (CW auto-tune): collects ~1 s of the channel-rate IQ, before the offset is applied, and finds the strongest carrier ----
        private System.Numerics.Complex[]? _probe; private int _probeN; private volatile bool _probeReady;
        public void StartProbe(int samples = 32768) { _probe = new System.Numerics.Complex[samples]; _probeN = 0; _probeReady = false; }
        public void CancelProbe() { _probe = null; _probeReady = false; }
        public bool ProbeReady => _probeReady;

        /// <summary>The strongest narrow carrier within +-searchHz of the tuned frequency (Hz, positive = above), and how far it stands above the floor.</summary>
        public (double Hz, double SnrDb)? ProbeResult(double searchHz)
        {
            var buf = _probe; _probe = null;
            if (buf == null || !_probeReady) return null;
            _probeReady = false;
            var n = buf.Length;
            // the receiver's own DC spike (a mean offset of the 8-bit samples) is not a carrier: take the mean out first
            System.Numerics.Complex mean = 0; for (var i = 0; i < n; i++) mean += buf[i]; mean /= n;
            for (var i = 0; i < n; i++) buf[i] = (buf[i] - mean) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));       // Hann window
            Fft.Forward(buf);
            var binHz = _chanRate / n;
            var lo = (int)Math.Floor(-searchHz / binHz); var hi = (int)Math.Ceiling(searchHz / binHz);
            var mags = new double[hi - lo + 1];
            for (var k = lo; k <= hi; k++) mags[k - lo] = buf[(k + n) % n].Magnitude;
            var best = 0;
            for (var i = 1; i < mags.Length - 1; i++) if (mags[i] > mags[best]) best = i;
            var sorted = (double[])mags.Clone(); Array.Sort(sorted);
            var floor = sorted[sorted.Length / 2] + 1e-12;
            if (best <= 0 || best >= mags.Length - 1) return null;
            // parabolic interpolation of the peak on the log magnitudes: well under one bin (1 Hz)
            double a = Math.Log(mags[best - 1] + 1e-12), b = Math.Log(mags[best] + 1e-12), c = Math.Log(mags[best + 1] + 1e-12);
            var den = a - 2 * b + c;
            var delta = Math.Abs(den) < 1e-12 ? 0 : 0.5 * (a - c) / den;
            return ((best + lo + delta) * binHz, 20 * Math.Log10(mags[best] / floor));
        }

        // Automatic gain for the modes whose level depends on the signal strength: fast attack, slow release.
        /// <summary>AGC off: the audio is only multiplied by a fixed gain, so RF gain and signal strength are heard.</summary>
        public bool AgcOff { get; set; }
        public double ManualGain { get; set; } = 100;

        private const double AmAgcTarget = 0.9;

        private double Agc(double x, double targetLevel = 0.3)
        {
            if (AgcOff) return Math.Tanh(x * ManualGain);          // soft limit: a strong signal must not clip the sound card
            var mag = Math.Abs(x);
            _agcPeak = Math.Max(mag, _agcPeak * 0.9997);
            var target = Math.Min(400, targetLevel / (_agcPeak + 1e-4));
            if (target < _agcGain) _agcGain = target;
            else _agcGain += (target - _agcGain) * 0.0004;
            return x * _agcGain;
        }

        // 50us de-emphasis time constant (EU broadcast standard; US uses 75us) -> cutoff freq.

        private double Alpha(double cutoffHz)
        {
            var rc = 1.0 / (2 * Math.PI * cutoffHz);
            var dt = 1.0 / _inputRate;
            return dt / (rc + dt);
        }

        // 2-pole biquad (RBJ "Audio EQ Cookbook" formulas), direct form I. Started as just a
        // low-pass; SetNotch/SetPeaking add the Notch and Contour filters using the same class -
        // all three are the same 2-pole/2-zero structure, only the coefficient formula differs.
        private sealed class Biquad
        {
            private double _b0, _b1, _b2, _a1, _a2;
            private double _x1, _x2, _y1, _y2;

            public void SetLowPass(double cutoffHz, double sampleRate)
            {
                var w0 = 2 * Math.PI * cutoffHz / sampleRate;
                var cos = Math.Cos(w0);
                var alpha = Math.Sin(w0) / (2 * 0.70710678);
                var a0 = 1 + alpha;
                _b0 = (1 - cos) / 2 / a0;
                _b1 = (1 - cos) / a0;
                _b2 = _b0;
                _a1 = -2 * cos / a0;
                _a2 = (1 - alpha) / a0;
            }

            // Narrow band-reject at centerHz - the manual Notch control: dial it onto a steady
            // heterodyne/carrier and that one tone disappears, everything else passes through.
            public void SetNotch(double centerHz, double q, double sampleRate)
            {
                var w0 = 2 * Math.PI * centerHz / sampleRate;
                var cos = Math.Cos(w0);
                var alpha = Math.Sin(w0) / (2 * q);
                var a0 = 1 + alpha;
                _b0 = 1 / a0;
                _b1 = -2 * cos / a0;
                _b2 = _b0;
                _a1 = _b1;
                _a2 = (1 - alpha) / a0;
            }

            // Peaking EQ at centerHz, +-gainDb, width set by q - the Contour control: much broader
            // than Notch (typically q around 1), used to shape (cut or boost) a chunk of the passband
            // rather than null a single tone.
            public void SetPeaking(double centerHz, double q, double gainDb, double sampleRate)
            {
                var w0 = 2 * Math.PI * centerHz / sampleRate;
                var cos = Math.Cos(w0);
                var amp = Math.Pow(10, gainDb / 40);
                var alpha = Math.Sin(w0) / (2 * q);
                var a0 = 1 + alpha / amp;
                _b0 = (1 + alpha * amp) / a0;
                _b1 = -2 * cos / a0;
                _b2 = (1 - alpha * amp) / a0;
                _a1 = _b1;
                _a2 = (1 - alpha / amp) / a0;
            }

            public void Reset() { _x1 = _x2 = _y1 = _y2 = 0; }

            public double Process(double x)
            {
                var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
                return y;
            }
        }

        // IF Noise Blanker: catches short impulse noise (ignition, switching clicks) in the wide,
        // still-unfiltered complex signal by comparing each sample's magnitude against a slow-moving
        // average of the "normal" level. A hangover holds the blanking open for a couple more samples
        // once triggered, so one impulse doesn't chop into two audible on/off clicks of its own.
        private sealed class NoiseBlanker
        {
            private double _avgMag = 1e-6;
            private double _holdI, _holdQ;
            private int _hangover;

            public int Level; // 0 = off, 1 (tolerant) .. 10 (aggressive) - same 0-10 scale real rigs use

            public void Reset() { _avgMag = 1e-6; _holdI = _holdQ = 0; _hangover = 0; }

            public void Process(ref double i, ref double q)
            {
                if (Level <= 0) return;
                var mag = Math.Sqrt(i * i + q * q);
                // alpha=0.001 is slow enough that even a strong impulse barely nudges the average -
                // it keeps tracking the genuine signal+noise floor, not the spikes we want to catch.
                _avgMag += (mag - _avgMag) * 0.001;

                // level 1 -> only blank something >11x the average (very tolerant, ignition-level only);
                // level 10 -> blank anything >2x the average (aggressive, will clip weak signal peaks too).
                var thresholdMult = 12.0 - Level * 1.0;
                if (mag > _avgMag * thresholdMult) _hangover = 3;

                if (_hangover > 0)
                {
                    _hangover--;
                    // Hold the last good sample rather than zeroing: a sudden drop to zero is itself
                    // a discontinuity that would click - repeating the last sample is inaudible for
                    // something this short (a few tens of microseconds at 32 kS/s).
                    i = _holdI; q = _holdQ;
                    return;
                }
                _holdI = i; _holdQ = q;
            }
        }

        // DNR (Digital Noise Reduction): an adaptive line enhancer (Widrow et al.) - the same
        // decorrelation trick behind decades of outboard ham-radio noise reduction units. Voice has
        // short-term structure (pitch, formants) an adaptive predictor can learn a few milliseconds
        // ahead; broadband noise has none, so the predictor simply can't reconstruct it. Its own
        // output is therefore already the noise-reduced signal - no separate "subtract the noise"
        // step needed.
        private sealed class AdaptiveNoiseReducer
        {
            private const int Delay = 12;   // ~1.5ms at NarrowOutputRateHz - past voice's pitch period, short noise correlation
            private const int Taps = 24;
            private readonly double[] _buf = new double[Delay + Taps];
            private readonly double[] _w = new double[Taps];
            private int _pos;

            public int Level; // 0 = off, 1..10

            public void Reset()
            {
                Array.Clear(_buf); Array.Clear(_w);
                _pos = 0;
            }

            public double Process(double x)
            {
                if (Level <= 0) return x;
                _buf[_pos] = x;

                // NLMS needs the step normalised by the *energy of the tap window actually used in the
                // dot product* (sum of the Taps samples squared) - a real bug fixed here: normalising by
                // a separate, slow-moving per-sample power estimate instead is effectively a Taps-times
                // (24x) too-large step, and starting that estimate at 1e-6 made the very first sample's
                // update enormous. Both together diverged to NaN almost immediately once DNR was
                // switched on, and NaN never recovers through further arithmetic - every sample after
                // that was silence forever (a NaN clamped and cast to short comes out as 0), matching
                // exactly what "impalla l'ascolto" looked like live.
                var predicted = 0.0;
                var tapEnergy = 0.0;
                for (var k = 0; k < Taps; k++)
                {
                    var t = Tap(k);
                    predicted += _w[k] * t;
                    tapEnergy += t * t;
                }

                var error = x - predicted;
                // mu is the already-normalised NLMS step - stable for 0 < mu < 2, so 0.1..0.6 (level
                // 1..10) has comfortable headroom while still ramping up adaptation strength with level.
                var mu = 0.1 + Level * 0.05;
                var step = mu / (tapEnergy + 1e-3); // 1e-3 floor, not 1e-6: keeps the step bounded during near-silence too
                for (var k = 0; k < Taps; k++) _w[k] += step * error * Tap(k);

                _pos = (_pos + 1) % _buf.Length;

                // Blend dry/predicted rather than snapping straight to 100% predictor output: keeps
                // low settings sounding natural, and only the highest levels get the fully-adaptive
                // ("underwater") character real DNR units are known for at max strength.
                var wet = Math.Min(1.0, Level / 6.0);
                var y = x * (1 - wet) + predicted * wet;
                // Belt and suspenders: an adaptive filter can in principle still diverge on some
                // pathological input we haven't thought of - never let that permanently silence the
                // audio (see the bug above) instead of just glitching once and recovering.
                if (double.IsNaN(y) || double.IsInfinity(y)) { Reset(); return x; }
                return y;

                double Tap(int k) => _buf[(_pos - Delay - k + _buf.Length * 2) % _buf.Length];
            }
        }
    }
}
