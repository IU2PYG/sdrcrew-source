using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>
    /// Translated text for the Artemis-Database descriptions (translated once, offline, from database v74 and shipped with the program as
    /// sigid_&lt;code&gt;.json, for example sigid_it.json and sigid_fr.json: name -> { h = hash of the English text it was translated from,
    /// t = translation }). It is used only when the description is still exactly the one that was translated; a signal that is new
    /// or was edited upstream shows its English text. English is the original, so it has no file.
    /// </summary>
    public static class SigIdTranslation
    {
        private sealed class Entry { public string h { get; set; } = ""; public string t { get; set; } = ""; }
        private static readonly Dictionary<string, Dictionary<string, Entry>> _maps = new();
        private static readonly object _gate = new();

        public static string Hash(string en) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(en)))[..12].ToLowerInvariant();

        private static Dictionary<string, Entry> Map(string code)
        {
            lock (_gate)
            {
                if (_maps.TryGetValue(code, out var cached)) return cached;
                var map = new Dictionary<string, Entry>();
                try
                {
                    var asm = typeof(SigIdTranslation).Assembly;
                    var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("sigid_" + code + ".json", StringComparison.OrdinalIgnoreCase));
                    if (name != null)
                    {
                        using var s = asm.GetManifestResourceStream(name)!;
                        map = JsonSerializer.Deserialize<Dictionary<string, Entry>>(s) ?? new();
                    }
                }
                catch { /* no translations: English everywhere */ }
                return _maps[code] = map;
            }
        }

        /// <summary>The description in the language of the interface: translated when available and still matching, else the original.</summary>
        public static string For(string signalName, string english)
        {
            var code = Loc.Code;
            if (code == "en") return english;
            return Map(code).TryGetValue(signalName, out var e) && e.h == Hash(english) && e.t.Length > 0 ? e.t : english;
        }
    }
}
