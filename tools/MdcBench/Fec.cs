public static class MdcFec
{
    static readonly string[] Msgs =
    {
        "1001111010010000001101000010100100100010101010110001010000111000001110100001101100001010100001100000110010011100", // burst
        "1001111010000101001110000010110100000010100000000011000000001010000010000000000000001100101011111110011101001001", // taiwan 1
        "1001010010001001000111100000111000100110101011000000001000000010001111100001101100000010100101100000010010110000", // preamble
        "1001001010011100001111000010100000100010101011100000011000100110001110100001111100000010100100000000110010011000", // taiwan 3
        "0000010001100111010001100100110000000010010011000001011001010000100000101100000110000010100100000000000011000000", // saber
    };
    static ushort Crc(byte[] b, int n, ushort poly, ushort init, bool refl)
    {
        var c = init;
        for (var i = 0; i < n; i++)
        {
            if (refl) { c ^= b[i]; for (var k = 0; k < 8; k++) c = (ushort)((c & 1) != 0 ? (c >> 1) ^ poly : c >> 1); }
            else { c ^= (ushort)(b[i] << 8); for (var k = 0; k < 8; k++) c = (ushort)((c & 0x8000) != 0 ? (c << 1) ^ poly : c << 1); }
        }
        return c;
    }
    // hard Viterbi, rate 1/2, K = 7 register, polynomials g0 g1 over the last 7 input bits (bit 0 = newest)
    static int[]? Decode(int[] coded, int g0, int g1, bool flushed)
    {
        const int S = 64; var n = coded.Length / 2;
        var pm = new int[S]; var nw = new int[S]; var bp = new byte[n, S];
        for (var i = 1; i < S; i++) pm[i] = 1000;
        for (var t = 0; t < n; t++)
        {
            for (var i = 0; i < S; i++) nw[i] = int.MaxValue;
            for (var st = 0; st < S; st++)
                for (var u = 0; u < 2; u++)
                {
                    var reg = ((st << 1) | u) & 0x7F;      // 7 bits: newest = bit 0
                    var o0 = System.Numerics.BitOperations.PopCount((uint)(reg & g0)) & 1; var o1 = System.Numerics.BitOperations.PopCount((uint)(reg & g1)) & 1;
                    var ns = reg & 0x3F;
                    var m = pm[st] + (o0 != coded[2 * t] ? 1 : 0) + (o1 != coded[2 * t + 1] ? 1 : 0);
                    if (m < nw[ns]) { nw[ns] = m; bp[t, ns] = (byte)(st | (u << 6)); }
                }
            (pm, nw) = (nw, pm);
        }
        var best = 0; for (var i = 1; i < S; i++) if (pm[i] < pm[best]) best = i;
        if (flushed) best = 0;
        var u2 = new int[n]; var s = best;
        for (var t = n - 1; t >= 0; t--) { var v = bp[t, s]; u2[t] = v >> 6; s = v & 0x3F; }
        return pm[best] <= 12 ? u2 : null;
    }
    public static void Show()
    {
        var perm = new int[112]; var k = 0; { const int R = 14, C = 8; for (var c = 0; c < C; c++) for (var r = 0; r < R; r++) perm[k++] = r * C + c; }
        // second candidate: g0=01
        foreach (var (g0, g1) in new[] { (0x01, 0x65), (0x07, 0x65), (0x0D, 0x65) })
        {
            Console.WriteLine($"g0={g0:X2} g1={g1:X2}");
            foreach (var m in Msgs)
            {
                var msg = m.Select(c => c - '0').ToArray(); var coded = new int[112]; for (var i = 0; i < 112; i++) coded[i] = msg[perm[i]];
                var u = Decode(coded, g0, g1, false);
                if (u == null) { Console.WriteLine("  (no decode)"); continue; }
                var bytes = new byte[7]; for (var i = 0; i < 56; i++) if (u[i] != 0) bytes[i / 8] |= (byte)(1 << (i % 8));
                var crc = (ushort)(Crc(bytes, 4, 0x8408, 0, true) ^ 0xFFFF);
                Console.WriteLine($"  bytes {Convert.ToHexString(bytes)}  crc calc {crc:X4} {(crc == (ushort)(bytes[4] | bytes[5] << 8) ? "OK" : "bad")}   bits {string.Concat(u)}");
            }
        }
    }
    public static void Run()
    {
        var msgs = Msgs.Select(m => m.Select(c => c - '0').ToArray()).ToArray();
        // interleaver candidates: permutation p such that deint[i] = coded[p[i]]
        var perms = new List<(string, int[])>();
        foreach (var (R, C) in new[] { (16, 7), (7, 16), (14, 8), (8, 14), (28, 4), (4, 28) })
        {
            var a = new int[112]; for (var i = 0; i < 112; i++) a[i] = i; perms.Add(($"identity", a)); break;
        }
        for (var R = 2; R <= 56; R++) if (112 % R == 0)
        {
            var C = 112 / R;
            var a = new int[112]; var k = 0; for (var c = 0; c < C; c++) for (var r = 0; r < R; r++) a[k++] = r * C + c; perms.Add(($"write rows {R}x{C}, read columns", a));
            var b = new int[112]; k = 0; for (var r = 0; r < R; r++) for (var c = 0; c < C; c++) b[k++] = c * R + r; perms.Add(($"write columns {R}x{C}, read rows", b));
        }
        var found = 0;
        foreach (var (name, perm) in perms)
        {
            for (var g0 = 1; g0 < 128; g0++) for (var g1 = 1; g1 < 128; g1++)
            {
                var okMsgs = 0; string? info = null;
                foreach (var msg in msgs)
                {
                    var coded = new int[112]; for (var i = 0; i < 112; i++) coded[i] = msg[perm[i]];
                    foreach (var inv in new[] { 0, 1 })
                    {
                        var cc = inv == 0 ? coded : coded.Select(v => 1 - v).ToArray();
                        var u = Decode(cc, g0, g1, false); if (u == null) continue;
                        // bytes: first 7 bytes of 56 bits (msb first / lsb first)
                        foreach (var lsb in new[] { false, true })
                        {
                            var bytes = new byte[7];
                            for (var i = 0; i < 56; i++) { var bit = u[i]; var by = i / 8; var bi = i % 8; if (bit != 0) bytes[by] |= (byte)(lsb ? 1 << bi : 128 >> bi); }
                            foreach (var poly in new ushort[] { 0x8408, 0x1021 }) foreach (var init in new ushort[] { 0, 0xFFFF }) foreach (var fx in new ushort[] { 0, 0xFFFF })
                                foreach (var refl in new[] { true, false })
                                {
                                    var crc = (ushort)(Crc(bytes, 4, poly, init, refl) ^ fx);
                                    var le = (ushort)(bytes[4] | bytes[5] << 8); var be = (ushort)(bytes[5] | bytes[4] << 8);
                                    if (crc == le || crc == be) { okMsgs++; info = $"{name} g0={g0:X2} g1={g1:X2} inv {inv} lsb {lsb} poly {poly:X4} init {init:X4} fx {fx:X4} refl {refl} {(crc == le ? "LE" : "BE")} bytes {Convert.ToHexString(bytes)}"; }
                                }
                        }
                    }
                }
                if (okMsgs >= 2) { found++; Console.WriteLine($"{okMsgs} msgs: {info}"); }
            }
        }
        Console.WriteLine($"done, {found} candidates, {perms.Count} interleavers tried");
    }
}
