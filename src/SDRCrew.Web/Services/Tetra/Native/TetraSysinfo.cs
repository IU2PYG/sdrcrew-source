using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// SYSINFO broadcast PDU (EN 300 392-2 clause 21.4.4.1, table 21.65) with the D-MLE-SYSINFO part (clause 18.4.2.2, tables 18.19 and 18.26): the cell's main carrier,
    /// access parameters, location area and the services it offers. The carrier frequency follows TS 100 392-15 (tables 1 and 2, equations in clause 4).
    /// </summary>
    public sealed record TetraSysinfo(int MainCarrier, int FrequencyBand, int Offset, int DuplexSpacingCode, bool ReverseOperation, int CommonSecondaryControl,
        int MsTxPwrMaxCell, int RxLevAccessMin, int AccessParameter, int RadioDownlinkTimeout, bool HyperframeNotCipherKey, int HyperframeOrKeyId, int OptionalFieldFlag,
        int LocationArea, int SubscriberClass, int ServiceDetails)
    {
        public static bool IsSysinfo(byte[] mac) => mac.Length >= 4 && mac[0] == 1 && mac[1] == 0 && mac[2] == 0 && mac[3] == 0;

        public static TetraSysinfo? Parse(byte[] b)
        {
            if (b.Length < 124 || !IsSysinfo(b)) return null;
            var pos = 4;
            int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | b[pos++]; return v; }
            var carrier = Get(12); var band = Get(4); var offset = Get(2); var duplex = Get(3); var reverse = Get(1) == 1; var sccch = Get(2);
            var txp = Get(3); var rxl = Get(4); var acc = Get(4); var timeout = Get(4); var flag = Get(1) == 0 ? false : true; var hf = Get(16); var opt = Get(2);
            Get(20);                                  // optional field (default access code A / extended services / TS_COMMON_FRAMES): not interpreted here
            var la = Get(14); var cls = Get(16); var svc = Get(12);
            return new TetraSysinfo(carrier, band, offset, duplex, reverse, sccch, txp, rxl, acc, timeout, flag, hf, opt, la, cls, svc);
        }

        /// <summary>Offset in Hz from the 2-bit code: 00 = 0, 01 = +6,25 kHz, 10 = -6,25 kHz, 11 = +12,5 kHz.</summary>
        public double OffsetHz => Offset switch { 1 => 6250, 2 => -6250, 3 => 12500, _ => 0 };

        /// <summary>Downlink main carrier = base frequency (band x 100 MHz) + carrier x 25 kHz + offset.</summary>
        public long DownlinkHz => (long)(FrequencyBand * 100_000_000L + MainCarrier * 25_000L + OffsetHz);

        /// <summary>Duplex spacing in MHz (TS 100 392-15 table 2), or null when the code is reserved or defined by other means.</summary>
        public double? DuplexSpacingMHz
        {
            get
            {
                if (DuplexSpacingCode == 2) return 0;
                return (FrequencyBand, DuplexSpacingCode) switch
                {
                    (1, 0) => 1.6, (1, 1) => 4.5,
                    (2, 0) => 10, (5, 0) => 10, (6, 0) => 10,
                    (3, 0) => 10, (3, 1) => 36, (3, 3) => 8, (3, 4) => 18,
                    (4, 0) => 10, (4, 1) => 7, (4, 3) => 8, (4, 4) => 5, (4, 5) => 9.5,
                    (6, 4) => 30, (7, 4) => 30,
                    (8, 1) => 45, (8, 3) => 18,
                    (9, 1) => 45, (9, 3) => 18, (9, 4) => 39,
                    _ => null,
                };
            }
        }

        public long? UplinkHz => DuplexSpacingMHz is { } d ? DownlinkHz + (long)(d * 1e6) * (ReverseOperation ? 1 : -1) : null;

        // BS service details, table 18.26 (bit order: first bit = bit 11)
        private bool Svc(int index) => ((ServiceDetails >> (11 - index)) & 1) == 1;
        public bool RegistrationMandatory => Svc(0);
        public bool PriorityCell => Svc(2);
        public bool Migration => Svc(4);
        public bool SystemWideServices => Svc(5);
        public bool VoiceService => Svc(6);
        public bool CircuitModeData => Svc(7);
        public bool SndcpService => Svc(9);
        public bool AirInterfaceEncryption => Svc(10);
        public bool AdvancedLink => Svc(11);

        public override string ToString() =>
            $"DL {DownlinkHz / 1e6:0.0000} MHz UL {(UplinkHz is { } u ? (u / 1e6).ToString("0.0000") : "?")} MHz, LA {LocationArea}, voice {VoiceService}, data {CircuitModeData}, SNDCP {SndcpService}, air encryption {AirInterfaceEncryption}, registration {RegistrationMandatory}";
    }
}
