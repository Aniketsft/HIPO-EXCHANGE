using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoEmailer
{
    public enum LicenseState
    {
        Valid,
        Missing,
        Corrupted,
        Expired,
        Premature,
        ClockRollbackDetected
    }

    public class LicenseDetails
    {
        public string TenantId { get; set; } = "";
        public string PlanCode { get; set; } = "";
        public int MaxUsers { get; set; }
        public int MaxCompanies { get; set; }
        public DateTime ExpiryDate { get; set; }
        public DateTime IssuedAt { get; set; }
        public int DaysRemaining => (int)Math.Max(0, (ExpiryDate - DateTime.UtcNow).TotalDays);
    }

    public class LicenseValidationResult
    {
        public LicenseState State { get; set; }
        public string Message { get; set; } = "";
        public LicenseDetails? Details { get; set; }
        public bool IsValid => State == LicenseState.Valid;
    }

    public static class LicenseValidator
    {
        public const string EmbeddedPublicKeyPem = @"-----BEGIN RSA PUBLIC KEY-----
MIIBCgKCAQEAzhh1XOnwHHqzDXCFtuWXU7FgVzEA57g1vrfw4+QeQWmOSHVoLAlS
h6zXLHikCH2pHxDSuSi2Sy8iG9Nnv5D4NyJVgNqlnu6nue2YdjQkIUFxqqKMks4G
OFc0dOv+/5lHSWMhFj2NutBiLHLY1Se/ttiHmPjFdF6uztlExaSjsGh2KH8BbY75
mj62hqYHxiTVWxP0Jswo7mWyfcAe2MM7FsPeYdtw3hp80uxSbxNUSJAQ5T2FDjvZ
NuXdhOdpsp9QZh7ZkQDFHB0lANqpSOT1vEYBOT5jebxw6i5tVwNLXSOjmUjrmEcf
PGq7dL9KeeD5O/ChSRh7PPan64Ea6qmzXQIDAQAB
-----END RSA PUBLIC KEY-----";

        public static string ResolvePublicKeyPem()
        {
            // Cryptographically bound to the compiled embedded key to prevent unauthorized key substitution
            return EmbeddedPublicKeyPem;
        }

        public static LicenseValidationResult ValidateTokenString(
            string token,
            string? customPublicKeyPem = null,
            DateTime? utcNowOverride = null)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Missing,
                    Message = "License token is empty."
                };
            }

            token = token.Trim();
            var parts = token.Split('.');
            if (parts.Length != 2)
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Corrupted,
                    Message = "Invalid license format. Expected payload.signature"
                };
            }

            string payloadBase64 = parts[0];
            string signatureBase64 = parts[1];

            byte[] rawPayloadBytes;
            byte[] signatureBytes;
            try
            {
                rawPayloadBytes = Convert.FromBase64String(payloadBase64);
                signatureBytes = Convert.FromBase64String(signatureBase64);
            }
            catch
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Corrupted,
                    Message = "License payload contains invalid Base64 characters."
                };
            }

            string publicKeyPem = customPublicKeyPem ?? ResolvePublicKeyPem();
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(publicKeyPem);

                bool isValid = rsa.VerifyData(rawPayloadBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                if (!isValid)
                {
                    return new LicenseValidationResult
                    {
                        State = LicenseState.Corrupted,
                        Message = "License digital signature is invalid or modified."
                    };
                }
            }
            catch (Exception ex)
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Corrupted,
                    Message = $"Cryptographic verification failed: {ex.Message}"
                };
            }

            // Parse and validate payload
            try
            {
                string payloadJson = Encoding.UTF8.GetString(rawPayloadBytes);
                using var doc = JsonDocument.Parse(payloadJson);
                var root = doc.RootElement;

                var details = new LicenseDetails();

                if (root.TryGetProperty("tenantId", out var tenantElem))
                    details.TenantId = tenantElem.GetString() ?? "";

                if (root.TryGetProperty("planCode", out var planElem))
                    details.PlanCode = planElem.GetString() ?? "";

                if (root.TryGetProperty("maxUsers", out var usersElem) && usersElem.TryGetInt32(out int users))
                    details.MaxUsers = users;

                if (root.TryGetProperty("maxCompanies", out var compElem) && compElem.TryGetInt32(out int companies))
                    details.MaxCompanies = companies;

                if (root.TryGetProperty("issuedAt", out var issuedElem) && DateTime.TryParse(issuedElem.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var issued))
                    details.IssuedAt = issued;

                if (!root.TryGetProperty("expiryDate", out var expiryElem) || !DateTime.TryParse(expiryElem.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var expiry))
                {
                    return new LicenseValidationResult
                    {
                        State = LicenseState.Corrupted,
                        Message = "License does not contain a valid expiry date."
                    };
                }
                details.ExpiryDate = expiry;

                // Enforce Expiration and Premature (clock backdated before issue date) in UTC
                var now = utcNowOverride ?? DateTime.UtcNow;
                if (details.IssuedAt != default && now < details.IssuedAt.AddHours(-2))
                {
                    return new LicenseValidationResult
                    {
                        State = LicenseState.Premature,
                        Message = $"System clock ({now:yyyy-MM-dd HH:mm} UTC) is earlier than the license issue date ({details.IssuedAt:yyyy-MM-dd HH:mm} UTC). Please verify the server clock.",
                        Details = details
                    };
                }

                if (now > details.ExpiryDate)
                {
                    return new LicenseValidationResult
                    {
                        State = LicenseState.Expired,
                        Message = $"License expired on {details.ExpiryDate:yyyy-MM-dd}.",
                        Details = details
                    };
                }

                return new LicenseValidationResult
                {
                    State = LicenseState.Valid,
                    Message = "License is VALID.",
                    Details = details
                };
            }
            catch (Exception ex)
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Corrupted,
                    Message = $"Failed to parse license payload: {ex.Message}"
                };
            }
        }

        public static LicenseValidationResult TryValidate()
        {
            // 1. Enforce system clock rollback protection
            if (SystemStateManager.IsClockRollbackDetected(out string clockAnomalyMessage))
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.ClockRollbackDetected,
                    Message = clockAnomalyMessage
                };
            }

            string licenseFile = ResolveLicenseFilePath();

            if (!File.Exists(licenseFile))
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Missing,
                    Message = "No license installed. Please upload your license file in the Licensing tab to activate."
                };
            }

            try
            {
                string token = File.ReadAllText(licenseFile).Trim();
                var result = ValidateTokenString(token);
                if (result.IsValid)
                {
                    SystemStateManager.RecordLicenseVerifiedTime();
                }
                return result;
            }
            catch (Exception ex)
            {
                return new LicenseValidationResult
                {
                    State = LicenseState.Corrupted,
                    Message = $"Error reading license file: {ex.Message}"
                };
            }
        }

        public static string ResolveLicenseFilePath()
        {
            string primary = AppPaths.LicenseFilePath;
            if (File.Exists(primary))
                return primary;

            // Backward compatibility: if installed under Program Files and an admin placed license.key next to the EXE
            string legacy = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "license.key");
            if (!string.Equals(Path.GetFullPath(primary), Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase) &&
                File.Exists(legacy))
            {
                return legacy;
            }

            return primary;
        }

        /// <summary>
        /// Backward-compatible method that throws an exception if the license is not valid.
        /// </summary>
        public static void Validate()
        {
            var result = TryValidate();
            if (!result.IsValid)
            {
                throw new Exception(result.Message);
            }
        }
    }
}
