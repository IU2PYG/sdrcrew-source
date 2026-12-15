using System.Collections.Generic;

namespace SDRCrew.Web.Models.Dab
{
    public sealed record DabServiceRow(uint SId, string Label, int? SubChannelId, bool IsDataService, int? AudioServiceComponentType)
    {
        /// <summary>Audio Service Component Type 63 = DAB+ (HE-AAC).</summary>
        public bool IsDabPlus => AudioServiceComponentType == 63;
        /// <summary>Audio Service Component Type 0 = classic DAB (MPEG Layer II), also listenable (native decoder).</summary>
        public bool IsClassic => AudioServiceComponentType == 0;
        public bool CanListen => IsDabPlus || IsClassic;
    }

    /// <summary>One line of the multiplex view: what a service takes of the ensemble.</summary>
    public sealed record DabMultiplexRow(uint SId, string Label, int SubChannelId, int BitRateKbps, string Protection, int StartCu, int LengthCu, bool IsDataService, int? ProgrammeType);

    /// <summary>Typed copy of what the "dab.status" SSE event carries, for native (in-process) consumers.</summary>
    public sealed record DabStatusSnapshot(
        int DeviceIndex,
        string ChannelLabel,
        long CenterFrequencyHz,
        bool SyncLocked,
        double SyncConfidence,
        int FramesDecoded,
        double FrequencyOffsetHz,
        int AppliedPpmCorrection,
        int FibsOk,
        int FibsFailed,
        int EnsembleId,
        string? EnsembleLabel,
        IReadOnlyList<DabServiceRow> Services,
        uint? ListeningSId,
        bool ListeningResolved,
        bool StreamRunning,
        string DynamicLabel,
        int SlideVersion,
        int? BitRateKbps,
        double AudioSeconds = 0,
        double ConcealedSeconds = 0,
        int Resyncs = 0,
        int CatchUps = 0,
        int? ProgrammeType = null,
        string? ItemTitle = null,
        string? ItemArtist = null,
        System.DateTime? NetworkTime = null,
        IReadOnlyList<SDRCrew.Web.Services.Dab.DabTransmitter>? Transmitters = null,
        IReadOnlyList<DabMultiplexRow>? Multiplex = null,
        IReadOnlyList<int>? AlsoDabKhz = null, IReadOnlyList<int>? AlsoFmKhz = null,
        double? SnrDb = null, float[]? Constellation = null, float[]? Impulse = null,
        byte[]? Logo = null);
}
