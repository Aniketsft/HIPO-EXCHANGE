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
        public string Host { get; set; }
        public int Port { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public bool UseSsl { get; set; }
        public CertTrustMode CertTrustMode { get; set; } = CertTrustMode.System;
        public string PinnedThumbprint { get; set; } = "";
        public string FromAddress { get; set; }
        public string FromName { get; set; }
    }

    public class EmailSender
    {
        private readonly List<RptProfile> _profiles;

        public EmailSender(List<RptProfile> profiles)
        {
            _profiles = profiles;
        }

        public async Task SendQueueEmailsAsync(List<PendingEmail> emails)
        {
            var groupedEmails = emails
                .Where(e => !string.IsNullOrEmpty(e.EmailAddress))
                .GroupBy(e => new { e.EmailAddress, e.ProfileId })
                .ToList();

            foreach (var group in groupedEmails)
            {
                var profile = _profiles.FirstOrDefault(p => string.Equals(p.Id, group.Key.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (profile == null)
                {
                    string missingProfileMsg = $"Profile '{group.Key.ProfileId}' specified in document metadata was not found in profiles.json. Dispatch aborted.";
                    HipodocLogger.LogStage("ERROR", "METADATA_MATCH", group.Key.ProfileId, "", group.Key.EmailAddress, "FAILED", "PROFILE-NOT-FOUND", missingProfileMsg);
                    throw new InvalidOperationException(missingProfileMsg);
                }

                var groupEmails = group.ToList();
                var filePaths = groupEmails.Select(d => d.FilePath).ToList();
                string docListSummary = string.Join(", ", groupEmails.Select(d => d.DocumentNumber).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct());
                if (string.IsNullOrWhiteSpace(docListSummary))
                {
                    docListSummary = Path.GetFileNameWithoutExtension(filePaths.FirstOrDefault() ?? "Document");
                }

                HipodocLogger.LogStage("INFO", "DISPATCH", profile.Id, docListSummary, group.Key.EmailAddress, "PROCESSING", "",
                    $"Preparing email dispatch: Found {groupEmails.Count} document(s) for {group.Key.EmailAddress}.");

                var config = profile.SmtpConfig;
                string currentStage = "SMTP_CONNECT";
                
                using (var client = new SmtpClient())
                {
                    try
                    {
                        currentStage = "SMTP_CONNECT";
                        client.ServerCertificateValidationCallback = SmtpCertValidator.Create(config);
                        await client.ConnectAsync(config.Host, config.Port, config.UseSsl ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto);

                        currentStage = "SMTP_AUTH";
                        if (!string.IsNullOrEmpty(config.Username) && !string.IsNullOrEmpty(config.Password))
                        {
                            await client.AuthenticateAsync(config.Username, config.Password);
                        }

                        currentStage = "ASSEMBLY";
                        var message = new MimeMessage();
                        message.From.Add(new MailboxAddress(config.FromName, config.FromAddress));

                        var recipients = group.Key.EmailAddress.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var recipient in recipients)
                        {
                            message.To.Add(new MailboxAddress("", recipient.Trim()));
                        }

                        if (!string.IsNullOrEmpty(profile.CC))
                        {
                            var ccs = profile.CC.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                            foreach (var cc in ccs)
                            {
                                message.Cc.Add(new MailboxAddress("", cc.Trim()));
                            }
                        }

                        if (!string.IsNullOrEmpty(profile.BCC))
                        {
                            var bccs = profile.BCC.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                            foreach (var bcc in bccs)
                            {
                                message.Bcc.Add(new MailboxAddress("", bcc.Trim()));
                            }
                        }

                        message.Subject = SubjectFormatter.Format(profile, group.Key.EmailAddress, filePaths, groupEmails);

                        var builder = new BodyBuilder();
                        string body = SubjectFormatter.FormatBody(profile, group.Key.EmailAddress, filePaths, groupEmails);
                        builder.HtmlBody = body;

                        foreach (var doc in groupEmails)
                        {
                            if (File.Exists(doc.FilePath))
                            {
                                builder.Attachments.Add(doc.FilePath);
                            }
                            else
                            {
                                HipodocLogger.LogStage("WARN", "ASSEMBLY", profile.Id, doc.DocumentNumber, group.Key.EmailAddress, "WARN", "ATTACHMENT-MISSING",
                                    $"Attachment file not found: {doc.FilePath}");
                            }
                        }
                        
                        if (!string.IsNullOrEmpty(profile.StaticAttachmentPath))
                        {
                            if (File.Exists(profile.StaticAttachmentPath))
                            {
                                builder.Attachments.Add(profile.StaticAttachmentPath);
                            }
                            else
                            {
                                HipodocLogger.LogStage("WARN", "ASSEMBLY", profile.Id, docListSummary, group.Key.EmailAddress, "WARN", "STATIC-ATTACHMENT-MISSING",
                                    $"Static attachment file not found: {profile.StaticAttachmentPath}");
                            }
                        }

                        message.Body = builder.ToMessageBody();

                        currentStage = "DISPATCH";
                        await client.SendAsync(message);
                        await client.DisconnectAsync(true);
                        
                        HipodocLogger.LogStage("INFO", "DISPATCH", profile.Id, docListSummary, group.Key.EmailAddress, "SUCCESS", "",
                            $"Successfully sent email to {group.Key.EmailAddress} with {groupEmails.Count} document(s) attached.");
                    }
                    catch (SmtpCommandException cmdEx)
                    {
                        int code = (int)cmdEx.StatusCode;
                        string mailbox = cmdEx.Mailbox?.Address ?? group.Key.EmailAddress;
                        if (code >= 550 && code <= 553)
                        {
                            HipodocLogger.LogStage("BOUNCE", "DISPATCH", profile.Id, docListSummary, mailbox, "HARD_BOUNCE", $"SMTP-{code}",
                                $"Email bounced! Remote server rejected recipient <{mailbox}> (Code {code}): {cmdEx.Message}");
                        }
                        else if (code == 554 || code == 571)
                        {
                            HipodocLogger.LogStage("BOUNCE", "DISPATCH", profile.Id, docListSummary, mailbox, "POLICY_REJECTED", $"SMTP-{code}",
                                $"Email rejected by policy/spam filter for <{mailbox}> (Code {code}): {cmdEx.Message}");
                        }
                        else if (code == 552 || code == 452)
                        {
                            HipodocLogger.LogStage("BOUNCE", "DISPATCH", profile.Id, docListSummary, mailbox, "SOFT_BOUNCE", $"SMTP-{code}",
                                $"Mailbox full or storage quota exceeded for <{mailbox}> (Code {code}): {cmdEx.Message}");
                        }
                        else if (code == 535)
                        {
                            HipodocLogger.LogStage("ERROR", "SMTP_AUTH", profile.Id, docListSummary, mailbox, "AUTH_FAILED", "AUTH-535",
                                $"SMTP Authentication failed for user '{config.Username}': {cmdEx.Message}");
                        }
                        else
                        {
                            HipodocLogger.LogStage("ERROR", currentStage, profile.Id, docListSummary, mailbox, "FAILED", $"SMTP-{code}",
                                $"SMTP error during {currentStage} (Code {code}): {cmdEx.Message}");
                        }
                        throw;
                    }
                    catch (SslHandshakeException sslEx)
                    {
                        HipodocLogger.LogStage("ERROR", "SMTP_SSL", profile.Id, docListSummary, group.Key.EmailAddress, "FAILED", "SSL-HANDSHAKE-FAILED",
                            $"SSL/TLS handshake failed with {config.Host}:{config.Port}: {sslEx.Message}");
                        throw;
                    }
                    catch (AuthenticationException authEx)
                    {
                        HipodocLogger.LogStage("ERROR", "SMTP_AUTH", profile.Id, docListSummary, group.Key.EmailAddress, "FAILED", "AUTH-FAILED",
                            $"Authentication failed for user '{config.Username}': {authEx.Message}");
                        throw;
                    }
                    catch (System.Net.Sockets.SocketException sockEx)
                    {
                        HipodocLogger.LogStage("ERROR", "SMTP_CONNECT", profile.Id, docListSummary, group.Key.EmailAddress, "FAILED", "HOST-UNREACHABLE",
                            $"Cannot reach SMTP host {config.Host}:{config.Port}: {sockEx.Message}");
                        throw;
                    }
                    catch (Exception ex)
                    {
                        HipodocLogger.LogStage("ERROR", currentStage, profile.Id, docListSummary, group.Key.EmailAddress, "FAILED", "SEND-ERROR",
                            $"Error during stage '{currentStage}' for {group.Key.EmailAddress}: {ex.Message}");
                        throw;
                    }
                }
            }
        }
    }
}
