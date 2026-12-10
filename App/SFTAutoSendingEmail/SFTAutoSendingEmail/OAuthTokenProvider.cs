using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

namespace AutoEmailer
{
    public static class OAuthScopes
    {
        public const string Graph = "https://graph.microsoft.com/.default";
        public const string Smtp = "https://outlook.office365.com/.default";
    }

    public sealed class OAuthTokenException : Exception
    {
        public string ErrorCode { get; }
        public bool IsTransient { get; }

        public OAuthTokenException(string errorCode, bool isTransient, string message, Exception? innerException = null)
            : base(message, innerException)
        {
            ErrorCode = errorCode;
            IsTransient = isTransient;
        }
    }

    public interface IOAuthTokenProvider
    {
        Task<string> AcquireTokenAsync(
            string tenantId,
            string clientId,
            string clientSecret,
            string scope,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Thread-safe MSAL Client Credentials token provider shared by both Microsoft Graph API
    /// and Exchange Online SMTP OAuth 2.0 (XOAUTH2). Caches confidential client apps so MSAL
    /// automatically reuses valid access tokens until near expiration.
    /// </summary>
    public sealed class MsalOAuthTokenProvider : IOAuthTokenProvider
    {
        private readonly ConcurrentDictionary<string, IConfidentialClientApplication> _clients = new(StringComparer.Ordinal);

        public async Task<string> AcquireTokenAsync(
            string tenantId,
            string clientId,
            string clientSecret,
            string scope,
            CancellationToken cancellationToken = default)
        {
            string cleanTenant = tenantId?.Trim() ?? "";
            string cleanClient = clientId?.Trim() ?? "";
            string cleanSecret = clientSecret ?? "";
            string cleanScope = scope?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(cleanTenant))
                throw new OAuthTokenException("OAUTH-CONFIG-MISSING", false, "OAuth Tenant ID is required.");
            if (string.IsNullOrWhiteSpace(cleanClient))
                throw new OAuthTokenException("OAUTH-CONFIG-MISSING", false, "OAuth Client ID is required.");
            if (string.IsNullOrWhiteSpace(cleanSecret))
                throw new OAuthTokenException("OAUTH-CONFIG-MISSING", false, "OAuth Client Secret is required.");
            if (string.IsNullOrWhiteSpace(cleanScope))
                throw new OAuthTokenException("OAUTH-CONFIG-MISSING", false, "OAuth Scope is required.");

            string cacheKey = BuildCacheKey(cleanTenant, cleanClient, cleanSecret);
            var app = _clients.GetOrAdd(cacheKey, _ =>
                ConfidentialClientApplicationBuilder
                    .Create(cleanClient)
                    .WithClientSecret(cleanSecret)
                    .WithAuthority(AzureCloudInstance.AzurePublic, cleanTenant)
                    .Build());

            try
            {
                var authResult = await app
                    .AcquireTokenForClient(new[] { cleanScope })
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(authResult?.AccessToken))
                {
                    throw new OAuthTokenException("OAUTH-EMPTY-TOKEN", false,
                        "Microsoft Entra ID returned an empty OAuth 2.0 access token.");
                }

                return authResult.AccessToken;
            }
            catch (OAuthTokenException)
            {
                throw;
            }
            catch (MsalServiceException svcEx)
            {
                bool transient = svcEx.StatusCode == 429 || svcEx.StatusCode >= 500 || svcEx.StatusCode == 0;
                string code = transient ? "OAUTH-SERVICE-TRANSIENT" : "OAUTH-AUTH-FAILED";
                throw new OAuthTokenException(code, transient,
                    $"Entra ID token request failed ({svcEx.ErrorCode}, HTTP {svcEx.StatusCode}): {svcEx.Message}",
                    svcEx);
            }
            catch (MsalClientException cliEx)
            {
                bool transient = string.Equals(cliEx.ErrorCode, MsalError.RequestTimeout, StringComparison.OrdinalIgnoreCase) ||
                                 cliEx.InnerException is HttpRequestException or TaskCanceledException;
                throw new OAuthTokenException(
                    transient ? "OAUTH-NETWORK-ERROR" : "OAUTH-CLIENT-ERROR",
                    transient,
                    $"OAuth client error ({cliEx.ErrorCode}): {cliEx.Message}",
                    cliEx);
            }
            catch (HttpRequestException httpEx)
            {
                throw new OAuthTokenException("OAUTH-NETWORK-ERROR", true,
                    $"Network error contacting Microsoft Entra ID: {httpEx.Message}",
                    httpEx);
            }
            catch (TaskCanceledException cancelEx)
            {
                throw new OAuthTokenException("OAUTH-TIMEOUT", true,
                    $"Timeout contacting Microsoft Entra ID: {cancelEx.Message}",
                    cancelEx);
            }
        }

        private static string BuildCacheKey(string tenantId, string clientId, string clientSecret)
        {
            byte[] secretHash = SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret));
            return $"{tenantId.ToLowerInvariant()}|{clientId.ToLowerInvariant()}|{Convert.ToHexString(secretHash)}";
        }
    }

    public sealed record JwtClaimSummary(
        string Audience,
        string TenantId,
        string AppId,
        IReadOnlyList<string> Roles,
        DateTimeOffset? ExpiresAtUtc);

    /// <summary>
    /// Decodes public JWT payload claims locally for diagnostics and connection testing
    /// without logging or exposing the raw bearer token.
    /// </summary>
    public static class OAuthJwtInspector
    {
        public static JwtClaimSummary? InspectPayload(string? jwtToken)
        {
            if (string.IsNullOrWhiteSpace(jwtToken)) return null;
            var parts = jwtToken.Split('.');
            if (parts.Length < 2) return null;

            try
            {
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                int mod = payload.Length % 4;
                if (mod == 2) payload += "==";
                else if (mod == 3) payload += "=";
                else if (mod == 1) return null;

                byte[] bytes = Convert.FromBase64String(payload);
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;

                string aud = root.TryGetProperty("aud", out var audEl) && audEl.ValueKind == JsonValueKind.String
                    ? audEl.GetString() ?? ""
                    : "";
                string tid = root.TryGetProperty("tid", out var tidEl) && tidEl.ValueKind == JsonValueKind.String
                    ? tidEl.GetString() ?? ""
                    : "";
                string appId = root.TryGetProperty("appid", out var appEl) && appEl.ValueKind == JsonValueKind.String
                    ? appEl.GetString() ?? ""
                    : (root.TryGetProperty("azp", out var azpEl) && azpEl.ValueKind == JsonValueKind.String
                        ? azpEl.GetString() ?? ""
                        : "");

                var roles = new List<string>();
                if (root.TryGetProperty("roles", out var rolesEl) && rolesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in rolesEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? r = item.GetString();
                            if (!string.IsNullOrWhiteSpace(r)) roles.Add(r);
                        }
                    }
                }

                DateTimeOffset? exp = null;
                if (root.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out long unixSeconds))
                {
                    exp = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                }

                return new JwtClaimSummary(aud, tid, appId, roles, exp);
            }
            catch
            {
                return null;
            }
        }
    }
}
