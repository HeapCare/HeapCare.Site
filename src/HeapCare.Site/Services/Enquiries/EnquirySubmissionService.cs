using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using HeapCare.Site.Services.Email;
using HeapCare.Site.Services.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HeapCare.Site.Services.Enquiries;

/// <summary>
/// Captures the client IP once during the initial HTTP request/circuit setup
/// so interactive Blazor Server events never rely on IHttpContextAccessor.
/// </summary>
public sealed class EnquiryClientContext
{
    public string? RemoteIp { get; set; }
}

public interface IEnquirySubmissionThrottle
{
    bool TryAcquire(string partitionKey, DateTimeOffset nowUtc);
}

/// <summary>
/// Bounded sliding-window throttle protecting both per-client-IP bursts
/// and global rotating-email floods without unbounded memory growth.
/// </summary>
public sealed class SlidingWindowSubmissionThrottle : IEnquirySubmissionThrottle
{
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _buckets = new();
    private readonly Queue<DateTimeOffset> _globalBucket = new();
    private readonly object _globalLock = new();
    private readonly int _maxRequestsPerKey;
    private readonly int _maxGlobalRequests;
    private readonly int _maxTrackedKeys;
    private readonly TimeSpan _window;
    private long _lastSweepTicks;

    public SlidingWindowSubmissionThrottle(
        int maxRequests = 5,
        int windowMinutes = 10,
        int maxGlobalRequests = 60,
        int maxTrackedKeys = 5000)
    {
        _maxRequestsPerKey = maxRequests;
        _maxGlobalRequests = maxGlobalRequests;
        _maxTrackedKeys = maxTrackedKeys;
        _window = TimeSpan.FromMinutes(windowMinutes);
    }

    public bool TryAcquire(string partitionKey, DateTimeOffset nowUtc)
    {
        SweepIfNeeded(nowUtc);

        lock (_globalLock)
        {
            while (_globalBucket.Count > 0 && nowUtc - _globalBucket.Peek() > _window)
                _globalBucket.Dequeue();
            if (_globalBucket.Count >= _maxGlobalRequests)
                return false;
        }

        var key = string.IsNullOrWhiteSpace(partitionKey) ? "anonymous" : partitionKey.Trim().ToLowerInvariant();
        if (_buckets.Count >= _maxTrackedKeys && !_buckets.ContainsKey(key))
        {
            // Fail-closed against cardinality-explosion attacks (rotating IPs/emails).
            return false;
        }

        var queue = _buckets.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && nowUtc - queue.Peek() > _window)
                queue.Dequeue();
            if (queue.Count >= _maxRequestsPerKey)
                return false;
            queue.Enqueue(nowUtc);
        }

        lock (_globalLock)
        {
            _globalBucket.Enqueue(nowUtc);
        }
        return true;
    }

    private void SweepIfNeeded(DateTimeOffset nowUtc)
    {
        var last = Interlocked.Read(ref _lastSweepTicks);
        var nowTicks = nowUtc.UtcTicks;
        if (last != 0 && nowTicks - last < TimeSpan.FromMinutes(2).Ticks) return;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, nowTicks, last) != last) return;

        foreach (var kvp in _buckets)
        {
            var isEmpty = false;
            lock (kvp.Value)
            {
                while (kvp.Value.Count > 0 && nowUtc - kvp.Value.Peek() > _window)
                    kvp.Value.Dequeue();
                isEmpty = kvp.Value.Count == 0;
            }
            if (isEmpty)
            {
                _buckets.TryRemove(kvp.Key, out _);
            }
        }
    }
}

public sealed class EnquirySubmissionService
{
    private static readonly TimeSpan ClaimLeaseDuration = TimeSpan.FromMinutes(2);

    private readonly IEnquiryRepository _repository;
    private readonly IEmailSender _emailSender;
    private readonly ITurnstileVerifier _turnstile;
    private readonly IEnquirySubmissionThrottle _throttle;
    private readonly GmailOptions _gmailOptions;
    private readonly ILogger<EnquirySubmissionService> _logger;

    public EnquirySubmissionService(
        IEnquiryRepository repository,
        IEmailSender emailSender,
        ITurnstileVerifier turnstile,
        IEnquirySubmissionThrottle throttle,
        IOptions<GmailOptions> gmailOptions,
        ILogger<EnquirySubmissionService> logger)
    {
        _repository = repository;
        _emailSender = emailSender;
        _turnstile = turnstile;
        _throttle = throttle;
        _gmailOptions = gmailOptions.Value;
        _logger = logger;
    }

