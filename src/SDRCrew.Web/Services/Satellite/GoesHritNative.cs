using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GOES-R HRIT (927 kbaud BPSK, CCSDS concatenated FEC) from a recording of any length, read in short segments: the code convention is found on the
    /// first segment that gives frames, VCDUs are de-duplicated by (virtual channel, counter), assembled into LRIT files; images (Rice or JPEG 2000) become PNGs.
    /// </summary>
    public static class GoesHritNative
    {
        public sealed record Result(int Vcdus, int Files, int FilesBroken, IReadOnlyList<string> Images, IReadOnlyList<string> Others);

        public static Result DecodeCu8(string path, double fs, string outDir, double baud = 927_000, double segSec = 8, Action<string>? progress = null, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            using var f = File.OpenRead(path); var total = f.Length / 2; var segN = (int)(segSec * fs); var overlap = (int)(0.5 * fs);
            var frames = new List<(long key, byte[] data)>(); var seen = new HashSet<(int, int)>();
            CcsdsConcatDecoder? dec = null; int[]? cases = null;
            for (var s = 0; ; s++)
            {
                var start = (long)s * (segN - overlap); if (start >= total - 100_000) break;
                var n = (int)Math.Min(segN, total - start); var raw = new byte[n * 2]; f.Position = start * 2; n = f.Read(raw, 0, raw.Length) / 2;
                var i = new float[n]; var q = new float[n];
                for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                var carrier = BpskIq.FindCarrier(i, q, (int)fs, n / 8, Math.Min(1 << 20, n / 2));
                var soft = BpskIq.Demodulate(i, q, (int)fs, baud, carrier);
                const int Chunk = 1_000_000, Overlap = 40_000;
                if (dec == null)
                {
                    foreach (var dual in new[] { false, true })
                    foreach (var post in new[] { false, true })
                    {
                        var d = new CcsdsConcatDecoder { Depth = 4, DualBasis = dual, PostDifferential = post };
                        var r = d.Decode(soft.Take(Chunk).ToList());
                        if (r.Count > 0) { dec = d; cases = new[] { r[0].Case }; log?.Invoke($"HRIT: codice trovato (base {(dual ? "duale" : "convenzionale")}, NRZ-M dopo Viterbi {post})"); goto found; }
                    }
                    progress?.Invoke($"HRIT: segmento {s}, nessun frame");
                    continue;
                }
            found:
                dec!.Cases = cases;
                for (var st = 0; st < soft.Length; st += Chunk - Overlap)
                {
                    var len = Math.Min(Chunk, soft.Length - st); if (len < 40_000) break;
                    foreach (var fr in dec.Decode(soft.Skip(st).Take(len).ToList()))
                    {
                        var vc = fr.Data[1] & 0x3F; var cnt = (fr.Data[2] << 16) | (fr.Data[3] << 8) | fr.Data[4];
                        if (seen.Add((vc, cnt))) frames.Add((start * 2 + st * 2L + fr.BitPosition * 2L, fr.Data));
                    }
                }
                progress?.Invoke($"HRIT {100.0 * f.Position / Math.Max(1, f.Length):0}%, {frames.Count} VCDU");
            }
            return Assemble(frames.OrderBy(x => x.key).Select(x => x.data), outDir, log);
        }

        /// <summary>The VCDUs of a file of 1024-byte CADUs (sync marker, frame, check symbols).</summary>
        public static IEnumerable<byte[]> CaduFile(string path)
        {
            using var fs = File.OpenRead(path); var buf = new byte[1024];
            while (fs.ReadAtLeast(buf, 1024, false) == 1024)
                if (buf[0] == 0x1A && buf[1] == 0xCF && buf[2] == 0xFC && buf[3] == 0x1D) yield return buf.AsSpan(4, 892).ToArray();
        }

        /// <summary>True when the first frames carry wavelet-compressed image segments (Elektro-L, Meteosat HRIT).</summary>
        public static bool LooksLikeWaveletCadu(string path, int probeFrames = 8000)
        {
            var asm = new HritAssembler(); var found = false;
            asm.OnFile = f => found |= f.ImageStructure is { Compression: 1 } && EumetsatWavelet.IsWavelet(f.Data);
            foreach (var v in CaduFile(path).Take(probeFrames)) { asm.PushVcdu(v); if (found) break; }
            return found;
        }

        /// <summary>VCDUs in time order to LRIT files (written as .lrit) and pictures (Rice-coded lines or JPEG 2000).</summary>
        public static Result Assemble(IEnumerable<byte[]> vcdus, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            var asm = new HritAssembler(); var packets = new Dictionary<(int, int), List<byte[]>>();
            var images = new List<string>(); var others = new List<string>(); var nfile = 0;
            var discs = new SortedDictionary<string, (int Width, int Lines, int First, int Last, int Bits, int Channel, Dictionary<int, ushort[]> Segments)>(StringComparer.Ordinal);
            XritCalibration[]? elektro = null;
            var places = new Dictionary<string, GeoRef>();
            asm.OnPacketData = (vc, apid, fl, seq, d) =>
            {
                if (fl == 1 || fl == 3 || !packets.ContainsKey((vc, apid))) packets[(vc, apid)] = new List<byte[]>();
                packets[(vc, apid)].Add(d);
            };
            asm.OnFile = file =>
            {
                nfile++;
                var st = file.ImageStructure; var pk = packets.TryGetValue((file.VcId, file.Apid), out var pl) ? pl : new List<byte[]>();
                var name = string.IsNullOrEmpty(file.Name) ? $"file{nfile}" : file.Name.Replace('/', '_').Replace('\\', '_').Replace(':', '_');
                var lrit = Path.Combine(outDir, $"{nfile:000}_{name}.lrit"); File.WriteAllBytes(lrit, file.Bytes); others.Add(lrit);
                if (name.Contains("PRO") && XritCalibration.ElektroTables(file.Data) is { } tables) { elektro = tables; log?.Invoke($"HRIT: tabella di calibrazione MSU-GS da {name}"); }
                var table = file.Headers.TryGetValue(3, out var fn) ? XritCalibration.Parse(System.Text.Encoding.Latin1.GetString(fn)) : null;
                // the position of a geostationary picture, from the navigation and time headers
                var navigation = file.Headers.GetValueOrDefault(2);
                var taken = file.Headers.TryGetValue(5, out var stamp) ? GeoRef.XritTime(stamp) : null;
                void Place(int width, int height) { if (navigation != null) GeoRef.FromXritNavigation(navigation, width, height, taken)?.Save(outDir, $"{nfile:000}_{name}"); }
                if (st != null && st.Value.Compression == 1 && EumetsatWavelet.IsWavelet(file.Data))
                {   // Elektro-L / Meteosat: the channel is sent in wavelet-compressed slices, put together below
                    var s = st.Value; var samples = EumetsatWavelet.Decode(file.Data, s.Columns, s.Lines, s.Bits);
                    if (samples is null) { log?.Invoke($"HRIT: segmento wavelet non leggibile: {name}"); return; }
                    int seq = 1, first = 1, last = 1, channel = -1;
                    if (file.Headers.TryGetValue(128, out var h) && h.Length >= 9) { channel = h[2]; seq = (h[3] << 8) | h[4]; first = (h[5] << 8) | h[6]; last = (h[7] << 8) | h[8]; }
                    var parts = name.Split('-'); var key = parts.Length >= 7 ? $"{parts[4].Trim('_')}_{parts[6].Trim('_')}" : name;
                    if (!discs.TryGetValue(key, out var disc)) discs[key] = disc = (s.Columns, s.Lines, first, Math.Clamp(last, first, first + 63), s.Bits, channel, new Dictionary<int, ushort[]>());
                    if (s.Columns == disc.Width && s.Lines == disc.Lines) disc.Segments[seq] = samples;
                    if (navigation != null && !places.ContainsKey(key) && GeoRef.FromXritNavigation(navigation, disc.Width, disc.Lines * (disc.Last - disc.First + 1), taken) is { Geos: { } g } place)
                    {
                        // a segment may state its own line offset or the one of the whole disc: the latter is near the middle of the disc
                        if (Math.Abs(g.Loff - place.Height / 2.0) > s.Lines / 2.0) place.Geos = g with { Loff = g.Loff + (seq - disc.First) * s.Lines };
                        places[key] = place;
                    }
                }
                else if (st != null && st.Value.Compression == 1 && pk.Count > 2)
                {
                    var cols = st.Value.Columns; var rows = new List<byte[]>();
                    for (var k = 1; k < pk.Count; k++) rows.Add(HritAssembler.LritFile.DecodeRiceLine(pk[k], cols));
                    var img = new byte[rows.Count * cols]; for (var r = 0; r < rows.Count; r++) Array.Copy(rows[r], 0, img, r * cols, cols);
                    var png = Path.Combine(outDir, $"{nfile:000}_{name}.png"); PngWriter.Save(png, img, cols, rows.Count, 1); images.Add(png);
                    table?.Save(outDir, $"{nfile:000}_{name}", Array.ConvertAll(img, b => (int)b), cols, rows.Count, 255, images);
                    Place(cols, rows.Count);
                }
                else if (file.DecodeJpeg2000() is { } j2k && j2k.Data.Length > 0)
                {
                    log?.Invoke($"HRIT: immagine JPEG 2000 {j2k.Width}x{j2k.Height}, {j2k.BitDepth} bit in {name}");
                    var comp = j2k.Data[0]; var px = new byte[j2k.Width * j2k.Height]; var shift = Math.Max(0, j2k.BitDepth - 8); var off = j2k.Signed ? 1 << (j2k.BitDepth - 1) : 0;
                    for (var k = 0; k < px.Length && k < comp.Length; k++) px[k] = (byte)Math.Clamp((comp[k] + off) >> shift, 0, 255);
                    var png = Path.Combine(outDir, $"{nfile:000}_{name}.png"); PngWriter.Save(png, px, j2k.Width, j2k.Height, 1); images.Add(png);
                    Place(j2k.Width, j2k.Height);
                    if (table != null && comp.Length >= px.Length && j2k.BitDepth <= 16)
                    {
                        var counts = new int[px.Length]; for (var k = 0; k < counts.Length; k++) counts[k] = comp[k] + off;
                        table.Save(outDir, $"{nfile:000}_{name}", counts, j2k.Width, j2k.Height, (1 << j2k.BitDepth) - 1, images);
                    }
                }
            };
            foreach (var v in vcdus) asm.PushVcdu(v);
            foreach (var (key, disc) in discs)
            {
                var count = disc.Last - disc.First + 1; var pixels = new byte[disc.Width * disc.Lines * count]; var shift = Math.Max(0, disc.Bits - 8);
                foreach (var (seq, samples) in disc.Segments)
                {
                    if (seq < disc.First || seq > disc.Last) continue;
                    var at = (seq - disc.First) * disc.Width * disc.Lines;
                    for (var k = 0; k < samples.Length; k++) pixels[at + k] = (byte)(samples[k] >> shift);
                }
                var png = Path.Combine(outDir, $"{key}.png"); PngWriter.Save(png, pixels, disc.Width, disc.Lines * count, 1); images.Add(png);
                log?.Invoke($"HRIT: {key}: {disc.Segments.Count} segmenti su {count}");
                if (places.TryGetValue(key, out var at2)) at2.Save(outDir, key);
                if (elektro != null && disc.Channel is >= 0 and < 10 && disc.Bits == 10)
                {
                    var counts = new int[pixels.Length];
                    foreach (var (seq, samples) in disc.Segments)
                        if (seq >= disc.First && seq <= disc.Last)
                            for (var k = 0; k < samples.Length; k++) counts[(seq - disc.First) * disc.Width * disc.Lines + k] = samples[k];
                    elektro[disc.Channel].Save(outDir, key, counts, disc.Width, disc.Lines * count, 1023, images);
                }
            }
            log?.Invoke($"HRIT: {asm.Frames} VCDU, {asm.FilesDone} file completi, {asm.FilesBroken} interrotti, {images.Count} immagini");
            return new Result(asm.Frames, asm.FilesDone, asm.FilesBroken, images, others);
        }
    }
}
