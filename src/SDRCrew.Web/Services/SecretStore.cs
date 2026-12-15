using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Keeps a secret (a receiver password) in a settings file without writing it in clear: it is encrypted with the Windows data protection
    /// of the user account (DPAPI), so the file is useless on another computer or for another user. On Linux and macOS it is encrypted (AES-GCM)
    /// with a random key kept in a file of the user's data folder that only the user can read ("k1:" prefix): the settings file alone is useless
    /// (copied to another computer, or sent by mistake), but whoever can read the user's files can read the key too, like with DPAPI under the same
    /// account. A system keychain (macOS Keychain, libsecret) can replace the key file later (ROADMAP_MP_2_NUCLEO.md). If nothing can protect the
    /// secret, nothing is stored (returns null) rather than writing it in clear.
    /// </summary>
    public static class SecretStore
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const string PortablePrefix = "k1:";

        /// <summary>Where the key of the portable protection lives; changed by the tests.</summary>
        public static string KeyFilePath { get; set; } = Path.Combine(PlatformPaths.UserDataDir, "secret.key");

        private static byte[]? LoadKey(bool create)
        {
            try
            {
                if (File.Exists(KeyFilePath)) { var k = File.ReadAllBytes(KeyFilePath); return k.Length == 32 ? k : null; }
                if (!create) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(KeyFilePath)!);
                var key = RandomNumberGenerator.GetBytes(32);
                // created readable by the user only: on Unix the permissions are set before the key is written
                using (var fs = new FileStream(KeyFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(KeyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    fs.Write(key, 0, key.Length);
                }
                return key;
            }
            catch (Exception) { return null; }
        }

        /// <summary>The protection used on Linux and macOS (public so that it can be tested on any system).</summary>
        public static string? ProtectPortable(string secret)
        {
            if (string.IsNullOrEmpty(secret)) return null;
            var key = LoadKey(true); if (key == null) return null;
            try
            {
                var nonce = RandomNumberGenerator.GetBytes(12); var plain = Encoding.UTF8.GetBytes(secret);
                var cipher = new byte[plain.Length]; var tag = new byte[16];
                using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
                var all = new byte[12 + 16 + cipher.Length]; nonce.CopyTo(all, 0); tag.CopyTo(all, 12); cipher.CopyTo(all, 28);
                return PortablePrefix + Convert.ToBase64String(all);
            }
            catch (Exception) { return null; }
        }

        public static string? UnprotectPortable(string? text)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith(PortablePrefix, StringComparison.Ordinal)) return null;
            var key = LoadKey(false); if (key == null) return null;
            try
            {
                var all = Convert.FromBase64String(text[PortablePrefix.Length..]); if (all.Length < 28) return null;
                var plain = new byte[all.Length - 28];
                using (var aes = new AesGcm(key, 16)) aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), plain);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception) { return null; }
        }

        private static string? Run(byte[] input, bool protect)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var inBlob = new DataBlob { cbData = input.Length, pbData = Marshal.AllocHGlobal(Math.Max(1, input.Length)) };
            try
            {
                Marshal.Copy(input, 0, inBlob.pbData, input.Length);
                var ok = protect
                    ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob);
                if (!ok) return null;
                try
                {
                    var bytes = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, bytes, 0, bytes.Length);
                    return protect ? Convert.ToBase64String(bytes) : Encoding.UTF8.GetString(bytes);
                }
                finally { LocalFree(outBlob.pbData); }
            }
            catch { return null; }
            finally { Marshal.FreeHGlobal(inBlob.pbData); }
        }

        /// <summary>The secret as encrypted text to put in a file, or null if it could not be protected.</summary>
        public static string? Protect(string secret) =>
            string.IsNullOrEmpty(secret) ? null : OperatingSystem.IsWindows() ? Run(Encoding.UTF8.GetBytes(secret), true) : ProtectPortable(secret);

        /// <summary>The secret back from the encrypted text, or null if it is not valid for this user.</summary>
        public static string? Unprotect(string? protectedText)
        {
            if (string.IsNullOrEmpty(protectedText)) return null;
            if (protectedText.StartsWith(PortablePrefix, StringComparison.Ordinal)) return UnprotectPortable(protectedText);
            try { return Run(Convert.FromBase64String(protectedText), false); } catch { return null; }
        }
    }
}
