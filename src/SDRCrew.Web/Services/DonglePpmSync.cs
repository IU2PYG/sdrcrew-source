using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// The frequency error (ppm) belongs to the dongle, not to the tab: a cheap dongle needs about +75, a TCXO one about 0, and a wrong
    /// value shifts every signal out of its channel filter (APRS at 144.8 MHz: 77 ppm is 11 kHz off, nothing is decoded). Each tab keeps
    /// its own DeviceIndex and ppm in its settings file, so swapping or unplugging a dongle left the old numbers behind. At start-up this
    /// remembers which dongle (by serial number) each tab used and what ppm that dongle needs, then fixes the files before any tab reads them:
    ///  - a tab whose dongle is now at another index follows it; one whose dongle is gone takes the dongle that is plugged in;
    ///  - a tab on a different dongle than before gets that dongle's ppm; a ppm edited by the user (differs from the dongle's) becomes the
    ///    dongle's ppm and is passed to every other tab on the same dongle.
    /// Memory: dongle_ppm.json in the settings folder.
    /// </summary>
    public static class DonglePpmSync
    {
        private static readonly string[] PpmKeys = { "PpmError", "FrequencyCorrectionPpm" };
        private static readonly string[] GenericSerials = { "", "0", "00000000", "00000001", "0000001", "12345678" };

        private sealed class Memory
        {
            /// <summary>Dongle -> the ppm every tab on it uses.</summary>
            public Dictionary<string, int> Ppm { get; set; } = new();
            /// <summary>Settings file -> the dongle it used when it was last looked at.</summary>
            public Dictionary<string, string> Modules { get; set; } = new();
            /// <summary>Settings file -> the dongle index it held then: a different one now means the user chose another dongle.</summary>
            public Dictionary<string, int> Indexes { get; set; } = new();
        }

        /// <summary>Identity of a dongle: its serial number, unless it is one of the serials many dongles share (then the whole USB description).</summary>
        public static string IdentityOf(string description, string serial)
            => GenericSerials.Contains(serial.Trim()) ? description : "SN:" + serial.Trim();

        public static void RunAtStartup(Action<string>? log = null)
        {
            try
            {
                if (!RtlSdrNative.IsAvailable) return;
                var count = (int)RtlSdrNative.rtlsdr_get_device_count();
                var devices = new List<(int Index, string Id)>();
                for (var i = 0; i < count; i++)
                    if (RtlSdrNative.UsbStrings((uint)i) is { } u) devices.Add((i, IdentityOf(u.Description, u.Serial)));
                Run(devices, Rtl433SettingsStore.AppDataDir, log ?? Console.WriteLine);
            }
            catch (Exception ex) { try { (log ?? Console.WriteLine)("[dongle] " + ex.Message); } catch { } }
        }

        public static void Run(IReadOnlyList<(int Index, string Id)> devices, string dir, Action<string> log)
        {
            if (devices.Count == 0 || !Directory.Exists(dir)) return;      // nothing plugged in: leave everything as it is
            // two dongles with the same identity (the same serial number, or the same description with a generic one: a pair bought together is often
            // flashed with one serial) would be taken for one: the second one gets "#2", the third "#3", in the order the system lists them
            var seen = new Dictionary<string, int>();
            var unique = new List<(int Index, string Id)>();
            foreach (var (index, id) in devices)
            {
                seen[id] = seen.TryGetValue(id, out var k) ? k + 1 : 1;
                unique.Add((index, seen[id] == 1 ? id : id + " #" + seen[id]));
            }
            devices = unique;
            var memPath = Path.Combine(dir, "dongle_ppm.json");
            var mem = new Memory();
            try { if (File.Exists(memPath)) mem = JsonSerializer.Deserialize<Memory>(File.ReadAllText(memPath)) ?? new Memory(); } catch { }
            var opts = new JsonSerializerOptions { WriteIndented = true };
            var firstRun = mem.Modules.Count == 0;
            var seeded = new HashSet<string>(mem.Ppm.Keys);

            var items = new List<(string Path, string Name, JsonObject Obj, string Id, int Index, string? PpmKey, bool IndexChanged)>();
            foreach (var path in Directory.GetFiles(dir, "*_settings.json").OrderBy(File.GetLastWriteTimeUtc))
            {
                JsonObject? obj;
                try { obj = JsonNode.Parse(File.ReadAllText(path)) as JsonObject; } catch { continue; }
                if (obj == null || obj["DeviceIndex"] is not JsonValue dv || !dv.TryGetValue<int>(out var idx) || idx >= 60) continue;   // 60+ = recordings, network, Perseus, Airspy/HackRF/SDRplay (no RTL crystal)
                var name = Path.GetFileName(path);

                mem.Modules.TryGetValue(name, out var remembered);
                if (remembered != null && mem.Indexes.TryGetValue(name, out var lastIdx) && lastIdx != idx) remembered = null;   // the user picked a dongle: that one it is
                var atIndex = devices.Where(d => d.Index == idx).Select(d => ((int, string)?)d).FirstOrDefault();
                int newIdx; string id;
                if (remembered != null && devices.FirstOrDefault(d => d.Id == remembered) is { Id: not null } same && same.Id == remembered)
                { newIdx = same.Index; id = remembered; }                                            // its dongle is there, maybe at another index
                else if (devices.Count == 1 || atIndex == null)
                { newIdx = devices[0].Index; id = devices[0].Id; }                                   // its dongle is gone: the one plugged in
                else { newIdx = atIndex.Value.Item1; id = atIndex.Value.Item2; }

                var key = PpmKeys.FirstOrDefault(k => obj[k] is JsonValue);
                var dongleChanged = remembered != id;
                if (key != null && obj[key] is JsonValue pv && pv.TryGetValue<double>(out var curD))
                {
                    var cur = (int)Math.Round(curD);
                    if (firstRun && !seeded.Contains(id)) mem.Ppm[id] = cur;                          // very first run: the tabs' values are the best guess, the most recently saved tab (last in the loop) wins
                    else if (!mem.Ppm.TryGetValue(id, out var known)) mem.Ppm[id] = 0;                // a dongle never seen later on: 0, what a TCXO dongle needs (the others get calibrated)
                    else if (!dongleChanged && cur != known) mem.Ppm[id] = cur;                      // same dongle, value changed: the user set it
                }
                items.Add((path, name, obj, id, newIdx, key, newIdx != idx));
            }

            foreach (var it in items)
            {
                var changed = false; var notes = new List<string>();
                if (it.IndexChanged) { it.Obj["DeviceIndex"] = it.Index; changed = true; notes.Add($"dongle #{it.Index}"); }
                if (it.PpmKey != null && mem.Ppm.TryGetValue(it.Id, out var target) && it.Obj[it.PpmKey] is JsonValue v)
                {
                    var has = v.TryGetValue<double>(out var cur) ? cur : double.NaN;
                    if (double.IsNaN(has) || Math.Abs(has - target) > 0.5) { it.Obj[it.PpmKey] = target; changed = true; notes.Add($"ppm {has:0.#} -> {target}"); }
                }
                mem.Modules[it.Name] = it.Id;
                mem.Indexes[it.Name] = it.Index;
                if (!changed) continue;
                try { File.WriteAllText(it.Path, it.Obj.ToJsonString(opts)); log($"[dongle] {it.Name}: {string.Join(", ", notes)} ({it.Id})"); } catch { }
            }
            try { File.WriteAllText(memPath, JsonSerializer.Serialize(mem, opts)); } catch { }
        }
    }
}
