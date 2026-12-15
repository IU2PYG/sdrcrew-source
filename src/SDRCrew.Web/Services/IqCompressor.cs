using System;
using System.IO;
using System.IO.Compression;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Lossless compression of IQ recordings (the equivalent of SatDump's ZIQ), with the Brotli codec of .NET: no external program. The file keeps its name plus ".sbr"
    /// ("..._IQ.wav.sbr"); layout: magic "SBRIQ1\0\0", original length (8 bytes, little endian), Brotli stream of the whole original file. Noise-like IQ shrinks little,
    /// recordings with silence, narrow signals or empty parts shrink a lot.
    /// Recordings compressed while they are made use a second layout: magic "SBRIQ2\0\0", WAV header length (8 bytes), the WAV header as it is, Brotli stream of the samples.
    /// </summary>
    public static class IqCompressor
    {
        public const string Extension = ".sbr";
        private static readonly byte[] Magic = { (byte)'S', (byte)'B', (byte)'R', (byte)'I', (byte)'Q', (byte)'1', 0, 0 };

        internal static readonly byte[] StreamMagic = { (byte)'S', (byte)'B', (byte)'R', (byte)'I', (byte)'Q', (byte)'2', 0, 0 };
        internal const int StreamPrefixBytes = 16;

        public static bool IsCompressed(string path)
        {
            try
            {
                using var f = File.OpenRead(path); var b = new byte[8]; if (f.Read(b, 0, 8) != 8) return false;
                return b.AsSpan().SequenceEqual(Magic) || b.AsSpan().SequenceEqual(StreamMagic);
            }
            catch { return false; }
        }

        /// <summary>Compresses <paramref name="source"/> to <paramref name="target"/>; returns the compressed size.</summary>
        public static long Compress(string source, string target, CompressionLevel level = CompressionLevel.Fastest)
        {
            using var src = File.OpenRead(source); using var dst = File.Create(target);
            dst.Write(Magic); Span<byte> len = stackalloc byte[8]; BitConverter.TryWriteBytes(len, src.Length); dst.Write(len);
            using (var br = new BrotliStream(dst, level, leaveOpen: true)) src.CopyTo(br, 1 << 20);
            return dst.Length;
        }

        /// <summary>Restores the original file; throws InvalidDataException when the file is not ours or is cut short.</summary>
        public static void Decompress(string source, string target)
        {
            using var src = File.OpenRead(source); var h = new byte[16];
            if (src.Read(h, 0, 16) != 16) throw new InvalidDataException("not a compressed IQ file");
            if (h.AsSpan(0, 8).SequenceEqual(StreamMagic)) { DecompressStream(src, target, BitConverter.ToInt64(h, 8)); return; }
            if (!h.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("not a compressed IQ file");
            var expected = BitConverter.ToInt64(h, 8);
            using var dst = File.Create(target);
            using (var br = new BrotliStream(src, CompressionMode.Decompress)) br.CopyTo(dst, 1 << 20);
            if (dst.Length != expected) throw new InvalidDataException($"compressed IQ file cut short ({dst.Length} of {expected} bytes)");
        }

        // A recording compressed on the fly: one that was cut off (crash, power) is restored up to where it can be read, with the sizes of what came out.
        private static void DecompressStream(FileStream src, string target, long headerBytes)
        {
            if (headerBytes < 44 || headerBytes > 4096) throw new InvalidDataException("not a compressed IQ file");
            var header = new byte[headerBytes];
            if (src.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length) throw new InvalidDataException("compressed IQ file cut short");
            using var dst = File.Create(target);
            dst.Write(header);
            using (var br = new BrotliStream(src, CompressionMode.Decompress, leaveOpen: true))
            {
                var buffer = new byte[1 << 16]; int n;
                try { while ((n = br.Read(buffer, 0, buffer.Length)) > 0) dst.Write(buffer, 0, n); }
                catch (InvalidDataException) { /* cut off: keep what was read */ }
            }
            var data = (dst.Length - headerBytes) & ~1L;
            dst.SetLength(headerBytes + data);
            dst.Position = 4; dst.Write(BitConverter.GetBytes((uint)(headerBytes - 8 + data)));
            dst.Position = headerBytes - 4; dst.Write(BitConverter.GetBytes((uint)data));
        }

        /// <summary>For playback: a path the reader can open (the file itself, or a temporary decompressed copy of a ".sbr" file).</summary>
        public static string PrepareForPlayback(string path)
        {
            if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || !IsCompressed(path)) return path;
            var dir = Path.Combine(Path.GetTempPath(), "SDRCrew_iq"); Directory.CreateDirectory(dir);
            var name = Path.GetFileNameWithoutExtension(path); var tmp = Path.Combine(dir, name);
            if (!File.Exists(tmp) || File.GetLastWriteTimeUtc(tmp) < File.GetLastWriteTimeUtc(path)) Decompress(path, tmp);
            return tmp;
        }
    }
}
