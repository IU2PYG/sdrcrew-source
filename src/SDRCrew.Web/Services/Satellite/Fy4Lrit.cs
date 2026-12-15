using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// FengYun-4A/4B LRIT: DVB-S2 QPSK (90 ksym/s modcod 3 for 4A, 120 ksym/s modcod 10 for 4B, roll-off 0.25, normal frames) carrying MPEG-TS; the TS payloads hold
    /// 1024-byte CCSDS channel access data units (marker 1ACFFC1D) with Reed-Solomon 4 x (255,223): these become VCDUs for the xRIT file assembler.
    /// The CADU position inside the TS and its randomization are taken from the public pipeline description and found on the data by the RS check (checked on a real FY-4A LRIT recording, 1697 MHz, 2026-11-14: RS check passes on the found positions; the data PID 3004 itself was not seen in it).
    /// </summary>
    public static class Fy4Lrit
    {
        /// <summary>Finds CADUs in a stream of TS payload bytes; yields VCDUs (892 bytes) whose Reed-Solomon check passes.</summary>
        public sealed class CaduExtractor
        {
            private readonly List<byte> _buf = new(); private static readonly Ccsds.ReedSolomon Rs = new();
            private int _mode = -1;                  // 0..3: derandomize x dual basis, fixed by the first RS success
            public int Cadus, Good; public Action<byte[]>? OnVcdu;

            public void Push(ReadOnlySpan<byte> payload)
            {
                foreach (var b in payload) _buf.Add(b);
                var i = 0;
                while (i + 1024 <= _buf.Count)
                {
                    if (_buf[i] == 0x1A && _buf[i + 1] == 0xCF && _buf[i + 2] == 0xFC && _buf[i + 3] == 0x1D)
                    {
                        Cadus++; var body = _buf.GetRange(i + 4, 1020).ToArray();
                        var v = Try(body); if (v != null) { Good++; OnVcdu?.Invoke(v); i += 1024; continue; }
                    }
                    i++;
                }
                if (i > 0) _buf.RemoveRange(0, Math.Min(i, _buf.Count));
                if (_buf.Count > 200_000) _buf.RemoveRange(0, _buf.Count - 4096);
            }

            // The CCSDS pseudo-random sequence is itself a valid RS word, so the RS check cannot tell a randomized CADU from a plain one: both pass.
            // The VCDU version field (top two bits of the first byte = 01) decides; with no clear winner the randomized reading is used (standard CCSDS).
            private byte[]? Try(byte[] body)
            {
                byte[]? best = null; var bestScore = -1;
                foreach (var m in _mode >= 0 ? new[] { _mode } : new[] { 1, 0, 3, 2 })
                {
                    var blk = (byte[])body.Clone(); if ((m & 1) == 1) Ccsds.Randomize(blk);
                    if (Rs.DecodeInterleaved(blk, 4, (m & 2) != 0, out _) != 4) continue;
                    var score = (blk[0] >> 6) == 1 ? 2 : 1; if (score > bestScore) { bestScore = score; best = blk.AsSpan(0, 892).ToArray(); if (_mode < 0 && score == 2) _modeCand = m; }
                    if (_mode >= 0) break;
                }
                if (best != null && _mode < 0 && bestScore == 2 && ++_votes >= 3) _mode = _modeCand;
                return best;
            }
            private int _modeCand, _votes;
        }

        public sealed record Result(int Frames, int GoodFrames, int Packets, int Cadus, GoesHritNative.Result Files);

        /// <summary>Decodes a cu8 recording in 60 s pieces (frames cut at a piece boundary are lost) and writes the LRIT files and pictures.</summary>
        public static Result DecodeCu8(string path, double fs, double baud, string outDir, Action<string>? progress = null, Action<string>? log = null)
        {
            using var f = File.OpenRead(path); var seg = (int)Math.Min(60 * fs, 12_000_000); var raw = new byte[seg * 2]; var frames = 0; var good = 0; var packets = 0;
            var ex = new CaduExtractor(); var vcdus = new List<byte[]>(); ex.OnVcdu = vcdus.Add;
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < fs * 2) break;
                var i = new float[n]; var q = new float[n]; for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                var y = DvbS2Receiver.Symbols(i, q, fs, baud, 0.25);
                var rx = new DvbS2Receiver(); var r = rx.Decode(y, ts => { packets++; Payload(ts, ex); });
                frames += r.Frames; good += r.GoodFrames;
                progress?.Invoke($"FY-4 {100.0 * f.Position / Math.Max(1, f.Length):0}%, {good}/{frames} trame DVB-S2, {ex.Good} CADU");
            }
            log?.Invoke($"FY-4: {good} trame DVB-S2 buone su {frames}, {packets} pacchetti TS, {ex.Good} CADU validi su {ex.Cadus}");
            var files = GoesHritNative.Assemble(vcdus, outDir, log);
            return new Result(frames, good, packets, ex.Cadus, files);
        }

        private static void Payload(byte[] ts, CaduExtractor ex)
        {
            if (ts.Length != 188 || ts[0] != 0x47) return;
            var afc = ts[3] >> 4 & 3; var off = 4; if ((afc & 2) != 0) off += 1 + ts[4];
            if ((afc & 1) == 0 || off >= 188) return;
            ex.Push(ts.AsSpan(off));
        }
    }
}
