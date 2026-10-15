using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AutoEmailer
{
    /// <summary>
    /// Resolves a profile's SubjectTemplate and HtmlTemplate into the final email content.
    /// Supported tokens: {ProfileId}, {CustomerEmail}, {Date}, {DocCount}, {FileName},
    /// {DocumentNumber}, {DocNo}, {CompanyName}, {Company}, {FromName}, and any custom PDF tags.
    /// Unknown tokens are left untouched.
    /// </summary>
    public static class SubjectFormatter
    {
        public const string DefaultSubject = "Your Documents from Sage X3";
        private const int MaxLength = 255;

        public static string Format(
            RptProfile profile,
            string customerEmail,
            IEnumerable<string> filePaths,
            IEnumerable<PendingEmail>? pendingEmails = null)
        {
            string template = string.IsNullOrWhiteSpace(profile?.SubjectTemplate)
                ? DefaultSubject
                : profile!.SubjectTemplate;

            string result = FormatTemplate(template, profile, customerEmail, filePaths, pendingEmails);

            // Prevent SMTP header injection
            result = result.Replace("\r", " ").Replace("\n", " ").Trim();

            if (string.IsNullOrEmpty(result)) result = DefaultSubject;
            if (result.Length > MaxLength) result = result.Substring(0, MaxLength);

            return result;
        }

        public static string FormatBody(
            RptProfile profile,
            string customerEmail,
            IEnumerable<string> filePaths,
            IEnumerable<PendingEmail>? pendingEmails = null)
        {
            string template = profile?.HtmlTemplate ?? "";
            return FormatTemplate(template, profile, customerEmail, filePaths, pendingEmails);
        }

        public static string FormatTemplate(
            string template,
            RptProfile? profile,
            string customerEmail,
            IEnumerable<string> filePaths,
            IEnumerable<PendingEmail>? pendingEmails = null)
        {
            if (string.IsNullOrEmpty(template)) return "";

            var files = filePaths?.ToList() ?? new List<string>();
            var emails = pendingEmails?.ToList() ?? new List<PendingEmail>();

            // 1. Resolve clean Document Number(s)
            var docNos = new List<string>();
            foreach (var email in emails)
            {
                if (!string.IsNullOrWhiteSpace(email.DocumentNumber))
                {
                    docNos.Add(email.DocumentNumber.Trim());
                    continue;
                }
                var meta = email.GetMetadata();
                if (meta.TryGetValue("DOC_NO", out var d1) && !string.IsNullOrWhiteSpace(d1))
                {
                    docNos.Add(d1.Trim());
                }
                else if (meta.TryGetValue("INVOICE_NO", out var d2) && !string.IsNullOrWhiteSpace(d2))
                {
                    docNos.Add(d2.Trim());
                }
                else if (meta.TryGetValue("FILENAME", out var d3) && !string.IsNullOrWhiteSpace(d3))
                {
                    docNos.Add(d3.Trim());
                }
            }

            string primaryDocNo = "";
            var distinctDocNos = docNos.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctDocNos.Count > 0)
            {
                primaryDocNo = string.Join(", ", distinctDocNos);
            }
            else if (files.Count > 0)
            {
                primaryDocNo = CleanFileName(Path.GetFileNameWithoutExtension(files[0]));
            }

            // 2. Resolve Company Name
            string companyName = "";
            foreach (var email in emails)
            {
                if (!string.IsNullOrWhiteSpace(email.CompanyName))
                {
                    companyName = email.CompanyName.Trim();
                    break;
                }
                var meta = email.GetMetadata();
                if (meta.TryGetValue("COMPANY", out var c1) && !string.IsNullOrWhiteSpace(c1))
                {
                    companyName = c1.Trim();
                    break;
                }
                if (meta.TryGetValue("COMPANY_NAME", out var c2) && !string.IsNullOrWhiteSpace(c2))
                {
                    companyName = c2.Trim();
                    break;
                }
            }

            // Fallback to Profile's FromName if company was not specified in the document metadata
            if (string.IsNullOrWhiteSpace(companyName))
            {
                companyName = profile?.SmtpConfig?.FromName ?? "";
            }

            string fromName = profile?.SmtpConfig?.FromName ?? "";

            string result = template
                .Replace("{ProfileId}", profile?.Id ?? "", StringComparison.OrdinalIgnoreCase)
                .Replace("{CustomerEmail}", customerEmail ?? "", StringComparison.OrdinalIgnoreCase)
                .Replace("{Date}", DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
                .Replace("{DocCount}", files.Count.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{FileName}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{DocumentNumber}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{DocNo}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{CompanyName}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{Company}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{FromName}", fromName, StringComparison.OrdinalIgnoreCase);

            // 3. Resolve dynamic custom variables from document metadata
            foreach (var email in emails)
            {
                foreach (var kvp in email.GetMetadata())
                {
                    string placeholder = "{" + kvp.Key + "}";
                    result = result.Replace(placeholder, kvp.Value ?? "", StringComparison.OrdinalIgnoreCase);
                }
            }

            return result;
        }

        private static string CleanFileName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return "";
            int lastUnderscore = rawName.LastIndexOf('_');
            if (lastUnderscore > 0 && rawName.Length - lastUnderscore - 1 == 8)
            {
                string candidateHex = rawName.Substring(lastUnderscore + 1);
                bool isHex = true;
                foreach (char c in candidateHex)
                {
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    {
                        isHex = false;
                        break;
                    }
                }
                if (isHex)
                {
                    return rawName.Substring(0, lastUnderscore);
                }
            }
            return rawName;
        }
    }
}
