using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace AutoEmailer
{
    public enum DispatchMode
    {
        DryRun = 0,
        TestRedirect = 1,
        Live = 2
    }

    public enum FailureDisposition
    {
        Permanent = 0,
        Transient = 1
    }

    public sealed record FailureClassification(
        FailureDisposition Disposition,
        string ErrorCode,
        string Stage,
        bool TripCircuitBreaker,
        string Message);

    public sealed class PolicyViolationException : Exception
    {
        public string ErrorCode { get; }
        public string Stage { get; }

        public PolicyViolationException(string errorCode, string stage, string message)
            : base(message)
        {
            ErrorCode = errorCode;
            Stage = stage;
        }
    }

    public sealed class TemplateValidationException : Exception
    {
        public string ErrorCode { get; }

        public TemplateValidationException(string errorCode, string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }
    }

    public sealed class DispatchResult
    {
        public bool Success { get; init; }
        public bool IsDryRun { get; init; }
        public FailureDisposition? Disposition { get; init; }
        public string ErrorCode { get; init; } = "";
        public string Stage { get; init; } = "";
        public string Message { get; init; } = "";
        public bool TripCircuitBreaker { get; init; }
        public string HostKey { get; init; } = "";

        public static DispatchResult Ok(string message = "", bool isDryRun = false, string hostKey = "") => new()
        {
            Success = true,
            IsDryRun = isDryRun,
            Message = message,
            HostKey = hostKey
        };

        public static DispatchResult Fail(FailureClassification classification, string hostKey = "") => new()
        {
            Success = false,
            Disposition = classification.Disposition,
            ErrorCode = classification.ErrorCode,
            Stage = classification.Stage,
            Message = classification.Message,
            TripCircuitBreaker = classification.TripCircuitBreaker,
            HostKey = hostKey
        };
    }

    public static class DispatchPolicy
    {
        public const int DefaultMaxRetries = 3;
        public static readonly TimeSpan[] RetryBackoffDelays =
        {
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(15)
        };

        public static readonly TimeSpan CircuitBreakerCooldown = TimeSpan.FromMinutes(5);
        public const int CircuitBreakerThreshold = 3;
        public static readonly TimeSpan FileLockTimeout = TimeSpan.FromMinutes(5);

        public static TimeSpan GetRetryDelay(int attemptNumber)
        {
            if (attemptNumber <= 1) return RetryBackoffDelays[0];
            int idx = Math.Min(attemptNumber - 1, RetryBackoffDelays.Length - 1);
            return RetryBackoffDelays[idx];
        }

        public static DispatchMode ParseDispatchMode(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return DispatchMode.Live;

            return value.Trim().ToUpperInvariant() switch
            {
                "DRY_RUN" or "DRYRUN" => DispatchMode.DryRun,
                "TEST_REDIRECT" or "TESTREDIRECT" => DispatchMode.TestRedirect,
                "LIVE" => DispatchMode.Live,
                _ => throw new PolicyViolationException("DISPATCH-MODE-INVALID", "CONFIG",
                    $"Unrecognized DispatchMode value '{value}'. Expected DRY_RUN, TEST_REDIRECT, or LIVE.")
            };
        }

        public static string ToDbString(DispatchMode mode) => mode switch
        {
            DispatchMode.DryRun => "DRY_RUN",
            DispatchMode.TestRedirect => "TEST_REDIRECT",
            DispatchMode.Live => "LIVE",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown DispatchMode.")
        };

        /// <summary>
        /// Extracts the Sage X3 Site prefix before the first '-' (e.g. "ML01-INV-FRA" -> "ML01").
        /// Returns null if the profile ID does not follow the required &lt;SITE&gt;-&lt;NAME&gt; convention.
        /// </summary>
        public static string? ExtractSitePrefix(string? profileId)
        {
            if (string.IsNullOrWhiteSpace(profileId)) return null;
            string trimmed = profileId.Trim();
            int dashIdx = trimmed.IndexOf('-');
            if (dashIdx <= 0 || dashIdx >= trimmed.Length - 1) return null;

            string prefix = trimmed.Substring(0, dashIdx).Trim();
            string suffix = trimmed.Substring(dashIdx + 1).Trim();
            if (string.IsNullOrWhiteSpace(prefix) || string.IsNullOrWhiteSpace(suffix)) return null;

            return prefix;
        }

        /// <summary>
        /// Enforces that SITE is present and TYPE strictly starts with "{SITE}-" (case-insensitive).
        /// </summary>
        public static bool ValidateSiteMatchesProfileId(
            string? siteCode,
            string? profileId,
            out string errorCode,
            out string errorMessage)
        {
            if (string.IsNullOrWhiteSpace(siteCode))
            {
                errorCode = "SITE-MISSING";
                errorMessage = "Document metadata is missing required SITE tag.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(profileId))
            {
                errorCode = "TYPE-MISSING";
                errorMessage = "Document metadata is missing required TYPE tag.";
                return false;
            }

            string cleanSite = siteCode.Trim();
            string cleanProfile = profileId.Trim();
            string expectedPrefix = cleanSite + "-";

            if (!cleanProfile.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
                cleanProfile.Length <= expectedPrefix.Length)
            {
                errorCode = "SITE-TYPE-MISMATCH";
                errorMessage = $"Site '{cleanSite}' does not match profile TYPE '{cleanProfile}'. Profile TYPE must start with '{expectedPrefix}'.";
                return false;
            }

            errorCode = "";
            errorMessage = "";
            return true;
        }

        public static bool TryValidateSingleEmail(string? rawEmail, out MailboxAddress? address, out string errorMessage)
        {
            address = null;
            if (string.IsNullOrWhiteSpace(rawEmail))
            {
                errorMessage = "Email address is empty.";
                return false;
            }

            string trimmed = rawEmail.Trim();
            if (trimmed.IndexOfAny(new[] { '\r', '\n', '\t', ' ' }) >= 0)
            {
                errorMessage = $"Email address '{trimmed}' contains whitespace or control characters.";
                return false;
            }

            if (!MailboxAddress.TryParse(trimmed, out var parsed) || string.IsNullOrWhiteSpace(parsed.Address))
            {
                errorMessage = $"Email address '{trimmed}' is not a valid email format.";
                return false;
            }

            int atIdx = parsed.Address.IndexOf('@');
            if (atIdx <= 0 || atIdx >= parsed.Address.Length - 1 || parsed.Address.IndexOf('@', atIdx + 1) >= 0)
            {
                errorMessage = $"Email address '{trimmed}' must have a single '@' with local and domain parts.";
                return false;
            }

            string domain = parsed.Address.Substring(atIdx + 1);
            if (!domain.Contains('.') || domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains(".."))
            {
                errorMessage = $"Email address '{trimmed}' has an invalid domain '{domain}'.";
                return false;
            }

            address = parsed;
            errorMessage = "";
            return true;
        }

        public static bool TryValidateEmailList(string? rawEmails, out List<MailboxAddress> addresses, out string errorMessage)
        {
            addresses = new List<MailboxAddress>();
            if (string.IsNullOrWhiteSpace(rawEmails))
            {
                errorMessage = "Recipient email list is empty.";
                return false;
            }

            var tokens = rawEmails.Split(';', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                errorMessage = "Recipient email list is empty.";
                return false;
            }

            foreach (var raw in tokens)
            {
                string trimmed = raw.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                if (!TryValidateSingleEmail(trimmed, out var parsed, out string singleErr))
                {
                    addresses.Clear();
                    errorMessage = singleErr;
                    return false;
                }

                addresses.Add(new MailboxAddress("", parsed!.Address));
            }

            if (addresses.Count == 0)
            {
                errorMessage = "Recipient email list contains no valid addresses.";
                return false;
            }

            errorMessage = "";
            return true;
        }

        public static List<string> ValidateProfile(RptProfile? profile)
        {
            var errors = new List<string>();
            if (profile == null)
            {
                errors.Add("Profile object is null.");
                return errors;
            }

            string label = string.IsNullOrWhiteSpace(profile.Id) ? "<unnamed>" : profile.Id.Trim();

            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                errors.Add("Profile ID cannot be empty.");
            }
            else if (ExtractSitePrefix(profile.Id) == null)
            {
                errors.Add($"Profile '{label}': ID must start with a Site prefix followed by '-' (e.g. 'ML01-INV-FRA').");
            }

            if (profile.SmtpConfig == null)
            {
                errors.Add($"Profile '{label}': SmtpConfig is missing.");
            }
            else
            {
                var cfg = profile.SmtpConfig;

                if (!TryValidateSingleEmail(cfg.FromAddress, out _, out string fromErr))
                    errors.Add($"Profile '{label}': Invalid FromAddress — {fromErr}");

                if (string.IsNullOrWhiteSpace(cfg.FromName))
                    errors.Add($"Profile '{label}': FromName is required.");

                switch (cfg.TransportMode)
                {
                    case EmailTransportMode.MicrosoftGraph:
                        if (string.IsNullOrWhiteSpace(cfg.OAuthTenantId))
                            errors.Add($"Profile '{label}': OAuth Tenant ID is required for Microsoft Graph API.");
                        if (string.IsNullOrWhiteSpace(cfg.OAuthClientId))
                            errors.Add($"Profile '{label}': OAuth Client ID is required for Microsoft Graph API.");
                        if (string.IsNullOrWhiteSpace(cfg.OAuthClientSecret))
                            errors.Add($"Profile '{label}': OAuth Client Secret is required for Microsoft Graph API.");
                        if (!string.IsNullOrWhiteSpace(cfg.GraphSenderUser) &&
                            !TryValidateSingleEmail(cfg.GraphSenderUser, out _, out string graphSenderErr))
                        {
                            errors.Add($"Profile '{label}': Invalid GraphSenderUser — {graphSenderErr}");
                        }
                        break;

                    case EmailTransportMode.SmtpOAuth2:
                        if (string.IsNullOrWhiteSpace(cfg.Host))
                            errors.Add($"Profile '{label}': SMTP Host is required for SMTP AUTH with OAuth 2.0.");
                        if (cfg.Port < 1 || cfg.Port > 65535)
                            errors.Add($"Profile '{label}': SMTP Port ({cfg.Port}) must be between 1 and 65535.");
                        if (!cfg.UseSsl)
                            errors.Add($"Profile '{label}': UseSsl (STARTTLS) must be enabled for SMTP AUTH with OAuth 2.0.");
                        if (string.IsNullOrWhiteSpace(cfg.Username))
                            errors.Add($"Profile '{label}': SMTP Username (service mailbox UPN) is required for SMTP AUTH with OAuth 2.0.");
                        if (string.IsNullOrWhiteSpace(cfg.OAuthTenantId))
                            errors.Add($"Profile '{label}': OAuth Tenant ID is required for SMTP AUTH with OAuth 2.0.");
                        if (string.IsNullOrWhiteSpace(cfg.OAuthClientId))
                            errors.Add($"Profile '{label}': OAuth Client ID is required for SMTP AUTH with OAuth 2.0.");
                        if (string.IsNullOrWhiteSpace(cfg.OAuthClientSecret))
                            errors.Add($"Profile '{label}': OAuth Client Secret is required for SMTP AUTH with OAuth 2.0.");
                        if (cfg.CertTrustMode == CertTrustMode.Pinned &&
                            string.IsNullOrWhiteSpace(SmtpCertValidator.NormalizeThumbprint(cfg.PinnedThumbprint)))
                        {
                            errors.Add($"Profile '{label}': Pinned certificate trust mode requires a non-empty SHA-256 thumbprint.");
                        }
                        break;

                    default: // EmailTransportMode.SmtpBasic
                        if (string.IsNullOrWhiteSpace(cfg.Host))
                            errors.Add($"Profile '{label}': SMTP Host is required.");
                        if (cfg.Port < 1 || cfg.Port > 65535)
                            errors.Add($"Profile '{label}': SMTP Port ({cfg.Port}) must be between 1 and 65535.");
                        if (cfg.CertTrustMode == CertTrustMode.Pinned &&
                            string.IsNullOrWhiteSpace(SmtpCertValidator.NormalizeThumbprint(cfg.PinnedThumbprint)))
                        {
                            errors.Add($"Profile '{label}': Pinned certificate trust mode requires a non-empty SHA-256 thumbprint.");
                        }
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(profile.SubjectTemplate))
                errors.Add($"Profile '{label}': SubjectTemplate is required.");

            if (string.IsNullOrWhiteSpace(profile.HtmlTemplate))
                errors.Add($"Profile '{label}': HtmlTemplate is required.");

            if (!string.IsNullOrWhiteSpace(profile.CC) && !TryValidateEmailList(profile.CC, out _, out string ccErr))
                errors.Add($"Profile '{label}': Invalid CC — {ccErr}");

            if (!string.IsNullOrWhiteSpace(profile.BCC) && !TryValidateEmailList(profile.BCC, out _, out string bccErr))
                errors.Add($"Profile '{label}': Invalid BCC — {bccErr}");

            return errors;
        }

        public static List<string> ValidateAllProfiles(List<RptProfile>? profiles)
        {
            var errors = new List<string>();
            if (profiles == null || profiles.Count == 0)
            {
                errors.Add("At least one valid RPT profile must be configured in profiles.json.");
                return errors;
            }

            var duplicateIds = profiles
                .Where(p => !string.IsNullOrWhiteSpace(p?.Id))
                .GroupBy(p => p.Id.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            foreach (var dup in duplicateIds)
            {
                errors.Add($"Duplicate Profile ID detected: '{dup}'.");
            }

            foreach (var profile in profiles)
            {
                errors.AddRange(ValidateProfile(profile));
            }

            return errors;
        }

        /// <summary>
        /// Zero-fallback strict profile resolution: requires SITE to match TYPE prefix,
        /// an exact single profile match in profiles, and a fully valid profile definition.
        /// </summary>
        public static RptProfile ResolveExactProfile(List<RptProfile> profiles, string? siteCode, string? profileId)
        {
            if (profiles == null || profiles.Count == 0)
            {
                throw new PolicyViolationException("NO-PROFILES", "METADATA_MATCH",
                    "No profiles are loaded in the system. Dispatch aborted.");
            }

            if (!ValidateSiteMatchesProfileId(siteCode, profileId, out string siteErrCode, out string siteErrMsg))
            {
                throw new PolicyViolationException(siteErrCode, "METADATA_MATCH", siteErrMsg);
            }

            string cleanId = profileId!.Trim();
            var matches = profiles
                .Where(p => p != null && string.Equals(p.Id?.Trim(), cleanId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
            {
                throw new PolicyViolationException("PROFILE-NOT-FOUND", "METADATA_MATCH",
                    $"Profile '{cleanId}' (Site '{siteCode!.Trim()}') does not exist in profiles.json. No fallback is permitted.");
            }

            if (matches.Count > 1)
            {
                throw new PolicyViolationException("PROFILE-DUPLICATE", "METADATA_MATCH",
                    $"Multiple profiles match ID '{cleanId}'. Dispatch aborted.");
            }

            var profile = matches[0];
            var validationErrors = ValidateProfile(profile);
            if (validationErrors.Count > 0)
            {
                throw new PolicyViolationException("PROFILE-INVALID", "METADATA_MATCH",
                    $"Profile '{cleanId}' failed validation: {string.Join(" | ", validationErrors)}");
            }

            return profile;
        }

        public static FailureClassification ClassifyException(Exception ex, string currentStage)
        {
            switch (ex)
            {
                case PolicyViolationException pve:
                    return new FailureClassification(FailureDisposition.Permanent, pve.ErrorCode, pve.Stage, false, pve.Message);

                case TemplateValidationException tve:
                    return new FailureClassification(FailureDisposition.Permanent, tve.ErrorCode, "ASSEMBLY", false, tve.Message);

                case SmtpCommandException cmdEx:
                {
                    int code = (int)cmdEx.StatusCode;
                    if (code is 550 or 551 or 553)
                    {
                        return new FailureClassification(FailureDisposition.Permanent, $"SMTP-{code}", "DISPATCH", false,
                            $"Hard bounce (Code {code}): {cmdEx.Message}");
                    }
                    if (code is 554 or 571)
                    {
                        return new FailureClassification(FailureDisposition.Permanent, $"SMTP-{code}", "DISPATCH", false,
                            $"Policy/spam rejection (Code {code}): {cmdEx.Message}");
                    }
                    if (code == 535)
                    {
                        return new FailureClassification(FailureDisposition.Permanent, "AUTH-535", "SMTP_AUTH", true,
                            $"SMTP Authentication failed (Code 535): {cmdEx.Message}");
                    }
                    if (code is 421 or 450 or 451 or 452 or 552 || (code >= 400 && code < 500))
                    {
                        return new FailureClassification(FailureDisposition.Transient, $"SMTP-{code}", "DISPATCH", code == 421,
                            $"Transient SMTP rejection (Code {code}): {cmdEx.Message}");
                    }
                    return new FailureClassification(FailureDisposition.Permanent, $"SMTP-{code}", currentStage, false,
                        $"Permanent SMTP error during {currentStage} (Code {code}): {cmdEx.Message}");
                }

                case OAuthTokenException oauthEx:
                    return new FailureClassification(
                        oauthEx.IsTransient ? FailureDisposition.Transient : FailureDisposition.Permanent,
                        oauthEx.ErrorCode,
                        "OAUTH_AUTH",
                        true,
                        oauthEx.Message);

                case GraphApiException graphEx:
                {
                    int code = (int)graphEx.StatusCode;
                    if (code is 401 or 403)
                    {
                        return new FailureClassification(FailureDisposition.Permanent, $"GRAPH-{code}", "GRAPH_AUTH", true,
                            graphEx.Message);
                    }
                    if (code == 429 || code >= 500)
                    {
                        return new FailureClassification(FailureDisposition.Transient, $"GRAPH-{code}", "DISPATCH", true,
                            graphEx.Message);
                    }
                    return new FailureClassification(FailureDisposition.Permanent, $"GRAPH-{code}", "DISPATCH", false,
                        graphEx.Message);
                }

                case HttpRequestException httpEx:
                    return new FailureClassification(FailureDisposition.Transient, "GRAPH-NETWORK-ERROR", currentStage, true,
                        $"HTTP network error during {currentStage}: {httpEx.Message}");

                case TaskCanceledException cancelEx:
                    return new FailureClassification(FailureDisposition.Transient, "GRAPH-TIMEOUT", currentStage, true,
                        $"HTTP request timed out during {currentStage}: {cancelEx.Message}");

                case AuthenticationException authEx:
                    return new FailureClassification(FailureDisposition.Permanent, "AUTH-FAILED", "SMTP_AUTH", true,
                        $"SMTP authentication failed: {authEx.Message}");

                case SslHandshakeException sslEx:
                    return new FailureClassification(FailureDisposition.Permanent, "SSL-HANDSHAKE-FAILED", "SMTP_SSL", true,
                        $"SSL/TLS handshake failed: {sslEx.Message}");

                case SocketException sockEx:
                    return new FailureClassification(FailureDisposition.Transient, "HOST-UNREACHABLE", "SMTP_CONNECT", true,
                        $"SMTP host unreachable: {sockEx.Message}");

                case TimeoutException timeoutEx:
                    return new FailureClassification(FailureDisposition.Transient, "SMTP-TIMEOUT", currentStage, true,
                        $"SMTP timeout during {currentStage}: {timeoutEx.Message}");

                case IOException ioEx:
                    return new FailureClassification(FailureDisposition.Transient, "SMTP-IO-ERROR", currentStage, true,
                        $"Network I/O error during {currentStage}: {ioEx.Message}");

                default:
                    return new FailureClassification(FailureDisposition.Permanent, "UNEXPECTED-ERROR", currentStage, false,
                        $"Unexpected error during {currentStage}: {ex.Message}");
            }
        }

        public static string GetHostKey(SmtpConfig config)
        {
            if (config.TransportMode == EmailTransportMode.MicrosoftGraph)
            {
                return $"graph:{config.OAuthTenantId?.Trim().ToLowerInvariant()}";
            }
            return $"{config.Host?.Trim().ToLowerInvariant()}:{config.Port}";
        }

        public static string SanitizeFileName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "";

            var invalidChars = Path.GetInvalidFileNameChars();
            var chars = rawName.Trim().Select(c => invalidChars.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
            string cleaned = new string(chars).Trim().Trim('.');
            while (cleaned.Contains("..")) cleaned = cleaned.Replace("..", "_");

            if (cleaned.Length > 100) cleaned = cleaned.Substring(0, 100).TrimEnd('.');
            return cleaned;
        }

        public static bool HasValidPdfHeader(string filePath, out string reason)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists)
                {
                    reason = "File does not exist.";
                    return false;
                }
                if (info.Length < 5)
                {
                    reason = $"File is empty or truncated ({info.Length} bytes).";
                    return false;
                }

                byte[] header = new byte[5];
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read = fs.Read(header, 0, 5);
                if (read < 5 ||
                    header[0] != (byte)'%' ||
                    header[1] != (byte)'P' ||
                    header[2] != (byte)'D' ||
                    header[3] != (byte)'F' ||
                    header[4] != (byte)'-')
                {
                    reason = "File does not start with a valid %PDF- header.";
                    return false;
                }

                reason = "";
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Moves a file into targetDirectory without ever deleting or overwriting an existing file.
        /// Appends a timestamp/counter suffix on filename collisions.
        /// </summary>
        public static string MoveFileCollisionSafe(string sourceFile, string targetDirectory, string? preferredFileName = null)
        {
            if (!Directory.Exists(targetDirectory))
                Directory.CreateDirectory(targetDirectory);

            string fileName = string.IsNullOrWhiteSpace(preferredFileName)
                ? Path.GetFileName(sourceFile)
                : preferredFileName;

            string destPath = BuildCollisionSafePath(targetDirectory, fileName);
            File.Move(sourceFile, destPath);
            return destPath;
        }

        public static string GetSafeProfileFolderName(string? profileId)
        {
            string cleaned = SanitizeFileName(profileId ?? "");
            return string.IsNullOrWhiteSpace(cleaned) ? "UNMATCHED" : cleaned;
        }

        /// <summary>
        /// Removes the internal 8-char hex GUID suffix added in Staging (e.g. "INV-100_3fa8b1c2.pdf" -> "INV-100.pdf")
        /// so archived output files have clean, human-readable names.
        /// </summary>
        public static string StripStagingGuidSuffix(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return fileName;
            string nameNoExt = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            int lastUnderscore = nameNoExt.LastIndexOf('_');
            if (lastUnderscore > 0 && nameNoExt.Length - lastUnderscore - 1 == 8)
            {
                string candidateHex = nameNoExt.Substring(lastUnderscore + 1);
                bool isHex = candidateHex.All(c =>
                    (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
                if (isHex)
                {
                    return nameNoExt.Substring(0, lastUnderscore) + ext;
                }
            }
            return fileName;
        }

        /// <summary>
        /// Ensures &lt;OutputFolder&gt;\Archive\&lt;ProfileId&gt;\ exists for every configured profile.
        /// </summary>
        public static void EnsureProfileArchiveFolders(string? outputFolder, IEnumerable<RptProfile>? profiles)
        {
            if (string.IsNullOrWhiteSpace(outputFolder) || profiles == null) return;

            string archiveRoot = Path.Combine(outputFolder, "Archive");
            Directory.CreateDirectory(archiveRoot);

            foreach (var profile in profiles)
            {
                if (profile == null || string.IsNullOrWhiteSpace(profile.Id)) continue;
                string profileDir = Path.Combine(archiveRoot, GetSafeProfileFolderName(profile.Id));
                Directory.CreateDirectory(profileDir);
            }
        }

        public static string BuildCollisionSafePath(string targetDirectory, string fileName)
        {
            if (!Directory.Exists(targetDirectory))
                Directory.CreateDirectory(targetDirectory);

            string baseName = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string candidate = Path.Combine(targetDirectory, fileName);

            if (!File.Exists(candidate)) return candidate;

            string stamp = DateTime.Now.ToString("HHmmss_fff");
            candidate = Path.Combine(targetDirectory, $"{baseName}_{stamp}{ext}");
            int counter = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(targetDirectory, $"{baseName}_{stamp}_{counter}{ext}");
                counter++;
            }

            return candidate;
        }
    }
}
