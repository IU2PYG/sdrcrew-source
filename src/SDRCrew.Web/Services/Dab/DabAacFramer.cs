using System.Collections.Generic;

namespace SDRCrew.Web.Services.Dab
{
    // Wraps one raw DAB+ AAC access unit (a bare "raw_data_block", not ADTS-framed) into a
    // LATM/LOAS AudioMuxElement so a generic decoder (ffmpeg's `-f latm` demuxer) can play it,
    // with the stream's actual sample rate / channel config / SBR-PS presence signalled
    // explicitly (plain ADTS headers can't carry HE-AACv2's SBR/PS flags reliably - this is why
    // dab-cmdline's own build_aacFile in mp4processor.cpp uses LATM, not ADTS, for its optional
    // "dump to .aac file" path). Ported bit-for-bit from that function's BitWriter usage.
    public static class DabAacFramer
    {
        private class BitWriter
        {
            private readonly List<byte> _data = new();
            private int _byteBits;

            public void AddBits(int value, int count)
            {
                while (count > 0)
                {
                    if (_byteBits == 0) _data.Add(0);
                    var copyBits = System.Math.Min(count, 8 - _byteBits);
                    var copyData = (value >> (count - copyBits)) & (0xFF >> (8 - copyBits));
                    _data[^1] |= (byte)(copyData << (8 - _byteBits - copyBits));
                    _byteBits = (_byteBits + copyBits) % 8;
                    count -= copyBits;
                }
            }

            public void AddBytes(byte[] data)
            {
                foreach (var b in data) AddBits(b, 8);
            }

            public byte[] GetData() => _data.ToArray();

            public void WriteAudioMuxLengthBytes()
            {
                var len = _data.Count - 3;
                _data[1] |= (byte)((len >> 8) & 0x1F);
                _data[2] = (byte)(len & 0xFF);
            }
        }

        public static byte[] BuildLatmFrame(int aacFrameLen, DabAudioStreamParams sp, byte[] data)
        {
            var bw = new BitWriter();
            bw.AddBits(0x2B7, 11); // syncword
            bw.AddBits(0, 13); // audioMuxLengthBytes - filled in below

            bw.AddBits(0, 1); // useSameStreamMux
            bw.AddBits(0, 1); // audioMuxVersion
            bw.AddBits(1, 1); // allStreamsSameTimeFraming
            bw.AddBits(0, 6); // numSubFrames
            bw.AddBits(0, 4); // numProgram
            bw.AddBits(0, 3); // numLayer

            if (sp.SbrFlag)
            {
                bw.AddBits(0b00101, 5); // SBR
                bw.AddBits(sp.CoreSrIndex, 4);
                bw.AddBits(sp.CoreChConfig, 4);
                bw.AddBits(sp.ExtensionSrIndex, 4);
                bw.AddBits(0b00010, 5); // AAC LC
                bw.AddBits(0b100, 3); // GASpecificConfig, 960 transform
            }
            else
            {
                bw.AddBits(0b00010, 5); // AAC LC
                bw.AddBits(sp.CoreSrIndex, 4);
                bw.AddBits(sp.CoreChConfig, 4);
                bw.AddBits(0b100, 3);
            }

            bw.AddBits(0b000, 3); // frameLengthType
            bw.AddBits(0xFF, 8); // latmBufferFullness
            bw.AddBits(0, 1); // otherDataPresent
            bw.AddBits(0, 1); // crcCheckPresent

            for (var i = 0; i < aacFrameLen / 255; i++) bw.AddBits(0xFF, 8);
            bw.AddBits(aacFrameLen % 255, 8);

            bw.AddBytes(data);
            bw.WriteAudioMuxLengthBytes();
            return bw.GetData();
        }
    }
}
