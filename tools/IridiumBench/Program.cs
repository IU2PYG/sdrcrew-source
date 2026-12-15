using SDRCrew.Web.Services.Satellite;

// IridiumBench file.cf32 [fs=2000000] [centreHz=1622000000]   (interleaved float32 I/Q, e.g. gr-iridium test-data) -> IridiumNative
var inv = System.Globalization.CultureInfo.InvariantCulture;
var path = args[0]; var fs = args.Length > 1 ? double.Parse(args[1], inv) : 2_000_000; var fc = args.Length > 2 ? double.Parse(args[2], inv) : 1_626_000_000;
if (path.EndsWith(".cu8")) { var rr = IridiumNative.DecodeCu8(path, fs, fc, Path.Combine(Path.GetTempPath(), "iri_out")); Console.WriteLine($"cu8: {rr.Bursts} burst"); foreach (var l in rr.Lines) Console.WriteLine("  " + l); return; }
var b = File.ReadAllBytes(path); var iq = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, iq, 0, iq.Length * 4);
var found = IridiumNative.FindBursts(iq, fs);
Console.WriteLine($"burst rilevati: {found.Count}: " + string.Join("; ", found.Take(8).Select(f => $"{f.FreqHz / 1000:0.0} kHz {f.From / fs:0.000}-{f.To / fs:0.000} s")));
var r = IridiumNative.DecodeIq(iq, fs, fc);
Console.WriteLine($"burst demodulati: {r.Bursts.Count}");
foreach (var l in r.Lines) Console.WriteLine("  " + l);
// PRBS15 check on the payload (x^15 + x^14 + 1): seed from the first 15 payload bits, count mismatches on the rest; both bit orders
foreach (var bu in r.Bursts)
{
    var bits = bu.Bits.Skip(24).ToArray();
    foreach (var swap in new[] { false, true })
    {
        var s = swap ? bits.Select((v, i) => bits[i ^ 1]).ToArray() : bits; if (s.Length < 60) continue;
        var reg = 0; for (var i = 0; i < 15; i++) reg = (reg << 1) | s[i]; var bad = 0; var cnt = 0;
        for (var i = 15; i < s.Length; i++) { var nb = ((reg >> 14) ^ (reg >> 13)) & 1; if (nb != s[i]) bad++; cnt++; reg = ((reg << 1) | s[i]) & 0x7fff; }
        Console.WriteLine($"  PRBS15 (bit {(swap ? "scambiati" : "in ordine")}): {bad}/{cnt} errori su {bu.Bits.Length / 2} simboli");
    }
}

