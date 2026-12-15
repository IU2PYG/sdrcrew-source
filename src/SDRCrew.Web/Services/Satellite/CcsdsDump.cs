using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Generic analyser of a CCSDS frame file (frames with a 4-byte marker, as saved by receivers of S- and X-band science downlinks): detects the frame length from the repetition of the marker, decides
    /// between TM transfer frames (CCSDS 132.0-B: version 0, SCID 10 bits, VCID 3 bits, first header pointer in the data field status) and AOS frames (CCSDS 732.0-B: version 1, SCID 8 bits, VCID 6 bits,
    /// 24-bit counter, M_PDU header with the first header pointer), tries the plausible layouts (Reed-Solomon parity of depth d x 32 bytes at the end or none, frame check sequence of 0 or 2 bytes, operational
    /// control field) and keeps the one that gives the most space packets that follow each other with consecutive sequence counts; then reassembles the space packets (CCSDS 133.0-B) of every virtual channel and
    /// writes them per (virtual channel, APID) with a statistics report.
    /// </summary>
    public static class CcsdsDump
    {
        public sealed record ApidInfo(int Vc, int Apid, int Packets, long Bytes, int SeqGaps, int MinLen, int MaxLen, int SecHdrPackets);
        public sealed record Report(string Layout, int FrameSize, int Parity, int Fecf, int Frames, int Scid, IReadOnlyDictionary<int, int> VcFrames, IReadOnlyList<ApidInfo> Apids, double Score, int Resyncs, int PacketVersion = 0);
        private sealed record Layout(bool Aos, int Parity, int Fecf);

        public static int DetectFrameSize(string path, int asm = 4)
        {
            using var f = File.OpenRead(path); var head = new byte[Math.Min(200_000, (int)f.Length)]; f.ReadExactly(head, 0, head.Length);
            var votes = new Dictionary<int, int>(); var pos = new List<int>();
            for (var i = 0; i + asm <= head.Length; i++) { var m = true; for (var k = 0; k < asm; k++) if (head[i + k] != head[k]) { m = false; break; } if (m) pos.Add(i); if (pos.Count > 40) break; }
            for (var i = 1; i < pos.Count; i++) { var d = pos[i] - pos[i - 1]; votes[d] = votes.GetValueOrDefault(d) + 1; }
            return votes.Count == 0 ? 0 : votes.OrderByDescending(v => v.Value).First().Key;
        }

        private sealed class VcState { public int Last = -1; public List<byte> Buf = new(); public bool Synced; public Dictionary<int, (int Last, int Packets, long Bytes, int Gaps, int Min, int Max, int Sec)> Apid = new(); }

        private static (int Packets, int Seq, int Resyncs, Dictionary<int, VcState> State, int Scid, Dictionary<int, int> Vcs) Run(byte[][] frames, int asm, Layout lay, int frameSize, Func<int, int, byte[], bool>? sink, int ver = 0, int[]? hist = null)
        {
            var st = new Dictionary<int, VcState>(); var vcs = new Dictionary<int, int>(); var packets = 0; var inSeq = 0; var resync = 0; var scids = new Dictionary<int, int>();
            var bodyLen = frameSize - asm - lay.Parity; if (bodyLen < 20) return (0, 0, 0, st, 0, vcs);
            foreach (var fr in frames)
            {
                var v = (fr[asm] << 8) | fr[asm + 1]; int scid, vc, cnt, fhp, dataStart, dataEnd; var idle = false;
                if (lay.Aos)
                {
                    scid = (v >> 6) & 0xFF; vc = v & 0x3F; cnt = (fr[asm + 2] << 16) | (fr[asm + 3] << 8) | fr[asm + 4]; fhp = ((fr[asm + 6] << 8) | fr[asm + 7]) & 0x7FF; dataStart = 8; dataEnd = bodyLen - lay.Fecf; idle = vc == 63;
                }
                else
                {
                    scid = (v >> 4) & 0x3FF; vc = (v >> 1) & 7; var ocf = (v & 1) == 1; cnt = fr[asm + 3]; var ds = (fr[asm + 4] << 8) | fr[asm + 5]; fhp = ds & 0x7FF; dataStart = 6;
                    if ((ds & 0x8000) != 0) dataStart += (fr[asm + 6] & 0x3F) + 1; dataEnd = bodyLen - lay.Fecf - (ocf ? 4 : 0); idle = fhp == 0x7FE;
                }
                scids[scid] = scids.GetValueOrDefault(scid) + 1; vcs[vc] = vcs.GetValueOrDefault(vc) + 1;
                if (!st.TryGetValue(vc, out var s)) st[vc] = s = new VcState();
                var mod = lay.Aos ? 1 << 24 : 256; if (s.Last >= 0 && cnt != (s.Last + 1) % mod) { s.Buf.Clear(); s.Synced = false; } s.Last = cnt;
                if (idle || dataEnd <= dataStart) continue;
                var data = new ReadOnlySpan<byte>(fr, asm + dataStart, dataEnd - dataStart);
                if (!s.Synced) { if (fhp >= 0x7FE || fhp >= data.Length) continue; s.Buf.Clear(); s.Buf.AddRange(data.Slice(fhp).ToArray()); s.Synced = true; } else s.Buf.AddRange(data.ToArray());
                var pos = 0;
                while (s.Buf.Count - pos >= 6)
                {
                    var b0 = s.Buf[pos]; if (ver >= 0 && (b0 >> 5) != ver) { s.Buf.Clear(); s.Synced = false; resync++; pos = 0; break; }          // the packet version (0 for CCSDS space packets; some missions use another value) is learned from the data
                    if (hist != null) hist[b0 >> 5]++;
                    var total = ((s.Buf[pos + 4] << 8) | s.Buf[pos + 5]) + 1 + 6; if (s.Buf.Count - pos < total) break;
                    var apid = ((b0 & 7) << 8) | s.Buf[pos + 1]; var seq = ((s.Buf[pos + 2] & 0x3F) << 8) | s.Buf[pos + 3]; var sec = (b0 >> 3) & 1; packets++;
                    s.Apid.TryGetValue(apid, out var a); var gap = a.Packets > 0 && seq != (a.Last + 1) % 16384; if (a.Packets > 0 && !gap) inSeq++;
                    s.Apid[apid] = (seq, a.Packets + 1, a.Bytes + total, a.Gaps + (gap ? 1 : 0), a.Packets == 0 ? total : Math.Min(a.Min, total), Math.Max(a.Max, total), a.Sec + sec);
                    if (sink != null && apid != 2047) { var pk = new byte[total]; s.Buf.CopyTo(pos, pk, 0, total); sink(vc, apid, pk); }
                    pos += total;
                }
                if (pos > 0) s.Buf.RemoveRange(0, pos);
            }
            return (packets, inSeq, resync, st, scids.Count == 0 ? 0 : scids.OrderByDescending(k => k.Value).First().Key, vcs);
        }

        /// <summary>Analyses a frame file; frameSize 0 = detect. Writes the packets of every (VC, APID) as vcN_apidM.bin under outDir when given.</summary>
        public static Report? Analyze(string path, string? outDir = null, Action<string>? log = null, int frameSize = 0, int asm = 4, int trial = 3000)
        {
            if (frameSize == 0) frameSize = DetectFrameSize(path, asm); if (frameSize < 32) { log?.Invoke("Dimensione del frame non riconosciuta."); return null; }
            var total = File.OpenRead(path).Length / frameSize; var frames = new List<byte[]>(); using (var f = File.OpenRead(path)) { var b = new byte[frameSize]; while (f.Read(b, 0, frameSize) == frameSize) frames.Add((byte[])b.Clone()); }
            var ver = frames.Take(300).GroupBy(fr => fr[asm] >> 6).OrderByDescending(g => g.Count()).First().Key; var aosLike = ver == 1;
            var body = frameSize - asm; var parities = new List<int> { 0 }; if (body % 255 == 0) parities.Add(body / 255 * 32); if (body % 239 == 0) parities.Add(body / 239 * 16); if (body % 255 == 0) parities.Add(body / 255 * 16);   // RS(255,223), RS(239,223) shortened, RS(255,239)
            var cands = new List<Layout>(); foreach (var p in parities) foreach (var fe in new[] { 0, 2 }) cands.Add(new Layout(aosLike, p, fe));
            // the trial sample is made of several stretches spread over the file (a recording may start with long idle stretches that carry no packets)
            var seg = 500; var nseg = Math.Max(1, trial / seg); var sampleList = new List<byte[]>();
            for (var q = 0; q < nseg; q++) { var st = frames.Count <= trial ? 0 : (int)((long)(frames.Count - seg) * q / Math.Max(1, nseg - 1)); sampleList.AddRange(frames.Skip(st).Take(frames.Count <= trial ? trial : seg)); if (frames.Count <= trial) break; }
            var sample = sampleList.ToArray(); var best = cands[0]; double bestScore = -1;
            foreach (var c in cands) { var r = Run(sample, asm, c, frameSize, null, -1); var score = r.Seq - 5.0 * r.Resyncs; log?.Invoke($"  prova {(c.Aos ? "AOS" : "TM")} parita {c.Parity} fecf {c.Fecf}: pacchetti {r.Packets}, in sequenza {r.Seq}, riallineamenti {r.Resyncs}"); if (score > bestScore) { bestScore = score; best = c; } }
            var hist = new int[8]; Run(sample, asm, best, frameSize, null, -1, hist); var pver = Array.IndexOf(hist, hist.Max()); log?.Invoke($"  versione del pacchetto piu frequente: {pver}");
            // noise from corrupted frames creates many bogus (VC, APID) pairs: only the ones with a real number of packets are written
            HashSet<(int, int)>? keep = null; if (outDir != null) { var pre = Run(frames.ToArray(), asm, best, frameSize, null, pver); keep = new(); foreach (var (vc0, st0) in pre.State) foreach (var (ap0, a0) in st0.Apid) if (a0.Packets >= 20) keep.Add((vc0, ap0)); }
            var writers = new Dictionary<(int, int), FileStream>(); if (outDir != null) Directory.CreateDirectory(outDir);
            bool Sink(int vc, int apid, byte[] pk)
            {
                if (outDir == null) return true; if (keep != null && !keep.Contains((vc, apid))) return true; if (!writers.TryGetValue((vc, apid), out var w)) { if (writers.Count >= 256) return false; writers[(vc, apid)] = w = File.Create(Path.Combine(outDir, $"vc{vc}_apid{apid}.bin")); }
                w.Write(pk, 0, pk.Length); return true;
            }
            var full = Run(frames.ToArray(), asm, best, frameSize, outDir != null ? Sink : null, pver); foreach (var w in writers.Values) w.Dispose();
            var apids = new List<ApidInfo>(); foreach (var (vc, s) in full.State) foreach (var (apid, a) in s.Apid) apids.Add(new ApidInfo(vc, apid, a.Packets, a.Bytes, a.Gaps, a.Min, a.Max, a.Sec));
            return new Report((best.Aos ? "AOS" : "TM"), frameSize, best.Parity, best.Fecf, frames.Count, full.Scid, full.Vcs, apids.OrderBy(a => a.Vc).ThenBy(a => a.Apid).ToList(), bestScore, full.Resyncs, pver);
        }
    }
}
