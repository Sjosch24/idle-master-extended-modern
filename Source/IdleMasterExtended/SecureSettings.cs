using System;
using System.Security.Cryptography;

namespace IdleMasterExtended
{
    /// <summary>
    /// DPAPI wrapper for the sensitive credential settings (sessionid,
    /// steamLoginSecure, steamparental, steamRememberLogin, steamMachineAuth).
    /// A protected value is stored in user.config as "DPAPI1:&lt;base64&gt;"
    /// ciphertext bound to the current Windows user
    /// (DataProtectionScope.CurrentUser), so copying user.config to another
    /// machine/user — or scanning it for plaintext tokens — no longer yields
    /// Steam credentials.
    /// Legacy plaintext values pass through untouched and are re-encrypted by
    /// the one-time startup migration (Settings.MigrateSensitiveSettingsToCipher).
    /// Ciphertext that cannot be decrypted (e.g. copied from another machine)
    /// is treated as empty, forcing a clean re-login instead of crashing.
    /// Limitation (inherent to any per-user secret store): a process running as
    /// the same Windows user can still decrypt via the same API. This protects
    /// the file at rest, not the running session.
    /// </summary>
    internal static class SecureSettings
    {
        private const string Prefix = "DPAPI1:";

        /// <summary>Encrypts a value for storage at rest. Empty values stay empty.</summary>
        public static string Protect(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (IsProtected(value)) return value; // already protected — keep as is
            try
            {
                var plain = System.Text.Encoding.UTF8.GetBytes(value);
                var cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                return Prefix + Convert.ToBase64String(cipher);
            }
            catch
            {
                // DPAPI unavailable/failing: keep the session working rather than losing it.
                return value;
            }
        }

        /// <summary>
        /// Decrypts a stored value. Plaintext (pre-migration legacy) passes through;
        /// undecryptable ciphertext (other user/machine) or corruption yields empty,
        /// i.e. signed out.
        /// </summary>
        public static string Unprotect(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (!IsProtected(value)) return value; // legacy plaintext — read as is
            try
            {
                var cipher = Convert.FromBase64String(value.Substring(Prefix.Length));
                var plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
                return System.Text.Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>True when the value carries the DPAPI ciphertext marker.</summary>
        public static bool IsProtected(string value)
        {
            return !string.IsNullOrEmpty(value)
                   && value.StartsWith(Prefix, StringComparison.Ordinal);
        }
    }
}