// ---- layer-2 loopback (own encoder, same conventions as the toolkit): ring alert + broadcast ----
static byte[] Bits(uint v, int n) => Enumerable.Range(0, n).Select(i => (byte)((v >> (n - 1 - i)) & 1)).ToArray();
static byte[] BchEnc(byte[] d21) { var p = d21.Concat(new byte[10]).ToArray(); var rem = IridiumNative.NDivide(1207, p, 0, p.Length); var blk = d21.ToList(); for (var k = 9; k >= 0; k--) blk.Add((byte)((rem >> k) & 1)); blk.Add((byte)(blk.Sum(v => (int)v) % 2)); return blk.ToArray(); }
static byte[] Inter2(byte[] odd, byte[] even) { var n = 32; var sy = new byte[n][]; var x = n - 1; for (var i = 0; i < 32; i += 2) { sy[x] = new[] { odd[i], odd[i + 1] }; x -= 2; } x = n - 2; for (var i = 0; i < 32; i += 2) { sy[x] = new[] { even[i], even[i + 1] }; x -= 2; } return sy.SelectMany(p => new[] { p[1], p[0] }).ToArray(); }
static byte[] Inter3(byte[] b1, byte[] b2, byte[] b3) { var n = 48; var sy = new byte[n][]; var bl = new[] { b1, b2, b3 }; for (var k = 0; k < 3; k++) { var x = n - 1 - k; for (var i = 0; i < 32; i += 2) { sy[x] = new[] { bl[k][i], bl[k][i + 1] }; x -= 3; } } return sy.SelectMany(p => new[] { p[1], p[0] }).ToArray(); }
var acc = new byte[] { 0, 0, 1, 1, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1 };
{
    // ring alert: sat 33, beam 17, x=+500, y=-1200, z=800 (units of 4 km), interval 20, ts 1, eip 0, sub-band 9, then end-of-pages (all ones)
    static byte[] Sgn(int v) => new[] { (byte)(v < 0 ? 1 : 0) }.Concat(Bits((uint)(v < 0 ? v + 2048 : v), 11)).ToArray();
    var d = Bits(33, 7).Concat(Bits(17, 6)).Concat(Sgn(500)).Concat(Sgn(-1200)).Concat(Sgn(800)).Concat(Bits(20, 7)).Concat(new byte[] { 1, 0 }).Concat(Bits(9, 5)).Concat(Enumerable.Repeat((byte)1, 42)).ToArray();
    var blocks = Enumerable.Range(0, d.Length / 21).Select(i => BchEnc(d.Skip(21 * i).Take(21).ToArray())).ToList();
    var bits = acc.Concat(Inter3(blocks[0], blocks[1], blocks[2])).Concat(Inter2(blocks[3], blocks[4])).ToArray();
    Console.WriteLine("anello: " + IridiumNative.DecodeBits(bits, 1_800_000_000));
    // two bit errors in the first block must still decode
    var bad = (byte[])bits.Clone(); bad[24 + 10] ^= 1; bad[24 + 50] ^= 1; Console.WriteLine("anello con 2 errori: " + IridiumNative.DecodeBits(bad, 1_800_000_000));
    // broadcast type 0: header 3-bit type + BCH(7,3) check, then 64-bit chunks: sat/beam block + info(type 1: time) + two assignment blocks
    var hdr = new byte[] { 0, 0, 0 }; var hp = hdr.Concat(new byte[4]).ToArray(); var r7 = IridiumNative.NDivide(29, hp, 0, 7); var h7 = hdr.Concat(Enumerable.Range(0, 4).Select(k => (byte)((r7 >> (3 - k)) & 1))).ToArray();
    Console.WriteLine("intestazione BC (7 bit) resto: " + IridiumNative.NDivide(29, h7, 0, 6) + " / " + IridiumNative.NDivide(29, h7, 0, 7));
}

