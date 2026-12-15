using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Dab
{
    // X-PAD (extended Programme-Associated Data) demultiplexer: DLS (Dynamic Label, the
    // scrolling "now playing" text) and MOT Slideshow (the header/body data groups that make up
    // a JPEG/PNG image) are both carried this way, interleaved inside the same small per-frame
    // PAD field attached to each DAB+ access unit. Ported from dab-cmdline's pad-handler.cpp -
    // one instance per listening session (created fresh in DabEngine.SelectListenService, same as
    // the live MSC decoder it runs alongside). Octal bitmasks in the reference (e.g. `& 037`) are
    // written here in hex (`& 0x1F`) - same value, just spelled the C# way.
    public class DabPadHandler
    {
        private const int EndMarker = 0;
        private static readonly int[] LengthTable = { 4, 6, 8, 12, 16, 24, 32, 48 };

        public Action<string>? OnDynamicLabel;
        public Action<DabMotObject>? OnSlideComplete;
        /// <summary>DL Plus (ETSI TS 102 980): title and artist marked inside the current label; both null when no item is running.</summary>
        public Action<string?, string?>? OnItem;

        private string _lastLabel = "";
        private readonly List<byte> _command = new();
        private int _commandRemain;

        private readonly StringBuilder _dynamicLabelText = new();
        private readonly List<byte> _shortPadData = new();
        private int _stillToGo;
        private int _charSet;

        // Variable-size X-PAD / MSC data-group reassembly state.
        private bool _mscGroupElement;
        private int _dataGroupLength;
        private int _xPadLength = -1;
        private readonly List<byte> _mscBuffer = new();

        // Dynamic-label multi-fragment state (function-static in the reference; instance state
        // here since one handler serves exactly one listening session at a time).
        private int _remainDataLength;
        private bool _isLastSegment;
        private bool _moreXPad;

        private DabMotObject? _currentSlide;

        // buffer: the AU's PAD bytes in NORMAL (forward) order, as extracted by
        // DabSuperframeParser. last: index of the byte immediately before L1/L0 (i.e. buffer's
        // own last data index) - kept as a separate parameter, matching the reference, because
        // the reference reads backward from `last` down to 0, a convention preserved here so the
        // index arithmetic below can be diffed 1:1 against pad-handler.cpp.
        public void ProcessPad(byte[] buffer, int last, byte l1, byte l0)
        {
            var fpadType = (l1 >> 6) & 3;
            if (fpadType != 0) return;

            var xPadInd = (l1 >> 4) & 3;
            var ciFlag = (byte)(l0 & 2);
            switch (xPadInd)
            {
                case 1: HandleShortPad(buffer, last, ciFlag); break;
                case 2: HandleVariablePad(buffer, last, ciFlag); break;
            }
        }

        private void HandleShortPad(byte[] b, int last, byte ciFlag)
        {
            if (ciFlag != 0)
            {
                var ci = b[last];
                var firstSegment = (b[last - 1] & 0x40) != 0;
                var lastSegment = (b[last - 1] & 0x20) != 0;
                var acTy = ci & 0x1F;
                switch (acTy)
                {
                    case EndMarker:
                        break;

                    case 2: // start of new fragment
                        if (firstSegment && !lastSegment)
                        {
                            if (_dynamicLabelText.Length > 0) EmitDls();
                            _dynamicLabelText.Clear();
                        }
                        _stillToGo = b[last - 1] & 0x0F;
                        _shortPadData.Clear();
                        _dynamicLabelText.Append((char)b[last - 3]);
                        break;

                    case 3: // continuation of fragment
                        for (var i = 0; i < 3 && _stillToGo > 0; i++)
                        {
                            _stillToGo--;
                            _shortPadData.Add(b[last - 1 - i]);
                        }
                        if (_stillToGo <= 0 && _shortPadData.Count > 1)
                        {
                            var data = _shortPadData.ToArray();
                            _dynamicLabelText.Append(DabCharset.ToStringUsingCharset(data, 0, data.Length, _charSet));
                            _shortPadData.Clear();
                        }
                        break;
                }
            }
            else
            {
                for (var i = 0; i < 4 && _stillToGo > 0; i++)
                {
                    _dynamicLabelText.Append((char)b[last - i]);
                    _stillToGo--;
                }
                if (_stillToGo <= 0 && _shortPadData.Count > 0)
                {
                    var data = _shortPadData.ToArray();
                    _dynamicLabelText.Append(DabCharset.ToStringUsingCharset(data, 0, data.Length, _charSet));
                    _shortPadData.Clear();
                    if (_dynamicLabelText.Length > 0) EmitDls();
                }
            }
        }

        private void HandleVariablePad(byte[] b, int last, byte ciFlag)
        {
            var baseIdx = last;
            if (ciFlag == 0)
            {
                if (_mscGroupElement && _xPadLength > 0)
                {
                    var data = new byte[_xPadLength];
                    for (var j = 0; j < _xPadLength; j++) data[j] = b[baseIdx - j];
                    AddMscElement(data);
                }
                return;
            }

            var ciTable = new byte[4];
            var ciIndex = 0;
            while ((b[baseIdx] & 0x1F) != 0 && ciIndex < 4) ciTable[ciIndex++] = b[baseIdx--];
            if (ciIndex < 4) baseIdx -= 1;

            if (_mscGroupElement)
            {
                _xPadLength = 0;
                for (var i = 0; i < ciIndex; i++) _xPadLength += LengthTable[ciTable[i] >> 5];
                _xPadLength += ciIndex == 4 ? 4 : ciIndex + 1;
            }

            for (var i = 0; i < ciIndex; i++)
            {
                var appType = ciTable[i] & 0x1F;
                var length = LengthTable[ciTable[i] >> 5];

                if (appType == 1)
                {
                    _dataGroupLength = ((b[baseIdx] & 0x3F) << 8) | b[baseIdx - 1];
                    baseIdx -= 4;
                    continue;
                }

                var data = new byte[length];
                for (var j = 0; j < length; j++) data[j] = b[baseIdx - j];

                switch (appType)
                {
                    default: return; // application type this project doesn't handle
                    case 2:
                    case 3: DynamicLabel(data, length, ciTable[i]); break;
                    case 12: NewMscElement(data); break;
                    case 13: AddMscElement(data); break;
                }

                baseIdx -= length;
                if (baseIdx < 0 && i < ciIndex - 1) return;
            }
        }

        private void DynamicLabel(byte[] data, int length, byte ci)
        {
            var appType = ci & 0x1F;
            if (appType == 2) // start of segment
            {
                var prefix = (data[0] << 8) | data[1];
                var field1 = (prefix >> 8) & 0xF;
                var cFlag = (prefix >> 12) & 1;
                var first = (prefix >> 14) & 1;
                var last = (prefix >> 13) & 1;
                var dataLength = length - 2;

                if (first != 0)
                {
                    _charSet = (prefix >> 4) & 0xF;
                    _dynamicLabelText.Clear();
                }

                if (first != 0 || cFlag != 0) _commandRemain = 0;
                if (cFlag != 0) // commands: 1 = clear the display, 2 = DL Plus
                {
                    _dynamicLabelText.Clear();
                    _moreXPad = false;
                    if (field1 == 1) { _lastLabel = ""; OnDynamicLabel?.Invoke(""); OnItem?.Invoke(null, null); }
                    else if (field1 == 2)
                    {
                        var total = (prefix & 0x0F) + 1;
                        _command.Clear();
                        for (var i = 0; i < Math.Min(total, length - 2); i++) _command.Add(data[2 + i]);
                        _commandRemain = total - _command.Count;
                        if (_commandRemain == 0) ParseDlPlus();
                    }
                }
                else
                {
                    var totalDataLength = field1 + 1;
                    if (length - 2 < totalDataLength) { dataLength = length - 2; _moreXPad = true; }
                    else { dataLength = totalDataLength; _moreXPad = false; }

                    _dynamicLabelText.Append(DabCharset.ToStringUsingCharset(data, 2, dataLength, _charSet));

                    if (last != 0)
                    {
                        if (!_moreXPad) EmitDls();
                        else _isLastSegment = true;
                    }
                    else _isLastSegment = false;

                    _remainDataLength = totalDataLength - dataLength;
                }
            }
            else if (appType == 3 && _commandRemain > 0) // continuation of a command
            {
                for (var i = 0; i < length && _commandRemain > 0; i++, _commandRemain--) _command.Add(data[i]);
                if (_commandRemain == 0) ParseDlPlus();
            }
            else if (appType == 3 && _moreXPad) // continuation of segment
            {
                int dataLength;
                if (_remainDataLength > length) { dataLength = length; _remainDataLength -= length; }
                else { dataLength = _remainDataLength; _moreXPad = false; }

                _dynamicLabelText.Append(DabCharset.ToStringUsingCharset(data, 0, dataLength, _charSet));
                if (!_moreXPad && _isLastSegment) EmitDls();
            }
        }

        // DL Plus tags command: CId(4) item toggle(1) item running(1) number of tags - 1(2), then per tag content type, start, length - 1
        private void ParseDlPlus()
        {
            if (_command.Count == 0 || _command[0] >> 4 != 0 || _lastLabel.Length == 0) return;
            var running = (_command[0] & 0x04) != 0;
            var tags = (_command[0] & 0x03) + 1;
            if (_command.Count < 1 + 3 * tags) return;
            string? title = null, artist = null;
            var item = false;
            for (var t = 0; t < tags; t++)
            {
                var type = _command[1 + 3 * t] & 0x7F;
                var start = _command[2 + 3 * t] & 0x7F;
                var count = (_command[3 + 3 * t] & 0x7F) + 1;
                if (type is not (1 or 4) || start >= _lastLabel.Length) continue; // 1 = ITEM.TITLE, 4 = ITEM.ARTIST
                var value = _lastLabel.Substring(start, Math.Min(count, _lastLabel.Length - start)).Trim();
                item = true;
                if (value.Length == 0) continue;
                if (type == 1) title = value; else artist = value;
            }
            if (!running) OnItem?.Invoke(null, null);
            else if (item) OnItem?.Invoke(title, artist);
        }

        private void EmitDls()
        {
            _lastLabel = _dynamicLabelText.ToString();
            OnDynamicLabel?.Invoke(_lastLabel);
            _dynamicLabelText.Clear();
        }

        private void NewMscElement(byte[] data)
        {
            if (data.Length >= _dataGroupLength)
            {
                BuildMscSegment(data);
                _mscGroupElement = false;
                return;
            }
            _mscGroupElement = true;
            _mscBuffer.Clear();
            _mscBuffer.AddRange(data);
        }

        private void AddMscElement(byte[] data)
        {
            if (_mscBuffer.Count == 0) return; // no "12" appType seen yet - don't collect forever
            _mscBuffer.AddRange(data);
            if (_mscBuffer.Count >= _dataGroupLength)
            {
                BuildMscSegment(_mscBuffer.ToArray());
                _mscBuffer.Clear();
                _mscGroupElement = false;
            }
        }

        private void BuildMscSegment(byte[] data)
        {
            var size = Math.Min(data.Length, _dataGroupLength);
            if (size <= 2) return;

            var groupType = data[0] & 0xF;
            var segmentNumber = -1;
            ushort transportId = 0;
            var lastFlag = false;

            if ((data[0] & 0x40) != 0) // CRC flag
            {
                if (size < 2) return;
                var ok = DabCrc16.Compute(new ReadOnlySpan<byte>(data, 0, size - 2))
                         == (ushort)((data[size - 2] << 8) | data[size - 1]);
                if (!ok) return;
            }

            if (groupType != 3 && groupType != 4) return; // only MOT header/body groups

            var extensionFlag = (data[0] & 0x80) != 0;
            var index = extensionFlag ? 4 : 2;
            var segmentFlag = (data[0] & 0x20) != 0;
            if (segmentFlag)
            {
                lastFlag = (data[index] & 0x80) != 0;
                segmentNumber = ((data[index] & 0x7F) << 8) | data[index + 1];
                index += 2;
            }

            if ((data[0] & 0x10) != 0) // user access field present
            {
                var lengthIndicator = data[index] & 0x0F;
                if ((data[index] & 0x10) != 0) // transport ID present
                {
                    transportId = (ushort)((data[index + 1] << 8) | data[index + 2]);
                    index += 3;
                }
                else return; // no transport ID - can't associate with a slide, skip
                index += lengthIndicator - 2;
            }

            if (index + 1 >= data.Length) return;
            var segmentSize = ((data[index + 0] & 0x1F) << 8) | data[index + 1];

            switch (groupType)
            {
                case 3: // MOT header
                    if (_currentSlide == null || _currentSlide.TransportId != transportId)
                    {
                        var headerBytes = new byte[Math.Min(segmentSize, data.Length - index - 2)];
                        Array.Copy(data, index + 2, headerBytes, 0, headerBytes.Length);
                        _currentSlide = new DabMotObject(transportId, headerBytes);
                    }
                    break;

                case 4: // MOT body segment
                    if (_currentSlide == null || _currentSlide.TransportId != transportId) return;
                    if (index + 2 + segmentSize > data.Length) return;
                    _currentSlide.AddBodySegment(data, index + 2, segmentNumber, segmentSize, lastFlag);
                    if (_currentSlide.IsComplete) OnSlideComplete?.Invoke(_currentSlide);
                    break;
            }
        }
    }
}
