using System;
using System.IO;
using System.Text.Json;

namespace SDRCrew.Web.Services.Soapy
{
    /// <summary>
    /// The HackRF One gain stages and antenna supply, one setting for the whole program: every tab that can use the HackRF shows the
    /// same card, and the Soapy server applies these values to whichever client is connected (also while it is running).
    /// </summary>
    public static class HackrfStages
    {
        private sealed class Data
        {
            public bool Amp { get; set; }
            public int LnaDb { get; set; } = 16;
            public int VgaDb { get; set; } = 16;
            public bool AntennaPower { get; set; }
        }

        private static readonly object Gate = new();
        private static readonly string FilePath = Path.Combine(AppPaths.UserDataDir, "hackrf_stages.json");
        private static Data _d;

        /// <summary>False until the settings were saved once (the SDR tab then hands over what it had stored before).</summary>
        public static bool Exists { get; private set; }

        static HackrfStages()
        {
            _d = Load(out var exists);
            Exists = exists;
        }

        /// <summary>Raised after any change, from whichever thread made it.</summary>
        public static event Action? Changed;

        public static bool Amp => _d.Amp;
        public static int LnaDb => _d.LnaDb;
        public static int VgaDb => _d.VgaDb;
        public static bool AntennaPower => _d.AntennaPower;

        public static void Set(bool amp, int lnaDb, int vgaDb, bool antennaPower)
        {
            lock (Gate)
            {
                if (_d.Amp == amp && _d.LnaDb == lnaDb && _d.VgaDb == vgaDb && _d.AntennaPower == antennaPower) return;
                _d = new Data { Amp = amp, LnaDb = Math.Clamp(lnaDb, 0, 40), VgaDb = Math.Clamp(vgaDb, 0, 62), AntennaPower = antennaPower };
                Exists = true;
                try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(_d)); } catch { }
            }
            Changed?.Invoke();
        }

        /// <summary>True for the receivers that are a HackRF: the connected ones and the "not connected" entry of the lists.</summary>
        public static bool IsHackrfIndex(int deviceIndex) =>
            deviceIndex == 92 || (SoapyDevices.IsSoapyIndex(deviceIndex) && SourceLimits.For(deviceIndex).Name == "HackRF");

        private static Data Load(out bool exists)
        {
            exists = false;
            try
            {
                if (File.Exists(FilePath) && JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)) is { } d) { exists = true; return d; }
            }
            catch { /* corrupt file: defaults */ }
            return new Data();
        }
    }
}
