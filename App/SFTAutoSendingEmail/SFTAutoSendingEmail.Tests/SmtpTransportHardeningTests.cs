using System.Security.Authentication;
using AutoEmailer;
using MailKit.Security;

namespace SFTAutoSendingEmail.Tests;

public class SmtpTransportHardeningTests
{
    [Fact]
    public void AllowedTlsProtocols_EnforcesTls12AndTls13Only()
    {
        var protocols = MailKitSmtpTransport.AllowedTlsProtocols;

        Assert.True(protocols.HasFlag(SslProtocols.Tls12));
        Assert.True(protocols.HasFlag(SslProtocols.Tls13));
#pragma warning disable SYSLIB0039 // Checking that legacy TLS 1.0/1.1 are explicitly excluded
        Assert.False(protocols.HasFlag(SslProtocols.Tls));
        Assert.False(protocols.HasFlag(SslProtocols.Tls11));
#pragma warning restore SYSLIB0039
    }

    [Theory]
    [InlineData(EmailTransportMode.SmtpBasic, 587, true, SecureSocketOptions.StartTls)]
    [InlineData(EmailTransportMode.SmtpBasic, 465, true, SecureSocketOptions.SslOnConnect)]
    [InlineData(EmailTransportMode.SmtpBasic, 25, false, SecureSocketOptions.Auto)]
    [InlineData(EmailTransportMode.SmtpOAuth2, 587, true, SecureSocketOptions.StartTls)]
    [InlineData(EmailTransportMode.SmtpOAuth2, 587, false, SecureSocketOptions.StartTls)]
    [InlineData(EmailTransportMode.SmtpOAuth2, 465, true, SecureSocketOptions.SslOnConnect)]
    public void ResolveSecureSocketOptions_SelectsExpectedTlsMode(
        EmailTransportMode mode,
        int port,
        bool useSsl,
        SecureSocketOptions expected)
    {
        var cfg = new SmtpConfig
        {
            TransportMode = mode,
            Host = "smtp.office365.com",
            Port = port,
            UseSsl = useSsl
        };

        Assert.Equal(expected, MailKitSmtpTransport.ResolveSecureSocketOptions(cfg));
    }

    [Fact]
    public async Task MsalOAuthTokenProvider_RejectsMissingInputs_WithoutNetworkCall()
    {
        var provider = new MsalOAuthTokenProvider();

        var ex1 = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            provider.AcquireTokenAsync("", "client", "secret", OAuthScopes.Graph));
        Assert.Equal("OAUTH-CONFIG-MISSING", ex1.ErrorCode);
        Assert.False(ex1.IsTransient);

        var ex2 = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            provider.AcquireTokenAsync("tenant", "", "secret", OAuthScopes.Graph));
        Assert.Equal("OAUTH-CONFIG-MISSING", ex2.ErrorCode);

        var ex3 = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            provider.AcquireTokenAsync("tenant", "client", "", OAuthScopes.Smtp));
        Assert.Equal("OAUTH-CONFIG-MISSING", ex3.ErrorCode);
    }
}
