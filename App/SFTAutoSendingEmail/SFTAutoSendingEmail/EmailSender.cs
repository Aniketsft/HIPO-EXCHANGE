using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace AutoEmailer
{
    public class SmtpConfig
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 587;
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public bool UseSsl { get; set; }
        public CertTrustMode CertTrustMode { get; set; } = CertTrustMode.System;
        public string PinnedThumbprint { get; set; } = "";
        public string FromAddress { get; set; } = "";
        public string FromName { get; set; } = "";
    }

    public interface ISmtpTransport
    {
        Task<string> SendAsync(SmtpConfig config, MimeMessage message);
    }

    public sealed class MailKitSmtpTransport : ISmtpTransport
    {
        private const int SmtpTimeoutMs = 30_000;

        public async Task<string> SendAsync(SmtpConfig config, MimeMessage message)
        {
            using var client = new SmtpClient
            {
                Timeout = SmtpTimeoutMs,
                ServerCertificateValidationCallback = SmtpCertValidator.Create(config)
            };

            try
            {
                client.LocalDomain = System.Net.Dns.GetHostName();
            }
            catch { }

            await client.ConnectAsync(
                config.Host,
                config.Port,
                config.UseSsl ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto);

            if (!string.IsNullOrEmpty(config.Username) && !string.IsNullOrEmpty(config.Password))
            {
                await client.AuthenticateAsync(config.Username, config.Password);
            }

            string serverResponse = await client.SendAsync(message);
            await client.DisconnectAsync(true);

            // Polite interval between outbound SMTP transmissions
            await Task.Delay(150);

            return serverResponse;
        }
    }

    public class EmailSender
    {
        private readonly List<RptProfile> _profiles;
        private readonly ISmtpTransport _transport;

        public EmailSender(List<RptProfile> profiles, ISmtpTransport? transport = null)
        {
            _profiles = profiles ?? new List<RptProfile>();
            _transport = transport ?? new MailKitSmtpTransport();
        }

        /// <summary>
        /// Dispatches a single grouped set of PendingEmail records with zero fallbacks.
        /// Never throws unhandled exceptions — returns a structured DispatchResult with
        /// exact Permanent vs Transient classification.
        /// </summary>
        public async Task<DispatchResult> SendGroupAsync(
            List<PendingEmail> groupEmails,
            DispatchMode mode = DispatchMode.Live,
            string? testRedirectEmail = null)
        {
            if (groupEmails == null || groupEmails.Count == 0)
            {
                return DispatchResult.Fail(new FailureClassification(
                    FailureDisposition.Permanent, "QUEUE-EMPTY", "DISPATCH", false,
                    "No queued emails provided for dispatch."));
            }

            string siteCode = groupEmails[0].SiteCode?.Trim() ?? "";
            string profileId = groupEmails[0].ProfileId?.Trim() ?? "";
            string originalEmail = groupEmails[0].EmailAddress?.Trim() ?? "";

            string docListSummary = string.Join(", ", groupEmails
                .Select(d => d.DocumentNumber)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            string currentStage = "METADATA_MATCH";
            string hostKey = "";

            try
            {
                // 1. Verify group homogeneity (prevent mixed-site/mixed-profile/mixed-recipient dispatch)
                foreach (var item in groupEmails)
                {
                    if (!string.Equals(item.SiteCode?.Trim(), siteCode, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(item.ProfileId?.Trim(), profileId, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(item.EmailAddress?.Trim(), originalEmail, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PolicyViolationException("GROUP-INTEGRITY-ERROR", "METADATA_MATCH",
                            "Grouped email batch contains conflicting SiteCode, ProfileId, or EmailAddress values.");
                    }
                }

                // 2. Strict zero-fallback Site <-> Profile prefix lock + exact profile match
                RptProfile profile = DispatchPolicy.ResolveExactProfile(_profiles, siteCode, profileId);
                var config = profile.SmtpConfig;
                hostKey = DispatchPolicy.GetHostKey(config);

                // 3. Validate recipient email(s)
                if (!DispatchPolicy.TryValidateEmailList(originalEmail, out var toAddresses, out string toErr))
                {
                    throw new PolicyViolationException("EMAIL-INVALID", "METADATA_MATCH",
                        $"Invalid recipient address '{originalEmail}': {toErr}");
                }

                // 4. Validate TestRedirect target if active
                List<MailboxAddress>? redirectAddresses = null;
                if (mode == DispatchMode.TestRedirect)
                {
                    if (!DispatchPolicy.TryValidateEmailList(testRedirectEmail, out redirectAddresses, out string redirErr))
                    {
                        throw new PolicyViolationException("TEST-REDIRECT-INVALID", "CONFIG",
                            $"DispatchMode is TEST_REDIRECT but TestRedirectEmail '{testRedirectEmail}' is invalid: {redirErr}");
                    }
                }

                // 5. Strict attachment verification (NEVER send email with missing or 0-byte PDF)
                currentStage = "ASSEMBLY";
                var filePaths = new List<string>();
                foreach (var doc in groupEmails)
                {
                    if (string.IsNullOrWhiteSpace(doc.FilePath) || !File.Exists(doc.FilePath))
                    {
                        throw new PolicyViolationException("ATTACHMENT-MISSING", "ASSEMBLY",
                            $"Required PDF attachment not found on disk: '{doc.FilePath}'. Refusing to send email without attachment.");
                    }

                    var info = new FileInfo(doc.FilePath);
                    if (info.Length == 0)
                    {
                        throw new PolicyViolationException("ATTACHMENT-EMPTY", "ASSEMBLY",
                            $"Required PDF attachment is 0 bytes: '{doc.FilePath}'. Refusing to send corrupt attachment.");
                    }

                    filePaths.Add(doc.FilePath);
                }

                if (!string.IsNullOrWhiteSpace(profile.StaticAttachmentPath))
                {
                    if (!File.Exists(profile.StaticAttachmentPath))
                    {
                        throw new PolicyViolationException("STATIC-ATTACHMENT-MISSING", "ASSEMBLY",
                            $"Configured static attachment not found on disk: '{profile.StaticAttachmentPath}'. Refusing to send.");
                    }

                    if (new FileInfo(profile.StaticAttachmentPath).Length == 0)
                    {
                        throw new PolicyViolationException("STATIC-ATTACHMENT-EMPTY", "ASSEMBLY",
                            $"Configured static attachment is 0 bytes: '{profile.StaticAttachmentPath}'. Refusing to send.");
                    }
                }

                // 6. Strict template rendering (throws TemplateValidationException on empty or unresolved {Token})
                string subject = SubjectFormatter.Format(profile, originalEmail, filePaths, groupEmails);
                string htmlBody = SubjectFormatter.FormatBody(profile, originalEmail, filePaths, groupEmails);

                // 7. Assemble MIME message with explicit envelope sender
                var fromMailbox = new MailboxAddress(config.FromName, config.FromAddress);
                var message = new MimeMessage();
                message.Headers.Add("X-Mailer", "HIPO Docs Dynamic Email Engine");
                message.Headers.Add("X-Report-Profile", profile.Id);
                message.Headers.Add("X-Report-Site", siteCode);
                message.From.Add(fromMailbox);
                message.Sender = fromMailbox; // Enforces explicit SMTP envelope MAIL FROM == FromAddress

                if (mode == DispatchMode.TestRedirect)
                {
                    foreach (var addr in redirectAddresses!)
                    {
                        message.To.Add(addr);
                    }
                    // Strip CC & BCC in TEST_REDIRECT so no real external/internal CCs ever receive test emails
                    message.Subject = $"[TEST | Orig To: {originalEmail}] {subject}";
                }
                else
                {
                    foreach (var addr in toAddresses)
                    {
                        message.To.Add(addr);
                    }

                    if (!string.IsNullOrWhiteSpace(profile.CC))
                    {
                        if (!DispatchPolicy.TryValidateEmailList(profile.CC, out var ccAddresses, out string ccErr))
                            throw new PolicyViolationException("CC-INVALID", "ASSEMBLY", $"Invalid CC in profile '{profile.Id}': {ccErr}");

                        foreach (var cc in ccAddresses)
                            message.Cc.Add(cc);
                    }

                    if (!string.IsNullOrWhiteSpace(profile.BCC))
                    {
                        if (!DispatchPolicy.TryValidateEmailList(profile.BCC, out var bccAddresses, out string bccErr))
                            throw new PolicyViolationException("BCC-INVALID", "ASSEMBLY", $"Invalid BCC in profile '{profile.Id}': {bccErr}");

                        foreach (var bcc in bccAddresses)
                            message.Bcc.Add(bcc);
                    }

                    message.Subject = subject;
                }

                var builder = new BodyBuilder { HtmlBody = htmlBody };
                foreach (var fp in filePaths)
                {
                    builder.Attachments.Add(fp);
                }
                if (!string.IsNullOrWhiteSpace(profile.StaticAttachmentPath))
                {
                    builder.Attachments.Add(profile.StaticAttachmentPath);
                }
                message.Body = builder.ToMessageBody();

                // 8. Enforce DRY_RUN mode (full validation without touching SMTP)
                if (mode == DispatchMode.DryRun)
                {
                    string dryMsg = $"DRY RUN (no SMTP sent): Site={siteCode}, Profile={profile.Id}, From={config.FromAddress}, To={originalEmail}, Docs={groupEmails.Count}, Subject='{message.Subject}'";
                    HipodocLogger.LogStage("INFO", "DISPATCH", profile.Id, docListSummary, originalEmail, "DRY_RUN_OK", "", dryMsg);
                    return DispatchResult.Ok(dryMsg, isDryRun: true, hostKey: hostKey);
                }

                // 9. Dispatch over SMTP
                string effectiveTarget = mode == DispatchMode.TestRedirect ? testRedirectEmail!.Trim() : originalEmail;
                HipodocLogger.LogStage("INFO", "DISPATCH", profile.Id, docListSummary, effectiveTarget, "PROCESSING", "",
                    $"Dispatching email ({DispatchPolicy.ToDbString(mode)}): {groupEmails.Count} document(s) from {config.FromAddress} to {effectiveTarget}.");

                currentStage = "DISPATCH";
                string serverResponse = await _transport.SendAsync(config, message);

                string responseDetail = string.IsNullOrWhiteSpace(serverResponse) ? "" : $" Server response: [{serverResponse.Trim()}]";
                string successMsg = $"Successfully sent email ({DispatchPolicy.ToDbString(mode)}) to {effectiveTarget} with {groupEmails.Count} document(s) attached.{responseDetail}";
                HipodocLogger.LogStage("INFO", "DISPATCH", profile.Id, docListSummary, effectiveTarget, "SUCCESS", "", successMsg);

                return DispatchResult.Ok(successMsg, isDryRun: false, hostKey: hostKey);
            }
            catch (Exception ex)
            {
                var classification = DispatchPolicy.ClassifyException(ex, currentStage);
                string logLevel = classification.ErrorCode.StartsWith("SMTP-55", StringComparison.OrdinalIgnoreCase) ||
                                  classification.ErrorCode == "SMTP-571" ||
                                  classification.ErrorCode == "SMTP-452"
                    ? "BOUNCE"
                    : (classification.Disposition == FailureDisposition.Transient ? "WARN" : "ERROR");

                string status = classification.Disposition == FailureDisposition.Transient ? "TRANSIENT_FAIL" : "FAILED";
                HipodocLogger.LogStage(logLevel, classification.Stage, string.IsNullOrWhiteSpace(profileId) ? "UNKNOWN" : profileId,
                    docListSummary, originalEmail, status, classification.ErrorCode, classification.Message);

                return DispatchResult.Fail(classification, hostKey);
            }
        }

        public async Task SendQueueEmailsAsync(
            List<PendingEmail> emails,
            DispatchMode mode = DispatchMode.Live,
            string? testRedirectEmail = null)
        {
            var grouped = emails
                .GroupBy(e => new
                {
                    Site = (e.SiteCode ?? "").Trim().ToUpperInvariant(),
                    Profile = (e.ProfileId ?? "").Trim().ToUpperInvariant(),
                    Email = (e.EmailAddress ?? "").Trim().ToLowerInvariant()
                })
                .ToList();

            foreach (var group in grouped)
            {
                var result = await SendGroupAsync(group.ToList(), mode, testRedirectEmail);
                if (!result.Success)
                {
                    throw new PolicyViolationException(result.ErrorCode, result.Stage, result.Message);
                }
            }
        }
    }
}
