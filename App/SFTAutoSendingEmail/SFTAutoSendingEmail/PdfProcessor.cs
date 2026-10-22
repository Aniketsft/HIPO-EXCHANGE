using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace AutoEmailer
{
    public class ExtractedDocument
    {
        public string FilePath { get; set; }
        public string EmailAddress { get; set; }
        public string DocumentName { get; set; }
        public string ProfileType { get; set; }
        public Dictionary<string, string> DynamicVariables { get; set; } = new Dictionary<string, string>();
    }

    public class PdfProcessor
    {
        // Example tag: @@HIPO@@|EMAIL:abc@test.com|FILENAME:INV-1002|@@ENDHIPO@@
        // RegexOptions.Singleline allows '.' to match newline characters across multi-line tags
        private static readonly Regex MetaRegex = new Regex(@"@@HIPO@@(.*?)@@ENDHIPO@@", RegexOptions.Compiled | RegexOptions.Singleline);

        public void ProcessBatchPdf(string batchPdfPath, List<RptProfile> profiles, QueueEngine queueEngine)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string stagingDir = Path.Combine(baseDir, "Staging");
            string processedDir = Path.Combine(baseDir, "Processed_Batches");

            if (!Directory.Exists(stagingDir)) Directory.CreateDirectory(stagingDir);
            if (!Directory.Exists(processedDir)) Directory.CreateDirectory(processedDir);

            using (var pdfDocument = PdfSharp.Pdf.IO.PdfReader.Open(batchPdfPath, PdfDocumentOpenMode.Import))
            {
                using (var pdfPigDocument = UglyToad.PdfPig.PdfDocument.Open(batchPdfPath))
                {
                    PdfSharp.Pdf.PdfDocument currentSplitDoc = null;
                    string currentEmail = null;
                    string currentFileName = null;
                    string currentGroupKey = null;
                    string currentType = null;
                    string currentPassword = null;
                    Dictionary<string, string> currentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < pdfDocument.PageCount; i++)
                    {
                        var pigPage = pdfPigDocument.GetPage(i + 1);
                        string pageText = pigPage.Text ?? "";

                        var match = MetaRegex.Match(pageText);
                        
                        string pageEmail = null;
                        string pageFileName = null;
                        string pageGroupKey = null;
                        string pageType = null;
                        string pagePassword = null;
                        var pageVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                        if (match.Success)
                        {
                            string metaContent = match.Groups[1].Value;
                            var parts = metaContent.Split('|', StringSplitOptions.RemoveEmptyEntries);
                            foreach (var rawPart in parts)
                            {
                                string part = rawPart.Trim();
                                int colonIdx = part.IndexOf(':');
                                if (colonIdx < 0) continue;
                                
                                string key = part.Substring(0, colonIdx).Trim();
                                string val = part.Substring(colonIdx + 1).Trim();

                                if (string.Equals(key, "EMAIL", StringComparison.OrdinalIgnoreCase)) pageEmail = val;
                                else if (string.Equals(key, "FILENAME", StringComparison.OrdinalIgnoreCase)) pageFileName = val;
                                else if (string.Equals(key, "GROUP", StringComparison.OrdinalIgnoreCase)) pageGroupKey = val;
                                else if (string.Equals(key, "TYPE", StringComparison.OrdinalIgnoreCase)) pageType = val;
                                else if (string.Equals(key, "PASSWORD", StringComparison.OrdinalIgnoreCase)) pagePassword = val;
                                else pageVariables[key] = val; // Store dynamic variable with trimmed key/val
                            }
                        }

                        // Fallback document number detection if FILENAME: or GROUP: was omitted in the Crystal Report
                        string fallbackDocNo = null;
                        foreach (var docKey in new[] { "DOC_NO", "INVOICE_NO", "DOCUMENT_NUMBER", "DOC_NUMBER", "PO_NUM", "PO_NUMBER", "SLIP_ID", "ORDER_NO" })
                        {
                            if (pageVariables.TryGetValue(docKey, out var candidate) && !string.IsNullOrWhiteSpace(candidate))
                            {
                                fallbackDocNo = candidate.Trim();
                                break;
                            }
                        }

                        if (string.IsNullOrEmpty(pageFileName) && !string.IsNullOrEmpty(fallbackDocNo))
                        {
                            pageFileName = fallbackDocNo;
                        }

                        if (string.IsNullOrEmpty(pageGroupKey))
                        {
                            pageGroupKey = pageFileName;
                        }

                        if (string.IsNullOrEmpty(pageFileName))
                        {
                            pageFileName = pageGroupKey ?? "Document";
                        }

                        if (match.Success)
                        {
                            HipodocLogger.LogStage("INFO", "PARSING", pageType ?? "SYSTEM", pageFileName ?? "", pageEmail ?? "", "SUCCESS", "",
                                $"Page {i + 1}/{pdfDocument.PageCount} identified as {pageType ?? "UNKNOWN"}. Recipient: {pageEmail}. File/Group: {pageGroupKey}");
                        }
                        else
                        {
                            HipodocLogger.LogStage("WARN", "PARSING", "UNKNOWN", pageFileName ?? $"Page-{i + 1}", "", "SKIPPED", "TAG-MISSING",
                                $"Page {i + 1}/{pdfDocument.PageCount} in '{Path.GetFileName(batchPdfPath)}' contains no valid @@HIPO@@ metadata tag. Skipped.");
                        }

                        bool isNewGroup = !string.IsNullOrEmpty(pageGroupKey) && pageGroupKey != currentGroupKey;

                        if (isNewGroup || (i == 0 && currentSplitDoc == null))
                        {
                            if (currentSplitDoc != null && !string.IsNullOrEmpty(currentFileName))
                            {
                                SaveAndQueueDocument(currentSplitDoc, stagingDir, currentFileName, currentEmail, currentType, currentPassword, profiles, queueEngine, currentVariables);
                            }

                            currentSplitDoc = new PdfSharp.Pdf.PdfDocument();
                            currentEmail = pageEmail;
                            currentFileName = pageFileName;
                            currentGroupKey = pageGroupKey;
                            currentType = pageType;
                            currentPassword = pagePassword;
                            currentVariables = new Dictionary<string, string>(pageVariables, StringComparer.OrdinalIgnoreCase);
                        }

                        if (currentSplitDoc != null)
                        {
                            currentSplitDoc.AddPage(pdfDocument.Pages[i]);
                            if (string.IsNullOrEmpty(currentEmail) && !string.IsNullOrEmpty(pageEmail)) currentEmail = pageEmail;
                            if (string.IsNullOrEmpty(currentFileName) && !string.IsNullOrEmpty(pageFileName)) currentFileName = pageFileName;
                            if (string.IsNullOrEmpty(currentType) && !string.IsNullOrEmpty(pageType)) currentType = pageType;
                            if (string.IsNullOrEmpty(currentPassword) && !string.IsNullOrEmpty(pagePassword)) currentPassword = pagePassword;
                            foreach (var kv in pageVariables)
                            {
                                currentVariables[kv.Key] = kv.Value;
                            }
                        }
                    }

                    if (currentSplitDoc != null && !string.IsNullOrEmpty(currentFileName))
                    {
                        SaveAndQueueDocument(currentSplitDoc, stagingDir, currentFileName, currentEmail, currentType, currentPassword, profiles, queueEngine, currentVariables);
                    }
                }
            }

            string destFile = Path.Combine(processedDir, Path.GetFileName(batchPdfPath));
            if (File.Exists(destFile)) File.Delete(destFile);
            File.Move(batchPdfPath, destFile);
            HipodocLogger.LogStage("INFO", "INGESTION", "SYSTEM", Path.GetFileName(batchPdfPath), "", "ARCHIVED", "",
                $"Batch PDF successfully split and moved to Processed_Batches: {destFile}");
        }

        private void SaveAndQueueDocument(
            PdfSharp.Pdf.PdfDocument doc,
            string stagingDir,
            string fileName,
            string email,
            string type,
            string password,
            List<RptProfile> profiles,
            QueueEngine queueEngine,
            Dictionary<string, string>? variables = null)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                HipodocLogger.LogStage("WARN", "PARSING", type ?? "UNKNOWN", fileName, "", "SKIPPED", "EMAIL-MISSING",
                    $"Document '{fileName}' has no recipient EMAIL: specified in metadata tag. Cannot queue for email dispatch.");
                doc.Dispose();
                return;
            }

            var profile = profiles.Find(p => string.Equals(p.Id, type, StringComparison.OrdinalIgnoreCase));
            if (profile != null && profile.EnableEncryption && !string.IsNullOrEmpty(password))
            {
                doc.SecuritySettings.UserPassword = password;
                doc.SecuritySettings.OwnerPassword = password;
            }

            string outPath = Path.Combine(stagingDir, $"{fileName}_{Guid.NewGuid().ToString("N").Substring(0, 8)}.pdf");
            doc.Save(outPath);
            doc.Dispose();

            string docNumber = fileName;
            string companyName = "";

            if (variables != null)
            {
                foreach (var docKey in new[] { "DOC_NO", "DOCUMENT_NUMBER", "DOC_NUMBER", "INVOICE_NO", "PO_NUM", "PO_NUMBER", "SLIP_ID", "ORDER_NO" })
                {
                    if (variables.TryGetValue(docKey, out var d) && !string.IsNullOrWhiteSpace(d))
                    {
                        docNumber = d.Trim();
                        break;
                    }
                }

                foreach (var compKey in new[] { "COMPANY", "COMPANY_NAME", "CUSTOMER_NAME", "CUSTOMER", "CLIENT_NAME", "CLIENT", "BUYER_NAME", "VENDOR_NAME", "EMP_NAME" })
                {
                    if (variables.TryGetValue(compKey, out var c) && !string.IsNullOrWhiteSpace(c))
                    {
                        companyName = c.Trim();
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(companyName) && profile?.SmtpConfig?.FromName != null)
            {
                companyName = profile.SmtpConfig.FromName;
            }

            queueEngine.AddPendingEmail(outPath, type ?? "", email ?? "", docNumber, companyName, variables);
            HipodocLogger.LogStage("INFO", "SPLITTING", type ?? "SYSTEM", docNumber, email ?? "", "QUEUED", "",
                $"Split PDF generated: {fileName}. Successfully queued for dispatch to {email}.");
        }
    }
}
