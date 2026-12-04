using System.Net.Security;
using System.Text.Json;
using AutoEmailer;

namespace SFTAutoSendingEmail.Tests;

public class SmtpCertValidatorTests
{
    private static readonly string[] Chain = { "AA:BB:CC", "11-22-33" };

    [Fact]
    public void System_Rejects_ChainErrors()
    {
        Assert.False(SmtpCertValidator.IsTrusted(CertTrustMode.System, "", SslPolicyErrors.RemoteCertificateChainErrors, Chain));
    }

    [Fact]
    public void System_Accepts_NoErrors()
    {
        Assert.True(SmtpCertValidator.IsTrusted(CertTrustMode.System, "", SslPolicyErrors.None, Chain));
    }

    [Fact]
    public void Pinned_Accepts_MatchingThumbprint_ChainErrorsIgnored()
    {
        Assert.True(SmtpCertValidator.IsTrusted(CertTrustMode.Pinned, "aa bb cc", SslPolicyErrors.RemoteCertificateChainErrors, Chain));
    }

    [Fact]
    public void Pinned_Rejects_DifferentThumbprint()
    {
        Assert.False(SmtpCertValidator.IsTrusted(CertTrustMode.Pinned, "DEADBEEF", SslPolicyErrors.None, Chain));
    }

    [Fact]
    public void Pinned_Rejects_EmptyPin()
    {
        Assert.False(SmtpCertValidator.IsTrusted(CertTrustMode.Pinned, "", SslPolicyErrors.None, Chain));
    }

    [Fact]
    public void AllowUntrusted_AcceptsAnything()
    {
        Assert.True(SmtpCertValidator.IsTrusted(CertTrustMode.AllowUntrusted, "", SslPolicyErrors.RemoteCertificateNameMismatch, Chain));
    }

    [Theory]
    [InlineData("aa:bb:cc", "AABBCC")]
    [InlineData(" aa-bb cc ", "AABBCC")]
    [InlineData(null, "")]
    public void Thumbprint_Normalizes(string? input, string expected)
    {
        Assert.Equal(expected, SmtpCertValidator.NormalizeThumbprint(input));
    }

    [Fact]
    public void OldConfigJson_DefaultsToSystem()
    {
        var cfg = JsonSerializer.Deserialize<SmtpConfig>("{\"Host\":\"h\",\"Port\":587,\"UseSsl\":true}")!;
        Assert.Equal(CertTrustMode.System, cfg.CertTrustMode);
        Assert.Equal("", cfg.PinnedThumbprint);
    }
}

public class LicenseValidatorTests
{
    private const string GenuineToken =
        "eyJ0ZW5hbnRJZCI6IjQ3MWQ5YzhlLTM2OGYtNDMzMy1iMWY3LTQzOTY3ZjEwZjZmMyIsInBsYW5Db2RlIjoiQmFzaWMiLCJtYXhVc2VycyI6MTAsIm1heENvbXBhbmllcyI6MSwiZXhwaXJ5RGF0ZSI6IjIwMjctMTAtMDZUMDA6MDA6MDBaIiwiaXNzdWVkQXQiOiIyMDI2LTEwLTA2VDA1OjM1OjM4WiJ9.GYMPJ3dI4Bpd/KqN3oyc+o0zSINIQT63aYYegQDlUjgbQtrcJ9C7gcIBiXejLC8LIPRZUFIyEtJiSWjgRJQr7zwXSC7do8snZ8GSFzUUZ4wcVRHRP71zguBq3OGqD+RAHJni2ebRcI6a0+NXx6gSVmKZxJHUmBENB2ceTgyeJ/kCuO289g+IYELvgkI/O2QIU1S86VdJc2oe7dBcY74YgyR9yZKLTCvhoIH29sNAIAwj5clVmGAdY7xxcmwKDzqbic6ru4/98fynwL/QRoXVU/Lh1GKU9fCL8u/FfB5Y9njj6jkKY8gsjbAqvWgBbzXr2LFOGmZD5l0HXcNYiAh7XA==";

