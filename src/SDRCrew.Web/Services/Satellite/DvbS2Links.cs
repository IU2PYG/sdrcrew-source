using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The DVB-S2 downlinks of SatDump's table through our DVB-S2 receiver: transport stream (or baseband frame data when the stream is not a transport stream), and for
    /// GK2A UHRIT and GOES GRB the 2048-byte CCSDS frames carried in the baseband frames.
    /// </summary>
    public static class DvbS2Links
    {
        public const int CaduBytes = 2048;

        public static SbandReceiver.Result Decode(CcsdsLink link, string path, string format, double fs, string outFile, Action<string>? progress = null, Action<string>? log = null)
        {
            using var f = File.OpenRead(path); var bps = format switch { "cs16" => 4, "cf32" => 8, _ => 2 };
            var seg = (int)Math.Min(60 * fs, 12_000_000);
            var ts = new MemoryStream(); var bb = new MemoryStream(); var cadus = link.Coding == "s2cadu";
            using var o = File.Create(outFile); var pending = new List<byte>(); var frames = 0; var good = 0; var written = 0;
            while (SbandReceiver.ReadSamples(f, format, seg, out var re, out var im, out var n) && n > 8192)
            {
                var y = DvbS2Receiver.Symbols(re, im, fs, link.Baud, link.Rolloff);
                var rx = new DvbS2Receiver(); var r = rx.Decode(y, p => { if (!cadus) { o.Write(p); written++; } });
                frames += r.Frames; good += r.GoodFrames;
                foreach (var frame in r.Bb)
                {
                    if (!frame.HeaderOk) continue;
                    if (cadus) pending.AddRange(frame.Data);
                    else if ((frame.Matype1 >> 6) != 3) bb.Write(frame.Data);          // not a transport stream: keep the data as it is
                }
                if (cadus) written += TakeCadus(pending, o);
                progress?.Invoke($"{link.Name} {100.0 * f.Position / Math.Max(1, f.Length):0}%, {good}/{frames} trame DVB-S2");
            }
            if (!cadus && written == 0 && bb.Length > 0) { bb.Position = 0; bb.CopyTo(o); written = (int)(bb.Length / CaduBytes) + 1; }
            log?.Invoke($"{link.Name}: {good} trame DVB-S2 buone su {frames}");
            return new SbandReceiver.Result(written, 0, "DVB-S2", outFile);
        }

        /// <summary>Writes every whole frame that starts with the CCSDS sync marker and removes what was used.</summary>
        public static int TakeCadus(List<byte> data, Stream o)
        {
            var at = 0; var count = 0;
            while (at + CaduBytes <= data.Count)
            {
                if (data[at] == 0x1A && data[at + 1] == 0xCF && data[at + 2] == 0xFC && data[at + 3] == 0x1D)
                {
                    var frame = new byte[CaduBytes]; data.CopyTo(at, frame, 0, CaduBytes); o.Write(frame); at += CaduBytes; count++;
                }
                else at++;
            }
            data.RemoveRange(0, at);
            return count;
        }
    }
}
