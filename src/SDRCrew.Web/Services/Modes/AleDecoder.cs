using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// 2G ALE (Automatic Link Establishment, MIL-STD-188-141A/B, the HF radios' call/handshake protocol): 8-FSK, tones 750-2500 Hz, 125 baud,
    /// 24-bit words (3-bit preamble + three 7-bit characters) protected by two extended Golay (24,12) codes and sent three times.
    /// A C# port of the demodulator of LinuxALE (Charles Brain, Ilkka Toivanen, Glenn Valenta; GNU GPL v2 or later,
    /// https://github.com/DigitalHERMES/LinuxALE): sliding 64-point DFT at 8 kHz (125 Hz bins), bit sync from the average tone level over one
    /// word, majority vote over the three copies, Golay decoding. Tune the channel's dial frequency in USB.
    /// </summary>
    public sealed class AleDecoder : IStreamDecoder
    {
        private const int Fft = 64;
        private const int SymbolsPerWord = 49;
        private const int VoteBufferLength = 48;
        private const int VoteArrayLength = SymbolsPerWord * 3;
        private const int BadVoteThreshold = 25;
        private const int SyncErrorThreshold = 1;
        private const int Bins = 23;

        private static readonly string[] Preambles = { "DATA", "THRU", "TO", "TWS", "FROM", "TIS", "CMD", "REP" };
        // tone bin (125 Hz steps: 6 = 750 Hz ... 20 = 2500 Hz) -> 3-bit symbol; 8 = not a tone
        private static readonly int[] SymbolLookup = { 8, 8, 8, 8, 8, 8, 0, 8, 1, 8, 3, 8, 2, 8, 6, 8, 7, 8, 5, 8, 4, 8, 8 };
        private static readonly int[] VoteLookup = { 0, 0, 1, 1 };

        private readonly double[] _cos = new double[Fft], _sin = new double[Fft];
        private readonly double[] _history = new double[Fft];
        private readonly double[] _re = new double[Fft / 2], _im = new double[Fft / 2];
        private int _historyOffset;
        private readonly double[] _magSum = new double[Fft];
        private readonly double[,] _magHistory = new double[Fft, SymbolsPerWord];
        private int _magHistoryOffset;
        private int _sampleCount;
        private int _lastSymbol, _lastSyncPosition;

        private readonly int[] _bits = new int[VoteArrayLength];
        private int _inputBufferPos;
        private bool _wordSync;
        private int _wordSyncPosition;

        private readonly List<string> _message = new();
        private DateTime _lastWordAt;
        private int _samplesSinceWord;
        private string _lastInfo = "";
        private string _lastLine = "";
        private DateTime _lastLineAt;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public AleDecoder()
        {
            for (var i = 0; i < Fft; i++) { _cos[i] = Math.Cos(-2.0 * Math.PI * i / Fft); _sin[i] = Math.Sin(-2.0 * Math.PI * i / Fft); }
            Info?.Invoke(Loc.T("In ascolto dell'ALE (USB sulla frequenza del canale)…", "Listening for ALE (USB on the channel's dial frequency)…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm) Sample(s / 32768.0);
        }

        private void Sample(double x)
        {
            // sliding DFT over the last 64 samples
            var old = _history[_historyOffset];
            _history[_historyOffset] = x;
            for (var n = 0; n < Fft / 2; n++)
            {
                var tr = _re[n] - old + x;
                var ti = _im[n];
                _re[n] = tr * _cos[n] - ti * _sin[n];
                _im[n] = tr * _sin[n] + ti * _cos[n];
            }
            double max = 0; var maxBin = 0;
            for (var n = 6; n <= 22; n++)
            {
                var mag = Math.Sqrt(_re[n] * _re[n] + _im[n] * _im[n]);
                if (mag > max) { max = mag; maxBin = n; }
            }
            // average of the strongest tone over one word, per sample phase: this is the symbol timing
            _magSum[_sampleCount] += max - _magHistory[_sampleCount, _magHistoryOffset];
            _magHistory[_sampleCount, _magHistoryOffset] = max;

            if (!_wordSync)
            {
                double best = 0;
                for (var n = 0; n < Fft; n++) if (_magSum[n] > best) { best = _magSum[n]; _lastSyncPosition = n; }
                _lastSymbol = SymbolLookup[maxBin];
            }
            if (_sampleCount == _lastSyncPosition) _lastSymbol = SymbolLookup[maxBin];
            if (_sampleCount == 0) NewSymbol(_lastSymbol);

            _historyOffset = (_historyOffset + 1) % Fft;
            _sampleCount = (_sampleCount + 1) % Fft;
            if (_sampleCount == 0) _magHistoryOffset = (_magHistoryOffset + 1) % SymbolsPerWord;

            // a gap of more than ~1.5 s ends a message
            if (++_samplesSinceWord > 12000 && _message.Count > 0) FlushMessage();
        }

        private void NewSymbol(int sym)
        {
            _bits[_inputBufferPos] = (sym & 4) != 0 ? 1 : 0; _inputBufferPos = (_inputBufferPos + 1) % VoteArrayLength;
            _bits[_inputBufferPos] = (sym & 2) != 0 ? 1 : 0; _inputBufferPos = (_inputBufferPos + 1) % VoteArrayLength;
            _bits[_inputBufferPos] = (sym & 1) != 0 ? 1 : 0; _inputBufferPos = (_inputBufferPos + 1) % VoteArrayLength;

            // majority vote over the three copies of the word (spaced one word apart), ignoring the stuff bits
            var vote = new int[VoteBufferLength];
            var bad = 0;
            for (var i = 0; i < VoteBufferLength; i++)
            {
                var sum = _bits[(i + _inputBufferPos) % VoteArrayLength];
                sum += _bits[(i + _inputBufferPos + SymbolsPerWord) % VoteArrayLength];
                sum += _bits[(i + _inputBufferPos + 2 * SymbolsPerWord) % VoteArrayLength];
                if (sum == 1 || sum == 2) bad++;
                vote[i] = VoteLookup[sum];
            }
            if (!_wordSync)
            {
                if (bad <= BadVoteThreshold)
                {
                    var word = DeinterleaveAndFec(vote, out var errors);
                    if (errors <= SyncErrorThreshold)
                    {
                        DecodeWord(word);
                        _wordSync = true;
                        _wordSyncPosition = _inputBufferPos;
                    }
                }
            }
            else if (_inputBufferPos == _wordSyncPosition)
            {
                DecodeWord(DeinterleaveAndFec(vote, out _));
            }
            else _wordSync = false;
        }

        private static uint DeinterleaveAndFec(int[] input, out int errors)
        {
            uint a = 0, b = 0;
            for (var i = 0; i < VoteBufferLength;)
            {
                a = input[i++] != 0 ? (a << 1) + 1 : a << 1;
                b = input[i++] != 0 ? (b << 1) + 1 : b << 1;
            }
            b ^= 0x000FFF;
            var da = GolayDecode(a, out var ea);
            var db = GolayDecode(b, out var eb);
            errors = Math.Max(ea, eb);
            return (da << 12) + db;
        }

        private static uint GolayDecode(uint code, out int errors)
        {
            var data = (code >> 12) & 0xFFF;
            var parity = code & 0xFFF;
            var syndrome = parity ^ AleGolayTables.Encode[data];
            var e = AleGolayTables.Error[syndrome];
            errors = (e & 0xF000) >> 12;
            return data ^ (uint)(e & 0x0FFF);
        }

        // character classes of MIL-STD-188-141 addresses: A-Z, 0-9 and '@' / '?'
        private static bool IsAddressChar(int c) => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or '@' or '?';

        private void DecodeWord(uint word)
        {
            int c = (int)(word & 0x7F), b = (int)((word >> 7) & 0x7F), a = (int)((word >> 14) & 0x7F), pre = (int)((word >> 21) & 7);
            string chars = new string(new[] { (char)a, (char)b, (char)c });
            if (pre == 6)
            {
                // CMD: three plain characters (the first one is the command class)
                if (!(a >= 32 && a < 127 && b >= 32 && b < 127 && c >= 32 && c < 127)) return;
            }
            else if (!(IsAddressChar(a) && IsAddressChar(b) && IsAddressChar(c))) return;

            _samplesSinceWord = 0;
            _lastWordAt = DateTime.Now;
            var item = Preambles[pre] + " " + chars;
            if (_message.Count > 0 && _message[^1] == item) return;   // the same word repeated in a row
            // a new call starts with TO/THRU/TWS/FROM after a message that already ended with TIS/TWS
            if (pre == 5 || pre == 3) { _message.Add(item); FlushMessage(); return; }
            _message.Add(item);
            SetInfo(Loc.T("Segnale ALE ricevuto", "ALE signal received"));
        }

        private void FlushMessage()
        {
            if (_message.Count == 0) return;
            var line = "ALE · " + string.Join(" · ", _message);
            _message.Clear();
            // a station sounding repeats the same call every few seconds: show it once a minute
            if (line == _lastLine && DateTime.Now - _lastLineAt < TimeSpan.FromSeconds(60)) return;
            _lastLine = line; _lastLineAt = DateTime.Now;
            Text?.Invoke(line + "\n");
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Dispose() { }
    }
}
