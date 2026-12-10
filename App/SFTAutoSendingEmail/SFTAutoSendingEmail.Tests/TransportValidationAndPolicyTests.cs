using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AutoEmailer;

namespace SFTAutoSendingEmail.Tests;

public class TransportValidationAndPolicyTests
{
    private static RptProfile CreateBaseProfile(EmailTransportMode mode) => new()
    {
        Id = "ML01-INV",
        SubjectTemplate = "Invoice {DocumentNumber}",
        HtmlTemplate = "<p>Attached {DocumentNumber}</p>",
        SmtpConfig = new SmtpConfig
        {
            TransportMode = mode,
            FromName = "HIPO Mailer",
            FromAddress = "mailer@contoso.com"
        }
    };

    [Fact]
    public void LegacySmtpConfigJson_DefaultsToSmtpBasic()
    {
        var cfg = JsonSerializer.Deserialize<SmtpConfig>("{\"Host\":\"mail.corp.local\",\"Port\":25,\"UseSsl\":false}")!;
        Assert.Equal(EmailTransportMode.SmtpBasic, cfg.TransportMode);
        Assert.Equal("", cfg.OAuthTenantId);
        Assert.Equal("", cfg.OAuthClientId);
        Assert.Equal("", cfg.OAuthClientSecret);
        Assert.Equal("", cfg.GraphSenderUser);
        Assert.True(cfg.GraphSaveToSentItems);
    }

    [Fact]
    public void ValidateProfile_MicrosoftGraph_SucceedsWithoutSmtpHostOrPort()
    {
        var profile = CreateBaseProfile(EmailTransportMode.MicrosoftGraph);
        profile.SmtpConfig.Host = "";
        profile.SmtpConfig.Port = 0; // Irrelevant in Graph mode
        profile.SmtpConfig.OAuthTenantId = "tenant-123";
        profile.SmtpConfig.OAuthClientId = "client-456";
        profile.SmtpConfig.OAuthClientSecret = "secret-789";

        var errors = DispatchPolicy.ValidateProfile(profile);
        Assert.Empty(errors);
    }

    [Fact]
    public void ValidateProfile_MicrosoftGraph_RejectsMissingOAuthFields_AndInvalidGraphSender()
    {
        var profile = CreateBaseProfile(EmailTransportMode.MicrosoftGraph);
        profile.SmtpConfig.GraphSenderUser = "not-an-email";

        var errors = DispatchPolicy.ValidateProfile(profile);
        Assert.Contains(errors, e => e.Contains("Tenant ID"));
        Assert.Contains(errors, e => e.Contains("Client ID"));
        Assert.Contains(errors, e => e.Contains("Client Secret"));
        Assert.Contains(errors, e => e.Contains("GraphSenderUser"));
    }

    [Fact]
    public void ValidateProfile_SmtpOAuth2_RequiresStartTls_Username_AndOAuthCredentials()
    {
        var profile = CreateBaseProfile(EmailTransportMode.SmtpOAuth2);
        profile.SmtpConfig.Host = "smtp.office365.com";
        profile.SmtpConfig.Port = 587;
        profile.SmtpConfig.UseSsl = false; // Must be rejected

        var errors = DispatchPolicy.ValidateProfile(profile);
        Assert.Contains(errors, e => e.Contains("UseSsl"));
        Assert.Contains(errors, e => e.Contains("SMTP Username"));
        Assert.Contains(errors, e => e.Contains("Tenant ID"));
        Assert.Contains(errors, e => e.Contains("Client ID"));
        Assert.Contains(errors, e => e.Contains("Client Secret"));

        // Fix all required fields -> valid
        profile.SmtpConfig.UseSsl = true;
        profile.SmtpConfig.Username = "mailer@contoso.com";
        profile.SmtpConfig.OAuthTenantId = "tenant-123";
        profile.SmtpConfig.OAuthClientId = "client-456";
        profile.SmtpConfig.OAuthClientSecret = "secret-789";

        Assert.Empty(DispatchPolicy.ValidateProfile(profile));
    }

    [Fact]
    public void ValidateProfile_SmtpBasic_PreservesOriginalValidationRules()
    {
        var profile = CreateBaseProfile(EmailTransportMode.SmtpBasic);
        profile.SmtpConfig.Host = "relay.internal";
        profile.SmtpConfig.Port = 25;
        profile.SmtpConfig.UseSsl = false;

        Assert.Empty(DispatchPolicy.ValidateProfile(profile));
    }

