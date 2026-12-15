using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Rtl433Native
{
    /// <summary>
    /// Native replacement of rtl_433: unsigned 8-bit I/Q in, sensor messages out. The envelope, pulse detector, slicers and the device decoders are ports of rtl_433
    /// (Benjamin Larsson, Christian W. Zuckschwerdt and many contributors, GPL-2.0-or-later); see the Credits tab.
    /// </summary>
    public static class Rtl433Native
    {
        /// <summary>Every message found in a block of CU8 I/Q at the given sample rate.</summary>
        public static List<Rtl433Message> Decode(ReadOnlySpan<byte> cu8, int sampleRate, IEnumerable<DeviceDef>? devices = null, double centerHz = 868_000_000)
        {
            var det = new PulseDetector(sampleRate); var packages = new List<PulseData>();
            det.Feed(cu8, packages); det.Flush(packages);
            var msgs = Slice(packages, devices);
            if (devices != null && sampleRate >= 1_000_000 && devices.Any(d => d.Modulation == Modulation.Lora && !d.Disabled))
            {
                var bank = new LoraBank(sampleRate, devices, centerHz); var raw = cu8.ToArray();
                msgs.AddRange(bank.Feed(raw, raw.Length));
                var tail = new byte[sampleRate / 5 * 2]; Array.Fill(tail, (byte)128);          // a little silence so that a packet that ends at the end of the data is completed
                msgs.AddRange(bank.Feed(tail, tail.Length));
            }
            return msgs;
        }

        /// <summary>Sets the secret seeds of the Vivint door/window sensors, "0019-0507610=05c9, ..." (the same values rtl_433 takes as -R 342:...). Returns how many were understood.</summary>
        public static int SetVivintSeeds(string text) => Auto.Dev_vivint.SetSeeds(text);

        /// <summary>Sets the keys of the LoRaWAN devices, "nwkskey=..,appskey=..,devaddr=..;appkey=.." (one device per ";"); returns the options that were not understood.</summary>
        public static List<string> SetLoraWanKeys(string? text) => Auto.Dev_lora_devices.SetSessions(text);

        internal static List<Rtl433Message> Slice(List<PulseData> packages, IEnumerable<DeviceDef>? devices = null)
        {
            var all = new List<Rtl433Message>(); var devs = (devices ?? Rtl433Devices.All).Where(d => !d.Disabled).ToList(); var skipNextOok = false;
            foreach (var pkg in packages)
            {
                if (pkg.Fsk)
                {
                    var cands = new List<PulseData>(); if (!pkg.Speculative) cands.Add(pkg); if (pkg.Alts != null) cands.AddRange(pkg.Alts);
                    var found = false;
                    foreach (var c in cands)
                    {
                        foreach (var d in devs) if (d.Modulation is Modulation.FskPcm or Modulation.FskPwm or Modulation.FskManchesterZeroBit) { var r = Slicers.Run(d, c); if (r.Count > 0) { all.AddRange(r); found = true; } }
                        if (found) break;
                    }
                    // an OOK package that also decoded as FSK is still tried by the OOK decoders (rtl_433 drops it; here a false FSK decode of an OOK burst must not hide it)
                    continue;
                }
                if (skipNextOok) { skipNextOok = false; continue; }
                foreach (var d in devs) if (!(d.Modulation is Modulation.FskPcm or Modulation.FskPwm or Modulation.FskManchesterZeroBit)) all.AddRange(Slicers.Run(d, pkg));
            }
            return all;
        }
    }

    /// <summary>Live use: feed the I/Q read from the dongle block by block, messages come out as soon as a package is complete.</summary>
    public sealed class Rtl433Stream
    {
        private readonly PulseDetector _det; private readonly List<PulseData> _packages = new();
        private readonly List<DeviceDef>? _devices;
        private readonly LoraBank? _lora;
        // the last two seconds of raw I/Q, so that a package can be saved after the detector has found its end (the raw recording of rtl_433's "-S")
        private readonly byte[]? _ring; private long _ringTotal;

        /// <summary>Raised for every package of pulses the detector closes, with what the device decoders made of it (an empty list: nothing recognised). Used by the pulse analyzer and the raw recording.</summary>
        public event Action<PulseData, List<Rtl433Message>>? Package;

        /// <param name="allDecoders">also the decoders that rtl_433 keeps off by default (more false alarms, every device of its conf folder)</param>
        /// <param name="tuning">rtl_433's "-Y minsnr / minlevel / autolevel"</param>
        /// <param name="keepRaw">keep the last two seconds of I/Q for <see cref="Grab"/></param>
        public Rtl433Stream(int sampleRate, bool allDecoders = false, bool lora = false, double centerHz = 868_000_000, PulseTuning? tuning = null, bool keepRaw = false, IEnumerable<DeviceDef>? devices = null)
        {
            _det = new PulseDetector(sampleRate, tuning); _devices = devices != null ? devices.ToList() : allDecoders ? Rtl433Devices.EverythingOn : null;
            if (lora && sampleRate >= 1_000_000) { var b = new LoraBank(sampleRate, Rtl433Devices.EverythingOn, centerHz); if (b.Active) _lora = b; }
            if (keepRaw) _ring = new byte[sampleRate * 2 * 2];
        }

        public List<Rtl433Message> Feed(ReadOnlySpan<byte> cu8)
        {
            if (_ring != null) AppendRing(cu8);
            _packages.Clear(); _det.Feed(cu8, _packages);
            var msgs = new List<Rtl433Message>();
            foreach (var pkg in _packages) Slice1(pkg, msgs);
            if (_lora != null) { var raw = cu8.ToArray(); msgs.AddRange(_lora.Feed(raw, raw.Length)); }
            return msgs;
        }

        public List<Rtl433Message> Flush()
        {
            _packages.Clear(); _det.Flush(_packages);
            var msgs = new List<Rtl433Message>(); foreach (var pkg in _packages) Slice1(pkg, msgs);
            return msgs;
        }

        private void Slice1(PulseData pkg, List<Rtl433Message> msgs)
        {
            var r = Rtl433Native.Slice(new List<PulseData> { pkg }, _devices);
            foreach (var m in r) m.Source = pkg;
            msgs.AddRange(r); Package?.Invoke(pkg, r);
        }

        private void AppendRing(ReadOnlySpan<byte> cu8)
        {
            var ring = _ring!; var n = cu8.Length & ~1;
            if (n >= ring.Length) { cu8.Slice(n - ring.Length, ring.Length).CopyTo(ring); _ringTotal += n / 2; return; }
            var pos = (int)((_ringTotal * 2) % ring.Length); var first = Math.Min(n, ring.Length - pos);
            cu8.Slice(0, first).CopyTo(ring.AsSpan(pos)); if (first < n) cu8.Slice(first, n - first).CopyTo(ring.AsSpan(0));
            _ringTotal += n / 2;
        }

        /// <summary>The I/Q of a package (a little before and after it) as CU8, or null when it is no longer in the buffer.</summary>
        public byte[]? Grab(long startSample, long endSample, int padSamples)
        {
            if (_ring == null) return null;
            var cap = _ring.Length / 2; var oldest = Math.Max(0, _ringTotal - cap);
            var s = Math.Max(oldest, startSample - padSamples); var e = Math.Min(_ringTotal, endSample + padSamples);
            if (e <= s) return null;
            var o = new byte[(e - s) * 2];
            for (long k = s, j = 0; k < e; k++, j += 2) { var idx = (int)((k * 2) % _ring.Length); o[j] = _ring[idx]; o[j + 1] = _ring[idx + 1]; }
            return o;
        }
    }
}
