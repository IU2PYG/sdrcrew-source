using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Lora.Native;

namespace SDRCrew.Web.Services.Rtl433Native
{
    /// <summary>
    /// The LoRa side of the native rtl_433: rtl_433 decodes the LoRa devices (Cotech 36-9231 weather station, LoRaWAN frames) only when asked (-Y lora-fm / lora-fft). Here the
    /// application's own LoRa demodulator (Services/Lora/Native) listens on the channels of the capture band and each good packet is handed to the devices whose
    /// modulation is <see cref="Modulation.Lora"/> as a single row of bytes, exactly like rtl_433 does.
    /// </summary>
    public sealed class LoraBank
    {
        private readonly List<LoraReceiver> _rxs = new(); private readonly List<LoraPacket> _found = new(); private readonly object _gate = new();
        private readonly List<DeviceDef> _devices;

        // the LoRaWAN EU868 plan (125 kHz) plus the middle of the capture for the wider channels private networks and sensors use (Cotech: 500 kHz at 868.35 MHz)
        private static readonly double[] Eu868 = { 867_100_000, 867_300_000, 867_500_000, 867_700_000, 867_900_000, 868_100_000, 868_300_000, 868_500_000, 869_525_000 };

        /// <param name="sampleRate">at least 1 MS/s (a 500 kHz channel needs it)</param><param name="devices">the decoders; only those with Modulation.Lora and not disabled are used</param>
        /// <param name="centerHz">frequency of the middle of the capture</param>
        public LoraBank(int sampleRate, IEnumerable<DeviceDef> devices, double centerHz)
        {
            _devices = devices.Where(d => d.Modulation == Modulation.Lora && !d.Disabled).ToList();
            var sfs = new[] { 7, 8, 9, 10, 11, 12 };
            // the wide channels (500/250/125 kHz) only in the middle of the capture, the 125 kHz LoRaWAN channels wherever the plan puts them inside the band
            var middle = new LoraReceiver(sampleRate, centerHz, new[] { centerHz }, new[] { 500_000, 250_000, 125_000 }, sfs, 0, os: 2);
            var plan = new LoraReceiver(sampleRate, centerHz, Eu868.Where(c => Math.Abs(c - centerHz) > 25_000), new[] { 125_000 }, sfs, 0, os: 2);
            foreach (var r in new[] { middle, plan }) { if (r.ChannelCount == 0) continue; r.PacketReceived += p => { lock (_gate) _found.Add(p); }; _rxs.Add(r); }
        }

        public bool Active => _devices.Count > 0;

        /// <summary>Feeds a block of CU8 I/Q; returns the messages of the LoRa packets completed so far.</summary>
        public List<Rtl433Message> Feed(byte[] cu8, int length)
        {
            foreach (var r in _rxs) r.ProcessU8(cu8, length);
            return Drain();
        }

        public List<Rtl433Message> Drain()
        {
            List<LoraPacket> got; lock (_gate) { got = _found.ToList(); _found.Clear(); }
            var all = new List<Rtl433Message>();
            foreach (var p in got)
            {
                if (p.HasCrc && !p.CrcValid) continue;
                var bb = new BitBuffer();
                foreach (var b in p.Payload) for (var k = 7; k >= 0; k--) bb.AddBit((b >> k) & 1);
                foreach (var d in _devices) all.AddRange(d.Decode(bb));
            }
            return all;
        }
    }
}
