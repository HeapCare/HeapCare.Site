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
    public async Task RealPostgres_ConcurrentClaim_UniqueFencingToken_BlocksStaleWorker()
    {
        var connString = GetConnString();
        if (string.IsNullOrWhiteSpace(connString)) return;

        var repo = CreateRepo(connString);
        var now = DateTimeOffset.UtcNow;
        var (outboxId, _) = await SeedOneAsync(repo, now);

        // Two racing workers try to claim the same message — exactly one wins.
        var claims = await Task.WhenAll(
            repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(2), "worker-a", now),
            repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(2), "worker-b", now));
        Assert.Equal(1, claims[0].Count + claims[1].Count);
        var first = claims[0].Count == 1 ? claims[0][0] : claims[1][0];
        Assert.Equal(EmailDeliveryStatus.Processing, first.Status);
        Assert.Equal(1, first.AttemptCount);
        Assert.NotNull(first.ClaimToken);

        // Lease expires -> worker-c reclaims with a NEW unique claim_token and attempt_count == 2.
        var afterLease = now.AddMinutes(3);
        var recovered = await repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(2), "worker-c", afterLease);
        Assert.Single(recovered);
        var second = recovered[0];
        Assert.Equal("worker-c", second.ClaimedBy);
        Assert.Equal(2, second.AttemptCount);
        Assert.NotNull(second.ClaimToken);
        Assert.NotEqual(first.ClaimToken, second.ClaimToken);

        // STALE worker (old token) MUST NOT mark it Sent or Failed!
        Assert.False(await repo.MarkOutboxSentAsync(outboxId, first.ClaimToken!.Value, "stale-msg", afterLease));
        Assert.False(await repo.MarkOutboxFailedAsync(outboxId, first.ClaimToken!.Value, "stale-err", afterLease.AddMinutes(5)));

        // Current worker with valid token succeeds once.
        Assert.True(await repo.MarkOutboxSentAsync(outboxId, second.ClaimToken!.Value, "gmail-pg-ok", afterLease));
        Assert.False(await repo.MarkOutboxSentAsync(outboxId, second.ClaimToken!.Value, "dup-msg", afterLease));

        // Sent message can never be re-claimed.
        Assert.Empty(await repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(2), "worker-d", afterLease.AddMinutes(10)));
    }

    [Fact]
    public async Task RealPostgres_RepeatedCrashes_HitMaxAttemptsBoundary_AndFailureDoesNotDoubleCount()
    {
        var connString = GetConnString();
        if (string.IsNullOrWhiteSpace(connString)) return;

        var repo = CreateRepo(connString);
        var now = DateTimeOffset.UtcNow;
        var (outboxId, _) = await SeedOneAsync(repo, now);

        // Simulate 4 worker crashes (lease expires without calling Mark*).
        var t = now;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var claimed = await repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(1), $"crash-{attempt}", t);
            Assert.Single(claimed);
            Assert.Equal(attempt, claimed[0].AttemptCount);
            t = t.AddMinutes(2);
        }

        // 5th attempt fails explicitly -> attempt_count MUST remain 5 (NOT double-counted to 6).
        var fifth = await repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(1), "worker-5", t);
        Assert.Single(fifth);
        Assert.Equal(5, fifth[0].AttemptCount);
        Assert.True(await repo.MarkOutboxFailedAsync(outboxId, fifth[0].ClaimToken!.Value, "smtp-never-used-gmail-500", t.AddMinutes(1)));

        // 6th attempt MUST be blocked by MaxAttempts = 5.
        var sixth = await repo.ClaimOutboxBatchAsync([outboxId], 5, TimeSpan.FromMinutes(1), "worker-6", t.AddHours(2));
        Assert.Empty(sixth);
    }

    [Fact]
    public async Task RealPostgres_FullDemoSubmission_PersistsAndSendsOnce()
    {
        var connString = GetConnString();
        if (string.IsNullOrWhiteSpace(connString)) return;

        var repo = CreateRepo(connString);
        var sent = new List<EmailMessage>();
        var sender = new DelegateEmailSender(msg =>
        {
            sent.Add(msg);
            return Task.FromResult(new EmailSendResult(true, ExternalMessageId: $"pg-msg-{sent.Count}"));
        });

        var svc = new EnquirySubmissionService(
            repo, sender, new AlwaysAllowTurnstile(), new SlidingWindowSubmissionThrottle(5, 10),
            Options.Create(new GmailOptions { Enabled = true, SenderAddress = "heapcare@gmail.com", AdminRecipient = "heapcare@gmail.com" }),
            NullLogger<EnquirySubmissionService>.Instance);

        var res = await svc.SubmitDemoAsync(new DemoEnquiryFormModel
        {
            FullName = "Dr. PG Verified", OrganizationName = "Postgres Test Hospital",
            WorkEmail = "dr.pg@example.com", Message = $"Real Postgres E2E {Guid.NewGuid():N}",
            PrivacyConsentAccepted = true
        }, "198.51.100.7");

        Assert.True(res.Succeeded);
        Assert.Equal(2, sent.Count);
        Assert.Equal(0, await svc.ProcessPendingOutboxAsync());
    }

    private static PostgresEnquiryRepository CreateRepo(string connString) =>
        new(Options.Create(new EnquiryStorageOptions { ConnectionString = connString, AutoInitializeSchema = true }),
            new ConfigurationBuilder().Build(),
            NullLogger<PostgresEnquiryRepository>.Instance);

    private static async Task<(Guid OutboxId, Guid EnquiryId)> SeedOneAsync(PostgresEnquiryRepository repo, DateTimeOffset now)
    {
        var enquiry = new StoredEnquiry(
            Guid.NewGuid(), $"HC-PG-{Guid.NewGuid():N}"[..16].ToUpperInvariant(), EnquiryKind.Contact,
            "PG Integration Tester", "pgtest@example.com", null, null, null, null,
            "Hardening Test", "Testing claim tokens & retry accounting.", true, now, $"idem-pg-{Guid.NewGuid():N}");
        var outboxId = Guid.NewGuid();
        var outbox = new List<EmailOutboxEntry>
        {
            new(outboxId, enquiry.Id, enquiry.ReferenceNumber, EmailMessageKind.AdminNotification,
                "heapcare@gmail.com", "pgtest@example.com", "[HeapCare] New Website Enquiry",
                "<p>Admin</p>", "Admin", EmailDeliveryStatus.Pending, 0, now, null, null, null)
        };
        Assert.True(await repo.SaveEnquiryWithOutboxAsync(enquiry, outbox));
        return (outboxId, enquiry.Id);
    }

    private sealed class DelegateEmailSender(Func<EmailMessage, Task<EmailSendResult>> fn) : IEmailSender
    {
        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default) => fn(message);
    }

    private sealed class AlwaysAllowTurnstile : ITurnstileVerifier
    {
        public bool IsEnabled => false;
        public string SiteKey => string.Empty;
        public Task<bool> VerifyAsync(string? token, string? remoteIp, string? expectedAction = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
