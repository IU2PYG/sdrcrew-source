using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class ProductFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "prodfiles_" + Guid.NewGuid().ToString("N"));
    public ProductFilesTests() { Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Bzip2ReaderJoinsConcatenatedStreams()
    {
        var data = Convert.FromHexString("425a6839314159265359ec118895000001140040000244a00030cd00c3462997177245385090ec118895425a683931415926535923481355000002960020000404908020002218683004e8185dc914e142408d204d54");
        Assert.Equal("HELLO WORLD!", Encoding.ASCII.GetString(Bzip2Reader.Decompress(data)));
    }

    // ─────── Himawari HSD: 12 blocchi, dati a 16 bit non compressi ───────
    private static byte[] HsdSegment(int channel, int firstLine, int nSeg, int cols, int lines, Func<int, int, ushort> px)
    {
        var lens = new[] { 282, 50, 127, 139, 147, 259, 47, 259, 71, 259, 259, 0 };
        lens[11] = cols * lines * 2;
        var all = new byte[lens.Sum()]; var off = 0;
        for (var b = 0; b < 12; b++)
        {
            all[off] = (byte)(b + 1); all[off + 1] = (byte)(lens[b] & 0xFF); all[off + 2] = (byte)(lens[b] >> 8);
            if (b == 11) { off += lens[b]; break; }
            off += lens[b];
        }
        // il blocco dati non ha lunghezza nel campo a 16 bit se supera 65535: qui è piccolo
        int Off(int b) => lens.Take(b).Sum();
        Encoding.ASCII.GetBytes("Himawari-9").CopyTo(all, Off(0) + 6);
        BitConverter.GetBytes(60000.0 + 40587).CopyTo(all, Off(0) + 46);                       // giorno giuliano modificato
        BitConverter.GetBytes((ushort)cols).CopyTo(all, Off(1) + 5); BitConverter.GetBytes((ushort)lines).CopyTo(all, Off(1) + 7); all[Off(1) + 9] = 0;
        BitConverter.GetBytes(140.7).CopyTo(all, Off(2) + 3); BitConverter.GetBytes(20466275).CopyTo(all, Off(2) + 11); BitConverter.GetBytes(20466275).CopyTo(all, Off(2) + 15);
        BitConverter.GetBytes(2750.5f).CopyTo(all, Off(2) + 19); BitConverter.GetBytes(2750.5f).CopyTo(all, Off(2) + 23);
        BitConverter.GetBytes(42164.0).CopyTo(all, Off(2) + 27); BitConverter.GetBytes(6378.137).CopyTo(all, Off(2) + 35);
        BitConverter.GetBytes((ushort)channel).CopyTo(all, Off(4) + 3); BitConverter.GetBytes(10.4).CopyTo(all, Off(4) + 5); all[Off(4) + 13] = 14;
        BitConverter.GetBytes(0.004).CopyTo(all, Off(4) + 19); BitConverter.GetBytes(-1.5).CopyTo(all, Off(4) + 27);
        all[Off(6) + 3] = (byte)nSeg; all[Off(6) + 4] = 1; BitConverter.GetBytes((ushort)firstLine).CopyTo(all, Off(6) + 5);
        for (var y = 0; y < lines; y++) for (var x = 0; x < cols; x++) BitConverter.GetBytes(px(x, y)).CopyTo(all, Off(11) + (y * cols + x) * 2);
        return all;
    }

    [Fact]
    public void AhiHsdAssemblesSegmentsAndWritesCalibratedPictures()
    {
        const int cols = 8, lines = 4;
        File.WriteAllBytes(Path.Combine(_dir, "HS_H09_20250601_0300_B13_FLDK_R20_S0110.DAT"), HsdSegment(13, 1, 2, cols, lines, (x, y) => (ushort)(2000 + x * 100 + y)));
        File.WriteAllBytes(Path.Combine(_dir, "HS_H09_20250601_0300_B13_FLDK_R20_S0210.DAT"), HsdSegment(13, 5, 2, cols, lines, (x, y) => (ushort)(3000 + x)));
        var path = Path.Combine(_dir, "HS_H09_20250601_0300_B13_FLDK_R20_S0110.DAT");
        Assert.True(AhiHsd.Looks(path)); Assert.True(ProductFiles.Looks(path));
        var ch = new Dictionary<int, AhiHsd.Channel>();
        foreach (var f in AhiHsd.Siblings(path)) Assert.True(AhiHsd.Ingest(File.ReadAllBytes(f), ch, out var err), err);
        Assert.Equal(2, AhiHsd.Siblings(path).Count);
        var c = ch[13];
        Assert.Equal(cols, c.Width); Assert.Equal(lines * 2, c.Height); Assert.Equal(2, c.SegmentsSeen.Count);
        Assert.Equal((ushort)(2501 << 2), c.Pixels[1 * cols + 5]);                 // 14 bit portati a 16
        Assert.Equal((ushort)(3003 << 2), c.Pixels[(lines + 2) * cols + 3]);       // secondo segmento
        var files = ProductFiles.Process(path, Path.Combine(_dir, "out"));
        Assert.Contains(files, f => f.EndsWith("ahi_ch13_16bit.png"));
        Assert.Contains(files, f => f.EndsWith("ahi_ch13_calibrato.png"));
        Assert.True(File.Exists(Path.Combine(_dir, "out", "ahi_info.json")));
        // radianza spettrale → temperatura di brillanza plausibile
        var t = AhiHsd.BrightnessTemperature(AhiHsd.Radiance(c, c.Pixels[1 * cols + 5]), c.Wavenumber);
        Assert.InRange(t, 150, 400);
    }

    [Fact]
    public void AhiHsdRejectsGarbage()
    {
        var ch = new Dictionary<int, AhiHsd.Channel>();
        Assert.False(AhiHsd.Ingest(new byte[500], ch, out _));
        Assert.False(AhiHsd.Ingest(new byte[] { 0x42, 0x5a, 0x68, 0x39, 1, 2, 3 }, ch, out _));
    }

    // ─────── MetOp AVHRR nativo ───────
    private static byte[] EpsRecord(int cls, int sub, int size, double startSeconds2000)
    {
        var r = new byte[size]; r[0] = (byte)cls; r[2] = (byte)sub;
        r[4] = (byte)(size >> 24); r[5] = (byte)(size >> 16); r[6] = (byte)(size >> 8); r[7] = (byte)size;
        var days = (int)(startSeconds2000 / 86400); var ms = (uint)((startSeconds2000 - days * 86400.0) * 1000);
        r[8] = (byte)(days >> 8); r[9] = (byte)days; r[10] = (byte)(ms >> 24); r[11] = (byte)(ms >> 16); r[12] = (byte)(ms >> 8); r[13] = (byte)ms;
        return r;
    }

    [Fact]
    public void MetopNatAvhrrBuildsChannelPictures()
    {
        const int w = 6;
        var ms = new MemoryStream();
        var mphr = EpsRecord(1, 0, 3000, 0); Encoding.ASCII.GetBytes("M01").CopyTo(mphr, 20 + 664 - 20 + 32); ms.Write(mphr);
        for (var line = 0; line < 3; line++)
        {
            var r = EpsRecord(8, 0, 26700, 1000 + line); r[22] = 0; r[23] = w; r[26580 + 1] = 0;   // 3b
            for (var c = 0; c < 5; c++) for (var i = 0; i < w; i++) { var v = (short)(c * 1000 + i * 10 + line - 32768 + 32768 - 32768 + 3000); r[24 + (c * w + i) * 2] = (byte)(v >> 8); r[24 + (c * w + i) * 2 + 1] = (byte)v; }
            ms.Write(r);
        }
        var path = Path.Combine(_dir, "AVHR_xxx_1B_M01_20250601030000Z_20250601030100Z_N_O_20250601031000Z.nat");
        File.WriteAllBytes(path, ms.ToArray());
        Assert.True(MetopNat.Looks(path));
        var files = MetopNat.Process(path, Path.Combine(_dir, "metop"));
        Assert.Contains(files, f => f.EndsWith("avhrr_1_16bit.png")); Assert.Contains(files, f => f.EndsWith("avhrr_3b_16bit.png")); Assert.Contains(files, f => f.EndsWith("avhrr_5_16bit.png"));
        Assert.DoesNotContain(files, f => f.Contains("avhrr_3a"));       // il canale 3a non c'era
    }

    // ─────── MSG SEVIRI nativo (due canali, nessun HRV) ───────
    private static void PutLine(byte[] d, int off, string text) => Encoding.ASCII.GetBytes(text).CopyTo(d, off);

    [Fact]
    public void SeviriNatReadsLinesAndCalibratesThermalChannels()
    {
        const int visX = 8, visY = 3;
        var header = new byte[60000]; var trailer = new byte[400];
        const int hdrPos = 6000, trlPos = 40000;
        var file = new byte[200000];
        PutLine(file, 0, "FormatName                  : NATIVE");
        file[79] = 0;
        PutLine(file, 604, "15_HEADER   : 0 " + hdrPos.ToString().PadLeft(6, '0')); PutLine(file, 650, "");
        PutLine(file, 666, "15_DATA     : 0 100000"); PutLine(file, 728, "TRAILER     : 0 " + trlPos.ToString().PadLeft(6, '0'));
        // le righe 8, 9, 10 del file sono scritte come «nome : intero posizione»: SatDump legge il secondo numero
        PutLine(file, 604, "Header                      : 1 " + hdrPos);
        file[650] = 0; PutLine(file, 666, "Data                        : 1 100000"); file[712] = 0; PutLine(file, 728, "Trailer                     : 1 " + trlPos); file[774] = 0;
        PutLine(file, 2154 + (13 - 11) * 80, "ASTI                        : MSG3");
        PutLine(file, 2154 + (14 - 11) * 80, "LLOS                        : 0.0");
        PutLine(file, 2154 + (39 - 11) * 80, "Selected                    : ---XX---X---".Replace("---XX---X---", "XXX---------"));
        PutLine(file, 2154 + (44 - 11) * 80, $"NumberLinesVISIR            : {visY}");
        PutLine(file, 2154 + (45 - 11) * 80, $"NumberColumnsVISIR          : {visX}");
        PutLine(file, 2154 + (46 - 11) * 80, "NumberLinesHRV              : 0");
        PutLine(file, 2154 + (47 - 11) * 80, "NumberColumnsHRV            : 0");
        // calibrazione: pendenza 0.01 e offset -1 per ogni canale
        var hoffset = 1 + 60134 + 700 + 326058 + 101 + 72;
        Assert.True(38 + hdrPos + hoffset + 192 < file.Length + 400000);
        Array.Resize(ref file, 38 + hdrPos + hoffset + 192 + 1000);
        // posizioni dei dati: datapos (100000) deve stare nel file
        Array.Resize(ref file, Math.Max(file.Length, 100000 + visY * 3 * (38 + 27 + 10) + 100));
        // la coda sta a 38 + trailerpos
        Array.Resize(ref file, Math.Max(file.Length, 38 + trlPos + 400));
        for (var i = 0; i < 12; i++)
        {
            var s = BitConverter.GetBytes(0.01).Reverse().ToArray(); var o = BitConverter.GetBytes(-1.0).Reverse().ToArray();
            s.CopyTo(file, 38 + hdrPos + hoffset + (i * 2) * 8); o.CopyTo(file, 38 + hdrPos + hoffset + (i * 2 + 1) * 8);
        }
        var p = 100000;
        for (var line = 0; line < visY; line++)
            for (var c = 0; c < 3; c++)
            {
                var len = 15 + 27 + 10;
                file[p + 18] = (byte)(len >> 24); file[p + 19] = (byte)(len >> 16); file[p + 20] = (byte)(len >> 8); file[p + 21] = (byte)len;
                for (var i = 0; i < 8; i += 4)
                {
                    // quattro pixel a 10 bit in cinque byte
                    var v = new[] { 300 + c * 100 + i, 301 + c * 100 + i, 302 + c * 100 + i, 303 + c * 100 + i }; var q = p + 38 + 27 + i / 4 * 5;
                    file[q] = (byte)(v[0] >> 2); file[q + 1] = (byte)(((v[0] & 3) << 6) | (v[1] >> 4)); file[q + 2] = (byte)(((v[1] & 15) << 4) | (v[2] >> 6)); file[q + 3] = (byte)(((v[2] & 63) << 2) | (v[3] >> 8)); file[q + 4] = (byte)v[3];
                }
                p += 38 + 27 + 10;
            }
        var path = Path.Combine(_dir, "MSG3-SEVI-MSG15-0100-NA-20250601030000.000000000Z-NA.nat");
        File.WriteAllBytes(path, file);
        Assert.True(SeviriNat.Looks(path));
        var written = new List<string>(); var log = new List<string>();
        var files = SeviriNat.Process(path, Path.Combine(_dir, "sev"), m => log.Add(m));
        Assert.Contains(files, f => f.EndsWith("seviri_ch01_16bit.png"));
        Assert.Contains(files, f => f.EndsWith("seviri_ch02_16bit.png"));
        Assert.Contains(files, f => f.EndsWith("seviri_ch03_16bit.png"));
        Assert.DoesNotContain(files, f => f.Contains("ch04"));
        Assert.Contains(log, m => m.Contains("3 canali"));
    }

    // ─────── HDF5: file scritti con lo stesso lettore (FengYun-4 AGRI e GPM GMI) ───────
    [Fact]
    public void Hdf5ProductsAreRecognisedAndRead()
    {
        var agri = Path.Combine(_dir, "FY4A-_AGRI--_N_DISK_1047E_L1-_FDI-_MULT_NOM_20250601030000_20250601031459_4000M_V0001.HDF");
        var ch = new ushort[16, 20]; for (var y = 0; y < 16; y++) for (var x = 0; x < 20; x++) ch[y, x] = (ushort)(100 + x + y);
        var f = new PureHDF.H5File { ["NOMChannel01"] = ch, ["NOMChannel02"] = ch };
        f.Write(agri);
        Assert.Equal(GeoProducts.Kind.Agri, GeoProducts.Detect(agri)); Assert.True(ProductFiles.Looks(agri));
        var files = ProductFiles.Process(agri, Path.Combine(_dir, "agri"));
        Assert.Contains(files, p => p.EndsWith("agri_ch01_16bit.png")); Assert.Contains(files, p => p.EndsWith("agri_ch02.png"));

        var gmi = Path.Combine(_dir, "gmi.HDF5");
        var tb = new float[10, 221, 9]; for (var y = 0; y < 10; y++) for (var x = 0; x < 221; x++) for (var c = 0; c < 9; c++) tb[y, x, c] = 150 + c * 10 + x * 0.1f;
        var g = new PureHDF.H5File { ["S1"] = new PureHDF.H5Group { ["Tb"] = tb } };
        g.Write(gmi);
        Assert.Equal(GeoProducts.Kind.Gmi, GeoProducts.Detect(gmi));
        var gf = ProductFiles.Process(gmi, Path.Combine(_dir, "gmi"));
        Assert.Equal(9, gf.Count(p => p.EndsWith("_16bit.png")));
    }

    [Fact]
    public void UnknownFilesAreNotProducts()
    {
        var p = Path.Combine(_dir, "something.nc"); File.WriteAllBytes(p, new byte[2000]);
        Assert.False(ProductFiles.Looks(p));
        Assert.False(ProductFiles.Looks(Path.Combine(_dir, "missing.nat")));
    }
}