    [Fact]
    public void EmbeddedKey_Validates_GenuineToken()
    {
        var result = LicenseValidator.ValidateTokenString(GenuineToken);

        Assert.True(result.IsValid);
        Assert.Equal(LicenseState.Valid, result.State);
        Assert.NotNull(result.Details);
        Assert.Equal("Basic", result.Details!.PlanCode);
        Assert.Equal("471d9c8e-368f-4333-b1f7-43967f10f6f3", result.Details.TenantId);
        Assert.Equal(10, result.Details.MaxUsers);
        Assert.True(result.Details.DaysRemaining > 0);
    }

    [Fact]
    public void CorruptedToken_FailsValidation()
    {
        string corrupted = GenuineToken.Substring(0, GenuineToken.Length - 10) + "XXXXXXXXXX";
        var result = LicenseValidator.ValidateTokenString(corrupted);

        Assert.False(result.IsValid);
        Assert.Equal(LicenseState.Corrupted, result.State);
    }

    [Fact]
    public void EmptyToken_Returns_MissingState()
    {
        var result = LicenseValidator.ValidateTokenString("");
        Assert.False(result.IsValid);
        Assert.Equal(LicenseState.Missing, result.State);
    }

    [Fact]
    public void TamperedPayload_RejectedBySignature()
    {
        // Change "Basic" to "Enterprise" without signing
        string tamperedPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("{\"tenantId\":\"fake\",\"planCode\":\"Enterprise\",\"expiryDate\":\"2030-01-01\"}"));
        string signature = GenuineToken.Split('.')[1];
        string tamperedToken = $"{tamperedPayload}.{signature}";

        var result = LicenseValidator.ValidateTokenString(tamperedToken);
        Assert.False(result.IsValid);
        Assert.Equal(LicenseState.Corrupted, result.State);
    }
}

public class SubjectFormatterTests
{
    [Fact]
    public void Format_Replaces_DocumentNumber_And_CompanyName_From_Metadata()
    {
        var profile = new RptProfile
        {
            Id = "INV",
            SubjectTemplate = "[{CompanyName}] Invoice #{DocumentNumber} for {CustomerEmail}"
        };

        var email = new PendingEmail
        {
            DocumentNumber = "INV-2024-001",
            CompanyName = "Acme Corp",
            EmailAddress = "client@acme.com"
        };

        string subject = SubjectFormatter.Format(profile, "client@acme.com", new[] { "INV-2024-001.pdf" }, new[] { email });

        Assert.Equal("[Acme Corp] Invoice #INV-2024-001 for client@acme.com", subject);
    }

    [Fact]
    public void Format_Throws_When_CompanyName_Missing_ZeroFallback()
    {
        var profile = new RptProfile
        {
            Id = "ML01-SOA",
            SubjectTemplate = "Statement from {CompanyName} - Doc: {DocumentNumber}",
            HtmlTemplate = "<p>Body</p>",
            SmtpConfig = new SmtpConfig { FromName = "Mediatiz Ltd" }
        };

        var email = new PendingEmail
        {
            DocumentNumber = "SOA-883",
            EmailAddress = "accounts@client.com"
        };

        var ex = Assert.Throws<TemplateValidationException>(() =>
            SubjectFormatter.Format(profile, "accounts@client.com", new[] { "SOA-883.pdf" }, new[] { email }));

        Assert.Equal("UNRESOLVED-TOKEN", ex.ErrorCode);
    }

    [Fact]
    public void Format_Cleans_Guid_From_Staged_FileName()
    {
        var profile = new RptProfile
        {
            Id = "INV",
            SubjectTemplate = "Invoice #{DocumentNumber}"
        };

        // File generated with GUID suffix, no pending email metadata explicitly set
        string filePath = @"C:\Staging\INV-9901_3fa8b1c2.pdf";
        string subject = SubjectFormatter.Format(profile, "billing@customer.com", new[] { filePath });

        Assert.Equal("Invoice #INV-9901", subject);
    }

