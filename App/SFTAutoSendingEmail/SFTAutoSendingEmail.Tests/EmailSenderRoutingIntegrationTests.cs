using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AutoEmailer;
using MimeKit;

namespace SFTAutoSendingEmail.Tests;

public class EmailSenderRoutingIntegrationTests
{
    private sealed class RecordingTransport : ISmtpTransport
    {
        public List<(SmtpConfig Config, MimeMessage Message)> Calls { get; } = new();
        public Exception? ExceptionToThrow { get; set; }

        public Task<string> SendAsync(SmtpConfig config, MimeMessage message)
        {
            Calls.Add((config, message));
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return Task.FromResult("250 OK");
        }
    }

    private sealed class StubTokenProvider : IOAuthTokenProvider
    {
        public int CallCount { get; private set; }
        public Task<string> AcquireTokenAsync(string tenantId, string clientId, string clientSecret, string scope, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult("stub-access-token");
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = new();
        public HttpStatusCode StatusToReturn { get; set; } = HttpStatusCode.Accepted;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return new HttpResponseMessage(StatusToReturn);
        }
    }

    private static string CreateTempPdf(string fileName)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}_{fileName}");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n"));
        return path;
    }

    [Fact]
    public async Task RoutingEmailTransport_RoutesEachProfileModeToCorrectTransport()
    {
        var smtpMock = new RecordingTransport();
        var graphMock = new RecordingTransport();
        var router = new RoutingEmailTransport(smtpMock, graphMock);

        var profiles = new List<RptProfile>
        {
            new()
            {
                Id = "S1-BASIC",
                SubjectTemplate = "Doc {DocumentNumber}",
                HtmlTemplate = "<p>{DocumentNumber}</p>",
                SmtpConfig = new SmtpConfig
                {
                    TransportMode = EmailTransportMode.SmtpBasic,
                    Host = "relay.local",
                    Port = 25,
                    FromName = "Relay",
                    FromAddress = "relay@corp.local"
                }
            },
            new()
            {
                Id = "S1-OAUTHSMTP",
                SubjectTemplate = "Doc {DocumentNumber}",
                HtmlTemplate = "<p>{DocumentNumber}</p>",
                SmtpConfig = new SmtpConfig
                {
                    TransportMode = EmailTransportMode.SmtpOAuth2,
                    Host = "smtp.office365.com",
                    Port = 587,
                    UseSsl = true,
                    Username = "svc@contoso.com",
                    OAuthTenantId = "t1",
                    OAuthClientId = "c1",
                    OAuthClientSecret = "s1",
                    FromName = "M365 SMTP",
                    FromAddress = "svc@contoso.com"
                }
            },
            new()
            {
                Id = "S1-GRAPH",
                SubjectTemplate = "Doc {DocumentNumber}",
                HtmlTemplate = "<p>{DocumentNumber}</p>",
                SmtpConfig = new SmtpConfig
                {
                    TransportMode = EmailTransportMode.MicrosoftGraph,
                    OAuthTenantId = "t2",
                    OAuthClientId = "c2",
                    OAuthClientSecret = "s2",
                    FromName = "M365 Graph",
                    FromAddress = "graph@contoso.com"
                }
            }
        };

        var sender = new EmailSender(profiles, router);
        string pdf1 = CreateTempPdf("a.pdf");
        string pdf2 = CreateTempPdf("b.pdf");
        string pdf3 = CreateTempPdf("c.pdf");

        try
        {
            var r1 = await sender.SendGroupAsync(new List<PendingEmail>
            {
                new() { SiteCode = "S1", ProfileId = "S1-BASIC", EmailAddress = "a@test.com", DocumentNumber = "D1", FilePath = pdf1 }
            });
            var r2 = await sender.SendGroupAsync(new List<PendingEmail>
            {
                new() { SiteCode = "S1", ProfileId = "S1-OAUTHSMTP", EmailAddress = "b@test.com", DocumentNumber = "D2", FilePath = pdf2 }
            });
            var r3 = await sender.SendGroupAsync(new List<PendingEmail>
            {
                new() { SiteCode = "S1", ProfileId = "S1-GRAPH", EmailAddress = "c@test.com", DocumentNumber = "D3", FilePath = pdf3 }
            });

            Assert.True(r1.Success);
            Assert.True(r2.Success);
            Assert.True(r3.Success);

            Assert.Equal(2, smtpMock.Calls.Count);
            Assert.Equal(EmailTransportMode.SmtpBasic, smtpMock.Calls[0].Config.TransportMode);
            Assert.Equal(EmailTransportMode.SmtpOAuth2, smtpMock.Calls[1].Config.TransportMode);

            Assert.Single(graphMock.Calls);
            Assert.Equal(EmailTransportMode.MicrosoftGraph, graphMock.Calls[0].Config.TransportMode);
        }
        finally
        {
            foreach (var p in new[] { pdf1, pdf2, pdf3 })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    [Fact]
    public async Task GraphProfile_RespectsDryRun_AndTestRedirectStripsCcBcc()
    {
        var tokenStub = new StubTokenProvider();
        var httpHandler = new StubHttpHandler();
        using var http = new HttpClient(httpHandler);
        var graphTransport = new MicrosoftGraphTransport(tokenStub, http, politeDelayMs: 0);
        var router = new RoutingEmailTransport(new RecordingTransport(), graphTransport);

        var profile = new RptProfile
        {
            Id = "ML01-INV",
            SubjectTemplate = "Invoice {DocumentNumber}",
            HtmlTemplate = "<p>Invoice {DocumentNumber}</p>",
            CC = "finance@contoso.com",
            BCC = "archive@contoso.com",
            SmtpConfig = new SmtpConfig
            {
                TransportMode = EmailTransportMode.MicrosoftGraph,
                OAuthTenantId = "t-dry",
                OAuthClientId = "c-dry",
                OAuthClientSecret = "s-dry",
                FromName = "HIPO",
                FromAddress = "mailer@contoso.com"
            }
        };

        var sender = new EmailSender(new List<RptProfile> { profile }, router);
        string pdf = CreateTempPdf("inv.pdf");

        try
        {
            var batch = new List<PendingEmail>
            {
                new() { SiteCode = "ML01", ProfileId = "ML01-INV", EmailAddress = "realcustomer@client.com", DocumentNumber = "INV-77", FilePath = pdf }
            };

            // 1. DRY RUN must validate cleanly and NEVER call token provider or Graph HTTP
            var dryResult = await sender.SendGroupAsync(batch, DispatchMode.DryRun);
            Assert.True(dryResult.Success);
            Assert.True(dryResult.IsDryRun);
            Assert.Equal(0, tokenStub.CallCount);
            Assert.Empty(httpHandler.RequestBodies);

            // 2. TEST REDIRECT must redirect To to qa@contoso.com and strip CC/BCC
            var redirResult = await sender.SendGroupAsync(batch, DispatchMode.TestRedirect, "qa@contoso.com");
            Assert.True(redirResult.Success);
            Assert.Equal(1, tokenStub.CallCount);
            Assert.Single(httpHandler.RequestBodies);

            using var doc = JsonDocument.Parse(httpHandler.RequestBodies[0]);
            var msg = doc.RootElement.GetProperty("message");
            Assert.Equal("[TEST | Orig To: realcustomer@client.com] Invoice INV-77", msg.GetProperty("subject").GetString());
            Assert.Equal("qa@contoso.com", msg.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());
            Assert.False(msg.TryGetProperty("ccRecipients", out _));
            Assert.False(msg.TryGetProperty("bccRecipients", out _));
        }
        finally
        {
            if (File.Exists(pdf)) File.Delete(pdf);
        }
    }

    [Fact]
    public async Task GraphAuthFailure_TripsGraphHostKeyWithoutBlockingSmtpHostKey()
    {
        var smtpMock = new RecordingTransport();
        var graphMock = new RecordingTransport
        {
            ExceptionToThrow = new GraphApiException(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken", "Expired secret")
        };
        var router = new RoutingEmailTransport(smtpMock, graphMock);

        var graphProfile = new RptProfile
        {
            Id = "S1-GRAPH",
            SubjectTemplate = "Doc {DocumentNumber}",
            HtmlTemplate = "<p>{DocumentNumber}</p>",
            SmtpConfig = new SmtpConfig
            {
                TransportMode = EmailTransportMode.MicrosoftGraph,
                OAuthTenantId = "tenant-broken",
                OAuthClientId = "cid",
                OAuthClientSecret = "sec",
                FromName = "Graph",
                FromAddress = "graph@contoso.com"
            }
        };
        var smtpProfile = new RptProfile
        {
            Id = "S1-SMTP",
            SubjectTemplate = "Doc {DocumentNumber}",
            HtmlTemplate = "<p>{DocumentNumber}</p>",
            SmtpConfig = new SmtpConfig
            {
                TransportMode = EmailTransportMode.SmtpBasic,
                Host = "relay.local",
                Port = 25,
                FromName = "Relay",
                FromAddress = "relay@corp.local"
            }
        };

        var sender = new EmailSender(new List<RptProfile> { graphProfile, smtpProfile }, router);
        string pdf = CreateTempPdf("test.pdf");

        try
        {
            var graphResult = await sender.SendGroupAsync(new List<PendingEmail>
            {
                new() { SiteCode = "S1", ProfileId = "S1-GRAPH", EmailAddress = "u@test.com", DocumentNumber = "D1", FilePath = pdf }
            });

            Assert.False(graphResult.Success);
            Assert.Equal("GRAPH-401", graphResult.ErrorCode);
            Assert.True(graphResult.TripCircuitBreaker);
            Assert.Equal("graph:tenant-broken", graphResult.HostKey);

            // Distinct host keys ensure Graph circuit breaker never blocks SMTP profiles
            Assert.NotEqual(graphResult.HostKey, DispatchPolicy.GetHostKey(smtpProfile.SmtpConfig));

            var smtpResult = await sender.SendGroupAsync(new List<PendingEmail>
            {
                new() { SiteCode = "S1", ProfileId = "S1-SMTP", EmailAddress = "u@test.com", DocumentNumber = "D2", FilePath = pdf }
            });
            Assert.True(smtpResult.Success);
            Assert.Equal("relay.local:25", smtpResult.HostKey);
        }
        finally
        {
            if (File.Exists(pdf)) File.Delete(pdf);
        }
    }
}
