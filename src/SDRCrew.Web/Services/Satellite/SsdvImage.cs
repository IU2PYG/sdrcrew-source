using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The packets of one SSDV picture, and the JPEG they add up to. Packets can arrive in any order and some can be missing: the JPEG is
    /// rebuilt from whatever is there, with grey blocks where packets are missing.
    /// </summary>
    public sealed class SsdvImage
    {
        private readonly SortedDictionary<int, SsdvPacket> _packets = new();
        private SsdvPacket? _first;

        public string Key { get; }
        public SsdvImage(string key) { Key = key; }

        public int Width => _first?.Width ?? 0;
        public int Height => _first?.Height ?? 0;
        public int McuCount => _first?.McuCount ?? 0;
        public string Callsign => _first?.Callsign ?? "";
        public int ImageId => _first?.ImageId ?? 0;
        public int Received => _packets.Count;
        /// <summary>The last packet id seen, i.e. how far the transmission has got.</summary>
        public int HighestPacket => _packets.Count == 0 ? -1 : _packets.Keys.Max();
        public bool HasEnd => _packets.Values.Any(p => p.Eoi);
        /// <summary>Packets expected in total, known once the last packet (EOI) has been heard.</summary>
        public int ExpectedPackets => _packets.Values.FirstOrDefault(p => p.Eoi)?.PacketId + 1 ?? 0;
        public bool Complete => HasEnd && Received >= ExpectedPackets && ExpectedPackets > 0;
        public DateTime LastUtc { get; private set; }

        /// <summary>Returns true if the packet was new.</summary>
        public bool Add(SsdvPacket p)
        {
            _first ??= p;
            LastUtc = DateTime.UtcNow;
            if (_packets.ContainsKey(p.PacketId)) return false;
            _packets[p.PacketId] = p;
            return true;
        }

        /// <summary>The picture so far as a JPEG file (missing blocks are grey), or null before any packet.</summary>
        public byte[]? BuildJpeg()
        {
            if (_first == null) return null;
            var d = new Decoder(_first);
            var expected = 0;
            foreach (var p in _packets.Values) { d.Feed(p, expected); expected = p.PacketId + 1; if (d.Finished) break; }
            return d.Finish();
        }

        // ================================================================== tables (standard JPEG annex K tables; SSDV quantisation base tables)

        private static readonly byte[] Qlum =
        {
            0x10,0x0C,0x0C,0x0E,0x0C,0x0A,0x10,0x0E,0x0E,0x0E,0x12,0x12,0x10,0x14,0x18,0x28,0x1A,0x18,0x16,0x16,0x18,0x32,0x24,0x26,0x1E,0x28,0x3A,0x34,0x3E,0x3C,0x3A,0x34,
            0x38,0x38,0x40,0x48,0x5C,0x4E,0x40,0x44,0x58,0x46,0x38,0x38,0x50,0x6E,0x52,0x58,0x60,0x62,0x68,0x68,0x68,0x3E,0x4E,0x72,0x7A,0x70,0x64,0x78,0x5C,0x66,0x68,0x64,
        };
        private static readonly byte[] Qchr =
        {
            0x12,0x12,0x12,0x16,0x16,0x16,0x30,0x1A,0x1A,0x30,0x64,0x42,0x38,0x42,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,
            0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,0x64,
        };
        private static readonly int[] QScale = { 5000, 357, 172, 116, 100, 58, 28, 0 };

        // Huffman tables as 16 code counts followed by the symbols (standard DC/AC luminance and chrominance)
        private static readonly byte[] Dht00 = { 0x00,0x01,0x05,0x01,0x01,0x01,0x01,0x01,0x01,0x00,0x00,0x00,0x00,0x00,0x00,0x00, 0x00,0x01,0x02,0x03,0x04,0x05,0x06,0x07,0x08,0x09,0x0A,0x0B };
        private static readonly byte[] Dht01 = { 0x00,0x03,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x00,0x00,0x00,0x00,0x00, 0x00,0x01,0x02,0x03,0x04,0x05,0x06,0x07,0x08,0x09,0x0A,0x0B };
        private static readonly byte[] Dht10 =
        {
            0x00,0x02,0x01,0x03,0x03,0x02,0x04,0x03,0x05,0x05,0x04,0x04,0x00,0x00,0x01,0x7D,
            0x01,0x02,0x03,0x00,0x04,0x11,0x05,0x12,0x21,0x31,0x41,0x06,0x13,0x51,0x61,0x07,0x22,0x71,0x14,0x32,0x81,0x91,0xA1,0x08,0x23,0x42,0xB1,0xC1,0x15,0x52,0xD1,
            0xF0,0x24,0x33,0x62,0x72,0x82,0x09,0x0A,0x16,0x17,0x18,0x19,0x1A,0x25,0x26,0x27,0x28,0x29,0x2A,0x34,0x35,0x36,0x37,0x38,0x39,0x3A,0x43,0x44,0x45,0x46,0x47,0x48,
            0x49,0x4A,0x53,0x54,0x55,0x56,0x57,0x58,0x59,0x5A,0x63,0x64,0x65,0x66,0x67,0x68,0x69,0x6A,0x73,0x74,0x75,0x76,0x77,0x78,0x79,0x7A,0x83,0x84,0x85,0x86,0x87,0x88,
            0x89,0x8A,0x92,0x93,0x94,0x95,0x96,0x97,0x98,0x99,0x9A,0xA2,0xA3,0xA4,0xA5,0xA6,0xA7,0xA8,0xA9,0xAA,0xB2,0xB3,0xB4,0xB5,0xB6,0xB7,0xB8,0xB9,0xBA,0xC2,0xC3,0xC4,
            0xC5,0xC6,0xC7,0xC8,0xC9,0xCA,0xD2,0xD3,0xD4,0xD5,0xD6,0xD7,0xD8,0xD9,0xDA,0xE1,0xE2,0xE3,0xE4,0xE5,0xE6,0xE7,0xE8,0xE9,0xEA,0xF1,0xF2,0xF3,0xF4,0xF5,0xF6,0xF7,
            0xF8,0xF9,0xFA,
        };
        private static readonly byte[] Dht11 =
        {
            0x00,0x02,0x01,0x02,0x04,0x04,0x03,0x04,0x07,0x05,0x04,0x04,0x00,0x01,0x02,0x77,
            0x00,0x01,0x02,0x03,0x11,0x04,0x05,0x21,0x31,0x06,0x12,0x41,0x51,0x07,0x61,0x71,0x13,0x22,0x32,0x81,0x08,0x14,0x42,0x91,0xA1,0xB1,0xC1,0x09,0x23,0x33,0x52,
            0xF0,0x15,0x62,0x72,0xD1,0x0A,0x16,0x24,0x34,0xE1,0x25,0xF1,0x17,0x18,0x19,0x1A,0x26,0x27,0x28,0x29,0x2A,0x35,0x36,0x37,0x38,0x39,0x3A,0x43,0x44,0x45,0x46,0x47,
            0x48,0x49,0x4A,0x53,0x54,0x55,0x56,0x57,0x58,0x59,0x5A,0x63,0x64,0x65,0x66,0x67,0x68,0x69,0x6A,0x73,0x74,0x75,0x76,0x77,0x78,0x79,0x7A,0x82,0x83,0x84,0x85,0x86,
            0x87,0x88,0x89,0x8A,0x92,0x93,0x94,0x95,0x96,0x97,0x98,0x99,0x9A,0xA2,0xA3,0xA4,0xA5,0xA6,0xA7,0xA8,0xA9,0xAA,0xB2,0xB3,0xB4,0xB5,0xB6,0xB7,0xB8,0xB9,0xBA,0xC2,
            0xC3,0xC4,0xC5,0xC6,0xC7,0xC8,0xC9,0xCA,0xD2,0xD3,0xD4,0xD5,0xD6,0xD7,0xD8,0xD9,0xDA,0xE2,0xE3,0xE4,0xE5,0xE6,0xE7,0xE8,0xE9,0xEA,0xF2,0xF3,0xF4,0xF5,0xF6,0xF7,
            0xF8,0xF9,0xFA,
        };

        /// <summary>A Huffman table in both directions.</summary>
        internal sealed class Huff
        {
            private readonly byte[] _raw;                    // counts (16) + symbols
            public readonly int[] CodeOf = new int[256];     // symbol -> code
            public readonly int[] LenOf = new int[256];      // symbol -> length (0 = not in table)
            private readonly int[] _first = new int[17];     // first code of each length
            private readonly int[] _count = new int[17];
            private readonly int[] _offset = new int[17];    // index of the first symbol of each length

            public Huff(byte[] raw)
            {
                _raw = raw;
                var code = 0; var k = 0;
                for (var len = 1; len <= 16; len++)
                {
                    _first[len] = code; _count[len] = raw[len - 1]; _offset[len] = k;
                    for (var i = 0; i < _count[len]; i++) { var sym = raw[16 + k++]; CodeOf[sym] = code++; LenOf[sym] = len; }
                    code <<= 1;
                }
            }

            /// <summary>Reads one symbol from the top bits of <paramref name="bits"/> (<paramref name="have"/> valid bits). 0 = need more, -1 = invalid.</summary>
            public int Lookup(ulong bits, int have, out int symbol, out int width)
            {
                symbol = width = 0;
                for (var len = 1; len <= 16; len++)
                {
                    if (len > have) return 0;
                    var c = (int)((bits >> (have - len)) & ((1UL << len) - 1));
                    var d = c - _first[len];
                    if (d >= 0 && d < _count[len]) { symbol = _raw[16 + _offset[len] + d]; width = len; return 1; }
                }
                return -1;
            }
        }

        // [ac?1:0][chroma?1:0]
        private static readonly Huff[,] Tables = { { new Huff(Dht00), new Huff(Dht01) }, { new Huff(Dht10), new Huff(Dht11) } };

        // ================================================================== the decoder: SSDV bits -> baseline JPEG
        private sealed class Decoder
        {
            private readonly int _w, _h, _mcuMode, _ycparts, _mcuCount, _quality;
            private readonly List<byte> _out = new();
            private ulong _outBits; private int _outLen;
            private bool _stuff;

            // bit input
            private ulong _workBits; private int _workLen;
            private bool _huffState = true;      // true = reading a Huffman code, false = reading integer bits
            private int _needBits;
            private int _acrle, _accrle, _acpart, _mcupart, _component, _mcuId, _resetMcu, _nextResetMcu;
            private readonly int[] _dc = new int[3];
            private int _packetMcuId = 0xFFFF, _packetMcuOffset = 0xFF;
            private int _expectedPacket;
            public bool Finished { get; private set; }
            private bool _lost;            // an invalid code was met: wait for the next packet's first whole MCU

            public Decoder(SsdvPacket first)
            {
                _w = first.Width; _h = first.Height; _mcuMode = first.McuMode; _mcuCount = first.McuCount; _quality = first.Quality;
                _ycparts = _mcuMode switch { 0 => 4, 1 => 2, 2 => 2, _ => 1 };
                WriteHeaders();
                _stuff = true;
            }

            // ---------------------------------------------------------- output
            private void OutBits(int bits, int length)
            {
                if (length > 0) { _outBits = (_outBits << length) | ((uint)bits & ((1u << length) - 1)); _outLen += length; }
                while (_outLen >= 8)
                {
                    var b = (byte)(_outBits >> (_outLen - 8));
                    _out.Add(b); _outLen -= 8;
                    _outBits &= (1UL << _outLen) - 1;
                    if (_stuff && b == 0xFF) _out.Add(0x00);
                }
            }

            private void OutSync() { var b = _outLen % 8; if (b != 0) OutBits(0xFF, 8 - b); }

            private void OutInt(int rle, int value)
            {
                // size category and the value's bits (negative numbers are one's complement)
                var bits = value; var v = Math.Abs(value); var width = 0;
                for (; v != 0; v >>= 1) width++;
                if (bits < 0) bits = (-bits) ^ ((1 << width) - 1);
                var t = Tables[_acpart != 0 ? 1 : 0, _component != 0 ? 1 : 0];
                var sym = (rle << 4) | (width & 0x0F);
                if (t.LenOf[sym] == 0) return;
                OutBits(t.CodeOf[sym], t.LenOf[sym]);
                if (width > 0) OutBits(bits, width);
            }

            private void Marker(int id, byte[]? data)
            {
                _out.Add(0xFF); _out.Add((byte)id);
                if (data != null) { var len = data.Length + 2; _out.Add((byte)(len >> 8)); _out.Add((byte)len); _out.AddRange(data); }
            }

            private void WriteHeaders()
            {
                Marker(0xD8, null);
                Marker(0xE0, new byte[] { 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48, 0x00, 0x48, 0x00, 0x00 });
                Marker(0xDB, Dqt(0, Qlum));
                Marker(0xDB, Dqt(1, Qchr));
                Marker(0xC0, new byte[]
                {
                    8, (byte)(_h >> 8), (byte)_h, (byte)(_w >> 8), (byte)_w, 3,
                    1, (byte)(_mcuMode switch { 0 => 0x22, 1 => 0x12, 2 => 0x21, _ => 0x11 }), 0,
                    2, 0x11, 1,
                    3, 0x11, 1,
                });
                Marker(0xC4, Dht(0x00, Dht00));
                Marker(0xC4, Dht(0x10, Dht10));
                Marker(0xC4, Dht(0x01, Dht01));
                Marker(0xC4, Dht(0x11, Dht11));
                Marker(0xDA, new byte[] { 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00 });
            }

            private byte[] Dqt(int id, byte[] baseTable)
            {
                var d = new byte[65]; d[0] = (byte)id;
                var scale = QScale[Math.Clamp(_quality, 0, 7)];
                for (var i = 0; i < 64; i++)
                {
                    var v = (baseTable[i] * scale + 50) / 100;
                    d[1 + i] = (byte)Math.Clamp(v == 0 ? 1 : v, 1, 255);
                }
                return d;
            }

            private static byte[] Dht(int id, byte[] raw) { var d = new byte[raw.Length + 1]; d[0] = (byte)id; Array.Copy(raw, 0, d, 1, raw.Length); return d; }

            // ---------------------------------------------------------- bit parsing
            // returns false when more bits are needed (or the image ended)
            private bool Step()
            {
                if (_huffState)
                {
                    if (_mcupart == 0 && _acpart == 0 && _nextResetMcu > _resetMcu) _resetMcu = _nextResetMcu;
                    var r = Tables[_acpart != 0 ? 1 : 0, _component != 0 ? 1 : 0].Lookup(_workBits, _workLen, out var symbol, out var width);
                    if (r == 0) return false;
                    if (r < 0) { _lost = true; return false; }             // not a valid code (bit errors, a wrong packet): resume at the next packet's first MCU
                    var firstOfMcu = _resetMcu == _mcuId && (_mcupart == 0 || _mcupart >= _ycparts);
                    if (_acpart == 0)
                    {
                        if (symbol == 0)
                        {
                            if (firstOfMcu) { OutInt(0, 0 - _dc[_component]); _dc[_component] = 0; } else OutInt(0, 0);
                            _acpart++;
                        }
                        else { _huffState = false; _needBits = symbol; }
                    }
                    else
                    {
                        _acrle = 0;
                        if (symbol == 0x00) { OutInt(0, 0); _acpart = 64; }
                        else if (symbol == 0xF0) { OutInt(15, 0); _acpart += 16; }
                        else { _huffState = false; _acrle = symbol >> 4; _acpart += _acrle; _needBits = symbol & 0x0F; }
                    }
                    _workLen -= width; _workBits &= (1UL << _workLen) - 1;
                }
                else
                {
                    if (_workLen < _needBits) return false;
                    var raw = (int)(_workBits >> (_workLen - _needBits));
                    var mask = (1 << _needBits) - 1;
                    var i = raw <= (mask >> 1) ? -(raw ^ mask) : raw;
                    if (_acpart == 0)
                    {
                        if (_resetMcu == _mcuId && (_mcupart == 0 || _mcupart >= _ycparts)) { OutInt(0, i - _dc[_component]); _dc[_component] = i; }
                        else { _dc[_component] += i; OutInt(0, i); }
                    }
                    else if (i != 0)
                    {
                        _accrle += _acrle;
                        while (_accrle >= 16) { OutInt(15, 0); _accrle -= 16; }
                        OutInt(_accrle, i); _accrle = 0;
                    }
                    _acpart++;
                    _huffState = true;
                    _workLen -= _needBits; _workBits &= (1UL << _workLen) - 1;
                }

                if (_acpart >= 64)
                {
                    _mcupart++;
                    if (_mcupart == _ycparts + 2)
                    {
                        _mcupart = 0; _mcuId++;
                        if (_mcuId >= _mcuCount) { OutSync(); Finished = true; return false; }
                    }
                    _component = _mcupart < _ycparts ? 0 : _mcupart - _ycparts + 1;
                    _acpart = 0; _accrle = 0;
                }
                return true;
            }

            // grey (unchanged) blocks for lost MCUs
            private void FillGap(int nextMcu)
            {
                if (_mcupart > 0 || _acpart > 0)
                {
                    if (_acpart > 0) { OutInt(0, 0); _mcupart++; }
                    for (; _mcupart < _ycparts + 2; _mcupart++)
                    {
                        _component = _mcupart < _ycparts ? 0 : _mcupart - _ycparts + 1;
                        _acpart = 0; OutInt(0, 0);
                        _acpart = 1; OutInt(0, 0);
                    }
                    _mcuId++;
                }
                for (; _mcuId < nextMcu; _mcuId++)
                    for (_mcupart = 0; _mcupart < _ycparts + 2; _mcupart++)
                    {
                        _component = _mcupart < _ycparts ? 0 : _mcupart - _ycparts + 1;
                        _acpart = 0; OutInt(0, 0);
                        _acpart = 1; OutInt(0, 0);
                    }
            }

            public void Feed(SsdvPacket p, int _)
            {
                if (Finished) return;
                _packetMcuOffset = p.McuOffset; _packetMcuId = p.McuId;
                if (_packetMcuId != 0xFFFF) _nextResetMcu = _packetMcuId;
                var i = 0;
                if (p.PacketId != _expectedPacket)
                {
                    if (p.PacketId < _expectedPacket) return;
                    // one or more packets are missing
                    if (_packetMcuId == 0xFFFF) return;                    // this packet has no new MCU to start from
                    FillGap(_packetMcuId);
                    i = _packetMcuOffset;                                  // skip the bytes that finish the lost MCU
                    _huffState = true; _component = 0; _mcupart = 0; _acpart = 0; _accrle = 0;
                    _expectedPacket = p.PacketId;
                }
                for (; i < p.Payload.Length; i++)
                {
                    if (i == _packetMcuOffset)
                    {
                        _workBits = 0; _workLen = 0;                       // the first MCU of a packet starts on a byte: drop old bits
                        if (_mcuId != _packetMcuId) return;                 // the previous packet's tail did not line up: give this one up
                    }
                    _workBits = (_workBits << 8) | p.Payload[i]; _workLen += 8;
                    while (Step()) { }
                    if (Finished) return;
                    if (_lost) { _lost = false; _expectedPacket = -1; return; }
                }
                _expectedPacket++;
            }

            public byte[] Finish()
            {
                if (_mcuId < _mcuCount) FillGap(_mcuCount);
                OutSync();
                _stuff = false;
                Marker(0xD9, null);
                return _out.ToArray();
            }
        }
    }
}
