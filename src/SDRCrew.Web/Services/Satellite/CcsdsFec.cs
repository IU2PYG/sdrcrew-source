using System;
using System.Collections.Generic;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Punctured versions of the CCSDS convolutional code (K = 7, G1 = 171, G2 = 133 inverted), written from CCSDS 131.0-B: the patterns tell
    /// which of the two branch symbols of each input bit are sent. A punctured symbol is fed to the decoder as 0 (erasure), which the soft
    /// Viterbi decoder of <see cref="Ccsds.Conv"/> already treats as "no information".
    /// </summary>
    public sealed class PuncturedConv
    {
        public string Name { get; }
        private readonly bool[] _a, _b;
        public int Period => _a.Length;
        /// <summary>Bits sent per period of input bits.</summary>
        public int SentPerPeriod { get; }

        private PuncturedConv(string name, string a, string b)
        {
            Name = name; _a = new bool[a.Length]; _b = new bool[b.Length];
            for (var i = 0; i < a.Length; i++) { _a[i] = a[i] == '1'; _b[i] = b[i] == '1'; if (_a[i]) SentPerPeriod++; if (_b[i]) SentPerPeriod++; }
        }

        public static readonly PuncturedConv Rate12 = new("1/2", "1", "1");
        public static readonly PuncturedConv Rate23 = new("2/3", "10", "11");
        public static readonly PuncturedConv Rate34 = new("3/4", "101", "110");
        public static readonly PuncturedConv Rate56 = new("5/6", "10101", "11010");
        public static readonly PuncturedConv Rate78 = new("7/8", "1000101", "1111010");
        public static IReadOnlyList<PuncturedConv> All { get; } = new[] { Rate12, Rate23, Rate34, Rate56, Rate78 };

        /// <summary>Code rate as a number (information bits per transmitted bit).</summary>
        public double Rate => Period / (double)SentPerPeriod;

        /// <summary>Encodes information bits (0/1) and removes the punctured symbols; <paramref name="tail"/> zero bits flush the encoder.</summary>
        public byte[] Encode(ReadOnlySpan<byte> bits, int tail = 6)
        {
            var padded = new byte[bits.Length + tail]; bits.CopyTo(padded);
            var full = Ccsds.Conv.Encode(padded);                 // two symbols per bit: first G2 (133), then G1 (171) inverted, as the decoder expects
            var o = new List<byte>(full.Length);
            for (var i = 0; i < padded.Length; i++)
            {
                if (_a[i % Period]) o.Add(full[2 * i]);
                if (_b[i % Period]) o.Add(full[2 * i + 1]);
            }
            return o.ToArray();
        }

        /// <summary>Soft decoding: <paramref name="soft"/> holds the received symbols (positive = 1) in transmission order; returns the information bits (tail removed).</summary>
        public byte[] Decode(ReadOnlySpan<float> soft, int infoBits, int tail = 6)
        {
            var n = infoBits + tail; var full = new float[2 * n]; var k = 0;
            for (var i = 0; i < n; i++)
            {
                if (_a[i % Period]) full[2 * i] = k < soft.Length ? soft[k++] : 0;
                if (_b[i % Period]) full[2 * i + 1] = k < soft.Length ? soft[k++] : 0;
            }
            var bits = Ccsds.Conv.Decode(full);
            return bits.AsSpan(0, infoBits).ToArray();
        }

        /// <summary>Number of transmitted symbols for <paramref name="infoBits"/> information bits plus the tail.</summary>
        public int SentLength(int infoBits, int tail = 6)
        {
            var n = infoBits + tail; var c = 0;
            for (var i = 0; i < n; i++) { if (_a[i % Period]) c++; if (_b[i % Period]) c++; }
            return c;
        }
    }

    /// <summary>Line-code (differential) conversions used by the satellite links: NRZ-L plain, NRZ-M (a 1 toggles), NRZ-S (a 0 toggles), NRZ-I = NRZ-S as used by HDLC.</summary>
    public static class LineCode
    {
        public enum Kind { NrzL, NrzM, NrzS }

        /// <summary>Wire bits -> data bits.</summary>
        public static byte[] Decode(ReadOnlySpan<byte> wire, Kind kind, byte previous = 0)
        {
            var o = new byte[wire.Length]; var p = previous;
            for (var i = 0; i < wire.Length; i++)
            {
                o[i] = kind switch { Kind.NrzM => (byte)(wire[i] ^ p), Kind.NrzS => (byte)(wire[i] ^ p ^ 1), _ => wire[i] };
                p = wire[i];
            }
            return o;
        }

        /// <summary>Data bits -> wire bits.</summary>
        public static byte[] Encode(ReadOnlySpan<byte> data, Kind kind, byte previous = 0)
        {
            var o = new byte[data.Length]; var p = previous;
            for (var i = 0; i < data.Length; i++)
            {
                o[i] = kind switch { Kind.NrzM => (byte)(data[i] ^ p), Kind.NrzS => (byte)(data[i] ^ p ^ 1), _ => data[i] };
                p = o[i];
            }
            return o;
        }
    }
}