    public async Task<EnquirySubmissionResult> SubmitDemoAsync(
        DemoEnquiryFormModel model,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateModel(model);
        if (validationError is not null)
            return new EnquirySubmissionResult(false, null, validationError);

        if (!model.PrivacyConsentAccepted)
            return new EnquirySubmissionResult(false, null, "Please accept the privacy consent to submit your request.");

        string safeEmail;
        try
        {
            safeEmail = EmailMessageBuilder.SanitizeEmailAddress(model.WorkEmail);
        }
        catch (ArgumentException)
        {
            return new EnquirySubmissionResult(false, null, "Please enter a valid work email address.");
        }

        var now = DateTimeOffset.UtcNow;
        var throttleKey = !string.IsNullOrWhiteSpace(remoteIp) ? $"ip:{remoteIp}" : $"email:{safeEmail}";
        if (!_throttle.TryAcquire(throttleKey, now))
            return new EnquirySubmissionResult(false, null, "Too many requests. Please wait a few minutes before submitting again.", IsRateLimited: true);

        if (!await _turnstile.VerifyAsync(model.TurnstileToken, remoteIp, expectedAction: "demo", cancellationToken))
            return new EnquirySubmissionResult(false, null, "Security verification failed. Please complete the check and try again.");

        var normalizedOrg = EmailMessageBuilder.SanitizeHeaderValue(model.OrganizationName, 160);
        var normalizedMessage = NullIfWhiteSpace(model.Message?.Trim());
        var enquiry = new StoredEnquiry(
            Id: Guid.NewGuid(),
            ReferenceNumber: GenerateReference("DEMO", now),
            Kind: EnquiryKind.Demo,
            FullName: EmailMessageBuilder.SanitizeHeaderValue(model.FullName, 120),
            Email: safeEmail,
            OrganizationName: normalizedOrg,
            PhoneNumber: NullIfWhiteSpace(EmailMessageBuilder.SanitizeHeaderValue(model.PhoneNumber, 32)),
            Designation: NullIfWhiteSpace(EmailMessageBuilder.SanitizeHeaderValue(model.Designation, 120)),
            AreasOfInterest: NullIfWhiteSpace(EmailMessageBuilder.SanitizeHeaderValue(model.AreasOfInterest, 300)),
            Subject: EmailMessageBuilder.DemoAdminSubject,
            Message: normalizedMessage,
            PrivacyConsentAccepted: true,
            CreatedAtUtc: now,
            IdempotencyKey: ComputeIdempotencyKey(EnquiryKind.Demo, safeEmail, normalizedOrg, EmailMessageBuilder.DemoAdminSubject, normalizedMessage, now));

        return await PersistAndDispatchAsync(enquiry, cancellationToken);
    }

    public async Task<EnquirySubmissionResult> SubmitContactAsync(
        ContactEnquiryFormModel model,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateModel(model);
        if (validationError is not null)
            return new EnquirySubmissionResult(false, null, validationError);

        if (!model.PrivacyConsentAccepted)
            return new EnquirySubmissionResult(false, null, "Please accept the privacy consent to submit your enquiry.");

        string safeEmail;
        try
        {
            safeEmail = EmailMessageBuilder.SanitizeEmailAddress(model.EmailAddress);
        }
        catch (ArgumentException)
        {
            return new EnquirySubmissionResult(false, null, "Please enter a valid email address.");
        }

        var now = DateTimeOffset.UtcNow;
        var throttleKey = !string.IsNullOrWhiteSpace(remoteIp) ? $"ip:{remoteIp}" : $"email:{safeEmail}";
        if (!_throttle.TryAcquire(throttleKey, now))
            return new EnquirySubmissionResult(false, null, "Too many requests. Please wait a few minutes before submitting again.", IsRateLimited: true);

        if (!await _turnstile.VerifyAsync(model.TurnstileToken, remoteIp, expectedAction: "contact", cancellationToken))
            return new EnquirySubmissionResult(false, null, "Security verification failed. Please complete the check and try again.");

        var normalizedSubject = EmailMessageBuilder.SanitizeHeaderValue(model.Subject, 160);
        var normalizedMessage = model.Message.Trim();
        var enquiry = new StoredEnquiry(
            Id: Guid.NewGuid(),
            ReferenceNumber: GenerateReference("ENQ", now),
            Kind: EnquiryKind.Contact,
            FullName: EmailMessageBuilder.SanitizeHeaderValue(model.FullName, 120),
            Email: safeEmail,
            OrganizationName: null,
            PhoneNumber: null,
            Designation: null,
            AreasOfInterest: null,
            Subject: normalizedSubject,
            Message: normalizedMessage,
            PrivacyConsentAccepted: true,
            CreatedAtUtc: now,
            IdempotencyKey: ComputeIdempotencyKey(EnquiryKind.Contact, safeEmail, null, normalizedSubject, normalizedMessage, now));

        return await PersistAndDispatchAsync(enquiry, cancellationToken);
    }

