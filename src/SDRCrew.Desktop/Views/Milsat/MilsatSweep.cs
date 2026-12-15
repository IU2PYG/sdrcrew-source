using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Milsat
{
    /// <summary>A signal the sweep found and confirmed (the squelch opened on it).</summary>
    public sealed record MilsatDetection(DateTime Time, long FrequencyHz, double LevelDb, double SnrDb, string Known);

    /// <summary>
    /// The power of the whole band (every 4 kHz), built from the 2 MHz windows the dongle sees one after the other. A window writes
    /// only its middle part (the edges of the dongle's passband are weak and aliased) and never its centre spike.
    /// </summary>
    public sealed class BandSpectrum
    {
        public const int BinHz = 4000;
        private double[] _db = Array.Empty<double>();
        private bool[] _valid = Array.Empty<bool>();
        private readonly object _lock = new();

        public long LowHz { get; private set; }
        public long HighHz { get; private set; }
        public int Count => _db.Length;
        /// <summary>Increases at every change, so a view knows when to draw again.</summary>
        public int Version { get; private set; }

        public void Reset(long lowHz, long highHz)
        {
            lock (_lock)
            {
                LowHz = lowHz; HighHz = Math.Max(highHz, lowHz + BinHz * 16);
                var n = (int)((HighHz - LowHz) / BinHz) + 1;
                _db = new double[n]; _valid = new bool[n]; Version++;
            }
        }

        /// <summary>Writes one window: <paramref name="bins"/> are dB values across <paramref name="rateHz"/> around <paramref name="centerHz"/>.</summary>
        public void Write(long centerHz, IReadOnlyList<double> bins, int rateHz, long usableHz)
        {
            if (bins.Count == 0) return;
            lock (_lock)
            {
                var bw = rateHz / (double)bins.Count;
                for (var i = 0; i < bins.Count; i++)
                {
                    var f = centerHz - rateHz / 2.0 + (i + 0.5) * bw;
                    var d = Math.Abs(f - centerHz);
                    if (d > usableHz || d < 8000) continue;           // outside the useful part, or the centre spike
                    var idx = (int)Math.Floor((f - LowHz) / BinHz);
                    if (idx < 0 || idx >= _db.Length) continue;
                    _db[idx] = bins[i]; _valid[idx] = true;
                }
                Version++;
            }
        }

        /// <summary>The spectrum shrunk to <paramref name="pixels"/> columns (the strongest bin of each); NaN where nothing was measured yet.</summary>
        public double[] Resample(int pixels)
        {
            var res = new double[pixels];
            lock (_lock)
            {
                for (var p = 0; p < pixels; p++) res[p] = double.NaN;
                var n = _db.Length;
                if (n == 0 || pixels <= 0) return res;
                for (var i = 0; i < n; i++)
                {
                    if (!_valid[i]) continue;
                    var p = (int)((long)i * pixels / n);
                    if (double.IsNaN(res[p]) || _db[i] > res[p]) res[p] = _db[i];
                }
            }
            // the holes (a window's centre spike, columns between two bins) take the value of their neighbours
            var last = -1;
            for (var p = 0; p < pixels; p++)
            {
                if (double.IsNaN(res[p])) continue;
                if (last >= 0 && p - last > 1 && p - last < 12)
                    for (var q = last + 1; q < p; q++) res[q] = res[last] + (res[p] - res[last]) * (q - last) / (p - last);
                last = p;
            }
            return res;
        }

        /// <summary>The level that most of the band sits at (the noise floor): the lower quartile of what was measured.</summary>
        public double Floor()
        {
            lock (_lock)
            {
                var v = new List<double>(_db.Length);
                for (var i = 0; i < _db.Length; i++) if (_valid[i]) v.Add(_db[i]);
                if (v.Count < 8) return double.NaN;
                v.Sort();
                return v[v.Count / 4];
            }
        }

        public double Max()
        {
            lock (_lock)
            {
                var m = double.NaN;
                for (var i = 0; i < _db.Length; i++) if (_valid[i] && (double.IsNaN(m) || _db[i] > m)) m = _db[i];
                return m;
            }
        }

        /// <summary>The level at a frequency (strongest of the bins within 6 kHz), NaN if not measured.</summary>
        public double At(long hz)
        {
            lock (_lock)
            {
                var c = (int)Math.Round((hz - LowHz) / (double)BinHz);
                var m = double.NaN;
                for (var i = Math.Max(0, c - 1); i <= Math.Min(_db.Length - 1, c + 1); i++)
                    if (_valid[i] && (double.IsNaN(m) || _db[i] > m)) m = _db[i];
                return m;
            }
        }
    }

    /// <summary>
    /// Scanner-style sweep of a band wider than the dongle's 2 MHz: hop from window to window, keep the average of a few rows of each,
    /// and when something stands out of the noise tune on it and see whether the squelch opens. If it does, stay there while it is on
    /// the air (and ~3 s after it stops), then go on. Driven by the spectrum rows the engine publishes (10 per second).
    /// </summary>
    public sealed class MilsatSweeper
    {
        public const long UsableHz = 750_000, StepHz = 1_200_000;
        private const int SkipRows = 2, MeasureRows = 3, VerifyRows = 10, HangRows = 30, CarrierRows = 120, MaxHoldRows = 3000;      // 120 rows = 12 s, 3000 = 5 min on one signal at most

        public enum Phase { Idle, Hopping, Measuring, Verifying, Holding, Paused }

        private long[] _centers = Array.Empty<long>();
        private int _idx, _skip, _count, _verified, _hold, _holdTotal;
        private bool _everClosed;
        private Phase _beforePause;
        private double[]? _acc;
        private long _candidate; private double _candLevel, _candSnr;
        private readonly List<(long Hz, DateTime Until)> _ignored = new();

        public BandSpectrum Band { get; } = new();
        public bool Active { get; private set; }
        public Phase State { get; private set; } = Phase.Idle;
        public long CenterHz { get; private set; }
        public int Sweeps { get; private set; }
        public double ThresholdDb { get; set; } = 9;

        /// <summary>Moves the dongle to a window (nothing else changes: the tuned frequency shown to the user stays).</summary>
        public Action<long>? Hop { get; set; }
        /// <summary>Tunes on a signal (what the user sees and hears).</summary>
        public Action<long>? Tune { get; set; }
        public Func<bool>? SquelchOpen { get; set; }
        public Func<long, long>? Snap { get; set; }
        public Func<long, string>? Describe { get; set; }

        public event Action<MilsatDetection>? Detected;
        public event Action? SweepCompleted;
        public event Action? StateChanged;

        public void Start(long lowHz, long highHz)
        {
            var list = new List<long>();
            for (var c = lowHz + UsableHz; ; c += StepHz) { list.Add(c); if (c + UsableHz >= highHz) break; }
            _centers = list.ToArray();
            Band.Reset(lowHz, highHz);
            _idx = 0; Sweeps = 0; _ignored.Clear();
            Active = true;
            GoTo(_centers[0]);
        }

        public void Stop()
        {
            if (!Active) return;
            Active = false; State = Phase.Idle; StateChanged?.Invoke();
        }

        public bool Paused => State == Phase.Paused;
        /// <summary>True while the sweep is paused on a signal it had found (or was checking).</summary>
        public bool PausedOnSignal => State == Phase.Paused && _beforePause is Phase.Holding or Phase.Verifying;

        /// <summary>Stops where it is: on a signal it stays tuned, otherwise it just stops hopping.</summary>
        public void Pause()
        {
            if (!Active || State == Phase.Paused) return;
            _beforePause = State; State = Phase.Paused; StateChanged?.Invoke();
        }

        /// <summary>
        /// Goes on to the next frequency: from a pause, or when it stays too long on a signal. The frequency it leaves is not
        /// checked again for 2 minutes, otherwise the next (overlapping) window would catch the same signal at once.
        /// </summary>
        public void Resume()
        {
            if (!Active) return;
            var onSignal = State is Phase.Holding or Phase.Verifying || (State == Phase.Paused && _beforePause is Phase.Holding or Phase.Verifying);
            if (onSignal) _ignored.Add((_candidate, DateTime.UtcNow.AddMinutes(2)));
            Next();
        }

        private void GoTo(long hz)
        {
            CenterHz = hz; State = Phase.Hopping; _skip = SkipRows; _acc = null; _count = 0;
            Hop?.Invoke(hz);
            StateChanged?.Invoke();
        }

        private void Next()
        {
            _idx++;
            if (_idx >= _centers.Length) { _idx = 0; Sweeps++; SweepCompleted?.Invoke(); }
            GoTo(_centers[_idx]);
        }

        public void OnRow(SpectrumRow row)
        {
            if (!Active) return;
            switch (State)
            {
                case Phase.Paused:
                    break;
                case Phase.Hopping:
                    if (--_skip <= 0) { State = Phase.Measuring; _count = 0; _acc = null; StateChanged?.Invoke(); }
                    break;
                case Phase.Measuring:
                    Accumulate(row);
                    if (++_count >= MeasureRows) FinishMeasure(row);
                    break;
                case Phase.Verifying:
                    if (_skip > 0) { _skip--; break; }
                    if (SquelchOpen?.Invoke() == true)
                    {
                        State = Phase.Holding; _hold = HangRows; _holdTotal = 0; _everClosed = false; StateChanged?.Invoke();
                        var known = Describe?.Invoke(_candidate) ?? "";
                        Detected?.Invoke(new MilsatDetection(DateTime.Now, _candidate, _candLevel, _candSnr, known));
                    }
                    else if (++_verified >= VerifyRows) { _ignored.Add((_candidate, DateTime.UtcNow.AddSeconds(60))); Next(); }
                    break;
                case Phase.Holding:
                    {
                        _holdTotal++;
                        var open = SquelchOpen?.Invoke() == true;
                        if (!open) _everClosed = true;
                        if (!_everClosed && _holdTotal >= CarrierRows)
                        {
                            // open for 12 s without one pause: an unmodulated carrier, not traffic - leave it and do not come back for 5 minutes
                            _ignored.Add((_candidate, DateTime.UtcNow.AddMinutes(5))); Next();
                        }
                        else if (_holdTotal >= MaxHoldRows) { _ignored.Add((_candidate, DateTime.UtcNow.AddMinutes(1))); Next(); }
                        else if (open) _hold = HangRows;
                        else if (--_hold <= 0) { _ignored.Add((_candidate, DateTime.UtcNow.AddSeconds(20))); Next(); }   // not again in the next (overlapping) window
                    }
                    break;
            }
        }

        private void Accumulate(SpectrumRow row)
        {
            _acc ??= new double[row.Bins.Length];
            for (var i = 0; i < row.Bins.Length && i < _acc.Length; i++) _acc[i] += Math.Pow(10, row.Bins[i] / 10);
        }

        private void FinishMeasure(SpectrumRow row)
        {
            var avg = new double[_acc!.Length];
            for (var i = 0; i < avg.Length; i++) avg[i] = 10 * Math.Log10(_acc[i] / _count + 1e-15);
            Band.Write(CenterHz, avg, row.SampleRateHz, UsableHz);

            var cand = FindPeak(avg, row.SampleRateHz);
            if (cand is { } c && !IsIgnored(c.Hz))
            {
                _candidate = Snap?.Invoke(c.Hz) ?? c.Hz; _candLevel = c.Level; _candSnr = c.Snr;
                CenterHz = _candidate; State = Phase.Verifying; _skip = 3; _verified = 0;
                Tune?.Invoke(_candidate);
                StateChanged?.Invoke();
            }
            else Next();
        }

        private bool IsIgnored(long hz)
        {
            _ignored.RemoveAll(i => i.Until < DateTime.UtcNow);
            return _ignored.Any(i => Math.Abs(i.Hz - hz) < 15_000);
        }

        /// <summary>The strongest thing in the middle of a window that stands out of the noise by the threshold: not a lone spike unless it is very strong.</summary>
        private (long Hz, double Level, double Snr)? FindPeak(double[] avg, int rateHz)
        {
            var bw = rateHz / (double)avg.Length;
            var first = -1; var last = -1;
            for (var i = 0; i < avg.Length; i++)
            {
                var d = Math.Abs((i + 0.5) * bw - rateHz / 2.0);
                if (d > UsableHz - 40_000 || d < 14_000) continue;
                if (first < 0) first = i; last = i;
            }
            if (first < 0) return null;
            var sorted = new List<double>();
            for (var i = first; i <= last; i++) { var d = Math.Abs((i + 0.5) * bw - rateHz / 2.0); if (d >= 14_000 && d <= UsableHz - 40_000) sorted.Add(avg[i]); }
            sorted.Sort();
            var floor = sorted[sorted.Count / 2];
            var best = -1; var bestV = double.MinValue;
            for (var i = first; i <= last; i++)
            {
                var d = Math.Abs((i + 0.5) * bw - rateHz / 2.0);
                if (d < 14_000) continue;
                if (avg[i] > bestV) { bestV = avg[i]; best = i; }
            }
            if (best < 0 || bestV - floor < ThresholdDb) return null;
            var wide = (best > 0 && avg[best - 1] - floor >= ThresholdDb - 5) || (best < avg.Length - 1 && avg[best + 1] - floor >= ThresholdDb - 5);
            if (!wide && bestV - floor < ThresholdDb + 8) return null;           // a lone narrow spike is usually the dongle's own spur
            // centre of mass of the bins within 3 dB of the peak
            double sw = 0, sf = 0;
            for (var i = Math.Max(0, best - 4); i <= Math.Min(avg.Length - 1, best + 4); i++)
                if (avg[i] >= bestV - 3) { var w = Math.Pow(10, avg[i] / 10); sw += w; sf += w * ((i + 0.5) * bw - rateHz / 2.0); }
            var hz = CenterHz + (long)Math.Round(sf / sw);
            return (hz, bestV, bestV - floor);
        }
    }
}
