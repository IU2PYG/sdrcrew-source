using SDRCrew.Web.Services.Tetra.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native TETRA decoder: coding chain round trips (encoder written from the same clauses of EN 300 392-2) and, when the public
// recording is on this machine, the real thing (research_notes/samples/tetra/TETRA IQ.wav, not in the repository).
public class TetraNativeTests
{
    private static byte[] RandomBits(int n, int seed) { var r = new Random(seed); var b = new byte[n]; for (var i = 0; i < n; i++) b[i] = (byte)r.Next(2); return b; }
    private static readonly byte[] Zero30 = new byte[30];

    [Fact] public void Crc_BlockCheck_AcceptsGoodAndRefusesChanged()
    {
        var b2 = TetraChannelCoding.BlockEncode(RandomBits(60, 1));
        Assert.True(TetraChannelCoding.BlockCheck(b2));
        b2[7] ^= 1; Assert.False(TetraChannelCoding.BlockCheck(b2));
    }

    [Fact] public void Interleaver_RoundTrip() { var x = RandomBits(216, 2); Assert.Equal(x, TetraChannelCoding.Deinterleave(TetraChannelCoding.Interleave(x, 101), 101)); }

    [Fact] public void Scrambling_IsItsOwnInverse_AndDependsOnColourCode()
    {
        var x = RandomBits(216, 3); var e = TetraChannelCoding.ExtendedColourCode(228, 8889, 1);
        Assert.Equal(x, TetraChannelCoding.Scramble(TetraChannelCoding.Scramble(x, e), e));
        Assert.NotEqual(TetraChannelCoding.Scramble(x, e), TetraChannelCoding.Scramble(x, TetraChannelCoding.ExtendedColourCode(228, 8889, 2)));
    }

    [Fact] public void Bsch_RoundTrip_WithBitErrors()
    {
        var info = RandomBits(60, 4); var tx = TetraChannelCoding.BschEncode(info);
        Assert.Equal(info, TetraChannelCoding.BschDecode(tx, out _));
        for (var i = 0; i < 120; i += 31) tx[i] ^= 1;     // 4 scattered errors are corrected by the convolutional code
        Assert.Equal(info, TetraChannelCoding.BschDecode(tx, out var corrected));
        Assert.True(corrected > 0);
    }

    [Fact] public void SchHd_And_SchF_RoundTrip()
    {
        var e = TetraChannelCoding.ExtendedColourCode(222, 55, 9);
        var hd = RandomBits(124, 5); Assert.Equal(hd, TetraChannelCoding.SchHdDecode(TetraChannelCoding.SchHdEncode(hd, e), e, out _));
        var f = RandomBits(268, 6); Assert.Equal(f, TetraChannelCoding.SchFDecode(TetraChannelCoding.SchFEncode(f, e), e, out _));
        Assert.Null(TetraChannelCoding.SchHdDecode(TetraChannelCoding.SchHdEncode(hd, e), TetraChannelCoding.ExtendedColourCode(222, 55, 10), out _));   // wrong cell: check fails
    }

    [Fact] public void Aach_RoundTrip_WithErrors()
    {
        var e = TetraChannelCoding.ExtendedColourCode(1, 2, 3);
        for (var v = 0; v < 16384; v += 997)
        {
            var tx = TetraChannelCoding.AachEncode(v, e); tx[3] ^= 1; tx[20] ^= 1;
            Assert.Equal(v, TetraChannelCoding.AachDecode(tx, e, out var d)); Assert.Equal(2, d);
        }
    }

    [Fact] public void SyncPdu_BitsRoundTrip()
    {
        var p = new TetraSyncPdu(2, 5, 3, 7, 40, 0, 1, false, true, 222, 55, 1, 2, true);
        Assert.Equal(p, TetraSyncPdu.Parse(p.ToBits()));
    }

    // a real SCH/F block (268 type-1 bits) from the public recording: MAC-RESOURCE to the broadcast address carrying a D-NWRK-BROADCAST
    private const string RealBroadcast = "0000000010110001111111111111111111111111000001010101001010101010101010011011101111011011000001101000100000101011111111111100100010000000100010011011000100000000000010010011000000000000000100001000000000000000000000000000000000000000000000000000000000000000000000000";

