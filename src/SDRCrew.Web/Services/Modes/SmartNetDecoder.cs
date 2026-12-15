using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Motorola Type II (SmartNet / SmartZone) control channel, 3600 bit/s two-level FSK, from the discriminator audio of an NBFM receiver.
    /// Experimental: the framing was worked out from two real recordings (no published specification): an outbound frame is 84 bits, the 8-bit
    /// sync 0xAC and 76 coded bits; the coded bits are read by rows from a 4 x 19 block written by columns and are a rate 1/2 code of a
    /// 38-bit word (pairs: the bit itself and its difference from the previous one). A frame is accepted when its 38 code relations hold
    /// (at most two violations), which random data never do. The 38 bits are 16 address bits, a group flag, 10 command bits and 11 more
    /// bits (check bits, not verified). The meaning of the commands is only partly known: below 0x2F8 the command is the voice channel number
    /// of a call to the address (the talkgroup, whose lowest 4 bits are status), the other values are shown as they are.
    /// </summary>
    public sealed class SmartNetDecoder : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        public Action<string>? Trace;
        public void Dispose() { }

        private const double Fs = ModeCatalog.InputRate, Baud = 3600;
        private const int Phases = 12;
        private const double Spb = Fs / Baud;
        private readonly List<float> _x = new(); private long _xBase;          // audio with the slow mean removed
        private double _mean; private long _n;
        private readonly double[] _next = new double[Phases];
        private sealed class Machine { public readonly List<byte> Bits = new(); }
        private readonly Machine[] _m = new Machine[Phases * 2];
        private readonly List<(string key, long at)> _recent = new();
        private string _lastLine = ""; private int _repeat; private long _lastGood; private bool _locked;
        private int _frames; private string _lastInfo = "";

        public SmartNetDecoder()
        {
            for (var i = 0; i < _m.Length; i++) _m[i] = new Machine();
            for (var p = 0; p < Phases; p++) _next[p] = p * Spb / Phases;
            Status(Loc.T("SmartNet: in ascolto…", "SmartNet: listening…"));
        }
        private void Status(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _mean += (s - _mean) / 150.0;
                _x.Add((float)(s - _mean)); _n++;
                for (var p = 0; p < Phases; p++)
                    while (_next[p] + 1 < _n)
                    {
                        var i = (long)Math.Floor(_next[p]); var f = _next[p] - i;
                        var v = _x[(int)(i - _xBase)] * (1 - f) + _x[(int)(i + 1 - _xBase)] * f;
                        Bit(p, v > 0 ? (byte)1 : (byte)0, i);
                        _next[p] += Spb;
                    }
                if (_x.Count > 20000) { _x.RemoveRange(0, 10000); _xBase += 10000; }
            }
            if (_locked && _n - _lastGood > 6 * 8000) { _locked = false; Flush(); Emit(string.Format("[{0:HH:mm:ss}] SmartNet {1}\n", DateTime.UtcNow, Loc.T("segnale perso", "signal lost"))); Status(Loc.T("SmartNet: nessun segnale", "SmartNet: no signal")); }
        }

        private void Bit(int phase, byte bit, long at)
        {
            for (var pol = 0; pol < 2; pol++)
            {
                var m = _m[phase * 2 + pol]; m.Bits.Add((byte)(bit ^ pol));
                var n = m.Bits.Count;
                if (n >= 84 && Sync(m.Bits, n - 84)) Frame(m.Bits, n - 76, at);
                if (n > 2000) m.Bits.RemoveRange(0, n - 200);
            }
        }

        private static readonly byte[] SyncBits = { 1, 0, 1, 0, 1, 1, 0, 0 };
        private static bool Sync(List<byte> b, int at) { for (var i = 0; i < 8; i++) if (b[at + i] != SyncBits[i]) return false; return true; }

        private void Frame(List<byte> b, int at, long time)
        {
            // deinterleave: the received bit k is in column c = k / 19, row r = k % 19 of the written block; they are read by rows
            var coded = new int[76];
            for (var r = 0; r < 19; r++) for (var c = 0; c < 4; c++) coded[r * 4 + c] = b[at + c * 19 + r];
            // Viterbi for the code (u, u ^ previous u), starting from 0
            const int Inf = 1000000;
            var pm = new[] { 0, Inf }; var paths = new List<byte>[] { new(), new() };
            for (var t = 0; t < 38; t++)
            {
                int x0 = coded[2 * t], x1 = coded[2 * t + 1];
                var npm = new[] { Inf, Inf }; var np = new List<byte>?[2];
                for (var s = 0; s < 2; s++)
                {
                    if (pm[s] >= Inf) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        var cost = pm[s] + (u != x0 ? 1 : 0) + ((u ^ s) != x1 ? 1 : 0);
                        if (cost < npm[u]) { npm[u] = cost; np[u] = new List<byte>(paths[s]) { (byte)u }; }
                    }
                }
                pm = npm; paths = new[] { np[0] ?? new List<byte>(), np[1] ?? new List<byte>() };
            }
            var best = pm[0] <= pm[1] ? 0 : 1;
            if (pm[best] > 2) return;
            var w = paths[best];
            var key = string.Concat(w);
            _recent.RemoveAll(r => time - r.at > 40);
            foreach (var r in _recent) if (r.key == key) return;
            _recent.Add((key, time));
            _frames++; _lastGood = _n;
            if (!_locked) { _locked = true; Emit(string.Format("\n[{0:HH:mm:ss}] SmartNet {1}\n", DateTime.UtcNow, Loc.T("agganciato", "locked"))); }
            int Field(int first, int len) { var v = 0; for (var i = 0; i < len; i++) v = (v << 1) | w[first + i]; return v; }
            var addr = Field(0, 16); var grp = Field(16, 1); var cmd = Field(17, 10); var rest = Field(27, 11);
            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture, "[{0:HH:mm:ss}] OSW  {1} {2:X4} ({2})  cmd {3:X3}", DateTime.UtcNow, grp == 1 ? Loc.T("gruppo", "group") : Loc.T("singolo", "single"), addr, cmd);
            if (cmd < 0x2F8) sb.AppendFormat(CultureInfo.InvariantCulture, "  → {0} {1}  {2} {3} (status {4:X})", Loc.T("canale voce", "voice channel"), cmd, grp == 1 ? "TG" : "ID", addr & 0xFFF0, addr & 0xF);
            sb.AppendFormat("  [{0:X3}]", rest);
            Line(sb.ToString());
            Status(string.Format(CultureInfo.InvariantCulture, "SmartNet · {0} OSW", _frames));
        }

        private void Line(string s)
        {
            var key = s.Substring(11);
            if (key == _lastLine) { _repeat++; return; }
            Flush(); _lastLine = key; Emit(s + "\n");
        }
        private void Flush() { if (_repeat > 0) { Emit(string.Format("      ↑ {0}× {1}\n", _repeat, Loc.T("ripetuto", "repeated"))); _repeat = 0; } }
        private void Emit(string s) => Text?.Invoke(s);
    }
}
