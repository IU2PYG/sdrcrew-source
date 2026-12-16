using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.DigitalVoice.Native;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// Follows a P25 phase 1 trunked system with one receiver: it listens to the control channel, learns the channel table (identifier updates), and when a group call is granted it asks to be moved
    /// to the voice channel of that call; when the call has been quiet for a while it asks to go back to the control channel. Receive only: calls the system marks as encrypted are not followed.
    /// The logic follows what DSD-neo does with one dongle (p25_trunk_sm); the caller does the tuning and calls <see cref="Advance"/> with the elapsed time.
    /// </summary>
    public sealed class P25Trunker : TrunkerBase
    {
        /// <summary>One entry of the channel table: base frequency, spacing, and whether the channels are TDMA (two voice slots on one carrier).</summary>
        public readonly record struct Iden(double BaseHz, double SpacingHz, bool Tdma);

        private readonly Dictionary<int, Iden> _iden = new();
        protected override string Label => "P25";
        public int ChannelCount => _iden.Count;

        /// <summary>The frequency of a channel number (identifier in the top 4 bits, channel in the low 12), or null while that identifier has not been heard.</summary>
        public long? FrequencyOf(int channel)
        {
            if (!_iden.TryGetValue((channel >> 12) & 0xF, out var e) || e.SpacingHz <= 0) return null;
            var n = channel & 0xFFF; if (e.Tdma) n >>= 1;
            return (long)Math.Round(e.BaseHz + n * e.SpacingHz);
        }

        /// <summary>A control channel block; learns the channel table and reacts to voice grants.</summary>
        public void OnTsbk(P25Tsbk t)
        {
            if (t.Mfid > 1) return;
            if (t.Name.StartsWith("IDEN_UP", StringComparison.Ordinal)) { _iden[t.Iden] = new Iden(t.BaseHz, t.SpacingHz, t.Opcode == 0x33); return; }
            if (t.Bytes.Length < 12) return;
            var b = t.Bytes; var op = b[0] & 0x3F;
            int channel, group; int svc;
            if (op == 0x00) { svc = b[2]; channel = (b[3] << 8) | b[4]; group = (b[5] << 8) | b[6]; }
            else if (op == 0x02) { svc = 0; channel = (b[2] << 8) | b[3]; group = (b[4] << 8) | b[5]; }
            else return;
            if ((svc & 0x40) != 0) return;                                                    // encrypted call: not followed
            if (!CanFollow(group)) return;
            if (FrequencyOf(channel) is not { } hz) return;                                   // the table for this channel has not been heard yet
            Follow(group, hz, "P25");
        }

        public void Reset() { _iden.Clear(); ResetBase(); }
    }
}
