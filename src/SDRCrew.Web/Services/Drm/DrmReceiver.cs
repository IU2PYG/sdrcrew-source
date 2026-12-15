using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>The bytes of one MSC logical frame, split into the streams of the multiplex (each stream: its part A bytes then its part B bytes).</summary>
    internal sealed class DrmMscFrame
    {
        public int FrameNumber; public byte[][] Streams = Array.Empty<byte[]>();
    }

    /// <summary>
    /// Continuous DRM receiver: complex baseband in (the DRM channel centred on 0 Hz, sample rate a multiple of 24 kHz is not required but the tables assume rate/48000 scaling),
    /// events out. Searches the signal (mode, timing, frequency, frame phase, occupancy), then follows it frame by frame: FAC, SDC (once per superframe), MSC (time deinterleaver + multilevel decoder),
    /// with tracking of the residual frequency and of the symbol timing.
    /// </summary>
    internal sealed class DrmReceiver
    {
        private readonly int _rate; private readonly List<Complex> _buf = new(); private long _bufStart;
        public bool TrackingEnabled = true, DebugTrack, UseWeights = true;
        public bool Locked { get; private set; }
        public DrmMode Mode { get; private set; } public int Occupancy { get; private set; }
        public double SnrDb { get; private set; } public double FreqOffsetHz => _freq;
        public DrmFacInfo? Fac { get; private set; } public DrmSdcInfo? Sdc { get; private set; }
        public int FacValid { get; private set; } public int FacTotal { get; private set; }
        public event Action<DrmFacInfo>? FacDecoded;
        public event Action<DrmSdcInfo>? SdcDecoded;
        public event Action<DrmMscFrame>? MscFrameDecoded;
        public event Action<string>? Log;

        private DrmCellMap? _map; private int _shift, _n, _tg, _ts, _spf; private double _freq; private long _framePos; private double _tau0 = double.NaN; private int _lostFrames;
        private int _frameId = -1;                       // transmission frame number inside the superframe, -1 while unknown
        private readonly List<Complex>[] _mscZ = { new(), new(), new() }; private readonly List<double>[] _mscW = { new(), new(), new() };
        private DrmMscDeinterleaver? _deint; private DrmMlcSm.Layout? _layout; private DrmMlcHm.Layout? _layoutHm; private DrmSdcInfo? _layoutFor; private int _mscFrames;
        private long _fed; private bool _invert;
        private int _facHist, _sinceLock; private bool _keep;      // last 16 FAC results (bit = valid) for the soft resync; _keep = the next lock may keep what was learnt
        /// <summary>True when the spectrum of the input is mirrored and the receiver conjugates it.</summary>
        public bool SpectrumInverted => _invert;

        public DrmReceiver(int sampleRate = 24000) { _rate = sampleRate; }

        public void Reset() { Locked = false; _invert = false; _buf.Clear(); _bufStart = 0; _frameId = -1; _deint = null; _layout = null; _layoutHm = null; Fac = null; Sdc = null; _tau0 = double.NaN; _lostFrames = 0; _mscFrames = 0; _layoutFor = null; _keep = false; _facHist = _sinceLock = 0; foreach (var l in _mscZ) l.Clear(); foreach (var l in _mscW) l.Clear(); }

        public void Push(ReadOnlySpan<Complex> iq)
        {
            foreach (var v in iq) _buf.Add(_invert ? Complex.Conjugate(v) : v);
            _fed += iq.Length;
            if (!Locked) TryAcquire(); else while (ProcessFrame()) { }
            // keep the buffer bounded
            var keepFrom = Locked ? _framePos - 4 * _ts : _bufStart + _buf.Count - 6L * _rate;
            var drop = (int)Math.Max(0, Math.Min(_buf.Count, keepFrom - _bufStart));
            if (drop > 0) { _buf.RemoveRange(0, drop); _bufStart += drop; }
        }

        private void TryAcquire()
        {
            if (_buf.Count < 3.2 * _rate) return;
            var x0 = _buf.ToArray();
            for (var inv = 0; inv < 2; inv++)            // a mirrored spectrum (an inverting mixer or the wrong sideband) has the same guard correlation but its FAC only decodes after conjugation
            {
                var x = inv == 0 ? x0 : Array.ConvertAll(x0, Complex.Conjugate);
                var acq = DrmFrontEnd.Acquire(x, _rate);
                if (acq.Coherence < 0.3) { Slide(_rate); return; }
                var xs = DrmFrontEnd.Shift(x, acq.FracFreqHz, _rate);
                var y = DrmFrontEnd.Demodulate(xs, acq.GuardStart, acq.Mode, _rate, 60);
                if (y.Length < 40) { Slide(_rate); return; }
                DrmFrontEnd.Derotate(y, acq.Mode, _rate, acq.CarrierShift);
                var occ = DrmCells.FindOccupancy(y, acq.Mode, _rate, acq.CarrierShift, acq.FramePhase, out var valid);
                if (occ < 0 || valid < 2) continue;
                if (inv == 1) { for (var i = 0; i < _buf.Count; i++) _buf[i] = Complex.Conjugate(_buf[i]); _invert = true; }
                var keep = _keep && Fac != null && Mode == acq.Mode && Occupancy == occ && _map != null; _keep = false;
                _map = new DrmCellMap(acq.Mode, occ, _rate); Mode = acq.Mode; Occupancy = occ; _shift = acq.CarrierShift; _freq = acq.FracFreqHz;
                _n = _map.FftSize; _tg = _map.GuardSize; _ts = _n + _tg; _spf = _map.SymbolsPerFrame;
                _framePos = _bufStart + acq.GuardStart + (long)DrmCells.FirstFrame(_map, acq.FramePhase) * _ts;
                // the frame start may be early in the buffer: move to a frame that is fully inside
                while (_framePos - _bufStart < 4 * _ts) _framePos += (long)_spf * _ts;
                Locked = true; _frameId = -1; _lostFrames = 0; _tau0 = double.NaN; _deint = null; _mscFrames = 0; _facHist = 0xFFFF; _sinceLock = 0;
                if (!keep) { Fac = null; Sdc = null; _layout = null; _layoutHm = null; _layoutFor = null; FacValid = FacTotal = 0; }
                else if (Sdc != null) _deint = new DrmMscDeinterleaver(_map.NumMscCellsPerFrame, Fac!.LongInterleaver);
                Log?.Invoke($"DRM {(keep ? "re-lock" : "lock")}: mode {Mode}, occupancy {occ}, shift {_shift}, freq {_freq:0.0} Hz{(_invert ? ", spectrum inverted" : "")}, {valid} FAC blocks valid");
                while (ProcessFrame()) { }
                return;
            }
            Slide(_rate);
        }

        private void Slide(int samples) { var d = Math.Min(samples, _buf.Count); _buf.RemoveRange(0, d); _bufStart += d; }

        /// <summary>Processes the frame that starts at _framePos if the samples are all here (plus a few symbols of look-ahead for the channel estimation).</summary>
        private bool ProcessFrame()
        {
            var map = _map!; var first = _framePos - 3L * _ts - 8; var last = _framePos + (long)(_spf + 3) * _ts + _n + 16;
            if (last > _bufStart + _buf.Count) return false;
            if (first < _bufStart) { _framePos += (long)_spf * _ts; return true; }                      // lost buffer: skip a frame
            var seg = new Complex[(int)(last - first)]; _buf.CopyTo((int)(first - _bufStart), seg, 0, seg.Length);
            // continuous frequency correction: phase is referenced to the absolute sample number
            var w = Complex.FromPolarCoordinates(1, -2 * Math.PI * _freq / _rate); var ph = Complex.FromPolarCoordinates(1, -2 * Math.PI * _freq * (first % _rate) / _rate);
            for (var i = 0; i < seg.Length; i++) { seg[i] *= ph; ph *= w; if ((i & 1023) == 1023) ph /= ph.Magnitude; }
            var y = DrmFrontEnd.Demodulate(seg, 8, Mode, _rate, _spf + 6);
            if (y.Length < _spf + 6) { _framePos += (long)_spf * _ts; return true; }
            DrmFrontEnd.Derotate(y, Mode, _rate, _shift);

            // FAC
            var fc = DrmCells.Frame(y, map, _shift, 3, DrmCellMap.Fac, _spf, DrmCellMap.NumFacCells, out var fw); DrmFacInfo? fac = null; FacTotal++;
            if (fc != null && DrmFac.TryDecode(fc, out var fi, out _, UseWeights ? fw : null)) { fac = fi; FacValid++; _lostFrames = 0; SnrDb = Snr(fc); if (Fac == null || !SameChannel(Fac, fi!)) { Fac = fi; Log?.Invoke("DRM FAC: " + fi); } FacDecoded?.Invoke(fi!); }
            else if (++_lostFrames > 40) { Log?.Invoke("DRM lock lost"); Reset(); return false; }
            _facHist = (_facHist << 1 | (fac != null ? 1 : 0)) & 0xFFFF; _sinceLock++;
            if (_sinceLock >= 16 && System.Numerics.BitOperations.PopCount((uint)_facHist) < 4)
            {
                // timing or frequency drifted away while a few FACs still got through by chance: search again from the buffer, keeping the FAC/SDC knowledge
                Log?.Invoke("DRM sync lost, searching again"); _keep = true; Locked = false; _lostFrames = 0; foreach (var l in _mscZ) l.Clear(); foreach (var l in _mscW) l.Clear(); return false;
            }
            if (fac != null) _frameId = fac.FrameId; else if (_frameId >= 0) _frameId = (_frameId + 1) % 3;
            var id = _frameId;

            if (id >= 0)
            {
                if (DebugTrack && Fac != null) { var sc0 = DrmCells.Frame(y, map, _shift, 3, DrmCellMap.Sdc, 3, map.NumSdcCellsPerSuperframe); if (sc0 != null && DrmSdc.TryDecode4Qam(sc0, out _)) Log?.Invoke($"SDC valid at frame id {id} (FAC {(fac != null ? fac.FrameId.ToString() : "-")}) frame#{FacTotal}"); }
                if (id == 0 && Fac != null)
                {
                    var sc = DrmCells.Frame(y, map, _shift, 3, DrmCellMap.Sdc, 3, map.NumSdcCellsPerSuperframe, out var sw); var swu = UseWeights ? sw : null;
                    if (DebugTrack) Log?.Invoke($"sdc try: cells {sc?.Length} fac4={Fac.SdcIs4Qam}");
                    if (sc != null && (Fac.SdcIs4Qam ? DrmSdc.TryDecode4Qam(sc, out var si, swu, Fac.MscMode is 1 or 2) : DrmSdc.TryDecode16Qam(sc, out si, swu, Fac.MscMode is 1 or 2)))
                    {
                        Sdc = Merge(Sdc, si!); SdcDecoded?.Invoke(Sdc);
                        UpdateLayout();
                    }
                    foreach (var l in _mscZ) l.Clear(); foreach (var l in _mscW) l.Clear();
                }
                if (DrmCells.MscFrame(y, map, _shift, 3, id, out var z, out var wt)) { _mscZ[id].AddRange(z); _mscW[id].AddRange(wt); }
                if (id == 2) FinishSuperframe();
            }

            if (TrackingEnabled && fac != null) Track(y, map);        // only follow the signal while the FAC proves we are on it
            _framePos += (long)_spf * _ts;
            return true;
        }

        private static bool SameChannel(DrmFacInfo a, DrmFacInfo b) => a.Occupancy == b.Occupancy && a.MscMode == b.MscMode && a.SdcIs4Qam == b.SdcIs4Qam && a.LongInterleaver == b.LongInterleaver;

        private static DrmSdcInfo Merge(DrmSdcInfo? old, DrmSdcInfo cur)
        {
            if (old == null) return cur;
            if (cur.Streams.Count == 0) { cur.Streams.AddRange(old.Streams); cur.ProtectionA = old.ProtectionA; cur.ProtectionB = old.ProtectionB; cur.Hierarchical = old.Hierarchical; cur.HierProtection = old.HierProtection; cur.HierBytes = old.HierBytes; }
            foreach (var kv in old.Labels) if (!cur.Labels.ContainsKey(kv.Key)) cur.Labels[kv.Key] = kv.Value;
            foreach (var kv in old.Audio) if (!cur.Audio.ContainsKey(kv.Key)) cur.Audio[kv.Key] = kv.Value;
            foreach (var kv in old.LanguageCountry) if (!cur.LanguageCountry.ContainsKey(kv.Key)) cur.LanguageCountry[kv.Key] = kv.Value;
            if (cur.DataApps.Count == 0) cur.DataApps.AddRange(old.DataApps);
            foreach (var a in old.AltFreqs) if (!cur.AltFreqs.Exists(x => x.Khz == a.Khz)) cur.AltFreqs.Add(a);
            foreach (var s in old.Schedules) if (!cur.Schedules.Contains(s)) cur.Schedules.Add(s);
            foreach (var g in old.Regions) if (!cur.Regions.Contains(g)) cur.Regions.Add(g);
            foreach (var k in old.ServiceLinks) if (!cur.ServiceLinks.Contains(k)) cur.ServiceLinks.Add(k);
            foreach (var o in old.OtherServices) if (!cur.OtherServices.Contains(o)) cur.OtherServices.Add(o);
            foreach (var a in old.Announcements) if (!cur.Announcements.Exists(x => x.ShortIdMask == a.ShortIdMask && x.Elsewhere == a.Elsewhere && x.Ref == a.Ref && x.Support == a.Support)) cur.Announcements.Add(a);
            cur.UtcTime ??= old.UtcTime; return cur;
        }

        private static double Snr(Complex[] cells)
        {
            double err = 0; var r = 1 / Math.Sqrt(2);
            foreach (var c in cells) { var d = new Complex(Math.Sign(c.Real) * r, Math.Sign(c.Imaginary) * r) - c; err += d.Real * d.Real + d.Imaginary * d.Imaginary; }
            return -10 * Math.Log10(Math.Max(1e-6, err / cells.Length));
        }

        private void UpdateLayout()
        {
            if (Fac == null || Sdc == null || Sdc.Streams.Count == 0) return;
            if (_layoutFor != null && _layoutFor.ProtectionA == Sdc.ProtectionA && _layoutFor.ProtectionB == Sdc.ProtectionB && _layoutFor.HierProtection == Sdc.HierProtection && _layoutFor.HierBytes == Sdc.HierBytes && _layoutFor.Streams.SequenceEqual(Sdc.Streams)) return;      // same multiplex: keep the deinterleaver history
            if (Fac.MscMode == 3) _layout = DrmMlcSm.MakeMscLayout(2, _map!.NumMscCellsPerFrame, Sdc.Streams.Sum(t => t.lenA), Sdc.ProtectionA, Sdc.ProtectionB);
            else if (Fac.MscMode == 0) _layout = DrmMlcSm.MakeMscLayout(3, _map!.NumMscCellsPerFrame, Sdc.Streams.Sum(t => t.lenA), Sdc.ProtectionA, Sdc.ProtectionB);
            else _layout = null;
            _layoutHm = Fac.MscMode is 1 or 2 ? DrmMlcHm.Make(Fac.MscMode == 1, _map!.NumMscCellsPerFrame, Sdc.Streams.Sum(t => t.lenA), Sdc.ProtectionA, Sdc.ProtectionB, Sdc.HierProtection) : null;     // 1 = hierarchical on I (HMmix), 2 = on I and Q (HMsym)
            _layoutFor = Sdc; _deint ??= new DrmMscDeinterleaver(_map!.NumMscCellsPerFrame, Fac.LongInterleaver); _mscFrames = 0;
        }

        private void FinishSuperframe()
        {
            if ((_layout == null && _layoutHm == null) || _deint == null || Sdc == null) { foreach (var l in _mscZ) l.Clear(); foreach (var l in _mscW) l.Clear(); return; }
            var nf = _map!.NumMscCellsPerFrame;
            // the three transmission frames hold 3 * nf cells plus a few dummy cells at the end
            var all = new List<Complex>(); var allw = new List<double>(); for (var f = 0; f < 3; f++) { all.AddRange(_mscZ[f]); allw.AddRange(_mscW[f]); _mscZ[f].Clear(); _mscW[f].Clear(); }
            if (all.Count < 3 * nf) return;
            for (var f = 0; f < 3; f++)
            {
                _deint.Process(all.GetRange(f * nf, nf).ToArray(), allw.GetRange(f * nf, nf).ToArray(), out var z, out var w); _mscFrames++;
                if (_mscFrames < (Fac!.LongInterleaver ? 5 : 1)) continue;
                if (_layoutHm != null) { var (spp, vspp) = DrmMlcHm.Decode(z, w, _layoutHm); MscFrameDecoded?.Invoke(new DrmMscFrame { FrameNumber = _mscFrames, Streams = SplitStreamsHm(spp, vspp, _layoutHm, Sdc) }); continue; }
                var bits = DrmMlcSm.Decode(z, w, _layout!);
                MscFrameDecoded?.Invoke(new DrmMscFrame { FrameNumber = _mscFrames, Streams = SplitStreams(bits, _layout!, Sdc) });
            }
        }

        /// <summary>Hierarchical modes: stream 0 is the hierarchical frame (very strongly protected), streams 1.. come from the multiplex frame as usual.</summary>
        private static byte[][] SplitStreamsHm(byte[] spp, byte[] vspp, DrmMlcHm.Layout l, DrmSdcInfo sdc)
        {
            var res = new byte[sdc.Streams.Count][]; var offA = 0; var offB = l.BitsA;
            for (var s = 0; s < res.Length; s++)
            {
                if (s == 0) { var h = new byte[Math.Min(sdc.HierBytes, vspp.Length / 8)]; for (var i = 0; i < h.Length; i++) h[i] = Byte(vspp, 8 * i); res[0] = h; continue; }
                var (la, lb) = sdc.Streams[s]; var b = new byte[la + lb];
                for (var i = 0; i < la; i++) b[i] = Byte(spp, offA + 8 * i);
                for (var i = 0; i < lb; i++) b[la + i] = Byte(spp, offB + 8 * i);
                offA += 8 * la; offB += 8 * lb; res[s] = b;
            }
            return res;
        }

        private static byte[][] SplitStreams(byte[] bits, DrmMlcSm.Layout l, DrmSdcInfo sdc)
        {
            var res = new byte[sdc.Streams.Count][]; var offA = 0; var offB = l.BitsA;
            for (var s = 0; s < res.Length; s++)
            {
                var (la, lb) = sdc.Streams[s]; var b = new byte[la + lb];
                for (var i = 0; i < la; i++) b[i] = Byte(bits, offA + 8 * i);
                for (var i = 0; i < lb; i++) b[la + i] = Byte(bits, offB + 8 * i);
                offA += 8 * la; offB += 8 * lb; res[s] = b;
            }
            return res;
        }

        private static byte Byte(byte[] bits, int p) { var v = 0; for (var k = 0; k < 8 && p + k < bits.Length; k++) v = v << 1 | bits[p + k]; return (byte)v; }

        /// <summary>Residual frequency (continual pilots keep their phase from symbol to symbol) and timing (phase slope over the scattered pilots) -> corrections for the next frame.</summary>
        private void Track(Complex[][] y, DrmCellMap map)
        {
            var fp = Mode switch { DrmMode.A => DrmTables.TableFreqPilRobModA, DrmMode.B => DrmTables.TableFreqPilRobModB, DrmMode.C => DrmTables.TableFreqPilRobModC, _ => DrmTables.TableFreqPilRobModD };
            Complex acc = 0;
            for (var p = 0; p < fp.Length; p++)
            {
                var b = ((fp[p][0] + _shift) % _n + _n) % _n;
                for (var s = 3; s < 3 + _spf - 1; s++)
                {
                    var q = y[s + 1][b] * Complex.Conjugate(y[s][b]);
                    if (Mode == DrmMode.D && p != fp.Length - 1 && ((s - 3) & 1) == 1) q = -q;
                    acc += q;
                }
            }
            if (acc.Magnitude > 1e-9) { var phi = Math.Atan2(acc.Imaginary, acc.Real); var df = phi * _rate / (2 * Math.PI * _ts); if (Math.Abs(df) < 5) _freq += 0.5 * df; }

            // timing: phase advance per carrier of the channel estimate (a delay of tau samples turns H into exp(-j 2 pi k tau / n))
            Complex tacc = 0;
            foreach (var s in new[] { 3 + _spf / 4, 3 + _spf / 2, 3 + 3 * _spf / 4 })
            {
                var h = DrmChannel.Estimate(y, map, _shift, s, s - 3);
                for (var c = 1; c < h.Length; c++) tacc += h[c] * Complex.Conjugate(h[c - 1]);
            }
            if (tacc.Magnitude > 1e-12)
            {
                var slope = Math.Atan2(tacc.Imaginary, tacc.Real);          // radians per carrier
                var tau = -slope * _n / (2 * Math.PI);                      // delay in samples
                if (double.IsNaN(_tau0)) _tau0 = tau;
                var d = tau - _tau0; if (DebugTrack) Log?.Invoke($"track frame {FacTotal}: tau {tau:0.00} (ref {_tau0:0.00}) df {_freq:0.00}");
                if (Math.Abs(d) >= 1) { _framePos += (long)Math.Round(d); }          // the reference stays: moving the window changes the measured delay by the same amount, so the loop closes (moving the reference too made the correction chase itself and the clock drift of the dongle accumulated)
            }
        }
    }
}
