using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class SpectrumSettings
    {
        public int DeviceIndex { get; set; }
        /// <summary>Compress IQ recordings while they are made.</summary>
        public bool CompressIqRecording { get; set; }
        public long FrequencyHz { get; set; } = 100_000_000;
        public DemodMode Mode { get; set; } = DemodMode.Wfm;

        // VFO memory slots (A/B).
        public long SlotAHz { get; set; } = 100_000_000;
        public long SlotBHz { get; set; } = 100_000_000;
        public string ActiveSlot { get; set; } = "A";

        // Source (tuner) settings.
        public int DirectSamplingMode { get; set; }
        public bool OffsetTuning { get; set; }
        public bool RtlAgc { get; set; }
        public bool TunerAgc { get; set; } = true;
        public int ManualGainTenthsDb { get; set; } = 364;
        public int FrequencyCorrectionPpm { get; set; }
        // HackRF One card: the three analogue gain stages (the documented starting point is amp off, IF 16, baseband 16) and the antenna supply
        public bool HackrfAmp { get; set; }
        public int HackrfLnaDb { get; set; } = 16;
        public int HackrfVgaDb { get; set; } = 16;
        public bool HackrfAntennaPower { get; set; }
        public int HackrfRateIndex { get; set; }   // 0..3 = 2.048, 4.096, 8.192, 16.384 MS/s: the displayed span; audio and decoders stay at 2.048
        public bool KnownMarkers { get; set; }   // mark on the panadapter the frequencies of the signal database that fall in the window
        public bool AutoIdentify { get; set; }   // measure and look up a signal that stays on one frequency, off by default

        // Tuning step (Hz), squelch (0 = off .. 100) and channel bandwidth per demodulation mode (Hz, missing = mode default).
        public long StepHz { get; set; } = 12_500;
        public int SquelchPercent { get; set; }
        public System.Collections.Generic.Dictionary<DemodMode, int> BandwidthHz { get; set; } = new();
        public System.Collections.Generic.Dictionary<DemodMode, int> ShiftHz { get; set; } = new();   // CW / FSK passband shift
        public int CwPitchHz { get; set; } = 700;
        public int FskPitchHz { get; set; } = 1000;

        // S-meter calibration offset (dB) added to the estimated dBm - the dongle has no absolute reference.
        public int SMeterCalDb { get; set; }

        // AF DSP chain (see Demodulator.cs): Notch, Contour, Noise Blanker, DNR.
        public bool NotchEnabled { get; set; }
        public double NotchFrequencyHz { get; set; } = 1_000;
        public bool ContourEnabled { get; set; }
        public double ContourFrequencyHz { get; set; } = 1_600;
        public double ContourGainDb { get; set; } = -12;
        public int NoiseBlankerLevel { get; set; }
        public int DnrLevel { get; set; }
        /// <summary>Audio AGC switched off: the sound then follows the RF gain (and the signal) instead of being levelled.</summary>
        public bool AgcOff { get; set; }
        /// <summary>Fixed audio gain in dB used while the AGC is off.</summary>
        public int ManualAfGainDb { get; set; } = 40;
        public int NeuralLevel { get; set; }   // neural noise suppression (RNNoise), 0 = off

        // Own QTH Maidenhead locator, for the Digitale decode table's "Distanza" column and the
        // Statistiche tab (see MaidenheadLocator/GeoDistance in AdsbSettings.cs) - optional, distance
        // just stays blank without it.
        public string? MyLocator { get; set; }

        // Display / audio.
        public int DbRange { get; set; } = 55;
        public int PaletteIndex { get; set; }            // 0..15, see PanPalettes
        public bool Display3D { get; set; }              // 3D waterfall instead of spectrum + flat waterfall
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }
    }

    /// <summary>Persists <see cref="SpectrumSettings"/> under %AppData%\SDRCrew.</summary>
    public class SpectrumSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "spectrum_settings.json");
        private readonly object _lock = new();
        private SpectrumSettings? _cached;

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };

        public SpectrumSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<SpectrumSettings>(File.ReadAllText(_path), Options);
                }
                catch { /* corrupt file - defaults */ }
                return _cached ??= new SpectrumSettings();
            }
        }

        public void Save(SpectrumSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options)); } catch { /* best effort */ }
            }
        }
    }
}
