using SDRCrew.Web.Services.DigitalVoice.Native;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// Follows an NXDN trunked system (channel notation, RCN 0) with one receiver. A voice call assignment (VCALL_ASSGN) names a 10 bit channel number; the frequency of each channel is not broadcast,
    /// so the user lists the channels of the site, as DSD-neo asks for in its channel map (the same list as for DMR). Receive only. Direct frequency assignment (RCN 1) is not followed.
    /// </summary>
    public sealed class NxdnTrunker : TrunkerBase
    {
        /// <summary>Channel number to frequency in Hz (shared with the DMR list: only one system is followed at a time).</summary>
        public System.Collections.Generic.Dictionary<int, long> Channels { get; } = new();
        protected override string Label => "NXDN";

        public void SetChannels(string? text) { Channels.Clear(); foreach (var kv in DmrTrunker.ParseMap(text)) Channels[kv.Key] = kv.Value; }

        /// <summary>A message of the control channel: group voice assignments (call type broadcast or conference).</summary>
        public void OnMessage(NxdnMessage m)
        {
            if (m.Type != 0x04 || m.Bytes.Length < 9) return;
            var ct = (m.Bytes[2] >> 5) & 7;
            if (ct > 1) return;                                                            // individual, interconnect and the rest are not followed
            var channel = ((m.Bytes[7] & 3) << 8) | m.Bytes[8];
            if (channel == 0 || !CanFollow(m.Destination)) return;
            if (!Channels.TryGetValue(channel, out var hz)) return;                           // a channel the user did not list
            Follow(m.Destination, hz, "NXDN");
        }

        public void Reset() => ResetBase();
    }
}
