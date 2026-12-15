using System;
using System.Collections.Generic;
using System.IO;
using SDRCrew.Web.Services.Drm;

namespace SDRCrew.Web.Tests
{
    /// <summary>Loads the raw xHE-AAC access units dumped for the libxaac reference (AudioSpecificConfig followed by the access units, sizes in the .meta file).</summary>
    internal static class UsacSbrTestData
    {
        public sealed class Stream
        {
            public byte[] AudioSpecificConfig = Array.Empty<byte>();
            public readonly List<byte[]> AccessUnits = new();
            public DrmXheaacConfig Config = new();
            public int OutputRate;
        }

        public static Stream? Load(string rawPath, string metaPath)
        {
            if (!File.Exists(rawPath) || !File.Exists(metaPath)) return null;
            var raw = File.ReadAllBytes(rawPath);
            var s = new Stream();
            var sizes = new List<int>(); var cfgSize = 0;
            foreach (var line in File.ReadAllLines(metaPath))
            {
                if (line.StartsWith("-dec_info_init:")) cfgSize = int.Parse(line.Substring("-dec_info_init:".Length));
                else if (line.StartsWith("-ia_mp4_stsz_size:")) sizes.Add(int.Parse(line.Substring("-ia_mp4_stsz_size:".Length)));
            }
            s.AudioSpecificConfig = new byte[cfgSize];
            Array.Copy(raw, 0, s.AudioSpecificConfig, 0, cfgSize);
            var pos = cfgSize;
            foreach (var n in sizes)
            {
                if (pos + n > raw.Length) break;
                var au = new byte[n]; Array.Copy(raw, pos, au, 0, n); pos += n;
                s.AccessUnits.Add(au);
            }
            s.Config = ParseAudioSpecificConfig(s.AudioSpecificConfig, out s.OutputRate);
            return s;
        }

        /// <summary>Reads the AudioSpecificConfig (AOT 42) written by <see cref="DrmXheaacConfig.ToAudioSpecificConfig"/> back into a configuration (mono SCE).</summary>
        public static DrmXheaacConfig ParseAudioSpecificConfig(byte[] asc, out int outputRate)
        {
            var pos = 0;
            int Bits(int n) { var v = 0; for (var i = 0; i < n; i++, pos++) v = (v << 1) | ((asc[pos >> 3] >> (7 - (pos & 7))) & 1); return v; }
            int Escaped(int n1, int n2, int n3) { var v = Bits(n1); if (v == (1 << n1) - 1) { var w = Bits(n2); v += w; if (w == (1 << n2) - 1) v += Bits(n3); } return v; }

            var aot = Bits(5); if (aot == 31) aot = 32 + Bits(6);
            if (aot != 42) throw new InvalidDataException("not a USAC AudioSpecificConfig");
            var sf = Bits(4); outputRate = sf == 15 ? Bits(24) : new[] { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350, 0, 0 }[sf];
            var chan = Bits(4);
            var c = new DrmXheaacConfig { Stereo = chan == 2 };
            var usacRate = Bits(5); if (usacRate == 31) Bits(24);
            c.CoreSbrFrameLengthIndex = Bits(3);
            Bits(5);                                  // channelConfigurationIndex
            var numElements = Escaped(4, 8, 16) + 1;
            for (var e = 0; e < numElements; e++)
            {
                var type = Bits(2);
                if (type == 0 || type == 1)
                {
                    Bits(1);                          // tw_mdct
                    c.NoiseFilling = Bits(1) == 1;
                    if (c.SbrRatioIndex > 0)
                    {
                        c.HarmonicSbr = Bits(1) == 1; c.InterTes = Bits(1) == 1; c.Pvc = Bits(1) == 1;
                        c.StartFreq = Bits(4); c.StopFreq = Bits(4); c.HeaderExtra1 = Bits(1) == 1; c.HeaderExtra2 = Bits(1) == 1;
                        if (c.HeaderExtra1) { c.FreqScale = Bits(2); c.AlterScale = Bits(1); c.NoiseBands = Bits(2); }
                        if (c.HeaderExtra2) { c.LimiterBands = Bits(2); c.LimiterGains = Bits(2); c.InterpolFreq = Bits(1); c.SmoothingMode = Bits(1); }
                    }
                    if (type == 1)
                    {
                        c.StereoConfigIndex = Bits(2);
                        if (c.StereoConfigIndex > 0)
                        {
                            c.BsFreqRes = Bits(3); c.BsFixedGainDmx = Bits(3); c.BsTempShapeConfig = Bits(2); Bits(2); c.BsHighRateMode = Bits(1); c.BsPhaseCoding = Bits(1);
                            c.OttBandsPhasePresent = Bits(1) == 1; if (c.OttBandsPhasePresent) c.BsOttBandsPhase = Bits(5);
                        }
                    }
                }
                else if (type == 3)                   // UsacExtElementConfig (the libxaac encoder writes one before the SCE): skip it
                {
                    Escaped(4, 8, 16); var len = Escaped(4, 8, 16);
                    if (Bits(1) == 1) Escaped(8, 16, 0);
                    Bits(1); pos += 8 * len;
                }
                else break;
            }
            return c;
        }
    }
}