// ---- duplex data frames (LCW + DA + SBD + ACARS) loopback with an own encoder ----
{
    static byte[] RawBch(uint poly, byte[] d, int check) { var p = d.Concat(new byte[check]).ToArray(); var rem = IridiumNative.NDivide(poly, p, 0, p.Length); var o = d.ToList(); for (var k = check - 1; k >= 0; k--) o.Add((byte)((rem >> k) & 1)); return o.ToArray(); }
    static byte[] Lcw(int ft, int l2, int l3)
    {
        var tab = new[] { 40, 39, 36, 35, 32, 31, 28, 27, 24, 23, 20, 19, 16, 15, 12, 11, 8, 7, 4, 3, 41, 38, 37, 34, 33, 30, 29, 26, 25, 22, 21, 18, 17, 14, 13, 10, 9, 6, 5, 2, 1, 46, 45, 44, 43, 42 };
        var p1 = RawBch(29, Bits((uint)ft, 3), 4); var p2 = RawBch(465, Bits((uint)l2, 6), 8).SkipLast(1).ToArray(); var p3 = RawBch(41, Bits((uint)l3, 21), 5);
        var l = p1.Concat(p2).Concat(p3).ToArray(); var o = new byte[46]; for (var k = 0; k < 46; k++) o[tab[k] - 1] = l[k]; return o;
    }
    static byte[] DaBits(bool cont, int ctr, byte[] pl)
    {
        var bits = new byte[200]; bits[3] = (byte)(cont ? 1 : 0); for (var k = 0; k < 3; k++) bits[5 + k] = (byte)((ctr >> (2 - k)) & 1); for (var k = 0; k < 5; k++) bits[11 + k] = (byte)((pl.Length >> (4 - k)) & 1);
        var pad = new byte[20]; Array.Copy(pl, pad, pl.Length); for (var i = 0; i < 20; i++) for (var k = 0; k < 8; k++) bits[20 + i * 8 + k] = (byte)((pad[i] >> (7 - k)) & 1);
        var stream = bits.Take(20).Concat(new byte[12]).Concat(bits.Skip(20).Take(160)).ToArray(); var c = IridiumSbd.Crc3740(IridiumSbd.PackBits(stream));
        for (var k = 0; k < 16; k++) bits[180 + k] = (byte)((c >> (15 - k)) & 1); return bits;
    }
    static byte[] DaPayload(byte[] b200)
    {
        var blocks = Enumerable.Range(0, 10).Select(i => RawBch(3545, b200.Skip(20 * i).Take(20).ToArray(), 11)).ToArray(); var o = new List<byte>();
        for (var g = 0; g < 2; g++) { var q = new[] { blocks[4 * g + 3], blocks[4 * g + 1], blocks[4 * g + 2], blocks[4 * g] }; var all = q.SelectMany(x => x).ToArray(); o.AddRange(IridiumSbd.Inter2(all.Take(62).ToArray(), all.Skip(62).ToArray())); }
        o.AddRange(IridiumSbd.Inter2(new byte[] { 0 }.Concat(blocks[9]).ToArray(), new byte[] { 0 }.Concat(blocks[8]).ToArray())); return o.ToArray();
    }
    // ACARS downlink block: mode 2, address .N12345, NAK, label H1, block id 5, STX, text, ETX; odd parity, BCS
    static byte Par(char ch) { var b = (int)ch; if ((System.Numerics.BitOperations.PopCount((uint)b) & 1) == 0) b |= 0x80; return (byte)b; }
    var blk = new List<byte>(); foreach (var ch in "2.N12345") blk.Add(Par(ch)); blk.Add(0x15); blk.Add(Par('H')); blk.Add(Par('1')); blk.Add(Par('5')); blk.Add(0x02); foreach (var ch in "M01AAB1234TEST MESSAGE VIA IRIDIUM") blk.Add(Par(ch)); blk.Add(0x83);
    var crc = Acars_Crc(blk.ToArray()); blk.Add((byte)(crc & 255)); blk.Add((byte)(crc >> 8));
    var pkt = new List<byte> { 0x76, 0x08, 0x20, 0, 0, 1, 0, 0x10, (byte)(blk.Count + 1), 1, 0x01 }; pkt.AddRange(blk);
    var re = new IridiumSbd.Reassembler(); string? outMsg = null; var nfr = 0; var arr = pkt.ToArray();
    for (var o = 0; o < arr.Length; o += 20)
    {
        var part = arr.Skip(o).Take(20).ToArray(); var more = o + 20 < arr.Length;
        var bits = acc.Concat(Lcw(2, 0, 0)).Concat(DaPayload(DaBits(more, nfr % 8, part))).ToArray();
        var da = IridiumSbd.DecodeDaBits(bits); Console.WriteLine($"  frammento {nfr}: " + (da == null ? "NON decodificato" : $"crc {da.CrcOk} ctr {da.Ctr} cont {da.Continuation} len {da.Len} corretti {da.Corrected}"));
        if (da != null) outMsg = re.Push(da, 0.1 * nfr, 1626000000, false) ?? outMsg; nfr++;
    }
    Console.WriteLine("SBD/ACARS: " + (outMsg ?? "nessun messaggio"));
    static ushort Acars_Crc(byte[] d) { var c = 0; foreach (var b in d) { c ^= b; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; } return (ushort)c; }
}
