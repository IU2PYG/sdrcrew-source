using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>The frame information channel (FICH) of a Yaesu System Fusion frame.</summary>
    public sealed class YsfFrame
    {
        public int Fi, Cm, Bn, Bt, Fn, Ft, Dt, Mr, DgId; public bool Dev;
        public int GolayWords; public long Index;
        public string FiName => Fi switch { 0 => "header", 1 => "communications", 2 => "terminator", _ => "test" };
        public string DtName => Dt switch { 0 => "voice/data mode 1", 1 => "data full rate", 2 => "voice/data mode 2", _ => "voice full rate" };
        public string CmName => Cm switch { 0 => "group 1", 1 => "group 2", 3 => "individual", _ => "cm " + Cm };
        public override string ToString() => $"{FiName} {DtName} {CmName} frame {Fn}/{Ft} block {Bn}/{Bt}" + (Dev ? " dev" : "");
    }

    public sealed class YsfCall { public string Destination = "", Source = "", Downlink = "", Uplink = ""; public override string ToString() => $"{Source} -> {Destination}"; }

    public sealed class YsfVoice { public short[] Pcm = Array.Empty<short>(); public int Index, Errors, Mode; }

    /// <summary>
    /// Yaesu System Fusion receiver (C4FM, 4800 baud, 100 ms frames of 480 dibits: 20 sync dibits, 100 FICH dibits, five blocks of 72 dibits). Feed it the symbol levels of
    /// <see cref="FourFskDemodulator"/>. Voice of the two AMBE+2 modes is decoded (the full rate voice mode is only reported).
    /// </summary>
    public sealed class YsfReceiver
    {
        private readonly List<float> _lv = new();
        private readonly AmbePlus2Decoder _ambe = new();
        public event Action<YsfFrame>? FrameReceived;
        public event Action<YsfVoice>? VoiceReceived;
        public event Action<YsfCall>? CallReceived;
        public long Frames { get; private set; }
        public long FichErrors { get; private set; }
        public YsfCall Call { get; } = new();

        private static readonly byte[] Sync = BuildSync();
        private static byte[] BuildSync() { var d = new byte[20]; for (var i = 0; i < 20; i++) d[i] = (byte)((YsfFec.SyncBytes[i / 4] >> (6 - 2 * (i % 4))) & 3); return d; }
        private const int FrameDibits = 480;

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) _lv.Add(levels[i]);
            var s = 0;
            while (s + FrameDibits <= _lv.Count)
            {
                var pol = SyncMatch(s);
                if (pol < 0) { s++; continue; }
                s += TryFrame(s, pol) ? FrameDibits : 1;
            }
            if (s > 0) _lv.RemoveRange(0, Math.Min(s, _lv.Count));
        }

        private int Dibit(int at, int pol) => FourFskDemodulator.Dibit(pol == 1 ? -_lv[at] : _lv[at]);
        private int SyncMatch(int at)
        {
            for (var pol = 0; pol < 2; pol++) { var e = 0; for (var j = 0; j < 20 && e <= 3; j++) if (Dibit(at + j, pol) != Sync[j]) e++; if (e <= 3) return pol; }
            return -1;
        }

        private bool TryFrame(int s, int pol)
        {
            var bits = new byte[960];
            for (var i = 0; i < FrameDibits; i++) { var d = Dibit(s + i, pol); bits[2 * i] = (byte)(d >> 1); bits[2 * i + 1] = (byte)(d & 1); }
            var fich = DecodeFich(bits, out var gw);
            if (fich == null) { FichErrors++; return false; }
            fich.Index = Frames++; fich.GolayWords = gw;
            FrameReceived?.Invoke(fich);

            // callsigns: the header and communications frames carry them in the data channel
            if (fich.Dt == 0 || fich.Fi == 0) DecodeCallsigns1(bits, fich);
            else if (fich.Dt == 2) DecodeCallsigns2(bits, fich);

            if (fich.Fi == 1 || fich.Fi == 3)
            {
                if (fich.Dt == 0)
                    for (var j = 0; j < 5; j++)
                    {
                        var v = new byte[72]; Array.Copy(bits, 240 + 144 * j + 72, v, 0, 72);
                        var pcm = _ambe.Decode(v);
                        VoiceReceived?.Invoke(new YsfVoice { Pcm = pcm, Index = j, Errors = _ambe.LastErrors, Mode = 1 });
                    }
                else if (fich.Dt == 2)
                    for (var j = 0; j < 5; j++)
                    {
                        var d49 = Vd2Voice(bits, 240 + 144 * j + 40, out var errs);
                        var pcm = _ambe.DecodeParameterBits(d49, errs > 6 ? 4 : 0);
                        VoiceReceived?.Invoke(new YsfVoice { Pcm = pcm, Index = j, Errors = errs, Mode = 2 });
                    }
            }
            return true;
        }

        /// <summary>FICH: 100 coded pairs after the sync, deinterleaved, convolutionally decoded to four Golay (24,12) words and a CRC-16.</summary>
        public static YsfFrame? DecodeFich(byte[] bits, out int golayWords)
        {
            golayWords = 0;
            var coded = new byte[200];
            for (var i = 0; i < 100; i++) { var n = 40 + YsfFec.Fich[i]; coded[2 * i] = bits[n]; coded[2 * i + 1] = bits[n + 1]; }
            var dec = YsfFec.ConvDecode(coded, out _);
            var f = new byte[6]; var w = new int[4];
            for (var k = 0; k < 4; k++)
            {
                var word = 0; for (var i = 0; i < 24; i++) word = (word << 1) | dec[24 * k + i];
                w[k] = YsfFec.GolayDecode24(word); if (w[k] < 0) return null;
            }
            f[0] = (byte)(w[0] >> 4); f[1] = (byte)(((w[0] << 4) & 0xF0) | ((w[1] >> 8) & 0x0F)); f[2] = (byte)w[1];
            f[3] = (byte)(w[2] >> 4); f[4] = (byte)(((w[2] << 4) & 0xF0) | ((w[3] >> 8) & 0x0F)); f[5] = (byte)w[3];
            if (!YsfFec.CrcOk(f, 6)) return null;
            golayWords = 4;
            return new YsfFrame { Fi = (f[0] >> 6) & 3, Cm = (f[0] >> 2) & 3, Bn = f[0] & 3, Bt = (f[1] >> 6) & 3, Fn = (f[1] >> 3) & 7, Ft = f[1] & 7, Dt = f[2] & 3, Mr = (f[2] >> 3) & 3, Dev = (f[2] & 0x40) != 0, DgId = f[3] & 0x7F };
        }

        private static string Text(byte[] b, int at, int len) { var sb = new StringBuilder(); for (var i = 0; i < len; i++) { var c = (char)b[at + i]; sb.Append(c >= 32 && c < 127 ? c : ' '); } return sb.ToString().Trim(); }

        private void DecodeCallsigns1(byte[] bits, YsfFrame fr)
        {
            var dch = new byte[360];
            for (var j = 0; j < 5; j++) Array.Copy(bits, 240 + 144 * j, dch, 72 * j, 72);
            var coded = new byte[360]; for (var i = 0; i < 180; i++) { var n = YsfFec.Dch1[i]; coded[2 * i] = dch[n]; coded[2 * i + 1] = dch[n + 1]; }
            var dec = YsfFec.ConvDecode(coded, out _);
            var by = YsfFec.ToBytes(dec, 0, 176);
            if (!YsfFec.CrcOk(by, 22)) return;
            for (var i = 0; i < 20; i++) by[i] ^= YsfFec.Whitening[i];
            if (fr.Fi == 0 || fr.Fn == 0) { Call.Destination = Text(by, 0, 10); Call.Source = Text(by, 10, 10); CallReceived?.Invoke(Call); }
            else if (fr.Fn == 1) { Call.Downlink = Text(by, 0, 10); Call.Uplink = Text(by, 10, 10); }
        }

        private void DecodeCallsigns2(byte[] bits, YsfFrame fr)
        {
            var dch = new byte[200];
            for (var j = 0; j < 5; j++) Array.Copy(bits, 240 + 144 * j, dch, 40 * j, 40);
            var coded = new byte[200]; for (var i = 0; i < 100; i++) { var n = YsfFec.Dch2[i]; coded[2 * i] = dch[n]; coded[2 * i + 1] = dch[n + 1]; }
            var dec = YsfFec.ConvDecode(coded, out _);
            var by = YsfFec.ToBytes(dec, 0, 96);
            if (!YsfFec.CrcOk(by, 12)) return;
            for (var i = 0; i < 10; i++) by[i] ^= YsfFec.Whitening[i];
            switch (fr.Fn)
            {
                case 0: Call.Destination = Text(by, 0, 10); CallReceived?.Invoke(Call); break;
                case 1: Call.Source = Text(by, 0, 10); CallReceived?.Invoke(Call); break;
                case 2: Call.Downlink = Text(by, 0, 10); break;
                case 3: Call.Uplink = Text(by, 0, 10); break;
            }
        }

        /// <summary>Voice channel of the voice/data mode 2: 104 bits, deinterleaved and de-whitened; the first 81 are 27 bits sent three times, the next 22 are unprotected. Returns the 49 parameter bits.</summary>
        public static byte[] Vd2Voice(byte[] bits, int at, out int tripleErrors)
        {
            var v = new byte[104];
            for (var i = 0; i < 104; i++) v[i] = bits[at + YsfFec.VchInterleave(i)];
            for (var i = 0; i < 104 && i / 8 < YsfFec.Whitening.Length; i++) v[i] ^= (byte)((YsfFec.Whitening[i >> 3] >> (7 - (i & 7))) & 1);
            var d = new byte[49]; tripleErrors = 0;
            for (var k = 0; k < 27; k++) { var sum = v[3 * k] + v[3 * k + 1] + v[3 * k + 2]; d[k] = (byte)(sum >= 2 ? 1 : 0); if (sum == 1 || sum == 2) tripleErrors++; }
            for (var k = 0; k < 22; k++) d[27 + k] = v[81 + k];
            return d;
        }
    }
}
