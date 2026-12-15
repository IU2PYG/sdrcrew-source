using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>
    /// DRM text message (ES 201 980 6.5): the last four bytes of every audio logical frame. A segment starts with four bytes 0xFF; it is a 16-bit header (toggle, first, last, command flag, three 4-bit fields),
    /// a body of up to 16 bytes of UTF-8 and a CRC-16, cut into pieces of four bytes (the last piece padded with zeros).
    /// </summary>
    internal sealed class DrmTextMessage
    {
        private readonly List<byte> _seg = new(); private bool _collecting; private int _expected;
        private readonly SortedDictionary<int, byte[]> _parts = new(); private int _toggle = -1; private int _lastIndex = -1;
        public string Current { get; private set; } = "";
        public event Action<string>? MessageChanged;

        /// <summary>Forgets the message and the segment being collected (another service was selected).</summary>
        public void Clear() { _seg.Clear(); _collecting = false; _expected = 0; _parts.Clear(); _toggle = -1; _lastIndex = -1; if (Current != "") { Current = ""; MessageChanged?.Invoke(""); } }

        /// <summary>Feeds the four text bytes of one logical frame.</summary>
        public void Feed(byte[] four)
        {
            if (four.Length < 4) return;
            if (four[0] == 0xFF && four[1] == 0xFF && four[2] == 0xFF && four[3] == 0xFF) { _seg.Clear(); _collecting = true; _expected = 0; return; }
            if (!_collecting) return;
            _seg.AddRange(four.Take(4));
            if (_seg.Count >= 2)
            {
                var command = (_seg[0] >> 4 & 1) == 1;
                if (command) { _collecting = false; return; }                        // commands (clear display, DL Plus): not interpreted
                _expected = 2 + (_seg[0] & 15) + 1 + 2;                          // header + (length field + 1) body bytes + CRC
            }
            if (_expected > 0 && _seg.Count >= _expected) { Complete(); _collecting = false; }
        }

        private void Complete()
        {
            var b = _seg.Take(_expected).ToArray(); var bits = new byte[8 * (_expected - 2)];
            for (var i = 0; i < bits.Length; i++) bits[i] = (byte)(b[i >> 3] >> (7 - (i & 7)) & 1);
            var crc = DrmCoding.Crc(bits, bits.Length, 16); var got = (uint)(b[_expected - 2] << 8 | b[_expected - 1]);
            if (crc != got) return;
            var toggle = b[0] >> 7 & 1; var first = (b[0] >> 6 & 1) == 1; var last = (b[0] >> 5 & 1) == 1;
            // first flag/last flag: 00 intermediate, 01 last, 10 first, 11 only segment
            var isFirst = first; var isLast = last;
            int index; if (isFirst) index = 0; else index = b[1] >> 4 & 7;                  // field 2 of a later segment: rfa + 3-bit segment number
            if (toggle != _toggle) { _parts.Clear(); _lastIndex = -1; _toggle = toggle; }
            _parts[index] = b.Skip(2).Take(_expected - 4).ToArray();
            if (isLast) _lastIndex = index;
            if (_lastIndex >= 0 && Enumerable.Range(0, _lastIndex + 1).All(_parts.ContainsKey))
            {
                var bytes = Enumerable.Range(0, _lastIndex + 1).SelectMany(i => _parts[i]).ToArray();
                var text = Encoding.UTF8.GetString(bytes).Replace("\r", "").Replace('\u001F', ' ').TrimEnd('\0');
                if (text != Current) { Current = text; MessageChanged?.Invoke(text); }
            }
        }
    }
}
