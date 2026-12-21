using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite;

/// <summary>
/// PROBA-V VEGETATION in banda X: ogni pacchetto della virtual channel 4 porta un segmento di
/// 352 x 128 pixel compresso con il BPE (CCSDS 122.0-B). Il formato dei pacchetti e la
/// composizione in immagine seguono il lettore VEGETATION-X di SatDump; la decompressione è
/// il decodificatore <see cref="BpeDecoder"/>, confrontato byte per byte con la libreria di riferimento.
/// Non esistono registrazioni vere di PROBA-V in banda X (il satellite ha chiuso nel 2020): il
/// lettore è provato solo con segmenti compressi dal codificatore di riferimento.
/// </summary>
internal static class ProbaVegetationX
{
    // camera 1..3, canali 1..6 (stessi APID del flusso non compresso in banda S)
    private static readonly int[][] Apids =
    {
        new[] { 289, 273, 321, 281, 297, 329 },
        new[] { 290, 274, 322, 282, 298, 330 },
        new[] { 292, 276, 324, 284, 300, 332 },
    };

    public const int SegW = 352;
    public const int SegH = 128;

    /// <summary>Un segmento decodificato: pixel a 16 bit già scalati come in SatDump (valore a 12 bit per 16).</summary>
    private sealed record Segment(ushort[] Pixels, int W, int H);

    /// <summary>
    /// Decodifica un singolo pacchetto (intestazione di 6 byte + dati) e restituisce
    /// (contatore di riga, indice del segmento in orizzontale, segmento) oppure null.
    /// </summary>
    private static (int line, int x, Segment seg)? DecodePacket(byte[] pk, int segsX, int segW, int segH)
    {
        var payloadLen = pk.Length - 6;
        if (payloadLen < 100) return null;
        var line = (pk[6] << 23) | (pk[7] << 15) | (pk[8] << 7) | (pk[9] >> 1);
        var x = pk[12] >> 4;
        if (x > segsX - 1) return null;
        BpeImage img;
        try
        {
            // un segmento di 352 x 128 pixel ha 704 blocchi: oltre il limite il flusso è certamente un altro
            img = BpeDecoder.Decode(pk, 6 + 18, payloadLen - 18, (uint)(segW / 8 * (segH / 8) * 4));
        }
        catch (Exception)
        {
            return null;
        }
        if (img.Width != segW || img.Height != segH) return null;
        var px = new ushort[img.Pixels.Length];
        for (var i = 0; i < px.Length; i++)
        {
            var v = img.Pixels[i];
            if (img.Depth <= 8 && img.Depth != 0) v *= 257;
            px[i] = unchecked((ushort)(v << 4));
        }
        return (line, x, new Segment(px, img.Width, img.Height));
    }

    /// <summary>Pacchetti di una camera/canale → immagine a 16 bit; <paramref name="lines"/> è l'insieme delle righe del gruppo.</summary>
    private static ushort[] Compose(Dictionary<int, Segment?[]> segs, IReadOnlyList<int> lines, int segsX, int segW, int segH)
    {
        var w = segW * segsX;
        var h = segH * lines.Count;
        var img = new ushort[w * h];
        for (var li = 0; li < lines.Count; li++)
        {
            if (!segs.TryGetValue(lines[li], out var row)) continue;
            for (var c = 0; c < segsX; c++)
            {
                var s = row[c];
                if (s == null) continue;
                for (var y = 0; y < s.H; y++)
                    Array.Copy(s.Pixels, y * s.W, img, (li * segH + y) * w + c * segW, s.W);
            }
        }
        return img;
    }

    /// <summary>
    /// Ricostruisce le immagini VEGETATION-X dai pacchetti della virtual channel 4
    /// (file vc4_apidN.bin scritti da <see cref="CcsdsDump"/>). Restituisce i file PNG scritti.
    /// </summary>
    public static IReadOnlyList<string> Decode(string packetDir, string outDir, Action<string>? log = null,
        int segW = SegW, int segH = SegH, int wideSegs = 15, int narrowSegs = 3)
    {
        var result = new List<string>();
        var perCamera = new List<(int cam, int ch, Dictionary<int, Segment?[]> segs)>();
        for (var cam = 0; cam < 3; cam++)
            for (var ch = 0; ch < 6; ch++)
            {
                var file = Path.Combine(packetDir, $"vc4_apid{Apids[cam][ch]}.bin");
                if (!File.Exists(file)) continue;
                var segsX = ch < 3 ? wideSegs : narrowSegs;
                var segs = new Dictionary<int, Segment?[]>();
                var decoded = 0;
                foreach (var pk in ProbaVSband.ReadPacketFile(file))
                {
                    var d = DecodePacket(pk, segsX, segW, segH);
                    if (d == null) continue;
                    if (!segs.TryGetValue(d.Value.line, out var row)) segs[d.Value.line] = row = new Segment?[15];
                    row[d.Value.x] = d.Value.seg;
                    decoded++;
                }
                if (decoded > 0) perCamera.Add((cam, ch, segs));
            }
        if (perCamera.Count == 0) return result;

        Directory.CreateDirectory(outDir);
        foreach (var grp in perCamera.GroupBy(p => (p.cam, wide: p.ch < 3)))
        {
            // le tre bande di una camera condividono le stesse righe: dove una manca, resta nera
            var lines = grp.SelectMany(g => g.segs.Keys).Distinct().OrderBy(l => l).ToList();
            var segsX = grp.Key.wide ? wideSegs : narrowSegs;
            foreach (var (cam, ch, segs) in grp)
            {
                var img = Compose(segs, lines, segsX, segW, segH);
                var w = segW * segsX;
                var h = segH * lines.Count;
                var name = $"probav_x_cam{cam + 1}_ch{ch + 1}";
                var p16 = Path.Combine(outDir, name + "_16bit.png");
                PngWriter.Save16(p16, img, w, h, 1);
                result.Add(p16);
                // anteprima a 8 bit con scala fra 1° e 99° percentile dei pixel non nulli
                var vals = img.Where(v => v != 0).ToArray();
                if (vals.Length > 0)
                {
                    Array.Sort(vals);
                    double lo = vals[(int)(vals.Length * 0.01)], hi = vals[(int)Math.Min(vals.Length - 1, vals.Length * 0.99)];
                    if (hi - lo < 16) hi = lo + 16;
                    var b = new byte[img.Length];
                    for (var i = 0; i < b.Length; i++)
                        b[i] = img[i] == 0 ? (byte)0 : (byte)Math.Clamp((img[i] - lo) * 255 / (hi - lo), 0, 255);
                    var p8 = Path.Combine(outDir, name + ".png");
                    PngWriter.Save(p8, b, w, h, 1);
                    result.Add(p8);
                }
                log?.Invoke($"PROBA-V VEGETATION-X cam {cam + 1} ch {ch + 1}: {lines.Count} x {segs.Values.Sum(r => r.Count(s => s != null))}");
            }
        }
        return result;
    }
}
