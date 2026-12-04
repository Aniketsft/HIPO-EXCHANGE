using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;

namespace AutoEmailer
{
    public class ExtractedDocument
    {
        public string FilePath { get; set; } = string.Empty;
        public string SiteCode { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public string DocumentName { get; set; } = string.Empty;
        public string ProfileType { get; set; } = string.Empty;
        public Dictionary<string, string> DynamicVariables { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class BatchProcessResult
    {
        public string BatchId { get; set; } = "";
        public string ProcessedBatchPath { get; set; } = "";
        public int TotalPages { get; set; }
        public int QueuedCount { get; set; }
        public int SkippedCount { get; set; }
        public int QuarantinedCount { get; set; }
    }

    public class PdfProcessor
    {
        // Example tag: @@HIPO@@|SITE:ML01|EMAIL:abc@test.com|TYPE:ML01-INV-FRA|GROUP:INV-1002|FILENAME:INV-1002|@@ENDHIPO@@
        private static readonly Regex MetaRegex = new Regex(@"@@HIPO@@(.*?)@@ENDHIPO@@", RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly string[] DocKeyNames =
        {
            "DOC_NO", "DOCNO", "INVOICE_NO", "INVOICENO", "INVOICE_NUM", "INVOICENUM",
            "RECEIPT_NO", "RECEIPTNO", "DOCUMENT_NUMBER", "DOC_NUMBER", "DOCNUMBER",
            "PO_NUM", "PO_NUMBER", "SLIP_ID", "ORDER_NO"
        };

        private static readonly string[] CompanyKeyNames =
        {
            "COMPANY", "COMPANY_NAME", "COMPANYNAME",
            "CUSTOMER_NAME", "CUSTOMERNAME", "CUSTOMER",
            "CLIENT_NAME", "CLIENTNAME", "CLIENT",
            "BUYER_NAME", "VENDOR_NAME", "EMP_NAME"
        };

        private sealed class ParsedPageTag
        {
            public string Site { get; set; } = "";
            public string Email { get; set; } = "";
            public string FileName { get; set; } = "";
            public string GroupKey { get; set; } = "";
            public string Type { get; set; } = "";
            public string Password { get; set; } = "";
            public Dictionary<string, string> Variables { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public BatchProcessResult ProcessBatchPdf(
            string batchPdfPath,
            List<RptProfile> profiles,
            QueueEngine queueEngine,
            string? inputFolder = null,
            string? outputFolder = null,
            string? stagingFolder = null,
            string? deadLetterConnectionString = null,
            string? batchId = null)
        {
            string dateFolder = DateTime.Now.ToString("yyyy-MM-dd");
            string effectiveOutputDir = !string.IsNullOrWhiteSpace(outputFolder)
                ? outputFolder
                : AppDomain.CurrentDomain.BaseDirectory;

            string stagingDir = !string.IsNullOrWhiteSpace(stagingFolder)
                ? stagingFolder
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Staging");

            // Keep InputFolder clean (no Processed folder inside Input).
            // Raw ingested batches are stored under <OutputFolder>\Processed_Batches\YYYY-MM-DD\.
            string processedBatchesDir = Path.Combine(effectiveOutputDir, "Processed_Batches", dateFolder);

            Directory.CreateDirectory(stagingDir);
            Directory.CreateDirectory(processedBatchesDir);

            string batchBaseName = DispatchPolicy.SanitizeFileName(Path.GetFileNameWithoutExtension(batchPdfPath));
            if (string.IsNullOrWhiteSpace(batchBaseName)) batchBaseName = "Batch";

            string effectiveBatchId = string.IsNullOrWhiteSpace(batchId)
                ? $"{batchBaseName}_{Guid.NewGuid():N}"
                : batchId;

            var summary = new BatchProcessResult { BatchId = effectiveBatchId };

            using (var pdfDocument = PdfSharp.Pdf.IO.PdfReader.Open(batchPdfPath, PdfDocumentOpenMode.Import))
            using (var pdfPigDocument = UglyToad.PdfPig.PdfDocument.Open(batchPdfPath))
            {
                summary.TotalPages = pdfDocument.PageCount;

                PdfSharp.Pdf.PdfDocument? currentSplitDoc = null;
                string currentSite = "";
                string currentEmail = "";
                string currentFileName = "";
                string currentGroupKey = "";
                string currentType = "";
                string currentPassword = "";
                int currentStartPage = 1;
                var currentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                void FlushCurrentDocument()
                {
                    if (currentSplitDoc == null) return;

                    FinalizeSplitDocument(
                        currentSplitDoc,
                        stagingDir,
                        effectiveOutputDir,
                        dateFolder,
                        batchBaseName,
                        effectiveBatchId,
                        currentStartPage,
                        currentSite,
                        currentFileName,
                        currentEmail,
                        currentType,
                        currentPassword,
                        profiles,
                        queueEngine,
                        currentVariables,
                        summary,
                        deadLetterConnectionString);

                    currentSplitDoc = null;
                    currentSite = "";
                    currentEmail = "";
                    currentFileName = "";
                    currentGroupKey = "";
                    currentType = "";
                    currentPassword = "";
                    currentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                for (int i = 0; i < pdfDocument.PageCount; i++)
                {
                    int pageNum = i + 1;
                    var pigPage = pdfPigDocument.GetPage(pageNum);
                    string pageText = pigPage.Text ?? "";

                    var matches = MetaRegex.Matches(pageText);

                    // LOCK 1A: Untagged pages are NEVER appended to the previous document
                    if (matches.Count == 0)
                    {
                        FlushCurrentDocument();
                        string failedPermDir = Path.Combine(effectiveOutputDir, "Failed", "Permanent", "UNMATCHED", dateFolder);
                        QuarantineSinglePage(
                            pdfDocument.Pages[i],
                            failedPermDir,
                            $"{batchBaseName}_Page{pageNum}_TAG-MISSING.pdf",
                            "",
                            "UNKNOWN",
                            "",
                            $"Page-{pageNum}",
                            "TAG-MISSING",
                            $"Page {pageNum}/{pdfDocument.PageCount} in '{Path.GetFileName(batchPdfPath)}' contains no valid @@HIPO@@ metadata tag. Quarantined (never merged).",
                            deadLetterConnectionString);
                        summary.QuarantinedCount++;
                        continue;
                    }

                    // LOCK 1B: Reject pages with multiple conflicting @@HIPO@@ tags
                    var parsedTags = new List<ParsedPageTag>();
                    foreach (Match m in matches)
                    {
                        parsedTags.Add(ParseTagContent(m.Groups[1].Value));
                    }

                    if (parsedTags.Count > 1 && HasConflictingTags(parsedTags))
                    {
                        FlushCurrentDocument();
                        string profileFolder = DispatchPolicy.GetSafeProfileFolderName(parsedTags[0].Type);
                        string failedPermDir = Path.Combine(effectiveOutputDir, "Failed", "Permanent", profileFolder, dateFolder);
                        QuarantineSinglePage(
                            pdfDocument.Pages[i],
                            failedPermDir,
                            $"{batchBaseName}_Page{pageNum}_TAG-CONFLICT.pdf",
                            parsedTags[0].Site,
                            parsedTags[0].Type,
                            parsedTags[0].Email,
                            $"Page-{pageNum}",
                            "TAG-CONFLICT",
                            $"Page {pageNum}/{pdfDocument.PageCount} in '{Path.GetFileName(batchPdfPath)}' contains {parsedTags.Count} conflicting @@HIPO@@ tags. Quarantined.",
                            deadLetterConnectionString);
                        summary.QuarantinedCount++;
                        continue;
                    }

                    var tag = parsedTags[0];

                    HipodocLogger.LogStage("INFO", "PARSING", string.IsNullOrWhiteSpace(tag.Type) ? "UNKNOWN" : tag.Type,
                        string.IsNullOrWhiteSpace(tag.FileName) ? $"Page-{pageNum}" : tag.FileName,
                        tag.Email, "PARSED", "",
                        $"Page {pageNum}/{pdfDocument.PageCount} parsed: SITE='{tag.Site}', TYPE='{tag.Type}', EMAIL='{tag.Email}', GROUP='{tag.GroupKey}'.");

                    // LOCK 1C: Composite split key — ALL of (SITE, TYPE, EMAIL, GROUP) must match and GROUP must be non-empty
                    bool canContinueCurrent =
                        currentSplitDoc != null &&
                        !string.IsNullOrWhiteSpace(tag.GroupKey) &&
                        string.Equals(tag.Site, currentSite, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(tag.Type, currentType, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(tag.Email, currentEmail, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(tag.GroupKey, currentGroupKey, StringComparison.OrdinalIgnoreCase);

                    if (!canContinueCurrent)
                    {
                        FlushCurrentDocument();

                        currentSplitDoc = new PdfSharp.Pdf.PdfDocument();
                        currentStartPage = pageNum;
                        currentSite = tag.Site;
                        currentEmail = tag.Email;
                        currentFileName = tag.FileName;
                        currentGroupKey = tag.GroupKey;
                        currentType = tag.Type;
                        currentPassword = tag.Password;
                        currentVariables = new Dictionary<string, string>(tag.Variables, StringComparer.OrdinalIgnoreCase);
                    }
                    else
                    {
                        foreach (var kv in tag.Variables)
                        {
                            if (!currentVariables.ContainsKey(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                            {
                                currentVariables[kv.Key] = kv.Value;
                            }
                        }
                    }

                    currentSplitDoc!.AddPage(pdfDocument.Pages[i]);
                }

                FlushCurrentDocument();
            }

            // Move original raw batch PDF into <OutputFolder>\Processed_Batches\YYYY-MM-DD\ (collision-safe)
            string destFile = DispatchPolicy.MoveFileCollisionSafe(batchPdfPath, processedBatchesDir);
            summary.ProcessedBatchPath = destFile;

            HipodocLogger.LogStage("INFO", "INGESTION", "SYSTEM", Path.GetFileName(batchPdfPath), "", "PROCESSED", "",
                $"Raw batch PDF moved to Output\\Processed_Batches: {destFile} (Pages: {summary.TotalPages}, Queued: {summary.QueuedCount}, Skipped: {summary.SkippedCount}, Quarantined: {summary.QuarantinedCount})");

            return summary;
        }

        private static ParsedPageTag ParseTagContent(string metaContent)
        {
            var tag = new ParsedPageTag();
            var parts = metaContent.Split('|', StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawPart in parts)
            {
                string part = rawPart.Trim();
                int colonIdx = part.IndexOf(':');
                if (colonIdx < 0) continue;

                string key = part.Substring(0, colonIdx).Trim();
                string val = part.Substring(colonIdx + 1).Trim();

                if (string.Equals(key, "SITE", StringComparison.OrdinalIgnoreCase)) tag.Site = val;
                else if (string.Equals(key, "EMAIL", StringComparison.OrdinalIgnoreCase)) tag.Email = val; // EMAIL only (mapped from Sage X3 ZEMAIL)
                else if (string.Equals(key, "FILENAME", StringComparison.OrdinalIgnoreCase)) tag.FileName = val;
                else if (string.Equals(key, "GROUP", StringComparison.OrdinalIgnoreCase)) tag.GroupKey = val;
                else if (string.Equals(key, "TYPE", StringComparison.OrdinalIgnoreCase)) tag.Type = val;
                else if (string.Equals(key, "PASSWORD", StringComparison.OrdinalIgnoreCase)) tag.Password = val;
                else tag.Variables[key] = val;
            }

            string? explicitDocNo = null;
            foreach (var docKey in DocKeyNames)
            {
                if (tag.Variables.TryGetValue(docKey, out var candidate) && !string.IsNullOrWhiteSpace(candidate))
                {
                    explicitDocNo = candidate.Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(tag.FileName) && !string.IsNullOrWhiteSpace(explicitDocNo))
            {
                tag.FileName = explicitDocNo;
            }

            if (string.IsNullOrWhiteSpace(tag.GroupKey) && !string.IsNullOrWhiteSpace(tag.FileName))
            {
                tag.GroupKey = tag.FileName;
            }

            if (string.IsNullOrWhiteSpace(tag.FileName) && !string.IsNullOrWhiteSpace(tag.GroupKey))
            {
                tag.FileName = tag.GroupKey;
            }

            return tag;
        }

        private static bool HasConflictingTags(List<ParsedPageTag> tags)
        {
            var first = tags[0];
            for (int i = 1; i < tags.Count; i++)
            {
                var other = tags[i];
                if (!string.Equals(first.Site, other.Site, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(first.Type, other.Type, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(first.Email, other.Email, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(first.GroupKey, other.GroupKey, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private void FinalizeSplitDocument(
            PdfSharp.Pdf.PdfDocument doc,
            string stagingDir,
            string outputDir,
            string dateFolder,
            string batchBaseName,
            string batchId,
            int startPage,
            string site,
            string fileName,
            string email,
            string type,
            string password,
            List<RptProfile> profiles,
            QueueEngine queueEngine,
            Dictionary<string, string> variables,
            BatchProcessResult summary,
            string? deadLetterConnectionString)
        {
            string safeDocLabel = DispatchPolicy.SanitizeFileName(fileName);
            string forensicName = string.IsNullOrWhiteSpace(safeDocLabel)
                ? $"{batchBaseName}_Page{startPage}"
                : safeDocLabel;

            string profileFolder = DispatchPolicy.GetSafeProfileFolderName(type);
            string skippedDir = Path.Combine(outputDir, "Skipped", profileFolder, dateFolder);
            string failedPermDir = Path.Combine(outputDir, "Failed", "Permanent", profileFolder, dateFolder);

            // GATE 1: Empty EMAIL (mapped from Sage X3 ZEMAIL) => Clean Skip (NO email sent, NOT an error)
            if (string.IsNullOrWhiteSpace(email))
            {
                string skipPath = DispatchPolicy.BuildCollisionSafePath(skippedDir, $"{forensicName}.pdf");
                doc.Save(skipPath);
                doc.Dispose();
                summary.SkippedCount++;

                HipodocLogger.LogStage("INFO", "PARSING", string.IsNullOrWhiteSpace(type) ? "SKIPPED" : type,
                    forensicName, "", "SKIPPED", "EMAIL-EMPTY",
                    $"Document '{forensicName}' (Site '{site}') has empty EMAIL (ZEMAIL). Skipped cleanly — no email sent. Saved to: {skipPath}");
                return;
            }

            // GATE 2: Validate EMAIL syntax strictly
            if (!DispatchPolicy.TryValidateEmailList(email, out _, out string emailErr))
            {
                QuarantineSplitDocument(doc, failedPermDir, $"{forensicName}_EMAIL-INVALID.pdf",
                    site, type, email, forensicName, "EMAIL-INVALID",
                    $"Document '{forensicName}' has invalid recipient EMAIL '{email}': {emailErr}",
                    deadLetterConnectionString);
                summary.QuarantinedCount++;
                return;
            }

            // GATE 3: Strict SITE <-> TYPE prefix lock + exact profile match (ZERO fallback)
            RptProfile profile;
            try
            {
                profile = DispatchPolicy.ResolveExactProfile(profiles, site, type);
            }
            catch (PolicyViolationException pve)
            {
                string unmatchedDir = Path.Combine(outputDir, "Failed", "Permanent", "UNMATCHED", dateFolder);
                QuarantineSplitDocument(doc, unmatchedDir, $"{forensicName}_{pve.ErrorCode}.pdf",
                    site, type, email, forensicName, pve.ErrorCode, pve.Message,
                    deadLetterConnectionString);
                summary.QuarantinedCount++;
                return;
            }

            // Exact matched profile folder for subsequent permanent failure checks
            failedPermDir = Path.Combine(outputDir, "Failed", "Permanent", DispatchPolicy.GetSafeProfileFolderName(profile.Id), dateFolder);

            // GATE 4: Require explicit document/file identifier (no generic "Document" fallback)
            if (string.IsNullOrWhiteSpace(safeDocLabel))
            {
                QuarantineSplitDocument(doc, failedPermDir, $"{forensicName}_DOC-ID-MISSING.pdf",
                    site, profile.Id, email, forensicName, "DOC-ID-MISSING",
                    $"Document starting at page {startPage} in '{batchBaseName}' has no FILENAME, GROUP, or recognized document number key.",
                    deadLetterConnectionString);
                summary.QuarantinedCount++;
                return;
            }

            // GATE 5: Encryption password mandatory if EnableEncryption is enabled
            if (profile.EnableEncryption)
            {
                if (string.IsNullOrWhiteSpace(password))
                {
                    QuarantineSplitDocument(doc, failedPermDir, $"{forensicName}_PASSWORD-MISSING.pdf",
                        site, profile.Id, email, safeDocLabel, "PASSWORD-MISSING",
                        $"Profile '{profile.Id}' requires PDF encryption, but PASSWORD tag is empty. Refused to send unencrypted document.",
                        deadLetterConnectionString);
                    summary.QuarantinedCount++;
                    return;
                }

                doc.SecuritySettings.UserPassword = password;
                doc.SecuritySettings.OwnerPassword = password;
            }

            // Resolve explicit docNumber and companyName (ZERO fallback to profile.SmtpConfig.FromName)
            string docNumber = safeDocLabel;
            foreach (var docKey in DocKeyNames)
            {
                if (variables.TryGetValue(docKey, out var d) && !string.IsNullOrWhiteSpace(d))
                {
                    docNumber = d.Trim();
                    break;
                }
            }

            string companyName = "";
            foreach (var compKey in CompanyKeyNames)
            {
                if (variables.TryGetValue(compKey, out var c) && !string.IsNullOrWhiteSpace(c))
                {
                    companyName = c.Trim();
                    break;
                }
            }

            // GATE 6: Pre-validate Subject and HTML templates (reject unresolved {Token} placeholders before queueing)
            string outPath = Path.Combine(stagingDir, $"{safeDocLabel}_{Guid.NewGuid():N}".Substring(0, Math.Min(safeDocLabel.Length + 9, 110)) + ".pdf");
            var probeEmail = new PendingEmail
            {
                FilePath = outPath,
                BatchId = batchId,
                SiteCode = site.Trim(),
                ProfileId = profile.Id,
                EmailAddress = email.Trim(),
                DocumentNumber = docNumber,
                CompanyName = companyName,
                MetadataJson = variables.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(variables) : ""
            };

            try
            {
                SubjectFormatter.Format(profile, email.Trim(), new[] { outPath }, new[] { probeEmail });
                SubjectFormatter.FormatBody(profile, email.Trim(), new[] { outPath }, new[] { probeEmail });
            }
            catch (TemplateValidationException tve)
            {
                QuarantineSplitDocument(doc, failedPermDir, $"{forensicName}_{tve.ErrorCode}.pdf",
                    site, profile.Id, email, docNumber, tve.ErrorCode, tve.Message,
                    deadLetterConnectionString);
                summary.QuarantinedCount++;
                return;
            }

            doc.Save(outPath);
            doc.Dispose();

            queueEngine.AddPendingEmail(outPath, profile.Id, email.Trim(), docNumber, companyName, variables, site.Trim(), DispatchPolicy.DefaultMaxRetries, batchId);
            summary.QueuedCount++;

            HipodocLogger.LogStage("INFO", "SPLITTING", profile.Id, docNumber, email.Trim(), "QUEUED", "",
                $"Split PDF generated: {safeDocLabel} (Site: {site.Trim()}). Queued for dispatch to {email.Trim()}.");
        }

        private static void QuarantineSinglePage(
            PdfPage page,
            string failedPermDir,
            string fileName,
            string site,
            string type,
            string email,
            string docNo,
            string errorCode,
            string reason,
            string? deadLetterConnectionString)
        {
            using var singleDoc = new PdfSharp.Pdf.PdfDocument();
            singleDoc.AddPage(page);
            string quarantinePath = DispatchPolicy.BuildCollisionSafePath(failedPermDir, fileName);
            singleDoc.Save(quarantinePath);

            HipodocLogger.LogStage("ERROR", "PARSING", string.IsNullOrWhiteSpace(type) ? "UNKNOWN" : type,
                docNo, email, "QUARANTINED", errorCode, $"{reason} Quarantined to: {quarantinePath}");

            RetryEngine.RecordDeadLetter(
                filePath: quarantinePath,
                siteCode: site,
                profileType: string.IsNullOrWhiteSpace(type) ? "UNKNOWN" : type,
                emailAddress: email,
                documentNumber: docNo,
                failedStage: "PARSING",
                errorCode: errorCode,
                failureReason: reason,
                retryCount: 0,
                isPermanent: true,
                customConnectionString: deadLetterConnectionString);
        }

        private static void QuarantineSplitDocument(
            PdfSharp.Pdf.PdfDocument doc,
            string failedPermDir,
            string fileName,
            string site,
            string type,
            string email,
            string docNo,
            string errorCode,
            string reason,
            string? deadLetterConnectionString)
        {
            string quarantinePath = DispatchPolicy.BuildCollisionSafePath(failedPermDir, fileName);
            doc.Save(quarantinePath);
            doc.Dispose();

            HipodocLogger.LogStage("ERROR", "PARSING", string.IsNullOrWhiteSpace(type) ? "UNKNOWN" : type,
                docNo, email, "QUARANTINED", errorCode, $"{reason} Quarantined to: {quarantinePath}");

            RetryEngine.RecordDeadLetter(
                filePath: quarantinePath,
                siteCode: site,
                profileType: string.IsNullOrWhiteSpace(type) ? "UNKNOWN" : type,
                emailAddress: email,
                documentNumber: docNo,
                failedStage: "PARSING",
                errorCode: errorCode,
                failureReason: reason,
                retryCount: 0,
                isPermanent: true,
                customConnectionString: deadLetterConnectionString);
        }
    }
}
