using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Rtl433
{
    /// <summary>
    /// What a Wireless M-Bus meter (EN 13757-4: water, gas, heat, electricity meters and heat cost allocators on 868 MHz) says, put into words:
    /// the three-letter manufacturer code, the kind of meter and the values of the readings that are not encrypted.
    /// rtl_433 does the radio and the link layer; this only presents what it reports.
    /// </summary>
    public static class WmbusInfo
    {
        public const string Model = "Wireless-MBus";

        // the most common FLAG manufacturer codes (the full list is kept by the FLAG association)
        private static readonly Dictionary<string, string> Manufacturers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["KAM"] = "Kamstrup", ["LUG"] = "Landis+Gyr", ["ELS"] = "Elster", ["ITW"] = "Itron", ["SEN"] = "Sensus", ["DME"] = "Diehl Metering",
            ["EFE"] = "Engelmann", ["TCH"] = "Techem", ["QDS"] = "Qundis", ["BMT"] = "BMETERS", ["ZRI"] = "Zenner", ["HYD"] = "Hydrometer",
            ["SON"] = "Sontex", ["ELV"] = "Elvaco", ["GWF"] = "GWF",
        };

        private static readonly HashSet<string> LinkFields = new(StringComparer.Ordinal)
        {
            "time", "model", "mode", "M", "id", "version", "type", "type_string", "C", "data", "CI", "AC", "ST", "CW", "mic", "mod", "freq", "freq1", "freq2",
            "rssi", "snr", "noise", "ell_ci", "ell_cc", "ell_acc", "payload_encrypted", "channel", "format",
        };

        public static string ManufacturerName(string? code) =>
            code != null && Manufacturers.TryGetValue(code, out var n) ? $"{n} ({code})" : code ?? "";

        public static string TypeText(string? englishType) => englishType switch
        {
            "Water" => Loc.T("Acqua", "Water"),
            "Warm Water" => Loc.T("Acqua calda", "Warm water"),
            "Gas" => Loc.T("Gas", "Gas"),
            "Heat" => Loc.T("Calore", "Heat"),
            "Electricity" => Loc.T("Elettricità", "Electricity"),
            "Heat Cost Allocator" => Loc.T("Ripartitore costi calore", "Heat cost allocator"),
            "Cooling load meter" => Loc.T("Freddo", "Cooling"),
            "Heat/Cooling load meter" => Loc.T("Caldo/freddo", "Heat/cooling"),
            "Steam" => Loc.T("Vapore", "Steam"),
            "Oil" => Loc.T("Olio", "Oil"),
            "Compressed Air" => Loc.T("Aria compressa", "Compressed air"),
            null or "" => Loc.T("contatore", "meter"),
            _ => englishType,
        };

        /// <summary>The readings of a telegram that rtl_433 decoded from its payload (volume, energy, flow...), as "name: value" text.</summary>
        public static List<string> Values(Rtl433Reading r)
        {
            var result = new List<string>();
            if (r.ExtraFields == null) return result;
            foreach (var kv in r.ExtraFields)
            {
                if (LinkFields.Contains(kv.Key)) continue;
                var v = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : kv.Value.ToString();
                if (!string.IsNullOrWhiteSpace(v)) result.Add($"{kv.Key}: {v}");
            }
            return result;
        }

        public static string Text(Rtl433Reading r, string key)
        {
            if (r.ExtraFields != null && r.ExtraFields.TryGetValue(key, out var e))
                return e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ToString();
            return "";
        }

        /// <summary>One line for the device list: "Water · Kamstrup (KAM) · volume 56341.200 m3".</summary>
        public static string Summary(Rtl433Reading r)
        {
            var parts = new List<string> { TypeText(Text(r, "type_string")) };
            var m = Text(r, "M");
            if (m.Length > 0) parts.Add(ManufacturerName(m));
            if (Text(r, "payload_encrypted").Length > 0) parts.Add(Loc.T("dati cifrati", "encrypted data"));
            else
            {
                var values = Values(r);
                parts.AddRange(values.Take(2));
            }
            return string.Join("  ·  ", parts.Where(p => p.Length > 0));
        }
    }
}
