using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>What a valid FAC block says (ES 201 980 6.3): the channel parameters and the first service.</summary>
    internal sealed class DrmFacInfo
    {
        public int FrameId, Occupancy, ServiceCount, ShortId, Language, Descriptor;
        public bool LongInterleaver, SdcIs4Qam, AudioService, CaUsed;
        public int MscMode;                 // 0 64-QAM SM, 1 64-QAM HM mix, 2 64-QAM HM sym, 3 16-QAM SM
        public uint ServiceId;
        public override string ToString() => $"frame {FrameId}, occupancy {Occupancy}, {(LongInterleaver ? "long" : "short")} interleaver, MSC mode {MscMode}, SDC {(SdcIs4Qam ? "4" : "16")}-QAM, {ServiceCount} service code, id {ServiceId:X6} short {ShortId}, {(AudioService ? "audio" : "data")}, language {Language}";
    }

    /// <summary>The FAC channel: 65 four-QAM cells -> 130 soft bits -> deinterleave -> Viterbi (rate 0.6) -> energy dispersal removed -> 72 bits with CRC-8.</summary>
    internal static class DrmFac
    {
        private static readonly int[] Steps = DrmCoding.PunctureSteps(0, 72, 0, DrmMlcTables.CodRateCombFDC4SM, true, 0, 0, 0);
        private static readonly int[] Table = DrmCoding.InterleaverTable(130, 21);

        /// <summary>Decodes one FAC block from its 65 equalised cells times the conjugate channel (so that the real/imaginary parts are proportional to the soft bits).</summary>
        public static bool TryDecode(Complex[] cells, out DrmFacInfo? info, out byte[] bits, double[]? weights = null)
        {
            info = null; var llr = new double[130];
            for (var i = 0; i < 65; i++) { var w = weights != null ? weights[i] : 1.0; llr[2 * i] = cells[i].Real * w; llr[2 * i + 1] = cells[i].Imaginary * w; }       // bit 0 = positive; first bit of a cell on the real axis, second on the imaginary one
            var d = new double[130];
            for (var i = 0; i < 130; i++) d[Table[i]] = llr[i];
            bits = DrmCoding.Viterbi(d, Steps, out _);
            DrmCoding.Disperse(bits);
            var crc = DrmCoding.Crc(bits, 64, 8); uint got = 0; for (var i = 64; i < 72; i++) got = got << 1 | bits[i];
            if (crc != got) return false;
            info = Parse(bits); return true;
        }

        private static DrmFacInfo Parse(byte[] b)
        {
            var p = 0; int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = v << 1 | b[p++]; return v; }
            var f = new DrmFacInfo(); Get(1); var id = Get(2); f.FrameId = id == 3 ? 0 : id; f.Occupancy = Get(4); f.LongInterleaver = Get(1) == 0; f.MscMode = Get(2); f.SdcIs4Qam = Get(1) == 1;
            f.ServiceCount = Get(4); Get(3); Get(2); f.ServiceId = (uint)Get(24); f.ShortId = Get(2); f.CaUsed = Get(1) == 1; f.Language = Get(4); f.AudioService = Get(1) == 0; f.Descriptor = Get(5);
            return f;
        }
    }
}
