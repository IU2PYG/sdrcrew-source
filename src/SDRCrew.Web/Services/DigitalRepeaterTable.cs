using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services
{
    // Italian digital-voice repeater directory (DMR/D-STAR/YSF-Fusion), sourced from a CSV the
    // user exported themselves via iz8wnh.it's own "export to CSV" feature (an SDRuno memory-bank
    // .s1b file, itself plain CSV: freq,enabled,mode,name,,,bandwidth,antenna - "name" encodes
    // "<MODE>-<CALLSIGN>", e.g. "DMR-IZ6BGQ4"). iz8wnh.it's site carries an explicit copyright
    // notice against scraping/cloning its own (undocumented, internal) data endpoint, so this
    // project deliberately does NOT auto-fetch from it the way DmrUserDirectory does from
    // RadioID.net's sanctioned bulk-dump page - the user did that export by hand through the
    // site's own intended CSV-download feature, and this is a one-time import of that file for
    // local, personal use in their own receiver, not an automated re-scrape.
    //
    // 687 entries as imported: 296 DMR, 236 C4FM (YSF/System Fusion), 154 D-STAR, 1 APRS packet
    // (144.800MHz, the standard European APRS frequency - harmless to keep, dsd-neo's digital
    // voice auto-hunt simply won't decode it).
    public static class DigitalRepeaterTable
    {
        public static readonly IReadOnlyList<DigitalRepeaterInfo> All = Load();

        private static IReadOnlyList<DigitalRepeaterInfo> Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "data", "digital_repeaters_italy.csv");
            if (!File.Exists(path)) return Array.Empty<DigitalRepeaterInfo>();

            var list = new List<DigitalRepeaterInfo>();
            using var reader = new StreamReader(path);
            reader.ReadLine(); // header: FrequencyHz,Mode,Callsign
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var fields = line.Split(',');
                if (fields.Length < 3) continue;
                if (!long.TryParse(fields[0], out var freq)) continue;
                list.Add(new DigitalRepeaterInfo { FrequencyHz = freq, Mode = fields[1], Callsign = fields[2] });
            }
            return list.OrderBy(r => r.Callsign).ThenBy(r => r.FrequencyHz).ToList();
        }
    }

    public struct DigitalRepeaterInfo
    {
        public long FrequencyHz;
        public string Mode; // "DMR", "C4FM" (YSF/Fusion), "DS" (D-STAR), or "PK" (APRS packet)
        public string Callsign;
    }
}
