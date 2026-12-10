using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AutoEmailer;
using MimeKit;

namespace SFTAutoSendingEmail.Tests;

public class MicrosoftGraphTransportTests
{
    private sealed class FakeTokenProvider : IOAuthTokenProvider
    {
        public int CallCount { get; private set; }
        public string LastScope { get; private set; } = "";
        public string TokenToReturn { get; set; } = "fake-bearer-token-123";

        public Task<string> AcquireTokenAsync(
            string tenantId,
            string clientId,
            string clientSecret,
            string scope,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastScope = scope;
            return Task.FromResult(TokenToReturn);
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        string Url,
        string? AuthorizationHeader,
        string? ContentRangeHeader,
        string BodyText,
        byte[] BodyBytes);

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, byte[], HttpResponseMessage> _responder;
        public List<CapturedRequest> Requests { get; } = new();

        public FakeHttpHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] bytes = request.Content != null
                ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                : Array.Empty<byte>();

            string text = bytes.Length > 0 && (request.Content?.Headers.ContentType?.MediaType?.Contains("json") == true)
                ? Encoding.UTF8.GetString(bytes)
                : "";

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentRange?.ToString(),
                text,
                bytes));

            return _responder(request, bytes);
        }
    }

    private static SmtpConfig CreateGraphConfig(string? graphSenderOverride = null) => new()
    {
        TransportMode = EmailTransportMode.MicrosoftGraph,
        OAuthTenantId = "tenant-001",
        OAuthClientId = "client-001",
        OAuthClientSecret = "secret-001",
        FromName = "HIPO Mailer",
        FromAddress = "mailer@contoso.com",
        GraphSenderUser = graphSenderOverride ?? "",
        GraphSaveToSentItems = true
    };

    private static MimeMessage CreateSampleMimeMessage(params (string FileName, byte[] Content)[] attachments)
    {
        var msg = new MimeMessage();
        msg.Headers.Add("X-Mailer", "HIPO Docs Dynamic Email Engine");
        msg.Headers.Add("X-Report-Profile", "ML01-INV");
        msg.Headers.Add("X-Report-Site", "ML01");
        msg.From.Add(new MailboxAddress("HIPO Mailer", "mailer@contoso.com"));
        msg.To.Add(new MailboxAddress("Customer", "customer@client.com"));
        msg.Cc.Add(new MailboxAddress("", "cc@contoso.com"));
        msg.Bcc.Add(new MailboxAddress("", "audit@contoso.com"));
        msg.Subject = "Invoice INV-1001";

        var builder = new BodyBuilder { HtmlBody = "<h1>Invoice INV-1001</h1>" };
        foreach (var (name, data) in attachments)
        {
            builder.Attachments.Add(name, data, new ContentType("application", "pdf"));
        }
        msg.Body = builder.ToMessageBody();
        return msg;
    }

    [Fact]
    public async Task SendAsync_SmallAttachment_PostsSendMailWithHeadersAndBase64Attachment()
    {
        var tokenProvider = new FakeTokenProvider();
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var http = new HttpClient(handler);
        var transport = new MicrosoftGraphTransport(tokenProvider, http, politeDelayMs: 0);

        byte[] pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4 small invoice content");
        var mime = CreateSampleMimeMessage(("INV-1001.pdf", pdfBytes));

        string response = await transport.SendAsync(CreateGraphConfig(), mime);

        Assert.Contains("202", response);
        Assert.Equal(1, tokenProvider.CallCount);
        Assert.Equal(OAuthScopes.Graph, tokenProvider.LastScope);
        Assert.Single(handler.Requests);

        var req = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://graph.microsoft.com/v1.0/users/mailer%40contoso.com/sendMail", req.Url);
        Assert.Equal("Bearer fake-bearer-token-123", req.AuthorizationHeader);

        using var doc = JsonDocument.Parse(req.BodyText);
        Assert.True(doc.RootElement.GetProperty("saveToSentItems").GetBoolean());
        var msg = doc.RootElement.GetProperty("message");
        Assert.Equal("Invoice INV-1001", msg.GetProperty("subject").GetString());
        Assert.Equal("HTML", msg.GetProperty("body").GetProperty("contentType").GetString());
        Assert.Equal("<h1>Invoice INV-1001</h1>", msg.GetProperty("body").GetProperty("content").GetString());
        Assert.Equal("customer@client.com", msg.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.Equal("cc@contoso.com", msg.GetProperty("ccRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.Equal("audit@contoso.com", msg.GetProperty("bccRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());

        var headers = msg.GetProperty("internetMessageHeaders");
        Assert.Equal(3, headers.GetArrayLength());

        var att = msg.GetProperty("attachments")[0];
        Assert.Equal("#microsoft.graph.fileAttachment", att.GetProperty("@odata.type").GetString());
        Assert.Equal("INV-1001.pdf", att.GetProperty("name").GetString());
        Assert.Equal(Convert.ToBase64String(pdfBytes), att.GetProperty("contentBytes").GetString());
    }

    [Fact]
    public async Task SendAsync_UsesGraphSenderUserOverride_WhenConfigured()
    {
        var tokenProvider = new FakeTokenProvider();
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var http = new HttpClient(handler);
        var transport = new MicrosoftGraphTransport(tokenProvider, http, politeDelayMs: 0);

        var mime = CreateSampleMimeMessage(("doc.pdf", Encoding.ASCII.GetBytes("%PDF-1.4")));
        await transport.SendAsync(CreateGraphConfig("svc-hipo@contoso.com"), mime);

        Assert.Single(handler.Requests);
        Assert.Equal("https://graph.microsoft.com/v1.0/users/svc-hipo%40contoso.com/sendMail", handler.Requests[0].Url);
    }

    [Fact]
    public async Task SendAsync_LargeAttachment_UsesDraftUploadSessionAndChunkedPut()
    {
        var tokenProvider = new FakeTokenProvider();
        var handler = new FakeHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Post && url.EndsWith("/messages"))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"id":"draft-999"}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && url.EndsWith("/attachments/createUploadSession"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"uploadUrl":"https://outlook.office365.com/upload/session-abc"}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && url == "https://outlook.office365.com/upload/session-abc")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.Method == HttpMethod.Post && url.EndsWith("/messages/draft-999/attachments"))
            {
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Post && url.EndsWith("/messages/draft-999/send"))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        using var http = new HttpClient(handler);
        // Use small threshold (100 bytes) and chunk size (40 bytes) so test stays fast & deterministic
        var transport = new MicrosoftGraphTransport(
            tokenProvider,
            http,
            politeDelayMs: 0,
            largeAttachmentThresholdBytes: 100,
            uploadChunkSizeBytes: 40);

        byte[] smallPdf = new byte[30];
        byte[] largePdf = new byte[105];
        for (int i = 0; i < largePdf.Length; i++) largePdf[i] = (byte)(i % 251);

        var mime = CreateSampleMimeMessage(("small.pdf", smallPdf), ("large.pdf", largePdf));
        string result = await transport.SendAsync(CreateGraphConfig(), mime);

        Assert.Contains("Draft+UploadSession Sent", result);

        // Expected sequence:
        // 1. POST /messages (create draft)
        // 2. POST /messages/draft-999/attachments (small.pdf)
        // 3. POST /messages/draft-999/attachments/createUploadSession (large.pdf)
        // 4-6. PUT uploadUrl (3 chunks: 0-39/105, 40-79/105, 80-104/105) — NO Authorization header!
        // 7. POST /messages/draft-999/send
        Assert.Equal(7, handler.Requests.Count);
        Assert.EndsWith("/messages", handler.Requests[0].Url);
        Assert.EndsWith("/messages/draft-999/attachments", handler.Requests[1].Url);
        Assert.EndsWith("/messages/draft-999/attachments/createUploadSession", handler.Requests[2].Url);

        Assert.Equal(HttpMethod.Put, handler.Requests[3].Method);
        Assert.Null(handler.Requests[3].AuthorizationHeader);
        Assert.Equal("bytes 0-39/105", handler.Requests[3].ContentRangeHeader);

        Assert.Equal("bytes 40-79/105", handler.Requests[4].ContentRangeHeader);
        Assert.Null(handler.Requests[4].AuthorizationHeader);

        Assert.Equal("bytes 80-104/105", handler.Requests[5].ContentRangeHeader);
        Assert.Null(handler.Requests[5].AuthorizationHeader);

        Assert.EndsWith("/messages/draft-999/send", handler.Requests[6].Url);
    }

    [Fact]
    public async Task SendAsync_LargeAttachmentUploadFailure_DeletesOrphanDraftAndThrows()
    {
        var tokenProvider = new FakeTokenProvider();
        var handler = new FakeHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Post && url.EndsWith("/messages"))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"id":"draft-fail-1"}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && url.EndsWith("/createUploadSession"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"uploadUrl":"https://outlook.office365.com/upload/fail-session"}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":{"code":"ServiceUnavailable","message":"Temporary outage"}}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Delete && url.EndsWith("/messages/draft-fail-1"))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        using var http = new HttpClient(handler);
        var transport = new MicrosoftGraphTransport(
            tokenProvider, http, politeDelayMs: 0, largeAttachmentThresholdBytes: 50, uploadChunkSizeBytes: 50);

        var mime = CreateSampleMimeMessage(("huge.pdf", new byte[80]));

        var ex = await Assert.ThrowsAsync<GraphApiException>(() => transport.SendAsync(CreateGraphConfig(), mime));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal("ServiceUnavailable", ex.GraphErrorCode);

        // Verify DELETE cleanup was issued for the orphan draft
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Delete && r.Url.EndsWith("/messages/draft-fail-1"));
    }

    [Fact]
    public async Task SendAsync_GraphError429_ParsesErrorCodeAndRetryAfterHeader()
    {
        var tokenProvider = new FakeTokenProvider();
        var handler = new FakeHttpHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":"ApplicationThrottled","message":"Too many requests"}}""", Encoding.UTF8, "application/json")
            };
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return resp;
        });

        using var http = new HttpClient(handler);
        var transport = new MicrosoftGraphTransport(tokenProvider, http, politeDelayMs: 0);

        var mime = CreateSampleMimeMessage(("doc.pdf", Encoding.ASCII.GetBytes("%PDF-1.4")));

        var ex = await Assert.ThrowsAsync<GraphApiException>(() => transport.SendAsync(CreateGraphConfig(), mime));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal("ApplicationThrottled", ex.GraphErrorCode);
        Assert.Equal(TimeSpan.FromSeconds(45), ex.RetryAfter);
    }
}