    public async Task<int> ProcessPendingOutboxAsync(int maxBatchSize = 10, string? workerId = null, CancellationToken cancellationToken = default)
    {
        if (!_repository.IsConfigured) return 0;

        var claimed = await _repository.ClaimOutboxBatchAsync(
            specificOutboxIds: null,
            maxBatchSize: maxBatchSize,
            leaseDuration: ClaimLeaseDuration,
            workerId: workerId ?? $"retry-{Environment.MachineName}",
            nowUtc: DateTimeOffset.UtcNow,
            cancellationToken: cancellationToken);

        var sentCount = 0;
        foreach (var entry in claimed)
        {
            if (await DispatchSingleAsync(entry, cancellationToken))
                sentCount++;
        }
        return sentCount;
    }

    private async Task<EnquirySubmissionResult> PersistAndDispatchAsync(StoredEnquiry enquiry, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            _logger.LogError("Enquiry storage is not configured; cannot persist enquiry {Reference}.", enquiry.ReferenceNumber);
            return new EnquirySubmissionResult(false, null, "Enquiry storage is currently unavailable. Please email heapcare@gmail.com directly.");
        }

        StoredEnquiry? existing;
        try
        {
            existing = await _repository.FindByIdempotencyKeyAsync(enquiry.IdempotencyKey, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Enquiry storage lookup failed for {Reference}: {Diagnostic}.", enquiry.ReferenceNumber, FormatSafeDbError(ex));
            return new EnquirySubmissionResult(false, null, "Enquiry storage is temporarily unreachable. Please try again shortly or email heapcare@gmail.com directly.");
        }

        if (existing is not null)
        {
            _logger.LogInformation("Duplicate submission detected; returning existing reference {Reference}.", existing.ReferenceNumber);
            return new EnquirySubmissionResult(true, existing.ReferenceNumber, null, IsDuplicate: true);
        }

        var (adminSubject, adminHtml, adminPlain) = EmailMessageBuilder.BuildAdminNotification(enquiry);
        var (visitorSubject, visitorHtml, visitorPlain) = EmailMessageBuilder.BuildVisitorAcknowledgement(enquiry, _gmailOptions.SenderAddress);

        var outboxEntries = new List<EmailOutboxEntry>
        {
            new(
                Id: Guid.NewGuid(),
                EnquiryId: enquiry.Id,
                ReferenceNumber: enquiry.ReferenceNumber,
                MessageKind: EmailMessageKind.AdminNotification,
                ToAddress: _gmailOptions.AdminRecipient,
                ReplyToAddress: enquiry.Email,
                Subject: adminSubject,
                HtmlBody: adminHtml,
                PlainTextBody: adminPlain,
                Status: EmailDeliveryStatus.Pending,
                AttemptCount: 0,
                NextAttemptUtc: enquiry.CreatedAtUtc,
                LastError: null,
                ExternalMessageId: null,
                SentAtUtc: null),
            new(
                Id: Guid.NewGuid(),
                EnquiryId: enquiry.Id,
                ReferenceNumber: enquiry.ReferenceNumber,
                MessageKind: EmailMessageKind.VisitorAcknowledgement,
                ToAddress: enquiry.Email,
                ReplyToAddress: _gmailOptions.SenderAddress,
                Subject: visitorSubject,
                HtmlBody: visitorHtml,
                PlainTextBody: visitorPlain,
                Status: EmailDeliveryStatus.Pending,
                AttemptCount: 0,
                NextAttemptUtc: enquiry.CreatedAtUtc,
                LastError: null,
                ExternalMessageId: null,
                SentAtUtc: null)
        };

        bool inserted;
        try
        {
            inserted = await _repository.SaveEnquiryWithOutboxAsync(enquiry, outboxEntries, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Enquiry storage write failed for {Reference}: {Diagnostic}.", enquiry.ReferenceNumber, FormatSafeDbError(ex));
            return new EnquirySubmissionResult(false, null, "Enquiry storage is temporarily unreachable. Please try again shortly or email heapcare@gmail.com directly.");
        }

        if (!inserted)
        {
            var retryExisting = await _repository.FindByIdempotencyKeyAsync(enquiry.IdempotencyKey, cancellationToken);
            return new EnquirySubmissionResult(true, retryExisting?.ReferenceNumber ?? enquiry.ReferenceNumber, null, IsDuplicate: true);
        }

        // Atomically claim the just-inserted rows so the background worker cannot race with immediate dispatch.
        try
        {
            var claimed = await _repository.ClaimOutboxBatchAsync(
                specificOutboxIds: outboxEntries.Select(e => e.Id).ToArray(),
                maxBatchSize: outboxEntries.Count,
                leaseDuration: ClaimLeaseDuration,
                workerId: $"inline-{Guid.NewGuid():N}"[..16],
                nowUtc: DateTimeOffset.UtcNow,
                cancellationToken: cancellationToken);

            foreach (var entry in claimed)
            {
                await DispatchSingleAsync(entry, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Enquiry is ALREADY safely persisted in PostgreSQL; outbox worker will retry.
            _logger.LogWarning("Immediate outbox dispatch deferred for {Reference}: {ExceptionType}.", enquiry.ReferenceNumber, ex.GetType().Name);
        }

        return new EnquirySubmissionResult(true, enquiry.ReferenceNumber, null);
    }

    private async Task<bool> DispatchSingleAsync(EmailOutboxEntry entry, CancellationToken cancellationToken)
    {
        if (!entry.ClaimToken.HasValue)
        {
            _logger.LogWarning("Skipping outbox entry {OutboxId} for enquiry {Reference}: missing claim token.", entry.Id, entry.ReferenceNumber);
            return false;
        }

        var claimToken = entry.ClaimToken.Value;
        var sendResult = await _emailSender.SendAsync(
            new EmailMessage(
                ToAddress: entry.ToAddress,
                Subject: entry.Subject,
                HtmlBody: entry.HtmlBody,
                PlainTextBody: entry.PlainTextBody,
                ReplyToAddress: entry.ReplyToAddress,
                CorrelationReference: entry.ReferenceNumber),
            cancellationToken);

        var now = DateTimeOffset.UtcNow;
        if (sendResult.Succeeded)
        {
            var marked = await _repository.MarkOutboxSentAsync(entry.Id, claimToken, sendResult.ExternalMessageId, now, cancellationToken);
            if (!marked)
            {
                _logger.LogWarning("Stale claim prevented marking outbox {OutboxId} sent for enquiry {Reference}.", entry.Id, entry.ReferenceNumber);
            }
            return marked;
        }

        // attempt_count was already incremented atomically on claim — do NOT increment again.
        var backoffMinutes = Math.Min(60, (int)Math.Pow(2, Math.Max(1, entry.AttemptCount)));
        var markedFail = await _repository.MarkOutboxFailedAsync(
            entry.Id,
            claimToken,
            sendResult.ErrorSummary ?? sendResult.ErrorCode ?? "Email delivery failed.",
            now.AddMinutes(backoffMinutes),
            cancellationToken);
        if (!markedFail)
        {
            _logger.LogWarning("Stale claim prevented marking outbox {OutboxId} failed for enquiry {Reference}.", entry.Id, entry.ReferenceNumber);
        }
        return false;
    }

    private static string? ValidateModel(object model)
    {
        var ctx = new ValidationContext(model);
        var results = new List<ValidationResult>();
        if (Validator.TryValidateObject(model, ctx, results, validateAllProperties: true))
            return null;
        return results[0].ErrorMessage ?? "Please check the required fields and try again.";
    }

    private static string GenerateReference(string prefix, DateTimeOffset nowUtc)
    {
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
        return $"HC-{prefix}-{nowUtc:yyyyMMdd}-{suffix}";
    }

    internal static string ComputeIdempotencyKey(
        EnquiryKind kind,
        string email,
        string? organizationName,
        string subject,
        string? message,
        DateTimeOffset nowUtc)
    {
        // Include message content so same-email/same-subject distinct enquiries are NOT suppressed,
        // while accidental double-clicks within 5 minutes share the same key.
        var bucket = nowUtc.ToUnixTimeSeconds() / 300;
        var raw = string.Join('|',
            ((int)kind).ToString(),
            email.Trim().ToLowerInvariant(),
            (organizationName ?? string.Empty).Trim().ToLowerInvariant(),
            subject.Trim().ToLowerInvariant(),
            (message ?? string.Empty).Trim(),
            bucket.ToString());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatSafeDbError(Exception ex)
    {
        var sqlState = (ex as Npgsql.PostgresException)?.SqlState;
        var inner = ex.InnerException;
        var reason = inner is not null ? $"{ex.GetType().Name} -> {inner.GetType().Name}: {inner.Message}" : $"{ex.GetType().Name}: {ex.Message}";
        // Defensive redaction: never log connection strings or passwords.
        if (reason.Contains("password=", StringComparison.OrdinalIgnoreCase) || reason.Contains("://", StringComparison.Ordinal))
        {
            reason = $"{ex.GetType().Name} (details redacted)";
        }
        return sqlState is not null ? $"[{sqlState}] {reason}" : reason;
    }
}
