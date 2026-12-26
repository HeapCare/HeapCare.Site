using System.Net;
using System.Text;
using System.Text.Json;
using HeapCare.Site.Services.Email;
using HeapCare.Site.Services.Enquiries;
using HeapCare.Site.Services.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HeapCare.Site.Tests;

public sealed class GmailApiAndEnquiryTests
{
    private static GmailOptions EnabledGmailOptions() => new()
    {
        Enabled = true,
        ClientId = "test-client-id.apps.googleusercontent.com",
        ClientSecret = "test-client-secret",
        RefreshToken = "test-refresh-token",
        SenderAddress = "heapcare@gmail.com",
        SenderName = "HeapCare",
        AdminRecipient = "heapcare@gmail.com",
        TokenEndpoint = "https://oauth2.googleapis.com/token",
        SendEndpoint = "https://gmail.googleapis.com/gmail/v1/users/me/messages/send"
    };

    private static EnquirySubmissionService CreateService(
        FakeEnquiryRepository repo,
        IEmailSender emailSender,
        ITurnstileVerifier? turnstile = null,
        IEnquirySubmissionThrottle? throttle = null,
        GmailOptions? options = null) =>
        new(
            repo,
            emailSender,
            turnstile ?? new StubTurnstileVerifier(true),
            throttle ?? new SlidingWindowSubmissionThrottle(maxRequests: 5, windowMinutes: 10),
            Options.Create(options ?? EnabledGmailOptions()),
            NullLogger<EnquirySubmissionService>.Instance);

    [Fact]
    public async Task ValidDemoRequest_PersistsAndSendsAdminAndVisitorEmailsWithReplyTo()
    {
        var repo = new FakeEnquiryRepository();
        var sender = new RecordingEmailSender();
        var svc = CreateService(repo, sender);

        var result = await svc.SubmitDemoAsync(new DemoEnquiryFormModel
        {
            FullName = "Dr. Asha Kulkarni",
            OrganizationName = "City Care Hospital",
            WorkEmail = "asha@citycare.example",
            PhoneNumber = "+91 9876543210",
            Designation = "Medical Director",
            AreasOfInterest = "OPD, Billing, Pharmacy",
            Message = "Looking to evaluate outpatient workflows.",
            PrivacyConsentAccepted = true
        }, "203.0.113.10");

        Assert.True(result.Succeeded);
        Assert.StartsWith("HC-DEMO-", result.ReferenceNumber);
        Assert.Single(repo.Enquiries);
        Assert.Equal(2, repo.Outbox.Count);
        Assert.All(repo.Outbox, o => Assert.Equal(EmailDeliveryStatus.Sent, o.Status));

        var adminMsg = Assert.Single(sender.Sent, m => m.Subject == "[HeapCare] New Demo Request");
        Assert.Equal("heapcare@gmail.com", adminMsg.ToAddress);
        Assert.Equal("asha@citycare.example", adminMsg.ReplyToAddress);
        Assert.Contains(result.ReferenceNumber!, adminMsg.HtmlBody);

        var visitorMsg = Assert.Single(sender.Sent, m => m.Subject == "We received your HeapCare demo request");
        Assert.Equal("asha@citycare.example", visitorMsg.ToAddress);
        Assert.Contains("does not represent a booked or confirmed meeting", visitorMsg.PlainTextBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("heapcare@gmail.com", visitorMsg.PlainTextBody);
    }

    [Fact]
    public async Task ValidContactSubmission_PersistsAndUsesCorrectAdminSubject()
    {
        var repo = new FakeEnquiryRepository();
        var sender = new RecordingEmailSender();
        var svc = CreateService(repo, sender);

        var result = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Rohan Desai",
            EmailAddress = "rohan@hospital.example",
            Subject = "Architecture question",
            Message = "Could you share more details on deployment options?",
            PrivacyConsentAccepted = true
        }, "203.0.113.11");

