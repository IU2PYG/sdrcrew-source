using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// What the S-band telemetry of the Falcon 9 second stage carries, after SatDump (GPL-3): the on-board camera stream (MXF) and the text
    /// messages of the GPS receiver and of the flight computers, from CADUs of 1279 bytes (the frames of the falcon9_tlm link). The packets are
    /// recognised by their first eight bytes, so nothing is written for other missions with frames of the same length.
    /// </summary>
    public static class FalconTelemetry
    {
        private const int DataAt = 8, DataLength = 1191;               // the last 80 bytes are Reed-Solomon parity
        private const int Skip = 25, VideoLength = 965;

        private static string? Log(ulong marker) => marker switch
        {
            0x0117FE0800320303 or 0x0112FA0800320303 => "gps_debug.txt",
            0x0112220100620303 => "sfc1a_debug.txt",
            0x0112520100620303 => "sftmm1a_debug.txt",
            0x0112720100620303 => "sftmm1c_debug.txt",
            _ => null,
        };

        public static void Decode(IEnumerable<byte[]> frames, string outDir, List<string> files, Action<string>? log = null)
        {
            var buffer = new List<byte>(); var open = false;
            var texts = new Dictionary<string, StringBuilder>();
            var video = new MemoryStream();
            void Packet(byte[] p)
            {
                if (p.Length <= Skip) return;
                ulong marker = 0;
                for (var i = 2; i < 10; i++) marker = marker << 8 | p[i];
                if (marker == 0x01123201042E1403)
                {
                    if (p.Length >= VideoLength) video.Write(p, Skip, VideoLength - Skip);
                }
                else if (Log(marker) is { } name)
                {
                    var end = Array.IndexOf(p, (byte)0, Skip);
                    if (!texts.TryGetValue(name, out var text)) texts[name] = text = new StringBuilder();
                    text.Append(Encoding.Latin1.GetString(p, Skip, (end < 0 ? p.Length - 2 : end) - Skip)).Append('\n');
                }
            }
            void Take()
            {
                var at = 0;
                while (buffer.Count - at >= 2)
                {
                    var n = ((buffer[at] & 7) << 8 | buffer[at + 1]) + 2;
                    if (n <= 2) { at = buffer.Count; break; }        // fill
                    if (buffer.Count - at < n) break;
                    Packet(buffer.GetRange(at, n).ToArray());
                    at += n;
                }
                buffer.RemoveRange(0, at);
            }
            foreach (var f in frames)
            {
                var first = (f[6] & 7) << 8 | f[7];
                var zone = new ArraySegment<byte>(f, DataAt, DataLength);
                if (first < DataLength)
                {
                    if (open) { buffer.AddRange(zone.Slice(0, first)); Take(); }
                    buffer.Clear(); buffer.AddRange(zone.Slice(first)); open = true; Take();
                }
                else if (first == 2047 && open && buffer.Count < 8192) { buffer.AddRange(zone); Take(); }
                else { buffer.Clear(); open = false; }
            }
            if (video.Length == 0 && texts.Count == 0) return;
            Directory.CreateDirectory(outDir);
            if (video.Length > 0) { var path = Path.Combine(outDir, "camera.mxf"); File.WriteAllBytes(path, video.ToArray()); files.Add(path); }
            foreach (var (name, text) in texts) { var path = Path.Combine(outDir, name); File.WriteAllText(path, text.ToString()); files.Add(path); }
            log?.Invoke($"Falcon 9: telemetria, {video.Length / 1024} KiB di video");
        }
    }
}
