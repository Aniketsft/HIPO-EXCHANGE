using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AutoEmailer
{
    /// <summary>
    /// Resolves a profile's SubjectTemplate and HtmlTemplate into the final email content.
    /// Zero-fallback design: empty templates or unresolved {Token} placeholders throw
    /// TemplateValidationException so incomplete emails are never sent to customers.
    /// </summary>
    public static class SubjectFormatter
    {
        private const int MaxLength = 500;
        private static readonly Regex UnresolvedTokenRegex = new(@"\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

        private static readonly string[] DocKeyNames =
        {
            "DOC_NO", "DOCNO", "DOCUMENT_NUMBER", "DOC_NUMBER", "DOCNUMBER",
            "INVOICE_NO", "INVOICENO", "INVOICE_NUM", "INVOICENUM", "INVOICE",
            "RECEIPT_NO", "RECEIPTNO", "RECEIPT_NUM", "RECEIPTNUM",
            "PO_NUM", "PO_NUMBER", "SLIP_ID", "ORDER_NO", "FILENAME"
        };

        private static readonly string[] CompanyKeyNames =
        {
            "COMPANY", "COMPANY_NAME", "COMPANYNAME",
            "CUSTOMER_NAME", "CUSTOMERNAME", "CUSTOMER",
            "CLIENT_NAME", "CLIENTNAME", "CLIENT",
            "BUYER_NAME", "VENDOR_NAME", "EMP_NAME"
        };

        public static string Format(
            RptProfile profile,
            string customerEmail,
            IEnumerable<string> filePaths,
            IEnumerable<PendingEmail>? pendingEmails = null)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.SubjectTemplate))
            {
                throw new TemplateValidationException("TEMPLATE-EMPTY",
                    $"Profile '{profile?.Id ?? "<null>"}' has an empty SubjectTemplate. No default subject fallback is allowed.");
            }

            string result = FormatTemplate(profile.SubjectTemplate, profile, customerEmail, filePaths, pendingEmails);

            // Prevent SMTP header injection
            result = result.Replace("\r", " ").Replace("\n", " ").Trim();

            if (string.IsNullOrWhiteSpace(result))
            {
                throw new TemplateValidationException("TEMPLATE-EMPTY",
                    $"Profile '{profile.Id}' rendered an empty email subject.");
            }

            if (result.Length > MaxLength) result = result.Substring(0, MaxLength);

            return result;
        }

        public static string FormatBody(
            RptProfile profile,
            string customerEmail,
            IEnumerable<string> filePaths,
            IEnumerable<PendingEmail>? pendingEmails = null)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.HtmlTemplate))
            {
                throw new TemplateValidationException("TEMPLATE-EMPTY",
                    $"Profile '{profile?.Id ?? "<null>"}' has an empty HtmlTemplate.");
            }

            string result = FormatTemplate(profile.HtmlTemplate, profile, customerEmail, filePaths, pendingEmails);
            if (string.IsNullOrWhiteSpace(result))
            {
                throw new TemplateValidationException("TEMPLATE-EMPTY",
                    $"Profile '{profile.Id}' rendered an empty HTML body.");
            }

            return result;
        }

        public static string FormatTemplate(
            string template,
            RptProfile? profile,
            string customerEmail,
            IEnumerable<string> filePaths,
            IEnumerable<PendingEmail>? pendingEmails = null)
        {
            if (string.IsNullOrWhiteSpace(template))
            {
                throw new TemplateValidationException("TEMPLATE-EMPTY", "Email template cannot be empty.");
            }

            var files = filePaths?.ToList() ?? new List<string>();
            var emails = pendingEmails?.ToList() ?? new List<PendingEmail>();

            // 1. Resolve Document Number(s)
            var docNos = new List<string>();
            foreach (var email in emails)
            {
                string foundDoc = "";
                var meta = email.GetMetadata();

                if (!string.IsNullOrWhiteSpace(email.DocumentNumber))
                {
                    foundDoc = email.DocumentNumber.Trim();
                }
                else
                {
                    foreach (var key in DocKeyNames)
                    {
                        if (meta.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                        {
                            foundDoc = val.Trim();
                            break;
                        }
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

            // 2. Resolve Company / Customer Name (ZERO fallback to profile.SmtpConfig.FromName)
            string companyName = "";
            foreach (var email in emails)
            {
                if (!string.IsNullOrWhiteSpace(email.CompanyName))
                {
                    companyName = email.CompanyName.Trim();
                    break;
                }
                var meta = email.GetMetadata();
                foreach (var key in CompanyKeyNames)
                {
                    if (meta.TryGetValue(key, out var c) && !string.IsNullOrWhiteSpace(c))
                    {
                        companyName = c.Trim();
                        break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(companyName)) break;
            }

            string fromName = profile?.SmtpConfig?.FromName ?? "";
            string result = template;

            if (!string.IsNullOrWhiteSpace(profile?.Id))
                result = result.Replace("{ProfileId}", profile.Id, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(customerEmail))
                result = result.Replace("{CustomerEmail}", customerEmail, StringComparison.OrdinalIgnoreCase);

            result = result
                .Replace("{Date}", DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
                .Replace("{DocCount}", files.Count.ToString(), StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(fromName))
                result = result.Replace("{FromName}", fromName, StringComparison.OrdinalIgnoreCase);

            // Replace document number aliases ONLY when resolved (otherwise left for strict unresolved check)
            if (!string.IsNullOrWhiteSpace(primaryDocNo))
            {
                result = result
                    .Replace("{FileName}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{DocumentNumber}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{DocNumber}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{DocNo}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{INVOICE_NO}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{InvoiceNo}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{Invoice_No}", primaryDocNo, StringComparison.OrdinalIgnoreCase)
                    .Replace("{Doc_No}", primaryDocNo, StringComparison.OrdinalIgnoreCase);
            }

            // Replace customer/company aliases ONLY when explicitly provided in document metadata
            if (!string.IsNullOrWhiteSpace(companyName))
            {
                result = result
                    .Replace("{CompanyName}", companyName, StringComparison.OrdinalIgnoreCase)
                    .Replace("{Company}", companyName, StringComparison.OrdinalIgnoreCase)
                    .Replace("{CustomerName}", companyName, StringComparison.OrdinalIgnoreCase)
                    .Replace("{CUSTOMER_NAME}", companyName, StringComparison.OrdinalIgnoreCase)
                    .Replace("{ClientName}", companyName, StringComparison.OrdinalIgnoreCase)
                    .Replace("{Client}", companyName, StringComparison.OrdinalIgnoreCase);
            }

            // 3. Aggregate dynamic custom metadata values across all grouped emails
            var aggregatedMeta = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var email in emails)
            {
                foreach (var kvp in email.GetMetadata())
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key) || string.IsNullOrWhiteSpace(kvp.Value))
                        continue;

                    if (!aggregatedMeta.TryGetValue(kvp.Key, out var values))
                    {
                        values = new List<string>();
                        aggregatedMeta[kvp.Key] = values;
                    }

                    string trimmedVal = kvp.Value.Trim();
                    if (!values.Contains(trimmedVal, StringComparer.OrdinalIgnoreCase))
                    {
                        values.Add(trimmedVal);
                    }
                }
            }

            foreach (var kvp in aggregatedMeta)
            {
                string joined = string.Join(", ", kvp.Value);
                string placeholder = "{" + kvp.Key + "}";
                result = result.Replace(placeholder, joined, StringComparison.OrdinalIgnoreCase);

                if (kvp.Key.Contains('_'))
                {
                    string noUnderscore = "{" + kvp.Key.Replace("_", "") + "}";
                    result = result.Replace(noUnderscore, joined, StringComparison.OrdinalIgnoreCase);
                }
            }

            // 4. Zero-fallback guard: reject any remaining unresolved {Token} placeholder
            var unresolved = UnresolvedTokenRegex.Matches(result)
                .Select(m => m.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (unresolved.Count > 0)
            {
                throw new TemplateValidationException("UNRESOLVED-TOKEN",
                    $"Template contains unresolved placeholder token(s): {string.Join(", ", unresolved)}.");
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