        Assert.True(result.Succeeded);
        Assert.StartsWith("HC-ENQ-", result.ReferenceNumber);
        var adminMsg = Assert.Single(sender.Sent, m => m.Subject == "[HeapCare] New Website Enquiry");
        Assert.Equal("heapcare@gmail.com", adminMsg.ToAddress);
        Assert.Equal("rohan@hospital.example", adminMsg.ReplyToAddress);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("")]
    [InlineData("bad@email\r\nBcc:evil@attacker.example")]
    public async Task InvalidEmail_IsRejected(string email)
    {
        var repo = new FakeEnquiryRepository();
        var svc = CreateService(repo, new RecordingEmailSender());

        var res = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Test User",
            EmailAddress = email,
            Subject = "Valid subject",
            Message = "This is a valid message body.",
            PrivacyConsentAccepted = true
        }, "203.0.113.12");

        Assert.False(res.Succeeded);
        Assert.Empty(repo.Enquiries);
    }

    [Fact]
    public async Task MissingMandatoryFieldsAndPrivacyConsent_AreRejected()
    {
        var repo = new FakeEnquiryRepository();
        var svc = CreateService(repo, new RecordingEmailSender());

        var missingOrg = await svc.SubmitDemoAsync(new DemoEnquiryFormModel
        {
            FullName = "A B",
            OrganizationName = "",
            WorkEmail = "ab@example.com",
            PrivacyConsentAccepted = true
        }, "203.0.113.13");
        Assert.False(missingOrg.Succeeded);

        var noConsent = await svc.SubmitDemoAsync(new DemoEnquiryFormModel
        {
            FullName = "A B",
            OrganizationName = "Hospital X",
            WorkEmail = "ab@example.com",
            PrivacyConsentAccepted = false
        }, "203.0.113.13");
        Assert.False(noConsent.Succeeded);
        Assert.Empty(repo.Enquiries);
    }

    [Fact]
    public void EmailTemplate_EncodesHtmlAndStripsHeaderInjection()
    {
        var enquiry = new StoredEnquiry(
            Guid.NewGuid(), "HC-ENQ-20261226-ABC123", EnquiryKind.Contact,
            "<script>alert(1)</script>", "visitor@example.com",
            null, null, null, null,
            "Hello\r\nBcc: attacker@evil.example",
            "<b>Payload</b>", true, DateTimeOffset.UtcNow, "idem-1");

        var (subject, html, _) = EmailMessageBuilder.BuildAdminNotification(enquiry);
        Assert.DoesNotContain("\r", subject);
        Assert.DoesNotContain("\n", subject);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);

        var raw = EmailMessageBuilder.BuildRawMimeMessage(
            "heapcare@gmail.com", "HeapCare", "heapcare@gmail.com",
            "visitor@example.com", "Hello\r\nBcc: evil@example.com", "Plain", "<p>Html</p>");
        var decoded = Encoding.UTF8.GetString(DecodeBase64Url(raw));
        Assert.Contains("From: \"HeapCare\" <heapcare@gmail.com>", decoded);
        Assert.Contains("Reply-To: visitor@example.com", decoded);
        Assert.DoesNotContain("\r\nBcc:", decoded);
    }

    [Fact]
    public async Task GmailApiEmailSender_RefreshesTokenAndSendsBase64UrlPayload()
    {
        string? sentAuth = null;
        string? sentBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.Host == "oauth2.googleapis.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"ya29.mock\",\"expires_in\":3600}", Encoding.UTF8, "application/json")
                };
            }
            sentAuth = req.Headers.Authorization?.ToString();
            sentBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"gmail-msg-123\"}", Encoding.UTF8, "application/json")
            };
        });

        var sender = new GmailApiEmailSender(new HttpClient(handler), Options.Create(EnabledGmailOptions()), NullLogger<GmailApiEmailSender>.Instance);
        var result = await sender.SendAsync(new EmailMessage(
            "heapcare@gmail.com", "[HeapCare] New Demo Request", "<p>Hi</p>", "Hi", "visitor@example.com", "HC-DEMO-1"));

        Assert.True(result.Succeeded);
        Assert.Equal("gmail-msg-123", result.ExternalMessageId);
        Assert.Equal("Bearer ya29.mock", sentAuth);
        using var doc = JsonDocument.Parse(sentBody!);
        var raw = doc.RootElement.GetProperty("raw").GetString()!;
        var mime = Encoding.UTF8.GetString(DecodeBase64Url(raw));
        Assert.Contains("Reply-To: visitor@example.com", mime);
        Assert.Contains("To: heapcare@gmail.com", mime);
    }

    [Fact]
    public async Task GmailAuthFailure_ReturnsFailureWithoutThrowingOrLosingEnquiry()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":\"invalid_grant\"}", Encoding.UTF8, "application/json")
        }));

        var repo = new FakeEnquiryRepository();
        var sender = new GmailApiEmailSender(new HttpClient(handler), Options.Create(EnabledGmailOptions()), NullLogger<GmailApiEmailSender>.Instance);
        var svc = CreateService(repo, sender);

        var res = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Priya Nair",
            EmailAddress = "priya@example.com",
            Subject = "Demo inquiry",
            Message = "Please reach out regarding our hospital.",
            PrivacyConsentAccepted = true
        }, "203.0.113.14");

        Assert.True(res.Succeeded);
        Assert.Single(repo.Enquiries);
        Assert.All(repo.Outbox, o => Assert.Equal(EmailDeliveryStatus.Failed, o.Status));
        Assert.All(repo.Outbox, o => Assert.Equal(1, o.AttemptCount));
    }

    [Fact]
    public async Task GmailDeliveryFailure_CanBeRetriedSuccessfully()
    {
        var repo = new FakeEnquiryRepository();
        var flakySender = new RecordingEmailSender { ShouldFail = true };
        var svc = CreateService(repo, flakySender);

        var res = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Kiran Patel",
            EmailAddress = "kiran@example.com",
            Subject = "Retry test",
            Message = "Testing outbox retry after delivery error.",
            PrivacyConsentAccepted = true
        }, "203.0.113.15");

        Assert.True(res.Succeeded);
        Assert.All(repo.Outbox, o => Assert.Equal(EmailDeliveryStatus.Failed, o.Status));

        // Simulate retry window elapsed and provider recovered
        foreach (var o in repo.Outbox) o.NextAttemptUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        flakySender.ShouldFail = false;

        var sent = await svc.ProcessPendingOutboxAsync();
        Assert.Equal(2, sent);
        Assert.All(repo.Outbox, o => Assert.Equal(EmailDeliveryStatus.Sent, o.Status));
    }

    [Fact]
    public async Task SameEmailSameSubjectDifferentMessage_AreBothAccepted()
    {
        var repo = new FakeEnquiryRepository();
        var sender = new RecordingEmailSender();
        var svc = CreateService(repo, sender);

        var first = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Dr. Neha Verma",
            EmailAddress = "neha@hospital.example",
            Subject = "Follow-up",
            Message = "First distinct enquiry about outpatient queue workflows.",
            PrivacyConsentAccepted = true
        }, "203.0.113.18");

        var second = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Dr. Neha Verma",
            EmailAddress = "neha@hospital.example",
            Subject = "Follow-up",
            Message = "Second distinct enquiry about billing receipt templates.",
            PrivacyConsentAccepted = true
        }, "203.0.113.18");

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.False(first.IsDuplicate);
        Assert.False(second.IsDuplicate);
        Assert.NotEqual(first.ReferenceNumber, second.ReferenceNumber);
        Assert.Equal(2, repo.Enquiries.Count);
        Assert.Equal(4, sender.Sent.Count);
    }

    [Fact]
    public void Throttle_EnforcesGlobalCapAndMaxTrackedKeys_AgainstRotatingEmails()
    {
        var now = DateTimeOffset.UtcNow;
        var throttle = new SlidingWindowSubmissionThrottle(maxRequests: 5, windowMinutes: 10, maxGlobalRequests: 3, maxTrackedKeys: 2);

        Assert.True(throttle.TryAcquire("email:a@example.com", now));
        Assert.True(throttle.TryAcquire("email:b@example.com", now));
        // Third distinct key exceeds maxTrackedKeys (2) -> blocked fail-closed
        Assert.False(throttle.TryAcquire("email:c@example.com", now));
        // Existing key still allowed up to global cap (3)
        Assert.True(throttle.TryAcquire("email:a@example.com", now));
        // Global cap (3) reached -> blocked even for existing key
        Assert.False(throttle.TryAcquire("email:a@example.com", now));
    }

    [Fact]
    public async Task DuplicateSubmission_ReturnsExistingReferenceWithoutResending()
    {
        var repo = new FakeEnquiryRepository();
        var sender = new RecordingEmailSender();
        var svc = CreateService(repo, sender);

        var model = new DemoEnquiryFormModel
        {
            FullName = "Dr. Meera Joshi",
            OrganizationName = "Metro Health",
            WorkEmail = "meera@metro.example",
            PrivacyConsentAccepted = true
        };

        var first = await svc.SubmitDemoAsync(model, "203.0.113.16");
        var second = await svc.SubmitDemoAsync(model, "203.0.113.16");

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.True(second.IsDuplicate);
        Assert.Equal(first.ReferenceNumber, second.ReferenceNumber);
        Assert.Single(repo.Enquiries);
        Assert.Equal(2, sender.Sent.Count);
    }

    [Fact]
    public async Task RateLimitAndTurnstileFailure_BlockSubmission()
    {
        var repo = new FakeEnquiryRepository();
        var throttle = new SlidingWindowSubmissionThrottle(maxRequests: 1, windowMinutes: 10);
        var svc = CreateService(repo, new RecordingEmailSender(), throttle: throttle);

        var first = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "User One", EmailAddress = "u1@example.com", Subject = "One",
            Message = "First valid message body.", PrivacyConsentAccepted = true
        }, "203.0.113.20");
        var second = await svc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "User Two", EmailAddress = "u2@example.com", Subject = "Two",
            Message = "Second valid message body.", PrivacyConsentAccepted = true
        }, "203.0.113.20");

        Assert.True(first.Succeeded);
        Assert.False(second.Succeeded);
        Assert.True(second.IsRateLimited);

        var blockedTurnstileSvc = CreateService(repo, new RecordingEmailSender(), turnstile: new StubTurnstileVerifier(false));
        var tsFail = await blockedTurnstileSvc.SubmitContactAsync(new ContactEnquiryFormModel
        {
            FullName = "Bot User", EmailAddress = "bot@example.com", Subject = "Spam",
            Message = "Bot message that should fail Turnstile.", PrivacyConsentAccepted = true
        }, "203.0.113.21");
        Assert.False(tsFail.Succeeded);
    }

    [Fact]
    public async Task TurnstileVerifier_ValidatesSuccessHostnameAndAction()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var payload = "{\"success\":true,\"hostname\":\"heapcare.example\",\"action\":\"demo\"}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        });
        var verifier = new CloudflareTurnstileVerifier(
            new HttpClient(handler),
            Options.Create(new TurnstileOptions { Enabled = true, SiteKey = "site", SecretKey = "secret", ExpectedHostname = "heapcare.example" }),
            NullLogger<CloudflareTurnstileVerifier>.Instance);

        Assert.True(await verifier.VerifyAsync("tok", "203.0.113.1", expectedAction: "demo"));
        Assert.False(await verifier.VerifyAsync("tok", "203.0.113.1", expectedAction: "contact"));
        Assert.False(await verifier.VerifyAsync("", "203.0.113.1", expectedAction: "demo"));

        var wrongHostVerifier = new CloudflareTurnstileVerifier(
            new HttpClient(handler),
            Options.Create(new TurnstileOptions { Enabled = true, SiteKey = "site", SecretKey = "secret", ExpectedHostname = "other.example" }),
            NullLogger<CloudflareTurnstileVerifier>.Instance);
        Assert.False(await wrongHostVerifier.VerifyAsync("tok", "203.0.113.1", expectedAction: "demo"));
    }

    private static byte[] DecodeBase64Url(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }

    private sealed class StubTurnstileVerifier(bool result) : ITurnstileVerifier
    {
        public bool IsEnabled => false;
        public string SiteKey => string.Empty;
        public Task<bool> VerifyAsync(string? token, string? remoteIp, string? expectedAction = null, CancellationToken cancellationToken = default) => Task.FromResult(result);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public bool ShouldFail { get; set; }
        public List<EmailMessage> Sent { get; } = new();
        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
                return Task.FromResult(new EmailSendResult(false, ErrorCode: "MOCK_FAIL", ErrorSummary: "Simulated failure."));
            Sent.Add(message);
            return Task.FromResult(new EmailSendResult(true, ExternalMessageId: $"mock-{Sent.Count}"));
        }
    }

    private sealed class MutableOutbox
    {
        public EmailOutboxEntry Entry { get; set; } = default!;
        public EmailDeliveryStatus Status { get => Entry.Status; set => Entry = Entry with { Status = value }; }
        public int AttemptCount { get => Entry.AttemptCount; set => Entry = Entry with { AttemptCount = value }; }
        public DateTimeOffset NextAttemptUtc { get => Entry.NextAttemptUtc; set => Entry = Entry with { NextAttemptUtc = value }; }
    }

    private sealed class FakeEnquiryRepository : IEnquiryRepository
    {
        public bool IsConfigured => true;
        public List<StoredEnquiry> Enquiries { get; } = new();
        public List<MutableOutbox> Outbox { get; } = new();

        public Task<StoredEnquiry?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Enquiries.FirstOrDefault(e => e.IdempotencyKey == idempotencyKey));

        public Task<bool> SaveEnquiryWithOutboxAsync(StoredEnquiry enquiry, IReadOnlyList<EmailOutboxEntry> outboxEntries, CancellationToken cancellationToken = default)
        {
            if (Enquiries.Any(e => e.IdempotencyKey == enquiry.IdempotencyKey)) return Task.FromResult(false);
            Enquiries.Add(enquiry);
            foreach (var o in outboxEntries) Outbox.Add(new MutableOutbox { Entry = o });
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<EmailOutboxEntry>> ClaimOutboxBatchAsync(
            IReadOnlyCollection<Guid>? specificOutboxIds,
            int maxBatchSize,
            TimeSpan leaseDuration,
            string workerId,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default)
        {
            var claimed = Outbox
                .Where(o =>
                    (specificOutboxIds is null || specificOutboxIds.Count == 0 || specificOutboxIds.Contains(o.Entry.Id)) &&
                    ((o.Status is EmailDeliveryStatus.Pending or EmailDeliveryStatus.Failed && o.NextAttemptUtc <= nowUtc && o.AttemptCount < 5) ||
                     (o.Status == EmailDeliveryStatus.Processing && (o.Entry.LeaseUntilUtc is null || o.Entry.LeaseUntilUtc <= nowUtc) && o.AttemptCount < 5)))
                .OrderBy(o => o.NextAttemptUtc)
                .Take(maxBatchSize)
                .ToList();

            var leaseUntil = nowUtc.Add(leaseDuration);
            foreach (var row in claimed)
            {
                row.Entry = row.Entry with
                {
                    Status = EmailDeliveryStatus.Processing,
                    AttemptCount = row.Entry.AttemptCount + 1,
                    LeaseUntilUtc = leaseUntil,
                    ClaimedBy = workerId,
                    ClaimToken = Guid.NewGuid()
                };
            }

            return Task.FromResult<IReadOnlyList<EmailOutboxEntry>>(claimed.Select(r => r.Entry).ToList());
        }

        public Task<bool> MarkOutboxSentAsync(Guid outboxId, Guid claimToken, string? externalMessageId, DateTimeOffset sentAtUtc, CancellationToken cancellationToken = default)
        {
            var row = Outbox.SingleOrDefault(o => o.Entry.Id == outboxId && o.Entry.ClaimToken == claimToken && o.Status == EmailDeliveryStatus.Processing);
            if (row is null) return Task.FromResult(false);
            row.Entry = row.Entry with { Status = EmailDeliveryStatus.Sent, ExternalMessageId = externalMessageId, SentAtUtc = sentAtUtc, LastError = null, LeaseUntilUtc = null, ClaimedBy = null, ClaimToken = null };
            return Task.FromResult(true);
        }

        public Task<bool> MarkOutboxFailedAsync(Guid outboxId, Guid claimToken, string errorSummary, DateTimeOffset nextAttemptUtc, CancellationToken cancellationToken = default)
        {
            var row = Outbox.SingleOrDefault(o => o.Entry.Id == outboxId && o.Entry.ClaimToken == claimToken && o.Status == EmailDeliveryStatus.Processing);
            if (row is null) return Task.FromResult(false);
            row.Entry = row.Entry with { Status = EmailDeliveryStatus.Failed, LastError = errorSummary, NextAttemptUtc = nextAttemptUtc, LeaseUntilUtc = null, ClaimedBy = null, ClaimToken = null };
            return Task.FromResult(true);
        }
    }
}
