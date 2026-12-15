using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// SCAMP (Slow-speed Coded Amateur Modulation Protocol?) bit and frame layer, a port of Daniel Marks' scamp_protocol.cxx (KW4TI, zlib-style licence, shipped inside fldigi 4.2.x, GPL-3
    /// compatible): 12-bit code words (two 6-bit characters, or one raw byte) protected by an extended Golay code, 24 bits plus six complement bits make a 30-bit frame; a receive
    /// state machine finds the bit edges in a demodulated signal, resynchronises on a sync word and returns the characters. The integer widths of the C code are kept on purpose: the
    /// thresholds and the bit-slip logic were tuned with them.
    /// </summary>
    internal sealed class ScampProtocol
    {
        public const int ProtocolFsk = 6, ProtocolOok = 7, ProtocolFskFast = 8, ProtocolFskSlow = 9, ProtocolOokSlow = 10, ProtocolFskVslw = 11;
        private const uint EndTransmissionFrame = 0x1B75426C, SolidCodeword = 0x3FFFFFFF, DottedCodeword = 0x2AAAAAAA, InitCodeword = 0x3FFFFFD5, SyncCodeword = 0x3ED19D1E;   // 24 ones then 010101; the sync word 111110110100011001110100011110
        private const int ResCodeEndTransmission = 0b000000111100;
        private const uint BlankCodeword = 0xAAAAAAAA;
        // fldigi averages OOK over 4096 readings (8 s) before its thresholds are right, so a transmission whose sync arrives sooner cannot be read: 1024 readings here
        private const int ThresholdCounterMax = 2000, AvgCtPwr2Fsk = 9, AvgCtPwr2Ook = 10, PwrThrDefFsk = 0, PwrThrDefOok = 3, MaxDemodBuffer = 36;

        private static readonly ushort[] GolayMatrix =
        {
            0b110111000101, 0b101110001011, 0b011100010111, 0b111000101101, 0b110001011011, 0b100010110111,
            0b000101101111, 0b001011011101, 0b010110111001, 0b101101110001, 0b011011100011, 0b111111111110,
        };

        /// <summary>The 6-bit character table; the last four are diacritical marks.</summary>
        private static readonly byte[] SixBit =
        {
            0, (byte)'\b', (byte)'\r', (byte)' ', (byte)'!', 0x22, 0x27, (byte)'(',
            (byte)')', (byte)'*', (byte)'+', (byte)',', (byte)'-', (byte)'.', (byte)'/', (byte)'0',
            (byte)'1', (byte)'2', (byte)'3', (byte)'4', (byte)'5', (byte)'6', (byte)'7', (byte)'8',
            (byte)'9', (byte)':', (byte)';', (byte)'=', (byte)'?', (byte)'@', (byte)'A', (byte)'B',
            (byte)'C', (byte)'D', (byte)'E', (byte)'F', (byte)'G', (byte)'H', (byte)'I', (byte)'J',
            (byte)'K', (byte)'L', (byte)'M', (byte)'N', (byte)'O', (byte)'P', (byte)'Q', (byte)'R',
            (byte)'S', (byte)'T', (byte)'U', (byte)'V', (byte)'W', (byte)'X', (byte)'Y', (byte)'Z',
            0x5C, (byte)'^', (byte)'`', (byte)'~',
        };

        // ------------------------------------------------------------------ codes

        private static int Weight16(int n) { n &= 0xFFFF; var s = 0; while (n != 0) { n &= n - 1; s++; } return s; }
        private static int Weight30(uint n) { n &= 0x3FFFFFFF; var s = 0; while (n != 0) { n &= n - 1; s++; } return s; }

        private static ushort GolayMult(int wd)
        {
            var enc = 0;
            for (var i = 12; i > 0;) { i--; if ((wd & 1) != 0) enc ^= GolayMatrix[i]; wd >>= 1; }
            return (ushort)enc;
        }

        internal static uint GolayEncode(int wd) => ((uint)GolayMult(wd) << 12) | (uint)(wd & 0xFFF);

        /// <summary>Returns the 12-bit word, or 0xFFFF when the errors cannot be corrected.</summary>
        internal static int GolayDecode(uint codeword, out int biterrs)
        {
            var enc = (int)(codeword & 0xFFF); var parity = (int)((codeword >> 12) & 0xFFF);
            var syndrome = GolayMult(enc) ^ parity;
            var biterr = Weight16(syndrome);
            if (biterr <= 3) { biterrs = biterr; return enc; }
            var paritySyndrome = GolayMult(parity) ^ enc;
            biterr = Weight16(paritySyndrome);
            if (biterr <= 3) { biterrs = biterr; return enc ^ paritySyndrome; }
            for (var i = 12; i > 0;)
            {
                i--;
                biterr = Weight16(syndrome ^ GolayMatrix[i]);
                if (biterr <= 2) { biterrs = biterr + 1; return enc ^ (0x800 >> i); }
            }
            for (var i = 12; i > 0;)
            {
                i--;
                var par = paritySyndrome ^ GolayMatrix[i];
                biterr = Weight16(par);
                if (biterr <= 2) { biterrs = biterr + 1; return enc ^ par; }
            }
            biterrs = 0; return 0xFFFF;
        }

        /// <summary>24 bits to 30: before each of the six nibbles goes a bit that is the complement of the nibble's first bit, so there is always an edge to find.</summary>
        internal static uint AddReversalBits(uint codeword)
        {
            uint outword = 0;
            for (var i = 0; i < 6; i++)
            {
                if (i > 0) outword <<= 5;
                codeword <<= 4;
                var temp = (codeword >> 24) & 0x0F;
                outword |= temp | (((temp & 0x08) ^ 0x08) << 1);
            }
            return outword;
        }

        private static uint RemoveReversalBits(uint outword)
        {
            uint codeword = 0;
            for (var i = 0; i < 6; i++)
            {
                if (i > 0) { outword <<= 5; codeword <<= 4; }
                codeword |= (outword >> 25) & 0x0F;
            }
            return codeword;
        }

        private static bool IsDataCode(int x) => (x & 0x0F00) == 0x0F00;
        private static bool ResCodeBitsSet(int x) => (x & 0x03C) == 0x03C;

        private static int CodeWordToBytes(int code, byte[] bytes)
        {
            if (IsDataCode(code)) { bytes[0] = (byte)(code & 0xFF); return 1; }
            var c = code & 0x3F;
            if (c == 0 || c >= SixBit.Length) return 0;
            bytes[0] = SixBit[c];
            c = (code >> 6) & 0x3F;
            if (c == 0 || c >= SixBit.Length) return 1;
            bytes[1] = SixBit[c];
            return 2;
        }

        private static int FindCodeInTable(int c)
        {
            if (c >= 'a' && c <= 'z') c -= 32;
            if (c == '\n') c = '\r';
            if (c == 127) c = '\b';
            for (var i = 1; i < SixBit.Length; i++) if (SixBit[i] == c) return i;
            return 0xFF;
        }

        // ------------------------------------------------------------------ state

        private int _protocol, _currentBitNo, _ctAverage, _demodSamplesPerBit, _demodEdgeWindow, _powerThrMin, _demodSampleNo, _edgeCtr, _nextEdgeCtr, _curDemodEdgeWindow;
        private uint _currentWord, _ctSum;
        private bool _fsk, _resetProtocol; private int _polarity, _resync;
        private int _bitflipsInPhase, _bitflipsLag, _bitflipsLead, _bitflipsCtr;
        private int _edgeThr, _powerThr, _squelchThr, _bitEdgeVal, _maxBitEdgeVal, _curBit;
        private readonly short[] _demodBuffer = new short[MaxDemodBuffer];
        private int _lastCode, _duplicateCode, _thresholdCounter;
        private int _transState, _resyncFramesCount, _codeWord;
        private int _resyncFrames, _repeatFrames = 1;
        private List<uint>? _frames;
        private readonly int[] _recv = new int[2];
        /// <summary>Set when the last frame could not be corrected (fldigi prints '#').</summary>
        public bool Uncorrectable;

        private const int StateIdle = 0, StateWaitChar = 1, StateTrans = 2;

        public void Init(int protocol)
        {
            _protocol = protocol; _currentBitNo = 0; _ctAverage = 0; _ctSum = 0; _demodSampleNo = 0; _edgeCtr = 0; _nextEdgeCtr = 0; _polarity = 0; _resync = 0;
            _bitflipsInPhase = _bitflipsLag = _bitflipsLead = _bitflipsCtr = 0; _maxBitEdgeVal = 0; _bitEdgeVal = 0; _curBit = 0; _thresholdCounter = 0; _resetProtocol = false;
            Array.Clear(_demodBuffer); _transState = StateIdle; _resyncFramesCount = 0; _codeWord = 0; _edgeThr = _powerThr = _squelchThr = 0;
            switch (protocol)
            {
                case ProtocolOok: _demodSamplesPerBit = 64 / 4; _fsk = false; _demodEdgeWindow = 4; break;
                case ProtocolFsk: _demodSamplesPerBit = 60 / 4; _fsk = true; _demodEdgeWindow = 4; break;
                case ProtocolFskFast: _demodSamplesPerBit = 24 / 4; _fsk = true; _demodEdgeWindow = 2; break;
                case ProtocolOokSlow: _demodSamplesPerBit = 144 / 4; _demodEdgeWindow = 4; _fsk = false; break;
                case ProtocolFskVslw:
                case ProtocolFskSlow: _demodSamplesPerBit = 144 / 4; _demodEdgeWindow = 4; _fsk = true; break;
            }
            _powerThrMin = (_demodSamplesPerBit * 4) * (_fsk ? PwrThrDefFsk : PwrThrDefOok);
            _edgeThr = _fsk ? _powerThr : _powerThr << 1;
            _duplicateCode = 0xFFFF;
            Retrain();
        }

        private void ResetCodeword()
        {
            _currentBitNo = 0; _currentWord = BlankCodeword;
            _bitflipsInPhase = _bitflipsLag = _bitflipsLead = _bitflipsCtr = 0;
        }

        private void Retrain() { _curDemodEdgeWindow = _demodSamplesPerBit; ResetCodeword(); _lastCode = 0; _resync = 0; }

        // ------------------------------------------------------------------ receive

        /// <summary>One demodulator reading (the two channels, scaled by 16384 and kept as 16 bit integers as the C code does). Returns up to two characters (-1 = none).</summary>
        public void DecodeProcess(double mag1, double mag2, out int c0, out int c1)
        {
            _recv[0] = _recv[1] = -1; Uncorrectable = false;
            NewSample((ushort)(int)(mag1 * 16384.0), (ushort)(int)(mag2 * 16384.0));
            c0 = _recv[0]; c1 = _recv[1];
        }

        private void DecodeFrame(uint fr)
        {
            var bytes = new byte[2];
            fr = RemoveReversalBits(fr);
            var gf = GolayDecode(fr, out _);
            if (gf == 0xFFFF) { _recv[0] = '#'; Uncorrectable = true; return; }
            if (!IsDataCode(gf))
            {
                if (ResCodeBitsSet(gf))
                {
                    if (gf == ResCodeEndTransmission) { _resetProtocol = true; _recv[0] = '\\'; _recv[1] = '\r'; }
                    return;
                }
                if (gf == _lastCode) return;
            }
            _lastCode = gf;
            var nb = CodeWordToBytes(gf, bytes);
            if (nb > 0) _recv[0] = bytes[0];
            if (nb > 1) _recv[1] = bytes[1];
        }

        private void NewSample(ushort channel1, ushort channel2)
        {
            int demodSample, maxVal;
            switch (_protocol)
            {
                case ProtocolOokSlow:
                case ProtocolOok: demodSample = (short)(channel1 - _powerThr); maxVal = channel1; break;
                default: demodSample = (short)(channel1 - channel2); maxVal = channel2 > channel1 ? channel2 : channel1; break;   // FSK modes
            }
            _ctSum += (uint)maxVal;
            // the threshold level control: the average over a power-of-two number of samples sets the on/off and the edge thresholds
            if (_fsk)
            {
                if ((++_ctAverage & 0xFFFF) >= (1 << AvgCtPwr2Fsk))
                {
                    var temp = (short)(_ctSum >> AvgCtPwr2Fsk);
                    _edgeThr = (ushort)(temp > _powerThrMin ? temp : _powerThrMin);
                    _powerThr = _edgeThr >> 1;
                    if (_protocol != ProtocolFskFast) _edgeThr = (ushort)((_edgeThr * 3) / 2);
                    _squelchThr = _powerThr; _ctAverage = 0; _ctSum = 0;
                }
            }
            else if ((++_ctAverage & 0xFFFF) >= (1 << AvgCtPwr2Ook))
            {
                var temp = (short)(_ctSum >> AvgCtPwr2Ook);
                _edgeThr = (ushort)(temp > _powerThrMin ? temp : _powerThrMin);
                _edgeThr >>= 1; _powerThr = _edgeThr; _squelchThr = _powerThr >> 1; _ctAverage = 0; _ctSum = 0;
            }

            // difference of the demodulated signal now and one bit ago: a bit edge
            int old = _demodBuffer[_demodSampleNo];
            _bitEdgeVal = (ushort)(demodSample > old ? demodSample - old : old - demodSample);
            _demodBuffer[_demodSampleNo] = (short)demodSample;
            if (++_demodSampleNo >= _demodSamplesPerBit) _demodSampleNo = 0;

            if (_edgeCtr > 0) --_edgeCtr;
            var receivedBit = false;
            if (_edgeCtr < _curDemodEdgeWindow)
            {
                if (_bitEdgeVal > _edgeThr)
                {
                    if (_bitEdgeVal > _maxBitEdgeVal) { _maxBitEdgeVal = _bitEdgeVal; _nextEdgeCtr = 1; _curBit = (short)demodSample; }
                    else _nextEdgeCtr = (_nextEdgeCtr + 1) & 0xFF;
                }
                else if (_maxBitEdgeVal != 0)
                {
                    _edgeCtr = _demodSamplesPerBit > _nextEdgeCtr ? _demodSamplesPerBit - _nextEdgeCtr : 0;
                    _maxBitEdgeVal = 0; receivedBit = true; _curDemodEdgeWindow = _demodEdgeWindow;
                }
                else if (_edgeCtr == 0)
                {
                    _curBit = (short)demodSample; _edgeCtr = _demodSamplesPerBit; receivedBit = true;
                }
            }
            if (!receivedBit) return;

            _currentWord = (_currentWord << 1) | (uint)(_polarity ^ (_curBit > 0 ? 1 : 0));
            _bitflipsCtr = (_bitflipsCtr + 1) & 0xFF;
            // done on the bit before it is needed: count the complement bits of the word (there should be six)
            if (_bitflipsCtr == 4)
            {
                var lower = (int)(_currentWord & 0xFF);
                var mask = lower & 0x0C; _bitflipsInPhase += (mask == 0x08 || mask == 0x04) ? 1 : 0;
                mask = lower & 0x18; _bitflipsLag += (mask == 0x10 || mask == 0x08) ? 1 : 0;
                mask = lower & 0x06; _bitflipsLead += (mask == 0x04 || mask == 0x02) ? 1 : 0;
            }
            else if (_bitflipsCtr >= 5) _bitflipsCtr = 0;

            var thr = maxVal >= _squelchThr;
            if (thr) _thresholdCounter = ThresholdCounterMax; else if (_thresholdCounter > 0) _thresholdCounter--;
            if (_resetProtocol) { Retrain(); _resetProtocol = false; }
            if (!_fsk || thr)
            {
                var hw = Weight30(_currentWord ^ SyncCodeword);
                if (hw < 4) { ResetCodeword(); _resync = 1; return; }     // the 30-bit sync word
                hw = Weight16((int)(_currentWord & 0xFFFF));
                if (hw < 2 && _fsk) { _polarity = _polarity == 0 ? 1 : 0; Retrain(); return; }   // nearly all zeros with FSK: reversed polarity
                if (hw >= 15) { Retrain(); return; }                      // nearly all ones: key down (OOK) or the start of FSK
            }
            _currentBitNo++;
            if (_currentBitNo >= 30 && _resync != 0)
            {
                if (_bitflipsLead > _bitflipsInPhase && _bitflipsLead >= 5)
                {
                    // one complement bit ahead: a spurious edge was taken, wait for one more bit
                    _currentBitNo--; _bitflipsInPhase = _bitflipsLead; _bitflipsLag = 0; _bitflipsLead = 0;
                }
                else
                {
                    if (_bitflipsLag > _bitflipsInPhase && _bitflipsLag >= 5)
                    {
                        if (_thresholdCounter > 0) DecodeFrame(_currentWord >> 1);   // one bit behind
                        _currentBitNo = 1; _bitflipsCtr = 1;
                    }
                    else
                    {
                        if (_bitflipsInPhase >= 4 && _thresholdCounter > 0) DecodeFrame(_currentWord);
                        _currentBitNo = 0; _bitflipsCtr = 0;
                    }
                    _bitflipsInPhase = 0; _bitflipsLag = 0; _bitflipsLead = 0;
                }
            }
        }

        // ------------------------------------------------------------------ transmit (for the tests)

        public void SetResyncRepeatFrames(int resync, int repeat)
        {
            if (resync < 0 || resync > 9) resync = 0;
            if (repeat < 1 || repeat > 9) repeat = 1;
            _resyncFrames = resync; _repeatFrames = repeat;
        }

        private void AddFrameRep(uint frame, int rep) { while (rep-- > 0) _frames!.Add(frame); }
        private void AddCodeRep(int code, int rep) => AddFrameRep(AddReversalBits(GolayEncode(code)), rep);

        private void SendStart()
        {
            if (_fsk) AddFrameRep(SolidCodeword, 1); else for (var i = 0; i < 4; i++) AddFrameRep(DottedCodeword, 1);
            AddFrameRep(InitCodeword, _repeatFrames);
            AddFrameRep(SyncCodeword, _repeatFrames);
            _transState = StateTrans;
        }

        private void SendCode(int code, bool rep)
        {
            if (!IsDataCode(code) && !ResCodeBitsSet(code) && code != 0 && code == _duplicateCode) AddCodeRep(0, rep ? _repeatFrames : 1);
            AddCodeRep(code, rep && !IsDataCode(code) ? _repeatFrames : 1);
            _duplicateCode = code;
            if (_resyncFrames > 0 && ++_resyncFramesCount >= _resyncFrames)
            {
                _resyncFramesCount = 0; AddFrameRep(InitCodeword, 1); AddFrameRep(SyncCodeword, 1); _transState = StateTrans; _duplicateCode = 0xFFFF;
            }
        }

        /// <summary>fldigi's scamp_txmit: the frames to send for one character (-1 = end of transmission, -2 = idle).</summary>
        public List<uint> Send(int c)
        {
            _frames = new List<uint>();
            if (c == -1)
            {
                if (_transState == StateWaitChar) SendCode(_codeWord, true);
                if (_transState != StateIdle) AddFrameRep(EndTransmissionFrame, _repeatFrames);
                _transState = StateIdle; _resyncFramesCount = 0; _duplicateCode = 0xFFFF; _resetProtocol = true;
                return _frames;
            }
            if (c == -2)
            {
                if (_transState == StateWaitChar) { SendCode(_codeWord, true); _transState = StateTrans; }
                if (_transState != StateIdle) SendCode(0, false);
                return _frames;
            }
            if (c >= 'a' && c <= 'z') c -= 32;
            if (_transState == StateWaitChar)
            {
                if (c > 0 && c <= 0xFF)
                {
                    var code = FindCodeInTable(c);
                    if (code == 0xFF) { SendCode(_codeWord, true); _codeWord = 0xF00 | c; SendCode(_codeWord, true); }
                    else { _codeWord |= code << 6; SendCode(_codeWord, true); }
                }
                _transState = StateTrans;
                return _frames;
            }
            if (_transState == StateIdle || _transState == StateTrans)
            {
                if (_transState == StateIdle) SendStart();
                if (c > 0 && c <= 0xFF)
                {
                    var code = FindCodeInTable(c);
                    if (code == 0xFF) { _codeWord = 0xF00 | c; SendCode(_codeWord, true); }
                    else { _codeWord = code; _transState = StateWaitChar; }
                }
            }
            return _frames;
        }
    }
}
