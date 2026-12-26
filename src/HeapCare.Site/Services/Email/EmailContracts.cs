using System.ComponentModel.DataAnnotations;

namespace HeapCare.Site.Services.Email;

public sealed class GmailOptions
{
    public const string SectionName = "Gmail";

    public bool Enabled { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;

    [EmailAddress]
    public string SenderAddress { get; set; } = "heapcare@gmail.com";

    public string SenderName { get; set; } = "HeapCare";

    [EmailAddress]
    public string AdminRecipient { get; set; } = "heapcare@gmail.com";

    public string TokenEndpoint { get; set; } = "https://oauth2.googleapis.com/token";
    public string SendEndpoint { get; set; } = "https://gmail.googleapis.com/gmail/v1/users/me/messages/send";

    public void ValidateForSend()
    {
        if (!Enabled)
            throw new InvalidOperationException("Gmail API email delivery is disabled (Gmail:Enabled=false).");
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("Gmail:ClientId is required.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("Gmail:ClientSecret is required.");
        if (string.IsNullOrWhiteSpace(RefreshToken))
            throw new InvalidOperationException("Gmail:RefreshToken is required.");
        if (string.IsNullOrWhiteSpace(SenderAddress))
            throw new InvalidOperationException("Gmail:SenderAddress is required.");
        if (string.IsNullOrWhiteSpace(AdminRecipient))
            throw new InvalidOperationException("Gmail:AdminRecipient is required.");
        if (!Uri.TryCreate(TokenEndpoint, UriKind.Absolute, out var tokenUri) || tokenUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Gmail:TokenEndpoint must use HTTPS.");
        if (!Uri.TryCreate(SendEndpoint, UriKind.Absolute, out var sendUri) || sendUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Gmail:SendEndpoint must use HTTPS.");
    }
}

public sealed record EmailMessage(
    string ToAddress,
    string Subject,
    string HtmlBody,
    string PlainTextBody,
    string? ReplyToAddress = null,
    string? CorrelationReference = null);

public sealed record EmailSendResult(
    bool Succeeded,
    string? ExternalMessageId = null,
    string? ErrorCode = null,
    string? ErrorSummary = null);

public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}
