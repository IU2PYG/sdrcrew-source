using System;
using System.Text;

namespace SDRCrew.Web.Services
{
    // Builds a canonical 44-byte WAV/RIFF header for a mono 16-bit PCM stream of unknown total
    // length. RIFF/data chunk sizes are set to the max representable value rather than the real
    // size - a well-known trick ("streaming WAV") that every mainstream browser tolerates for
    // progressive playback of a growing/never-ending file.
    public static class WavHeader
    {
        public static byte[] BuildStreamingHeader(int sampleRateHz, short channels = 1, short bitsPerSample = 16)
        {
            var blockAlign = (short)(channels * bitsPerSample / 8);
            var byteRate = sampleRateHz * blockAlign;
            const uint streamingSize = 0x7FFFFFFF;

            var buffer = new byte[44];
            var i = 0;
            void WriteAscii(string s) { Encoding.ASCII.GetBytes(s).CopyTo(buffer, i); i += s.Length; }
            void WriteU32(uint v) { BitConverter.GetBytes(v).CopyTo(buffer, i); i += 4; }
            void WriteU16(ushort v) { BitConverter.GetBytes(v).CopyTo(buffer, i); i += 2; }

            WriteAscii("RIFF");
            WriteU32(streamingSize);
            WriteAscii("WAVE");
            WriteAscii("fmt ");
            WriteU32(16);
            WriteU16(1); // PCM
            WriteU16((ushort)channels);
            WriteU32((uint)sampleRateHz);
            WriteU32((uint)byteRate);
            WriteU16((ushort)blockAlign);
            WriteU16((ushort)bitsPerSample);
            WriteAscii("data");
            WriteU32(streamingSize);

            return buffer;
        }

        // Same layout, but with the real RIFF/data chunk sizes filled in for a fixed-length file -
        // what DigitalModeEngine needs, since jt9 reads the "data" chunk size rather than just
        // consuming bytes until EOF.
        public static byte[] BuildFixedHeader(int sampleRateHz, int dataLengthBytes, short channels = 1, short bitsPerSample = 16)
        {
            var header = BuildStreamingHeader(sampleRateHz, channels, bitsPerSample);
            BitConverter.GetBytes((uint)(36 + dataLengthBytes)).CopyTo(header, 4);
            BitConverter.GetBytes((uint)dataLengthBytes).CopyTo(header, 40);
            return header;
        }
    }
}
