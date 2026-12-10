using System.Text.Json;
using AutoEmailer;

namespace SFTAutoSendingEmail.Tests;

public class SecretProtectorTests
{
    [Fact]
    public void Protect_And_Unprotect_RoundTrips_Secret()
    {
        const string secret = "My$up3rS3cr3t!P@ssword_2026";
        string protectedVal = SecretProtector.Protect(secret);

        Assert.True(SecretProtector.IsProtected(protectedVal));
        Assert.StartsWith(SecretProtector.ProtectedPrefix, protectedVal);
        Assert.NotEqual(secret, protectedVal);
        Assert.DoesNotContain(secret, protectedVal);

        string recovered = SecretProtector.Unprotect(protectedVal);
        Assert.Equal(secret, recovered);
    }

    [Fact]
    public void Protect_IsIdempotent_DoesNotDoubleEncrypt()
    {
        string once = SecretProtector.Protect("oauth-client-secret-value");
        string twice = SecretProtector.Protect(once);

        Assert.Equal(once, twice);
        Assert.Equal("oauth-client-secret-value", SecretProtector.Unprotect(twice));
    }

    [Fact]
    public void Unprotect_LegacyPlaintext_PassesThroughForMigration()
    {
        Assert.Equal("legacyPlainPassword", SecretProtector.Unprotect("legacyPlainPassword"));
        Assert.Equal("", SecretProtector.Unprotect(""));
        Assert.Equal("", SecretProtector.Unprotect(null));
        Assert.Equal("", SecretProtector.Protect(""));
        Assert.Equal("", SecretProtector.Protect(null));
    }

    [Fact]
    public void Unprotect_CorruptedProtectedPayload_ThrowsInvalidOperationException()
    {
        string corrupted = SecretProtector.ProtectedPrefix + "NOT_VALID_CIPHERTEXT!!!";
        Assert.Throws<InvalidOperationException>(() => SecretProtector.Unprotect(corrupted));
    }

    [Fact]
    public void ProfileManager_SaveEncryptsOnDisk_WithoutMutatingMemory_AndLoadsDecrypted()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"hipo_profiles_{Guid.NewGuid():N}.json");
        try
        {
            var manager = new ProfileManager(tempFile);
            var profile = new RptProfile
            {
                Id = "ML01-INV",
                SubjectTemplate = "Invoice {DocumentNumber}",
                HtmlTemplate = "<p>Body {DocumentNumber}</p>",
                SmtpConfig = new SmtpConfig
                {
                    TransportMode = EmailTransportMode.MicrosoftGraph,
                    Password = "LegacySmtpPassword123",
                    OAuthTenantId = "11111111-2222-3333-4444-555555555555",
                    OAuthClientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    OAuthClientSecret = "GraphClientSecret!987",
                    FromName = "HIPO Billing",
                    FromAddress = "billing@contoso.com"
                }
            };

            manager.SaveProfiles(new List<RptProfile> { profile });

            // Caller's in-memory object remains plaintext for active UI binding
            Assert.Equal("LegacySmtpPassword123", profile.SmtpConfig.Password);
            Assert.Equal("GraphClientSecret!987", profile.SmtpConfig.OAuthClientSecret);

            // File on disk must NEVER contain plaintext secrets
            string rawDiskJson = File.ReadAllText(tempFile);
            Assert.DoesNotContain("LegacySmtpPassword123", rawDiskJson);
            Assert.DoesNotContain("GraphClientSecret!987", rawDiskJson);
            Assert.Contains(SecretProtector.ProtectedPrefix, rawDiskJson);

            // Loading back via LoadProfilesStrict decrypts secrets cleanly
            var loaded = manager.LoadProfilesStrict();
            Assert.Single(loaded);
            Assert.Equal(EmailTransportMode.MicrosoftGraph, loaded[0].SmtpConfig.TransportMode);
            Assert.Equal("LegacySmtpPassword123", loaded[0].SmtpConfig.Password);
            Assert.Equal("GraphClientSecret!987", loaded[0].SmtpConfig.OAuthClientSecret);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ProfileManager_LoadsLegacyPlaintextProfilesJson_AndEncryptsOnNextSave()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"hipo_legacy_{Guid.NewGuid():N}.json");
        try
        {
            string legacyJson = """
            [
              {
                "Id": "SITE1-SOA",
                "SubjectTemplate": "Statement {DocumentNumber}",
                "HtmlTemplate": "<p>Hello {DocumentNumber}</p>",
                "SmtpConfig": {
                  "Host": "smtp.legacy.local",
                  "Port": 587,
                  "Username": "svc@legacy.local",
                  "Password": "PlaintextOldPassword",
                  "UseSsl": true,
                  "FromName": "Legacy Billing",
                  "FromAddress": "billing@legacy.local"
                }
              }
            ]
            """;
            File.WriteAllText(tempFile, legacyJson);

            var manager = new ProfileManager(tempFile);
            var loaded = manager.LoadProfilesStrict();

            Assert.Single(loaded);
            Assert.Equal(EmailTransportMode.SmtpBasic, loaded[0].SmtpConfig.TransportMode);
            Assert.Equal("PlaintextOldPassword", loaded[0].SmtpConfig.Password);

            manager.SaveProfiles(loaded);
            string updatedDiskJson = File.ReadAllText(tempFile);
            Assert.DoesNotContain("PlaintextOldPassword", updatedDiskJson);
            Assert.Contains(SecretProtector.ProtectedPrefix, updatedDiskJson);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
