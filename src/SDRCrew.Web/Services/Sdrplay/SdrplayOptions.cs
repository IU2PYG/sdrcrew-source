using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Sdrplay
{
    /// <summary>The SDRplay receiver options that are not tied to one tab: the broadcast (MW/FM) notch, the DAB notch, the
    /// bias-T (antenna power), the antenna / port, the hardware sample rate, the reference clock output and the ppm correction.
    /// One setting for the whole program, kept in %AppData%\SDRCrew\sdrplay_options.json and applied to the receiver at start and live
    /// when it changes. Notches and bias-T are off by default: the FM and DAB modules need those bands.</summary>
    public static class SdrplayOptions
    {
        private sealed class Dto
        {
            public bool BroadcastNotch { get; set; } public bool DabNotch { get; set; } public bool BiasT { get; set; }
            public int Antenna { get; set; } public double HwRateHz { get; set; } public bool RefClockOut { get; set; } public double Ppm { get; set; }
        }

        private static readonly string PathName = Path.Combine(Rtl433SettingsStore.AppDataDir, "sdrplay_options.json");
        private static readonly object Lock = new();
        private static bool _broadcastNotch, _dabNotch, _biasT, _refClockOut, _loaded;
        private static int _antenna;
        private static double _hwRateHz, _ppm;

        public static event Action? Changed;
        /// <summary>Raised when a new RSP model is seen (the antenna list of the Sources tab depends on it).</summary>
        public static event Action? ModelsChanged;

        public static bool BroadcastNotch { get { Ensure(); return _broadcastNotch; } set => Set(ref _broadcastNotch, value); }
        public static bool DabNotch { get { Ensure(); return _dabNotch; } set => Set(ref _dabNotch, value); }
        public static bool BiasT { get { Ensure(); return _biasT; } set => Set(ref _biasT, value); }
        public static bool RefClockOut { get { Ensure(); return _refClockOut; } set => Set(ref _refClockOut, value); }
        /// <summary>Index into <see cref="AntennaNames"/> of the model: 0, 1, 2 (RSP2: A, B, Hi-Z; RSPduo: tuner 1 50 ohm, tuner 1 Hi-Z, tuner 2 50 ohm; RSPdx: A, B, C).</summary>
        public static int Antenna { get { Ensure(); return _antenna; } set => Set(ref _antenna, value); }
        /// <summary>Hardware sample rate in Hz, 0 = automatic (what the module asks, at least 2 MS/s).</summary>
        public static double HwRateHz { get { Ensure(); return _hwRateHz; } set => Set(ref _hwRateHz, value); }
        public static double Ppm { get { Ensure(); return _ppm; } set => Set(ref _ppm, Math.Clamp(value, -500, 500)); }

        private static readonly HashSet<byte> Seen = new();
        /// <summary>The model codes (hwVer) of the RSPs seen so far in this run.</summary>
        public static IReadOnlyCollection<byte> SeenModels { get { lock (Lock) return new List<byte>(Seen); } }
        public static void NoteModel(byte hwVer)
        {
            lock (Lock) { if (!Seen.Add(hwVer)) return; }
            ModelsChanged?.Invoke();
        }

        /// <summary>The selectable antennas / ports of a model; empty when the model has no choice (RSP1, RSP1A, RSP1B).</summary>
        public static string[] AntennaNames(byte hwVer) => hwVer switch
        {
            2 => new[] { "Antenna A", "Antenna B", "Hi-Z" },
            3 => new[] { "Tuner 1 50 ohm", "Tuner 1 Hi-Z", "Tuner 2 50 ohm" },
            4 or 7 => new[] { "Antenna A", "Antenna B", "Antenna C" },
            _ => Array.Empty<string>(),
        };

        private static void Ensure()
        {
            lock (Lock)
            {
                if (_loaded) return;
                _loaded = true;
                try
                {
                    if (!File.Exists(PathName)) return;
                    var d = JsonSerializer.Deserialize<Dto>(File.ReadAllText(PathName));
                    if (d == null) return;
                    _broadcastNotch = d.BroadcastNotch; _dabNotch = d.DabNotch; _biasT = d.BiasT;
                    _antenna = Math.Clamp(d.Antenna, 0, 2); _hwRateHz = d.HwRateHz; _refClockOut = d.RefClockOut; _ppm = d.Ppm;
                }
                catch { /* corrupt file: defaults */ }
            }
        }

        private static void Set<T>(ref T field, T value) where T : IEquatable<T>
        {
            Ensure();
            lock (Lock)
            {
                if (field.Equals(value)) return;
                field = value;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
                    File.WriteAllText(PathName, JsonSerializer.Serialize(new Dto
                    {
                        BroadcastNotch = _broadcastNotch, DabNotch = _dabNotch, BiasT = _biasT,
                        Antenna = _antenna, HwRateHz = _hwRateHz, RefClockOut = _refClockOut, Ppm = _ppm,
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch { /* best effort */ }
            }
            Changed?.Invoke();
        }
    }
}
