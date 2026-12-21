using System;
using System.Collections.Generic;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Mobitex / Mobitex-NX frames as sent by the TU Berlin BEESAT satellites, TECHNOSAT, D-STAR ONE and others (FSK 4800 baud, the radio chip is a Mobitex modem):
    /// a bit is 1 when the discriminator output is low; 16-bit frame sync (0x0EF0 for NX, 0x5765 for plain Mobitex); an unprotected header (two control bytes, one
    /// control parity byte, and for NX a 6-character callsign with CRC-16); then blocks of 240 bits: additively scrambled (x^9 + x^5 + 1, all ones, running over all blocks),
    /// de-interleaved as a 12 x 20 matrix, twenty (12,8) Hamming codewords each, giving 18 data bytes plus a CRC-16/X.25 per block.
    /// Written from public descriptions and checked on the soft-symbol test vector of a BEESAT-9 frame (every block CRC valid).
    /// </summary>
    public sealed class MobitexDeframer
    {
        public sealed class Frame
        {
            public byte[] Header = Array.Empty<byte>();
            public string Callsign = ""; public bool CallsignOk;
            public List<byte[]> Blocks = new(); public List<bool> BlockOk = new();
            public int GoodBlocks => BlockOk.Count(b => b);
            public byte[] Data { get { var l = new List<byte>(); for (var i = 0; i < Blocks.Count; i++) if (BlockOk[i]) l.AddRange(Blocks[i]); return l.ToArray(); } }
        }

        private static readonly int[] H = { 0b111011001000, 0b110100110100, 0b101110100010, 0b011101010001 };
        private static readonly int[] ParityMask = { 0b11101100, 0b11010011, 0b10111010, 0b01110101 };

        private readonly uint _sync; private readonly bool _nx; private readonly int _maxBlocks;
        private uint _sr; private readonly List<byte> _bits = new(); private long _base;            // _bits[0] is bit number _base of the stream
        private readonly List<long> _candidates = new();
        public Action<Frame>? OnFrame;
        public int SyncHits, Frames; public static bool Debug;

        public MobitexDeframer(bool nx = true, int maxBlocks = 32) { _nx = nx; _sync = nx ? 0x0EF0u : 0x5765u; _maxBlocks = maxBlocks; }

        /// <summary>One soft symbol: the discriminator output at the symbol centre.</summary>
        public void PushSoft(float s) => PushBit(s < 0);

        public void PushBit(bool bit)
        {
            _bits.Add((byte)(bit ? 1 : 0)); var n = _base + _bits.Count;
            _sr = (_sr << 1 | (bit ? 1u : 0u)) & 0xFFFF;
            // a candidate frame starts right after a sync word (one bit error allowed); false candidates are dropped when their blocks do not check
            if (System.Numerics.BitOperations.PopCount(_sr ^ _sync) <= 1 && n >= 16) { _candidates.Add(n); SyncHits++; }
            var need = (_nx ? 11 : 3) * 8 + _maxBlocks * 240;
            for (var i = 0; i < _candidates.Count; i++)
            {
                if (_candidates[i] + need > n) continue;
                var start = (int)(_candidates[i] - _base); var ok = Decode(start);
                if (ok) { var end = _candidates[i] + need; _candidates.RemoveAll(c => c <= end); i = -1; }
                else { _candidates.RemoveAt(i); i--; }
            }
            var keep = _candidates.Count > 0 ? _candidates[0] : n - 16;
            var drop = (int)(keep - _base) - 16; if (drop > 20000) { _bits.RemoveRange(0, drop); _base += drop; }
        }

        /// <summary>End of the input: candidates that never got all their blocks are decoded with the blocks that are there.</summary>
        public void Flush()
        {
            foreach (var c in _candidates.ToList()) Decode((int)(c - _base));
            _candidates.Clear();
        }

        private static int Syndrome(int cw) { var s = 0; for (var i = 0; i < 4; i++) s |= (System.Numerics.BitOperations.PopCount((uint)(cw & H[i])) & 1) << (3 - i); return s; }

        /// <summary>Corrects a 12-bit word (data byte then four parity bits) of the (12,8) code; returns -1 if it cannot.</summary>
        private static int Fix(int cw)
        {
            var s = Syndrome(cw); if (s == 0) return cw;
            for (var b = 0; b < 12; b++) { var t = cw ^ (1 << (11 - b)); if (Syndrome(t) == 0) return t; }
            return -1;
        }

        private static ushort Crc16X25(ReadOnlySpan<byte> d)
        {
            var crc = 0xFFFF;
            foreach (var b in d) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            return (ushort)(crc ^ 0xFFFF);
        }
        private static ushort Crc16Ccitt(ReadOnlySpan<byte> d)
        {
            var crc = 0;
            foreach (var b in d) { crc ^= b << 8; for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1; crc &= 0xFFFF; }
            return (ushort)crc;
        }

        private bool Decode(int startAt)
        {
            var hdrBytes = _nx ? 11 : 3; var pos = startAt;
            if (startAt < 0 || startAt + hdrBytes * 8 > _bits.Count) return false;      // at the end of the input a candidate can be cut short: nothing to read
            byte Take() { var v = 0; for (var i = 0; i < 8; i++) v = v << 1 | _bits[pos++]; return (byte)v; }
            var hdr = new byte[hdrBytes]; for (var i = 0; i < hdrBytes; i++) hdr[i] = Take();
            var f = new Frame { Header = hdr };
            if (_nx)
            {
                f.Callsign = System.Text.Encoding.ASCII.GetString(hdr, 3, 6).Trim('\0', ' ');
                f.CallsignOk = Crc16Ccitt(hdr.AsSpan(3, 6)) == (hdr[9] << 8 | hdr[10]);
            }
            // scrambler runs over all blocks together
            var reg = 0x1FF; var total = Math.Max(0, Math.Min(_maxBlocks * 240, (_bits.Count - pos) / 240 * 240)); var desc = new byte[total];
            for (var i = 0; i < total; i++)
            {
                var o = reg & 1; var fb = System.Numerics.BitOperations.PopCount((uint)(reg & 0x22)) & 1; reg = reg >> 1 | fb << 9;
                desc[i] = (byte)(_bits[pos + i] ^ o);
            }
            var blocks = Math.Min(total / 240, _maxBlocks);
            for (var b = 0; b < blocks; b++)
            {
                var blk = new byte[240];
                for (var r = 0; r < 12; r++) for (var c = 0; c < 20; c++) blk[c * 12 + r] = desc[b * 240 + r * 20 + c];
                var bytes = new byte[20]; var ok = true;
                for (var c = 0; c < 20; c++)
                {
                    var cw = 0; for (var i = 0; i < 12; i++) cw = cw << 1 | blk[c * 12 + i];
                    var fx = Fix(cw); if (fx < 0) { ok = false; fx = cw; }
                    bytes[c] = (byte)(fx >> 4);
                }
                if (ok) ok = Crc16X25(bytes.AsSpan(0, 18)) == (bytes[18] << 8 | bytes[19]);
                f.Blocks.Add(bytes.AsSpan(0, 18).ToArray()); f.BlockOk.Add(ok);
            }
            if (Debug) Console.WriteLine($"[mobitex] header {Convert.ToHexString(hdr)} callsign {f.Callsign} crc {f.CallsignOk} blocks {blocks} good {f.GoodBlocks} first block {Convert.ToHexString(f.Blocks.Count > 0 ? f.Blocks[0] : Array.Empty<byte>())}");
            if (f.GoodBlocks > 0 && (!_nx || f.CallsignOk || f.GoodBlocks >= 2)) { Frames++; OnFrame?.Invoke(f); return true; }
            return false;
        }
    }
}

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Receiver audio (FM discriminator output, any rate) of a 4800 baud Mobitex downlink: symbol clock recovery, then both Mobitex-NX and plain Mobitex deframers.</summary>
    public sealed class MobitexAudioReceiver
    {
        private readonly FskSymbolClock _clock; private readonly MobitexDeframer _nx = new(true), _plain = new(false), _nxInv = new(true), _plainInv = new(false);
        public Action<MobitexDeframer.Frame, bool>? OnFrame;
        public int SyncHits => _nx.SyncHits + _plain.SyncHits + _nxInv.SyncHits + _plainInv.SyncHits; public int Frames => _nx.Frames + _plain.Frames + _nxInv.Frames + _plainInv.Frames;
        public MobitexAudioReceiver(double sampleRate, double cutoffRatio = 0.75)
        {
            _nx.OnFrame = _nxInv.OnFrame = f => OnFrame?.Invoke(f, true); _plain.OnFrame = _plainInv.OnFrame = f => OnFrame?.Invoke(f, false);
            _clock = new FskSymbolClock(sampleRate, 4800, cutoffRatio) { OnSymbol = s => { _nx.PushSoft(s); _plain.PushSoft(s); _nxInv.PushSoft(-s); _plainInv.PushSoft(-s); } };
        }
        public void Process(ReadOnlySpan<float> audio) => _clock.Push(audio);
        public void Flush() { _nx.Flush(); _plain.Flush(); _nxInv.Flush(); _plainInv.Flush(); }
    }
}
