using System;

namespace AutoEmailer
{
    /// <summary>
    /// Selects how a profile authenticates and dispatches emails.
    /// Defaults to SmtpBasic (0) so existing profiles.json files remain 100% backward compatible.
    /// </summary>
    public enum EmailTransportMode
    {
        /// <summary>Traditional SMTP with optional username/password (Basic Auth) or anonymous relay.</summary>
        SmtpBasic = 0,

        /// <summary>SMTP AUTH (smtp.office365.com:587, STARTTLS TLS 1.2+) with Microsoft Entra ID OAuth 2.0 (XOAUTH2).</summary>
        SmtpOAuth2 = 1,

        /// <summary>Microsoft Graph API (HTTPS 443) with Microsoft Entra ID OAuth 2.0 (Mail.Send).</summary>
        MicrosoftGraph = 2
    }

    /// <summary>
    /// Pure UI availability model describing which profile controls should be active vs. greyed out
    /// (Enabled = false) for a given transport mode and certificate trust mode.
    /// </summary>
    public sealed record TransportFieldAvailability(
        bool HostEnabled,
        bool PortEnabled,
        bool UsernameEnabled,
        bool PasswordEnabled,
        bool UseSslEnabled,
        bool ForceUseSslChecked,
        bool CertTrustModeEnabled,
        bool FetchCertEnabled,
        bool PinnedThumbprintEnabled,
        bool OAuthTenantIdEnabled,
        bool OAuthClientIdEnabled,
        bool OAuthClientSecretEnabled,
        bool GraphSenderUserEnabled,
        string HintText)
    {
        public static TransportFieldAvailability ForMode(EmailTransportMode mode, CertTrustMode certTrustMode)
        {
            bool pinActive = certTrustMode == CertTrustMode.Pinned;

            return mode switch
            {
                EmailTransportMode.SmtpOAuth2 => new TransportFieldAvailability(
                    HostEnabled: true,
                    PortEnabled: true,
                    UsernameEnabled: true,
                    PasswordEnabled: false,
                    UseSslEnabled: false,
                    ForceUseSslChecked: true,
                    CertTrustModeEnabled: true,
                    FetchCertEnabled: true,
                    PinnedThumbprintEnabled: pinActive,
                    OAuthTenantIdEnabled: true,
                    OAuthClientIdEnabled: true,
                    OAuthClientSecretEnabled: true,
                    GraphSenderUserEnabled: false,
                    HintText: "SMTP AUTH with OAuth 2.0: Uses smtp.office365.com:587 + mandatory STARTTLS (TLS 1.2/1.3) + Entra ID token (SMTP.SendAsApp)."),

                EmailTransportMode.MicrosoftGraph => new TransportFieldAvailability(
                    HostEnabled: false,
                    PortEnabled: false,
                    UsernameEnabled: false,
                    PasswordEnabled: false,
                    UseSslEnabled: false,
                    ForceUseSslChecked: false,
                    CertTrustModeEnabled: false,
                    FetchCertEnabled: false,
                    PinnedThumbprintEnabled: false,
                    OAuthTenantIdEnabled: true,
                    OAuthClientIdEnabled: true,
                    OAuthClientSecretEnabled: true,
                    GraphSenderUserEnabled: true,
                    HintText: "Microsoft Graph API (OAuth 2.0): Sends over HTTPS (TCP 443) using Entra ID Mail.Send. No SMTP host, port 587, or SMTP AUTH required."),

                _ => new TransportFieldAvailability(
                    HostEnabled: true,
                    PortEnabled: true,
                    UsernameEnabled: true,
                    PasswordEnabled: true,
                    UseSslEnabled: true,
                    ForceUseSslChecked: false,
                    CertTrustModeEnabled: true,
                    FetchCertEnabled: true,
                    PinnedThumbprintEnabled: pinActive,
                    OAuthTenantIdEnabled: false,
                    OAuthClientIdEnabled: false,
                    OAuthClientSecretEnabled: false,
                    GraphSenderUserEnabled: false,
                    HintText: "SMTP (Basic / Anonymous Relay): Original SMTP mode supporting TLS 1.2/1.3 STARTTLS, Basic Auth, or unauthenticated Port 25 relay.")
            };
        }
    }
}
