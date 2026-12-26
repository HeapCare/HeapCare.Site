using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using HeapCare.Site.Services.Email;
using HeapCare.Site.Services.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HeapCare.Site.Services.Enquiries;

public interface IEnquirySubmissionThrottle
{
    bool TryAcquire(string partitionKey, DateTimeOffset nowUtc);
}

public sealed class SlidingWindowSubmissionThrottle : IEnquirySubmissionThrottle
{
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _buckets = new();
    private readonly int _maxRequests;
    private readonly TimeSpan _window;

    public SlidingWindowSubmissionThrottle(int maxRequests = 5, int windowMinutes = 10)
    {
        _maxRequests = maxRequests;
        _window = TimeSpan.FromMinutes(windowMinutes);
    }

    public bool TryAcquire(string partitionKey, DateTimeOffset nowUtc)
    {
        var key = string.IsNullOrWhiteSpace(partitionKey) ? "anonymous" : partitionKey.Trim().ToLowerInvariant();
        var queue = _buckets.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && nowUtc - queue.Peek() > _window)
            {
                queue.Dequeue();
            }
            if (queue.Count >= _maxRequests)
            {
                return false;
            }
            queue.Enqueue(nowUtc);
            return true;
        }
    }
}

public sealed class EnquirySubmissionService
{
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
        if (!_throttle.TryAcquire(remoteIp ?? safeEmail, now))
            return new EnquirySubmissionResult(false, null, "Too many requests. Please wait a few minutes before submitting again.", IsRateLimited: true);

        if (!await _turnstile.VerifyAsync(model.TurnstileToken, remoteIp, cancellationToken))
            return new EnquirySubmissionResult(false, null, "Security verification failed. Please complete the check and try again.");

        var enquiry = new StoredEnquiry(
            Id: Guid.NewGuid(),
            ReferenceNumber: GenerateReference("DEMO", now),
            Kind: EnquiryKind.Demo,
            FullName: EmailMessageBuilder.SanitizeHeaderValue(model.FullName, 120),
            Email: safeEmail,
            OrganizationName: EmailMessageBuilder.SanitizeHeaderValue(model.OrganizationName, 160),
            PhoneNumber: NullIfWhiteSpace(EmailMessageBuilder.SanitizeHeaderValue(model.PhoneNumber, 32)),
            Designation: NullIfWhiteSpace(EmailMessageBuilder.SanitizeHeaderValue(model.Designation, 120)),
            AreasOfInterest: NullIfWhiteSpace(EmailMessageBuilder.SanitizeHeaderValue(model.AreasOfInterest, 300)),
            Subject: EmailMessageBuilder.DemoAdminSubject,
            Message: NullIfWhiteSpace(model.Message?.Trim()),
            PrivacyConsentAccepted: true,
            CreatedAtUtc: now,
            IdempotencyKey: ComputeIdempotencyKey(EnquiryKind.Demo, safeEmail, model.OrganizationName, now));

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
        if (!_throttle.TryAcquire(remoteIp ?? safeEmail, now))
            return new EnquirySubmissionResult(false, null, "Too many requests. Please wait a few minutes before submitting again.", IsRateLimited: true);

        if (!await _turnstile.VerifyAsync(model.TurnstileToken, remoteIp, cancellationToken))
            return new EnquirySubmissionResult(false, null, "Security verification failed. Please complete the check and try again.");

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
            Subject: EmailMessageBuilder.SanitizeHeaderValue(model.Subject, 160),
            Message: model.Message.Trim(),
            PrivacyConsentAccepted: true,
            CreatedAtUtc: now,
            IdempotencyKey: ComputeIdempotencyKey(EnquiryKind.Contact, safeEmail, model.Subject, now));

        return await PersistAndDispatchAsync(enquiry, cancellationToken);
    }

    public async Task<int> ProcessPendingOutboxAsync(int maxBatchSize = 10, CancellationToken cancellationToken = default)
    {
        if (!_repository.IsConfigured) return 0;

        var pending = await _repository.GetPendingOutboxAsync(maxBatchSize, DateTimeOffset.UtcNow, cancellationToken);
        var sentCount = 0;
        foreach (var entry in pending)
        {
            var sent = await DispatchSingleAsync(entry, cancellationToken);
            if (sent) sentCount++;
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

        var existing = await _repository.FindByIdempotencyKeyAsync(enquiry.IdempotencyKey, cancellationToken);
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

        var inserted = await _repository.SaveEnquiryWithOutboxAsync(enquiry, outboxEntries, cancellationToken);
        if (!inserted)
        {
            var retryExisting = await _repository.FindByIdempotencyKeyAsync(enquiry.IdempotencyKey, cancellationToken);
            return new EnquirySubmissionResult(true, retryExisting?.ReferenceNumber ?? enquiry.ReferenceNumber, null, IsDuplicate: true);
        }

        // Persist first, dispatch best-effort second. Email failure never loses the enquiry.
        foreach (var entry in outboxEntries)
        {
            await DispatchSingleAsync(entry, cancellationToken);
        }

        return new EnquirySubmissionResult(true, enquiry.ReferenceNumber, null);
    }

    private async Task<bool> DispatchSingleAsync(EmailOutboxEntry entry, CancellationToken cancellationToken)
    {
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
            await _repository.MarkOutboxSentAsync(entry.Id, sendResult.ExternalMessageId, now, cancellationToken);
            return true;
        }

        var nextAttempts = entry.AttemptCount + 1;
        var backoffMinutes = Math.Min(60, (int)Math.Pow(2, nextAttempts));
        await _repository.MarkOutboxFailedAsync(
            entry.Id,
            sendResult.ErrorSummary ?? sendResult.ErrorCode ?? "Email delivery failed.",
            nextAttempts,
            now.AddMinutes(backoffMinutes),
            cancellationToken);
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

    private static string ComputeIdempotencyKey(EnquiryKind kind, string email, string discriminator, DateTimeOffset nowUtc)
    {
        // 5-minute window bucket prevents accidental double-clicks without blocking later enquiries.
        var bucket = nowUtc.ToUnixTimeSeconds() / 300;
        var raw = $"{(int)kind}|{email.ToLowerInvariant()}|{discriminator.Trim().ToLowerInvariant()}|{bucket}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
