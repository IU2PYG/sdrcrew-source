using System.Collections.Generic;

namespace SDRCrew.Web.Services.Dab
{
    // DAB+ superframe parsing after Reed-Solomon correction (ETSI TS 102 563 clause 6.2/7): the
    // 110*RSDims-byte RS-corrected superframe carries stream parameters (audio profile: HE-AACv2
    // SBR/PS flags, sample rate, mono/stereo) in its first few bytes, followed by a fixed number
    // of Access Units (AUs, one raw AAC frame each) whose boundaries are given by a small offset
    // table that depends on which of the 4 (dacRate, sbrFlag) combinations is signalled. Ported
    // directly from dab-cmdline's mp4processor.cpp (`processSuperframe`), the same reference every
    // other MSC component was cross-validated against (README "Aggiornamento 22").
    public readonly struct DabAudioStreamParams
    {
        public readonly bool DacRate; // true = 48kHz core, false = 32kHz core
        public readonly bool SbrFlag; // Spectral Band Replication present (HE-AAC)
        public readonly bool AacChannelMode; // true = stereo
        public readonly bool PsFlag; // Parametric Stereo present (HE-AACv2)
        public readonly int MpegSurround;
        public readonly int CoreSrIndex;
        public readonly int CoreChConfig;
        public readonly int ExtensionSrIndex;

        public DabAudioStreamParams(bool dacRate, bool sbrFlag, bool aacChannelMode, bool psFlag, int mpegSurround)
        {
            DacRate = dacRate; SbrFlag = sbrFlag; AacChannelMode = aacChannelMode; PsFlag = psFlag; MpegSurround = mpegSurround;
            CoreSrIndex = dacRate ? (sbrFlag ? 6 : 3) : (sbrFlag ? 8 : 5);
            CoreChConfig = aacChannelMode ? 2 : 1;
            ExtensionSrIndex = dacRate ? 3 : 5;
        }
    }

    // One decoded AAC access unit plus, when present, its PAD (Programme-Associated Data)
    // bytes - DLS/MOT Slideshow data riding along inside a DSE (Data Stream Element) the AAC
    // decoder itself will transparently skip over, so Frame is handed to the LATM framer
    // unmodified; Pad is only ever additionally inspected by DabPadHandler.
    public readonly struct DabAccessUnit
    {
        public readonly byte[] Frame;
        public readonly byte[]? Pad;
        public DabAccessUnit(byte[] frame, byte[]? pad) { Frame = frame; Pad = pad; }
    }

    public static class DabSuperframeParser
    {
        // outVector: the RS-corrected superframe (RSDims*110 bytes - firecode's own 16 bits plus 1
        // unused bit occupy the first 2 bytes + 1 bit, stream parameters start at bit 17).
        // Returns the raw AAC access units (CRC-validated - a failing AU is simply omitted, same
        // as dab-cmdline's own silent skip) plus the stream parameters needed to wrap each AU for
        // an AAC decoder (sample rate / channel config / SBR presence).
        public static List<DabAccessUnit> ExtractAccessUnits(byte[] outVector, out DabAudioStreamParams streamParams, bool keepLost = false)
        {
            var dacRate = ((outVector[2] >> 6) & 1) != 0;
            var sbrFlag = ((outVector[2] >> 5) & 1) != 0;
            var aacChannelMode = ((outVector[2] >> 4) & 1) != 0;
            var psFlag = ((outVector[2] >> 3) & 1) != 0;
            var mpegSurround = outVector[2] & 7;
            streamParams = new DabAudioStreamParams(dacRate, sbrFlag, aacChannelMode, psFlag, mpegSurround);

            int numAus;
            var auStart = new int[7];
            var combo = (dacRate ? 2 : 0) + (sbrFlag ? 1 : 0);
            switch (combo)
            {
                case 0:
                    numAus = 4;
                    auStart[0] = 8;
                    auStart[1] = outVector[3] * 16 + (outVector[4] >> 4);
                    auStart[2] = (outVector[4] & 0xf) * 256 + outVector[5];
                    auStart[3] = outVector[6] * 16 + (outVector[7] >> 4);
                    auStart[4] = outVector.Length; // "110*(bitRate/8)" - caller passes exactly that length
                    break;
                case 1:
                    numAus = 2;
                    auStart[0] = 5;
                    auStart[1] = outVector[3] * 16 + (outVector[4] >> 4);
                    auStart[2] = outVector.Length;
                    break;
                case 2:
                    numAus = 6;
                    auStart[0] = 11;
                    auStart[1] = outVector[3] * 16 + (outVector[4] >> 4);
                    auStart[2] = (outVector[4] & 0xf) * 256 + outVector[5];
                    auStart[3] = outVector[6] * 16 + (outVector[7] >> 4);
                    auStart[4] = (outVector[7] & 0xf) * 256 + outVector[8];
                    auStart[5] = outVector[9] * 16 + (outVector[10] >> 4);
                    auStart[6] = outVector.Length;
                    break;
                default: // 3
                    numAus = 3;
                    auStart[0] = 6;
                    auStart[1] = outVector[3] * 16 + (outVector[4] >> 4);
                    auStart[2] = (outVector[4] & 0xf) * 256 + outVector[5];
                    auStart[3] = outVector.Length;
                    break;
            }

            var result = new List<DabAccessUnit>(numAus);
            for (var i = 0; i < numAus; i++)
            {
                // with keepLost every access unit has its place in the list, empty when it cannot be used, so that its time is not lost
                var had = result.Count;
                if (keepLost) result.Add(new DabAccessUnit(System.Array.Empty<byte>(), null));
                if (auStart[i + 1] < auStart[i]) continue; // malformed - same bail as dab-cmdline
                var aacFrameLength = auStart[i + 1] - auStart[i] - 2; // last 2 bytes are the AU's own CRC
                if (aacFrameLength < 0 || aacFrameLength >= 960) continue; // sanity check, same bounds as reference

                if (auStart[i] + aacFrameLength + 2 > outVector.Length) continue;
                var crcOk = DabCrc16.Compute(new System.ReadOnlySpan<byte>(outVector, auStart[i], aacFrameLength))
                            == (ushort)((outVector[auStart[i] + aacFrameLength] << 8) | outVector[auStart[i] + aacFrameLength + 1]);
                if (!crcOk) continue; // silently skip, matching dab-cmdline's own behaviour

                var frame = new byte[aacFrameLength];
                System.Array.Copy(outVector, auStart[i], frame, 0, aacFrameLength);

                // PAD presence: a Data Stream Element (id_syn_ele == 4) at the very start of the
                // AU, clause 6.1 of TS 102 563 - the AAC decoder will parse straight past this
                // element on its own, so `frame` above is handed on unmodified; this is purely an
                // extra look at the same bytes for DabPadHandler.
                byte[]? pad = null;
                if (((outVector[auStart[i]] >> 5) & 7) == 4)
                {
                    var count = outVector[auStart[i] + 1];
                    if (auStart[i] + 2 + count <= outVector.Length && count >= 3)
                    {
                        pad = new byte[count];
                        System.Array.Copy(outVector, auStart[i] + 2, pad, 0, count);
                    }
                }

                if (keepLost) result[had] = new DabAccessUnit(frame, pad);
                else result.Add(new DabAccessUnit(frame, pad));
            }
            return result;
        }
    }
}
