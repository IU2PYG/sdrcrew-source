using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>The header that opens a D-STAR DV transmission: flags and the four callsign fields.</summary>
    public sealed class DStarHeader
    {
        public int Flag1, Flag2, Flag3; public string Rpt2 = "", Rpt1 = "", Ur = "", My = "", My2 = ""; public int ChannelErrors;
        public bool Emergency => (Flag1 & 0x20) != 0; public bool Data => (Flag1 & 0x80) != 0; public bool Repeater => (Flag1 & 0x40) != 0;
        public override string ToString() => $"{My.Trim()}/{My2.Trim()} -> {Ur.Trim()} via {Rpt1.Trim()} / {Rpt2.Trim()}" + (Emergency ? " EMERGENCY" : "");
        public static DStarHeader Parse(byte[] h) => new() { Flag1 = h[0], Flag2 = h[1], Flag3 = h[2], Rpt2 = DStarFec.Text(h, 3, 8), Rpt1 = DStarFec.Text(h, 11, 8), Ur = DStarFec.Text(h, 19, 8), My = DStarFec.Text(h, 27, 8), My2 = DStarFec.Text(h, 35, 4) };
    }

    public sealed class DStarVoice { public short[] Pcm = Array.Empty<short>(); public int Index, Errors; public byte[] Bits = Array.Empty<byte>(); }

    /// <summary>
    /// GMSK demodulator for D-STAR (4800 baud, deviation +/-1.2 kHz): FM discriminator, low-pass filter, slow removal of the carrier offset, automatic amplitude and Gardner timing
    /// recovery. Output: one level per symbol, nominally -1 and +1.
    /// </summary>
    public sealed class GmskDemodulator
    {
        public const double SymbolRate = 4800.0;
        private readonly double _fs, _sps, _rate; private readonly float[] _taps;
        private float _pi, _pq; private bool _have;
        private readonly List<float> _d = new(); private double _pos; private double _dc, _amp = 0.3;
        private float _prevSym, _prevMid;
        public GmskDemodulator(double sampleRateHz, double symbolRate = SymbolRate)
        {
            _rate = symbolRate; _fs = sampleRateHz; _sps = sampleRateHz / symbolRate;
            var n = (int)Math.Round(_sps * 3) | 1; _taps = new float[n]; var fc = 0.75 * _rate / sampleRateHz; double sum = 0;
            for (var k = 0; k < n; k++) { var t = k - n / 2; var h = t == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * t) / (Math.PI * t); h *= 0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (n - 1)); _taps[k] = (float)h; sum += h; }
            for (var k = 0; k < n; k++) _taps[k] /= (float)sum;
            _pos = n;
        }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q, List<float> symbols)
        {
            var raw = new float[i.Length];
            for (var k = 0; k < i.Length; k++)
            {
                if (_have) { var re = i[k] * _pi + q[k] * _pq; var im = q[k] * _pi - i[k] * _pq; raw[k] = (float)(Math.Atan2(im, re) * _fs / (2 * Math.PI) / 1200.0); }
                _pi = i[k]; _pq = q[k]; _have = true;
            }
            var half = _taps.Length / 2; var baseCount = _d.Count;
            // low-pass filter, appended as filtered samples (delay-compensated by half the filter)
            var tail = _lpTail; var all = new float[tail.Length + raw.Length]; Array.Copy(tail, all, tail.Length); Array.Copy(raw, 0, all, tail.Length, raw.Length);
            for (var k = 0; k + _taps.Length <= all.Length; k++) { float a = 0; for (var j = 0; j < _taps.Length; j++) a += _taps[j] * all[k + j]; _d.Add(a); }
            _lpTail = new float[Math.Min(all.Length, _taps.Length - 1)]; Array.Copy(all, all.Length - _lpTail.Length, _lpTail, 0, _lpTail.Length);
            _ = half; _ = baseCount;

            // timing recovery on the filtered discriminator output
            while (_pos + 1 < _d.Count)
            {
                var cur = At(_pos); var mid = At(_pos - _sps / 2);
                _dc += 0.002 * (cur - _dc); _amp += 0.002 * (Math.Abs(cur - _dc) - _amp); if (_amp < 1e-3) _amp = 1e-3;
                var x = (float)((cur - _dc) / _amp / 1.0); var m = (float)((mid - _dc) / _amp);
                symbols.Add(x);
                var e = m * (x - _prevSym);                                   // Gardner error: the middle sample should be zero when a transition is centred
                _prevSym = x; _prevMid = m; _pos += _sps - 0.15 * Math.Clamp(e, -2, 2);
            }
            var drop = (int)Math.Max(0, Math.Floor(_pos - _sps * 2)); if (drop > 0) { _d.RemoveRange(0, drop); _pos -= drop; }
        }
        private float[] _lpTail = Array.Empty<float>();
        private float At(double p) { var k = (int)Math.Floor(p); var f = (float)(p - k); if (k < 0) return _d[0]; return _d[k] * (1 - f) + _d[Math.Min(k + 1, _d.Count - 1)] * f; }
    }

    /// <summary>
    /// D-STAR DV receiver, C# port of DSD-neo (src/protocol/dstar, GPL-3.0-or-later / ISC). It hunts for a header or for the resynchronisation word (late entry), reads the
    /// transmission one superframe of 21 voice frames at a time and then goes back to hunting, so a new header is never swallowed by the transmission before it. A call is only
    /// played once it is confirmed: a header or a slow data record whose CRC passes, or two superframes in a row behind the resynchronisation word.
    /// Reception is DSD-neo's too: <see cref="DsdNeoSymbolSampler"/> and the exact 24 symbol match of its hunt.
    /// </summary>
    public sealed class DStarReceiver
    {
        public event Action<DStarHeader>? HeaderReceived;
        public event Action<DStarVoice>? VoiceReceived;
        public event Action<string>? TextReceived;
        /// <summary>A D-PRS position report: callsign of the sender, latitude and longitude in degrees.</summary>
        public event Action<string, double, double>? PositionReceived;
        public event Action? TransmissionEnded;
        public long Frames { get; private set; }
        public bool InCall { get; private set; }
        public DStarHeader? Header { get; private set; }
        public string Text { get; private set; } = "";
        public bool DecodeVoice { get; set; } = true;

        private const uint HeaderWord = 0x557650, SyncWord = DStarFec.DataSync;          // DSTAR_HD and DSTAR_SYNC, 24 symbols each
        private const ulong EndMask = 0xFFFFFFFFFFFFUL;
        private const int VoiceSymbols = 72, DataSymbols = 24, FrameSymbols = 96, SuperframeSymbols = 21 * FrameSymbols, LostAfter = 2 * SuperframeSymbols;
        private enum State { Hunt, Header, FrameZero, Voice, Data, Resync }

        private readonly List<float> _lv = new(); private readonly AmbePlus2Decoder _ambe = new();
        private State _state = State.Hunt; private int _pos, _pol, _frame, _quiet, _weakStreak; private bool _confirmed, _strong, _weak, _behindResync, _frameZeroPlayed;
        private ulong _end; private int _endCount;
        private readonly byte[] _sd = new byte[480]; private static readonly byte[] Pn24 = DStarFec.Pn(24);
        private readonly char[] _text = new char[20]; private int _places;
        private readonly List<byte> _dprs = new(); private bool _collecting;

        private byte Bit(int at) => (byte)((_pol == 1 ? -_lv[at] : _lv[at]) > 0 ? 1 : 0);
        private uint Word(int at) { uint w = 0; for (var j = 0; j < 24; j++) w = (w << 1) | (uint)(_lv[at + j] > 0 ? 1 : 0); return w; }

        private readonly DsdNeoSymbolSampler _sampler = new(); private readonly DsdNeoFrontEnd _front;

        public DStarReceiver(double sampleRateHz = 48000) { _front = new DsdNeoFrontEnd(sampleRateHz, DsdNeoFrontEnd.Cutoff6k25, Feed); }

        /// <summary>Feeds baseband I/Q of the channel.</summary>
        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q) => _front.Process(i, q);

        private void Feed(float disc)
        {
            _sampler.Push(disc);
            while (_sampler.Ready)
            {
                var symbol = _sampler.Next(_state != State.Hunt);
                _lv.Add(_sampler.Normalised(symbol));
                while (Step()) { }
                if (_pos > 4096) { _lv.RemoveRange(0, _pos); _pos = 0; }
            }
        }

        /// <summary>The 24 symbols at the hunt position as a sync or header word, either polarity: 0 = none.</summary>
        private uint Hunted(out bool inverted, out float split)
        {
            // as DSD-neo: about the slicing centre; our addition: about the middle of the window too, for a signal off frequency
            float lo = float.MaxValue, hi = float.MinValue;
            for (var j = 0; j < 24; j++) { var v = _lv[_pos + j]; lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
            foreach (var middle in stackalloc[] { 0f, (lo + hi) / 2 })
            {
                uint w = 0; for (var j = 0; j < 24; j++) w = (w << 1) | (uint)(_lv[_pos + j] > middle ? 1 : 0);
                split = middle;
                if (w == HeaderWord || w == SyncWord) { inverted = false; return w; }
                var inv = w ^ 0xFFFFFF;
                if (inv == HeaderWord || inv == SyncWord) { inverted = true; return inv; }
            }
            inverted = false; split = 0; return 0;
        }

        /// <summary>A sync word ends here: the slicing levels come from it, and the symbols behind it are read on them.</summary>
        private void Lock(float split)
        {
            if (_pos + 24 != _lv.Count) return;                 // a word found again among symbols handed back: the levels are already set
            var last = _sampler.Back(0); var before = _sampler.Normalised(last);
            if (split != 0)
            {
                // the split is in normalised units: back to the discriminator scale
                var one = _sampler.Normalised(last + 1000) - before; split = (split - before) / one * 1000 + last;
            }
            _sampler.WarmStart(24, split);
        }

        /// <summary>Reads the next unit of the current state; false when more symbols are needed.</summary>
        private bool Step()
        {
            var left = _lv.Count - _pos;
            switch (_state)
            {
                case State.Hunt:
                {
                    if (left < 24) return false;
                    var word = Hunted(out var inverted, out var split);
                    if (word != 0)
                    {
                        _pol = inverted ? 1 : 0; Lock(split); _pos += 24;
                        if (word == HeaderWord) { _state = State.Header; _quiet = 0; }
                        else { _behindResync = true; BeginSuperframe(); }
                    }
                    else { _pos++; if (++_quiet == LostAfter) { if (InCall) EndTransmission(); else Forget(); _sampler.ResetLevels(); } }
                    return true;
                }
                case State.Header:
                {
                    if (left < DStarFec.HeaderBits) return false;
                    var one = new float[DStarFec.HeaderBits]; for (var k = 0; k < one.Length; k++) one[k] = (float)(1 / (1 + Math.Exp(-4.0 * (_pol == 1 ? -_lv[_pos + k] : _lv[_pos + k]))));
                    var h = DStarFec.DecodeHeaderSoft(one); _pos += DStarFec.HeaderBits; _state = State.FrameZero; ClearSlowData();
                    if (DStarFec.HeaderCrcOk(h)) { Header = DStarHeader.Parse(h); Confirm(); _strong = false; HeaderReceived?.Invoke(Header); }
                    else Header = null;
                    _frameZeroPlayed = false; _endCount = 0; _end = 0;
                    return true;
                }
                case State.FrameZero:
                {
                    if (!_frameZeroPlayed)
                    {
                        if (left < VoiceSymbols) return false;
                        if (ReadVoice(out var v) != 0) { _pos += VoiceSymbols; EndTransmission(); return true; }
                        _pos += VoiceSymbols; _frameZeroPlayed = true; if (_confirmed) Play(v, 0);
                        return true;
                    }
                    if (left < DataSymbols) return false;
                    var word = Word(_pos); if (_pol == 1) word ^= 0xFFFFFF;
                    var ended = ReadData(null, 0); _pos += DataSymbols;
                    if (ended) { EndTransmission(); return true; }
                    _behindResync = word == SyncWord; BeginSuperframe();
                    return true;
                }
                case State.Voice:
                {
                    if (left < VoiceSymbols) return false;
                    var endStep = ReadVoice(out var bits); _pos += VoiceSymbols;
                    if (endStep != 0)
                    {
                        if (_frame == 20 && endStep >= 2) SlowData();                              // the end began in voice frame 0 of the next superframe: the slow data is whole
                        EndSuperframe(); EndTransmission(); return true;
                    }
                    if (_playing) Play(bits, (_frame + 1) % 21);
                    if (_frame == 20) { SlowData(); _state = State.Resync; } else _state = State.Data;
                    return true;
                }
                case State.Data:
                {
                    if (left < DataSymbols) return false;
                    var ended = ReadData(_sd, _frame * DataSymbols); _pos += DataSymbols;
                    if (ended) { EndSuperframe(); EndTransmission(); return true; }
                    _frame++; _state = State.Voice;
                    return true;
                }
                default:                                                                            // the frame after the last voice frame: the next resynchronisation word, or the end pattern
                {
                    var w = _end; var count = _endCount;
                    for (var n = 1; n <= 48; n++)
                    {
                        if (_pos + n > _lv.Count) return false;
                        w = ((w << 1) | Bit(_pos + n - 1)) & EndMask; count = Math.Min(48, count + 1);
                        var onSlot = n <= DataSymbols && EndStarts(w, count, DataSymbols + n); var after = EndStarts(w, count, n);
                        if ((n == DataSymbols && onSlot) || (n == 48 && after)) { _pos += n; EndSuperframe(); EndTransmission(); return true; }
                        if (!onSlot && !after) break;
                    }
                    EndSuperframe(); _state = State.Hunt;                                            // the hunt reads these symbols again and matches the word where it ends
                    return true;
                }
            }
        }

        private bool _playing;

        private void BeginSuperframe()
        {
            _strong = false; _weak = false; _quiet = 0;
            if (_behindResync) { _weak = true; if (++_weakStreak >= 2) Confirm(); }
            _playing = _confirmed; _frame = 0; Array.Clear(_sd); _state = State.Voice; _end = 0; _endCount = 0;
        }

        private void EndSuperframe() { if (!_weak && !_strong) _weakStreak = 0; }
        private void Confirm() { _confirmed = true; InCall = true; _strong = true; }
        private void Forget() { _confirmed = false; _weakStreak = 0; ClearSlowData(); Header = null; }
        private void EndTransmission()
        {
            var was = InCall; InCall = false; Forget(); _state = State.Hunt; _quiet = 0; _end = 0; _endCount = 0;
            if (was) TransmissionEnded?.Invoke();
        }
        private void ClearSlowData() { Text = ""; _places = 0; _dprs.Clear(); _collecting = false; }

        private static bool EndStarts(ulong window, int count, int len) => len > 0 && len <= 48 && count >= len && (window & ((1UL << len) - 1)) == (DStarFec.EndSync >> (48 - len));

        /// <summary>One voice frame; returns the step (1-3, 24 symbols each) at whose end the last 48 bits are the end pattern, or 0.</summary>
        private int ReadVoice(out byte[] v)
        {
            v = new byte[VoiceSymbols];
            for (var i = 0; i < VoiceSymbols; i++)
            {
                v[i] = Bit(_pos + i); PushEnd(v[i]);
                if (i % DataSymbols == DataSymbols - 1 && EndStarts(_end, _endCount, 48)) return i / DataSymbols + 1;
            }
            return 0;
        }

        private bool ReadData(byte[]? into, int at)
        {
            for (var i = 0; i < DataSymbols; i++) { var b = Bit(_pos + i); if (into != null) into[at + i] = b; PushEnd(b); }
            return EndStarts(_end, _endCount, 48);
        }
        private void PushEnd(byte b) { _end = ((_end << 1) | b) & EndMask; if (_endCount < 48) _endCount++; }

        private void Play(byte[] bits, int index)
        {
            Frames++;
            if (!DecodeVoice) return;
            var pcm = _ambe.DecodeDStar(bits);
            VoiceReceived?.Invoke(new DStarVoice { Pcm = pcm, Index = index, Errors = _ambe.LastErrors, Bits = bits });
        }

        // ---- slow data: 60 bytes a superframe, ten blocks of a type byte and five data bytes (header copy, 20 character message, D-PRS position)
        private void SlowData()
        {
            var p = new byte[60]; for (var n = 0; n < 480; n++) p[n / 8] |= (byte)((_sd[n] ^ Pn24[n % 24]) << (n % 8));

            var headerBlock = p[0] == 0x55 ? 0 : (p[0] & 0xF0) == 0xC0 && p[6] == 0x55 ? 1 : -1;
            if (headerBlock >= 0)
            {
                var h = new byte[60]; for (var b = headerBlock; b < 10; b++) Array.Copy(p, b * 6 + 1, h, (b - headerBlock) * 5, 5);
                if (DStarFec.HeaderCrcOk(h))
                {
                    _weakStreak = 0; Confirm();
                    var got = DStarHeader.Parse(h);
                    if ((h[0] & 0x80) == 0 && (Header == null || Header.ToString() != got.ToString())) { Header = got; HeaderReceived?.Invoke(got); }
                }
            }
            var first = headerBlock >= 0 ? headerBlock + 9 : 0; var any = false;
            for (var b = first; b < 10; b++)
            {
                var type = p[b * 6] & 0xF0; var low = p[b * 6] & 0x0F;
                if (type == 0x40 && low <= 3)
                {
                    if (_places != 0 && low != 0 && (_places >> low) != 0) _places = 0;
                    if (low == 0) _places = 0;
                    if (_places == 0) Array.Fill(_text, ' ');
                    for (var i = 0; i < 5; i++) { var c = p[b * 6 + 1 + i]; _text[low * 5 + i] = c >= 0x20 && c < 0x7F ? (char)c : ' '; }
                    _places |= 1 << low; any = true;
                }
                else if (type == 0x30)
                {
                    if (low > 5) { _dprs.Clear(); _collecting = false; continue; }
                    for (var i = 1; i <= low; i++) Dprs(p[b * 6 + i]);
                }
            }
            if (any && _places == 0xF) { var t = new string(_text).TrimEnd(); if (t.Length > 0 && t != Text) { Text = t; if (_confirmed) TextReceived?.Invoke(t); } }
        }

        // D-PRS record: "$$CRCxxxx,CALL>...:!ddmm.hhN/dddmm.hhE..." closed by a carriage return, CRC-16 over what follows the comma
        private void Dprs(byte b)
        {
            if (!_collecting)
            {
                _dprs.Add(b); if (_dprs.Count > 5) _dprs.RemoveAt(0);
                if (_dprs.Count == 5 && IsTag(0)) _collecting = true;
                return;
            }
            _dprs.Add(b);
            if (b == 0x0D) { DprsDone(); _dprs.Clear(); _collecting = false; }
            else if (_dprs.Count >= 10 && IsTag(_dprs.Count - 5)) _dprs.RemoveRange(0, _dprs.Count - 5);
            else if (_dprs.Count > 250) { _dprs.Clear(); _collecting = false; }
        }
        private bool IsTag(int at) => _dprs[at] == '$' && _dprs[at + 1] == '$' && _dprs[at + 2] == 'C' && _dprs[at + 3] == 'R' && _dprs[at + 4] == 'C';

        private void DprsDone()
        {
            if (_dprs.Count <= 10 || _dprs[9] != ',') return;
            var a = _dprs.ToArray(); var body = a.AsSpan(10).ToArray();
            if (!DStarFec.Crc16(body, body.Length).ToString("X4").Equals(Encoding.ASCII.GetString(a, 5, 4), StringComparison.Ordinal)) return;
            _weakStreak = 0; Confirm();
            var text = Encoding.ASCII.GetString(body, 0, body.Length - 1);
            var at = text.IndexOf(':') + 1; if (at <= 0 || at >= text.Length) return;
            if (text[at] == '/') at += 8; else if (text[at] == '!') at += 1; else return;
            if (text.Length - at < 19) return;
            if (!Coordinate(text.Substring(at, 8), 2, 90, "NS", out var lat) || !Coordinate(text.Substring(at + 9, 9), 3, 180, "EW", out var lon)) return;
            var gt = text.IndexOf('>'); if (gt <= 0) return;
            PositionReceived?.Invoke(text[..gt], lat, lon);
        }

        private static bool Coordinate(string s, int degreeDigits, int max, string hemispheres, out double value)
        {
            value = 0;
            if (s[degreeDigits + 2] != '.' || !int.TryParse(s.AsSpan(0, degreeDigits), System.Globalization.NumberStyles.None, null, out var d)
                || !int.TryParse(s.AsSpan(degreeDigits, 2), System.Globalization.NumberStyles.None, null, out var m)
                || !int.TryParse(s.AsSpan(degreeDigits + 3, 2), System.Globalization.NumberStyles.None, null, out var h)) return false;
            var side = hemispheres.IndexOf(s[degreeDigits + 5]);
            if (side < 0 || m > 59 || d > max || (d == max && (m != 0 || h != 0))) return false;
            value = (d + (m + h / 100.0) / 60.0) * (side == 1 ? -1 : 1);
            return true;
        }
    }

    public sealed partial class AmbePlus2Decoder
    {
        /// <summary>One D-STAR voice frame: the 72 voice bits in time order in, 160 samples of 8 kHz audio out (AMBE 3600x2400).</summary>
        public short[] DecodeDStar(ReadOnlySpan<byte> bits72)
        {
            var d = RemoveFec(DStarFec.Deinterleave(bits72), out var errs); LastErrors = errs;
            return Process(d, errs, true);
        }
    }
}
