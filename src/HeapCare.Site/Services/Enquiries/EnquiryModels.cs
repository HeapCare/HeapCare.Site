using System.ComponentModel.DataAnnotations;

namespace HeapCare.Site.Services.Enquiries;

public enum EnquiryKind
{
    Demo = 1,
    Contact = 2
}

public enum EmailMessageKind
{
    AdminNotification = 1,
    VisitorAcknowledgement = 2
}

public enum EmailDeliveryStatus
{
    Pending = 1,
    Sent = 2,
    Failed = 3,
    Processing = 4
}

public sealed class DemoEnquiryFormModel
{
    [Required(ErrorMessage = "Full name is required.")]
    [StringLength(120, MinimumLength = 2, ErrorMessage = "Full name must be between 2 and 120 characters.")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Hospital or organization name is required.")]
    [StringLength(160, MinimumLength = 2, ErrorMessage = "Organization name must be between 2 and 160 characters.")]
    public string OrganizationName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Work email is required.")]
    [EmailAddress(ErrorMessage = "Please enter a valid email address.")]
    [StringLength(254, ErrorMessage = "Email address is too long.")]
    public string WorkEmail { get; set; } = string.Empty;

    [StringLength(32, ErrorMessage = "Phone number must be 32 characters or fewer.")]
    public string? PhoneNumber { get; set; }

    [StringLength(120, ErrorMessage = "Designation / role must be 120 characters or fewer.")]
    public string? Designation { get; set; }

    [StringLength(300, ErrorMessage = "Areas of interest must be 300 characters or fewer.")]
    public string? AreasOfInterest { get; set; }

    [StringLength(2000, ErrorMessage = "Additional message must be 2000 characters or fewer.")]
    public string? Message { get; set; }

    [Range(typeof(bool), "true", "true", ErrorMessage = "Please accept the privacy consent to submit your request.")]
    public bool PrivacyConsentAccepted { get; set; }

    public string? TurnstileToken { get; set; }
}

public sealed class ContactEnquiryFormModel
{
    [Required(ErrorMessage = "Full name is required.")]
    [StringLength(120, MinimumLength = 2, ErrorMessage = "Full name must be between 2 and 120 characters.")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Email address is required.")]
    [EmailAddress(ErrorMessage = "Please enter a valid email address.")]
    [StringLength(254, ErrorMessage = "Email address is too long.")]
    public string EmailAddress { get; set; } = string.Empty;

    [Required(ErrorMessage = "Subject is required.")]
    [StringLength(160, MinimumLength = 3, ErrorMessage = "Subject must be between 3 and 160 characters.")]
    public string Subject { get; set; } = string.Empty;

    [Required(ErrorMessage = "Message is required.")]
    [StringLength(3000, MinimumLength = 10, ErrorMessage = "Message must be between 10 and 3000 characters.")]
    public string Message { get; set; } = string.Empty;

    [Range(typeof(bool), "true", "true", ErrorMessage = "Please accept the privacy consent to submit your enquiry.")]
    public bool PrivacyConsentAccepted { get; set; }

    public string? TurnstileToken { get; set; }
}

public sealed record StoredEnquiry(
    Guid Id,
    string ReferenceNumber,
    EnquiryKind Kind,
    string FullName,
    string Email,
    string? OrganizationName,
    string? PhoneNumber,
    string? Designation,
    string? AreasOfInterest,
    string Subject,
    string? Message,
    bool PrivacyConsentAccepted,
    DateTimeOffset CreatedAtUtc,
    string IdempotencyKey);

public sealed record EmailOutboxEntry(
    Guid Id,
    Guid EnquiryId,
    string ReferenceNumber,
    EmailMessageKind MessageKind,
    string ToAddress,
    string? ReplyToAddress,
    string Subject,
    string HtmlBody,
    string PlainTextBody,
    EmailDeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset NextAttemptUtc,
    string? LastError,
    string? ExternalMessageId,
    DateTimeOffset? SentAtUtc,
    DateTimeOffset? LeaseUntilUtc = null,
    string? ClaimedBy = null,
    Guid? ClaimToken = null);

public sealed record EnquirySubmissionResult(
    bool Succeeded,
    string? ReferenceNumber,
    string? ErrorMessage,
    bool IsDuplicate = false,
    bool IsRateLimited = false);
