using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MimeKit;

namespace AutoEmailer
{
    public sealed class GraphApiException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public string GraphErrorCode { get; }
        public TimeSpan? RetryAfter { get; }

        public GraphApiException(
            HttpStatusCode statusCode,
            string graphErrorCode,
            string message,
            TimeSpan? retryAfter = null,
            Exception? innerException = null)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            GraphErrorCode = graphErrorCode ?? "";
            RetryAfter = retryAfter;
        }
    }

    /// <summary>
    /// Sends prepared MimeMessages via Microsoft Graph API (/v1.0/users/{sender}/sendMail)
    /// using OAuth 2.0 Client Credentials over TLS 1.2/1.3 HTTPS (TCP 443).
    /// Automatically switches to Graph's 3-step Draft + Upload Session + Send flow when
    /// attachments reach or exceed 3 MB (supporting PDFs up to 150 MB).
    /// </summary>
    public sealed class MicrosoftGraphTransport : ISmtpTransport
    {
        public const string DefaultGraphBaseUrl = "https://graph.microsoft.com/v1.0";
        public const int LargeAttachmentThresholdBytes = 3 * 1024 * 1024; // 3 MB
        public const int UploadChunkSizeBytes = 3_276_800; // 3.125 MiB (10 * 320 KiB, required multiple by Graph)

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                SslOptions =
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }
            };
            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
        });

        private readonly IOAuthTokenProvider _tokenProvider;
        private readonly HttpClient _httpClient;
        private readonly string _graphBaseUrl;
        private readonly int _politeDelayMs;
        private readonly int _largeAttachmentThresholdBytes;
        private readonly int _uploadChunkSizeBytes;

        public MicrosoftGraphTransport(
            IOAuthTokenProvider tokenProvider,
            HttpClient? httpClient = null,
            string? graphBaseUrl = null,
            int politeDelayMs = 150,
            int largeAttachmentThresholdBytes = LargeAttachmentThresholdBytes,
            int uploadChunkSizeBytes = UploadChunkSizeBytes)
        {
            _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
            _httpClient = httpClient ?? SharedHttpClient.Value;
            _graphBaseUrl = (string.IsNullOrWhiteSpace(graphBaseUrl) ? DefaultGraphBaseUrl : graphBaseUrl).TrimEnd('/');
            _politeDelayMs = Math.Max(0, politeDelayMs);
            _largeAttachmentThresholdBytes = largeAttachmentThresholdBytes > 0
                ? largeAttachmentThresholdBytes
                : LargeAttachmentThresholdBytes;
            _uploadChunkSizeBytes = uploadChunkSizeBytes > 0
                ? uploadChunkSizeBytes
                : UploadChunkSizeBytes;
        }

        public async Task<string> SendAsync(SmtpConfig config, MimeMessage message)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (message == null) throw new ArgumentNullException(nameof(message));

            string senderUser = ResolveSenderUser(config);
            if (string.IsNullOrWhiteSpace(senderUser))
            {
                throw new PolicyViolationException("GRAPH-SENDER-MISSING", "CONFIG",
                    "Microsoft Graph transport requires a valid FromAddress or GraphSenderUser mailbox.");
            }

            string accessToken = await _tokenProvider.AcquireTokenAsync(
                config.OAuthTenantId,
                config.OAuthClientId,
                config.OAuthClientSecret,
                OAuthScopes.Graph).ConfigureAwait(false);

            var attachments = ExtractAttachments(message);
            bool useUploadSession = attachments.Any(a => a.Content.Length >= _largeAttachmentThresholdBytes) ||
                                    attachments.Sum(a => (long)a.Content.Length) >= _largeAttachmentThresholdBytes;

            string escapedSender = Uri.EscapeDataString(senderUser);
            string responseSummary;

            if (!useUploadSession)
            {
                responseSummary = await SendDirectAsync(escapedSender, accessToken, config, message, attachments)
                    .ConfigureAwait(false);
            }
            else
            {
                responseSummary = await SendViaDraftAndUploadSessionAsync(escapedSender, accessToken, message, attachments)
                    .ConfigureAwait(false);
            }

            if (_politeDelayMs > 0)
            {
                await Task.Delay(_politeDelayMs).ConfigureAwait(false);
            }

            return responseSummary;
        }

        public static string ResolveSenderUser(SmtpConfig config)
        {
            if (!string.IsNullOrWhiteSpace(config.GraphSenderUser))
                return config.GraphSenderUser.Trim();
            return config.FromAddress?.Trim() ?? "";
        }

        private async Task<string> SendDirectAsync(
            string escapedSender,
            string accessToken,
            SmtpConfig config,
            MimeMessage message,
            List<AttachmentData> attachments)
        {
            var graphMessage = BuildGraphMessageObject(message, includeInlineAttachments: true, attachments);
            var payload = new Dictionary<string, object?>
            {
                ["message"] = graphMessage,
                ["saveToSentItems"] = config.GraphSaveToSentItems
            };

            string url = $"{_graphBaseUrl}/users/{escapedSender}/sendMail";
            using var response = await SendJsonRequestAsync(HttpMethod.Post, url, accessToken, payload)
                .ConfigureAwait(false);

            await EnsureGraphSuccessAsync(response, "sendMail").ConfigureAwait(false);
            return $"Graph API Accepted (HTTP {(int)response.StatusCode})";
        }

        private async Task<string> SendViaDraftAndUploadSessionAsync(
            string escapedSender,
            string accessToken,
            MimeMessage message,
            List<AttachmentData> attachments)
        {
            // Step 1: Create draft message (without attachments)
            var draftMessage = BuildGraphMessageObject(message, includeInlineAttachments: false, attachments: null);
            string createDraftUrl = $"{_graphBaseUrl}/users/{escapedSender}/messages";

            string draftId;
            using (var createResp = await SendJsonRequestAsync(HttpMethod.Post, createDraftUrl, accessToken, draftMessage)
                .ConfigureAwait(false))
            {
                await EnsureGraphSuccessAsync(createResp, "createDraft").ConfigureAwait(false);
                string body = await createResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("id", out var idEl) || string.IsNullOrWhiteSpace(idEl.GetString()))
                {
                    throw new GraphApiException(createResp.StatusCode, "MissingDraftId",
                        "Microsoft Graph created a draft message but returned no message id.");
                }
                draftId = idEl.GetString()!;
            }

            string escapedDraftId = Uri.EscapeDataString(draftId);

            try
            {
                // Step 2: Upload each attachment (direct for < 3 MB, chunked upload session for >= 3 MB)
                foreach (var att in attachments)
                {
                    if (att.Content.Length < _largeAttachmentThresholdBytes)
                    {
                        string attUrl = $"{_graphBaseUrl}/users/{escapedSender}/messages/{escapedDraftId}/attachments";
                        var smallPayload = BuildInlineAttachmentObject(att);
                        using var attResp = await SendJsonRequestAsync(HttpMethod.Post, attUrl, accessToken, smallPayload)
                            .ConfigureAwait(false);
                        await EnsureGraphSuccessAsync(attResp, "addAttachment").ConfigureAwait(false);
                    }
                    else
                    {
                        await UploadLargeAttachmentAsync(escapedSender, escapedDraftId, accessToken, att)
                            .ConfigureAwait(false);
                    }
                }

                // Step 3: Send the completed draft
                string sendUrl = $"{_graphBaseUrl}/users/{escapedSender}/messages/{escapedDraftId}/send";
                using var sendResp = await SendEmptyPostAsync(sendUrl, accessToken).ConfigureAwait(false);
                await EnsureGraphSuccessAsync(sendResp, "sendDraft").ConfigureAwait(false);
                return $"Graph API Draft+UploadSession Sent (HTTP {(int)sendResp.StatusCode}, Attachments={attachments.Count})";
            }
            catch
            {
                // Best-effort cleanup so failed uploads don't leave orphan drafts in the service mailbox
                await BestEffortDeleteDraftAsync(escapedSender, escapedDraftId, accessToken).ConfigureAwait(false);
                throw;
            }
        }

        private async Task UploadLargeAttachmentAsync(
            string escapedSender,
            string escapedDraftId,
            string accessToken,
            AttachmentData attachment)
        {
            string sessionUrl = $"{_graphBaseUrl}/users/{escapedSender}/messages/{escapedDraftId}/attachments/createUploadSession";
            var sessionPayload = new Dictionary<string, object?>
            {
                ["AttachmentItem"] = new Dictionary<string, object?>
                {
                    ["attachmentType"] = "file",
                    ["name"] = attachment.FileName,
                    ["size"] = attachment.Content.Length,
                    ["contentType"] = attachment.ContentType
                }
            };

            string uploadUrl;
            using (var sessionResp = await SendJsonRequestAsync(HttpMethod.Post, sessionUrl, accessToken, sessionPayload)
                .ConfigureAwait(false))
            {
                await EnsureGraphSuccessAsync(sessionResp, "createUploadSession").ConfigureAwait(false);
                string body = await sessionResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("uploadUrl", out var urlEl) || string.IsNullOrWhiteSpace(urlEl.GetString()))
                {
                    throw new GraphApiException(sessionResp.StatusCode, "MissingUploadUrl",
                        $"Microsoft Graph did not return an uploadUrl for attachment '{attachment.FileName}'.");
                }
                uploadUrl = urlEl.GetString()!;
            }

            long totalLength = attachment.Content.Length;
            long offset = 0;

            while (offset < totalLength)
            {
                int chunkLength = (int)Math.Min(_uploadChunkSizeBytes, totalLength - offset);
                long rangeEnd = offset + chunkLength - 1;

                using var chunkReq = new HttpRequestMessage(HttpMethod.Put, uploadUrl);
                var chunkContent = new ByteArrayContent(attachment.Content, (int)offset, chunkLength);
                chunkContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                chunkContent.Headers.ContentRange = new ContentRangeHeaderValue(offset, rangeEnd, totalLength);
                chunkReq.Content = chunkContent;
                // Note: Do NOT attach Authorization header to pre-authenticated Graph uploadUrl endpoints

                using var chunkResp = await _httpClient.SendAsync(chunkReq).ConfigureAwait(false);
                await EnsureGraphSuccessAsync(chunkResp, $"uploadChunk({attachment.FileName})").ConfigureAwait(false);

                offset += chunkLength;
            }
        }

        private async Task BestEffortDeleteDraftAsync(string escapedSender, string escapedDraftId, string accessToken)
        {
            try
            {
                string deleteUrl = $"{_graphBaseUrl}/users/{escapedSender}/messages/{escapedDraftId}";
                using var req = new HttpRequestMessage(HttpMethod.Delete, deleteUrl);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var _ = await _httpClient.SendAsync(req).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup failure so the original upload/send exception is preserved
            }
        }

        private async Task<HttpResponseMessage> SendJsonRequestAsync(
            HttpMethod method,
            string url,
            string accessToken,
            object payload)
        {
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            using var req = new HttpRequestMessage(method, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return await _httpClient.SendAsync(req).ConfigureAwait(false);
        }

        private async Task<HttpResponseMessage> SendEmptyPostAsync(string url, string accessToken)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return await _httpClient.SendAsync(req).ConfigureAwait(false);
        }

        private static async Task EnsureGraphSuccessAsync(HttpResponseMessage response, string operation)
        {
            if (response.IsSuccessStatusCode) return;

            string rawBody = "";
            try
            {
                rawBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            catch { }

            string errorCode = "";
            string errorMessage = "";
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    if (doc.RootElement.TryGetProperty("error", out var errEl))
                    {
                        if (errEl.TryGetProperty("code", out var codeEl))
                            errorCode = codeEl.GetString() ?? "";
                        if (errEl.TryGetProperty("message", out var msgEl))
                            errorMessage = msgEl.GetString() ?? "";
                    }
                }
                catch
                {
                    errorMessage = rawBody.Length > 300 ? rawBody.Substring(0, 300) : rawBody;
                }
            }

            TimeSpan? retryAfter = null;
            if (response.Headers.RetryAfter != null)
            {
                if (response.Headers.RetryAfter.Delta.HasValue)
                    retryAfter = response.Headers.RetryAfter.Delta.Value;
                else if (response.Headers.RetryAfter.Date.HasValue)
                {
                    var diff = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                    if (diff > TimeSpan.Zero) retryAfter = diff;
                }
            }

            string detail = string.IsNullOrWhiteSpace(errorMessage)
                ? response.ReasonPhrase ?? $"HTTP {(int)response.StatusCode}"
                : errorMessage;
            string codeSuffix = string.IsNullOrWhiteSpace(errorCode) ? "" : $" [{errorCode}]";

            throw new GraphApiException(
                response.StatusCode,
                errorCode,
                $"Microsoft Graph {operation} failed (HTTP {(int)response.StatusCode}){codeSuffix}: {detail}",
                retryAfter);
        }

        private static Dictionary<string, object?> BuildGraphMessageObject(
            MimeMessage message,
            bool includeInlineAttachments,
            List<AttachmentData>? attachments)
        {
            string htmlBody = message.HtmlBody ?? message.TextBody ?? "";
            string contentType = message.HtmlBody != null ? "HTML" : "Text";

            var msg = new Dictionary<string, object?>
            {
                ["subject"] = message.Subject ?? "",
                ["body"] = new Dictionary<string, object?>
                {
                    ["contentType"] = contentType,
                    ["content"] = htmlBody
                },
                ["toRecipients"] = ToRecipientList(message.To)
            };

            var ccList = ToRecipientList(message.Cc);
            if (ccList.Count > 0) msg["ccRecipients"] = ccList;

            var bccList = ToRecipientList(message.Bcc);
            if (bccList.Count > 0) msg["bccRecipients"] = bccList;

            // Preserve up to 5 custom X-* headers (Graph API limit)
            var customHeaders = new List<Dictionary<string, string>>();
            foreach (var h in message.Headers)
            {
                if (h.Field.StartsWith("X-", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(h.Value))
                {
                    customHeaders.Add(new Dictionary<string, string>
                    {
                        ["name"] = h.Field,
                        ["value"] = h.Value
                    });
                    if (customHeaders.Count >= 5) break;
                }
            }
            if (customHeaders.Count > 0)
            {
                msg["internetMessageHeaders"] = customHeaders;
            }

            if (includeInlineAttachments && attachments != null && attachments.Count > 0)
            {
                msg["attachments"] = attachments.Select(BuildInlineAttachmentObject).ToList();
            }

            return msg;
        }

        private static Dictionary<string, object?> BuildInlineAttachmentObject(AttachmentData att) => new()
        {
            ["@odata.type"] = "#microsoft.graph.fileAttachment",
            ["name"] = att.FileName,
            ["contentType"] = att.ContentType,
            ["contentBytes"] = Convert.ToBase64String(att.Content)
        };

        private static List<Dictionary<string, object?>> ToRecipientList(InternetAddressList list)
        {
            var result = new List<Dictionary<string, object?>>();
            foreach (var mailbox in list.Mailboxes)
            {
                if (string.IsNullOrWhiteSpace(mailbox.Address)) continue;
                var emailAddress = new Dictionary<string, object?>
                {
                    ["address"] = mailbox.Address
                };
                if (!string.IsNullOrWhiteSpace(mailbox.Name))
                {
                    emailAddress["name"] = mailbox.Name;
                }
                result.Add(new Dictionary<string, object?> { ["emailAddress"] = emailAddress });
            }
            return result;
        }

        private static List<AttachmentData> ExtractAttachments(MimeMessage message)
        {
            var list = new List<AttachmentData>();
            foreach (var attachment in message.Attachments)
            {
                if (attachment is MimePart part)
                {
                    using var ms = new MemoryStream();
                    part.Content.DecodeTo(ms);
                    string fileName = !string.IsNullOrWhiteSpace(part.FileName)
                        ? part.FileName
                        : "attachment.pdf";
                    string mimeType = !string.IsNullOrWhiteSpace(part.ContentType?.MimeType)
                        ? part.ContentType.MimeType
                        : "application/pdf";
                    list.Add(new AttachmentData(fileName, mimeType, ms.ToArray()));
                }
            }
            return list;
        }

        private sealed record AttachmentData(string FileName, string ContentType, byte[] Content);
    }
}
