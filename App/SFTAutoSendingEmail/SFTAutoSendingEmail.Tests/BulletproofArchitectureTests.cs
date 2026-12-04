using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using AutoEmailer;
using MailKit.Net.Smtp;
using MimeKit;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace SFTAutoSendingEmail.Tests;

public sealed class FakeSmtpTransport : ISmtpTransport
{
    public List<(SmtpConfig Config, MimeMessage Message)> SentMessages { get; } = new();
    public Func<SmtpConfig, MimeMessage, int, Task<string>>? Handler { get; set; }
    public int CallCount { get; private set; }

    public async Task<string> SendAsync(SmtpConfig config, MimeMessage message)
    {
        CallCount++;
        if (Handler != null)
        {
            return await Handler(config, message, CallCount);
        }
        SentMessages.Add((config, message));
        return "250 2.0.0 OK";
    }
}

public class BulletproofArchitectureTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _inputDir;
    private readonly string _outputDir;
    private readonly string _stagingDir;
    private readonly string _dbConnStr;
    private readonly string _profilesPath;

    public BulletproofArchitectureTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"hipo_test_{Guid.NewGuid():N}");
        _inputDir = Path.Combine(_rootDir, "Input");
        _outputDir = Path.Combine(_rootDir, "Output");
        _stagingDir = Path.Combine(_rootDir, "Staging");
        Directory.CreateDirectory(_inputDir);
        Directory.CreateDirectory(_outputDir);
        Directory.CreateDirectory(_stagingDir);

        string dbPath = Path.Combine(_rootDir, "test_hipodoc.db");
        _dbConnStr = $"Data Source={dbPath};Pooling=False;";
        DatabaseManager.InitializeSchema(_dbConnStr);

        _profilesPath = Path.Combine(_rootDir, "profiles.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch { }
    }

    private static RptProfile CreateProfile(
        string id,
        string fromAddress = "accounts@mediatiz.mu",
        string fromName = "Mediatiz Ltd",
        bool enableEncryption = false,
        string subject = "Invoice {InvoiceNum} - {CompanyName}",
        string html = "<p>Dear {CompanyName}, attached {InvoiceNum}</p>",
        string cc = "",
        string bcc = "",
        string staticAttachment = "") => new()
    {
        Id = id,
        SmtpConfig = new SmtpConfig
        {
            Host = "10.218.10.21",
            Port = 25,
            FromAddress = fromAddress,
            FromName = fromName,
            UseSsl = false
        },
        SubjectTemplate = subject,
        HtmlTemplate = html,
        CC = cc,
        BCC = bcc,
        StaticAttachmentPath = staticAttachment,
        EnableEncryption = enableEncryption
    };

    /// <summary>
    /// Creates a real multi-page PDF with standard Type1 Helvetica text streams readable by PdfPig
    /// without requiring platform font resolvers.
    /// </summary>
    private static string CreateTextPdf(string path, params string[] pageTexts)
    {
        using var doc = new PdfDocument();
        foreach (var text in pageTexts)
        {
            var page = doc.AddPage();

            var fontDict = new PdfDictionary(doc);
            fontDict.Elements["/Type"] = new PdfName("/Font");
            fontDict.Elements["/Subtype"] = new PdfName("/Type1");
            fontDict.Elements["/BaseFont"] = new PdfName("/Helvetica");

            var resources = page.Elements.GetDictionary("/Resources") ?? new PdfDictionary(doc);
            var fonts = resources.Elements.GetDictionary("/Font") ?? new PdfDictionary(doc);
            fonts.Elements["/F1"] = fontDict;
            resources.Elements["/Font"] = fonts;
            page.Elements["/Resources"] = resources;

            string escaped = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
            string streamData = $"BT /F1 10 Tf 40 720 Td ({escaped}) Tj ET";
            var content = page.Contents.AppendContent();
            content.CreateStream(Encoding.ASCII.GetBytes(streamData));
        }

        doc.Save(path);
        return path;
    }

    [Fact]
    public async Task EmailSender_NeverFallsBackToFirstProfile_WhenProfileUnknown()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-RCP") };
        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);

        string stagedPdf = CreateTextPdf(Path.Combine(_stagingDir, "LS_INV_1.pdf"), "La Sentinelle Invoice");
        var record = new PendingEmail
        {
            Id = 1,
            FilePath = stagedPdf,
            SiteCode = "LS01",
            ProfileId = "LS01-INV-FRA", // Does NOT exist — must NEVER fall back to ML01-RCP
            EmailAddress = "client@lasentinelle.mu",
            DocumentNumber = "INV-1",
            CompanyName = "Client A"
        };

        var result = await sender.SendGroupAsync(new List<PendingEmail> { record });

        Assert.False(result.Success);
        Assert.Equal(FailureDisposition.Permanent, result.Disposition);
        Assert.Equal("PROFILE-NOT-FOUND", result.ErrorCode);
        Assert.Equal(0, transport.CallCount);
    }

    [Theory]
    [InlineData("LS01", "ML01-INV-FRA", false, "SITE-TYPE-MISMATCH")]
    [InlineData("ML1", "ML10-INV-FRA", false, "SITE-TYPE-MISMATCH")] // Hyphen prevents prefix collision
    [InlineData("", "ML01-INV-FRA", false, "SITE-MISSING")]
    [InlineData("ML01", "", false, "TYPE-MISSING")]
    [InlineData("ML01", "ML01-INV-FRA", true, "")]
    [InlineData("ml01", "ML01-RCP", true, "")]
    public void SiteMatchesProfileId_StrictPrefixWithHyphen(string site, string profileId, bool expectedValid, string expectedCode)
    {
        bool ok = DispatchPolicy.ValidateSiteMatchesProfileId(site, profileId, out string code, out _);
        Assert.Equal(expectedValid, ok);
        Assert.Equal(expectedCode, code);
    }

    [Fact]
    public void Lock4NotApplied_DifferentSitesCanShareFromAddress_AndTemplateMailtoIsNotBlocked()
    {
        var profiles = new List<RptProfile>
        {
            CreateProfile("ML01-INV-FRA", fromAddress: "shared@group.mu", html: "<p>Contact <a href=\"mailto:other@group.mu\">other</a> {InvoiceNum}</p>"),
            CreateProfile("LS01-INV-FRA", fromAddress: "shared@group.mu", html: "<p>La Sentinelle {InvoiceNum}</p>")
        };

        var errors = DispatchPolicy.ValidateAllProfiles(profiles);
        Assert.Empty(errors);
    }

    [Fact]
    public void PdfProcessor_EmptyEmail_SkipsCleanly_NoMailSent_AndKeepsInputFolderClean()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var queue = new QueueEngine(_dbConnStr);
        var processor = new PdfProcessor();

        string batchPath = CreateTextPdf(
            Path.Combine(_inputDir, "empty_zemail_batch.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:|TYPE:ML01-INV-FRA|GROUP:INV-100|FILENAME:INV-100|InvoiceNum:INV-100|CompanyName:Acme|@@ENDHIPO@@");

        var summary = processor.ProcessBatchPdf(batchPath, profiles, queue, _inputDir, _outputDir, _stagingDir, _dbConnStr);

        Assert.Equal(0, summary.QueuedCount);
        Assert.Equal(1, summary.SkippedCount);
        Assert.Equal(0, summary.QuarantinedCount);
        Assert.Empty(queue.GetPendingEmails());
        Assert.Empty(RetryEngine.GetDeadLetters(_dbConnStr)); // Clean skip is NOT an error!

        // Input folder stays clean (NO Processed subfolder inside Input)
        Assert.False(File.Exists(batchPath));
        Assert.False(Directory.Exists(Path.Combine(_inputDir, "Processed")));

        // Raw batch moved into <OutputFolder>\Processed_Batches\YYYY-MM-DD\
        Assert.StartsWith(Path.Combine(_outputDir, "Processed_Batches"), summary.ProcessedBatchPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(summary.ProcessedBatchPath));

        // Skipped PDF stored under <OutputFolder>\Skipped\<ProfileId>\YYYY-MM-DD\
        var skippedFiles = Directory.GetFiles(Path.Combine(_outputDir, "Skipped", "ML01-INV-FRA"), "*.pdf", SearchOption.AllDirectories);
        Assert.Single(skippedFiles);
    }

    [Fact]
    public void PdfProcessor_PreventsPageBleed_AndIsolatesCrossSiteDocumentInSameBatch()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var queue = new QueueEngine(_dbConnStr);
        var processor = new PdfProcessor();

        string batchPath = CreateTextPdf(
            Path.Combine(_inputDir, "mixed_batch.pdf"),
            // Page 1: Valid Mediatiz document
            "@@HIPO@@|SITE:ML01|EMAIL:clientA@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-001|FILENAME:INV-001|InvoiceNum:INV-001|CompanyName:Acme|@@ENDHIPO@@",
            // Page 2: Untagged page (MUST NOT bleed into Page 1!)
            "Confidential La Sentinelle Page Without Tag",
            // Page 3: Cloned Mediatiz report printed for La Sentinelle site LS01 (SITE mismatch!)
            "@@HIPO@@|SITE:LS01|EMAIL:clientB@ls.mu|TYPE:ML01-INV-FRA|GROUP:INV-002|FILENAME:INV-002|InvoiceNum:INV-002|CompanyName:LSClient|@@ENDHIPO@@");

        var summary = processor.ProcessBatchPdf(batchPath, profiles, queue, _inputDir, _outputDir, _stagingDir, _dbConnStr);

        Assert.Equal(3, summary.TotalPages);
        Assert.Equal(1, summary.QueuedCount);
        Assert.Equal(0, summary.SkippedCount);
        Assert.Equal(2, summary.QuarantinedCount);

        var pending = queue.GetPendingEmails();
        Assert.Single(pending);
        Assert.Equal("ML01", pending[0].SiteCode);
        Assert.Equal("ML01-INV-FRA", pending[0].ProfileId);
        Assert.Equal("clientA@acme.com", pending[0].EmailAddress);

        // Verify the staged Mediatiz PDF has STRICTLY 1 page (no untagged page bleed!)
        using (var stagedDoc = PdfReader.Open(pending[0].FilePath, PdfDocumentOpenMode.Import))
        {
            Assert.Equal(1, stagedDoc.PageCount);
        }

        var deadLetters = RetryEngine.GetDeadLetters(_dbConnStr);
        Assert.Equal(2, deadLetters.Count);
        Assert.Contains(deadLetters, d => d.ErrorCode == "TAG-MISSING");
        Assert.Contains(deadLetters, d => d.ErrorCode == "SITE-TYPE-MISMATCH");
    }

    [Fact]
    public void PdfProcessor_EncryptionEnabledWithoutPassword_QuarantinesInsteadOfSendingUnencrypted()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA", enableEncryption: true) };
        var queue = new QueueEngine(_dbConnStr);
        var processor = new PdfProcessor();

        string batchPath = CreateTextPdf(
            Path.Combine(_inputDir, "no_pwd.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-77|FILENAME:INV-77|InvoiceNum:INV-77|CompanyName:Acme|@@ENDHIPO@@");

        var summary = processor.ProcessBatchPdf(batchPath, profiles, queue, _inputDir, _outputDir, _stagingDir, _dbConnStr);

        Assert.Equal(0, summary.QueuedCount);
        Assert.Equal(1, summary.QuarantinedCount);
        Assert.Empty(queue.GetPendingEmails());
        Assert.Contains(RetryEngine.GetDeadLetters(_dbConnStr), d => d.ErrorCode == "PASSWORD-MISSING");
    }

    [Fact]
    public async Task FolderMonitor_ArchiveByProfile_CleanFilenames_AndKeepsInputClean()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        var queue = new QueueEngine(_dbConnStr);
        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        string batch1 = CreateTextPdf(
            Path.Combine(_inputDir, "REPORT.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-1|FILENAME:INV-1|InvoiceNum:INV-1|CompanyName:Acme|@@ENDHIPO@@");

        await monitor.ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: true);
        Assert.Equal(1, transport.CallCount);
        Assert.False(File.Exists(batch1));
        Assert.Empty(Directory.GetDirectories(_inputDir)); // No subfolders inside Input

        // Second cycle must NOT re-ingest anything
        await monitor.ProcessCycleAsync(DateTime.UtcNow.AddSeconds(10), skipLicenseCheck: true);
        Assert.Equal(1, transport.CallCount);

        // Drop another PDF with the EXACT SAME filename "REPORT.pdf" -> both raw references preserved!
        CreateTextPdf(
            Path.Combine(_inputDir, "REPORT.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-2|FILENAME:INV-2|InvoiceNum:INV-2|CompanyName:Acme|@@ENDHIPO@@");

        await monitor.ProcessCycleAsync(DateTime.UtcNow.AddSeconds(20), skipLicenseCheck: true);
        Assert.Equal(2, transport.CallCount);

        var rawBatchFiles = Directory.GetFiles(Path.Combine(_outputDir, "Processed_Batches"), "*.pdf", SearchOption.AllDirectories);
        Assert.Equal(2, rawBatchFiles.Length);

        // Archived split PDFs live under Output\Archive\<ProfileId>\YYYY-MM-DD\ with clean filenames (no GUID suffix)
        var archivedFiles = Directory.GetFiles(Path.Combine(_outputDir, "Archive", "ML01-INV-FRA"), "*.pdf", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .OrderBy(n => n)
            .ToList();
        Assert.Equal(new[] { "INV-1.pdf", "INV-2.pdf" }, archivedFiles);
    }

    [Fact]
    public async Task FolderMonitor_ProcessesOnePdfCompletelyBeforeStartingNextPdf_StrictFifo()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        string pdf1 = CreateTextPdf(
            Path.Combine(_inputDir, "01_first.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-FIRST|FILENAME:INV-FIRST|InvoiceNum:INV-FIRST|CompanyName:Acme|@@ENDHIPO@@");
        string pdf2 = CreateTextPdf(
            Path.Combine(_inputDir, "02_second.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-SECOND|FILENAME:INV-SECOND|InvoiceNum:INV-SECOND|CompanyName:Acme|@@ENDHIPO@@");

        // Set explicit creation/write timestamps to guarantee deterministic FIFO ordering
        File.SetCreationTimeUtc(pdf1, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(pdf1, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc));
        File.SetCreationTimeUtc(pdf2, new DateTime(2026, 12, 3, 9, 1, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(pdf2, new DateTime(2026, 12, 3, 9, 1, 0, DateTimeKind.Utc));

        bool pdf2WasStillWaitingDuringPdf1Dispatch = false;
        var sentSubjects = new List<string>();

        var transport = new FakeSmtpTransport
        {
            Handler = (_, msg, call) =>
            {
                sentSubjects.Add(msg.Subject);
                if (call == 1)
                {
                    // While PDF #1 is being emailed, PDF #2 MUST still be untouched in InputFolder!
                    pdf2WasStillWaitingDuringPdf1Dispatch = File.Exists(pdf2) && !File.Exists(pdf1);
                }
                return Task.FromResult("250 OK");
            }
        };

        var queue = new QueueEngine(_dbConnStr);
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        await monitor.ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: true);

        Assert.Equal(2, transport.CallCount);
        Assert.True(pdf2WasStillWaitingDuringPdf1Dispatch);
        Assert.Equal("Invoice INV-FIRST - Acme", sentSubjects[0]);
        Assert.Equal("Invoice INV-SECOND - Acme", sentSubjects[1]);
    }

    [Fact]
    public async Task FolderMonitor_CreatesSeparateArchiveFolderPerProfile_IncludingNewlyAddedProfiles()
    {
        var profiles = new List<RptProfile>
        {
            CreateProfile("ML01-RCP", subject: "Receipt {ReceiptNo} - {CustomerName}", html: "<p>Receipt {ReceiptNo} for {CustomerName}</p>"),
            CreateProfile("ML01-INV-FRA")
        };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        var queue = new QueueEngine(_dbConnStr);
        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        CreateTextPdf(
            Path.Combine(_inputDir, "rcp.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:a@acme.com|TYPE:ML01-RCP|GROUP:RCP-1|FILENAME:RCP-1|ReceiptNo:RCP-1|CustomerName:Acme|@@ENDHIPO@@");

        await monitor.ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: true);

        Assert.True(Directory.Exists(Path.Combine(_outputDir, "Archive", "ML01-RCP")));
        Assert.True(Directory.Exists(Path.Combine(_outputDir, "Archive", "ML01-INV-FRA")));
        Assert.Single(Directory.GetFiles(Path.Combine(_outputDir, "Archive", "ML01-RCP"), "RCP-1.pdf", SearchOption.AllDirectories));

        // Add a brand new profile -> next cycle auto-creates Output\Archive\LS01-INV-ENG\
        profiles.Add(CreateProfile("LS01-INV-ENG", fromAddress: "accounts@lasentinelle.mu", fromName: "La Sentinelle Ltd"));
        pm.SaveProfiles(profiles);

        await monitor.ProcessCycleAsync(DateTime.UtcNow.AddSeconds(10), skipLicenseCheck: true);
        Assert.True(Directory.Exists(Path.Combine(_outputDir, "Archive", "LS01-INV-ENG")));
    }

    [Fact]
    public async Task FolderMonitor_BoundedRetry_StopsPermanentlyAfterMax3Retries()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        var queue = new QueueEngine(_dbConnStr);
        var transport = new FakeSmtpTransport
        {
            // Transient soft bounce (451) — retryable up to 3 times, does not open host circuit breaker
            Handler = (_, _, _) => throw new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, (SmtpStatusCode)451, "Try again later")
        };
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        CreateTextPdf(
            Path.Combine(_inputDir, "transient.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-9|FILENAME:INV-9|InvoiceNum:INV-9|CompanyName:Acme|@@ENDHIPO@@");

        DateTime t0 = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

        // Initial attempt -> Retry 1/3 scheduled at T+1m
        await monitor.ProcessCycleAsync(t0, skipLicenseCheck: true);
        Assert.Equal(1, transport.CallCount);
        Assert.Single(queue.GetPendingEmails());
        Assert.Equal(1, queue.GetPendingEmails()[0].RetryCount);

        // Before backoff elapses (T+30s) -> must NOT retry yet
        await monitor.ProcessCycleAsync(t0.AddSeconds(30), skipLicenseCheck: true);
        Assert.Equal(1, transport.CallCount);

        // At T+1m -> Retry 1 fires -> Retry 2/3 scheduled at T+6m
        await monitor.ProcessCycleAsync(t0.AddMinutes(1), skipLicenseCheck: true);
        Assert.Equal(2, transport.CallCount);
        Assert.Equal(2, queue.GetPendingEmails()[0].RetryCount);

        // At T+6m -> Retry 2 fires -> Retry 3/3 scheduled at T+21m
        await monitor.ProcessCycleAsync(t0.AddMinutes(6), skipLicenseCheck: true);
        Assert.Equal(3, transport.CallCount);
        Assert.Equal(3, queue.GetPendingEmails()[0].RetryCount);

        // At T+21m -> Retry 3 fails -> Max retries exhausted -> PERMANENT DEAD_LETTER!
        await monitor.ProcessCycleAsync(t0.AddMinutes(21), skipLicenseCheck: true);
        Assert.Equal(4, transport.CallCount); // 1 initial + 3 retries = 4 total attempts
        Assert.Empty(queue.GetPendingEmails());

        var deadLetters = RetryEngine.GetDeadLetters(_dbConnStr);
        Assert.Single(deadLetters);
        Assert.Equal("RETRY-EXHAUSTED", deadLetters[0].ErrorCode);
        Assert.True(deadLetters[0].IsPermanent);

        // Hours later -> ZERO further attempts (never loops forever!)
        await monitor.ProcessCycleAsync(t0.AddHours(5), skipLicenseCheck: true);
        Assert.Equal(4, transport.CallCount);
    }

    [Fact]
    public async Task FolderMonitor_PermanentSmtp550_ZeroRetries_AndAuth535TripsCircuitBreaker()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        var queue = new QueueEngine(_dbConnStr);
        var transport = new FakeSmtpTransport
        {
            Handler = (_, _, call) => call == 1
                ? throw new SmtpCommandException(SmtpErrorCode.RecipientNotAccepted, (SmtpStatusCode)550, "User unknown")
                : throw new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, (SmtpStatusCode)535, "Auth failed")
        };
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        DateTime t0 = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

        // 1. 550 Hard Bounce -> 0 retries, immediate dead-letter
        CreateTextPdf(
            Path.Combine(_inputDir, "bounce550.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:missing@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-550|FILENAME:INV-550|InvoiceNum:INV-550|CompanyName:Acme|@@ENDHIPO@@");
        await monitor.ProcessCycleAsync(t0, skipLicenseCheck: true);

        Assert.Equal(1, transport.CallCount);
        Assert.Empty(queue.GetPendingEmails());
        Assert.Contains(RetryEngine.GetDeadLetters(_dbConnStr), d => d.ErrorCode == "SMTP-550");

        // 2. 535 Auth Failed -> 0 retries + trips host circuit breaker for 5 min
        CreateTextPdf(
            Path.Combine(_inputDir, "auth535.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:ok@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-535|FILENAME:INV-535|InvoiceNum:INV-535|CompanyName:Acme|@@ENDHIPO@@");
        await monitor.ProcessCycleAsync(t0.AddSeconds(10), skipLicenseCheck: true);

        Assert.Equal(2, transport.CallCount);
        Assert.True(monitor.IsCircuitOpen("10.218.10.21:25", t0.AddMinutes(1)));
        Assert.False(monitor.IsCircuitOpen("10.218.10.21:25", t0.AddMinutes(6)));
    }

    [Fact]
    public async Task FolderMonitor_CrashRecovery_MovesStuckSendingRecordToNeedsReviewWithoutResending()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        var queue = new QueueEngine(_dbConnStr);
        string stagedPdf = CreateTextPdf(Path.Combine(_stagingDir, "stuck_12345678.pdf"), "Stuck Doc");
        queue.AddPendingEmail(stagedPdf, "ML01-INV-FRA", "client@acme.com", "INV-99", "Acme",
            new Dictionary<string, string> { ["InvoiceNum"] = "INV-99" }, siteCode: "ML01");
        var rec = queue.GetPendingEmails().Single();
        queue.MarkSending(new[] { rec.Id }); // Simulate crash mid-SMTP call

        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        await monitor.ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: true);

        Assert.Equal(0, transport.CallCount); // MUST NOT auto-resend!
        Assert.Empty(queue.GetPendingEmails());
        Assert.Contains(RetryEngine.GetDeadLetters(_dbConnStr), d => d.ErrorCode == "CRASH-UNCERTAIN");

        var reviewFiles = Directory.GetFiles(Path.Combine(_outputDir, "Failed", "NeedsReview"), "*.pdf", SearchOption.AllDirectories);
        Assert.Single(reviewFiles);
    }

    [Fact]
    public async Task FolderMonitor_CorruptPdfAndCorruptProfilesJson_FailClosedSafely()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var pm = new ProfileManager(_profilesPath);
        pm.SaveProfiles(profiles);

        var queue = new QueueEngine(_dbConnStr);
        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);
        var monitor = new FolderMonitor(_inputDir, _outputDir, profiles, queue, sender, pm, _stagingDir, _dbConnStr, useExternalState: false);

        // 1. Corrupt non-PDF file -> quarantined to <OutputFolder>\Failed\Corrupt\ (Input stays clean)
        string corruptPath = Path.Combine(_inputDir, "corrupt.pdf");
        File.WriteAllText(corruptPath, "NOT A PDF FILE");

        await monitor.ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: true);
        Assert.False(File.Exists(corruptPath));
        Assert.Equal(0, transport.CallCount);
        var corruptFiles = Directory.GetFiles(Path.Combine(_outputDir, "Failed", "Corrupt"), "*.pdf", SearchOption.AllDirectories);
        Assert.Single(corruptFiles);

        // 2. Corrupt profiles.json -> pauses cycle without falling back to stale in-memory profiles
        File.WriteAllText(_profilesPath, "{ invalid json");
        string validBatch = CreateTextPdf(
            Path.Combine(_inputDir, "waiting.pdf"),
            "@@HIPO@@|SITE:ML01|EMAIL:client@acme.com|TYPE:ML01-INV-FRA|GROUP:INV-1|FILENAME:INV-1|InvoiceNum:INV-1|CompanyName:Acme|@@ENDHIPO@@");

        await monitor.ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: true);
        Assert.True(File.Exists(validBatch)); // Untouched while config is corrupt
        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task EmailSender_DryRunAndTestRedirectModes_EnforceSafeTesting()
    {
        var profiles = new List<RptProfile>
        {
            CreateProfile("ML01-INV-FRA", cc: "finance@mediatiz.mu", bcc: "audit@mediatiz.mu")
        };
        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);

        string stagedPdf = CreateTextPdf(Path.Combine(_stagingDir, "INV-5_12345678.pdf"), "Invoice 5");
        var rec = new PendingEmail
        {
            Id = 1,
            FilePath = stagedPdf,
            SiteCode = "ML01",
            ProfileId = "ML01-INV-FRA",
            EmailAddress = "real-customer@external.com",
            DocumentNumber = "INV-5",
            CompanyName = "External Client",
            MetadataJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["InvoiceNum"] = "INV-5" })
        };

        // 1. DRY_RUN sends zero SMTP messages
        var dryRes = await sender.SendGroupAsync(new List<PendingEmail> { rec }, DispatchMode.DryRun);
        Assert.True(dryRes.Success);
        Assert.True(dryRes.IsDryRun);
        Assert.Equal(0, transport.CallCount);

        // 2. TEST_REDIRECT rewrites To, strips CC/BCC, and prefixes subject
        var redirRes = await sender.SendGroupAsync(new List<PendingEmail> { rec }, DispatchMode.TestRedirect, "qa-tester@mediatiz.mu");
        Assert.True(redirRes.Success);
        Assert.Equal(1, transport.CallCount);

        var sent = transport.SentMessages[0].Message;
        Assert.Single(sent.To);
        Assert.Equal("qa-tester@mediatiz.mu", ((MailboxAddress)sent.To[0]).Address);
        Assert.Empty(sent.Cc);
        Assert.Empty(sent.Bcc);
        Assert.StartsWith("[TEST | Orig To: real-customer@external.com]", sent.Subject);
        Assert.Equal("accounts@mediatiz.mu", sent.Sender.Address);
    }

    [Fact]
    public async Task EmailSender_MissingAttachment_RefusesToSend()
    {
        var profiles = new List<RptProfile> { CreateProfile("ML01-INV-FRA") };
        var transport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, transport);

        var rec = new PendingEmail
        {
            Id = 1,
            FilePath = Path.Combine(_stagingDir, "does_not_exist.pdf"),
            SiteCode = "ML01",
            ProfileId = "ML01-INV-FRA",
            EmailAddress = "client@acme.com",
            DocumentNumber = "INV-404",
            CompanyName = "Acme",
            MetadataJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["InvoiceNum"] = "INV-404" })
        };

        var result = await sender.SendGroupAsync(new List<PendingEmail> { rec });
        Assert.False(result.Success);
        Assert.Equal("ATTACHMENT-MISSING", result.ErrorCode);
        Assert.Equal(FailureDisposition.Permanent, result.Disposition);
        Assert.Equal(0, transport.CallCount);
    }
}
