// The two LoRa devices of rtl_433 (src/devices/cotech_36_9231.c and lorawan.c, GPL-2.0-or-later), hand ported. They take the payload of a LoRa packet as one row of bytes
// (see LoraBank). Like in rtl_433 they are off unless asked for. LoRaWAN is reported without keys: the MAC header fields and the raw MIC (no decryption, no MIC check).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_lora_devices
    {
        private static int cotech(BitBuffer bb)
        {
            if (bb.NumRows != 1 || bb.BitsPerRow[0] != 120) return DECODE_ABORT_LENGTH;
            var b = bb.Bb[0];
            if (b[0] != 0xd4) return DECODE_ABORT_EARLY;
            if (crc8(b, 15, 0x31, 0x00) != 0) return DECODE_FAIL_MIC;
            var id = (int)b[1]; var batteryLow = b[2] >> 3 & 1;
            var wind = ((b[2] & 1) << 8) | b[3]; var gust = ((b[2] >> 1 & 1) << 8) | b[4]; var windDir = ((b[2] >> 2 & 1) << 8) | b[5];
            var rain = ((b[6] & 0x0f) << 8) | b[7]; var tempRaw = ((b[8] & 0x0f) << 8) | b[9]; var humidity = (int)b[10];
            Emit(new Rtl433Message().A("model", "Cotech-369231").A("id", id).A("battery_ok", batteryLow == 0 ? 1 : 0).A("temperature_F", (double)((tempRaw - 400) * 0.1f)).A("humidity", humidity)
                .A("rain_mm", (double)(rain * 0.1f)).A("wind_dir_deg", windDir).A("wind_avg_m_s", (double)(wind * 0.1f)).A("wind_max_m_s", (double)(gust * 0.1f)).A("mic", "CRC"));
            return 1;
        }

        private static readonly string[] typeNames = { "Join Request", "Join Accept", "Unconfirmed Data Up", "Unconfirmed Data Down", "Confirmed Data Up", "Confirmed Data Down", "Rejoin Request", "Proprietary" };
        private static string rev(byte[] b, int off, int n) { var sb = new StringBuilder(); for (var i = n - 1; i >= 0; i--) sb.Append(b[off + i].ToString("x2")); return sb.ToString(); }
        private static string hexs(byte[] b, int off, int n) => Convert.ToHexString(b, off, n).ToLowerInvariant();

        // the keys of the user's LoRaWAN devices (Settings: "nwkskey=..,appskey=..,devaddr=..;..."); none = every frame is reported as it is, unverified and encrypted
        private static List<LoraWanSession> sessions = new();
        internal static List<string> SetSessions(string? text) { var problems = new List<string>(); sessions = LoraWanSession.ParseList(text, problems); return problems; }

        private static int lorawan(BitBuffer bb)
        {
            if (bb.NumRows != 1 || bb.BitsPerRow[0] % 8 != 0) return DECODE_ABORT_LENGTH;
            var len = bb.BitsPerRow[0] / 8; var b = bb.Bb[0];
            if (len < 5 || len > 255) return DECODE_ABORT_LENGTH;
            LoraWanFrame? f = null; var result = LoraWan.ErrDevice;
            foreach (var s in sessions) { result = LoraWan.Parse(s, b, len, out var fr); if (result == LoraWan.Ok) { f = fr; break; } if (result == LoraWan.ErrMic) return DECODE_FAIL_MIC; }
            if (f == null) { result = LoraWan.Parse(new LoraWanSession(), b, len, out var fr); if (result != LoraWan.Ok) return result == LoraWan.ErrLength ? DECODE_ABORT_LENGTH : DECODE_ABORT_EARLY; f = fr; }
            var m = new Rtl433Message().A("model", "LoRaWAN").A("message_type", typeNames[f.MessageType]).A("major", f.Major);
            if (f.MessageType == 0) m.A("join_eui", rev(b, 1, 8)).A("dev_eui", rev(b, 9, 8)).A("dev_nonce", f.DevNonce);
            else if (f.MessageType == 1)
            {
                if (!f.JoinAcceptDecrypted) m.A("encrypted", hexs(b, 1, len - 1));
                else
                {
                    var ja = f.JoinAccept;
                    m.A("join_nonce", rev(ja, 0, 3)).A("net_id", rev(ja, 3, 3)).A("dev_addr", rev(ja, 6, 4)).A("dl_settings", (int)ja[10]).A("rx_delay", (int)ja[11]);
                    if (len == 33) m.A("cf_list", hexs(ja, 12, 16));
                }
            }
            else if (f.MessageType >= 2 && f.MessageType <= 5)
            {
                m.A("dev_addr", rev(b, 1, 4)).A("fctrl", f.FCtrl).A("fcnt", b[6] | (b[7] << 8)).A("fcnt_full", f.FCnt.ToString(CultureInfo.InvariantCulture));
                if (f.FOptsLen > 0) m.A("fopts", hexs(b, 8, f.FOptsLen));
                if (f.HasFPort)
                {
                    m.A("fport", f.FPort);
                    if (f.PayloadLen > 0) { m.A("frm_payload_encrypted", hexs(b, f.PayloadOffset, f.PayloadLen)); if (f.FrmDecrypted) m.A("frm_payload", hexs(f.FrmPayload, 0, f.PayloadLen)); }
                }
            }
            else m.A("payload", hexs(b, 1, len - 5));
            if (f.MicVerified) m.A("mic", "CMAC"); else m.A("mic_raw", hexs(b, len - 4, 4));
            Emit(m);
            return 1;
        }

        // ELSYS ERS indoor sensors (elsys_ers.c): the application payload of a LoRaWAN data frame, a list of tagged measurements. Needs the keys, like the original.
        private static int MeasurementSize(int type) => type switch
        {
            0x01 => 2, 0x02 => 1, 0x03 => 3, 0x04 => 2, 0x05 => 1, 0x06 => 2, 0x07 => 2, 0x08 => 2, 0x09 => 6, 0x0a => 2, 0x0b => 4, 0x0c => 2, 0x0d => 1, 0x0e => 2, 0x0f => 1, 0x10 => 4, 0x11 => 1, 0x12 => 1, 0x13 => 65,
            0x14 => 4, 0x15 => 2, 0x16 => 2, 0x17 => 4, 0x18 => 2, 0x19 => 2, 0x1a => 1, 0x1b => 4, 0x1c => 2, 0x3d => 4, _ => 0,
        };
        private static bool IsErsMeasurement(int t) => t is 0x01 or 0x02 or 0x04 or 0x05 or 0x06 or 0x07 or 0x11 or 0x13 or 0x15 or 0x1c;
        private static int Be16(byte[] b, int o) => (b[o] << 8) | b[o + 1];

        private static int elsys(BitBuffer bb)
        {
            if (bb.NumRows != 1 || bb.BitsPerRow[0] % 8 != 0) return DECODE_ABORT_LENGTH;
            var len = bb.BitsPerRow[0] / 8; var b = bb.Bb[0];
            foreach (var s in sessions)
            {
                var result = LoraWan.Parse(s, b, len, out var f);
                if (result == LoraWan.ErrLength) return DECODE_ABORT_LENGTH; if (result == LoraWan.ErrMic) return DECODE_FAIL_MIC; if (result != LoraWan.Ok) continue;
                if ((f.MessageType != 2 && f.MessageType != 4) || !f.HasFPort || f.FPort != s.Port || !f.FrmDecrypted || f.PayloadLen == 0) return DECODE_ABORT_EARLY;
                if (!f.MicVerified && !s.HasDevAddr) return DECODE_ABORT_EARLY;
                var pl = f.FrmPayload; var n = f.PayloadLen;
                var present = new bool[64]; var off = new int[64]; var ageOf = new uint[64]; uint commonAge = 0; var hasCommon = 0; var recognized = 0;
                for (var o = 0; o < n;)
                {
                    int tag = pl[o++]; var type = tag & 0x3f; var tsSize = new[] { 0, 1, 2, 4 }[tag >> 6]; var vs = MeasurementSize(type);
                    if (vs == 0 || vs + tsSize > n - o) { recognized = 0; break; }
                    var voff = o; o += vs; uint age = 0; for (var i = 0; i < tsSize; i++) age = (age << 8) | pl[o++];
                    if (!present[type] || age < ageOf[type]) { off[type] = voff; ageOf[type] = age; present[type] = true; }
                    if (IsErsMeasurement(type)) { recognized++; if (hasCommon == 0) { commonAge = age; hasCommon = 1; } else if (commonAge != age) hasCommon = -1; }
                }
                if (recognized == 0) return DECODE_ABORT_EARLY;
                if ((present[0x02] && pl[off[0x02]] > 100) || (present[0x06] && Be16(pl, off[0x06]) > 10000) || (present[0x11] && pl[off[0x11]] > 2) || (present[0x1c] && Be16(pl, off[0x1c]) > 60000)) return DECODE_FAIL_SANITY;
                var eye = present[0x13] || present[0x11]; var voc = present[0x1c]; var sound = present[0x15]; var co2 = present[0x06];
                var m = new Rtl433Message().A("model", eye ? "ELSYS-ERSEye" : voc ? "ELSYS-ERSVOC" : sound ? "ELSYS-ERSSound" : co2 ? "ELSYS-ERSCO2" : "ELSYS-ERS")
                    .A("id", rev(b, 1, 4)).A("fport", f.FPort).A("fcnt", f.FCnt.ToString(CultureInfo.InvariantCulture));
                if (present[0x01]) m.A("temperature_C", (double)((short)Be16(pl, off[0x01]) * 0.1f));
                if (present[0x02]) m.A("humidity", (int)pl[off[0x02]]);
                if (present[0x04]) m.A("light_lux", Be16(pl, off[0x04]));
                if (present[0x05]) m.A("motion_count", (int)pl[off[0x05]]);
                if (present[0x06]) m.A("co2_ppm", Be16(pl, off[0x06]));
                if (present[0x07]) m.A("battery_mV", Be16(pl, off[0x07]));
                if (present[0x11]) m.A("occupancy", (int)pl[off[0x11]]);
                if (present[0x13])
                {
                    var o = off[0x13]; int min = pl[o + 1], max = pl[o + 1]; for (var i = 2; i < 65; i++) { min = Math.Min(min, pl[o + i]); max = Math.Max(max, pl[o + i]); }
                    m.A("room_ir_min_C", (double)(pl[o] + min * 0.1f)).A("room_ir_max_C", (double)(pl[o] + max * 0.1f));
                }
                if (present[0x15]) m.A("sound_peak_dB", (int)pl[off[0x15]]).A("sound_avg_dB", (int)pl[off[0x15] + 1]);
                if (present[0x1c]) m.A("voc_ppb", Be16(pl, off[0x1c]));
                if (hasCommon > 0 && commonAge != 0) m.A("age_s", (int)commonAge);
                if (f.MicVerified) m.A("mic", "CMAC");
                Emit(m);
                return 1;
            }
            return DECODE_ABORT_EARLY;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Cotech 36-9231 FT020TL LoRa weather station", Modulation = Modulation.Lora, Disabled = true, Decode = bb => Run(bb, cotech) });
            l.Add(new DeviceDef { Name = "LoRaWAN", Modulation = Modulation.Lora, Disabled = true, Decode = bb => Run(bb, lorawan) });
            l.Add(new DeviceDef { Name = "ELSYS ERS Series LoRaWAN sensors", Modulation = Modulation.Lora, Disabled = true, Decode = bb => Run(bb, elsys) });
        }
    }
}