    [Fact]
    public void FormatBody_Replaces_Custom_Dynamic_Tags_And_Company()
    {
        var profile = new RptProfile
        {
            Id = "INV",
            HtmlTemplate = "<h2>{CompanyName}</h2><p>Invoice {DocumentNumber} for {CustomerEmail}. Due: {DUE_DATE}. Amount: {TOTAL}</p>"
        };

        var email = new PendingEmail
        {
            DocumentNumber = "INV-550",
            CompanyName = "Wayne Enterprises",
            EmailAddress = "bruce@wayne.com"
        };
        email.MetadataJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            { "DUE_DATE", "2026-11-15" },
            { "TOTAL", "$15,000.00" }
        });

        string body = SubjectFormatter.FormatBody(profile, "bruce@wayne.com", new[] { "INV-550.pdf" }, new[] { email });

        Assert.Equal("<h2>Wayne Enterprises</h2><p>Invoice INV-550 for bruce@wayne.com. Due: 2026-11-15. Amount: $15,000.00</p>", body);
    }

    [Fact]
    public void Format_Aggregates_Multiple_Distinct_DocumentNumbers()
    {
        var profile = new RptProfile
        {
            Id = "INV",
            SubjectTemplate = "Invoices: {DocumentNumber} ({DocCount} files)"
        };

        var emails = new[]
        {
            new PendingEmail { DocumentNumber = "INV-001" },
            new PendingEmail { DocumentNumber = "INV-002" }
        };

        string subject = SubjectFormatter.Format(profile, "billing@client.com", new[] { "INV-001.pdf", "INV-002.pdf" }, emails);

        Assert.Equal("Invoices: INV-001, INV-002 (2 files)", subject);
    }

    [Fact]
    public void Format_Sanitizes_Newlines_And_Clamps_Length()
    {
        var profile = new RptProfile
        {
            Id = "INV",
            SubjectTemplate = "Invoice\r\n{DocumentNumber}\nDetails"
        };

        var email = new PendingEmail { DocumentNumber = "INV-100" };
        string subject = SubjectFormatter.Format(profile, "test@test.com", new[] { "test.pdf" }, new[] { email });

        Assert.DoesNotContain("\r", subject);
        Assert.DoesNotContain("\n", subject);
        Assert.Equal("Invoice  INV-100 Details", subject);
    }

    [Fact]
    public void Format_Resolves_Aliases_And_Metadata_Fallbacks()
    {
        var profile = new RptProfile
        {
            Id = "INV",
            SubjectTemplate = "{CUSTOMER_NAME} - Invoice #{INVOICE_NO}",
            HtmlTemplate = "<p>Dear {ClientName}, invoice {DocNumber} due {DueDate}.</p>"
        };

        var email = new PendingEmail
        {
            DocumentNumber = "",
            EmailAddress = "test@corp.com"
        };
        email.MetadataJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            { "INVOICE_NO", "INV-8899" },
            { "CUSTOMER_NAME", "Apex Global" },
            { "DUE_DATE", "2026-12-01" }
        });

        string subject = SubjectFormatter.Format(profile, "test@corp.com", new[] { "INV-8899.pdf" }, new[] { email });
        string body = SubjectFormatter.FormatBody(profile, "test@corp.com", new[] { "INV-8899.pdf" }, new[] { email });

        Assert.Equal("Apex Global - Invoice #INV-8899", subject);
        Assert.Equal("<p>Dear Apex Global, invoice INV-8899 due 2026-12-01.</p>", body);
    }
}

public class QueueEngineTests
{
    [Fact]
    public void QueueEngine_Persists_And_Retrieves_Metadata()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"test_queue_{Guid.NewGuid():N}.db");
        try
        {
            var queue = new QueueEngine($"Data Source={dbPath}");
            var meta = new Dictionary<string, string>
            {
                { "BALANCE", "$500.00" },
                { "PO_NUM", "PO-99" }
            };

            queue.AddPendingEmail("test.pdf", "PO", "vendor@corp.com", "PO-99", "Acme Industrial", meta);

            var pending = queue.GetPendingEmails();
            Assert.Single(pending);

            var record = pending[0];
            Assert.Equal("test.pdf", record.FilePath);
            Assert.Equal("PO", record.ProfileId);
            Assert.Equal("vendor@corp.com", record.EmailAddress);
            Assert.Equal("PO-99", record.DocumentNumber);
            Assert.Equal("Acme Industrial", record.CompanyName);

            var retrievedMeta = record.GetMetadata();
            Assert.Equal("$500.00", retrievedMeta["BALANCE"]);
            Assert.Equal("PO-99", retrievedMeta["PO_NUM"]);

            queue.RemoveRecord(record.Id);
            Assert.Empty(queue.GetPendingEmails());
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                try { File.Delete(dbPath); } catch { }
            }
        }
    }
}