    [Fact] public void NetworkBroadcast_RealBlock_GivesTheNeighbourCell()
    {
        var mac = RealBroadcast.Select(c => (byte)(c - '0')).ToArray();
        var pdu = TetraMacPdu.Parse(mac)!;
        Assert.Equal(TetraMacType.Resource, pdu.Type); Assert.Equal(16777215, pdu.Ssi); Assert.False(pdu.Encrypted);
        var nb = TetraMle.ParseNetworkBroadcast(mac, pdu, null)!;
        Assert.Equal(0x5555, nb.CellReselectParameters);
        var c = Assert.Single(nb.Neighbours);
        Assert.Equal(2, c.CellId); Assert.Equal(1101, c.MainCarrier); Assert.Equal(2, c.LocationArea);
        Assert.Equal(2010, nb.NetworkTimeUtc!.Value.Year); Assert.Equal(120, nb.LocalOffsetMinutes);
    }

    [Fact] public void NetworkBroadcast_CutBlock_DoesNotThrow()
    {
        var mac = RealBroadcast.Select(c => (byte)(c - '0')).ToArray();
        var pdu = TetraMacPdu.Parse(mac)!;
        for (var n = 40; n < 150; n += 7) { var cut = mac[..n]; TetraMle.ParseNetworkBroadcast(cut, pdu, null); }
    }

    [Fact] public void SpeechChannel_RoundTrip_WithBitErrors()
    {
        var e = TetraChannelCoding.ExtendedColourCode(228, 8889, 1);
        var a = RandomBits(137, 10); var b = RandomBits(137, 11);
        var tx = TetraSpeechChannel.Encode(a, b, e);
        Assert.Equal(432, tx.Length);
        var (ra, rb, ok, errors) = TetraSpeechChannel.Decode(tx, e);
        Assert.True(ok); Assert.Equal(0, errors); Assert.Equal(a, ra); Assert.Equal(b, rb);
        // class 0 bits are unprotected (they pass through); errors in the coded classes are corrected
        for (var i = 120; i < 432; i += 53) tx[i] ^= 1;
        var (_, _, ok2, errors2) = TetraSpeechChannel.Decode(tx, e);
        Assert.True(ok2); Assert.True(errors2 > 0);
    }

    [Fact] public void SpeechChannel_WrongColourCode_FailsTheCheck()
    {
        var tx = TetraSpeechChannel.Encode(RandomBits(137, 12), RandomBits(137, 13), TetraChannelCoding.ExtendedColourCode(1, 2, 3));
        Assert.False(TetraSpeechChannel.Decode(tx, TetraChannelCoding.ExtendedColourCode(1, 2, 4)).crcOk);
    }

    [Fact] public void SpeechDecoder_IsDeterministic_AndSilentForSilence()
    {
        var d1 = new TetraSpeechDecoder(); var d2 = new TetraSpeechDecoder(); var bits = RandomBits(137, 21);
        var a = d1.Decode(bits); var b = d2.Decode(bits);
        Assert.Equal(240, a.Length); Assert.Equal(a, b);
        var z = new TetraSpeechDecoder().Decode(new byte[137]);
        Assert.All(z, v => Assert.InRange((int)v, -8000, 8000));       // all-zero parameters give a bounded signal, no overflow explosion
    }

    [Fact] public void SpeechDecoder_IsDeterministic_AndBoundedForZeroParameters()
    {
        var d1 = new TetraSpeechDecoder(); var d2 = new TetraSpeechDecoder(); var bits = RandomBits(137, 21);
        var a = d1.Decode(bits); var b = d2.Decode(bits);
        Assert.Equal(240, a.Length); Assert.Equal(a, b);
        var z = new TetraSpeechDecoder().Decode(new byte[137]);
        Assert.All(z, v => Assert.InRange((int)v, -8000, 8000));
    }

