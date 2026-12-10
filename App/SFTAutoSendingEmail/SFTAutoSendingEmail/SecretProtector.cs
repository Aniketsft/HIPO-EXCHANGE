using System;
using System.Security.Cryptography;
using System.Text;

namespace AutoEmailer
{
    /// <summary>
    /// Protects sensitive profile credentials (SMTP Password, OAuth Client Secret) at rest in profiles.json
    /// using Windows DPAPI (LocalMachine scope so both the interactive WinForms GUI and the Windows Service
    /// running on the same host can decrypt saved profiles).
    /// </summary>
    public static class SecretProtector
    {
        public const string ProtectedPrefix = "dpapi:v1:";

        // Application-specific entropy to bind ciphertext to HIPO Docs
        private static readonly byte[] AppEntropy =
            Encoding.UTF8.GetBytes("HIPODocs.SecretProtector.v1.2026");

        public static bool IsProtected(string? value) =>
            !string.IsNullOrEmpty(value) &&
            value.StartsWith(ProtectedPrefix, StringComparison.Ordinal);

        public static string Protect(string? plaintext)
        {
            if (string.IsNullOrEmpty(plaintext))
                return "";

            if (IsProtected(plaintext))
                return plaintext;

            byte[] rawBytes = Encoding.UTF8.GetBytes(plaintext);
            byte[] encrypted = ProtectedData.Protect(rawBytes, AppEntropy, DataProtectionScope.LocalMachine);
            return ProtectedPrefix + Convert.ToBase64String(encrypted);
        }

        public static string Unprotect(string? storedValue)
        {
            if (string.IsNullOrEmpty(storedValue))
                return "";

            // Backward compatibility: legacy profiles.json files stored plaintext passwords.
            // Return as-is in memory; the next SaveProfiles() call will automatically encrypt it.
            if (!IsProtected(storedValue))
                return storedValue;

            string base64 = storedValue.Substring(ProtectedPrefix.Length);
            try
            {
                byte[] cipherBytes = Convert.FromBase64String(base64);
                byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, AppEntropy, DataProtectionScope.LocalMachine);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                throw new InvalidOperationException(
                    "Failed to decrypt a protected credential in profiles.json. " +
                    "If profiles.json was copied from another machine, please re-enter the credentials and save again.",
                    ex);
            }
        }
    }
}
