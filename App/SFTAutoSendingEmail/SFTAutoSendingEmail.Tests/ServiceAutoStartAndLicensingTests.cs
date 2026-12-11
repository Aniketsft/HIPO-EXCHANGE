using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AutoEmailer;

namespace SFTAutoSendingEmail.Tests;

public class ServiceAutoStartAndLicensingTests : IDisposable
{
    private readonly string _rootDir;

    public ServiceAutoStartAndLicensingTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"hipo_svc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDir);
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

    [Theory]
    // Server reboot with persisted START + valid license -> automatically starts FolderMonitor
    [InlineData(true, true, true, "START", false, WorkerTickAction.StartMonitor)]
    // Server reboot with persisted STOP + valid license -> stays in standby, never monitors
    [InlineData(true, true, true, "STOP", false, WorkerTickAction.StopMonitorAndStandby)]
    // Server reboot with persisted START + INVALID license -> BLOCKED in locked standby (zero bypass)
    [InlineData(true, true, false, "START", false, WorkerTickAction.LockLicenseInvalidStandby)]
    // Detached worker with START + INVALID license -> exits immediately
    [InlineData(false, true, false, "START", false, WorkerTickAction.LockLicenseInvalidAndExit)]
    // License expires while monitor is actively running -> immediately stops & locks standby
    [InlineData(true, false, false, "START", true, WorkerTickAction.LockLicenseInvalidStandby)]
    // Already running with START + valid license -> keeps running
    [InlineData(true, false, true, "START", true, WorkerTickAction.KeepRunning)]
    // Stale KILL left in DB before reboot -> Windows Service normalizes to STOP instead of self-killing
    [InlineData(true, true, true, "KILL", false, WorkerTickAction.NormalizeKillToStopAndStandby)]
    // Detached worker receiving KILL -> exits cleanly
    [InlineData(false, false, true, "KILL", true, WorkerTickAction.ExitOnKill)]
    // Detached worker receiving STOP -> stops monitor and exits cleanly
    [InlineData(false, false, true, "STOP", true, WorkerTickAction.StopMonitorAndExit)]
    // Blank/corrupt command fails closed to standby (never auto-starts)
    [InlineData(true, true, true, "", false, WorkerTickAction.StopMonitorAndStandby)]
    public void ServiceStartupPolicy_EvaluatesAllRebootAndLicenseScenariosCorrectly(
        bool isWindowsService,
        bool isFirstTick,
        bool isLicenseValid,
        string engineCommand,
        bool isMonitorRunning,
        WorkerTickAction expected)
    {
        var actual = ServiceStartupPolicy.Evaluate(
            isWindowsService,
            isFirstTick,
            isLicenseValid,
            engineCommand,
            isMonitorRunning);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void LicenseValidator_EnforcesPrematureIssuedAt_ValidWindow_AndExpiry()
    {
        using var rsa = RSA.Create(2048);
        string pubPem = rsa.ExportRSAPublicKeyPem();

        string payloadJson = JsonSerializer.Serialize(new
        {
            tenantId = "test-tenant-01",
            planCode = "Enterprise",
            maxUsers = 25,
            maxCompanies = 5,
            issuedAt = "2026-10-01T00:00:00Z",
            expiryDate = "2027-10-01T00:00:00Z"
        });

        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
        byte[] sigBytes = rsa.SignData(payloadBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        string token = $"{Convert.ToBase64String(payloadBytes)}.{Convert.ToBase64String(sigBytes)}";

        // 1. Backdated clock before issuedAt -> Premature (rejected!)
        var premature = LicenseValidator.ValidateTokenString(token, pubPem, new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.False(premature.IsValid);
        Assert.Equal(LicenseState.Premature, premature.State);

        // 2. Clock inside valid [issuedAt, expiryDate] window -> Valid
        var valid = LicenseValidator.ValidateTokenString(token, pubPem, new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc));
        Assert.True(valid.IsValid);
        Assert.Equal(LicenseState.Valid, valid.State);

        // 3. Clock after expiryDate -> Expired (rejected!)
        var expired = LicenseValidator.ValidateTokenString(token, pubPem, new DateTime(2027, 10, 2, 0, 0, 0, DateTimeKind.Utc));
        Assert.False(expired.IsValid);
        Assert.Equal(LicenseState.Expired, expired.State);
    }

    [Fact]
    public void ClockRollbackMirror_DetectsRollback_EvenIfSqliteDatabaseIsDeleted()
    {
        string dbPath = Path.Combine(_rootDir, "clock_test.db");
        string connStr = $"Data Source={dbPath};Pooling=False;";
        string mirrorPath = Path.Combine(_rootDir, ".hipo_clock.audit");
        DatabaseManager.InitializeSchema(connStr);

        var tVerified = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
        SystemStateManager.RecordLicenseVerifiedTime(tVerified, connStr, mirrorPath);

        Assert.True(File.Exists(mirrorPath));

        // Normal forward time passes
        Assert.False(SystemStateManager.IsClockRollbackDetected(
            out _,
            utcNowOverride: tVerified.AddHours(1),
            customConnectionString: connStr,
            customMirrorPath: mirrorPath));

        // Simulate attacker wiping hipodoc.db and rolling clock back 10 days
        File.Delete(dbPath);
        DatabaseManager.InitializeSchema(connStr); // fresh empty LicenseAudit table

        bool rollbackDetected = SystemStateManager.IsClockRollbackDetected(
            out string msg,
            utcNowOverride: tVerified.AddDays(-10),
            customConnectionString: connStr,
            customMirrorPath: mirrorPath);

        Assert.True(rollbackDetected);
        Assert.Contains("clock anomaly", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppPaths_ResolvesProgramDataForProgramFiles_AndBaseDirectoryForPortable()
    {
        string pf = @"C:\Program Files";
        string pf86 = @"C:\Program Files (x86)";
        string progData = @"C:\ProgramData";

        // Installed under Program Files -> ProgramData\HIPO\HIPODocs
        string installedDir = AppPaths.ResolveDataDirectory(@"C:\Program Files\HIPO\HIPO Docs\", null, progData, pf, pf86);
        Assert.Equal(@"C:\ProgramData\HIPO\HIPODocs", installedDir);

        // Installed under Program Files (x86) -> ProgramData\HIPO\HIPODocs
        string installedX86 = AppPaths.ResolveDataDirectory(@"C:\Program Files (x86)\HIPO\HIPO Docs", null, progData, pf, pf86);
        Assert.Equal(@"C:\ProgramData\HIPO\HIPODocs", installedX86);

        // Portable deployment outside Program Files -> stays next to EXE (backward compatible)
        string portable = AppPaths.ResolveDataDirectory(@"D:\HIPO_DOCS\dist\", null, progData, pf, pf86);
        Assert.Equal(@"D:\HIPO_DOCS\dist\", portable);

        // Explicit environment override wins over everything
        string envDir = Path.Combine(_rootDir, "custom_data");
        string overridden = AppPaths.ResolveDataDirectory(@"C:\Program Files\HIPO\HIPO Docs\", envDir, progData, pf, pf86);
        Assert.Equal(Path.GetFullPath(envDir), overridden);
    }

    [Fact]
    public async Task SimulatedServerRestart_PersistedStartResumesAndRecoversSending_PersistedStopStaysIdle()
    {
        string inputDir = Path.Combine(_rootDir, "Input");
        string outputDir = Path.Combine(_rootDir, "Output");
        string stagingDir = Path.Combine(_rootDir, "Staging");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(stagingDir);

        string dbPath = Path.Combine(_rootDir, "reboot_test.db");
        string connStr = $"Data Source={dbPath};Pooling=False;";
        DatabaseManager.InitializeSchema(connStr);

        // Simulate a record left in SENDING right when the server lost power
        string stuckPdf = Path.Combine(stagingDir, "INV-777_a1b2c3d4.pdf");
        File.WriteAllBytes(stuckPdf, Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n"));

        var queue = new QueueEngine(connStr);
        queue.AddPendingEmail(stuckPdf, "ML01-INV", "cust@acme.com", "INV-777", "Acme", null, siteCode: "ML01", batchId: "b1");
        var pending = queue.GetPendingEmails();
        queue.MarkSending(new[] { pending[0].Id });

        // Case 1: Persisted command was STOP -> policy must NOT start FolderMonitor
        var stopAction = ServiceStartupPolicy.Evaluate(
            isWindowsService: true, isFirstTick: true, isLicenseValid: true, engineCommand: "STOP", isMonitorRunning: false);
        Assert.Equal(WorkerTickAction.StopMonitorAndStandby, stopAction);

        // Case 2: Persisted command was START + valid license -> policy starts FolderMonitor,
        // which immediately quarantines the interrupted SENDING row to NeedsReview (no duplicate email sent!)
        var startAction = ServiceStartupPolicy.Evaluate(
            isWindowsService: true, isFirstTick: true, isLicenseValid: true, engineCommand: "START", isMonitorRunning: false);
        Assert.Equal(WorkerTickAction.StartMonitor, startAction);

        var profilesPath = Path.Combine(_rootDir, "profiles.json");
        var fakeTransport = new FakeSmtpTransport();
        var profiles = new List<RptProfile>
        {
            new()
            {
                Id = "ML01-INV",
                SubjectTemplate = "Invoice {DocumentNumber}",
                HtmlTemplate = "<p>{DocumentNumber}</p>",
                SmtpConfig = new SmtpConfig { Host = "127.0.0.1", Port = 25, FromName = "HIPO", FromAddress = "hipo@acme.com" }
            }
        };
        new ProfileManager(profilesPath).SaveProfiles(profiles);

        var monitor = new FolderMonitor(
            inputDir,
            outputDir,
            profiles,
            queueEngine: queue,
            emailSender: new EmailSender(profiles, fakeTransport),
            profileManager: new ProfileManager(profilesPath),
            stagingFolderOverride: stagingDir,
            deadLetterConnectionString: connStr,
            useExternalState: false);

        monitor.Start();
        await monitor.StopGracefullyAsync(TimeSpan.FromSeconds(2));

        // Zero duplicate sends; stuck SENDING row quarantined to NeedsReview and cleared from PendingEmails
        Assert.Equal(0, fakeTransport.CallCount);
        Assert.Empty(queue.GetPendingEmails());
        string needsReviewDir = Path.Combine(outputDir, "Failed", "NeedsReview", "ML01-INV", DateTime.Now.ToString("yyyy-MM-dd"));
        Assert.True(File.Exists(Path.Combine(needsReviewDir, "INV-777.pdf")));
    }
}
