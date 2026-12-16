using System;
using System.Collections.Generic;
using System.Globalization;
using SDRCrew.Web.Services.DigitalVoice.Native;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// Follows a DMR trunked system (Tier III and Motorola Connect Plus) with one receiver. A grant names a logical channel number, not a frequency: the mapping from channel number to frequency is
    /// not broadcast, so the user lists the channels of the site (one line each, number and frequency in MHz), as DSD-neo asks for in its channel map. Receive only.
    /// </summary>
    public sealed class DmrTrunker : TrunkerBase
    {
        /// <summary>Logical channel number to frequency in Hz.</summary>
        public Dictionary<int, long> Channels { get; } = new();
        protected override string Label => "DMR";

        /// <summary>
        /// Reads the channel list: one channel per line, "number frequency" separated by spaces, commas, semicolons or tabs. The frequency is in MHz (431.5125) or in Hz (431512500).
        /// Lines starting with # and lines that do not make sense are ignored.
        /// </summary>
        public static Dictionary<int, long> ParseMap(string? text)
        {
            var map = new Dictionary<int, long>();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.Trim(); if (line.Length == 0 || line[0] == '#') continue;
                var p = line.Split(new[] { ' ', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 2 || !int.TryParse(p[0], out var ch) || ch <= 0 || ch >= 0xFFF) continue;
                if (!double.TryParse(p[1].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) continue;
                var hz = f < 10_000 ? f * 1e6 : f;                                            // below 10000 it is MHz
                if (hz < 1e6 || hz > 6e9) continue;
                map[ch] = (long)Math.Round(hz);
            }
            return map;
        }

        public void SetChannels(string? text) { Channels.Clear(); foreach (var kv in ParseMap(text)) Channels[kv.Key] = kv.Value; }

        /// <summary>A control channel CSBK: group voice grants of Tier III (talkgroup and broadcast) and of Connect Plus.</summary>
        public void OnCsbk(DmrCsbk c)
        {
            if (!c.CrcOk || c.Content.Length < 8) return;
            int channel, group;
            if (c.Fid == 0 && c.Opcode is 49 or 50)
            {
                var b = new byte[12]; b[0] = (byte)c.Opcode; b[1] = (byte)c.Fid; c.Content.CopyTo(b, 2);
                channel = DmrCsbkText.Bits(b, 16, 12); group = DmrCsbkText.Bits(b, 32, 24);
            }
            else if (c.Fid == 0x06 && c.Opcode == 0x03 && c.Content[7] == 2)                    // Connect Plus group voice grant: channel in the top 4 bits of byte 8 (content 6), options byte 9
            {
                channel = c.Content[6] >> 4; group = (c.Content[3] << 16) | (c.Content[4] << 8) | c.Content[5];
            }
            else return;
            if (channel is <= 0 or >= 0xFFF) return;                                        // 0: none, 0xFFF: the frequency comes in another message
            if (!CanFollow(group)) return;
            if (!Channels.TryGetValue(channel, out var hz)) return;                           // a channel the user did not list
            Follow(group, hz, "DMR");
        }

        public void Reset() => ResetBase();
    }
}
