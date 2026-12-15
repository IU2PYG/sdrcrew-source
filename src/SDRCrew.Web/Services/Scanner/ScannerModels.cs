using System;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services.Scanner
{
    public enum ScannerState { Stopped, Scanning, Verifying, Receiving, WaitResume, Paused }

    // What the channel looks like right now: nothing, only noise, a valid radio signal above the squelch, or a transmission
    // confirmed by the scanner (the signal stayed above the squelch while tuned on the channel).
    public enum SignalClass { None, Noise, Valid, Transmission }

    // One frequency the scanner visits.
    public sealed class ScanTarget
    {
        public long FrequencyHz { get; init; }
        public DemodMode Mode { get; init; } = DemodMode.Nfm;
        // dB above the noise floor the channel must reach to stop the scanner; <= 0 = use the scanner's general squelch
        public int SquelchDb { get; init; }
        public string Name { get; init; } = "";
        public int? MemoryNumber { get; init; }
        public bool Priority { get; init; }
        // sub-audible tone the transmission must carry to be listened to (like a radio's tone squelch); both null = any transmission. With both set, either one is enough
        public double? RequiredCtcssHz { get; init; }
        public int? RequiredDcsCode { get; init; }
        public bool NeedsTone => RequiredCtcssHz != null || RequiredDcsCode != null;
    }

    // One transmission found by the scanner (kept in the history).
    public sealed class ScanHit
    {
        public long Id { get; init; }
        public DateTime StartLocal { get; init; }
        public long FrequencyHz { get; init; }
        public string Name { get; init; } = "";
        public DemodMode Mode { get; init; }
        public double PeakSnrDb { get; set; }
        public double? CtcssHz { get; set; }
        public double CtcssConfidence { get; set; }
        public int? DcsCode { get; set; }
        public bool DcsInverted { get; set; }
        public string DcsAlt { get; set; } = "";
        public double DcsConfidence { get; set; }
        public double DurationSeconds { get; set; }
        public bool Ended { get; set; }
    }

    public sealed record ScannerStatus(
        ScannerState State,
        string StateText,
        long FrequencyHz,
        string Name,
        DemodMode Mode,
        int? MemoryNumber,
        double SnrDb,
        SignalClass Signal,
        bool Held,
        ToneReport Tones,
        string ScanInfo,
        double ResumeCountdownSeconds,
        bool ToneScan,
        bool Priority);

    public sealed record ToneScanResult(long FrequencyHz, bool SignalDetected, ToneReport Tones, double PeakSnrDb, double AnalyzedSeconds);
}
