using System;

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>Small helpers the mechanically converted JAAD code relies on.</summary>
    internal static class Jag
    {
        public static T[][] New<T>(int a, int b) { var r = new T[a][]; for (var i = 0; i < a; i++) r[i] = new T[b]; return r; }
        public static T[][][] New<T>(int a, int b, int c) { var r = new T[a][][]; for (var i = 0; i < a; i++) r[i] = New<T>(b, c); return r; }
        public static T[][][][] New<T>(int a, int b, int c, int d) { var r = new T[a][][][]; for (var i = 0; i < a; i++) r[i] = New<T>(b, c, d); return r; }
    }

    internal static class J
    {
        public static void Fill<T>(T[] a, T v) => Array.Fill(a, v);
        public static void Fill<T>(T[] a, int from, int to, T v) => Array.Fill(a, v, from, to - from);
        public static T[] CopyOf<T>(T[] a, int n) { var r = new T[n]; Array.Copy(a, r, Math.Min(n, a.Length)); return r; }
        public static void sort(int[] a, int from, int to) => Array.Sort(a, from, to - from);
        public static void sort(int[] a) => Array.Sort(a);
        public static void sort(float[] a, int from, int to) => Array.Sort(a, from, to - from);
        public static int Round(double x) => (int)Math.Floor(x + 0.5);
        public static int Round(float x) => (int)Math.Floor(x + 0.5f);
    }

    /// <summary>The bit reader API the converted SBR / PS code expects (JAAD's BitStream).</summary>
    internal sealed class SbrBits
    {
        private readonly AacBitReader _br; private readonly int _start;
        public SbrBits(AacBitReader br) { _br = br; _start = br.Pos; }
        public int readBits(int n) => _br.Read(n);
        public int readBit() => _br.ReadBit();
        public bool readBool() => _br.ReadBool();
        public void skipBits(int n) => _br.Skip(n);
        public void skipBit() => _br.Skip(1);
        public int getPosition() => _br.Pos - _start;
        public int getBitsLeft() => _br.BitsLeft;
        public int peekBits(int n) { var p = _br.Pos; var v = _br.Read(n); _br.Pos = p; return v; }
        public void byteAlign() => _br.ByteAlign();
    }
}

namespace SDRCrew.Web.Services.Aac
{
    /// <summary>Sampling frequency table entry (JAAD's SampleFrequency).</summary>
    internal sealed class SampleFrequency
    {
        private readonly int _index;
        public SampleFrequency(int index) { _index = index; }
        public int getIndex() => _index;
        public int getFrequency() => AacConfig.SampleRates[_index];
        public static SampleFrequency forFrequency(int hz)
        {
            for (var i = 0; i < AacConfig.SampleRates.Length; i++) if (AacConfig.SampleRates[i] == hz) return new SampleFrequency(i);
            return new SampleFrequency(11);
        }
    }
}