    [Fact]
    public void GetHostKey_DistinguishesGraphTenantFromSmtpHostPort()
    {
        var smtpCfg = new SmtpConfig { TransportMode = EmailTransportMode.SmtpBasic, Host = "SMTP.Office365.com", Port = 587 };
        var smtpOAuthCfg = new SmtpConfig { TransportMode = EmailTransportMode.SmtpOAuth2, Host = "SMTP.Office365.com", Port = 587 };
        var graphCfg = new SmtpConfig { TransportMode = EmailTransportMode.MicrosoftGraph, OAuthTenantId = "ABC-123" };

        Assert.Equal("smtp.office365.com:587", DispatchPolicy.GetHostKey(smtpCfg));
        Assert.Equal("smtp.office365.com:587", DispatchPolicy.GetHostKey(smtpOAuthCfg));
        Assert.Equal("graph:abc-123", DispatchPolicy.GetHostKey(graphCfg));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, FailureDisposition.Permanent, "GRAPH-401", "GRAPH_AUTH", true)]
    [InlineData(HttpStatusCode.Forbidden, FailureDisposition.Permanent, "GRAPH-403", "GRAPH_AUTH", true)]
    [InlineData(HttpStatusCode.TooManyRequests, FailureDisposition.Transient, "GRAPH-429", "DISPATCH", true)]
    [InlineData(HttpStatusCode.InternalServerError, FailureDisposition.Transient, "GRAPH-500", "DISPATCH", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, FailureDisposition.Transient, "GRAPH-503", "DISPATCH", true)]
    [InlineData(HttpStatusCode.BadRequest, FailureDisposition.Permanent, "GRAPH-400", "DISPATCH", false)]
    [InlineData(HttpStatusCode.NotFound, FailureDisposition.Permanent, "GRAPH-404", "DISPATCH", false)]
    public void ClassifyException_MapsGraphApiStatusCodesCorrectly(
        HttpStatusCode status,
        FailureDisposition expectedDisposition,
        string expectedCode,
        string expectedStage,
        bool expectedTripCircuit)
    {
        var ex = new GraphApiException(status, "ErrorCode", "Failure detail");
        var res = DispatchPolicy.ClassifyException(ex, "DISPATCH");

        Assert.Equal(expectedDisposition, res.Disposition);
        Assert.Equal(expectedCode, res.ErrorCode);
        Assert.Equal(expectedStage, res.Stage);
        Assert.Equal(expectedTripCircuit, res.TripCircuitBreaker);
    }

    [Fact]
    public void ClassifyException_MapsOAuthAndHttpExceptionsCorrectly()
    {
        var permOAuth = DispatchPolicy.ClassifyException(
            new OAuthTokenException("OAUTH-AUTH-FAILED", false, "Invalid client secret"), "DISPATCH");
        Assert.Equal(FailureDisposition.Permanent, permOAuth.Disposition);
        Assert.Equal("OAUTH-AUTH-FAILED", permOAuth.ErrorCode);
        Assert.Equal("OAUTH_AUTH", permOAuth.Stage);
        Assert.True(permOAuth.TripCircuitBreaker);

        var transientOAuth = DispatchPolicy.ClassifyException(
            new OAuthTokenException("OAUTH-SERVICE-TRANSIENT", true, "Entra 503"), "DISPATCH");
        Assert.Equal(FailureDisposition.Transient, transientOAuth.Disposition);
        Assert.True(transientOAuth.TripCircuitBreaker);

        var netEx = DispatchPolicy.ClassifyException(new HttpRequestException("DNS failure"), "DISPATCH");
        Assert.Equal(FailureDisposition.Transient, netEx.Disposition);
        Assert.Equal("GRAPH-NETWORK-ERROR", netEx.ErrorCode);
        Assert.True(netEx.TripCircuitBreaker);

        var timeoutEx = DispatchPolicy.ClassifyException(new TaskCanceledException("Timed out"), "DISPATCH");
        Assert.Equal(FailureDisposition.Transient, timeoutEx.Disposition);
        Assert.Equal("GRAPH-TIMEOUT", timeoutEx.ErrorCode);
        Assert.True(timeoutEx.TripCircuitBreaker);
    }

    [Fact]
    public void TransportFieldAvailability_GreysOutIrrelevantFieldsPerMode()
    {
        // 1. SmtpBasic: SMTP active, OAuth/Graph greyed out
        var basic = TransportFieldAvailability.ForMode(EmailTransportMode.SmtpBasic, CertTrustMode.System);
        Assert.True(basic.HostEnabled);
        Assert.True(basic.PortEnabled);
        Assert.True(basic.UsernameEnabled);
        Assert.True(basic.PasswordEnabled);
        Assert.True(basic.UseSslEnabled);
        Assert.False(basic.ForceUseSslChecked);
        Assert.True(basic.CertTrustModeEnabled);
        Assert.True(basic.FetchCertEnabled);
        Assert.False(basic.PinnedThumbprintEnabled);
        Assert.False(basic.OAuthTenantIdEnabled);
        Assert.False(basic.OAuthClientIdEnabled);
        Assert.False(basic.OAuthClientSecretEnabled);
        Assert.False(basic.GraphSenderUserEnabled);

        // Pinned thumbprint enables only when CertTrustMode == Pinned
        var basicPinned = TransportFieldAvailability.ForMode(EmailTransportMode.SmtpBasic, CertTrustMode.Pinned);
        Assert.True(basicPinned.PinnedThumbprintEnabled);

        // 2. SmtpOAuth2: SMTP + OAuth active, Password & GraphSender greyed out, UseSsl forced ON & locked
        var smtpOAuth = TransportFieldAvailability.ForMode(EmailTransportMode.SmtpOAuth2, CertTrustMode.System);
        Assert.True(smtpOAuth.HostEnabled);
        Assert.True(smtpOAuth.PortEnabled);
        Assert.True(smtpOAuth.UsernameEnabled);
        Assert.False(smtpOAuth.PasswordEnabled);
        Assert.False(smtpOAuth.UseSslEnabled);
        Assert.True(smtpOAuth.ForceUseSslChecked);
        Assert.True(smtpOAuth.CertTrustModeEnabled);
        Assert.True(smtpOAuth.FetchCertEnabled);
        Assert.True(smtpOAuth.OAuthTenantIdEnabled);
        Assert.True(smtpOAuth.OAuthClientIdEnabled);
        Assert.True(smtpOAuth.OAuthClientSecretEnabled);
        Assert.False(smtpOAuth.GraphSenderUserEnabled);

        // 3. MicrosoftGraph: OAuth + GraphSender active, ALL SMTP & Cert fields greyed out
        var graph = TransportFieldAvailability.ForMode(EmailTransportMode.MicrosoftGraph, CertTrustMode.Pinned);
        Assert.False(graph.HostEnabled);
        Assert.False(graph.PortEnabled);
        Assert.False(graph.UsernameEnabled);
        Assert.False(graph.PasswordEnabled);
        Assert.False(graph.UseSslEnabled);
        Assert.False(graph.ForceUseSslChecked);
        Assert.False(graph.CertTrustModeEnabled);
        Assert.False(graph.FetchCertEnabled);
        Assert.False(graph.PinnedThumbprintEnabled);
        Assert.True(graph.OAuthTenantIdEnabled);
        Assert.True(graph.OAuthClientIdEnabled);
        Assert.True(graph.OAuthClientSecretEnabled);
        Assert.True(graph.GraphSenderUserEnabled);
    }

    [Fact]
    public void OAuthJwtInspector_ExtractsRolesAndMetadata()
    {
        string header = Base64UrlEncode("""{"alg":"RS256","typ":"JWT"}""");
        string payload = Base64UrlEncode("""{"aud":"https://graph.microsoft.com","tid":"tenant-abc","appid":"app-xyz","roles":["Mail.Send","User.Read.All"],"exp":1893456000}""");
        string fakeJwt = $"{header}.{payload}.signature";

        var summary = OAuthJwtInspector.InspectPayload(fakeJwt);
        Assert.NotNull(summary);
        Assert.Equal("https://graph.microsoft.com", summary!.Audience);
        Assert.Equal("tenant-abc", summary.TenantId);
        Assert.Equal("app-xyz", summary.AppId);
        Assert.Contains("Mail.Send", summary.Roles);
        Assert.NotNull(summary.ExpiresAtUtc);

        Assert.Null(OAuthJwtInspector.InspectPayload("not-a-jwt"));
        Assert.Null(OAuthJwtInspector.InspectPayload(""));
    }

    private static string Base64UrlEncode(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
