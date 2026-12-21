using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MODIS, the imager of Terra and Aqua, from direct broadcast frames (1024-byte CADUs): APID 64 science packets of 12-bit words, 10 lines of
    /// 1354 pixels per scan at 1 km, with bands 1-2 at 250 m and bands 3-7 at 500 m by day. Packet layout as documented by SatDump's reader (facts
    /// only). Pictures of the counts, brightness temperatures of the thermal bands (<see cref="ModisCalibration"/>) and maps.
    /// </summary>
    public static class EosModis
    {
        public const int Width = 1354, Channels = 38;
        public static readonly string[] Names =
        {
            "1","2","3","4","5","6","7","8","9","10","11","12","13L","13H","14L","14H","15","16","17","18","19","20","21","22","23","24","25","26",
            "27","28","29","30","31","32","33","34","35","36",
        };

        /// <summary>Pixels per 1 km pixel, in each direction.</summary>
        public static int Factor(int channel) => channel < 2 ? 4 : channel < 7 ? 2 : 1;

        private const double ScanPeriodMs = 1477.1;
        private const int PacketBytes = 642, NightBytes = 276, PayloadAt = 6, DataAt = PayloadAt + 12;

        /// <summary>The satellite of a file of CADUs: its spacecraft and MODIS virtual channel (Terra 42/42, Aqua 154/30), or null.</summary>
        private static (string Name, int Scid, int Vc)? Satellite(string path)
        {
            if (!File.Exists(path)) return null;
            using var f = File.OpenRead(path);
            var b = new byte[1024];
            int terra = 0, aqua = 0;
            for (var n = 0; n < 2000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                int scid = ((b[4] & 0x3F) << 2) | (b[5] >> 6), vc = b[5] & 0x3F;
                if (scid == 42 && vc == 42) terra++;
                if (scid == 154 && vc == 30) aqua++;
            }
            return terra >= 20 ? ("Terra", 42, 42) : aqua >= 20 ? ("Aqua", 154, 30) : null;
        }

        public static bool Looks(string path) => Satellite(path) != null;

        private static IEnumerable<byte[]> Vcdus(string path, int scid)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != scid) continue;
                yield return b.AsSpan(4, 892).ToArray();
            }
        }

        /// <summary>The pictures as [channel][line][column], 12-bit counts, 0 where nothing was received.</summary>
        public static List<ushort[]>[] FromPackets(IEnumerable<byte[]> packets, List<DateTime>? scanStarts = null, List<ModisCalibration.Scan>? onboard = null)
        {
            var bbTemp = new int[12]; var mirrorTemp = new int[2]; var instrumentTemp = new int[2]; var cavityTemp = new int[2];
            var starts = new List<List<double>>();
            var images = Enumerable.Range(0, Channels).Select(_ => new List<ushort[]>()).ToArray();
            var words = new int[416];
            var scan = -1;
            var block = -1;
            foreach (var p in packets)
            {
                if (p.Length < NightBytes || (((p[0] & 7) << 8) | p[1]) != 64) continue;
                int flags = p[PayloadAt + 8], type = (flags >> 4) & 7;
                if (type > 1)
                {
                    if (onboard != null) ReadEngineering(p, type, bbTemp, mirrorTemp, instrumentTemp, cavityTemp);
                    continue;
                }
                if ((p[PayloadAt + 9] & 0x80) != 0)
                {
                    if (onboard != null && type == 0 && p.Length >= PacketBytes && onboard.Count > 0) ReadView(p, onboard[^1]);
                    continue;
                }
                var day = type == 0;
                if (day && p.Length < PacketBytes) continue;
                var position = (((p[PayloadAt + 9] & 0x7F) << 4) | (p[PayloadAt + 10] >> 4)) - 1;
                if (position < 0 || position >= Width) continue;

                // packet time (CCSDS day count since 1958 and milliseconds) minus the time the mirror needs to reach this position: the start of the scan
                var pDay = (p[PayloadAt] << 8) | p[PayloadAt + 1]; double pMs = ((long)p[PayloadAt + 2] << 24 | (long)p[PayloadAt + 3] << 16 | (long)p[PayloadAt + 4] << 8 | p[PayloadAt + 5]) + ((p[PayloadAt + 6] << 8) | p[PayloadAt + 7]) / 1000.0;
                var count = day ? 416 : 172;
                for (var i = 0; i < count; i++)
                {
                    var at = DataAt + i * 3 / 2;
                    words[i] = (i & 1) == 0 ? (p[at] << 4) | (p[at + 1] >> 4) : ((p[at] & 15) << 8) | p[at + 1];
                }
                var sum = 0;
                for (var i = 0; i < count - 1; i++) sum = (sum + words[i]) & 0xFFFF;
                if (sum >> 4 != words[count - 1]) continue;                               // damaged

                var scanCount = (flags >> 1) & 7;
                var scanStartMs = pDay * 86_400_000.0 + pMs - position * (ScanPeriodMs / Width);
                if (scanCount != scan)
                {
                    scan = scanCount; block++; starts.Add(new List<double>());
                    onboard?.Add(new ModisCalibration.Scan());
                    for (var c = 0; c < Channels; c++)
                    {
                        var f = Factor(c);
                        for (var r = 0; r < 10 * f; r++) images[c].Add(new ushort[Width * f]);
                    }
                }

                if (starts.Count > 0) starts[^1].Add(scanStartMs);
                if (onboard != null && onboard.Count > 0)
                {
                    var o = onboard[^1];
                    o.Mirror = flags & 1;
                    o.BbTemp = (int[])bbTemp.Clone(); o.MirrorTemp = (int[])mirrorTemp.Clone(); o.InstrumentTemp = (int[])instrumentTemp.Clone(); o.CavityTemp = (int[])cavityTemp.Clone();
                }
                if (day)
                {
                    var first = (p[2] >> 6) == 1 ? 5 : 0;
                    for (var frame = 0; frame < 5; frame++)
                    {
                        var at = (4 - frame) * 83;
                        var line = block * 10 + first + frame;
                        for (var c = 0; c < 2; c++)
                            for (var x = 0; x < 4; x++)
                                for (var y = 0; y < 4; y++) images[c][line * 4 + 3 - y][position * 4 + x] = (ushort)words[at + c * 16 + x * 4 + y];
                        for (var c = 0; c < 5; c++)
                            for (var x = 0; x < 2; x++)
                                for (var y = 0; y < 2; y++) images[2 + c][line * 2 + 1 - y][position * 2 + x] = (ushort)words[at + 32 + c * 4 + x * 2 + y];
                        for (var i = 0; i < 31; i++) images[7 + i][line][position] = (ushort)words[at + 52 + i];
                    }
                }
                else
                {
                    for (var frame = 0; frame < 10; frame++)                              // bands 20-36 only
                        for (var i = 0; i < 17; i++) images[21 + i][block * 10 + frame][position] = (ushort)words[(9 - frame) * 17 + i];
                }
            }
            if (scanStarts != null)
                foreach (var s in starts)
                {
                    if (s.Count == 0) { scanStarts.Add(DateTime.MinValue); continue; }
                    s.Sort(); scanStarts.Add(new DateTime(1958, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(s[s.Count / 2]));
                }
            return images;
        }

        private static int Word12(byte[] p, int start, int index)
        {
            var at = start + index * 3 / 2;
            return (index & 1) == 0 ? (p[at] << 4) | (p[at + 1] >> 4) : ((p[at] & 15) << 8) | p[at + 1];
        }

        // The two engineering packets: temperatures of the blackbody, mirror, instrument and cavity (layout as in SatDump's reader).
        private static void ReadEngineering(byte[] p, int type, int[] bb, int[] mirror, int[] instrument, int[] cavity)
        {
            if (p.Length < PacketBytes) return;
            var sequence = p[2] >> 6;
            if (type == 2 && sequence == 2)
            {
                for (var i = 0; i < 12; i++) bb[i] = Word12(p, PayloadAt + 298, i);
                mirror[0] = (p[PayloadAt + 504] & 0xF) << 8 | p[PayloadAt + 505];
                mirror[1] = p[PayloadAt + 506] << 4 | p[PayloadAt + 507] >> 4;
            }
            else if (type == 4 && sequence == 1)
                foreach (var block in new[] { PayloadAt + 76, PayloadAt + 12 })
                {
                    var cycle = p[block] >> 2;
                    if (cycle == 0) { instrument[0] = Word12(p, block + 56, 4); instrument[1] = Word12(p, block + 56, 1); }
                    else if (cycle == 3) cavity[0] = p[block + 56] << 1 | p[block + 57] >> 7;
                    else if (cycle == 23) cavity[1] = (p[block + 58] & 0x3F) << 3 | p[block + 59] >> 5;
                }
        }

        // A frame of the blackbody or space view: two packets of five detectors each, 83 words per detector.
        private static void ReadView(byte[] p, ModisCalibration.Scan scan)
        {
            var source = (p[PayloadAt + 9] >> 5) & 3;                   // 0 solar diffuser, 1 spectral calibrator, 2 blackbody, 3 space
            if (source < 2) return;
            var sum = 0;
            for (var i = 0; i < 415; i++) sum = (sum + Word12(p, DataAt, i)) & 0xFFFF;
            if (sum >> 4 != Word12(p, DataAt, 415)) return;
            var frame = ((p[PayloadAt + 9] >> 1) & 1) << 5 | p[PayloadAt + 10] >> 3;
            var view = source == 2 ? scan.Blackbody : scan.Space;
            if (!view.TryGetValue(frame, out var words)) view[frame] = words = new int[830];
            var offset = (p[2] >> 6) == 2 ? 415 : 0;
            for (var i = 0; i < 415; i++) words[offset + i] = Word12(p, DataAt, i);
        }

        // Bow-tie: at the edges of the scan the ten detectors see overlapping ground, so a line of the corrected picture is taken from another
        // detector. Which one depends only on the column: eleven ranges of columns, each with its own pattern (read from the reference pictures).
        private static readonly (int From, int[] Source)[] BowTiePatterns =
        {
            (0, new[] { 2, 2, 3, 3, 4, 4, 5, 5, 6, 6 }), (21, new[] { 2, 2, 3, 3, 4, 5, 5, 6, 6, 7 }), (143, new[] { 1, 1, 2, 3, 3, 4, 5, 5, 6, 7 }),
            (265, new[] { 1, 1, 2, 3, 4, 5, 5, 6, 7, 8 }), (386, new[] { 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }), (508, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }),
            (847, new[] { 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }), (969, new[] { 1, 1, 2, 3, 4, 5, 5, 6, 7, 8 }), (1090, new[] { 1, 1, 2, 3, 3, 4, 5, 5, 6, 7 }),
            (1212, new[] { 2, 2, 3, 3, 4, 5, 5, 6, 6, 7 }), (1334, new[] { 2, 2, 3, 3, 4, 4, 5, 5, 6, 6 }),
        };

        /// <summary>The 1 km pictures with the bow-tie removed (new rows; the input is not changed). Bands at 250 m and 500 m are not corrected here.</summary>
        public static List<T[]> BowTie<T>(IReadOnlyList<T[]> rows)
        {
            var result = new List<T[]>(rows.Count);
            for (var start = 0; start + 10 <= rows.Count; start += 10)
            {
                var block = Enumerable.Range(0, 10).Select(_ => new T[Width]).ToArray();
                for (var k = 0; k < BowTiePatterns.Length; k++)
                {
                    var to = k + 1 < BowTiePatterns.Length ? BowTiePatterns[k + 1].From : Width;
                    for (var y = 0; y < 10; y++)
                        Array.Copy(rows[start + BowTiePatterns[k].Source[y]], BowTiePatterns[k].From, block[y], BowTiePatterns[k].From, to - BowTiePatterns[k].From);
                }
                result.AddRange(block);
            }
            return result;
        }

        /// <summary>Maps of two 1 km bands (17 near infrared by day, 31 thermal infrared) of a pass; the scan direction and the order of the ten detectors are chosen from the coastline.</summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<ushort[]>[] raw, IReadOnlyList<DateTime> scanStarts, string tle1, string tle2, string outDir, Action<string>? log = null)
        {
            var ok = Enumerable.Range(0, scanStarts.Count).Where(i => scanStarts[i] != DateTime.MinValue).ToList();
            if (ok.Count < 4) return Array.Empty<string>();
            // only complete scans in a row of valid times are mapped
            var wantedBands = new[] { 18, 32 }.Where(b => raw[b].Count >= scanStarts.Count * 10 && raw[b].Any(r => r.Any(v => v != 0))).ToArray();
            if (wantedBands.Length == 0) return Array.Empty<string>();
            var chans = new List<IReadOnlyList<ushort[]>>(); var idx = new List<int>();
            var starts = ok.Select(i => scanStarts[i]).ToList();
            foreach (var b in wantedBands) { chans.Add(ok.SelectMany(i => Enumerable.Range(0, 10).Select(r => raw[b][i * 10 + r])).ToList()); }
            var res = new List<string>();
            for (var k = 0; k < wantedBands.Length; k++)
            {
                var one = new List<IReadOnlyList<ushort[]>> { chans[k] };
                res.AddRange(SwathGeo.MapChannels("modis", starts, one, new[] { 0 }, 110.0 / (Width - 1), tle1, tle2, outDir, log, int.Parse(new string(Names[wantedBands[k]].TakeWhile(char.IsDigit).ToArray())), 10, 0.15));
            }
            return res;
        }

        /// <summary>One picture of brightness temperature per thermal band (modis_31_temperatura.png), on the same fixed scale as the Meteor ones; none when the on-board readings are missing.</summary>
        private static IReadOnlyList<string> Temperatures(List<ushort[]>[] images, IReadOnlyList<ModisCalibration.Scan> onboard, bool aqua, string outDir, Action<string>? log)
        {
            var files = new List<string>();
            for (var b = 0; b < ModisCalibration.Bands.Length; b++)
            {
                var c = ModisCalibration.Bands[b];
                if (images[c].Count == 0 || !images[c].Any(r => r.Any(v => v != 0))) continue;
                var rows = BowTie(ModisCalibration.Temperature(aqua, images[c], onboard, b));
                var kelvin = new float[rows.Count * Width];
                for (var y = 0; y < rows.Count; y++) for (var x = 0; x < Width; x++) kelvin[y * Width + x] = rows[y][x] > 0 ? rows[y][x] : float.NaN;
                if (kelvin.All(float.IsNaN)) continue;
                var png = Path.Combine(outDir, $"modis_{Names[c]}_temperatura.png"); PngWriter.Save(png, MeteorMsuCalibration.Picture(kelvin), Width, rows.Count, 1); files.Add(png);
                if (Names[c] == "31")
                {
                    var sorted = kelvin.Where(t => !float.IsNaN(t)).OrderBy(t => t).ToArray();
                    log?.Invoke($"MODIS banda 31: temperature da {sorted[sorted.Length / 100] - 273.15:0} a {sorted[sorted.Length * 99 / 100] - 273.15:0} gradi (mediana {sorted[sorted.Length / 2] - 273.15:0}); nelle immagini bianco = {MeteorMsuCalibration.ColdestC:0}, nero = {MeteorMsuCalibration.WarmestC:0}");
                }
            }
            return files;
        }

        public static List<ushort[]>[] FromFile(string path) => FromFileTimed(path, out _);

        /// <summary>Like <see cref="FromFile"/>, with the UTC start of every scan (ten lines of each picture).</summary>
        public static List<ushort[]>[] FromFileTimed(string path, out List<DateTime> scanStarts, List<ModisCalibration.Scan>? onboard = null)
        {
            var s = Satellite(path) ?? throw new InvalidDataException("MODIS: no Terra or Aqua frames");
            scanStarts = new List<DateTime>();
            return FromPackets(SpacePackets.Read(Vcdus(path, s.Scid), s.Vc, headerAt: 6, zoneStart: 8), scanStarts, onboard);
        }

        /// <summary>NORAD number of the satellite of a file of frames (Terra 25994, Aqua 27424), or 0.</summary>
        public static int NoradOf(string path) => Satellite(path)?.Name switch { "Terra" => 25994, "Aqua" => 27424, _ => 0 };

        /// <summary>One PNG per band that holds something (modis_1.png ... modis_36.png).</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null, Func<(string L1, string L2)?>? tle = null)
        {
            var onboard = new List<ModisCalibration.Scan>();
            var images = FromFileTimed(path, out var scanStarts, onboard);
            var mapFiles = new List<string>();
            try { if (tle?.Invoke() is { } t) { Directory.CreateDirectory(outDir); mapFiles.AddRange(Maps(images, scanStarts, t.L1, t.L2, outDir, log)); } }
            catch (Exception ex) { log?.Invoke("Mappa MODIS non riuscita: " + ex.Message); }
            var files = new List<string>();
            Directory.CreateDirectory(outDir);
            // before the bow-tie correction: each line still belongs to one detector, as the calibration needs
            try { files.AddRange(Temperatures(images, onboard, NoradOf(path) == 27424, outDir, log)); }
            catch (Exception ex) { log?.Invoke("Temperature MODIS non calcolate: " + ex.Message); }
            var calibrated = files.Count;
            for (var c = 7; c < Channels; c++) images[c] = BowTie(images[c]);
            for (var c = 0; c < Channels; c++)
            {
                if (!images[c].Any(r => r.Any(v => v != 0))) continue;                    // visible bands are absent by night
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"modis_{Names[c]}.png"), images[c], zeroIsMissing: true));
                images[c] = new List<ushort[]>();
            }
            files.AddRange(mapFiles);
            log?.Invoke($"MODIS: {files.Count - calibrated - mapFiles.Count} bande (conteggi; bow-tie corretto solo nelle bande a 1 km), {calibrated} immagini di temperatura, {mapFiles.Count} mappe");
            return files;
        }
    }
}
