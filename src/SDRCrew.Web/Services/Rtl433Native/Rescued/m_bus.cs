// Hand port of rtl_433 src/devices/m_bus.c (Tommy Vestermark and contributors, GPL-2.0-or-later): Wireless M-Bus (EN 13757-4) modes C, T, S, R, F
// and KNX-RF, with the application layer record decoder. (The RADIAN meter decoder of the same file is not ported.)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_m_bus
    {
        private const int BLOCK1A_SIZE = 12, BLOCK1B_SIZE = 10, BLOCK2B_SIZE = 118;

        private sealed class MData { public uint Length; public byte[] Data = new byte[1024]; }
        private sealed class Block2
        {
            public byte CI, AC, ST; public ushort CW; public uint PlOffset;
            public byte EllCi, EllCc, EllAcc, EllSecMode;
            public byte KnxCtrl; public ushort Src, Dst; public byte LNpci, Tpci, Apci;
            public bool QdsWalkBy;
        }
        private sealed class Block1
        {
            public byte L, C; public string MStr = ""; public uint AId; public byte AVersion, ADevType; public ushort CRC;
            public Block2 B2 = new(); public bool KnxMode; public byte[] KnxSn = new byte[6];
        }

        private static uint bcd2int(int bcd) => (uint)(10 * (bcd >> 4) + (bcd & 0xf));

        private static int decode3of6(int b) => b switch
        {
            22 => 0x00, 13 => 0x01, 14 => 0x02, 11 => 0x03, 28 => 0x04, 25 => 0x05, 26 => 0x06, 19 => 0x07,
            44 => 0x08, 37 => 0x09, 38 => 0x0A, 35 => 0x0B, 52 => 0x0C, 49 => 0x0D, 50 => 0x0E, 41 => 0x0F, _ => 0xF0
        };

        private static int decode3of6Buffer(byte[] bits, int bitOffset, byte[] output, uint numBytes)
        {
            var ok = -1;
            for (var n = 0; n < numBytes; n++)
            {
                var h = decode3of6(bitrow_get_byte(bits, n * 12 + bitOffset) >> 2);
                var l = decode3of6(bitrow_get_byte(bits, n * 12 + bitOffset + 6) >> 2);
                if (h > 0xf || l > 0xf) { l &= 0x0F; if (ok < 0) ok = n; }
                output[n] = (byte)((h << 4) | l);
            }
            if (ok < 0) ok = (int)numBytes;
            return ok;
        }

        private static bool crcValid(byte[] bytes, int off, int crcOffset)
        {
            var seg = new byte[crcOffset + 2]; Array.Copy(bytes, off, seg, 0, Math.Min(seg.Length, bytes.Length - off));
            var calc = (ushort)~crc16(seg, crcOffset, 0x3D65, 0);
            var read = (ushort)((seg[crcOffset] << 8) | seg[crcOffset + 1]);
            return calc == read;
        }

        private static string manufDecode(int m)
        {
            var c = new char[3]; c[0] = (char)((m >> 10 & 0x1F) + 0x40); c[1] = (char)((m >> 5 & 0x1F) + 0x40); c[2] = (char)((m & 0x1F) + 0x40);
            return new string(c);
        }

        private static string deviceTypeStr(int t) => t switch
        {
            0x00 => "Other", 0x01 => "Oil", 0x02 => "Electricity", 0x03 => "Gas", 0x04 => "Heat", 0x05 => "Steam", 0x06 => "Warm Water", 0x07 => "Water",
            0x08 => "Heat Cost Allocator", 0x09 => "Compressed Air", 0x0A => "Cooling load meter", 0x0B => "Cooling load meter", 0x0C => "Heat",
            0x0D => "Heat/Cooling load meter", 0x0E => "Bus/System component", 0x0F => "Unknown", 0x15 => "Hot Water", 0x16 => "Cold Water",
            0x17 => "Hot/Cold Water meter", 0x18 => "Pressure", 0x19 => "A/D Converter", 0x1A => "Smoke detector", 0x1B => "Room sensor", 0x1C => "Gas detector",
            0x20 => "Breaker (electricity)", 0x21 => "Valve (gas or water)", 0x28 => "Waste water meter", 0x29 => "Garbage", 0x2A => "Carbon dioxide",
            0x25 => "Customer unit (display device)", 0x31 => "Communication controller", 0x32 => "Unidirectional repeater", 0x33 => "Bidirectional repeater",
            0x36 => "Radio converter (system side)", 0x37 => "Radio converter (meter side)", _ => ""
        };

        // ------------------------------------------------------------------ records
        private static readonly double[] humidityFactor = { 0.1, 1.0 };
        private static readonly string[][] omsHum = {
            new[] { "humidity", "average_humidity_1h", "average_humidity_24h", "error_04" },
            new[] { "maximum_humidity_1h", "maximum_humidity_24h", "error_13", "error_14" },
            new[] { "minimum_humidity_1h", "minimum_humidity_24h", "error_23", "error_24" },
            new[] { "error_31", "error_32", "error_33", "error_34" } };
        private static readonly string[] historyHours = { "1h", "24h", "err[2]", "err[3]" };
        private static readonly string[] historyMonths = { "m1", "m2", "m3", "m4", "m5", "m6", "m7", "m8", "m9", "m10", "m11", "m12" };
        private static readonly string[] valueTypes = { "inst", "max", "min", "err" };

        private enum U { EnergyWh, EnergyJ, Volume, Mass, PowerW, PowerJh, VolumeFlowH, VolumeFlowMin, VolumeFlowS, MassFlow, TempFlow, TempReturn, TempDiff, TempExt, Pressure, TimeDate, Date, Hca,
            OnTimeSec, OnTimeMin, OnTimeHours, OnTimeDays, OperTimeSec, OperTimeMin, OperTimeHours, OperTimeDays }
        private static readonly string[] unitKeys = { "energy_wh", "energy_j", "volume", "mass", "power_w", "power_jh", "volume_flow_h", "volume_flow_min", "volume_flow_s", "mass_flow",
            "temperature_flow", "temperature_return", "temperature_diff", "temperature_ext", "pressure", "timedate", "date", "hca", "ontime_s", "ontime_m", "ontime_h", "ontime_d",
            "opertime_s", "opertime_m", "opertime_h", "opertime_d" };
        private static readonly string[] unitNames = { "Wh", "J", "m3", "kg", "W", "J/h", "m3/h", "m3/min", "l/s", "kg/h", "C", "C", "K", "C", "bar", "", "", "", "s", "min", "hours", "days", "s", "min", "hours", "days" };
        private static readonly double[] pow10Table = { 0.001, 0.01, 0.1, 1, 10, 100, 1000, 10000 };

        private static void appendStr(Rtl433Message data, U unit, int valueType, int sn, string keyExtra, string value)
        {
            valueType &= 3;
            var key = string.IsNullOrEmpty(keyExtra) ? $"{valueTypes[valueType]}_{unitKeys[(int)unit]}_{sn}" : $"{valueTypes[valueType]}_{unitKeys[(int)unit]}_{keyExtra}_{sn}";
            data.A(key, value);
        }

        private static void appendVal(Rtl433Message data, U unit, int valueType, int sn, string keyExtra, long val, int exp)
        {
            var prefix = "";
            if (exp < -6) { exp += 6; prefix = "u"; }
            else if (exp < -3) { exp += 3; prefix = "m"; }
            else if (exp <= 0) prefix = "";
            else if (exp <= 3) { exp -= 3; prefix = "k"; }
            else if (exp <= 6) { exp -= 6; prefix = "M"; }
            else if (exp <= 9) { exp -= 9; prefix = "G"; }
            exp += 3;
            if (exp < 0 || exp > 7) return;
            var f = val * pow10Table[exp];
            appendStr(data, unit, valueType, sn, keyExtra, f.ToString("F3", CultureInfo.InvariantCulture) + " " + prefix + unitNames[(int)unit]);
        }

        private static string tmDecode(byte[] d, int o, int size)
        {
            switch (size)
            {
                case 6:
                    if ((d[o + 1] & 0x80) != 0) return "invalid";
                    return string.Format(CultureInfo.InvariantCulture, "{0:00}-{1:00}-{2:00}T{3:00}:{4:00}:{5:00}", ((d[o + 3] & 0xE0) >> 5) | ((d[o + 4] & 0xF0) >> 1), d[o + 4] & 0x0F, d[o + 3] & 0x1F, d[o + 2] & 0x1F, d[o + 1] & 0x3F, d[o] & 0x3F);
                case 4:
                    if ((d[o] & 0x80) != 0) return "invalid";
                    return string.Format(CultureInfo.InvariantCulture, "{0:00}-{1:00}-{2:00}T{3:00}:{4:00}:00", ((d[o + 2] & 0xE0) >> 5) | ((d[o + 3] & 0xF0) >> 1), d[o + 3] & 0x0F, d[o + 2] & 0x1F, d[o + 1] & 0x1F, d[o] & 0x3F);
                case 2:
                    if ((d[o + 1] & 0x0F) > 12) return "invalid";
                    return string.Format(CultureInfo.InvariantCulture, "{0:00}-{1:00}-{2:00}", ((d[o] & 0xE0) >> 5) | ((d[o + 1] & 0xF0) >> 1), d[o + 1] & 0x0F, d[o] & 0x1F);
                default: return "unknown";
            }
        }

        // returns the number of consumed bytes, -1 on error / unknown coding
        private static int decodeVal(byte[] b, int o, int coding, out long value)
        {
            value = 0; ulong val = 0;
            switch (coding)
            {
                case 15: return -1;
                case 14: for (var i = 5; i >= 0; --i) { value = value * 10 + (b[o + i] >> 4); value = value * 10 + (b[o + i] & 0xF); } return 6;
                case 13:
                    if (b[o] <= 0xbf) return b[o] + 1;
                    if (b[o] <= 0xcf) return (b[o] - 0xc0) * 2;
                    if (b[o] <= 0xdf) return (b[o] - 0xd0) * 2;
                    if (b[o] <= 0xef) return b[o] - 0xe0;
                    if (b[o] <= 0xfa) return b[o] - 0xf0;
                    return -1;
                case 12: for (var i = 3; i >= 0; --i) { value = value * 10 + (b[o + i] >> 4); value = value * 10 + (b[o + i] & 0xF); } return 4;
                case 11: for (var i = 2; i >= 0; --i) { value = value * 10 + (b[o + i] >> 4); value = value * 10 + (b[o + i] & 0xF); } return 3;
                case 10: for (var i = 1; i >= 0; --i) { value = value * 10 + (b[o + i] >> 4); value = value * 10 + (b[o + i] & 0xF); } return 2;
                case 9: value = (b[o] >> 4) * 10 + (b[o] & 0xF); return 1;
                case 8: return -1;
                case 7: for (var i = 7; i >= 0; --i) value = (value << 8) | b[o + i]; return 8;
                case 6:
                    if ((b[o + 5] & 0x80) != 0) val = 0xFFFFFF;
                    for (var i = 5; i >= 0; --i) val = (val << 8) | b[o + i];
                    value = (long)val; return 6;
                case 5:
                {
                    var bits = (uint)b[o] | (uint)b[o + 1] << 8 | (uint)b[o + 2] << 16 | (uint)b[o + 3] << 24;
                    var f = BitConverter.Int32BitsToSingle((int)bits);
                    value = (long)Math.Round((double)f, MidpointRounding.AwayFromZero); return 4;
                }
                case 4: value = (int)(b[o + 3] << 24 | b[o + 2] << 16 | b[o + 1] << 8 | b[o]); return 4;
                case 3:
                    if ((b[o + 2] & 0x80) != 0) val = 0xFFFFFFFFFF;
                    val = (val << 8) | b[o + 2]; val = (val << 8) | b[o + 1]; val = (val << 8) | b[o];
                    value = (long)val; return 3;
                case 2: value = (short)(b[o + 1] << 8 | b[o]); return 2;
                case 1: value = (sbyte)b[o]; return 1;
                case 0: return 0;
            }
            return -1;
        }

        private static int decodeRecords(Rtl433Message data, byte[] b, int o, int coding, int vifLinear, int vifUam, int vifCombinable, int sn, int ff, int su)
        {
            var ret = decodeVal(b, o, coding, out var val);
            switch (vifLinear)
            {
                case 0:
                    if ((vifUam & 0xF8) == 0) appendVal(data, U.EnergyWh, ff, sn, "", val, -3 + (vifUam & 7));
                    else if ((vifUam & 0xF8) == 0x08) appendVal(data, U.EnergyJ, ff, sn, "", val, vifUam & 7);
                    else if ((vifUam & 0xF8) == 0x10)
                    {
                        if (sn < 8) appendVal(data, U.Volume, ff, sn, "", val, -6 + (vifUam & 7));
                        else if (sn <= 19) { sn -= 8; appendVal(data, U.Volume, ff, sn, historyMonths[sn], val, -6 + (vifUam & 7)); }
                    }
                    else if ((vifUam & 0xF8) == 0x18) appendVal(data, U.EnergyJ, ff, sn, "", val, -3 + (vifUam & 7));
                    else if ((vifUam & 0xFC) == 0x20) appendVal(data, new[] { U.OnTimeSec, U.OnTimeMin, U.OnTimeHours, U.OnTimeDays }[vifUam & 3], ff, sn, "", val, 0);
                    else if ((vifUam & 0xFC) == 0x24) appendVal(data, new[] { U.OperTimeSec, U.OperTimeMin, U.OperTimeHours, U.OperTimeDays }[vifUam & 3], ff, sn, "", val, 0);
                    else if ((vifUam & 0xF8) == 0x28) appendVal(data, U.PowerW, ff, sn, "", val, -3 + (vifUam & 7));
                    else if ((vifUam & 0xF8) == 0x30) appendVal(data, U.PowerJh, ff, sn, "", val, vifUam & 7);
                    else if ((vifUam & 0xF8) == 0x38) appendVal(data, U.VolumeFlowH, ff, sn, "", val, -6 + (vifUam & 7));
                    else if ((vifUam & 0xF8) == 0x40) appendVal(data, U.VolumeFlowMin, ff, sn, "", val, -7 + (vifUam & 7));
                    else if ((vifUam & 0xF8) == 0x48) appendVal(data, U.VolumeFlowS, ff, sn, "", val, -3 + (vifUam & 7));
                    else if ((vifUam & 0xF8) == 0x50) appendVal(data, U.MassFlow, ff, sn, "", val, -3 + (vifUam & 7));
                    else if ((vifUam & 0xFC) == 0x58) appendVal(data, U.TempFlow, ff, sn, "", val, -3 + (vifUam & 3));
                    else if ((vifUam & 0xFC) == 0x5C) appendVal(data, U.TempReturn, ff, sn, "", val, -3 + (vifUam & 3));
                    else if ((vifUam & 0xFC) == 0x60) appendVal(data, U.TempDiff, ff, sn, "", val, -3 + (vifUam & 3));
                    else if ((vifUam & 0xFC) == 0x64) appendVal(data, U.TempExt, ff, sn, "", val, -3 + (vifUam & 3));
                    else if ((vifUam & 0xFC) == 0x68) appendVal(data, U.Pressure, ff, sn, "", val, -3 + (vifUam & 3));
                    else if ((vifUam & 0xFE) == 0x6C)
                    {
                        var t = tmDecode(b, o, coding);
                        if ((vifUam & 1) != 0) { if (vifCombinable == 0x39) appendStr(data, U.TimeDate, ff, sn, "start", t); else appendStr(data, U.TimeDate, ff, sn, "", t); }
                        else appendStr(data, U.Date, ff, sn, "", t);
                    }
                    else if (vifUam == 0x6E) appendVal(data, U.Hca, ff, sn, "", val, 0);
                    else if ((vifUam & 0xFC) == 0x70 || (vifUam & 0xFC) == 0x74 || vifUam == 0x78 || vifUam == 0x79 || vifUam == 0x7A) { }
                    else data.A("unknown", "none");
                    break;
                case 0x7B:
                    if ((vifUam >> 1) == 0xD) data.A(omsHum[ff & 3][sn & 3], val * humidityFactor[vifUam & 1]);
                    break;
                case 0x7D:
                    switch (vifUam)
                    {
                        case 0x0c: data.A("model_version", val); break;
                        case 0x0d: data.A("hardware_version", val); break;
                        case 0x0e: data.A("firmware_version", val); break;
                        case 0x0f: data.A("software_version", val); break;
                        case 0x1b: data.A("switch", (b[o] & 0x44) == 0x44 ? "open" : "closed"); break;
                        case 0x3a: data.A(su == 0 ? "counter_0" : "counter_1", (int)(b[o + 3] << 24 | b[o + 2] << 16 | b[o + 1] << 8 | b[o])); break;
                    }
                    break;
            }
            return ret;
        }

        private static void parsePayload(Rtl433Message data, Block1 b1, MData outd)
        {
            var b = outd.Data;
            if (b1.B2.QdsWalkBy)
            {
                var s = BLOCK1A_SIZE - 2;   // start of block 2
                if (b1.ADevType == 6)
                {
                    decodeRecords(data, b, s + 17, 0x0c, 0x00, 0x13, 0, 0, 0, 0); decodeRecords(data, b, s + 21, 0x02, 0x00, 0x6c, 0, 1, 0, 0);
                    decodeRecords(data, b, s + 23, 0x0c, 0x00, 0x13, 0, 1, 0, 0); decodeRecords(data, b, s + 27, 0x02, 0x00, 0x6c, 0, 17, 0, 0);
                    decodeRecords(data, b, s + 29, 0x0c, 0x00, 0x13, 0, 17, 0, 0);
                }
                if (b1.ADevType == 8)
                {
                    decodeRecords(data, b, s + 17, 0x0c, 0x00, 0x6e, 0, 0, 0, 0); decodeRecords(data, b, s + 21, 0x02, 0x00, 0x6c, 0, 1, 0, 0);
                    decodeRecords(data, b, s + 23, 0x0c, 0x00, 0x6e, 0, 1, 0, 0); decodeRecords(data, b, s + 27, 0x02, 0x00, 0x6c, 0, 17, 0, 0);
                    decodeRecords(data, b, s + 29, 0x0c, 0x00, 0x6e, 0, 17, 0, 0);
                }
            }
            var off = (int)b1.B2.PlOffset;
            if (b[off] == 0x2F) off++;
            if (b[off] == 0x2F) off++;
            while (off < b1.L && off < outd.Length)
            {
                var dife = new int[10]; var vife = new int[10]; int difeCnt = 0, vifeCnt = 0, vifCombinable = 0;
                int dif = b[off]; var difSn = (dif & 0x40) >> 6;
                while ((b[off] & 0x80) != 0) { off++; dife[difeCnt++] = b[off]; if (difeCnt >= 10) return; }
                difSn = ((dife[0] & 0x0F) << 1) | difSn;
                var difSu = (dife[0] & 0x40) >> 6;
                off++;
                var difCoding = dif & 0x0F; var difFf = (dif & 0x30) >> 4;
                int vif = b[off];
                while ((b[off] & 0x80) != 0) { off++; vife[vifeCnt++] = b[off] & 0x7F; if (vifeCnt >= 10) return; }
                off++;
                int vifLinear, vifUam;
                if (vif == 0xFB) { vifLinear = 0x7B; vifUam = vife[0]; }
                else if (vif == 0xFD) { vifLinear = 0x7D; vifUam = vife[0]; }
                else if (vif == 0xFF) { vifLinear = 0x7F; vifUam = vife[0]; }
                else { vifLinear = 0; vifUam = vif & 0x7F; vifCombinable = vife[0]; }
                var consumed = decodeRecords(data, b, off, difCoding, vifLinear, vifUam, vifCombinable, difSn, difFf, difSu);
                if (consumed == -1) return;
                off += consumed;
            }
        }

        // ------------------------------------------------------------------ link layer
        private static int ellLen(int ci) => ci switch { 0x8C => 2, 0x8D => 8, 0x8E => 10, 0x8F => 16, _ => -1 };

        private static void parseCi(byte[] b, int o, int remaining, int plBase, Block2 b2)
        {
            if (remaining < 1) return;
            b2.CI = b[o];
            var el = ellLen(b2.CI);
            if (el >= 0)
            {
                if (remaining < 1 + el) return;
                b2.EllCi = b[o]; b2.EllCc = b[o + 1]; b2.EllAcc = b[o + 2];
                if (b2.CI == 0x8D || b2.CI == 0x8F)
                {
                    var snOff = b2.CI == 0x8F ? 11 : 3;
                    var sn = (uint)b[o + snOff] | (uint)b[o + snOff + 1] << 8 | (uint)b[o + snOff + 2] << 16 | (uint)b[o + snOff + 3] << 24;
                    b2.EllSecMode = (byte)((sn >> 29) & 7);
                }
                else b2.EllSecMode = 0;
                if (b2.EllSecMode != 0) return;
                parseCi(b, o + 1 + el, remaining - 1 - el, plBase + 1 + el, b2);
                return;
            }
            if (b2.CI == 0x90)
            {
                if (remaining < 2) return;
                var afl = b[o + 1];
                if (remaining < 2 + afl) return;
                parseCi(b, o + 2 + afl, remaining - 2 - afl, plBase + 2 + afl, b2);
                return;
            }
            if (b2.CI == 0x7A) { b2.AC = b[o + 1]; b2.ST = b[o + 2]; b2.CW = (ushort)(b[o + 4] << 8 | b[o + 3]); b2.PlOffset = (uint)(plBase + 5); }
            else if (b2.CI == 0x72) { b2.AC = b[o + 9]; b2.ST = b[o + 10]; b2.CW = (ushort)(b[o + 12] << 8 | b[o + 11]); b2.PlOffset = (uint)(plBase + 13); }
            else if (b2.CI == 0x78) b2.PlOffset = (uint)(plBase + 1);
            if (b2.CI == 0x78 && b[o + 1] == 0x0d && b[o + 2] == 0xff && b[o + 3] == 0x5f && b[o + 4] == 0x35)
            {
                b2.AC = b[o + 7]; b2.ST = b[o + 5]; b2.CW = (ushort)((b[o + 9] << 8) | b[o + 8]); b2.PlOffset = (uint)(plBase + 1); b2.QdsWalkBy = true;
            }
        }

        private static void parseBlock2(MData inp, Block1 b1, int block1Size, int plBase)
        {
            var b2 = b1.B2; var o = block1Size; var b = inp.Data;
            if (b1.KnxMode)
            {
                b2.KnxCtrl = b[o]; b2.Src = (ushort)(b[o + 1] << 8 | b[o + 2]); b2.Dst = (ushort)(b[o + 3] << 8 | b[o + 4]);
                b2.LNpci = b[o + 5]; b2.Tpci = b[o + 6]; b2.Apci = b[o + 7];
            }
            else
            {
                var remaining = inp.Length > (uint)block1Size ? (int)(inp.Length - (uint)block1Size) : 0;
                parseCi(b, o, remaining, plBase, b2);
            }
        }

        private static bool decodeFormatA(MData inp, MData outd, Block1 b1)
        {
            var d = inp.Data;
            b1.L = d[0]; b1.C = d[1];
            if (d[2] == 0xFF && d[3] == 0x03) { b1.KnxMode = true; Array.Copy(d, 4, b1.KnxSn, 0, 6); }
            else
            {
                b1.MStr = manufDecode((uint)(d[3] << 8 | d[2]) is var m ? (int)m : 0);
                b1.AId = bcd2int(d[7]) * 1000000 + bcd2int(d[6]) * 10000 + bcd2int(d[5]) * 100 + bcd2int(d[4]);
                b1.AVersion = d[8]; b1.ADevType = d[9];
            }
            outd.Length = (uint)(b1.L - 9 + BLOCK1A_SIZE - 2);
            if (!crcValid(d, 0, 10)) return false;
            var numBlocks = (uint)((b1.L - 9 + 15) / 16);
            unchecked
            {
                if (b1.L < 9 || (uint)((b1.L - 9) + numBlocks * 2) > inp.Length - BLOCK1A_SIZE) return false;
            }
            Array.Copy(d, outd.Data, BLOCK1A_SIZE - 2);
            for (var n = 0; n < numBlocks; n++)
            {
                var inPtr = BLOCK1A_SIZE + n * 18; var outPtr = n * 16 + BLOCK1A_SIZE - 2;
                var blockSize = Math.Min(b1.L - 9 - n * 16, 16) + 2;
                if (!crcValid(d, inPtr, blockSize - 2)) return false;
                Array.Copy(d, inPtr, outd.Data, outPtr, blockSize);
            }
            parseBlock2(inp, b1, BLOCK1A_SIZE, BLOCK1A_SIZE - 2);
            return true;
        }

        private static bool decodeFormatB(MData inp, MData outd, Block1 b1)
        {
            var d = inp.Data;
            b1.L = d[0]; b1.C = d[1];
            b1.MStr = manufDecode(d[3] << 8 | d[2]);
            b1.AId = bcd2int(d[7]) * 1000000 + bcd2int(d[6]) * 10000 + bcd2int(d[5]) * 100 + bcd2int(d[4]);
            b1.AVersion = d[8]; b1.ADevType = d[9];
            outd.Length = (uint)(b1.L - (9 + 2) + BLOCK1B_SIZE - 2);
            if (b1.L < 12 || b1.L + 1 > (int)inp.Length) return false;
            if (!crcValid(d, 0, Math.Min(b1.L - 1, (BLOCK1B_SIZE + BLOCK2B_SIZE) - 2))) return false;
            Array.Copy(d, outd.Data, Math.Min(b1.L - 11, BLOCK2B_SIZE - 2) + BLOCK1B_SIZE);
            var lOffset = BLOCK1B_SIZE + BLOCK2B_SIZE - 1;
            if (b1.L > lOffset + 2)
            {
                if (!crcValid(d, BLOCK1B_SIZE + BLOCK2B_SIZE, b1.L - lOffset - 2)) return false;
                Array.Copy(d, BLOCK2B_SIZE, outd.Data, BLOCK2B_SIZE - 2, b1.L - lOffset - 2);
                outd.Length -= 2;
            }
            outd.Length += 2;
            parseBlock2(inp, b1, BLOCK1B_SIZE, BLOCK1B_SIZE);
            return true;
        }

        private static int outputData(MData outd, Block1 b1, string mode)
        {
            Rtl433Message data;
            if (b1.KnxMode)
                data = new Rtl433Message().A("model", "KNX-RF").A("sn", Convert.ToHexString(b1.KnxSn).ToLowerInvariant()).A("knx_ctrl", (int)b1.B2.KnxCtrl).A("src", (int)b1.B2.Src)
                    .A("dst", (int)b1.B2.Dst).A("l_npci", (int)b1.B2.LNpci).A("tpci", (int)b1.B2.Tpci).A("apci", (int)b1.B2.Apci);
            else
                data = new Rtl433Message().A("model", "Wireless-MBus").A("mode", mode).A("M", b1.MStr).A("id", (long)b1.AId).A("version", (int)b1.AVersion).A("type", (int)b1.ADevType)
                    .A("type_string", deviceTypeStr(b1.ADevType)).A("C", (int)b1.C);
            data.A("data", Convert.ToHexString(outd.Data, 0, (int)Math.Min(outd.Length, (uint)outd.Data.Length)).ToLowerInvariant());
            var b2 = b1.B2;
            if (b2.EllCi != 0) { data.A("ell_ci", (int)b2.EllCi).A("ell_cc", (int)b2.EllCc).A("ell_acc", (int)b2.EllAcc); }
            if (b2.CI != 0 && b2.CI != b2.EllCi)
            {
                data.A("CI", (int)b2.CI);
                if (b2.PlOffset != 0) data.A("AC", (int)b2.AC).A("ST", (int)b2.ST).A("CW", (int)b2.CW);
            }
            if (!b1.KnxMode && b2.PlOffset == 0) { if (b2.EllCi != 0 && b2.EllSecMode != 0) data.A("payload_encrypted", 1); }
            else if ((b2.CW & 0x0500) != 0) data.A("payload_encrypted", 1);
            else parsePayload(data, b1, outd);
            data.A("mic", "CRC");
            Emit(data);
            return 1;
        }

        private static readonly byte[] PREAMBLE_T = { 0x54, 0x3D };
        private static readonly byte[] PREAMBLE_RA = { 0x55, 0x54, 0x76, 0x96 };
        private static readonly byte[] PREAMBLE_S = { 0x54, 0x76, 0x96 };
        private static readonly byte[] PREAMBLE_T_DN = { 0xaa, 0xab, 0x32 };

        private static int modeCT(BitBuffer bb)
        {
            var inp = new MData(); var outd = new MData(); var b1 = new Block1(); string mode;
            var bits = bb.BitsPerRow[0];
            if (bits < 32 + 13 * 8 || bits > 64 + 256 * 12) return DECODE_ABORT_LENGTH;
            var off = bb.Search(0, 0, PREAMBLE_T, 16);
            if (off + 13 * 8 >= bits) return DECODE_ABORT_EARLY;
            off += 16;
            int next = bitrow_get_byte(bb.Bb[0], off); off += 8;
            if (next == 0x54)
            {
                mode = "C";
                next = bitrow_get_byte(bb.Bb[0], off); off += 8;
                if (next == 0xCD)
                {
                    inp.Length = (uint)((bits - off) / 8); bb.ExtractBytes(0, off, inp.Data, (int)inp.Length * 8);
                    if (!decodeFormatA(inp, outd, b1)) return DECODE_FAIL_SANITY;
                }
                else if (next == 0x3D)
                {
                    inp.Length = (uint)((bits - off) / 8); bb.ExtractBytes(0, off, inp.Data, (int)inp.Length * 8);
                    if (!decodeFormatB(inp, outd, b1)) return DECODE_FAIL_SANITY;
                }
                else return 0;
            }
            else
            {
                mode = "T"; off -= 8;
                inp.Length = (uint)((bits - off) / 12);
                if (decode3of6Buffer(bb.Bb[0], off, inp.Data, inp.Length) < 0) return DECODE_FAIL_SANITY;
                if (!decodeFormatA(inp, outd, b1)) return DECODE_FAIL_SANITY;
            }
            outputData(outd, b1, mode);
            return 1;
        }

        private static int modeR(BitBuffer bb)
        {
            var inp = new MData(); var outd = new MData(); var b1 = new Block1(); var bits = bb.BitsPerRow[0];
            if (bits < 32 + 13 * 8 || bits > 64 + 256 * 8) return 0;
            var off = bb.Search(0, 0, PREAMBLE_RA, 32);
            if (off + 13 * 8 >= bits) return 0;
            off += 32;
            inp.Length = (uint)((bits - off) / 8); bb.ExtractBytes(0, off, inp.Data, (int)inp.Length * 8);
            if (!decodeFormatA(inp, outd, b1)) return 0;
            outputData(outd, b1, "R");
            return 1;
        }

        private static int modeS(BitBuffer bb)
        {
            var packet = new BitBuffer(); var inp = new MData(); var outd = new MData(); var b1 = new Block1(); var bits = bb.BitsPerRow[0];
            if (bits < 32 + 13 * 8 || bits > 64 + 256 * 8) return DECODE_ABORT_LENGTH;
            var offset = bb.Search(0, 0, PREAMBLE_T_DN, 24) + 24;
            if (offset < bits) { bb.Invert(); return DECODE_ABORT_EARLY; }
            var bitOffset = bb.Search(0, 0, PREAMBLE_S, 24) + 24;
            if (bitOffset >= bits) return DECODE_ABORT_EARLY;
            bb.ManchesterDecode(0, bitOffset, packet, 800);
            inp.Length = (uint)bits;
            packet.ExtractBytes(0, 0, inp.Data, (int)Math.Min(inp.Length, (uint)(inp.Data.Length * 8 - 8)));
            if (!decodeFormatA(inp, outd, b1)) return 0;
            outputData(outd, b1, "S");
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Wireless M-Bus, Mode C&T, 100kbps (-f 868.95M -s 1200k)", Modulation = Modulation.FskPcm, Short = 10, Long = 10, Reset = 500, Decode = bb => Run(bb, modeCT) });
            l.Add(new DeviceDef { Name = "Wireless M-Bus, Mode T, 32.768kbps (-f 868.3M -s 1000k)", Modulation = Modulation.FskPcm, Short = (float)(1000.0 / 32.768), Long = (float)(1000.0 / 32.768), Reset = (float)((1000.0 / 32.768) * 9), Decode = bb => Run(bb, modeCT) });
            l.Add(new DeviceDef { Name = "Wireless M-Bus, Mode S, 32.768kbps (-f 868.3M -s 1000k)", Modulation = Modulation.FskPcm, Short = (float)(1000.0 / 32.768), Long = (float)(1000.0 / 32.768), Reset = (float)((1000.0 / 32.768) * 9), Decode = bb => Run(bb, modeS) });
            l.Add(new DeviceDef { Name = "Wireless M-Bus, Mode R, 4.8kbps (-f 868.33M)", Modulation = Modulation.FskManchesterZeroBit, Short = 1000f / 4.8f / 2, Long = 0, Reset = 1000f / 4.8f * 1.5f, Disabled = true, Decode = bb => Run(bb, modeR) });
        }
    }
}
