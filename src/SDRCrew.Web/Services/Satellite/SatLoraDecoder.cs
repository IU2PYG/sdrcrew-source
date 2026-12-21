using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Lora.Native;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// LoRa from a satellite, read from an IQ recording (u8) made at the satellite's frequency: the native LoRa receiver looks at every spreading factor from 7 to 12 at 62.5, 125
    /// and 250 kHz around the centre of the recording. The Doppler shift moves the signal by a few kHz during the pass: the receiver follows a carrier offset of a good part of
    /// a bin on its own, and what is left at the edges of the pass is lost. Only frames whose CRC is right are returned.
    /// </summary>
    public static class SatLoraDecoder
    {
        public sealed record Frame(int SpreadingFactor, int BandwidthHz, int CodingRate, double SnrDb, byte[] Payload);

        public static readonly int[] Bandwidths = { 62_500, 125_000, 250_000 };

        /// <summary>The LoRa frames in <paramref name="cu8"/>; empty when there are none.</summary>
        public static List<Frame> Decode(string cu8, int rate, Action<double>? progress = null)
        {
            var found = new List<Frame>();
            var bws = Bandwidths.Where(b => b / 2.0 <= rate / 2.0 - 5000).ToArray();
            if (bws.Length == 0) return found;
            var rx = new LoraReceiver(rate, 0, new[] { 0.0 }, bws, new[] { 7, 8, 9, 10, 11, 12 }, 0, os: 2);
            var seen = new HashSet<string>();
            rx.PacketReceived += p =>
            {
                if (!p.CrcValid || p.Payload.Length == 0) return;
                lock (found) { if (seen.Add(Convert.ToHexString(p.Payload))) found.Add(new Frame(p.SpreadingFactor, p.BandwidthHz, p.CodingRate, p.SnrDb, p.Payload)); }
            };
            var len = new FileInfo(cu8).Length; long done = 0;
            using var fs = File.OpenRead(cu8); var buf = new byte[1 << 17]; int got;
            while ((got = fs.Read(buf, 0, buf.Length)) >= 2)
            {
                rx.ProcessU8(buf, got & ~1); done += got; progress?.Invoke((double)done / Math.Max(1, len));
            }
            return found;
        }

        /// <summary>The lines written to packets.txt for a frame.</summary>
        public static string Describe(Frame f) =>
            $"LoRa SF{f.SpreadingFactor} {f.BandwidthHz / 1000.0:0.#} kHz CR4/{f.CodingRate + 4}  SNR {f.SnrDb:0.#} dB  {f.Payload.Length} byte: {Convert.ToHexString(f.Payload.Take(48).ToArray())}" + (f.Payload.Length > 48 ? "…" : "");
    }
}
