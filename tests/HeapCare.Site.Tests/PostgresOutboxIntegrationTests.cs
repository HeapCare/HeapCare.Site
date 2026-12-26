using HeapCare.Site.Services.Email;
using HeapCare.Site.Services.Enquiries;
using HeapCare.Site.Services.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HeapCare.Site.Tests;

public sealed class PostgresOutboxIntegrationTests
{
    private static string? GetConnString() =>
        Environment.GetEnvironmentVariable("TEST_POSTGRES_CONNECTION_STRING");

    [Fact]
    public async Task RealPostgres_ConcurrentClaim_SkipLocked_PreventsDoubleDispatch_AndRecoversExpiredLease()
    {
        var connString = GetConnString();
        if (string.IsNullOrWhiteSpace(connString))
        {
            // Skipped gracefully in unit-only local runs; ALWAYS executed in GitHub Actions CI with postgres:16-alpine.
            return;
        }

        var repo = new PostgresEnquiryRepository(
            Options.Create(new EnquiryStorageOptions { ConnectionString = connString, AutoInitializeSchema = true }),
            new ConfigurationBuilder().Build(),
            NullLogger<PostgresEnquiryRepository>.Instance);

        var now = DateTimeOffset.UtcNow;
        var enquiry = new StoredEnquiry(
            Guid.NewGuid(),
            $"HC-PG-{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
            EnquiryKind.Contact,
            "PG Integration Tester",
            "pgtest@example.com",
            null, null, null, null,
            "Concurrency Test",
            "Testing FOR UPDATE SKIP LOCKED atomic claim.",
            true,
            now,
            $"idem-pg-{Guid.NewGuid():N}");

        var outbox = new List<EmailOutboxEntry>
        {
            new(Guid.NewGuid(), enquiry.Id, enquiry.ReferenceNumber, EmailMessageKind.AdminNotification,
                "heapcare@gmail.com", "pgtest@example.com", "[HeapCare] New Website Enquiry",
                "<p>Admin</p>", "Admin", EmailDeliveryStatus.Pending, 0, now, null, null, null)
        };

        Assert.True(await repo.SaveEnquiryWithOutboxAsync(enquiry, outbox));

        // Simulate two concurrent workers trying to claim the same pending message.
        var claim1Task = repo.ClaimOutboxBatchAsync([outbox[0].Id], 5, TimeSpan.FromMinutes(2), "worker-a", now);
        var claim2Task = repo.ClaimOutboxBatchAsync([outbox[0].Id], 5, TimeSpan.FromMinutes(2), "worker-b", now);
        var claims = await Task.WhenAll(claim1Task, claim2Task);

        // Exactly ONE worker may claim the message while the lease is active!
        Assert.Equal(1, claims[0].Count + claims[1].Count);
        var won = claims[0].Count == 1 ? claims[0][0] : claims[1][0];
        Assert.Equal(EmailDeliveryStatus.Processing, won.Status);

        // After the lease expires, a retry worker MUST recover and re-claim it.
        var afterLease = now.AddMinutes(3);
        var recovered = await repo.ClaimOutboxBatchAsync([outbox[0].Id], 5, TimeSpan.FromMinutes(2), "worker-c", afterLease);
        Assert.Single(recovered);
        Assert.Equal("worker-c", recovered[0].ClaimedBy);

        await repo.MarkOutboxSentAsync(won.Id, "gmail-pg-ok", afterLease);

        // Once Sent, no worker can re-claim it.
        var afterSent = await repo.ClaimOutboxBatchAsync([outbox[0].Id], 5, TimeSpan.FromMinutes(2), "worker-d", afterLease.AddMinutes(10));
        Assert.Empty(afterSent);
    }

    [Fact]
    public async Task RealPostgres_FullDemoSubmission_PersistsAndSendsOnce()
    {
        var connString = GetConnString();
        if (string.IsNullOrWhiteSpace(connString))
        {
            return;
        }

        var repo = new PostgresEnquiryRepository(
            Options.Create(new EnquiryStorageOptions { ConnectionString = connString, AutoInitializeSchema = true }),
            new ConfigurationBuilder().Build(),
            NullLogger<PostgresEnquiryRepository>.Instance);

        var sent = new List<EmailMessage>();
        var sender = new DelegateEmailSender(msg =>
        {
            sent.Add(msg);
            return Task.FromResult(new EmailSendResult(true, ExternalMessageId: $"pg-msg-{sent.Count}"));
        });

        var svc = new EnquirySubmissionService(
            repo,
            sender,
            new AlwaysAllowTurnstile(),
            new SlidingWindowSubmissionThrottle(5, 10),
            Options.Create(new GmailOptions
            {
                Enabled = true,
                SenderAddress = "heapcare@gmail.com",
                AdminRecipient = "heapcare@gmail.com"
            }),
            NullLogger<EnquirySubmissionService>.Instance);

        var uniqueMsg = $"Real Postgres E2E {Guid.NewGuid():N}";
        var res = await svc.SubmitDemoAsync(new DemoEnquiryFormModel
        {
            FullName = "Dr. PG Verified",
            OrganizationName = "Postgres Test Hospital",
            WorkEmail = "dr.pg@example.com",
            Message = uniqueMsg,
            PrivacyConsentAccepted = true
        }, "198.51.100.7");

        Assert.True(res.Succeeded);
        Assert.False(res.IsDuplicate);
        Assert.Equal(2, sent.Count);

        // Subsequent background retry run must find ZERO messages to re-send.
        var retried = await svc.ProcessPendingOutboxAsync();
        Assert.Equal(0, retried);
    }

    private sealed class DelegateEmailSender(Func<EmailMessage, Task<EmailSendResult>> fn) : IEmailSender
    {
        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default) => fn(message);
    }

    private sealed class AlwaysAllowTurnstile : ITurnstileVerifier
    {
        public bool IsEnabled => false;
        public string SiteKey => string.Empty;
        public Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
