using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Lora
{
    public enum LoraPreset
    {
        /// <summary>EU868 LoRaWAN default channels 868.1 / 868.3 / 868.5 MHz, BW 125 kHz, all SF, public sync word 0x34.</summary>
        LoRaWanEu868,

        /// <summary>Meshtastic LongFast (869.525 MHz) and MeshCore (~869.618 MHz), all SF, BW 62.5 / 250 kHz.</summary>
        MeshEu868,

        /// <summary>LoRa-APRS 433.775 MHz, SF12, BW 125 kHz, CR 4/5, sync word 0x12.</summary>
        LoRaAprs433,

        Custom,

        // Appended after Custom so the numbers saved in lora_settings.json keep their meaning.
        LoRaWanEu868Extra,
        LoRaWanEu433,
        MeshEu433,
        LoRaWanUs915,
        MeshUs915,
        LoRaWanAu915,
        LoRaWanAs923,
        LoRaWanKr920,
        LoRaWanIn865,
        LoRaWanCn470,

        /// <summary>Not a band plan: cycles through all of them, ScanMinutes on each.</summary>
        AutoScan,
    }

    /// <summary>One known LoRa band plan: the channels to listen to at once and the modulation parameters to try on each.</summary>
    public record LoraBandPlan(LoraPreset Preset, string Label, double[] FreqsMHz, int[] Sfs, int[] BwsHz, string Sync, int? CodingRate = null)
    {
        private static readonly int[] Sf7To12 = { 7, 8, 9, 10, 11, 12 };
        private static readonly int[] Bw125 = { 125000 };

        private static double[] Steps(double from, double to, double step)
        {
            var n = (int)Math.Round((to - from) / step);
            return Enumerable.Range(0, n + 1).Select(i => Math.Round(from + i * step, 4)).ToArray();
        }

        /// <summary>All the built-in plans (frequencies from the LoRa Alliance regional parameters / TTN frequency plans and the
        /// Meshtastic radio settings). Custom is not here: it comes from the user's fields.</summary>
        public static readonly IReadOnlyList<LoraBandPlan> All = new[]
        {
            new LoraBandPlan(LoraPreset.LoRaWanEu868, "LoRaWAN Europe 868 (868.1 · 868.3 · 868.5)", new[] { 868.1, 868.3, 868.5 }, Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.LoRaWanEu868Extra, "LoRaWAN Europe 868 (867.1 – 867.9)", Steps(867.1, 867.9, 0.2), Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.MeshEu868, "Meshtastic / MeshCore 869 MHz", new[] { 869.525, 869.618 }, Sf7To12, new[] { 62500, 250000 }, "0"),
            new LoraBandPlan(LoraPreset.LoRaWanEu433, "LoRaWAN Europe 433 (433.175 – 433.575)", new[] { 433.175, 433.375, 433.575 }, Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.MeshEu433, "Meshtastic Europe 433 (433.875)", new[] { 433.875 }, Sf7To12, new[] { 125000, 250000 }, "0"),
            new LoraBandPlan(LoraPreset.LoRaAprs433, "LoRa-APRS 433.775 MHz", new[] { 433.775 }, new[] { 12 }, Bw125, "12", 1),
            new LoraBandPlan(LoraPreset.LoRaWanUs915, "LoRaWAN US 915 (903.9 – 905.3)", Steps(903.9, 905.3, 0.2), new[] { 7, 8, 9, 10 }, Bw125, "34"),
            new LoraBandPlan(LoraPreset.MeshUs915, "Meshtastic US 915 (906.875)", new[] { 906.875 }, Sf7To12, new[] { 125000, 250000 }, "0"),
            new LoraBandPlan(LoraPreset.LoRaWanAu915, "LoRaWAN Australia 915 (916.8 – 918.2)", Steps(916.8, 918.2, 0.2), Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.LoRaWanAs923, "LoRaWAN Asia 923 (923.2 – 924.6)", Steps(923.2, 924.6, 0.2), Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.LoRaWanKr920, "LoRaWAN Korea 920 (922.1 – 923.3)", Steps(922.1, 923.3, 0.2), Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.LoRaWanIn865, "LoRaWAN India 865", new[] { 865.0625, 865.4025, 865.985 }, Sf7To12, Bw125, "34"),
            new LoraBandPlan(LoraPreset.LoRaWanCn470, "LoRaWAN China 470 (486.3 – 487.7)", Steps(486.3, 487.7, 0.2), Sf7To12, Bw125, "34"),
        };

        public static LoraBandPlan? For(LoraPreset preset) => All.FirstOrDefault(p => p.Preset == preset);

        /// <summary>RTL-SDR sample rate wide enough to see every channel (the tuner is centred between the outermost channels).</summary>
        public int SampleRateHz
        {
            get
            {
                var span = FreqsMHz.Max() - FreqsMHz.Min();
                var rate = Math.Ceiling((span + 0.6) / 0.25) * 0.25 * 1e6;
                return (int)Math.Clamp(rate, 1_000_000, 2_400_000);
            }
        }
    }

    public class LoraSettings
    {
        public LoraPreset Preset { get; set; } = LoraPreset.LoRaWanEu868;

        // Used only when Preset == Custom. Frequencies in MHz, comma separated (several = multi-channel).
        public string CustomFrequenciesMHz { get; set; } = "868.1";
        public string CustomSpreadingFactors { get; set; } = "7,8,9,10,11,12";
        public string CustomBandwidthsKHz { get; set; } = "125";
        public string CustomSyncWordHex { get; set; } = "0"; // 0 = accept any

        /// <summary>RTL-SDR tuner gain in tenths of a dB, 0 = 49 dB (the default).</summary>
        public int GainTenthsDb { get; set; }

        public int DeviceIndex { get; set; }
        public int PpmError { get; set; }

        /// <summary>Minutes spent on each band plan by the automatic scan.</summary>
        public int ScanMinutes { get; set; } = 5;
    }

    public class LoraSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "lora_settings.json");
        private readonly object _lock = new();
        private LoraSettings? _cached;

        public LoraSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<LoraSettings>(File.ReadAllText(_path));
                }
                catch { /* corrupt file - defaults */ }
                return _cached ??= new LoraSettings { PpmError = DongleDefaults.FromSpectrum().PpmError };
            }
        }

        public void Save(LoraSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true })); }
                catch { /* best effort */ }
            }
        }
    }

    public enum LoraKind
    {
        LoRaWan,
        LoRaAprs,
        Meshtastic,
        Text,
        Binary,
    }

    /// <summary>One frame reported by the LoRa receiver.</summary>
    public class LoraFrame
    {
        public DateTime Time { get; set; } = DateTime.Now;
        public double? FrequencyMHz { get; set; }
        public int? SpreadingFactor { get; set; }
        public int? BandwidthHz { get; set; }
        public double? SnrDb { get; set; }
        public double? Cfo { get; set; }
        public byte[] Payload { get; set; } = Array.Empty<byte>();

        /// <summary>True when the payload CRC checked out; false = the frame has no payload CRC (unverified).</summary>
        public bool CrcValid { get; set; }

        /// <summary>Sync word seen on the same frame if known.</summary>
        public int? SyncWord { get; set; }

        public LoraKind Kind { get; set; } = LoraKind.Binary;
        public string Summary { get; set; } = "";

        /// <summary>Stable identity of the sender when the protocol exposes one (LoRaWAN DevAddr, Meshtastic node id).</summary>
        public string? SourceId { get; set; }

        public string PayloadHex => Convert.ToHexString(Payload);
    }

    /// <summary>
    /// Turns raw LoRa payload bytes into something readable. Only what is sent in the clear is decoded:
    /// LoRaWAN payloads are AES-encrypted end to end (only the MAC header is readable), Meshtastic keeps a
    /// 16-byte header in the clear and encrypts the rest, LoRa-APRS is plain TNC2 text.
    /// </summary>
    public static class LoraClassifier
    {
        public static void Classify(LoraFrame f)
        {
            var p = f.Payload;

            // LoRa-APRS: 0x3C 0xFF 0x01 followed by a TNC2 line ("CALL>DEST,PATH:payload").
            if (p.Length > 3 && p[0] == 0x3C && p[1] == 0xFF && p[2] == 0x01)
            {
                f.Kind = LoraKind.LoRaAprs;
                var text = AsText(p, 3);
                f.Summary = text;
                var gt = text.IndexOf('>');
                if (gt > 0 && gt <= 9) f.SourceId = text.Substring(0, gt);
                return;
            }

            // Meshtastic: sync word 0x2B, 16-byte clear header (dest, sender, packet id, flags, channel hash, ...).
            if (f.SyncWord == 0x2B && p.Length >= 16)
            {
                var dest = BitConverter.ToUInt32(p, 0);
                var sender = BitConverter.ToUInt32(p, 4);
                var id = BitConverter.ToUInt32(p, 8);
                f.Kind = LoraKind.Meshtastic;
                f.SourceId = $"!{sender:x8}";
                f.Summary = $"!{sender:x8} → {(dest == 0xFFFFFFFF ? "broadcast" : $"!{dest:x8}")} · id {id:x8} · {Loc.T("canale","channel")} {p[13]:x2} · {p.Length - 16} B";
                return;
            }

            // Plain ASCII is text, not an encrypted LoRaWAN frame - unless the public LoRaWAN sync word says otherwise
            // (a text such as "HELLO..." would otherwise pass the LoRaWAN header checks by chance: 'H' = 0x48 = a valid MHDR).
            var printable = p.Length > 0 && p.All(b => b >= 0x20 && b < 0x7F || b == 0x0A || b == 0x0D);
            if (printable && f.SyncWord != 0x34)
            {
                f.Kind = LoraKind.Text;
                f.Summary = AsText(p, 0);
                return;
            }

            // LoRaWAN: MHDR major version 0, public sync word (or unknown sync + a structure that fits).
            if ((f.SyncWord == null || f.SyncWord == 0x34 || f.SyncWord == 0x12) && TryLoRaWan(f)) return;

            f.Kind = LoraKind.Binary;
            f.Summary = $"{p.Length} B";
        }

        private static bool TryLoRaWan(LoraFrame f)
        {
            var p = f.Payload;
            if (p.Length < 12) return false;
            var mhdr = p[0];
            var mtype = mhdr >> 5;
            if ((mhdr & 0x03) != 0) return false; // RFU bits / major version must be 0

            switch (mtype)
            {
                case 0 when p.Length == 23: // Join Request: AppEUI(8) DevEUI(8) DevNonce(2) MIC(4)
                    f.Kind = LoraKind.LoRaWan;
                    f.SourceId = Convert.ToHexString(p.Skip(9).Take(8).Reverse().ToArray());
                    f.Summary = $"Join request · DevEUI {f.SourceId}";
                    return true;
                case 1 when p.Length == 17 || p.Length == 33: // Join Accept (encrypted)
                    f.Kind = LoraKind.LoRaWan;
                    f.Summary = Loc.T("Join accept (cifrato)", "Join accept (encrypted)");
                    return true;
                case >= 2 and <= 5: // data frames
                    var fctrl = p[5];
                    var foptsLen = fctrl & 0x0F;
                    var idx = 8 + foptsLen;
                    if (idx > p.Length - 4) return false;
                    var devAddr = BitConverter.ToUInt32(p, 1);
                    var fcnt = BitConverter.ToUInt16(p, 6);
                    var up = mtype == 2 || mtype == 4;
                    var confirmed = mtype == 4 || mtype == 5;
                    string port = "-";
                    var payloadLen = 0;
                    if (idx < p.Length - 4)
                    {
                        port = p[idx].ToString();
                        payloadLen = p.Length - 4 - idx - 1;
                    }
                    f.Kind = LoraKind.LoRaWan;
                    f.SourceId = $"{devAddr:X8}";
                    f.Summary = $"{(up ? "Uplink" : "Downlink")}{(confirmed ? Loc.T(" confermato", " confirmed") : "")} · DevAddr {devAddr:X8} · FCnt {fcnt} · FPort {port} · {payloadLen} B {Loc.T("cifrati", "encrypted")}";
                    return true;
                default:
                    return false;
            }
        }

        private static string AsText(byte[] p, int from)
        {
            var sb = new StringBuilder();
            for (var i = from; i < p.Length; i++)
            {
                var b = p[i];
                sb.Append(b >= 0x20 && b < 0x7F || b == '\n' || b == '\r' ? (char)b : '�');
            }
            var s = sb.ToString().Trim();
            return s.Contains('�') ? s.Replace('�', '·') : s;
        }
    }
}
