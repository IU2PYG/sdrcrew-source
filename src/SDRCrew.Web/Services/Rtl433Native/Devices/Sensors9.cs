using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Hand ports of tfa_30_390x.c (Jacob Maxa) and enocean_erp1.c of rtl_433 (GPL-2.0-or-later; authors in the Credits tab): the two decoders the converter could not read.
    public static partial class Rtl433Devices
    {
        private static void AddSensors9(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "TFA Dostmann 30.390X T/H sensors series", Modulation = Modulation.FskPcm, Short = 61, Long = 61, Tolerance = 5, Reset = 3500, Decode = Tfa30390x });
            l.Add(new DeviceDef { Name = "EnOcean ERP1", Modulation = Modulation.OokPcm, Short = 8, Long = 8, Sync = 0, Tolerance = 1, Reset = 800, Disabled = true, Decode = EnoceanErp1 });   // off by default: a high sample rate is needed
        }

        private static uint Tfa30390xCrc32(byte[] msg, int start, int n)
        {
            uint crc = 0xffffffff;
            for (var k = 0; k < n; k++)
            {
                crc ^= msg[start + k];
                for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320 : crc >> 1;
            }
            return crc ^ 0xffffffff;
        }

        private static List<Rtl433Message> Tfa30390x(BitBuffer bb)
        {
            var sync = new byte[] { 0x4b, 0x2d, 0xd4, 0x2b };
            if (bb.NumRows < 1) return None;
            var bitpos = bb.Search(0, 0, sync, 32);
            if (bitpos + 32 + 8 > bb.BitsPerRow[0]) return None;
            var lenb = new byte[2]; bb.ExtractBytes(0, bitpos + 32, lenb, 8); int len = lenb[0];
            if (len != 24 && len != 30 && len != 36) return None;
            if (bitpos + 32 + len * 8 > bb.BitsPerRow[0]) return None;
            var b = new byte[36 + 4 + 2]; bb.ExtractBytes(0, bitpos, b, 32 + len * 8);
            var crcCalc = Tfa30390xCrc32(b, 4, len - 4);
            var crcFrame = ((uint)b[len + 3] << 24) | ((uint)b[len + 2] << 16) | ((uint)b[len + 1] << 8) | b[len];
            if (crcCalc != crcFrame) return None;
            if (b[5] == 0 && b[6] == 0 && b[7] == 0 && b[8] == 0) return None;
            var id = $"{b[5]:X2}{b[6]:X2}{b[7]:X2}{b[8]:X2}";
            var batteryOk = (b[9] & 0x08) == 0 ? 1 : 0; var manual = (b[9] & 0x02) >> 1; var seq = b[10] | (b[11] << 8);
            double Sx(int pos, int shift) => (((short)(((b[pos] | (b[pos + 1] << 8)) << shift) & 0xFFFF)) >> shift) * 0.1;
            double U(int pos) => (b[pos] | (b[pos + 1] << 8)) * 0.1;
            var temp = new double[3]; var ext = new double[3]; var hum = new double[3];
            Rtl433Message M(string model) => Msg(model).Add("id", id).Add("battery_ok", batteryOk).Add("manual_transmit", manual).Add("seq_number", seq);
            switch (b[5])
            {
                case 0xa0:
                case 0xa6:
                    if (len != 30) return None;
                    for (var k = 0; k < 3; k++) { temp[k] = Sx(12 + k * 6, 5); hum[k] = U(14 + k * 6); }
                    return One(M(b[5] == 0xa0 ? "TFA-303908" : "TFA-303906").Add("temperature_C", temp[0]).Add("temperature_C_last", temp).Add("humidity", hum[0]).Add("humidity_last", hum).Add("mic", "CRC"));
                case 0xa3:
                    if (len != 30) return None;
                    for (var k = 0; k < 3; k++) { temp[k] = Sx(12 + k * 6, 5); ext[k] = Sx(14 + k * 6, 5); }
                    return One(M("TFA-303902").Add("temperature_C", temp[0]).Add("temperature_C_last", temp).Add("temperature_C_ext", ext[0]).Add("temperature_C_ext_last", ext).Add("mic", "CRC"));
                case 0xa4:
                    if (len != 36) return None;
                    for (var k = 0; k < 3; k++) { temp[k] = Sx(12 + k * 8, 4); hum[k] = U(14 + k * 8); ext[k] = Sx(16 + k * 8, 4); }
                    return One(M("TFA-303905").Add("temperature_C", temp[0]).Add("temperature_C_last", temp).Add("humidity", hum[0]).Add("humidity_last", hum).Add("temperature_C_ext", ext[0]).Add("temperature_C_ext_last", ext).Add("mic", "CRC"));
                case 0xa5:
                    if (len != 24) return None;
                    for (var k = 0; k < 3; k++) temp[k] = Sx(12 + k * 4, 5);
                    return One(M("TFA-303901").Add("temperature_C", temp[0]).Add("temperature_C_last", temp).Add("mic", "CRC"));
                default: return None;
            }
        }

        private static int Bit(byte[] row, int pos) => (row[pos >> 3] >> (7 - (pos & 7))) & 1;

        // decode_8of12: ten data bits with two pairs of complementary bits, then two bits that say whether more follow; negative = failure
        private static int Decode8Of12(byte[] row, int pos, int end, BitBuffer outp)
        {
            if (pos + 12 > end) return -1;
            outp.AddBit(Bit(row, pos + 0)); outp.AddBit(Bit(row, pos + 1));
            var b2 = Bit(row, pos + 2); outp.AddBit(b2);
            if (b2 != (Bit(row, pos + 3) == 0 ? 1 : 0)) return -2;
            outp.AddBit(Bit(row, pos + 4)); outp.AddBit(Bit(row, pos + 5));
            var b6 = Bit(row, pos + 6); outp.AddBit(b6);
            if (b6 != (Bit(row, pos + 7) == 0 ? 1 : 0)) return -2;
            outp.AddBit(Bit(row, pos + 8)); outp.AddBit(Bit(row, pos + 9));
            return (Bit(row, pos + 10) << 1) | Bit(row, pos + 11);
        }

        private static List<Rtl433Message> EnoceanErp1(BitBuffer bb)
        {
            if (bb.NumRows != 1) return None;
            bb.Invert();
            var preamble = new byte[] { 0x55, 0x20 };
            var start = bb.Search(0, 0, preamble, 11);
            if (start >= bb.BitsPerRow[0]) return None;
            var pos = start + 11; var end = bb.BitsPerRow[0];
            var bytes = new BitBuffer(); int more;
            do { more = Decode8Of12(bb.Bb[0], pos, end, bytes); pos += 12; } while (pos < end && (more & 0xFF) == 0x01);
            var bits = bytes.BitsPerRow[0];
            if (bits < 16) return None;
            var row = bytes.Bb[0];
            var chk = BitUtil.Crc8(row, (bits - 1) / 8, 0x07, 0x00);
            var off = bits - 8; var last = (byte)(((row[off >> 3] << (off & 7)) | ((off & 7) != 0 ? row[(off >> 3) + 1] >> (8 - (off & 7)) : 0)) & 0xFF);
            if (chk != last) return None;
            var sb = new StringBuilder(); for (var i = 0; i < (bits + 7) / 8 && sb.Length < 255; i++) sb.Append(row[i].ToString("x2"));
            return One(Msg("EnOcean-ERP1").Add("telegram", sb.ToString()).Add("mic", "CRC"));
        }
    }
}