    // a second real network (Russia, 467.9125 MHz), GopherTrunk captures under Apache-2.0 (TestData/NOTICE.txt): the receiver must find the cell without any tuning of the code
    [Theory]
    [InlineData("tetra_scbs_cc_50k.cs16", 50000, -1400)]
    [InlineData("tetra_cc_weak_144k.cs16", 144000, -900)]
    public void SecondNetwork_Recordings_AreDecoded(string file, int rate, int shiftHz)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file));
        var n = raw.Length / 4; var ii = new float[n]; var qq = new float[n];
        for (var k = 0; k < n; k++)
        {
            float a = BitConverter.ToInt16(raw, 4 * k) / 32768f, b = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f;
            var w = -2 * Math.PI * shiftHz * k / rate; var c = (float)Math.Cos(w); var s = (float)Math.Sin(w);
            ii[k] = a * c - b * s; qq[k] = a * s + b * c;
        }
        var rx = new TetraReceiver(rate, tryMirrored: false); rx.ProcessBits(Array.Empty<byte>());
        var d = new TetraDemodulator(rate); var bits = new List<byte>(); d.Process(ii, qq, bits); rx.ProcessBits(bits.ToArray());
        Assert.True(rx.SyncBlocks >= 25);
        Assert.Equal(250, rx.Sync!.Mcc); Assert.Equal(13, rx.Sync.Mnc); Assert.Equal(44, rx.Sync.ColourCode);
        Assert.Equal(1052, rx.Sysinfo!.LocationArea); Assert.Equal(467_912_500, rx.Sysinfo.DownlinkHz); Assert.False(rx.Sysinfo.AirInterfaceEncryption);
    }

    [Fact] public void RealRecording_FindsTheNetwork()
    {
        var root = AppContext.BaseDirectory; while (root != null && !File.Exists(Path.Combine(root, "SDRCrew.sln"))) root = Path.GetDirectoryName(root);
        var path = root == null ? "" : Path.Combine(root, "research_notes", "samples", "tetra", "TETRA IQ.wav");
        if (!File.Exists(path)) return;       // the recording is not part of the repository
        var raw = File.ReadAllBytes(path); var n = (raw.Length - 44) / 4; var ii = new float[n]; var qq = new float[n];
        for (var k = 0; k < n; k++) { qq[k] = BitConverter.ToInt16(raw, 44 + 4 * k) / 32768f; ii[k] = BitConverter.ToInt16(raw, 46 + 4 * k) / 32768f; }   // I/Q swapped in this file
        var d = new TetraDemodulator(BitConverter.ToInt32(raw, 24)); var bits = new List<byte>();
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); d.Process(ii.AsSpan(k, c), qq.AsSpan(k, c), bits); }
        var bd = new TetraBurstDecoder(); var sync = 0; TetraSyncPdu? first = null;
        bd.Burst += b => { if (b.Kind != TetraBurstKind.Sync) return; var pdu = TetraChannelCoding.BschDecode(b.Block1, out _); if (pdu != null) { sync++; first ??= TetraSyncPdu.Parse(pdu); } };
        bd.Feed(bits.ToArray());
        var speech = new TetraReceiver(); var slots = 0; speech.SpeechSlotReceived += (_, _) => slots++; speech.ProcessBits(bits.ToArray());
        Assert.True(slots > 400);       // a voice call in clear: 453 speech slots with correct check bits
        // the speech of that call through our ACELP decoder: this fingerprint was taken when the output was verified sample by sample (217 440 samples) against the standard's reference decoder
        var dec = new TetraSpeechDecoder(); using var pcm = new MemoryStream(); var speechRx = new TetraReceiver();
        speechRx.SpeechSlotReceived += (fa, fb) => { foreach (var fr in new[] { fa, fb }) foreach (var v in dec.Decode(fr)) { pcm.WriteByte((byte)v); pcm.WriteByte((byte)(v >> 8)); } };
        speechRx.ProcessBits(bits.ToArray());
        Assert.Equal("F35C4E3014EFE3FA72D736AC85DBB0D3A49481467E9D63E316BDC0635651B539", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pcm.ToArray())));
        Assert.True(sync > 1000); Assert.Equal(228, first!.Mcc); Assert.Equal(8889, first.Mnc); Assert.Equal(1, first.ColourCode);
    }

    [Fact] public void RealRecording_CallEvents()
    {
        var root = AppContext.BaseDirectory; while (root != null && !File.Exists(Path.Combine(root, "SDRCrew.sln"))) root = Path.GetDirectoryName(root);
        var path = root == null ? "" : Path.Combine(root, "research_notes", "samples", "tetra", "TETRA IQ.wav");
        if (!File.Exists(path)) return;
        var raw = File.ReadAllBytes(path); var n = (raw.Length - 44) / 4; var ii = new float[n]; var qq = new float[n];
        for (var k = 0; k < n; k++) { qq[k] = BitConverter.ToInt16(raw, 44 + 4 * k) / 32768f; ii[k] = BitConverter.ToInt16(raw, 46 + 4 * k) / 32768f; }
        var d = new TetraDemodulator(BitConverter.ToInt32(raw, 24)); var bits = new List<byte>();
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); d.Process(ii.AsSpan(k, c), qq.AsSpan(k, c), bits); }
        var rx = new TetraReceiver(); var ev = new List<TetraCallEvent>(); var ssis = new SortedSet<long>();
        rx.CallEventReceived += e => ev.Add(e); rx.MacPduReceived += (p, _) => { if (p.Type == TetraMacType.Resource && !p.NullPdu) ssis.Add(p.Ssi); };
        rx.ProcessBits(bits.ToArray());
        // the call in clear of that recording: floor granted (call 113) to radio 100702, addressed to 100601; both addresses are also seen as MAC addresses
        Assert.NotEmpty(ev); Assert.All(ev, e => { Assert.Equal("tx-granted", e.Kind); Assert.Equal(113, e.CallId); Assert.Equal(100702, e.CallingSsi); Assert.Equal(100601, e.AddressedSsi); });
        Assert.Contains(100702L, ssis); Assert.Contains(100601L, ssis);
    }

    [Fact] public void Scan_confirmation_reads_the_cells_encryption_from_a_window_as_short_as_the_scan_one()
    {
        // the control carrier of a cell without air interface encryption, cut into windows of 1,2 s as the carrier scan captures them
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "tetra_cc_weak_144k.cs16"));
        var n = raw.Length / 8; const int window = 86400;
        int found = 0, read = 0;
        for (var start = 0; start + window <= n; start += window / 2)
        {
            var bi = new float[window]; var bq = new float[window];
            for (var k = 0; k < window; k++)
            {
                var o = 8 * (start + k);
                bi[k] = (BitConverter.ToInt16(raw, o) + BitConverter.ToInt16(raw, o + 4)) / 65536f;
                bq[k] = (BitConverter.ToInt16(raw, o + 2) + BitConverter.ToInt16(raw, o + 6)) / 65536f;
            }
            if (TetraAcquire.FindShift(bi, bq, out _, out _, out var air) == null) continue;
            found++;
            if (air != null) { read++; Assert.False(air.Value); }
        }
        Console.WriteLine($"## windows with the carrier: {found}, with the encryption read: {read}");
        Assert.True(found > 0 && read * 2 >= found, $"carrier found in {found} windows, encryption read in {read}");
    }

    [Fact] public void Scan_confirmation_versus_carrier_offset()
    {
        if (Environment.GetEnvironmentVariable("TETRA_SCAN") != "1") return;
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "tetra_cc_weak_144k.cs16"));
        var n = raw.Length / 4 / 2; var bi0 = new float[n]; var bq0 = new float[n];
        for (var k = 0; k < n; k++)
        {
            float a0 = BitConverter.ToInt16(raw, 8 * k) / 32768f, b0 = BitConverter.ToInt16(raw, 8 * k + 2) / 32768f, a1 = BitConverter.ToInt16(raw, 8 * k + 4) / 32768f, b1 = BitConverter.ToInt16(raw, 8 * k + 6) / 32768f;
            bi0[k] = (a0 + a1) / 2; bq0[k] = (b0 + b1) / 2;
        }
        var line = "";
        foreach (var off in new[] { 0.0, 2000, 4000, 6000, 8000, 10000, 12000, 15000, -2000, -4000, -6000, -8000, -10000, -12000, -15000 })
        {
            var bi = new float[n]; var bq = new float[n];
            for (var k = 0; k < n; k++) { var w = 2 * Math.PI * off * k / 72000; var c = (float)Math.Cos(w); var s = (float)Math.Sin(w); bi[k] = bi0[k] * c - bq0[k] * s; bq[k] = bi0[k] * s + bq0[k] * c; }
            var sh = TetraAcquire.FindShift(bi, bq, out _, out var blocks, out var air); var estOff = TetraAcquire.EstimateOffsetHz(bi, bq);
            line += $" [{off:+0;-0}: {(sh == null ? "no" : "yes " + blocks)}, estimate {estOff}]";
        }
        Console.WriteLine("## scan confirmation by offset:" + line);
    }

    [Fact] public async Task Live_scan_with_the_dongle()
    {
        var range = Environment.GetEnvironmentVariable("TETRA_LIVE"); if (string.IsNullOrEmpty(range)) return;     // "380:400"
        var p = range.Split(':'); long lo = (long)(double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture) * 1e6), hi = (long)(double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture) * 1e6);
        var list = await SDRCrew.Web.Services.Tetra.TetraScanner.ScanAsync(0, lo, hi, 400, l => Console.WriteLine("SCAN " + l), CancellationToken.None, 0);
        Console.WriteLine("SCAN result: " + string.Join(", ", list.Select(c => $"{c.FrequencyHz / 1e6:0.0000} MHz ({c.LevelDb:0} dB)")));
    }

    // Records the dongle (as the SDR tab does for HF: direct sampling Q branch) into an IQ wav in the user's recordings folder, and an 8 kHz USB audio wav next to it.
    [Fact] public async Task Capture_hf_to_files()
    {
        var spec = Environment.GetEnvironmentVariable("CAPTURE"); if (string.IsNullOrEmpty(spec)) return;     // "5235200:90"
        var p = spec.Split(':'); var dial = long.Parse(p[0]); var seconds = int.Parse(p[1]); const int rate = 256000;
        var port = await SDRCrew.Web.Services.RtlTcpHub.Instance.EnsureAsync(0);
        using var client = new System.Net.Sockets.TcpClient(); await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var stream = client.GetStream();
        void Send(byte c, uint v) { stream.Write(new byte[] { c, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }, 0, 5); }
        Send(0x09, 2); Send(0x02, rate); Send(0x03, 1); Send(0x04, 0); Send(0x05, 77); Send(0x08, 0); Send(0x01, (uint)dial);
        await Task.Delay(500);
        var rec = new SDRCrew.Web.Services.IqRecorder(); var path = rec.Start(SDRCrew.Web.Services.IqRecorder.DefaultFolder, dial, rate);
        var total = rate * 2 * seconds; var all = new byte[total]; var got = 0; var buf = new byte[65536];
        while (got < total)
        {
            var n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, total - got)));
            if (n <= 0) break;
            Buffer.BlockCopy(buf, 0, all, got, n); rec.Write(buf, n); got += n;
        }
        rec.Stop(); Console.WriteLine($"CAPTURE iq file {path}, {got} bytes");
        // USB audio at 8 kHz: complex low-pass and decimate by 32, then keep only the positive 250..3200 Hz and take the real part
        var ns = got / 2; var ci = new float[ns]; var cq = new float[ns];
        for (var k = 0; k < ns; k++) { ci[k] = (all[2 * k] - 127.5f) / 127.5f; cq[k] = (all[2 * k + 1] - 127.5f) / 127.5f; }
        const int dec = 32; const int taps = 513; var h = new float[taps]; double cut = 3800.0 / rate;
        for (var k = 0; k < taps; k++) { var x = k - (taps - 1) / 2.0; var v = x == 0 ? 2 * cut : Math.Sin(2 * Math.PI * cut * x) / (Math.PI * x); h[k] = (float)(v * (0.42 - 0.5 * Math.Cos(2 * Math.PI * k / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * k / (taps - 1)))); }
        var no = (ns - taps) / dec; var xi = new float[no]; var xq = new float[no];
        for (var o = 0; o < no; o++) { double a = 0, b = 0; var b0 = o * dec; for (var k = 0; k < taps; k++) { a += ci[b0 + k] * h[k]; b += cq[b0 + k] * h[k]; } xi[o] = (float)a; xq[o] = (float)b; }
        const int bt = 161; var bi = new float[bt]; var bq = new float[bt]; double lo = 250.0 / 8000, hi = 3200.0 / 8000;
        for (var k = 0; k < bt; k++) { var x = k - (bt - 1) / 2.0; var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * k / (bt - 1)) + 0.08 * Math.Cos(4 * Math.PI * k / (bt - 1)); double lp(double c) => x == 0 ? 2 * c : Math.Sin(2 * Math.PI * c * x) / (Math.PI * x); var v = (lp(hi) - lp(lo)) / 2 * w; var ph = 2 * Math.PI * ((lo + hi) / 2) * x; bi[k] = (float)(v * Math.Cos(ph)); bq[k] = (float)(v * Math.Sin(ph)); }
        var na = no - bt; var audio = new short[na]; var au = new float[na]; float peak = 1e-9f;
        for (var o = 0; o < na; o++) { double re = 0; for (var k = 0; k < bt; k++) re += xi[o + k] * bi[k] - xq[o + k] * bq[k]; au[o] = (float)(2 * re); peak = Math.Max(peak, Math.Abs(au[o])); }
        for (var o = 0; o < na; o++) audio[o] = (short)(au[o] / peak * 16000);
        var wavPath = System.IO.Path.ChangeExtension(path, null) + "_USB8k.wav";
        using (var fs = new System.IO.FileStream(wavPath, System.IO.FileMode.Create)) using (var w2 = new System.IO.BinaryWriter(fs))
        {
            w2.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w2.Write(36 + na * 2); w2.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); w2.Write(16); w2.Write((short)1); w2.Write((short)1); w2.Write(8000); w2.Write(16000); w2.Write((short)2); w2.Write((short)16);
            w2.Write(System.Text.Encoding.ASCII.GetBytes("data")); w2.Write(na * 2); foreach (var v in audio) w2.Write(v);
        }
        Console.WriteLine($"CAPTURE audio file {wavPath}");
    }
}
