using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // Receive-only FT8/FT4/FT2/JT65/MSK144 decoding. Takes the same 8kHz mono PCM stream the speaker
    // would otherwise play (SpectrumEngine.SubscribeAudio, mode = Usb), resamples it to the 12kHz jt9
    // requires, cuts it into snippets aligned to UTC period boundaries (15s FT8/MSK144, 7.5s FT4,
    // 3.75s FT2, 60s JT65 - all divide a minute evenly, so cutting on Unix-epoch-second boundaries
    // lines up with the wall clock exactly like real WSJT-X does), and gives each snippet to the decoder (FT8, FT4 and FT2: our own code in Services/Ftx; the other modes: jt9.exe once per snippet).
    //
    // jt9.exe here is from WSJT-Z (see AppPaths.Jt9Exe) - mainline WSJT-X has no FT2, WSJT-Z adds it
    // with a native "-2"/"--ft2" flag (switched 2026-09-30 from the earlier Decodium 3 FT2 build,
    // which only had FT2 via an undocumented "-5"/"--ft4" + period trick). Its FT8/FT4/JT65/MSK144
    // stdout all share one "classic" fixed-width line format WSJT-X has used for decades (verified by
    // reading the format strings embedded in jt9.exe itself - same field offsets regardless of the
    // 4-char mode marker, which we never need to parse since we already know which mode we asked jt9
    // to decode):
    //   format(i6.6,i4,f5.1,i5,' ~ ',1x,a37,1x,a2)   -- FT8 (literal ' ~ ')
    //   format(i6.6,i4,f5.1,i5,' + ',1x,a37,1x,a2)   -- FT4 (literal ' + ')
    //   format(i6.6,i4,f5.1,i5,a4,a37,a1)            -- JT65/MSK144 (a4 marker, 2 chars shorter overall)
    // FT2's own format (identical in both Decodium and WSJT-Z's jt9.exe - recovered from each binary,
    // no public docs for either fork):
    //   format(i6.6,i4,i5,f6.1,f8.0,i4,3x,a37,' FT2')
    // The exact semantics of FT2's extra numeric fields aren't documented anywhere, so only the
    // message (the right-anchored a37 field, unambiguous either way) is parsed with full
    // confidence for FT2; SNR/DT/freq are best-effort for that mode only.
    //
    // JT9 mode (jt9 -9) is deliberately NOT offered: the earlier Decodium build reliably segfaulted on
    // that flag (confirmed empirically with a synthetic WAV) - not re-verified against WSJT-Z since
    // JT9 isn't otherwise needed. Q65/FST4/FST4W do run without crashing but need a per-band period+
    // submode picker (their period isn't fixed like the modes above) - a bigger feature, not added yet.
    public class DigitalModeEngine : IDisposable
    {
        private const int InputSampleRateHz = 8_000;
        public const int Jt9SampleRateHz = 12_000;
        private const int DecodeDepth = 2; // 1-3, jt9 default is 1; 2 is a reasonable sensitivity/CPU trade-off

        private readonly string _workDir = Path.Combine(Path.GetTempPath(), "SDRCrew", "digital");
        private readonly object _lock = new();

        private DigitalMode _mode = DigitalMode.Ft8;
        private volatile bool _running;
        private DateTime _startUtc;
        private long _totalOutSamples;
        private long _lastPeriodIndex = -1;
        private double _resamplePhase;
        private short _lastInputSample;
        private List<short> _snippetBuffer = new();
        private DateTime _snippetStartUtc;

        public event Action<DigitalDecode>? Decoded;
        public event Action<string>? StatusChanged; // raw diagnostic lines (process errors, jt9 stderr, ...)

        public bool IsRunning => _running;
        public DigitalMode Mode => _mode;

        // Sample rate of the PCM given to Feed(): 8 kHz from the local receivers, 12 kHz from a remote KiwiSDR.
        public int InputRateHz { get; set; } = InputSampleRateHz;

        /// <summary>
        /// Frequency (Hz, at a UTC instant) by which the audio of a satellite pass is still moved up by the Doppler shift the receiver did not follow
        /// (the Doppler minus the stepwise retuning). When set, FT8/FT4/FT2 slots are corrected before decoding; the audio frequency at the slot start is kept.
        /// </summary>
        public Func<DateTime, double>? ResidualShiftHz { get; set; }
        // above 12 kHz (a sound card at 44.1 / 48 kHz) the audio is low-passed before the rate is reduced: without it the noise above 6 kHz folds into the band of the signals
        private SDRCrew.Web.Services.Dsp.AntiAliasFilter? _aa; private int _aaRate;

        public void Start(DigitalMode mode)
        {
            AppLog.Write("Digitale", $"avvio modo {mode}: periodo {DigitalModeInfo.PeriodSeconds(mode)} s, ora UTC del PC {DateTime.UtcNow:HH:mm:ss}, " +
                "decoder nativo");
            lock (_lock)
            {
                _mode = mode;
                _startUtc = ClockSync.UtcNow;
                _totalOutSamples = 0;
                _lastPeriodIndex = -1;
                _resamplePhase = 0;
                _lastInputSample = 0;
                _snippetBuffer = new List<short>();
                _running = true;
            }
            try { Directory.CreateDirectory(_workDir); } catch { /* best effort - decode just won't run if this fails */ }
        }

        public void SetMode(DigitalMode mode)
        {
            lock (_lock)
            {
                if (_mode == mode) return;
                _mode = mode;
                // A half-filled buffer from the old period length would decode as noise - drop it
                // and let the next period boundary start a clean snippet.
                _snippetBuffer = new List<short>();
                _lastPeriodIndex = -1;
            }
        }

        public void Stop()
        {
            lock (_lock) { _running = false; }
        }

        // Called from the audio-pump loop with 8kHz 16-bit mono PCM (little-endian) chunks - the
        // same stream SpectrumViewModel otherwise writes straight to the speaker.
        public void Feed(ReadOnlySpan<byte> pcmBytes)
        {
            if (!_running || pcmBytes.Length < 2) return;
            var n = pcmBytes.Length / 2;

            lock (_lock)
            {
                if (!_running) return;
                var step = (double)InputRateHz / Jt9SampleRateHz; // 2/3 for 8 kHz input (1 for 12 kHz): input intervals per output sample
                if (InputRateHz > Jt9SampleRateHz + 500) { if (_aa == null || _aaRate != InputRateHz) { _aa = new SDRCrew.Web.Services.Dsp.AntiAliasFilter(InputRateHz, 5200); _aaRate = InputRateHz; } }
                else _aa = null;

                // The period clock is the sample count from _startUtc. If audio started later than Start() (a remote receiver connected after the
                // window opened) or paused for a while, that clock is behind real time and the FT8/FT4 periods would be cut at the wrong
                // seconds, so nothing decodes: re-anchor it to the wall clock when the two differ by more than a second.
                var chunkSec = n / (double)InputRateHz;
                var expectedNow = _startUtc.AddSeconds(_totalOutSamples / (double)Jt9SampleRateHz);
                var wallStart = ClockSync.UtcNow.AddSeconds(-chunkSec);
                var lag = (wallStart - expectedNow).TotalSeconds;
                if (lag > 1.0 && lag <= 20.0 && _lastPeriodIndex >= 0 && _totalOutSamples > 0)
                {
                    // A short hole in the audio (the receiver dropped blocks, or the stream stalled for a few seconds): keep the clock and fill the hole
                    // with silence, so the period boundaries stay right and the slot that holds the hole still decodes what was received (resetting threw the whole slot away).
                    var fill = (long)Math.Round(lag * Jt9SampleRateHz);
                    AppLog.Write("Digitale", $"lacuna di {lag:0.0} s nell'audio riempita con silenzio (l'orologio dei periodi resta)");
                    for (long k = 0; k < fill; k++) AppendOutputSample(0);
                }
                else if (Math.Abs(lag) > 1.0)
                {
                    AppLog.Write("Digitale", $"orologio dei periodi riallineato (scarto {(wallStart - expectedNow).TotalSeconds:0.0} s)");
                    _startUtc = wallStart;
                    _totalOutSamples = 0;
                    _lastPeriodIndex = -1;
                    _resamplePhase = 0;
                    _snippetBuffer = new List<short>();
                }

                for (var i = 0; i < n; i++)
                {
                    var cur = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                    if (_aa != null) cur = (short)Math.Clamp(_aa.Process(cur), short.MinValue, short.MaxValue);
                    while (_resamplePhase < 1.0)
                    {
                        var v = (short)(_lastInputSample + (cur - _lastInputSample) * _resamplePhase);
                        AppendOutputSample(v);
                        _resamplePhase += step;
                    }
                    _resamplePhase -= 1.0;
                    _lastInputSample = cur;
                }
            }
        }

        // Must be called under _lock. Advances the sample clock, detects UTC period-boundary
        // crossings, and flushes the just-completed snippet to a background decode when one happens.
        private void AppendOutputSample(short sample)
        {
            var nowUtc = _startUtc.AddSeconds(_totalOutSamples / (double)Jt9SampleRateHz);
            _totalOutSamples++;

            var periodSeconds = DigitalModeInfo.PeriodSeconds(_mode);
            var epochSeconds = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeMilliseconds() / 1000.0;
            var periodIndex = (long)Math.Floor(epochSeconds / periodSeconds);

            if (periodIndex != _lastPeriodIndex)
            {
                if (_lastPeriodIndex >= 0 && _snippetBuffer.Count > 0)
                {
                    var samples = _snippetBuffer.ToArray();
                    var startUtc = _snippetStartUtc;
                    var mode = _mode;
                    _ = Task.Run(() => DecodeSnippetAsync(startUtc, samples, mode));
                }
                _snippetBuffer = new List<short>((int)(periodSeconds * Jt9SampleRateHz) + 8);
                _snippetStartUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(periodIndex * periodSeconds * 1000)).UtcDateTime;
                _lastPeriodIndex = periodIndex;
            }

            _snippetBuffer.Add(sample);
        }

        // callsigns heard in earlier slots, so that a message that carries one only as a hash can be written out in full (one table per mode, kept while the engine lives)
        private readonly Dictionary<DigitalMode, SDRCrew.Web.Services.Ftx.FtxCallsignHash> _ftxHashes = new();

        // callsigns heard in LQ messages (all four LQ modes), to write out those that later travel as a hash
        private readonly HashSet<string> _lqCalls = new();

        /// <summary>FT8, FT4, FT2 and the LQ modes are decoded by our own code (Services/Ftx): no jt9 process, no WAV file.</summary>
        private void DecodeNative(DateTime periodStartUtc, short[] samples, DigitalMode mode)
        {
            try
            {
                SDRCrew.Web.Services.Ftx.FtxCallsignHash hash;
                lock (_ftxHashes) { if (!_ftxHashes.TryGetValue(mode, out hash!)) _ftxHashes[mode] = hash = new SDRCrew.Web.Services.Ftx.FtxCallsignHash(); }
                var x = new float[samples.Length]; for (var i = 0; i < x.Length; i++) x[i] = samples[i] / 32768f;
                var shift = ResidualShiftHz;
                if (shift != null)
                {
                    // the shift is tabulated every 0.25 s (it comes from an orbit calculation) and interpolated, relative to its value at the slot start
                    var secs = samples.Length / (double)Jt9SampleRateHz; var step = 0.25; var n = (int)Math.Ceiling(secs / step) + 2; var tab = new double[n];
                    for (var k = 0; k < n; k++) tab[k] = shift(periodStartUtc.AddSeconds(k * step));
                    var span = tab.Max() - tab.Min();
                    if (span > 0.5)
                    {
                        x = SDRCrew.Web.Services.Ftx.DopplerCorrector.Correct(x, Jt9SampleRateHz, t => { var u = Math.Clamp(t / step, 0, n - 1.001); var k = (int)u; return tab[k] + (tab[k + 1] - tab[k]) * (u - k) - tab[0]; });
                        AppLog.Write("Digitale", $"Doppler residuo di {span:0.0} Hz nella finestra {periodStartUtc:HH:mm:ss}: corretto prima della decodifica");
                    }
                }
                var protocol = mode switch
                {
                    DigitalMode.Ft4 => SDRCrew.Web.Services.Ftx.FtxProtocol.Ft4, DigitalMode.Ft2 => SDRCrew.Web.Services.Ftx.FtxProtocol.Ft2,
                    DigitalMode.Lq8 => SDRCrew.Web.Services.Ftx.FtxProtocol.Lq8, DigitalMode.Lq4 => SDRCrew.Web.Services.Ftx.FtxProtocol.Lq4,
                    DigitalMode.Lq2 => SDRCrew.Web.Services.Ftx.FtxProtocol.Lq2, DigitalMode.Lq16 => SDRCrew.Web.Services.Ftx.FtxProtocol.Lq16,
                    _ => SDRCrew.Web.Services.Ftx.FtxProtocol.Ft8,
                };
                if (DigitalModeInfo.IsLq(mode) && StationCallsign.IsValid(StationCallsign.Value)) lock (_lqCalls) _lqCalls.Add(StationCallsign.Value.ToUpperInvariant());
                var decoder = new SDRCrew.Web.Services.Ftx.FtxDecoder(protocol, Jt9SampleRateHz, hash)
                { CallsignValidator = c => CallsignCountry.Lookup(c) != null, MyCall = StationCallsign.IsValid(StationCallsign.Value) ? StationCallsign.Value : null, LqCalls = _lqCalls };
                var sw = Stopwatch.StartNew(); var results = decoder.Decode(x); sw.Stop();
                AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss} {mode}: {samples.Length} campioni, decodifica nativa {results.Count} messaggi in {sw.ElapsedMilliseconds} ms");
                foreach (var r in results)
                {
                    var call = ExtractCallsign(r.Text);
                    Decoded?.Invoke(new DigitalDecode(periodStartUtc, mode, (int)Math.Round(r.SnrDb), Math.Round(r.TimeSeconds - (mode is DigitalMode.Ft2 or DigitalMode.Lq2 ? 0.2 : 0.5), 1), (int)Math.Round(r.FrequencyHz), r.Text,
                        call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(r.Text)));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Digitale", "ERRORE decodifica nativa: " + ex);
                StatusChanged?.Invoke("FT8/FT4: " + ex.Message);
            }
        }

        /// <summary>WSPR is decoded by our own code (Services/Wspr): no wsprd process, no WAV file.</summary>
        private void DecodeWsprNative(DateTime periodStartUtc, short[] samples)
        {
            try
            {
                var x = new float[samples.Length]; for (var i = 0; i < x.Length; i++) x[i] = samples[i] / 32768f;
                var sw = Stopwatch.StartNew(); var results = new SDRCrew.Web.Services.Wspr.WsprDecoder().Decode(x); sw.Stop();
                AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss} Wspr: {samples.Length} campioni, decodifica nativa {results.Count} messaggi in {sw.ElapsedMilliseconds} ms");
                foreach (var r in results)
                {
                    var call = ExtractCallsign(r.Text);
                    var text = SDRCrew.Web.Services.Wspr.WsprBalloon.Decode(r.Call, r.Grid, r.PowerDbm) is { } bal ? r.Text + "  [" + Loc.T("pallone", "balloon") + " " + bal.Text + "]" : r.Text;
                    Decoded?.Invoke(new DigitalDecode(periodStartUtc, DigitalMode.Wspr, (int)Math.Round(r.SnrDb), Math.Round(r.Dt, 1), (int)Math.Round(r.FrequencyHz), text,
                        call != null ? CallsignCountry.Lookup(call) : null, r.Grid));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Digitale", "ERRORE decodifica WSPR nativa: " + ex);
                StatusChanged?.Invoke("WSPR: " + ex.Message);
            }
        }

        private void DecodeJt65Native(DateTime periodStartUtc, short[] samples)
        {
            try
            {
                var x = new float[samples.Length]; for (var i = 0; i < x.Length; i++) x[i] = samples[i] / 32768f;
                var sw = Stopwatch.StartNew(); var results = new SDRCrew.Web.Services.Jt65.Jt65Decoder().Decode(x); sw.Stop();
                AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss} Jt65: {samples.Length} campioni, decodifica nativa {results.Count} messaggi in {sw.ElapsedMilliseconds} ms");
                foreach (var r in results)
                {
                    var call = ExtractCallsign(r.Text);
                    Decoded?.Invoke(new DigitalDecode(periodStartUtc, DigitalMode.Jt65, (int)Math.Round(r.SnrDb), Math.Round(r.Dt, 1), (int)Math.Round(r.FrequencyHz), r.Text,
                        call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(r.Text)));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Digitale", "ERRORE decodifica JT65 nativa: " + ex);
                StatusChanged?.Invoke("JT65: " + ex.Message);
            }
        }

        private void DecodeMsk144Native(DateTime periodStartUtc, short[] samples)
        {
            try
            {
                var x = new float[samples.Length]; for (var i = 0; i < x.Length; i++) x[i] = samples[i] / 32768f;
                var sw = Stopwatch.StartNew(); var results = new SDRCrew.Web.Services.Msk144.Msk144Decoder().Decode(x); sw.Stop();
                AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss} Msk144: {samples.Length} campioni, decodifica nativa {results.Count} messaggi in {sw.ElapsedMilliseconds} ms");
                foreach (var r in results)
                {
                    var call = ExtractCallsign(r.Text);
                    Decoded?.Invoke(new DigitalDecode(periodStartUtc, DigitalMode.Msk144, r.SnrDb, Math.Round(r.TimeSeconds, 1), (int)Math.Round(r.FrequencyHz), r.Text,
                        call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(r.Text)));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Digitale", "ERRORE decodifica MSK144 nativa: " + ex);
                StatusChanged?.Invoke("MSK144: " + ex.Message);
            }
        }

        private void DecodeQ65Native(DateTime periodStartUtc, short[] samples, DigitalMode mode)
        {
            try
            {
                var period = (int)DigitalModeInfo.PeriodSeconds(mode);
                var x = new float[samples.Length]; for (var i = 0; i < x.Length; i++) x[i] = samples[i] / 32768f;
                var sw = Stopwatch.StartNew(); var results = new SDRCrew.Web.Services.Q65.Q65Decoder(period, DigitalModeInfo.Q65Sub(mode)) { Depth = period <= 15 ? 2 : 3, MyCall = StationCallsign.IsValid(StationCallsign.Value) ? StationCallsign.Value : null }.Decode(x); sw.Stop();
                AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss} {mode}: {samples.Length} campioni, decodifica nativa {results.Count} messaggi in {sw.ElapsedMilliseconds} ms");
                foreach (var r in results)
                {
                    var call = ExtractCallsign(r.Text);
                    Decoded?.Invoke(new DigitalDecode(periodStartUtc, mode, r.SnrDb, Math.Round(r.Dt, 1), (int)Math.Round(r.FrequencyHz), r.Text,
                        call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(r.Text)));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Digitale", "ERRORE decodifica Q65 nativa: " + ex);
                StatusChanged?.Invoke("Q65: " + ex.Message);
            }
        }

        private void DecodeJs8Native(DateTime periodStartUtc, short[] samples, DigitalMode mode)
        {
            try
            {
                var x = new float[samples.Length]; for (var i = 0; i < x.Length; i++) x[i] = samples[i] / 32768f;
                var sw = Stopwatch.StartNew(); var results = new SDRCrew.Web.Services.Js8.Js8Decoder(SDRCrew.Web.Services.Js8.Js8Submode.FromLetter(DigitalModeInfo.Js8Letter(mode))).Decode(x); sw.Stop();
                AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss} {mode}: {samples.Length} campioni, decodifica nativa {results.Count} messaggi in {sw.ElapsedMilliseconds} ms");
                foreach (var r in results)
                {
                    var text = (SDRCrew.Web.Services.Js8.Js8Message.Unpack(r.Frame, r.Type) ?? r.Frame).Trim();
                    var call = ExtractCallsign(text);
                    Decoded?.Invoke(new DigitalDecode(periodStartUtc, mode, (int)Math.Round(r.SnrDb), Math.Round(r.Dt, 1), (int)Math.Round(r.FrequencyHz), text,
                        call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(text)));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Digitale", "ERRORE decodifica JS8 nativa: " + ex);
                StatusChanged?.Invoke("JS8: " + ex.Message);
            }
        }

        private async Task DecodeSnippetAsync(DateTime periodStartUtc, short[] samples, DigitalMode mode)
        {
            if (mode is DigitalMode.Ft8 or DigitalMode.Ft4 or DigitalMode.Ft2 || DigitalModeInfo.IsLq(mode)) { DecodeNative(periodStartUtc, samples, mode); return; }
            if (mode == DigitalMode.Wspr) { DecodeWsprNative(periodStartUtc, samples); return; }
            if (DigitalModeInfo.IsJs8(mode)) { DecodeJs8Native(periodStartUtc, samples, mode); return; }
            if (mode == DigitalMode.Jt65) { DecodeJt65Native(periodStartUtc, samples); return; }
            if (mode == DigitalMode.Msk144) { DecodeMsk144Native(periodStartUtc, samples); return; }
            if (DigitalModeInfo.IsQ65(mode)) { DecodeQ65Native(periodStartUtc, samples, mode); return; }
            // every mode is decoded natively above; the old jt9/wsprd/js8cli path is gone
            AppLog.Write("Digitale", $"periodo {periodStartUtc:HH:mm:ss}: modo {mode} senza decodificatore"); await Task.CompletedTask;
        }

        private static readonly Regex Ft2Numbers = new(@"-?\d+(?:\.\d+)?", RegexOptions.Compiled);

        // Report/control tokens that can look superficially callsign-like (contain digits) but aren't
        // one: signal reports ("-09", "+05", "R-09"), sign-off tokens, and bare 4/6-char Maidenhead grid
        // locators (two letters A-R, two digits, optionally two more letters A-X - e.g. "JN45", "JN45AA").
        private static readonly Regex ReportOrControl = new(@"^(R?[+-]?\d{1,2}|RRR|RR73|R73|73|OOO)$", RegexOptions.Compiled);
        private static readonly Regex Grid = new(@"^[A-R]{2}\d{2}([A-X]{2})?$", RegexOptions.Compiled);
        private static readonly HashSet<string> NonCallTokens = new(StringComparer.Ordinal)
            { "CQ", "DE", "QRZ", "AGN", "TEST", "TU", "R" };

        // Picks the callsign a decoded message's country should be shown for - the LAST token that
        // looks like one, skipping "CQ"/qualifiers, signal reports and grid locators. FT8/FT4/JT65/
        // MSK144 messages are either "CQ <call> <grid>" (one callsign - the sender) or
        // "<to-call> <from-call> <report/grid/RRR/73>" (two callsigns - the second one is whoever is
        // actually transmitting this message, the first is just who they're addressing), so the last
        // plausible candidate is always the sender in both forms.
        internal static string? ExtractCallsign(string message)
        {
            string? found = null;
            foreach (var raw in message.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim('<', '>'); // FT8 wraps non-standard/hashed calls in <...>
                if (token.Length < 3 || token.Length > 13) continue;
                if (NonCallTokens.Contains(token)) continue;
                if (ReportOrControl.IsMatch(token)) continue;
                if (Grid.IsMatch(token)) continue;

                var bare = token.Replace("/", "");
                var hasDigit = false; var hasLetter = false;
                foreach (var c in bare)
                {
                    if (char.IsDigit(c)) hasDigit = true;
                    else if (char.IsLetter(c)) hasLetter = true;
                }
                if (hasDigit && hasLetter) found = token;
            }
            return found;
        }

        // Finds a Maidenhead grid locator in the message, if any - typically only present on a CQ
        // call ("CQ <call> <grid>"); exchange/report messages usually don't carry one. Reuses the
        // same Grid regex ExtractCallsign already uses to recognise (and skip) a grid token.
        // ReportOrControl must be checked first: "RR73" is a valid sign-off token that also happens
        // to fit the Maidenhead shape (2 letters A-R + 2 digits) by pure coincidence - a real bug
        // found live (RR73 was showing up as a "locator", producing a bogus distance/country).
        internal static string? ExtractGrid(string message)
        {
            foreach (var raw in message.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim('<', '>');
                if (ReportOrControl.IsMatch(token)) continue;
                if (Grid.IsMatch(token)) return token;
            }
            return null;
        }

        // FT8/FT4/JT65/MSK144 messages are built from a small fixed alphabet - uppercase A-Z, 0-9,
        // space and a handful of punctuation ('/','-','+','.','<','>') - never a lowercase letter or a
        // backslash. A stray non-decode line misread as a message (see ParseLine) reliably has one or
        // the other (a Windows path, in the one real case seen live), so this is a cheap, safe filter
        // that doesn't depend on guessing this fork's exact numeric field widths.
        private static bool LooksLikeDecodedText(string msg)
        {
            foreach (var c in msg)
            {
                if (char.IsLower(c) || c == '\\') return false;
            }
            return true;
        }

        // wsprd line: "HHMM snr dt freq drift CALL GRID PWR" (printf "%4s %3.0f %4.1f %10.6f %2d  %-s"); the frequency is the
        // offset in MHz inside the passband because we do not pass the dial frequency.
        private static readonly Regex WsprLine = new(@"^\s*\d{4}\s+(-?\d+)\s+(-?\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s+(-?\d+)\s+(.+?)\s*$", RegexOptions.Compiled);

        internal static DigitalDecode? ParseWsprLine(string line, DateTime periodStartUtc)
        {
            var m = WsprLine.Match(line);
            if (!m.Success) return null;
            var message = m.Groups[5].Value.Trim();
            if (message.Length == 0 || message.Contains('\\')) return null;
            var snr = (int)double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var dt = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var audio = (int)Math.Round(double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * 1e6);
            var call = ExtractCallsign(message);
            return new DigitalDecode(periodStartUtc, DigitalMode.Wspr, snr, dt, audio, message,
                call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(message));
        }

        // Q65: "HHMM[SS] snr dt freq : message   q0" - the time field is 4 digits on the longer periods, so the columns move
        private static readonly Regex Q65Line = new(@"^\s*\d{4,6}\s+(-?\d+)\s+(-?\d+\.\d)\s+(\d+)\s+\S\s+(.+?)\s*$", RegexOptions.Compiled);

        internal static DigitalDecode? ParseQ65Line(string line, DateTime periodStartUtc, DigitalMode mode)
        {
            var m = Q65Line.Match(line);
            if (!m.Success) return null;
            var message = Regex.Replace(m.Groups[4].Value, @"\s+q\d+\s*$", "").Trim();
            if (message.Length == 0 || !LooksLikeDecodedText(message)) return null;
            var snr = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var dt = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var freq = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            var call = ExtractCallsign(message);
            return new DigitalDecode(periodStartUtc, mode, snr, dt, freq, message, call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(message));
        }

        // js8cli line: "snr dt freq mode type quality frame | unpacked message"
        internal static DigitalDecode? ParseJs8Line(string line, DateTime periodStartUtc, DigitalMode mode)
        {
            var bar = line.IndexOf(" | ", StringComparison.Ordinal);
            if (bar < 0) return null;
            var head = line[..bar].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length < 7) return null;
            var message = line[(bar + 3)..].Trim();
            if (message.Length == 0) return null;
            if (!int.TryParse(head[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var snr)) return null;
            double.TryParse(head[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var dt);
            double.TryParse(head[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var freq);
            double.TryParse(head[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var quality);
            if (quality < 0.17) message = "[" + message + "]";   // low confidence, as JS8Call itself marks it
            var call = ExtractCallsign(message);
            return new DigitalDecode(periodStartUtc, mode, snr, dt, (int)Math.Round(freq), message,
                call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(message));
        }

        private static DigitalDecode? ParseLine(string line, DateTime periodStartUtc, DigitalMode mode)
        {
            if (mode == DigitalMode.Wspr) return ParseWsprLine(line, periodStartUtc);
            if (DigitalModeInfo.IsJs8(mode)) return ParseJs8Line(line, periodStartUtc, mode);
            if (DigitalModeInfo.IsQ65(mode)) return ParseQ65Line(line, periodStartUtc, mode);
            try
            {
                if (mode == DigitalMode.Ft2)
                {
                    // Right-anchored: "...' FT2'" is a fixed 4-char literal immediately after the a37
                    // message field - reliable regardless of the numeric prefix's exact field widths.
                    if (!line.EndsWith(" FT2", StringComparison.Ordinal) || line.Length < 41) return null;
                    var message = line[^41..^4].Trim();
                    var prefix = line.Length > 41 ? line[6..^41] : "";
                    var nums = Ft2Numbers.Matches(prefix);
                    var snr = nums.Count > 0 ? (int)double.Parse(nums[0].Value, CultureInfo.InvariantCulture) : 0;
                    var dt = 0.0;
                    var freq = 0;
                    foreach (Match m in nums)
                    {
                        if (m.Value.Contains('.') && dt == 0.0) dt = double.Parse(m.Value, CultureInfo.InvariantCulture);
                        else if (!m.Value.Contains('.') && Math.Abs(double.Parse(m.Value, CultureInfo.InvariantCulture)) > 100) freq = (int)double.Parse(m.Value, CultureInfo.InvariantCulture);
                    }
                    if (message.Length == 0) return null;
                    var ft2Call = ExtractCallsign(message);
                    return new DigitalDecode(periodStartUtc, mode, snr, dt, freq, message,
                        ft2Call != null ? CallsignCountry.Lookup(ft2Call) : null, ExtractGrid(message));
                }

                // FT8/FT4/JT65/MSK144: format(i6.6,i4,f5.1,i5,' ~ '|' + ',1x,a37,1x,a2) -> classic
                // layout. Field widths are trusted loosely (default to 0 on a parse miss, as before) -
                // an earlier attempt at strictly requiring every numeric field to parse rejected real
                // decodes too (this fork's exact field widths aren't guaranteed down to the byte for
                // every mode/decoder path), which is worse than the bug it was chasing. Instead, reject
                // on the one thing a genuine decoded message can never contain: jt9 -q only suppresses
                // "<DecodeFinished>", not every other diagnostic it might print to stdout, and a stray
                // line mentioning the -a/-t working directory (real bug seen live: a temp-folder path
                // fragment showed up as a "decoded message") always has a backslash or a lowercase
                // letter - neither appears in the uppercase-only FT8/FT4/JT65/MSK144 message alphabet.
                if (line.Length < 61) return null;
                var snrPart = line[6..10].Trim();
                var dtPart = line[10..15].Trim();
                var freqPart = line[15..20].Trim();
                var msg = line[24..61].Trim();
                if (msg.Length == 0 || !LooksLikeDecodedText(msg)) return null;
                var snrDb = int.TryParse(snrPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
                var dtSeconds = double.TryParse(dtPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0.0;
                var freqHz = int.TryParse(freqPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;
                var call = ExtractCallsign(msg);
                return new DigitalDecode(periodStartUtc, mode, snrDb, dtSeconds, freqHz, msg,
                    call != null ? CallsignCountry.Lookup(call) : null, ExtractGrid(msg));
            }
            catch { return null; }
        }

        public void Dispose() => Stop();
    }
}
