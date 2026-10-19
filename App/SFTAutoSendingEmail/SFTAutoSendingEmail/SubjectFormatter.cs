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
            var docKeyNames = new[] { "DOC_NO", "DOCUMENT_NUMBER", "DOC_NUMBER", "INVOICE_NO", "INVOICE", "PO_NUM", "PO_NUMBER", "SLIP_ID", "ORDER_NO", "FILENAME" };

            foreach (var email in emails)
            {
                string foundDoc = "";
                var meta = email.GetMetadata();

                // Check metadata first if DocumentNumber is empty or defaulted to generic "Document"
                if (!string.IsNullOrWhiteSpace(email.DocumentNumber) && !email.DocumentNumber.Equals("Document", StringComparison.OrdinalIgnoreCase))
                {
                    foundDoc = email.DocumentNumber.Trim();
                }
                else
                {
                    foreach (var key in docKeyNames)
                    {
                        if (meta.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                        {
                            foundDoc = val.Trim();
                            break;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(foundDoc) && !string.IsNullOrWhiteSpace(email.DocumentNumber))
                    {
                        foundDoc = email.DocumentNumber.Trim();
                    }
                }

                if (!string.IsNullOrWhiteSpace(foundDoc))
                {
                    docNos.Add(foundDoc);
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

            // 2. Resolve Company / Customer Name
            string companyName = "";
            var companyKeyNames = new[] { "COMPANY", "COMPANY_NAME", "CUSTOMER_NAME", "CUSTOMER", "CLIENT_NAME", "CLIENT", "BUYER_NAME", "VENDOR_NAME", "EMP_NAME" };

            foreach (var email in emails)
            {
                if (!string.IsNullOrWhiteSpace(email.CompanyName))
                {
                    companyName = email.CompanyName.Trim();
                    break;
                }
                var meta = email.GetMetadata();
                foreach (var key in companyKeyNames)
                {
                    if (meta.TryGetValue(key, out var c) && !string.IsNullOrWhiteSpace(c))
                    {
                        companyName = c.Trim();
                        break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(companyName)) break;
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
                // Document Number canonical aliases
                .Replace("{FileName}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{DocumentNumber}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{DocNumber}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{DocNo}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{INVOICE_NO}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{InvoiceNo}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{Invoice_No}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                .Replace("{Doc_No}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                // Company / Customer Name canonical aliases
                .Replace("{CompanyName}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{Company}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{CustomerName}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{CUSTOMER_NAME}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{ClientName}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{Client}", companyName, StringComparison.OrdinalIgnoreCase)
                .Replace("{FromName}", fromName, StringComparison.OrdinalIgnoreCase);

            // 3. Resolve dynamic custom variables from document metadata across all queued items
            foreach (var email in emails)
            {
                foreach (var kvp in email.GetMetadata())
                {
                    string placeholder = "{" + kvp.Key + "}";
                    result = result.Replace(placeholder, kvp.Value ?? "", StringComparison.OrdinalIgnoreCase);

                    // Also support non-underscored variants, e.g. {DueDate} for DUE_DATE
                    if (kvp.Key.Contains('_'))
                    {
                        string noUnderscore = "{" + kvp.Key.Replace("_", "") + "}";
                        result = result.Replace(noUnderscore, kvp.Value ?? "", StringComparison.OrdinalIgnoreCase);
                    }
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
