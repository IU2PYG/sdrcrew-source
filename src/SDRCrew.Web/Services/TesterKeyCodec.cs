using System;
using System.Text;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Light obfuscation (not encryption) of the alpha testers' key when it is built into an alpha installer: the installer is handed privately to the testers, so the key is as private as the
    /// file; the obfuscation only keeps it from showing up as plain text in the program file. The key is a read-only access token of the private alpha repository, nothing else.
    /// tools/release.ps1 writes the same transformation (XOR with the mask, then base64).
    /// </summary>
    public static class TesterKeyCodec
    {
        private static readonly byte[] Mask = Encoding.UTF8.GetBytes("SDRCrew-alpha-key");

        public static string Encode(string key)
        {
            var b = Encoding.UTF8.GetBytes(key);
            for (var i = 0; i < b.Length; i++) b[i] ^= Mask[i % Mask.Length];
            return Convert.ToBase64String(b);
        }

        public static string Decode(string encoded)
        {
            if (string.IsNullOrEmpty(encoded)) return "";
            try
            {
                var b = Convert.FromBase64String(encoded);
                for (var i = 0; i < b.Length; i++) b[i] ^= Mask[i % Mask.Length];
                return Encoding.UTF8.GetString(b);
            }
            catch (FormatException) { return ""; }
        }
    }
}
