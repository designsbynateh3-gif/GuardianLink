using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace GuardianLink.Guard
{
    /// <summary>
    /// Fault-tolerant twin of GuardianLink.App.Security.IntegrityGuard, kept deliberately small
    /// and dependency-free so the watchdog service can verify signatures the app produced (and
    /// vice versa). Both read the same machine key: HKLM\Software\WinProtectCore\IntegrityKey,
    /// a value only Administrators/SYSTEM can write — a standard-user student cannot forge
    /// signatures, so a planted parent_exit.flag (which standard users CAN write) fails the
    /// verify below and the watchdog refuses to stand down.
    /// </summary>
    internal static class IntegrityVerifier
    {
        private const string KeyPath = @"Software\WinProtectCore";
        private const string KeyName = "IntegrityKey";

        private static byte[]? _cachedKey;

        private static byte[]? GetKey()
        {
            if (_cachedKey != null) return _cachedKey;
            byte[]? key = null;
            try
            {
                using var keyRoot = Registry.LocalMachine.OpenSubKey(KeyPath, false);
                var stored = keyRoot?.GetValue(KeyName) as byte[];
                if (stored is { Length: >= 32 }) key = stored;
            }
            catch { }

            _cachedKey = key;
            return key;
        }

        internal static string Sign(string canonicalText)
        {
            var key = GetKey();
            if (key == null) return string.Empty;
            try
            {
                using var hmac = new HMACSHA256(key);
                var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonicalText));
                return Convert.ToBase64String(hash);
            }
            catch { return string.Empty; }
        }

        internal static bool Verify(string canonicalText, string? signature)
        {
            if (string.IsNullOrEmpty(signature)) return false;
            string expected = Sign(canonicalText);
            if (string.IsNullOrEmpty(expected)) return false;
            try
            {
                var a = Convert.FromBase64String(expected);
                var b = Convert.FromBase64String(signature);
                if (a.Length != b.Length) return false;
                return CryptographicOperations.FixedTimeEquals(a, b);
            }
            catch { return false; }
        }

        internal static bool VerifyFlagFile(string path, out string timestamp)
        {
            timestamp = string.Empty;
            try
            {
                var lines = System.IO.File.ReadAllLines(path);
                if (lines.Length < 2) return false;
                timestamp = lines[0].Trim();
                if (!DateTime.TryParse(timestamp, out _)) return false;
                return Verify(timestamp, lines[1]?.Trim());
            }
            catch { return false; }
        }
    }
}