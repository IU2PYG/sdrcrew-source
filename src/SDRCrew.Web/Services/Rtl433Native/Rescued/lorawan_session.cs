// LoRaWAN 1.0.x MAC parsing, integrity and decryption: port of rtl_433 src/lorawan.c (Benjamin Larsson, GPL-2.0-or-later), with the AES-128 block and CMAC of the .NET library.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    /// <summary>The keys and counters of one LoRaWAN device ("nwkskey=..,appskey=..,devaddr=..,appkey=..,fcnt=..,port=5").</summary>
    internal sealed class LoraWanSession
    {
        public byte[] NwkSKey = new byte[16], AppSKey = new byte[16], AppKey = new byte[16];
        public bool HasNwkSKey, HasAppSKey, HasAppKey, HasDevAddr, HasFcntUp, HasFcntDown, HasDevNonce;
        public uint DevAddr, FcntUp, FcntDown; public ushort DevNonce; public int Port = 5;

        private static byte[]? ParseKey(string text)
        {
            if (text.Length != 32) return null;
            try { return Convert.FromHexString(text); } catch { return null; }
        }

        /// <summary>0 = unknown option, -1 = bad value, 1 = taken (the same as lorawan_session_set_option).</summary>
        public int SetOption(string key, string value)
        {
            key = key.Trim().ToLowerInvariant(); value = value.Trim(); bool ok;
            switch (key)
            {
                case "nwkskey": { var k = ParseKey(value); ok = k != null; if (ok) NwkSKey = k!; HasNwkSKey = ok; break; }
                case "appskey": { var k = ParseKey(value); ok = k != null; if (ok) AppSKey = k!; HasAppSKey = ok; break; }
                case "appkey": { var k = ParseKey(value); ok = k != null; if (ok) AppKey = k!; HasAppKey = ok; break; }
                case "devaddr": ok = uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out DevAddr); HasDevAddr = ok; break;
                case "fcnt": case "fcnt_up": ok = TryNum(value, out FcntUp); HasFcntUp = ok; break;
                case "fcnt_down": ok = TryNum(value, out FcntDown); HasFcntDown = ok; break;
                case "port": { ok = int.TryParse(value, out var p) && p >= 1 && p <= 254; if (ok) Port = p; break; }
                default: return 0;
            }
            return ok ? 1 : -1;
        }

        private static bool TryNum(string v, out uint n) => v.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? uint.TryParse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n) : uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);

        /// <summary>Sessions from the settings text: one per ';', options separated by ','. Bad options are listed in <paramref name="problems"/>.</summary>
        public static List<LoraWanSession> ParseList(string? text, List<string>? problems = null)
        {
            var list = new List<LoraWanSession>();
            foreach (var part in (text ?? "").Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var s = new LoraWanSession();
                foreach (var tok in part.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = tok.Split('=', 2); if (kv.Length != 2) { problems?.Add("LoRaWAN: " + tok.Trim()); continue; }
                    var r = s.SetOption(kv[0], kv[1]); if (r <= 0) problems?.Add("LoRaWAN: " + tok.Trim());
                }
                list.Add(s);
            }
            return list;
        }
    }

    /// <summary>One parsed LoRaWAN frame (lorawan_frame_t).</summary>
    internal sealed class LoraWanFrame
    {
        public int MessageType, Major, Direction; public byte[] Bytes = Array.Empty<byte>(); public int Len;
        public int JoinEui, DevEui, DevNonce;           // offsets into Bytes (join request)
        public bool JoinAcceptDecrypted; public byte[] JoinAccept = new byte[32]; public int JoinAcceptLen;
        public uint DevAddr; public int FCtrl, FOptsLen, FOptsOffset; public uint FCnt; public bool HasFPort; public int FPort;
        public int PayloadOffset, PayloadLen; public byte[] FrmPayload = Array.Empty<byte>(); public bool FrmDecrypted;
        public int MicOffset = -1; public byte[]? MicBytes; public bool MicVerified;
    }

    internal static class LoraWan
    {
        public const int Ok = 0, ErrLength = 1, ErrFormat = 2, ErrMic = 3, ErrDevice = 4;

        private static byte[] AesBlock(byte[] key, byte[] block) { using var a = Aes.Create(); a.Key = key; return a.EncryptEcb(block.AsSpan(0, 16), PaddingMode.None); }

        private static byte[] Dbl(byte[] x) { var r = new byte[16]; var carry = 0; for (var i = 15; i >= 0; i--) { var v = (x[i] << 1) | carry; r[i] = (byte)v; carry = (x[i] & 0x80) != 0 ? 1 : 0; } if ((x[0] & 0x80) != 0) r[15] ^= 0x87; return r; }

        /// <summary>AES-128 CMAC (RFC 4493).</summary>
        public static byte[] Cmac(byte[] key, byte[] msg, int len)
        {
            var l = AesBlock(key, new byte[16]); var k1 = Dbl(l); var k2 = Dbl(k1);
            var n = (len + 15) / 16; var complete = len > 0 && len % 16 == 0; if (n == 0) n = 1;
            var last = new byte[16];
            if (complete) { for (var i = 0; i < 16; i++) last[i] = (byte)(msg[(n - 1) * 16 + i] ^ k1[i]); }
            else { var rem = len - (n - 1) * 16; for (var i = 0; i < rem; i++) last[i] = msg[(n - 1) * 16 + i]; last[rem] = 0x80; for (var i = 0; i < 16; i++) last[i] ^= k2[i]; }
            var x = new byte[16];
            for (var b = 0; b < n - 1; b++) { for (var i = 0; i < 16; i++) x[i] ^= msg[b * 16 + i]; x = AesBlock(key, x); }
            for (var i = 0; i < 16; i++) x[i] ^= last[i];
            return AesBlock(key, x);
        }

        private static uint Le32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        private static void StoreLe32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        private static bool MicMatches(byte[] calc, byte[] b, int o) { for (var i = 0; i < 4; i++) if (calc[i] != b[o + i]) return false; return true; }

        private static uint ExpandCounter(uint previous, bool initialized, ushort low)
        {
            if (!initialized) return low;
            var candidate = (previous & 0xffff0000U) | low;
            if (candidate < previous && previous - candidate > 0x8000U) candidate += 0x10000U;
            else if (candidate > previous && candidate - previous > 0x8000U && candidate >= 0x10000U) candidate -= 0x10000U;
            return candidate;
        }

        private static byte[] CryptPayload(byte[] key, byte[] b, int addrOffset, uint counter, int direction, int off, int len)
        {
            var block = new byte[16]; block[0] = 0x01; block[5] = (byte)direction; Array.Copy(b, addrOffset, block, 6, 4); StoreLe32(block, 10, counter);
            var o = new byte[len];
            for (int offset = 0, index = 1; offset < len; offset += 16, index++)
            {
                block[15] = (byte)index; var stream = AesBlock(key, block); var n = Math.Min(16, len - offset);
                for (var i = 0; i < n; i++) o[offset + i] = (byte)(b[off + offset + i] ^ stream[i]);
            }
            return o;
        }

        private static byte[] DataMic(byte[] key, byte[] msg, int msgLen, byte[] devAddr4, uint counter, int direction)
        {
            var input = new byte[16 + msgLen]; input[0] = 0x49; input[5] = (byte)direction; Array.Copy(devAddr4, 0, input, 6, 4); StoreLe32(input, 10, counter); input[15] = (byte)msgLen; Array.Copy(msg, 0, input, 16, msgLen);
            return Cmac(key, input, 16 + msgLen);
        }

        private static byte[] DeriveKey(byte[] appkey, byte type, byte[] joinAccept, ushort devNonce)
        {
            var input = new byte[16]; input[0] = type; Array.Copy(joinAccept, 0, input, 1, 6); input[7] = (byte)devNonce; input[8] = (byte)(devNonce >> 8);
            return AesBlock(appkey, input);
        }

        public static int Parse(LoraWanSession s, byte[] bytes, int len, out LoraWanFrame f)
        {
            f = new LoraWanFrame { Bytes = bytes, Len = len };
            if (len < 5 || len > 255) return ErrLength;
            f.MessageType = bytes[0] >> 5; f.Major = bytes[0] & 3;
            if (f.Major != 0) return ErrFormat;
            if (f.MessageType == 0)
            {
                if (len != 23) return ErrLength;
                f.JoinEui = 1; f.DevEui = 9; f.DevNonce = bytes[17] | (bytes[18] << 8); f.MicOffset = len - 4;
                if (s.HasAppKey)
                {
                    var mic = Cmac(s.AppKey, bytes, len - 4); if (!MicMatches(mic, bytes, len - 4)) return ErrMic;
                    f.MicVerified = true; s.DevNonce = (ushort)f.DevNonce; s.HasDevNonce = true;
                }
                return Ok;
            }
            if (f.MessageType == 1)
            {
                if (len != 17 && len != 33) return ErrLength;
                f.PayloadOffset = 1; f.PayloadLen = len - 1;
                if (!s.HasAppKey) return Ok;
                for (var offset = 0; offset < len - 1; offset += 16) { var blk = new byte[16]; Array.Copy(bytes, 1 + offset, blk, 0, 16); Array.Copy(AesBlock(s.AppKey, blk), 0, f.JoinAccept, offset, 16); }
                var micInput = new byte[1 + 28]; micInput[0] = bytes[0]; Array.Copy(f.JoinAccept, 0, micInput, 1, len - 5);
                f.MicBytes = new byte[4]; Array.Copy(f.JoinAccept, len - 5, f.MicBytes, 0, 4);
                var calc = Cmac(s.AppKey, micInput, len - 4); for (var i = 0; i < 4; i++) if (calc[i] != f.MicBytes[i]) return ErrMic;
                f.JoinAcceptDecrypted = true; f.MicVerified = true; f.JoinAcceptLen = len - 1;
                s.DevAddr = Le32(f.JoinAccept, 6); s.HasDevAddr = true;
                if (s.HasDevNonce)
                {
                    s.NwkSKey = DeriveKey(s.AppKey, 0x01, f.JoinAccept, s.DevNonce); s.AppSKey = DeriveKey(s.AppKey, 0x02, f.JoinAccept, s.DevNonce);
                    s.HasNwkSKey = true; s.HasAppSKey = true; s.HasFcntUp = false; s.HasFcntDown = false;
                }
                return Ok;
            }
            if (f.MessageType >= 2 && f.MessageType <= 5)
            {
                if (len < 12) return ErrLength;
                f.DevAddr = Le32(bytes, 1);
                if (s.HasDevAddr && f.DevAddr != s.DevAddr) return ErrDevice;
                f.FCtrl = bytes[5]; f.FOptsLen = bytes[5] & 0x0f; f.FOptsOffset = 8;
                var payloadEnd = len - 4; var portOffset = 8 + f.FOptsLen;
                if (portOffset > payloadEnd) return ErrLength;
                f.Direction = f.MessageType == 3 || f.MessageType == 5 ? 1 : 0;
                var low = (ushort)(bytes[6] | (bytes[7] << 8));
                var state = f.Direction == 1 ? s.FcntDown : s.FcntUp; var valid = f.Direction == 1 ? s.HasFcntDown : s.HasFcntUp;
                f.FCnt = ExpandCounter(state, valid, low); f.MicOffset = len - 4;
                if (s.HasNwkSKey)
                {
                    var devAddr4 = new byte[4]; Array.Copy(bytes, 1, devAddr4, 0, 4);
                    var mic = DataMic(s.NwkSKey, bytes, len - 4, devAddr4, f.FCnt, f.Direction);
                    if (!MicMatches(mic, bytes, len - 4)) return ErrMic;
                    f.MicVerified = true;
                    if (f.Direction == 1) { s.FcntDown = f.FCnt; s.HasFcntDown = true; } else { s.FcntUp = f.FCnt; s.HasFcntUp = true; }
                }
                if (portOffset < payloadEnd)
                {
                    f.HasFPort = true; f.FPort = bytes[portOffset]; f.PayloadOffset = portOffset + 1; f.PayloadLen = payloadEnd - portOffset - 1;
                    byte[]? key = f.FPort == 0 ? (s.HasNwkSKey ? s.NwkSKey : null) : (s.HasAppSKey ? s.AppSKey : null);
                    if (key != null && f.PayloadLen > 0) { f.FrmPayload = CryptPayload(key, bytes, 1, f.FCnt, f.Direction, f.PayloadOffset, f.PayloadLen); f.FrmDecrypted = true; }
                }
                return Ok;
            }
            f.PayloadOffset = 1; f.PayloadLen = len - 5; f.MicOffset = len - 4;
            return Ok;
        }
    }
}
